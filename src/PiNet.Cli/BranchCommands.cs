// The commands that move about in a session and start others from it (US-006, US-007,
// US-009; Go: runForkClone, runTree, runCopy and runSession in
// internal/cli/repl/repl.go, and rewind.go). pigo has them in its REPL only; its TUI has just
// /session.

using System.Globalization;
using PiNet.AgentCore;
using PiNet.Runtime;

namespace PiNet.Cli;

internal static class BranchCommands
{
    /// <summary>Add adds /tree, /rewind, /fork, /clone, /session and /copy.</summary>
    internal static void Add(SlashRegistry registry, ActiveModel active, InteractiveSession session)
    {
        void Command(string name, string description, Func<string, string> run) =>
            registry.AddBuiltin(new SlashCommand(name, description, SlashCommandSource.Builtin, run, IsAction: true, NeedsIdle: true));

        Command("tree", "go back to an earlier place in this conversation, or to another branch: /tree [n]", args =>
            args.Length > 0 ? GoTo(session, args)
            : session.Tree.Entries.Count == 0 ? "nothing here yet"
            : List("this session (/tree <n> goes to the end of n; what you ask next starts a branch there):", Places(session)));
        Command("rewind", "undo what write and edit did since one of your messages, and go back to before it: /rewind [n]", args =>
            args.Length > 0 ? Rewind(session, args)
            : Rewinds(session) is { Count: > 0 } turns ? List("undo to before which message? /rewind <n>, 1 is the last one:", turns)
            : NothingToRewind);
        Command("fork", "start a new session from before one of your messages: /fork [n]", args =>
            args.Length > 0 ? Fork(session, args)
            : Questions(session) is { Count: > 0 } questions ? List("a new session from before which message? /fork <n>", questions)
            : "nothing to fork yet");
        Command("clone", "start a new session with all of this conversation", args =>
            args.Length > 0 ? "usage: /clone"
            : session.Context.Messages.Count == 0 ? "nothing to clone yet"
            : session.Fork(session.Tree.Leaf));
        Command("session", "show this session's id, file, size and model", _ => Describe(session, active));
        Command("copy", "copy the last reply to the clipboard", _ => Copy(session));
    }

    /// <summary>A place to choose: Number is what the user types.</summary>
    internal sealed record Place(string Number, string Label, bool Current);

    /// <summary>Places are the turns of the whole tree, and 0 for the very beginning.</summary>
    internal static IReadOnlyList<Place> Places(InteractiveSession session) =>
    [
        new("0", "(the beginning)", session.Tree.Leaf.Length == 0),
        .. session.Tree.Turns().Select((turn, i) =>
            new Place(Text(i + 1), turn.Prefix + Label(turn), turn.Entries.Any(e => e.Id == session.Tree.Leaf))),
    ];

    /// <summary>Questions are the user's messages in this conversation.</summary>
    internal static IReadOnlyList<Place> Questions(InteractiveSession session) =>
        [.. Asked(session).Select((entry, i) => new Place(Text(i + 1), Label(entry.Message), false))];

    internal static string GoTo(InteractiveSession session, string number)
    {
        var turns = session.Tree.Turns();
        return Pick(number, 0, turns.Count) is not { } n ? $"no \"{number}\": /tree lists 0 to {turns.Count}"
            : n == 0 ? session.GoTo("") ?? "at the beginning"
            : session.GoTo(turns[n - 1].Last.Id) ?? $"at the end of {n}: {Label(turns[n - 1])}";
    }

    private const string NothingToRewind = "nothing to undo: write and edit have changed no files since pinet started";

    /// <summary>Rewinds are the messages after which files were changed, the last one first.</summary>
    internal static IReadOnlyList<Place> Rewinds(InteractiveSession session) =>
        [.. session.Files.Turns.Reverse().Select((turn, i) => new Place(Text(i + 1),
            $"{Label(turn.Question)}  ({string.Join(", ", turn.Files.Take(3).Select(Path.GetFileName))}{(turn.Files.Count > 3 ? $" and {turn.Files.Count - 3} more" : "")})", false))];

