using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using UniversityTodos.Models;

namespace UniversityTodos.Services;

/// <summary>校园环境预设标识。</summary>
public static class CampusProfiles
{
    /// <summary>全国高校通用模式（默认）：雨课堂/学习通/批改网/通用正方教务，不预填任何特定高校域名。</summary>
    public const string General = "general";

    /// <summary>珠海科技学院预设：一键开启珠科信息门户、校内水费与完美校园电费等校内服务。</summary>
    public const string Zcst = "zcst";
}

/// <summary>
/// 应用级设置（校园环境、雨课堂站点、模块开关、学期等），持久化在 <c>settings.json</c>
/// （与会话文件同目录，见 <see cref="AppPaths.DataDirectory"/>）。界面入口是主界面里的「设置」页。
/// 文件不存在或损坏时回落到通用高校默认值。
/// </summary>
public sealed class AppSettings
{
    /// <summary>数据格式版本；高于程序支持版本时进入只读（见 <see cref="DataCompatibility"/>）。</summary>
    public int SchemaVersion { get; set; } = DataCompatibility.CurrentSchemaVersion;

    /// <summary>校园预设：<c>general</c>（全国高校通用，默认）或 <c>zcst</c>（珠海科技学院预设）。</summary>
    public string CampusProfile { get; set; } = CampusProfiles.General;

    /// <summary>雨课堂站点根地址（默认长江雨课堂，支持荷塘 / 黄河 / 标准版及自定义 <c>*.yuketang.cn</c> 校域）。</summary>
    public string YktBaseUrl { get; set; } = YktUrls.DefaultBase;

    /// <summary>所属高校 id。0 表示自动从登录 Cookie 与课程元数据探测；珠科预设为 3214。</summary>
    public int UniversityId { get; set; }

    /// <summary>学期标识（如 202601 = 2026-2027 学年第一学期）。0 表示雨课堂自动同步最新学期，界面按当前日期推算默认学年学期。</summary>
    public int Term { get; set; }

    /// <summary>是否启用学习通模块（侧栏网课视图、快捷入口与账号卡片）。</summary>
    public bool EnableChaoxing { get; set; } = true;

    /// <summary>是否启用批改网模块（快捷入口与账号卡片）。</summary>
    public bool EnablePigai { get; set; } = true;

    /// <summary>是否启用教务课表与考试成绩模块（支持通用正方教务）。</summary>
    public bool EnableJwAcademic { get; set; } = true;

    /// <summary>是否启用宿舍水电费模块（通用模式默认关闭；接入完美校园电费或珠科预设可开启）。</summary>
    public bool EnableUtilityModule { get; set; }

    /// <summary>是否启用珠海科技学院专属校内服务（珠科水费轻应用与珠科统一认证门户保活）。</summary>
    public bool EnableZcstCampusServices { get; set; }

    /// <summary>根据日期推算当前默认学年学期码（9-1 月为当年第 1 学期，2-8 月为上年第 2 学期）。</summary>
    public static int InferDefaultTerm(DateTime? today = null)
    {
        var d = today ?? DateTime.Today;
        return d.Month >= 9
            ? d.Year * 100 + 1
            : (d.Month == 1 ? (d.Year - 1) * 100 + 1 : (d.Year - 1) * 100 + 2);
    }

    /// <summary>把设置中的 <see cref="Term"/>（允许 0=自动）解析为界面/课表/成绩可用的正数六位学期码。</summary>
    public static int ResolveDisplayTerm(int term, DateTime? today = null)
        => term >= 200001 ? term : InferDefaultTerm(today);

    /// <summary>
    /// 学期第一周的周一（<c>yyyy-MM-dd</c>）。空 = 未设置。
    /// <para>
    /// 课表用它把「第 N 周 + 星期几」换算成具体日期。教务系统的课表**只给周次**，
    /// 具体日期必须由这个基准推出来；没有它就只能按周次展示、显示不了日期
    /// （刻意不编造日期——假日期比没有日期更容易误导）。
    /// </para>
    /// </summary>
    public string? TermStartDate { get; set; }

