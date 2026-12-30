using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using UniversityTodos.Models;

namespace UniversityTodos.Services;

/// <summary>
/// 源生成的 JSON 序列化上下文。
/// <para>
/// 为什么需要它：裁剪发布（PublishTrimmed）会移除反射序列化所需的元数据，
/// 反射式 <see cref="JsonSerializer"/> 在运行时直接抛
/// 「Deserialization of types without a parameterless constructor」。
/// 源生成在编译期产出序列化代码，不依赖反射，是裁剪/AOT 环境下唯一可靠的路径。
/// </para>
/// <para>
/// 这里列出的类型覆盖全部序列化点：雨课堂接口 DTO（见 <see cref="YktApiClient"/>）、
/// 会话文件（<see cref="SessionStore"/>）、本地状态（<see cref="LocalStateStore"/>）、
/// 应用设置（<see cref="AppSettings"/>）。新增需要序列化的类型时必须补一条
/// <c>[JsonSerializable]</c>，否则裁剪版会在运行时炸。
/// </para>
/// <para>
/// 容错选项（大小写不敏感、数字可从字符串读出、容忍尾逗号/注释）会被烘进生成的代码，
/// 与历史上反射路径的运行时配置保持一致。<c>WriteIndented</c> 让落盘的
/// session/settings/local-state 保持可读格式；对 POST 请求体只是多几个空格，无害。
/// </para>
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    NumberHandling = JsonNumberHandling.AllowReadingFromString,
    AllowTrailingCommas = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    WriteIndented = true)]
