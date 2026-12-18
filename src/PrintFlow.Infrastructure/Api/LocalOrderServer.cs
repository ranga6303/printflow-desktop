using System.Net;
using PrintFlow.Infrastructure.Storage;
using System.Text.Json;

namespace PrintFlow.Infrastructure.Api;

public sealed record LocalOrderOptions(string Url, string[] AllowedOrigins, string ShopName, string[] ShopIds)
{
    public static LocalOrderOptions Load()
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "appsettings.json")));
        return doc.RootElement.GetProperty("LocalOrderServer").Deserialize<LocalOrderOptions>()
            ?? throw new InvalidDataException("Missing LocalOrderServer settings.");
    }
}

public sealed class LocalOrderServer : IAsyncDisposable
{
    private readonly LocalOrderOptions options;
    private readonly Func<QueueDetails[]> discover;
    private readonly IPdfProcessor pdf;
    private readonly IncomingOrders orders;
    private readonly DailyTokens tokens;
    private readonly HttpListener listener = new();
    private readonly CancellationTokenSource stopping = new();
    private readonly SemaphoreSlim slots = new(4);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private Task? loop;
    public event Action<Order>? OrderReceived;
    public event Action<string>? StoppedUnexpectedly;
    private ShopPolicy Policy { get; } = StudentCatalog.DefaultPolicy();

    public LocalOrderServer(LocalOrderOptions options, Func<QueueDetails[]> discover, IPdfProcessor pdf, string? root = null)
    {
        this.options = options;
        this.discover = discover;
        this.pdf = pdf;
        tokens = new(root ?? CounterStore.Root);
        orders = new(root ?? Path.Combine(CounterStore.Root, "incoming"));
        var url = new Uri(options.Url);
        if (url.Scheme != "http" || !url.IsLoopback || url.AbsolutePath != "/" ||
            url.Query != "" || url.Fragment != "" || url.UserInfo != "" || options.AllowedOrigins == null ||
            options.ShopIds is not { Length: > 0 }) throw new ArgumentException("Use a loopback HTTP URL and valid shop settings.");
        listener.Prefixes.Add(url.AbsoluteUri);
    }

    public void Start()
    {
        if (loop != null) throw new InvalidOperationException("Server already started.");
        listener.Start();
        loop = Task.Run(Listen);
    }

    public void UpdateItem(string id, string key, string status, decimal? price = null) =>
        orders.Update(id, key, status, price);

    private async Task Listen()
    {
        var active = new List<Task>();
        try
        {
            foreach (var order in orders.Pending())
            {
                if (stopping.IsCancellationRequested) break;
                OrderReceived?.Invoke(order);
            }
            while (!stopping.IsCancellationRequested)
            {
                var context = await listener.GetContextAsync();
                active.RemoveAll(task => task.IsCompleted);
                active.Add(Handle(context));
            }
        }
        catch (Exception ex) when (stopping.IsCancellationRequested && ex is HttpListenerException or ObjectDisposedException) { }
        catch (Exception ex)
        {
            listener.Close();
            StoppedUnexpectedly?.Invoke(ex.Message);
        }
        finally { await Task.WhenAll(active); }
    }

