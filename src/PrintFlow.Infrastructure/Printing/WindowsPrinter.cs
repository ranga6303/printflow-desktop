using System.Printing;
using PrintFlow.Infrastructure.Pdf;
namespace PrintFlow.Infrastructure.Printing;

public sealed class WindowsPrinter(ICapabilityParser parser) : IPrinter
{
    public string[] List()
    {
        using var server = new LocalPrintServer();
        using var queues = server.GetPrintQueues([EnumeratedPrintQueueTypes.Local, EnumeratedPrintQueueTypes.Connections]);
        return queues.Select(q => q.FullName).Distinct().Order().ToArray();
    }
    private readonly Storage.JsonQueueProfileStore profiles = new();
    private readonly LastGood<QueueDetails> cache = new(TimeSpan.FromSeconds(30));
    public QueueDetails[] ActiveQueues()
    {
        using var server = new LocalPrintServer();
        var active = new List<QueueDetails>();
        foreach (var name in List())
        {
            try
            {
                using var queue = Open(server, name);
                queue.Refresh();
                if (queue.IsOffline || queue.IsPaused || queue.IsInError || queue.IsPendingDeletion) continue;
                var probe = new QueueDetails(name, Capabilities(queue), TicketSettings.Read(queue.UserPrintTicket ?? queue.DefaultPrintTicket));
                var current = cache.Probe(name, probe.Capabilities.Papers.IsEmpty ? null : probe, out _);
                if (current != null) active.Add(profiles.Load(name).Filter(current));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Trace.TraceWarning("Cannot inspect queue {0}: {1}", name, ex.Message);
            }
        }
        return active.ToArray();
    }

    private PrinterCapabilities Capabilities(PrintQueue queue)
    {
        using var xml = queue.GetPrintCapabilitiesAsXml();
        return parser.Parse(xml);
    }
    private static PrintQueue Open(PrintServer server, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var queue = server.GetPrintQueue(name);
        if (!string.Equals(queue.FullName, name, StringComparison.OrdinalIgnoreCase))
        {
            queue.Dispose();
            throw new InvalidOperationException("Queue identity mismatch.");
        }
        return queue;
    }
    public QueueDetails Inspect(string printer)
    {
        using var server = new LocalPrintServer();
        using var queue = Open(server, printer);
        var defaults = queue.UserPrintTicket ?? queue.DefaultPrintTicket ?? throw new InvalidOperationException("Missing defaults.");
        return new(printer, Capabilities(queue), TicketSettings.Read(defaults));
    }
    public void Submit(PrintJobRecord frozen)
    {
        using var server = new LocalPrintServer();
        using var queue = Open(server, frozen.Printer);
        var caps = Capabilities(queue);
        if (!caps.Papers.Contains(frozen.Config.Paper))
            throw new InvalidOperationException("Media changed. Review settings.");
        var ticket = TicketSettings.Validate(queue, caps, frozen);
        queue.CurrentJobSettings.Description = frozen.Id.ToString("N");
        using var pages = new PdfPaginator(frozen);
        PrintQueue.CreateXpsDocumentWriter(queue).Write(pages, ticket);
    }
}
