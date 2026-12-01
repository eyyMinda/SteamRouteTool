using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SteamRouteTool.Models;

namespace SteamRouteTool.Services;

public sealed class SdrCatalog(SdrDatabase database, SdrConfigClient client)
{
    // UTC time the bundled Valve snapshots were fetched, distinct from an on-device successful check.
    static readonly DateTimeOffset SeedTime = new(2026, 12, 1, 11, 51, 9, TimeSpan.Zero);
    static readonly Lazy<SdrSnapshot> GlobalSeed = new(() => ReadSeed(SdrRealm.Global));
    static readonly Lazy<SdrSnapshot> ChinaSeed = new(() => ReadSeed(SdrRealm.China));

    public SdrSnapshot Get(SdrRealm realm, bool forFirewall = false)
    {
        SdrSnapshot seed = Seed(realm);
        SdrSnapshot? saved = database.Latest(realm, officialOnly: forFirewall);
        return saved != null && saved.Topology.Revision >= seed.Topology.Revision ? saved : seed;
    }

    internal static SdrSnapshot Seed(SdrRealm realm) => realm == SdrRealm.China ? ChinaSeed.Value : GlobalSeed.Value;

    static SdrSnapshot ReadSeed(SdrRealm realm)
    {
        string resource = $"Dota2RouteTool.Data.{realm.WireName()}.json";
        using Stream stream = typeof(SdrCatalog).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidDataException($"缺少内置数据 {resource}");
        using StreamReader reader = new(stream, Encoding.UTF8);
        return SdrConfigClient.Read(realm, SeedTime, "内置快照", reader.ReadToEnd());
    }

    public (DateTimeOffset At, string? Error)? LastCheck(SdrRealm realm) => database.LastCheck(realm);

    public async Task<SdrSnapshot?> RefreshAsync(SdrRealm realm, CancellationToken cancellationToken)
    {
        try
        {
            long minimumRevision = Get(realm, forFirewall: true).Topology.Revision;
            SdrSnapshot fetched = await client.FetchAsync(realm, cancellationToken, minimumRevision);
            cancellationToken.ThrowIfCancellationRequested();
            database.Save(fetched);
            database.RecordCheck(realm, DateTimeOffset.UtcNow, null);
            return fetched;
        }
        catch (Exception ex) when (SdrConfigClient.IsConfigError(ex) || ex is SqliteException)
        {
            database.RecordCheck(realm, DateTimeOffset.UtcNow, ex.Message);
            return null;
        }
    }

    sealed record Transfer(int Version, string Realm, DateTimeOffset Fetched, string Payload, string Hash);

    public async Task ExportAsync(SdrRealm realm, string path)
    {
        SdrSnapshot snapshot = Get(realm);
        Transfer export = new(1, realm.WireName(), snapshot.Fetched, snapshot.Payload, SdrConfigClient.Hash(snapshot.Payload));
        string temporary = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, Path.GetRandomFileName());
        try
        {
            await using (FileStream stream = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await JsonSerializer.SerializeAsync(stream, export);
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    public async Task ImportAsync(SdrRealm realm, string path)
    {
        await using FileStream stream = File.OpenRead(path);
        if (stream.Length > SdrConfigClient.MaxBytes * 8L) { throw new InvalidDataException("快照文件过大"); }
        Transfer? import = await JsonSerializer.DeserializeAsync<Transfer>(stream);
        if (import is not { Version: 1, Payload: not null } || import.Realm != realm.WireName() ||
            Encoding.UTF8.GetByteCount(import.Payload) > SdrConfigClient.MaxBytes ||
            import.Hash != SdrConfigClient.Hash(import.Payload) || import.Fetched > DateTimeOffset.UtcNow.AddMinutes(5))
            throw new InvalidDataException("快照文件无效或与选择的服务器类型不符");
        database.Save(SdrConfigClient.Read(realm, import.Fetched, "手动导入", import.Payload));
    }
}
