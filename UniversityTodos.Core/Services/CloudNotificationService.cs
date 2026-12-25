using System;
using System.Collections.Generic;
using System.Globalization;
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

/// <summary>
/// 离线通知游标与去重记录（<c>cloud-notification-cursor.json</c>）：
/// 前台 SSE 实时推送与安卓后台 JobScheduler 拉取共用同一份游标与已展示集合，
/// 确保跨通道不会把同一条云端通知弹出两次。
/// </summary>
public sealed class CloudNotificationCursorStore
{
    private const int MaxShownIds = 256;
    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public CloudNotificationCursorStore(string? directory = null)
    {
        var dir = directory ?? AppPaths.DataDirectory;
        _path = Path.Combine(dir, "cloud-notification-cursor.json");
    }

    public async Task<CloudNotificationCursorFile> LoadAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return LoadUnlocked();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 过滤出尚未展示过的新通知并原子更新游标与去重集合。
    /// </summary>
    public async Task<List<CloudNotificationItem>> FilterAndRecordAsync(
        IEnumerable<CloudNotificationItem> incoming,
        long latestSeq = 0,
        CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var state = LoadUnlocked();
            var seen = new HashSet<string>(state.ShownIds, StringComparer.Ordinal);
            var fresh = new List<CloudNotificationItem>();
            var changed = false;

            if (latestSeq > state.LastSeq)
            {
                state.LastSeq = latestSeq;
                changed = true;
            }

            foreach (var item in incoming)
            {
                if (item is null) continue;
                if (item.Seq > state.LastSeq)
                {
                    state.LastSeq = item.Seq;
                    changed = true;
                }

                var key = !string.IsNullOrWhiteSpace(item.Id)
                    ? item.Id
                    : (item.Seq > 0 ? $"seq:{item.Seq}" : $"{item.Title}|{item.Body}");
                if (!seen.Add(key)) continue;

                state.ShownIds.Add(key);
                fresh.Add(item);
                changed = true;
            }

            if (state.ShownIds.Count > MaxShownIds)
            {
                state.ShownIds.RemoveRange(0, state.ShownIds.Count - MaxShownIds);
                changed = true;
            }

            if (changed)
                SaveUnlocked(state);

            return fresh;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ResetAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (File.Exists(_path)) File.Delete(_path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        finally
        {
            _gate.Release();
        }
    }

    private CloudNotificationCursorFile LoadUnlocked()
    {
        if (!File.Exists(_path)) return new CloudNotificationCursorFile();
        try
        {
            var text = File.ReadAllText(_path);
            var file = JsonSerializer.Deserialize(text, AppJsonContext.Default.CloudNotificationCursorFile)
                       ?? new CloudNotificationCursorFile();
            file.ShownIds ??= [];
            return file;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new CloudNotificationCursorFile();
        }
    }

    private void SaveUnlocked(CloudNotificationCursorFile state)
    {
        if (DataCompatibility.IsReadOnly) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var json = JsonSerializer.Serialize(state, AppJsonContext.Default.CloudNotificationCursorFile);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>移动端本地精准闹钟持久化（<c>android-alarms.json</c>），用于手机重启后由 BootReceiver 自动重新排期。</summary>
public sealed class LocalAlarmStore
{
    private readonly string _path;
    private static readonly object Gate = new();

    public LocalAlarmStore(string? directory = null)
    {
        var dir = directory ?? AppPaths.DataDirectory;
        _path = Path.Combine(dir, "android-alarms.json");
    }

    public List<LocalAlarmSpec> Load()
    {
        lock (Gate)
        {
            if (!File.Exists(_path)) return [];
            try
            {
                var text = File.ReadAllText(_path);
                var file = JsonSerializer.Deserialize(text, AppJsonContext.Default.LocalAlarmStoreFile);
                return file?.Alarms ?? [];
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                return [];
            }
        }
    }

    public void Save(IReadOnlyList<LocalAlarmSpec> alarms)
    {
        if (DataCompatibility.IsReadOnly) return;
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                var json = JsonSerializer.Serialize(
                    new LocalAlarmStoreFile { Alarms = alarms.ToList() },
                    AppJsonContext.Default.LocalAlarmStoreFile);
                var tmp = _path + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, _path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}

/// <summary>
/// 离线通知收件箱与安卓自适应推送设备注册 HTTP 客户端：
/// 对接 <c>GET /v1/notifications</c>、<c>PUT /v1/devices/:id</c> 与 <c>PATCH /v1/devices/:id</c>。
/// </summary>
public sealed class CloudNotificationClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsClient;

    public CloudNotificationClient(HttpMessageHandler? handler = null)
    {
        _http = handler is not null
            ? new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(15) }
            : new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        _ownsClient = true;
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("UniversityTodos-Push/1");
    }

    /// <summary>
    /// 判断通知是否属于设备强相关通知（测试推送 / 单设备会话过期提醒）。
    /// 这类通知只应投递给触发它的设备，避免安卓端与电脑端互相串台弹窗。
    /// </summary>
    public static bool IsDeviceScopedNotification(CloudNotificationItem? item)
    {
        if (item is null) return false;
        if (string.Equals(item.Kind, "sessionExpired", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!string.IsNullOrWhiteSpace(item.Id)
            && item.Id.StartsWith("test-push:", StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    /// <summary>
    /// 判断一条云端通知是否应当在当前设备上展示：
    /// - 共享业务通知（新作业、水电预警、日程提醒等）：全端展示；
    /// - 设备强相关通知（测试推送、平台 Cookie 会话过期）：仅当归属设备与当前设备一致（或未标注来源设备）时展示。
    /// </summary>
    public static bool ShouldDeliverToDevice(CloudNotificationItem? item, string? currentDeviceId)
    {
        if (item is null) return false;
        if (!IsDeviceScopedNotification(item)) return true;

        var selfId = (currentDeviceId ?? string.Empty).Trim();
        if (selfId.Length == 0) return true;

        var ownerId = (item.SourceDeviceId ?? string.Empty).Trim();
        if (ownerId.Length == 0 && !string.IsNullOrWhiteSpace(item.Id)
            && item.Id.StartsWith("test-push:", StringComparison.OrdinalIgnoreCase))
        {
            var parts = item.Id.Split(':', 3, StringSplitOptions.None);
            if (parts.Length >= 2 && !string.IsNullOrWhiteSpace(parts[1]))
                ownerId = parts[1].Trim();
        }

        return ownerId.Length == 0 || string.Equals(ownerId, selfId, StringComparison.Ordinal);
    }

    public async Task<CloudNotificationsResponse> PullNotificationsAsync(
        string serverUrl,
        string token,
        long sinceSeq,
        int limit = 50,
        string? deviceId = null,
        CancellationToken ct = default)
    {
        var baseUrl = CloudSyncProtocol.NormalizeServerUrl(serverUrl);
        var cleanToken = (token ?? string.Empty).Trim();
        if (cleanToken.Length < 32)
            throw new ArgumentException("云服务 Token 无效");

        var clampedSince = Math.Max(0, sinceSeq);
        var clampedLimit = Math.Clamp(limit, 1, 100);
        using var req = new HttpRequestMessage(
            HttpMethod.Get,
            $"{baseUrl}/v1/notifications?since={clampedSince}&limit={clampedLimit}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cleanToken);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var cleanDeviceId = (deviceId ?? string.Empty).Trim();
        if (cleanDeviceId.Length > 0)
            req.Headers.TryAddWithoutValidation("X-Device-Id", cleanDeviceId);

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        EnsureSuccess(resp, body);

        return JsonSerializer.Deserialize(body, AppJsonContext.Default.CloudNotificationsResponse)
               ?? new CloudNotificationsResponse { Ok = true, LatestSeq = clampedSince, Items = [] };
    }

    public async Task<CloudPushDeviceRegisterResponse?> RegisterPushDeviceAsync(
        string serverUrl,
        string token,
        string deviceId,
        CloudPushDeviceRegisterRequest payload,
        CancellationToken ct = default)
    {
        var baseUrl = CloudSyncProtocol.NormalizeServerUrl(serverUrl);
        var cleanToken = (token ?? string.Empty).Trim();
        var cleanDeviceId = (deviceId ?? string.Empty).Trim();
        if (cleanToken.Length < 32 || cleanDeviceId.Length == 0) return null;

        var json = JsonSerializer.Serialize(payload, AppJsonContext.Default.CloudPushDeviceRegisterRequest);
        using var req = new HttpRequestMessage(HttpMethod.Put, $"{baseUrl}/v1/devices/{Uri.EscapeDataString(cleanDeviceId)}")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cleanToken);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.TryAddWithoutValidation("X-Device-Id", cleanDeviceId);

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (resp.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable)
            return null; // 服务端未开启推送模块时静默降级
        EnsureSuccess(resp, body);

        return JsonSerializer.Deserialize(body, AppJsonContext.Default.CloudPushDeviceRegisterResponse);
    }

    public async Task<bool> PatchPushDeviceAsync(
        string serverUrl,
        string token,
        string deviceId,
        CloudPushDevicePatchRequest payload,
        CancellationToken ct = default)
    {
        var baseUrl = CloudSyncProtocol.NormalizeServerUrl(serverUrl);
        var cleanToken = (token ?? string.Empty).Trim();
        var cleanDeviceId = (deviceId ?? string.Empty).Trim();
        if (cleanToken.Length < 32 || cleanDeviceId.Length == 0) return false;

        var json = JsonSerializer.Serialize(payload, AppJsonContext.Default.CloudPushDevicePatchRequest);
        using var req = new HttpRequestMessage(HttpMethod.Patch, $"{baseUrl}/v1/devices/{Uri.EscapeDataString(cleanDeviceId)}")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cleanToken);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.TryAddWithoutValidation("X-Device-Id", cleanDeviceId);

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        return resp.IsSuccessStatusCode;
    }

    /// <summary>查询当前设备在云端的推送分配与最近轮询状态（<c>GET /v1/devices/:id</c>）。</summary>
    public async Task<CloudPushDeviceStatusResponse?> GetPushDeviceStatusAsync(
        string serverUrl,
        string token,
        string deviceId,
        CancellationToken ct = default)
    {
        var baseUrl = CloudSyncProtocol.NormalizeServerUrl(serverUrl);
        var cleanToken = (token ?? string.Empty).Trim();
        var cleanDeviceId = (deviceId ?? string.Empty).Trim();
        if (cleanToken.Length < 32 || cleanDeviceId.Length == 0) return null;

        using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/v1/devices/{Uri.EscapeDataString(cleanDeviceId)}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cleanToken);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.TryAddWithoutValidation("X-Device-Id", cleanDeviceId);

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (resp.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.ServiceUnavailable)
            return null;
        EnsureSuccess(resp, body);

        return JsonSerializer.Deserialize(body, AppJsonContext.Default.CloudPushDeviceStatusResponse);
    }

    /// <summary>触发服务端立即向当前设备下发一条测试推送（<c>POST /v1/devices/:id/test-push</c>）。</summary>
    public async Task<CloudPushTestResponse> SendTestPushAsync(
        string serverUrl,
        string token,
        string deviceId,
        CancellationToken ct = default)
    {
        var baseUrl = CloudSyncProtocol.NormalizeServerUrl(serverUrl);
        var cleanToken = (token ?? string.Empty).Trim();
        var cleanDeviceId = (deviceId ?? string.Empty).Trim();
        if (cleanToken.Length < 32 || cleanDeviceId.Length == 0)
            throw new ArgumentException("请先登录云账号并开启云同步");

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/devices/{Uri.EscapeDataString(cleanDeviceId)}/test-push")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cleanToken);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.TryAddWithoutValidation("X-Device-Id", cleanDeviceId);

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        EnsureSuccess(resp, body);

        return JsonSerializer.Deserialize(body, AppJsonContext.Default.CloudPushTestResponse)
               ?? new CloudPushTestResponse { Ok = true };
    }

    /// <summary>触发服务端立即执行一轮云端作业/水电轮询（<c>POST /v1/devices/:id/poll</c>）。</summary>
    public async Task<CloudPushPollResponse> TriggerCloudPollAsync(
        string serverUrl,
        string token,
        string deviceId,
        CancellationToken ct = default)
    {
        var baseUrl = CloudSyncProtocol.NormalizeServerUrl(serverUrl);
        var cleanToken = (token ?? string.Empty).Trim();
        var cleanDeviceId = (deviceId ?? string.Empty).Trim();
        if (cleanToken.Length < 32 || cleanDeviceId.Length == 0)
            throw new ArgumentException("请先登录云账号并开启云同步");

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/devices/{Uri.EscapeDataString(cleanDeviceId)}/poll")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cleanToken);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.TryAddWithoutValidation("X-Device-Id", cleanDeviceId);

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        EnsureSuccess(resp, body);

        return JsonSerializer.Deserialize(body, AppJsonContext.Default.CloudPushPollResponse)
               ?? new CloudPushPollResponse { Ok = true };
    }

    /// <summary>
    /// 供前台启动补拉和 Android 后台 JobService 复用的单次收件箱拉取与弹窗入口。
    /// 返回本次实际弹出的新通知条数。
    /// </summary>
    public async Task<int> PullAndShowAsync(
        string serverUrl,
        string token,
        INotifier notifier,
        CloudNotificationCursorStore cursorStore,
        string attribution = "云端推送",
        string? deviceId = null,
        CancellationToken ct = default)
    {
        var cursor = await cursorStore.LoadAsync(ct).ConfigureAwait(false);
        var resp = await PullNotificationsAsync(serverUrl, token, cursor.LastSeq, limit: 50, deviceId: deviceId, ct: ct).ConfigureAwait(false);
        var allItems = resp.Items ?? [];
        var maxSeq = resp.LatestSeq;
        foreach (var item in allItems)
        {
            if (item is not null && item.Seq > maxSeq) maxSeq = item.Seq;
        }
        var relevantItems = allItems
            .Where(item => ShouldDeliverToDevice(item, deviceId))
            .ToList();
        var fresh = await cursorStore.FilterAndRecordAsync(relevantItems, maxSeq, ct).ConfigureAwait(false);
        if (fresh.Count == 0 || !notifier.IsAvailable) return 0;

        var shown = 0;
        // 若一次积压多条，最多单独弹前 3 条，其余合并为汇总条，避免休眠唤醒瞬间刷屏
        if (fresh.Count <= 3)
        {
            foreach (var item in fresh)
            {
                var err = notifier.Show(new AppNotification(
                    string.IsNullOrWhiteSpace(item.Title) ? "大学事项综合待办" : item.Title,
                    item.Body,
                    attribution));
                if (err is null) shown++;
            }
        }
        else
        {
            for (var i = 0; i < 2; i++)
            {
                var item = fresh[i];
                var err = notifier.Show(new AppNotification(
                    string.IsNullOrWhiteSpace(item.Title) ? "大学事项综合待办" : item.Title,
                    item.Body,
                    attribution));
                if (err is null) shown++;
            }
            var restCount = fresh.Count - 2;
            var errSummary = notifier.Show(new AppNotification(
                $"还有 {restCount} 条新的云端提醒",
                fresh[^1].Body,
                "打开应用查看全部"));
            if (errSummary is null) shown++;
        }

        return shown;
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
        var detail = string.IsNullOrWhiteSpace(serverMsg) ? resp.ReasonPhrase : serverMsg;
        throw new HttpRequestException($"HTTP {(int)resp.StatusCode}：{detail}", null, resp.StatusCode);
    }

    public void Dispose()
    {
        if (_ownsClient) _http.Dispose();
    }
}

/// <summary>
/// 本地精准闹钟规划器（纯函数，无平台依赖）：
/// 根据当前课表、待办 DDL、显式提醒与逾期汇总设置，规划未来 48 小时内最多 24 条精准本地闹钟，
/// 交由 Android <c>AlarmManager</c> 离线准时触发，实现国内外全机型零配置准时提醒。
/// </summary>
public static class LocalAlarmPlanner
{
    public const int MaxPlannedAlarms = 24;

    public static List<LocalAlarmSpec> Plan(
        ScheduleFile schedule,
        IReadOnlyList<TodoItem> todos,
        AppSettings settings,
        DateTimeOffset now)
    {
        var result = new List<LocalAlarmSpec>();
        var horizon = now.AddHours(48);
        var minTrigger = now.AddSeconds(15);

        // 1. 未来 2 天内的课前提醒
        var classMinutes = AppSettings.NormalizeClassReminderMinutes(settings.ClassReminderMinutes);
        if (classMinutes > 0 && schedule.Items.Count > 0 && !string.IsNullOrWhiteSpace(settings.TermStartDate))
        {
            var localNow = now.LocalDateTime;
            var termItems = Timetable.ForTerm(schedule.Items, settings.Term);
            var sessions = Timetable.Expand(
                termItems,
                settings.TermStartDate,
                schedule.PeriodSchedules,
                schedule.Periods,
                fromDate: localNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                days: 2,
                overrides: schedule.Overrides);

            foreach (var session in sessions)
            {
                if (!DateOnly.TryParseExact(session.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                    continue;
                if (!Timetable.IsValidTime(session.StartTime)) continue;
                var hour = (session.StartTime[0] - '0') * 10 + (session.StartTime[1] - '0');
                var minute = (session.StartTime[3] - '0') * 10 + (session.StartTime[4] - '0');
                var startLocal = new DateTime(date.Year, date.Month, date.Day, hour, minute, 0, DateTimeKind.Local);
                var triggerAt = new DateTimeOffset(startLocal).AddMinutes(-classMinutes);
                if (triggerAt < minTrigger || triggerAt > horizon) continue;

                var note = Timetable.BuildReminderNotification(session, classMinutes);
                result.Add(new LocalAlarmSpec
                {
                    Id = $"class:{session.Id}:{classMinutes}",
                    TriggerAtUnixMs = triggerAt.ToUnixTimeMilliseconds(),
                    Title = note.Title,
                    Body = note.Body,
                    Attribution = note.Attribution ?? $"{classMinutes} 分钟后上课",
                });
            }
        }

        // 2. 未来 48 小时内的截止前提醒与自建显式提醒
        var dueSoonMinutes = settings.NotifyDueSoon ? AppSettings.NormalizeDueSoonMinutes(settings.DueSoonMinutes) : 0;
        foreach (var item in todos)
        {
            if (!ReminderRules.IsActionable(item)) continue;

            if (item.RemindAt is { } remindAt)
            {
                if (remindAt >= minTrigger && remindAt <= horizon)
                {
                    var note = ReminderRules.BuildNotification(new ReminderHit(ReminderKind.Explicit, item, remindAt, 0));
                    result.Add(new LocalAlarmSpec
                    {
                        Id = $"explicit:{ReminderRules.ExplicitKey(item, remindAt)}",
                        TriggerAtUnixMs = remindAt.ToUnixTimeMilliseconds(),
                        Title = note.Title,
                        Body = note.Body,
                        Attribution = note.Attribution ?? "自定义提醒",
                    });
                }
                continue;
            }

            if (dueSoonMinutes > 0 && item.EffectiveDueAt is { } dueAt)
            {
                var triggerAt = dueAt.AddMinutes(-dueSoonMinutes);
                if (triggerAt >= minTrigger && triggerAt <= horizon)
                {
                    var note = ReminderRules.BuildNotification(new ReminderHit(ReminderKind.DueSoon, item, dueAt, dueSoonMinutes));
                    result.Add(new LocalAlarmSpec
                    {
                        Id = $"due:{ReminderRules.DueKey(item, dueAt)}",
                        TriggerAtUnixMs = triggerAt.ToUnixTimeMilliseconds(),
                        Title = note.Title,
                        Body = note.Body,
                        Attribution = note.Attribution ?? "即将截止",
                    });
                }
            }
        }

        // 3. 下一轮每日逾期汇总（仅当当前存在逾期项时预约）
        if (settings.NotifyOverdue && AppSettings.IsValidDigestTime(settings.OverdueDigestTime))
        {
            var overdueCount = ReminderRules.Overdue(todos, now).Count;
            if (overdueCount > 0)
            {
                var h = (settings.OverdueDigestTime[0] - '0') * 10 + (settings.OverdueDigestTime[1] - '0');
                var m = (settings.OverdueDigestTime[3] - '0') * 10 + (settings.OverdueDigestTime[4] - '0');
                var localNow = now.LocalDateTime;
                var targetLocal = new DateTime(localNow.Year, localNow.Month, localNow.Day, h, m, 0, DateTimeKind.Local);
                if (new DateTimeOffset(targetLocal) < minTrigger)
                    targetLocal = targetLocal.AddDays(1);
                var triggerAt = new DateTimeOffset(targetLocal);
                if (triggerAt <= horizon)
                {
                    result.Add(new LocalAlarmSpec
                    {
                        Id = $"overdue:{targetLocal:yyyy-MM-dd}",
                        TriggerAtUnixMs = triggerAt.ToUnixTimeMilliseconds(),
                        Title = "逾期提醒",
                        Body = $"有 {overdueCount} 项待办已逾期，请及时处理",
                        Attribution = "打开应用查看",
                    });
                }
            }
        }

        return result
            .OrderBy(a => a.TriggerAtUnixMs)
            .ThenBy(a => a.Id, StringComparer.Ordinal)
            .Take(MaxPlannedAlarms)
            .ToList();
    }
}
