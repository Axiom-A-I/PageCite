using System.Text.Json;
using PageCite.Application;
using PageCite.Application.Abstractions;
using PageCite.Application.Services;
using PageCite.Domain;
using PageCite.Domain.Retrieval;
using PageCite.Infrastructure.Documents;
using PageCite.Infrastructure.Loading;
using Microsoft.AspNetCore.Http.HttpResults;

namespace PageCite.Web.Endpoints;

/// <summary>Request to ingest one document.</summary>
public sealed record IngestRequest(string Id, string Content, string? Title = null, string? Source = null, Dictionary<string, string>? Metadata = null);

/// <summary>Result of one uploaded file.</summary>
/// <param name="DocumentId">Stored document id (the file name).</param>
/// <param name="Chunks">Chunks stored.</param>
/// <param name="Contextualized">Whether contextual retrieval ran.</param>
/// <param name="Pages">PDF page count, when known.</param>
/// <param name="OcrPages">PDF pages read with OCR, e.g. "18-36".</param>
/// <param name="Warnings">Content that could not be read.</param>
public sealed record UploadResult(string DocumentId, int Chunks, bool Contextualized, int? Pages, string? OcrPages, IReadOnlyList<string> Warnings)
{
    /// <summary>Builds the result from the ingest result and the loader's metadata.</summary>
    public static UploadResult From(IngestResult result, RagDocument document)
    {
        var meta = document.Metadata ?? new Dictionary<string, string>();
        var warnings = new List<string>();
        if (meta.TryGetValue(PdfDocumentLoader.SkippedPagesKey, out var skipped))
        {
            warnings.Add($"Pages {skipped} have no readable text and were not indexed. They are probably scans or photos; " +
                "turn on OCR (PageCite__Documents__Ocr=true) or check the OCR errors in the server log.");
        }

        return new UploadResult(
            result.DocumentId,
            result.Chunks,
            result.Contextualized,
            meta.TryGetValue(PdfDocumentLoader.PagesKey, out var pages) && int.TryParse(pages, out var n) ? n : null,
            meta.GetValueOrDefault(PdfDocumentLoader.OcrPagesKey),
            warnings);
    }
}

/// <summary>Search or ask request.</summary>
public sealed record QueryRequest(string Query, int? TopK = null, SearchMode? Mode = null, bool? Rerank = null, Dictionary<string, string>? Filter = null)
{
    /// <summary>Maps to the application query.</summary>
    public RagQuery ToQuery() => new() { Text = Query, TopK = TopK, Mode = Mode, Rerank = Rerank, Filter = Filter };
}

/// <summary>A search hit without the embedding.</summary>
public sealed record HitDto(string ChunkId, string DocumentId, string? Title, string? Source, string Text, string? Context, double Score, IReadOnlyDictionary<string, string> Metadata)
{
    /// <summary>Maps a hit.</summary>
    public static HitDto From(SearchHit h) =>
        new(h.Chunk.Id, h.Chunk.DocumentId, h.Chunk.Title, h.Chunk.Source, h.Chunk.Text, h.Chunk.Context, h.Score, h.Chunk.Metadata);
}

/// <summary>An answer with citations.</summary>
public sealed record AnswerDto(string Answer, IReadOnlyList<Citation> Citations, IReadOnlyList<HitDto> Hits);

/// <summary>REST endpoints.</summary>
public static class RagEndpoints
{
    /// <summary>Largest <c>topK</c> a request may ask for.</summary>
    public const int MaxTopK = 100;

