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
        foreach (var file in incoming.Items)
            studentItems[file] = (incoming.OrderId, file.FileKey);
        Orders.Add(incoming);
        Order ??= incoming;
        Status = $"Received student order {incoming.TokenId}.";
    }

    private bool Report(OrderItem file, string state, decimal? amount = null)
    {
        if (!studentItems.TryGetValue(file, out var source)) return true;
        try
        {
            StudentStatusChanged?.Invoke(source.Id, source.Key, state, amount);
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
    [ObservableProperty] private string[] indicators = [];
    [ObservableProperty] private ChoiceField[] fields = [];
    [ObservableProperty] private string status = "Open PDFs or load shop orders to begin.";
    [ObservableProperty] private string summary = "Select a printer and a file.";
    [ObservableProperty] private string price = "₹ —";
    [ObservableProperty] private string rateSource = "Example INR rates until a shop policy is loaded.";
    [ObservableProperty] private string diagnostic = "";
    [ObservableProperty] private string progress = "";
    [ObservableProperty] private string fromPage = "1";
    [ObservableProperty] private bool sound = true;
    [ObservableProperty] private bool canPrint;
    [ObservableProperty] private bool canRecover;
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
    ICapabilityParser parser, IPdfProcessor pdf, IOrderApiClient? api, Func<nint> owner, Func<string, bool> confirm)
    {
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
        if (Sound)
            System.Media.SystemSounds.Exclamation.Play();
        Status = $"{snapshot.Queue} · {snapshot.State}. Check progress before recovery.";
    });
    private void Display(QueueSnapshot snapshot)
    {
        snapshots[snapshot.Queue] = snapshot;
        Indicators = Queues.Select(q => $"{q}   ·   {(snapshots.TryGetValue(q, out var s) ? s.State.ToString() : "Checking")}").ToArray();
        ShowProgress();
    }
    private void ShowProgress()
    {
        Progress = Printer != null && snapshots.TryGetValue(Printer, out var s) ? s.Error ??
        (s.Jobs.Length == 0 ? "No visible spooler jobs." : string.Join("\n", s.Jobs.Select(j =>
        $"#{j.Id}   {j.PagesPrinted} pages   0x{j.Status:X}   {(j.Stuck ? "STALLED" : "")} {j.Document}"))) : "";
    }
    private void Watch()
    {
        watching?.Cancel();
        watching?.Dispose();
        watching = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var token = watching.Token;
        snapshots.Clear();
        Indicators = Queues.Select(q => q + "   ·   Checking").ToArray();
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
        Queues = printers.List();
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

    partial void OnPrinterChanged(string? value) => Inspect();
    private void Inspect()
    {
        details = null;
        profile = null;
        ShowProgress();
        Guard(() =>
        {
            if (Printer == null)
                return;
            var queue = printers.Inspect(Printer);
            profile = profiles.Load(Printer);
            details = queue;
        });
        BuildFields();
    }

    partial void OnOrderChanged(Order? value) => Item = value?.Items.FirstOrDefault();
    partial void OnItemChanged(OrderItem? value)
    {
        RefreshRateSource();
        changes = value == null ? new() : edits.GetValueOrDefault(value) ?? new();
        populating = true;
        Copies = changes.Copies?.ToString() ?? "";
        Range = changes.PageRange ?? "";
        populating = false;
        Status = value == null ? "Select a file." : states.GetValueOrDefault(value) ?? $"{value.FileName} · {value.PageCount} pages";
        BuildFields();
    }
    private void Change(OperatorOverrides updated)
    {
        if (!Editable)
            return;
        changes = updated;
        Estimate();
    }
    private void BuildFields()
    {
        Fields = [];
        if (details != null && Item != null)
        {
            var c = details.Capabilities;
            IEnumerable<Choice> Native(params string[] names) => c.For(names).Select(x => new Choice(x.Label, x.Token));
            IEnumerable<Choice> Values<T>(IEnumerable<T> values) => values.Select(v => new Choice(v!.ToString()!, v));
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
        CanRecover = Item != null && frozen.ContainsKey(Item) && states.GetValueOrDefault(Item) != "Done";
        Editable = Item != null && !frozen.ContainsKey(Item);
        Summary = "Select a printer and a file.";
        if (Item == null)
            return;
        if (frozen.TryGetValue(Item, out var job))
        {
            Summary = $"Frozen · {job.Printer} · {job.Config.ColorMode} · {job.Config.Sides} · {job.Id:N}";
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
            edits[Item] = changes;
            if (details == null || profile == null)
                return;
            var c = ConfigPrecedenceResolver.Resolve(details, profile, Item, changes);
            if (!initial.TryGetValue(Item, out var before))
                initial[Item] = before = Item.QuotedPrice ?? pricing.Original(Item, policy).NewPrice;
            quote = pricing.Estimate(c, policy, before);
            Summary = $"{c.Paper.DisplayName} · {c.ColorMode} · {c.Sides} · {c.Orientation}\n" +
            $"{c.Pages.Length} pages · {c.PagesPerSheet}-up · {quote.ImpressionsPerCopy} impressions × {c.Copies} · {quote.TotalSheets} sheets";
            Price = $"₹{quote.OldPrice:0.##}  →  ₹{quote.NewPrice:0.##}";
            CanPrint = true;
        }
        catch (Exception ex) { Summary = ex.Message; }
    }
}
