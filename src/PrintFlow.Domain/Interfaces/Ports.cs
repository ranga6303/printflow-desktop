namespace PrintFlow.Domain.Interfaces;

public interface IPrinter
{
    string[] List();
    QueueDetails Inspect(string printer);
    void Submit(PrintJobRecord frozen, QueueDetails snapshot, Action validated);
}
public interface ICapabilityParser
{
    PrinterCapabilities Parse(Stream xml);
}
public interface IDevModeService
{
    PreferenceResult Show(string printer, nint owner);
}
public interface IPdfProcessor
{
    OrderItem Load(string name, ImmutableArray<byte> original, StudentRequest request);
    ProcessedPdf Process(OrderItem item, EffectiveConfig config);
}
public interface ISpoolerMonitor
{
    event Action<QueueSnapshot>? Alert;
    Task WatchAsync(string queue, int firstPageSec, int perPageSec, Action<QueueSnapshot> publish, CancellationToken token);
}
public interface IOrderApiClient
{
    Task<Order[]> Orders(string shopId, CancellationToken token);
    Task<ShopPolicy> Policy(string shopId, CancellationToken token);
    Task Status(string orderId, string status, CancellationToken token);
}
public interface IQueueProfileStore
{
    QueueProfile Load(string queue);
    void Save(QueueProfile profile);
}
public interface IPricingPolicy
{
    PriceBreakdown Estimate(EffectiveConfig config, ShopPolicy policy, decimal? oldPrice);
}
