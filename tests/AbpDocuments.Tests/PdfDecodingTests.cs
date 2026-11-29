using System.IO.Compression;
using System.Text;
using AbpDocuments.Reading;
using UglyToad.PdfPig.Filters;
using UglyToad.PdfPig.Tokens;

namespace AbpDocuments.Tests;

/// <summary>
/// A PDF's streams unpack through the package's filters, which count what they write. The document's running total
/// covers what PdfPig decodes as it reads: content streams, object streams, and the rest. Past the total, the
/// document is refused with its size. A picture the reader decodes has its own allowance, and past that, it's left
/// out. Once a document is past its total, nothing more of it is decoded. What the filters decode is what PdfPig's
/// own make of the same data.
/// </summary>
public class PdfDecodingTests
{
    internal const long Megabyte = 1024 * 1024;
    private const string TooLarge = "The PDF's contents unpack to more than 1 MB.";

    private static ReadLimits Limits(long unzipped = Megabyte) => new(10, MaxUnzippedBytes: unzipped);

    private static DocumentUnreadableException Refused(byte[] pdf, ReadLimits limits) =>
        Assert.Throws<DocumentUnreadableException>(() => PageReaders.Read(DocumentKinds.Pdf, pdf, limits, default));

    [Fact]
    public void A_content_stream_that_unpacks_past_the_most_refuses_the_document_with_its_size()
    {
        // The same page, its text followed by spaces: a little of them reads, 4 MB of them is past 1 MB.
        SourcePage page = Assert.Single(PageReaders.Read(DocumentKinds.Pdf, HandPdf.WithContent(padding: 1000), Limits(), default));
        Assert.Contains("Hello, packed world.", page.Text);

        DocumentUnreadableException e = Refused(HandPdf.WithContent(padding: 4 * (int)Megabyte), Limits());
        Assert.Equal(TooLarge, e.Message);
    }

    [Fact]
    public void A_stream_saying_its_a_picture_gets_no_allowance_of_its_own()
    {
        // A page's content stream whose dictionary says it's a picture of 10,000 by 10,000 still counts as the document's.
        DocumentUnreadableException e = Refused(
            HandPdf.WithContent(padding: 4 * (int)Megabyte, extra: "/Subtype /Image /Width 10000 /Height 10000"), Limits());
        Assert.Equal(TooLarge, e.Message);
    }

    [Fact]
    public void An_object_stream_that_unpacks_past_the_most_refuses_the_document_with_its_size()
    {
        // The page tree in an object stream, found through a cross-reference stream: it reads, through the package's filter.
        SourcePage page = Assert.Single(PageReaders.Read(DocumentKinds.Pdf, HandPdf.WithObjectStream(padding: 1000), Limits(), default));
        Assert.Contains("Hello, packed world.", page.Text);

        DocumentUnreadableException e = Refused(HandPdf.WithObjectStream(padding: 4 * (int)Megabyte), Limits());
        Assert.Equal(TooLarge, e.Message);
    }

    [Fact]
    public void LZW_and_RunLength_after_Flate_are_counted_too()
    {
        SourcePage page = Assert.Single(PageReaders.Read(DocumentKinds.Pdf, HandPdf.WithContent(padding: 1000, filter: "LZWDecode"), Limits(), default));
        Assert.Contains("Hello, packed world.", page.Text);
        Assert.Equal(TooLarge, Refused(HandPdf.WithContent(padding: 4 * (int)Megabyte, filter: "LZWDecode"), Limits()).Message);

        // RunLength's repeats packed by Flate: Flate unpacks to 64 KB, which RunLength makes 4 MB.
        page = Assert.Single(PageReaders.Read(DocumentKinds.Pdf, HandPdf.WithContent(padding: 1024, filter: "RunLengthDecode"), Limits(), default));
        Assert.Contains("Hello, packed world.", page.Text);
        Assert.Equal(TooLarge, Refused(HandPdf.WithContent(padding: 4 * (int)Megabyte, filter: "RunLengthDecode"), Limits()).Message);
    }

