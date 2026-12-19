// This file wires the interactive TUI (US-022; Go: cmd/pigo/interactive.go)
// into the pinet command. When pinet runs without a prompt and stdout is a
// terminal, it starts the Tuinet loop instead of the headless print path.

using PiNet.Agent;
using PiNet.Cli.Tui;
using Tuinet;

namespace PiNet.Cli;

/// <summary>InteractiveSetup is everything the TUI needs, resolved by the CLI.</summary>
internal sealed record InteractiveSetup(
    string Model, string ProviderName, IProvider Provider, IReadOnlyList<IAgentTool> Tools, string SystemPrompt,
    CredentialStore Credentials);

internal static class Interactive
{
    /// <summary>
    /// Run opens the terminal and runs the TUI until the user quits. Tuinet
    /// restores the terminal on exit, on an unhandled exception and on signals.
    /// </summary>
    public static int Run(InteractiveSetup setup)
    {
        using var terminal = Terminal.Open(new TerminalOptions { BracketedPaste = true });
        terminal.Run(new TuiApp(NewRunFn(setup), terminal.Post), Terminal.DefaultFrameMs);
        return CliApp.ExitOk;
    }

    /// <summary>
    /// NewRunFn builds the function that starts one run per submitted prompt.
    /// Like pigo at this commit, every prompt starts a fresh context holding
    /// only that prompt: earlier prompts are not remembered. Queued steering is
    /// injected between turns through the loop's GetSteeringMessages hook.
    /// </summary>
    internal static RunFn NewRunFn(InteractiveSetup setup)
    {
        var registry = new ToolRegistry();
        foreach (var tool in setup.Tools)
        {
            registry.Register(tool);
        }
        return (prompt, steering) =>
        {
            var cancel = new CancellationTokenSource();
            var agentContext = new AgentContext
            {
                SystemPrompt = setup.SystemPrompt,
                Messages = [new UserMessage([new TextContent(prompt)])],
                Tools = [.. setup.Tools],
            };
            var config = new RunConfig
            {
                Loop = new LoopConfig
                {
                    Model = setup.Model,
                    Provider = setup.ProviderName,
                    Stream = setup.Provider.AsStreamFn(),
                    GetApiKey = setup.Credentials.GetApiKeyAsync,
                },
                Batch = new BatchConfig { Executor = new ToolExecutorConfig { Registry = registry } },
                // Bridge the TUI's steering queue into the loop's per-turn hook.
                GetSteeringMessages = _ => ValueTask.FromResult<IReadOnlyList<Message>>(
                    [.. steering().Select(text => new UserMessage([new TextContent(text)]))]),
            };
            return (AgentRunner.StartRun(agentContext, config, cancel.Token), cancel);
        };
    }
}
