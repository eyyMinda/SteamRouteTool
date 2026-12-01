using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using SteamRouteTool.Models;
using SteamRouteTool.Services;

namespace SteamRouteTool.Tests;

public sealed class SnapshotRecoveryTests : IDisposable
{
    readonly string dbPath = Path.Combine(Path.GetTempPath(), $"dota-snapshots-{Guid.NewGuid():N}.sqlite");
    readonly string transferPath = Path.Combine(Path.GetTempPath(), $"dota-transfer-{Guid.NewGuid():N}.json");
    readonly SdrDatabase database;
    readonly HttpClient http;
    readonly List<Uri> requests = [];
    readonly Queue<string> replies = [];
    readonly SdrCatalog catalog;

    public SnapshotRecoveryTests()
    {
        database = new SdrDatabase(dbPath);
        http = new HttpClient(new Handler(request =>
        {
            requests.Add(request);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(replies.Dequeue()) };
        }));
        catalog = new SdrCatalog(database, new SdrConfigClient(http));
    }

    [Fact]
    public async Task RoundTripRejectsWrongRealmAndModifiedContentAndOnlyLoadsIntoDiagnostics()
    {
        var realm = SdrRealm.China;
        await catalog.ExportAsync(realm, transferPath);
        string original = await File.ReadAllTextAsync(transferPath, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<InvalidDataException>(() => catalog.ImportAsync(SdrRealm.Global, transferPath));
        await catalog.ImportAsync(realm, transferPath);
        Assert.Equal(SdrCatalog.Seed(realm).Payload, catalog.Get(realm).Payload);
        Assert.Equal("手动导入", catalog.Get(realm).Source);
        Assert.Equal("内置快照", catalog.Get(realm, forFirewall: true).Source);
        JsonObject changed = JsonNode.Parse(original)!.AsObject();
        changed["Payload"] = changed["Payload"]!.GetValue<string>() + " ";
        await File.WriteAllTextAsync(transferPath, changed.ToJsonString(), TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<InvalidDataException>(() => catalog.ImportAsync(realm, transferPath));
        Assert.Null(database.Latest(SdrRealm.Global));
        Assert.Equal(SdrCatalog.Seed(realm).Payload, catalog.Get(realm).Payload);
    }

    [Fact]
    public void RetainsFiveDistinctSnapshotsPerRealmIncludingTheNewestTrustedCopy()
    {
        DateTimeOffset timestamp = DateTimeOffset.UtcNow;
        foreach (SdrRealm realm in Enum.GetValues<SdrRealm>())
        {
            SdrSnapshot trusted = Snapshot(realm, 0, timestamp);
            database.Save(trusted);
            for (int i = 1; i <= 7; i++)
            {
                SdrSnapshot imported = Snapshot(realm, i, timestamp.AddMinutes(i), "手动导入");
                database.Save(imported);
                database.Save(imported);
            }
            using SqliteConnection db = Open();
            using SqliteCommand cmd = db.CreateCommand();
            cmd.CommandText = "SELECT revision FROM snapshots WHERE realm=$realm ORDER BY revision";
            cmd.Parameters.AddWithValue("$realm", realm.WireName());
            using var reader = cmd.ExecuteReader();
            List<long> revisions = [];
            while (reader.Read()) { revisions.Add(reader.GetInt64(0) - trusted.Topology.Revision); }
            Assert.Equal([0L, 4, 5, 6, 7], revisions);
            Assert.Equal(trusted.Payload, catalog.Get(realm, forFirewall: true).Payload);
            Assert.Equal(trusted.Topology.Revision + 7, catalog.Get(realm).Topology.Revision);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RetriesTheOtherOfficialHostOnMalformedOrStaleConfiguration(bool malformed)
    {
        var realm = SdrRealm.Global;
        SdrSnapshot trusted = Snapshot(realm, 1, DateTimeOffset.UtcNow);
        database.Save(trusted);
        replies.Enqueue(malformed ? "{\"pops\":" : SdrCatalog.Seed(realm).Payload);
        replies.Enqueue(trusted.Payload);
        SdrSnapshot? fetched = await catalog.RefreshAsync(realm, TestContext.Current.CancellationToken);
        Assert.Equal("api.steamchina.com", fetched?.Source);
        Assert.Equal(trusted.Topology.Revision, fetched?.Topology.Revision);
        Assert.Equal(["api.steampowered.com", "api.steamchina.com"], requests.Select(request => request.Host));
        Assert.All(requests, request => Assert.Equal("?appid=570&realm=steamglobal", request.Query));
    }

    [Fact]
    public void CorruptButParseableStoredPayloadFallsBackAndCanBeRepaired()
    {
        var realm = SdrRealm.Global;
        DateTimeOffset at = DateTimeOffset.UtcNow;
        SdrSnapshot older = Snapshot(realm, 1, at.AddDays(-1));
        SdrSnapshot newest = Snapshot(realm, 2, at);
        database.Save(older);
        database.Save(newest);
        using (SqliteConnection db = Open())
        using (SqliteCommand cmd = db.CreateCommand())
        {
            cmd.CommandText = "UPDATE snapshots SET payload=payload||' ' WHERE hash=$hash";
            cmd.Parameters.AddWithValue("$hash", SdrConfigClient.Hash(newest.Payload));
            Assert.Equal(1, cmd.ExecuteNonQuery());
        }
        Assert.Equal(older.Payload, catalog.Get(realm, forFirewall: true).Payload);
        database.Save(newest);
        Assert.Equal(newest.Payload, catalog.Get(realm, forFirewall: true).Payload);
    }

    SdrSnapshot Snapshot(SdrRealm realm, int increment, DateTimeOffset time, string source = "api.steampowered.com")
    {
        SdrSnapshot bundled = SdrCatalog.Seed(realm);
        JsonObject data = JsonNode.Parse(bundled.Payload)!.AsObject();
        data["revision"] = bundled.Topology.Revision + increment;
        return SdrConfigClient.Read(realm, time, source, data.ToJsonString());
    }

    SqliteConnection Open()
    {
        SqliteConnection connection = new(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    public void Dispose()
    {
        http.Dispose();
        using SqliteConnection pool = new(new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString());
        SqliteConnection.ClearPool(pool);
        File.Delete(dbPath);
        File.Delete(transferPath);
    }

    sealed class Handler(Func<Uri, HttpResponseMessage> create) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(create(request.RequestUri!));
    }
}