    [Fact]
    public void ASCII85_after_Flate_is_counted_as_it_writes()
    {
        SourcePage page = Assert.Single(PageReaders.Read(DocumentKinds.Pdf, HandPdf.WithContent(padding: 1000, filter: "ASCII85Decode"), Limits(), default));
        Assert.Contains("Hello, packed world.", page.Text);

        // 2 MB of zeros as 512 KB of z, packed by Flate: Flate's 512 KB fits, ASCII85's 2 MB doesn't.
        Assert.Equal(TooLarge, Refused(HandPdf.WithContent(padding: 2 * (int)Megabyte, filter: "ASCII85Decode"), Limits()).Message);

        PdfDecoding decoding = new(Megabyte, 40_000_000, default);
        IFilterProvider filters = decoding.Filters();
        Memory<byte> zs = Assert.Single(filters.GetNamedFilters([NameToken.FlateDecode]))
            .Decode(Packed([.. Enumerable.Repeat((byte)'z', 512 * 1024)]), Stream(NameToken.FlateDecode), filters, 0);
        Assert.Equal(512 * 1024, decoding.Used);
        Assert.Throws<PdfTooLargeException>(() => Assert.Single(filters.GetNamedFilters([NameToken.Ascii85Decode])).Decode(zs, Stream(NameToken.Ascii85Decode), filters, 0));
        Assert.True(decoding.Used <= Megabyte + 8192);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(3, true)]
    [InlineData(1001, false)]
    [InlineData(4096, true)]
    public void ASCII85_decodes_as_PdfPigs_own(int length, bool ended)
    {
        Random random = new(length);
        byte[] data = new byte[length];
        random.NextBytes(data);
        if (length >= 16)
        {
            data.AsSpan(4, 8).Clear(); // two groups of zeros, written as z
        }

        // Lines broken as a writer breaks them, and the end marker or none.
        string text = Ascii85.Encode(data, ended);
        byte[] coded = Encoding.ASCII.GetBytes(string.Join("\r\n", text.Chunk(64).Select(c => new string(c))));
        DictionaryToken stream = Stream(NameToken.Ascii85Decode);
        PdfDecoding decoding = new(Megabyte, 40_000_000, default);
        IFilterProvider filters = decoding.Filters();
        byte[] ours = Assert.Single(filters.GetNamedFilters([NameToken.Ascii85Decode])).Decode(coded, stream, filters, 0).ToArray();
        Assert.Equal(new Ascii85Filter().Decode(coded, stream, DefaultFilterProvider.Instance, 0).ToArray(), ours);
        Assert.Equal(data, ours);

        // A z inside a group is an error to both.
        byte[] broken = Encoding.ASCII.GetBytes("9jqoz^~>");
        Assert.Throws<InvalidOperationException>(() => new Ascii85Filter().Decode(broken, stream, DefaultFilterProvider.Instance, 0));
        Assert.Throws<InvalidOperationException>(() => Assert.Single(filters.GetNamedFilters([NameToken.Ascii85Decode])).Decode(broken, stream, filters, 0));
    }

    [Fact]
    public void A_pages_pictures_share_an_allowance_and_the_next_page_starts_again()
    {
        // Pictures of a million pixels in colour, 3 MB each, at most a million pixels a picture: a page's pictures may
        // take 8 MB and a megabyte together. On each of two pages, three of four are figures and the last is left out.
        ReadLimits limits = new(10, MaxImagePixels: 1_000_000);
        IReadOnlyList<SourcePage> pages = PageReaders.Read(DocumentKinds.Pdf, HandPdf.WithPictures(pages: 2, perPage: 4), limits, default);
        Assert.Equal(2, pages.Count);
        Assert.All(pages, p => Assert.Equal(3, p.Figures.Count));

        // What they share: what one picture of the most pixels may take.
        PdfDecoding decoding = new(Megabyte, 1_000_000, default);
        Assert.Equal(8_000_000 + PdfDecoding.PictureSlack, decoding.MostOnAPage);
    }

    [Fact]
    public void A_real_inflation_bomb_is_refused_at_the_default_most()
    {
        // 512 MB of spaces packed to about half a megabyte: refused at 100 MB.
        ReadLimits limits = ReadLimits.Of(new DocumentsOptions());
        DocumentUnreadableException e = Refused(HandPdf.WithContent(padding: 512 * (int)Megabyte), limits);
        Assert.Equal("The PDF's contents unpack to more than 100 MB.", e.Message);
    }

