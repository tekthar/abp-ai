using System.IO.Compression;
using System.Runtime.InteropServices;
using UglyToad.PdfPig.Filters;
using UglyToad.PdfPig.Tokens;
using UglyToad.PdfPig.Util;

namespace AbpDocuments.Reading;

/// <summary>A PDF whose streams unpack to more than a document may: it's refused with the size.</summary>
internal sealed class PdfTooLargeException(long most) : Exception($"The PDF's contents unpack to more than {most / (1024 * 1024):N0} MB.")
{
    public long Most => most;
}

/// <summary>A picture whose stream unpacks to more than its size allows: the picture is left out, the document read.</summary>
internal sealed class PdfPictureTooLargeException() : Exception("A picture's stream unpacks to more than its size allows.");

/// <summary>
/// A PDF's decoding, counted as it decodes: everything PdfPig decodes as it reads (object streams, content streams,
/// fonts, forms) takes from one running total for the document. A picture the reader decodes (a figure, a scanned
/// page) takes from an allowance of its own, of the bytes its size allows, and from one the page's pictures share, of
/// what a picture of the most pixels may take: PdfPig keeps a picture's decoded bytes while the page's pictures are
/// held, so they add up on a page, and are let go at the next. So a scanned document isn't refused for its pages'
/// images; what a stream's dictionary says it is gives it nothing. Past the total, or past the reading's deadline,
/// every filter returns nothing at once, so a lenient PdfPig that keeps going decodes nothing more. The reader checks
/// <see cref="Passed"/> after each PdfPig call, since PdfPig catches some of what the filters throw.
/// </summary>
/// <param name="most">The most a document's streams unpack to, in all, besides its pictures.</param>
/// <param name="maxImagePixels">The most pixels a picture may have: it and its mask unpack to no more than 8 bytes each.</param>
internal sealed class PdfDecoding(long most, long maxImagePixels, CancellationToken cancellationToken)
{
    /// <summary>What a picture may unpack to beyond 8 bytes a pixel: a little, for a predictor's last row and the like.</summary>
    internal const long PictureSlack = 1024 * 1024;

    private long _used;
    private long _pagePictures;
    private PdfMeter? _picture;

    /// <summary>The most a page's pictures may unpack to, together: what one of the most pixels may.</summary>
    public long MostOnAPage => maxImagePixels * 8 + PictureSlack;

    public long Most => most;

    public long Used => _used;

    /// <summary>Whether the document's streams have unpacked to more than they may.</summary>
    public bool Passed { get; private set; }

    /// <summary>Whether nothing more is decoded: past the most, or past the deadline.</summary>
    public bool Stopped => Passed || cancellationToken.IsCancellationRequested;

    public CancellationToken CancellationToken => cancellationToken;

    /// <summary>The filters PdfPig is given to read this document with.</summary>
    public IFilterProvider Filters() => new PdfFilters(this);

    /// <summary>The meter a stream's decoding counts on: the picture's being decoded, or the document's.</summary>
    public PdfMeter Meter() => _picture ?? new PdfMeter(this, null);

    /// <summary>
    /// A picture of so many pixels being decoded: until it's disposed, what's decoded (the picture, its mask) takes
    /// from the picture's own allowance, past which the picture is left out.
    /// </summary>
    public IDisposable Picture(long pixels)
    {
        _picture = new PdfMeter(this, Math.Min(Math.Max(0, pixels), maxImagePixels) * 8 + PictureSlack);
        return new PictureDone(this);
    }

    private sealed class PictureDone(PdfDecoding decoding) : IDisposable
    {
        public void Dispose() => decoding._picture = null;
    }

    /// <summary>The next page is read: the last page's pictures are let go, and this one's start from nothing.</summary>
    public void NextPage() => _pagePictures = 0;

    /// <summary>A picture's bytes taken from what the page's pictures share: past it, the picture is left out.</summary>
    internal void TakeOnPage(long bytes)
    {
        _pagePictures += bytes;
        if (_pagePictures > MostOnAPage)
        {
            throw new PdfPictureTooLargeException();
        }
    }

