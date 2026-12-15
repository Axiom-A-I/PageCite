using PageCite.Domain;
using PageCite.Domain.Retrieval;

namespace PageCite.UnitTests.Domain;

public class RetrievalAlgorithmTests
{
    private static RagChunk Chunk(string id) => new() { Id = id, DocumentId = "d", Index = 0, Text = id };

    [Test]
    public void Rrf_rewards_items_ranked_well_in_both_lists()
    {
        var dense = new List<SearchHit> { new(Chunk("a"), 0.9), new(Chunk("b"), 0.8), new(Chunk("c"), 0.7) };
        var keyword = new List<SearchHit> { new(Chunk("c"), 9), new(Chunk("b"), 8), new(Chunk("d"), 1) };

        var fused = ReciprocalRankFusion.Fuse([(dense, 1.0), (keyword, 1.0)], topK: 4);

        // c: 1/63 + 1/61 edges out b: 1/62 + 1/62; both beat single-list items.
        fused.Select(h => h.Chunk.Id).ShouldBe(["c", "b", "a", "d"]);
    }

    [Test]
    public void Rrf_weights_shift_the_ranking()
    {
        var dense = new List<SearchHit> { new(Chunk("a"), 1) };
        var keyword = new List<SearchHit> { new(Chunk("k"), 1) };

        ReciprocalRankFusion.Fuse([(dense, 1.0), (keyword, 2.0)], 2)[0].Chunk.Id.ShouldBe("k");
        ReciprocalRankFusion.Fuse([(dense, 2.0), (keyword, 1.0)], 2)[0].Chunk.Id.ShouldBe("a");
    }

    [Test]
    public void Bm25_prefers_rare_term_matches_and_supports_removal()
    {
        var index = new Bm25Index();
        index.Upsert("1", "postgres pgvector hnsw index tuning");
        index.Upsert("2", "general database index notes");
        index.Upsert("3", "cooking pasta at home");

        var ranked = index.Score("pgvector index").OrderByDescending(x => x.Score).Select(x => x.Id).ToList();
        ranked.ShouldBe(["1", "2"]);

        index.Remove("1");
        index.Score("pgvector").ShouldBeEmpty();
        index.Count.ShouldBe(2);
    }

    [Test]
    public void Cosine_handles_identical_orthogonal_and_mismatched_vectors()
    {
        VectorMath.Cosine([1, 2, 3], [1, 2, 3]).ShouldBe(1, 1e-6);
        VectorMath.Cosine([1, 0], [0, 1]).ShouldBe(0, 1e-6);
        VectorMath.Cosine([1, 0], [1, 0, 0]).ShouldBe(0);
        VectorMath.Cosine([0, 0], [1, 1]).ShouldBe(0);
    }

    [Test]
    public void Vector_bytes_round_trip()
    {
        float[] v = [0.5f, -1.25f, 3e-7f];
        VectorMath.FromBytes(VectorMath.ToBytes(v)).ShouldBe(v);
    }

    [Test]
    public void Tokenizer_lowercases_and_drops_stop_words()
    {
        TextTokenizer.Tokenize("How does the HNSW-index work in Postgres 17?")
            .ShouldBe(["hnsw", "index", "work", "postgres", "17"]);
    }

    [TestCase("Is C# or R faster?", new[] { "c", "r", "faster" })]
    [TestCase("Section 5", new[] { "section", "5" })]
    [TestCase("It's the team\u2019s plan, don't ask", new[] { "team", "plan", "don", "ask" })]
    public void Tokenizer_keeps_single_characters_but_not_contractions(string text, string[] expected) =>
        TextTokenizer.Tokenize(text).ShouldBe(expected);
}
