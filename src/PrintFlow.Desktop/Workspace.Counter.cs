using System.Text.Json;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PrintFlow.Infrastructure.Api;
using PrintFlow.Infrastructure.Storage;
namespace PrintFlow.Desktop;

public record PaperCheck(PaperSizeSpec Paper, bool Initial)
{
    public bool Enabled { get; set; } = Initial;
}
public record Pickup(Order Order, string State, string Total, bool Selected, bool Locked)
{
    public string CountLabel => Order.Items.Length == 1 ? "1 file  ·" : $"{Order.Items.Length} files  ·";
}
public record Indicator(string Label, string Color, string Monitor = "Spooler");
public sealed partial class FileRow(OrderItem file) : ObservableObject
{
    public OrderItem File { get; } = file;
    [ObservableProperty] private string state = "New";
}
public record ActivityRow(string Name, string Reason, string Detail, bool Urgent);
public record RecoveryCard(Order Order, OrderItem File, string Queue, string Reason, bool Urgent);

public sealed partial class Workspace
{
    private readonly DailyTokens tokens;
    private readonly IncomingOrders incomingStore;
    private readonly JsonImportantFormsStore forms;
    private readonly RecoveryJournal journal;
    private readonly QueueDispatch dispatch = new();
    private readonly HashSet<OrderItem> busy = [];
    private readonly HashSet<OrderItem> dispatchErrors = [];
    private readonly HashSet<OrderItem> verified = [];
    private readonly HashSet<string> collected = [];
    private readonly HashSet<string> staleQueues = [];
    private readonly Dictionary<OrderItem, Delivery> deliveries = [];
    private readonly LastGood<QueueSnapshot> statusCache = new(TimeSpan.FromSeconds(12));
    private bool staleDetails;
    private readonly DispatcherTimer cleanup = new() { Interval = TimeSpan.FromMinutes(10) };
    private readonly string PrivacyPath;
    public Func<string?>? SelectFormPdf { get; set; }
    public Func<LockedPdf, byte[]?>? Unlock { get; set; }
    public Func<string, string, string?>? Prompt { get; set; }
    public bool IsDispatching => busy.Count != 0;

    private readonly HashSet<OrderItem> validating = [];
    public string PrintLabel => Item != null && validating.Contains(Item) ? "Validating…" :
        Item?.Locked == true ? "Unlock & print" : "Confirm and print";
    [ObservableProperty] private int tab;
    [ObservableProperty] private int expiryHours = 24;
    [ObservableProperty] private string search = "";
    [ObservableProperty] private string filter = "All";
    [ObservableProperty] private string formSearch = "";
    [ObservableProperty] private ImportantForm[] savedForms = [];
    [ObservableProperty] private Pickup[] cards = [];
    [ObservableProperty] private ActivityRow[] activity = [];
    [ObservableProperty] private RecoveryCard[] recovery = [];
    [ObservableProperty] private PaperCheck[] calibration = [];
    [ObservableProperty] private bool forceNoDriverScaling;
    [ObservableProperty] private bool invertDuplexEdge;

    partial void OnSearchChanged(string value) => UpdateCards();
    partial void OnFilterChanged(string value) => UpdateCards();
    partial void OnFormSearchChanged(string value) => RefreshForms();

    public void StartCounter()
    {
        Guard(() =>
        {
            if (File.Exists(PrivacyPath)) retention = ExpiryHours = Math.Clamp(JsonSerializer.Deserialize<int>(File.ReadAllBytes(PrivacyPath)), 1, 8760);
            foreach (var entry in journal.Read().OrderByDescending(e => e.Job.ConfirmedAt))
            {
                var file = entry.Source;
                if (Orders.Any(o => o.OrderId == entry.OrderId && o.Items.Any(x => x.FileKey == file.FileKey)))
                    continue;
                if (entry.StudentKey != null) studentItems[file] = (entry.OrderId, entry.StudentKey);
                frozen[file] = entry.Job;
                deliveries[file] = Delivery.NeedsAttention;
                states[file] = "Interrupted · verify output before recovery";
                AddOrder(new(entry.OrderId, entry.Token, [file], entry.Customer), false);
            }
        });
        RefreshForms();
        cleanup.Tick += async (_, _) => await Cleanup(false);
        cleanup.Start();
        _ = Cleanup(false);
    }

