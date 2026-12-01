using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using SteamRouteTool.Models;
using SteamRouteTool.Services;

namespace SteamRouteTool.ViewModels;

public sealed partial class RelayOption : ObservableObject
{
    public RelayOption(Relay relay, bool blocked)
    {
        Relay = relay;
        this.blocked = blocked;
    }
    internal Relay Relay { get; }
    public string Address => Relay.Address;
    public string Ports => $"{Relay.MinPort}–{Relay.MaxPort}";
    [ObservableProperty] bool blocked;
}

public sealed class RelayGroup
{
    public RelayGroup(Pop pop, IReadOnlySet<Relay> blocked)
    {
        Pop = pop;
        Relays = pop.Relays.Select(relay => new RelayOption(relay, blocked.Contains(relay))).ToArray();
    }
    internal Pop Pop { get; }
    public string Name => $"{Pop.Description} ({Pop.Code})";
    public IReadOnlyList<RelayOption> Relays { get; }
}

public sealed partial class ManagementViewModel : ObservableObject
{
    readonly SdrCatalog catalog;
    readonly DotaSettingsStore store;
    readonly DotaSettings settings;
    readonly DotaFirewall firewall = new();
    readonly SemaphoreSlim firewallGate = new(1);
    bool? dotaWasRunning;
    bool watching;
    bool selectedDraftChanged;
    bool verifySavedProfile;

    public ManagementViewModel(SdrCatalog catalog, DotaSettingsStore store, DotaSettings settings)
    {
        this.catalog = catalog;
        this.store = store;
        this.settings = settings;
        selectedRealm = Realms.FirstOrDefault(option => option.Value == settings.ManagementRealm) ?? Realms[0];
        gamePath = DotaInstall.Validate(settings.GamePath) ?? DotaInstall.Find() ?? "";
        BuildGroups(settings.Drafts.GetValueOrDefault(selectedRealm.Value) ??
            (settings.AppliedRealm == selectedRealm.Value ? settings.AppliedProfile : null));
        UpdatePresets();
        verifySavedProfile = settings.AppliedRealm.HasValue && settings.AppliedProfile != null;
        UpdateAppliedStatus();
    }

    public event Action? AppliedChanged;
    public IReadOnlySet<Relay> AppliedRelays { get; private set; } = new HashSet<Relay>();
    public IReadOnlyList<RealmChoice> Realms => RealmChoice.All;
    [ObservableProperty] RealmChoice selectedRealm;
    [ObservableProperty] string gamePath;
    [ObservableProperty] IReadOnlyList<RelayGroup> groups = [];
    [ObservableProperty] RelayGroup? selectedGroup;
    [ObservableProperty] IReadOnlyList<GamePreset> presets = [];
    [ObservableProperty] GamePreset? selectedPreset;
    [ObservableProperty] string presetName = "";
    [ObservableProperty] string message = "";
    [ObservableProperty] string appliedStatus = "";
    [ObservableProperty] string startupStatus = "";
    [ObservableProperty] bool isApplying;

    partial void OnSelectedRealmChanging(RealmChoice value)
    {
        if (value is not null && SelectedRealm is not null) { RememberDraft(SelectedRealm.Value); }
    }

    partial void OnSelectedRealmChanged(RealmChoice value)
    {
        if (value is null) { return; }
        settings.ManagementRealm = value.Value;
        BuildGroups(settings.Drafts.GetValueOrDefault(value.Value) ??
            (settings.AppliedRealm == value.Value ? settings.AppliedProfile : null));
        UpdatePresets();
        selectedDraftChanged = false;
        Save();
    }

    partial void OnSelectedPresetChanged(GamePreset? value)
    {
        if (value != null) { PresetName = value.Name; }
    }

    IEnumerable<Pop> GetPops(SdrRealm realm) => catalog.Get(realm, forFirewall: true).Topology.Pops.Values.Where(p => p.Relays.Count > 0);

    void BuildGroups(GamePreset? preset)
    {
        string? code = SelectedGroup?.Pop.Code;
        Pop[] pops = GetPops(SelectedRealm.Value).OrderBy(pop => pop.Description, StringComparer.CurrentCulture).ToArray();
        HashSet<Relay> blocked = preset is null ? [] : PresetLogic.Resolve(preset, pops);
        Groups = pops.Select(pop => new RelayGroup(pop, blocked)).ToArray();
        foreach (RelayOption row in Groups.SelectMany(group => group.Relays))
            row.PropertyChanged += (_, _) => selectedDraftChanged = true;
        SelectedGroup = Groups.FirstOrDefault(group => group.Pop.Code == code) ?? Groups.FirstOrDefault();
    }

    void UpdatePresets(string? active = null)
    {
        Presets = settings.Presets.GetValueOrDefault(SelectedRealm.Value)?.ToArray() ?? [];
        SelectedPreset = active == null ? null : PresetLogic.Find(Presets, active);
        UpdateStartupStatus();
    }

    void UpdateStartupStatus()
    {
        StartupStatus = settings.StartupRealm is SdrRealm realm &&
            settings.StartupPresets.TryGetValue(realm, out string? name)
            ? $"Dota 2 启动时应用 {realm.DisplayName()} · {name}" : "游戏启动时保持当前规则";
    }

