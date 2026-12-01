using SteamRouteTool.Models;

namespace SteamRouteTool.Services;

public static class DestinationRoutes
{
    // Dota 2 build 27041011, scripts/matchgroups.txt and scripts/regions.txt in the installed client.
    static readonly Destination[] International =
    [
        new("东南亚 · 新加坡", ["sgp"]), new("日本", ["tyo"]),
        new("美西", ["eat"]), new("美东", ["iad", "ord", "dfw"]),
        new("西欧", ["fra"]), new("东欧", ["vie", "waw"]), new("俄罗斯", ["sto"]),
        new("澳大利亚", ["syd"]), new("南非", ["jnb"]), new("迪拜", ["dxb"]),
        new("巴西", ["gru"]), new("智利", ["scl"]), new("秘鲁", ["lim"]),
        new("阿根廷", ["eze"]), new("印度", ["bom"])
    ];
    static readonly Destination[] Domestic =
    [
        new("中国 · 上海", ["pvg"]), new("中国 · 北京", ["pek"]),
        new("中国 · 成都", ["ctu"]), new("中国 · 广州", ["tgd"])
    ];

    public static IReadOnlyList<Destination> List(SdrSnapshot snapshot)
    {
        SdrTopology topology = snapshot.Topology;
        IEnumerable<Destination> groups = snapshot.Realm == SdrRealm.China
            ? Domestic.Concat(International) : International;
        return groups.Select(group => new Destination(group.Name,
                group.Codes.Select(topology.Resolve).Where(topology.Pops.ContainsKey).Distinct().ToArray()))
            .Where(group => group.Codes.Count > 0).ToArray();
    }

    public static IReadOnlyList<RouteEstimate> Estimate(SdrTopology topology, Destination target,
        IReadOnlyDictionary<string, int?> samples, IReadOnlySet<Relay> blocked)
    {
        return (from entry in topology.Pops.Values
                where entry.Relays.Count > 0
                let allowed = entry.Relays.Where(relay => !blocked.Contains(relay)).ToArray()
                let considered = allowed.Length == 0 ? entry.Relays : allowed
                let ping = considered.Select(relay => samples.GetValueOrDefault(relay.Address)).Min()
                from code in target.Codes.Select(topology.Resolve).Distinct()
                where topology.Pops.ContainsKey(code)
                let estimate = new RouteEstimate(entry, topology.Pops[code], ping, topology.TypicalPing(entry.Code, code),
                    allowed.Length == 0, allowed.Length > 0 && allowed.Length != entry.Relays.Count,
                    considered.All(relay => samples.ContainsKey(relay.Address)))
                orderby estimate.Blocked, estimate.TotalMs ?? int.MaxValue, entry.Code, code
                select estimate).ToArray();
    }
}
