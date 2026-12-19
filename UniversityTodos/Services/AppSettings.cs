using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using UniversityTodos.Models;

namespace UniversityTodos.Services;

/// <summary>
/// 应用级设置（学期、学校 id 等），持久化在 <c>settings.json</c>（与会话文件同目录，
/// 见 <see cref="AppPaths.DataDirectory"/>）。界面入口是主界面里的「设置」页。
/// 文件不存在或损坏时回落到默认值。
/// 代码里不要再写死学期/学校 id，一律从 <see cref="Current"/> 取。
/// </summary>
public sealed class AppSettings
{
    /// <summary>数据格式版本；高于程序支持版本时进入只读（见 <see cref="DataCompatibility"/>）。</summary>
    public int SchemaVersion { get; set; } = DataCompatibility.CurrentSchemaVersion;

    /// <summary>所属高校 id。长江雨课堂为 3214。</summary>
    public int UniversityId { get; set; } = 3214;

    /// <summary>学期标识。202601 对应 2026-2027 学年第一学期。</summary>
    public int Term { get; set; } = 202601;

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

    /// <summary>旧版校内 OA 地址（自动迁移到新版信息门户）。</summary>
    public const string LegacySchoolOaUrl = "https://oa.zcst.edu.cn";

    /// <summary>默认信息门户入口网址（珠海科技学院信息门户）。</summary>
    public const string DefaultSchoolOaUrl = "https://my.zcst.edu.cn/_web/sopplus/sopplus/index.html";

    /// <summary>校内信息门户快捷入口网址（默认珠海科技学院信息门户）。</summary>
    public string SchoolOaUrl { get; set; } = DefaultSchoolOaUrl;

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

    // ---------------- 列表视图偏好 ----------------

    /// <summary>「计划内 / 作业」的分组方式：0 = 不分组，1 = 按来源，2 = 按课程。</summary>
    public int ListGroupModeIndex { get; set; }

    /// <summary>「计划内 / 作业」的排序方式：0 = 按时间，1 = 按优先级。</summary>
    public int ListSortModeIndex { get; set; }

    /// <summary>分组方式归一化：手改 settings.json 写出越界值时夹回合法区间。</summary>
    public static int NormalizeListGroupMode(int value) => Math.Clamp(value, 0, 2);

    /// <summary>排序方式归一化。</summary>
    public static int NormalizeListSortMode(int value) => Math.Clamp(value, 0, 1);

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

    /// <summary>是否已完成（或跳过）首次启动的新手向导；随时可在设置 → 关于或顶栏帮助按钮重看。</summary>
    public bool OnboardingCompleted { get; set; }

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
            if (string.IsNullOrWhiteSpace(settings.SchoolOaUrl)
                || settings.SchoolOaUrl.Trim().TrimEnd('/').Equals(LegacySchoolOaUrl, StringComparison.OrdinalIgnoreCase))
            {
                settings.SchoolOaUrl = DefaultSchoolOaUrl;
            }
            return settings;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // 损坏的设置文件不应该让应用起不来，按默认值处理。
            return new AppSettings();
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

    /// <summary>写回磁盘。主题/透明度由界面防抖后调用，壁纸与小组件开关直接调用。</summary>
    public void Save()
    {
        // 只读保护：见到过更新版本的数据文件时，绝不用当前结构覆盖它。
        if (DataCompatibility.IsReadOnly) return;

        var json = JsonSerializer.Serialize(this, AppJsonContext.Default.AppSettings);
        lock (SaveLock)
        {
            Directory.CreateDirectory(AppPaths.DataDirectory);
            // 先写临时文件再原子替换：进程中断也不会留下半截 JSON。
            var temp = Location + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, Location, overwrite: true);
        }
    }
}
