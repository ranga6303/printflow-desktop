using System.Collections.Concurrent;

namespace PrintFlow.Application;

// Only immutable snapshots cross threads. No PrintQueue or driver handles survive a probe.
public sealed class DriverCache(IPrinter printers, IQueueProfileStore profiles)
{
    public sealed record Entry(QueueDetails Queue, QueueProfile Profile, bool Stale = false)
    {
        public QueueDetails Filtered { get; } = Profile.Filter(Queue);
    }

    private readonly ConcurrentDictionary<string, Entry> entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, bool> available = new(StringComparer.OrdinalIgnoreCase);
    private readonly LastGood<string[]> lists = new(TimeSpan.FromSeconds(15));
    private readonly SemaphoreSlim reload = new(1);
    private readonly SemaphoreSlim workers = new(4);

    public Entry? Get(string name) => entries.GetValueOrDefault(name);
    public void SetAvailable(string name, bool value) => available[name] = value;
    public QueueDetails[] ActiveQueues() => entries.Values
        .Where(e => !e.Stale && available.GetValueOrDefault(e.Queue.Name, e.Queue.Available))
        .Select(e => e.Filtered).OrderBy(q => q.Name).ToArray();

    public void SaveProfile(QueueProfile profile)
    {
        var entry = Get(profile.Queue) ?? throw new InvalidOperationException("Load this printer first.");
        profiles.Save(profile);
        entries[profile.Queue] = new(entry.Queue, profile, entry.Stale);
    }

    public async Task ReloadAsync(string? only, Action<string[]> listed, Action<string, string?> completed,
        CancellationToken token)
    {
        if (!reload.Wait(0)) return;
        try
        {
            string[] names;
            if (only == null)
            {
                var found = await Task.Run(printers.List, token);
                token.ThrowIfCancellationRequested();
                names = lists.Probe("queues", found.Length > 0 ? found : null, out var stale) ?? [];
                if (stale) throw new InvalidOperationException("Printer list is stale. Try Load drivers again.");
                foreach (var removed in entries.Keys.Except(names, StringComparer.OrdinalIgnoreCase))
                {
                    entries.TryRemove(removed, out _);
                    available.TryRemove(removed, out _);
                }
            }
            else names = [only];

            foreach (var name in names)
                if (Get(name) is { } previous) entries[name] = previous with { Stale = true };
            listed(names);
            await Task.WhenAll(names.Select(LoadOne));
        }
        finally { reload.Release(); }

        async Task LoadOne(string name)
        {
            await workers.WaitAsync(token);
            string? error = null;
            try
            {
                var entry = await Task.Run(() =>
                {
                    var queue = printers.Inspect(name);
                    if (queue.Capabilities.Papers.IsEmpty) throw new InvalidDataException("No usable paper sizes.");
                    return new Entry(queue, profiles.Load(name));
                }, token);
                token.ThrowIfCancellationRequested();
                entries[name] = entry;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                error = e.Message;
                System.Diagnostics.Trace.TraceWarning("Driver load failed for {0}: {1}", name, error);
            }
            finally { workers.Release(); }
            if (!token.IsCancellationRequested) completed(name, error);
        }
    }
}
