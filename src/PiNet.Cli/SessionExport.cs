// Sessions as files for other people and other computers (US-008, #124, #570; Go:
// export.go, export_html.go and share.go in internal/session, and
// internal/cli/sessioncmd).
//
// There are two purposes, and the ending of the file name says which:
//   - .md and .html are for reading. They hold the conversation without its other
//     branches, and secrets are hidden. (pigo hides them in Markdown only.)
//   - .jsonl is the session itself, to go on with elsewhere. Nothing is hidden.

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using PiNet.AgentCore;
using PiNet.AgentTool;
using PiNet.Provider;
using PiNet.Runtime;

namespace PiNet.Cli;

/// <summary>SessionExport writes sessions out. secrets are known values to hide; home becomes "~".</summary>
internal sealed class SessionExport(SecretRegistry secrets, string home)
{
    private const string Usage = "the file name must end in .md, .html or .jsonl";

    /// <summary>For hides the keys in credentials, as they are now.</summary>
    public static SessionExport For(CredentialStore credentials) =>
        new(RunParts.SecretsOf(credentials), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    /// <summary>
    /// ToFile writes a session to path and returns what to tell the user. An existing
    /// file is never replaced (pigo: it is).
    /// </summary>
    /// <exception cref="ArgumentException">The ending of path is no format.</exception>
    /// <exception cref="IOException">Or UnauthorizedAccessException: it cannot be written.</exception>
    public string ToFile(string path, SessionHeader header, SessionTree tree)
    {
        var (text, said) = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".md" or ".markdown" => Told(Markdown(header, tree)),
            ".html" or ".htm" => Told(Html(header, tree)),
            ".jsonl" => (SessionStore.ToText(header, tree),
                "It is complete, with all branches, and may hold keys: to share it, export to .md or .html."),
            _ => throw new ArgumentException(Usage),
        };
        using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
        {
            file.Write(new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(text));
        }
        return $"exported to {path}\n{said}";

        static (string, string) Told(string text) => (text, Regex.Count(text, @"\[REDACTED:") is var hidden and > 0
            ? $"Secrets hidden: {hidden}. Read it before you share it: names and other private text are not recognized."
            : "No secrets were found. Read it before you share it: not every kind is recognized.");
    }

    /// <summary>Markdown is the conversation as a Markdown document.</summary>
    public string Markdown(SessionHeader header, SessionTree tree)
    {
        var b = new StringBuilder($"# {Title(header, tree)}\n\n{About(header)}\n");
        foreach (var part in Parts(tree))
        {
            b.Append(part.Kind switch
            {
                PartKind.Speaker => $"\n## {part.Title}\n",
                PartKind.Text => $"\n{part.Text}\n",
                PartKind.Note => $"\n*{part.Text}*\n",
                _ => $"\n**{part.Title}**\n" + (part.Text.Length > 0 ? $"\n{Fenced(part.Text)}\n" : ""),
            });
        }
        return b.ToString();
    }

    // Fenced puts text in a code block that nothing in the text can end.
    private static string Fenced(string text)
    {
        var longest = Regex.Matches(text, "`+").Select(m => m.Length).DefaultIfEmpty(0).Max();
        var fence = new string('`', Math.Max(3, longest + 1));
        return $"{fence}\n{text}\n{fence}";
    }

    /// <summary>
    /// Html is the conversation as one page that needs nothing else. All text is
    /// escaped, and the policy in its head forbids scripts and requests all the same.
    /// </summary>
    public string Html(SessionHeader header, SessionTree tree)
    {
        var title = WebUtility.HtmlEncode(Title(header, tree));
        var b = new StringBuilder($$"""
            <!DOCTYPE html>
            <html>
            <head>
            <meta charset="utf-8">
            <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <title>{{title}}</title>
            <style>
            :root { color-scheme: light dark; }
            body { max-width: 50rem; margin: 2rem auto; padding: 0 1rem; font: 1rem/1.6 system-ui, sans-serif; }
            h1 { font-size: 1.3rem; }
            h2 { font-size: 1rem; margin: 2rem 0 .5rem; border-bottom: 1px solid #8886; }
            .you + div { border-left: 3px solid #4a6fa5; padding-left: .8rem; }
            div, pre { white-space: pre-wrap; overflow-wrap: anywhere; }
            pre { font-size: .85rem; background: #8882; padding: .6rem; border-radius: 6px; }
            summary { font-family: monospace; cursor: pointer; }
            .about, .note { opacity: .7; }
            </style>
            </head>
            <body>
            <h1>{{title}}</h1>
            <p class="about">{{WebUtility.HtmlEncode(About(header))}}</p>

            """.ReplaceLineEndings("\n"));
        foreach (var part in Parts(tree))
        {
            var (name, text) = (WebUtility.HtmlEncode(part.Title), WebUtility.HtmlEncode(part.Text));
            b.Append(part.Kind switch
            {
                PartKind.Speaker => $"<h2 class=\"{name.ToLowerInvariant()}\">{name}</h2>\n",
                PartKind.Text => $"<div>{text}</div>\n",
                PartKind.Note => $"<p class=\"note\">{text}</p>\n",
                _ => text.Length > 0 ? $"<details><summary>{name}</summary><pre>{text}</pre></details>\n" : $"<p><code>{name}</code></p>\n",
            });
        }
        return b.Append("</body>\n</html>\n").ToString();
    }

