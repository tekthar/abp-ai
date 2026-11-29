using System.Text.Json;
using System.Text.Json.Nodes;
using AbpAi;
using Microsoft.Extensions.Options;
using Volo.Abp.DependencyInjection;

namespace AbpDocuments.Reading;

/// <summary>What a model says of a figure: its kind, what it shows, the text inside it, and the model that said so.</summary>
public sealed record FigureDescription(string Kind, string Description, string Text, string Model);

/// <summary>
/// Describes a figure through AbpAi: its image, the document's caption for it, and a request for its kind (chart,
/// table, diagram, photo, map, other), what it shows and the text inside it, as JSON (held to a schema when the model
/// follows one). The call carries the document's data class, scope and adder, so only a model allowed that class sees
/// it, and its purpose (<see cref="DocumentsPurposes.Describe"/>) sets it apart in AbpAi's usage.
/// </summary>
public class FigureText(IAi ai, IOptions<DocumentsOptions> options) : ITransientDependency
{
    // Whether the model the alias leads to follows a schema, for a scope and class, as asked once per reading.
    private readonly Dictionary<(Guid?, string), bool> _schemas = [];

    internal const string Prompt = """
        This picture is a figure from a document. Describe it for someone who can't see it, so that a search finds it and
        an answer can rely on it. Answer with JSON only, with:
        - "kind": one of chart, table, diagram, photo, map, other;
        - "description": what it shows, in a few sentences: for a chart, what it measures, its axes and series, and the
          values and trends it shows; for a table, its columns and what its rows hold; for a diagram, its parts and how
          they connect; for a photo or a map, what and where. Write it in the language of the text in the figure or its
          caption, English when there is none. Say only what is in the picture;
        - "text": all the text inside it, exactly as written, in its own language and reading order (a table as rows with
          | between cells), or "" when there is none.
        """;

    /// <summary>The JSON the answer must be.</summary>
    internal static readonly JsonElement Schema = JsonSerializer.SerializeToElement(new
    {
        type = "object",
        properties = new
        {
            kind = new { type = "string", @enum = FigureKinds.All },
            description = new { type = "string" },
            text = new { type = "string" },
        },
        required = new[] { "kind", "description", "text" },
        additionalProperties = false,
    });

    public async Task<FigureDescription> DescribeAsync(Document document, byte[] image, string mediaType, string? caption, CancellationToken cancellationToken)
    {
        if (image.Length > ImageText.MaxImageBytes)
        {
            throw new DocumentUnreadableException($"Its image is {image.Length / 1_000_000.0:0.#} MB; a model reads images of at most 3.7 MB.");
        }

        string ask = caption is { Length: > 0 } ? $"{Prompt}\nThe document's caption for it: {caption}" : Prompt;
        JsonArray content =
        [
            new JsonObject
            {
                ["type"] = "image",
                ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = mediaType, ["data"] = Convert.ToBase64String(image) },
            },
            new JsonObject { ["type"] = "text", ["text"] = ask },
        ];
        JsonElement messages = JsonSerializer.SerializeToElement(new JsonArray { new JsonObject { ["role"] = "user", ["content"] = content } });
        if (!_schemas.TryGetValue((document.ScopeId, document.DataClass), out bool schema))
        {
            schema = (await ai.ResolveAsync(options.Value.DescribeAlias, document.ScopeId, document.DataClass, cancellationToken)).StructuredOutput;
            _schemas[(document.ScopeId, document.DataClass)] = schema;
        }

        AiReply reply = await ai.CompleteAsync(new AiRequest(options.Value.DescribeAlias, messages)
        {
            MaxTokens = 2048,
            OutputSchema = schema ? Schema : null,
            Purpose = DocumentsPurposes.Describe,
            ScopeId = document.ScopeId,
            AccountId = document.AddedBy,
            DataClass = document.DataClass,
            About = new AiSubject("document", document.Id.ToString()),
        }, cancellationToken);
        return Parse(reply.Text, reply.Model);
    }

    /// <summary>
    /// The answer as JSON when it is (alone, fenced, or the first object in its text); else its text is the description
    /// (a model that doesn't keep to the request).
    /// </summary>
    internal static FigureDescription Parse(string text, string model)
    {
        JsonElement? output = AiMessages.TryParseJson(text);
        if (output is null && text.IndexOf('{', StringComparison.Ordinal) is var open and >= 0 && text.LastIndexOf('}') is var close && close > open)
        {
            output = AiMessages.TryParseJson(text[open..(close + 1)]);
        }

        if (output is { ValueKind: JsonValueKind.Object } o)
        {
            string Field(string name) => o.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";
            return new FigureDescription(FigureKinds.Of(Field("kind")), Cap(Field("description")), Cap(Field("text")), model);
        }

        return new FigureDescription(FigureKinds.Other, Cap(text.Trim()), "", model);
    }

    private static string Cap(string s) => s.Length <= DocumentsLimits.DescriptionLength ? s : s[..DocumentsLimits.DescriptionLength];
}

/// <summary>
/// The demo model's answer to a figure's description (AbpAi's demo provider, in development and tests): JSON that says
/// it's a picture, with the caption it was given, since the demo model sees nothing.
/// </summary>
public sealed class DocumentsDemoResponder : IAiDemoResponder
{
    public Task<JsonElement?> RespondAsync(AiProviderCall call, CancellationToken cancellationToken)
    {
        if (call.Purpose != DocumentsPurposes.Describe)
        {
            return Task.FromResult<JsonElement?>(null);
        }

        string prompt = AiMessages.TextOf(call.Messages.EnumerateArray().Last());
        int at = prompt.IndexOf("The document's caption for it:", StringComparison.Ordinal);
        string? caption = at < 0 ? null : prompt[(at + "The document's caption for it:".Length)..].Trim();
        string description = caption is { Length: > 0 }
            ? $"A picture captioned \"{caption}\". (The demo model doesn't see pictures; a model that reads images says what it shows.)"
            : "A picture. (The demo model doesn't see pictures; a model that reads images says what it shows.)";
        string json = JsonSerializer.Serialize(new { kind = FigureKinds.Other, description, text = "" });
        return Task.FromResult<JsonElement?>(AiMessages.AssistantText(json));
    }
}
