// The line-based REPL (#106; Go: internal/cli/repl): read a line, run it, print
// the reply as it streams. It is for terminals without a full-screen mode and for
// screen readers, and its output can be scrolled, selected and piped as text.
//
// The console itself edits the line; pigo has a line editor of its own. Replies
// are printed as they arrive, so they stay Markdown source; pigo holds a reply
// back until it is complete and then prints it rendered. The TUI has both.

using System.Text;
using PiNet.AgentCore;
using PiNet.Runtime;

namespace PiNet.Cli;

/// <summary>Repl is the REPL on a reader and a writer. color is null without colors; it gets null to reset.</summary>
internal sealed class Repl(
    InteractiveSetup setup, RunFn run, TextReader input, TextWriter output, Action<ConsoleColor?>? color = null) : IRunView
{
    // Lines shown of a diff. Nothing can be unfolded here, so more than in the TUI.
    private const int MaxDiffLines = 50;

    // The run in flight. Interrupt reads it from the thread of the signal.
    private volatile CancellationTokenSource? _cancel;

    // A line being read. A read of the console cannot be called off, so when the
    // user interrupts a question, the next prompt takes over the same read.
    private Task<string?>? _reading;

    // How much of the current reply is on screen.
    private string _printed = "";

    // Whether the last line on screen is unfinished.
    private bool _midLine;

    /// <summary>RunAsync reads and runs until /exit or the end of the input.</summary>
    public async Task<int> RunAsync()
    {
        try
        {
            return await LoopAsync();
        }
        catch (IOException)
        {
            return CliApp.ExitFailure; // the output is closed: nobody to tell
        }
    }

    // How often the prompt looks whether a reminder of the agent is due.
    private static readonly TimeSpan Look = TimeSpan.FromMilliseconds(500);

    // PromptAsync shows the prompt and reads a line. While the user writes nothing, it runs
    // what the agent has set itself. What is half typed stays in the console's own line,
    // and the read goes on.
    private async Task<string?> PromptAsync()
    {
        while (true)
        {
            output.Write($"\npinet({setup.Active.Model})> ");
            output.Flush();
            ReminderMessage? due = null;
            while (!(_reading ??= Task.Run(input.ReadLine)).Wait(Look) && (due = Reminders.Due(setup.Schedule)) is null)
            {
            }
            if (due is null)
            {
                return ReadLine(CancellationToken.None);
            }
            output.WriteLine();
            await RunPromptAsync(run(Prompt.For(due), () => []));
        }
    }

    private async Task<int> LoopAsync()
    {
        Line(setup.Welcome);
        foreach (var notice in setup.Notices)
        {
            Line(notice);
        }
        while (true)
        {
            if (await PromptAsync() is not { } typed)
            {
                output.WriteLine();
                return CliApp.ExitOk;
            }
            var line = UserLine.Read(typed, setup.Slash, setup.Images);
            switch (line.Kind)
            {
                case UserLineKind.Exit:
                    return CliApp.ExitOk;
                case UserLineKind.Notice:
                    Line(line.Text);
                    break;
                case UserLineKind.Compact:
                    await RunPromptAsync(run(null, () => []));
                    break;
                case UserLineKind.Prompt:
                    await RunPromptAsync(run(line.Prompt, () => []));
                    break;
                case UserLineKind.Aside:
                    await RunPromptAsync(setup.Asides.Start(setup, line.Prompt!));
                    break;
            }
        }
    }

    private string? ReadLine(CancellationToken cancellationToken)
    {
        var reading = _reading ??= Task.Run(input.ReadLine);
        Task.WaitAny([reading], cancellationToken);
        // A line that came together with Ctrl+C is kept for the prompt, not lost with
        // the question.
        cancellationToken.ThrowIfCancellationRequested();
        _reading = null;
        return reading.GetAwaiter().GetResult();
    }

    /// <summary>Interrupt stops the run in flight; false when there is none.</summary>
    public bool Interrupt()
    {
        if (_cancel is not { } cancel)
        {
            return false;
        }
        cancel.Cancel();
        return true;
    }

    // There is no steering here: what is typed during a run stays in the console and is
    // the next prompt.
    private async Task RunPromptAsync(StartedRun started)
    {
        var reader = new RunReader(this);
        _printed = "";
        _cancel = started.Cancel;
        // Until this returns the session is not saved, and Ctrl+C must not end pinet.
        var error = await started.DrainAsync(reader.Apply);
        _cancel = null;
        if (started.Cancel.IsCancellationRequested)
        {
            Line("^C interrupted", ConsoleColor.Red);
        }
        if (error is not null)
        {
            Line("error: " + error.Message, ConsoleColor.Red);
        }
        EndLine();
    }

    void IRunView.Reply(string text)
    {
        // Text only grows, so what is new is the rest.
        var rest = text.StartsWith(_printed, StringComparison.Ordinal) ? text[_printed.Length..] : "\n" + text;
        _printed = text;
        Write(rest);
        output.Flush();
    }

    void IRunView.ReplyDone()
    {
        EndLine();
        _printed = "";
    }

    void IRunView.ToolStarted(string id, string label, string detail) => Line("→ " + label, ConsoleColor.Green);

    // Sub-agents work side by side, so every line says whose call it is.
    void IRunView.SubAgentCall(string id, string task, int calls, string label) => Line($"  [{task}] {label}", ConsoleColor.Green);

    // Tools can finish in another order than they started, so the line has the name.
    void IRunView.ToolEnded(string id, string name, string text, bool isError, bool isDiff)
    {
        if (name == "todo" && !isError)
        {
            Line("← todo:\n  " + text.Replace("\n", "\n  "), ConsoleColor.Green);
            return;
        }
        var (says, diff) = DiffText.Split(text, isDiff);
        Line($"← {name}{(isError ? " failed" : "")}: {RunReader.OneLine(says)}", isError ? ConsoleColor.Red : ConsoleColor.Green);
        foreach (var line in diff.Take(MaxDiffLines))
        {
            Line("  " + line, DiffText.KindOf(line) switch
            {
                DiffLineKind.Added => ConsoleColor.Green,
                DiffLineKind.Removed => ConsoleColor.Red,
                DiffLineKind.Place => ConsoleColor.Cyan,
                _ => null,
            });
        }
        if (diff.Count > MaxDiffLines)
        {
            Line($"  … {diff.Count - MaxDiffLines} more lines", ConsoleColor.Cyan);
        }
    }

    void IRunView.Ask(string tool, string what, TaskCompletionSource<ToolApproval> answer)
    {
        Line($"allow {tool}?", ConsoleColor.Yellow);
        Line(what);
        while (true)
        {
            output.Write("[y]es, this once / [a]ll of this session / [N]o: ");
            output.Flush();
            string? typed;
            try
            {
                typed = ReadLine(_cancel?.Token ?? CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                typed = null;
            }
            ToolApproval? choice = typed?.Trim().ToLowerInvariant() switch
            {
                "y" or "yes" => ToolApproval.Once,
                "a" or "all" => ToolApproval.Session,
                null or "" or "n" or "no" => ToolApproval.No,
                _ => null, // typed ahead, perhaps: neither a yes nor a no
            };
            if (typed is null)
            {
                output.WriteLine();
            }
            if (choice is { } made)
            {
                answer.TrySetResult(made);
                return;
            }
        }
    }

    void IRunView.Notice(string text) =>
        Line(text, text.StartsWith("error: ", StringComparison.Ordinal) ? ConsoleColor.Red : ConsoleColor.Yellow);

    private void Line(string text, ConsoleColor? tint = null)
    {
        EndLine();
        if (tint is not null)
        {
            color?.Invoke(tint);
        }
        Write(text);
        if (tint is not null)
        {
            color?.Invoke(null);
        }
        EndLine();
    }

    private void EndLine()
    {
        if (_midLine)
        {
            output.WriteLine();
            _midLine = false;
        }
        output.Flush();
    }

    // Write prints text from the model, from tools or from files. Control
    // characters are left out: an escape sequence in a file the agent reads could
    // otherwise move the cursor over earlier lines or write to the clipboard.
    private void Write(string text)
    {
        var clean = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (c is '\n' or '\t' || !char.IsControl(c))
            {
                clean.Append(c);
            }
        }
        if (clean.Length > 0)
        {
            _midLine = clean[^1] != '\n';
            output.Write(clean.Replace("\n", output.NewLine));
        }
    }
}
