using System.Xml;
using System.Xml.Linq;
namespace PrintFlow.Infrastructure.Printing;

public sealed class PrintCapabilitiesXmlParser : ICapabilityParser
{
    internal const string Keywords = "http://schemas.microsoft.com/windows/2003/08/printing/printschemakeywords";
    internal static readonly XNamespace Framework = "http://schemas.microsoft.com/windows/2003/08/printing/printschemaframework";
    internal static string Name(XElement element, string attribute = "name")
    {
        var text = ((string?)element.Attribute(attribute) ?? "").Trim();
        if (text.Length == 0)
            return "";
        int colon = text.IndexOf(':');
        var ns = colon < 0 ? element.GetDefaultNamespace() : element.GetNamespaceOfPrefix(text[..colon]) ?? throw new InvalidDataException("Unknown prefix " + text);
        return $"{{{ns}}}{text[(colon + 1)..]}";
    }
    internal static string Local(string name) => name[(name.LastIndexOf('}') + 1)..];
    private static string? Constraint(XElement node) => node.AncestorsAndSelf().Select(e => Name(e, "constrained"))
    .FirstOrDefault(x => x != "" && x != $"{{{Keywords}}}None" && x != "{}None");
    private static string? Property(XElement o, string key) => o.Elements().FirstOrDefault(e => Local(Name(e)) == key)?.Element(Framework + "Value")?.Value;

    // QName-valued attributes (including xsi:type) depend on declarations outside the option.
    private static string Snapshot(XElement option)
    {
        var clone = new XElement(option);
        foreach (var declaration in option.Ancestors().Attributes().Where(a => a.IsNamespaceDeclaration))
            if (clone.Attribute(declaration.Name) == null)
                clone.Add(new XAttribute(declaration));
        return clone.ToString(SaveOptions.DisableFormatting);
    }

    public PrinterCapabilities Parse(Stream xml)
    {
        using var reader = XmlReader.Create(xml, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 16000000 });
        var root = XDocument.Load(reader).Root;
        if (root?.Name != Framework + "PrintCapabilities")
            throw new InvalidDataException("Expected PrintCapabilities.");
        var options = ImmutableArray.CreateBuilder<NativeOption>();
        var colors = ImmutableDictionary.CreateBuilder<string, ColorMode>();
        var bindings = ImmutableDictionary.CreateBuilder<string, Sides>();
        var papers = ImmutableArray.CreateBuilder<PaperSizeSpec>();
        var groups = root.Descendants(Framework + "Option").Where(x => x.Parent?.Name == Framework + "Feature" && Name(x) != "")
        .GroupBy(x => (Feature: Name(x.Parent!), Token: Name(x)));
        foreach (var group in groups)
        {
            var (feature, token) = group.Key;
            var o = group.First();
            var id = Local(token);
            string? constraint = group.Select(Constraint).FirstOrDefault(x => x != null);
            string label = Property(o, "DisplayName") ?? id;
            options.Add(new(feature, token, label, constraint, Snapshot(o)));
            if (constraint != null)
                continue;
            switch (Local(feature))
            {
                case "PageOutputColor":
                    if (id is "Monochrome" or "Grayscale")
                        colors[token] = ColorMode.Bw;
                    if (id == "Color")
                        colors[token] = ColorMode.Color;
                    break;
                case "DocumentDuplex":
                case "JobDuplexAllDocumentsContiguously":
                    if (Enum.TryParse<Sides>(id, out var side) && Enum.IsDefined(side))
                        bindings[token] = side;
                    break;
                case "PageMediaSize":
                    var standard = PaperSizeSpec.ByName(id);
                    if (!int.TryParse(Property(o, "MediaSizeWidth"), out var w) || w <= 0) w = standard.Width;
                    if (!int.TryParse(Property(o, "MediaSizeHeight"), out var h) || h <= 0) h = standard.Height;
                    if (w > 0 && h > 0) papers.Add(new(id, token[1..token.LastIndexOf('}')], label, w, h));
                    break;
            }
        }
        return new(options.ToImmutable(), papers.ToImmutable(), colors.ToImmutable(), bindings.ToImmutable())
        { Xml = root.ToString(SaveOptions.DisableFormatting) };
    }
}