    /// <summary>The document's bytes taken: past the most, it's refused, and nothing more is decoded.</summary>
    internal void Take(long bytes)
    {
        _used += bytes;
        if (_used > most)
        {
            Passed = true;
            throw new PdfTooLargeException(most);
        }
    }

}

/// <summary>What one stream's decoding has taken: of a picture's own allowance and its page's, or of the document's.</summary>
internal sealed class PdfMeter(PdfDecoding decoding, long? picture)
{
    private long _used;

    /// <summary>How many bytes are left to take.</summary>
    public long Left => picture is { } most ? Math.Min(most - _used, decoding.MostOnAPage) : decoding.Most - decoding.Used;

    /// <summary>Bytes about to be written or allocated: past what's left, the stream (a picture) or the document is refused.</summary>
    public void Take(long bytes)
    {
        decoding.CancellationToken.ThrowIfCancellationRequested();
        if (picture is { } most)
        {
            _used += bytes;
            if (_used > most)
            {
                throw new PdfPictureTooLargeException();
            }

            decoding.TakeOnPage(bytes);
        }
        else
        {
            decoding.Take(bytes);
        }
    }
}

/// <summary>Where a filter writes what it decodes: each write is taken from the meter before it's kept.</summary>
internal sealed class PdfOutput : Stream
{
    private readonly PdfMeter _meter;
    private readonly MemoryStream _bytes;

    public PdfOutput(PdfMeter meter, int inputLength)
    {
        _meter = meter;
        long guess = Math.Clamp(inputLength * 2L, 256, Math.Max(256, Math.Min(meter.Left, 16L * 1024 * 1024)));
        _bytes = new MemoryStream((int)guess);
    }

    /// <summary>What was written, without copying it.</summary>
    public Memory<byte> Written => _bytes.GetBuffer().AsMemory(0, (int)_bytes.Length);

    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => _bytes.Length;

    public override long Position
    {
        get => _bytes.Length;
        set => throw new NotSupportedException();
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        _meter.Take(buffer.Length);
        _bytes.Write(buffer);
    }

    public override void WriteByte(byte value) => Write([value]);

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        // The bytes stay: what was written is handed back after the stream is done with.
        base.Dispose(disposing);
    }
}

/// <summary>
/// The filters PdfPig reads a document with: Flate, LZW, RunLength and ASCII85 the package's own, counting as they
/// write (each may come after another in a chain, whose output is already near the most); ASCIIHex PdfPig's, counted
/// when it returns (it halves what it's given); CCITT PdfPig's, once the size it says it is fits; DCT, JPX and JBIG2
/// PdfPig's, which it doesn't decode. Every one returns nothing once the decoding has stopped.
/// </summary>
internal sealed class PdfFilters(PdfDecoding decoding) : BaseFilterProvider(Of(decoding))
{
    private static Dictionary<string, IFilter> Of(PdfDecoding decoding)
    {
        IFilter flate = new PdfFlateFilter(decoding);
        IFilter lzw = new PdfLzwFilter(decoding);
        IFilter runLength = new PdfRunLengthFilter(decoding);
        IFilter ascii85 = new PdfAscii85Filter(decoding);
        IFilter asciiHex = new PdfCountedFilter(new AsciiHexDecodeFilter(), decoding);
        IFilter ccitt = new PdfCcittFilter(new CcittFaxDecodeFilter(), decoding);
        IFilter dct = new PdfStoppedFilter(new DctDecodeFilter(), decoding);
        IFilter jbig2 = new PdfStoppedFilter(new Jbig2DecodeFilter(), decoding);
        IFilter jpx = new PdfStoppedFilter(new JpxDecodeFilter(), decoding);
        return new Dictionary<string, IFilter>
        {
            [NameToken.FlateDecode.Data] = flate,
            [NameToken.FlateDecodeAbbreviation.Data] = flate,
            [NameToken.LzwDecode.Data] = lzw,
            [NameToken.LzwDecodeAbbreviation.Data] = lzw,
            [NameToken.RunLengthDecode.Data] = runLength,
            [NameToken.RunLengthDecodeAbbreviation.Data] = runLength,
            [NameToken.Ascii85Decode.Data] = ascii85,
            [NameToken.Ascii85DecodeAbbreviation.Data] = ascii85,
            [NameToken.AsciiHexDecode.Data] = asciiHex,
            [NameToken.AsciiHexDecodeAbbreviation.Data] = asciiHex,
            [NameToken.CcittfaxDecode.Data] = ccitt,
            [NameToken.CcittfaxDecodeAbbreviation.Data] = ccitt,
            [NameToken.DctDecode.Data] = dct,
            [NameToken.DctDecodeAbbreviation.Data] = dct,
            [NameToken.Jbig2Decode.Data] = jbig2,
            [NameToken.JpxDecode.Data] = jpx,
        };
    }