// ---- 雨课堂接口 DTO ----
[JsonSerializable(typeof(List<YktCourse>))]
[JsonSerializable(typeof(YktCourse))]
[JsonSerializable(typeof(List<YktArchivedClassroom>))]
[JsonSerializable(typeof(YktArchivedClassroom))]
[JsonSerializable(typeof(List<YktActivity>))]
[JsonSerializable(typeof(YktActivity))]
[JsonSerializable(typeof(YktProgressData))]
[JsonSerializable(typeof(Dictionary<string, YktLeafProgress>))]
[JsonSerializable(typeof(YktLeafDetail))]
[JsonSerializable(typeof(List<YktChapter>))]
[JsonSerializable(typeof(YktChapter))]
[JsonSerializable(typeof(YktUserProfile))]
[JsonSerializable(typeof(YktProgressRequest))]
[JsonSerializable(typeof(YktMarkAllReadRequest))]
// ---- 本地持久化 ----
[JsonSerializable(typeof(SessionFile))]
[JsonSerializable(typeof(ChaoxingSessionFile))]
[JsonSerializable(typeof(PigaiSessionFile))]
[JsonSerializable(typeof(SessionStore.ProtectedEnvelope))]
[JsonSerializable(typeof(CredentialStore.CredentialEnvelope))]
[JsonSerializable(typeof(CredentialFile))]
[JsonSerializable(typeof(LocalState))]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(OverviewCardConfig))]
[JsonSerializable(typeof(List<OverviewCardConfig>))]
[JsonSerializable(typeof(TodoCacheFile))]
[JsonSerializable(typeof(TodoAttachment))]
[JsonSerializable(typeof(List<TodoAttachment>))]
[JsonSerializable(typeof(ManualTodoFile))]
[JsonSerializable(typeof(ReminderState))]
[JsonSerializable(typeof(ElectricityCacheFile))]
[JsonSerializable(typeof(ElectricityReminderState))]
[JsonSerializable(typeof(ElectricityBindRoomRequest))]
[JsonSerializable(typeof(ElectricityDailyUsageRequest))]
[JsonSerializable(typeof(ElectricityDailyRecord))]
[JsonSerializable(typeof(List<ElectricityDailyRecord>))]
[JsonSerializable(typeof(List<ElectricityRoom>))]
[JsonSerializable(typeof(ElectricityUsageSnapshot))]
[JsonSerializable(typeof(List<ElectricityUsageSnapshot>))]
[JsonSerializable(typeof(WaterCacheFile))]
[JsonSerializable(typeof(List<WaterBill>))]
[JsonSerializable(typeof(WaterSessionFile))]
[JsonSerializable(typeof(WaterSessionCookie))]
[JsonSerializable(typeof(List<WaterSessionCookie>))]
// ---- 更新检查与更新包 ----
[JsonSerializable(typeof(ReleaseInfo))]
// 用「列出 release」接口（/releases/latest 不返回 assets，拿不到下载地址）。
[JsonSerializable(typeof(List<ReleaseInfo>))]
[JsonSerializable(typeof(ReleaseAsset))]
[JsonSerializable(typeof(List<ReleaseAsset>))]
[JsonSerializable(typeof(UpdateManifest))]
[JsonSerializable(typeof(UpdateManifestInstaller))]
// ---- 课表（教务系统导入）----
[JsonSerializable(typeof(ScheduleFile))]
[JsonSerializable(typeof(ScheduleItem))]
[JsonSerializable(typeof(List<ScheduleItem>))]
[JsonSerializable(typeof(ScheduleOverride))]
[JsonSerializable(typeof(List<ScheduleOverride>))]
[JsonSerializable(typeof(NamedTimetable))]
[JsonSerializable(typeof(List<NamedTimetable>))]
[JsonSerializable(typeof(PeriodSlot))]
[JsonSerializable(typeof(List<PeriodSlot>))]
[JsonSerializable(typeof(PeriodScheduleProfile))]
[JsonSerializable(typeof(List<PeriodScheduleProfile>))]
[JsonSerializable(typeof(PeriodScheduleBundle))]
[JsonSerializable(typeof(JwProfile))]
[JsonSerializable(typeof(JwSessionFile))]
[JsonSerializable(typeof(JwSessionCookie))]
[JsonSerializable(typeof(List<JwSessionCookie>))]
[JsonSerializable(typeof(ExamCacheFile))]
[JsonSerializable(typeof(ExamInfo))]
[JsonSerializable(typeof(List<ExamInfo>))]
[JsonSerializable(typeof(GradeCacheFile))]
[JsonSerializable(typeof(GradeInfo))]
[JsonSerializable(typeof(List<GradeInfo>))]
[JsonSerializable(typeof(AcademicStats))]
// 正方课表 JSON 直取路径（xskbcx_cxXsKb 的 kbList）。
[JsonSerializable(typeof(ZhengfangKbRow))]
[JsonSerializable(typeof(List<ZhengfangKbRow>))]
// WebView 脚本参数转义 / 字符串解壳（避免零散处回落到反射序列化）。
[JsonSerializable(typeof(string))]
// ---- 自建事项云同步（协议 v1）----
[JsonSerializable(typeof(CloudSyncTokenFile))]
[JsonSerializable(typeof(CloudSyncHealthResponse))]
[JsonSerializable(typeof(CloudSyncErrorResponse))]
[JsonSerializable(typeof(CloudSyncEventPayload))]
[JsonSerializable(typeof(CloudSyncManualTodoPayload))]
[JsonSerializable(typeof(CloudSyncLocalFlagPayload))]
[JsonSerializable(typeof(CloudSyncPeriodSlotDto))]
[JsonSerializable(typeof(List<CloudSyncPeriodSlotDto>))]
[JsonSerializable(typeof(CloudSyncPeriodProfileDto))]
[JsonSerializable(typeof(List<CloudSyncPeriodProfileDto>))]
[JsonSerializable(typeof(CloudSyncScheduleItemDto))]
[JsonSerializable(typeof(List<CloudSyncScheduleItemDto>))]
[JsonSerializable(typeof(CloudSyncScheduleOverrideDto))]
[JsonSerializable(typeof(List<CloudSyncScheduleOverrideDto>))]
[JsonSerializable(typeof(CloudSyncNamedTimetableDto))]
[JsonSerializable(typeof(List<CloudSyncNamedTimetableDto>))]
[JsonSerializable(typeof(CloudSyncSchedulePayload))]
[JsonSerializable(typeof(CloudSyncOverviewCardDto))]
[JsonSerializable(typeof(List<CloudSyncOverviewCardDto>))]
[JsonSerializable(typeof(CloudSyncAppConfigPayload))]
[JsonSerializable(typeof(CloudSyncOverviewCardsPayload))]
[JsonSerializable(typeof(CloudSyncWireChange))]
[JsonSerializable(typeof(List<CloudSyncWireChange>))]
[JsonSerializable(typeof(CloudSyncRequest))]
[JsonSerializable(typeof(CloudSyncRemoteChange))]
[JsonSerializable(typeof(List<CloudSyncRemoteChange>))]
[JsonSerializable(typeof(CloudSyncAck))]
[JsonSerializable(typeof(List<CloudSyncAck>))]
[JsonSerializable(typeof(CloudSyncResponse))]
[JsonSerializable(typeof(CloudSyncPendingEntry))]
[JsonSerializable(typeof(CloudSyncLocalState))]
// ---- 统一云账号、设备认证、个人资料与自定义头像 ----
[JsonSerializable(typeof(CloudAuthDeviceDto))]
[JsonSerializable(typeof(CloudAuthRegisterRequest))]
[JsonSerializable(typeof(CloudAuthLoginRequest))]
[JsonSerializable(typeof(CloudAuthClaimRequest))]
[JsonSerializable(typeof(CloudAuthPairExchangeRequest))]
[JsonSerializable(typeof(CloudAuthSessionResponse))]
[JsonSerializable(typeof(CloudAuthPairCodeResponse))]
[JsonSerializable(typeof(CloudAuthMeResponse))]
[JsonSerializable(typeof(CloudAuthProfileDto))]
[JsonSerializable(typeof(CloudAuthProfileResponse))]
[JsonSerializable(typeof(CloudAuthUpdateProfileRequest))]
[JsonSerializable(typeof(CloudAuthAvatarResponse))]
[JsonSerializable(typeof(CloudPendingRegistrationFile))]
// ---- 离线通知收件箱、安卓自适应云推送与本地闹钟 ----
[JsonSerializable(typeof(CloudNotificationItem))]
[JsonSerializable(typeof(List<CloudNotificationItem>))]
[JsonSerializable(typeof(CloudNotificationsResponse))]
[JsonSerializable(typeof(CloudNotificationCursorFile))]
[JsonSerializable(typeof(LocalAlarmSpec))]
[JsonSerializable(typeof(List<LocalAlarmSpec>))]
[JsonSerializable(typeof(LocalAlarmStoreFile))]
[JsonSerializable(typeof(CloudPushDeviceUtilityDto))]
[JsonSerializable(typeof(CloudPushDeviceRemindersDto))]
[JsonSerializable(typeof(CloudPushDeviceRegisterRequest))]
[JsonSerializable(typeof(CloudPushDeviceRegisterResponse))]
[JsonSerializable(typeof(CloudPushDevicePatchRequest))]
[JsonSerializable(typeof(CloudPushChannelConfig))]
[JsonSerializable(typeof(CloudPushDeviceStatusResponse))]
[JsonSerializable(typeof(CloudPushTestResponse))]
[JsonSerializable(typeof(CloudPushPollResponse))]
[JsonSerializable(typeof(AdaptFeedbackRequest))]
[JsonSerializable(typeof(AdaptFeedbackResponse))]
[JsonSerializable(typeof(AdaptFeedbackStatusResponse))]
[JsonSerializable(typeof(RemoteSchoolAdapter))]
[JsonSerializable(typeof(List<RemoteSchoolAdapter>))]
[JsonSerializable(typeof(RemoteSchoolEntry))]
[JsonSerializable(typeof(List<RemoteSchoolEntry>))]
[JsonSerializable(typeof(SchoolAcademicScriptRule))]
[JsonSerializable(typeof(List<SchoolAcademicScriptRule>))]
[JsonSerializable(typeof(AcademicRulesPack))]
[JsonSerializable(typeof(AcademicRulesManifest))]
// ---- 群消息智能识别与 OpenAI 兼容解析 DTO ----
[JsonSerializable(typeof(AiParserKeyFile))]
[JsonSerializable(typeof(OpenAiChatRequest))]
[JsonSerializable(typeof(OpenAiChatMessage))]
[JsonSerializable(typeof(List<OpenAiChatMessage>))]
[JsonSerializable(typeof(OpenAiResponseFormat))]
[JsonSerializable(typeof(OpenAiChatResponse))]
[JsonSerializable(typeof(OpenAiChatChoice))]
[JsonSerializable(typeof(List<OpenAiChatChoice>))]
[JsonSerializable(typeof(OpenAiChatErrorEnvelope))]
[JsonSerializable(typeof(OpenAiChatErrorBody))]
[JsonSerializable(typeof(AiParsedResponseDto))]
[JsonSerializable(typeof(AiParsedItemDto))]
[JsonSerializable(typeof(List<AiParsedItemDto>))]
[JsonSerializable(typeof(Dictionary<string, List<string>>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
// internal：上下文包含 internal 的 SessionStore.ProtectedEnvelope，
// public 上下文会导致生成代码的可访问性不一致（CS0053）。全部使用点都在本程序集内。
internal partial class AppJsonContext : JsonSerializerContext;