    /// <summary>待办界面壁纸图片的本地路径（null/空 = 不用壁纸，显示桌面磨砂）。</summary>
    public string? WallpaperPath { get; set; }

    /// <summary>背景透明度（0–85，越大越透：壁纸或桌面磨砂透出界面的程度）。</summary>
    public double WallpaperOpacityPercent { get; set; } = 30;

    /// <summary>主题：0 = 浅色，1 = 深色，2 = 跟随系统。</summary>
    public int ThemeModeIndex { get; set; } = 2;

    /// <summary>点窗口「关闭」的行为：0 = 最小化到托盘继续运行（默认），1 = 直接退出程序。</summary>
    public int CloseBehaviorIndex { get; set; }

    /// <summary>桌面端点击雨课堂 / 学习通 / 批改网链接时是否在应用内 WebView 窗口打开（默认 true）。</summary>
    public bool OpenLinksInApp { get; set; } = true;

    /// <summary>旧版珠科校内 OA 地址（老用户迁移用）。</summary>
    public const string LegacySchoolOaUrl = "https://oa.zcst.edu.cn";

    /// <summary>珠海科技学院预设的信息门户入口网址。</summary>
    public const string ZcstSchoolOaUrl = "https://my.zcst.edu.cn/_web/sopplus/sopplus/index.html";

    /// <summary>珠海科技学院预设的正方教务登录网址。</summary>
    public const string ZcstJwLoginUrl = "https://jw.zcst.edu.cn/";

    /// <summary>珠海科技学院默认高校 ID。</summary>
    public const int ZcstUniversityId = 3214;

    /// <summary>向后兼容常量，指向珠科信息门户；通用模式默认留空。</summary>
    public const string DefaultSchoolOaUrl = ZcstSchoolOaUrl;

    /// <summary>本校信息门户快捷入口网址（通用模式默认留空，由用户按需填写；珠科预设自动填珠科门户）。</summary>
    public string SchoolOaUrl { get; set; } = string.Empty;

    /// <summary>一键切换校园预设（保留用户的待办/主题/壁纸等个性化配置）。</summary>
    public void ApplyCampusProfile(string profile)
    {
        if (string.Equals(profile, CampusProfiles.Zcst, StringComparison.OrdinalIgnoreCase))
        {
            CampusProfile = CampusProfiles.Zcst;
            YktBaseUrl = YktUrls.ChangjiangBase;
            if (UniversityId <= 0) UniversityId = ZcstUniversityId;
            if (string.IsNullOrWhiteSpace(SchoolOaUrl)) SchoolOaUrl = ZcstSchoolOaUrl;
            EnableChaoxing = true;
            EnablePigai = true;
            EnableJwAcademic = true;
            EnableUtilityModule = true;
            EnableZcstCampusServices = true;
            return;
        }

        CampusProfile = CampusProfiles.General;
        if (UniversityId == ZcstUniversityId) UniversityId = 0;
        if (SchoolOaUrl.Contains("zcst.edu.cn", StringComparison.OrdinalIgnoreCase))
            SchoolOaUrl = string.Empty;
        EnableZcstCampusServices = false;
        EnableUtilityModule = false;
    }

    /// <summary>桌面三栏：侧边栏宽度（DIP，GridSplitter 拖动后记忆）。</summary>
    public double SidebarWidth { get; set; } = 240;

    /// <summary>桌面三栏：待办列表栏宽度（DIP）。详情栏按需展开时参考该宽度或自身宽度。</summary>
    public double ListWidth { get; set; } = 400;

    /// <summary>桌面右侧按需详情面板的宽度（DIP，拖动后记忆）。</summary>
    public double DetailWidth { get; set; } = 360;

    /// <summary>
    /// 「我的一天」顶部可自定义 Bento 卡片列表。
    /// <c>null</c> 表示尚未自定义，首次加载自动填充默认 3 张卡片；空集合表示用户主动全部移除。
    /// </summary>
    public List<OverviewCardConfig>? OverviewCards { get; set; }

    /// <summary>
    /// 桌面小组件顶部可自定义迷你卡片类型列表（如 <c>next-class</c>、<c>pending</c>、<c>exams</c>、<c>announcements</c>、<c>utility</c>）。
    /// <c>null</c> 表示按校园模块自动默认；空集合表示用户隐藏全部迷你卡。
    /// </summary>
    public List<string>? WidgetMiniCards { get; set; }

