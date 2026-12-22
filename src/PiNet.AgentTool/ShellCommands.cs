// This file implements the shell-command risk classifier for the sandbox
// (US-026). pigo parses the command line into a real AST with mvdan.cc/sh/v3;
// .NET has no such library, so pi-net has a small bash parser of its own that
// sees the same structure: pipelines, lists, subshells, command substitutions
// ($(...) and `...`), redirections and here-documents. Each simple command's
// first word is classified against a dangerous/risky registry and the whole
// line takes the highest risk found. Anything the parser does not understand
// fails toward caution (risky), never toward safe.

using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using System.Text;

namespace PiNet.AgentTool;

/// <summary>RiskLevel ranks a command from safe (allow) through risky (prompt) to dangerous (deny).</summary>
internal enum RiskLevel
{
    Safe,
    Risky,
    Dangerous,
}

/// <summary>
/// ParsedCommand is what the parser found: the static command names, and
/// whether some command's name is only known at run time ($cmd, $(...)).
/// </summary>
internal sealed record ParsedCommand(IReadOnlyList<string> Names, bool HasDynamicName);

/// <summary>ShellCommands extracts and classifies the commands of a bash command line.</summary>
internal static class ShellCommands
{
    // DangerousCommands can cause irreversible or system-wide damage → deny.
    private static readonly FrozenSet<string> DangerousCommands = FrozenSet.Create(StringComparer.Ordinal,
        "rm", "rmdir", "mkfs", "dd", "shutdown", "reboot", "halt", "poweroff",
        "fdisk", "parted", "kill", "killall", "chown");

    // RiskyCommands mutate state or run with elevated privilege → prompt.
    private static readonly FrozenSet<string> RiskyCommands = FrozenSet.Create(StringComparer.Ordinal,
        "sudo", "su", "mv", "chmod", "curl", "wget", "git", "npm", "pip", "apt",
        "apt-get", "brew", "docker", "systemctl", "ln", "truncate");

    // MaxDepth bounds nesting ($( $( ... ) ), subshells): deep enough for any
    // real command, shallow enough that hostile input cannot overflow the stack
    // (a StackOverflowException cannot be caught; it kills the process).
    private const int MaxDepth = 64;

    /// <summary>
    /// ClassifyRisk returns the highest risk among the command's simple commands.
    /// A command that cannot be parsed, or whose name is only known at run time,
    /// is at least risky, so it is never silently allowed (pi-net 17.1: pigo
    /// skips dynamic names, so "x=rm; $x -rf /" counts as safe there).
    /// </summary>
    public static RiskLevel ClassifyRisk(string command)
    {
        if (Parse(command) is not { } parsed)
        {
            return RiskLevel.Risky;
        }
        var worst = parsed.HasDynamicName ? RiskLevel.Risky : RiskLevel.Safe;
        foreach (var name in parsed.Names)
        {
            var level = DangerousCommands.Contains(name) ? RiskLevel.Dangerous
                : RiskyCommands.Contains(name) ? RiskLevel.Risky
                : RiskLevel.Safe;
            if (level > worst)
            {
                worst = level;
            }
        }
        return worst;
    }

    /// <summary>
    /// Names returns the normalized name of every simple command's first word,
    /// including commands inside pipelines, subshells, function bodies and
    /// command substitutions. It returns null when the command cannot be parsed,
    /// so callers can tell "no commands" from "unparseable". A first word whose
    /// value is only known at run time ($cmd, $(...)) is skipped, as in pigo.
    /// </summary>
    public static IReadOnlyList<string>? Names(string command) => Parse(command)?.Names;

    /// <summary>Parse returns the command names and whether any name is dynamic; null when unparseable.</summary>
    public static ParsedCommand? Parse(string command)
    {
        var names = new List<string>();
        var parser = new Parser(command, names, depth: 0);
        try
        {
            parser.ParseList(closer: '\0');
            return new ParsedCommand(names, parser.Dynamic.Value);
        }
        catch (ShellSyntaxException)
        {
            return null;
        }
    }

