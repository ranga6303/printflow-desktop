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
        var delta = BuildDelta(defaults, caps, c, out var expected);
        var result = queue.MergeAndValidatePrintTicket(defaults, delta).ValidatedPrintTicket;
        var actual = Tokens(result);
        if (MissingFixedMono(caps, expected, actual) is { } mono)
        {
            // Some drivers omit fixed features. Verify again against the validated ticket,
            // without accepting any explicit substitution.
            using var xml = queue.GetPrintCapabilitiesAsXml(result);
            var verified = new PrintCapabilitiesXmlParser().Parse(xml);
            if (MissingFixedMono(verified, expected, actual)?.Token == mono.Token)
            {
                System.Diagnostics.Trace.TraceInformation("Verified fixed {0} = {1} from live capabilities.", mono.Feature, mono.Token);
                actual[mono.Feature] = mono.Token;
            }
        }
        CheckSubstitutions(expected, actual, delta.PageOrientation, c.Copies, result);
        return result;
    }

    internal static NativeOption? MissingFixedMono(PrinterCapabilities caps,
        IReadOnlyDictionary<string, string> expected, IReadOnlyDictionary<string, string> actual)
    {
        if (actual.Keys.Any(k => Local(k) == "PageOutputColor")) return null;
        var options = caps.Options.Where(o => Local(o.Feature) == "PageOutputColor").Take(2).ToArray();
        if (options is not [{ Constraint: null } only] || expected.GetValueOrDefault(only.Feature) != only.Token)
            return null;
        return caps.Colors.TryGetValue(only.Token, out var mode) && mode == ColorMode.Bw ? only : null;
    }

    internal static PrintTicket BuildDelta(PrintTicket defaults, PrinterCapabilities caps, EffectiveConfig c,
        out Dictionary<string, string> expected)
    {
        var ticket = defaults.Clone();
        ticket.CopyCount = c.Copies;
        ticket.PagesPerSheet = 1;
        if (c.ForceNoDriverScaling) ticket.PageScalingFactor = 100;
        ticket.PageOrientation = c.Orientation == Orientation.Landscape ? PageOrientation.Landscape : PageOrientation.Portrait;
        var doc = Document(ticket);
        var root = doc.Root!;
        var requested = new Dictionary<string, string>();
        int serial = 0;
        string QName(string token)
        {
            if (token.Length == 0) return "";
            var uri = token[1..token.LastIndexOf('}')];
            if (uri.Length == 0) return Local(token);
            return Prefix(uri) + ":" + Local(token);
        }
        string Prefix(string uri)
        {
            if (root.GetPrefixOfNamespace(uri) is { Length: > 0 } existing) return existing;
            string prefix;
            do
            {
                prefix = "pf" + (++serial);
            } while (root.GetNamespaceOfPrefix(prefix) != null);
            root.SetAttributeValue(XNamespace.Xmlns + prefix, uri);
            return prefix;
        }
        void Set(NativeOption? option)
        {
            if (option?.OptionXml == null)
                throw new InvalidOperationException("Native option unavailable. Refresh printer capabilities.");
            var native = XElement.Parse(option.OptionXml);
            if (native.Name != Framework + "Option" || Name(native) != option.Token)
                throw new InvalidDataException("Invalid native option in printer capabilities.");
            // The Windows ticket provider expects declarations on PrintTicket, not on Option.
            // Resolve QNames before removing the source bindings, including conflicting prefixes.
            XNamespace xsi = "http://www.w3.org/2001/XMLSchema-instance";
            foreach (var element in native.DescendantsAndSelf())
            {
                if (element.Attribute("name") is { } name) name.Value = QName(Name(element));
                // Availability is capabilities-only metadata. Windows rejects it on a ticket.
                element.Attribute("constrained")?.Remove();
                if (element.Attribute(xsi + "type") is { } type)
                {
                    var colon = type.Value.IndexOf(':');
                    if (colon > 0 && element.GetNamespaceOfPrefix(type.Value[..colon]) is { } ns)
                        type.Value = Prefix(ns.NamespaceName) + type.Value[colon..];
                    Prefix(xsi.NamespaceName);
                }
            }
            native.DescendantsAndSelf().Attributes().Where(a => a.IsNamespaceDeclaration).Remove();
            var aliases = Local(option.Feature) switch
            {
                "JobInputBin" or "PageInputBin" => new[] { "JobInputBin", "PageInputBin" },
                "JobCollateAllDocuments" or "DocumentCollate" => ["JobCollateAllDocuments", "DocumentCollate"],
                "DocumentDuplex" or "JobDuplexAllDocumentsContiguously" => ["DocumentDuplex", "JobDuplexAllDocumentsContiguously"],
                var feature => [feature]
            };
            root.Elements(Framework + "Feature").Where(e => aliases.Contains(Local(Name(e)))).Remove();
            root.Add(new XElement(Framework + "Feature", new XAttribute("name", QName(option.Feature)), native));
            requested[option.Feature] = option.Token;
        }
        Set(caps.Find(c.Paper.Key, "PageMediaSize"));
        if (caps.For("PageOrientation").Any())
            Set(caps.For("PageOrientation").FirstOrDefault(o => Local(o.Token) == ticket.PageOrientation.ToString()));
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
        expected = requested;
        return new PrintTicket(stream);
    }

    internal static void CheckSubstitutions(IReadOnlyDictionary<string, string> expected,
        IReadOnlyDictionary<string, string> actual, PageOrientation? orientation, int copies, PrintTicket result)
    {
        var mismatches = new List<string>();
        foreach (var (field, requested) in expected)
        {
            var value = actual.GetValueOrDefault(field);
            if (value != requested)
            {
                System.Diagnostics.Trace.TraceWarning("Driver substitution {0}: {1} → {2}", field, requested, value ?? "(missing)");
                var label = value == null ? "(missing)" : Local(value);
                if (label == Local(requested)) label += " (different namespace)";
                mismatches.Add($"{Local(field)}: {Local(requested)} → {label}");
            }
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
