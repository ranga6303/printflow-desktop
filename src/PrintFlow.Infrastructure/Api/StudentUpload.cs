using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace PrintFlow.Infrastructure.Api;

internal sealed record UploadRequest(string ColorMode, string Sides, int Copies, string PaperSize,
    string PageRange, int PagesPerSheet, string Orientation)
{
    public StudentRequest ToDomain()
    {
        if (Copies is < 1 or > 999 || PagesPerSheet is not (1 or 2 or 4) ||
            PaperSize is not ("A4" or "IndianLegal" or "NorthAmericaLegal") ||
            string.IsNullOrWhiteSpace(PageRange) || PageRange.Length > 4096)
            throw new InvalidDataException();
        return new(ColorMode switch
        {
            "BW" => Domain.Enums.ColorMode.Bw, "COLOR" => Domain.Enums.ColorMode.Color,
            _ => throw new InvalidDataException()
        }, Sides switch
        {
            "SIMPLEX" => false, "DUPLEX" => true, _ => throw new InvalidDataException()
        }, Copies, PaperSize, PageRange, PagesPerSheet, Orientation switch
        {
            "AUTO" => Domain.Enums.Orientation.Auto,
            "PORTRAIT" => Domain.Enums.Orientation.Portrait,
            "LANDSCAPE" => Domain.Enums.Orientation.Landscape,
            _ => throw new InvalidDataException()
        });
    }
}

internal sealed record UploadItem(string FileKey, string FileName, UploadRequest Request);
internal sealed record UploadMetadata(string ShopId, UploadItem[] Items);
internal sealed record StudentUpload(UploadMetadata Order, List<(string Name, byte[] Data)> Files)
{
    private const int MaxBytes = 64 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task<StudentUpload> Read(HttpListenerRequest request, CancellationToken token)
    {
        if (request.ContentLength64 > MaxBytes) throw new InvalidDataException();
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var media) ||
            !string.Equals(media.MediaType.Value, "multipart/form-data", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
        string? boundary = HeaderUtilities.RemoveQuotes(media.Boundary).Value;
        if (string.IsNullOrWhiteSpace(boundary) || boundary.Length > 128) throw new InvalidDataException();
        var reader = new MultipartReader(boundary, request.InputStream);
        var files = new List<(string, byte[])>();
        UploadMetadata? metadata = null;
        int remaining = MaxBytes;
        while (await reader.ReadNextSectionAsync(token) is { } section)
        {
            if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var header))
                throw new InvalidDataException();
            var field = HeaderUtilities.RemoveQuotes(header.Name).Value;
            if (field is not ("order" or "files") || (field == "order" && metadata != null) ||
                (field == "files" && files.Count >= 20)) throw new InvalidDataException();
            using var data = new MemoryStream();
            var buffer = new byte[81920];
            int size;
            while ((size = await section.Body.ReadAsync(buffer, token)) > 0)
            {
                remaining -= size;
                if (remaining < 0 || (field == "order" && data.Length + size > 128 * 1024))
                    throw new InvalidDataException();
                data.Write(buffer, 0, size);
            }
            if (field == "order")
            {
                // Browser FormData assigns the JSON Blob a filename of "blob".
                metadata = JsonSerializer.Deserialize<UploadMetadata>(data.ToArray(), Json) ?? throw new InvalidDataException();
                continue;
            }
            var name = HeaderUtilities.RemoveQuotes(header.FileNameStar.HasValue ? header.FileNameStar : header.FileName).Value;
            if (string.IsNullOrWhiteSpace(name) || name != Path.GetFileName(name) || name.Length > 240 ||
                !name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                !data.GetBuffer().AsSpan(0, (int)data.Length).StartsWith("%PDF-"u8)) throw new InvalidDataException();
            files.Add((name, data.ToArray()));
        }
        if (files.Count == 0 || metadata?.Items == null || metadata.Items.Length != files.Count)
            throw new InvalidDataException();
        return new(metadata, files);
    }

    public Order Prepare(IPdfProcessor pdf, StudentCatalog catalog)
    {
        var items = ImmutableArray.CreateBuilder<OrderItem>(Files.Count);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < Files.Count; i++)
        {
            var item = Order.Items[i];
            var (name, bytes) = Files[i];
            if (item?.Request == null || item.FileName != name || string.IsNullOrWhiteSpace(item.FileKey)
                || item.FileKey.Length > 128 || !keys.Add(item.FileKey)) throw new InvalidDataException();
            var parsed = pdf.Load(name, ImmutableArray.CreateRange(bytes), item.Request.ToDomain());
            items.Add(catalog.Quote(parsed with { FileKey = item.FileKey }));
        }
        return new("ord_" + Guid.NewGuid().ToString("N"), "A-" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant(),
            items.MoveToImmutable());
    }
}
