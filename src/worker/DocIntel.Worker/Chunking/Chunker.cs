namespace DocIntel.Worker.Chunking;

/// <summary>
/// Splits text into fixed-size chunks that overlap, breaking at a paragraph, sentence
/// or word boundary near the size limit (decision log, M3: start simple; the M4
/// evaluation harness decides any change).
/// </summary>
public static class Chunker
{
    public const int DefaultSize = 1500;
    public const int DefaultOverlap = 200;

    public static IReadOnlyList<string> Split(string text, int size = DefaultSize, int overlap = DefaultOverlap)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 100);
        ArgumentOutOfRangeException.ThrowIfNegative(overlap);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(overlap, size / 2);

        var chunks = new List<string>();
        var start = 0;
        while (start < text.Length)
        {
            var end = Math.Min(start + size, text.Length);
            if (end < text.Length) end = BreakBefore(text, start, end);

            var chunk = text[start..end].Trim();
            if (chunk.Length > 0) chunks.Add(chunk);
            if (end >= text.Length) break;

            // Step back by the overlap, then forward to the start of a word.
            var next = Math.Max(end - overlap, start + 1);
            while (next < end && !char.IsWhiteSpace(text[next - 1])) next++;
            start = next;
        }
        return chunks;
    }

    // The best break in the last third of the window: paragraph, then sentence, then space.
    private static int BreakBefore(string text, int start, int end)
    {
        var floor = start + (end - start) * 2 / 3;
        var paragraph = text.LastIndexOf("\n\n", end - 1, end - floor, StringComparison.Ordinal);
        if (paragraph > floor) return paragraph + 2;

        for (var i = end - 1; i > floor; i--)
        {
            if (text[i] is '.' or '!' or '?' && char.IsWhiteSpace(text[i + 1])) return i + 1;
        }
        for (var i = end - 1; i > floor; i--)
        {
            if (char.IsWhiteSpace(text[i])) return i + 1;
        }
        return end; // one long word: cut it
    }
}