    /// <summary>The bytes of a stream as a stream to read, without copying them when they're an array's.</summary>
    internal static MemoryStream Reading(Memory<byte> input) =>
        MemoryMarshal.TryGetArray(input, out ArraySegment<byte> segment) && segment.Array is not null
            ? new MemoryStream(segment.Array, segment.Offset, segment.Count, writable: false)
            : new MemoryStream(input.ToArray(), writable: false);
}

/// <summary>
/// FlateDecode: zlib's data inflated through the meter, then its predictor, if it has one. Data that won't inflate is
/// given back as it came, as PdfPig's own filter does, but never what the meter refused.
/// </summary>
internal sealed class PdfFlateFilter(PdfDecoding decoding) : IFilter
{
    public bool IsSupported => true;

    public Memory<byte> Decode(Memory<byte> input, DictionaryToken streamDictionary, IFilterProvider filterProvider, int filterIndex)
    {
        if (decoding.Stopped)
        {
            return Memory<byte>.Empty;
        }

        PdfMeter meter = decoding.Meter();
        PdfPrediction prediction = PdfPrediction.Of(DecodeParameterResolver.GetFilterParameters(streamDictionary, filterIndex));
        try
        {
            using PdfOutput output = new(meter, input.Length);
            using (Stream sink = prediction.Wrap(output, meter))
            using (MemoryStream packed = PdfFilters.Reading(input))
            {
                // zlib's two bytes of header, as PdfPig skips them, then the deflated data.
                packed.ReadByte();
                packed.ReadByte();
                using DeflateStream inflating = new(packed, CompressionMode.Decompress);
                inflating.CopyTo(sink, 64 * 1024);
                sink.Flush();
            }

            return output.Written;
        }
        catch (Exception e) when (e is not (PdfTooLargeException or PdfPictureTooLargeException or OperationCanceledException))
        {
            return input;
        }
    }
}

/// <summary>
/// LZWDecode: codes of 9 to 12 bits, a table of at most 4,096 strings (none is added once it's full, since a 12-bit
/// code can't name more), <c>/EarlyChange</c> as the stream says (1 by default), then its predictor. Data that ends
/// without its end code is what it decoded to by then.
/// </summary>
internal sealed class PdfLzwFilter(PdfDecoding decoding) : IFilter
{
    private const int Clear = 256;
    private const int End = 257;
    private const int Most = 4096;

    public bool IsSupported => true;

    public Memory<byte> Decode(Memory<byte> input, DictionaryToken streamDictionary, IFilterProvider filterProvider, int filterIndex)
    {
        if (decoding.Stopped)
        {
            return Memory<byte>.Empty;
        }

        PdfMeter meter = decoding.Meter();
        DictionaryToken parameters = DecodeParameterResolver.GetFilterParameters(streamDictionary, filterIndex);
        bool early = parameters.GetIntOrDefault(NameToken.EarlyChange, 1) == 1;
        PdfPrediction prediction = PdfPrediction.Of(parameters);
        using PdfOutput output = new(meter, input.Length);
        using (Stream sink = prediction.Wrap(output, meter))
        {
            Inflate(input.Span, early, sink);
            sink.Flush();
        }

        return output.Written;
    }