    // ---------------- 列表视图偏好 ----------------

    /// <summary>「计划内 / 作业」的分组方式：0 = 不分组，1 = 按来源，2 = 按课程。</summary>
    public int ListGroupModeIndex { get; set; }

    /// <summary>「计划内 / 作业」的排序方式：0 = 按时间，1 = 按优先级。</summary>
    public int ListSortModeIndex { get; set; }

    /// <summary>分组方式归一化：手改 settings.json 写出越界值时夹回合法区间。</summary>
    public static int NormalizeListGroupMode(int value) => Math.Clamp(value, 0, 2);

    /// <summary>排序方式归一化。</summary>
    public static int NormalizeListSortMode(int value) => Math.Clamp(value, 0, 1);

    /// <summary>
    /// 已完成事项自动归档天数（默认 30 天；<c>0</c> = 关闭自动归档）。
    /// 超过该天数的已完成记录会从「已完成」默认首屏移入「已归档」分栏，显著降低长列表加载与渲染耗时，
    /// 同时保留完整数据且仍可随时切换查看或通过全局搜索检索。
    /// </summary>
    public int CompletedAutoArchiveDays { get; set; } = DefaultCompletedAutoArchiveDays;

    public const int DefaultCompletedAutoArchiveDays = 30;
    public const int MaxCompletedAutoArchiveDays = 3650;

    /// <summary>归一化已完成自动归档天数：0 表示关闭，否则夹在 1..3650 天。</summary>
    public static int NormalizeCompletedAutoArchiveDays(int days) =>
        days <= 0 ? 0 : Math.Clamp(days, 1, MaxCompletedAutoArchiveDays);

    // ---------------- 自动同步与通知 ----------------

    /// <summary>
    /// 自动同步间隔（分钟）。<c>0</c> = 关闭自动同步。
    /// 下限由界面与校验共同保证在 <see cref="MinRefreshMinutes"/>。
    /// </summary>
    public int AutoRefreshMinutes { get; set; } = 30;

    /// <summary>间隔的合法下限（分钟）。太小会频繁请求雨课堂，容易被风控。</summary>
    public const int MinRefreshMinutes = 5;

    /// <summary>间隔的合法上限（分钟）。</summary>
    public const int MaxRefreshMinutes = 24 * 60;

    /// <summary>发现新作业时是否发系统通知。</summary>
    public bool NotifyOnNewHomework { get; set; } = true;

    /// <summary>完美校园学号（宿舍电费查询）。</summary>
    public string ElectricityAccount { get; set; } = string.Empty;

    /// <summary>宿舍剩余电量低于该值时提醒（度）。</summary>
    public double ElectricityLowBalanceThreshold { get; set; } = 20;

    /// <summary>是否发送宿舍低电量系统通知。</summary>
    public bool NotifyElectricityLowBalance { get; set; } = true;

    /// <summary>是否在截止前发「即将截止」提醒。</summary>
    public bool NotifyDueSoon { get; set; } = true;

    /// <summary>临近截止提醒的提前量（分钟）。</summary>
    public int DueSoonMinutes { get; set; } = DefaultDueSoonMinutes;

    /// <summary>默认提前 60 分钟提醒即将截止。</summary>
    public const int DefaultDueSoonMinutes = 60;

    /// <summary>临近截止提醒的下限（分钟）。</summary>
    public const int MinDueSoonMinutes = 5;

    /// <summary>临近截止提醒的上限（分钟）。</summary>
    public const int MaxDueSoonMinutes = 24 * 60;

    /// <summary>临近截止提前量归一化：越界一律夹回合法区间。</summary>
    public static int NormalizeDueSoonMinutes(int minutes) =>
        Math.Clamp(minutes, MinDueSoonMinutes, MaxDueSoonMinutes);

    /// <summary>是否每天发一条逾期汇总。</summary>
    public bool NotifyOverdue { get; set; } = true;

