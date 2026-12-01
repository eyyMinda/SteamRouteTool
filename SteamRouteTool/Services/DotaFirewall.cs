using SteamRouteTool.Models;

namespace SteamRouteTool.Services;

public sealed class DotaFirewall
{
    const string Group = "Dota2RouteTool";
    const string Prefix = Group + "-";
    readonly Func<object> createPolicy;
    readonly Func<object> createRule;

    public DotaFirewall() : this(
        () => Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FwPolicy2")!)!,
        () => Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FWRule")!)!) { }

    internal DotaFirewall(Func<object> createPolicy, Func<object> createRule)
    {
        this.createPolicy = createPolicy;
        this.createRule = createRule;
    }

    internal sealed record Rule(string Name, string Executable, int Protocol, string Ports, string Addresses,
        int Direction = 2, int Action = 0, bool Enabled = true, int Profiles = int.MaxValue);

    internal static IReadOnlyList<Rule> Plan(string exe, IEnumerable<Pop> pops, IReadOnlySet<Relay> blocked)
    {
        return (from pop in pops
                from ports in pop.Relays.Where(blocked.Contains).GroupBy(r => (r.MinPort, r.MaxPort))
                from protocol in new[] { 17, 6 }
                let range = ports.Key.MinPort == ports.Key.MaxPort
                    ? ports.Key.MinPort.ToString() : $"{ports.Key.MinPort}-{ports.Key.MaxPort}"
                select new Rule($"{Prefix}{pop.Code}-{protocol}-{range}", exe, protocol, range,
                    Normalize(string.Join(",", ports.Select(r => r.Address))))).ToArray();
    }

    public void Apply(string exe, IEnumerable<Pop> pops, IReadOnlySet<Relay> blocked)
    {
        if (DotaInstall.Validate(exe) is not string valid) { throw new InvalidOperationException("请先选择有效的 dota2.exe"); }
        Replace(Plan(valid, pops, blocked));
    }

    public void Clear() => Replace([]);

    internal void Replace(IReadOnlyList<Rule> desired)
    {
        dynamic policy = createPolicy();
        List<Rule> before = Read(policy);
        try { ApplyDelta(policy, before, desired); }
        catch (Exception ex) when (IsRuleError(ex))
        {
            try { ApplyDelta(policy, Read(policy), before); }
            catch (Exception rollback) when (IsRuleError(rollback))
            {
                throw new InvalidOperationException("规则同步及恢复均失败。请检查防火墙服务并重新应用规则。",
                    new AggregateException(ex, rollback));
            }
            throw;
        }
    }

    static bool IsRuleError(Exception ex) =>
        ex is System.Runtime.InteropServices.COMException or UnauthorizedAccessException or ArgumentException;

    static List<Rule> Read(dynamic policy)
    {
        List<Rule> rules = [];
        foreach (dynamic rule in policy.Rules)
        {
            if (rule.Grouping is string group && group == Group &&
                rule.Name is string name && name.StartsWith(Prefix, StringComparison.Ordinal))
                rules.Add(new Rule(name, (string)(rule.ApplicationName ?? ""), (int)rule.Protocol,
                    (string)(rule.RemotePorts ?? ""), Normalize((string)(rule.RemoteAddresses ?? "")),
                    (int)rule.Direction, (int)rule.Action, (bool)rule.Enabled, (int)rule.Profiles));
        }
        return rules;
    }

    internal static string Normalize(string addresses) => string.Join(",", addresses.Split(',',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(ip => ip.EndsWith("/255.255.255.255", StringComparison.Ordinal) || ip.EndsWith("/32", StringComparison.Ordinal)
            ? ip[..ip.IndexOf('/')] : ip)
        .Distinct().Order(StringComparer.Ordinal));

    void ApplyDelta(dynamic policy, IReadOnlyList<Rule> before, IReadOnlyList<Rule> desired)
    {
        HashSet<Rule> kept = [];
        foreach (IGrouping<string, Rule> group in before.GroupBy(rule => rule.Name))
        {
            if (group.Count() == 1 && desired.Contains(group.First())) { kept.Add(group.First()); }
            else { foreach (Rule rule in group) { policy.Rules.Remove(rule.Name); } }
        }
        foreach (Rule spec in desired.Where(rule => !kept.Contains(rule)))
        {
            dynamic rule = createRule();
            rule.Name = spec.Name;
            rule.Grouping = Group;
            rule.ApplicationName = spec.Executable;
            rule.Protocol = spec.Protocol;
            rule.RemotePorts = spec.Ports;
            rule.RemoteAddresses = spec.Addresses;
            rule.Direction = spec.Direction;
            rule.Action = spec.Action;
            rule.Enabled = spec.Enabled;
            rule.Profiles = spec.Profiles;
            policy.Rules.Add(rule);
        }
    }
}
