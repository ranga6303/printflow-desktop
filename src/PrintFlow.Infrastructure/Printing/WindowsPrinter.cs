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
        using var xml = queue.GetPrintCapabilitiesAsXml();
        var caps = parser.Parse(xml);
        return new(printer, caps, TicketSettings.Read(defaults),
            !(queue.IsPaused || queue.IsOffline || queue.IsInError || queue.IsPendingDeletion), queue.QueueDriver.Name, queue.QueuePort?.Name);
    }
    public void Submit(PrintJobRecord frozen, QueueDetails snapshot, Action validated)
    {
        using var server = new LocalPrintServer();
        using var queue = Open(server, frozen.Printer);
        if (snapshot.Name != frozen.Printer || snapshot.DriverName != queue.QueueDriver.Name)
            throw new InvalidOperationException("Printer driver changed. Load drivers again.");
        var caps = snapshot.Capabilities;
        if (!caps.Papers.Contains(frozen.Config.Paper))
            throw new InvalidOperationException("Media changed. Review settings.");
        var ticket = TicketSettings.Validate(queue, caps, frozen);
        validated();
        queue.CurrentJobSettings.Description = frozen.Id.ToString("N");
        using var pages = new PdfPaginator(frozen);
        PrintQueue.CreateXpsDocumentWriter(queue).Write(pages, ticket);
    }
}