    /// <summary>逾期汇总的发送时刻（<c>HH:mm</c>）；过了这个点当天才发。</summary>
    public string OverdueDigestTime { get; set; } = "08:00";

    /// <summary>汇总时刻是否合法（<c>HH:mm</c>，24 小时制）。</summary>
    public static bool IsValidDigestTime(string? value) =>
        value is { Length: 5 } && value[2] == ':'
        && char.IsAsciiDigit(value[0]) && char.IsAsciiDigit(value[1])
        && char.IsAsciiDigit(value[3]) && char.IsAsciiDigit(value[4])
        && (value[0] - '0') * 10 + (value[1] - '0') < 24
        && (value[3] - '0') * 10 + (value[4] - '0') < 60;

    /// <summary>是否随系统开机自动启动（仅 Windows 安装/便携版生效）。</summary>
    public bool LaunchAtLogin { get; set; }

    /// <summary>
    /// 上课前多少分钟发提醒。<c>0</c> = 不提醒。
    /// <para>
    /// 依赖「学期第一周的周一」（<see cref="TermStartDate"/>）：课表只有周次，
    /// 没有这个基准就算不出今天第几节是几点，也就无从提醒。
    /// </para>
    /// </summary>
    public int ClassReminderMinutes { get; set; } = DefaultClassReminderMinutes;

    /// <summary>默认提前 15 分钟提醒。</summary>
    public const int DefaultClassReminderMinutes = 15;

    /// <summary>提醒提前量的下限（分钟）。</summary>
    public const int MinClassReminderMinutes = 0;

    /// <summary>提醒提前量的上限（分钟）。一节课也就 45 分钟，超过 2 小时没有意义。</summary>
    public const int MaxClassReminderMinutes = 120;

    /// <summary>提醒提前量归一化：越界一律夹回合法区间（手改 settings.json 也兜得住）。</summary>
    public static int NormalizeClassReminderMinutes(int minutes) =>
        Math.Clamp(minutes, MinClassReminderMinutes, MaxClassReminderMinutes);

    /// <summary>
    /// 是否接收**预发布版**（prerelease）更新。
    /// <para>
    /// 默认 <c>false</c>：预发布版本是给测试用的，不该推给正式版用户。
    /// 打开后「检查更新」会把 prerelease/draft 也纳入候选。
    /// </para>
    /// </summary>
    public bool IncludePrereleaseUpdates { get; set; }

    /// <summary>手动选择的程序更新源偏好：auto（双源自动切换）/ gitea（仅 Gitea 镜像）/ github（仅 GitHub 官方）。</summary>
    public string UpdateSource { get; set; } = UpdateService.SourceAuto;

    // ---------------- 个人信息（设置页手动填写，不再从雨课堂拉取） ----------------

    /// <summary>用户自定义姓名。null/空 = 显示「未登录」占位。</summary>
    public string? CustomUserName { get; set; }

    /// <summary>用户自定义副标题（学校 / 学号）。</summary>
    public string? CustomUserSubtitle { get; set; }

    /// <summary>用户自定义头像地址（本地缓存路径，由选图或云端同步写入）。</summary>
    public string? CustomAvatarUrl { get; set; }

    /// <summary>已登录的 UniversityTodos 云账号用户名（离线启动时用于立即展示）。</summary>
    public string CloudAccountUserId { get; set; } = string.Empty;

    /// <summary>云账号角色（admin / user）。</summary>
    public string CloudAccountRole { get; set; } = string.Empty;

    /// <summary>云账号认证方式（session / legacy_token）。</summary>
    public string CloudAccountAuthType { get; set; } = string.Empty;

    /// <summary>已绑定的本机设备友好名称（用于设置页展示）。</summary>
    public string CloudAccountDeviceName { get; set; } = string.Empty;

    /// <summary>云端头像更新时间戳（用于判断是否需要重新拉取头像）。</summary>
    public long CloudAvatarUpdatedAt { get; set; }

    /// <summary>云端头像 ETag（配合 If-None-Match 304 省流量）。</summary>
    public string CloudAvatarEtag { get; set; } = string.Empty;

    // ---------------- 桌面小组件 ----------------

    /// <summary>是否显示桌面小组件。</summary>
    public bool WidgetVisible { get; set; }

