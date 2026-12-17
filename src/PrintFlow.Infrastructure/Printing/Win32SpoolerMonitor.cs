using System.Runtime.InteropServices;
using static PrintFlow.Infrastructure.Printing.WinSpool;
namespace PrintFlow.Infrastructure.Printing;

public sealed class Win32SpoolerMonitor : ISpoolerMonitor
{
    public event Action<QueueSnapshot>? Alert;

    // Public fields used from the x64 Windows SDK layouts.
    [StructLayout(LayoutKind.Explicit, Size = 136)]
    private struct PrinterInfo2
    {
        [FieldOffset(124)] public uint Status;
    }
    [StructLayout(LayoutKind.Explicit, Size = 160)]
    private struct JobInfo2
    {
        [FieldOffset(0)] public uint Id;
        [FieldOffset(32)] public nint Document;
        [FieldOffset(104)] public uint Status;
        [FieldOffset(132)] public Guid Submitted;
        [FieldOffset(152)] public uint PagesPrinted;
    }
    public static PrinterState Map(uint status, IReadOnlyCollection<JobProgress> jobs)
    {
        var active = jobs.Where(j => (j.Status & (128 | 256 | 4096)) == 0).ToArray();
        if ((status & 0x80) != 0 || jobs.Any(j => (j.Status & 32) != 0))
            return PrinterState.Offline;
        if ((status & (2 | 8 | 16 | 32 | 64 | 0x800 | 0x1000 | 0x10000 | 0x40000 | 0x100000 | 0x200000 | 0x400000)) != 0 ||
        jobs.Any(j => j.Stuck || (j.Status & (2 | 64 | 512 | 1024)) != 0))
            return PrinterState.NeedsAttention;
        if ((status & 1) != 0 || jobs.Any(j => (j.Status & 1) != 0))
            return PrinterState.Paused;
        return active.Length > 0 || (status & (0x200 | 0x400 | 0x4000)) != 0 ? PrinterState.Running : PrinterState.Idle;
    }
    public Task WatchAsync(string queue, int firstPageSec, int perPageSec, Action<QueueSnapshot> publish, CancellationToken token) => Task.Run(async () =>
    {
        var beats = new Dictionary<(uint, Guid), (uint Pages, long Time)>();
        var alerted = new HashSet<uint>();
        PrinterState? last = null;
        while (!token.IsCancellationRequested)
        {
            QueueSnapshot snapshot;
            try
            {
                using var handle = Open(queue);
                var status = Query((nint p, int n, out int needed) => GetPrinterW(handle, 2, p, n, out needed), p => Marshal.PtrToStructure<PrinterInfo2>(p).Status);
                int count = 0;
                var seen = new HashSet<(uint, Guid)>();
                var rows = Query(
                    (nint p, int n, out int needed) => EnumJobsW(handle, 0, uint.MaxValue, 2, p, n, out needed, out count),
                    ptr =>
                    {
                        var jobs = ImmutableArray.CreateBuilder<JobProgress>(count);
                        for (int i = 0; i < count; i++)
                        {
                            var j = Marshal.PtrToStructure<JobInfo2>(ptr + i * Marshal.SizeOf<JobInfo2>());
                            var key = (j.Id, j.Submitted);
                            seen.Add(key);
                            long now = Environment.TickCount64;
                            const uint pausedOrTerminal = 1 | 4 | 128 | 256 | 4096;
                            bool waiting = (status & 1) != 0 || (j.Status & pausedOrTerminal) != 0 ||
                                (i > 0 && (j.Status & 16) == 0);
                            if (waiting || !beats.TryGetValue(key, out var beat) || beat.Pages != j.PagesPrinted)
                                beats[key] = beat = (j.PagesPrinted, now);
                            bool stuck = now - beat.Time >= 1000L * (j.PagesPrinted == 0 ? firstPageSec : perPageSec);
                            jobs.Add(new(j.Id, Marshal.PtrToStringUni(j.Document) ?? "", j.Status, j.PagesPrinted, stuck));
                        }
                        return jobs.MoveToImmutable();
                    });
                foreach (var old in beats.Keys.Except(seen).ToArray())
                    beats.Remove(old);
                snapshot = new(queue, Map(status, rows), rows);
            }
            catch (Exception ex) { snapshot = new(queue, PrinterState.NeedsAttention, [], ex.Message); }
            if (token.IsCancellationRequested)
                break;
            publish(snapshot);
            var ids = snapshot.Jobs.Where(j => j.Stuck).Select(j => j.Id).ToHashSet();
            if (ids.Except(alerted).Any() || (last != snapshot.State && snapshot.State is PrinterState.Offline or PrinterState.NeedsAttention))
                Alert?.Invoke(snapshot);
            alerted = ids;
            last = snapshot.State;
            await Task.Delay(1500, token);
        }
    }, token);
}
