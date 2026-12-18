using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace PrintFlow.Infrastructure.Printing;

public sealed class IppStatusProvider(HttpClient client, IReadOnlyDictionary<string, string> endpoints)
    : ILivePrinterStatusProvider
{
    public string Label => "Live IPP";

    public static IppStatusProvider? Load(HttpClient client)
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
            using var json = JsonDocument.Parse(File.ReadAllBytes(path));
            if (json.RootElement.TryGetProperty("LivePrinters", out var config)
                && config.Deserialize<Dictionary<string, string>>() is { Count: > 0 } mapping)
                return new(client, mapping);
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning("Live monitoring disabled: {0}", e.Message);
        }
        return null;
    }

    public async Task<IReadOnlyList<LivePrinterStatus>> QueryAsync(QueueDetails printer,
        IReadOnlyCollection<Guid> attempts, CancellationToken cancellation)
    {
        if (attempts.Count == 0 || !endpoints.TryGetValue(printer.Name, out var address)
            || !Uri.TryCreate(address, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("ipp" or "ipps") || uri.IsLoopback || uri.Host.Length == 0
            || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || !MatchesPort(printer.PortName, uri))
            return [];

        var target = new UriBuilder(uri)
        {
            Scheme = uri.Scheme == "ipps" ? "https" : "http",
            Port = uri.Port < 0 ? 631 : uri.Port
        };
        var id = Random.Shared.Next(1, int.MaxValue);
        using var body = new ByteArrayContent(IppJobs.Request(uri.AbsoluteUri, id));
        body.Headers.ContentType = new("application/ipp");
        using var response = await client.PostAsync(target.Uri, body, cancellation).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode ||
            !string.Equals(response.Content.Headers.ContentType?.MediaType, "application/ipp", StringComparison.OrdinalIgnoreCase))
            return [];
        var bytes = await response.Content.ReadAsByteArrayAsync(cancellation).ConfigureAwait(false);
        return IppJobs.Read(bytes, id, attempts);
    }

    private static bool MatchesPort(string? port, Uri printer)
    {
        if (Uri.TryCreate(port, UriKind.Absolute, out var device) && device == printer) return true;
        return IPAddress.TryParse(printer.Host, out var ip) && !IPAddress.IsLoopback(ip)
            && (port == printer.Host || port == "IP_" + printer.Host);
    }
}
