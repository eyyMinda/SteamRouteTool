using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SteamRouteTool.Models;

namespace SteamRouteTool.Services;

public sealed class SdrConfigClient(HttpClient http, TimeProvider? clock = null)
{
    internal const int MaxBytes = 1024 * 1024;
    readonly TimeProvider clock = clock ?? TimeProvider.System;

    public async Task<SdrSnapshot> FetchAsync(SdrRealm realm, CancellationToken cancellationToken, long minimumRevision = 0)
    {
        string[] hosts = realm == SdrRealm.Global
            ? ["api.steampowered.com", "api.steamchina.com"] : ["api.steamchina.com", "api.steampowered.com"];
        List<string> errors = [];
        foreach (string host in hosts)
        {
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(7));
            try
            {
                string url = $"https://{host}/ISteamApps/GetSDRConfig/v1?appid=570&realm={realm.WireName()}";
                using HttpResponseMessage response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength > MaxBytes) { throw new InvalidDataException("配置过大"); }
                await using Stream body = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
                using MemoryStream data = new MemoryStream();
                byte[] buffer = new byte[8192];
                int count;
                while ((count = await body.ReadAsync(buffer, deadline.Token).ConfigureAwait(false)) > 0)
                {
                    if (data.Length + count > MaxBytes) { throw new InvalidDataException("配置过大"); }
                    data.Write(buffer, 0, count);
                }
                SdrSnapshot fetched = Read(realm, clock.GetUtcNow(), host, Encoding.UTF8.GetString(data.ToArray()));
                if (fetched.Topology.Revision < minimumRevision)
                    throw new InvalidDataException("接口返回了较旧的配置版本");
                return fetched;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { errors.Add(host + " 超时"); }
            catch (Exception ex) when (IsConfigError(ex) || ex is HttpRequestException)
            {
                errors.Add($"{host}: {ex.Message}");
            }
        }
        throw new IOException(string.Join(" · ", errors));
    }

    internal static bool IsConfigError(Exception ex) =>
        ex is IOException or InvalidDataException or JsonException or InvalidOperationException or FormatException or ArgumentException;

    public static SdrSnapshot Read(SdrRealm realm, DateTimeOffset time, string source, string payload)
    {
        using JsonDocument document = JsonDocument.Parse(payload);
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("success", out JsonElement success) || success.ValueKind != JsonValueKind.True ||
            !root.TryGetProperty("revision", out JsonElement revision) || !revision.TryGetInt64(out long number) || number <= 0 ||
            !root.TryGetProperty("pops", out JsonElement entries) || entries.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("typical_pings", out JsonElement pairs) || pairs.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Steam SDR 配置无效");

        (Dictionary<string, Pop> pops, Dictionary<string, string> aliases) = ReadPops(entries);
        if (pops.Count == 0 || !pops.Values.Any(pop => pop.Relays.Count > 0))
            throw new InvalidDataException("配置中没有有效中继");

        Dictionary<(string, string), int> pings = new();
        foreach (JsonElement pair in pairs.EnumerateArray())
        {
            if (pair.ValueKind != JsonValueKind.Array || pair.GetArrayLength() != 3 ||
                pair[0].ValueKind != JsonValueKind.String || pair[1].ValueKind != JsonValueKind.String ||
                pair[2].ValueKind != JsonValueKind.Number || !pair[2].TryGetInt32(out int ms) || ms is < 0 or > 60000)
                throw new InvalidDataException("中继间延迟数据无效");
            string a = pair[0].GetString()!, b = pair[1].GetString()!;
            a = pops.ContainsKey(a) ? a : aliases.GetValueOrDefault(a, a);
            b = pops.ContainsKey(b) ? b : aliases.GetValueOrDefault(b, b);
            if (!pops.ContainsKey(a) || !pops.ContainsKey(b) || a == b) { continue; }
            (string, string) key = SdrTopology.Pair(a, b);
            pings[key] = Math.Min(ms, pings.GetValueOrDefault(key, ms));
        }
        return new SdrSnapshot(realm, time, source, payload, new SdrTopology(number, pops, aliases, pings));
    }

    static (Dictionary<string, Pop>, Dictionary<string, string>) ReadPops(JsonElement entries)
    {
        Dictionary<string, Pop> pops = new(StringComparer.Ordinal);
        Dictionary<string, string> aliases = new(StringComparer.Ordinal);
        foreach (JsonProperty entry in entries.EnumerateObject())
        {
            string code = entry.Name;
            if (code.Length is < 2 or > 12 || !code.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
                throw new InvalidDataException($"无效的节点代码 {code}");

            JsonElement pop = entry.Value;
            string description = pop.TryGetProperty("desc", out JsonElement desc) ? desc.GetString() ?? code : code;
            List<Relay> relays = [];
            if (pop.TryGetProperty("relays", out JsonElement array))
            {
                foreach (JsonElement item in array.EnumerateArray()) { relays.Add(ReadRelay(code, item)); }
            }
            if (pop.TryGetProperty("aliases", out JsonElement names))
            {
                foreach (JsonElement alias in names.EnumerateArray())
                {
                    if (alias.GetString() is string name) { aliases.TryAdd(name, code); }
                }
            }
            (double? longitude, double? latitude) = pop.TryGetProperty("geo", out JsonElement geo) && geo.GetArrayLength() == 2
                ? ((double?)geo[0].GetDouble(), (double?)geo[1].GetDouble()) : (null, null);
            pops.Add(code, new Pop(code, description, relays.Distinct().ToArray(), RegionClassifier.Classify(description, longitude, latitude)));
        }
        return (pops, aliases);
    }

    static Relay ReadRelay(string code, JsonElement relay)
    {
        if (!relay.TryGetProperty("ipv4", out JsonElement ip) || !IPAddress.TryParse(ip.GetString(), out IPAddress? address) ||
            address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork ||
            address.GetAddressBytes()[0] is 0 or 127 or >= 224 ||
            !relay.TryGetProperty("port_range", out JsonElement ports) || ports.GetArrayLength() != 2 ||
            !ports[0].TryGetInt32(out int min) || !ports[1].TryGetInt32(out int max) || min < 1 || max > 65535 || min > max)
            throw new InvalidDataException($"Route \"{code}\" has a relay without an address or port range.");
        return new Relay(address.ToString(), min, max);
    }

    public static IReadOnlyList<Pop> ParsePops(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("pops", out JsonElement raw))
            throw new InvalidDataException("The network config has no \"pops\" section.");
        return ReadPops(raw).Item1.Values.Where(pop => pop.Relays.Count > 0).ToArray();
    }

    public static string Hash(string payload) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
}
