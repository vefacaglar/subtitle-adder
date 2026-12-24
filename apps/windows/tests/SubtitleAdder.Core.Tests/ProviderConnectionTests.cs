using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SubtitleAdder.Core.Tests;

/// <summary>Where the connection tests of the settings send an API key. All keys are made up.</summary>
public sealed class ProviderConnectionTests : IDisposable
{
    private const string Key = "sk-connection-test-1234";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"subtitle-adder-connection-{Guid.NewGuid():N}");
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolveHost = ExternalLlmState.Shared.ResolveHost;
    private readonly Func<int, CancellationToken, Task<string?>> _scanSubnet = ExternalLlmState.Shared.ScanSubnet;

    public void Dispose()
    {
        ExternalLlmState.Shared.ResolveHost = _resolveHost;
        ExternalLlmState.Shared.ScanSubnet = _scanSubnet;
        foreach (var provider in TranslationProviderManager.Shared.Providers) TranslationProviderManager.Shared.RemoveProvider(provider.Id);
        ExternalLlmState.Shared.Set(enabled: false, url: "", model: "", apiKey: "");
        LanguageState.Shared.Language = UILanguage.Tr;
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private TranslationProviderManager Manager(HttpMessageHandler? handler = null) =>
        new(Path.Combine(_dir, "translation-providers.json"), handler);

    // MARK: - Plain http

    [Theory]
    [InlineData("http://api.example.com/v1")]
    [InlineData("api.example.com/v1")]
    [InlineData("http://8.8.8.8:1234")]
    [InlineData("http://[2001:4860:4860::8888]:1234")]
    [InlineData("http://studio.local:1234")]
    public async Task AKeyIsNotSentOverPlainHttpToTheInternet(string url)
    {
        // A .local name counts by the address it leads to.
        ExternalLlmState.Shared.ResolveHost = (_, _) => Task.FromResult<IPAddress[]>([IPAddress.Parse("8.8.4.4")]);
        using var handler = new RecordingHandler();
        var manager = Manager(handler);

        var (success, message, _) = await manager.TestAndFetchModelsAsync("custom", url, Key);
        Assert.False(success);
        Assert.Equal("API anahtarı şifrelenmemiş bağlantıyla (http) gönderilmez; adresi https:// ile girin.", message);
        LanguageState.Shared.Language = UILanguage.En;
        Assert.Equal("The API key is not sent over an unencrypted (http) connection; enter the address with https://.",
            (await manager.TestAndFetchModelsAsync("custom", url, Key)).Message);
        Assert.Empty(handler.Requests);

        // Without a key there is nothing to protect.
        await manager.TestAndFetchModelsAsync("custom", url, "  ");
        Assert.NotEmpty(handler.Requests);
        Assert.All(handler.Requests, r => Assert.Null(r.Authorization));
    }

    [Theory]
    [InlineData("https://api.example.com/v1")]
    [InlineData("http://192.168.1.50:1234/v1")]
    [InlineData("100.101.102.103:1234")]
    [InlineData("http://nas:1234")]
    public async Task AKeyIsSentOverHttpsAndOnTheLocalNetwork(string url)
    {
        using var handler = new RecordingHandler();
        Assert.True((await Manager(handler).TestAndFetchModelsAsync("custom", url, Key)).Success);
        Assert.Equal($"Bearer {Key}", Assert.Single(handler.Requests).Authorization);
    }

    [Fact]
    public async Task WithAKeyTheSubnetIsNotScannedForALocalName()
    {
        var scans = 0;
        ExternalLlmState.Shared.ResolveHost = (_, _) => throw new SocketException();
        ExternalLlmState.Shared.ScanSubnet = (_, _) =>
        {
            scans++;
            return Task.FromResult<string?>("192.168.1.77");
        };
        using var handler = new RecordingHandler();
        var manager = Manager(handler);

        await manager.TestAndFetchModelsAsync("custom", "http://studio.local:1", Key);
        Assert.Equal("studio.local", Assert.Single(handler.Requests).Host);
        Assert.Equal(0, scans);

        await manager.TestAndFetchModelsAsync("custom", "http://studio.local:1", apiKey: "");
        Assert.Equal(("192.168.1.77", null), handler.Requests.Last());
        Assert.Equal(1, scans);
    }

    [Fact]
    public async Task ARedirectToAnotherHostDropsTheKey()
    {
        using var target = new LoopbackServer("127.0.0.2", _ => LoopbackServer.Ok("""{"data":[{"id":"m"}]}"""));
        using var redirecting = new LoopbackServer("127.0.0.1", _ =>
            $"HTTP/1.1 302 Found\r\nLocation: {target.Url}/v1/models\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");

        var (success, message, _) = await Manager().TestAndFetchModelsAsync("custom", $"{redirecting.Url}/v1", Key);

        Assert.True(success, message);
        Assert.Contains($"Authorization: Bearer {Key}", Assert.Single(redirecting.Requests));
        var redirected = Assert.Single(target.Requests);
        Assert.DoesNotContain("Authorization", redirected, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Key, redirected);
    }

    // MARK: - The LAN server test of the settings

    [Fact]
    public async Task TheLanTestSendsNoKeyOfTheActiveCloudProvider()
    {
        using var server = new LoopbackServer("127.0.0.1", _ => LoopbackServer.Ok("""{"models":[{"name":"gemma4:e4b"}]}"""));
        var cloud = TranslationProviderManager.Shared.AddProvider("openrouter", apiKey: Key, model: "cloud-model");
        var lan = TranslationProviderManager.Shared.AddProvider("lan", baseUrl: "http://192.168.1.50:11434", apiKey: "lan-key-of-another-address", setActive: false);
        var (vm, _, _) = Make.ViewModel();
        using var lifetime = vm;
        TranslationProviderManager.Shared.ApplyToViewModel(vm);
        vm.ExternalLlmUrl = server.Url;
        Assert.Equal(Key, ExternalLlmState.Shared.ActiveApiKey);

        var (success, message) = await vm.TestExternalLlmConnectionAsync();

        Assert.True(success, message);
        Assert.DoesNotContain("Authorization", Assert.Single(server.Requests), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["gemma4:e4b"], vm.ExternalLlmModels);
        // What was found concerns neither the active provider nor the LAN provider with another address.
        TranslationProviderManager.Shared.SyncFromLegacyLanSettings(vm);
        var providers = TranslationProviderManager.Shared.Providers;
        Assert.Empty(providers.Single(p => p.Id == lan.Id).DiscoveredModels);
        Assert.Equal(("http://192.168.1.50:11434", "lan-key-of-another-address"),
            (providers.Single(p => p.Id == lan.Id).BaseUrl, providers.Single(p => p.Id == lan.Id).ApiKey));
        Assert.Empty(providers.Single(p => p.Id == cloud.Id).DiscoveredModels);
        Assert.Equal("cloud-model", providers.Single(p => p.Id == cloud.Id).Model);
    }

    [Fact]
    public async Task TheLanTestSendsTheKeySavedForThatServer()
    {
        using var server = new LoopbackServer("127.0.0.1", _ => LoopbackServer.Ok("""{"models":[{"name":"gemma4:e4b"}]}"""));
        var lan = TranslationProviderManager.Shared.AddProvider("lan", baseUrl: $"{server.Url}/v1", apiKey: "lan-key-1234", setActive: false);
        var (vm, _, _) = Make.ViewModel();
        using var lifetime = vm;
        vm.ExternalLlmUrl = server.Url;

        Assert.True((await vm.TestExternalLlmConnectionAsync()).Success);

        Assert.Contains("Authorization: Bearer lan-key-1234", Assert.Single(server.Requests));
        // As the settings do after every test: the provider with this address gets the models.
        TranslationProviderManager.Shared.SyncFromLegacyLanSettings(vm);
        var provider = TranslationProviderManager.Shared.Providers.Single(p => p.Id == lan.Id);
        Assert.Equal(["gemma4:e4b"], provider.DiscoveredModels);
        Assert.Equal(($"{server.Url}/v1", "lan-key-1234"), (provider.BaseUrl, provider.ApiKey));
    }

    [Fact]
    public async Task TheLanTestRefusesToSendItsKeyToTheInternetInTheClear()
    {
        TranslationProviderManager.Shared.AddProvider("lan", baseUrl: "http://api.example.com", apiKey: "lan-key-1234", setActive: false);
        var (vm, _, _) = Make.ViewModel();
        using var lifetime = vm;
        vm.ExternalLlmUrl = "http://api.example.com/v1";

        var (success, message) = await vm.TestExternalLlmConnectionAsync();

        Assert.False(success);
        Assert.Equal("API anahtarı şifrelenmemiş bağlantıyla (http) gönderilmez; adresi https:// ile girin.", message);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public ConcurrentQueue<(string Host, string? Authorization)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Enqueue((request.RequestUri!.Host, request.Headers.Authorization?.ToString()));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"data":[{"id":"m"}]}""") });
        }
    }

    /// <summary>A real HTTP server on a loopback address: it records each request head and answers with a fixed response.</summary>
    private sealed class LoopbackServer : IDisposable
    {
        private readonly TcpListener _listener;

        public LoopbackServer(string address, Func<string, string> respond)
        {
            _listener = new TcpListener(IPAddress.Parse(address), 0);
            _listener.Start();
            Url = $"http://{_listener.LocalEndpoint}";
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    using var client = await _listener.AcceptTcpClientAsync();
                    await using var stream = client.GetStream();
                    var head = new StringBuilder();
                    var buffer = new byte[4096];
                    while (!head.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                    {
                        var count = await stream.ReadAsync(buffer);
                        if (count == 0) break;
                        head.Append(Encoding.ASCII.GetString(buffer, 0, count));
                    }
                    Requests.Enqueue(head.ToString());
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(respond(head.ToString())));
                }
            });
        }

        public string Url { get; }

        public ConcurrentQueue<string> Requests { get; } = [];

        public static string Ok(string json) =>
            $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(json)}\r\nConnection: close\r\n\r\n{json}";

        public void Dispose() => _listener.Stop();
    }
}
