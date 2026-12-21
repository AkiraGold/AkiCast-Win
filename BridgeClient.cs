using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AkiCastWin;

public sealed class BridgeInfo
{
    public const ushort DefaultPort = 7411;
    public const string DefaultName = "AkiCast Bridge";

    public string Name { get; set; } = "";
    public string Host { get; set; } = "";
    public ushort Port { get; set; } = DefaultPort;
    public string Endpoint => $"http://{Host}:{Port}";
}

public sealed class BridgeSourceInfo
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("label")] public string Label { get; set; } = "";
}

public sealed partial class BridgeSourceEntry : CommunityToolkit.Mvvm.ComponentModel.ObservableObject
{
    private bool _enabled = true;
    public bool Enabled
    {
        get => _enabled;
        set => SetProperty(ref _enabled, value);
    }

    private double _gainPercent = 100;
    public double GainPercent
    {
        get => _gainPercent;
        set
        {
            if (SetProperty(ref _gainPercent, Math.Clamp(value, 0, 100)))
                OnPropertyChanged(nameof(GainText));
        }
    }

    public string GainText => $"{(int)Math.Round(_gainPercent)}%";

    private SourceOption? _selectedOption;
    public SourceOption? SelectedOption
    {
        get => _selectedOption;
        set
        {
            if (value is null) return; // a reused list row clears its menu before filling it; that is no choice
            if (SetProperty(ref _selectedOption, value)) SourceId = value.Id;
        }
    }

    private string _sourceId = "";
    public string SourceId
    {
        get => _sourceId;
        set => SetProperty(ref _sourceId, value);
    }

    public System.Collections.ObjectModel.ObservableCollection<SourceOption> PickerItems { get; } = new();

    /* Input this entry stands for on the Bridge; differs from SourceId until a change has been sent. */
    public string BridgeId { get; set; } = "";
    public bool Changed { get; set; }
    public bool Sending { get; set; }
}

public sealed class BridgeDevice
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("current")] public bool Current { get; set; }

    public string Label => Current ? $"{Name} (this PC)" : Name;
    public string RemoveText => Current ? "Unpair" : "Remove";
}

public sealed class BridgeInputDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("gain")] public int Gain { get; set; } = 100;
    [JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;
}

public sealed class BridgeStatusDto
{
    [JsonPropertyName("phase")] public string Phase { get; set; } = "idle";
    [JsonPropertyName("bridge_name")] public string BridgeName { get; set; } = "";
    [JsonPropertyName("lib_version")] public string LibVersion { get; set; } = "";
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("inputs")] public List<BridgeInputDto> Inputs { get; set; } = new();
    [JsonPropertyName("receiver_name")] public string ReceiverName { get; set; } = "";
    [JsonPropertyName("receiver_host")] public string ReceiverHost { get; set; } = "";
    [JsonPropertyName("receiver_port")] public int ReceiverPort { get; set; }
    [JsonPropertyName("volume")] public int Volume { get; set; }
    [JsonPropertyName("volume_reported")] public int VolumeReported { get; set; } = -1;
    [JsonPropertyName("latency_auto")] public bool LatencyAuto { get; set; }
    [JsonPropertyName("latency_ms")] public int LatencyMs { get; set; }
    [JsonPropertyName("latency_now_ms")] public int LatencyNowMs { get; set; }
    [JsonPropertyName("sample_rate")] public int SampleRate { get; set; }
    [JsonPropertyName("bits")] public int Bits { get; set; }
    [JsonPropertyName("underruns")] public ulong Underruns { get; set; }
    [JsonPropertyName("dropped")] public ulong Dropped { get; set; }
    [JsonPropertyName("queued")] public uint Queued { get; set; }
    [JsonPropertyName("capture_ms")] public uint CaptureMs { get; set; }
    [JsonPropertyName("error")] public string Error { get; set; } = "";
}