    internal static string Rewind(InteractiveSession session, string number)
    {
        var count = session.Files.Turns.Count;
        if (count == 0)
        {
            return NothingToRewind;
        }
        if (Pick(number, 1, count) is not { } n)
        {
            return $"no \"{number}\": /rewind lists 1 to {count}";
        }
        var done = session.Files.Rewind(count - n);
        // By the message itself: after /fork or /import, the same id can be another one.
        var asked = session.Tree.Entries.FirstOrDefault(e => ReferenceEquals(e.Message, done.Question));
        var problem = asked is null ? null : session.GoTo(asked.ParentId ?? "");
        return (asked is null ? "that message is not in this session, so the conversation stays as it is" : $"back to before: {Label(done.Question)}")
            + (problem is null ? "" : $"\n{problem}")
            + string.Concat(done.Restored.Select(f => $"\n{(File.Exists(f) ? "restored" : "removed")}: {f}"))
            + string.Concat(done.Skipped.Select(f => $"\nNOT restored: {f.File}: {f.Why}"))
            + "\nwhat commands did is not undone";
    }

    internal static string Fork(InteractiveSession session, string number)
    {
        var asked = Asked(session);
        return asked.Count == 0 ? "nothing to fork yet"
            : Pick(number, 1, asked.Count) is not { } n ? $"no \"{number}\": /fork lists 1 to {asked.Count}"
            : session.Fork(asked[n - 1].ParentId ?? "") + $"\nbefore: {Label(asked[n - 1].Message)}";
    }

    private static List<SessionEntry> Asked(InteractiveSession session) => [.. session.Tree.Path.Where(e => e.Message is UserMessage)];

    private static string Text(int number) => number.ToString(CultureInfo.InvariantCulture);

    private static int? Pick(string number, int first, int last) =>
        int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= first && n <= last ? n : null;

    private static string List(string title, IReadOnlyList<Place> places) =>
        title + string.Concat(places.Select(p => $"\n{p.Number.PadLeft(places[^1].Number.Length)}. {p.Label}{(p.Current ? "  ← here" : "")}"));

    // A part that does not begin with a question is what followed a branch inside a
    // turn; its first words say most.
    private static string Label(SessionTurn turn) =>
        turn.Entries.Select(e => Label(e.Message)).FirstOrDefault(l => l.Length > 0) ?? "(no text)";

    private static string Label(Message message) => RunReader.OneLine(message switch
    {
        UserMessage user => RunReader.ContentText(user.Content),
        AssistantMessage reply => RunReader.ContentText(reply.Content),
        ReminderMessage { About: Reminders.Scheduled } reminder => "due: " + Approvals.Visible(reminder.Text),
        _ => "",
    });

    private static string Describe(InteractiveSession session, ActiveModel active)
    {
        var messages = session.Context.Messages;
        var others = session.Tree.Entries.Count - messages.Count;
        var summaries = messages.Count(m => m is CompactionMessage);
        return $"session: {session.Header.Id}"
            + (session.Header.ParentSession is { } parent ? $"\nstarted from: {parent}" : "")
            + $"\nfile: {session.File}{(System.IO.File.Exists(session.File) ? "" : " (not written yet)")}"
            + $"\nmessages: {messages.Count}{(others > 0 ? $", and {others} on other branches" : "")}"
            + (summaries > 0 ? $"\nsummaries: {summaries}" : "")
            + $"\ncontext: about {new ContextMeter(session.Context).Tokens} of {active.ContextWindow} tokens"
            + $"\nmodel: {active.Model} (provider: {active.ProviderName})"
            + $"\nstarted: {session.Header.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}";
    }

    private static string Copy(InteractiveSession session)
    {
        var text = session.Context.Messages.OfType<AssistantMessage>().Reverse()
            .Select(m => RunReader.ContentText(m.Content).Trim()).FirstOrDefault(t => t.Length > 0);
        return text is null ? "nothing to copy yet"
            : session.Clipboard?.Invoke(text) == true ? $"copied the last reply, {new StringInfo(text).LengthInTextElements} characters"
            : "the clipboard is not available; the last reply is:\n" + text;
    }
}
