using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
namespace PrintFlow.Infrastructure.Pdf;

// PDFium retains the original pointer until the document is closed.
public sealed class PdfPaginator : DocumentPaginator, IDisposable
{
    private static readonly object Gate = new();
    private GCHandle data;
    private nint document;
    static PdfPaginator() => FPDF_InitLibrary();
    public PdfPaginator(PrintJobRecord job) : this(job.Config, job.Pdf) { }
    public PdfPaginator(EffectiveConfig config, ProcessedPdf pdf)
    {
        double w = config.Paper.WidthMicrons * 96d / 25400, h = config.Paper.HeightMicrons * 96d / 25400;
        if ((w > h) != (config.Orientation == Orientation.Landscape))
            (w, h) = (h, w);
        PageSize = new(w, h);
        var bytes = System.Runtime.InteropServices.ImmutableCollectionsMarshal.AsArray(pdf.Bytes)!;
        data = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            lock (Gate)
            {
                document = FPDF_LoadMemDocument64(data.AddrOfPinnedObject(), (nuint)bytes.Length, 0);
                if (document == 0 || FPDF_GetPageCount(document) != pdf.Impressions)
                    throw new InvalidDataException("Processed PDF failed verification.");
            }
            PageCount = pdf.Impressions;
        }
        catch { Dispose(); throw; }
    }
    public override bool IsPageCountValid => true;
    public override int PageCount
    {
        get;
    }
    public override Size PageSize
    {
        get; set;
    }
    public override IDocumentPaginatorSource Source => null!;
    public override DocumentPage GetPage(int pageNumber)
    {
        if (pageNumber < 0 || pageNumber >= PageCount)
            return DocumentPage.Missing;
        int width = checked((int)Math.Round(PageSize.Width * 300 / 96)), height = checked((int)Math.Round(PageSize.Height * 300 / 96));
        if ((long)width * height > 40000000)
            throw new InvalidOperationException("Sheet exceeds raster limit.");
        var pixels = new byte[checked(width * height * 4)];
        try
        {
            return Render(pageNumber, width, height, pixels);
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(pixels); }
    }
    private DocumentPage Render(int pageNumber, int width, int height, byte[] pixels)
    {
        Array.Fill(pixels, (byte)255);
        lock (Gate)
        {
            var page = FPDF_LoadPage(document, pageNumber);
            if (page == 0)
                throw new InvalidDataException("Cannot load sheet.");
            try
            {
                var pin = GCHandle.Alloc(pixels, GCHandleType.Pinned);
                try
                {
                    var bitmap = FPDFBitmap_CreateEx(width, height, 3, pin.AddrOfPinnedObject(), width * 4);
                    if (bitmap == 0)
                        throw new InvalidOperationException("PDF bitmap allocation failed.");
                    try
                    {
                        FPDF_RenderPageBitmap(bitmap, page, 0, 0, width, height, 0, 0x801);
                    }
                    finally { FPDFBitmap_Destroy(bitmap); }
                }
                finally { pin.Free(); }
            }
            finally { FPDF_ClosePage(page); }
        }
        var image = BitmapSource.Create(width, height, 300, 300, PixelFormats.Bgr32, null, pixels, width * 4);
        image.Freeze();
        var visual = new DrawingVisual();
        var bounds = new Rect(PageSize);
        using (var drawing = visual.RenderOpen())
            drawing.DrawImage(image, bounds);
        return new(visual, PageSize, bounds, bounds);
    }
    public void Dispose()
    {
        lock (Gate)
        {
            if (document != 0)
                FPDF_CloseDocument(document);
            document = 0;
            if (data.IsAllocated)
                data.Free();
        }
    }
    [DllImport("pdfium")] private static extern void FPDF_InitLibrary();
    [DllImport("pdfium")] private static extern nint FPDF_LoadMemDocument64(nint data, nuint size, nint password);
    [DllImport("pdfium")] private static extern int FPDF_GetPageCount(nint doc);
    [DllImport("pdfium")] private static extern nint FPDF_LoadPage(nint doc, int index);
    [DllImport("pdfium")] private static extern void FPDF_ClosePage(nint page);
    [DllImport("pdfium")] private static extern void FPDF_CloseDocument(nint doc);
    [DllImport("pdfium")] private static extern nint FPDFBitmap_CreateEx(int w, int h, int format, nint buffer, int stride);
    [DllImport("pdfium")] private static extern void FPDFBitmap_Destroy(nint bitmap);
    [DllImport("pdfium")] private static extern void FPDF_RenderPageBitmap(nint bitmap, nint page, int x, int y, int w, int h, int rotation, int flags);
}
