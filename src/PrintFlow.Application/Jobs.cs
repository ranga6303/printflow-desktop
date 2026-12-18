using System.Collections.Concurrent;
namespace PrintFlow.Application;

public sealed class PricingEstimator : IPricingPolicy
{
    public PriceBreakdown Estimate(EffectiveConfig c, ShopPolicy policy, decimal? oldPrice = null) =>
    Calculate(policy, c.ColorMode, c.Sides != Sides.OneSided, c.Paper.StudentId ?? c.Paper.Id, c.Paper.Key, c.PaperType, c.Pages.Length, c.PagesPerSheet, c.Copies, oldPrice);
    public PriceBreakdown Original(OrderItem file, ShopPolicy policy)
    {
        var s = file.Request;
        if (s.ColorMode == null || s.Duplex == null || s.PaperSize == null)
            throw new InvalidOperationException("Missing student quote.");
        return Calculate(policy, s.ColorMode.Value, s.Duplex.Value, s.PaperSize, null, null,
        ConfigPrecedenceResolver.SelectPages(s.PageRange ?? "ALL", file.PageCount).Length, s.PagesPerSheet ?? 1, s.Copies ?? 1, null);
    }
    private static PriceBreakdown Calculate(ShopPolicy policy, ColorMode color, bool duplex, string id, string? key, string? type, int count, int n, int copies, decimal? oldPrice)
    {
        if (count < 1 || n is not (1 or 2 or 4) || copies < 1)
            throw new ArgumentException("Invalid pricing quantities.");
        var rates = policy.Rates.Where(r => r.ColorMode == color && r.Duplex == duplex && (r.PaperSizeId == id || key != null && r.PaperSizeId == key));
        var rate = rates.SingleOrDefault(r => r.PaperType == type) ?? rates.SingleOrDefault(r => r.PaperType == null);
        if (rate == null || rate.PricePerSheet < 0)
            throw new InvalidOperationException("No valid shop rate for these settings.");
        int impressions = (count + n - 1) / n;
        int sheets = duplex ? (impressions + 1) / 2 : impressions;
        decimal price = rate.PricePerSheet * sheets * copies;
        return new(impressions, sheets, copies, rate.PricePerSheet, oldPrice ?? price, price);
    }
}

public sealed class JobSubmissionService(IPdfProcessor processor, IPricingPolicy pricing, IPrinter printer)
{
    private readonly ConcurrentDictionary<Guid, (PrintJobRecord Job, QueueDetails Snapshot)> confirmed = new();
    private readonly ConcurrentDictionary<Guid, byte> attempted = new();
    public PrintJobRecord Confirm(Guid attempt, QueueDetails queue, QueueProfile profile, OrderItem item, OperatorOverrides changes, ShopPolicy policy, PriceBreakdown approved)
    {
        var config = ConfigPrecedenceResolver.Resolve(queue, profile, item, changes);
        var price = pricing.Estimate(config, policy, approved.OldPrice);
        if (price != approved)
            throw new InvalidOperationException("Price changed. Review the updated quote.");
        var pdf = processor.Process(item, config);
        if (pdf.Bytes.IsDefaultOrEmpty || pdf.Impressions != price.ImpressionsPerCopy || pdf.Ticket != new DriverTransform(config.Orientation))
            throw new InvalidOperationException("Unexpected processed layout.");
        var frozen = new PrintJobRecord(attempt, item.FileKey, item.Request, changes, config, price, queue.Name, pdf, DateTimeOffset.UtcNow);
        if (!confirmed.TryAdd(attempt, (frozen, queue)))
            throw new InvalidOperationException("Already confirmed.");
        return frozen;
    }
    public void Forget(Guid attempt) => confirmed.TryRemove(attempt, out _);

    public void Submit(Guid attempt, Action? validated = null)
    {
        if (!confirmed.TryGetValue(attempt, out var job)) throw new InvalidOperationException("Unknown attempt.");
        if (!attempted.TryAdd(attempt, 0))
            throw new InvalidOperationException("Already attempted. Use recovery.");
        printer.Submit(job.Job, job.Snapshot, validated ?? (() => { }));
    }
}
public static class RecoveryService
{
    public static OperatorOverrides Remap(OperatorOverrides draft, PaperSizeSpec? previous, PrinterCapabilities target)
    {
        string? Map(string? token, params string[] features)
        {
            if (token == null) return null;
            var match = target.Find(token, features);
            if (match != null) return match.Token;
            var local = token[(token.LastIndexOf('}') + 1)..];
            var candidates = target.For(features).Where(o => o.Token.EndsWith("}" + local, StringComparison.Ordinal)).Take(2).ToArray();
            return candidates.Length == 1 ? candidates[0].Token : null;
        }

        var paper = target.ResolvePaper(draft.PaperSize);
        if (previous != null)
        {
            paper = target.Papers.FirstOrDefault(p => p.Key == previous.Key && p.StudentId == previous.StudentId)
                ?? target.ResolvePaper(previous.StudentId)
                ?? target.Papers.FirstOrDefault(p => p.MatchesDimensions(previous.WidthMicrons, previous.HeightMicrons));
        }
        return draft with
        {
            PaperSize = paper?.Key ?? previous?.StudentId ?? previous?.Id,
            Tray = Map(draft.Tray, "PageInputBin", "JobInputBin"),
            PaperType = Map(draft.PaperType, "PageMediaType"),
            Quality = Map(draft.Quality, "PageOutputQuality")
        };
    }

    public static RecoveryPlan Plan(PrintJobRecord job, RecoveryAction action, int? page = null, string? printer = null)
    {
        var c = job.Config;
        var changes = new OperatorOverrides(c.ColorMode, c.Sides != Sides.OneSided, c.Copies, c.Paper.Key, string.Join(",", c.Pages.Order()),
        c.PagesPerSheet, c.Orientation, c.Sides, c.Tray, c.PaperType, c.Quality, c.Scaling, c.Collate, c.Order);
        return action switch
        {
            RecoveryAction.MarkDone => new(true, job.Printer, changes),
            RecoveryAction.ReprintFull => new(false, job.Printer, changes),
            RecoveryAction.ReprintFromPage when page.HasValue && c.Pages.Contains(page.Value) =>
            new(false, job.Printer, changes with
            {
                PageRange = string.Join(",", c.Pages.SkipWhile(x => x != page).Order())
            }),
            RecoveryAction.MoveToPrinter when !string.IsNullOrWhiteSpace(printer) && printer != job.Printer => new(false, printer, changes),
            _ => throw new ArgumentException("Select another printer or enter an original page in the job.")
        };
    }
}
