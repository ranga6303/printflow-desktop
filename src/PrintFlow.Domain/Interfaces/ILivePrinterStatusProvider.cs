namespace PrintFlow.Domain.Interfaces;

public enum LiveJobState { Pending, Processing, Stopped, Completed }

public sealed record LivePrinterStatus(Guid Attempt, LiveJobState State, int? ImpressionsCompleted = null);

public interface ILivePrinterStatusProvider
{
    string Label { get; }
    // Return only unambiguous observations of requested attempt IDs. Empty means use the spooler.
    Task<IReadOnlyList<LivePrinterStatus>> QueryAsync(QueueDetails printer,
        IReadOnlyCollection<Guid> attempts, CancellationToken cancellation);
}
