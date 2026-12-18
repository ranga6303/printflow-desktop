using System.Printing;
using System.Xml.Linq;
using static PrintFlow.Infrastructure.Printing.PrintCapabilitiesXmlParser;
namespace PrintFlow.Infrastructure.Printing;

internal static class TicketSettings
{
    private static XDocument Document(PrintTicket ticket)
    {
        using var stream = ticket.GetXmlStream();
        return XDocument.Load(stream);
    }
    private static Dictionary<string, string> Tokens(PrintTicket ticket) => Document(ticket).Descendants(Framework + "Feature")
    .Where(f => f.Element(Framework + "Option") != null).GroupBy(f => Name(f)).ToDictionary(g => g.Key, g => Name(g.First().Element(Framework + "Option")!));
    internal static OperatorOverrides Read(PrintTicket ticket)
    {
        var tokens = Tokens(ticket);
        string? Value(params string[] features) => tokens.FirstOrDefault(t => features.Contains(Local(t.Key))).Value;
        string? Id(params string[] features) => Value(features) is string v ? Local(v) : null;
        Sides? side = Enum.TryParse<Sides>(Id("JobDuplexAllDocumentsContiguously", "DocumentDuplex"), out var s) ? s : null;
        return new(Id("PageOutputColor") switch
        {
            "Color" => ColorMode.Color,
            "Monochrome" or "Grayscale" => ColorMode.Bw,
            _ => null
        },
        side.HasValue ? side != Sides.OneSided : null, ticket.CopyCount, Value("PageMediaSize"), PagesPerSheet: ticket.PagesPerSheet,
        Orientation: Id("PageOrientation") switch
        {
            "Portrait" => Orientation.Portrait,
            "Landscape" => Orientation.Landscape,
            _ => null
        },
        Binding: side, Tray: Value("PageInputBin", "JobInputBin"), PaperType: Value("PageMediaType"), Quality: Value("PageOutputQuality"),
        Collate: Id("DocumentCollate", "JobCollateAllDocuments") switch
        {
            "Collated" => true,
            "Uncollated" => false,
            _ => null
        });
    }

    internal static PrintTicket Validate(PrintQueue queue, PrinterCapabilities caps, PrintJobRecord job)
    {
        var c = job.Config;
        var defaults = queue.UserPrintTicket ?? queue.DefaultPrintTicket ?? throw new InvalidOperationException("Missing print ticket.");
        var ticket = defaults.Clone();
        ticket.CopyCount = c.Copies;
        ticket.PagesPerSheet = 1;
        if (c.ForceNoDriverScaling) ticket.PageScalingFactor = 100;
        ticket.PageOrientation = c.Orientation == Orientation.Landscape ? PageOrientation.Landscape : PageOrientation.Portrait;
        var doc = Document(ticket);
        var root = doc.Root!;
        var expected = new Dictionary<string, string>();
        int serial = 0;
        string QName(string token)
        {
            string prefix;
            do
            {
                prefix = "pf" + (++serial);
            } while (root.GetNamespaceOfPrefix(prefix) != null);
            root.SetAttributeValue(XNamespace.Xmlns + prefix, token[1..token.LastIndexOf('}')]);
            return prefix + ":" + Local(token);
        }
        void Set(NativeOption? option)
        {
            if (option == null)
                throw new InvalidOperationException("Native option unavailable.");
            root.Elements(Framework + "Feature").Where(e => Name(e) == option.Feature).Remove();
            root.Add(new XElement(Framework + "Feature", new XAttribute("name", QName(option.Feature)),
            new XElement(Framework + "Option", new XAttribute("name", QName(option.Token)))));
            expected[option.Feature] = option.Token;
        }
        Set(caps.Find(c.Paper.Key, "PageMediaSize"));
        Set(caps.For("PageOutputColor").FirstOrDefault(o => caps.Colors.TryGetValue(o.Token, out var color) && color == c.ColorMode));
        if (caps.Bindings.Count > 0 || c.Sides != Sides.OneSided)
            Set(caps.For("JobDuplexAllDocumentsContiguously", "DocumentDuplex").FirstOrDefault(o => caps.Bindings.TryGetValue(o.Token, out var side) && side == c.Sides));
        if (c.Tray != null)
            Set(caps.Find(c.Tray, "JobInputBin", "PageInputBin"));
        if (c.PaperType != null)
            Set(caps.Find(c.PaperType, "PageMediaType"));
        if (c.Quality != null)
            Set(caps.Find(c.Quality, "PageOutputQuality"));
        var collate = caps.For("DocumentCollate", "JobCollateAllDocuments");
        if (collate.Any() || c.Collate)
            Set(collate.FirstOrDefault(o => Local(o.Token) == (c.Collate ? "Collated" : "Uncollated")));
        foreach (var feature in new[] { "PageScaling", "PageAutoRotate", "PageRotation" })
            if (caps.For(feature).Any())
                Set(caps.For(feature).FirstOrDefault(o => Local(o.Token) is "None" or "Off" or "Disabled"));
        using var stream = new MemoryStream();
        doc.Save(stream);
        stream.Position = 0;
        var result = queue.MergeAndValidatePrintTicket(defaults, new PrintTicket(stream)).ValidatedPrintTicket;
        CheckSubstitutions(expected, Tokens(result), ticket.PageOrientation, c.Copies, result);
        return result;
    }

    internal static void CheckSubstitutions(IReadOnlyDictionary<string, string> expected,
        IReadOnlyDictionary<string, string> actual, PageOrientation? orientation, int copies, PrintTicket result)
    {
        var mismatches = new List<string>();
        foreach (var (field, requested) in expected)
        {
            var value = actual.GetValueOrDefault(field);
            if (value != requested)
                mismatches.Add($"{field}: {requested} → {value ?? "(missing)"}");
        }
        if (result.PageOrientation != orientation)
            mismatches.Add($"PageOrientation: {orientation?.ToString() ?? "(missing)"} → {result.PageOrientation?.ToString() ?? "(missing)"}");
        if ((result.CopyCount ?? 1) != copies)
            mismatches.Add($"CopyCount: {copies} → {result.CopyCount ?? 1}");
        if ((result.PagesPerSheet ?? 1) != 1)
            mismatches.Add($"PagesPerSheet: 1 → {result.PagesPerSheet}");
        if ((result.PageScalingFactor ?? 100) != 100)
            mismatches.Add($"PageScalingFactor: 100 → {result.PageScalingFactor}");

        if (mismatches.Count > 0)
            throw new InvalidOperationException("Driver substituted settings. Submission blocked." +
                Environment.NewLine + string.Join(Environment.NewLine, mismatches));
    }
}