    // ---------------- 群消息智能识别与可选 AI 解析 ----------------

    /// <summary>切回应用前台时是否自动检测剪贴板中的群通知（命中后顶部轻提示，不自动写入）。</summary>
    public bool SmartParseAutoDetectClipboard { get; set; } = true;

    /// <summary>是否启用自定义 OpenAI 兼容 API（如 DeepSeek）进行深度识别；关闭或未配置 Key 时走离线本地规则。</summary>
    public bool SmartParseUseAi { get; set; }

    /// <summary>AI 服务商预设标识：deepseek / qwen / siliconflow / openai / custom。</summary>
    public string AiParserProvider { get; set; } = OpenAiMessageParserService.ProviderDeepSeek;

    /// <summary>OpenAI 兼容接口 Base URL（例如 https://api.deepseek.com/v1）。</summary>
    public string AiParserBaseUrl { get; set; } = "https://api.deepseek.com/v1";

    /// <summary>AI 个人情景描述最大字数上限（避免提示词无限膨胀）。</summary>
    public const int MaxAiParserPersonalContextLength = 1000;

    /// <summary>模型名称（例如 deepseek-chat / qwen-plus / gpt-4o-mini）。</summary>
    public string AiParserModel { get; set; } = "deepseek-chat";

    /// <summary>
    /// 可选的个人情景/背景说明（例如身份、校区、固定安排、近期目标等）。
    /// 仅保存在本机 settings.json，不参与云同步、不写入日志、不随配置备份导出，
    /// 仅在真正调用 AI 深度识别时拼入 system prompt，留空时完全不发送。
    /// </summary>
    public string AiParserPersonalContext { get; set; } = string.Empty;

    /// <summary>归一化个人情景描述：规范换行、剔除非法控制字符并限制最大长度。</summary>
    public static string NormalizeAiParserPersonalContext(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var normalized = raw.Replace("\r\n", "\n", StringComparison.Ordinal)
                            .Replace('\r', '\n');
        var sb = new System.Text.StringBuilder(Math.Min(normalized.Length, MaxAiParserPersonalContextLength));
        foreach (var ch in normalized)
        {
            if (char.IsControl(ch) && ch != '\n' && ch != '\t') continue;
            sb.Append(ch);
        }
        var trimmed = sb.ToString().Trim();
        if (trimmed.Length > MaxAiParserPersonalContextLength)
            trimmed = trimmed[..MaxAiParserPersonalContextLength].TrimEnd();
        return trimmed;
    }

    /// <summary>小组件位置。null = 使用默认位置（主屏右下角）。</summary>
    public int? WidgetX { get; set; }

    public int? WidgetY { get; set; }

    /// <summary>小组件尺寸（DIP）。null = 默认尺寸。</summary>
    public double? WidgetW { get; set; }

    public double? WidgetH { get; set; }

    /// <summary>小组件当前选中的分组：myday / homework / planned / all。</summary>
    public string WidgetGroup { get; set; } = "myday";

    // ---------------- 自建事项云同步（三端：Windows / Android / HarmonyOS） ----------------

    /// <summary>是否启用自建事项与本地标记云同步。</summary>
    public bool CloudSyncEnabled { get; set; }

    /// <summary>自建云同步服务地址（留空则由用户在设置页填写自己的服务端地址）。</summary>
    public string CloudSyncUrl { get; set; } = CloudSyncProtocol.DefaultServerUrl;

    /// <summary>本机同步设备标识（首次启用自动生成并持久化）。</summary>
    public string CloudSyncDeviceId { get; set; } = string.Empty;

    /// <summary>云同步独立定时间隔（分钟）：0 = 关闭定时，默认 5 分钟。</summary>
    public int CloudSyncIntervalMinutes { get; set; } = 5;

    /// <summary>是否同步自建事项及勾选/星标/我的一天/已读标记。</summary>
    public bool CloudSyncManualTodos { get; set; } = true;

    /// <summary>是否同步课程时间表（节次时间、错峰作息与学期第一周周一）。</summary>
    public bool CloudSyncPeriodSchedules { get; set; } = true;

