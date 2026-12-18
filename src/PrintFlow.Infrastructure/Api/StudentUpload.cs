using System.Net;
using PrintFlow.Infrastructure.Pdf;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace PrintFlow.Infrastructure.Api;

internal sealed record UploadRequest(string ColorMode, string Sides, int Copies, string PaperSize,
    string PageRange, int PagesPerSheet, string Orientation)
{
    public StudentRequest ToDomain()
    {
        if (Copies is < 1 or > 999) throw new InvalidDataException("Copies must be between 1 and 999.");
        if (PagesPerSheet is not (1 or 2 or 4)) throw new InvalidDataException("PagesPerSheet must be 1, 2 or 4.");
        if (PaperSize is not ("A4" or "IndianLegal" or "NorthAmericaLegal"))
            throw new InvalidDataException($"Invalid PaperSize: {PaperSize}");
        if (string.IsNullOrWhiteSpace(PageRange)) throw new InvalidDataException("Missing PageRange.");
        if (PageRange.Length > 4096) throw new InvalidDataException("PageRange exceeds 4096 characters.");
        return new(ColorMode switch
        {
            "BW" => Domain.Enums.ColorMode.Bw, "COLOR" => Domain.Enums.ColorMode.Color,
            _ => throw new InvalidDataException($"Invalid ColorMode: {ColorMode}")
        }, Sides switch
        {
            "SIMPLEX" => false, "DUPLEX" => true,
            _ => throw new InvalidDataException($"Invalid Sides: {Sides}")
        }, Copies, PaperSize, PageRange, PagesPerSheet, Orientation switch
        {
            "AUTO" => Domain.Enums.Orientation.Auto,
            "PORTRAIT" => Domain.Enums.Orientation.Portrait,
            "LANDSCAPE" => Domain.Enums.Orientation.Landscape,
            _ => throw new InvalidDataException($"Invalid Orientation: {Orientation}")
        });
    }
}

internal sealed record UploadItem(string FileKey, string FileName, UploadRequest Request, LockedPdf? Encrypted = null);
internal sealed record UploadMetadata(string ShopId, UploadItem[] Items, string? CustomerName = null);
internal sealed record StudentUpload(UploadMetadata Order, List<(string Name, byte[] Data)> Files)
{
    private const int MaxBytes = 64 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task<StudentUpload> Read(HttpListenerRequest request, CancellationToken token)
    {
        if (request.ContentLength64 > MaxBytes) throw new InvalidDataException("Upload exceeds 64 MiB.");
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var media) ||
            !string.Equals(media.MediaType.Value, "multipart/form-data", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Invalid content type. Expected multipart/form-data.");
        string? boundary = HeaderUtilities.RemoveQuotes(media.Boundary).Value;
        if (string.IsNullOrWhiteSpace(boundary)) throw new InvalidDataException("Missing multipart boundary.");
        if (boundary.Length > 128) throw new InvalidDataException("Multipart boundary exceeds 128 characters.");
        var reader = new MultipartReader(boundary, request.InputStream);
        var files = new List<(string, byte[])>();
        UploadMetadata? metadata = null;
        int remaining = MaxBytes;
        while (await reader.ReadNextSectionAsync(token) is { } section)
        {
            if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var header))
                throw new InvalidDataException("Missing or invalid Content-Disposition header.");
            var field = HeaderUtilities.RemoveQuotes(header.Name).Value;
            if (field is not ("order" or "files")) throw new InvalidDataException($"Unexpected multipart field: {field}");
            if (field == "order" && metadata != null) throw new InvalidDataException("Duplicate order part.");
            if (field == "files" && files.Count >= 20) throw new InvalidDataException("More than 20 files.");
            using var data = new MemoryStream();
            var buffer = new byte[81920];
            int size;
            while ((size = await section.Body.ReadAsync(buffer, token)) > 0)
            {
                remaining -= size;
                if (remaining < 0) throw new InvalidDataException("Upload exceeds 64 MiB.");
                data.Write(buffer, 0, size);
            }
            if (field == "order")
            {
                // Browser FormData assigns the JSON Blob a filename of "blob".
                metadata = JsonSerializer.Deserialize<UploadMetadata>(data.ToArray(), Json)
                    ?? throw new InvalidDataException("Order JSON cannot be null.");
                if (data.Length > 128 * 1024 && metadata.Items?.Any(x => x?.Encrypted != null) != true)
                    throw new InvalidDataException("Order JSON exceeds 128 KiB.");
                continue;
            }
            // FileNameStar already decodes RFC 5987 UTF-8. Decoding again would change literal % sequences.
            var name = BaseName(header.FileNameStar.Value ?? header.FileName.Value);
            if (!name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Expected a .pdf extension: {name}");
            if (!data.GetBuffer().AsSpan(0, (int)data.Length).StartsWith("%PDF-"u8) &&
                !data.GetBuffer().AsSpan(0, (int)data.Length).StartsWith("{"u8))
                throw new InvalidDataException($"Missing %PDF- header: {name}");
            files.Add((name, data.ToArray()));
        }

