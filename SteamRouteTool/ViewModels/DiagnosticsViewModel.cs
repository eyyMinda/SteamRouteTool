using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;
using SteamRouteTool.Models;
using SteamRouteTool.Services;

namespace SteamRouteTool.ViewModels;

public sealed record RealmChoice(SdrRealm Value)
{
    public string Name => Value.DisplayName();
    public static IReadOnlyList<RealmChoice> All { get; } = [new(SdrRealm.Global), new(SdrRealm.China)];
}

public sealed partial class DiagnosticsViewModel : ObservableObject, IDisposable
{
    readonly SdrCatalog catalog;
    readonly ManagementViewModel management;
    readonly PingService ping = new();
    readonly CancellationTokenSource lifetime = new();
    readonly Dictionary<SdrRealm, (IReadOnlyDictionary<string, int?> Samples, DateTimeOffset Time)> measurements = [];
    readonly Dictionary<SdrRealm, int> failures = [];
    readonly Dictionary<SdrRealm, DateTimeOffset> due = [];
    readonly HashSet<SdrRealm> refreshing = [];
    CancellationTokenSource? currentPing;
    SdrRealm? measuringRealm;
    IReadOnlyDictionary<string, int?>? partialSamples;
    int addressCount;
    int measureRequest;
    SdrSnapshot? snapshot;
    bool loading;

    public DiagnosticsViewModel(SdrCatalog catalog, ManagementViewModel management)
    {
        this.catalog = catalog;
        this.management = management;
        management.AppliedChanged += UpdateRows;
        foreach (RealmChoice option in Realms)
        {
            if (catalog.LastCheck(option.Value) is { Error: null } check) { due[option.Value] = check.At.AddHours(1); }
        }
        LoadSnapshot();
    }

    public IReadOnlyList<RealmChoice> Realms => RealmChoice.All;
    [ObservableProperty] RealmChoice selectedRealm = RealmChoice.All[0];
    [ObservableProperty] Destination? selectedDestination;
    [ObservableProperty] IReadOnlyList<Destination> destinations = [];
    [ObservableProperty] IReadOnlyList<RouteEstimate> rows = [];
    [ObservableProperty] string snapshotStatus = "";
    [ObservableProperty] string refreshStatus = "";
    [ObservableProperty] string resultStatus = "";
    [ObservableProperty] string message = "";
    [ObservableProperty] bool isMeasuring;

    partial void OnSelectedRealmChanged(RealmChoice value)
    {
        if (value is null) { return; }
        currentPing?.Cancel();
        LoadSnapshot();
        _ = MeasureIfStaleAsync();
    }

    partial void OnSelectedDestinationChanged(Destination? value)
    {
        if (!loading && value != null)
        {
            UpdateRows();
            _ = MeasureIfStaleAsync();
        }
    }

    void LoadSnapshot()
    {
        SdrRealm realm = SelectedRealm.Value;
        SdrSnapshot next = catalog.Get(realm);
        string? selectedName = SelectedDestination?.Name;
        snapshot = next;
        loading = true;
        Destinations = DestinationRoutes.List(next);
        SelectedDestination = Destinations.FirstOrDefault(item => item.Name == selectedName) ?? Destinations.FirstOrDefault();
        loading = false;
        SnapshotStatus = $"{realm.DisplayName()} · 版本 {next.Topology.Revision} · {next.Source} · {Stamp(next.Fetched)}";
        var check = catalog.LastCheck(realm);
        RefreshStatus = refreshing.Contains(realm) ? "正在检查 Steam 配置…"
            : check is { } last ? $"最近检查 {Stamp(last.At)} · {last.Error ?? "成功"}" : "尚未在线检查";
        UpdateRows();
    }

    void UpdateRows()
    {
        if (snapshot is not { } current || SelectedDestination is not { } target)
        {
            Rows = [];
            ResultStatus = "没有可用的目的地";
            return;
        }
        var result = measurements.GetValueOrDefault(current.Realm);
        var samples = measuringRealm == current.Realm ? partialSamples : result.Samples;
        Rows = DestinationRoutes.Estimate(current.Topology, target, samples ?? new Dictionary<string, int?>(), management.AppliedRelays);
        int available = Rows.Count(row => !row.Blocked && row.TotalMs.HasValue);
        int blocked = Rows.Count(row => row.Blocked);
        string time = result.Samples is null ? "尚未测速" : $"实测于 {Stamp(result.Time)}";
        if (measuringRealm == current.Realm) { time = $"已测 {partialSamples?.Count ?? 0}/{addressCount} 个地址"; }
        ResultStatus = $"{Rows.Count} 个候选组合 · {available} 条可估算 · {Rows.Count - available - blocked} 条缺数据 · {blocked} 条已屏蔽 · {time}";
    }

    public async Task MeasureIfStaleAsync()
    {
        int request = ++measureRequest;
        SdrRealm realm = SelectedRealm.Value;
        if (currentPing != null && measuringRealm == realm && !currentPing.IsCancellationRequested) { return; }
        if (MeasureCommand.ExecutionTask is { IsCompleted: false } previous) { await previous; }
        if (request != measureRequest || lifetime.IsCancellationRequested || SelectedRealm.Value != realm) { return; }
        if (!measurements.TryGetValue(realm, out var result) || DateTimeOffset.UtcNow - result.Time > TimeSpan.FromMinutes(5))
            await MeasureCommand.ExecuteAsync(null);
    }

