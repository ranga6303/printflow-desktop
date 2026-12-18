using System.Net;
using System.Net.Http;
using System.Printing;
using PrintFlow.Infrastructure.Api;
using Xunit;
using Xunit.Abstractions;
namespace PrintFlow.Tests;

public sealed class BoundaryTests(ITestOutputHelper log)
{
    private static Task OnSta(Action check)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                check();
                done.SetResult();
            }
            catch (Exception ex) { done.SetException(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    [Fact]
    public Task ConsoleLoadsWithoutDispatch() => OnSta(() =>
    {
        var window = new PrintFlow.Desktop.MainWindow();
        var vm = Assert.IsType<PrintFlow.Desktop.Workspace>(window.DataContext);
        vm.Sound = false;
        vm.Receive(new("test", "#104", [new("key", "Admission form.pdf",
            new(ColorMode.Bw, true, 2, "A4", "ALL", 1, Domain.Enums.Orientation.Auto), [], 4, Domain.Enums.Orientation.Portrait, 8)], "Ravi"));
        vm.Indicators = [new("Front desk  ·  Idle", "#058467"), new("Library  ·  Printing", "#2869C2")];
        if (Environment.GetEnvironmentVariable("PRINTFLOW_RENDER") != null &&
            Environment.GetEnvironmentVariable("PRINTFLOW_TEST_QUEUE") is { } queue)
        {
            var context = SynchronizationContext.Current;
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
            try
            {
                var frame = new System.Windows.Threading.DispatcherFrame();
                var button = Assert.IsType<System.Windows.Controls.Button>(window.FindName("LoadDriversButton"));
                dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                Assert.Same(vm.LoadDriversCommand, button.Command);
                var loading = vm.LoadDriversCommand.ExecuteAsync(null);
                Assert.False(button.IsEnabled);
                loading.GetAwaiter().OnCompleted(() => frame.Continue = false);
                System.Windows.Threading.Dispatcher.PushFrame(frame);
                loading.GetAwaiter().GetResult();
                dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                Assert.False(vm.LoadingDrivers);
                Assert.True(button.IsEnabled);
                Assert.Contains(queue, vm.Queues);
                vm.Printer = queue;
                Assert.NotEmpty(vm.Calibration);
            }
            finally { SynchronizationContext.SetSynchronizationContext(context); }
        }
        vm.ServerStatus = "Student API online · http://localhost:5050";
        var panel = (System.Windows.FrameworkElement)window.Content;
        var size = new System.Windows.Size(1340, 790);
        panel.Measure(size);
        panel.Arrange(new System.Windows.Rect(size));
        panel.UpdateLayout();
        Assert.Equal("Ravi · #104", vm.Cards.Single().Order.Label);
        if (Environment.GetEnvironmentVariable("PRINTFLOW_RENDER") is { } render)
        {
            void Capture(string path)
            {
                panel.UpdateLayout();
                var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(1340, 790, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                bitmap.Render(panel);
                var png = new System.Windows.Media.Imaging.PngBitmapEncoder();
                png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                using var output = File.Create(path);
                png.Save(output);
            }
            Capture(render);
            vm.SavedForms = [new(Guid.NewGuid(), "School admission", 4, DateTimeOffset.Now, "Admission form.pdf")];
            vm.Tab = 1;
            Capture(Path.ChangeExtension(render, "forms.png"));
            vm.Tab = 0;
            vm.Order = new("form", "#105", [vm.Orders.Single().Items.Single() with
                { Source = "FORM", FormTitle = "School admission" }]);
            vm.Orders.Insert(0, vm.Order);
            vm.Search = "#105";
            Capture(Path.ChangeExtension(render, "draft.png"));
        }
        window.Close();
    });

    [Fact]
    public Task DriverSubstitutionsReportEveryDifference() => OnSta(() =>
    {
        var expected = new Dictionary<string, string>
        {
            ["PageOutputColor"] = "Color", ["DocumentDuplex"] = "TwoSidedLongEdge", ["PageMediaSize"] = "ISOA4"
        };
        var actual = new Dictionary<string, string> { ["PageOutputColor"] = "Grayscale", ["PageMediaSize"] = "ISOA4" };
        var result = new PrintTicket
        {
            PageOrientation = PageOrientation.Landscape, CopyCount = 2, PagesPerSheet = 4, PageScalingFactor = 85
        };
        var error = Assert.Throws<InvalidOperationException>(() =>
            TicketSettings.CheckSubstitutions(expected, actual, PageOrientation.Portrait, 3, result));
        Assert.Contains("PageOutputColor: Color → Grayscale", error.Message);
        Assert.Contains("DocumentDuplex: TwoSidedLongEdge → (missing)", error.Message);
        Assert.DoesNotContain("PageMediaSize", error.Message);
        Assert.Contains("PageOrientation: Portrait → Landscape", error.Message);
        Assert.Contains("CopyCount: 3 → 2", error.Message);
        Assert.Contains("PagesPerSheet: 1 → 4", error.Message);
        Assert.Contains("PageScalingFactor: 100 → 85", error.Message);

        TicketSettings.CheckSubstitutions(expected, expected, null, 1, new PrintTicket());
    });

    [Fact]
    public Task PreviewRendersWithoutPrinterDispatch() => OnSta(() =>
    {
        using var input = new PdfSharp.Pdf.PdfDocument();
        input.AddPage();
        using var data = new MemoryStream();
        input.Save(data, false);
        var pdf = new PdfProcessor();
        var source = pdf.Load("preview.pdf", [.. data.ToArray()],
            new(ColorMode.Bw, false, 1, "A4", "ALL", 1, Orientation.Auto));
        using var xml = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", "global.xml"));
        var queue = new QueueDetails("preview", new PrintCapabilitiesXmlParser().Parse(xml), new());
        var config = ConfigPrecedenceResolver.Resolve(queue, new("preview", new()), source, new());
        using var paginator = new PdfPaginator(config, pdf.Process(source, config));
        using var page = paginator.GetPage(0);
        Assert.NotNull(page.Visual);
        Assert.Equal(1, paginator.PageCount);
    });

    [Fact]
    public async Task ShopRoutesAndRates()
    {
        using var http = new HttpClient(new RouteHandler()) { BaseAddress = new Uri("https://example.invalid/") };
        var client = new SpringBootOrderApiClient(http, new PdfProcessor());
        Assert.Empty(await client.Orders("a b", default));
        var policy = await client.Policy("a b", default);
        Assert.Equal(ColorMode.Color, policy.Rates.Single().ColorMode);
        Assert.True(policy.Rates.Single().Duplex);
        await client.Status("abc", "READY", default);
    }

    private sealed class RouteHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            string result = (request.Method.Method, request.RequestUri!.AbsolutePath) switch
            {
                ("GET", "/api/shops/a%20b/orders") => "[]",
                ("GET", "/api/shops/a%20b/policy") => """
                    {"rates":[{"colorMode":"COLOR","sides":"DUPLEX","paperSizeId":"A4","pricePerSheet":8}]}
                    """,
                ("POST", "/api/orders/abc/status") => "{}",
                _ => throw new InvalidOperationException("Unexpected endpoint.")
            };
            if (request.Method == HttpMethod.Post)
                Assert.Equal("""{"status":"READY"}""", await request.Content!.ReadAsStringAsync(token));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(result) };
        }
    }

    public sealed class LiveFactAttribute : FactAttribute
    {
        public LiveFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PRINTFLOW_TEST_QUEUE")))
                Skip = "Set PRINTFLOW_TEST_QUEUE to inspect an installed A4 queue.";
        }
    }

    [LiveFact]
    public async Task QueueDiagnostics()
    {
        var name = Environment.GetEnvironmentVariable("PRINTFLOW_TEST_QUEUE")!;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var first = new TaskCompletionSource<QueueSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var poll = new Win32SpoolerMonitor().WatchAsync(name, 60, 30, s => first.TrySetResult(s), stop.Token);
        var snapshot = await first.Task.WaitAsync(stop.Token);
        stop.Cancel();
        try
        {
            await poll;
        }
        catch (OperationCanceledException) { }
        Assert.Null(snapshot.Error);
        log.WriteLine($"{snapshot.Queue} {snapshot.State}");
        await OnSta(() =>
        {
            var provider = new WindowsPrinter(new PrintCapabilitiesXmlParser());
            Assert.Contains(name, provider.List());
            var q = provider.Inspect(name);
            Assert.NotEmpty(q.Capabilities.Papers);
            var file = new OrderItem("test", "diagnostic.pdf", new(q.Capabilities.Colors.Values.First(), false, 1, "A4", "ALL", 1, Orientation.Portrait),
                [], 1, Orientation.Portrait);
            var config = ConfigPrecedenceResolver.Resolve(q, new(name, new()), file, new());
            using var server = new LocalPrintServer();
            using var queue = server.GetPrintQueue(name);
            var receipt = new PrintJobRecord(Guid.NewGuid(), file.FileKey, file.Request, new(), config, new(1, 1, 1, 0, 0, 0),
                name, new([], 1, new(config.Orientation)), DateTimeOffset.UtcNow);
            TicketSettings.Validate(queue, q.Capabilities, receipt);
        });
    }
}
