// /history: the earlier conversations about this project, and what was said in them.

using System.Globalization;
using PiNet.Runtime;

namespace PiNet.Cli;

internal static class HistoryCommand
{
    private const int Most = 20;

    internal static void Add(SlashRegistry registry, SessionHistory history, ActiveModel active) => registry.AddBuiltin(new SlashCommand(
        "history", "list the earlier conversations about this project, or search them: /history [words]", SlashCommandSource.Builtin,
        args =>
        {
            // Many long conversations take a moment; the full screen must not stand still.
            var work = Task.Run(() => Approvals.Visible(args.Length == 0 ? List(history) : Search(history, args)));
            if (active.Later is not { } later || work.Wait(TimeSpan.FromMilliseconds(100)))
            {
                return work.GetAwaiter().GetResult();
            }
            work.ContinueWith(done => later(done.IsFaulted ? "error: " + done.Exception!.InnerException!.Message : done.Result), TaskScheduler.Default);
            return "searching …";
        }, IsAction: true));

    private static string List(SessionHistory history)
    {
        var sessions = history.Sessions();
        return sessions.Count == 0 ? "no earlier conversations about this project"
            : string.Join('\n', sessions.Take(Most).Select(s => $"{When(s.UpdatedAt)}  {s.Id}  {s.Title}"))
            + (sessions.Count > Most ? $"\n… and {sessions.Count - Most} older ones" : "") + Hint;
    }

    private static string Search(SessionHistory history, string words)
    {
        var found = history.Search(words, Most / 2);
        return found.Count == 0 ? $"nothing found for: {words}"
            : string.Join('\n', found.Select(t => $"{When(t.At)}  {t.Session.Id}\n  you asked: {RunReader.OneLine(t.Question)}\n  answer: {RunReader.OneLine(SessionSearchTool.Around(t.Answer.ReplaceLineEndings(" "), words, 100))}")) + Hint;
    }

    private const string Hint = "\nto go on with one: pinet --resume <id>";

    private static string When(DateTime time) => time.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
}