    private enum PartKind { Speaker, Text, Tool, Note }

    private readonly record struct Part(PartKind Kind, string Title, string Text);

    // Parts is the conversation as both formats show it, with the secrets hidden. A
    // speaker is named once for all that follows. Thinking is left out, as in the UI.
    private IEnumerable<Part> Parts(SessionTree tree)
    {
        var speaker = "";
        foreach (var message in tree.Path.Select(e => e.Message))
        {
            var said = message is UserMessage ? "You" : "Assistant";
            if (message is CompactionMessage)
            {
                yield return new(PartKind.Note, "", "From here on, the model had a summary instead of the messages above.");
                continue;
            }
            if (message is ReminderMessage reminder)
            {
                yield return new(PartKind.Note, "", Clean(RunReader.ReminderLine(reminder)));
                continue;
            }
            if (said != speaker)
            {
                yield return new(PartKind.Speaker, speaker = said, "");
            }
            var content = message switch
            {
                UserMessage user => user.Content,
                AssistantMessage reply => reply.Content,
                _ => [],
            };
            if (Clean(RunReader.ContentText(content)).Trim() is { Length: > 0 } text)
            {
                yield return new(PartKind.Text, "", text);
            }
            if (content.Any(c => c is ImageContent))
            {
                yield return new(PartKind.Note, "", "(an image)");
            }
            if (message is AssistantMessage { ErrorMessage: { Length: > 0 } error })
            {
                yield return new(PartKind.Note, "", "error: " + Clean(RunReader.OneLine(error)));
            }
            foreach (var call in (message as AssistantMessage)?.ToolCalls() ?? [])
            {
                yield return new(PartKind.Tool, "→ " + Clean(RunReader.OneLine(call.Name)), Clean(RunReader.Detail(call.Arguments)));
            }
            if (message is ToolResultMessage result)
            {
                yield return new(PartKind.Tool, $"← {Clean(RunReader.OneLine(result.ToolName))}{(result.IsError ? " failed" : "")}",
                    Clean(RunReader.ContentText(result.Content)).TrimEnd());
            }
        }
    }

    // Before a text is cut or escaped, so that a secret is still whole.
    private string Clean(string text) => Approvals.Visible(SecretRedactor.ScrubForSharing(text.ReplaceLineEndings("\n"), secrets, home));

    private string Title(SessionHeader header, SessionTree tree) =>
        tree.Path.Select(e => e.Message).OfType<UserMessage>().Select(m => RunReader.OneLine(Clean(RunReader.ContentText(m.Content))))
            .FirstOrDefault(t => t.Length > 0) ?? header.Id;

    private static string About(SessionHeader header) =>
        $"{header.CreatedAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} · {(header.Model is { Length: > 0 } model ? model + " · " : "")}pinet";

    /// <summary>Add adds /export and /import. export is asked for at every use: keys can come and go.</summary>
    internal static void Add(SlashRegistry registry, InteractiveSession session, Func<SessionExport> export, string cwd)
    {
        void Command(string name, string description, Func<string, string> run) => registry.AddBuiltin(
            new SlashCommand(name, description, SlashCommandSource.Builtin, run, IsAction: true, NeedsIdle: true));

        Command("export", "write this conversation to a file, to read or share (.md, .html) or to go on elsewhere (.jsonl): /export [path]", args =>
        {
            if (session.Context.Messages.Count == 0)
            {
                return "nothing to export yet";
            }
            try
            {
                return export().ToFile(FullPath(args.Length > 0 ? args : session.Header.Id + ".md", cwd), session.Header, session.Tree);
            }
            catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                return "not exported: " + e.Message;
            }
        });
        Command("import", "go on with a session from a .jsonl file, as a new session: /import <path>", args =>
        {
            if (args.Length == 0)
            {
                return "usage: /import <path>, a .jsonl file that /export made";
            }
            try
            {
                return session.Import(FullPath(args, cwd));
            }
            catch (Exception e) when (e is ArgumentException or SessionException)
            {
                return "not imported: " + e.Message;
            }
        });
    }

    // A path as people type it: with quotes because of a space, or from "~".
    private static string FullPath(string typed, string cwd)
    {
        if (typed.Length > 1 && typed[0] == '"' && typed[^1] == '"')
        {
            typed = typed[1..^1];
        }
        if (typed.StartsWith("~/", StringComparison.Ordinal) || typed.StartsWith("~\\", StringComparison.Ordinal))
        {
            typed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), typed[2..]);
        }
        return Path.GetFullPath(typed, Path.GetFullPath(cwd.Length > 0 ? cwd : "."));
    }
}
