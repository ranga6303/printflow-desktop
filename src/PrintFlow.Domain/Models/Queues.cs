namespace PrintFlow.Domain.Models;

public sealed record PaperSizeSpec(string Id, string NamespaceUri, string DisplayName, int WidthMicrons, int HeightMicrons)
{
    public string Key => $"{{{NamespaceUri}}}{Id}";
    public override string ToString() => $"{DisplayName} · {WidthMicrons / 1000m} × {HeightMicrons / 1000m} mm";
}
public sealed record NativeOption(string Feature, string Token, string Label, string? Constraint);
public sealed record PrinterCapabilities(ImmutableArray<NativeOption> Options, ImmutableArray<PaperSizeSpec> Papers,
 ImmutableDictionary<string, ColorMode> Colors, ImmutableDictionary<string, Sides> Bindings)
{
    public IEnumerable<NativeOption> For(params string[] features) => Options.Where(x => x.Constraint == null &&
    features.Contains(x.Feature[(x.Feature.LastIndexOf('}') + 1)..]));
    public NativeOption? Find(string? value, params string[] features) => For(features).FirstOrDefault(o => o.Token == value);
}
public sealed record QueueDetails(string Name, PrinterCapabilities Capabilities, OperatorOverrides Defaults);
public sealed record JobProgress(uint Id, string Document, uint Status, uint PagesPrinted, bool Stuck);
public sealed record QueueSnapshot(string Queue, PrinterState State, ImmutableArray<JobProgress> Jobs, string? Error = null);
public sealed record PreferenceResult(bool Saved, string Message, OperatorOverrides? ReadBack);