    private void AddOrder(Order next, bool select)
    {
        if (!next.TokenId.StartsWith('#')) next = next with { TokenId = tokens.Next() };
        var previous = Orders.FirstOrDefault(x => x.OrderId == next.OrderId);
        if (previous != null)
        {
            next = previous with { Items = previous.Items.AddRange(next.Items.Where(f =>
                !previous.Items.Any(old => old.FileKey == f.FileKey))) };
            Orders[Orders.IndexOf(previous)] = next;
            if (Order == previous) Order = next;
        }
        else Orders.Insert(0, next);
        if (select || Order == null) Order = next;
        UpdateActivity();
    }

    private void AddLocal(IEnumerable<OrderItem> files)
    {
        var items = files.Select(f => f with { QuotedPrice = pricing.Original(f, shopPolicy ?? localPolicy).NewPrice });
        AddOrder(new(Guid.NewGuid().ToString("N"), tokens.Next(), [.. items]), true);
        Tab = 0;
    }

    [ObservableProperty] private FileRow[] files = [];

    private string FileState(OrderItem file)
    {
        if (verified.Contains(file)) return "Done";
        if (busy.Contains(file))
            return frozen.TryGetValue(file, out var sending) && Problem(sending) != null
                ? "Needs attention" : "Printing";
        if (dispatchErrors.Contains(file)) return "Needs attention";
        if (recoverySources.ContainsKey(file) || deliveries.GetValueOrDefault(file) == Delivery.NeedsAttention)
            return "Needs attention";
        if (!frozen.TryGetValue(file, out var job)) return "New";
        if (Problem(job) != null || Live(job)?.State == LiveJobState.Stopped) return "Needs attention";
        return StillPrinting(job) ? "Printing" : "Sent";
    }

    private string State(Order o)
    {
        if (collected.Contains(o.OrderId)) return "Done";
        var statuses = o.Items.Select(FileState).ToArray();
        if (statuses.Contains("Needs attention")) return "Needs attention";
        if (statuses.All(s => s == "New")) return "New";
        return statuses.All(s => s == "Done") ? "Ready" : "Printing";
    }

    private void UpdateCards()
    {
        foreach (var row in Files) row.State = FileState(row.File);
        var next = Orders.Where(o => (Filter == "All" || Filter == State(o)) &&
            (o.Label.Contains(Search, StringComparison.OrdinalIgnoreCase) ||
             o.Items.Any(f => f.FileName.Contains(Search, StringComparison.OrdinalIgnoreCase))))
            .Select(o =>
            {
                var files = o.Items.GroupBy(x => studentItems.TryGetValue(x, out var source) ? source.Key : x.FileKey)
                    .Select(g => g.Last()).ToArray();
                var total = files.Any(f => f.Locked && !frozen.ContainsKey(f)) ? "₹ Pending" :
                    $"₹{files.Sum(f => frozen.TryGetValue(f, out var job) ? job.Price.NewPrice : f.QuotedPrice ?? 0):0.##}";
                return new Pickup(o, State(o), total, o == Order, files.Any(f => f.Locked));
            }).ToArray();
        if (!Cards.SequenceEqual(next)) Cards = next;
    }

    private bool CanRecover(OrderItem file, PrintJobRecord job)
    {
        if (busy.Contains(file) || !deliveries.GetValueOrDefault(file).NeedsRecovery()) return false;
        return !StillPrinting(job);
    }

    private bool StillPrinting(PrintJobRecord job) =>
        Live(job)?.State is LiveJobState.Processing or LiveJobState.Pending ||
        snapshots.TryGetValue(job.Printer, out var snapshot) && snapshot.Jobs.Any(row =>
            row.Document.Contains(job.Id.ToString("N"), StringComparison.OrdinalIgnoreCase) &&
            JobHealth.Badge(row) is "Printing" or "Spooling");

