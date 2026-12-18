using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using PrintFlow.Infrastructure.Storage;
using Xunit;
namespace PrintFlow.Tests;

public class WorkflowTests
{
    private static PrinterCapabilities Parse(string file = "global")
    {
        using var stream = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", file + ".xml"));
        return new PrintCapabilitiesXmlParser().Parse(stream);
    }
    private static QueueDetails Queue() => new("q", Parse(), new(ColorMode.Bw, false, 1, "ISOA4"));
    private static readonly QueueProfile Profile = new("q", new(Copies: 2));
    private static readonly OrderItem FileItem = new("f", "sample.pdf", new(ColorMode.Color, true, 3, "A4", "ALL", 2, Orientation.Auto), [1], 10, Orientation.Portrait);
    private static readonly ShopPolicy Policy = new([new(ColorMode.Color, true, "A4", null, 2)]);
    private static EffectiveConfig Config() => ConfigPrecedenceResolver.Resolve(Queue(), Profile, FileItem, new());

    [Theory]
    [InlineData("global", "Grayscale", "JobCollateAllDocuments", "JobInputBin")]
    [InlineData("alternate", "Monochrome", "DocumentCollate", "PageInputBin")]
    public void VendorAliasesAndConstraints(string file, string bw, string collate, string bin)
    {
        var caps = Parse(file);
        Assert.Equal(2, caps.Colors.Count);
        Assert.EndsWith("}" + bw, Assert.Single(caps.Colors, x => x.Value == ColorMode.Bw).Key);
        Assert.Equal(2, caps.For(collate).Count());
        Assert.Equal("{urn:example:printer}Tray1", Assert.Single(caps.For(bin)).Token);
        Assert.Equal(3, caps.Options.Count(x => x.Constraint != null));
    }

    [Fact]
    public void LegalMediaRetainNativeIdentity()
    {
        var p = Parse().Papers;
        Assert.Equal(("IndianLegal", 215000, 345000), (p[0].Id, p[0].WidthMicrons, p[0].HeightMicrons));
        Assert.Equal(("NorthAmericaLegal", 215900, 355600), (p[1].Id, p[1].WidthMicrons, p[1].HeightMicrons));
        Assert.Equal(p[0], Parse("alternate").Papers[0]);
        Assert.NotEqual(p[0].NamespaceUri, p[1].NamespaceUri);
    }

