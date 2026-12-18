using System.Text.Json;
namespace PrintFlow.Infrastructure.Storage;

public static class CounterStore
{
    public static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PrintFlow");

    public static void Write<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var file = File.Create(temp))
            {
                JsonSerializer.Serialize(file, value);
                file.Flush(true);
            }
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }
}

public sealed class DailyTokens(string directory, TimeProvider? clock = null)
{
    private sealed record Counter(DateOnly Day, int Number);
    public string Next()
    {
        using var mutex = new Mutex(false, @"Local\PrintFlow.DailyTokens");
        try { mutex.WaitOne(); }
        catch (AbandonedMutexException) { }
        try
        {
            var path = Path.Combine(directory, "counter.json");
            var today = DateOnly.FromDateTime((clock ?? TimeProvider.System).GetLocalNow().Date);
            var last = File.Exists(path) ? JsonSerializer.Deserialize<Counter>(File.ReadAllBytes(path)) : null;
            var next = new Counter(today, last?.Day == today ? checked(last.Number + 1) : 1);
            CounterStore.Write(path, next);
            return $"#{next.Number:000}";
        }
        finally { mutex.ReleaseMutex(); }
    }
}

public sealed record ImportantForm(Guid Id, string Title, int PageCount, DateTimeOffset SavedAt, string SourceFileName);

public sealed class JsonImportantFormsStore(string? directory = null)
{
    private readonly string root = directory ?? Path.Combine(CounterStore.Root, "forms");
    private string PathFor(Guid id, string ext) => Path.Combine(root, id.ToString("N") + ext);
    private static string Title(string title) => string.IsNullOrWhiteSpace(title) || title.Length > 120
        ? throw new ArgumentException("Enter a title of 1 to 120 characters.") : title.Trim();

    public IEnumerable<ImportantForm> List()
    {
        if (!Directory.Exists(root)) yield break;
        foreach (var file in Directory.EnumerateFiles(root, "*.json"))
            if (JsonSerializer.Deserialize<ImportantForm>(File.ReadAllBytes(file)) is { } form) yield return form;
    }

    public ImportantForm Save(OrderItem file, string title)
    {
        if (file.Locked) throw new InvalidOperationException("Locked files cannot be saved as forms.");
        Directory.CreateDirectory(root);
        var form = new ImportantForm(Guid.NewGuid(), Title(title), file.PageCount, DateTimeOffset.UtcNow, file.FileName);
        var path = PathFor(form.Id, ".pdf");
        try
        {
            using (var stream = File.Create(path)) stream.Write(file.OriginalPdf.AsSpan());
            CounterStore.Write(PathFor(form.Id, ".json"), form);
            return form;
        }
        catch { File.Delete(path); throw; }
    }
    public void Rename(ImportantForm form, string name) =>
        CounterStore.Write(PathFor(form.Id, ".json"), form with { Title = Title(name) });
    public ImmutableArray<byte> Read(Guid id) => [.. File.ReadAllBytes(PathFor(id, ".pdf"))];
    public void Remove(Guid id)
    {
        File.Delete(PathFor(id, ".pdf"));
        File.Delete(PathFor(id, ".json"));
    }
}

public sealed record PendingPrint(string OrderId, string Token, string? Customer, string? StudentKey,
    OrderItem Source, PrintJobRecord Job);

public sealed class RecoveryJournal(string? directory = null)
{
    private readonly string root = directory ?? Path.Combine(CounterStore.Root, "recovery");
    private string Folder(Guid id) => Path.Combine(root, id.ToString("N"));

    public void Save(PendingPrint entry)
    {
        var path = Folder(entry.Job.Id);
        Directory.CreateDirectory(path);
        // Locked sources still contain their original envelope. Never persist imposed pages.
        using (var stream = File.Create(Path.Combine(path, "source")))
        {
            stream.Write(entry.Source.OriginalPdf.AsSpan());
            stream.Flush(true);
        }
        CounterStore.Write(Path.Combine(path, "job.json"), entry with
        {
            Source = entry.Source with { OriginalPdf = [] },
            Job = entry.Job with { Pdf = entry.Job.Pdf with { Bytes = [] } }
        });
    }

    public void Remove(Guid id)
    {
        if (Directory.Exists(Folder(id))) Directory.Delete(Folder(id), true);
    }

    public void RemoveOrder(string orderId)
    {
        if (!Directory.Exists(root)) return;
        // A crash during a replacement can leave multiple attempts for the same file.
        foreach (var folder in Directory.GetDirectories(root))
        {
            if (!Guid.TryParseExact(Path.GetFileName(folder), "N", out var id)) continue;
            var path = Path.Combine(folder, "job.json");
            if (!File.Exists(path)) continue;
            using var metadata = JsonDocument.Parse(File.ReadAllBytes(path));
            if (metadata.RootElement.GetProperty(nameof(PendingPrint.OrderId)).GetString() == orderId)
                Remove(id);
        }
    }

    public IEnumerable<PendingPrint> Read()
    {
        if (!Directory.Exists(root)) yield break;
        foreach (var path in Directory.EnumerateDirectories(root))
        {
            var metadata = Path.Combine(path, "job.json");
            if (!File.Exists(metadata)) continue;
            var entry = JsonSerializer.Deserialize<PendingPrint>(File.ReadAllBytes(metadata))!;
            yield return entry with { Source = entry.Source with
                { OriginalPdf = [.. File.ReadAllBytes(Path.Combine(path, "source"))] } };
        }
    }
}