    /// <summary>
    /// NormalizeName turns a command word into the name the registries use: the
    /// last path component (Go: filepath.Base), without ".exe", lower-case. On
    /// Windows Git Bash runs <c>RM -rf x</c> and <c>rm.exe -rf x</c> as rm
    /// (NTFS is case-insensitive; .exe is implied), so both must classify as rm.
    /// </summary>
    internal static string NormalizeName(string word)
    {
        var name = word[(word.LastIndexOfAny(['/', '\\']) + 1)..];
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^4];
        }
        return name.ToLowerInvariant();
    }

    private sealed class ShellSyntaxException(string message) : Exception(message);

    // Parser is a single-pass recursive-descent reader over the command text. It
    // does not build a tree; it only tracks whether the next word is in command
    // position and records the command names it finds.
    private sealed class Parser
    {
        private readonly string s;
        private readonly List<string> names;
        private readonly int depth;
        private int i;

        // Dynamic is shared by a parser and the child parsers it starts for
        // $(...), `...` and <(...): one flag for the whole command line.
        public StrongBox<bool> Dynamic { get; private init; } = new();

        public Parser(string s, List<string> names, int depth)
        {
            if (depth > MaxDepth)
            {
                throw new ShellSyntaxException("nesting too deep");
            }
            this.s = s;
            this.names = names;
            this.depth = depth;
        }

        private char Peek(int offset) => i + offset < s.Length ? s[i + offset] : '\0';

        // ParseList reads commands until the end of the text (closer '\0') or an
        // unmatched ')' (closer ')', the end of a $(...) or <(...)).
        public void ParseList(char closer)
        {
            var expectCommand = true;
            var parens = 0;
            var skipWordsUntilSeparator = false;   // after for/select: the loop variable and word list
            var inTest = false;                    // inside [[ ... ]]
            var skipNextWord = false;              // after "function": the function name
            var heredocs = new List<Heredoc>();
            while (true)
            {
                SkipBlanks();
                if (i >= s.Length)
                {
                    if (closer != '\0')
                    {
                        throw new ShellSyntaxException("unterminated command substitution");
                    }
                    if (parens != 0)
                    {
                        throw new ShellSyntaxException("unbalanced parentheses");
                    }
                    if (heredocs.Count > 0)
                    {
                        throw new ShellSyntaxException("unterminated here-document");
                    }
                    return;
                }
                var c = s[i];
                switch (c)
                {
                    case '#':
                        // A comment runs to the end of the line.
                        while (i < s.Length && s[i] != '\n')
                        {
                            i++;
                        }
                        continue;
                    case '\n':
                        i++;
                        ReadHeredocBodies(heredocs);
                        expectCommand = true;
                        skipWordsUntilSeparator = false;
                        continue;
                    case ')':
                        i++;
                        if (parens > 0)
                        {
                            parens--;
                            expectCommand = false;
                            continue;
                        }
                        if (closer == ')' && heredocs.Count == 0)
                        {
                            return;
                        }
                        throw new ShellSyntaxException("unexpected ')'");
                    case '(':
                        if (Peek(1) == '(')
                        {
                            SkipArithmetic();   // (( ... )) arithmetic command
                            expectCommand = false;
                            continue;
                        }
                        i++;
                        parens++;
                        expectCommand = true;
                        continue;
                    case ';' or '&' or '|':
                        if (c == '&' && Peek(1) == '>')
                        {
                            // &> file, &>> file: redirect stdout and stderr.
                            i += Peek(2) == '>' ? 3 : 2;
                            ReadRedirectTarget();
                            continue;
                        }
                        // ; ;; & && | || |&
                        i += Peek(1) == c || (c == '|' && Peek(1) == '&') ? 2 : 1;
                        expectCommand = true;
                        skipWordsUntilSeparator = false;
                        continue;
                    case '<' or '>':
                        ParseRedirect(heredocs);
                        continue;
                }

                var word = ReadWord(out _);
                // "2>&1", "2>/dev/null": digits glued to a redirection are a file descriptor.
                if (word is { Length: > 0 } && word.All(char.IsAsciiDigit) && Peek(0) is '<' or '>')
                {
                    ParseRedirect(heredocs);
                    continue;
                }
                if (inTest)
                {
                    if (word == "]]")
                    {
                        inTest = false;
                        expectCommand = false;
                    }
                    continue;
                }
                if (skipWordsUntilSeparator)
                {
                    continue;
                }
                if (skipNextWord)
                {
                    skipNextWord = false;
                    continue;
                }
                if (word == "{")
                {
                    // A group: { cmd; }. Also after f() in a function definition.
                    expectCommand = true;
                    continue;
                }
                if (!expectCommand)
                {
                    continue;   // an argument
                }
                if (word is not null)
                {
                    if (IsAssignment(word))
                    {
                        continue;   // FOO=bar cmd: the command is still to come
                    }
                    switch (word)
                    {
                        case "if" or "then" or "else" or "elif" or "do" or "while" or "until" or "!" or "time":
                            continue;
                        case "fi" or "done" or "}" or "esac":
                            expectCommand = false;
                            continue;
                        case "for" or "select":
                            skipWordsUntilSeparator = true;
                            continue;
                        case "[[":
                            inTest = true;
                            continue;
                        case "function":
                            skipNextWord = true;
                            expectCommand = false;
                            continue;
                        case "case":
                            // case patterns use ')' in a way this parser does not model.
                            throw new ShellSyntaxException("case statements are not supported");
                    }
                    names.Add(NormalizeName(word));
                }
                else
                {
                    Dynamic.Value = true;   // a command whose name we cannot know
                }
                expectCommand = false;
            }
        }

        private void SkipBlanks()
        {
            while (i < s.Length)
            {
                if (s[i] is ' ' or '\t' or '\r')
                {
                    i++;
                }
                else if (s[i] == '\\' && Peek(1) == '\n')
                {
                    i += 2;   // line continuation
                }
                else
                {
                    break;
                }
            }
        }

        private static bool IsMetachar(char c) => c is ' ' or '\t' or '\r' or '\n' or ';' or '&' or '|' or '(' or ')' or '<' or '>';

        // ReadWord reads one word and returns its literal value, or null when part
        // of it is only known at run time (a variable, a command substitution).
        // Command substitutions inside the word are parsed for their commands.
        private string? ReadWord(out bool quoted)
        {
            quoted = false;
            var sb = new StringBuilder();
            var dynamic = false;
            while (i < s.Length && !IsMetachar(s[i]))
            {
                var c = s[i];
                switch (c)
                {
                    case '\\':
                        if (Peek(1) == '\n')
                        {
                            i += 2;
                        }
                        else if (i + 1 < s.Length)
                        {
                            sb.Append(s[i + 1]);
                            i += 2;
                        }
                        else
                        {
                            sb.Append('\\');
                            i++;
                        }
                        break;
                    case '\'':
                        {
                            quoted = true;
                            var close = s.IndexOf('\'', i + 1);
                            if (close < 0)
                            {
                                throw new ShellSyntaxException("unterminated single quote");
                            }
                            sb.Append(s, i + 1, close - i - 1);
                            i = close + 1;
                            break;
                        }
                    case '"':
                        quoted = true;
                        i++;
                        ReadDoubleQuoted(sb, ref dynamic);
                        break;
                    case '`':
                        ReadBackquote();
                        dynamic = true;
                        break;
                    case '$':
                        ReadDollar(sb, ref dynamic);
                        break;
                    default:
                        sb.Append(c);
                        i++;
                        break;
                }
            }
            return dynamic ? null : sb.ToString();
        }

        // ReadDoubleQuoted reads up to the closing '"' (the opening one is consumed).
        private void ReadDoubleQuoted(StringBuilder sb, ref bool dynamic)
        {
            while (true)
            {
                if (i >= s.Length)
                {
                    throw new ShellSyntaxException("unterminated double quote");
                }
                var c = s[i];
                if (c == '"')
                {
                    i++;
                    return;
                }
                if (c == '\\' && Peek(1) is '$' or '`' or '"' or '\\' or '\n')
                {
                    if (Peek(1) != '\n')
                    {
                        sb.Append(Peek(1));
                    }
                    i += 2;
                }
                else if (c == '`')
                {
                    ReadBackquote();
                    dynamic = true;
                }
                else if (c == '$')
                {
                    ReadDollar(sb, ref dynamic);
                }
                else
                {
                    sb.Append(c);
                    i++;
                }
            }
        }

        // ReadDollar handles $(...), $((...)), ${...}, $'...', $"...", $name and a lone $.
        private void ReadDollar(StringBuilder sb, ref bool dynamic)
        {
            var next = Peek(1);
            if (next == '(')
            {
                dynamic = true;
                if (Peek(2) == '(')
                {
                    i++;
                    SkipArithmetic();
                    return;
                }
                i += 2;
                new Parser(s, names, depth + 1) { i = i, Dynamic = Dynamic }.ParseNested(this);
                return;
            }
            if (next == '{')
            {
                dynamic = true;
                i += 2;
                var braces = 1;
                while (true)
                {
                    if (i >= s.Length)
                    {
                        throw new ShellSyntaxException("unterminated ${");
                    }
                    var c = s[i];
                    if (c == '$')
                    {
                        var ignored = false;
                        ReadDollar(new StringBuilder(), ref ignored);
                        continue;
                    }
                    if (c == '`')
                    {
                        ReadBackquote();
                        continue;
                    }
                    if (c == '\\')
                    {
                        i += 2;
                        continue;
                    }
                    i++;
                    if (c == '{')
                    {
                        braces++;
                    }
                    else if (c == '}' && --braces == 0)
                    {
                        return;
                    }
                }
            }
            if (next == '\'')
            {
                // $'...': ANSI-C quoting; \' does not end it.
                i += 2;
                while (true)
                {
                    if (i >= s.Length)
                    {
                        throw new ShellSyntaxException("unterminated $' quote");
                    }
                    if (s[i] == '\\' && i + 1 < s.Length)
                    {
                        sb.Append(s, i, 2);
                        i += 2;
                        continue;
                    }
                    if (s[i] == '\'')
                    {
                        i++;
                        return;
                    }
                    sb.Append(s[i++]);
                }
            }
            if (next == '"')
            {
                i += 2;
                ReadDoubleQuoted(sb, ref dynamic);
                return;
            }
            if (char.IsAsciiLetter(next) || next == '_')
            {
                dynamic = true;
                i++;
                while (i < s.Length && (char.IsAsciiLetterOrDigit(s[i]) || s[i] == '_'))
                {
                    i++;
                }
                return;
            }
            if (char.IsAsciiDigit(next) || next is '@' or '*' or '#' or '?' or '$' or '!' or '-')
            {
                dynamic = true;
                i += 2;
                return;
            }
            sb.Append('$');
            i++;
        }

        // ParseNested parses a $(...) body in this (child) parser, then moves the
        // parent past it.
        private void ParseNested(Parser parent)
        {
            ParseList(closer: ')');
            parent.i = i;
        }

        // ReadBackquote parses `...` (the old command-substitution syntax).
        private void ReadBackquote()
        {
            var body = new StringBuilder();
            i++;
            while (true)
            {
                if (i >= s.Length)
                {
                    throw new ShellSyntaxException("unterminated backquote");
                }
                var c = s[i];
                if (c == '`')
                {
                    i++;
                    break;
                }
                if (c == '\\' && Peek(1) is '`' or '\\' or '$')
                {
                    body.Append(Peek(1));
                    i += 2;
                    continue;
                }
                body.Append(c);
                i++;
            }
            new Parser(body.ToString(), names, depth + 1) { Dynamic = Dynamic }.ParseList(closer: '\0');
        }

        // SkipArithmetic skips "(( ... ))" starting at the first '(' — the
        // contents are arithmetic, not commands, except for command substitutions.
        private void SkipArithmetic()
        {
            var open = 0;
            while (true)
            {
                if (i >= s.Length)
                {
                    throw new ShellSyntaxException("unterminated arithmetic expression");
                }
                var c = s[i];
                if (c == '$' && Peek(1) == '(' && Peek(2) != '(')
                {
                    i += 2;
                    new Parser(s, names, depth + 1) { i = i, Dynamic = Dynamic }.ParseNested(this);
                    continue;
                }
                i++;
                if (c == '(')
                {
                    open++;
                }
                else if (c == ')' && --open == 0)
                {
                    return;
                }
            }
        }

        // ParseRedirect reads a redirection starting at '<' or '>'.
        private void ParseRedirect(List<Heredoc> heredocs)
        {
            if (s[i] == '<' && Peek(1) == '<' && Peek(2) != '<')
            {
                // Here-document: <<WORD or <<-WORD; the body starts after the next newline.
                var stripTabs = Peek(2) == '-';
                i += stripTabs ? 3 : 2;
                SkipBlanks();
                if (i >= s.Length || IsMetachar(s[i]))
                {
                    throw new ShellSyntaxException("missing here-document delimiter");
                }
                var delimiter = ReadWord(out var quoted) ?? throw new ShellSyntaxException("dynamic here-document delimiter");
                heredocs.Add(new Heredoc(delimiter, stripTabs, quoted));
                return;
            }
            if (Peek(1) == '(')
            {
                // Process substitution <(...) / >(...): a command list.
                i += 2;
                new Parser(s, names, depth + 1) { i = i, Dynamic = Dynamic }.ParseNested(this);
                return;
            }
            // <<< > >> >& <& <> >| < : the operator, then its target word.
            var op = s[i];
            i++;
            if (op == '<' && Peek(0) == '<' && Peek(1) == '<')
            {
                i += 2;
            }
            else if (Peek(0) is '>' or '&' or '|' || (op == '<' && Peek(0) == '>'))
            {
                i++;
            }
            ReadRedirectTarget();
        }

        private void ReadRedirectTarget()
        {
            SkipBlanks();
            if (i >= s.Length || IsMetachar(s[i]))
            {
                throw new ShellSyntaxException("missing redirection target");
            }
            ReadWord(out _);
        }

        // ReadHeredocBodies skips the bodies of pending here-documents, which start
        // right after the newline that ends the command. A body is data, except
        // that an unquoted delimiter allows $(...) and `...` in it, which run:
        // rather than parse those, fail toward caution.
        private void ReadHeredocBodies(List<Heredoc> heredocs)
        {
            foreach (var doc in heredocs)
            {
                while (true)
                {
                    if (i >= s.Length)
                    {
                        throw new ShellSyntaxException("unterminated here-document");
                    }
                    var end = s.IndexOf('\n', i);
                    if (end < 0)
                    {
                        end = s.Length;
                    }
                    var line = s[i..end].TrimEnd('\r');
                    i = Math.Min(end + 1, s.Length);
                    if ((doc.StripTabs ? line.TrimStart('\t') : line) == doc.Delimiter)
                    {
                        break;
                    }
                    if (!doc.Quoted && (line.Contains("$(", StringComparison.Ordinal) || line.Contains('`')))
                    {
                        throw new ShellSyntaxException("command substitution in here-document");
                    }
                }
            }
            heredocs.Clear();
        }

        // IsAssignment reports NAME=value, NAME being a shell identifier.
        private static bool IsAssignment(string word)
        {
            var eq = word.IndexOf('=');
            if (eq <= 0 || !(char.IsAsciiLetter(word[0]) || word[0] == '_'))
            {
                return false;
            }
            for (var k = 1; k < eq; k++)
            {
                if (!(char.IsAsciiLetterOrDigit(word[k]) || word[k] == '_'))
                {
                    return false;
                }
            }
            return true;
        }

        private readonly record struct Heredoc(string Delimiter, bool StripTabs, bool Quoted);
    }
}
