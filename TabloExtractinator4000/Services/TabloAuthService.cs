using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TabloExtractinator4000.Models;

namespace TabloExtractinator4000.Services;

// ---------------------------------------------------------------------------
// Manages cloud auth + local device session
//
// Cloud flow (lighthousetv.ewscloud.com):
//   POST /api/v2/login/               → Bearer access_token
//   GET  /api/v2/account/             → profiles[], devices[] (with local URL)
//   POST /api/v2/account/select/      → Lighthouse token
//
// Local device calls are HMAC-MD5 signed (keys baked into the Tablo iOS app,
// extracted by tablo2plex). See auth_flow.md for full derivation.
// ---------------------------------------------------------------------------
public class TabloAuthService
{
    private const string CloudHost       = "https://lighthousetv.ewscloud.com";
    private const string CloudUserAgent  = "Tablo-FAST/2.0.0 (Mobile; iPhone; iOS 16.6)";
    internal const string DeviceUserAgent = "Tablo-FAST/1.7.0 (Mobile; iPhone; iOS 18.4)";

    // These keys are embedded in the Tablo iOS app binary and were extracted
    // by the tablo2plex project (src/Encryption.js). They sign local API requests.
    internal const string HmacHashKey  = "6l8jU5N43cEilqItmT3U2M2PFM3qPziilXqau9ys";
    internal const string HmacDeviceKey = "ljpg6ZkwShVv8aI12E2LP55Ep8vq1uYDPvX0DdTB";

    private readonly HttpClient _http;

    // Session state — set after successful Login()
    public string?    DeviceUrl          { get; private set; }
    public string?    CloudAuthorization { get; private set; }
    public string?    LighthouseToken    { get; private set; }
    public DeviceInfo? Device            { get; private set; }
    public bool       IsAuthenticated    => DeviceUrl != null;

    public TabloAuthService(HttpClient http)
    {
        _http = http;
    }

    // Full auth flow. Throws on any failure with a descriptive message.
    public async Task LoginAsync(string email, string password, CancellationToken ct = default)
    {
        // Step 1: Login
        var loginBody = JsonSerializer.Serialize(new { email, password });
        var loginJson = await CloudPostAsync("/api/v2/login/", loginBody, auth: null, ct);
        if (loginJson["code"] != null)
            throw new InvalidOperationException($"Login rejected: {loginJson["message"]}");

        var accessToken = loginJson["access_token"]!.GetValue<string>();
        CloudAuthorization = $"{loginJson["token_type"]!.GetValue<string>()} {accessToken}";

        // Step 2: Account — discover devices
        var acctJson = await CloudGetAsync("/api/v2/account/", ct);
        if (acctJson["code"] != null)
            throw new InvalidOperationException($"Account fetch rejected: {acctJson["message"]}");

        var profiles = acctJson["profiles"]!.AsArray();
        var devices  = acctJson["devices"]!.AsArray();
        if (profiles.Count == 0) throw new InvalidOperationException("No profiles on account.");
        if (devices.Count  == 0) throw new InvalidOperationException("No devices on account.");

        // For now: always use first profile and first device.
        // Multi-device support can be added later via a picker UI.
        var profile   = profiles[0]!;
        var device    = devices[0]!;
        var profileId = profile["identifier"]!.GetValue<string>();
        var serverId  = device["serverId"]!.GetValue<string>();
        DeviceUrl     = await ResolveReachableUrlAsync(device["url"]!.GetValue<string>(), serverId, ct);

        Device = new DeviceInfo(
            ServerId:     serverId,
            Name:         device["name"]?.GetValue<string>() ?? "Tablo",
            Version:      device["version"]?.GetValue<string>() ?? "",
            ModelName:    "", // filled in from /server/info after connect
            Tuners:       0,
            LocalAddress: new Uri(DeviceUrl).Host
        );

        // Step 3: Select profile + device → Lighthouse token
        var selectBody = JsonSerializer.Serialize(new { pid = profileId, sid = serverId });
        var selectJson = await CloudPostAsync("/api/v2/account/select/", selectBody, CloudAuthorization, ct);
        LighthouseToken = selectJson["token"]?.GetValue<string>()
            ?? throw new InvalidOperationException("No Lighthouse token in select response.");
    }

    // The address the Tablo cloud reports can be stale (e.g. after the Tablo gets a new
    // DHCP lease) — the Tablo's own apps find it by LAN discovery. Check the reported
    // address first; if it doesn't answer, scan the local subnet(s) for a device on the
    // Tablo port whose /server/info reports our server id.
    private static async Task<string> ResolveReachableUrlAsync(string cloudUrl, string serverId, CancellationToken ct)
    {
        using var probe = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        probe.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", DeviceUserAgent);
        probe.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "*/*");

        static string Norm(string? id) =>
            (id ?? "").Replace("SID_", "", StringComparison.OrdinalIgnoreCase).Replace("-", "").Replace(":", "").ToLowerInvariant();

