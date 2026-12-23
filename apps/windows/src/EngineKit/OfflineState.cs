namespace SubtitleAdder.EngineKit;

/// <summary>
/// Process-wide strict offline switch, passed to the engine as <c>SUBTITLE_ENGINE_OFFLINE</c> on every launch (like the
/// UI language). When on, the engine never uses the network, not even to download a missing model. On by default.
/// </summary>
public sealed class OfflineState
{
    public static OfflineState Shared { get; } = new();

    private volatile bool _enabled = true;

    public bool Enabled
    {
        get => _enabled;
        set => _enabled = value;
    }
}

/// <summary>What one <c>translate</c> launch gets: the address (a <c>.local</c> name already resolved), model and key.</summary>
internal sealed record ExternalLlmTarget(string Url, string Model, string ApiKey, bool ApiKeyUnreadable)
{
    public override string ToString() => $"{Url} {Model}";
}

/// <summary>
/// Process-wide external LLM server settings (LAN server or cloud provider), passed to the engine as
/// <c>SUBTITLE_ENGINE_EXTERNAL_LLM_*</c> on each <c>translate</c> launch when enabled. The key belongs to the address it
/// was set with: another address drops it, so one provider's key never reaches another server.
/// </summary>
public sealed class ExternalLlmState
{
    public static ExternalLlmState Shared { get; } = new();

    private sealed record Settings(bool Enabled, string Url, string Model, string ApiKey, bool ApiKeyUnreadable);

    private readonly Lock _lock = new();
    private volatile Settings _settings = new(false, "", "", "", false);
    private volatile string? _cachedResolvedHostIp;

    public bool Enabled
    {
        get => _settings.Enabled;
        set
        {
            lock (_lock) _settings = _settings with { Enabled = value };
        }
    }

    /// <summary>Setting a different address forgets the key and the last found LAN address.</summary>
    public string Url
    {
        get => _settings.Url;
        set
        {
            var next = value ?? "";
            lock (_lock)
            {
                if (_settings.Url == next) return;
                _cachedResolvedHostIp = null;
                _settings = _settings with { Url = next, ApiKey = "", ApiKeyUnreadable = false };
            }
        }
    }

    public string Model
    {
        get => _settings.Model;
        set
        {
            lock (_lock) _settings = _settings with { Model = value ?? "" };
        }
    }

    public string ApiKey
    {
        get => _settings.ApiKey;
        set
        {
            lock (_lock) _settings = _settings with { ApiKey = value ?? "", ApiKeyUnreadable = false };
        }
    }

    public string? ActiveUrl => _settings is { Enabled: true } s && !string.IsNullOrWhiteSpace(s.Url) ? s.Url.Trim() : null;

    public string? ActiveModel => _settings is { Enabled: true } s && !string.IsNullOrWhiteSpace(s.Model) ? s.Model.Trim() : null;

    public string? ActiveApiKey => _settings is { Enabled: true } s && !string.IsNullOrWhiteSpace(s.ApiKey) ? s.ApiKey.Trim() : null;

    /// <summary>
    /// Replaces everything in one step, so a launch never sees one server's address with another one's key.
    /// <paramref name="apiKeyUnreadable"/>: the server needs a key and the stored one could not be read.
    /// </summary>
    public void Set(bool enabled, string url, string model, string apiKey, bool apiKeyUnreadable = false)
    {
        lock (_lock)
        {
            if (_settings.Url != url) _cachedResolvedHostIp = null;
            _settings = new Settings(enabled, url, model, apiKey, apiKeyUnreadable);
        }
    }

