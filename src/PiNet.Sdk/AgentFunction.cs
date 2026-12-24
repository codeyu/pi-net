// A C# function as a tool of the agent. In pigo the caller writes the JSON Schema and
// reads the JSON by hand; here both come from the function itself.

using System.ComponentModel;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;

namespace PiNet;

/// <summary>A function of your program that the model can call.</summary>
public sealed partial class AgentFunction
{
    private static readonly JsonSerializerOptions Json = NewOptions();

    private readonly Delegate _function;
    private readonly ParameterInfo[] _parameters;

    private AgentFunction(string name, string description, Delegate function, bool parallel)
    {
        (Name, Description, _function, IsParallel) = (name, description, function, parallel);
        _parameters = function.Method.GetParameters();
        Schema = SchemaOf(name, _parameters);
    }

    /// <summary>Its name for the model.</summary>
    public string Name { get; }

    /// <summary>What it does, for the model.</summary>
    public string Description { get; }

    /// <summary>The JSON Schema of its arguments, made from its parameters.</summary>
    public JsonElement Schema { get; }

    /// <summary>Whether several calls may run at the same time.</summary>
    public bool IsParallel { get; }

    /// <summary>
    /// Create makes a function available, as in
    /// <c>AgentFunction.Create("get_weather", "The weather of a city", (string city, int days = 1) => …)</c>.
    /// </summary>
    /// <param name="name">Its name for the model: letters, digits, - and _.</param>
    /// <param name="description">What it does and when to use it. The model has nothing else to go by.</param>
    /// <param name="function">
    /// Any function, also an async one. A <see cref="DescriptionAttribute"/> on a parameter tells the model about it, one
    /// with a default value can be left out, and a <see cref="CancellationToken"/> is passed on. What it returns goes to the
    /// model, as text or else as JSON; when it throws, the model is told the message.
    /// </param>
    /// <param name="parallel">Whether several calls may run at the same time.</param>
    /// <exception cref="ArgumentException">The name or a parameter cannot be used.</exception>
    public static AgentFunction Create(string name, string description, Delegate function, bool parallel = false)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(description);
        ArgumentNullException.ThrowIfNull(function);
        return ValidName().IsMatch(name) ? new(name, description, function, parallel)
            : throw new ArgumentException($"\"{name}\" cannot be the name of a function: it may have 1 to 64 letters, digits, - and _", nameof(name));
    }

    private static JsonElement SchemaOf(string function, ParameterInfo[] parameters)
    {
        var properties = new JsonObject();
        var required = new JsonArray();
        foreach (var parameter in parameters.Where(p => p.ParameterType != typeof(CancellationToken)))
        {
            JsonNode schema;
            try
            {
                schema = Json.GetJsonSchemaAsNode(parameter.ParameterType, new()
                {
                    TreatNullObliviousAsNonNullable = true,
                    // The descriptions of the properties of a class.
                    TransformSchemaNode = (at, node) => Described(node, at.PropertyInfo?.AttributeProvider),
                });
            }
            catch (Exception e) when (e is NotSupportedException or ArgumentException or InvalidOperationException)
            {
                throw new ArgumentException($"the parameter {parameter.Name} of {function} cannot be written as JSON: {e.Message}", nameof(parameters), e);
            }
            if (schema.ToJsonString().Contains("\"$ref\"", StringComparison.Ordinal))
            {
                throw new ArgumentException($"the parameter {parameter.Name} of {function} contains itself, which a model cannot be told", nameof(parameters));
            }
            properties[parameter.Name!] = Described(schema, parameter);
            if (!parameter.HasDefaultValue)
            {
                required.Add(parameter.Name);
            }
        }
        return JsonSerializer.SerializeToElement(new JsonObject
        {
            ["type"] = "object", ["properties"] = properties, ["required"] = required, ["additionalProperties"] = false,
        });
    }

    private static JsonNode Described(JsonNode schema, ICustomAttributeProvider? about)
    {
        if (about?.GetCustomAttributes(typeof(DescriptionAttribute), inherit: false) is not [DescriptionAttribute { Description: var text }, ..])
        {
            return schema;
        }
        // "true" stands for "anything", as for a parameter of the type object.
        var described = schema as JsonObject ?? [];
        described["description"] = text;
        return described;
    }

    /// <summary>InvokeAsync calls the function with the arguments of the model, and returns what the model is told.</summary>
    internal async Task<string> InvokeAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        var values = _parameters.Select(p =>
            p.ParameterType == typeof(CancellationToken) ? cancellationToken
            : arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty(p.Name!, out var value) ? value.Deserialize(p.ParameterType, Json)
            : p.HasDefaultValue ? DefaultOf(p) : throw new ArgumentException($"{p.Name} is missing")).ToArray();
        object? result;
        try
        {
            result = _function.DynamicInvoke(values);
        }
        catch (TargetInvocationException e) when (e.InnerException is { } inner)
        {
            ExceptionDispatchInfo.Throw(inner); // the function's own error, not that of the call
            throw;
        }
        var type = _function.Method.ReturnType;
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ValueTask<>))
        {
            result = type.GetMethod("AsTask")!.Invoke(result, null);
        }
        else if (result is ValueTask plain)
        {
            result = plain.AsTask();
        }
        if (result is Task task)
        {
            await task;
            // A Task without a result has a hidden one.
            result = type.IsGenericType ? task.GetType().GetProperty("Result")!.GetValue(task) : null;
        }
        return result switch
        {
            null => type == typeof(void) || type == typeof(Task) || type == typeof(ValueTask) ? "done" : "null",
            string text => text,
            _ => JsonSerializer.Serialize(result, Json),
        };
    }

    // For "default" of a struct, reflection says null.
    private static object? DefaultOf(ParameterInfo parameter) => parameter.DefaultValue
        ?? (parameter.ParameterType.IsValueType ? Activator.CreateInstance(parameter.ParameterType) : null);

    private static JsonSerializerOptions NewOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // the model reads it, no browser
            Converters = { new JsonStringEnumConverter() },
            TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        };
        options.MakeReadOnly();
        return options;
    }

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{1,64}\z")]
    private static partial Regex ValidName();
}