    void UpdateAppliedStatus()
    {
        AppliedStatus = verifySavedProfile ? "已保存的屏蔽规则待核对" : settings.AppliedRealm is SdrRealm realm
            ? $"当前屏蔽 · {realm.DisplayName()} · {AppliedRelays.Count} 个中继地址"
            : "当前未应用此工具的屏蔽规则";
    }

    GamePreset Capture(string name) => PresetLogic.Capture(name, Groups.Select(group => group.Pop),
        Groups.SelectMany(group => group.Relays).Where(row => row.Blocked).Select(row => row.Relay).ToHashSet());

    void RememberDraft(SdrRealm realm)
    {
        if (selectedDraftChanged)
        {
            settings.Drafts[realm] = Capture("");
            selectedDraftChanged = false;
        }
    }

    public void SaveDraft()
    {
        RememberDraft(SelectedRealm.Value);
        Save();
    }

    [RelayCommand]
    void ChooseGame()
    {
        if (IsApplying) { return; }
        OpenFileDialog picker = new() { Filter = "Dota 2 (dota2.exe)|dota2.exe", CheckFileExists = true };
        if (picker.ShowDialog() != true) { return; }
        if (DotaInstall.Validate(picker.FileName) is not string exe) { Message = "请选择有效的 dota2.exe"; return; }
        ChangePath(exe);
    }

    [RelayCommand]
    void DetectGame()
    {
        if (IsApplying) { return; }
        string? detected = DotaInstall.Find();
        if (detected is null) { Message = "Steam 中未找到 Dota 2，请手动选择 dota2.exe"; return; }
        ChangePath(detected);
    }

    void ChangePath(string path)
    {
        if (string.Equals(path, GamePath, StringComparison.OrdinalIgnoreCase)) { return; }
        GamePath = path;
        settings.GamePath = path;
        dotaWasRunning = null;
        Save();
        Message = settings.AppliedRealm.HasValue ? "路径已保存。请重新应用屏蔽以更新已存在的规则" : "Dota 2 路径已保存";
    }

    [RelayCommand]
    void BlockGroup()
    {
        if (SelectedGroup is { } group)
            foreach (RelayOption row in group.Relays) { row.Blocked = true; }
    }

    [RelayCommand]
    void AllowGroup()
    {
        if (SelectedGroup is { } group)
            foreach (RelayOption row in group.Relays) { row.Blocked = false; }
    }

