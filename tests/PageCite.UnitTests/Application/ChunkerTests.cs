using PageCite.Application.Chunking;
using PageCite.Domain;

namespace PageCite.UnitTests.Application;

public class ChunkerTests
{
    [Test]
    public void Short_text_is_one_chunk()
    {
        var chunks = new RecursiveTextChunker(100, 10).Chunk(new RagDocument("doc", "Hello world.", "T", "s.txt"));

        chunks.Count.ShouldBe(1);
        chunks[0].Id.ShouldBe("doc#0");
        chunks[0].Title.ShouldBe("T");
        chunks[0].Source.ShouldBe("s.txt");
    }

    [Test]
    public void Long_text_splits_within_size_and_overlaps()
    {
        var sentences = Enumerable.Range(0, 200).Select(i => $"Sentence number {i} talks about topic {i % 7}.");
        var text = string.Join(" ", sentences);
        var chunker = new RecursiveTextChunker(chunkSizeTokens: 50, overlapTokens: 10);

        var chunks = chunker.Chunk(new RagDocument("d", text));

        chunks.Count.ShouldBeGreaterThan(10);
        chunks.ShouldAllBe(c => c.Text.Length <= 50 * 4 + 40 + 10);
        chunks.Select(c => c.Index).ShouldBe(Enumerable.Range(0, chunks.Count));

        // Overlap: the end of one chunk reappears at the start of the next.
        chunks[0].Text.ShouldContain(chunks[1].Text[..20]);
    }

    [Test]
    public void Every_word_survives_chunking()
    {
        var words = Enumerable.Range(0, 3000).Select(i => $"w{i}").ToList();
        var chunks = new RecursiveTextChunker(64, 0).Chunk(new RagDocument("d", string.Join(' ', words)));

        var seen = chunks.SelectMany(c => c.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToHashSet();
        words.ShouldAllBe(w => seen.Contains(w));
    }

    [Test]
    public void Markdown_chunks_carry_heading_path_and_ignore_headings_in_code()
    {
        const string md = """
            # Guide
            Intro text.

            ## Setup
            Run the installer.

            ```bash
            # not a heading
            echo hi
            ```

            ### Docker
            Use compose.

            ## Usage
            Call the API.
            """;

        var chunks = new MarkdownChunker(200, 20).Chunk(new RagDocument("g", md));
        var texts = chunks.Select(c => c.Text).ToList();

        texts.ShouldContain(t => t.StartsWith("Guide\n") && t.Contains("Intro text."));
        texts.ShouldContain(t => t.StartsWith("Guide › Setup\n") && t.Contains("# not a heading"));
        texts.ShouldContain(t => t.StartsWith("Guide › Setup › Docker\n") && t.Contains("Use compose."));
        texts.ShouldContain(t => t.StartsWith("Guide › Usage\n") && t.Contains("Call the API."));
    }

    [Test]
    public void Invalid_sizes_throw()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => new RecursiveTextChunker(100, 100));
        Should.Throw<ArgumentOutOfRangeException>(() => new RecursiveTextChunker(8, 0));
    }
}