public sealed class BridgeClient : IDisposable
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private string? _token;

    public string? Token
    {
        get => _token;
        set
        {
            _token = value;
            _http.DefaultRequestHeaders.Remove("Authorization");
            if (!string.IsNullOrEmpty(_token))
                _http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bearer " + _token);
        }
    }

    public string BaseUrl { get; set; } = "";

    public void Dispose() => _http.Dispose();

    public static async Task<BridgeInfo?> DiscoverAsync(TimeSpan timeout, CancellationToken ct = default,
        BridgeInfo? known = null)
    {
        try
        {
            var viaMdns = await MdnsBrowseAsync(timeout, ct);
            if (viaMdns is not null && await ProbeHttpAsync(viaMdns.Host, viaMdns.Port, ct) is not null)
                return viaMdns;
        }
        catch { }

        if (known is not null && !string.IsNullOrWhiteSpace(known.Host))
        {
            var port = known.Port == 0 ? BridgeInfo.DefaultPort : known.Port;
            var info = await ProbeHttpAsync(known.Host.Trim(), port, ct);
            if (info is not null)
            {
                if (!string.IsNullOrEmpty(known.Name))
                    info.Name = known.Name;
                return info;
            }
        }
        return null;
    }

    public static async Task<BridgeInfo?> ProbeHttpAsync(string host, ushort port, CancellationToken ct = default)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            using var resp = await http.GetAsync($"http://{host}:{port}/v1/health", ct);
            if (!resp.IsSuccessStatusCode) return null;
            return new BridgeInfo { Host = host, Port = port, Name = BridgeInfo.DefaultName };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Trades a pairing code for this PC's own token. Without a code the Bridge answers with where to find
    /// one. Returns an empty string on success, otherwise the Bridge's explanation.</summary>
    public async Task<string> PairAsync(string code)
    {
        var json = JsonSerializer.Serialize(new { code, name = Environment.MachineName });
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync(BaseUrl + "/v1/pair", content);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        if (!resp.IsSuccessStatusCode)
            return doc.RootElement.GetProperty("error").GetString() ?? "The Bridge refused to pair.";
        Token = doc.RootElement.GetProperty("token").GetString();
        return "";
    }

    public async Task<(string code, int expiresSeconds)> NewPairCodeAsync()
    {
        using var resp = await _http.PostAsync(BaseUrl + "/v1/pair/code", null);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return (doc.RootElement.GetProperty("code").GetString() ?? "", doc.RootElement.GetProperty("expires_s").GetInt32());
    }

    public async Task<List<BridgeDevice>> GetDevicesAsync()
    {
        using var resp = await _http.GetAsync(BaseUrl + "/v1/devices");
        resp.EnsureSuccessStatusCode();
        return JsonSerializer.Deserialize<List<BridgeDevice>>(await resp.Content.ReadAsStringAsync()) ?? new();
    }

    public async Task RemoveDeviceAsync(string id)
    {
        using var resp = await _http.DeleteAsync(BaseUrl + $"/v1/devices/{Uri.EscapeDataString(id)}");
        if (resp.StatusCode != HttpStatusCode.NotFound) resp.EnsureSuccessStatusCode();
    }

    /// <summary>Network failures throw, so they are not mistaken for a rejected token.</summary>
    public async Task<(BridgeStatusDto? status, bool unauthorized)> FetchStatusAsync()
    {
        using var resp = await _http.GetAsync(BaseUrl + "/v1/status");
        if (resp.StatusCode == HttpStatusCode.Unauthorized) return (null, true);
        resp.EnsureSuccessStatusCode();
        var body = await resp.Content.ReadAsStringAsync();
        return (JsonSerializer.Deserialize<BridgeStatusDto>(body), false);
    }

    public async Task<List<BridgeSourceInfo>> GetSourcesAsync()
    {
        using var resp = await _http.GetAsync(BaseUrl + "/v1/sources");
        resp.EnsureSuccessStatusCode();
        var body = await resp.Content.ReadAsStringAsync();
        return JsonSerializer.Deserialize<List<BridgeSourceInfo>>(body) ?? new();
    }

    /// <summary>Adds an input to the mix or changes it. With replaces, it takes that input's place in the list.</summary>
    public async Task SetInputAsync(string id, int gain, bool enabled, string replaces = "")
    {
        var json = JsonSerializer.Serialize(new { gain, enabled, replaces });
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync(BaseUrl + $"/v1/inputs/{Uri.EscapeDataString(id)}", content);
        resp.EnsureSuccessStatusCode();
    }

    public async Task RemoveInputAsync(string id)
    {
        using var resp = await _http.DeleteAsync(BaseUrl + $"/v1/inputs/{Uri.EscapeDataString(id)}");
        resp.EnsureSuccessStatusCode();
    }

    public async Task DiscoverReceiversAsync()
    {
        using var resp = await _http.PostAsync(BaseUrl + "/v1/receivers/discover", null);
        resp.EnsureSuccessStatusCode();
    }

    public async Task<List<DeviceInfo>> GetReceiversAsync()
    {
        using var resp = await _http.GetAsync(BaseUrl + "/v1/receivers");
        resp.EnsureSuccessStatusCode();
        var body = await resp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        var list = new List<DeviceInfo>();
        foreach (var el in doc.RootElement.EnumerateArray())
        {
            list.Add(new DeviceInfo
            {
                Id = el.GetProperty("id").GetString() ?? "",
                Name = el.GetProperty("name").GetString() ?? "",
                Host = el.GetProperty("host").GetString() ?? "",
                Port = (ushort)el.GetProperty("port").GetInt32(),
                Model = el.TryGetProperty("model", out var m) ? m.GetString() ?? "" : ""
            });
        }
        return list;
    }

    public async Task ConnectAsync(string host, ushort port)
    {
        var json = JsonSerializer.Serialize(new { host, port });
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync(BaseUrl + "/v1/connect", content);
        var body = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException(body);
    }

    public async Task DisconnectAsync()
    {
        using var resp = await _http.PostAsync(BaseUrl + "/v1/disconnect", null);
        resp.EnsureSuccessStatusCode();
    }

    public async Task SetVolumeAsync(int value)
    {
        var json = JsonSerializer.Serialize(new { value });
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync(BaseUrl + "/v1/volume", content);
        resp.EnsureSuccessStatusCode();
    }

    public async Task SetLatencyAsync(bool auto, int ms)
    {
        var json = JsonSerializer.Serialize(new { auto, ms });
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync(BaseUrl + "/v1/latency", content);
        resp.EnsureSuccessStatusCode();
    }

    public async Task SetFormatAsync(int rate, int bits)
    {
        var json = JsonSerializer.Serialize(new { rate, bits });
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync(BaseUrl + "/v1/format", content);
        resp.EnsureSuccessStatusCode();
    }

    /* Ask on every adapter: the default multicast route is often a VPN or VM adapter, not the LAN. */
    private static async Task<BridgeInfo?> MdnsBrowseAsync(TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        var pending = LocalIPv4Addresses().Select(ip => MdnsBrowseOnAsync(ip, cts.Token)).ToList();
        BridgeInfo? found = null;
        while (pending.Count > 0 && found is null)
        {
            var done = await Task.WhenAny(pending);
            pending.Remove(done);
            found = await done;
        }
        cts.Cancel();
        await Task.WhenAll(pending);
        ct.ThrowIfCancellationRequested();
        return found;
    }

    private static List<IPAddress> LocalIPv4Addresses() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up
                && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address)
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork)
            .ToList();

    private static async Task<BridgeInfo?> MdnsBrowseOnAsync(IPAddress local, CancellationToken ct)
    {
        try
        {
            using var udp = new UdpClient(new IPEndPoint(local, 0));
            await udp.SendAsync(BuildPtrQuery("_akicast-bridge._tcp.local"),
                new IPEndPoint(IPAddress.Parse("224.0.0.251"), 5353), ct);
            while (true)
            {
                var result = await udp.ReceiveAsync(ct);
                var info = ParseBridgeAnnouncement(result.Buffer, result.RemoteEndPoint.Address.ToString());
                if (info is not null) return info;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException)
        {
            return null; // timed out, or this adapter cannot multicast
        }
    }

    private static byte[] BuildPtrQuery(string name)
    {
        using var ms = new MemoryStream();
        void U16(ushort v) { ms.WriteByte((byte)(v >> 8)); ms.WriteByte((byte)(v & 0xff)); }
        U16(0);
        U16(0); // flags query
        U16(1); // qdcount
        U16(0); U16(0); U16(0);
        foreach (var label in name.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            var bytes = Encoding.ASCII.GetBytes(label);
            ms.WriteByte((byte)bytes.Length);
            ms.Write(bytes, 0, bytes.Length);
        }
        ms.WriteByte(0);
        U16(12); // PTR
        U16(1);  // IN
        return ms.ToArray();
    }

    private static BridgeInfo? ParseBridgeAnnouncement(byte[] packet, string fromIp)
    {
        if (packet.Length < 12) return null;
        var text = Encoding.ASCII.GetString(packet);
        if (!text.Contains("akicast-bridge", StringComparison.OrdinalIgnoreCase))
            return null;

        var info = new BridgeInfo { Host = fromIp, Port = BridgeInfo.DefaultPort };
        var nameIdx = text.IndexOf("name=", StringComparison.Ordinal);
        if (nameIdx >= 0)
        {
            var start = nameIdx + 5;
            var end = start;
            while (end < text.Length && text[end] >= 32 && text[end] < 127 && text[end] != 0)
                end++;
            var n = text[start..end].Trim();
            if (n.Length > 0 && n.Length < 64)
                info.Name = n;
        }
        if (string.IsNullOrEmpty(info.Name))
            info.Name = BridgeInfo.DefaultName;
        return info;
    }
}
