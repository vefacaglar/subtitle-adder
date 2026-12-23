using System.Net;

namespace SubtitleAdder.EngineKit.Tests;

/// <summary>These tests change the process-wide <see cref="ExternalLlmState.Shared"/>, which every launch reads.</summary>
[CollectionDefinition(nameof(ExternalLlmTests), DisableParallelization = true)]
public sealed class ExternalLlmTestsCollection;

/// <summary>Where the external server's address and API key go, and where they never go.</summary>
[Collection(nameof(ExternalLlmTests))]
public sealed class ExternalLlmTests : IDisposable
{
    private const string KeyVariable = "SUBTITLE_ENGINE_EXTERNAL_LLM_API_KEY";
    private const string Cloud = "https://opencode.ai/zen/go/v1";

    private static readonly Sentence[] Sample = [new(1, 0, 1, "A")];

    public void Dispose()
    {
        ExternalLlmState.Shared.Set(enabled: false, url: "", model: "", apiKey: "");
        Environment.SetEnvironmentVariable(KeyVariable, null);
    }

    /// <summary>Reports the server variables it received as its error message.</summary>
    private static EngineClient EchoEngine() => Fake.Engine("""
        drain
        out {"event": "error", "message": "${SUBTITLE_ENGINE_EXTERNAL_LLM_URL}|${SUBTITLE_ENGINE_EXTERNAL_LLM_MODEL}|${SUBTITLE_ENGINE_EXTERNAL_LLM_API_KEY}"}
        exit 1
        """, UILanguage.En);

    private static async Task<string> Received(Func<EngineClient, Task> run) =>
        (await Assert.ThrowsAsync<EngineException>(() => run(EchoEngine()))).Message;

    [Fact]
    public async Task TranslateGetsTheActiveServerAndItsKey()
    {
        ExternalLlmState.Shared.Set(enabled: true, Cloud, "glm-5", " sk-test-1234 ");
        Assert.Equal($"{Cloud}|glm-5|sk-test-1234", await Received(e => Fake.Drain(e.Translate(Sample, "en"))));

        Environment.SetEnvironmentVariable(KeyVariable, "inherited");
        ExternalLlmState.Shared.ApiKey = "   ";
        Assert.Equal($"{Cloud}|glm-5|", await Received(e => Fake.Drain(e.Translate(Sample, "en"))));

        ExternalLlmState.Shared.ApiKey = "sk-test-1234";
        ExternalLlmState.Shared.Enabled = false;
        Assert.Equal("||", await Received(e => Fake.Drain(e.Translate(Sample, "en"))));
    }

    [Fact]
    public async Task NoOtherCommandGetsTheServerOrTheKey()
    {
        ExternalLlmState.Shared.Set(enabled: true, Cloud, "glm-5", "sk-test-1234");
        Environment.SetEnvironmentVariable(KeyVariable, "inherited");
        Assert.Equal("||", await Received(e => Fake.Drain(e.Transcribe(@"C:\v.mp4", Path.GetTempPath()))));
        Assert.Equal("||", await Received(e => Fake.Drain(e.ExtractAudio(@"C:\v.mp4", Path.GetTempPath()))));
        Assert.Equal("||", await Received(e => e.ModelsAsync()));
        Assert.Equal("||", await Received(e => e.DeleteModelAsync("small")));
        var render = Fake.Engine($"drain\nout <${{{KeyVariable}}}>", UILanguage.En);
        Assert.Equal("<>", (await render.RenderAsync(Sample, SubtitleFormat.Srt)).Trim());
    }

    [Fact]
    public async Task AKeyThatCannotBeReadStopsTheTranslationWithAClearMessage()
    {
        ExternalLlmState.Shared.Set(enabled: true, Cloud, "glm-5", apiKey: "", apiKeyUnreadable: true);
        Assert.Equal("Couldn’t read the saved API key. Enter it again in Settings and retry.",
            await Received(e => Fake.Drain(e.Translate(Sample, "en"))));
        // Other commands need no key.
        Assert.Equal("||", await Received(e => e.ModelsAsync()));
    }

