// Which environment variables a program of somebody else may see (#568; Go:
// internal/provider/credenv.go).

using System.Text.RegularExpressions;

namespace PiNet.AgentTool;

/// <summary>
/// ChildEnvironment takes secrets out of what a child process inherits. It is for
/// programs that are not the user's own commands, such as plugins: it takes out too
/// much rather than too little, and what a program needs is given to it by name.
/// (bash inherits everything but the keys of the models, because git, gh and others
/// work with these variables; the user sees each command.)
/// </summary>
public static partial class ChildEnvironment
{
    /// <summary>Clean removes every variable that looks like a secret, and pinet's own settings.</summary>
    public static void Clean(IDictionary<string, string?> environment)
    {
        foreach (var (name, value) in environment.ToList())
        {
            if (IsSecret(name, value))
            {
                environment.Remove(name);
            }
        }
    }

    /// <summary>
    /// IsSecret goes by the name, and also finds a password in an address, as in
    /// DATABASE_URL. (pigo: only the name, and not OPENAI_KEY, GITHUB_PAT or DB_PASS.)
    /// </summary>
    internal static bool IsSecret(string name, string? value) =>
        SecretName().IsMatch(name) || (value is not null && PasswordInAddress().IsMatch(value));

    [GeneratedRegex("^PINET_|PASSWORD|PASSWD|PASSPHRASE|CREDENTIAL|SECRET|TOKEN|PRIVATE_KEY|(_KEY|APIKEY|_AUTH|_PASS|_PAT)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretName();

    [GeneratedRegex(@"://[^/\s:@]*:[^/\s@]+@")]
    private static partial Regex PasswordInAddress();
}
