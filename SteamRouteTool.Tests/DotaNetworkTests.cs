using System.Net;
using Microsoft.Data.Sqlite;
using SteamRouteTool.Models;
using SteamRouteTool.Services;

namespace SteamRouteTool.Tests;

public class DotaNetworkTests
{
    [Fact]
    public void SeedsKeepDestinationOnlyPopsAndUseTheGamesMatchGroups()
    {
        SdrSnapshot global = SdrCatalog.Seed(SdrRealm.Global);
        SdrSnapshot china = SdrCatalog.Seed(SdrRealm.China);
        Assert.Equal(70, global.Topology.Pops.Count);
        Assert.Equal(175, global.Topology.Pops.Values.Sum(pop => pop.Relays.Count));
        Assert.Equal(21, china.Topology.Pops.Count);
        Assert.Equal(95, china.Topology.Pops.Values.Sum(pop => pop.Relays.Count));
        Assert.Empty(global.Topology.Pops["eat"].Relays);
        Assert.Equal(["sgp"], DestinationRoutes.List(global).Single(d => d.Name.Contains("东南亚")).Codes);
        Assert.Equal(["iad", "ord", "dfw"], DestinationRoutes.List(global).Single(d => d.Name == "美东").Codes);
        Assert.Equal(["bom2"], DestinationRoutes.List(global).Single(d => d.Name == "印度").Codes);
        Assert.DoesNotContain(DestinationRoutes.List(global), d => d.Name.Contains("中国"));
        Assert.Contains(DestinationRoutes.List(china), d => d.Codes.Contains("ctu"));
    }

    [Fact]
    public void EstimatesUseBestAllowedIngressAndLeaveMissingSegmentsBlank()
    {
        SdrTopology topology = SdrCatalog.Seed(SdrRealm.Global).Topology;
        Pop hkg = topology.Pops["hkg"];
        Pop sgp = topology.Pops["sgp"];
        Pop pvgu = topology.Pops["pvgu"];
        Dictionary<string, int?> measurements = new()
        {
            [hkg.Relays[0].Address] = 20, [hkg.Relays[1].Address] = 34, [sgp.Relays[0].Address] = 70,
            [pvgu.Relays[0].Address] = 24
        };
        var rows = DestinationRoutes.Estimate(topology, new Destination("东南亚", ["sgp"]), measurements, new HashSet<Relay> { hkg.Relays[0] });
        var hongKong = rows.Single(row => row.Entry.Code == "hkg");
        Assert.True(hongKong.PartlyBlocked);
        Assert.Equal(34, hongKong.EntryMs);
        Assert.Equal(30, hongKong.TypicalMs);
        Assert.Equal(64, hongKong.TotalMs);
        Assert.Equal(70, rows.Single(row => row.Entry.Code == "sgp").TotalMs);
        var noSegment = rows.Single(row => row.Entry.Code == "pvgu");
        Assert.Equal(24, noSegment.EntryMs);
        Assert.Null(noSegment.TotalMs);
    }

    [Fact]
    public async Task ExplicitRealmSurvivesFallbackAndCheckFailureKeepsTheOfflineDatabase()
    {
        string path = Path.Combine(Path.GetTempPath(), $"Dota2RouteTool-{Guid.NewGuid():N}.sqlite");
        try
        {
            bool offline = false;
            List<Uri> requests = [];
            using HttpClient http = new(new Handler(uri =>
            {
                requests.Add(uri);
                if (offline || uri.Host == "api.steampowered.com") { return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable); }
                SdrRealm realm = uri.Query.Contains("realm=steamchina") ? SdrRealm.China : SdrRealm.Global;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(SdrCatalog.Seed(realm).Payload) };
            }));
            SdrDatabase db = new(path);
            var catalog = new SdrCatalog(db, new SdrConfigClient(http));
            Assert.Equal("内置快照", catalog.Get(SdrRealm.Global).Source);
            Assert.NotNull(await catalog.RefreshAsync(SdrRealm.Global, TestContext.Current.CancellationToken));
            Assert.All(requests, uri => Assert.Equal("?appid=570&realm=steamglobal", uri.Query));
            Assert.Equal(["api.steampowered.com", "api.steamchina.com"], requests.Select(uri => uri.Host));
            Assert.NotNull(await catalog.RefreshAsync(SdrRealm.China, TestContext.Current.CancellationToken));
            var international = db.Latest(SdrRealm.Global)!;
            var domestic = db.Latest(SdrRealm.China)!;
            Assert.Equal(international.Topology.Revision, domestic.Topology.Revision);
            Assert.NotEqual(international.Topology.Pops.Count, domestic.Topology.Pops.Count);

            offline = true;
            Assert.Null(await catalog.RefreshAsync(SdrRealm.Global, TestContext.Current.CancellationToken));
            Assert.NotNull(catalog.LastCheck(SdrRealm.Global)?.Error);
            Assert.Equal(international.Payload, catalog.Get(SdrRealm.Global).Payload);
            Assert.Equal(international.Fetched, catalog.Get(SdrRealm.Global).Fetched);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    [Fact]
    public void FirewallRulesAreSpecificToDotaAndGroupedByExactPortRange()
    {
        const string path = @"C:\Steam\steamapps\common\dota 2 beta\game\bin\win64\dota2.exe";
        Relay first = new("1.2.3.4", 27015, 27016);
        Relay newAddress = new("2.3.4.5", 27100, 27102);
        Pop[] old = [new Pop("sgp", "Singapore", [first])];
        GamePreset preset = PresetLogic.Capture("Block Singapore", old, new HashSet<Relay> { first });
        Pop[] updated = [new Pop("sgp", "Singapore", [first, newAddress])];
        var rules = DotaFirewall.Plan(path, updated, PresetLogic.Resolve(preset, updated));
        Assert.Equal(4, rules.Count);
        Assert.All(rules, rule => Assert.Equal(path, rule.Executable));
        Assert.Contains(rules, rule => rule.Addresses == newAddress.Address && rule.Ports == "27100-27102" && rule.Protocol == 17);
        Assert.DoesNotContain(rules, rule => rule.Addresses.Contains(','));
    }

    sealed class Handler(Func<Uri, HttpResponseMessage> get) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(get(request.RequestUri!));
    }
}
