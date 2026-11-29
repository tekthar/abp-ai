using System.IO.Compression;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using A = DocumentFormat.OpenXml.Drawing;
using DW = DocumentFormat.OpenXml.Drawing.Wordprocessing;
using PIC = DocumentFormat.OpenXml.Drawing.Pictures;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace AbpDocuments.Tests;

/// <summary>Files made in the tests: PDFs with a text layer or only an image, Word files with headings, breaks and tables, a picture.</summary>
internal static class TestFiles
{
    /// <summary>A PDF whose pages each have a heading (large) and lines of body text.</summary>
    public static byte[] Pdf(params (string Heading, string[] Lines)[] pages)
    {
        PdfDocumentBuilder builder = new();
        PdfDocumentBuilder.AddedFont font = builder.AddStandard14Font(Standard14Font.Helvetica);
        foreach ((string heading, string[] lines) in pages)
        {
            PdfPageBuilder page = builder.AddPage(UglyToad.PdfPig.Content.PageSize.A4);
            page.AddText(heading, 22, new PdfPoint(40, 780), font);
            double y = 740;
            foreach (string line in lines)
            {
                page.AddText(line, 11, new PdfPoint(40, y), font);
                y -= 15;
            }
        }

        return builder.Build();
    }

    /// <summary>
    /// An A4 PDF page with a heading, a line of text, a chart's picture (200 by 150 points, at 100, 450 from the bottom
    /// left) with its caption under it, and a small logo that isn't a figure.
    /// </summary>
    public static byte[] PdfWithFigure(string caption = "Figure 1: Sales by quarter", string? captionGoesOn = null)
    {
        PdfDocumentBuilder builder = new();
        PdfDocumentBuilder.AddedFont font = builder.AddStandard14Font(Standard14Font.Helvetica);
        PdfPageBuilder page = builder.AddPage(UglyToad.PdfPig.Content.PageSize.A4);
        page.AddText("Quarterly report", 22, new PdfPoint(40, 780), font);
        page.AddText("Sales grew in every quarter of 2026.", 11, new PdfPoint(40, 740), font);
        page.AddPng(Png(64), new PdfRectangle(100, 450, 300, 600));
        page.AddText(caption, 10, new PdfPoint(100, 430), font);
        if (captionGoesOn is not null)
        {
            page.AddText(captionGoesOn, 10, new PdfPoint(100, 418), font);
        }

        // The next paragraph right under the caption, as a browser prints it: not part of the caption.
        page.AddText("The market expects the same next year.", 11, new PdfPoint(40, 402), font);
        page.AddPng(Png(8), new PdfRectangle(540, 800, 560, 820));
        return builder.Build();
    }

