using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using UniversityTodos.Models;

namespace UniversityTodos.Services;

/// <summary>云同步协议 v1 公共常量与辅助方法（与 sync-server / HarmonyOS 保持字节级一致）。</summary>
public static class CloudSyncProtocol
{
    public const int Version = 1;
    public const string KindManualTodo = "manual_todo";
    public const string KindLocalFlag = "local_flag";
    public const string KindSchedule = "schedule";
    public const string ScheduleRecordId = "periods-bundle";
    public const string KindOverviewCards = "overview_cards";
    public const string OverviewCardsRecordId = "default";
    /// <summary>默认云同步地址留空，由各校用户自行填写自建服务器地址（老用户已有配置会自动保留）。</summary>
    public const string DefaultServerUrl = "";
    public const string PairingSchemePrefix = "utodo-sync://v1?";

    public static string NormalizeServerUrl(string? raw)
    {
        var value = (raw ?? string.Empty).Trim().TrimEnd('/');
        if (value.Length == 0 || value.Length > 500 || value.Any(char.IsWhiteSpace))
            throw new ArgumentException("云同步服务地址不能为空或包含空白字符");
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
            throw new ArgumentException("云同步服务地址格式无效");
        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new ArgumentException("云同步服务地址不能包含用户名、查询参数或锚点");

        var isHttps = string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase);
        var isLocalHttp = string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase)
                          && (string.Equals(uri.Host, "127.0.0.1", StringComparison.OrdinalIgnoreCase)
                              || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase));
        if (!isHttps && !isLocalHttp)
            throw new ArgumentException("云同步服务地址必须使用 https://（本机调试允许 http://127.0.0.1）");
        return value;
    }

    public static string BuildPairingUri(string serverUrl, string token)
    {
        var normalized = NormalizeServerUrl(serverUrl);
        var cleanToken = (token ?? string.Empty).Trim();
        if (cleanToken.Length < 32)
            throw new ArgumentException("同步 Token 至少需要 32 个字符");
        return $"{PairingSchemePrefix}url={Uri.EscapeDataString(normalized)}&token={Uri.EscapeDataString(cleanToken)}";
    }

    public static bool TryParsePairingUri(string? raw, out string serverUrl, out string token)
    {
        serverUrl = string.Empty;
        token = string.Empty;
        var text = (raw ?? string.Empty).Trim();
        if (!text.StartsWith(PairingSchemePrefix, StringComparison.OrdinalIgnoreCase))
            return false;

        var query = text[PairingSchemePrefix.Length..];
        string? parsedUrl = null;
        string? parsedToken = null;
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = pair.IndexOf('=');
            if (idx <= 0) continue;
            var key = pair[..idx].Trim().ToLowerInvariant();
            var val = Uri.UnescapeDataString(pair[(idx + 1)..]);
            if (key == "url") parsedUrl = val;
            else if (key == "token") parsedToken = val.Trim();
        }

        if (string.IsNullOrWhiteSpace(parsedUrl) || string.IsNullOrWhiteSpace(parsedToken) || parsedToken.Length < 32)
            return false;
        try
        {
            serverUrl = NormalizeServerUrl(parsedUrl);
            token = parsedToken;
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public static string BuildPairCodeUri(string serverUrl, string pairCode)
    {
        var normalized = NormalizeServerUrl(serverUrl);
        var cleanCode = (pairCode ?? string.Empty).Trim();
        if (cleanCode.Length < 16)
            throw new ArgumentException("设备配对码无效");
        return $"{PairingSchemePrefix}url={Uri.EscapeDataString(normalized)}&pairCode={Uri.EscapeDataString(cleanCode)}";
    }

    public static bool TryParsePairCodeUri(string? raw, out string serverUrl, out string pairCode)
    {
        serverUrl = string.Empty;
        pairCode = string.Empty;
        var text = (raw ?? string.Empty).Trim();
        if (!text.StartsWith(PairingSchemePrefix, StringComparison.OrdinalIgnoreCase))
            return false;

        var query = text[PairingSchemePrefix.Length..];
        string? parsedUrl = null;
        string? parsedCode = null;
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = pair.IndexOf('=');
            if (idx <= 0) continue;
            var key = pair[..idx].Trim().ToLowerInvariant();
            var val = Uri.UnescapeDataString(pair[(idx + 1)..]);
            if (key == "url") parsedUrl = val;
            else if (key is "paircode" or "code") parsedCode = val.Trim();
        }

        if (string.IsNullOrWhiteSpace(parsedUrl) || string.IsNullOrWhiteSpace(parsedCode) || parsedCode.Length < 16)
            return false;
        try
        {
            serverUrl = NormalizeServerUrl(parsedUrl);
            pairCode = parsedCode;
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public static string PriorityToWire(TodoPriority priority) => priority switch
    {
        TodoPriority.Low => "low",
        TodoPriority.High => "high",
        TodoPriority.Urgent => "urgent",
        _ => "normal",
    };

    public static TodoPriority PriorityFromWire(string? value) => (value ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "low" => TodoPriority.Low,
        "high" => TodoPriority.High,
        "urgent" => TodoPriority.Urgent,
        _ => TodoPriority.Normal,
    };

    public static string RecordKey(string kind, string id) => $"{kind}|{id}";

    public static string FlagRecordId(string bucket, string targetId) => $"{bucket}:{targetId}";

    public static bool TryParseFlagRecordId(string recordId, out string bucket, out string targetId)
    {
        bucket = string.Empty;
        targetId = string.Empty;
        var idx = recordId.IndexOf(':');
        if (idx <= 0 || idx >= recordId.Length - 1) return false;
        bucket = recordId[..idx];
        targetId = recordId[(idx + 1)..];
        return bucket is "done" or "read" or "star" or "myday";
    }
}

public sealed class CloudSyncTokenFile
{
    public string Token { get; set; } = string.Empty;
}

public sealed class CloudSyncHealthResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("protocol")]
    public int Protocol { get; set; }

    [JsonPropertyName("userId")]
    public string? UserId { get; set; }

    [JsonPropertyName("serverRev")]
    public long ServerRev { get; set; }

    [JsonPropertyName("serverTimeMs")]
    public long ServerTimeMs { get; set; }
}

