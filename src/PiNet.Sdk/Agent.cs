// The agent for other programs (Go: agent/agent.go): a thin front of the loop, the
// tools and the providers that pinet itself runs on.

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json;
using PiNet.AgentCore;
using PiNet.AgentTool;
using PiNet.Provider;
using PiNet.Runtime;

namespace PiNet;

/// <summary>
/// An agent and its conversation: each question knows the ones before it. It takes one question at a
/// time; for several at once, make several agents. It holds nothing that has to be closed.
/// </summary>
/// <example>
/// <code>
/// var agent = new Agent(new() { Model = "anthropic:claude-opus-5-6" });
/// Console.WriteLine(await agent.AskAsync("What does this project do?"));
/// </code>
/// </example>
public sealed class Agent
{
    private const string NotAllowed =
        "this call was not allowed, so it did not run. Do not try to get the same effect another way";

    private readonly AgentOptions _options;
    private readonly CredentialStore _credentials = new();
    private readonly ActiveModel _model;
    private readonly AgentContext _context;
    private readonly SemaphoreSlim _asking = new(1);
    private int _running;

    /// <summary>Makes an agent. No request is made yet.</summary>
    /// <exception cref="ArgumentException">An option is wrong.</exception>
    /// <exception cref="IOException">AGENTS.md cannot be read.</exception>
    public Agent(AgentOptions? options = null)
    {
        _options = options ??= new();
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxTurns, 1);
        var directory = Path.GetFullPath(options.WorkingDirectory ?? Environment.CurrentDirectory);
        if (!Directory.Exists(directory))
        {
            throw new ArgumentException($"there is no folder {directory}", nameof(options));
        }
        try
        {
            var choice = ModelChoice.For(
                Configuration.Resolve(Configuration.DefaultLayer(), new ConfigLayer { Model = options.Model }),
                options.BaseUrl?.TrimEnd('/') ?? "", options.Protocol is { } protocol ? Configuration.Protocol(nameof(options.Protocol), protocol) : null);
            _model = new ActiveModel(choice.Model, choice.Settings)
            {
                Directory = new ModelDirectory(_credentials, choice.Settings),
                Thinking = options.Thinking is { } effort ? Configuration.Thinking(nameof(options.Thinking), effort.ToString().ToLowerInvariant()) : null,
            };
        }
        catch (ConfigException e)
        {
            throw new ArgumentException(e.Message, nameof(options), e);
        }
        if (options.ApiKey is { } key)
        {
            // An empty one is mostly a variable that is not set, and must not become another key.
            ArgumentException.ThrowIfNullOrWhiteSpace(key, $"{nameof(options)}.{nameof(options.ApiKey)}");
            _credentials.UseKey(_model.ProviderName, key.Trim());
        }
        _context = new AgentContext
        {
            SystemPrompt = SystemPrompt.Build(new PromptConfig
            {
                BaseInstruction = options.Instructions ?? "",
                WorkingDir = directory,
                Root = directory,
                ReadFile = options.ReadAgentsFile ? null : path => throw new FileNotFoundException(null, path),
            }),
            Tools = [.. NewTools(options, directory)],
        };
    }

    /// <summary>The names of the tools and functions it has.</summary>
    public IReadOnlyList<string> ToolNames => [.. _context.Tools.Select(t => t.Name)];

    /// <summary>AskAsync asks a question, lets the agent work until it has an answer, and returns that.</summary>
    /// <exception cref="AgentException">It could not finish.</exception>
    /// <exception cref="InvalidOperationException">It is still working on another question.</exception>
    /// <exception cref="OperationCanceledException">It was cancelled.</exception>
    public async Task<AgentReply> AskAsync(string question, CancellationToken cancellationToken = default)
    {
        await foreach (var update in StreamAsync(question, cancellationToken))
        {
            if (update is AgentCompleted done)
            {
                return done.Reply;
            }
        }
        throw new AgentException("the agent ended without an answer");
    }

    /// <summary>
    /// StreamAsync is AskAsync with everything that happens in between. The agent waits while you handle an
    /// update. Leaving the loop early stops it.
    /// </summary>
    /// <exception cref="AgentException">It could not finish.</exception>
    /// <exception cref="InvalidOperationException">It is still working on another question.</exception>
    /// <exception cref="OperationCanceledException">It was cancelled.</exception>
    public IAsyncEnumerable<AgentUpdate> StreamAsync(string question, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(question); // here, and not when somebody begins to read
        return RunAsync(question, cancellationToken);
    }

    private async IAsyncEnumerable<AgentUpdate> RunAsync(string question, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Begin();
        try
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var updates = new Updates();
            var turns = 0;
            var tooMany = false;
            _context.Messages.Add(new UserMessage([new TextContent(question)]));
            var stream = AgentRunner.StartRun(_context, new RunConfig
            {
                Loop = _model.NewLoop(_credentials),
                Batch = RunParts.NewBatch(_context.Tools, _credentials, _options.Approve is null ? null : ApproveAsync),
                Reminders = _options.Tools.Contains(BuiltInTools.Todo, StringComparer.OrdinalIgnoreCase) ? [Reminders.Todo] : [],
                // Only when it would go on: an answer in the last turn is an answer.
                ShouldStopAfterTurn = (context, _) => ValueTask.FromResult(
                    tooMany = ++turns >= _options.MaxTurns && context.Messages is not [.., AssistantMessage]),
            }, stop.Token);
            try
            {
                await foreach (var happened in stream.Events(CancellationToken.None))
                {
                    foreach (var update in updates.From(happened))
                    {
                        yield return update;
                    }
                }
            }
            finally
            {
                // Whoever leaves early has stopped the agent when this returns: no tool
                // still runs, and the conversation does not change any more.
                stop.Cancel();
                await foreach (var _ in stream.Events(CancellationToken.None))
                {
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            await ThrowIfFailedAsync(stream, updates.Last);
            if (tooMany)
            {
                throw new AgentException($"no answer after {_options.MaxTurns} turns (MaxTurns); another question goes on from here");
            }
            yield return new AgentCompleted(new(updates.Last?.Content.ContentToText() ?? "", updates.InputTokens, updates.OutputTokens));
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }

    /// <summary>Clear forgets the conversation. The next question is the first one.</summary>
    /// <exception cref="InvalidOperationException">It is still working on a question.</exception>
    public void Clear()
    {
        Begin();
        _context.Messages.Clear();
        Volatile.Write(ref _running, 0);
    }

    private void Begin()
    {
        if (Interlocked.Exchange(ref _running, 1) == 1)
        {
            throw new InvalidOperationException("this agent is still working on a question; for several at once, make several agents");
        }
    }

    private static async Task ThrowIfFailedAsync(EventStream<AgentEvent, IReadOnlyList<Message>> stream, AssistantMessage? last)
    {
        try
        {
            await stream.ResultAsync(CancellationToken.None);
        }
        catch (Exception e)
        {
            throw new AgentException(e.Message, e);
        }
        if (last?.StopReason is StopReasons.Error or StopReasons.Aborted)
        {
            throw new AgentException(last.ErrorMessage is { Length: > 0 } reason ? reason : "the model did not finish its message");
        }
    }

    // Calls can start together, but a person answers one question at a time.
    private async ValueTask<BeforeToolCallDecision?> ApproveAsync(AgentToolCall call, CancellationToken cancellationToken)
    {
        await _asking.WaitAsync(cancellationToken);
        try
        {
            return await _options.Approve!(new(call.Name, call.Arguments), cancellationToken) ? null
                : new BeforeToolCallDecision { Block = true, Content = [new TextContent(NotAllowed)] };
        }
        finally
        {
            _asking.Release();
        }
    }

    private IEnumerable<IAgentTool> NewTools(AgentOptions options, string directory)
    {
        var tools = new Dictionary<string, IAgentTool>(StringComparer.OrdinalIgnoreCase);
        if (options.Tools.Contains(BuiltInTools.WebSearch, StringComparer.OrdinalIgnoreCase))
        {
            // Commands do not see its keys either. (That of the model is out of sight once it is read.)
            _credentials.Use("tavily");
            _credentials.Use("brave");
        }
        foreach (var name in options.Tools)
        {
            tools[name] = name.ToLowerInvariant() switch
            {
                BuiltInTools.Read => new ReadTool { Root = directory },
                BuiltInTools.Grep => new GrepTool { Root = directory },
                BuiltInTools.Find => new FindTool { Root = directory },
                BuiltInTools.Write => new WriteTool { Root = directory },
                BuiltInTools.Edit => new EditTool { Root = directory },
                BuiltInTools.Bash => new BashTool { Dir = directory, HiddenEnvironment = _credentials.VariablesInUse },
                BuiltInTools.WebFetch => new WebFetchTool(),
                BuiltInTools.WebSearch => new WebSearchTool(_credentials.GetApiKeyAsync),
                BuiltInTools.Todo => new TodoTool(),
                _ => throw new ArgumentException($"there is no built-in tool \"{name}\", only {string.Join(", ", BuiltInTools.All)}", nameof(options)),
            };
        }
        foreach (var function in options.Functions)
        {
            if (!tools.TryAdd(function.Name, new FunctionTool(function)))
            {
                throw new ArgumentException($"there are two tools with the name \"{function.Name}\"", nameof(options));
            }
        }
        return tools.Values;
    }

    private sealed class FunctionTool(AgentFunction function) : IAgentTool
    {
        public string Name => function.Name;

        public string Description => function.Description;

        public JsonElement Schema => function.Schema;

        public ToolExecutionMode ExecutionMode => function.IsParallel ? ToolExecutionMode.Parallel : ToolExecutionMode.Sequential;

        public async Task<AgentToolResult> ExecuteAsync(string id, JsonElement args, ToolUpdateCallback? onUpdate, CancellationToken cancellationToken) =>
            new([new TextContent(await function.InvokeAsync(args, cancellationToken))]);
    }

    // Updates turns the events of the loop, which have the whole message so far, into what is new.
    private sealed class Updates
    {
        private string _text = "", _thinking = "";

        public AssistantMessage? Last { get; private set; }

        public long InputTokens { get; private set; }

        public long OutputTokens { get; private set; }

        public IEnumerable<AgentUpdate> From(AgentEvent happened)
        {
            switch (happened)
            {
                case MessageUpdateEvent { Message: AssistantMessage message }:
                    if (New(ref _thinking, string.Concat(message.Content.OfType<ThinkingContent>().Select(t => t.Thinking)), out var thought))
                    {
                        yield return new ThinkingUpdate(thought);
                    }
                    if (New(ref _text, message.Content.ContentToText(), out var text))
                    {
                        yield return new TextUpdate(text);
                    }
                    break;
                case TurnEndEvent { Message: var message }:
                    Last = message;
                    InputTokens += message.Usage?.InputTokens ?? 0;
                    OutputTokens += message.Usage?.OutputTokens ?? 0;
                    break;
                case MessageEndEvent { Message: AssistantMessage message }:
                    (_text, _thinking) = ("", "");
                    if (message.StopReason is not (StopReasons.Error or StopReasons.Aborted))
                    {
                        yield return new MessageCompleted(message.Content.ContentToText());
                    }
                    break;
                case ToolExecutionStartEvent started:
                    yield return new ToolStarted(started.ToolCallId, started.ToolName,
                        started.Args is JsonElement { ValueKind: not JsonValueKind.Undefined } args ? args : JsonElement.Parse("{}"));
                    break;
                case ToolExecutionEndEvent ended:
                    yield return new ToolCompleted(ended.ToolCallId, ended.ToolName, ended.Result.Content.ContentToText(), ended.IsError);
                    break;
                case WaitEvent wait:
                    yield return new WaitingUpdate(wait.Wait, wait.Reason);
                    break;
            }
        }

        private static bool New(ref string before, string now, out string added)
        {
            added = now.StartsWith(before, StringComparison.Ordinal) ? now[before.Length..] : now;
            before = now;
            return added.Length > 0;
        }
    }
}