    [Fact]
    public void A_picture_that_unpacks_past_its_size_is_left_out_and_the_rest_read()
    {
        // A picture of 100 by 100 whose stream is 16 MB: its allowance is 8 bytes a pixel and a megabyte. The page has
        // text, so it isn't a figure; without text, the page isn't scanned. Neither counts towards the document's 1 MB.
        SourcePage text = Assert.Single(PageReaders.Read(DocumentKinds.Pdf, HandPdf.WithPicture(16 * (int)Megabyte, withText: true), Limits(), default));
        Assert.Contains("A page of text with a picture on it", text.Text);
        Assert.Empty(text.Figures);
        SourcePage alone = Assert.Single(PageReaders.Read(DocumentKinds.Pdf, HandPdf.WithPicture(16 * (int)Megabyte, withText: false), Limits(), default));
        Assert.False(alone.NeedsModel);

        // A picture as large as it says: 400 by 300 in grey, 120 KB, read though the document may unpack only 64 KB.
        SourcePage figure = Assert.Single(PageReaders.Read(DocumentKinds.Pdf, HandPdf.WithPicture(0, withText: true), Limits(64 * 1024), default));
        Assert.Single(figure.Figures);
        SourcePage scanned = Assert.Single(PageReaders.Read(DocumentKinds.Pdf, HandPdf.WithPicture(0, withText: false), Limits(64 * 1024), default));
        Assert.True(scanned.NeedsModel);
    }

    [Fact]
    public void Once_a_document_is_past_its_most_nothing_more_is_decoded()
    {
        PdfDecoding decoding = new(Megabyte, 40_000_000, default);
        IFilterProvider filters = decoding.Filters();
        IFilter flate = Assert.Single(filters.GetNamedFilters([NameToken.FlateDecode]));
        DictionaryToken stream = Stream(NameToken.FlateDecode);

        Assert.Throws<PdfTooLargeException>(() => flate.Decode(Packed(new byte[2 * Megabyte]), stream, filters, 0));
        Assert.True(decoding.Passed);
        long used = decoding.Used;

        // Another stream, of any filter, is nothing now, and nothing more is counted.
        foreach (IFilter filter in filters.GetAllFilters())
        {
            Assert.True(filter.Decode(Packed(Encoding.ASCII.GetBytes("BT ET")), stream, filters, 0).IsEmpty);
        }

        Assert.Equal(used, decoding.Used);
    }

    [Fact]
    public void Past_the_deadline_nothing_more_is_decoded()
    {
        using CancellationTokenSource cancelled = new();
        cancelled.Cancel();
        PdfDecoding decoding = new(Megabyte, 40_000_000, cancelled.Token);
        IFilterProvider filters = decoding.Filters();
        IFilter flate = Assert.Single(filters.GetNamedFilters([NameToken.FlateDecode]));
        Assert.True(flate.Decode(Packed(new byte[1000]), Stream(NameToken.FlateDecode), filters, 0).IsEmpty);
        Assert.Equal(0, decoding.Used);
    }

    [Fact]
    public void CCITT_takes_its_rows_from_the_pictures_height_and_isnt_decoded_without_either()
    {
        PdfDecoding decoding = new(Megabyte, 40_000_000, default);
        IFilterProvider filters = decoding.Filters();
        IFilter ccitt = Assert.Single(filters.GetNamedFilters([NameToken.CcittfaxDecode]));

        // No rows and no height: PdfPig would decode nothing into an empty picture; it isn't decoded at all.
        Assert.Throws<InvalidDataException>(() => ccitt.Decode(new byte[16], Stream(NameToken.CcittfaxDecode), filters, 0));

        // Rows 0 (the default, "to the end") and a height of 10 million at 1,728 columns: 216 bytes a row, 2 GB in
        // all, refused before PdfPig makes room for it.
        DictionaryToken tall = Stream(NameToken.CcittfaxDecode, (NameToken.Height, new NumericToken(10_000_000)),
            parameters: [(NameToken.Rows, new NumericToken(0))]);
        Assert.Throws<PdfTooLargeException>(() => ccitt.Decode(new byte[16], tall, filters, 0));
    }

