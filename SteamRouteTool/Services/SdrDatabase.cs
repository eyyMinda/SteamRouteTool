using System.Globalization;
using Microsoft.Data.Sqlite;
using SteamRouteTool.Models;

namespace SteamRouteTool.Services;

public sealed class SdrDatabase
{
    readonly string connectionString;

    public SdrDatabase(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        connectionString = new SqliteConnectionStringBuilder { DataSource = path }.ToString();
        using SqliteConnection db = Open();
        using SqliteCommand schema = db.CreateCommand();
        schema.CommandText = """
            CREATE TABLE IF NOT EXISTS snapshots (
                realm TEXT NOT NULL, hash TEXT NOT NULL, fetched TEXT NOT NULL, source TEXT NOT NULL,
                revision INTEGER NOT NULL, payload TEXT NOT NULL, PRIMARY KEY(realm, hash)
            );
            CREATE TABLE IF NOT EXISTS checks (
                realm TEXT PRIMARY KEY, checked TEXT NOT NULL, error TEXT NULL
            );
            """;
        schema.ExecuteNonQuery();
    }

    public SdrSnapshot? Latest(SdrRealm realm, bool officialOnly = false)
    {
        using SqliteConnection db = Open();
        using SqliteCommand command = db.CreateCommand();
        command.CommandText = """
            SELECT fetched, source, payload, hash, revision FROM snapshots WHERE realm = $realm
                AND ($official = 0 OR source IN ('api.steampowered.com','api.steamchina.com'))
            ORDER BY revision DESC, fetched DESC;
            """;
        command.Parameters.AddWithValue("$realm", realm.WireName());
        command.Parameters.AddWithValue("$official", officialOnly ? 1 : 0);
        using SqliteDataReader rows = command.ExecuteReader();
        while (rows.Read())
        {
            try
            {
                string payload = rows.GetString(2);
                if (SdrConfigClient.Hash(payload) != rows.GetString(3)) { continue; }
                SdrSnapshot snapshot = SdrConfigClient.Read(realm, ReadTime(rows.GetString(0)), rows.GetString(1), payload);
                if (snapshot.Topology.Revision == rows.GetInt64(4)) { return snapshot; }
            }
            catch (Exception ex) when (SdrConfigClient.IsConfigError(ex)) { }
        }
        return null;
    }

    public void Save(SdrSnapshot snapshot)
    {
        using SqliteConnection db = Open();
        using SqliteTransaction tx = db.BeginTransaction();
        using SqliteCommand command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            INSERT INTO snapshots (realm, hash, fetched, source, revision, payload)
            VALUES ($realm, $hash, $fetched, $source, $revision, $payload)
            ON CONFLICT(realm, hash) DO UPDATE SET
                fetched=excluded.fetched, source=excluded.source, revision=excluded.revision, payload=excluded.payload
            WHERE excluded.source IN ('api.steampowered.com','api.steamchina.com')
              AND (snapshots.source NOT IN ('api.steampowered.com','api.steamchina.com')
                OR snapshots.payload <> excluded.payload OR snapshots.revision <> excluded.revision
                OR EXISTS (SELECT 1 FROM snapshots next
                    WHERE next.realm=excluded.realm AND next.revision=excluded.revision AND next.hash<>excluded.hash
                    AND next.fetched>=snapshots.fetched));
            DELETE FROM snapshots WHERE realm = $realm AND hash NOT IN (
                SELECT hash FROM snapshots WHERE realm = $realm
                ORDER BY (hash = COALESCE((
                    SELECT hash FROM snapshots WHERE realm = $realm AND source IN ('api.steampowered.com','api.steamchina.com')
                    ORDER BY revision DESC, fetched DESC LIMIT 1), '')) DESC, revision DESC, fetched DESC LIMIT 5
            );
            """;
        command.Parameters.AddWithValue("$realm", snapshot.Realm.WireName());
        command.Parameters.AddWithValue("$hash", SdrConfigClient.Hash(snapshot.Payload));
        command.Parameters.AddWithValue("$fetched", WriteTime(snapshot.Fetched));
        command.Parameters.AddWithValue("$source", snapshot.Source);
        command.Parameters.AddWithValue("$revision", snapshot.Topology.Revision);
        command.Parameters.AddWithValue("$payload", snapshot.Payload);
        command.ExecuteNonQuery();
        tx.Commit();
    }

    public (DateTimeOffset At, string? Error)? LastCheck(SdrRealm realm)
    {
        using SqliteConnection db = Open();
        using SqliteCommand cmd = db.CreateCommand();
        cmd.CommandText = "SELECT checked, error FROM checks WHERE realm=$realm;";
        cmd.Parameters.AddWithValue("$realm", realm.WireName());
        using SqliteDataReader rows = cmd.ExecuteReader();
        return rows.Read() ? (ReadTime(rows.GetString(0)), rows.IsDBNull(1) ? null : rows.GetString(1)) : null;
    }

    public void RecordCheck(SdrRealm realm, DateTimeOffset at, string? error)
    {
        using SqliteConnection db = Open();
        using SqliteCommand cmd = db.CreateCommand();
        cmd.CommandText = """
            INSERT INTO checks (realm, checked, error) VALUES ($realm, $checked, $error)
            ON CONFLICT(realm) DO UPDATE SET checked=excluded.checked, error=excluded.error;
            """;
        cmd.Parameters.AddWithValue("$realm", realm.WireName());
        cmd.Parameters.AddWithValue("$checked", WriteTime(at));
        cmd.Parameters.AddWithValue("$error", (object?)error ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    SqliteConnection Open()
    {
        SqliteConnection db = new(connectionString);
        db.Open();
        return db;
    }

    static string WriteTime(DateTimeOffset value) => value.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
    static DateTimeOffset ReadTime(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture);
}
