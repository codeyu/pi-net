// This file implements the tool registry (US-014): tools are registered by
// name, and their arguments are validated against a per-tool JSON Schema
// (JsonSchema.Net) before execution. Validation failures are turned into a
// field-level error tool result rather than an exception, so the model
// receives actionable feedback in the loop.

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Json.Schema;

namespace PiNet.AgentTool;

/// <summary>
/// ToolRegistry stores tools by name and validates call arguments against each
/// tool's declared JSON Schema. It is safe for concurrent use.
/// </summary>
public sealed class ToolRegistry
{
    // List output without applicator summaries ("some properties did not
    // match") leaves only the most specific failures, one per leaf, matching
    // pigo's walk over jsonschema ValidationError causes. The invariant culture
    // pins messages to English whatever the OS language (pigo: English printer).
    private static readonly EvaluationOptions ValidationOptions = new()
    {
        OutputFormat = OutputFormat.List,
        IncludeApplicatorErrors = false,
        Culture = CultureInfo.InvariantCulture,
    };

    // Empty arguments are validated as {} (see NonEmpty).
    private static readonly JsonElement EmptyObject = JsonDocument.Parse("{}").RootElement;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, IAgentTool> _tools = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonSchema> _compiled = new(StringComparer.Ordinal);

    /// <summary>
    /// Register adds a tool, compiling its JSON Schema up front so bad schemas fail
    /// at registration rather than on first call. A duplicate name is an error. A
    /// tool whose Schema is undefined or null is registered with no validation.
    /// </summary>
    /// <exception cref="ArgumentException">The name is empty or the schema is invalid.</exception>
    /// <exception cref="InvalidOperationException">A tool with this name is already registered.</exception>
    public void Register(IAgentTool tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        var name = tool.Name;
        if (string.IsNullOrEmpty(name))
        {
            throw new ArgumentException("registry: tool has empty name", nameof(tool));
        }

        lock (_gate)
        {
            if (_tools.ContainsKey(name))
            {
                throw new InvalidOperationException($"registry: tool \"{name}\" already registered");
            }
            if (tool.Schema.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            {
                try
                {
                    _compiled[name] = CompileSchema(name, tool.Schema);
                }
                catch (Exception e) when (e is JsonSchemaException or ArgumentException)
                {
                    throw new ArgumentException($"registry: tool \"{name}\" schema: {e.Message}", nameof(tool), e);
                }
            }
            _tools[name] = tool;
        }
    }

    /// <summary>TryGet returns the tool registered under name and whether it was found.</summary>
    public bool TryGet(string name, [NotNullWhen(true)] out IAgentTool? tool)
    {
        lock (_gate)
        {
            return _tools.TryGetValue(name, out tool);
        }
    }

    /// <summary>
    /// List returns all registered tools sorted by name (stable ordering for
    /// deterministic provider tool declarations).
    /// </summary>
    public IReadOnlyList<IAgentTool> List()
    {
        lock (_gate)
        {
            return _tools.Values.OrderBy(t => t.Name, StringComparer.Ordinal).ToList();
        }
    }

    /// <summary>
    /// Validate checks args against the tool's compiled schema. It returns an empty
    /// list when the tool has no schema or the arguments are valid; otherwise it
    /// returns the flattened field-level errors. An unknown tool name is reported
    /// as a single root-level error.
    /// </summary>
    public IReadOnlyList<FieldError> Validate(string name, JsonElement args)
    {
        bool known;
        JsonSchema? schema;
        lock (_gate)
        {
            known = _tools.ContainsKey(name);
            _compiled.TryGetValue(name, out schema);
        }

        if (!known)
        {
            return [new FieldError("", $"unknown tool \"{name}\"")];
        }
        if (schema is null)
        {
            return [];
        }

        var results = schema.Evaluate(NonEmpty(args), ValidationOptions);
        return results.IsValid ? [] : Flatten(results);
    }

    /// <summary>
    /// ValidationErrorResult builds an error AgentToolResult describing the given
    /// field errors, for the loop to hand back to the model (FR: field-level error
    /// tool result). Terminate is left null (a validation failure never ends the run).
    /// </summary>
    public static AgentToolResult ValidationErrorResult(string toolName, IReadOnlyList<FieldError> errors)
    {
        var b = new StringBuilder();
        b.Append($"Invalid arguments for tool \"{toolName}\":");
        foreach (var e in errors)
        {
            var field = e.Field.Length == 0 ? "(root)" : e.Field;
            b.Append($"\n  - {field}: {e.Message}");
        }
        return new AgentToolResult([new TextContent(b.ToString())]) { Details = errors };
    }

    // CompileSchema builds a schema document held in memory. Each tool gets its
    // own SchemaRegistry and a synthetic mem:// base URI: the global registry
    // refuses a second schema under the same URI, and $id/$ref of one tool must
    // never resolve against another's.
    private static JsonSchema CompileSchema(string name, JsonElement raw)
    {
        var options = new BuildOptions { SchemaRegistry = new SchemaRegistry() };
        return JsonSchema.Build(raw, options, new Uri($"mem:///{Uri.EscapeDataString(name)}.json"));
    }

    // Flatten returns one FieldError per failing leaf. InstanceLocation is a JSON
    // pointer ("" for the root), so it maps straight to FieldError.Field.
    private static List<FieldError> Flatten(EvaluationResults results)
    {
        var nodes = results.Details is { Count: > 0 } details ? details : [results];
        var output = new List<FieldError>();
        foreach (var node in nodes)
        {
            if (node.Errors is null)
            {
                continue;
            }
            foreach (var message in node.Errors.Values)
            {
                output.Add(new FieldError(node.InstanceLocation.ToString(), message));
            }
        }
        if (output.Count == 0)
        {
            output.Add(new FieldError(results.InstanceLocation.ToString(), "arguments do not match the schema"));
        }
        return output;
    }

    // NonEmpty treats missing arguments as an empty object so schemas with only
    // optional properties validate, and "required" violations are reported.
    private static JsonElement NonEmpty(JsonElement args) =>
        args.ValueKind == JsonValueKind.Undefined ? EmptyObject : args;
}

/// <summary>
/// FieldError is a single validation failure located at a JSON-pointer path
/// within the arguments.
/// </summary>
/// <param name="Field">JSON pointer, e.g. "/path", or "" for the root.</param>
/// <param name="Message">Human-readable reason.</param>
public sealed record FieldError(
    [property: JsonPropertyName("field")] string Field,
    [property: JsonPropertyName("message")] string Message);
