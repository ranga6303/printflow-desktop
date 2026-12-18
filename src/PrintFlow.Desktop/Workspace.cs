using System.Collections.ObjectModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
namespace PrintFlow.Desktop;

public sealed partial class Workspace : ObservableObject, IDisposable
{
    private readonly IPrinter printers;
    private readonly IDevModeService preferences;
    private readonly ISpoolerMonitor monitor;
    private readonly IQueueProfileStore profiles;
    private readonly ICapabilityParser parser;
    private readonly IPdfProcessor pdf;
    private readonly IOrderApiClient? api;
    private readonly Func<nint> owner;
    private readonly Func<string, bool> confirm;
    private readonly PricingEstimator pricing = new();
    private readonly JobSubmissionService submission;
    private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    private readonly CancellationTokenSource lifetime = new();
    private CancellationTokenSource? watching;
    private readonly Dictionary<OrderItem, OperatorOverrides> edits = new();
    private readonly Dictionary<OrderItem, PrintJobRecord> frozen = new();
    private readonly Dictionary<OrderItem, string> states = new();
    private readonly Dictionary<OrderItem, decimal> initial = new();
    private readonly Dictionary<string, QueueSnapshot> snapshots = new();
    private readonly string shop = Environment.GetEnvironmentVariable("PRINTFLOW_SHOP_ID") ?? "demo-shop";
    private QueueDetails? details;
    private QueueProfile? profile;
    private ShopPolicy? shopPolicy;
    private readonly ShopPolicy localPolicy = StudentCatalog.DefaultPolicy();
    private readonly Dictionary<OrderItem, (string Id, string Key)> studentItems = new();
    private bool IsStudentOrder => Item != null && studentItems.ContainsKey(Item);
    private ShopPolicy policy => IsStudentOrder ? localPolicy : shopPolicy ?? localPolicy;
    [ObservableProperty] private string serverStatus = "Starting student API…";
    public event Action<string, string, string, decimal?>? StudentStatusChanged;

    public void Receive(Order incoming)
    {
        var existing = Orders.FirstOrDefault(o => o.OrderId == incoming.OrderId);
        if (existing != null) incoming = incoming with
        {
            Items = [.. incoming.Items.Where(f => !existing.Items.Any(old => old.FileKey == f.FileKey))]
        };
        if (incoming.Items.IsEmpty) return;
        if (!incoming.TokenId.StartsWith('#')) incoming = incoming with { TokenId = tokens.Next() };
        foreach (var file in incoming.Items)
            studentItems[file] = (incoming.OrderId, file.FileKey);
        AddOrder(incoming, false);
        if (Sound) System.Media.SystemSounds.Asterisk.Play();
        Status = $"Received {incoming.Label}.";
    }

    private bool Report(OrderItem file, string state, decimal? amount = null)
    {
        if (!studentItems.TryGetValue(file, out var source)) return true;
        try
        {
            var update = StudentStatusChanged ?? throw new InvalidOperationException("Order storage unavailable.");
            update(source.Id, source.Key, state, amount);
            return true;
        }
        catch (Exception e)
        {
            ServerStatus = $"Student status update failed · {e.Message}";
            return false;
        }
    }

    private void RefreshRateSource() => RateSource = IsStudentOrder
        ? "Local student pricing · INR"
        : shopPolicy != null ? $"Shop pricing · {shop}" : "Example INR rates until a shop policy is loaded.";
    private OperatorOverrides changes = new();
    private PriceBreakdown? quote;
    private bool populating;
    private string copies = "", range = "";

    public ObservableCollection<Order> Orders { get; } = [];
    [ObservableProperty] private Order? order;
    [ObservableProperty] private OrderItem? item;
    [ObservableProperty] private string[] queues = [];
    [ObservableProperty] private string? printer;
    [ObservableProperty] private Indicator[] indicators = [];
    [ObservableProperty] private ChoiceField[] fields = [];
    [ObservableProperty] private string status = "Open PDFs or load shop orders to begin.";
    [ObservableProperty] private string summary = "Select a printer and a file.";
    [ObservableProperty] private string price = "₹ —";
    [ObservableProperty] private string rateSource = "Example INR rates until a shop policy is loaded.";
    [ObservableProperty] private string diagnostic = "";
    [ObservableProperty] private bool sound = true;
    [ObservableProperty] private bool canPrint;
    [ObservableProperty] private bool editable = true;
    [ObservableProperty] private bool ready = true;
    public string Copies
    {
        get => copies; set
        {
            if (SetProperty(ref copies, value))
                Estimate();
        }
    }
    public string Range
    {
        get => range; set
        {
            if (SetProperty(ref range, value))
                Estimate();
        }
    }

    public Workspace(IPrinter printers, IDevModeService preferences, ISpoolerMonitor monitor, IQueueProfileStore profiles,
    ICapabilityParser parser, IPdfProcessor pdf, IOrderApiClient? api, Func<nint> owner, Func<string, bool> confirm,
    Infrastructure.Storage.RecoveryJournal? recoveryJournal = null)
    {
        journal = recoveryJournal ?? new();
        this.printers = printers;
        this.preferences = preferences;
        this.monitor = monitor;
        this.profiles = profiles;
        this.parser = parser;
        this.pdf = pdf;
        this.api = api;
        this.owner = owner;
        this.confirm = confirm;
        submission = new(pdf, pricing, printers);
        monitor.Alert += Alert;
    }

