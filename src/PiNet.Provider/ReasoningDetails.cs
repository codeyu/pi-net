// This file has no counterpart in pigo (pi-net 61.1).

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PiNet.Provider;

/// <summary>
/// ReasoningDetails puts OpenRouter's reasoning_details together. The blocks can be
/// signed or encrypted, and have to go back as they were, in the same order; but
/// they arrive in pieces, a few words each:
///
///   [{"type":"reasoning.text","index":0,"text":"The user"}]
///   [{"type":"reasoning.text","index":0,"text":" wants"}]
///   [{"type":"reasoning.text","index":0,"signature":"…"}]
/// </summary>
internal sealed class ReasoningDetails
{
    private readonly List<(JsonObject Block, StringBuilder Text)> _blocks = [];

    public bool IsEmpty => _blocks.Count == 0;

    public void Add(JsonElement pieces)
    {
        if (pieces.ValueKind != JsonValueKind.Array)
        {
            return;
        }
        foreach (var piece in pieces.EnumerateArray())
        {
            if (piece.ValueKind == JsonValueKind.Object)
            {
                Add(JsonObject.Create(piece)!);
            }
        }
    }

    private void Add(JsonObject piece)
    {
        if (_blocks.Count == 0 || !Continues(_blocks[^1].Block, piece))
        {
            _blocks.Add((piece, new StringBuilder(TextField(piece) is { } first ? Text(piece[first]) : null)));
            return;
        }
        var (block, text) = _blocks[^1];
        foreach (var (name, value) in piece)
        {
            if (name == TextField(piece))
            {
                text.Append(Text(value));
            }
            else if (value is not null) // a signature, or an id that came late
            {
                block[name] = value.DeepClone();
            }
        }
    }

    // A signature ends its block. Encrypted data always comes whole.
    private static bool Continues(JsonObject block, JsonObject piece) =>
        TextField(piece) is not null
        && Text(block["type"]) == Text(piece["type"])
        && string.IsNullOrEmpty(Text(block["signature"]))
        && Same(block["index"], piece["index"])
        && Same(block["id"], piece["id"]);

    private static bool Same(JsonNode? a, JsonNode? b) => a is null || b is null || JsonNode.DeepEquals(a, b);

    private static string? TextField(JsonObject block) => Text(block["type"]) switch
    {
        "reasoning.text" => "text",
        "reasoning.summary" => "summary",
        _ => null,
    };

    private static string? Text(JsonNode? node) =>
        node?.GetValueKind() == JsonValueKind.String ? node.GetValue<string>() : null;

    /// <summary>AnyoneCanRead says whether the blocks are plain words, for any model.</summary>
    public static bool AnyoneCanRead(JsonNode details) =>
        details.AsArray().All(b => b is JsonObject block && TextField(block) is not null && string.IsNullOrEmpty(Text(block["signature"])));

    /// <summary>The blocks as the JSON array that goes into the next request.</summary>
    public string ToJson()
    {
        foreach (var (block, text) in _blocks)
        {
            if (TextField(block) is { } field)
            {
                block[field] = text.ToString();
            }
        }
        return new JsonArray([.. _blocks.Select(b => b.Block.DeepClone())]).ToJsonString();
    }
}