public sealed class CloudSyncErrorResponse
{
    [JsonPropertyName("error")]
    public string? Error { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("expectedDeviceId")]
    public string? ExpectedDeviceId { get; set; }
}

public sealed class CloudSyncEventPayload
{
    [JsonPropertyName("serverRev")]
    public long ServerRev { get; set; }

    [JsonPropertyName("updatedBy")]
    public string? UpdatedBy { get; set; }

    [JsonPropertyName("kinds")]
    public List<string>? Kinds { get; set; }

    [JsonPropertyName("serverTimeMs")]
    public long ServerTimeMs { get; set; }

    [JsonPropertyName("displayName")]
    public string? DisplayName { get; set; }

    [JsonPropertyName("subtitle")]
    public string? Subtitle { get; set; }

    [JsonPropertyName("hasAvatar")]
    public bool? HasAvatar { get; set; }

    [JsonPropertyName("avatarUpdatedAt")]
    public long? AvatarUpdatedAt { get; set; }

    [JsonPropertyName("sourceDeviceId")]
    public string? SourceDeviceId { get; set; }

    [JsonPropertyName("items")]
    public List<CloudNotificationItem>? Items { get; set; }
}

public sealed class CloudNotificationItem
{
    [JsonPropertyName("seq")]
    public long Seq { get; set; }

    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "homework";

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("body")]
    public string Body { get; set; } = string.Empty;

    [JsonPropertyName("sourceDeviceId")]
    public string? SourceDeviceId { get; set; }

    [JsonPropertyName("createdAt")]
    public long CreatedAt { get; set; }
}

public sealed class CloudNotificationsResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("latestSeq")]
    public long LatestSeq { get; set; }

    [JsonPropertyName("serverTimeMs")]
    public long ServerTimeMs { get; set; }

    [JsonPropertyName("items")]
    public List<CloudNotificationItem>? Items { get; set; }
}

public sealed class CloudNotificationCursorFile
{
    public long LastSeq { get; set; }
    public List<string> ShownIds { get; set; } = [];
}

public sealed class LocalAlarmStoreFile
{
    public List<LocalAlarmSpec> Alarms { get; set; } = [];
}

public sealed class CloudPushDeviceUtilityDto
{
    [JsonPropertyName("electricityAccount")]
    public string ElectricityAccount { get; set; } = string.Empty;

    [JsonPropertyName("electricityLowThreshold")]
    public double ElectricityLowThreshold { get; set; } = 20;

    [JsonPropertyName("notifyElectricityLowBalance")]
    public bool NotifyElectricityLowBalance { get; set; } = true;

    [JsonPropertyName("notifyWaterBill")]
    public bool NotifyWaterBill { get; set; } = true;
}

public sealed class CloudPushDeviceRemindersDto
{
    [JsonPropertyName("notifyOnNewHomework")]
    public bool NotifyOnNewHomework { get; set; } = true;

