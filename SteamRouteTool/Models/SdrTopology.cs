namespace SteamRouteTool.Models;

public enum SdrRealm { Global, China }

public static class SdrRealms
{
    public static string WireName(this SdrRealm realm) => realm == SdrRealm.China ? "steamchina" : "steamglobal";
    public static string DisplayName(this SdrRealm realm) => realm == SdrRealm.China ? "蒸汽平台" : "国际服";
}

public sealed record SdrTopology(long Revision, IReadOnlyDictionary<string, Pop> Pops,
    IReadOnlyDictionary<string, string> Aliases, IReadOnlyDictionary<(string, string), int> TypicalPings)
{
    public string Resolve(string code) => Pops.ContainsKey(code) ? code : Aliases.GetValueOrDefault(code, code);

    internal static (string, string) Pair(string a, string b) =>
        string.CompareOrdinal(a, b) <= 0 ? (a, b) : (b, a);

    public int? TypicalPing(string a, string b) =>
        a == b ? 0 : TypicalPings.TryGetValue(Pair(a, b), out int ping) ? ping : null;
}

public sealed record SdrSnapshot(SdrRealm Realm, DateTimeOffset Fetched, string Source, string Payload, SdrTopology Topology)
{
    public bool IsOfficial => Source is "api.steampowered.com" or "api.steamchina.com";
}

public sealed record Destination(string Name, IReadOnlyList<string> Codes);

public sealed record RouteEstimate(Pop Entry, Pop Target, int? EntryMs, int? TypicalMs, bool Blocked, bool PartlyBlocked, bool Probed)
{
    public int? TotalMs => EntryMs + TypicalMs;
    public string EntryName => $"{Entry.Description} ({Entry.Code})";
    public string TargetName => $"{Target.Description} ({Target.Code})";
    public string EntryText => Format(EntryMs);
    public string TypicalText => Format(TypicalMs);
    public string TotalText => Format(TotalMs);
    public string Availability => Blocked ? "已屏蔽" : (PartlyBlocked ? "部分屏蔽 · " : "") +
        (TypicalMs is null ? "缺少中继段数据" : EntryMs is null ? (Probed ? "ICMP 无响应" : "等待实测") : "可估算");

    static string Format(int? value) => value is int ms ? $"{ms} ms" : "—";
}
