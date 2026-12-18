using System.Security.Cryptography;
using System.Text.Json;
using PrintFlow.Infrastructure.Api;
using PrintFlow.Infrastructure.Storage;
using Xunit;

namespace PrintFlow.Tests;

public class CounterTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("counter-").FullName;
    public void Dispose() => Directory.Delete(root, true);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private static Order Draft() => new("ord_" + Guid.NewGuid().ToString("N"), "#104",
        [new("item", "form.pdf", new(ColorMode.Bw, true, 1, "A4", "ALL", 1, Orientation.Auto),
            [.. "%PDF-sample"u8], 2, Orientation.Portrait, 2)], "Ravi");

    [Fact]
    public void TokenPersistsAndResetsAtMidnight()
    {
        var clock = new Clock();
        Assert.Equal("#001", new DailyTokens(root, clock).Next());
        Assert.Equal("#002", new DailyTokens(root, clock).Next());
        clock.Now = clock.Now.AddDays(1);
        Assert.Equal("#001", new DailyTokens(root, clock).Next());
        Assert.Equal("Ravi · #104", Draft().Label);
        Assert.Equal("#105", (Draft() with { TokenId = "#105", CustomerName = null }).Label);
    }

    [Fact]
    public void WipeProtectsDraftsAndIndependentForms()
    {
        var incoming = new IncomingOrders(Path.Combine(root, "incoming"));
        var forms = new JsonImportantFormsStore(Path.Combine(root, "forms"));
        var ready = Draft();
        var pending = Draft();
        var skipped = Draft();
        var form = forms.Save(ready.Items[0], "Blank");
        incoming.Save(ready);
        incoming.Save(pending);
        incoming.Save(skipped);
        incoming.Skip(skipped.OrderId);
        incoming.Update(ready.OrderId, "item", "READY", 3);
        Assert.Empty(incoming.Wipe(DateTimeOffset.UtcNow.AddHours(-24), new HashSet<string>()));
        Assert.Equal(2, incoming.Wipe(DateTimeOffset.UtcNow, new HashSet<string>()).Count);
        Assert.Single(incoming.Pending());
        incoming.Delete(pending.OrderId);
        Assert.Empty(Directory.GetDirectories(Path.Combine(root, "incoming")));
        Assert.Throws<ArgumentException>(() => incoming.Delete("../forms"));
        forms.Rename(form, "Updated");
        Assert.Equal("Updated", forms.List().Single().Title);
        Assert.Equal(ready.Items[0].OriginalPdf.ToArray(), forms.Read(form.Id).ToArray());
        forms.Remove(form.Id);
        Assert.Empty(forms.List());
    }

    private static QueueDetails Queue()
    {
        using var xml = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", "global.xml"));
        return new("q", new PrintCapabilitiesXmlParser().Parse(xml), new());
    }

    [Fact]
    public void CalibrationFiltersAndInvertsWithoutLosingDuplex()
    {
        var queue = Queue();
        var profile = new QueueProfile("q", new(), ["ISOA4"], true, true);
        var store = new JsonQueueProfileStore(root);
        store.Save(profile);
        profile = store.Load("q");
        Assert.Single(profile.Filter(queue).Capabilities.Papers);
        var file = Draft().Items[0];
        var config = ConfigPrecedenceResolver.Resolve(queue, profile, file, new());
        Assert.True(config.ForceNoDriverScaling);
        Assert.Equal(Sides.TwoSidedShortEdge, config.Sides);
        Assert.Throws<InvalidOperationException>(() => ConfigPrecedenceResolver.Resolve(queue, profile, file,
            new(PaperSize: "IndianLegal")));
    }

    [Fact]
    public void SentToPrinterSurvivesRestartAndRequiresVerification()
    {
        var draft = Draft();
        var file = draft.Items[0];
        var config = ConfigPrecedenceResolver.Resolve(Queue(), new("q", new()), file, new());
        var job = new PrintJobRecord(Guid.NewGuid(), "item", file.Request, new(), config,
            new(2, 1, 1, 2, 2, 2), "q", new([1, 2], 2, new(Orientation.Portrait)), DateTimeOffset.UtcNow);
        var journal = new RecoveryJournal(root);
        journal.Save(new(draft.OrderId, draft.TokenId, draft.CustomerName, "item", file, job));
        var recovered = new RecoveryJournal(root).Read().Single();
        Assert.Equal(job.Id, recovered.Job.Id);
        Assert.Empty(recovered.Job.Pdf.Bytes);
        Assert.Equal(file.OriginalPdf.ToArray(), recovered.Source.OriginalPdf.ToArray());
        Assert.True(Delivery.SentToPrinter.NeedsRecovery());
        Assert.False(Delivery.Verified.NeedsRecovery());
        journal.Remove(job.Id);
        Assert.Empty(journal.Read());
    }

    [Fact]
    public void TemporaryEmptyProbesNeverExtendCacheLifetime()
    {
        var clock = new Clock();
        var cache = new LastGood<QueueDetails>(TimeSpan.FromSeconds(10), clock);
        var queue = Queue();
        cache.Probe("q", queue, out _);
        clock.Now = clock.Now.AddSeconds(8);
        Assert.Same(queue, cache.Probe("q", null, out var stale));
        Assert.True(stale);
        Assert.Null(cache.Probe("other", null, out _));
        clock.Now = clock.Now.AddSeconds(3);
        Assert.Null(cache.Probe("q", null, out _));
    }

    [Fact]
    public async Task IndependentPrintersDoNotBlockEachOther()
    {
        var queues = new QueueDispatch();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = queues.Run("Printer", () => gate.Task);
        var next = queues.Run("printer", () => Task.CompletedTask);
        await queues.Run("Other", () => Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(next.IsCompleted);
        gate.SetResult();
        await Task.WhenAll(first, next);
    }

    [Fact]
    public void EncryptedPayloadAuthenticatesAndStaysEncryptedOnDisk()
    {
        var input = Draft().Items[0].OriginalPdf.ToArray();
        var salt = RandomNumberGenerator.GetBytes(16);
        var iv = RandomNumberGenerator.GetBytes(12);
        var key = Rfc2898DeriveBytes.Pbkdf2("correct", salt, 100000, HashAlgorithmName.SHA256, 32);
        using var aes = new AesGcm(key, 16);
        var ciphertext = new byte[input.Length + 16];
        aes.Encrypt(iv, input, ciphertext.AsSpan(0, input.Length), ciphertext.AsSpan(input.Length));
        var data = JsonSerializer.SerializeToUtf8Bytes(new { salt, iv, ciphertext, iterations = 100000, password = "correct" });
        var envelope = LockedPdf.Read(data);
        Assert.Equal(input, envelope.Unlock("correct"));
        Assert.Equal("Wrong password — file could not be unlocked",
            Assert.Throws<InvalidDataException>(() => envelope.Unlock("wrong")).Message);
        var upload = new StudentUpload(new("local", [new("k", "form.pdf",
            new("BW", "SIMPLEX", 1, "A4", "ALL", 1, "AUTO"))], "Ravi"), [("form.pdf", data)]);
        var order = upload.Prepare(new PdfProcessor(), new([Queue()], StudentCatalog.DefaultPolicy())) with { TokenId = "#104" };
        var store = new IncomingOrders(root);
        store.Save(order);
        Assert.Equal("Ravi · #104", store.Pending().Single().Label);
        var persisted = File.ReadAllBytes(Path.Combine(root, order.OrderId, "001.locked"));
        Assert.DoesNotContain("correct", System.Text.Encoding.UTF8.GetString(persisted));
        Assert.Equal(input, LockedPdf.Read(persisted).Unlock("correct"));
        Assert.Empty(Directory.GetFiles(root, "*.pdf", SearchOption.AllDirectories));
        Assert.DoesNotContain("correct", File.ReadAllText(Path.Combine(root, order.OrderId, "order.json")));
    }
}