    [JsonPropertyName("notifyDueSoon")]
    public bool NotifyDueSoon { get; set; } = true;

    [JsonPropertyName("dueSoonMinutes")]
    public int DueSoonMinutes { get; set; } = 60;

    [JsonPropertyName("notifyOverdue")]
    public bool NotifyOverdue { get; set; } = true;

    [JsonPropertyName("overdueDigestTime")]
    public string OverdueDigestTime { get; set; } = "08:00";

    [JsonPropertyName("classReminderMinutes")]
    public int ClassReminderMinutes { get; set; } = 15;
}

public sealed class CloudPushChannelConfig
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    [JsonPropertyName("token")]
    public string Token { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;
}

public sealed class CloudPushDeviceRegisterRequest
{
    [JsonPropertyName("contractVersion")]
    public int ContractVersion { get; set; } = 3;

    [JsonPropertyName("pushEnabled")]
    public bool PushEnabled { get; set; } = true;

    [JsonPropertyName("pushCategory")]
    public string PushCategory { get; set; } = "android_pull";

    [JsonPropertyName("pushToken")]
    public string PushToken { get; set; } = string.Empty;

    [JsonPropertyName("enableSseNotifications")]
    public bool EnableSseNotifications { get; set; } = true;

    [JsonPropertyName("channels")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<CloudPushChannelConfig>? Channels { get; set; }

    [JsonPropertyName("sessions")]
    public Dictionary<string, string> Sessions { get; set; } = [];

    [JsonPropertyName("term")]
    public int Term { get; set; } = 202601;

    [JsonPropertyName("universityId")]
    public int UniversityId { get; set; } = 3214;

    [JsonPropertyName("termStartDate")]
    public string TermStartDate { get; set; } = string.Empty;

    [JsonPropertyName("utility")]
    public CloudPushDeviceUtilityDto? Utility { get; set; }

    [JsonPropertyName("reminders")]
    public CloudPushDeviceRemindersDto? Reminders { get; set; }
}

public sealed class CloudPushDeviceRegisterResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("pushEnabled")]
    public bool PushEnabled { get; set; }

    [JsonPropertyName("pushCategory")]
    public string? PushCategory { get; set; }

    [JsonPropertyName("allocatedService")]
    public string? AllocatedService { get; set; }
}

public sealed class CloudPushDevicePatchRequest
{
    [JsonPropertyName("pushEnabled")]
    public bool? PushEnabled { get; set; }

    [JsonPropertyName("pushCategory")]
    public string? PushCategory { get; set; }

    [JsonPropertyName("enableSseNotifications")]
    public bool? EnableSseNotifications { get; set; }

    [JsonPropertyName("channels")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<CloudPushChannelConfig>? Channels { get; set; }
}

public sealed class CloudPushDeviceStatusResponse
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("pushEnabled")]
    public bool PushEnabled { get; set; }

    [JsonPropertyName("pushCategory")]
    public string? PushCategory { get; set; }

    [JsonPropertyName("allocatedService")]
    public string? AllocatedService { get; set; }

    [JsonPropertyName("allocationLabel")]
    public string? AllocationLabel { get; set; }

    [JsonPropertyName("allocationReady")]
    public bool AllocationReady { get; set; }

    [JsonPropertyName("allocationReason")]
    public string? AllocationReason { get; set; }

    [JsonPropertyName("lastPollAt")]
    public long LastPollAt { get; set; }

    [JsonPropertyName("lastPollError")]
    public string? LastPollError { get; set; }

    [JsonPropertyName("lastPushAt")]
    public long LastPushAt { get; set; }

    [JsonPropertyName("lastPushError")]
    public string? LastPushError { get; set; }

    [JsonPropertyName("activeChannelCount")]
    public int ActiveChannelCount { get; set; }
}

public sealed class CloudPushTestResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }

    [JsonPropertyName("allocatedService")]
    public string? AllocatedService { get; set; }
}

public sealed class CloudPushPollResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("skipped")]
    public bool Skipped { get; set; }

    [JsonPropertyName("reason")]
    public string? Reason { get; set; }

    [JsonPropertyName("newHomeworkCount")]
    public int NewHomeworkCount { get; set; }

    [JsonPropertyName("sentCount")]
    public int SentCount { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }
}

public sealed class CloudAuthDeviceDto
{
    [JsonPropertyName("bound")]
    public bool Bound { get; set; }

    [JsonPropertyName("deviceId")]
    public string? DeviceId { get; set; }

