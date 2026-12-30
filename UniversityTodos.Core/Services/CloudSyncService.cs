using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using UniversityTodos.Models;

namespace UniversityTodos.Services;

/// <summary>云同步 Token 加密存储（Windows DPAPI / Android Keystore）。</summary>
public sealed class CloudSyncTokenStore
{
    private readonly string _path;

    public CloudSyncTokenStore(string? directory = null)
    {
        var dir = directory ?? AppPaths.DataDirectory;
        _path = Path.Combine(dir, "cloud-sync-token.json");
    }

    public async Task<string> LoadAsync(CancellationToken ct = default)
    {
        var file = await ProtectedJsonStore.LoadAsync(
            _path,
            AppJsonContext.Default.CloudSyncTokenFile,
            allowPlaintext: true,
            ct: ct).ConfigureAwait(false);
        return (file?.Token ?? string.Empty).Trim();
    }

    public async Task SaveAsync(string token, CancellationToken ct = default)
    {
        var clean = (token ?? string.Empty).Trim();
        if (clean.Length == 0)
        {
            Clear();
            return;
        }
        await ProtectedJsonStore.SaveAsync(
            _path,
            new CloudSyncTokenFile { Token = clean },
            AppJsonContext.Default.CloudSyncTokenFile,
            allowPlaintextFallback: true,
            ct: ct).ConfigureAwait(false);
    }

    public void Clear()
    {
        try
        {
            if (File.Exists(_path)) File.Delete(_path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>云同步本地游标与离线待推送队列持久化（<c>cloud-sync-state.json</c>）。</summary>
public sealed class CloudSyncStateStore
{
    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public CloudSyncStateStore(string? directory = null)
    {
        var dir = directory ?? AppPaths.DataDirectory;
        _path = Path.Combine(dir, "cloud-sync-state.json");
    }

    public async Task<CloudSyncLocalState> LoadAsync(CancellationToken ct = default)
    {
        if (!File.Exists(_path)) return new CloudSyncLocalState();
        try
        {
            var text = await File.ReadAllTextAsync(_path, ct).ConfigureAwait(false);
            var state = JsonSerializer.Deserialize(text, AppJsonContext.Default.CloudSyncLocalState)
                        ?? new CloudSyncLocalState();
            state.RecordRevs ??= new Dictionary<string, long>(StringComparer.Ordinal);
            state.Pending ??= new Dictionary<string, CloudSyncPendingEntry>(StringComparer.Ordinal);
            return state;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new CloudSyncLocalState();
        }
    }

    public async Task SaveAsync(CloudSyncLocalState state, CancellationToken ct = default)
    {
        if (DataCompatibility.IsReadOnly) return;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (DataCompatibility.IsReadOnly) return;
            var json = JsonSerializer.Serialize(state, AppJsonContext.Default.CloudSyncLocalState);
            await AtomicFileStore.WriteTextAsync(_path, () => json, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 写盘失败不影响当次使用
        }
        finally
        {
            _gate.Release();
        }
    }
}

/// <summary>云同步 HTTP 客户端（对接 <c>GET /v1/health</c> 与 <c>POST /v1/sync</c>）。</summary>
public sealed class CloudSyncClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly HttpClient _sseHttp;
    private readonly bool _ownsClient;

    public CloudSyncClient(HttpMessageHandler? handler = null)
    {
        if (handler is not null)
        {
            _http = new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
            _sseHttp = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
            _ownsClient = true;
        }
        else
        {
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            _sseHttp = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            _ownsClient = true;
        }
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("UniversityTodos-Sync/1");
        _sseHttp.DefaultRequestHeaders.UserAgent.ParseAdd("UniversityTodos-Sync/1");
    }

    public async Task<CloudSyncHealthResponse> CheckHealthAsync(
        string serverUrl, string token, CancellationToken ct = default)
    {
        var baseUrl = CloudSyncProtocol.NormalizeServerUrl(serverUrl);
        var cleanToken = ValidateToken(token);

        using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/v1/health");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cleanToken);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        EnsureSuccess(resp, body);

        return JsonSerializer.Deserialize(body, AppJsonContext.Default.CloudSyncHealthResponse)
               ?? throw new InvalidOperationException("服务端返回了空的健康检查响应");
    }

    public async Task<CloudSyncResponse> SyncAsync(
        string serverUrl, string token, string deviceId, CloudSyncRequest payload, CancellationToken ct = default)
    {
        var baseUrl = CloudSyncProtocol.NormalizeServerUrl(serverUrl);
        var cleanToken = ValidateToken(token);
        var cleanDeviceId = (deviceId ?? string.Empty).Trim();
        if (cleanDeviceId.Length == 0)
            throw new ArgumentException("设备标识无效");

        var json = JsonSerializer.Serialize(payload, AppJsonContext.Default.CloudSyncRequest);
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/sync")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cleanToken);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.TryAddWithoutValidation("X-Device-Id", cleanDeviceId);

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        EnsureSuccess(resp, body);

        return JsonSerializer.Deserialize(body, AppJsonContext.Default.CloudSyncResponse)
               ?? throw new InvalidOperationException("服务端返回了空的同步响应");
    }

    public async Task ListenEventsAsync(
        string serverUrl,
        string token,
        string deviceId,
        Action<bool>? onConnectedChanged,
        Func<string, CloudSyncEventPayload, Task> onEvent,
        CancellationToken ct)
    {
        var baseUrl = CloudSyncProtocol.NormalizeServerUrl(serverUrl);
        var cleanToken = ValidateToken(token);
        var cleanDeviceId = (deviceId ?? string.Empty).Trim();
        if (cleanDeviceId.Length == 0)
            throw new ArgumentException("设备标识无效");

        using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/v1/events");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cleanToken);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        req.Headers.TryAddWithoutValidation("X-Device-Id", cleanDeviceId);

        using var resp = await _sseHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            EnsureSuccess(resp, errBody);
        }

        onConnectedChanged?.Invoke(true);
        try
        {
            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);

            var currentEvent = "message";
            var dataBuilder = new StringBuilder();

            while (!ct.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null) break;

                if (line.Length == 0)
                {
                    if (dataBuilder.Length > 0)
                    {
                        var json = dataBuilder.ToString().Trim();
                        dataBuilder.Clear();
                        try
                        {
                            var payload = JsonSerializer.Deserialize(json, AppJsonContext.Default.CloudSyncEventPayload);
                            if (payload is not null)
                                await onEvent(currentEvent, payload).ConfigureAwait(false);
                        }
                        catch (JsonException) { }
                    }
                    currentEvent = "message";
                    continue;
                }

                if (line[0] == ':') continue;
                if (line.StartsWith("event:", StringComparison.Ordinal))
                    currentEvent = line[6..].Trim();
                else if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    if (dataBuilder.Length > 0) dataBuilder.Append('\n');
                    dataBuilder.Append(line[5..].TrimStart());
                }
            }
        }
        finally
        {
            onConnectedChanged?.Invoke(false);
        }
    }

    private static string ValidateToken(string token)
    {
        var clean = (token ?? string.Empty).Trim();
        if (clean.Length < 32)
            throw new ArgumentException("同步 Token 至少需要 32 个字符");
        return clean;
    }

    private static void EnsureSuccess(HttpResponseMessage resp, string body)
    {
        if (resp.IsSuccessStatusCode) return;
        string? serverMsg = null;
        try
        {
            var err = JsonSerializer.Deserialize(body, AppJsonContext.Default.CloudSyncErrorResponse);
            serverMsg = err?.Error;
        }
        catch (JsonException) { }

        var code = (int)resp.StatusCode;
        var detail = string.IsNullOrWhiteSpace(serverMsg) ? resp.ReasonPhrase : serverMsg;
        throw new HttpRequestException($"HTTP {code}：{detail}", null, resp.StatusCode);
    }

    public void Dispose()
    {
        if (_ownsClient)
        {
            _http.Dispose();
            _sseHttp.Dispose();
        }
    }
}

