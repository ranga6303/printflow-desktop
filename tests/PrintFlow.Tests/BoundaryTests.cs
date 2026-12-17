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
        Assert.IsType<PrintFlow.Desktop.Workspace>(window.DataContext);
        window.Close();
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
