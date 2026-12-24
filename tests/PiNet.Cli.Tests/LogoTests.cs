// Tests for the logo. pigo's (banner_test.go) are about rows that pi-net does not show.

using PiNet.Cli.Tui;
using Tuinet;
using Tuinet.Testing;

namespace PiNet.Cli.Tests;

public sealed class LogoTests : IDisposable
{
    private readonly SessionStore _store = new(Directory.CreateTempSubdirectory("pinet-logo-").FullName);

    public void Dispose() => TempFolder.Delete(_store.Directory);

    private (TestTerminal Term, TuiApp App) Screen(int width, bool logo = true, ColorMode color = ColorMode.TrueColor, bool resumed = false, Clipboard? clipboard = null)
    {
        var session = InteractiveSession.Create(_store, "faux", "faux", "system", []);
        if (resumed)
        {
            session.Context.Messages.Add(new UserMessage([new TextContent("before")]));
        }
        var setup = new InteractiveSetup(new ActiveModel("ollama/m"), [], new CredentialStore(getEnvironmentVariable: _ => null), session, new SlashRegistry(),
            new Approvals(new TrustStore(Path.Combine(_store.Directory, "trust.json")), _store.Directory, true), ["a startup notice"]);
        var app = Interactive.NewApp(setup, _ => { }, clipboard, logo);
        return (new TestTerminal(app, width, 14, new TerminalOptions { ColorMode = color }), app);
    }

    private static string[] Rows(TestTerminal term) => [.. term.Text.Split('\n').Select(r => r.TrimEnd())];

    [Fact]
    public void TheLogoStandsBesideTheWelcome()
    {
        var (term, app) = Screen(80);
        using var _ = term;

        var id = Assert.Single(Rows(term), r => r.StartsWith("  █▀█ █ █▄ █ █▀▀ ▀█▀   " + CliApp.Version + " · session ", StringComparison.Ordinal));
        var rows = Rows(term);
        var at = Array.IndexOf(rows, id);
        Assert.Equal("  █▀▀ █ █ ▀█ ██▄  █    /help lists the commands, /exit leaves", rows[at + 1]);
        Assert.Equal("· a startup notice", rows[at + 2]);
        Assert.DoesNotContain("pinet " + CliApp.Version, term.Text); // not twice

        var place = term.FindText("█▀█");
        Color At(int column) => term.Screen[place.X + column, place.Y].Style.Fg;
        Assert.Equal((TuiTheme.Rainbow(0), TuiTheme.Rainbow(1)), (At(0), At(17)));
        Assert.True(Enumerable.Range(0, 18).Where(c => Logo.Lines[0][c] != ' ').Select(At).Distinct().Count() > 10);
        Assert.Empty(app.State.Inputs); // nothing the user typed
    }

    [Fact]
    public void AResumedSessionSaysSoAndStillFits80Columns()
    {
        var (term, _) = Screen(80, resumed: true);
        using var __ = term;

        Assert.Contains("██▄  █    resumed with 1 messages · /help lists the commands", term.Text);
    }

    [Theory]
    [InlineData(50, true)] // no room
    [InlineData(80, false)] // no blocks
    public void ElseTheWelcomeIsText(int width, bool logo)
    {
        var (term, _) = Screen(width, logo);
        using var __ = term;

        Assert.DoesNotContain("█", term.Text);
        Assert.Contains("· pinet " + CliApp.Version + " · session", term.Text);
        Assert.Contains("/exit", term.Text);
    }

    [Fact]
    public void ItComesAndGoesWithTheWidth()
    {
        var (term, _) = Screen(80);
        using var __ = term;

        term.Resize(50, 14);
        Assert.DoesNotContain("█", term.Text);
        term.Resize(80, 14);
        Assert.Contains("█▀█", term.Text);
    }

    [Fact]
    public void ItIsWholeOrNotThere()
    {
        var (term, _) = Screen(80);
        using var __ = term;

        var shown = 0;
        for (var width = 50; width <= 80; width++)
        {
            term.Resize(width, 14);
            if (term.Text.Contains('█'))
            {
                shown++;
                Assert.Matches(@"  █▀█ █ █▄ █ █▀▀ ▀█▀   \S+ · session \d+-\d+-\d{6}\s*\n  █▀▀", term.Text);
            }
        }
        Assert.InRange(shown, 1, 30);
    }

    [Theory]
    [InlineData(0, 0x15AABFu)]
    [InlineData(1, 0xF06595u)]
    [InlineData(2, 0xF06595u)]
    [InlineData(0.5, 0x855CE8u)]
    public void TheRainbowGoesFromEndToEnd(double at, uint color) => Assert.Equal(Color.Hex(color), TuiTheme.Rainbow(at));

    [Theory]
    [InlineData(true, 437, null, true)]
    [InlineData(true, 932, null, false)] // an old Japanese console
    [InlineData(true, 936, null, false)]
    [InlineData(true, 932, "WT_SESSION", true)]
    [InlineData(true, 932, "TERM_PROGRAM", true)] // VS Code
    [InlineData(false, 932, null, true)]
    public void BlocksNeedATerminalWhereTheyAreNarrow(bool windows, int codePage, string? variable, bool shown) =>
        Assert.Equal(shown, Logo.CanShow(name => name == variable ? "x" : null, windows, codePage));
}
