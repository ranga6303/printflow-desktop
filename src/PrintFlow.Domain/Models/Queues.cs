namespace PrintFlow.Domain.Models;

public sealed record PaperSizeSpec(string Id, string NamespaceUri, string DisplayName, int WidthMicrons, int HeightMicrons)
{
    public string Key => $"{{{NamespaceUri}}}{Id}";
    private static readonly (string Name, int Width, int Height)[] Standard =
    [
        ("A4", 210000, 297000),
        ("IndianLegal", 215000, 345000),
        ("NorthAmericaLegal", 215900, 355600)
    ];

    public static (string? Name, int Width, int Height) ByName(string id) =>
        Standard.FirstOrDefault(s => s.Name == (id == "ISOA4" ? "A4" : id));

    public bool MatchesDimensions(int width, int height) =>
        Math.Abs(WidthMicrons - width) <= 2000 && Math.Abs(HeightMicrons - height) <= 2000;

    // Measured stock takes precedence if a driver mislabels one of the two Legal sizes.
    public string? StudentId => Standard.FirstOrDefault(s => MatchesDimensions(s.Width, s.Height)).Name ?? ByName(Id).Name;

    public override string ToString()
    {
        var label = System.Text.RegularExpressions.Regex.Replace(DisplayName,
            @"(?i)\s*[\(\[]?\s*\d+(?:[.,]\d+)?\s*(?:mm)?\s*[x×]\s*\d+(?:[.,]\d+)?\s*mm\s*[\)\]]?", " ").Trim(' ', '·', '-');
        return $"{(label.Length == 0 ? Id : label)} {WidthMicrons / 1000m} × {HeightMicrons / 1000m} mm";
    }
}
public sealed record NativeOption(string Feature, string Token, string Label, string? Constraint, string? OptionXml = null);
public sealed record PrinterCapabilities(ImmutableArray<NativeOption> Options, ImmutableArray<PaperSizeSpec> Papers,
 ImmutableDictionary<string, ColorMode> Colors, ImmutableDictionary<string, Sides> Bindings)
{
    public string? Xml { get; init; }
    public IEnumerable<NativeOption> For(params string[] features) => Options.Where(x => x.Constraint == null &&
    features.Contains(x.Feature[(x.Feature.LastIndexOf('}') + 1)..]));
    public PaperSizeSpec? ResolvePaper(string? id)
    {
        if (id == null) return null;
        var standard = PaperSizeSpec.ByName(id).Name;
        if (standard != null)
            return Papers.Where(p => p.StudentId == standard).OrderByDescending(p => p.Id == id).FirstOrDefault();
        return Papers.FirstOrDefault(p => p.Key == id) ?? Papers.SingleOrDefault(p => p.Id == id);
    }

    public NativeOption? Find(string? value, params string[] features) => For(features).FirstOrDefault(o => o.Token == value);
}
public sealed record QueueDetails(string Name, PrinterCapabilities Capabilities, OperatorOverrides Defaults,
    bool Available = true, string? DriverName = null, string? PortName = null);
public sealed record JobProgress(uint Id, string Document, uint Status, uint PagesPrinted, bool Stuck);
public sealed record QueueSnapshot(string Queue, PrinterState State, ImmutableArray<JobProgress> Jobs, string? Error = null);
public sealed record PreferenceResult(bool Saved, string Message, OperatorOverrides? ReadBack);
