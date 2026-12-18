using System.Printing;
using System.Text;
using System.Xml.Linq;
using PrintFlow.Desktop;
using PrintFlow.Infrastructure.Storage;
using Xunit;
using static PrintFlow.Infrastructure.Printing.PrintCapabilitiesXmlParser;

namespace PrintFlow.Tests;

public sealed class PrinterSwitchTests
{
    private static PrinterCapabilities Parse(string fixture, Func<string, string>? edit = null)
    {
        var xml = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture + ".xml"));
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(edit?.Invoke(xml) ?? xml));
        return new PrintCapabilitiesXmlParser().Parse(stream);
    }

    private static readonly OrderItem FileItem = new("k", "notes.pdf",
        new(ColorMode.Bw, true, 1, "IndianLegal", "ALL", 1, Orientation.Portrait), [1], 4, Orientation.Portrait, 4);

    [Fact]
    public void TicketIncludesNativeOptionWithScoredProperties()
    {
        var caps = Parse("global", xml => xml.Replace("ns0000:IndianLegal", "ns0000:CustomStock")
            .Replace("215000", "214250").Replace("345000", "347000"));
        var config = ConfigPrecedenceResolver.Resolve(new("A", caps, new()), new("A", new()), FileItem, new());
        var delta = TicketSettings.BuildDelta(new PrintTicket(), caps, config, out var expected);
        using var stream = delta.GetXmlStream();
        var xml = XDocument.Load(stream);
        var paper = xml.Descendants(Framework + "Feature").Single(f => Local(Name(f)) == "PageMediaSize")
            .Element(Framework + "Option")!;
        Assert.Equal("{urn:example:printer}CustomStock", Name(paper));
        var dimensions = paper.Elements(Framework + "ScoredProperty")
            .ToDictionary(e => Name(e), e => e.Element(Framework + "Value")!.Value);
        Assert.Equal("214250", dimensions[$"{{{Keywords}}}MediaSizeWidth"]);
        Assert.Equal("347000", dimensions[$"{{{Keywords}}}MediaSizeHeight"]);
        Assert.Equal($"{{{Keywords}}}Grayscale", expected[$"{{{Keywords}}}PageOutputColor"]);
        Assert.Equal("IndianLegal", config.Paper.StudentId);
    }

    [Fact]
    public void StandardNamesAndDimensionsAreIndependentOfDisplayLabels()
    {
        Assert.Equal("A4 210 × 297 mm", new PaperSizeSpec("ISOA4", "ns", "A4 (210 x 297 mm)", 210000, 297000).ToString());
        Assert.Equal("NorthAmericaLegal", new PaperSizeSpec("Custom", "ns", "", 214000, 354000).StudentId);
        Assert.Null(new PaperSizeSpec("Custom", "ns", "", 215000, 347001).StudentId);
        Assert.Equal("IndianLegal", new PaperSizeSpec("IndianLegal", "ns", "", 211000, 341000).StudentId);
        Assert.Equal("NorthAmericaLegal", new PaperSizeSpec("IndianLegal", "ns", "", 215900, 355600).StudentId);
    }

    [Fact]
    public void SubstitutionMessagesOnlyUseLocalNames()
    {
        var field = $"{{{Keywords}}}PageOutputColor";
        var error = Assert.Throws<InvalidOperationException>(() => TicketSettings.CheckSubstitutions(
            new Dictionary<string, string> { [field] = $"{{{Keywords}}}Monochrome" },
            new Dictionary<string, string> { [field] = "{urn:custom}Color" }, null, 1, new PrintTicket()));
        Assert.Contains("PageOutputColor: Monochrome → Color", error.Message);
        Assert.DoesNotContain("{", error.Message);
    }

    [Fact]
    public void MissingColorRequiresAnUnambiguousFixedMonochromeCapability()
    {
        var caps = Parse("alternate");
        var mono = caps.For("PageOutputColor").Single(o => Local(o.Token) == "Monochrome");
        var fixedCaps = caps with { Options = [mono], Colors = caps.Colors.RemoveRange(caps.Colors.Keys.Where(k => k != mono.Token)) };
        var expected = new Dictionary<string, string> { [mono.Feature] = mono.Token };
        var actual = new Dictionary<string, string>();
        Assert.Null(TicketSettings.MissingFixedMono(caps, expected, actual));
        Assert.Equal(mono, TicketSettings.MissingFixedMono(fixedCaps, expected, actual));
        actual[mono.Feature] = $"{{{Keywords}}}Color";
        Assert.Null(TicketSettings.MissingFixedMono(fixedCaps, expected, actual));
        actual.Clear();
        expected[mono.Feature] = $"{{{Keywords}}}Color";
        Assert.Null(TicketSettings.MissingFixedMono(fixedCaps, expected, actual));
    }

    private sealed class Device : IPrinter
    {
        public int Queries;
        public PrinterCapabilities? SubmittedCaps;
        public List<PrintJobRecord> Attempts { get; } = [];
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new();
        public string[] List() => ["A", "B"];
        public QueueDetails Inspect(string name)
        {
            Interlocked.Increment(ref Queries);
            if (name == "A") return new(name, Parse("global"), new(Tray: "{urn:example:printer}Tray1"));
            var caps = Parse("alternate", xml => xml.Replace("urn:example:printer", "urn:second"));
            return new(name, caps with { Papers = [.. caps.Papers.Where(p => p.Id != "IndianLegal")] }, new());
        }
        public void Submit(PrintJobRecord job, QueueDetails snapshot, Action validated)
        {
            SubmittedCaps = snapshot.Capabilities;
            Attempts.Add(job);
            if (job.Printer == "A")
            {
                Started.SetResult();
                Release.Wait(TimeSpan.FromSeconds(10));
                throw new InvalidOperationException("Submission blocked.");
            }
        }
    }

    private sealed class LiveStub : ILivePrinterStatusProvider
    {
        public string Label => "Live IPP";
        public LiveJobState? State { get; set; }
        public bool Offline { get; set; }
        public Task<IReadOnlyList<LivePrinterStatus>> QueryAsync(QueueDetails printer,
            IReadOnlyCollection<Guid> attempts, CancellationToken cancellation) =>
            Offline ? throw new TimeoutException() :
            Task.FromResult<IReadOnlyList<LivePrinterStatus>>(State is { } state
                ? [new(Assert.Single(attempts), state)] : []);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PickupRequiresEveryFileToBeVerified(bool automatic)
    {
        var root = Directory.CreateTempSubdirectory("Pickup-");
        var device = new Device();
        using var gate = device.Release;
        try
        {
            var live = new LiveStub();
            using var vm = new Workspace(device, new NativeDevModeService(), new Win32SpoolerMonitor(),
                new JsonQueueProfileStore(root.FullName), new PrintCapabilitiesXmlParser(), new Processor(),
                null, () => 0, _ => true, storageRoot: root.FullName, liveProvider: live);
            vm.StudentStatusChanged += (_, _, _, _) => { };
            vm.Sound = false;
            await vm.LoadDriversCommand.ExecuteAsync(null);
            vm.Printer = "B";
            var first = FileItem with { Request = FileItem.Request with { PaperSize = "A4" } };
            var second = first with { FileKey = "other", FileName = "second.pdf" };
            vm.Receive(new("id", "#001", [first, second]));
            string State() => Assert.Single(vm.Cards).State;
            Assert.Equal("New", State());
            Assert.True(vm.CanPrint, vm.Summary);
            await vm.PrintCommand.ExecuteAsync(null);
            await vm.RefreshLiveStatusAsync("B");
            Assert.Equal("Sent", vm.Files[0].State);
            Assert.Contains("verify the output", Assert.Single(vm.Recovery).Reason);
            Assert.Equal("Printing", State());
            vm.Recover(Assert.Single(vm.Recovery), "MarkDone", "", null);
            Assert.Equal("Done", vm.Files[0].State);
            Assert.Equal("Printing", State());
            vm.Item = second;
            vm.Printer = "A";
            gate.Set();
            await vm.PrintCommand.ExecuteAsync(null);
            Assert.Equal("Needs attention", State());
            Assert.Equal("Needs attention", vm.Files[1].State);
            vm.Printer = "B";
            await vm.PrintCommand.ExecuteAsync(null);
            Assert.Equal("Printing", State());
            vm.PickupAction(vm.Order!, "Received");
            Assert.Equal("Printing", State());
            if (automatic)
            {
                live.State = LiveJobState.Processing;
                await vm.RefreshLiveStatusAsync("B");
                Assert.Contains(vm.Indicators, i => i.Monitor == "Live IPP");
                Assert.Empty(vm.Recovery);
                live.Offline = true;
                await vm.RefreshLiveStatusAsync("B");
                Assert.Equal("Sent", vm.Files[1].State);
                Assert.Single(vm.Recovery);
                Assert.All(vm.Indicators, i => Assert.Equal("Spooler", i.Monitor));
                live.Offline = false;
                live.State = LiveJobState.Completed;
                await vm.RefreshLiveStatusAsync("B");
            }
            else vm.Recover(Assert.Single(vm.Recovery), "MarkDone", "", null);
            Assert.All(vm.Files, f => Assert.Equal("Done", f.State));
            Assert.Empty(vm.Recovery);
            Assert.Equal("Ready", State());
            vm.PickupAction(vm.Order!, "Received");
            Assert.Equal("Done", State());
        }
        finally { root.Delete(true); }
    }

    private sealed class Processor : IPdfProcessor
    {
        public OrderItem Load(string name, ImmutableArray<byte> original, StudentRequest request) => throw new NotSupportedException();
        public ProcessedPdf Process(OrderItem item, EffectiveConfig config) =>
            new([1], config.Pages.Length, new(config.Orientation));
    }

    [Theory]
    [InlineData("Dropdown")]
    [InlineData("DeclinePaper")]
    [InlineData("MoveToPrinter")]
    [InlineData("ReprintFromPage")]
    public async Task BlockedJobCanSwitchAndFreezeANewAttempt(string action)
    {
        var root = Directory.CreateTempSubdirectory("Switch-");
        var device = new Device();
        using var gate = device.Release;
        try
        {
            var prompts = new List<string>();
            using var vm = new Workspace(device, new NativeDevModeService(), new Win32SpoolerMonitor(),
                new JsonQueueProfileStore(root.FullName), new PrintCapabilitiesXmlParser(), new Processor(), null,
                () => 0, message => { prompts.Add(message); return action != "DeclinePaper" || !message.Contains("unavailable on B"); }, new RecoveryJournal(root.FullName));
            vm.StudentStatusChanged += (_, _, _, _) => { };
            vm.Sound = false;
            await vm.LoadDriversCommand.ExecuteAsync(null);
            vm.Printer = "A";
            vm.Receive(new("id", "#001", [FileItem]));
            var first = vm.PrintCommand.ExecuteAsync(null);
            await device.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("Validating…", vm.PrintLabel);
            vm.Printer = "B";
            Assert.False(vm.CanPrint);
            vm.Printer = "A";
            gate.Set();
            await first;
            Assert.Equal("Confirm and print", vm.PrintLabel);
            var card = Assert.Single(vm.Recovery);
            Assert.Contains("Submission blocked", card.Reason);
            if (action is "MoveToPrinter" or "ReprintFromPage") vm.Recover(card, action, "3", "B");
            if (action != "MoveToPrinter") vm.Printer = "B";
            Assert.Equal("B", vm.Printer);
            Assert.Contains(prompts, p => p.Contains("unavailable on B"));
            if (action == "DeclinePaper")
            {
                Assert.False(vm.CanPrint);
                Assert.Single(device.Attempts);
                var size = vm.Fields.Single(x => x.Label == "Paper size");
                size.Selection = size.Choices.Single(x => x.Value as string == $"{{{Keywords}}}NorthAmericaLegal");
            }
            Assert.True(vm.CanPrint, vm.Summary);
            Assert.Single(device.Attempts);
            Assert.Same(FileItem.Request, vm.Item!.Request);
            Assert.Equal("IndianLegal", vm.Item.Request.PaperSize);
            vm.Copies = "3";
            Assert.Contains(action == "ReprintFromPage" ? "₹6" : "₹12", vm.Price);
            await vm.PrintCommand.ExecuteAsync(null);
            Assert.Equal(2, device.Attempts.Count);
            var second = device.Attempts[1];
            Assert.NotEqual(device.Attempts[0].Id, second.Id);
            Assert.Equal(action == "DeclinePaper" ? "NorthAmericaLegal" : "ISOA4", second.Config.Paper.Id);
            Assert.Equal("{urn:second}Tray1", second.Config.Tray);
            Assert.Equal(4m, second.Price.OldPrice);
            Assert.Equal(action == "ReprintFromPage" ? 6m : 12m, second.Price.NewPrice);
            Assert.Equal(2, device.Queries);
            TicketSettings.BuildDelta(new PrintTicket(), device.SubmittedCaps!, second.Config, out var tokens);
            Assert.Equal($"{{{Keywords}}}Monochrome", tokens[$"{{{Keywords}}}PageOutputColor"]);
            Assert.Contains($"{{{Keywords}}}DocumentCollate", tokens.Keys);
            Assert.Equal("{urn:second}Tray1", tokens[$"{{{Keywords}}}PageInputBin"]);
        }
        finally { gate.Set(); root.Delete(true); }
    }
}