    private void Alert(QueueSnapshot snapshot) => dispatcher.InvokeAsync(() =>
    {
        if (snapshot.Error != null && statusCache.Probe(snapshot.Queue, null, out _) != null) return;
        if (Sound)
            System.Media.SystemSounds.Exclamation.Play();
        Status = $"{snapshot.Queue} · Check progress before recovery.";
    });
    private void Display(QueueSnapshot snapshot)
    {
        var value = statusCache.Probe(snapshot.Queue, snapshot.Error == null ? snapshot : null, out var stale);
        snapshots[snapshot.Queue] = value ?? snapshot;
        if (stale) staleQueues.Add(snapshot.Queue); else staleQueues.Remove(snapshot.Queue);
        if (Item != null && recoverySources.TryGetValue(Item, out var prior) && prior.Printer == snapshot.Queue)
            Estimate();
        UpdateActivity();
    }
    private void ShowProgress() => UpdateActivity();
    private void Watch()
    {
        watching?.Cancel();
        watching?.Dispose();
        watching = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var token = watching.Token;
        UpdateActivity();
        foreach (var queue in Queues)
            _ = monitor.WatchAsync(queue, policy.FirstPageSec, policy.PerPageSec,
            s => dispatcher.InvokeAsync(() => { if (!token.IsCancellationRequested) Display(s); }), token);
    }

    private void Guard(Action action)
    {
        try
        {
            action();
        }
        catch (Exception e) { Status = e.Message; }
    }
    [RelayCommand]
    private void Refresh() => Guard(() =>
    {
        var previous = Printer;
        var found = printers.List();
        Queues = listCache.Probe("queues", found.Length > 0 ? found : null, out var stale) ?? [];
        if (stale) Status = "Printer list is stale. Refresh to check again.";
        if (Queues.Any(q => q.Contains("(Copy ", StringComparison.OrdinalIgnoreCase)) ||
            previous != null && !Queues.Contains(previous))
            Status = "Printer name changed or a copy appeared. Verify the USB printer before choosing a queue.";
        Watch();
        if (previous != null && Queues.Contains(previous))
        {
            if (Printer == previous)
                Inspect();
            else
                Printer = previous;
        }
        else
            Printer = null;
        if (Queues.Length == 0)
            Status = "No installed queues found.";
    });

    private bool selectingRecovery;
    partial void OnPrinterChanged(string? value)
    {
        Inspect();
        if (!selectingRecovery && details != null && !staleDetails && Item is { } file &&
            frozen.TryGetValue(file, out var job) && job.Printer != value && CanRecover(file, job))
        {
            var move = RecoveryService.Plan(job, RecoveryAction.MoveToPrinter, printer: value);
            OpenRecoveryDraft(file, job, move.Changes);
        }
    }
    private void Inspect()
    {
        Calibration = [];
        details = null;
        profile = null;
        ShowProgress();
        Guard(() =>
        {
            if (Printer == null)
                return;
            QueueDetails? probe = null;
            try { probe = printers.Inspect(Printer); }
            catch (Exception e) { Status = e.Message; }
            var queue = capabilityCache.Probe(Printer, probe?.Capabilities.Papers.Length > 0 ? probe : null, out var stale);
            if (queue == null) throw new InvalidOperationException("Printer capabilities unavailable. Refresh printers.");
            if (stale) Status = "Using stale printer capabilities. Refresh before printing.";
            profile = profiles.Load(Printer);
            Calibration = queue.Capabilities.Papers.Select(p => new PaperCheck(p, profile.Filter(queue).Capabilities.Papers.Contains(p))).ToArray();
            ForceNoDriverScaling = profile.ForceNoDriverScaling == true;
            InvertDuplexEdge = profile.InvertDuplexEdge == true;
            details = profile.Filter(queue);
            staleDetails = stale;
        });
        BuildFields();
    }

    partial void OnOrderChanged(Order? value)
    {
        Item = value?.Items.FirstOrDefault();
        UpdateCards();
    }
    public bool HasFile => Item != null;
    partial void OnItemChanged(OrderItem? value)
    {
        OnPropertyChanged(nameof(HasFile));
        PrintLabel = value?.Locked == true ? "Unlock & print" : "Confirm and print";
        RefreshRateSource();
        changes = value == null ? new() : edits.GetValueOrDefault(value) ?? new();
        populating = true;
        Copies = changes.Copies?.ToString() ?? "";
        Range = changes.PageRange ?? "";
        populating = false;
        Status = value == null ? "Select a file." : states.GetValueOrDefault(value) ?? $"{value.FileName} · {value.Description}";
        BuildFields();
    }
    private void Change(OperatorOverrides updated)
    {
        if (!Editable)
            return;
        changes = updated;
        Estimate();
    }
    private static string Friendly(object value) => value switch
    {
        ColorMode.Bw => "B&W",
        Sides.OneSided => "Single-sided",
        Sides.TwoSidedLongEdge => "Duplex · long edge",
        Sides.TwoSidedShortEdge => "Duplex · short edge",
        Scaling.ActualSize => "Actual size",
        true => "Yes", false => "No",
        _ => value.ToString()!
    };

