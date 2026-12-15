using Microsoft.Extensions.AI;

namespace PageCite.Infrastructure.Documents;

/// <summary>Reads the text in an image (OCR).</summary>
public interface IImageTextReader
{
    /// <summary>Returns the text in the image as markdown, or an empty string when there is none.</summary>
    Task<string> ReadAsync(ReadOnlyMemory<byte> image, string mediaType, CancellationToken cancellationToken = default);
}

/// <summary>
/// OCR with any vision-capable <see cref="IChatClient"/> (for example <c>gpt-4.1-mini</c>). Unlike classic
/// OCR it copes with rotated phone photos, stamps, mixed languages and tables.
/// </summary>
public sealed class ChatClientImageTextReader(IChatClient chat) : IImageTextReader
{
    internal const string NoText = "NO_TEXT";

    internal const string Prompt = $"""
        Transcribe all text in this image of a document page. It may be a phone photo, rotated or skewed.
        - Keep the reading order and keep each label next to its value.
        - Write tables as markdown tables. Do not use markdown headings; use plain lines instead.
        - Keep the original language. Do not translate, summarize or explain.
        - For a signature write [signature]; for a stamp write [stamp: <its readable text>]; for unreadable handwriting write [illegible].
        Output only the transcription. If the image contains no text, output {NoText}.
        """;

    /// <inheritdoc />
    public async Task<string> ReadAsync(ReadOnlyMemory<byte> image, string mediaType, CancellationToken cancellationToken = default)
    {
        var message = new ChatMessage(ChatRole.User, [new TextContent(Prompt), new DataContent(image, mediaType)]);
        var response = await chat.GetResponseAsync([message], new ChatOptions { Temperature = 0, MaxOutputTokens = 4096 }, cancellationToken).ConfigureAwait(false);
        var text = response.Text.Trim();
        return text.Equals(NoText, StringComparison.OrdinalIgnoreCase) ? "" : text;
    }
}
