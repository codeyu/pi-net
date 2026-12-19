using System.Text.Json;
using PiNet.Agent;

namespace PiNet.Agent.Tests;

public class RegistryTests
{
    // StubTool is a minimal IAgentTool for registry tests. An empty schema
    // string means "no schema" (default JsonElement).
    private sealed class StubTool(string name, string schema) : IAgentTool
    {
        public string Name => name;
        public string Description => "stub";
        public JsonElement Schema { get; } =
            schema.Length == 0 ? default : JsonSerializer.Deserialize<JsonElement>(schema);
        public ToolExecutionMode ExecutionMode => ToolExecutionMode.Parallel;

        public Task<AgentToolResult> ExecuteAsync(
            string id, JsonElement args, ToolUpdateCallback? onUpdate, CancellationToken cancellationToken) =>
            Task.FromResult(new AgentToolResult([new TextContent("ok")]));
    }

    private const string PersonSchema = """
        {
          "type": "object",
          "properties": {
            "name": {"type": "string"},
            "age":  {"type": "integer"}
          },
          "required": ["name"],
          "additionalProperties": false
        }
        """;

    private static JsonElement Args(string json) => JsonSerializer.Deserialize<JsonElement>(json);

    private static ToolRegistry NewTestRegistry()
    {
        var r = new ToolRegistry();
        r.Register(new StubTool("person", PersonSchema));
        return r;
    }

    [Fact]
    public void RegisterAndGet()
    {
        var r = NewTestRegistry();
        Assert.True(r.TryGet("person", out var tool));
        Assert.Equal("person", tool.Name);
        Assert.False(r.TryGet("missing", out _));

        var list = r.List();
        Assert.Single(list);
        Assert.Equal("person", list[0].Name);
    }

    [Fact]
    public void DuplicateRejected()
    {
        var r = NewTestRegistry();
        Assert.Throws<InvalidOperationException>(() => r.Register(new StubTool("person", PersonSchema)));
    }

    [Fact]
    public void ValidArgs()
    {
        var r = NewTestRegistry();
        Assert.Empty(r.Validate("person", Args("""{"name":"ada","age":36}""")));
    }

    [Fact]
    public void MissingRequiredField()
    {
        var r = NewTestRegistry();
        Assert.NotEmpty(r.Validate("person", Args("""{"age":36}""")));
    }

    [Fact]
    public void TypeError()
    {
        var r = NewTestRegistry();
        var errs = r.Validate("person", Args("""{"name":"ada","age":"old"}"""));
        Assert.NotEmpty(errs);
        // The offending field should be located at /age.
        Assert.Contains(errs, e => e.Field == "/age");
    }

    [Fact]
    public void UnknownTool()
    {
        var r = NewTestRegistry();
        var errs = r.Validate("nope", Args("{}"));
        var only = Assert.Single(errs);
        Assert.Equal("", only.Field);
    }

    [Fact]
    public void NoSchemaSkipsValidation()
    {
        var r = new ToolRegistry();
        r.Register(new StubTool("free", ""));
        Assert.Empty(r.Validate("free", Args("""{"anything":true}""")));
    }

    [Fact]
    public void ValidationErrorResultShape()
    {
        var r = NewTestRegistry();
        var errs = r.Validate("person", Args("""{"age":36}"""));
        var res = ToolRegistry.ValidationErrorResult("person", errs);

        Assert.NotEmpty(res.Content);
        Assert.IsAssignableFrom<IReadOnlyList<FieldError>>(res.Details);
        Assert.Null(res.Terminate); // a validation failure must not terminate the run
    }

    [Fact]
    public void BadSchemaRejectedAtRegister()
    {
        var r = new ToolRegistry();
        Assert.Throws<ArgumentException>(() => r.Register(new StubTool("bad", """{"type": 123}""")));
    }

    // SeparateRegistriesDoNotClash registers the same tool in two registries.
    // (Not in pigo: JsonSchema.Net's global SchemaRegistry refuses a second
    // schema under the same URI, so each tool must compile into its own.)
    [Fact]
    public void SeparateRegistriesDoNotClash()
    {
        NewTestRegistry();
        var second = NewTestRegistry();
        Assert.Empty(second.Validate("person", Args("""{"name":"ada"}""")));
    }
}