    [JsonPropertyName("deviceIdGenerated")]
    public bool DeviceIdGenerated { get; set; }

    [JsonPropertyName("deviceName")]
    public string? DeviceName { get; set; }

    [JsonPropertyName("platform")]
    public string? Platform { get; set; }

    [JsonPropertyName("osInfo")]
    public string? OsInfo { get; set; }

    [JsonPropertyName("appVersion")]
    public string? AppVersion { get; set; }

    [JsonPropertyName("createdAt")]
    public long CreatedAt { get; set; }

    [JsonPropertyName("lastSeenAt")]
    public long LastSeenAt { get; set; }

    [JsonPropertyName("lastIp")]
    public string? LastIp { get; set; }

    [JsonPropertyName("sseOnline")]
    public bool SseOnline { get; set; }

    [JsonPropertyName("hasPushRegistration")]
    public bool HasPushRegistration { get; set; }
}

public sealed class CloudAuthRegisterRequest
{
    [JsonPropertyName("username")]
    public string Username { get; set; } = string.Empty;

    [JsonPropertyName("password")]
    public string Password { get; set; } = string.Empty;

    [JsonPropertyName("displayName")]
    public string DisplayName { get; set; } = string.Empty;

    [JsonPropertyName("note")]
    public string Note { get; set; } = string.Empty;

    [JsonPropertyName("deviceId")]
    public string DeviceId { get; set; } = string.Empty;

    [JsonPropertyName("deviceName")]
    public string DeviceName { get; set; } = string.Empty;

    [JsonPropertyName("platform")]
    public string Platform { get; set; } = "unknown";

    [JsonPropertyName("osInfo")]
    public string OsInfo { get; set; } = string.Empty;

    [JsonPropertyName("appVersion")]
    public string AppVersion { get; set; } = string.Empty;
}

public sealed class CloudAuthLoginRequest
{
    [JsonPropertyName("username")]
    public string Username { get; set; } = string.Empty;

    [JsonPropertyName("password")]
    public string Password { get; set; } = string.Empty;

    [JsonPropertyName("deviceId")]
    public string DeviceId { get; set; } = string.Empty;

    [JsonPropertyName("deviceName")]
    public string DeviceName { get; set; } = string.Empty;

    [JsonPropertyName("platform")]
    public string Platform { get; set; } = "unknown";

    [JsonPropertyName("osInfo")]
    public string OsInfo { get; set; } = string.Empty;

    [JsonPropertyName("appVersion")]
    public string AppVersion { get; set; } = string.Empty;
}

public sealed class CloudAuthClaimRequest
{
    [JsonPropertyName("registrationTicket")]
    public string RegistrationTicket { get; set; } = string.Empty;

    [JsonPropertyName("deviceName")]
    public string DeviceName { get; set; } = string.Empty;

    [JsonPropertyName("platform")]
    public string Platform { get; set; } = "unknown";

    [JsonPropertyName("osInfo")]
    public string OsInfo { get; set; } = string.Empty;

    [JsonPropertyName("appVersion")]
    public string AppVersion { get; set; } = string.Empty;
}

public sealed class CloudAuthPairExchangeRequest
{
    [JsonPropertyName("pairCode")]
    public string PairCode { get; set; } = string.Empty;

    [JsonPropertyName("deviceId")]
    public string DeviceId { get; set; } = string.Empty;

    [JsonPropertyName("deviceName")]
    public string DeviceName { get; set; } = string.Empty;

    [JsonPropertyName("platform")]
    public string Platform { get; set; } = "unknown";

    [JsonPropertyName("osInfo")]
    public string OsInfo { get; set; } = string.Empty;

    [JsonPropertyName("appVersion")]
    public string AppVersion { get; set; } = string.Empty;
}

public sealed class CloudAuthSessionResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("token")]
    public string? Token { get; set; }

    [JsonPropertyName("registrationTicket")]
    public string? RegistrationTicket { get; set; }

    [JsonPropertyName("ticketExpiresAt")]
    public long TicketExpiresAt { get; set; }

    [JsonPropertyName("userId")]
    public string? UserId { get; set; }

    [JsonPropertyName("role")]
    public string? Role { get; set; }

    [JsonPropertyName("displayName")]
    public string? DisplayName { get; set; }

    [JsonPropertyName("subtitle")]
    public string? Subtitle { get; set; }

    [JsonPropertyName("hasAvatar")]
    public bool HasAvatar { get; set; }

    [JsonPropertyName("avatarUpdatedAt")]
    public long AvatarUpdatedAt { get; set; }

    [JsonPropertyName("deviceId")]
    public string? DeviceId { get; set; }

    [JsonPropertyName("deviceIdGenerated")]
    public bool DeviceIdGenerated { get; set; }

    [JsonPropertyName("deviceName")]
    public string? DeviceName { get; set; }

    [JsonPropertyName("platform")]
    public string? Platform { get; set; }

    [JsonPropertyName("osInfo")]
    public string? OsInfo { get; set; }

    [JsonPropertyName("appVersion")]
    public string? AppVersion { get; set; }

    [JsonPropertyName("device")]
    public CloudAuthDeviceDto? Device { get; set; }

    [JsonPropertyName("message")]
    public string? Message { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }
}