    [RelayCommand]
    void SavePreset()
    {
        if (PresetLogic.CleanName(PresetName) is not string name) { Message = "请输入预设名称"; return; }
        SdrRealm realm = SelectedRealm.Value;
        if (!settings.Presets.TryGetValue(realm, out List<GamePreset>? items)) { settings.Presets[realm] = items = []; }
        GamePreset next = Capture(name);
        int index = items.FindIndex(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (index < 0) { items.Add(next); }
        else { items[index] = next; }
        UpdatePresets(name);
        Message = $"预设已保存 · {name}";
        SaveDraft();
    }

    [RelayCommand]
    void LoadPreset()
    {
        if (SelectedPreset is not { } preset) { return; }
        settings.Drafts[SelectedRealm.Value] = preset;
        BuildGroups(preset);
        selectedDraftChanged = false;
        Message = $"已载入 {preset.Name}。点击「应用屏蔽」写入防火墙";
        Save();
    }

    [RelayCommand]
    void DeletePreset()
    {
        if (SelectedPreset is not { } preset) { return; }
        SdrRealm realm = SelectedRealm.Value;
        settings.Presets[realm].Remove(preset);
        if (string.Equals(settings.StartupPresets.GetValueOrDefault(realm), preset.Name, StringComparison.OrdinalIgnoreCase))
        {
            settings.StartupPresets.Remove(realm);
            if (settings.StartupRealm == realm) { settings.StartupRealm = null; }
        }
        UpdatePresets();
        Save();
    }

    [RelayCommand]
    void EnableStartupPreset()
    {
        if (SelectedPreset is not { } preset) { Message = "请先选择一个已保存的预设"; return; }
        SdrRealm realm = SelectedRealm.Value;
        settings.StartupPresets[realm] = preset.Name;
        settings.StartupRealm = realm;
        UpdateStartupStatus();
        Save();
    }

    [RelayCommand]
    void DisableStartupPreset()
    {
        settings.StartupRealm = null;
        UpdateStartupStatus();
        Save();
    }

    [RelayCommand]
    void ImportLegacyPresets()
    {
        try
        {
            if (!File.Exists(DotaSettingsStore.LegacyPath)) { Message = "没有找到旧版 Steam Route Tool 的设置文件"; return; }
            if (!settings.Presets.TryGetValue(SdrRealm.Global, out List<GamePreset>? global))
                settings.Presets[SdrRealm.Global] = global = [];
            int previous = global.Count;
            foreach (GamePreset preset in DotaSettingsStore.LoadLegacyPresets())
            {
                if (PresetLogic.Find(global, preset.Name) == null) { global.Add(preset); }
            }
            if (SelectedRealm.Value == SdrRealm.Global) { UpdatePresets(); }
            Message = $"已导入 {global.Count - previous} 个国际服 Dota 2 预设";
            Save();
        }
        catch (Exception ex) when (DiagnosticsViewModel.StorageError(ex)) { Message = $"导入预设失败 · {ex.Message}"; }
    }

    [RelayCommand]
    Task ApplyAsync()
    {
        SdrRealm realm = SelectedRealm.Value;
        GamePreset draft = selectedDraftChanged || !settings.Drafts.TryGetValue(realm, out GamePreset? saved) ? Capture("") : saved;
        settings.Drafts[realm] = draft;
        selectedDraftChanged = false;
        return ApplyProfileAsync(realm, draft);
    }

    [RelayCommand]
    async Task ClearAsync()
    {
        await firewallGate.WaitAsync();
        IsApplying = true;
        try
        {
            await Task.Run(firewall.Clear);
            settings.AppliedRealm = null;
            settings.AppliedProfile = null;
            verifySavedProfile = false;
            AppliedRelays = new HashSet<Relay>();
            UpdateAppliedStatus();
            AppliedChanged?.Invoke();
            Message = "已清除 Dota 2 网络助手的屏蔽规则";
            Save();
        }
        catch (Exception ex) when (IsFirewallError(ex)) { Message = $"清除规则失败 · {ex.Message}"; }
        finally { IsApplying = false; firewallGate.Release(); }
    }

    // Re-read the active intent inside the gate. A queued refresh must not restore a preset
    // that the user replaced or cleared while a previous COM operation was in progress.
    async Task ApplyProfileAsync(SdrRealm realm, GamePreset preset, bool reconcile = false, bool onGameStart = false)
    {
        await firewallGate.WaitAsync();
        IsApplying = true;
        try
        {
            if (reconcile)
            {
                if (settings.AppliedRealm != realm || settings.AppliedProfile is not { } active) { return; }
                preset = active;
            }
            if (onGameStart && (settings.StartupRealm != realm ||
                !string.Equals(settings.StartupPresets.GetValueOrDefault(realm), preset.Name, StringComparison.OrdinalIgnoreCase)))
                return;
            if (DotaInstall.Validate(GamePath) is not string exe) { Message = "请先选择有效的 dota2.exe"; return; }
            Pop[] pops = GetPops(realm).ToArray();
            HashSet<Relay> blocked = PresetLogic.Resolve(preset, pops);
            await Task.Run(() => firewall.Apply(exe, pops, blocked));
            verifySavedProfile = false;
            settings.GamePath = exe;
            settings.AppliedRealm = realm;
            settings.AppliedProfile = preset;
            AppliedRelays = blocked;
            UpdateAppliedStatus();
            AppliedChanged?.Invoke();
            Message = $"已应用 {realm.DisplayName()} 的 Dota 2 屏蔽规则";
            Save();
        }
        catch (Exception ex) when (IsFirewallError(ex)) { Message = $"应用规则失败 · {ex.Message}"; }
        finally { IsApplying = false; firewallGate.Release(); }
    }

    internal async Task OnRefreshAsync(SdrRealm realm)
    {
        if (SelectedRealm.Value == realm)
        {
            RememberDraft(realm);
            BuildGroups(settings.Drafts.GetValueOrDefault(realm) ??
                (settings.AppliedRealm == realm ? settings.AppliedProfile : null));
        }
        if (settings.AppliedRealm == realm && settings.AppliedProfile is { } profile)
            await ApplyProfileAsync(realm, profile, reconcile: true);
    }

    public async Task CheckGameAsync()
    {
        if (watching) { return; }
        string? exe = DotaInstall.Validate(GamePath);
        if (exe is null) { dotaWasRunning = null; return; }
        watching = true;
        try
        {
            if (verifySavedProfile && settings.AppliedRealm is { } previousRealm && settings.AppliedProfile is { } previous)
            {
                // Retry failures on the next config refresh, not on every four-second process poll.
                if (dotaWasRunning is null) { await ApplyProfileAsync(previousRealm, previous, reconcile: true); }
            }
            bool running = await Task.Run(() => DotaInstall.IsRunning(exe));
            if (!string.Equals(exe, GamePath, StringComparison.OrdinalIgnoreCase)) { return; }
            bool started = dotaWasRunning == false && running;
            dotaWasRunning = running;
            if (started && settings.StartupRealm is SdrRealm realm &&
                settings.StartupPresets.TryGetValue(realm, out string? name) &&
                PresetLogic.Find(settings.Presets.GetValueOrDefault(realm) ?? [], name) is { } preset)
                await ApplyProfileAsync(realm, preset, onGameStart: true);
        }
        finally { watching = false; }
    }

    void Save()
    {
        try { store.Save(settings); }
        catch (Exception ex) when (DiagnosticsViewModel.StorageError(ex)) { Message = $"保存设置失败 · {ex.Message}"; }
    }

    static bool IsFirewallError(Exception ex) => DiagnosticsViewModel.StorageError(ex) ||
        ex is System.Runtime.InteropServices.COMException or System.Security.SecurityException;
}