    /// <summary>Maps <c>/api/*</c>.</summary>
    public static IEndpointRouteBuilder MapRagEndpoints(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api").WithTags("RAG");

        api.MapGet("/documents", async (IngestionService ingest, CancellationToken ct) => TypedResults.Ok(await ingest.ListAsync(ct)))
            .WithSummary("List document ids");

        api.MapPost("/documents", async Task<Results<Ok<IngestResult>, ValidationProblem>> (IngestRequest req, IngestionService ingest, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Id) || string.IsNullOrWhiteSpace(req.Content))
            {
                return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["document"] = ["Id and Content are required."] });
            }

            var result = await ingest.IngestAsync(new RagDocument(req.Id, req.Content, req.Title, req.Source, req.Metadata), ct);
            return TypedResults.Ok(result);
        }).WithSummary("Ingest or replace a document");

        api.MapPost("/documents/upload", async Task<Results<Ok<List<UploadResult>>, ValidationProblem, ProblemHttpResult>> (
            IFormFileCollection files, bool? replace, IEnumerable<IDocumentLoader> loaders, IngestionService ingest, ILogger<IngestRequest> log, CancellationToken ct) =>
        {
            var loaderList = loaders.ToList();
            var unsupported = files.Where(f => !loaderList.Any(l => l.CanLoad(f.FileName))).Select(f => f.FileName).ToArray();
            if (files.Count == 0 || unsupported.Length > 0)
            {
                return TypedResults.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["files"] = files.Count == 0
                        ? ["Attach at least one file."]
                        : [$"Unsupported file type: {string.Join(", ", unsupported)}. Use PDF, Word (.docx), markdown, text or HTML."],
                });
            }

            // The file name is the document id, so a clash would silently overwrite another document.
            var names = files.Select(f => Path.GetFileName(f.FileName)).ToList();
            var repeated = names.GroupBy(n => n, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key).ToArray();
            if (repeated.Length > 0)
            {
                return TypedResults.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["files"] = [$"More than one file is named {string.Join(", ", repeated)}. Rename them so each has its own name."],
                });
            }

            if (replace != true)
            {
                var existing = names.Intersect(await ingest.ListAsync(ct), StringComparer.Ordinal).ToArray();
                if (existing.Length > 0)
                {
                    return TypedResults.Problem(
                        $"Already stored: {string.Join(", ", existing)}. Add ?replace=true to replace, or rename the file.",
                        statusCode: StatusCodes.Status409Conflict,
                        title: "Document already exists",
                        extensions: new Dictionary<string, object?> { ["existing"] = existing });
                }
            }

            // Loaders read from disk, so each upload goes to a private temp folder under its own name.
            var results = new List<UploadResult>();
            var folder = Directory.CreateTempSubdirectory("pagecite-upload-");
            try
            {
                foreach (var file in files)
                {
                    var name = Path.GetFileName(file.FileName);
                    var path = Path.Combine(folder.FullName, name);
                    await using (var target = File.Create(path))
                    {
                        await file.CopyToAsync(target, ct);
                    }

                    RagDocument document;
                    try
                    {
                        document = await loaderList.First(l => l.CanLoad(path)).LoadAsync(path, ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        log.LogWarning(ex, "Could not read uploaded file {File}", name);
                        return TypedResults.ValidationProblem(new Dictionary<string, string[]>
                        {
                            ["files"] = [ex is InvalidDataException ? ex.Message : $"Could not read '{name}'. Is it a valid, unencrypted file?"],
                        });
                    }

                    var ingested = await ingest.IngestAsync(document with { Id = name, Source = name }, ct);
                    results.Add(UploadResult.From(ingested, document));
                }
            }
            finally
            {
                folder.Delete(recursive: true);
            }

            return TypedResults.Ok(results);
        }).DisableAntiforgery().ProducesProblem(StatusCodes.Status409Conflict)
            .WithSummary("Upload PDF, Word (.docx), markdown, text or HTML files")
            .WithDescription("The file name becomes the document id. If it is already stored, the upload is refused with 409 unless replace=true.");

        api.MapDelete("/documents/{id}", async (string id, IngestionService ingest, CancellationToken ct) =>
        {
            await ingest.DeleteAsync(id, ct);
            return TypedResults.NoContent();
        }).WithSummary("Delete a document");

        var queries = api.MapGroup(string.Empty).AddEndpointFilter(ValidateQueryAsync);

        queries.MapPost("/search", async (QueryRequest req, SearchService search, CancellationToken ct) =>
            TypedResults.Ok((await search.SearchAsync(req.ToQuery(), ct)).Select(HitDto.From).ToList()))
            .ProducesValidationProblem().WithSummary("Retrieve chunks (dense, keyword or hybrid)");

        queries.MapPost("/ask", async (QueryRequest req, AnswerService answers, CancellationToken ct) =>
        {
            var a = await answers.AskAsync(req.ToQuery(), ct);
            return TypedResults.Ok(new AnswerDto(a.Answer, a.Citations, a.Hits.Select(HitDto.From).ToList()));
        }).ProducesValidationProblem().WithSummary("Answer a question with citations");

        queries.MapPost("/ask/stream", async (QueryRequest req, AnswerService answers, HttpContext http, CancellationToken ct) =>
        {
            var stream = await answers.AskStreamingAsync(req.ToQuery(), ct);
            http.Response.ContentType = "text/event-stream";
            http.Response.Headers.CacheControl = "no-cache";

            await Send("sources", stream.Sources);
            await foreach (var delta in stream.Text.WithCancellation(ct))
            {
                await Send("token", delta);
            }

            await Send("done", new { });

            async Task Send(string evt, object data)
            {
                await http.Response.WriteAsync($"event: {evt}\ndata: {JsonSerializer.Serialize(data, JsonSerializerOptions.Web)}\n\n", ct);
                await http.Response.Body.FlushAsync(ct);
            }
        }).ProducesValidationProblem().WithSummary("Answer a question as Server-Sent Events: sources, token*, done");

        return app;
    }

    private static async ValueTask<object?> ValidateQueryAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var request = context.Arguments.OfType<QueryRequest>().Single();
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(request.Query))
        {
            errors["query"] = ["Query is required."];
        }

        if (request.TopK is < 1 or > MaxTopK)
        {
            errors["topK"] = [$"TopK must be between 1 and {MaxTopK}."];
        }

        try
        {
            foreach (var key in request.Filter?.Keys ?? Enumerable.Empty<string>())
            {
                MetadataKeys.Validate(key);
            }
        }
        catch (ArgumentException ex)
        {
            errors["filter"] = [ex.Message];
        }

        return errors.Count > 0 ? TypedResults.ValidationProblem(errors) : await next(context);
    }
}
