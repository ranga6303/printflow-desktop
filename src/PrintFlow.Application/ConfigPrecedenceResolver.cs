namespace PrintFlow.Application;

public static class DuplexEdgeResolver
{
    public static Sides Resolve(Orientation sheet, bool invert = false) => sheet switch
    {
        Orientation.Portrait => invert ? Sides.TwoSidedShortEdge : Sides.TwoSidedLongEdge,
        Orientation.Landscape => invert ? Sides.TwoSidedLongEdge : Sides.TwoSidedShortEdge,
        _ => throw new ArgumentException("Resolve sheet orientation first.")
    };
}
public static class ConfigPrecedenceResolver
{
    public static EffectiveConfig Resolve(QueueDetails queue, QueueProfile profile, OrderItem item, OperatorOverrides o)
    {
        if (queue.Name != profile.Queue)
            throw new InvalidOperationException("Profile belongs to another queue.");
        var c = profile.Filter(queue).Capabilities;
        var d = queue.Defaults;
        var p = profile.Settings;
        var s = item.Request;
        var color = o.ColorMode ?? s.ColorMode ?? p.ColorMode ?? d.ColorMode ?? throw new InvalidOperationException("Select a color mode.");
        if (!c.Colors.ContainsValue(color))
            throw new InvalidOperationException($"Printer cannot provide {color}.");
        var id = o.PaperSize ?? s.PaperSize ?? p.PaperSize ?? d.PaperSize;
        var paper = (id is "A4" or "IndianLegal" or "NorthAmericaLegal"
            ? c.Papers.Where(x => x.StudentId == id).OrderByDescending(x => x.Id == id).FirstOrDefault()
            : c.Papers.SingleOrDefault(x => x.Key == id || x.Id == id))
            ?? throw new InvalidOperationException($"Paper {id} unavailable.");
        var copies = o.Copies ?? s.Copies ?? p.Copies ?? d.Copies ?? 1;
        var n = o.PagesPerSheet ?? s.PagesPerSheet ?? p.PagesPerSheet ?? d.PagesPerSheet ?? 1;
        if (copies is < 1 or > 999 || n is not (1 or 2 or 4))
            throw new ArgumentException("Use 1–999 copies and 1, 2 or 4-up.");
        var sheet = o.Orientation ?? s.Orientation ?? p.Orientation ?? d.Orientation ?? Orientation.Auto;
        if (sheet == Orientation.Auto)
            sheet = n == 2 ? (item.SourceOrientation == Orientation.Landscape ? Orientation.Portrait : Orientation.Landscape) : item.SourceOrientation;

        Sides? Binding(OperatorOverrides settings, Orientation sheet)
        {
            if (settings.Binding != null && settings.Duplex != null && settings.Duplex == (settings.Binding == Sides.OneSided))
                throw new ArgumentException("Inconsistent duplex settings.");
            return settings.Binding ?? (settings.Duplex switch
            {
                true => DuplexEdgeResolver.Resolve(sheet, profile.InvertDuplexEdge == true),
                false => Sides.OneSided,
                _ => (Sides?)null
            });
        }
        var sides = Binding(o, sheet) ?? (s.Duplex switch
        {
            true => DuplexEdgeResolver.Resolve(sheet, profile.InvertDuplexEdge == true),
            false => Sides.OneSided,
            _ => Binding(p, sheet) ?? Binding(d, sheet) ?? Sides.OneSided
        });
        if (!c.Bindings.ContainsValue(sides) && (sides != Sides.OneSided || c.Options.Any(x => x.Feature.EndsWith("DuplexAllDocumentsContiguously") || x.Feature.EndsWith("DocumentDuplex"))))
            throw new InvalidOperationException($"Printer cannot provide {sides}.");

        string? Option(string? value, params string[] features)
        {
            if (value != null && c.Find(value, features) == null)
                throw new InvalidOperationException($"Unavailable {features[0]}: {value}");
            return value;
        }
        var collate = o.Collate ?? p.Collate ?? d.Collate ?? false;
        if (collate && !c.For("DocumentCollate", "JobCollateAllDocuments").Any(x => x.Token.EndsWith("}Collated")))
            throw new InvalidOperationException("Collation unavailable.");
        var order = o.Order ?? p.Order ?? d.Order ?? PageOrder.Normal;
        var pages = SelectPages(o.PageRange ?? s.PageRange ?? p.PageRange ?? d.PageRange ?? "ALL", item.PageCount);
        return new(color, sides, copies, paper, order == PageOrder.Reverse ? [.. pages.Reverse()] : pages, n, sheet,
        Option(o.Tray ?? p.Tray ?? d.Tray, "PageInputBin", "JobInputBin"), Option(o.PaperType ?? p.PaperType ?? d.PaperType, "PageMediaType"),
        Option(o.Quality ?? p.Quality ?? d.Quality, "PageOutputQuality"), o.Scaling ?? p.Scaling ?? d.Scaling ?? Scaling.Fit, collate, order, profile.ForceNoDriverScaling == true);
    }

    public static ImmutableArray<int> SelectPages(string expression, int count)
    {
        if (count < 1)
            throw new ArgumentException("Empty document.");
        if (expression.Trim().Equals("ALL", StringComparison.OrdinalIgnoreCase))
            return [.. Enumerable.Range(1, count)];
        var pages = new SortedSet<int>();
        foreach (var part in expression.Split(','))
        {
            var pair = part.Split('-');
            if (pair.Length > 2 || !int.TryParse(pair[0], out var first) || !int.TryParse(pair[^1], out var last) || first < 1 || first > last || last > count)
                throw new ArgumentException($"Invalid range: {part}");
            foreach (int i in Enumerable.Range(first, last - first + 1))
                if (!pages.Add(i))
                    throw new ArgumentException($"Duplicate page {i}.");
        }
        return [.. pages];
    }
}
