using AbpDocuments.Reading;

namespace AbpDocuments.Tests;

/// <summary>
/// Where things are, without a database: a passage is an exact range of its page's text; a PDF's words have boxes, made
/// from their letters, from the page's top left; a PDF's and a Word file's pictures are figures with their captions;
/// and Word's own page breaks number its pages.
/// </summary>
public class PlacesTests
{
    private const float A4Width = 595, A4Height = 842;

    [Fact]
    public void A_PDFs_words_have_boxes_from_the_pages_top_left_and_a_passage_is_a_range_of_its_page()
    {
        SourcePage page = Assert.Single(PageReaders.Read(DocumentKinds.Pdf, TestFiles.PdfWithFigure(), 10));

        Assert.Equal((A4Width, A4Height), (page.Width!.Value, page.Height!.Value));
        Assert.All(page.Words, w => Assert.Equal(page.Text.Substring(w.Start, w.Length), page.Text.Substring(w.Start, w.Length).Trim()));
        // "Quarterly", drawn at 40 points from the left with its baseline 780 points up, in 22 points.
        SourceWord quarterly = page.Words.First(w => page.Text.Substring(w.Start, w.Length) == "Quarterly");
        Assert.InRange(quarterly.X, 40 / A4Width - 0.005f, 40 / A4Width + 0.005f);
        Assert.InRange(quarterly.Y, (A4Height - 780 - 22) / A4Height, (A4Height - 780) / A4Height);
        Assert.InRange(quarterly.Height, 8 / A4Height, 26 / A4Height);
        SourceWord sales = page.Words.First(w => page.Text.Substring(w.Start, w.Length) == "Sales");
        Assert.True(sales.Y > quarterly.Y + quarterly.Height, "the body line is under the heading");

        // A passage's text is its range of the page, and its boxes are one rectangle a line.
        CutPassage passage = Assert.Single(Passages.Cut([(1, page.Text)], 1200, 150), p => p.Text.Contains("Sales grew"));
        Assert.Equal(page.Text.Substring(passage.Start, passage.Length), passage.Text);
        float[] boxes = Places.BoxesOf(page.Words, passage.Start, passage.Length)!;
        Assert.True(boxes.Length >= 4 && boxes.Length % 4 == 0);
        Assert.InRange(boxes[0], 40 / A4Width - 0.005f, 40 / A4Width + 0.005f);
        Assert.InRange(boxes[1], (A4Height - 740 - 11) / A4Height, (A4Height - 740) / A4Height);
    }

    [Fact]
    public void Passages_are_exact_ranges_with_their_overlap_and_headings_carry_on()
    {
        string first = "# Terms\n\n" + string.Join(" ", Enumerable.Range(1, 120).Select(i => $"Clause {i} says what it says.")) + "\n\nLast words.";
        string second = "Next page, same section.";
        IReadOnlyList<CutPassage> cut = Passages.Cut([(1, first), (2, second)], 400, 60);

        Assert.True(cut.Count > 3);
        Assert.All(cut, p => Assert.Equal((p.Page == 1 ? first : second).Substring(p.Start, p.Length), p.Text));
        Assert.All(cut, p => Assert.Equal("Terms", p.Heading));
        Assert.DoesNotContain(cut, p => p.Text.StartsWith('#'));
        // Each next passage on the page starts inside the one before (its overlap).
        foreach ((CutPassage a, CutPassage b) in cut.Zip(cut.Skip(1)).Where(x => x.First.Page == 1 && x.Second.Page == 1))
        {
            Assert.InRange(b.Start, a.Start + 1, a.Start + a.Length);
        }

        Assert.Equal((2, 0, second.Length), (cut[^1].Page, cut[^1].Start, cut[^1].Length));
    }

    [Fact]
    public void A_PDFs_picture_past_the_size_is_a_figure_with_its_box_and_the_caption_under_it()
    {
        SourcePage page = Assert.Single(PageReaders.Read(DocumentKinds.Pdf, TestFiles.PdfWithFigure(), 10));

        // The chart is; the logo (small, few pixels) isn't.
        SourceFigure chart = Assert.Single(page.Figures);
        Assert.Equal("image/png", chart.ContentType);
        Assert.Equal(DocumentKinds.Png, DocumentKinds.Sniff(chart.Image, null));
        Assert.Equal(("Figure 1: Sales by quarter", "Figure 1"), (chart.Caption, chart.Label));
        float[] box = chart.Box!;
        Assert.InRange(box[0], 100 / A4Width - 0.002f, 100 / A4Width + 0.002f);
        Assert.InRange(box[1], (A4Height - 600) / A4Height - 0.002f, (A4Height - 600) / A4Height + 0.002f);
        Assert.InRange(box[2], 200 / A4Width - 0.002f, 200 / A4Width + 0.002f);
        Assert.InRange(box[3], 150 / A4Height - 0.002f, 150 / A4Height + 0.002f);

        // A caption that wraps goes on to its next line; the paragraph after it isn't part of it.
        SourcePage wrapped = Assert.Single(PageReaders.Read(DocumentKinds.Pdf,
            TestFiles.PdfWithFigure("Figure 2: Sales by quarter in tonnes, for every market of the region, north and south together", "and the islands."), 10));
        Assert.Equal("Figure 2: Sales by quarter in tonnes, for every market of the region, north and south together and the islands.", Assert.Single(wrapped.Figures).Caption);

        // Without a caption beside it, it has none; and fewer may be kept.
        SourcePage plain = Assert.Single(PageReaders.Read(DocumentKinds.Pdf, TestFiles.PdfWithFigure("Sales grew a lot."), 10));
        Assert.Null(Assert.Single(plain.Figures).Caption);
        Assert.Empty(Assert.Single(PageReaders.Read(DocumentKinds.Pdf, TestFiles.PdfWithFigure(), new ReadLimits(10, MaxFigures: 0), default)).Figures);
        Assert.Empty(Assert.Single(PageReaders.Read(DocumentKinds.Pdf, TestFiles.PdfWithFigure(), new ReadLimits(10, MinFigureShare: 0.5), default)).Figures);
    }

