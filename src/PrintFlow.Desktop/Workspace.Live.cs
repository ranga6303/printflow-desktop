namespace PrintFlow.Desktop;

public sealed partial class Workspace
{
    private readonly ILivePrinterStatusProvider? live;
    private readonly HashSet<string> polling = [];
    private readonly Dictionary<string, (long Time, LivePrinterStatus[] Jobs)> observations = [];

    private LivePrinterStatus[] Recent(string queue) =>
        observations.TryGetValue(queue, out var sample) && Environment.TickCount64 - sample.Time < 8000
            ? sample.Jobs : [];

    private string MonitorLabel(string queue) => Recent(queue).Length > 0 ? live!.Label : "Spooler";
    private LivePrinterStatus? Live(PrintJobRecord job) =>
        Recent(job.Printer).FirstOrDefault(j => j.Attempt == job.Id);

    public async Task RefreshLiveStatusAsync(string queue)
    {
        if (live == null || lifetime.IsCancellationRequested || drivers.Get(queue) is not { Stale: false } entry
            || !polling.Add(queue)) return;
        try
        {
            var pending = frozen.Where(p => p.Value.Printer == queue && !busy.Contains(p.Key)
                && deliveries.GetValueOrDefault(p.Key) == Delivery.SentToPrinter)
                .ToDictionary(p => p.Value.Id, p => p.Key);
            if (pending.Count == 0) return;
            var token = lifetime.Token;
            IReadOnlyList<LivePrinterStatus> results;
            try { results = await live.QueryAsync(entry.Queue, pending.Keys, token); }
            catch (Exception error)
            {
                System.Diagnostics.Trace.TraceWarning("Live query for {0} failed ({1}). Using spooler.", queue, error.GetType().Name);
                results = [];
            }
            if (token.IsCancellationRequested || drivers.Get(queue) is not { Stale: false } latest
                || latest.Queue.PortName != entry.Queue.PortName) return;

            var current = results.Where(j => pending.TryGetValue(j.Attempt, out var f)
                && frozen.GetValueOrDefault(f)?.Id == j.Attempt && !busy.Contains(f)
                && deliveries.GetValueOrDefault(f) == Delivery.SentToPrinter).ToArray();
            observations[queue] = (Environment.TickCount64, current);
            foreach (var status in current.Where(j => j.State == LiveJobState.Completed))
            {
                var file = pending[status.Attempt];
                if (CanRecover(file, frozen[file])) Guard(() => Verify(file));
            }
            UpdateActivity();
        }
        finally { polling.Remove(queue); }
    }
}