    /// <summary>是否同步「我的一天」自定义 Bento 卡片配置。</summary>
    public bool CloudSyncOverviewCards { get; set; } = true;

    /// <summary>检测到新增事项（新建自建待办或平台发现新作业）时立即自动云同步一次。</summary>
    public bool CloudSyncOnNewItem { get; set; } = true;

    /// <summary>
    /// 统一云推送与后台提醒总开关（默认开启）：
    /// - 在线时通过 SSE 秒级弹出云端新作业/水电通知；
    /// - 安卓端退后台后由系统 JobScheduler 定时轻量拉取离线通知收件箱，
    ///   并通过本机 AlarmManager 准时触发课表与作业截止提醒。
    /// </summary>
    public bool CloudPushEnabled { get; set; } = true;

    /// <summary>安卓后台离线收件箱拉取间隔（分钟，默认 15，受系统 JobScheduler 最小 15 分钟限制）。</summary>
    public int CloudPushBackgroundIntervalMinutes { get; set; } = 15;

    /// <summary>
    /// 可选外部高可靠推送通道类型（留空表示不启用外部通道，仅用内建 SSE + 离线收件箱）：
    /// 支持 ntfy / bark / gotify / dengdeng / wecom / feishu / dingtalk / webhook。
    /// </summary>
    public string CloudPushExternalChannelType { get; set; } = string.Empty;

    /// <summary>外部推送通道完整 https:// 地址（如 https://ntfy.sh/my-topic 或飞书/企微/钉钉机器人 Webhook）。</summary>
    public string CloudPushExternalChannelUrl { get; set; } = string.Empty;

    /// <summary>外部推送通道可选令牌 / DeviceKey（部分通道不需要可留空）。</summary>
    public string CloudPushExternalChannelToken { get; set; } = string.Empty;

    /// <summary>安卓通用课程实况通知总开关（默认关闭，用户开启后在锁屏与通知栏顶置实时课程进度/倒计时）。</summary>
    public bool AndroidLiveClassNotificationEnabled { get; set; }

    /// <summary>课程实况通知课前提前展示分钟数（默认 45 分钟，范围 10..180）。</summary>
    public int AndroidLiveClassLeadMinutes { get; set; } = LiveClassNotificationPlanner.DefaultLeadMinutes;

    /// <summary>开启课程实况通知时，是否同时作为轻量前台服务维持云推送 SSE 长连接保活（默认开启）。</summary>
    public bool AndroidLiveClassKeepAliveSse { get; set; } = true;

    /// <summary>是否已完成（或跳过）首次启动的新手向导；随时可在设置 → 关于或顶栏帮助按钮重看。</summary>
    public bool OnboardingCompleted { get; set; }

    /// <summary>归一化外部推送通道类型（空串或合法通道类型之一）。</summary>
    public static string NormalizeExternalPushChannelType(string? raw) =>
        (raw ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "ntfy" or "bark" or "gotify" or "dengdeng" or "wecom" or "feishu" or "dingtalk" or "webhook" =>
                raw!.Trim().ToLowerInvariant(),
            _ => string.Empty,
        };

    /// <summary>归一化安卓后台拉取间隔：夹在 15..120 分钟。</summary>
    public static int NormalizeCloudPushBackgroundIntervalMinutes(int minutes) =>
        Math.Clamp(minutes, 15, 120);

    /// <summary>归一化云同步定时间隔：0 保持关闭，否则夹在 1..1440 分钟。</summary>
    public static int NormalizeCloudSyncIntervalMinutes(int minutes) =>
        minutes <= 0 ? 0 : Math.Clamp(minutes, 1, 24 * 60);

    private static readonly Lazy<AppSettings> LazyCurrent = new(Load);

    /// <summary>当前生效的设置。进程生命周期内缓存；修改 settings.json 需重启应用。</summary>
    public static AppSettings Current => LazyCurrent.Value;

    public static string Location => Path.Combine(AppPaths.DataDirectory, "settings.json");

