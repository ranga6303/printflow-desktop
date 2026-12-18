namespace PrintFlow.Application;

public sealed record StudentPaper(string Id, string Label, decimal WidthMm, decimal HeightMm);
public sealed record StudentRate(string ColorMode, string Sides, string PaperSizeId, decimal PricePerSheet);

public sealed class StudentCatalog(QueueDetails[] queues, ShopPolicy policy)
{
    public static ShopPolicy DefaultPolicy() => new([..
        from size in new[] { "A4", "IndianLegal", "NorthAmericaLegal" }
        from color in Enum.GetValues<ColorMode>()
        from duplex in new[] { false, true }
        select new PrintRate(color, duplex, size, null, color == ColorMode.Bw ? 2 : duplex ? 8 : 10)]);

    private static bool Supports(QueueDetails queue, PrintRate rate)
    {
        var caps = queue.Capabilities;
        return caps.Papers.Any(p => p.StudentId == rate.PaperSizeId)
            && caps.Colors.ContainsValue(rate.ColorMode)
            && (rate.Duplex
                ? caps.Bindings.Values.Any(s => s != Sides.OneSided)
                : caps.Bindings.ContainsValue(Sides.OneSided) || !caps.Options.Any(o =>
                    o.Feature.EndsWith("}DocumentDuplex") || o.Feature.EndsWith("}JobDuplexAllDocumentsContiguously")));
    }

    public object Describe(string shopId, string shopName)
    {
        var rates = policy.Rates.Where(r => r.PaperType == null && queues.Any(q => Supports(q, r)))
            .Select(r => new StudentRate(r.ColorMode == ColorMode.Bw ? "BW" : "COLOR",
                r.Duplex ? "DUPLEX" : "SIMPLEX", r.PaperSizeId, r.PricePerSheet)).ToArray();
        var paperSizes = queues.SelectMany(q => q.Capabilities.Papers)
            .Where(p => rates.Any(r => r.PaperSizeId == p.StudentId)).DistinctBy(p => p.StudentId)
            .Select(p => new StudentPaper(p.StudentId!, p.StudentId switch
            {
                "IndianLegal" => "Legal (India)",
                "NorthAmericaLegal" => "Legal (North America)",
                _ => "A4"
            }, PaperSizeSpec.ByName(p.StudentId!).Width / 1000m, PaperSizeSpec.ByName(p.StudentId!).Height / 1000m)).ToArray();
        return new
        {
            shopId, shopName,
            colorModes = rates.Select(r => r.ColorMode).Distinct().ToArray(),
            sides = rates.Select(r => r.Sides).Distinct().ToArray(),
            paperSizes, pagesPerSheet = new[] { 1, 2, 4 }, rates
        };
    }

    public OrderItem Quote(OrderItem file)
    {
        var price = new PricingEstimator().Original(file, policy);
        // Require one actual queue to support the entire request, including the imposed binding edge.
        foreach (var queue in queues)
        {
            try
            {
                ConfigPrecedenceResolver.Resolve(queue, new(queue.Name, new()), file, new());
                return file with { QuotedPrice = price.NewPrice };
            }
            catch (InvalidOperationException) { }
        }
        throw new ArgumentException("No active printer supports this combination.");
    }
}