    [Fact]
    public void A_CCITT_picture_past_its_own_allowance_is_left_out_without_refusing_the_document()
    {
        PdfDecoding decoding = new(Megabyte, 40_000_000, default);
        IFilterProvider filters = decoding.Filters();
        IFilter ccitt = Assert.Single(filters.GetNamedFilters([NameToken.CcittfaxDecode]));
        DictionaryToken wide = Stream(NameToken.CcittfaxDecode, (NameToken.Height, new NumericToken(1000)),
            parameters: [(NameToken.Columns, new NumericToken(int.MaxValue))]);
        using (decoding.Picture(1000))
        {
            Assert.Throws<PdfPictureTooLargeException>(() => ccitt.Decode(new byte[16], wide, filters, 0));
        }

        Assert.False(decoding.Passed);
    }

    [Theory]
    [InlineData(15, 3, 8, 20)] // PNG's predictors, each row's own (Sub, Up, Average, Paeth, none)
    [InlineData(12, 1, 8, 64)] // PNG's Up for every row
    [InlineData(2, 3, 8, 20)] // TIFF's, 8 bits
    [InlineData(2, 2, 16, 10)] // TIFF's, 16 bits
    [InlineData(2, 1, 1, 37)] // TIFF's, 1 bit
    [InlineData(2, 1, 4, 21)] // TIFF's, 4 bits
    public void Flate_and_LZW_with_a_predictor_decode_as_PdfPigs_own(int predictor, int colors, int bits, int columns)
    {
        Random random = new(predictor * 1000 + colors * 100 + bits);
        int row = (columns * colors * bits + 7) / 8;
        List<byte> data = [];
        for (int r = 0; r < 25; r++)
        {
            if (predictor >= 10)
            {
                data.Add(predictor == 15 ? (byte)(r % 5) : (byte)(predictor - 10));
            }

            byte[] bytes = new byte[row];
            random.NextBytes(bytes);
            data.AddRange(bytes);
        }

        data.AddRange([1, 2, 3]); // and part of a row, which both make whole
        (NameToken, IToken)[] parameters =
        [
            (NameToken.Predictor, new NumericToken(predictor)), (NameToken.Colors, new NumericToken(colors)),
            (NameToken.BitsPerComponent, new NumericToken(bits)), (NameToken.Columns, new NumericToken(columns)),
        ];

        PdfDecoding decoding = new(Megabyte, 40_000_000, default);
        IFilterProvider filters = decoding.Filters();

        DictionaryToken flated = Stream(NameToken.FlateDecode, parameters: parameters);
        byte[] packed = Packed([.. data]);
        byte[] theirs = new FlateFilter().Decode(packed, flated, DefaultFilterProvider.Instance, 0).ToArray();
        byte[] ours = Assert.Single(filters.GetNamedFilters([NameToken.FlateDecode])).Decode(packed, flated, filters, 0).ToArray();
        Assert.Equal(theirs, ours);
        Assert.NotEqual([.. data], ours); // a predictor was undone

        DictionaryToken lzwed = Stream(NameToken.LzwDecode, parameters: parameters);
        byte[] coded = Lzw.Encode([.. data]);
        theirs = new LzwFilter().Decode(coded, lzwed, DefaultFilterProvider.Instance, 0).ToArray();
        ours = Assert.Single(filters.GetNamedFilters([NameToken.LzwDecode])).Decode(coded, lzwed, filters, 0).ToArray();
        Assert.Equal(theirs, ours);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    public void LZW_decodes_as_PdfPigs_own_across_its_code_sizes_and_a_full_table(int earlyChange)
    {
        // Text that fills the table more than once (Clear codes), and a long run (strings longer than a code's bytes).
        Random random = new(7);
        byte[] text = [.. Enumerable.Range(0, 60_000).Select(_ => (byte)"abcdefgh  \n"[random.Next(11)]), .. new byte[30_000]];
        DictionaryToken stream = Stream(NameToken.LzwDecode, parameters: [(NameToken.EarlyChange, new NumericToken(earlyChange))]);
        byte[] coded = Lzw.Encode(text, early: earlyChange == 1);

        byte[] theirs = new LzwFilter().Decode(coded, stream, DefaultFilterProvider.Instance, 0).ToArray();
        PdfDecoding decoding = new(Megabyte, 40_000_000, default);
        IFilterProvider filters = decoding.Filters();
        byte[] ours = Assert.Single(filters.GetNamedFilters([NameToken.LzwDecode])).Decode(coded, stream, filters, 0).ToArray();
        Assert.Equal(text, theirs);
        Assert.Equal(text, ours);
        Assert.Equal(text.Length, decoding.Used);
    }

    [Fact]
    public void Flate_data_that_wont_inflate_is_given_back_as_it_came()
    {
        PdfDecoding decoding = new(Megabyte, 40_000_000, default);
        IFilterProvider filters = decoding.Filters();
        byte[] broken = [0x78, 0x9C, 0xFF, 0xFF, 0xFF, 0xFF, 0x00];
        DictionaryToken stream = Stream(NameToken.FlateDecode);
        Assert.Equal(new FlateFilter().Decode(broken, stream, DefaultFilterProvider.Instance, 0).ToArray(),
            Assert.Single(filters.GetNamedFilters([NameToken.FlateDecode])).Decode(broken, stream, filters, 0).ToArray());
    }

    private static DictionaryToken Stream(NameToken filter, (NameToken, IToken)? extra = null, (NameToken, IToken)[]? parameters = null)
    {
        Dictionary<NameToken, IToken> d = new() { [NameToken.Filter] = filter };
        if (extra is { } e)
        {
            d[e.Item1] = e.Item2;
        }

        if (parameters is not null)
        {
            d[NameToken.DecodeParms] = new DictionaryToken(parameters.ToDictionary(p => p.Item1, p => p.Item2));
        }

        return new DictionaryToken(d);
    }

    internal static byte[] Packed(byte[] data, int spaces = 0)
    {
        using MemoryStream packed = new();
        using (ZLibStream z = new(packed, CompressionLevel.Fastest, leaveOpen: true))
        {
            z.Write(data);
            byte[] chunk = [.. Enumerable.Repeat((byte)' ', (int)Math.Min(spaces, Megabyte))];
            for (long left = spaces; left > 0; left -= chunk.Length)
            {
                z.Write(chunk, 0, (int)Math.Min(left, chunk.Length));
            }
        }

        return packed.ToArray();
    }
}

/// <summary>An ASCII85 encoder: five characters for four bytes, z for four zeros, a last group of one more character than its bytes.</summary>
internal static class Ascii85
{
    public static string Encode(byte[] data, bool ended)
    {
        StringBuilder text = new();
        for (int i = 0; i < data.Length; i += 4)
        {
            int n = Math.Min(4, data.Length - i);
            uint value = 0;
            for (int k = 0; k < 4; k++)
            {
                value = (value << 8) | (k < n ? data[i + k] : 0u);
            }

            if (n == 4 && value == 0)
            {
                text.Append('z');
                continue;
            }

            char[] group = new char[5];
            for (int k = 4; k >= 0; k--)
            {
                group[k] = (char)(value % 85 + 33);
                value /= 85;
            }

            text.Append(group, 0, n + 1);
        }

        return ended ? text.Append("~>").ToString() : text.ToString();
    }
}

/// <summary>An LZW encoder as PDF's: codes from 9 to 12 bits, high bits first, a Clear code when the table is full.</summary>
internal static class Lzw
{
    public static byte[] Encode(byte[] data, bool early = true)
    {
        List<byte> output = [];
        long buffer = 0;
        int buffered = 0;
        void Write(int code, int bits)
        {
            buffer = (buffer << bits) | (uint)code;
            buffered += bits;
            while (buffered >= 8)
            {
                output.Add((byte)(buffer >> (buffered - 8)));
                buffered -= 8;
            }

            buffer &= (1L << buffered) - 1;
        }

        // The decoder names one code fewer than the encoder has made, and early change takes one more.
        int Bits(int next)
        {
            int named = next + (early ? 0 : -1);
            return named >= 2048 ? 12 : named >= 1024 ? 11 : named >= 512 ? 10 : 9;
        }

        Dictionary<(int, byte), int> table = [];
        int nextCode = 258;
        Write(256, 9);
        int current = -1;
        foreach (byte b in data)
        {
            if (current < 0)
            {
                current = b;
                continue;
            }

            if (table.TryGetValue((current, b), out int code))
            {
                current = code;
                continue;
            }

            Write(current, Bits(nextCode));
            table[(current, b)] = nextCode++;
            if (nextCode == 4095)
            {
                Write(256, Bits(nextCode));
                table.Clear();
                nextCode = 258;
                current = b;
                continue;
            }

            current = b;
        }

        if (current >= 0)
        {
            Write(current, Bits(nextCode));
            nextCode++;
        }

        Write(257, Bits(nextCode));
        if (buffered > 0)
        {
            output.Add((byte)(buffer << (8 - buffered)));
        }

        return [.. output];
    }
}

/// <summary>PDFs written by hand, for what a writer wouldn't make: streams packed past reason, object streams.</summary>
internal static class HandPdf
{
    private const string Text = "BT /F1 12 Tf 40 780 Td (Hello, packed world.) Tj ET\n";