    private static AppSettings Load()
    {
        try
        {
            if (!File.Exists(Location)) return new AppSettings();
            var text = File.ReadAllText(Location);
            var settings = JsonSerializer.Deserialize(text, AppJsonContext.Default.AppSettings) ?? new AppSettings();
            DataCompatibility.Observe(settings.SchemaVersion, Location);
            MigrateLoadedSettings(settings, text);
            return settings;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // 损坏的设置文件不应该让应用起不来，按默认值处理。
            return new AppSettings();
        }
    }

    /// <summary>
    /// 兼容旧版本 <c>settings.json</c>：未包含 <c>CampusProfile</c> 字段的历史配置若带有珠科特征
    ///（高校 ID 3214 / zcst.edu.cn 门户 / 完美校园电费学号），自动归入珠科预设并开启对应模块，
    /// 保证老用户无感升级、不丢水电与门户入口；新安装默认纯通用高校模式。
    /// </summary>
    internal static void MigrateLoadedSettings(AppSettings settings, string rawJson)
    {
        settings.YktBaseUrl = YktUrls.NormalizeBaseUrl(settings.YktBaseUrl);
        settings.CompletedAutoArchiveDays = NormalizeCompletedAutoArchiveDays(settings.CompletedAutoArchiveDays);
        settings.AiParserPersonalContext = NormalizeAiParserPersonalContext(settings.AiParserPersonalContext);

        var hasProfileField = rawJson.Contains("\"CampusProfile\"", StringComparison.OrdinalIgnoreCase);
        if (!hasProfileField)
        {
            var looksLikeLegacyZcst = settings.UniversityId == ZcstUniversityId
                || settings.SchoolOaUrl.Contains("zcst.edu.cn", StringComparison.OrdinalIgnoreCase)
                || !string.IsNullOrWhiteSpace(settings.ElectricityAccount);
            if (looksLikeLegacyZcst)
            {
                settings.CampusProfile = CampusProfiles.Zcst;
                settings.EnableUtilityModule = true;
                settings.EnableZcstCampusServices = true;
                if (string.IsNullOrWhiteSpace(settings.SchoolOaUrl)
                    || settings.SchoolOaUrl.Trim().TrimEnd('/').Equals(LegacySchoolOaUrl, StringComparison.OrdinalIgnoreCase))
                {
                    settings.SchoolOaUrl = ZcstSchoolOaUrl;
                }
            }
        }
        else if (string.Equals(settings.CampusProfile, CampusProfiles.Zcst, StringComparison.OrdinalIgnoreCase)
                 && settings.SchoolOaUrl.Trim().TrimEnd('/').Equals(LegacySchoolOaUrl, StringComparison.OrdinalIgnoreCase))
        {
            settings.SchoolOaUrl = ZcstSchoolOaUrl;
        }
    }

    /// <summary>
    /// 归一化自动同步间隔：0（关闭）保持 0，其余夹在
    /// [<see cref="MinRefreshMinutes"/>, <see cref="MaxRefreshMinutes"/>] 之间。
    /// 手改 settings.json 写出离谱数值时，不至于让应用疯狂请求或永不同步。
    /// </summary>
    public static int NormalizeRefreshMinutes(int minutes)
    {
        if (minutes <= 0) return 0;
        return Math.Clamp(minutes, MinRefreshMinutes, MaxRefreshMinutes);
    }

    // UI 线程的直接保存与线程池的防抖保存会并发写同一文件，串行化写盘。
    private static readonly object SaveLock = new();

    /// <summary>设置写盘完成后触发（供配置云同步精准 diff 并自动防抖推送）。</summary>
    public static event Action? Saved;

    /// <summary>写回磁盘。主题/透明度由界面防抖后调用，壁纸与小组件开关直接调用。</summary>
    public void Save()
    {
        // 只读保护：见到过更新版本的数据文件或正在恢复备份时，绝不用当前结构覆盖它。
        if (DataCompatibility.IsReadOnly) return;

        // 序列化放到锁内执行，避免两线程并发保存时旧快照后拿到锁反写覆盖新配置。
        lock (SaveLock)
        {
            if (DataCompatibility.IsReadOnly) return;
            AtomicFileStore.WriteTextSync(
                Location,
                () => JsonSerializer.Serialize(this, AppJsonContext.Default.AppSettings));
        }
        Saved?.Invoke();
    }
}