    internal static void Inflate(ReadOnlySpan<byte> input, bool early, Stream sink)
    {
        int[] prefix = new int[Most];
        byte[] last = new byte[Most];
        byte[] first = new byte[Most];
        int[] length = new int[Most];
        for (int i = 0; i < 256; i++)
        {
            prefix[i] = -1;
            last[i] = first[i] = (byte)i;
            length[i] = 1;
        }

        byte[] word = new byte[Most];
        int next = 258, bits = 9, previous = -1;
        int buffer = 0, buffered = 0, at = 0;
        while (true)
        {
            while (buffered < bits && at < input.Length)
            {
                buffer = (buffer << 8) | input[at++];
                buffered += 8;
            }

            if (buffered < bits)
            {
                return; // The data ends without its end code.
            }

            int code = (buffer >> (buffered - bits)) & ((1 << bits) - 1);
            buffered -= bits;
            buffer &= (1 << buffered) - 1;
            if (code == Clear)
            {
                next = 258;
                bits = 9;
                previous = -1;
                continue;
            }

            if (code == End)
            {
                return;
            }

            if (previous < 0)
            {
                if (code > 255)
                {
                    throw new InvalidDataException($"An LZW stream starts with code {code}.");
                }

                sink.WriteByte((byte)code);
                previous = code;
                continue;
            }

            int start;
            byte head;
            if (code < next)
            {
                start = Spell(code, prefix, last, length, word);
                head = first[code];
                sink.Write(word, start, Most - start);
            }
            else if (code == next && next < Most)
            {
                // The string the code is about to name: the previous one and its own first byte.
                start = Spell(previous, prefix, last, length, word);
                head = first[previous];
                sink.Write(word, start, Most - start);
                sink.WriteByte(head);
            }
            else
            {
                throw new InvalidDataException($"An LZW stream has code {code} before its table has it.");
            }

            if (next < Most)
            {
                prefix[next] = previous;
                last[next] = head;
                first[next] = first[previous];
                length[next] = length[previous] + 1;
                next++;
            }

            previous = code;
            int named = next + (early ? 1 : 0);
            bits = named >= 2048 ? 12 : named >= 1024 ? 11 : named >= 512 ? 10 : 9;
        }
    }

    /// <summary>A code's string, written at the end of the buffer: where it starts.</summary>
    private static int Spell(int code, int[] prefix, byte[] last, int[] length, byte[] word)
    {
        int start = Most - length[code];
        for (int i = Most - 1, c = code; c >= 0; c = prefix[c], i--)
        {
            word[i] = last[c];
        }

        return start;
    }
}

/// <summary>RunLengthDecode: runs and repeats written through the meter, since its input may be another filter's output already near the most.</summary>
internal sealed class PdfRunLengthFilter(PdfDecoding decoding) : IFilter
{
    public bool IsSupported => true;

    public Memory<byte> Decode(Memory<byte> input, DictionaryToken streamDictionary, IFilterProvider filterProvider, int filterIndex)
    {
        if (decoding.Stopped)
        {
            return Memory<byte>.Empty;
        }

        PdfMeter meter = decoding.Meter();
        using PdfOutput output = new(meter, input.Length);
        ReadOnlySpan<byte> span = input.Span;
        Span<byte> repeat = stackalloc byte[128];
        int i = 0;
        while (i < span.Length)
        {
            byte b = span[i];
            if (b == 128)
            {
                break;
            }

            if (b < 128)
            {
                int count = Math.Min(b + 1, span.Length - i - 1);
                output.Write(span.Slice(i + 1, count));
                i += b + 2;
            }
            else
            {
                if (i + 1 >= span.Length)
                {
                    break;
                }

                int count = 257 - b;
                repeat[..count].Fill(span[i + 1]);
                output.Write(repeat[..count]);
                i += 2;
            }
        }

        return output.Written;
    }
}