    private static byte[] Ascii(string s) => Encoding.ASCII.GetBytes(s);

    private static byte[] StreamObject(string dictionary, byte[] data) =>
        [.. Ascii($"<< {dictionary} /Length {data.Length} >>\nstream\n"), .. data, .. Ascii("\nendstream")];

    /// <summary>
    /// A page whose content stream is its text and so many spaces: packed by Flate, or by LZW, or as RunLength's
    /// repeats of 128 (the padding a multiple of 128) packed by Flate.
    /// </summary>
    public static byte[] WithContent(int padding, string filter = "FlateDecode", string extra = "")
    {
        (byte[] data, string filters) = filter switch
        {
            "LZWDecode" => (Lzw.Encode([.. Ascii(Text), .. Enumerable.Repeat((byte)' ', padding)]), "/LZWDecode"),
            // The text, then zeros (white space to a content stream) written as z, the ASCII85 packed by Flate.
            "ASCII85Decode" => (PdfDecodingTests.Packed(Ascii(Ascii85.Encode([.. Ascii(Text.PadRight((Text.Length + 3) / 4 * 4)), .. new byte[padding / 4 * 4]], ended: true))),
                "[/FlateDecode /ASCII85Decode]"),
            "RunLengthDecode" => (PdfDecodingTests.Packed(RunLength(Text, padding)), "[/FlateDecode /RunLengthDecode]"),
            _ => (PdfDecodingTests.Packed(Ascii(Text), padding), "/FlateDecode"),
        };

        return Classic(
        [
            Ascii("<< /Type /Catalog /Pages 2 0 R >>"),
            Ascii("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            Ascii("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>"),
            Ascii("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"),
            StreamObject($"/Filter {filters} {extra}", data),
        ]);
    }

    /// <summary>The text as RunLength's literal run, then spaces as repeats of 128.</summary>
    private static byte[] RunLength(string text, int spaces)
    {
        List<byte> data = [];
        byte[] t = Ascii(text);
        for (int i = 0; i < t.Length; i += 128)
        {
            int n = Math.Min(128, t.Length - i);
            data.Add((byte)(n - 1));
            data.AddRange(t.AsSpan(i, n).ToArray());
        }

        for (int i = 0; i < spaces / 128; i++)
        {
            data.Add(129);
            data.Add((byte)' ');
        }

        data.Add(128);
        return [.. data];
    }

    /// <summary>
    /// A PDF 1.5 whose page tree is in an object stream, padded with so many spaces after its objects, found through a
    /// cross-reference stream.
    /// </summary>
    public static byte[] WithObjectStream(int padding)
    {
        string pages = "<< /Type /Pages /Kids [3 0 R] /Count 1 >>";
        string page = "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>";
        string header = $"2 0 3 {pages.Length + 1} ";
        byte[] objects = Ascii(header + pages + " " + page);

        using MemoryStream pdf = new();
        void Write(byte[] b) => pdf.Write(b);
        Write(Ascii("%PDF-1.5\n"));
        long[] offsets = new long[7];
        void Object(int number, byte[] body)
        {
            offsets[number] = pdf.Position;
            Write(Ascii($"{number} 0 obj\n"));
            Write(body);
            Write(Ascii("\nendobj\n"));
        }

        Object(1, Ascii("<< /Type /Catalog /Pages 2 0 R >>"));
        Object(4, Ascii("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"));
        Object(5, StreamObject("", Ascii(Text)));
        Object(6, StreamObject($"/Type /ObjStm /N 2 /First {header.Length} /Filter /FlateDecode", PdfDecodingTests.Packed(objects, padding)));

        // The cross-reference stream: a type, an offset (or the object stream's number), and a generation (or index).
        long xref = pdf.Position;
        List<byte> entries = [];
        void Entry(int type, long field, int index)
        {
            entries.Add((byte)type);
            entries.AddRange([(byte)(field >> 24), (byte)(field >> 16), (byte)(field >> 8), (byte)field]);
            entries.AddRange([(byte)(index >> 8), (byte)index]);
        }

        Entry(0, 0, 65535);
        Entry(1, offsets[1], 0);
        Entry(2, 6, 0);
        Entry(2, 6, 1);
        Entry(1, offsets[4], 0);
        Entry(1, offsets[5], 0);
        Entry(1, offsets[6], 0);
        Entry(1, xref, 0);
        Write(Ascii("7 0 obj\n"));
        Write(StreamObject("/Type /XRef /Size 8 /W [1 4 2] /Root 1 0 R", [.. entries]));
        Write(Ascii($"\nendobj\nstartxref\n{xref}\n%%EOF\n"));
        return pdf.ToArray();
    }

    /// <summary>
    /// A page with a picture of 400 by 300 in grey: its pixels, or (past 0) so many bytes more than they are packed
    /// in its stream. With text, or as a scanned page.
    /// </summary>
    public static byte[] WithPicture(int beyond, bool withText)
    {
        byte[] pixels = new byte[400 * 300 + beyond];
        for (int i = 0; i < 400 * 300; i++)
        {
            pixels[i] = (byte)(i % 251);
        }

        string content = "q 400 0 0 300 100 400 cm /Im1 Do Q\n" + (withText ? "BT /F1 12 Tf 40 780 Td (A page of text with a picture on it, as reports have.) Tj ET" : "");
        return Classic(
        [
            Ascii("<< /Type /Catalog /Pages 2 0 R >>"),
            Ascii("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            Ascii("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 4 0 R >> /XObject << /Im1 6 0 R >> >> /Contents 5 0 R >>"),
            Ascii("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"),
            StreamObject("", Ascii(content)),
            StreamObject("/Type /XObject /Subtype /Image /Width 400 /Height 300 /ColorSpace /DeviceGray /BitsPerComponent 8 /Filter /FlateDecode",
                PdfDecodingTests.Packed(pixels)),
        ]);
    }

    /// <summary>
    /// Pages of text with so many copies of one picture each: 1,000 by 1,000 in colour, 3 MB unpacked, drawn 200 by
    /// 150 points, top to bottom.
    /// </summary>
    public static byte[] WithPictures(int pages, int perPage)
    {
        byte[] pixels = new byte[1000 * 1000 * 3];
        for (int i = 0; i < pixels.Length; i++)
        {
            pixels[i] = (byte)(i / 3 % 1000 * 255 / 1000);
        }

        StringBuilder content = new("BT /F1 12 Tf 40 800 Td (A page of text with pictures on it, as reports have.) Tj ET\n");
        for (int i = 0; i < perPage; i++)
        {
            content.Append($"q 200 0 0 150 50 {600 - i * 170} cm /Im1 Do Q\n");
        }

        int first = 5; // the first page's object; each page's content follows it
        string kids = string.Join(" ", Enumerable.Range(0, pages).Select(i => $"{first + i * 2} 0 R"));
        List<byte[]> objects =
        [
            Ascii("<< /Type /Catalog /Pages 2 0 R >>"),
            Ascii($"<< /Type /Pages /Kids [{kids}] /Count {pages} >>"),
            Ascii("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"),
            StreamObject("/Type /XObject /Subtype /Image /Width 1000 /Height 1000 /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /FlateDecode",
                PdfDecodingTests.Packed(pixels)),
        ];
        for (int i = 0; i < pages; i++)
        {
            objects.Add(Ascii($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 3 0 R >> /XObject << /Im1 4 0 R >> >> /Contents {first + i * 2 + 1} 0 R >>"));
            objects.Add(StreamObject("", Ascii(content.ToString())));
        }

        return Classic(objects);
    }

    /// <summary>Objects numbered from 1, the first the catalog, with a classic cross-reference table.</summary>
    private static byte[] Classic(IReadOnlyList<byte[]> objects)
    {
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
}