public sealed class CloudAuthPairCodeResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("pairCode")]
    public string? PairCode { get; set; }

    [JsonPropertyName("expiresAt")]
    public long ExpiresAt { get; set; }

    [JsonPropertyName("expiresInSeconds")]
    public int ExpiresInSeconds { get; set; }
}

public sealed class CloudAuthMeResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("userId")]
    public string? UserId { get; set; }

    [JsonPropertyName("role")]
    public string? Role { get; set; }

    [JsonPropertyName("displayName")]
    public string? DisplayName { get; set; }

    [JsonPropertyName("subtitle")]
    public string? Subtitle { get; set; }

    [JsonPropertyName("hasAvatar")]
    public bool HasAvatar { get; set; }

    [JsonPropertyName("avatarUpdatedAt")]
    public long AvatarUpdatedAt { get; set; }

    [JsonPropertyName("authType")]
    public string? AuthType { get; set; }

    [JsonPropertyName("hasPassword")]
    public bool HasPassword { get; set; }

    [JsonPropertyName("device")]
    public CloudAuthDeviceDto? Device { get; set; }
}

public sealed class CloudAuthProfileDto
{
    [JsonPropertyName("userId")]
    public string? UserId { get; set; }

    [JsonPropertyName("role")]
    public string? Role { get; set; }

    [JsonPropertyName("displayName")]
    public string? DisplayName { get; set; }

    [JsonPropertyName("subtitle")]
    public string? Subtitle { get; set; }

    [JsonPropertyName("hasAvatar")]
    public bool HasAvatar { get; set; }

    [JsonPropertyName("avatarUpdatedAt")]
    public long AvatarUpdatedAt { get; set; }
}

public sealed class CloudAuthProfileResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("profile")]
    public CloudAuthProfileDto? Profile { get; set; }
}

public sealed class CloudAuthUpdateProfileRequest
{
    [JsonPropertyName("displayName")]
    public string DisplayName { get; set; } = string.Empty;

    [JsonPropertyName("subtitle")]
    public string Subtitle { get; set; } = string.Empty;
}

public sealed class CloudAuthAvatarResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("hasAvatar")]
    public bool HasAvatar { get; set; }

    [JsonPropertyName("mimeType")]
    public string? MimeType { get; set; }

    [JsonPropertyName("sizeBytes")]
    public int SizeBytes { get; set; }

    [JsonPropertyName("etag")]
    public string? Etag { get; set; }

    [JsonPropertyName("avatarUpdatedAt")]
    public long AvatarUpdatedAt { get; set; }
}

public sealed class CloudPendingRegistrationFile
{
    public string ServerUrl { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Ticket { get; set; } = string.Empty;
    public long TicketExpiresAt { get; set; }
    public string DeviceId { get; set; } = string.Empty;
    public string DeviceName { get; set; } = string.Empty;
}

public sealed class CloudSyncManualTodoPayload
{
    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("dueAtMs")]
    public long? DueAtMs { get; set; }

    [JsonPropertyName("remindAtMs")]
    public long? RemindAtMs { get; set; }

    [JsonPropertyName("priority")]
    public string Priority { get; set; } = "normal";

    [JsonPropertyName("tags")]
    public List<string> Tags { get; set; } = [];

    [JsonPropertyName("note")]
    public string Note { get; set; } = string.Empty;

    [JsonPropertyName("location")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Location { get; set; }

    [JsonPropertyName("endAtMs")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? EndAtMs { get; set; }
}

public sealed class CloudSyncLocalFlagPayload
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }
}

public sealed class CloudSyncPeriodSlotDto
{
    [JsonPropertyName("period")]
    public int Period { get; set; }

    [JsonPropertyName("startTime")]
    public string StartTime { get; set; } = "08:00";

    [JsonPropertyName("endTime")]
    public string EndTime { get; set; } = "08:45";
}

