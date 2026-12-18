using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using PdfSharp.Pdf;
using PrintFlow.Infrastructure.Api;
using Xunit;

namespace PrintFlow.Tests;

public class LocalOrderServerTests : IDisposable
{
    private const string Origin = "http://localhost:5173";
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("PrintFlow-");
    private readonly HttpClient client = new();

    private LocalOrderServer Start(Func<QueueDetails[]>? discover = null)
    {
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        var url = $"http://localhost:{((IPEndPoint)socket.LocalEndpoint).Port}";
        socket.Stop();
        client.BaseAddress ??= new Uri(url);
        client.DefaultRequestHeaders.TryAddWithoutValidation("Origin", Origin);
        var server = new LocalOrderServer(new(url, [Origin], "Test", ["local"]),
            discover ?? Queues, new PdfProcessor(), root.FullName);
        server.Start();
        return server;
    }

    private static QueueDetails[] Queues()
    {
        using var stream = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", "global.xml"));
        return [new("private queue", new PrintCapabilitiesXmlParser().Parse(stream), new())];
    }

    private static byte[] Pdf()
    {
        using var doc = new PdfDocument();
        for (int i = 0; i < 10; i++) doc.AddPage();
        using var bytes = new MemoryStream();
        doc.Save(bytes, false);
        return bytes.ToArray();
    }

    private static MultipartFormDataContent Upload(params (string Name, byte[] Data)[] files)
    {
        var form = new MultipartFormDataContent();
        foreach (var file in files) form.Add(new ByteArrayContent(file.Data), "files", file.Name);
        var metadata = new
        {
            shopId = "local",
            items = files.Select((file, i) => new
            {
                fileKey = $"key-{i}", fileName = file.Name, pageCount = 1, price = 0,
                request = new { colorMode = "BW", sides = "DUPLEX", copies = 3,
                    paperSize = "A4", pageRange = "ALL", pagesPerSheet = 2, orientation = "AUTO" }
            })
        };
        form.Add(new StringContent(JsonSerializer.Serialize(metadata), Encoding.UTF8, "application/json"), "order", "blob");
        return form;
    }

