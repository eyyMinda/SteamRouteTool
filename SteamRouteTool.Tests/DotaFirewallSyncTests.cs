using System.Collections;
using System.Dynamic;
using SteamRouteTool.Services;

namespace SteamRouteTool.Tests;

public class DotaFirewallSyncTests
{
    // Only the COM members consumed by the synchronizer. No OS rules are read or changed.
    public sealed class Rules : IEnumerable
    {
        readonly List<dynamic> rules = [];
        public bool FailNextAdd { get; set; }
        public int Adds { get; private set; }
        public void Add(dynamic rule)
        {
            if (FailNextAdd)
            {
                FailNextAdd = false;
                throw new UnauthorizedAccessException("Simulated failure");
            }
            Adds++;
            rules.Add(rule);
        }
        public void Remove(string name) => rules.RemoveAt(rules.FindIndex(rule => (string)rule.Name == name));
        public IEnumerator GetEnumerator() => rules.GetEnumerator();
        public dynamic Single => rules.Single();
    }

    static (DotaFirewall, Rules, DotaFirewall.Rule) SetUp()
    {
        Rules rules = new();
        dynamic policy = new ExpandoObject();
        policy.Rules = rules;
        DotaFirewall firewall = new(() => policy, () => new ExpandoObject());
        DotaFirewall.Rule spec = new("Dota2RouteTool-test", @"C:\Games\dota2.exe", 17, "27015-27020", "203.0.113.5");
        firewall.Replace([spec]);
        return (firewall, rules, spec);
    }

    [Fact]
    public void RefreshRepairsDisabledOrBroadenedRulesAndKeepsMatchingRules()
    {
        var (firewall, rules, spec) = SetUp();
        rules.Single.RemoteAddresses = "203.0.113.5/255.255.255.255";
        firewall.Replace([spec]);
        Assert.Equal(1, rules.Adds);
        rules.Single.RemoteAddresses = "203.0.113.5/24";
        firewall.Replace([spec]);
        Assert.Equal(spec.Addresses, (string)rules.Single.RemoteAddresses);
        rules.Single.Enabled = false;
        rules.Single.Direction = 1;
        rules.Single.Action = 1;
        firewall.Replace([spec]);
        Assert.True((bool)rules.Single.Enabled);
        Assert.Equal(2, (int)rules.Single.Direction);
        Assert.Equal(0, (int)rules.Single.Action);
        Assert.Equal(3, rules.Adds);
    }

    [Fact]
    public void PermissionFailureDuringReplacementRestoresTheExistingRules()
    {
        var (firewall, rules, spec) = SetUp();
        rules.FailNextAdd = true;
        Assert.Throws<UnauthorizedAccessException>(() => firewall.Replace([spec with { Ports = "27100" }]));
        Assert.Equal(spec.Ports, (string)rules.Single.RemotePorts);
        Assert.Equal(spec.Executable, (string)rules.Single.ApplicationName);
    }
}