    [Fact]
    public void AnotherAddressForgetsTheKey()
    {
        var state = new ExternalLlmState();
        state.Set(enabled: true, Cloud, "glm-5", "sk-test-1234");
        state.Model = "other";
        state.Url = Cloud;
        Assert.Equal("sk-test-1234", state.ActiveApiKey);
        state.Url = "http://192.168.1.50:11434";
        Assert.Null(state.ActiveApiKey);
        Assert.Equal("other", state.ActiveModel);
    }

    [Fact]
    public void AnAddressFoundByTheScanNeverComesWithAKey()
    {
        var scans = 0;
        var state = new ExternalLlmState
        {
            ResolveHost = (_, _) => throw new System.Net.Sockets.SocketException(),
            ScanSubnet = (_, _) => Task.FromResult<string?>($"192.0.2.{++scans}"),
        };
        state.Set(enabled: true, "http://studio.local:1234/v1", "m", apiKey: "");
        Assert.Equal("http://192.0.2.1:1234/v1", state.ResolveForLaunch()!.Url);

        // The found address is remembered, but not for a request with a key.
        state.ApiKey = "sk-test-1234";
        var target = state.ResolveForLaunch()!;
        Assert.Equal("http://studio.local:1234/v1", target.Url);
        Assert.Equal("sk-test-1234", target.ApiKey);
        Assert.Equal(1, scans);
    }

    [Fact]
    public void ALocalNameTheResolverKnowsIsReplacedWithOrWithoutAKey()
    {
        var state = new ExternalLlmState
        {
            ResolveHost = (host, _) => Task.FromResult<IPAddress[]>(
                host == "studio.local" ? [IPAddress.IPv6Loopback, IPAddress.Parse("192.168.1.9")] : throw new InvalidOperationException(host)),
            ScanSubnet = (_, _) => throw new InvalidOperationException("no scan"),
        };
        state.Set(enabled: true, "studio.local:1234", "m", "sk-test-1234");
        Assert.Equal("http://192.168.1.9:1234", state.ResolveForLaunch()!.Url);
        state.Set(enabled: true, "https://api.example.com/v1", "m", "sk-test-1234");
        Assert.Equal("https://api.example.com/v1", state.ResolveForLaunch()!.Url);
        state.Set(enabled: false, "studio.local:1234", "m", "sk-test-1234");
        Assert.Null(state.ResolveForLaunch());
    }

    /// <summary>The same cases as the engine's rule (<c>is_local_network_host</c> in translate.py).</summary>
    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("127.1", true)]
    [InlineData("2130706433", true)]
    [InlineData("10.1.2.3", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.31.255.255", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("192.168.1.50", true)]
    [InlineData("192.169.1.50", false)]
    [InlineData("100.64.0.1", true)]
    [InlineData("100.128.0.1", false)]
    [InlineData("169.254.1.1", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("::1", true)]
    [InlineData("[::1]", true)]
    [InlineData("fd12::1", true)]
    [InlineData("fe80::1%12", true)]
    [InlineData("::ffff:192.168.1.1", true)]
    [InlineData("::ffff:8.8.8.8", false)]
    [InlineData("2001:4860:4860::8888", false)]
    [InlineData("localhost", true)]
    [InlineData("LocalHost.", true)]
    [InlineData("api.localhost", true)]
    [InlineData("Mac-Studio.local", true)]
    [InlineData("nas", true)]
    [InlineData("nas.lan", false)]
    [InlineData("local", true)]
    [InlineData("notlocal.example.com", false)]
    [InlineData("192.168.1.50.example.com", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void LocalNetworkHosts(string? host, bool local) => Assert.Equal(local, ExternalLlmAddress.IsLocalNetworkHost(host));

    [Theory]
    [InlineData("https://api.example.com/v1", true)]
    [InlineData("http://192.168.1.50:1234/v1", true)]
    [InlineData("http://nas:1234", true)]
    [InlineData("http://[fd12::1]:1234", true)]
    [InlineData("http://api.example.com/v1", false)]
    [InlineData("HTTP://8.8.8.8/v1", false)]
    [InlineData("http://192.168.1.50@api.example.com/v1", false)]
    [InlineData("http://example。com/v1", false)]
    [InlineData("ftp://192.168.1.50/", false)]
    [InlineData("not an address", false)]
    public void KeysTravelOnlyOverHttpsOrTheLocalNetwork(string url, bool allowed) =>
        Assert.Equal(allowed, ExternalLlmAddress.KeyTransportAllowed(url));
}