    [RelayCommand]
    async Task MeasureAsync()
    {
        if (snapshot is not { } current || currentPing != null || SelectedDestination is null) { return; }
        string[] addresses = current.Topology.Pops.Values.SelectMany(pop => pop.Relays).Select(relay => relay.Address).Distinct().ToArray();
        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        currentPing = cts;
        measuringRealm = current.Realm;
        addressCount = addresses.Length;
        System.Collections.Concurrent.ConcurrentDictionary<string, int?> samples = new();
        partialSamples = samples;
        IProgress<int> progress = new Progress<int>(_ =>
        {
            if (ReferenceEquals(currentPing, cts) && !cts.IsCancellationRequested) { UpdateRows(); }
        });
        IsMeasuring = true;
        Message = "";
        UpdateRows();
        try
        {
            await Parallel.ForEachAsync(addresses, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = cts.Token },
                async (address, token) =>
                {
                    List<int> observed = [];
                    for (int i = 0; i < 3; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        if (await ping.PingQuicklyAsync(address) is int ms) { observed.Add(ms); }
                    }
                    observed.Sort();
                    samples[address] = observed.Count == 0 ? null : (observed[(observed.Count - 1) / 2] + observed[observed.Count / 2]) / 2;
                    if (samples.Count % 4 == 0) { progress.Report(samples.Count); }
                });
            measurements[current.Realm] = (samples, DateTimeOffset.UtcNow);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex) when (ex is System.Net.NetworkInformation.PingException or System.Net.Sockets.SocketException or UnauthorizedAccessException)
        {
            Message = $"本机测速失败 · {ex.Message}";
        }
        finally
        {
            currentPing = null;
            measuringRealm = null;
            partialSamples = null;
            IsMeasuring = false;
            UpdateRows();
        }
    }

    [RelayCommand]
    void CancelMeasurement()
    {
        measureRequest++;
        currentPing?.Cancel();
    }

    [RelayCommand]
    Task RefreshAsync() => RefreshRealmAsync(SelectedRealm.Value, force: true);

    public Task RefreshDueAsync() => Task.WhenAll(Realms.Select(option => RefreshRealmAsync(option.Value)));

    async Task RefreshRealmAsync(SdrRealm realm, bool force = false)
    {
        if (lifetime.IsCancellationRequested || (!force && DateTimeOffset.UtcNow < due.GetValueOrDefault(realm)) || !refreshing.Add(realm))
            return;
        if (SelectedRealm.Value == realm) { RefreshStatus = "正在检查 Steam 配置…"; }
        try
        {
            SdrSnapshot? updated = await catalog.RefreshAsync(realm, lifetime.Token);
            if (updated is not null)
            {
                failures.Remove(realm);
                due[realm] = DateTimeOffset.UtcNow.AddHours(1);
                await management.OnRefreshAsync(realm);
            }
            else { SetRetry(realm); }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (StorageError(ex))
        {
            SetRetry(realm);
            if (SelectedRealm.Value == realm) { Message = $"配置检查失败 · {ex.Message}"; }
        }
        finally
        {
            refreshing.Remove(realm);
            if (!lifetime.IsCancellationRequested && SelectedRealm.Value == realm)
            {
                try { LoadSnapshot(); }
                catch (Exception ex) when (StorageError(ex)) { RefreshStatus = $"读取数据库失败 · {ex.Message}"; }
            }
        }
    }

    void SetRetry(SdrRealm realm)
    {
        int attempt = failures[realm] = Math.Min(failures.GetValueOrDefault(realm) + 1, 4);
        int[] minutes = [5, 15, 30, 60];
        due[realm] = DateTimeOffset.UtcNow.AddMinutes(minutes[attempt - 1]);
    }

    [RelayCommand]
    async Task ImportSnapshotAsync()
    {
        SdrRealm realm = SelectedRealm.Value;
        OpenFileDialog picker = new() { Filter = "SDR 快照 (*.json)|*.json", CheckFileExists = true };
        if (picker.ShowDialog() != true) { return; }
        try
        {
            await catalog.ImportAsync(realm, picker.FileName);
            if (SelectedRealm.Value == realm) { LoadSnapshot(); }
            Message = "快照已保存，可用于线路诊断";
        }
        catch (Exception ex) when (StorageError(ex)) { Message = $"导入失败 · {ex.Message}"; }
    }

    [RelayCommand]
    async Task ExportSnapshotAsync()
    {
        SdrRealm realm = SelectedRealm.Value;
        SaveFileDialog picker = new() { Filter = "SDR 快照 (*.json)|*.json", FileName = $"dota2-{realm.WireName()}.json" };
        if (picker.ShowDialog() != true) { return; }
        try
        {
            await catalog.ExportAsync(realm, picker.FileName);
            Message = "快照已导出";
        }
        catch (Exception ex) when (StorageError(ex)) { Message = $"导出失败 · {ex.Message}"; }
    }

    internal static bool StorageError(Exception ex) =>
        SdrConfigClient.IsConfigError(ex) || ex is SqliteException or UnauthorizedAccessException;

    static string Stamp(DateTimeOffset value) => value.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    public void Dispose() => lifetime.Cancel();
}