/// <summary>
/// ASCII85Decode: groups of five characters (from <c>!</c>) written as four bytes through the meter, <c>z</c> four zeros,
/// a last group of two to four characters one byte fewer, <c>~&gt;</c> the end. It decodes as PdfPig's own: only space,
/// CR and LF are skipped, and a <c>z</c> inside a group is an error. Its own since a <c>z</c> makes four bytes of one,
/// so after a Flate stream already near the most it would make four times that before a count after it saw any.
/// </summary>
internal sealed class PdfAscii85Filter(PdfDecoding decoding) : IFilter
{
    private static readonly int[] Powers = [52200625, 614125, 7225, 85, 1];

    public bool IsSupported => true;

    public Memory<byte> Decode(Memory<byte> input, DictionaryToken streamDictionary, IFilterProvider filterProvider, int filterIndex)
    {
        if (decoding.Stopped)
        {
            return Memory<byte>.Empty;
        }

        PdfMeter meter = decoding.Meter();
        using PdfOutput output = new(meter, input.Length);
        ReadOnlySpan<byte> span = input.Span;
        Span<byte> group = stackalloc byte[5];
        Span<byte> four = stackalloc byte[4];
        byte[] buffer = new byte[8192];
        int buffered = 0, n = 0;
        void Put(ReadOnlySpan<byte> bytes)
        {
            if (buffered + bytes.Length > buffer.Length)
            {
                output.Write(buffer, 0, buffered);
                buffered = 0;
            }

            bytes.CopyTo(buffer.AsSpan(buffered));
            buffered += bytes.Length;
        }

        for (int i = 0; i < span.Length; i++)
        {
            byte b = span[i];
            if (b is (byte)' ' or (byte)'\r' or (byte)'\n')
            {
                continue;
            }

            if (b == '~' && (i == span.Length - 1 || span[i + 1] == '>'))
            {
                break;
            }

            if (b == 'z')
            {
                if (n > 0)
                {
                    throw new InvalidOperationException("Encountered z within a 5 character block");
                }

                Put([0, 0, 0, 0]);
                continue;
            }

            group[n++] = unchecked((byte)(b - 33));
            if (n == 5)
            {
                Put(Bytes(group, 5, four));
                n = 0;
            }
        }

        if (n >= 2)
        {
            Put(Bytes(group, n, four));
        }

        output.Write(buffer, 0, buffered);
        return output.Written;
    }

    /// <summary>A group's bytes: four for five characters, one fewer than its characters for a last group, padded with <c>u</c>.</summary>
    private static ReadOnlySpan<byte> Bytes(Span<byte> group, int count, Span<byte> into)
    {
        for (int i = count; i < 5; i++)
        {
            group[i] = 84;
        }

        int value = 0;
        for (int i = 0; i < 5; i++)
        {
            value = unchecked(value + group[i] * Powers[i]);
        }

        into[0] = (byte)(value >> 24);
        into[1] = (byte)(value >> 16);
        into[2] = (byte)(value >> 8);
        into[3] = (byte)value;
        return into[..(count - 1)];
    }
}

/// <summary>A filter of PdfPig's that halves what it's given (ASCIIHex): what it returns is counted.</summary>
internal sealed class PdfCountedFilter(IFilter filter, PdfDecoding decoding) : IFilter
{
    public bool IsSupported => filter.IsSupported;

    public Memory<byte> Decode(Memory<byte> input, DictionaryToken streamDictionary, IFilterProvider filterProvider, int filterIndex)
    {
        if (decoding.Stopped)
        {
            return Memory<byte>.Empty;
        }

        PdfMeter meter = decoding.Meter();
        Memory<byte> decoded = filter.Decode(input, streamDictionary, filterProvider, filterIndex);
        meter.Take(decoded.Length);
        return decoded;
    }
}

/// <summary>
/// CCITTFaxDecode, PdfPig's, which makes its rows of a size it's told: those (and its working rows) are taken from
/// the meter before it runs. Its rows are the picture's height, or <c>/Rows</c>, as PdfPig takes them; a stream that
/// says neither isn't decoded.
/// </summary>
internal sealed class PdfCcittFilter(IFilter filter, PdfDecoding decoding) : IFilter
{
    public bool IsSupported => filter.IsSupported;

