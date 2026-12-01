using System.Text.Json;
using SteamRouteTool.Models;

namespace SteamRouteTool.Services;

public sealed class DotaSettings
{
    public string? GamePath { get; set; }
    public SdrRealm ManagementRealm { get; set; }
    public SdrRealm? AppliedRealm { get; set; }
    public GamePreset? AppliedProfile { get; set; }
    public SdrRealm? StartupRealm { get; set; }
    public Dictionary<SdrRealm, string> StartupPresets { get; set; } = [];
    public Dictionary<SdrRealm, List<GamePreset>> Presets { get; set; } = [];
    public Dictionary<SdrRealm, GamePreset> Drafts { get; set; } = [];
}

public sealed class DotaSettingsStore
{
    static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    public static string DirectoryPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Dota2RouteTool");
    static string SettingsPath => Path.Combine(DirectoryPath, "settings.json");
    public static string LegacyPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SteamRouteTool", "settings.json");

    public DotaSettings Load()
    {
        try
        {
            return File.Exists(SettingsPath) ? JsonSerializer.Deserialize<DotaSettings>(File.ReadAllText(SettingsPath)) ?? new() : new();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }

    public void Save(DotaSettings settings)
    {
        Directory.CreateDirectory(DirectoryPath);
        string temp = SettingsPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(settings, Options));
        File.Move(temp, SettingsPath, overwrite: true);
    }

    public static IReadOnlyList<GamePreset> LoadLegacyPresets()
    {
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(LegacyPath));
        return doc.RootElement.TryGetProperty("Presets", out JsonElement games) && games.TryGetProperty("570", out JsonElement value)
            ? value.Deserialize<List<GamePreset>>() ?? [] : [];
    }
}

public sealed class GamePreset
{
    public string Name { get; set; } = "";
    public List<string> BlockedRoutes { get; set; } = [];
    public List<string> BlockedRelays { get; set; } = [];
    public List<string> KnownRoutes { get; set; } = [];
}