/// <summary>
/// 客户端双向增量同步引擎：管理本地脏队列、首次全量合并与远端增量落地。
/// </summary>
public sealed class CloudSyncEngine
{
    private readonly CloudSyncStateStore _stateStore;
    private readonly CloudSyncClient _client;
    private readonly Func<long> _nowMs;
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private CloudSyncLocalState _state = new();
    private bool _loaded;

    public CloudSyncEngine(
        CloudSyncStateStore? stateStore = null,
        CloudSyncClient? client = null,
        Func<long>? nowMs = null)
    {
        _stateStore = stateStore ?? new CloudSyncStateStore();
        _client = client ?? new CloudSyncClient();
        _nowMs = nowMs ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    public long CursorRev => _state.CursorRev;
    public long LastSyncedAtMs => _state.LastSyncedAtMs;
    public int PendingCount => _state.Pending.Count;

    public async Task LoadAsync(CancellationToken ct = default)
    {
        if (_loaded) return;
        await _syncLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_loaded) return;
            _state = await _stateStore.LoadAsync(ct).ConfigureAwait(false);
            _loaded = true;
        }
        finally
        {
            _syncLock.Release();
        }
    }

    public async Task ResetCursorAsync(CancellationToken ct = default)
    {
        await LoadAsync(ct).ConfigureAwait(false);
        await _syncLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _state.CursorRev = 0;
            _state.InitialSeeded = false;
            _state.LastSyncedExamHash = null;
            _state.RecordRevs.Clear();
            await _stateStore.SaveAsync(_state, ct).ConfigureAwait(false);
        }
        finally
        {
            _syncLock.Release();
        }
    }

    public async Task ClearLocalStateAsync(CancellationToken ct = default)
    {
        await LoadAsync(ct).ConfigureAwait(false);
        await _syncLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _state = new CloudSyncLocalState();
            await _stateStore.SaveAsync(_state, ct).ConfigureAwait(false);
        }
        finally
        {
            _syncLock.Release();
        }
    }

    public async Task RecordScheduleUpsertAsync(
        string? termStartDate,
        IReadOnlyList<PeriodSlot> periods,
        IReadOnlyList<PeriodScheduleProfile> periodSchedules,
        IReadOnlyList<ScheduleItem>? items = null,
        IReadOnlyList<ScheduleOverride>? overrides = null,
        int? totalWeeks = null,
        string? activeTimetableId = null,
        IReadOnlyList<NamedTimetable>? timetables = null,
        CancellationToken ct = default)
    {
        await LoadAsync(ct).ConfigureAwait(false);
        await _syncLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var key = CloudSyncProtocol.RecordKey(CloudSyncProtocol.KindSchedule, CloudSyncProtocol.ScheduleRecordId);
            _state.RecordRevs.TryGetValue(key, out var baseRev);
            _state.Pending[key] = new CloudSyncPendingEntry
            {
                Kind = CloudSyncProtocol.KindSchedule,
                Id = CloudSyncProtocol.ScheduleRecordId,
                BaseRev = baseRev,
                UpdatedAtMs = _nowMs(),
                Deleted = false,
                Schedule = ToSchedulePayload(
                    termStartDate, periods, periodSchedules,
                    items, overrides, totalWeeks, activeTimetableId, timetables),
            };
            await _stateStore.SaveAsync(_state, ct).ConfigureAwait(false);
        }
        finally
        {
            _syncLock.Release();
        }
    }

    public async Task RecordOverviewCardsUpsertAsync(
        IReadOnlyList<OverviewCardConfig> cards,
        CloudSyncAppConfigPayload? appConfig = null,
        IReadOnlyList<string>? widgetMiniCards = null,
        CancellationToken ct = default)
    {
        await LoadAsync(ct).ConfigureAwait(false);
        await _syncLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var key = CloudSyncProtocol.RecordKey(CloudSyncProtocol.KindOverviewCards, CloudSyncProtocol.OverviewCardsRecordId);
            _state.RecordRevs.TryGetValue(key, out var baseRev);
            _state.Pending[key] = new CloudSyncPendingEntry
            {
                Kind = CloudSyncProtocol.KindOverviewCards,
                Id = CloudSyncProtocol.OverviewCardsRecordId,
                BaseRev = baseRev,
                UpdatedAtMs = _nowMs(),
                Deleted = false,
                OverviewCards = ToOverviewCardsPayload(cards, widgetMiniCards, appConfig),
            };
            await _stateStore.SaveAsync(_state, ct).ConfigureAwait(false);
        }
        finally
        {
            _syncLock.Release();
        }
    }

    public async Task RecordManualUpsertAsync(TodoItem item, CancellationToken ct = default)
    {
        if (!item.IsManual || string.IsNullOrWhiteSpace(item.Id)) return;
        await LoadAsync(ct).ConfigureAwait(false);
        await _syncLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var key = CloudSyncProtocol.RecordKey(CloudSyncProtocol.KindManualTodo, item.Id);
            _state.RecordRevs.TryGetValue(key, out var baseRev);
            _state.Pending[key] = new CloudSyncPendingEntry
            {
                Kind = CloudSyncProtocol.KindManualTodo,
                Id = item.Id,
                BaseRev = baseRev,
                UpdatedAtMs = _nowMs(),
                Deleted = false,
                ManualTodo = ToPayload(item),
            };
            await _stateStore.SaveAsync(_state, ct).ConfigureAwait(false);
        }
        finally
        {
            _syncLock.Release();
        }
    }

    public async Task RecordManualDeleteAsync(string id, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        await LoadAsync(ct).ConfigureAwait(false);
        await _syncLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = _nowMs();
            var key = CloudSyncProtocol.RecordKey(CloudSyncProtocol.KindManualTodo, id);
            _state.RecordRevs.TryGetValue(key, out var baseRev);
            _state.Pending[key] = new CloudSyncPendingEntry
            {
                Kind = CloudSyncProtocol.KindManualTodo,
                Id = id,
                BaseRev = baseRev,
                UpdatedAtMs = now,
                Deleted = true,
            };

            foreach (var bucket in new[] { "done", "star", "myday" })
            {
                var fid = CloudSyncProtocol.FlagRecordId(bucket, id);
                var fkey = CloudSyncProtocol.RecordKey(CloudSyncProtocol.KindLocalFlag, fid);
                if (_state.RecordRevs.ContainsKey(fkey) || _state.Pending.ContainsKey(fkey))
                {
                    _state.RecordRevs.TryGetValue(fkey, out var fBaseRev);
                    _state.Pending[fkey] = new CloudSyncPendingEntry
                    {
                        Kind = CloudSyncProtocol.KindLocalFlag,
                        Id = fid,
                        BaseRev = fBaseRev,
                        UpdatedAtMs = now,
                        Deleted = false,
                        FlagEnabled = false,
                    };
                }
            }

            await _stateStore.SaveAsync(_state, ct).ConfigureAwait(false);
        }
        finally
        {
            _syncLock.Release();
        }
    }

    public async Task RecordLocalFlagAsync(string bucket, string targetId, bool enabled, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(targetId)) return;
        await LoadAsync(ct).ConfigureAwait(false);
        await _syncLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var id = CloudSyncProtocol.FlagRecordId(bucket, targetId);
            var key = CloudSyncProtocol.RecordKey(CloudSyncProtocol.KindLocalFlag, id);
            _state.RecordRevs.TryGetValue(key, out var baseRev);
            _state.Pending[key] = new CloudSyncPendingEntry
            {
                Kind = CloudSyncProtocol.KindLocalFlag,
                Id = id,
                BaseRev = baseRev,
                UpdatedAtMs = _nowMs(),
                Deleted = false,
                FlagEnabled = enabled,
            };
            await _stateStore.SaveAsync(_state, ct).ConfigureAwait(false);
        }
        finally
        {
            _syncLock.Release();
        }
    }

    public Task<CloudSyncHealthResponse> CheckHealthAsync(
        string serverUrl, string token, CancellationToken ct = default) =>
        _client.CheckHealthAsync(serverUrl, token, ct);

    public Task ListenEventsAsync(
        string serverUrl,
        string token,
        string deviceId,
        Action<bool>? onConnectedChanged,
        Func<string, CloudSyncEventPayload, Task> onEvent,
        CancellationToken ct) =>
        _client.ListenEventsAsync(serverUrl, token, deviceId, onConnectedChanged, onEvent, ct);

    public Task<CloudSyncOutcome> SyncOnceAsync(
        string serverUrl,
        string token,
        string deviceId,
        List<TodoItem> manualTodos,
        LocalState localState,
        CancellationToken ct = default) =>
        SyncOnceAsync(
            serverUrl,
            token,
            deviceId,
            new CloudSyncDataBag { ManualTodos = manualTodos, LocalState = localState },
            new CloudSyncScope(ManualTodos: true, PeriodSchedules: false, OverviewCards: false),
            ct);

    /// <summary>
    /// 执行一轮双向增量同步：
    /// 1) 首次接入时按启用范围自动把本机既有数据纳入待推批次；
    /// 2) 调用 <c>POST /v1/sync</c>；
    /// 3) 更新游标与各记录 rev，并把远端增量合并回 <paramref name="bag"/>。
    /// </summary>
    public async Task<CloudSyncOutcome> SyncOnceAsync(
        string serverUrl,
        string token,
        string deviceId,
        CloudSyncDataBag bag,
        CloudSyncScope scope,
        CancellationToken ct = default)
    {
        await LoadAsync(ct).ConfigureAwait(false);
        await _syncLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var manualChanged = false;
            var flagChanged = false;
            var scheduleChanged = false;
            var overviewCardsChanged = false;
            var appConfigChanged = false;
            var pushedAccepted = 0;
            var pulledCount = 0;
            var appliedManualDeltas = new List<CloudSyncRemoteChange>();
            var appliedFlagDeltas = new List<CloudSyncRemoteChange>();

            var remoteScheduleHadCourses = false;

            void ApplyRemoteBatch(IEnumerable<CloudSyncRemoteChange>? remotes, HashSet<string>? seenKeys, bool isInitialPull = false)
            {
                foreach (var remote in remotes ?? [])
                {
                    var key = CloudSyncProtocol.RecordKey(remote.Kind, remote.Id);
                    seenKeys?.Add(key);
                    var hadPrevRev = _state.RecordRevs.ContainsKey(key);
                    if (remote.Rev > 0) _state.RecordRevs[key] = remote.Rev;

                    if (!IsAllowedByScope(remote.Kind, scope)) continue;
                    // 若本地存在尚未送达服务端的新待推修改，保留本地挂起态不被旧远端覆盖
                    if (_state.Pending.ContainsKey(key)) continue;
                    pulledCount++;

                    if (string.Equals(remote.Kind, CloudSyncProtocol.KindManualTodo, StringComparison.Ordinal))
                    {
                        if (ApplyRemoteManualTodoDelta(bag.ManualTodos, remote))
                        {
                            manualChanged = true;
                            appliedManualDeltas.Add(remote);
                        }
                    }
                    else if (string.Equals(remote.Kind, CloudSyncProtocol.KindLocalFlag, StringComparison.Ordinal))
                    {
                        if (ApplyRemoteLocalFlagDelta(bag.LocalState, remote))
                        {
                            flagChanged = true;
                            appliedFlagDeltas.Add(remote);
                        }
                    }
                    else if (string.Equals(remote.Kind, CloudSyncProtocol.KindSchedule, StringComparison.Ordinal)
                             && string.Equals(remote.Id, CloudSyncProtocol.ScheduleRecordId, StringComparison.Ordinal))
                    {
                        if (ApplyRemoteSchedule(bag, remote, protectNonEmptyLocalCourses: isInitialPull || !hadPrevRev, out var remoteHasNonEmptyCourses))
                            scheduleChanged = true;
                        if (remoteHasNonEmptyCourses)
                            remoteScheduleHadCourses = true;
                    }
                    else if (string.Equals(remote.Kind, CloudSyncProtocol.KindOverviewCards, StringComparison.Ordinal)
                             && string.Equals(remote.Id, CloudSyncProtocol.OverviewCardsRecordId, StringComparison.Ordinal))
                    {
                        var (cardsUpdated, configUpdated) = ApplyRemoteOverviewCards(bag, remote);
                        if (cardsUpdated) overviewCardsChanged = true;
                        if (configUpdated) appConfigChanged = true;
                    }
                }
            }

            // 首次接入或重置游标（CursorRev == 0 && !InitialSeeded）采用 Pull-First：
            // 先拉取远端已有全量记录（含已删除墓碑），再仅对远端完全不存在的 key 补种本地初始数据。
            // 这样新设备登录或重置游标绝不会用本地默认空课表/默认卡片覆盖老设备的云端数据，也不会复活已删自建待办。
            if (!_state.InitialSeeded && _state.CursorRev == 0)
            {
                var pullResp = await _client.SyncAsync(
                    serverUrl,
                    token,
                    deviceId,
                    new CloudSyncRequest
                    {
                        Protocol = CloudSyncProtocol.Version,
                        CursorRev = 0,
                        Changes = [],
                    },
                    ct).ConfigureAwait(false);

                var remoteKeys = new HashSet<string>(StringComparer.Ordinal);
                ApplyRemoteBatch(pullResp.Changes, remoteKeys, isInitialPull: true);
                if (pullResp.ServerRev > _state.CursorRev)
                    _state.CursorRev = pullResp.ServerRev;

                SeedInitialPending(bag, scope, _nowMs(), remoteKeys, remoteScheduleHadCourses);
                _state.InitialSeeded = true;

                // 若本机没有任何需要上推的条目，一轮 Pull-First 即已完成，省去一次空 POST。
                var hasOutgoingAfterSeed = _state.Pending.Values.Any(e => IsAllowedByScope(e.Kind, scope));
                if (!hasOutgoingAfterSeed)
                {
                    if (bag.AppConfig?.ExamCache is { Items.Count: > 0 } syncedExamPullOnly)
                        _state.LastSyncedExamHash = ComputeExamCacheHash(syncedExamPullOnly);
                    _state.LastSyncedAtMs = _nowMs();
                    await _stateStore.SaveAsync(_state, ct).ConfigureAwait(false);
                    var pullOnlyMsg = $"同步完成（版本 #{_state.CursorRev}，推送 0 条，拉取 {pulledCount} 条）";
                    return new CloudSyncOutcome(
                        true, manualChanged, flagChanged, scheduleChanged, overviewCardsChanged,
                        0, pulledCount, _state.CursorRev, pullOnlyMsg, appConfigChanged,
                        appliedManualDeltas, appliedFlagDeltas);
                }
            }
            else if (scope.OverviewCards && bag.AppConfig?.ExamCache is { Items.Count: > 0 } localExams)
            {
                // 已初始化过云同步的老设备升级后，若本地已有考试缓存且尚未上推过该指纹，自动补推一次 overview_cards。
                var overviewKey = CloudSyncProtocol.RecordKey(
                    CloudSyncProtocol.KindOverviewCards, CloudSyncProtocol.OverviewCardsRecordId);
                var examHash = ComputeExamCacheHash(localExams);
                if (!string.Equals(examHash, _state.LastSyncedExamHash, StringComparison.Ordinal)
                    && !_state.Pending.ContainsKey(overviewKey))
                {
                    _state.Pending[overviewKey] = new CloudSyncPendingEntry
                    {
                        Kind = CloudSyncProtocol.KindOverviewCards,
                        Id = CloudSyncProtocol.OverviewCardsRecordId,
                        BaseRev = _state.RecordRevs.GetValueOrDefault(overviewKey),
                        UpdatedAtMs = _nowMs(),
                        Deleted = false,
                        OverviewCards = ToOverviewCardsPayload(bag.OverviewCards, bag.WidgetMiniCards, bag.AppConfig),
                    };
                }
            }

            var outgoingSnapshots = _state.Pending.Values
                .Where(e => IsAllowedByScope(e.Kind, scope))
                .OrderBy(e => e.UpdatedAtMs)
                .Take(500)
                .ToList();

            var req = new CloudSyncRequest
            {
                Protocol = CloudSyncProtocol.Version,
                CursorRev = _state.CursorRev,
                Changes = outgoingSnapshots.Select(ToWireChange).ToList(),
            };

            var resp = await _client.SyncAsync(serverUrl, token, deviceId, req, ct).ConfigureAwait(false);

            // 1) 处理 ACK：清理未在途被再次修改的待推条目
            var sentTimestamps = outgoingSnapshots.ToDictionary(
                e => CloudSyncProtocol.RecordKey(e.Kind, e.Id),
                e => e.UpdatedAtMs,
                StringComparer.Ordinal);

            foreach (var ack in resp.Acks ?? [])
            {
                var key = CloudSyncProtocol.RecordKey(ack.Kind, ack.Id);
                if (ack.Rev > 0) _state.RecordRevs[key] = ack.Rev;
                if (ack.Accepted) pushedAccepted++;

                if (_state.Pending.TryGetValue(key, out var cur)
                    && sentTimestamps.TryGetValue(key, out var sentTs)
                    && cur.UpdatedAtMs == sentTs)
                {
                    _state.Pending.Remove(key);
                }
            }

            // 2) 合并远端增量（包含冲突胜出条目）
            ApplyRemoteBatch(resp.Changes, seenKeys: null);

            if (resp.ServerRev > _state.CursorRev)
                _state.CursorRev = resp.ServerRev;
            _state.InitialSeeded = true;
            if (bag.AppConfig?.ExamCache is { Items.Count: > 0 } syncedExams)
                _state.LastSyncedExamHash = ComputeExamCacheHash(syncedExams);
            _state.LastSyncedAtMs = _nowMs();
            await _stateStore.SaveAsync(_state, ct).ConfigureAwait(false);

            var msg = $"同步完成（版本 #{_state.CursorRev}，推送 {pushedAccepted} 条，拉取 {pulledCount} 条）";
            return new CloudSyncOutcome(
                true, manualChanged, flagChanged, scheduleChanged, overviewCardsChanged,
                pushedAccepted, pulledCount, _state.CursorRev, msg, appConfigChanged,
                appliedManualDeltas, appliedFlagDeltas);
        }
        finally
        {
            _syncLock.Release();
        }
    }

    private static string ComputeExamCacheHash(ExamCacheFile cache)
    {
        var json = JsonSerializer.Serialize(cache, AppJsonContext.Default.ExamCacheFile);
        var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(json));
        return Convert.ToHexString(bytes);
    }

    private static bool IsAllowedByScope(string kind, CloudSyncScope scope) => kind switch
    {
        CloudSyncProtocol.KindManualTodo or CloudSyncProtocol.KindLocalFlag => scope.ManualTodos,
        CloudSyncProtocol.KindSchedule => scope.PeriodSchedules,
        CloudSyncProtocol.KindOverviewCards => scope.OverviewCards,
        _ => false,
    };

    private void SeedInitialPending(
        CloudSyncDataBag bag,
        CloudSyncScope scope,
        long nowMs,
        HashSet<string>? existingRemoteKeys = null,
        bool remoteScheduleHadCourses = false)
    {
        bool Skip(string key) =>
            _state.Pending.ContainsKey(key)
            || (existingRemoteKeys is not null && existingRemoteKeys.Contains(key));

        if (scope.ManualTodos)
        {
            foreach (var item in bag.ManualTodos)
            {
                if (!item.IsManual || string.IsNullOrWhiteSpace(item.Id)) continue;
                var key = CloudSyncProtocol.RecordKey(CloudSyncProtocol.KindManualTodo, item.Id);
                if (Skip(key)) continue;
                _state.Pending[key] = new CloudSyncPendingEntry
                {
                    Kind = CloudSyncProtocol.KindManualTodo,
                    Id = item.Id,
                    BaseRev = 0,
                    UpdatedAtMs = nowMs,
                    Deleted = false,
                    ManualTodo = ToPayload(item),
                };
            }

            SeedBucket("done", bag.LocalState.Done, nowMs, existingRemoteKeys);
            SeedBucket("read", bag.LocalState.ReadAnnouncements, nowMs, existingRemoteKeys);
            SeedBucket("star", bag.LocalState.Starred, nowMs, existingRemoteKeys);
            SeedBucket("myday", bag.LocalState.InMyDay, nowMs, existingRemoteKeys);
        }

        if (scope.PeriodSchedules
            && (bag.Periods.Count > 0
                || bag.PeriodSchedules.Count > 0
                || !string.IsNullOrWhiteSpace(bag.TermStartDate)
                || bag.ScheduleItems is { Count: > 0 }
                || bag.ScheduleOverrides is { Count: > 0 }
                || bag.NamedTimetables is { Count: > 0 }))
        {
            var skey = CloudSyncProtocol.RecordKey(CloudSyncProtocol.KindSchedule, CloudSyncProtocol.ScheduleRecordId);
            var localHasCourses = (bag.ScheduleItems is { Count: > 0 })
                                  || (bag.NamedTimetables is { Count: > 0 } && bag.NamedTimetables.Any(t => t.Items.Count > 0));
            var shouldPromoteLocalCourses = localHasCourses && !remoteScheduleHadCourses && !_state.Pending.ContainsKey(skey);
            if (!Skip(skey) || shouldPromoteLocalCourses)
            {
                _state.Pending[skey] = new CloudSyncPendingEntry
                {
                    Kind = CloudSyncProtocol.KindSchedule,
                    Id = CloudSyncProtocol.ScheduleRecordId,
                    BaseRev = _state.RecordRevs.GetValueOrDefault(skey),
                    UpdatedAtMs = nowMs,
                    Deleted = false,
                    Schedule = ToSchedulePayload(
                        bag.TermStartDate, bag.Periods, bag.PeriodSchedules,
                        bag.ScheduleItems, bag.ScheduleOverrides, bag.TotalWeeks,
                        bag.ActiveTimetableId, bag.NamedTimetables),
                };
            }
        }

        if (scope.OverviewCards && (bag.OverviewCards.Count > 0 || bag.AppConfig is not null))
        {
            var okey = CloudSyncProtocol.RecordKey(CloudSyncProtocol.KindOverviewCards, CloudSyncProtocol.OverviewCardsRecordId);
            if (!Skip(okey))
            {
                _state.Pending[okey] = new CloudSyncPendingEntry
                {
                    Kind = CloudSyncProtocol.KindOverviewCards,
                    Id = CloudSyncProtocol.OverviewCardsRecordId,
                    BaseRev = 0,
                    UpdatedAtMs = nowMs,
                    Deleted = false,
                    OverviewCards = ToOverviewCardsPayload(bag.OverviewCards, bag.WidgetMiniCards, bag.AppConfig),
                };
            }
        }
    }

    private void SeedBucket(string bucket, IEnumerable<string> ids, long nowMs, HashSet<string>? existingRemoteKeys)
    {
        foreach (var targetId in ids)
        {
            if (string.IsNullOrWhiteSpace(targetId)) continue;
            var id = CloudSyncProtocol.FlagRecordId(bucket, targetId);
            var key = CloudSyncProtocol.RecordKey(CloudSyncProtocol.KindLocalFlag, id);
            if (_state.Pending.ContainsKey(key)) continue;
            if (existingRemoteKeys is not null && existingRemoteKeys.Contains(key)) continue;
            _state.Pending[key] = new CloudSyncPendingEntry
            {
                Kind = CloudSyncProtocol.KindLocalFlag,
                Id = id,
                BaseRev = 0,
                UpdatedAtMs = nowMs,
                Deleted = false,
                FlagEnabled = true,
            };
        }
    }

    private static CloudSyncWireChange ToWireChange(CloudSyncPendingEntry entry)
    {
        JsonElement? payload = null;
        if (!entry.Deleted)
        {
            if (entry.Kind == CloudSyncProtocol.KindManualTodo && entry.ManualTodo is not null)
            {
                payload = JsonSerializer.SerializeToElement(
                    entry.ManualTodo, AppJsonContext.Default.CloudSyncManualTodoPayload);
            }
            else if (entry.Kind == CloudSyncProtocol.KindLocalFlag && entry.FlagEnabled is { } enabled)
            {
                payload = JsonSerializer.SerializeToElement(
                    new CloudSyncLocalFlagPayload { Enabled = enabled },
                    AppJsonContext.Default.CloudSyncLocalFlagPayload);
            }
            else if (entry.Kind == CloudSyncProtocol.KindSchedule && entry.Schedule is not null)
            {
                payload = JsonSerializer.SerializeToElement(
                    entry.Schedule,
                    AppJsonContext.Default.CloudSyncSchedulePayload);
            }
            else if (entry.Kind == CloudSyncProtocol.KindOverviewCards && entry.OverviewCards is not null)
            {
                payload = JsonSerializer.SerializeToElement(
                    entry.OverviewCards,
                    AppJsonContext.Default.CloudSyncOverviewCardsPayload);
            }
        }

        return new CloudSyncWireChange
        {
            Kind = entry.Kind,
            Id = entry.Id,
            BaseRev = entry.BaseRev,
            UpdatedAtMs = entry.UpdatedAtMs,
            Deleted = entry.Deleted,
            Payload = payload,
        };
    }

    private static CloudSyncManualTodoPayload ToPayload(TodoItem item) => new()
    {
        Title = (item.Title ?? string.Empty).Trim(),
        DueAtMs = item.DueAt?.ToUnixTimeMilliseconds(),
        RemindAtMs = item.RemindAt?.ToUnixTimeMilliseconds(),
        Priority = CloudSyncProtocol.PriorityToWire(item.Priority),
        Tags = ManualTodoStore.NormalizeTags(item.Tags),
        Note = (item.Note ?? string.Empty).Trim(),
        Location = string.IsNullOrWhiteSpace(item.Location) ? null : item.Location.Trim(),
        EndAtMs = item.EndAt?.ToUnixTimeMilliseconds(),
    };

    public static bool ApplyRemoteManualTodoDelta(List<TodoItem> manualTodos, CloudSyncRemoteChange remote)
    {
        var idx = manualTodos.FindIndex(i => string.Equals(i.Id, remote.Id, StringComparison.Ordinal));
        if (remote.Deleted)
        {
            if (idx >= 0)
            {
                manualTodos.RemoveAt(idx);
                return true;
            }
            return false;
        }

        if (remote.Payload is not { ValueKind: JsonValueKind.Object } el)
            return false;

        var payload = el.Deserialize(AppJsonContext.Default.CloudSyncManualTodoPayload);
        if (payload is null || string.IsNullOrWhiteSpace(payload.Title))
            return false;

        var normalizedTitle = payload.Title.Trim();
        var dueAt = payload.DueAtMs is { } d ? DateTimeOffset.FromUnixTimeMilliseconds(d).ToLocalTime() : (DateTimeOffset?)null;
        var endAt = payload.EndAtMs is { } e ? DateTimeOffset.FromUnixTimeMilliseconds(e).ToLocalTime() : (DateTimeOffset?)null;
        var remindAt = payload.RemindAtMs is { } r ? DateTimeOffset.FromUnixTimeMilliseconds(r).ToLocalTime() : (DateTimeOffset?)null;
        var priority = CloudSyncProtocol.PriorityFromWire(payload.Priority);
        if (priority == TodoPriority.Urgent) priority = TodoPriority.High;
        var tags = ManualTodoStore.NormalizeTags(payload.Tags);
        var note = string.IsNullOrWhiteSpace(payload.Note) ? null : payload.Note.Trim();
        var location = string.IsNullOrWhiteSpace(payload.Location) ? null : payload.Location.Trim();

        if (idx >= 0)
        {
            var cur = manualTodos[idx];
            var same = cur.Title == normalizedTitle
                       && cur.DueAt?.ToUnixTimeMilliseconds() == payload.DueAtMs
                       && cur.EndAt?.ToUnixTimeMilliseconds() == payload.EndAtMs
                       && cur.RemindAt?.ToUnixTimeMilliseconds() == payload.RemindAtMs
                       && cur.Priority == priority
                       && string.Equals(cur.Note ?? string.Empty, note ?? string.Empty, StringComparison.Ordinal)
                       && string.Equals(cur.Location ?? string.Empty, location ?? string.Empty, StringComparison.Ordinal)
                       && cur.Tags.SequenceEqual(tags, StringComparer.Ordinal);
            if (same) return false;

            cur.Title = normalizedTitle;
            cur.DueAt = dueAt;
            cur.EndAt = endAt;
            cur.RemindAt = remindAt;
            cur.Priority = priority;
            cur.Tags = tags;
            cur.Note = note;
            cur.Location = location;
            return true;
        }

        if (!remote.Id.StartsWith("man-", StringComparison.Ordinal))
            return false;

        manualTodos.Add(new TodoItem
        {
            Id = remote.Id,
            Kind = TodoKind.Custom,
            Title = normalizedTitle,
            CourseName = string.Empty,
            Status = TodoStatus.NotStarted,
            DueAt = dueAt,
            EndAt = endAt,
            RemindAt = remindAt,
            Priority = priority,
            Tags = tags,
            Note = note,
            Location = location,
        });
        return true;
    }

    public static bool ApplyRemoteLocalFlagDelta(LocalState localState, CloudSyncRemoteChange remote)
    {
        if (!CloudSyncProtocol.TryParseFlagRecordId(remote.Id, out var bucket, out var targetId))
            return false;
        if (remote.Payload is not { ValueKind: JsonValueKind.Object } el)
            return false;
        var payload = el.Deserialize(AppJsonContext.Default.CloudSyncLocalFlagPayload);
        if (payload is null) return false;

        var set = bucket switch
        {
            "done" => localState.Done,
            "read" => localState.ReadAnnouncements,
            "star" => localState.Starred,
            "myday" => localState.InMyDay,
            _ => null,
        };
        if (set is null) return false;

        return payload.Enabled ? set.Add(targetId) : set.Remove(targetId);
    }

    private static CloudSyncScheduleItemDto ToScheduleItemDto(ScheduleItem item) => new()
    {
        Id = item.Id,
        Name = item.Name,
        Teacher = string.IsNullOrWhiteSpace(item.Teacher) ? null : item.Teacher.Trim(),
        Location = string.IsNullOrWhiteSpace(item.Location) ? null : item.Location.Trim(),
        Weekday = Math.Clamp(item.Weekday, 1, 7),
        StartPeriod = Math.Clamp(item.StartPeriod, 1, Timetable.MaxPeriod),
        EndPeriod = Math.Clamp(Math.Max(item.StartPeriod, item.EndPeriod), 1, Timetable.MaxPeriod),
        StartWeek = Math.Clamp(item.StartWeek, 1, Timetable.MaxWeek),
        EndWeek = Math.Clamp(Math.Max(item.StartWeek, item.EndWeek), 1, Timetable.MaxWeek),
        WeekParity = item.WeekParity switch
        {
            WeekParity.Odd => "Odd",
            WeekParity.Even => "Even",
            _ => "Every",
        },
        StartTime = string.IsNullOrWhiteSpace(item.StartTime) ? "08:00" : item.StartTime.Trim(),
        EndTime = string.IsNullOrWhiteSpace(item.EndTime) ? "09:40" : item.EndTime.Trim(),
        Term = item.Term,
        CustomColor = string.IsNullOrWhiteSpace(item.CustomColor) ? null : item.CustomColor.Trim(),
        Credit = item.Credit,
        Note = string.IsNullOrWhiteSpace(item.Note) ? null : item.Note.Trim(),
    };

    private static ScheduleItem FromScheduleItemDto(CloudSyncScheduleItemDto dto) => new()
    {
        Id = string.IsNullOrWhiteSpace(dto.Id) ? $"sync-{Guid.NewGuid():N}"[..16] : dto.Id.Trim(),
        Name = (dto.Name ?? string.Empty).Trim(),
        Teacher = string.IsNullOrWhiteSpace(dto.Teacher) ? null : dto.Teacher.Trim(),
        Location = string.IsNullOrWhiteSpace(dto.Location) ? null : dto.Location.Trim(),
        Weekday = Math.Clamp(dto.Weekday, 1, 7),
        StartPeriod = Math.Clamp(dto.StartPeriod, 1, Timetable.MaxPeriod),
        EndPeriod = Math.Clamp(Math.Max(dto.StartPeriod, dto.EndPeriod), 1, Timetable.MaxPeriod),
        StartWeek = Math.Clamp(dto.StartWeek, 1, Timetable.MaxWeek),
        EndWeek = Math.Clamp(Math.Max(dto.StartWeek, dto.EndWeek), 1, Timetable.MaxWeek),
        WeekParity = (dto.WeekParity ?? string.Empty).Trim() switch
        {
            "Odd" => WeekParity.Odd,
            "Even" => WeekParity.Even,
            _ => WeekParity.Every,
        },
        StartTime = string.IsNullOrWhiteSpace(dto.StartTime) ? "08:00" : dto.StartTime.Trim(),
        EndTime = string.IsNullOrWhiteSpace(dto.EndTime) ? "09:40" : dto.EndTime.Trim(),
        Term = dto.Term,
        CustomColor = string.IsNullOrWhiteSpace(dto.CustomColor) ? null : dto.CustomColor.Trim(),
        Credit = dto.Credit,
        Note = string.IsNullOrWhiteSpace(dto.Note) ? null : dto.Note.Trim(),
    };

    private static CloudSyncScheduleOverrideDto ToScheduleOverrideDto(ScheduleOverride ov) => new()
    {
        Id = ov.Id,
        Date = ov.Date,
        Kind = ov.Kind switch
        {
            ScheduleOverrideKind.ModifyCourse => "ModifyCourse",
            ScheduleOverrideKind.SwapWeekday => "SwapWeekday",
            _ => "CancelCourse",
        },
        ScheduleItemId = string.IsNullOrWhiteSpace(ov.ScheduleItemId) ? null : ov.ScheduleItemId.Trim(),
        SubstituteWeekday = Math.Clamp(ov.SubstituteWeekday, 0, 7),
        OverrideLocation = string.IsNullOrWhiteSpace(ov.OverrideLocation) ? null : ov.OverrideLocation.Trim(),
        OverrideStartPeriod = ov.OverrideStartPeriod,
        OverrideEndPeriod = ov.OverrideEndPeriod,
        Note = string.IsNullOrWhiteSpace(ov.Note) ? null : ov.Note.Trim(),
    };

    private static ScheduleOverride FromScheduleOverrideDto(CloudSyncScheduleOverrideDto dto) => new()
    {
        Id = string.IsNullOrWhiteSpace(dto.Id) ? $"ov-{Guid.NewGuid():N}"[..16] : dto.Id.Trim(),
        Date = (dto.Date ?? string.Empty).Trim(),
        Kind = (dto.Kind ?? string.Empty).Trim() switch
        {
            "ModifyCourse" => ScheduleOverrideKind.ModifyCourse,
            "SwapWeekday" => ScheduleOverrideKind.SwapWeekday,
            _ => ScheduleOverrideKind.CancelCourse,
        },
        ScheduleItemId = string.IsNullOrWhiteSpace(dto.ScheduleItemId) ? null : dto.ScheduleItemId.Trim(),
        SubstituteWeekday = Math.Clamp(dto.SubstituteWeekday, 0, 7),
        OverrideLocation = string.IsNullOrWhiteSpace(dto.OverrideLocation) ? null : dto.OverrideLocation.Trim(),
        OverrideStartPeriod = dto.OverrideStartPeriod,
        OverrideEndPeriod = dto.OverrideEndPeriod,
        Note = string.IsNullOrWhiteSpace(dto.Note) ? null : dto.Note.Trim(),
    };

    private static CloudSyncSchedulePayload ToSchedulePayload(
        string? termStartDate,
        IReadOnlyList<PeriodSlot> periods,
        IReadOnlyList<PeriodScheduleProfile> periodSchedules,
        IReadOnlyList<ScheduleItem>? items = null,
        IReadOnlyList<ScheduleOverride>? overrides = null,
        int? totalWeeks = null,
        string? activeTimetableId = null,
        IReadOnlyList<NamedTimetable>? timetables = null)
    {
        var normalizedProfiles = Timetable.NormalizePeriodSchedules(periodSchedules, periods);
        var defaultPeriods = Timetable.GetDefaultPeriods(normalizedProfiles, periods);
        return new CloudSyncSchedulePayload
        {
            TermStartDate = (termStartDate ?? string.Empty).Trim(),
            Periods = defaultPeriods.Select(p => new CloudSyncPeriodSlotDto
            {
                Period = p.Period,
                StartTime = p.StartTime,
                EndTime = p.EndTime,
            }).ToList(),
            PeriodSchedules = normalizedProfiles.Select(prof => new CloudSyncPeriodProfileDto
            {
                Id = prof.Id,
                Name = prof.Name,
                ActiveWeeks = prof.ActiveWeeks,
                ActiveWeekdays = prof.ActiveWeekdays,
                LocationKeywords = prof.LocationKeywords,
                Periods = prof.Periods.Select(p => new CloudSyncPeriodSlotDto
                {
                    Period = p.Period,
                    StartTime = p.StartTime,
                    EndTime = p.EndTime,
                }).ToList(),
            }).ToList(),
            Items = items?.Where(i => !string.IsNullOrWhiteSpace(i.Name)).Select(ToScheduleItemDto).ToList(),
            Overrides = overrides?.Where(o => !string.IsNullOrWhiteSpace(o.Date)).Select(ToScheduleOverrideDto).ToList(),
            TotalWeeks = totalWeeks is > 0 ? Math.Clamp(totalWeeks.Value, 1, Timetable.MaxWeek) : null,
            ActiveTimetableId = string.IsNullOrWhiteSpace(activeTimetableId) ? null : activeTimetableId.Trim(),
            Timetables = timetables?.Select(t => new CloudSyncNamedTimetableDto
            {
                Id = string.IsNullOrWhiteSpace(t.Id) ? "default" : t.Id.Trim(),
                Name = string.IsNullOrWhiteSpace(t.Name) ? "主课表" : t.Name.Trim(),
                Term = t.Term,
                TermStartDate = string.IsNullOrWhiteSpace(t.TermStartDate) ? null : t.TermStartDate.Trim(),
                TotalWeeks = Math.Clamp(t.TotalWeeks <= 0 ? 20 : t.TotalWeeks, 1, Timetable.MaxWeek),
                Items = t.Items.Where(i => !string.IsNullOrWhiteSpace(i.Name)).Select(ToScheduleItemDto).ToList(),
                Overrides = t.Overrides.Where(o => !string.IsNullOrWhiteSpace(o.Date)).Select(ToScheduleOverrideDto).ToList(),
            }).ToList(),
        };
    }

    private static CloudSyncOverviewCardsPayload ToOverviewCardsPayload(
        IReadOnlyList<OverviewCardConfig> cards,
        IReadOnlyList<string>? widgetMiniCards = null,
        CloudSyncAppConfigPayload? appConfig = null) => new()
    {
        Cards = cards.Select(c => new CloudSyncOverviewCardDto
        {
            Id = c.Id,
            Kind = c.Kind,
            Title = c.Title,
            Value = c.Value,
            Unit = c.Unit,
            Subtitle = c.Subtitle,
            TagText = c.TagText,
            TargetDate = c.TargetDate,
            TargetUrl = c.TargetUrl,
            AccentKind = c.AccentKind,
        }).ToList(),
        WidgetMiniCards = widgetMiniCards?.ToList(),
        AppConfig = appConfig,
    };

    private static bool ApplyRemoteSchedule(
        CloudSyncDataBag bag,
        CloudSyncRemoteChange remote,
        bool protectNonEmptyLocalCourses,
        out bool remoteHasNonEmptyCourses)
    {
        remoteHasNonEmptyCourses = false;
        if (remote.Deleted || remote.Payload is not { ValueKind: JsonValueKind.Object } el)
            return false;
        var payload = el.Deserialize(AppJsonContext.Default.CloudSyncSchedulePayload);
        if (payload is null) return false;

        var changed = false;

        // 1) 学期第一周周一（空串视为 null）
        var remoteDate = string.IsNullOrWhiteSpace(payload.TermStartDate) ? null : payload.TermStartDate.Trim();
        if (remoteDate is null || Timetable.ParseDate(remoteDate) is not null)
        {
            if (!string.Equals(bag.TermStartDate, remoteDate, StringComparison.Ordinal))
            {
                bag.TermStartDate = remoteDate;
                changed = true;
            }
        }

        // 2) 多套时间表优先；若远端来自鸿蒙端只带了默认 periods（periodSchedules 为空），保留本机额外错峰套数
        if (payload.PeriodSchedules is { Count: > 0 })
        {
            var incomingProfiles = payload.PeriodSchedules
                .Where(p => p.Periods is { Count: > 0 })
                .Select(p => new PeriodScheduleProfile
                {
                    Id = p.Id,
                    Name = p.Name,
                    ActiveWeeks = p.ActiveWeeks ?? string.Empty,
                    ActiveWeekdays = p.ActiveWeekdays ?? string.Empty,
                    LocationKeywords = p.LocationKeywords ?? string.Empty,
                    Periods = p.Periods.Select(s => new PeriodSlot
                    {
                        Period = s.Period,
                        StartTime = s.StartTime,
                        EndTime = s.EndTime,
                    }).ToList(),
                }).ToList();

            if (incomingProfiles.Count > 0)
            {
                var normalized = Timetable.NormalizePeriodSchedules(incomingProfiles, bag.Periods);
                var defaultSlots = Timetable.ClonePeriods(Timetable.GetDefaultPeriods(normalized, bag.Periods));
                var beforeJson = JsonSerializer.Serialize(
                    ToSchedulePayload(bag.TermStartDate, bag.Periods, bag.PeriodSchedules),
                    AppJsonContext.Default.CloudSyncSchedulePayload);
                var afterJson = JsonSerializer.Serialize(
                    ToSchedulePayload(bag.TermStartDate, defaultSlots, normalized),
                    AppJsonContext.Default.CloudSyncSchedulePayload);
                if (!string.Equals(beforeJson, afterJson, StringComparison.Ordinal))
                {
                    bag.PeriodSchedules = normalized;
                    bag.Periods = defaultSlots;
                    changed = true;
                }
            }
        }
        else if (payload.Periods is { Count: > 0 })
        {
            var incomingSlots = payload.Periods.Select(s => new PeriodSlot
            {
                Period = s.Period,
                StartTime = s.StartTime,
                EndTime = s.EndTime,
            }).ToList();
            try
            {
                Timetable.ValidatePeriods(incomingSlots);
                var normalized = Timetable.NormalizePeriodSchedules(bag.PeriodSchedules, bag.Periods);
                normalized[0].Periods = Timetable.ClonePeriods(incomingSlots);
                bag.PeriodSchedules = normalized;
                bag.Periods = Timetable.ClonePeriods(incomingSlots);
                changed = true;
            }
            catch (ArgumentException) { }
        }

        // 3) 具体课表条目、自定义配色、单次停课/调休与多课表（仅当远端载荷显式携带时覆盖，兼容只同步作息表的旧版/鸿蒙端）
        var remoteItemCount = (payload.Items?.Count(i => !string.IsNullOrWhiteSpace(i.Name)) ?? 0)
                              + (payload.Timetables?.Sum(t => t.Items?.Count(i => !string.IsNullOrWhiteSpace(i.Name)) ?? 0) ?? 0);
        remoteHasNonEmptyCourses = remoteItemCount > 0;
        var localItemCount = (bag.ScheduleItems?.Count(i => !string.IsNullOrWhiteSpace(i.Name)) ?? 0)
                             + (bag.NamedTimetables?.Sum(t => t.Items?.Count(i => !string.IsNullOrWhiteSpace(i.Name)) ?? 0) ?? 0);
        var skipEmptyRemoteWipe = protectNonEmptyLocalCourses && localItemCount > 0 && remoteItemCount == 0;

        var hasRemoteCourses = !skipEmptyRemoteWipe
                               && (payload.Items is not null
                                   || payload.Overrides is not null
                                   || payload.Timetables is not null
                                   || payload.TotalWeeks is not null
                                   || !string.IsNullOrWhiteSpace(payload.ActiveTimetableId));
        if (hasRemoteCourses)
        {
            var beforeCourseJson = JsonSerializer.Serialize(
                ToSchedulePayload(
                    bag.TermStartDate, bag.Periods, bag.PeriodSchedules,
                    bag.ScheduleItems, bag.ScheduleOverrides, bag.TotalWeeks,
                    bag.ActiveTimetableId, bag.NamedTimetables),
                AppJsonContext.Default.CloudSyncSchedulePayload);

            if (payload.Items is not null)
            {
                bag.ScheduleItems = payload.Items
                    .Where(i => !string.IsNullOrWhiteSpace(i.Name))
                    .Select(FromScheduleItemDto)
                    .ToList();
            }

            if (payload.Overrides is not null)
            {
                bag.ScheduleOverrides = payload.Overrides
                    .Where(o => Timetable.ParseDate(o.Date) is not null)
                    .Select(FromScheduleOverrideDto)
                    .ToList();
            }

            if (payload.TotalWeeks is > 0 and <= Timetable.MaxWeek)
            {
                bag.TotalWeeks = payload.TotalWeeks.Value;
            }

            if (!string.IsNullOrWhiteSpace(payload.ActiveTimetableId))
            {
                bag.ActiveTimetableId = payload.ActiveTimetableId.Trim();
            }

            if (payload.Timetables is not null)
            {
                bag.NamedTimetables = payload.Timetables.Select(t => new NamedTimetable
                {
                    Id = string.IsNullOrWhiteSpace(t.Id) ? "default" : t.Id.Trim(),
                    Name = string.IsNullOrWhiteSpace(t.Name) ? "主课表" : t.Name.Trim(),
                    Term = t.Term,
                    TermStartDate = string.IsNullOrWhiteSpace(t.TermStartDate) ? null : t.TermStartDate.Trim(),
                    TotalWeeks = Math.Clamp(t.TotalWeeks <= 0 ? 20 : t.TotalWeeks, 1, Timetable.MaxWeek),
                    Items = (t.Items ?? [])
                        .Where(i => !string.IsNullOrWhiteSpace(i.Name))
                        .Select(FromScheduleItemDto)
                        .ToList(),
                    Overrides = (t.Overrides ?? [])
                        .Where(o => Timetable.ParseDate(o.Date) is not null)
                        .Select(FromScheduleOverrideDto)
                        .ToList(),
                }).ToList();
            }

            var afterCourseJson = JsonSerializer.Serialize(
                ToSchedulePayload(
                    bag.TermStartDate, bag.Periods, bag.PeriodSchedules,
                    bag.ScheduleItems, bag.ScheduleOverrides, bag.TotalWeeks,
                    bag.ActiveTimetableId, bag.NamedTimetables),
                AppJsonContext.Default.CloudSyncSchedulePayload);
            if (!string.Equals(beforeCourseJson, afterCourseJson, StringComparison.Ordinal))
            {
                bag.RemoteIncludedScheduleCourses = true;
                changed = true;
            }
        }

        return changed;
    }

    private static (bool CardsChanged, bool AppConfigChanged) ApplyRemoteOverviewCards(
        CloudSyncDataBag bag, CloudSyncRemoteChange remote)
    {
        if (remote.Deleted || remote.Payload is not { ValueKind: JsonValueKind.Object } el)
            return (false, false);
        var payload = el.Deserialize(AppJsonContext.Default.CloudSyncOverviewCardsPayload);
        if (payload is null) return (false, false);

        var cardsChanged = false;
        if (payload.Cards is not null)
        {
            var incoming = payload.Cards.Select(c => new OverviewCardConfig
            {
                Id = string.IsNullOrWhiteSpace(c.Id) ? Guid.NewGuid().ToString("N")[..8] : c.Id.Trim(),
                Kind = string.IsNullOrWhiteSpace(c.Kind) ? OverviewCardConfig.KindCustom : c.Kind.Trim(),
                Title = c.Title ?? string.Empty,
                Value = c.Value ?? string.Empty,
                Unit = c.Unit ?? string.Empty,
                Subtitle = c.Subtitle ?? string.Empty,
                TagText = c.TagText ?? string.Empty,
                TargetDate = string.IsNullOrWhiteSpace(c.TargetDate) ? null : c.TargetDate.Trim(),
                TargetUrl = string.IsNullOrWhiteSpace(c.TargetUrl) ? null : c.TargetUrl.Trim(),
                AccentKind = c.AccentKind is "accent" or "warn" or "ok" ? c.AccentKind : "accent",
            }).ToList();

            var beforeJson = JsonSerializer.Serialize(
                ToOverviewCardsPayload(bag.OverviewCards),
                AppJsonContext.Default.CloudSyncOverviewCardsPayload);
            var afterJson = JsonSerializer.Serialize(
                ToOverviewCardsPayload(incoming),
                AppJsonContext.Default.CloudSyncOverviewCardsPayload);
            if (!string.Equals(beforeJson, afterJson, StringComparison.Ordinal))
            {
                bag.OverviewCards = incoming;
                cardsChanged = true;
            }
        }

        var configChanged = false;
        if (payload.WidgetMiniCards is not null)
        {
            var beforeMini = string.Join(",", bag.WidgetMiniCards ?? []);
            var afterMini = string.Join(",", payload.WidgetMiniCards);
            if (!string.Equals(beforeMini, afterMini, StringComparison.Ordinal))
            {
                bag.WidgetMiniCards = payload.WidgetMiniCards.ToList();
                configChanged = true;
            }
        }

        if (payload.AppConfig is not null)
        {
            var beforeCfg = bag.AppConfig is null
                ? string.Empty
                : JsonSerializer.Serialize(bag.AppConfig, AppJsonContext.Default.CloudSyncAppConfigPayload);
            var afterCfg = JsonSerializer.Serialize(payload.AppConfig, AppJsonContext.Default.CloudSyncAppConfigPayload);
            if (!string.Equals(beforeCfg, afterCfg, StringComparison.Ordinal))
            {
                bag.AppConfig = payload.AppConfig;
                configChanged = true;
            }
        }

        return (cardsChanged, configChanged);
    }
}
