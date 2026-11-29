using System.Text;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using PdfPage = UglyToad.PdfPig.Content.Page;
using PdfWord = UglyToad.PdfPig.Content.Word;

namespace AbpDocuments.Reading;

/// <summary>
/// A word's place: where it is in its page's text (its first character and how many), and its box on the page as it's
/// shown (x, y, width, height, from 0 to 1 from the top left).
/// </summary>
public readonly record struct SourceWord(int Start, int Length, float X, float Y, float Width, float Height);

/// <summary>A picture in a file that counts as a figure: its image, its place on the page (null when the file says none), and the document's own words for it.</summary>
/// <param name="Label">Its caption's label (<c>Figure 3</c>), when it has one.</param>
public sealed record SourceFigure(byte[] Image, string ContentType, float[]? Box, string? Caption, string? Label);

/// <summary>
/// A page as a file gives it: its text (headings as Markdown's <c>#</c> lines), or, for a scanned page or a picture,
/// the image a model must read. A PDF page also gives its size, where each of its words is, and its figures; a Word
/// page its figures.
/// </summary>
public sealed record SourcePage(int Number, string Text, byte[]? Image = null, string? ImageType = null)
{
    public bool NeedsModel => Image is not null;

    /// <summary>A PDF page's size as it's shown, in points.</summary>
    public float? Width { get; init; }

    public float? Height { get; init; }

    /// <summary>A PDF page's words, in the order of its text.</summary>
    public IReadOnlyList<SourceWord> Words { get; init; } = [];

    public IReadOnlyList<SourceFigure> Figures { get; init; } = [];
}

/// <summary>A file that can't be read: damaged, protected, or over a limit. The document fails with the message.</summary>
public sealed class DocumentUnreadableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// How much of a file is read: pages, characters in all and on one page, and a Word file's unzipped bytes; which
/// pictures are figures (their share of a PDF page, their pixels each way, how many a document keeps); and the most
/// pixels a PDF's picture may say it has before it's decoded, and the most bytes a figure's image may have to be kept.
/// </summary>
public sealed record ReadLimits(int MaxPages, int MaxCharacters = 2_000_000, int MaxPageCharacters = 500_000, long MaxUnzippedBytes = 100L * 1024 * 1024,
    double MinFigureShare = 0.02, int MinFigurePixels = 32, int MaxFigures = 100, long MaxImagePixels = 40_000_000, long MaxFigureBytes = 10L * 1024 * 1024)
{
    /// <summary>The most a zip's entry may grow on unzipping, past a megabyte.</summary>
    public const int MaxZipRatio = 100;

    public static ReadLimits Of(DocumentsOptions o) =>
        new(o.MaxPages, o.MaxCharacters, o.MaxPageCharacters, o.MaxUnzippedBytes, o.MinFigureShare, o.MinFigurePixels, o.MaxFigures, o.MaxImagePixels,
            o.MaxFigureBytes);
}

/// <summary>Takes the pages out of a file of a kind, without models: the text a file holds, where it is, its figures, and the images a model must read.</summary>
public static class PageReaders
{
    /// <summary>Under this many letters, a PDF page with an image is a scanned page.</summary>
    internal const int ScannedBelow = 20;

    /// <summary>The image types a figure may have: the ones a model that reads images takes.</summary>
    internal static readonly IReadOnlyList<string> FigureTypes = ["image/png", "image/jpeg", "image/gif", "image/webp"];

