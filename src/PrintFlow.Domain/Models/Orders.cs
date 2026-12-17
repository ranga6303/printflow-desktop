namespace PrintFlow.Domain.Models;

public sealed record Order(string OrderId, string TokenId, ImmutableArray<OrderItem> Items);
public sealed record OrderItem(string FileKey, string FileName, StudentRequest Request, ImmutableArray<byte> OriginalPdf,
 int PageCount, Orientation SourceOrientation, decimal? QuotedPrice = null);
public sealed record StudentRequest(ColorMode? ColorMode = null, bool? Duplex = null, int? Copies = null, string? PaperSize = null,
 string? PageRange = null, int? PagesPerSheet = null, Orientation? Orientation = null);
public sealed record OperatorOverrides(ColorMode? ColorMode = null, bool? Duplex = null, int? Copies = null, string? PaperSize = null,
 string? PageRange = null, int? PagesPerSheet = null, Orientation? Orientation = null, Sides? Binding = null, string? Tray = null,
 string? PaperType = null, string? Quality = null, Scaling? Scaling = null, bool? Collate = null, PageOrder? Order = null);
public sealed record QueueProfile(string Queue, OperatorOverrides Settings);
public sealed record EffectiveConfig(ColorMode ColorMode, Sides Sides, int Copies, PaperSizeSpec Paper,
 ImmutableArray<int> Pages, int PagesPerSheet, Orientation Orientation, string? Tray, string? PaperType,
 string? Quality, Scaling Scaling, bool Collate, PageOrder Order);
public sealed record PrintRate(ColorMode ColorMode, bool Duplex, string PaperSizeId, string? PaperType, decimal PricePerSheet);
public sealed record ShopPolicy(ImmutableArray<PrintRate> Rates, int FirstPageSec = 60, int PerPageSec = 30);
public sealed record PriceBreakdown(int ImpressionsPerCopy, int SheetsPerCopy, int Copies, decimal Rate, decimal OldPrice, decimal NewPrice)
{
    public int TotalSheets => checked(SheetsPerCopy * Copies);
    public decimal Delta => NewPrice - OldPrice;
}
public sealed record DriverTransform(Orientation Orientation, int PagesPerSheet = 1, int ScalePercent = 100, bool AutoRotate = false);
public sealed record ProcessedPdf(ImmutableArray<byte> Bytes, int Impressions, DriverTransform Ticket);
public sealed record PrintJobRecord(Guid Id, string FileKey, StudentRequest Request, OperatorOverrides Overrides,
 EffectiveConfig Config, PriceBreakdown Price, string Printer, ProcessedPdf Pdf, DateTimeOffset ConfirmedAt);
public sealed record RecoveryPlan(bool Done, string Printer, OperatorOverrides Changes);