    private void BuildFields()
    {
        Fields = [];
        if (details != null && Item != null)
        {
            var c = details.Capabilities;
            if (!frozen.ContainsKey(Item) && editOrigins.TryGetValue(Item, out var origin) && origin.Printer != details.Name)
                RemapDraft(origin.Paper);
            IEnumerable<Choice> Native(params string[] names) => c.For(names).Select(x => new Choice(x.Label, x.Token));
            IEnumerable<Choice> Values<T>(IEnumerable<T> values) => values.Select(v => new Choice(Friendly(v!), v));
            Fields = [
            new("Paper size",c.Papers.Select(p=>new Choice(p.ToString(),p.Key)),changes.PaperSize,v=>Change(changes with {PaperSize=(string?)v})),
 new("Color",Values(c.Colors.Values),changes.ColorMode,v=>Change(changes with {ColorMode=(ColorMode?)v})),
 new("Sides / binding",Values(c.Bindings.Values.Append(Sides.OneSided)),changes.Binding,
 v=>Change(changes with {Binding=(Sides?)v,Duplex=v==null?null:(Sides)v!=Sides.OneSided})),
 new("Sheet orientation",Values(Enum.GetValues<Orientation>()),changes.Orientation,v=>Change(changes with {Orientation=(Orientation?)v})),
 new("Pages per sheet",Values(new[]{1,2,4}),changes.PagesPerSheet,v=>Change(changes with {PagesPerSheet=(int?)v})),
 new("Page order",Values(Enum.GetValues<PageOrder>()),changes.Order,v=>Change(changes with {Order=(PageOrder?)v})),
 new("Paper tray",Native("PageInputBin","JobInputBin"),changes.Tray,v=>Change(changes with {Tray=(string?)v})),
 new("Media type",Native("PageMediaType"),changes.PaperType,v=>Change(changes with {PaperType=(string?)v})),
 new("Print quality",Native("PageOutputQuality"),changes.Quality,v=>Change(changes with {Quality=(string?)v})),
 new("Scaling",Values(Enum.GetValues<Scaling>()),changes.Scaling,v=>Change(changes with {Scaling=(Scaling?)v})),
 new("Collation",Values(c.For("DocumentCollate","JobCollateAllDocuments").Select(x=>x.Token.EndsWith("}Collated")).Append(false)),
 changes.Collate,v=>Change(changes with {Collate=(bool?)v}))
            ];
        }
        Estimate();
    }

    private void Estimate()
    {
        if (populating)
            return;
        CanPrint = false;
        quote = null;
        Price = "₹ —";
        Editable = Item != null && !frozen.ContainsKey(Item) && !busy.Contains(Item) && !verified.Contains(Item)
            && (!recoverySources.TryGetValue(Item, out var prior) || CanRecover(Item, prior));
        Summary = "Select a printer and a file.";
        if (Item == null)
            return;
        if (frozen.TryGetValue(Item, out var job))
        {
            Summary = $"Frozen · {job.Printer} · {Friendly(job.Config.ColorMode)} · {Friendly(job.Config.Sides)}";
            Price = $"₹{job.Price.NewPrice:0.##}";
            return;
        }
        try
        {
            changes = changes with
            {
                Copies = string.IsNullOrWhiteSpace(Copies) ? null : int.Parse(Copies),
                PageRange = string.IsNullOrWhiteSpace(Range) ? null : Range
            };
            if (Editable)
            {
                edits[Item] = changes;
                if (details != null)
                    editOrigins[Item] = (details.Name, details.Capabilities.ResolvePaper(changes.PaperSize));
            }
            if (details == null || profile == null)
                return;
            if (!Editable || staleDetails)
            {
                Summary = staleDetails ? "Stale capabilities · refresh printers." : "File already confirmed.";
                return;
            }
            if (Item.Locked)
            {
                Summary = "Unlock to check pages and confirm the price.";
                Price = "₹ Pending";
                CanPrint = true;
                return;
            }
            var c = ConfigPrecedenceResolver.Resolve(details, profile, Item, changes);
            if (!initial.TryGetValue(Item, out var before))
                initial[Item] = before = Item.QuotedPrice ?? pricing.Original(Item, policy).NewPrice;
            quote = pricing.Estimate(c, policy, before);
            Summary = $"{c.Paper.DisplayName} · {Friendly(c.ColorMode)} · {Friendly(c.Sides)} · {c.Orientation}\n" +
            $"{c.Pages.Length} pages · {c.PagesPerSheet}-up · {quote.ImpressionsPerCopy} impressions × {c.Copies} · {quote.TotalSheets} sheets";
            Price = $"₹{quote.OldPrice:0.##}  →  ₹{quote.NewPrice:0.##}";
            CanPrint = true;
        }
        catch (Exception ex) { Summary = ex.Message; }
    }
}