    private string? Problem(PrintJobRecord job)
    {
        if (!Queues.Contains(job.Printer)) return "Printer missing · verify USB queue";
        if (!snapshots.TryGetValue(job.Printer, out var s)) return null;
        var row = s.Jobs.FirstOrDefault(j => j.Document.Contains(job.Id.ToString("N"), StringComparison.OrdinalIgnoreCase));
        if (row != null && JobHealth.Badge(row) is not ("Spooling" or "Printing" or "Sent to printer"))
            return JobHealth.Badge(row);
        return s.State switch
        {
            PrinterState.Paused => "Paused", PrinterState.Offline => "Offline",
            PrinterState.NeedsAttention => "Check printer", _ => null
        };
    }

    private void UpdateActivity()
    {
        Indicators = Queues.Select(q =>
        {
            var label = snapshots.TryGetValue(q, out var s) ? s.State switch
            {
                PrinterState.Running => "Printing", PrinterState.NeedsAttention => "Needs attention", _ => s.State.ToString()
            } : "Checking";
            var color = label switch { "Idle" => "#058467", "Printing" => "#2869C2", "Checking" => "#697D83", _ => "#B64D21" };
            return new Indicator($"{q}  ·  {label}" + (staleQueues.Contains(q) ? " · stale" : ""), color, MonitorLabel(q));
        }).ToArray();
        var rows = new List<ActivityRow>();
        foreach (var s in snapshots.Values.Where(x => Queues.Contains(x.Queue)))
        {
            foreach (var sample in Recent(s.Queue))
                rows.Add(new($"{s.Queue} · {MonitorLabel(s.Queue)}", sample.State.ToString(),
                    sample.ImpressionsCompleted is int count ? $"{count} impressions" : "",
                    sample.State == LiveJobState.Stopped));
            foreach (var j in s.Jobs)
            {
                var badge = JobHealth.Badge(j);
                rows.Add(new($"{s.Queue} · Job {j.Id} · {j.PagesPrinted} pages", badge, $"0x{j.Status:X}",
                    badge is not ("Spooling" or "Printing" or "Sent to printer")));
            }
            if (s.State is PrinterState.Offline or PrinterState.NeedsAttention or PrinterState.Paused)
                rows.Add(new(s.Queue, s.State == PrinterState.NeedsAttention ? "Needs attention" : s.State.ToString(), s.Error ?? "", true));
        }
        Activity = rows.OrderByDescending(x => x.Urgent).ToArray();
        var latest = Orders.SelectMany(o => o.Items.Where(f => deliveries.GetValueOrDefault(f).NeedsRecovery() && CanRecover(f, frozen.GetValueOrDefault(f) ?? recoverySources[f]))
            .Select(f =>
            {
                var job = frozen.GetValueOrDefault(f) ?? recoverySources[f];
                var issue = Problem(job) ?? (Live(job)?.State == LiveJobState.Stopped ? "Printer reported a stopped job" : null);
                return new RecoveryCard(o, f, job.Printer, issue ?? states[f], issue != null || deliveries[f] == Delivery.NeedsAttention);
            })).OrderByDescending(x => x.Urgent).ToArray();
        if (!Recovery.SequenceEqual(latest)) Recovery = latest;
        UpdateCards();
    }

    [RelayCommand]
    private void SaveCalibration() => Guard(() =>
    {
        if (profile == null || details == null || staleDetails) throw new InvalidOperationException("Select a live printer.");
        var sizes = Calibration.Where(p => p.Enabled).Select(p => p.Paper.Key).ToArray();
        if (sizes.Length == 0) throw new InvalidOperationException("Enable at least one paper size.");
        drivers.SaveProfile(profile with { EnabledPaperSizes = sizes.Length == Calibration.Length ? null : sizes,
            ForceNoDriverScaling = ForceNoDriverScaling ? true : null, InvertDuplexEdge = InvertDuplexEdge ? true : null });
        Inspect();
        Status = "Printer calibration saved.";
    });
}