public sealed class CloudSyncPeriodProfileDto
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "default";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "标准作息";

    [JsonPropertyName("activeWeeks")]
    public string ActiveWeeks { get; set; } = string.Empty;

    [JsonPropertyName("activeWeekdays")]
    public string ActiveWeekdays { get; set; } = string.Empty;

    [JsonPropertyName("locationKeywords")]
    public string LocationKeywords { get; set; } = string.Empty;

    [JsonPropertyName("periods")]
    public List<CloudSyncPeriodSlotDto> Periods { get; set; } = [];
}

public sealed class CloudSyncScheduleItemDto
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("teacher")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Teacher { get; set; }

    [JsonPropertyName("location")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Location { get; set; }

    [JsonPropertyName("weekday")]
    public int Weekday { get; set; } = 1;

    [JsonPropertyName("startPeriod")]
    public int StartPeriod { get; set; } = 1;

    [JsonPropertyName("endPeriod")]
    public int EndPeriod { get; set; } = 2;

    [JsonPropertyName("startWeek")]
    public int StartWeek { get; set; } = 1;

    [JsonPropertyName("endWeek")]
    public int EndWeek { get; set; } = 16;

    [JsonPropertyName("weekParity")]
    public string WeekParity { get; set; } = "Every";

    [JsonPropertyName("startTime")]
    public string StartTime { get; set; } = "08:00";

    [JsonPropertyName("endTime")]
    public string EndTime { get; set; } = "09:40";

    [JsonPropertyName("term")]
    public int Term { get; set; }

    [JsonPropertyName("customColor")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CustomColor { get; set; }

    [JsonPropertyName("credit")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Credit { get; set; }

    [JsonPropertyName("note")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Note { get; set; }
}

public sealed class CloudSyncScheduleOverrideDto
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("date")]
    public string Date { get; set; } = string.Empty;

    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "CancelCourse";

    [JsonPropertyName("scheduleItemId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ScheduleItemId { get; set; }

    [JsonPropertyName("substituteWeekday")]
    public int SubstituteWeekday { get; set; }

    [JsonPropertyName("overrideLocation")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OverrideLocation { get; set; }

    [JsonPropertyName("overrideStartPeriod")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? OverrideStartPeriod { get; set; }

    [JsonPropertyName("overrideEndPeriod")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? OverrideEndPeriod { get; set; }

    [JsonPropertyName("note")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Note { get; set; }
}

public sealed class CloudSyncNamedTimetableDto
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "default";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "主课表";

    [JsonPropertyName("term")]
    public int Term { get; set; }

    [JsonPropertyName("termStartDate")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TermStartDate { get; set; }

    [JsonPropertyName("totalWeeks")]
    public int TotalWeeks { get; set; } = 20;

    [JsonPropertyName("items")]
    public List<CloudSyncScheduleItemDto> Items { get; set; } = [];

    [JsonPropertyName("overrides")]
    public List<CloudSyncScheduleOverrideDto> Overrides { get; set; } = [];
}

public sealed class CloudSyncSchedulePayload
{
    [JsonPropertyName("termStartDate")]
    public string TermStartDate { get; set; } = string.Empty;

    [JsonPropertyName("periods")]
    public List<CloudSyncPeriodSlotDto> Periods { get; set; } = [];

    [JsonPropertyName("periodSchedules")]
    public List<CloudSyncPeriodProfileDto> PeriodSchedules { get; set; } = [];

    [JsonPropertyName("items")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<CloudSyncScheduleItemDto>? Items { get; set; }

    [JsonPropertyName("overrides")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<CloudSyncScheduleOverrideDto>? Overrides { get; set; }

    [JsonPropertyName("totalWeeks")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? TotalWeeks { get; set; }

    [JsonPropertyName("activeTimetableId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ActiveTimetableId { get; set; }

    [JsonPropertyName("timetables")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<CloudSyncNamedTimetableDto>? Timetables { get; set; }
}

public sealed class CloudSyncOverviewCardDto
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("kind")]
    public string Kind { get; set; } = OverviewCardConfig.KindCustom;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("value")]
    public string Value { get; set; } = string.Empty;

    [JsonPropertyName("unit")]
    public string Unit { get; set; } = string.Empty;

    [JsonPropertyName("subtitle")]
    public string Subtitle { get; set; } = string.Empty;

    [JsonPropertyName("tagText")]
    public string TagText { get; set; } = string.Empty;

    [JsonPropertyName("targetDate")]
    public string? TargetDate { get; set; }

    [JsonPropertyName("targetUrl")]
    public string? TargetUrl { get; set; }

    [JsonPropertyName("accentKind")]
    public string AccentKind { get; set; } = "accent";
}

/// <summary>
/// 跨端同步的软件可移植配置快照（不含本机绝对路径壁纸、窗口像素宽、设备 ID 与任何平台凭据）。
/// 挂在 <c>overview_cards|default</c> 载荷的可选字段 <c>appConfig</c> 中，
/// 无需修改线上服务端白名单且与旧版/鸿蒙客户端完全前向兼容。
/// </summary>
public sealed class CloudSyncAppConfigPayload
{
    [JsonPropertyName("campusProfile")]
    public string? CampusProfile { get; set; }

    [JsonPropertyName("yktBaseUrl")]
    public string? YktBaseUrl { get; set; }

    [JsonPropertyName("universityId")]
    public int? UniversityId { get; set; }

    [JsonPropertyName("term")]
    public int? Term { get; set; }

    [JsonPropertyName("termStartDate")]
    public string? TermStartDate { get; set; }

    [JsonPropertyName("schoolOaUrl")]
    public string? SchoolOaUrl { get; set; }

    [JsonPropertyName("jwLoginUrl")]
    public string? JwLoginUrl { get; set; }

    [JsonPropertyName("enableChaoxing")]
    public bool? EnableChaoxing { get; set; }

    [JsonPropertyName("enablePigai")]
    public bool? EnablePigai { get; set; }

    [JsonPropertyName("enableJwAcademic")]
    public bool? EnableJwAcademic { get; set; }

    [JsonPropertyName("enableUtilityModule")]
    public bool? EnableUtilityModule { get; set; }

    [JsonPropertyName("enableZcstCampusServices")]
    public bool? EnableZcstCampusServices { get; set; }

    [JsonPropertyName("themeModeIndex")]
    public int? ThemeModeIndex { get; set; }

    [JsonPropertyName("wallpaperOpacityPercent")]
    public double? WallpaperOpacityPercent { get; set; }

    [JsonPropertyName("openLinksInApp")]
    public bool? OpenLinksInApp { get; set; }

    [JsonPropertyName("listGroupModeIndex")]
    public int? ListGroupModeIndex { get; set; }

    [JsonPropertyName("listSortModeIndex")]
    public int? ListSortModeIndex { get; set; }

    [JsonPropertyName("completedAutoArchiveDays")]
    public int? CompletedAutoArchiveDays { get; set; }

    [JsonPropertyName("autoRefreshMinutes")]
    public int? AutoRefreshMinutes { get; set; }

    [JsonPropertyName("classReminderMinutes")]
    public int? ClassReminderMinutes { get; set; }

    [JsonPropertyName("notifyOnNewHomework")]
    public bool? NotifyOnNewHomework { get; set; }

    [JsonPropertyName("notifyDueSoon")]
    public bool? NotifyDueSoon { get; set; }

    [JsonPropertyName("dueSoonMinutes")]
    public int? DueSoonMinutes { get; set; }

    [JsonPropertyName("notifyOverdueDaily")]
    public bool? NotifyOverdueDaily { get; set; }

    [JsonPropertyName("overdueDailyTime")]
    public string? OverdueDailyTime { get; set; }

    [JsonPropertyName("cloudPushEnabled")]
    public bool? CloudPushEnabled { get; set; }

    [JsonPropertyName("electricityAccount")]
    public string? ElectricityAccount { get; set; }

    [JsonPropertyName("electricityRoomLabel")]
    public string? ElectricityRoomLabel { get; set; }

    [JsonPropertyName("electricityLowThreshold")]
    public double? ElectricityLowThreshold { get; set; }

    [JsonPropertyName("updateSource")]
    public string? UpdateSource { get; set; }

    /// <summary>教务考试与手动补录考试缓存（跨端同步，确保电脑抓取后手机待办与考试页同步可见）。</summary>
    [JsonPropertyName("examCache")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExamCacheFile? ExamCache { get; set; }
}

public sealed class CloudSyncOverviewCardsPayload
{
    [JsonPropertyName("cards")]
    public List<CloudSyncOverviewCardDto> Cards { get; set; } = [];

    [JsonPropertyName("widgetMiniCards")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? WidgetMiniCards { get; set; }

    [JsonPropertyName("appConfig")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CloudSyncAppConfigPayload? AppConfig { get; set; }
}

public sealed record CloudSyncScope(
    bool ManualTodos = true,
    bool PeriodSchedules = true,
    bool OverviewCards = true);

public sealed class CloudSyncDataBag
{
    public required List<TodoItem> ManualTodos { get; init; }
    public required LocalState LocalState { get; init; }
    public string? TermStartDate { get; set; }
    public List<PeriodSlot> Periods { get; set; } = [];
    public List<PeriodScheduleProfile> PeriodSchedules { get; set; } = [];
    public List<ScheduleItem>? ScheduleItems { get; set; }
    public List<ScheduleOverride>? ScheduleOverrides { get; set; }
    public int? TotalWeeks { get; set; }
    public string? ActiveTimetableId { get; set; }
    public List<NamedTimetable>? NamedTimetables { get; set; }
    /// <summary>远端本次是否下发了具体课表条目/调休/多课表（兼容旧版只传作息时间表时不动本机课程）。</summary>
    public bool RemoteIncludedScheduleCourses { get; set; }
    public List<OverviewCardConfig> OverviewCards { get; set; } = [];
    public List<string>? WidgetMiniCards { get; set; }
    public CloudSyncAppConfigPayload? AppConfig { get; set; }
}

public sealed class CloudSyncWireChange
{
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = string.Empty;

    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("baseRev")]
    public long BaseRev { get; set; }

    [JsonPropertyName("updatedAtMs")]
    public long UpdatedAtMs { get; set; }

    [JsonPropertyName("deleted")]
    public bool Deleted { get; set; }

    [JsonPropertyName("payload")]
    public JsonElement? Payload { get; set; }
}

public sealed class CloudSyncRequest
{
    [JsonPropertyName("protocol")]
    public int Protocol { get; set; } = CloudSyncProtocol.Version;

    [JsonPropertyName("cursorRev")]
    public long CursorRev { get; set; }

    [JsonPropertyName("changes")]
    public List<CloudSyncWireChange> Changes { get; set; } = [];
}

public sealed class CloudSyncRemoteChange
{
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = string.Empty;

    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("rev")]
    public long Rev { get; set; }

    [JsonPropertyName("updatedAtMs")]
    public long UpdatedAtMs { get; set; }

    [JsonPropertyName("updatedBy")]
    public string UpdatedBy { get; set; } = string.Empty;

    [JsonPropertyName("deleted")]
    public bool Deleted { get; set; }

    [JsonPropertyName("payload")]
    public JsonElement? Payload { get; set; }
}

public sealed class CloudSyncAck
{
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = string.Empty;

    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("rev")]
    public long Rev { get; set; }

    [JsonPropertyName("accepted")]
    public bool Accepted { get; set; }
}

public sealed class CloudSyncResponse
{
    [JsonPropertyName("protocol")]
    public int Protocol { get; set; }

    [JsonPropertyName("serverRev")]
    public long ServerRev { get; set; }

    [JsonPropertyName("serverTimeMs")]
    public long ServerTimeMs { get; set; }

    [JsonPropertyName("changes")]
    public List<CloudSyncRemoteChange> Changes { get; set; } = [];

    [JsonPropertyName("acks")]
    public List<CloudSyncAck> Acks { get; set; } = [];
}

public sealed class CloudSyncPendingEntry
{
    public string Kind { get; set; } = string.Empty;
    public string Id { get; set; } = string.Empty;
    public long BaseRev { get; set; }
    public long UpdatedAtMs { get; set; }
    public bool Deleted { get; set; }
    public CloudSyncManualTodoPayload? ManualTodo { get; set; }
    public bool? FlagEnabled { get; set; }
    public CloudSyncSchedulePayload? Schedule { get; set; }
    public CloudSyncOverviewCardsPayload? OverviewCards { get; set; }
}

public sealed class CloudSyncLocalState
{
    public int SchemaVersion { get; set; } = DataCompatibility.CurrentSchemaVersion;
    public long CursorRev { get; set; }
    public long LastSyncedAtMs { get; set; }
    public bool InitialSeeded { get; set; }
    public string? LastSyncedExamHash { get; set; }
    public Dictionary<string, long> RecordRevs { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, CloudSyncPendingEntry> Pending { get; set; } = new(StringComparer.Ordinal);
}

public sealed record CloudSyncOutcome(
    bool Succeeded,
    bool ManualTodosChanged,
    bool LocalStateChanged,
    bool ScheduleChanged,
    bool OverviewCardsChanged,
    int PushedCount,
    int PulledCount,
    long ServerRev,
    string Message,
    bool AppConfigChanged = false,
    IReadOnlyList<CloudSyncRemoteChange>? AppliedManualDeltas = null,
    IReadOnlyList<CloudSyncRemoteChange>? AppliedFlagDeltas = null);