    [Fact]
    public async Task CapabilitiesAreStudentSafeAndOriginRestricted()
    {
        await using var server = Start();
        var result = await client.GetAsync("/api/shops/local/capabilities");
        Assert.Equal(Origin, result.Headers.GetValues("Access-Control-Allow-Origin").Single());
        var json = await result.Content.ReadAsStringAsync();
        Assert.DoesNotContain("private queue", json);
        var caps = JsonDocument.Parse(json).RootElement;
        var sizes = caps.GetProperty("paperSizes").EnumerateArray().ToDictionary(
            x => x.GetProperty("id").GetString()!,
            x => (x.GetProperty("widthMm").GetDecimal(), x.GetProperty("heightMm").GetDecimal()));
        Assert.Equal((215m, 345m), sizes["IndianLegal"]);
        Assert.Equal((215.9m, 355.6m), sizes["NorthAmericaLegal"]);
        Assert.Equal(2m, caps.GetProperty("rates")[0].GetProperty("pricePerSheet").GetDecimal());
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/printers")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/orders/missing")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(new(HttpMethod.Options, "/api/orders"))).StatusCode);
        client.DefaultRequestHeaders.Clear();
        client.DefaultRequestHeaders.Add("Origin", "https://untrusted.example");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync("/api/orders", null)).StatusCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EncryptedUploadKeepsPricePendingUntilUnlock(bool inline)
    {
        await using var server = Start();
        var received = new TaskCompletionSource<Order>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.OrderReceived += order => received.TrySetResult(order);
        var envelope = new LockedPdf(new byte[32], new byte[16], new byte[12], 100000);
        var metadata = new UploadMetadata("local", [new("key", "notes.pdf",
            new("BW", "SIMPLEX", 1, "A4", "ALL", 1, "AUTO"), inline ? envelope : null)], "Ravi");
        using var form = new MultipartFormDataContent();
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        if (!inline) form.Add(new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(envelope, json)), "files", "notes.pdf");
        form.Add(new StringContent(JsonSerializer.Serialize(metadata, json), Encoding.UTF8, "application/json"), "order", "blob");
        using var result = await client.PostAsync("/api/orders", form);
        Assert.Equal(HttpStatusCode.Created, result.StatusCode);
        var order = await received.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("Ravi · #001", order.Label);
        Assert.True(order.Items.Single().Locked);
        var path = "/api/orders/" + order.OrderId;
        var status = await client.GetStringAsync(path);
        Assert.DoesNotContain("Ravi", status);
        Assert.Equal(JsonValueKind.Null, JsonDocument.Parse(status).RootElement.GetProperty("finalPrice").ValueKind);
        server.UpdateItem(order.OrderId, "key", "PROCESSING", 4);
        Assert.Equal(4m, JsonDocument.Parse(await client.GetStringAsync(path)).RootElement.GetProperty("finalPrice").GetDecimal());
    }

    [Fact]
    public async Task BrowserUploadPersistsOriginalsAndTracksOperatorUpdates()
    {
        await using var server = Start();
        var received = new TaskCompletionSource<Order>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.OrderReceived += order => received.TrySetResult(order);
        var bytes = Pdf();
        using var form = Upload(("notes.pdf", bytes), ("notes.pdf", bytes));
        var result = await client.PostAsync("/api/orders", form);
        Assert.Equal(HttpStatusCode.Created, result.StatusCode);
        var order = await received.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var created = JsonDocument.Parse(await result.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(order.TokenId, created.GetProperty("tokenId").GetString());
        Assert.Equal(order.OrderId, created.GetProperty("orderId").GetString());
        Assert.Equal("RECEIVED", created.GetProperty("status").GetString());
        Assert.Equal(2, created.GetProperty("items").GetArrayLength());
        Assert.Equal(10, order.Items[0].PageCount);
        Assert.Equal(18m, order.Items[0].QuotedPrice);
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(root.FullName, order.OrderId, "002.pdf")));
        var path = "/api/orders/" + order.OrderId;
        server.UpdateItem(order.OrderId, "key-0", "PROCESSING", 20);
        server.UpdateItem(order.OrderId, "key-0", "READY");
        var status = JsonDocument.Parse(await client.GetStringAsync(path)).RootElement;
        Assert.Equal(38m, status.GetProperty("finalPrice").GetDecimal());
        Assert.Equal("PROCESSING", status.GetProperty("status").GetString());
        server.UpdateItem(order.OrderId, "key-1", "READY");
        Assert.Equal("READY", JsonDocument.Parse(await client.GetStringAsync(path)).RootElement.GetProperty("status").GetString());
    }

    private async Task AssertInvalid(HttpContent form, string reason)
    {
        using var result = await client.PostAsync("/api/orders", form);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        using var json = JsonDocument.Parse(await result.Content.ReadAsStringAsync());
        Assert.Equal("INVALID_ORDER", json.RootElement.GetProperty("code").GetString());
        Assert.Equal(reason, json.RootElement.GetProperty("message").GetString());
    }

    [Fact]
    public async Task ExtendedFilenameIsDecodedOnceAndComparedWithQuotedMetadataBasename()
    {
        await using var server = Start();
        using var form = Upload(("\"C:\\fakepath\\cafe\u0301 %20.pdf\"", Pdf()));
        form.First().Headers.Remove("Content-Disposition");
        form.First().Headers.TryAddWithoutValidation("Content-Disposition",
            "form-data; name=\"files\"; filename=\"fallback.pdf\"; filename*=UTF-8''caf%C3%A9%20%2520.pdf");
        using var result = await client.PostAsync("/api/orders", form);
        Assert.Equal(HttpStatusCode.Created, result.StatusCode);
        using var json = JsonDocument.Parse(await result.Content.ReadAsStringAsync());
        Assert.Equal("café %20.pdf", json.RootElement.GetProperty("items")[0].GetProperty("fileName").GetString());
    }

    [Fact]
    public async Task InvalidUploadsLeaveNoPartialOrder()
    {
        await using var server = Start();
        var bytes = Pdf();
        using var extension = Upload(("notes.pdf", bytes), ("bad.txt", bytes));
        await AssertInvalid(extension, "Expected a .pdf extension: bad.txt");
        using var signature = Upload(("bad.pdf", "text"u8.ToArray()));
        await AssertInvalid(signature, "Missing %PDF- header: bad.pdf");
        using var corrupt = Upload(("bad.pdf", "%PDF-invalid"u8.ToArray()));
        await AssertInvalid(corrupt, "Cannot read PDF: bad.pdf");
        using var mismatch = Upload(("notes.pdf", bytes));
        mismatch.First().Headers.ContentDisposition!.FileNameStar = "other.pdf";
        await AssertInvalid(mismatch, "Filename mismatch: expected 'notes.pdf', received 'other.pdf'.");
        using var extra = Upload(("notes.pdf", bytes));
        extra.Add(new ByteArrayContent(bytes), "files", "extra.pdf");
        await AssertInvalid(extra, "File count mismatch: 2 files for 1 items.");
        using var wrongType = new StringContent("{}");
        await AssertInvalid(wrongType, "Invalid content type. Expected multipart/form-data.");
        Assert.Empty(root.GetFileSystemInfos());
    }

    [BoundaryTests.LiveFact]
    public async Task InstalledQueuesCanAcceptAnAdvertisedRequest()
    {
        var drivers = new DriverCache(new WindowsPrinter(new PrintCapabilitiesXmlParser()),
            new Infrastructure.Storage.JsonQueueProfileStore());
        await drivers.ReloadAsync(null, _ => { }, (_, _) => { }, default);
        await using var server = Start(drivers.ActiveQueues);
        var json = await client.GetStringAsync("/api/shops/local/capabilities");
        Assert.Contains("\"A4\"", json);
        if (JsonDocument.Parse(json).RootElement.GetProperty("rates").EnumerateArray().Any(r =>
            r.GetProperty("paperSizeId").GetString() == "A4" &&
            r.GetProperty("colorMode").GetString() == "BW" && r.GetProperty("sides").GetString() == "DUPLEX"))
        {
            using var form = Upload(("notes.pdf", Pdf()));
            Assert.Equal(HttpStatusCode.Created, (await client.PostAsync("/api/orders", form)).StatusCode);
        }
    }

    [Fact]
    public async Task RestartOnlyRestoresUndispatchedItems()
    {
        await using (var server = Start())
        {
            using var form = Upload(("first.pdf", Pdf()), ("second.pdf", Pdf()));
            var result = await client.PostAsync("/api/orders", form);
            var id = JsonDocument.Parse(await result.Content.ReadAsStringAsync()).RootElement.GetProperty("orderId").GetString()!;
            server.UpdateItem(id, "key-0", "PROCESSING");
        }
        var restored = new TaskCompletionSource<Order>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var next = new LocalOrderServer(new(client.BaseAddress!.AbsoluteUri, [Origin], "Test", ["local"]),
            Queues, new PdfProcessor(), root.FullName);
        next.OrderReceived += order => restored.TrySetResult(order);
        next.Start();
        var order = await restored.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var item = Assert.Single(order.Items);
        Assert.Equal("second.pdf", item.FileName);
        Assert.Equal(3, item.Request.Copies);
    }

    public void Dispose()
    {
        client.Dispose();
        root.Delete(true);
    }
}
