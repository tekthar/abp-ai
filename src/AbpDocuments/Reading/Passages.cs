namespace AbpDocuments.Reading;

/// <summary>
/// A passage as cut: its page, its place, the heading it sits under, its text, and where that text is in its page's
/// text (its first character and how many): the text is exactly that range of the page.
/// </summary>
public sealed record CutPassage(int Page, int Ordinal, string? Heading, string Text, int Start = 0, int Length = 0)
{
    /// <summary>What's embedded: the heading, then the text, so a passage keeps what it's about.</summary>
    public string ForEmbedding => Heading is { Length: > 0 } h ? $"{h}\n\n{Text}" : Text;
}

/// <summary>
/// Cuts pages into passages: within a page at paragraph ends (a long paragraph at sentence ends, else at spaces), about
/// <c>length</c> characters each, the next starting with the last <c>overlap</c> characters of the one before. A passage
/// never spans pages, is a range of its page's text as it is, and keeps the heading above it, which carries on to the
/// pages after.
/// </summary>
public static class Passages
{
    public static IReadOnlyList<CutPassage> Cut(IEnumerable<(int Number, string Text)> pages, int length, int overlap)
    {
        length = Math.Max(200, length);
        overlap = Math.Clamp(overlap, 0, length / 3);
        List<CutPassage> result = [];
        string? heading = null;
        foreach ((int number, string text) in pages)
        {
            // The passage being made: from its first character to its end, in the page's text.
            int from = -1, to = -1;
            bool fresh = false; // it has more than the last one's tail
            string? currentHeading = heading;
            void Flush(bool keepOverlap)
            {
                (int start, int end) = from < 0 ? (0, 0) : Trimmed(text, from, to);
                if (end > start)
                {
                    result.Add(new CutPassage(number, result.Count, currentHeading, text[start..end], start, end - start));
                }

                from = to = -1;
                fresh = false;
                if (keepOverlap && overlap > 0 && end - start > overlap)
                {
                    from = TailStart(text, start, end, overlap);
                    to = end;
                }

                currentHeading = heading;
            }

            foreach ((int pStart, int pEnd) in Paragraphs(text))
            {
                if (HeadingOf(text[pStart..pEnd]) is { } h)
                {
                    // A heading starts a passage of its own section.
                    Flush(keepOverlap: false);
                    heading = h;
                    currentHeading = h;
                    continue;
                }

                foreach ((int start, int end) in Pieces(text, pStart, pEnd, length))
                {
                    if (from >= 0 && fresh && end - from > length)
                    {
                        Flush(keepOverlap: true);
                    }

                    if (from < 0)
                    {
                        from = start;
                    }

                    to = end;
                    fresh = true;
                }
            }

            Flush(keepOverlap: false);
        }

        return result;
    }

    /// <summary>A page's paragraphs as ranges: blocks between blank lines, each heading line inside a block a paragraph of its own.</summary>
    private static IEnumerable<(int Start, int End)> Paragraphs(string text)
    {
        int at = 0;
        while (at < text.Length)
        {
            int blank = text.IndexOf("\n\n", at, StringComparison.Ordinal);
            int end = blank < 0 ? text.Length : blank;
            foreach ((int s, int e) in SplitHeadings(text, at, end))
            {
                (int ts, int te) = Trimmed(text, s, e);
                if (te > ts)
                {
                    yield return (ts, te);
                }
            }

            at = blank < 0 ? text.Length : blank + 2;
        }
    }

    // A heading line inside a block (Markdown writes them without blank lines) is a paragraph of its own.
    private static IEnumerable<(int Start, int End)> SplitHeadings(string text, int start, int end)
    {
        int rest = start;
        int line = start;
        while (line < end)
        {
            int nl = text.IndexOf('\n', line, end - line);
            int lineEnd = nl < 0 ? end : nl;
            if (HeadingOf(text[line..lineEnd]) is not null)
            {
                if (line > rest)
                {
                    yield return (rest, line);
                }

                yield return (line, lineEnd);
                rest = lineEnd;
            }

            line = lineEnd + 1;
        }

        if (end > rest)
        {
            yield return (rest, end);
        }
    }

    /// <summary>A Markdown heading's words (<c># Terms</c> is <c>Terms</c>), or null.</summary>
    internal static string? HeadingOf(string paragraph)
    {
        string line = paragraph.Trim();
        if (line.Contains('\n', StringComparison.Ordinal) || !line.StartsWith('#'))
        {
            return null;
        }

        string words = line.TrimStart('#');
        return words.Length > 0 && words[0] == ' ' && line.Length - words.Length <= 6 ? Truncate(words.Trim(), 500) : null;
    }

    /// <summary>A paragraph in pieces no longer than <paramref name="length"/>: at sentence ends, else at spaces, else anywhere.</summary>
    private static IEnumerable<(int Start, int End)> Pieces(string text, int start, int end, int length)
    {
        if (end - start <= length)
        {
            yield return (start, end);
            yield break;
        }

        int at = start;
        while (at < end)
        {
            int stop = Math.Min(end, at + length);
            if (stop < end)
            {
                int cut = LastSentenceEnd(text, at + length / 2, stop);
                if (cut < 0)
                {
                    cut = text.LastIndexOf(' ', stop - 1, stop - at - length / 2);
                }

                stop = cut > at ? cut + 1 : stop;
            }

            (int ts, int te) = Trimmed(text, at, stop);
            if (te > ts)
            {
                yield return (ts, te);
            }

            at = stop;
        }
    }

    private static int LastSentenceEnd(string text, int from, int to)
    {
        for (int i = to - 1; i >= from; i--)
        {
            if (text[i] is '.' or '!' or '?' or '؟' or '۔' or '\n' && (i + 1 >= text.Length || char.IsWhiteSpace(text[i + 1])))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>Where the last <paramref name="length"/> characters of a range start, moved past a space so a word isn't cut.</summary>
    private static int TailStart(string text, int start, int end, int length)
    {
        int tail = Math.Max(start, end - length);
        int space = text.IndexOf(' ', tail, end - tail);
        return space >= 0 && space < end - 1 ? space + 1 : tail;
    }

    private static (int Start, int End) Trimmed(string text, int start, int end)
    {
        while (start < end && char.IsWhiteSpace(text[start]))
        {
            start++;
        }

        while (end > start && char.IsWhiteSpace(text[end - 1]))
        {
            end--;
        }

        return (start, end);
    }

    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n];
}