        // Returns (isTablo, matchesOurServerId)
        async Task<(bool IsTablo, bool IsOurs)> ProbeAsync(string baseUrl)
        {
            try
            {
                var json = JsonNode.Parse(await probe.GetStringAsync(baseUrl.TrimEnd('/') + "/server/info", ct));
                var id = json?["server_id"]?.GetValue<string>();
                if (id == null) return (false, false);
                Logger.Log($"Probe {baseUrl}: server_id={id} (cloud serverId={serverId})");
                return (true, Norm(id) == Norm(serverId));
            }
            catch (Exception ex)
            {
                Logger.Log($"Probe {baseUrl} failed: {ex.GetType().Name}: {ex.Message}");
                return (false, false);
            }
        }

        async Task<bool> IsOurTabloAsync(string baseUrl) => (await ProbeAsync(baseUrl)).IsOurs;

        if (await IsOurTabloAsync(cloudUrl)) return cloudUrl;
        Logger.Log($"Cloud-reported device URL {cloudUrl} did not answer; scanning the local network…");

        var port    = new Uri(cloudUrl).Port;
        var subnets = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up
                     && n.NetworkInterfaceType != System.Net.NetworkInformation.NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Where(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                     && a.IPv4Mask?.ToString() == "255.255.255.0")
            .Select(a => string.Join('.', a.Address.ToString().Split('.').Take(3)))
            .Distinct().ToList();

        Logger.Log($"Scan subnets: {(subnets.Count == 0 ? "(none found)" : string.Join(", ", subnets.Select(p => p + ".0/24")))}, port {port}");
        foreach (var prefix in subnets)
        {
            var open = new System.Collections.Concurrent.ConcurrentBag<string>();
            await Parallel.ForEachAsync(Enumerable.Range(1, 254),
                new ParallelOptions { MaxDegreeOfParallelism = 32, CancellationToken = ct },
                async (i, token) =>
                {
                    var ip = $"{prefix}.{i}";
                    try
                    {
                        using var tcp = new System.Net.Sockets.TcpClient();
                        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
                        cts.CancelAfter(1500);
                        await tcp.ConnectAsync(ip, port, cts.Token);
                        open.Add(ip);
                    }
                    catch { }
                });

            Logger.Log($"Scan {prefix}.0/24: {open.Count} host(s) with port {port} open: {string.Join(", ", open)}");
            var tablos = new List<string>();
            foreach (var ip in open)
            {
                var url = $"http://{ip}:{port}";
                var (isTablo, isOurs) = await ProbeAsync(url);
                if (isOurs)
                {
                    Logger.Log($"Found Tablo at {url} (cloud had reported {cloudUrl}).");
                    return url;
                }
                if (isTablo) tablos.Add(url);
            }

            // Only one Tablo on the network, even if its id format differs from the cloud's.
            if (tablos.Count == 1)
            {
                Logger.Log($"Using the only Tablo found on the network: {tablos[0]} (cloud had reported {cloudUrl}).");
                return tablos[0];
            }
        }

        Logger.Log("Local scan found no matching Tablo; falling back to the cloud-reported address.");
        return cloudUrl;
    }

    // Build the HMAC-MD5 Authorization header for a local device request.
    public static string MakeDeviceAuthHeader(string method, string path, string date, string bodyMd5 = "")
    {
        var signString = $"{method}\n{path}\n{bodyMd5}\n{date}";
        using var hmac = new HMACMD5(Encoding.UTF8.GetBytes(HmacHashKey));
        var hex = Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(signString))).ToLowerInvariant();
        return $"tablo:{HmacDeviceKey}:{hex}";
    }

    // ---------------------------------------------------------------------------
    // Private cloud HTTP helpers
    // ---------------------------------------------------------------------------
    private async Task<JsonNode> CloudGetAsync(string path, CancellationToken ct)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, CloudHost + path);
        req.Headers.TryAddWithoutValidation("Authorization", CloudAuthorization);
        req.Headers.TryAddWithoutValidation("User-Agent", CloudUserAgent);
        req.Headers.TryAddWithoutValidation("Accept", "*/*");
        var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"Cloud GET {path} → {resp.StatusCode}: {body}");
        return JsonNode.Parse(body) ?? throw new InvalidOperationException("Null JSON");
    }

    private async Task<JsonNode> CloudPostAsync(string path, string payload, string? auth, CancellationToken ct)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, CloudHost + path);
        if (auth != null) req.Headers.TryAddWithoutValidation("Authorization", auth);
        req.Headers.TryAddWithoutValidation("User-Agent", CloudUserAgent);
        req.Headers.TryAddWithoutValidation("Accept", "*/*");
        req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"Cloud POST {path} → {resp.StatusCode}: {body}");
        return JsonNode.Parse(body) ?? throw new InvalidOperationException("Null JSON");
    }
}