        if (metadata == null) throw new InvalidDataException("Missing order part.");
        if (metadata.Items == null) throw new InvalidDataException("Missing order items.");
        if (metadata.CustomerName is { } customer && (customer.Length > 80 || customer.Any(char.IsControl)))
            throw new InvalidDataException("Customer name must fit on one line within 80 characters.");
        if (metadata.Items.Length > 20) throw new InvalidDataException("More than 20 files.");
        for (var index = 0; index < metadata.Items.Length; index++)
        {
            if (metadata.Items[index]?.Encrypted is { } envelope)
            {
                if (index > files.Count) throw new InvalidDataException("Missing file before encrypted item.");
                files.Insert(index, (BaseName(metadata.Items[index].FileName), JsonSerializer.SerializeToUtf8Bytes(envelope)));
            }
        }
        if (files.Count == 0) throw new InvalidDataException("Missing files part.");
        if (metadata.Items.Length != files.Count)
            throw new InvalidDataException($"File count mismatch: {files.Count} files for {metadata.Items.Length} items.");
        return new(metadata, files);
    }

    private static string BaseName(string? value)
    {
        var name = Path.GetFileName(value?.Trim('"'));
        if (string.IsNullOrWhiteSpace(name)) throw new InvalidDataException("Missing filename.");
        if (name.Length > 240) throw new InvalidDataException("Filename exceeds 240 characters.");
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidDataException("Invalid characters in filename.");
        return name.Normalize();
    }

    public Order Prepare(IPdfProcessor pdf, StudentCatalog catalog)
    {
        var items = ImmutableArray.CreateBuilder<OrderItem>(Files.Count);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < Files.Count; i++)
        {
            var item = Order.Items[i];
            var (name, bytes) = Files[i];
            if (item?.Request == null) throw new InvalidDataException($"Missing request for item {i + 1}.");
            var expected = BaseName(item.FileName);
            if (!string.Equals(expected, name, StringComparison.Ordinal))
                throw new InvalidDataException($"Filename mismatch: expected '{expected}', received '{name}'.");
            if (string.IsNullOrWhiteSpace(item.FileKey)) throw new InvalidDataException($"Missing fileKey for {name}.");
            if (item.FileKey.Length > 128) throw new InvalidDataException($"fileKey exceeds 128 characters for {name}.");
            if (!keys.Add(item.FileKey)) throw new InvalidDataException($"Duplicate fileKey for {name}.");
            var request = item.Request.ToDomain();
            if (!bytes.AsSpan().StartsWith("%PDF-"u8))
            {
                if (!name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Encrypted file requires a .pdf filename.");
                // Persist only the four public envelope fields, never arbitrary uploaded JSON.
                try { bytes = JsonSerializer.SerializeToUtf8Bytes(LockedPdf.Read(bytes), Json); }
                catch (JsonException) { throw new InvalidDataException("Invalid encrypted PDF envelope."); }
                items.Add(new(item.FileKey, name, request, [.. bytes], 0, Orientation.Auto, Locked: true));
                continue;
            }
            OrderItem parsed;
            try { parsed = pdf.Load(name, ImmutableArray.CreateRange(bytes), request); }
            catch (InvalidDataException) { throw; }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                throw new InvalidDataException($"Cannot read PDF: {name}", ex);
            }
            items.Add(catalog.Quote(parsed with { FileKey = item.FileKey }));
        }
        return new("ord_" + Guid.NewGuid().ToString("N"), string.Empty,
            items.MoveToImmutable(), Order.CustomerName?.Trim());
    }
}
