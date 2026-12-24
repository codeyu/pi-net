// Tests for images in a prompt (Go: imageref_test.go) and for pasting them.

using System.Buffers.Binary;
using System.IO.Compression;
using PiNet.AgentCore;
using PiNet.AgentTool;
using PiNet.Cli.Tui;
using PiNet.Provider;
using PiNet.Runtime;

using Tuinet;
using Tuinet.Testing;
using static PiNet.Runtime.Tests.Faux;

namespace PiNet.Cli.Tests;

public sealed class PromptImagesTests : IDisposable
{
    private static readonly byte[] Png = [0x89, (byte)'P', (byte)'N', (byte)'G', 1];
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 2];

    private readonly string _dir = Directory.CreateTempSubdirectory("pinet-images-test-").FullName;

    public PromptImagesTests()
    {
        File.WriteAllBytes(Path.Combine(_dir, "a.png"), Png);
        File.WriteAllBytes(Path.Combine(_dir, "my photo.png"), Jpeg); // not what it is called
        File.WriteAllText(Path.Combine(_dir, "text.png"), "hello");
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    // Load shows the content: text as it is, an image as <type>.
    private string Load(string text, string? typed = null, Func<byte[]?>? clipboard = null)
    {
        var prompt = new PromptImages(_dir, clipboard: clipboard).Load(text, typed ?? text);
        Assert.Equal(text, prompt.Text);
        return string.Concat(prompt.Content.Select(c => c is ImageContent image ? $"<{image.MimeType}>" : ((TextContent)c).Text));
    }

    [Theory]
    [InlineData("no image", "no image")]
    [InlineData("see @image:a.png now", "see @image:a.png<image/png> now")]
    [InlineData("see @image:a.png, please", "see @image:a.png<image/png>, please")]
    [InlineData("看@image:a.png这张图", "看@image:a.png<image/png>这张图")]
    [InlineData("@image:\"my photo.png\"", "@image:\"my photo.png\"<image/jpeg>")]
    [InlineData("![x](my photo.png) and @image:a.png", "![x](my photo.png)<image/jpeg> and @image:a.png<image/png>")]
    [InlineData("@image:a.png or @image:a.png", "@image:a.png<image/png> or @image:a.png")]
    [InlineData("![badge](https://x.example/b.svg) ![gone](gone.png)", "![badge](https://x.example/b.svg) ![gone](gone.png)")]
    public void AReferenceSendsTheImageAndStays(string text, string expected) => Assert.Equal(expected, Load(text));

    [Fact]
    public void AFullPathAndTheClipboardWork()
    {
        var path = Path.Combine(_dir, "a.png");
        Assert.Equal($"@image:\"{path}\"<image/png>", Load($"@image:\"{path}\""));
        Assert.Equal("@image:clipboard<image/png> 是什么", Load("@image:clipboard 是什么", clipboard: () => Png));
        Assert.Contains("no image on the clipboard", Assert.Throws<ArgumentException>(() => Load("@image:clipboard", clipboard: () => null)).Message);
    }

    [Theory]
    [InlineData("@image:gone.png", "gone.png")]
    [InlineData("@image:text.png", "not a PNG, JPEG, GIF or WebP")]
    [InlineData("@image:\".\"", "image not read")]
    [InlineData("![x](text.png)", "not a PNG")]
    public void AnImageThatCannotBeSentIsAnError(string text, string why) => Assert.Contains(why, Assert.Throws<ArgumentException>(() => Load(text)).Message);

    [Fact]
    public void AnImageHasALimit()
    {
        var path = Path.Combine(_dir, "big.png");
        File.WriteAllBytes(path, [.. Png, .. new byte[PromptImages.MaxBytes - Png.Length]]);
        Assert.Contains("<image/png>", Load("@image:big.png"));
        File.WriteAllBytes(path, [.. Png, .. new byte[PromptImages.MaxBytes]]);
        Assert.Contains("make it smaller", Assert.Throws<ArgumentException>(() => Load("@image:big.png")).Message);
        Assert.Contains("make it smaller", Assert.Throws<ArgumentException>(() => Load("@image:clipboard", clipboard: () => File.ReadAllBytes(path))).Message);
    }

    [Fact]
    public void OnlyWhatWasTypedLoadsImages()
    {
        Assert.Equal("Write @image:gone.png", Load("Write @image:gone.png", "/help-images"));
        Assert.Equal("Review: @image:a.png<image/png>", Load("Review: @image:a.png", "/review @image:a.png"));
        Assert.Equal("Review it.<image/png>", Load("Review it.", "/review @image:a.png"));
    }

    [Theory]
    [InlineData("GIF89a", "image/gif")]
    [InlineData("RIFF....WEBPVP8 ", "image/webp")]
    [InlineData("RIFF....WAVE", null)]
    [InlineData("RIFF", null)]
    [InlineData("", null)]
    public void TheKindIsReadFromTheFile(string data, string? expected) => Assert.Equal(expected, PromptImages.MimeType(System.Text.Encoding.Latin1.GetBytes(data)));

    // --- a model that cannot see --------------------------------------------------

    private sealed class Lists(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage { Content = new StringContent(json) });
    }

    private async Task<InteractiveSetup> Setup(FauxProvider provider)
    {
        var credentials = new CredentialStore(getEnvironmentVariable: name => name == "OPENROUTER_API_KEY" ? "fake" : null);
        var active = new ActiveModel("blind", "openrouter", provider)
        {
            FixedWindow = 8000,
            Directory = new ModelDirectory(credentials, new Dictionary<string, ProviderSettings>(),
                new HttpClient(new Lists("""{"data":[{"id":"blind","architecture":{"input_modalities":["text"]}}]}"""))),
        };
        await active.LoadAsync();
        var session = InteractiveSession.Create(new SessionStore(Path.Combine(_dir, "sessions")), "blind", "openrouter", "system", []);
        return new InteractiveSetup(active, [], credentials, session, new SlashRegistry(), new Approvals(new TrustStore(Path.Combine(_dir, "trust.json")), _dir, true), [], _dir);
    }

    [Fact]
    public async Task AModelThatCannotSeeGetsNoImage()
    {
        var provider = new FauxProvider(TextTurn("ok"));
        var setup = await Setup(provider);

        var line = UserLine.Read("@image:a.png", null, setup.Images);
        Assert.Equal(UserLineKind.Notice, line.Kind);
        Assert.Contains("blind cannot see images", line.Text);
        Assert.Equal(UserLineKind.Prompt, UserLine.Read("no image", null, setup.Images).Kind);

        // One from before /model stays in the conversation, but is not sent.
        setup.Session.Context.Messages.Add(new UserMessage([new TextContent("look"), new ImageContent("QUJD", "image/png")]));
        Assert.Null(await Conversation.NewRunFn(setup)("go on", () => []).DrainAsync(_ => { }));

        Assert.Equal("look[an image that you cannot see]", ((UserMessage)provider.RequestAt(0).Context.Messages[0]).Content.ContentToText());
        Assert.IsType<ImageContent>(((UserMessage)setup.Session.Context.Messages[0]).Content[1]);
    }

    // --- the front ends -----------------------------------------------------------

    [Fact]
    public async Task TheReplSendsTheImage()
    {
        var provider = new FauxProvider(TextTurn("a cat"));
        var setup = await Setup(provider) with { Cwd = _dir };
        var active = new ActiveModel("faux", "faux", provider) { FixedWindow = 8000 };
        setup = setup with { Active = active };
        var output = new StringWriter();

        await new Repl(setup, Conversation.NewRunFn(setup), new StringReader("@image:gone.png\nsee @image:a.png\n"), output).RunAsync();

        Assert.Contains("not sent: image not read", output.ToString());
        Assert.Equal(1, provider.CallCount);
        var sent = (UserMessage)provider.RequestAt(0).Context.Messages[0];
        Assert.Equal(new ImageContent(Convert.ToBase64String(Png), "image/png"), sent.Content[1]);
    }

    [Fact]
    public async Task AnImageCanBeSentDuringARun()
    {
        var setup = await Setup(new FauxProvider(ToolCallTurn("c1", "todo", """{"todos":[]}"""), TextTurn("ok"), TextTurn("ok")));
        var waiting = new Queue<Prompt>([new PromptImages(_dir).Load("@image:a.png", "@image:a.png")]);

        await Conversation.NewRunFn(setup)("hi", () => waiting.TryDequeue(out var next) ? [next] : []).DrainAsync(_ => { });

        Assert.Single(setup.Session.Context.Messages.OfType<UserMessage>().SelectMany(m => m.Content).OfType<ImageContent>());
    }

    [Fact]
    public async Task DashPNeedsTheImage()
    {
        async Task<(int, string)> Run(string prompt)
        {
            var error = new StringWriter();
            var code = await CliApp.RunAsync(["--model", "ollama/x", "--base-url", "http://127.0.0.1:1", "--no-session", "-p", prompt], new StringWriter(), error, _dir,
                new CredentialStore(getEnvironmentVariable: _ => null), home: _dir, skills: _dir, getEnv: _ => null);
            return (code, error.ToString());
        }
        var (code, text) = await Run("@image:gone.png");
        Assert.Equal(CliApp.ExitFailure, code);
        Assert.Contains("pinet: image not read", text);
    }

    // --- pasting ------------------------------------------------------------------

    private sealed class Screen : IDisposable
    {
        public List<Prompt> Prompts { get; } = [];

        public TuiApp App { get; }

        public TestTerminal Terminal { get; }

        public Screen(string dir, Func<string?> text, Func<byte[]?>? image)
        {
            App = new TuiApp((prompt, _) =>
            {
                Prompts.Add(prompt!);
                var stream = new EventStream<AgentEvent, IReadOnlyList<Message>>(0);
                stream.SetResult([]);
                stream.Close();
                return new StartedRun(stream, new CancellationTokenSource(), () => { });
            }, _ => { }, clipboard: new Clipboard(_ => true, text, image), images: new PromptImages(dir));
            Terminal = new TestTerminal(App, 60, 12, Interactive.TerminalOptions);
        }

        public void Dispose()
        {
            Terminal.Dispose();
            App.Dispose();
        }
    }

    [Theory]
    [InlineData(Modifiers.Ctrl)]
    [InlineData(Modifiers.Alt)]
    public void APastedImageIsSentAndItsFileDeleted(Modifiers modifier)
    {
        var screen = new Screen(_dir, () => "", () => Png);
        screen.Terminal.Press("what is ").Press('v', modifier);
        Assert.Contains("what is [Image #1]", screen.Terminal.Text);

        screen.Terminal.Press(" ?\n");

        var prompt = Assert.Single(screen.Prompts);
        Assert.Equal(new ImageContent(Convert.ToBase64String(Png), "image/png"), prompt.Content[1]);
        var file = prompt.Text.Split('"')[1];
        Assert.True(File.Exists(file)); // the history can send it again
        screen.Dispose();
        Assert.False(Directory.Exists(Path.GetDirectoryName(file)));
    }

    [Fact]
    public void AnEmptyPasteIsThatOfAnImage()
    {
        using var screen = new Screen(_dir, () => "", () => Png);
        screen.Terminal.Paste("");
        Assert.Contains("[Image #1]", screen.Terminal.Text);
    }

    [Fact]
    public void APlaceholderIsDeletedWhole()
    {
        using var screen = new Screen(_dir, () => "", () => Png);
        screen.Terminal.Press("a ").Press('v', Modifiers.Ctrl).Key(KeyCode.Backspace, Modifiers.None).Press("b\n");
        Assert.Equal("a b", Assert.Single(screen.Prompts).Text);
    }

    [Fact]
    public void TextIsPastedBeforeAnImage()
    {
        using var screen = new Screen(_dir, () => "words", () => Png); // a word processor puts both there
        screen.Terminal.Press('v', Modifiers.Ctrl).Press("\n");
        Assert.Equal("words", Assert.Single(screen.Prompts).Text);
    }

    [Fact]
    public void AnImageThatCannotBeSentStartsNothing()
    {
        using var screen = new Screen(_dir, () => null, null);
        screen.Terminal.Press("@image:gone.png\n");
        Assert.Empty(screen.Prompts);
        Assert.False(screen.App.State.Running);
        Assert.Contains("not sent: image not read", screen.Terminal.Text);
    }

    // --- the bitmap of the Windows clipboard ----------------------------------------

    // Bitmap has two rows of three pixels: red, green, blue; black, white, (1,2,3).
    private static byte[] Bitmap(int bits, bool topDown = false, bool masks = false, int header = 40)
    {
        (byte R, byte G, byte B)[][] rows = [[(255, 0, 0), (0, 255, 0), (0, 0, 255)], [(0, 0, 0), (255, 255, 255), (1, 2, 3)]];
        var bytes = new List<byte>(new byte[Math.Max(header, 40)]);
        var head = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(head, header);
        BinaryPrimitives.WriteInt32LittleEndian(head[4..], 3);
        BinaryPrimitives.WriteInt32LittleEndian(head[8..], topDown ? -2 : 2);
        BinaryPrimitives.WriteInt16LittleEndian(head[14..], (short)bits);
        BinaryPrimitives.WriteInt32LittleEndian(head[16..], masks ? 3 : 0);
        if (masks)
        {
            byte[] mask = [0, 0, 0xFF, 0, 0, 0xFF, 0, 0, 0xFF, 0, 0, 0];
            if (header == 40)
            {
                bytes.AddRange(mask);
            }
            else
            {
                mask.CopyTo(head[40..]);
            }
        }
        foreach (var row in topDown ? rows : rows.Reverse())
        {
            foreach (var (r, g, b) in row)
            {
                bytes.AddRange(bits == 32 ? [b, g, r, 0] : [b, g, r]);
            }
            while (bytes.Count % 4 != 0)
            {
                bytes.Add(0xEE);
            }
        }
        return [.. bytes];
    }

    [Theory]
    [InlineData(24, false, false, 40)]
    [InlineData(32, false, false, 40)]
    [InlineData(32, true, false, 40)]
    [InlineData(32, false, true, 40)]
    [InlineData(32, false, true, 124)]
    public void ABitmapBecomesAPng(int bits, bool topDown, bool masks, int header)
    {
        var png = BitmapPng.Convert(Bitmap(bits, topDown, masks, header))!;

        Assert.Equal("image/png", PromptImages.MimeType(png));
        var (at, zip) = (8, new MemoryStream());
        var names = new List<string>();
        while (at < png.Length)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(at));
            names.Add(System.Text.Encoding.ASCII.GetString(png, at + 4, 4));
            if (names[^1] == "IHDR")
            {
                Assert.Equal([0, 0, 0, 3, 0, 0, 0, 2, 8, 2, 0, 0, 0], png[(at + 8)..(at + 21)]);
            }
            if (names[^1] == "IDAT")
            {
                zip.Write(png, at + 8, length);
            }
            if (names[^1] == "IEND")
            {
                Assert.Equal(0xAE426082, BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(at + 8))); // known from every PNG
            }
            at += length + 12;
        }
        Assert.Equal(["IHDR", "IDAT", "IEND"], names);
        zip.Position = 0;
        var data = new MemoryStream();
        new ZLibStream(zip, CompressionMode.Decompress).CopyTo(data);
        // The second row is the difference to the first.
        Assert.Equal([2, 255, 0, 0, 0, 255, 0, 0, 0, 255, 2, 1, 0, 0, 255, 0, 255, 1, 2, 4], data.ToArray());
    }

    [Fact]
    public void OtherBitmapsAreNotGuessedAt()
    {
        Assert.Null(BitmapPng.Convert([]));
        Assert.Null(BitmapPng.Convert(Bitmap(8)));
        Assert.Null(BitmapPng.Convert(Bitmap(32)[..^1]));
        var odd = Bitmap(32, masks: true);
        odd[40] = 0xFF;
        Assert.Null(BitmapPng.Convert(odd));
    }
}