    /// <summary>
    /// A PDF written by hand whose picture says it is 40,000 by 40,000 pixels, its stream a megabyte of zeros packed
    /// small: decoding it would want gigabytes. With text on the page, or without (a scanned page).
    /// </summary>
    public static byte[] PdfWithHugeImage(bool withText)
    {
        using MemoryStream packedStream = new();
        using (ZLibStream z = new(packedStream, CompressionLevel.Optimal, leaveOpen: true))
        {
            z.Write(new byte[1024 * 1024]);
        }

        byte[] packed = packedStream.ToArray();
        string content = "q 400 0 0 300 100 400 cm /Im1 Do Q"
            + (withText ? "\nBT /F1 12 Tf 40 780 Td (A page of text with a picture that says it is enormous.) Tj ET" : "");
        static byte[] Ascii(string s) => System.Text.Encoding.ASCII.GetBytes(s);
        List<byte[]> objects =
        [
            Ascii("<< /Type /Catalog /Pages 2 0 R >>"),
            Ascii("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            Ascii("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 5 0 R >> /XObject << /Im1 4 0 R >> >> /Contents 6 0 R >>"),
            [.. Ascii($"<< /Type /XObject /Subtype /Image /Width 40000 /Height 40000 /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /FlateDecode /Length {packed.Length} >>\nstream\n"),
                .. packed, .. Ascii("\nendstream")],
            Ascii("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"),
            Ascii($"<< /Length {content.Length} >>\nstream\n{content}\nendstream"),
        ];
        using MemoryStream pdf = new();
        void Write(string s) => pdf.Write(Ascii(s));
        Write("%PDF-1.7\n");
        List<long> offsets = [];
        for (int i = 0; i < objects.Count; i++)
        {
            offsets.Add(pdf.Position);
            Write($"{i + 1} 0 obj\n");
            pdf.Write(objects[i]);
            Write("\nendobj\n");
        }

        long xref = pdf.Position;
        Write($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (long offset in offsets)
        {
            Write($"{offset:D10} 00000 n \n");
        }

        Write($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return pdf.ToArray();
    }

    /// <summary>A PDF of one page that's only a picture: a scanned page.</summary>
    public static byte[] ScannedPdf()
    {
        PdfDocumentBuilder builder = new();
        PdfPageBuilder page = builder.AddPage(UglyToad.PdfPig.Content.PageSize.A4);
        page.AddPng(Png(), new PdfRectangle(40, 40, 540, 780));
        return builder.Build();
    }

    /// <summary>A Word file: a title, paragraphs, a table, and a page break before its second part.</summary>
    public static byte[] Word(string title, string first, string afterBreakHeading, string afterBreak, string[][]? table = null)
    {
        using MemoryStream stream = new();
        using (WordprocessingDocument doc = WordprocessingDocument.Create(stream, WordprocessingDocumentType.Document))
        {
            MainDocumentPart main = doc.AddMainDocumentPart();
            StyleDefinitionsPart styles = main.AddNewPart<StyleDefinitionsPart>();
            styles.Styles = new Styles(
                new Style(new StyleName { Val = "heading 1" }) { StyleId = "Heading1", Type = StyleValues.Paragraph },
                new Style(new StyleName { Val = "heading 2" }) { StyleId = "Heading2", Type = StyleValues.Paragraph });
            Body body = new(
                new Paragraph(new ParagraphProperties(new ParagraphStyleId { Val = "Heading1" }), new Run(new Text(title))),
                new Paragraph(new Run(new Text(first))));
            if (table is not null)
            {
                body.Append(new Table(table.Select(row => new TableRow(row.Select(cell => new TableCell(new Paragraph(new Run(new Text(cell)))))))));
            }

            body.Append(
                new Paragraph(new Run(new Break { Type = BreakValues.Page })),
                new Paragraph(new ParagraphProperties(new ParagraphStyleId { Val = "Heading2" }), new Run(new Text(afterBreakHeading))),
                new Paragraph(new Run(new Text(afterBreak))));
            main.Document = new DocumentFormat.OpenXml.Wordprocessing.Document(body);
        }

        return stream.ToArray();
    }

    /// <summary>A Word file with a heading, a picture shown 2 inches wide, a caption in Word's caption style under it, and text after.</summary>
    public static byte[] WordWithFigure(string caption = "Figure 1: Sales by quarter", string? alt = null, bool styled = true)
    {
        using MemoryStream stream = new();
        using (WordprocessingDocument doc = WordprocessingDocument.Create(stream, WordprocessingDocumentType.Document))
        {
            MainDocumentPart main = doc.AddMainDocumentPart();
            StyleDefinitionsPart styles = main.AddNewPart<StyleDefinitionsPart>();
            styles.Styles = new Styles(
                new Style(new StyleName { Val = "heading 1" }) { StyleId = "Heading1", Type = StyleValues.Paragraph },
                new Style(new StyleName { Val = "caption" }) { StyleId = "Beschriftung", Type = StyleValues.Paragraph });
            ImagePart image = main.AddImagePart(ImagePartType.Png);
            using (MemoryStream png = new(Png(64)))
            {
                image.FeedData(png);
            }

            main.Document = new DocumentFormat.OpenXml.Wordprocessing.Document(new Body(
                new Paragraph(new ParagraphProperties(new ParagraphStyleId { Val = "Heading1" }), new Run(new Text("Report"))),
                new Paragraph(new Run(new Text("Sales grew in 2026."))),
                new Paragraph(new Run(Picture(main.GetIdOfPart(image), 1_828_800, 1_371_600, alt))),
                new Paragraph(new ParagraphProperties(new ParagraphStyleId { Val = styled ? "Beschriftung" : "Normal" }), new Run(new Text(caption))),
                new Paragraph(new Run(new Text("After the figure.")))));
        }

        return stream.ToArray();
    }

    /// <summary>
    /// A Word file as Word saves it, its pages where it last laid them out (w:lastRenderedPageBreak): one, a page break
    /// then two, a page with nothing read on it, then four.
    /// </summary>
    public static byte[] WordRendered()
    {
        using MemoryStream stream = new();
        using (WordprocessingDocument doc = WordprocessingDocument.Create(stream, WordprocessingDocumentType.Document))
        {
            MainDocumentPart main = doc.AddMainDocumentPart();
            main.Document = new DocumentFormat.OpenXml.Wordprocessing.Document(new Body(
                new Paragraph(new Run(new Text("One.")), new Run(new Break { Type = BreakValues.Page })),
                new Paragraph(new Run(new LastRenderedPageBreak(), new Text("Two, on the second page."))),
                new Paragraph(new Run(new LastRenderedPageBreak())),
                new Paragraph(new Run(new LastRenderedPageBreak(), new Text("Four, on the fourth page.")))));
        }

        return stream.ToArray();
    }

    private static Drawing Picture(string relationshipId, long cx, long cy, string? alt) =>
        new(new DW.Inline(
            new DW.Extent { Cx = cx, Cy = cy },
            new DW.DocProperties { Id = 1U, Name = "Picture 1", Description = alt },
            new A.Graphic(new A.GraphicData(
                new PIC.Picture(
                    new PIC.NonVisualPictureProperties(new PIC.NonVisualDrawingProperties { Id = 0U, Name = "chart.png" }, new PIC.NonVisualPictureDrawingProperties()),
                    new PIC.BlipFill(new A.Blip { Embed = relationshipId }, new A.Stretch(new A.FillRectangle())),
                    new PIC.ShapeProperties(new A.Transform2D(new A.Offset { X = 0, Y = 0 }, new A.Extents { Cx = cx, Cy = cy }),
                        new A.PresetGeometry { Preset = A.ShapeTypeValues.Rectangle })))
            { Uri = "http://schemas.openxmlformats.org/drawingml/2006/picture" })));

    /// <summary>A zip that isn't a Word file.</summary>
    public static byte[] Zip()
    {
        using MemoryStream stream = new();
        using (ZipArchive zip = new(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using StreamWriter w = new(zip.CreateEntry("readme.txt").Open());
            w.Write("hello");
        }

        return stream.ToArray();
    }

    /// <summary>A grey PNG of so many pixels each way (8 by default), made here (IHDR, a zlib IDAT, IEND, each with its CRC).</summary>
    public static byte[] Png(int size = 8)
    {
        using MemoryStream raw = new();
        for (int y = 0; y < size; y++)
        {
            raw.WriteByte(0); // no filter
            for (int x = 0; x < size * 3; x++)
            {
                raw.WriteByte(128);
            }
        }

        using MemoryStream packed = new();
        using (ZLibStream z = new(packed, CompressionLevel.Optimal, leaveOpen: true))
        {
            raw.Position = 0;
            raw.CopyTo(z);
        }

        using MemoryStream png = new();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        Chunk(png, "IHDR", [0, 0, 0, (byte)size, 0, 0, 0, (byte)size, 8, 2, 0, 0, 0]);
        Chunk(png, "IDAT", packed.ToArray());
        Chunk(png, "IEND", []);
        return png.ToArray();
    }

    private static void Chunk(Stream png, string type, byte[] data)
    {
        byte[] typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
        png.Write([(byte)(data.Length >> 24), (byte)(data.Length >> 16), (byte)(data.Length >> 8), (byte)data.Length]);
        png.Write(typeBytes);
        png.Write(data);
        uint crc = Crc([.. typeBytes, .. data]);
        png.Write([(byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc]);
    }

    private static uint Crc(byte[] bytes)
    {
        uint c = 0xFFFFFFFF;
        foreach (byte b in bytes)
        {
            c ^= b;
            for (int k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            }
        }

        return c ^ 0xFFFFFFFF;
    }
}
