using System.Text.Json;

namespace PrintFlow.Infrastructure.Api;

// Server-generated directory and file names keep multipart names out of filesystem paths.
internal sealed class IncomingOrders(string root)
{
    private readonly object gate = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal sealed record Entry(string FileKey, string FileName, StudentRequest Request, int PageCount,
        Orientation SourceOrientation, decimal Price, string Status);

    internal sealed record Receipt(string OrderId, string TokenId, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, Entry[] Items)
    {
        internal string Status => Items.All(x => x.Status == "READY") ? "READY" :
            Items.Any(x => x.Status == "FAILED") ? "FAILED" :
            Items.All(x => x.Status == "RECEIVED") ? "RECEIVED" : "PROCESSING";

        private object[] PublicItems() => Items.Select(x => (object)new { x.FileName, x.Status }).ToArray();
        internal object Created() => new { OrderId, TokenId, Status, items = PublicItems() };
        internal object Progress() => new { OrderId, TokenId, Status, CreatedAt, UpdatedAt,
            items = PublicItems(), finalPrice = Items.Sum(x => x.Price) };
    }

    private static bool Valid(string id) => id.StartsWith("ord_", StringComparison.Ordinal)
        && Guid.TryParseExact(id.AsSpan(4), "N", out _);

    private static string FileName(int index) => $"{index + 1:D3}.pdf";

    public Receipt Save(Order order)
    {
        var now = DateTimeOffset.UtcNow;
        var receipt = new Receipt(order.OrderId, order.TokenId, now, now, order.Items.Select(i =>
            new Entry(i.FileKey, i.FileName, i.Request, i.PageCount, i.SourceOrientation,
                i.QuotedPrice!.Value, "RECEIVED")).ToArray());
        Directory.CreateDirectory(root);
        var staging = Directory.CreateDirectory(Path.Combine(root, ".upload-" + Guid.NewGuid().ToString("N")));
        try
        {
            for (int i = 0; i < order.Items.Length; i++)
            {
                using var file = File.Create(Path.Combine(staging.FullName, FileName(i)));
                file.Write(order.Items[i].OriginalPdf.AsSpan());
            }
            File.WriteAllBytes(Path.Combine(staging.FullName, "order.json"), JsonSerializer.SerializeToUtf8Bytes(receipt, Json));
            Directory.Move(staging.FullName, Path.Combine(root, order.OrderId));
            return receipt;
        }
        catch
        {
            if (Directory.Exists(staging.FullName)) staging.Delete(true);
            throw;
        }
    }

    public Receipt? Get(string id)
    {
        if (!Valid(id)) return null;
        lock (gate)
        {
            var path = Path.Combine(root, id, "order.json");
            return File.Exists(path) ? JsonSerializer.Deserialize<Receipt>(File.ReadAllBytes(path), Json) : null;
        }
    }

    public void Update(string id, string key, string status, decimal? price)
    {
        lock (gate)
        {
            var receipt = Get(id) ?? throw new InvalidDataException("Missing order record.");
            var index = Array.FindIndex(receipt.Items, x => x.FileKey == key);
            if (index < 0) throw new InvalidDataException("Missing order item.");
            var item = receipt.Items[index];
            receipt.Items[index] = item with { Status = status, Price = price ?? item.Price };
            var path = Path.Combine(root, id, "order.json");
            File.WriteAllBytes(path + ".tmp", JsonSerializer.SerializeToUtf8Bytes(
                receipt with { UpdatedAt = DateTimeOffset.UtcNow }, Json));
            File.Move(path + ".tmp", path, true);
        }
    }

    public IEnumerable<Order> Pending()
    {
        if (!Directory.Exists(root)) yield break;
        foreach (var dir in Directory.EnumerateDirectories(root, "ord_*"))
        {
            var id = Path.GetFileName(dir);
            Order? pending = null;
            try
            {
                var receipt = Get(id);
                if (receipt == null || receipt.OrderId != id) continue;
                var files = receipt.Items.Select((item, i) => (item, i)).Where(x => x.item.Status == "RECEIVED")
                    .Select(x => new OrderItem(x.item.FileKey, x.item.FileName, x.item.Request,
                        [.. File.ReadAllBytes(Path.Combine(dir, FileName(x.i)))], x.item.PageCount,
                        x.item.SourceOrientation, x.item.Price)).ToImmutableArray();
                if (!files.IsEmpty) pending = new(id, receipt.TokenId, files);
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.TraceWarning("Cannot restore {0}: {1}", id, ex.Message);
            }
            if (pending != null) yield return pending;
        }
    }
}