    public Memory<byte> Decode(Memory<byte> input, DictionaryToken streamDictionary, IFilterProvider filterProvider, int filterIndex)
    {
        if (decoding.Stopped)
        {
            return Memory<byte>.Empty;
        }

        PdfMeter meter = decoding.Meter();
        DictionaryToken parameters = DecodeParameterResolver.GetFilterParameters(streamDictionary, filterIndex);
        long columns = parameters.GetIntOrDefault(NameToken.Columns, 1728);
        long rows = parameters.GetIntOrDefault(NameToken.Rows);
        long height = streamDictionary.GetIntOrDefault(NameToken.Height, NameToken.H);
        rows = rows <= 0 || height <= 0 ? Math.Max(rows, height) : height;
        if (columns <= 0 || rows <= 0)
        {
            throw new InvalidDataException("A CCITT stream says neither its rows nor its height.");
        }

        // Its rows, each a byte per 8 columns, and its two rows of changes, 4 bytes a column each.
        meter.Take((columns + 7) / 8 * rows + (columns + 7) / 8 + 8 * (columns + 2));
        return filter.Decode(input, streamDictionary, filterProvider, filterIndex);
    }
}

/// <summary>A filter of PdfPig's that decodes nothing itself (DCT, JPX, JBIG2): it only stops with the rest.</summary>
internal sealed class PdfStoppedFilter(IFilter filter, PdfDecoding decoding) : IFilter
{
    public bool IsSupported => filter.IsSupported;

    public Memory<byte> Decode(Memory<byte> input, DictionaryToken streamDictionary, IFilterProvider filterProvider, int filterIndex) =>
        decoding.Stopped ? Memory<byte>.Empty : filter.Decode(input, streamDictionary, filterProvider, filterIndex);
}

/// <summary>
/// A stream's predictor (<c>/Predictor</c> 2 for TIFF's, 10 to 15 for PNG's, a row's own first byte saying which),
/// undone row by row as the data is written. Ported from PdfPig's <c>PngPredictor</c> (Apache License 2.0), which is
/// internal to it. Its two rows are taken from the meter before they're made, since a stream may say any size.
/// </summary>
internal sealed record PdfPrediction(int Predictor, int Colors, int BitsPerComponent, int Columns)
{
    public static PdfPrediction Of(DictionaryToken parameters) => new(
        parameters.GetIntOrDefault(NameToken.Predictor, -1),
        Math.Clamp(parameters.GetIntOrDefault(NameToken.Colors, 1), 1, 32),
        Math.Clamp(parameters.GetIntOrDefault(NameToken.BitsPerComponent, 8), 1, 16),
        Math.Max(1, parameters.GetIntOrDefault(NameToken.Columns, 1)));

    /// <summary>The stream to write the decoded data to: the output itself, without a predictor.</summary>
    public Stream Wrap(PdfOutput output, PdfMeter meter)
    {
        if (Predictor <= 1)
        {
            return output;
        }

        long row = ((long)Columns * Colors * BitsPerComponent + 7) / 8;
        meter.Take(2 * row);
        return new Rows(output, this, (int)row);
    }

    private sealed class Rows(Stream output, PdfPrediction p, int rowLength) : Stream
    {
        private readonly bool _perRow = p.Predictor >= 10;
        private int _predictor = p.Predictor;
        private byte[] _row = new byte[rowLength];
        private byte[] _last = new byte[rowLength];
        private int _filled;
        private bool _tagRead;

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            int at = 0;
            while (at < buffer.Length)
            {
                if (_perRow && _filled == 0 && !_tagRead)
                {
                    _predictor = buffer[at] + 10;
                    at++;
                    _tagRead = true;
                    continue;
                }

                int n = Math.Min(rowLength - _filled, buffer.Length - at);
                buffer.Slice(at, n).CopyTo(_row.AsSpan(_filled));
                _filled += n;
                at += n;
                if (_filled == rowLength)
                {
                    WriteRow();
                }
            }
        }

        public override void WriteByte(byte value) => Write([value]);

