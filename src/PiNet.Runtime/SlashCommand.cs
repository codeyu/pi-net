// This file implements slash commands (US-029; Go: internal/runtime/slashcommand.go):
// "/name" shortcuts typed in the interactive UI. They come from two sources:
//
//   - built-in commands, registered in code at startup with RegisterBuiltin;
//   - templates, markdown files loaded from a directory: the file name is the command
//     and the body is the prompt, with places for what was typed after the name
//     (SlashTemplate). They are the user's, a skill's, or the project's.
//
// A built-in wins over a user command of the same name, and the loser is
// recorded so the user can be told to rename it.

namespace PiNet.Runtime;

/// <summary>SlashCommandSource says where a command came from.</summary>
public enum SlashCommandSource
{
    /// <summary>Registered in code; wins over a user command.</summary>
    Builtin,

    /// <summary>A template of the user.</summary>
    User,

    /// <summary>A skill, installed by the user but mostly written by others.</summary>
    Skill,

    /// <summary>A template that came with the folder pinet works in.</summary>
    Project,
}

/// <summary>
/// SlashCommand is one command. Name has no leading "/". Run is given the typed
/// arguments. What it returns is the prompt sent to the agent or, for an action
/// (IsAction) such as /model, which does its work itself, the status to show the
/// user. pigo has a function for each kind and a rule for when both are set; with
/// one function and a flag that cannot happen. NeedsIdle: it reads or changes the
/// conversation, which belongs to the run while there is one.
/// </summary>
public sealed record SlashCommand(
    string Name, string Description, SlashCommandSource Source, Func<string, string> Run, bool IsAction = false, bool NeedsIdle = false)
{
    private const string Placeholder = "$ARGUMENTS";

    private sealed class Meta
    {
        [YamlDotNet.Serialization.YamlMember(Alias = "name")]
        public string? Name { get; set; }

        [YamlDotNet.Serialization.YamlMember(Alias = "description")]
        public string? Description { get; set; }

        [YamlDotNet.Serialization.YamlMember(Alias = "argument-hint")]
        public string? ArgumentHint { get; set; }
    }

    /// <summary>ArgumentHint shows the user what to type after the name: "&lt;file&gt; [focus]".</summary>
    public string ArgumentHint { get; init; } = "";

    /// <summary>Refusal is asked before the command runs. A text says why it must not.</summary>
    public Func<string?>? Refusal { get; init; }

    /// <summary>
    /// Ask is for a command that sometimes is an action and sometimes a question to the
    /// model, as /goal. It runs instead of Run, and returns the prompt or a status.
    /// </summary>
    public Func<string, (string? Prompt, string Status)>? Ask { get; init; }

    /// <summary>Usage is the name and what comes after it.</summary>
    public string Usage => $"/{Name}{(ArgumentHint.Length > 0 ? " " + ArgumentHint : "")}";

    /// <summary>Label is Usage with where the command came from, when that is not the user or pinet.</summary>
    public string Label => Usage + Source switch { SlashCommandSource.Skill => " (skill)", SlashCommandSource.Project => " (project)", _ => "" };

    /// <summary>
    /// ParseUser reads a command template. Optional frontmatter gives a
    /// description (otherwise it is the first line) and may override the name.
    /// </summary>
    /// <exception cref="FormatException">The frontmatter is malformed.</exception>
    public static SlashCommand ParseUser(string name, string content)
    {
        var meta = new Meta();
        var body = content.TrimStart('\uFEFF');
        if (Frontmatter<Meta>.IsPresent(content))
        {
            try
            {
                (meta, body) = Frontmatter<Meta>.Parse(content);
            }
            catch (FormatException e)
            {
                throw new FormatException($"command {name}: {e.Message}", e);
            }
        }
        var template = body.Trim();
        return new SlashCommand(
            meta.Name is { Length: > 0 } given ? given : name,
            string.IsNullOrWhiteSpace(meta.Description) ? template.Split('\n')[0].Trim() : meta.Description,
            SlashCommandSource.User,
            args => SlashTemplate.Expand(template, args))
        {
            ArgumentHint = meta.ArgumentHint?.Trim() ?? "",
        };
    }

    // ExpandAll is for skills, see SlashTemplate.
    internal static string ExpandAll(string template, string args) =>
        template.Contains(Placeholder, StringComparison.Ordinal) ? template.Replace(Placeholder, args, StringComparison.Ordinal)
            : args.Length == 0 ? template
            : template + "\n\n" + args;

    /// <summary>
    /// LoadUserDirectory loads every "*.md" file in directory as a command named
    /// after the file, sorted by name. A missing directory gives none. A file that
    /// cannot be used is left out and reported (pigo: it hides all the others).
    /// </summary>
    public static LoadedFiles<SlashCommand> LoadUserDirectory(string directory) =>
        MarkdownFiles.Load("command", directory,
            (path, content) => ParseUser(Path.GetFileNameWithoutExtension(path), content), c => c.Name);
}

