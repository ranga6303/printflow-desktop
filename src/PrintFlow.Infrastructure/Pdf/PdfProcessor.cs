using System.Runtime.InteropServices;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
namespace PrintFlow.Infrastructure.Pdf;

public sealed class PdfProcessor : IPdfProcessor
{
    public OrderItem Load(string name, ImmutableArray<byte> original, StudentRequest request)
    {
        using var input = new MemoryStream(ImmutableCollectionsMarshal.AsArray(original)!, false);
        using var doc = Open(input);
        if (doc.PageCount == 0)
            throw new InvalidDataException("Empty PDF.");
        var first = doc.Pages[0];
        bool landscape = (first.Width.Point > first.Height.Point) ^ (Math.Abs(first.Rotate) % 180 == 90);
        return new(Guid.NewGuid().ToString("N"), name, request, original, doc.PageCount, landscape ? Orientation.Landscape : Orientation.Portrait);
    }
    private static PdfDocument Open(Stream input)
    {
        try { return PdfReader.Open(input, PdfDocumentOpenMode.Import); }
        catch (Exception e) when (e.Message.Contains("password", StringComparison.OrdinalIgnoreCase) ||
                                  e.Message.Contains("encrypt", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("This PDF has built-in password protection. Open it and export an unlocked PDF first.");
        }
    }

    public ProcessedPdf Process(OrderItem item, EffectiveConfig c)
    {
        using var input = new MemoryStream(ImmutableCollectionsMarshal.AsArray(item.OriginalPdf)!, false);
        using var form = XPdfForm.FromStream(input);
        using var output = new PdfDocument();
        double width = c.Paper.WidthMicrons * 72d / 25400, height = c.Paper.HeightMicrons * 72d / 25400;
        if ((width > height) != (c.Orientation == Orientation.Landscape))
            (width, height) = (height, width);
        int columns = c.PagesPerSheet == 4 || c.PagesPerSheet == 2 && width > height ? 2 : 1;
        int rows = c.PagesPerSheet / columns;
        const double margin = 18;
        double w = (width - 2 * margin) / columns, h = (height - 2 * margin) / rows;
        if (w <= 0 || h <= 0)
            throw new InvalidOperationException("Invalid sheet dimensions.");
        foreach (var group in c.Pages.Chunk(c.PagesPerSheet))
        {
            var sheet = output.AddPage();
            sheet.Width = XUnit.FromPoint(width);
            sheet.Height = XUnit.FromPoint(height);
            using var g = XGraphics.FromPdfPage(sheet);
            for (int slot = 0; slot < group.Length; slot++)
            {
                form.PageNumber = group[slot];
                double pw = form.PointWidth, ph = form.PointHeight;
                bool rotate = (pw > ph) != (w > h);
                double fit = rotate ? Math.Min(h / pw, w / ph) : Math.Min(w / pw, h / ph);
                if (c.Scaling == Scaling.ActualSize && fit < 1)
                    throw new InvalidOperationException("Actual size would clip. Choose Fit.");
                double scale = c.Scaling == Scaling.Fit ? fit : 1;
                var state = g.Save();
                g.TranslateTransform(margin + (slot % columns + .5) * w, margin + (slot / columns + .5) * h);
                if (rotate)
                    g.RotateTransform(90);
                g.DrawImage(form, -pw * scale / 2, -ph * scale / 2, pw * scale, ph * scale);
                g.Restore(state);
            }
        }
        using var result = new MemoryStream();
        int impressions = output.PageCount;
        try
        {
            output.Save(result, false);
            return new(ImmutableCollectionsMarshal.AsImmutableArray(result.ToArray()), impressions, new(c.Orientation));
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(result.GetBuffer()); }
    }
}