    /// <summary>
    /// A caption's start: a figure's or table's word and its number, in English or Arabic (<c>Figure 3</c>, <c>Fig. 2.1</c>,
    /// <c>Table 4</c>, <c>شكل ٣</c>, <c>الجدول رقم 2</c>).
    /// </summary>
    internal static readonly Regex CaptionStart = new(
        @"^\s*(?<label>(?:figure|fig\.?|table|chart|graph|diagram|exhibit|map|photo|plate|illustration|الشكل|شكل|الجدول|جدول|الرسم|رسم|المخطط|مخطط|الخريطة|خريطة|الصورة|صورة)\s*(?:رقم\s*|no\.?\s*)?\(?[0-9٠-٩]+(?:[.\-–][0-9٠-٩]+)*\)?)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    public static IReadOnlyList<SourcePage> Read(DocumentKind kind, byte[] bytes, int maxPages) => Read(kind, bytes, new ReadLimits(maxPages), CancellationToken.None);

    /// <summary>
    /// The file's pages, within the limits: past one, the file is unreadable with the reason. The token is checked
    /// between pages.
    /// </summary>
    public static IReadOnlyList<SourcePage> Read(DocumentKind kind, byte[] bytes, ReadLimits limits, CancellationToken cancellationToken)
    {
        IReadOnlyList<SourcePage> pages = kind.Name switch
        {
            "pdf" => Pdf(bytes, limits, cancellationToken),
            "docx" => Word(bytes, limits),
            "text" or "markdown" => Text(DocumentKinds.TextOf(bytes), limits.MaxPages),
            // A picture is its own figure, the whole of its page.
            _ when kind.Image => [new SourcePage(1, "", bytes, kind.ContentType) { Figures = [new SourceFigure(bytes, kind.ContentType, [0, 0, 1, 1], null, null)] }],
            _ => throw new DocumentUnreadableException($"A {kind.Name} file isn't one the package reads."),
        };
        long total = 0;
        foreach (SourcePage page in pages)
        {
            if (page.Text.Length > limits.MaxPageCharacters)
            {
                throw new DocumentUnreadableException($"Page {page.Number} has {page.Text.Length:N0} characters; a page is read up to {limits.MaxPageCharacters:N0}.");
            }

            total += page.Text.Length;
        }

        return total > limits.MaxCharacters
            ? throw new DocumentUnreadableException($"It has {total:N0} characters of text; a document is read up to {limits.MaxCharacters:N0}.")
            : pages;
    }

    /// <summary>A caption's label (<c>Figure 3</c>), or null when the text doesn't start like a caption.</summary>
    internal static string? CaptionLabel(string text)
    {
        Match m = CaptionStart.Match(text);
        return m.Success ? Regex.Replace(m.Groups["label"].Value.Trim(), @"\s+", " ") : null;
    }

    // ---- Plain text and Markdown: a page per form feed.

    internal static IReadOnlyList<SourcePage> Text(string text, int maxPages)
    {
        string[] pages = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\f');
        if (pages.Length > maxPages)
        {
            throw new DocumentUnreadableException($"It has {pages.Length} pages; at most {maxPages} are read.");
        }

        return [.. pages.Select((p, i) => new SourcePage(i + 1, p.Trim('\n')))];
    }

    // ---- PDF: its text layer, page by page, with where each word is; its pictures past a size are figures; a page with
    // (almost) no text is scanned, its largest image read by a model. PdfPig decodes its streams with the package's
    // filters, which count what they unpack (PdfFilters.cs).

    internal static IReadOnlyList<SourcePage> Pdf(byte[] bytes, ReadLimits limits, CancellationToken cancellationToken)
    {
        PdfDecoding decoding = new(limits.MaxUnzippedBytes, limits.MaxImagePixels, cancellationToken);
        try
        {
            IReadOnlyList<SourcePage> pages = PdfPages(bytes, limits, decoding, cancellationToken);
            Unpacked(decoding);
            return pages;
        }
        catch (Exception e) when (decoding.Passed)
        {
            // Whatever PdfPig made of it (an error it caught and a parse of what came back, say), the reason is the size.
            throw new DocumentUnreadableException(new PdfTooLargeException(decoding.Most).Message, e);
        }
    }

    /// <summary>Stops the reading once the PDF's streams have unpacked to more than they may, even if PdfPig went on without them.</summary>
    private static void Unpacked(PdfDecoding decoding)
    {
        if (decoding.Passed)
        {
            throw new DocumentUnreadableException(new PdfTooLargeException(decoding.Most).Message);
        }
    }

    private static IReadOnlyList<SourcePage> PdfPages(byte[] bytes, ReadLimits limits, PdfDecoding decoding, CancellationToken cancellationToken)
    {
        int maxPages = limits.MaxPages;
        PdfDocument pdf;
        try
        {
            pdf = PdfDocument.Open(bytes, new ParsingOptions { UseLenientParsing = true, FilterProvider = decoding.Filters() });
        }
        catch (Exception e) when (e.GetType().Name.Contains("Password", StringComparison.Ordinal) || e.Message.Contains("password", StringComparison.OrdinalIgnoreCase))
        {
            throw new DocumentUnreadableException("The PDF is protected by a password.", e);
        }
        catch (Exception e)
        {
            throw new DocumentUnreadableException("The PDF is damaged and can't be read.", e);
        }

        using (pdf)
        {
            Unpacked(decoding);
            if (pdf.NumberOfPages > maxPages)
            {
                throw new DocumentUnreadableException($"It has {pdf.NumberOfPages} pages; at most {maxPages} are read.");
            }

            List<SourcePage> pages = [];
            long characters = 0;
            int figures = 0;
            for (int n = 1; n <= pdf.NumberOfPages; n++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                decoding.NextPage();
                PdfPage page;
                try
                {
                    page = pdf.GetPage(n);
                }
                catch (Exception e)
                {
                    throw new DocumentUnreadableException($"Page {n} of the PDF is damaged.", e);
                }

                Unpacked(decoding);
                PdfPlace place = new(page);
                PdfLayout layout = PdfLayoutOf(page, place);
                characters += layout.Text.Length;
                if (characters > limits.MaxCharacters)
                {
                    throw new DocumentUnreadableException($"It has more than {limits.MaxCharacters:N0} characters of text; a document is read up to that.");
                }

                int letters = layout.Text.Count(char.IsLetterOrDigit);
                if (letters < ScannedBelow && LargestImage(page, limits.MaxImagePixels, decoding) is { } image)
                {
                    Unpacked(decoding);
                    pages.Add(new SourcePage(n, layout.Text, image.Bytes, image.Type) { Width = place.Width, Height = place.Height });
                    continue;
                }

                List<SourceFigure> found = figures < limits.MaxFigures ? PdfFigures(page, place, layout, limits, limits.MaxFigures - figures, decoding) : [];
                Unpacked(decoding);
                figures += found.Count;
                pages.Add(new SourcePage(n, layout.Text) { Width = place.Width, Height = place.Height, Words = layout.Words, Figures = found });
            }

            return pages;
        }
    }

    /// <summary>
    /// A page's coordinates as it's shown: its crop box (within its media box), turned as the page says, from the top
    /// left, from 0 to 1 each way, which is how a viewer (pdf.js's viewport) draws it.
    /// </summary>
    internal sealed class PdfPlace
    {
        private readonly double _left;
        private readonly double _bottom;
        private readonly double _width;
        private readonly double _height;
        private readonly int _rotation;

        public PdfPlace(PdfPage page)
        {
            PdfRectangle crop = page.CropBox.Bounds;
            PdfRectangle media = page.MediaBox.Bounds;
            double left = Math.Max(crop.Left, media.Left), right = Math.Min(crop.Right, media.Right);
            double bottom = Math.Max(crop.Bottom, media.Bottom), top = Math.Min(crop.Top, media.Top);
            if (right - left <= 0 || top - bottom <= 0)
            {
                (left, right, bottom, top) = (media.Left, media.Right, media.Bottom, media.Top);
            }

            _left = left;
            _bottom = bottom;
            _width = Math.Max(1, right - left);
            _height = Math.Max(1, top - bottom);
            _rotation = ((page.Rotation.Value % 360) + 360) % 360;
            bool turned = _rotation is 90 or 270;
            Width = (float)(turned ? _height : _width);
            Height = (float)(turned ? _width : _height);
        }

        /// <summary>The page's width as it's shown, in points.</summary>
        public float Width { get; }

        public float Height { get; }

        public double Area => _width * _height;

        /// <summary>A rectangle in the PDF's space (y up) as the page shows it: x, y, width, height from the top left, from 0 to 1, kept on the page.</summary>
        public float[] Box(double left, double bottom, double right, double top)
        {
            double u = (left - _left) / _width, v = (_bottom + _height - top) / _height;
            double w = (right - left) / _width, h = (top - bottom) / _height;
            (double x, double y, double bw, double bh) = _rotation switch
            {
                90 => (1 - (v + h), u, h, w),
                180 => (1 - (u + w), 1 - (v + h), w, h),
                270 => (v, 1 - (u + w), h, w),
                _ => (u, v, w, h),
            };
            double x0 = Math.Clamp(x, 0, 1), y0 = Math.Clamp(y, 0, 1);
            double x1 = Math.Clamp(x + bw, 0, 1), y1 = Math.Clamp(y + bh, 0, 1);
            return [Round(x0), Round(y0), Round(x1 - x0), Round(y1 - y0)];
        }

        public float[] Box(PdfRectangle r) => Box(r.Left, r.Bottom, r.Right, r.Top);

        private static float Round(double d) => (float)Math.Round(d, 5);
    }

    /// <summary>A line of a PDF page: where it is in the page's text, and on the page (the PDF's space, y up).</summary>
    internal sealed record PdfTextLine(int Start, int Length, double Left, double Bottom, double Right, double Top, double Size);

    /// <summary>A PDF page's text, where each word is, and its lines.</summary>
    internal sealed record PdfLayout(string Text, IReadOnlyList<SourceWord> Words, IReadOnlyList<PdfTextLine> Lines);

    private sealed record PdfLine(List<PdfWord> Words, double Top, double Bottom, double Size);

    /// <summary>A page's text in reading order: words in lines, lines in paragraphs, larger lines as headings.</summary>
    internal static string PdfText(PdfPage page) => PdfLayoutOf(page, new PdfPlace(page)).Text;

    /// <summary>
    /// A page's text in reading order (words in lines, lines in paragraphs, larger lines as headings), each word with
    /// its place in that text and its box on the page, made from its letters.
    /// </summary>
    internal static PdfLayout PdfLayoutOf(PdfPage page, PdfPlace place)
    {
        List<PdfWord> words = [.. page.GetWords().Where(w => !string.IsNullOrWhiteSpace(w.Text))];
        if (words.Count == 0)
        {
            return new PdfLayout("", [], []);
        }

        // Lines: words whose middles are within half a word's height of each other, top to bottom.
        List<PdfLine> lines = [];
        foreach (PdfWord word in words.OrderByDescending(w => w.BoundingBox.Bottom))
        {
            double middle = (word.BoundingBox.Top + word.BoundingBox.Bottom) / 2;
            PdfLine? line = lines.LastOrDefault(l => Math.Abs((l.Top + l.Bottom) / 2 - middle) <= Math.Max(1, (l.Top - l.Bottom) / 2));
            if (line is null)
            {
                lines.Add(new PdfLine([word], word.BoundingBox.Top, word.BoundingBox.Bottom, 0));
            }
            else
            {
                line.Words.Add(word);
            }
        }

        lines = [.. lines.Select(l => l with { Size = Median(l.Words.SelectMany(w => w.Letters).Select(x => x.PointSize)) })
            .OrderByDescending(l => l.Top)];
        double body = Median(lines.SelectMany(l => l.Words.SelectMany(w => w.Letters).Select(x => x.PointSize)));
        double gap = Median(lines.Zip(lines.Skip(1), (a, b) => a.Bottom - b.Top).Where(g => g >= 0).Select(g => g));

        StringBuilder sb = new();
        List<SourceWord> placed = [];
        List<PdfTextLine> textLines = [];
        PdfLine? previous = null;
        foreach (PdfLine line in lines)
        {
            List<(string Text, PdfWord Word)> ordered = LineWords(line.Words);
            if (ordered.Count == 0)
            {
                continue;
            }

            int length = ordered.Sum(w => w.Text.Length) + ordered.Count - 1;
            bool heading = body > 0 && line.Size >= body * 1.2 && length <= 150 && ordered.Any(w => w.Text.Any(char.IsLetter));
            if (previous is not null)
            {
                bool newParagraph = heading || previous.Size >= body * 1.2 || previous.Bottom - line.Top > Math.Max(gap * 1.8, 2);
                sb.Append(newParagraph ? "\n\n" : "\n");
            }

            if (heading)
            {
                sb.Append(line.Size >= body * 1.6 ? "# " : "## ");
            }

            int lineStart = sb.Length;
            for (int i = 0; i < ordered.Count; i++)
            {
                if (i > 0)
                {
                    sb.Append(' ');
                }

                (string text, PdfWord word) = ordered[i];
                float[] box = place.Box(LettersBox(word));
                placed.Add(new SourceWord(sb.Length, text.Length, box[0], box[1], box[2], box[3]));
                sb.Append(text);
            }

            textLines.Add(new PdfTextLine(lineStart, sb.Length - lineStart, line.Words.Min(w => w.BoundingBox.Left), line.Bottom,
                line.Words.Max(w => w.BoundingBox.Right), line.Top, line.Size));
            previous = line;
        }

        return new PdfLayout(sb.ToString(), placed, textLines);
    }

    /// <summary>A word's box as its letters make it (the word's own when it has none).</summary>
    private static PdfRectangle LettersBox(PdfWord word)
    {
        if (word.Letters.Count == 0)
        {
            return word.BoundingBox;
        }

        double left = word.Letters.Min(l => l.BoundingBox.Left), right = word.Letters.Max(l => l.BoundingBox.Right);
        double bottom = word.Letters.Min(l => l.BoundingBox.Bottom), top = word.Letters.Max(l => l.BoundingBox.Top);
        return right > left && top > bottom ? new PdfRectangle(left, bottom, right, top) : word.BoundingBox;
    }

    /// <summary>
    /// A line's words in reading order: left to right, or right to left when most of its letters are Arabic or Hebrew,
    /// each word's letters by where they are drawn, so text written in visual order reads as written; each in one form.
    /// </summary>
    private static List<(string Text, PdfWord Word)> LineWords(List<PdfWord> words)
    {
        int rtl = words.Sum(w => w.Text.Count(IsRtl));
        int ltr = words.Sum(w => w.Text.Count(c => char.IsLetter(c) && !IsRtl(c)));
        bool rightToLeft = rtl > ltr;
        IEnumerable<PdfWord> ordered = rightToLeft ? words.OrderByDescending(w => w.BoundingBox.Right) : words.OrderBy(w => w.BoundingBox.Left);
        return [.. ordered
            .Select(w => (Text: (rightToLeft && w.Text.Any(IsRtl)
                ? string.Concat(w.Letters.OrderByDescending(l => l.BoundingBox.Left).Select(l => l.Value))
                : w.Text).Trim().Normalize(NormalizationForm.FormKC), Word: w))
            .Where(w => w.Text.Length > 0)];
    }

    private static bool IsRtl(char c) => c is >= '\u0590' and <= '\u08FF' or >= '\uFB1D' and <= '\uFDFF' or >= '\uFE70' and <= '\uFEFF';

    private static double Median(IEnumerable<double> values)
    {
        double[] sorted = [.. values.Where(v => v > 0).Order()];
        return sorted.Length == 0 ? 0 : sorted[sorted.Length / 2];
    }

    private sealed record PageImage(byte[] Bytes, string Type);

    /// <summary>
    /// An image's bytes as a model takes them: a PNG as it's kept or made, or a JPEG as it's kept; null otherwise, and
    /// when it (and its mask) unpack to more than its size allows.
    /// </summary>
    private static PageImage? Decoded(IPdfImage image, PdfDecoding decoding)
    {
        using IDisposable picture = decoding.Picture((long)image.WidthInSamples * image.HeightInSamples);
        try
        {
            if (image.TryGetPng(out byte[]? png) && png is { Length: > 0 })
            {
                return new PageImage(png, "image/png");
            }

            byte[] raw = image.RawBytes.ToArray();
            if (raw.Length > 3 && raw[0] == 0xFF && raw[1] == 0xD8 && raw[2] == 0xFF)
            {
                return new PageImage(raw, "image/jpeg");
            }
        }
        catch (Exception)
        {
            // An image PdfPig can't decode.
        }

        return null;
    }

    /// <summary>
    /// Whether a picture says it has more pixels than may be decoded: its stream could inflate to gigabytes, so it's
    /// left out before anything of it is decoded.
    /// </summary>
    internal static bool TooManyPixels(IPdfImage image, long most) =>
        image.WidthInSamples <= 0 || image.HeightInSamples <= 0 || (long)image.WidthInSamples * image.HeightInSamples > most;

    /// <summary>A scanned page's image: its largest that is a PNG or JPEG as it's kept, or can be made a PNG, of no more pixels than may be decoded.</summary>
    private static PageImage? LargestImage(PdfPage page, long maxPixels, PdfDecoding decoding)
    {
        foreach (IPdfImage image in page.GetImages().OrderByDescending(i => i.BoundingBox.Width * i.BoundingBox.Height))
        {
            if (!TooManyPixels(image, maxPixels) && Decoded(image, decoding) is { } decoded)
            {
                return decoded;
            }
        }

        return null;
    }

    /// <summary>
    /// A text page's figures: its pictures that cover enough of it and have enough pixels, top to bottom, each with its
    /// box and the caption beside it (a line above or below that starts like one, with the rest of its paragraph).
    /// </summary>
    private static List<SourceFigure> PdfFigures(PdfPage page, PdfPlace place, PdfLayout layout, ReadLimits limits, int most, PdfDecoding decoding)
    {
        List<SourceFigure> figures = [];
        IEnumerable<IPdfImage> images;
        try
        {
            images = [.. page.GetImages()];
        }
        catch (Exception)
        {
            return figures; // Images PdfPig can't list: the page's text stays.
        }

        double lineHeight = layout.Lines.Count == 0 ? 12 : Median(layout.Lines.Select(l => l.Top - l.Bottom));
        foreach (IPdfImage image in images.OrderByDescending(i => i.BoundingBox.Top).ThenBy(i => i.BoundingBox.Left))
        {
            if (figures.Count >= most)
            {
                break;
            }

            PdfRectangle r = image.BoundingBox;
            // The sizes it says it has are checked first: nothing of it is decoded past the most pixels.
            if (image.IsImageMask || Math.Abs(r.Width * r.Height) < limits.MinFigureShare * place.Area
                || image.WidthInSamples < limits.MinFigurePixels || image.HeightInSamples < limits.MinFigurePixels
                || TooManyPixels(image, limits.MaxImagePixels)
                || Decoded(image, decoding) is not { } decoded || decoded.Bytes.LongLength > limits.MaxFigureBytes)
            {
                continue;
            }

            (string? caption, string? label) = PdfCaption(layout, r, Math.Max(36, lineHeight * 3));
            figures.Add(new SourceFigure(decoded.Bytes, decoded.Type, place.Box(r), caption, label));
        }

        return figures;
    }

    /// <summary>The nearest line within reach above or below a picture, overlapping it across, that starts like a caption: it and the rest of its paragraph.</summary>
    private static (string? Caption, string? Label) PdfCaption(PdfLayout layout, PdfRectangle image, double reach)
    {
        PdfTextLine? best = null;
        double nearest = double.MaxValue;
        foreach (PdfTextLine line in layout.Lines)
        {
            if (line.Right <= image.Left || line.Left >= image.Right)
            {
                continue;
            }

            double distance = line.Top <= image.Bottom + 1 ? image.Bottom - line.Top
                : line.Bottom >= image.Top - 1 ? line.Bottom - image.Top
                : double.MaxValue;
            if (distance <= reach && distance < nearest && CaptionLabel(layout.Text.Substring(line.Start, line.Length)) is not null)
            {
                best = line;
                nearest = distance;
            }
        }

        if (best is null)
        {
            return (null, null);
        }

        // The caption's line, and the lines after it while it wraps: a line that runs to the text's right edge, then one
        // just under it in the same paragraph and in letters of the same size. A short line ends it, whatever follows.
        double right = layout.Lines.Max(l => l.Right);
        double left = layout.Lines.Min(l => l.Left);
        int at = layout.Lines.ToList().IndexOf(best);
        int end = best.Start + best.Length;
        for (int i = at; i + 1 < layout.Lines.Count; i++)
        {
            PdfTextLine line = layout.Lines[i], next = layout.Lines[i + 1];
            bool wraps = line.Right >= right - 0.08 * (right - left);
            bool under = line.Bottom - next.Top <= (line.Top - line.Bottom) * 1.2;
            if (!wraps || !under || Math.Abs(next.Size - line.Size) >= 0.5 || layout.Text[end..next.Start].Contains("\n\n", StringComparison.Ordinal))
            {
                break;
            }

            end = next.Start + next.Length;
        }

        string caption = layout.Text[best.Start..end].Replace('\n', ' ').Trim();
        caption = caption.Length <= DocumentsLimits.CaptionLength ? caption : caption[..DocumentsLimits.CaptionLength];
        return (caption, CaptionLabel(caption));
    }

    // ---- Word: paragraphs with headings by style, tables as rows, pictures as figures with their captions. Its pages are
    // Word's own when it last laid them out (w:lastRenderedPageBreak, so the numbers match Word's), else a page at each
    // page break.

    internal static IReadOnlyList<SourcePage> Word(byte[] bytes, ReadLimits limits)
    {
        // The sizes the zip states first, then what's really read: a part's XML past half the unzipped bytes in characters
        // is refused as it's read, whatever the zip's headers say.
        CheckZip(bytes, limits.MaxUnzippedBytes);
        long maxCharacters = Math.Max(1024, limits.MaxUnzippedBytes / 2);
        WordprocessingDocument doc;
        try
        {
            doc = WordprocessingDocument.Open(new MemoryStream(bytes, writable: false), false, new OpenSettings { MaxCharactersInPart = maxCharacters });
        }
        catch (Exception e)
        {
            throw new DocumentUnreadableException("The Word file is damaged or protected, and can't be read.", e);
        }

        using (doc)
        {
            try
            {
                return new WordReader(doc, limits).Read();
            }
            catch (Exception e) when (e is System.Xml.XmlException or InvalidDataException or OpenXmlPackageException && !(e is DocumentUnreadableException))
            {
                throw e.Message.Contains("MaxCharacters", StringComparison.Ordinal) || e.InnerException?.Message.Contains("MaxCharacters", StringComparison.Ordinal) == true
                    ? new DocumentUnreadableException($"The Word file unzips to more than {limits.MaxUnzippedBytes / (1024 * 1024):N0} MB.", e)
                    : new DocumentUnreadableException("The Word file is damaged and can't be read.", e);
            }
        }
    }

    /// <summary>One Word file's reading: its blocks in order, so a picture finds the caption beside it.</summary>
    private sealed class WordReader
    {
        /// <summary>Half an inch, in EMUs: a picture shown smaller each way (an icon, a bullet) isn't a figure.</summary>
        private const long MinShownEmus = 457_200;

        private readonly WordprocessingDocument _doc;
        private readonly ReadLimits _limits;
        private readonly Dictionary<string, int> _headingStyles;
        private readonly HashSet<string> _captionStyles;
        private readonly bool _rendered;
        private readonly WordPages _pages;
        private List<OpenXmlElement> _blocks = [];

        public WordReader(WordprocessingDocument doc, ReadLimits limits)
        {
            _doc = doc;
            _limits = limits;
            Styles? styles = doc.MainDocumentPart?.StyleDefinitionsPart?.Styles;
            _headingStyles = HeadingStyles(styles);
            _captionStyles = CaptionStyles(styles);
            _rendered = doc.MainDocumentPart?.Document?.Body?.Descendants<LastRenderedPageBreak>().Any() == true;
            _pages = new WordPages(limits.MaxPages, _rendered);
        }

        public IReadOnlyList<SourcePage> Read()
        {
            Body body = _doc.MainDocumentPart?.Document?.Body ?? throw new DocumentUnreadableException("The Word file has no text.");
            _blocks = [.. body.ChildElements.Where(e => e is Paragraph or Table)];
            for (int i = 0; i < _blocks.Count; i++)
            {
                switch (_blocks[i])
                {
                    case Paragraph p:
                        ReadParagraph(p, i);
                        break;
                    case Table t:
                        ReadTable(t, i);
                        break;
                }
            }

            return _pages.Done();
        }

        private void ReadParagraph(Paragraph p, int at)
        {
            ParagraphProperties? props = p.ParagraphProperties;
            if (!_rendered && props?.PageBreakBefore is { } before && (before.Val is null || before.Val.Value))
            {
                _pages.Break();
            }

            int level = props?.OutlineLevel?.Val is { } outline && outline.Value < 9 ? outline.Value + 1
                : props?.ParagraphStyleId?.Val?.Value is { } style && _headingStyles.TryGetValue(style, out int l) ? l
                : 0;
            StringBuilder text = new();
            foreach (OpenXmlElement node in p.Descendants())
            {
                switch (node)
                {
                    case Text t:
                        text.Append(t.Text);
                        break;
                    case TabChar:
                        text.Append('\t');
                        break;
                    case Drawing drawing:
                        Figure(drawing, at, p);
                        break;
                    case Break b when b.Type?.Value == BreakValues.Page:
                        // Laid out by Word, the page that follows starts at its rendered break.
                        if (!_rendered)
                        {
                            _pages.Text(text.ToString(), level);
                            text.Clear();
                            _pages.Break();
                        }

                        break;
                    case LastRenderedPageBreak:
                        _pages.Text(text.ToString(), level);
                        text.Clear();
                        _pages.Break(force: true);
                        break;
                    case Break:
                        text.Append('\n');
                        break;
                }
            }

            _pages.Text(text.ToString(), level);
            _pages.Paragraph();
            if (!_rendered && props?.SectionProperties?.GetFirstChild<SectionType>()?.Val?.Value is { } type && type != SectionMarkValues.Continuous)
            {
                _pages.Break();
            }
        }

        private void ReadTable(Table t, int at)
        {
            foreach (TableRow row in t.Elements<TableRow>())
            {
                if (_rendered && row.Descendants<LastRenderedPageBreak>().Any())
                {
                    _pages.Break(force: true);
                }

                string cells = string.Join(" | ", row.Elements<TableCell>().Select(c => string.Join(' ', c.Descendants<Text>().Select(x => x.Text)).Trim()));
                if (cells.Trim('|', ' ').Length > 0)
                {
                    _pages.Line(cells);
                }

                foreach (Drawing drawing in row.Descendants<Drawing>())
                {
                    Figure(drawing, at, null);
                }
            }

            _pages.Paragraph();
        }

        /// <summary>A picture as a figure on the page being read, when it's one a model takes and shown large enough.</summary>
        private void Figure(Drawing drawing, int at, Paragraph? own)
        {
            if (_pages.FigureCount >= _limits.MaxFigures || _doc.MainDocumentPart is not { } main)
            {
                return;
            }

            DocumentFormat.OpenXml.Drawing.Wordprocessing.Extent? extent = drawing.Descendants<DocumentFormat.OpenXml.Drawing.Wordprocessing.Extent>().FirstOrDefault();
            if (extent?.Cx?.Value is { } cx && extent.Cy?.Value is { } cy && (cx < MinShownEmus || cy < MinShownEmus))
            {
                return;
            }

            if (drawing.Descendants<DocumentFormat.OpenXml.Drawing.Blip>().FirstOrDefault()?.Embed?.Value is not { Length: > 0 } rid)
            {
                return;
            }

            byte[] bytes;
            string type;
            try
            {
                if (main.GetPartById(rid) is not ImagePart part || !FigureTypes.Contains(part.ContentType))
                {
                    return;
                }

                type = part.ContentType;
                using Stream stream = part.GetStream(FileMode.Open, FileAccess.Read);
                if (stream.CanSeek && stream.Length > _limits.MaxFigureBytes)
                {
                    return; // Too large to keep, or to send to a model.
                }

                using MemoryStream read = new();
                stream.CopyTo(read);
                if (read.Length > _limits.MaxFigureBytes)
                {
                    return;
                }

                bytes = read.ToArray();
            }
            catch (Exception e) when (e is ArgumentOutOfRangeException or KeyNotFoundException or InvalidOperationException or IOException)
            {
                return; // A picture its file doesn't hold.
            }

            if (ImageSize.Of(bytes) is { } size && (size.Width < _limits.MinFigurePixels || size.Height < _limits.MinFigurePixels
                || (long)size.Width * size.Height > _limits.MaxImagePixels))
            {
                return;
            }

            string? caption = CaptionNear(at, own);
            string? alt = drawing.Descendants<DocumentFormat.OpenXml.Drawing.Wordprocessing.DocProperties>().FirstOrDefault()?.Description?.Value?.Trim();
            string? words = caption ?? (alt is { Length: > 0 } ? alt : null);
            if (words is { Length: > DocumentsLimits.CaptionLength })
            {
                words = words[..DocumentsLimits.CaptionLength];
            }

            _pages.Figure(new SourceFigure(bytes, type, null, words, caption is null ? null : CaptionLabel(caption)));
        }

        /// <summary>
        /// A picture's caption: its own paragraph's text when that starts like one, else the paragraph after it or before
        /// it in Word's caption style or starting like a caption.
        /// </summary>
        private string? CaptionNear(int at, Paragraph? own)
        {
            if (own is not null && CaptionLabel(TextOf(own)) is not null)
            {
                return TextOf(own);
            }

            foreach (int i in new[] { at + 1, at - 1 })
            {
                if (i >= 0 && i < _blocks.Count && _blocks[i] is Paragraph p)
                {
                    string text = TextOf(p);
                    bool styled = p.ParagraphProperties?.ParagraphStyleId?.Val?.Value is { } style && _captionStyles.Contains(style);
                    if (text.Length > 0 && (styled || CaptionLabel(text) is not null))
                    {
                        return text;
                    }
                }
            }

            return null;
        }

        private static string TextOf(Paragraph p) => string.Concat(p.Descendants<Text>().Select(t => t.Text)).Trim();
    }

    /// <summary>
    /// A zip that unzips to far more than it is (a zip bomb) is refused before anything is unzipped: its entries' sizes
    /// as the zip states them, in all and each against its packed size.
    /// </summary>
    internal static void CheckZip(byte[] bytes, long maxUnzipped)
    {
        try
        {
            using System.IO.Compression.ZipArchive zip = new(new MemoryStream(bytes, writable: false), System.IO.Compression.ZipArchiveMode.Read);
            long total = 0;
            foreach (System.IO.Compression.ZipArchiveEntry entry in zip.Entries)
            {
                total += entry.Length;
                if (entry.Length > 1024 * 1024 && entry.Length > (long)ReadLimits.MaxZipRatio * Math.Max(1, entry.CompressedLength))
                {
                    throw new DocumentUnreadableException($"The Word file's {entry.FullName} unzips to {entry.Length / (1024 * 1024):N0} MB from {entry.CompressedLength / 1024:N0} KB, which no real document does.");
                }

                if (total > maxUnzipped)
                {
                    throw new DocumentUnreadableException($"The Word file unzips to more than {maxUnzipped / (1024 * 1024):N0} MB.");
                }
            }
        }
        catch (InvalidDataException e)
        {
            throw new DocumentUnreadableException("The Word file is damaged and can't be read.", e);
        }
    }

    /// <summary>The styles that are headings, by id: their names (<c>heading 1</c>, <c>Title</c>) or outline level.</summary>
    private static Dictionary<string, int> HeadingStyles(Styles? styles)
    {
        Dictionary<string, int> result = new(StringComparer.Ordinal);
        foreach (Style style in styles?.Elements<Style>() ?? [])
        {
            if (style.StyleId?.Value is not { } id)
            {
                continue;
            }

            string name = style.StyleName?.Val?.Value?.ToLowerInvariant() ?? "";
            if (name == "title")
            {
                result[id] = 1;
            }
            else if (name.StartsWith("heading ", StringComparison.Ordinal) && int.TryParse(name[8..], out int n))
            {
                result[id] = Math.Clamp(n, 1, 6);
            }
            else if (style.StyleParagraphProperties?.OutlineLevel?.Val is { } outline && outline.Value < 9)
            {
                result[id] = outline.Value + 1;
            }
        }

        return result;
    }

    /// <summary>Word's caption styles, by id: named <c>caption</c> (Word's own) or based on one.</summary>
    private static HashSet<string> CaptionStyles(Styles? styles)
    {
        HashSet<string> result = new(StringComparer.Ordinal) { "Caption" };
        List<Style> all = [.. styles?.Elements<Style>() ?? []];
        foreach (Style style in all)
        {
            if (style.StyleId?.Value is { } id && string.Equals(style.StyleName?.Val?.Value, "caption", StringComparison.OrdinalIgnoreCase))
            {
                result.Add(id);
            }
        }

        foreach (Style style in all)
        {
            if (style.StyleId?.Value is { } id && style.BasedOn?.Val?.Value is { } basedOn && result.Contains(basedOn))
            {
                result.Add(id);
            }
        }

        return result;
    }

    /// <summary>
    /// A Word file's pages as they're made: a new one at a break once the current one has something on it; a rendered
    /// break (Word's own layout) makes one even when the page held nothing that's read, so the numbers stay Word's.
    /// </summary>
    private sealed class WordPages(int maxPages, bool rendered)
    {
        private readonly List<SourcePage> _pages = [];
        private readonly StringBuilder _page = new();
        private readonly List<SourceFigure> _figures = [];
        private bool _paragraphOpen;

        public int FigureCount { get; private set; }

        public void Text(string text, int level)
        {
            text = text.Trim();
            if (text.Length == 0)
            {
                return;
            }

            if (!_paragraphOpen && _page.Length > 0)
            {
                _page.Append("\n\n");
            }

            if (level > 0 && !_paragraphOpen)
            {
                _page.Append(new string('#', Math.Min(level, 6))).Append(' ');
            }

            _page.Append(_paragraphOpen ? " " + text : text);
            _paragraphOpen = true;
        }

        public void Line(string text)
        {
            if (_page.Length > 0)
            {
                _page.Append('\n');
            }

            _page.Append(text);
            _paragraphOpen = false;
        }

        public void Figure(SourceFigure figure)
        {
            _figures.Add(figure);
            FigureCount++;
        }

        public void Paragraph() => _paragraphOpen = false;

        public void Break(bool force = false)
        {
            _paragraphOpen = false;
            if (_page.Length == 0 && _figures.Count == 0 && !(force && rendered))
            {
                return;
            }

            _pages.Add(new SourcePage(_pages.Count + 1, _page.ToString()) { Figures = [.. _figures] });
            _page.Clear();
            _figures.Clear();
            if (_pages.Count > maxPages)
            {
                throw new DocumentUnreadableException($"It has more than {maxPages} pages; at most {maxPages} are read.");
            }
        }

        public IReadOnlyList<SourcePage> Done()
        {
            Break();
            return _pages.Count == 0 ? [new SourcePage(1, "")] : _pages;
        }
    }
}

/// <summary>A picture's pixels each way, from its header (PNG, JPEG, GIF, WebP); null when it can't be told.</summary>
public static class ImageSize
{
    public static (int Width, int Height)? Of(byte[] b)
    {
        try
        {
            if (b.Length > 24 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47)
            {
                return (BigEndian(b, 16), BigEndian(b, 20));
            }

            if (b.Length > 10 && b[0] == 'G' && b[1] == 'I' && b[2] == 'F')
            {
                return (b[6] | (b[7] << 8), b[8] | (b[9] << 8));
            }

            if (b.Length > 30 && b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F' && b[8] == 'W' && b[9] == 'E' && b[10] == 'B' && b[11] == 'P')
            {
                string chunk = Encoding.ASCII.GetString(b, 12, 4);
                return chunk switch
                {
                    "VP8X" => (1 + (b[24] | (b[25] << 8) | (b[26] << 16)), 1 + (b[27] | (b[28] << 8) | (b[29] << 16))),
                    "VP8L" => (1 + (b[21] | ((b[22] & 0x3F) << 8)), 1 + ((b[22] >> 6) | (b[23] << 2) | ((b[24] & 0x0F) << 10))),
                    "VP8 " => ((b[26] | (b[27] << 8)) & 0x3FFF, (b[28] | (b[29] << 8)) & 0x3FFF),
                    _ => null,
                };
            }

            if (b.Length > 4 && b[0] == 0xFF && b[1] == 0xD8)
            {
                int i = 2;
                while (i + 9 < b.Length)
                {
                    if (b[i] != 0xFF)
                    {
                        i++;
                        continue;
                    }

                    byte marker = b[i + 1];
                    if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
                    {
                        return ((b[i + 7] << 8) | b[i + 8], (b[i + 5] << 8) | b[i + 6]);
                    }

                    i += 2 + ((b[i + 2] << 8) | b[i + 3]);
                }
            }
        }
        catch (IndexOutOfRangeException)
        {
        }

        return null;
    }

    private static int BigEndian(byte[] b, int at) => (b[at] << 24) | (b[at + 1] << 16) | (b[at + 2] << 8) | b[at + 3];
}