/// <summary>
/// SlashResolution is what an input line turned out to be. Exactly one holds: a
/// plain prompt (IsCommand false), an expanded command (IsCommand true), the
/// status of an action that has been carried out, or an error. With a status or
/// an error there is nothing to run.
/// </summary>
public sealed record SlashResolution(string Prompt, bool IsCommand = false, string? Error = null, string? Status = null);

/// <summary>SlashRegistry resolves "/name" input against built-in and user commands.</summary>
public sealed class SlashRegistry
{
    // Go fills a package-level map from init(), before main, without a lock. C#
    // has no such phase (a module initializer runs whenever its assembly is first
    // used), so this one is locked.
    private static readonly Lock BuiltinsLock = new();
    private static readonly Dictionary<string, SlashCommand> Builtins = new(StringComparer.Ordinal);

    private readonly Dictionary<string, SlashCommand> _commands;
    private readonly List<string> _shadowed = [];

    /// <summary>Creates a registry holding every built-in registered so far.</summary>
    public SlashRegistry()
    {
        lock (BuiltinsLock)
        {
            _commands = new(Builtins, StringComparer.Ordinal);
        }
    }

    /// <summary>User commands that were not installed because a built-in has their name.</summary>
    public IReadOnlyList<string> Shadowed => _shadowed;

    /// <summary>All commands, sorted by name.</summary>
    public IReadOnlyList<SlashCommand> List() => [.. _commands.Values.OrderBy(c => c.Name, StringComparer.Ordinal)];

    /// <summary>RegisterBuiltin adds a built-in command. A duplicate name is a programming error.</summary>
    public static void RegisterBuiltin(string name, string description, Func<string, string> expand)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        lock (BuiltinsLock)
        {
            if (!Builtins.TryAdd(name, new SlashCommand(name, description, SlashCommandSource.Builtin, expand)))
            {
                throw new InvalidOperationException($"duplicate built-in slash command \"{name}\"");
            }
        }
    }

    /// <summary>
    /// AddBuiltin adds a built-in command to this registry only, for commands that
    /// work on the state of one session, which does not exist yet when
    /// RegisterBuiltin is called. It takes the name from a user command.
    /// </summary>
    public void AddBuiltin(SlashCommand command)
    {
        ArgumentException.ThrowIfNullOrEmpty(command.Name);
        if (TryGet(command.Name, out var existing))
        {
            if (existing.Source == SlashCommandSource.Builtin)
            {
                throw new InvalidOperationException($"duplicate built-in slash command \"{command.Name}\"");
            }
            _shadowed.Add(command.Name);
        }
        _commands[command.Name] = command with { Source = SlashCommandSource.Builtin };
    }

    /// <summary>
    /// AddUser installs a user command, unless a built-in has the name. A later
    /// user command replaces an earlier one, as on a reload.
    /// </summary>
    public void AddUser(SlashCommand command)
    {
        if (TryGet(command.Name, out var existing) && existing.Source == SlashCommandSource.Builtin)
        {
            _shadowed.Add(command.Name);
            return;
        }
        _commands[command.Name] = command.Source == SlashCommandSource.Builtin ? command with { Source = SlashCommandSource.User } : command;
    }

    /// <summary>TryGet looks a command up by name, without the "/".</summary>
    public bool TryGet(string name, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out SlashCommand? command) =>
        _commands.TryGetValue(name, out command);

    /// <summary>NeedsIdle says whether line is a command that must wait for the end of the run.</summary>
    public bool NeedsIdle(string line) =>
        Split(line) is { } typed && TryGet(typed.Name, out var command) && command.NeedsIdle;

    // Split takes "/name arguments" apart; null when line is no command.
    private static (string Name, string Arguments)? Split(string line)
    {
        line = line.TrimStart(' ', '\t');
        if (!line.StartsWith('/'))
        {
            return null;
        }
        // A line end too, for input of several lines (pigo: only blanks and tabs).
        var space = line.AsSpan().IndexOfAny([' ', '\t', '\r', '\n']);
        return space < 0 ? (line[1..], "") : (line[1..space], line[(space + 1)..].Trim());
    }

    /// <summary>
    /// Resolve expands a "/name arguments" line, or carries it out if the command is
    /// an action. Other input comes back unchanged;
    /// an unknown name is an error, so a typo is not sent to the model.
    /// </summary>
    public SlashResolution Resolve(string input)
    {
        if (Split(input) is not var (name, args))
        {
            return new SlashResolution(input);
        }
        if (!TryGet(name, out var command))
        {
            return new SlashResolution("", Error: $"unknown command \"/{name}\"");
        }
        if (command.Refusal?.Invoke() is { } why)
        {
            return new SlashResolution("", Error: why);
        }
        if (command.Ask is not null)
        {
            var (question, status) = command.Ask(args);
            return question is null ? new("", IsCommand: true, Status: status) : new(question, IsCommand: true);
        }
        var prompt = command.Run(args);
        if (command.IsAction)
        {
            return new SlashResolution("", IsCommand: true, Status: prompt);
        }
        return string.IsNullOrWhiteSpace(prompt)
            ? new SlashResolution("", Error: $"command \"/{name}\" is empty")
            : new SlashResolution(prompt, IsCommand: true);
    }
}
