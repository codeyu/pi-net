// The parts of a run that every program needs which runs the agent, so that none of
// them forgets one: keys are hidden, and a missing key is explained.

namespace PiNet.Runtime;

/// <summary>RunParts puts them together.</summary>
public static class RunParts
{
    /// <summary>
    /// NewStreamFn is the provider's stream, with an error of its own when the
    /// variable named in config.toml is not set: the provider only knows the usual
    /// names and would tell the user to set the wrong one.
    /// </summary>
    public static StreamFn NewStreamFn(IProvider provider, string providerName, CredentialStore credentials)
    {
        var stream = provider.AsStreamFn();
        return (model, context, config, cancellationToken) =>
            config.ApiKey.Length == 0 && credentials.ChosenVariable(providerName) is { } variable
                ? throw Providers.MissingApiKey(providerName, variable)
                : stream(model, context, config, cancellationToken);
    }

    /// <summary>
    /// NewBatch is how tools run: the registry, and a gate that
    /// scrubs secrets from every result, so that a key a tool comes across is
    /// neither sent to the model nor saved in the session (33.1; pigo has the
    /// gate but never connects it). approve, when given, has the last word on
    /// whether a call may run; without it, as in headless mode, nobody is asked.
    /// </summary>
    public static BatchConfig NewBatch(IReadOnlyList<IAgentTool> tools, CredentialStore credentials, BeforeToolCallFunc? approve = null, Func<SecretRegistry, HookDispatcher?>? hooks = null)
    {
        var registry = new ToolRegistry();
        foreach (var tool in tools)
        {
            registry.Register(tool);
        }
        var gate = new SandboxGate { Secrets = SecretsOf(credentials) };
        var user = hooks?.Invoke(gate.Secrets);
        return new BatchConfig
        {
            Executor = new ToolExecutorConfig
            {
                Registry = registry,
                // The gate first: there is no point in asking about a call it blocks.
                BeforeToolCall = approve is null ? gate.BeforeToolCallAsync
                    : async (call, ct) => await gate.BeforeToolCallAsync(call, ct) ?? await approve(call, ct),
                AfterToolCall = gate.AfterToolCallAsync,
                PreToolUse = user is null ? null : user.BeforeAsync,
                PostToolUse = user is null ? null : user.AfterAsync,
            },
        };
    }

    /// <summary>SecretsOf are the keys in credentials, to be hidden wherever they turn up.</summary>
    public static SecretRegistry SecretsOf(CredentialStore credentials)
    {
        var secrets = new SecretRegistry();
        foreach (var (name, value) in credentials.KnownSecrets())
        {
            secrets.Register(name, value);
        }
        return secrets;
    }
}
