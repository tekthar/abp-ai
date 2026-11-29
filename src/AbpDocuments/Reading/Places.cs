namespace AbpDocuments.Reading;

/// <summary>A rectangle on a page as it's shown: x, y, width and height from 0 to 1, from the page's top left.</summary>
public sealed record DocumentBox(float X, float Y, float Width, float Height)
{
    /// <summary>Boxes kept as fours (x, y, width, height), as the tables keep them.</summary>
    public static IReadOnlyList<DocumentBox> Of(float[]? flat)
    {
        if (flat is null || flat.Length < 4)
        {
            return [];
        }

        List<DocumentBox> boxes = new(flat.Length / 4);
        for (int i = 0; i + 3 < flat.Length; i += 4)
        {
            boxes.Add(new DocumentBox(flat[i], flat[i + 1], flat[i + 2], flat[i + 3]));
        }

        return boxes;
    }

    /// <summary>One box as a four, or null.</summary>
    public static DocumentBox? One(float[]? flat) => flat is { Length: >= 4 } ? new DocumentBox(flat[0], flat[1], flat[2], flat[3]) : null;

    /// <summary>Boxes as fours, each kept on the page (0 to 1), at most <paramref name="most"/>; null for none.</summary>
    public static float[]? Flat(IEnumerable<DocumentBox>? boxes, int most = DocumentsLimits.MaxBoxes)
    {
        if (boxes is null)
        {
            return null;
        }

        List<float> flat = [];
        foreach (DocumentBox b in boxes.Take(most))
        {
            float x = Clamp(b.X), y = Clamp(b.Y);
            float w = Math.Min(Clamp(b.Width), 1 - x), h = Math.Min(Clamp(b.Height), 1 - y);
            if (w > 0 && h > 0)
            {
                flat.AddRange([x, y, w, h]);
            }
        }

        return flat.Count == 0 ? null : [.. flat];
    }

    private static float Clamp(float v) => float.IsFinite(v) ? Math.Clamp(v, 0, 1) : 0;
}

/// <summary>Where a range of a page's text is on the page: its words' boxes, joined into one rectangle a line.</summary>
public static class Places
{
    /// <summary>
    /// The rectangles of the words a range of the page's text covers, one for each run of words on one line (as fours,
    /// x, y, width, height); null when the page has no words' places.
    /// </summary>
    public static float[]? BoxesOf(IReadOnlyList<SourceWord> words, int start, int length)
    {
        if (words.Count == 0 || length <= 0)
        {
            return null;
        }

        int end = start + length;
        List<float> flat = [];
        float x0 = 0, y0 = 0, x1 = 0, y1 = 0;
        bool open = false;
        foreach (SourceWord w in words)
        {
            if (w.Start + w.Length <= start || w.Start >= end)
            {
                continue;
            }

            if (open && SameLine(y0, y1, w.Y, w.Y + w.Height))
            {
                x0 = Math.Min(x0, w.X);
                x1 = Math.Max(x1, w.X + w.Width);
                y0 = Math.Min(y0, w.Y);
                y1 = Math.Max(y1, w.Y + w.Height);
                continue;
            }

            if (open)
            {
                flat.AddRange([x0, y0, x1 - x0, y1 - y0]);
            }

            (x0, y0, x1, y1, open) = (w.X, w.Y, w.X + w.Width, w.Y + w.Height, true);
        }

        if (open)
        {
            flat.AddRange([x0, y0, x1 - x0, y1 - y0]);
        }

        return flat.Count == 0 ? null : [.. flat.Take(DocumentsLimits.MaxBoxes * 4).Select(v => (float)Math.Round(v, 5))];
    }

    // Two boxes are on one line when they overlap by half the smaller's height.
    private static bool SameLine(float top, float bottom, float otherTop, float otherBottom)
    {
        float overlap = Math.Min(bottom, otherBottom) - Math.Max(top, otherTop);
        return overlap > 0.5f * Math.Min(bottom - top, otherBottom - otherTop);
    }
}
