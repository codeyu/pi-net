// This file starts the two interactive front ends (US-022; Go:
// cmd/pigo/interactive.go and internal/cli/repl): the full-screen TUI, and with
// --no-tui the line-based REPL. What they share is in Conversation.cs.

using System.Text;
using PiNet.Cli.Tui;
using PiNet.Provider;
using PiNet.Runtime;
using Tuinet;

namespace PiNet.Cli;

internal static class Interactive
{
    /// <summary>
    /// TerminalOptions are the options the TUI runs with. Without BracketedPaste a
    /// pasted line break would arrive as Enter and send a half-pasted prompt. With
    /// Mouse the wheel is not mistaken for the arrow keys, which belong to the input
    /// box. KittyKeyboard tells Shift+Enter from Enter where the terminal can; Tuinet
    /// asks for its first level only, which leaves input methods alone (#411).
    /// </summary>
    internal static readonly TerminalOptions TerminalOptions = new() { BracketedPaste = true, Mouse = true, KittyKeyboard = true };

    /// <summary>
    /// Run opens the terminal and runs the TUI until the user quits. Tuinet
    /// restores the terminal on exit, on an unhandled exception and on signals.
    /// </summary>
    public static int Run(InteractiveSetup setup)
    {
        using var terminal = Terminal.Open(TerminalOptions);
        using var app = NewApp(setup, terminal.Post, Clipboard.For(text => terminal.CopyToClipboard(text)), Logo.CanShow());
        app.RefreshGit();
        _ = setup.Active.LoadAsync();
        using var clock = new Timer(_ =>
        {
            if (setup.Schedule.IsDue)
            {
                terminal.Post(new DueMessage());
            }
        }, null, 1000, 1000);
        terminal.Run(app, Terminal.DefaultFrameMs);
        return CliApp.ExitOk;
    }

    /// <summary>RunRepl runs the REPL on the console until /exit or the end of the input.</summary>
    public static async Task<int> RunRepl(InteractiveSetup setup)
    {
        _ = setup.Active.LoadAsync();
        // Where only the terminal could copy, /copy prints: nobody could tell whether it worked.
        setup.Session.Clipboard = Clipboard.For(_ => false).Write;
        // Windows reads the console through a legacy code page by default, where a
        // character that is not in it arrives as "?". A pipe has UTF-8.
        if (Console.IsInputRedirected)
        {
            Console.InputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        }
        else if (OperatingSystem.IsWindows())
        {
            Console.InputEncoding = Encoding.Unicode;
        }
        var colored = !Console.IsOutputRedirected && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR"));
        var repl = new Repl(setup, Conversation.NewRunFn(setup), Console.In, Console.Out, colored ? SetColor : null);
        // During a run Ctrl+C stops the run. At the prompt it ends pinet, as it does
        // any other command; the session was saved when its last run ended.
        ConsoleCancelEventHandler onCancel = (_, e) => e.Cancel = repl.Interrupt();
        Console.CancelKeyPress += onCancel;
        try
        {
            return await repl.RunAsync();
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }
    }

    private static void SetColor(ConsoleColor? color)
    {
        if (color is { } value)
        {
            Console.ForegroundColor = value;
        }
        else
        {
            Console.ResetColor();
        }
    }

    /// <summary>NewApp builds the TUI: the resumed conversation, then any startup notices.</summary>
    internal static TuiApp NewApp(InteractiveSetup setup, Action<object> post, Clipboard? clipboard = null, bool logo = true)
    {
        var status = new StatusBar(setup.Active, new ContextMeter(setup.Session.Context), setup.Cwd,
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            () => setup.Cwd.Length > 0 ? GitState.Read(setup.Cwd, setup.Approvals.IsTrusted) : null);
        var app = new TuiApp(Conversation.NewRunFn(setup), post, setup.Slash, pickers: NewPickers(setup.Active, setup.Session), status: status, clipboard: clipboard, images: setup.Images,
            aside: question => setup.Asides.Start(setup, question), schedule: setup.Schedule)
            .WithHistory(setup.Session.Context.Messages);
        setup.Session.Moved = () => app.ShowConversation(setup.Session.Context.Messages);
        setup.Session.Clipboard = clipboard?.Write;
        setup.Active.Later = text => post(new NoticeMessage(text));
        if (setup.Active.Directory is { } directory)
        {
            directory.Changed = () => post(new ModelsMessage());
        }
        if (logo)
        {
            app.State.AddLogo(setup.Welcome, setup.WelcomeLines.First, setup.WelcomeLines.Second);
        }
        else
        {
            app.State.AddNotice(setup.Welcome);
        }
        foreach (var notice in setup.Notices)
        {
            app.State.AddNotice(notice);
        }
        return app;
    }

    /// <summary>NewPickers are the commands that open a list when they are typed without arguments.</summary>
    internal static IReadOnlyDictionary<string, Picker> NewPickers(ActiveModel active, InteractiveSession session)
    {
        static IReadOnlyList<PickerItem> Rows(IReadOnlyList<BranchCommands.Place> places) => [.. places.Select(p => new PickerItem(p.Number, p.Label))];
        return new Dictionary<string, Picker>
        {
            ["/models"] = NewModelPicker(active),
            ["/tree"] = new("go to the end of which part?",
                () => session.Tree.Entries.Count == 0 ? [] : Rows(BranchCommands.Places(session)),
                () => BranchCommands.Places(session).FirstOrDefault(p => p.Current)?.Number ?? "",
                number => BranchCommands.GoTo(session, number)),
            ["/rewind"] = new("undo files and conversation to before which message?",
                () => Rows(BranchCommands.Rewinds(session)), () => "", number => BranchCommands.Rewind(session, number)),
            ["/fork"] = new("a new session from before which message?",
                () => Rows(BranchCommands.Questions(session)), () => "", number => BranchCommands.Fork(session, number)),
        };
    }

    /// <summary>
    /// NewModelPicker offers the catalog for /models (Go: presetPickerItems and
    /// SetModelPicker), then all models of the provider in use, if it has told.
    /// </summary>
    internal static Picker NewModelPicker(ActiveModel active) => new("choose a model",
        () => [.. Presets.All.Select(p => new PickerItem(p.Id, $"{p.Provider} · {p.Id} — {p.DisplayName}"))
            .Concat((active.Directory?.Known(active.ProviderName) ?? []).Where(m => m.SupportsTools)
                .Select(m => new PickerItem(SessionCommands.IdOf(m, active.Settings), $"{m.Provider} · {SessionCommands.Row(m, active.Settings)}")))
            .DistinctBy(item => item.Id)],
        () => active.Model,
        model => SessionCommands.SwitchModel(active, model));
}
