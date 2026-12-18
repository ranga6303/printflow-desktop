using System.Collections.Concurrent;

namespace PrintFlow.Application;

public sealed class QueueDispatch
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> gates = new(StringComparer.OrdinalIgnoreCase);

    public async Task Run(string printer, Func<Task> dispatch, CancellationToken cancellation = default)
    {
        var gate = gates.GetOrAdd(printer, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellation);
        try { await dispatch(); }
        finally { gate.Release(); }
    }
}

public sealed class LastGood<T>(TimeSpan duration, TimeProvider? time = null) where T : class
{
    private readonly Dictionary<string, (T Value, DateTimeOffset At)> values = new();
    public T? Probe(string key, T? value, out bool stale)
    {
        var now = (time ?? TimeProvider.System).GetUtcNow();
        lock (values)
        {
            stale = false;
            if (value != null) values[key] = (value, now);
            else if (values.TryGetValue(key, out var last) && now - last.At < duration)
            {
                stale = true;
                return last.Value;
            }
            return value;
        }
    }
}

public enum Delivery { Sending, SentToPrinter, NeedsAttention, Verified }

public static class JobHealth
{
    public static bool NeedsRecovery(this Delivery state) => state is Delivery.SentToPrinter or Delivery.NeedsAttention;
    public static string Badge(JobProgress job) => job switch
    {
        { Stuck: true } => "Stalled",
        _ when (job.Status & 32) != 0 => "Offline",
        _ when (job.Status & 64) != 0 => "Paper out",
        _ when (job.Status & (2 | 512 | 1024)) != 0 => "Error",
        _ when (job.Status & 1) != 0 => "Paused",
        _ when (job.Status & (128 | 4096)) != 0 => "Sent to printer",
        _ when (job.Status & 8) != 0 => "Spooling",
        _ => "Printing"
    };
}