        public override void Flush()
        {
            if (_filled > 0)
            {
                _row.AsSpan(_filled).Clear();
                WriteRow();
            }

            output.Flush();
        }

        private void WriteRow()
        {
            Undo(_predictor, p.Colors, p.BitsPerComponent, p.Columns, _row, _last);
            output.Write(_row, 0, _row.Length);
            (_row, _last) = (_last, _row);
            _filled = 0;
            _tagRead = false;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }

    /// <summary>A row's predictor undone, from the row before it.</summary>
    internal static void Undo(int predictor, int colors, int bitsPerComponent, int columns, byte[] row, byte[] last)
    {
        int bytesPerPixel = (colors * bitsPerComponent + 7) / 8;
        int n = row.Length;
        switch (predictor)
        {
            case 2 when bitsPerComponent == 8:
                for (int i = bytesPerPixel; i < n; i++)
                {
                    row[i] = (byte)(row[i] + row[i - bytesPerPixel]);
                }

                break;
            case 2 when bitsPerComponent == 16:
                for (int i = bytesPerPixel; i < n - 1; i += 2)
                {
                    int sum = ((row[i] << 8) + row[i + 1]) + ((row[i - bytesPerPixel] << 8) + row[i - bytesPerPixel + 1]);
                    row[i] = (byte)((sum >> 8) & 0xFF);
                    row[i + 1] = (byte)(sum & 0xFF);
                }

                break;
            case 2 when bitsPerComponent == 1 && colors == 1:
                for (int i = 0; i < n; i++)
                {
                    for (int bit = 7; bit >= 0; bit--)
                    {
                        if (i == 0 && bit == 7)
                        {
                            continue;
                        }

                        int value = (row[i] >> bit) & 1;
                        int before = bit == 7 ? row[i - 1] & 1 : (row[i] >> (bit + 1)) & 1;
                        row[i] = ((value + before) & 1) == 0 ? (byte)(row[i] & ~(1 << bit)) : (byte)(row[i] | (1 << bit));
                    }
                }

                break;
            case 2:
                for (int c = colors, all = columns * colors; c < all; c++)
                {
                    int at = c * bitsPerComponent / 8, shift = 8 - c * bitsPerComponent % 8 - bitsPerComponent;
                    int beforeAt = (c - colors) * bitsPerComponent / 8, beforeShift = 8 - (c - colors) * bitsPerComponent % 8 - bitsPerComponent;
                    if (at >= n || beforeAt >= n || shift < 0 || beforeShift < 0)
                    {
                        break;
                    }

                    int mask = (1 << bitsPerComponent) - 1;
                    int sum = ((row[at] >> shift) & mask) + ((row[beforeAt] >> beforeShift) & mask);
                    row[at] = (byte)((row[at] & ~(mask << shift)) | ((sum & mask) << shift));
                }

                break;
            case 11:
                for (int i = bytesPerPixel; i < n; i++)
                {
                    row[i] = (byte)(row[i] + row[i - bytesPerPixel]);
                }

                break;
            case 12:
                for (int i = 0; i < n; i++)
                {
                    row[i] = (byte)(row[i] + last[i]);
                }

                break;
            case 13:
                for (int i = 0; i < n; i++)
                {
                    int left = i - bytesPerPixel >= 0 ? row[i - bytesPerPixel] : 0;
                    row[i] = (byte)(row[i] + (left + last[i]) / 2);
                }

                break;
            case 14:
                for (int i = 0; i < n; i++)
                {
                    int a = i - bytesPerPixel >= 0 ? row[i - bytesPerPixel] : 0;
                    int b = last[i];
                    int c = i - bytesPerPixel >= 0 ? last[i - bytesPerPixel] : 0;
                    int guess = a + b - c;
                    int pa = Math.Abs(guess - a), pb = Math.Abs(guess - b), pc = Math.Abs(guess - c);
                    row[i] = (byte)(row[i] + (pa <= pb && pa <= pc ? a : pb <= pc ? b : c));
                }

                break;
        }
    }
}