    [Fact]
    public void LayerPrecedence()
    {
        var empty = FileItem with
        {
            Request = new()
        };
        Assert.Equal(1, ConfigPrecedenceResolver.Resolve(Queue(), new("q", new()), empty, new()).Copies);
        Assert.Equal(2, ConfigPrecedenceResolver.Resolve(Queue(), Profile, empty, new()).Copies);
        Assert.Equal(3, Config().Copies);
        Assert.Equal(4, ConfigPrecedenceResolver.Resolve(Queue(), Profile, FileItem, new(Copies: 4)).Copies);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void QueueSwitchBlocksDowngrade(bool mono)
    {
        var c = Parse();
        var limited = mono ? c with
        {
            Colors = c.Colors.Where(x => x.Value == ColorMode.Bw).ToImmutableDictionary()
        } :
        c with
        {
            Bindings = c.Bindings.Where(x => x.Value == Sides.OneSided).ToImmutableDictionary()
        };
        Assert.Throws<InvalidOperationException>(() => ConfigPrecedenceResolver.Resolve(new("limited", limited, new()), new("limited", new()), FileItem, new()));
    }

    [Fact]
    public void RejectsConstrainedTray() => Assert.Throws<InvalidOperationException>(() =>
    ConfigPrecedenceResolver.Resolve(Queue(), Profile, FileItem, new(Tray: "{urn:example:printer}Tray2")));

    [Theory]
    [InlineData(1, Orientation.Portrait, Sides.TwoSidedLongEdge)]
    [InlineData(2, Orientation.Landscape, Sides.TwoSidedShortEdge)]
    [InlineData(4, Orientation.Portrait, Sides.TwoSidedLongEdge)]
    public void BindingUsesOutputSheet(int n, Orientation expected, Sides binding)
    {
        var c = ConfigPrecedenceResolver.Resolve(Queue(), Profile, FileItem, new(PagesPerSheet: n));
        Assert.Equal(expected, c.Orientation);
        Assert.Equal(binding, c.Sides);
    }

    [Theory]
    [InlineData("2-1")]
    [InlineData("1,1")]
    [InlineData("0")]
    [InlineData("11")]
    public void BadPages(string range) => Assert.Throws<ArgumentException>(() => ConfigPrecedenceResolver.SelectPages(range, 10));

    [Fact]
    public void PerCopyRoundingAndPriceDelta()
    {
        var price = new PricingEstimator().Estimate(Config(), Policy, 12);
        Assert.Equal((5, 3, 9), (price.ImpressionsPerCopy, price.SheetsPerCopy, price.TotalSheets));
        Assert.Equal((12m, 18m, 6m), (price.OldPrice, price.NewPrice, price.Delta));
        var premium = new PrintRate(ColorMode.Color, true, "A4", "Gloss", 4);
        Assert.Equal(36, new PricingEstimator().Estimate(Config() with
        {
            PaperType = "Gloss"
        }, new(Policy.Rates.Add(premium))).NewPrice);
    }

    private sealed class Device : IPrinter
    {
        public int Attempts;
        public string[] List() => ["q"];
        public QueueDetails Inspect(string printer) => Queue();
        public void Submit(PrintJobRecord frozen, QueueDetails snapshot, Action validated)
        {
            Attempts++;
            throw new TimeoutException();
        }
    }

    private static OrderItem Original()
    {
        using var doc = new PdfDocument();
        for (int i = 0; i < 10; i++)
            doc.AddPage();
        using var bytes = new MemoryStream();
        doc.Save(bytes, false);
        return new PdfProcessor().Load("file.pdf", [.. bytes.ToArray()], FileItem.Request);
    }

    [Fact]
    public void RealPdfRegeneratesFromOriginal()
    {
        var pdf = new PdfProcessor();
        var item = Original();
        var result = pdf.Process(item, Config());
        using var reopened = PdfReader.Open(new MemoryStream(result.Bytes.ToArray()), PdfDocumentOpenMode.Import);
        Assert.Equal(5, reopened.PageCount);
        Assert.True(reopened.Pages[0].Width.Point > reopened.Pages[0].Height.Point);
        Assert.Equal(new DriverTransform(Orientation.Landscape), result.Ticket);
        Assert.Equal(10, pdf.Process(item, ConfigPrecedenceResolver.Resolve(Queue(), Profile, item, new(PagesPerSheet: 1))).Impressions);
    }

    [Fact]
    public void FrozenReceiptCannotBeSentTwiceAfterTimeout()
    {
        var device = new Device();
        var service = new JobSubmissionService(new PdfProcessor(), new PricingEstimator(), device);
        var item = Original();
        var changes = new OperatorOverrides();
        var price = new PricingEstimator().Estimate(Config(), Policy, 12);
        var id = Guid.NewGuid();
        Assert.Throws<InvalidOperationException>(() => service.Confirm(id, Queue(), Profile, item, changes, Policy, price with { NewPrice = 19 }));
        var job = service.Confirm(id, Queue(), Profile, item, changes, Policy, price);
        changes = changes with
        {
            Copies = 7
        };
        Assert.Null(job.Overrides.Copies);
        Assert.Equal(3, job.Config.Copies);
        Assert.Equal("q", job.Printer);
        Assert.Equal(18, job.Price.NewPrice);
        Assert.False(job.Pdf.Bytes.IsEmpty);
        Assert.Throws<TimeoutException>(() => service.Submit(id));
        Assert.Throws<InvalidOperationException>(() => service.Submit(id));
        Assert.Equal(1, device.Attempts);
        Assert.Equal("8,9,10", RecoveryService.Plan(job, RecoveryAction.ReprintFromPage, 8).Changes.PageRange);
        Assert.Equal("other", RecoveryService.Plan(job, RecoveryAction.MoveToPrinter, printer: "other").Printer);
    }

    [Fact]
    public void ImposedPdfRasterizesInMemory()
    {
        var item = Original();
        var c = Config();
        var pdf = new PdfProcessor().Process(item, c);
        var job = new PrintJobRecord(Guid.NewGuid(), item.FileKey, item.Request, new(), c, new PricingEstimator().Estimate(c, Policy), "q", pdf, DateTimeOffset.UtcNow);
        using var pages = new PdfPaginator(job);
        using var page = pages.GetPage(0);
        Assert.True(page.Size.Width > page.Size.Height);
        Assert.Equal(5, pages.PageCount);
    }

    [Fact]
    public void ProfileIsSparseAndIsolated()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var store = new JsonQueueProfileStore(dir.FullName);
            var profile = new QueueProfile(@"\\server\queue", new(Copies: 2));
            store.Save(profile);
            Assert.Equal(profile, store.Load(profile.Queue));
            Assert.Null(store.Load("other").Settings.Copies);
            Assert.DoesNotContain("colorMode", File.ReadAllText(Assert.Single(dir.GetFiles()).FullName));
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(0, PrinterState.Idle)]
    [InlineData(1, PrinterState.Paused)]
    [InlineData(2, PrinterState.NeedsAttention)]
    [InlineData(128, PrinterState.Offline)]
    [InlineData(1024, PrinterState.Running)]
    public void QueueFlags(int mask, PrinterState state) => Assert.Equal(state, Win32SpoolerMonitor.Map((uint)mask, []));

    [Theory]
    [InlineData(2 | 128, PrinterState.NeedsAttention)]
    [InlineData(32 | 16, PrinterState.Offline)]
    [InlineData(1 | 8, PrinterState.Paused)]
    [InlineData(0, PrinterState.Running)]
    [InlineData(4096, PrinterState.Idle)]
    public void JobFaultsTakePriorityOverCompletion(int mask, PrinterState state)
    {
        Assert.Equal(state, Win32SpoolerMonitor.Map(0, [new JobProgress(1, "fixture", (uint)mask, 0, false)]));
    }
}