    private Task<QueueDetails[]> DiscoverAsync()
    {
        // System.Printing objects stay on their own STA. Only immutable snapshots cross threads.
        var result = new TaskCompletionSource<QueueDetails[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { result.SetResult(discover()); }
            catch (Exception e) { result.SetException(e); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return result.Task;
    }

    private async Task Handle(HttpListenerContext context)
    {
        var response = context.Response;
        var request = context.Request;
        bool entered = false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            (int status, object data) result;
            try
            {
                entered = slots.Wait(0);
                result = entered ? await Route(request, response, timeout.Token)
                    : Error(503, "BUSY", "The shop is busy. Try again shortly.");
            }
            catch (OperationCanceledException) { result = Error(408, "TIMEOUT", "The request timed out."); }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceError("Student API: {0}", ex.Message);
                result = Error(500, "SERVER_ERROR", "Could not complete the request.");
            }
            var bytes = JsonSerializer.SerializeToUtf8Bytes(result.data, Json);
            response.StatusCode = result.status;
            response.ContentType = "application/json; charset=utf-8";
            response.Headers["Cache-Control"] = "no-store";
            response.ContentLength64 = bytes.Length;
            await response.OutputStream.WriteAsync(bytes, stopping.Token);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or HttpListenerException or IOException or OperationCanceledException) { }
        finally
        {
            if (entered) slots.Release();
            try { response.Close(); }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or IOException) { }
        }
    }

    private static (int, object) Error(int status, string code, string message) => (status, new { code, message });

    private async Task<(int, object)> Route(HttpListenerRequest request, HttpListenerResponse response, CancellationToken token)
    {
        if (request.RemoteEndPoint == null || !IPAddress.IsLoopback(request.RemoteEndPoint.Address))
            return Error(403, "FORBIDDEN", "Local connections only.");
        var origin = request.Headers["Origin"];
        if (origin != null)
        {
            if (!options.AllowedOrigins.Contains(origin, StringComparer.OrdinalIgnoreCase))
                return Error(403, "FORBIDDEN", "Origin is not allowed.");
            response.Headers["Access-Control-Allow-Origin"] = origin;
            response.Headers["Vary"] = "Origin";
        }
        var path = request.Url!.AbsolutePath.Split('/');
        var verb = path switch
        {
            ["", "api", "shops", _, "capabilities"] => "GET",
            ["", "api", "orders"] => "POST",
            ["", "api", "orders", _] => "GET",
            _ => null
        };
        if (verb == null) return Error(404, "NOT_FOUND", "Unknown route.");
        if (request.HttpMethod == "OPTIONS" && origin != null)
        {
            response.Headers["Access-Control-Allow-Methods"] = verb;
            response.Headers["Access-Control-Allow-Headers"] = "Content-Type, Accept";
            return (200, new { });
        }
        if (request.HttpMethod != verb) return Error(405, "METHOD_NOT_ALLOWED", "Unsupported method.");
        if (verb == "GET" && path[2] == "orders")
        {
            var receipt = orders.Get(path[3]);
            return receipt == null ? Error(404, "NOT_FOUND", "Order not found.") : (200, receipt.Progress());
        }

        StudentUpload? upload = null;
        if (verb == "POST")
        {
            try { upload = await StudentUpload.Read(request, token); }
            catch (InvalidDataException ex) { return Error(400, "INVALID_ORDER", ex.Message); }
            catch (JsonException ex)
            {
                return Error(400, "INVALID_ORDER", $"Invalid order JSON at {ex.Path ?? "$"}.");
            }
            catch (Exception ex) when (ex is IOException or FormatException or ArgumentException)
            {
                System.Diagnostics.Trace.TraceWarning("Malformed multipart upload: {0}", ex.Message);
                return Error(400, "INVALID_ORDER", "Malformed or incomplete multipart body.");
            }
        }
        string shop = upload == null ? Uri.UnescapeDataString(path[3]) : upload.Order.ShopId;
        if (!options.ShopIds.Contains(shop)) return Error(404, "NOT_FOUND", "Unknown shop.");
        var catalog = new StudentCatalog(await DiscoverAsync().WaitAsync(token), Policy);
        if (upload == null) return (200, catalog.Describe(shop, options.ShopName));

        Order order;
        try { order = upload.Prepare(pdf, catalog); }
        catch (InvalidDataException ex) { return Error(400, "INVALID_ORDER", ex.Message); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Trace.TraceWarning("Order preparation failed: {0}", ex.Message);
            return Error(400, "INVALID_ORDER", "Check the page range and available print options.");
        }
        token.ThrowIfCancellationRequested();
        order = order with { TokenId = tokens.Next() };
        var saved = orders.Save(order);
        OrderReceived?.Invoke(order);
        return (201, saved.Created());
    }

    public async ValueTask DisposeAsync()
    {
        stopping.Cancel();
        listener.Close();
        if (loop != null) await loop.ConfigureAwait(false);
        slots.Dispose();
        stopping.Dispose();
    }
}
