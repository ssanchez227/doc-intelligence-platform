using DocIntel.Worker.Chunking;

namespace DocIntel.Worker.Tests;

public class ChunkerTests
{
    private static string Words(int count) =>
        string.Join(' ', Enumerable.Range(0, count).Select(i => $"word{i}"));

    [Fact]
    public void Short_text_is_one_chunk()
    {
        Assert.Equal(["A short policy."], Chunker.Split("A short policy."));
    }

    [Fact]
    public void Long_text_is_split_into_overlapping_chunks_within_the_size()
    {
        var text = Words(2000);

        var chunks = Chunker.Split(text, size: 1000, overlap: 150);

        Assert.True(chunks.Count > 1);
        Assert.All(chunks, c => Assert.True(c.Length <= 1000, $"chunk of {c.Length}"));
        // Consecutive chunks share text at the seam.
        for (var i = 1; i < chunks.Count; i++)
        {
            var tail = chunks[i - 1].Split(' ').Last();
            Assert.Contains(tail, chunks[i]);
        }
        // Nothing is lost: every word appears in some chunk.
        var seen = chunks.SelectMany(c => c.Split(' ')).ToHashSet();
        Assert.All(text.Split(' '), w => Assert.Contains(w, seen));
    }

    [Fact]
    public void Chunks_break_at_paragraphs_when_they_can()
    {
        var paragraph = string.Join(' ', Enumerable.Repeat("policy", 120)); // 839 characters
        var text = paragraph + "\n\n" + paragraph;

        var chunks = Chunker.Split(text, size: 1000, overlap: 100);

        Assert.Equal(paragraph, chunks[0]);
    }

    [Fact]
    public void Chunks_never_split_a_word_when_a_space_is_near()
    {
        var chunks = Chunker.Split(Words(1000), size: 500, overlap: 50);

        Assert.All(chunks, c => Assert.Matches(@"^word\d+( word\d+)*$", c));
    }
}