    [Fact]
    public void A_picture_that_says_it_has_too_many_pixels_is_left_out_before_its_decoded_and_a_figure_too_large_isnt_kept()
    {
        // 40,000 by 40,000, a megabyte of zeros: on a text page it's no figure, and a page with nothing else isn't scanned.
        SourcePage text = Assert.Single(PageReaders.Read(DocumentKinds.Pdf, TestFiles.PdfWithHugeImage(withText: true), 10));
        Assert.Contains("says it is enormous", text.Text);
        Assert.Empty(text.Figures);
        SourcePage alone = Assert.Single(PageReaders.Read(DocumentKinds.Pdf, TestFiles.PdfWithHugeImage(withText: false), 10));
        Assert.False(alone.NeedsModel);

        // The cap is what leaves them out: past a low one, an ordinary figure and a scanned page's image go too.
        Assert.Empty(Assert.Single(PageReaders.Read(DocumentKinds.Pdf, TestFiles.PdfWithFigure(), new ReadLimits(10, MaxImagePixels: 1000), default)).Figures);
        Assert.False(Assert.Single(PageReaders.Read(DocumentKinds.Pdf, TestFiles.ScannedPdf(), new ReadLimits(10, MaxImagePixels: 10), default)).NeedsModel);

        // A figure's image past the most bytes isn't kept, in a PDF or a Word file.
        Assert.Empty(Assert.Single(PageReaders.Read(DocumentKinds.Pdf, TestFiles.PdfWithFigure(), new ReadLimits(10, MaxFigureBytes: 10), default)).Figures);
        Assert.Empty(Assert.Single(PageReaders.Read(DocumentKinds.Word, TestFiles.WordWithFigure(), new ReadLimits(10, MaxFigureBytes: 10), default)).Figures);
    }

    [Theory]
    [InlineData("Figure 3: Sales by region", "Figure 3")]
    [InlineData("Fig. 2.1 The plant", "Fig. 2.1")]
    [InlineData("Table 4 – Costs", "Table 4")]
    [InlineData("شكل ٣: المبيعات حسب المنطقة", "شكل ٣")]
    [InlineData("الجدول رقم 2 التكاليف", "الجدول رقم 2")]
    [InlineData("The figure shows sales", null)]
    [InlineData("Figures are in the annex", null)]
    public void A_caption_is_known_by_its_label(string text, string? label) => Assert.Equal(label, PageReaders.CaptionLabel(text));

    [Fact]
    public void A_Word_files_picture_is_a_figure_with_its_caption_style_paragraph()
    {
        IReadOnlyList<SourcePage> pages = PageReaders.Read(DocumentKinds.Word, TestFiles.WordWithFigure(), 10);

        SourceFigure figure = Assert.Single(Assert.Single(pages).Figures);
        Assert.Equal(("Figure 1: Sales by quarter", "Figure 1", "image/png"), (figure.Caption, figure.Label, figure.ContentType));
        Assert.Null(figure.Box);
        Assert.Contains("Figure 1: Sales by quarter", pages[0].Text);

        // A picture whose next paragraph isn't a caption has its alternative text instead.
        SourceFigure described = Assert.Single(Assert.Single(PageReaders.Read(DocumentKinds.Word, TestFiles.WordWithFigure("Then more text.", "A bar chart of sales", styled: false), 10)).Figures);
        Assert.Equal(("A bar chart of sales", null), (described.Caption, described.Label));
    }

    [Fact]
    public void A_Word_file_saved_by_Word_has_Words_own_pages_empty_ones_too()
    {
        IReadOnlyList<SourcePage> pages = PageReaders.Read(DocumentKinds.Word, TestFiles.WordRendered(), 10);

        Assert.Equal([1, 2, 3, 4], pages.Select(p => p.Number));
        Assert.Equal(["One.", "Two, on the second page.", "", "Four, on the fourth page."], pages.Select(p => p.Text));
    }

    [Fact]
    public void A_pictures_size_is_read_from_its_header()
    {
        Assert.Equal((64, 64), ImageSize.Of(TestFiles.Png(64)));
        Assert.Null(ImageSize.Of([1, 2, 3]));
    }
}