    /// <summary>The active server for a <c>translate</c> launch, read once; <c>null</c> when none is active.</summary>
    internal ExternalLlmTarget? ResolveForLaunch()
    {
        var s = _settings;
        if (!s.Enabled || string.IsNullOrWhiteSpace(s.Url)) return null;
        var url = s.Url.Trim();
        var key = s.ApiKey.Trim();
        var candidate = url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                        url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? url
            : "http://" + url;
        if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri) &&
            ResolveLocalHostAsync(uri, hasKey: key.Length > 0).GetAwaiter().GetResult() is { } ip)
        {
            url = ExternalLlmAddress.WithHost(uri, ip);
        }
        return new ExternalLlmTarget(url, s.Model.Trim(), key, s.ApiKeyUnreadable);
    }

    /// <summary>Name resolution and the subnet scan; replaceable by tests.</summary>
    internal Func<string, CancellationToken, Task<System.Net.IPAddress[]>> ResolveHost { get; set; } =
        System.Net.Dns.GetHostAddressesAsync;

    internal Func<int, CancellationToken, Task<string?>> ScanSubnet { get; set; } = ScanSubnetAsync;

    /// <summary>
    /// Current IPv4 address of a <c>.local</c> mDNS host (e.g. <c>mac-studio.local</c>), so that DHCP changes never break
    /// the saved address; <c>null</c> for any other host or when nothing was found. When the resolver fails (mesh routers
    /// like TP-Link Deco block mDNS) the last found address and a scan of the local subnet are tried, but never with
    /// <paramref name="hasKey"/>: whichever host answers on the port is unverified and must not receive an API key.
    /// </summary>
    public async Task<string?> ResolveLocalHostAsync(Uri uri, bool hasKey, CancellationToken cancellationToken = default)
    {
        if (!uri.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            var addresses = await ResolveHost(uri.Host, cancellationToken).ConfigureAwait(false);
            if (addresses.FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) is { } ipv4)
                return _cachedResolvedHostIp = ipv4.ToString();
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
        }
        if (hasKey) return null;

        var port = uri.IsDefaultPort ? 11434 : uri.Port;
        if (_cachedResolvedHostIp is { Length: > 0 } cached && CanConnectTcp(cached, port, 250)) return cached;
        if (await ScanSubnet(port, cancellationToken).ConfigureAwait(false) is not { } found) return null;
        return _cachedResolvedHostIp = found;
    }

    private static async Task<string?> ScanSubnetAsync(int port, CancellationToken cancellationToken)
    {
        var localIp = GetLocalLanIpv4();
        if (localIp is null) return null;
        var lastDot = localIp.LastIndexOf('.');
        if (lastDot <= 0) return null;
        var prefix = localIp[..(lastDot + 1)];

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromMilliseconds(900));
        var token = cts.Token;

        var tasks = new List<Task<string?>>(254);
        for (var i = 1; i <= 254; i++)
        {
            var ip = prefix + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (ip == localIp) continue;
            tasks.Add(ProbeTcpAsync(ip, port, token));
        }

        while (tasks.Count > 0 && !token.IsCancellationRequested)
        {
            var finished = await Task.WhenAny(tasks).ConfigureAwait(false);
            tasks.Remove(finished);
            var winner = await finished.ConfigureAwait(false);
            if (winner is not null)
            {
                await cts.CancelAsync().ConfigureAwait(false);
                return winner;
            }
        }
        return null;
    }

    private static async Task<string?> ProbeTcpAsync(string ip, int port, CancellationToken token)
    {
        try
        {
            using var client = new System.Net.Sockets.TcpClient();
            await client.ConnectAsync(ip, port, token).ConfigureAwait(false);
            return ip;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool CanConnectTcp(string ip, int port, int timeoutMs)
    {
        try
        {
            using var client = new System.Net.Sockets.TcpClient();
            var task = client.ConnectAsync(ip, port);
            return task.Wait(timeoutMs) && client.Connected;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string? GetLocalLanIpv4()
    {
        try
        {
            using var socket = new System.Net.Sockets.Socket(
                System.Net.Sockets.AddressFamily.InterNetwork,
                System.Net.Sockets.SocketType.Dgram,
                System.Net.Sockets.ProtocolType.Udp);
            socket.Connect("8.8.8.8", 80);
            return (socket.LocalEndPoint as System.Net.IPEndPoint)?.Address.ToString();
        }
        catch (Exception)
        {
            return null;
        }
    }
}
