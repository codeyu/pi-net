// /btw: a question on the side (US-001 to US-005, #279 to #282; Go: internal/cli/btw). The
// model knows the conversation when it answers, but question and answer do not become part
// of it and are not saved.
//
// In pigo only the REPL has it, between two runs. Here it also works during a run, which is
// when there is something to ask: the run goes on meanwhile and does not notice. So the
// answer may look things up but not change anything, and never asks the user.

using PiNet.AgentCore;
using PiNet.AgentTool;
using PiNet.Runtime;

namespace PiNet.Cli;

/// <summary>Asides has the side questions of this pinet and what they can know of the run in flight.</summary>
internal sealed class Asides
{
    internal const string Usage = "usage: /btw <question>. The answer does not become part of the conversation; it knows the conversation and your earlier side questions";

    /// <summary>What a side question may use: tools that change nothing, take nothing from the run and need no permission.</summary>
    internal static readonly string[] Tools = ["read", "grep", "find", "websearch", "memory_search", "session_search"];

    internal const int MostRequests = 10;

    // Earlier questions that go along, so that one can follow on another.
    internal const int MostEarlier = 10;

    private const string How =
        "This is a question on the side. Answer it now, briefly, and only it. Do not go on with the work of the conversation above: " +
        "that is done elsewhere, and what you write here does not become part of it. " +
        "You can look things up with read, grep, find, websearch, memory_search and session_search; other tools do not work here.\n\nThe question: ";

    internal const string Refused = "this tool does not work in a question on the side. Answer with what you know, or say what would have to be done";

    private readonly Lock _lock = new();
    private readonly List<(string Session, string Question, string Answer)> _earlier = [];

    // The conversation as the run in flight last sent it; null while there is none. The
    // run changes its own list at any moment, and in the middle of a step that has calls
    // without results, which no provider accepts.
    private volatile IReadOnlyList<Message>? _seen;

    /// <summary>RunBegins is called before a run starts, and RunEnds when it no longer uses the conversation.</summary>
    public void RunBegins(AgentContext context) => _seen = [.. context.Messages];

    public void RunEnds() => _seen = null;

    /// <summary>Watch sees the conversation before each request. It must be the last source: the others can add to it.</summary>
    public ReminderMessage? Watch(AgentContext context)
    {
        _seen = [.. context.Messages];
        return null;
    }

    /// <summary>Start asks the model a question on the side. Call it on the front end's thread.</summary>
    public StartedRun Start(InteractiveSetup setup, Prompt prompt)
    {
        var session = setup.Session.Header.Id;
        var context = new AgentContext
        {
            SystemPrompt = setup.Session.Context.SystemPrompt,
            Messages = [.. _seen ?? setup.Session.Context.Messages],
            // All of them, also those that do not work: with another list the provider
            // would read the whole conversation anew, at the full price.
            Tools = [.. setup.Goals.ToolsWith(setup.Tools)],
        };
        lock (_lock)
        {
            foreach (var (_, question, answer) in _earlier.Where(e => e.Session == session).TakeLast(MostEarlier))
            {
                context.Messages.Add(new UserMessage([new TextContent("(on the side) " + question)]));
                context.Messages.Add(new AssistantMessage([new TextContent(answer)]) { StopReason = StopReasons.EndTurn });
            }
        }
        var before = context.Messages.Count;
        var secrets = RunParts.SecretsOf(setup.Credentials);
        var asked = prompt.ToMessage() with { Content = [new TextContent(How + prompt.Text), .. prompt.Content.Where(c => c is not TextContent)] };
        var requests = 0;
        var cancel = new CancellationTokenSource();
        var stream = AgentRunner.StartRun(context, new RunConfig
        {
            Loop = setup.Active.NewLoop(setup.Credentials),
            Batch = CliApp.NewBatch(context.Tools, setup.Credentials, (call, _) => ValueTask.FromResult(Tools.Contains(call.Name) ? null
                : new BeforeToolCallDecision { Block = true, Content = [new TextContent(Refused)] }), setup.Hooks),
            BeforeFirstRequest = async (_, emit, ct) =>
            {
                // A hook that checks what goes out checks this too.
                IReadOnlyList<Message> passed = setup.Hooks is null ? [asked] : await setup.Hooks.SteeringAsync(secrets, [asked], emit, ct);
                return passed.Count > 0 ? passed : throw new InvalidOperationException("your question was not sent");
            },
            ShouldStopAfterTurn = (_, _) => ++requests < MostRequests || context.Messages[^1] is AssistantMessage ? ValueTask.FromResult(false)
                : throw new InvalidOperationException($"no answer after {MostRequests} requests"),
        }, cancel.Token);
        return new StartedRun(stream, cancel, () =>
        {
            if (context.Messages.Skip(before).LastOrDefault() is AssistantMessage { StopReason: not (StopReasons.Error or StopReasons.Aborted) } reply
                && RunReader.ContentText(reply.Content) is { Length: > 0 } answer)
            {
                lock (_lock)
                {
                    _earlier.Add((session, prompt.Text, answer));
                }
            }
        })
        { Observe = setup.Counts.ApplyAside };
    }

    /// <summary>Add adds /btw. UserLine.Read acts on one with a question.</summary>
    public void Add(SlashRegistry registry, Func<string> session) => registry.AddBuiltin(new SlashCommand(
        "btw", "ask something on the side, also while the agent works: /btw <question>", SlashCommandSource.Builtin, _ =>
        {
            lock (_lock)
            {
                var earlier = _earlier.Where(e => e.Session == session()).ToList();
                return earlier.Count == 0 ? Usage : string.Join("\n\n", earlier.Select(e => $"you asked: {Approvals.Visible(e.Question)}\n{Approvals.Visible(e.Answer)}"));
            }
        }, IsAction: true)
    { ArgumentHint = "<question>" });
}
