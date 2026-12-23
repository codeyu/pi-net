// Command pinet is the headless / stdio CLI entry point for the pi-net agent
// (US-020). It runs the agent loop over a single prompt for scripting and CI:
//
//	pinet -p "read README and summarize"          # print mode: final text
//	pinet -p "..." --output-format stream-json     # line-delimited JSON events
//	pinet                                          # interactive TUI (stdout is a terminal)
//	pinet --no-tui                                 # line-based REPL instead
//	pinet --continue                               # resume the most recent session; also with -p
//	pinet --resume <id>                            # resume a session shown by --list-sessions
//	pinet --export <id> --output chat.html         # a session to read or share
//
// The provider is resolved from the model id or --provider against the built-in
// OpenAI-compatible gateways (OpenRouter by default, Ollama for local models),
// with the API key taken from the environment. ~/.pinet/config.toml holds the
// user's own defaults. The process exit code reflects success (0),
// failure (1) or a usage error (2), so the command composes cleanly in pipelines.

using System.Text;
using PiNet.Cli;
using PiNet.Provider;

// Windows consoles default to a legacy code page; model output is UTF-8 text.
Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

// No prompt + a terminal on stdout starts the interactive TUI (US-022).
return await CliApp.RunAsync(
    args, Console.Out, Console.Error, Directory.GetCurrentDirectory(), new CredentialStore(),
    interactive: Console.IsOutputRedirected ? null : Interactive.Run, repl: Interactive.RunRepl);
