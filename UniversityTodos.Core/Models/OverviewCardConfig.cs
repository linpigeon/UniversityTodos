using System;

namespace UniversityTodos.Models;

/// <summary>
/// 「我的一天」顶部 Bento 摘要卡片的配置项，持久化在 <c>settings.json</c> 的
/// <see cref="Services.AppSettings.OverviewCards"/> 中。
/// <para>
/// 支持两类卡片：
/// <list type="bullet">
///   <item>内置实时卡片：<c>pending</c>（待办进度）、<c>next-class</c>（当前 / 下节课程）、
///     <c>utility</c>（宿舍水电费，合并电费与水费；兼容旧 <c>electricity</c>/<c>water</c>）、
///     <c>exams</c>（近期考试）、<c>announcements</c>（未读公告）。</item>
///   <item>用户自定义卡片：<c>custom</c>，支持自定义标题、主数值或倒计时日期、副标题、徽标和快捷链接。</item>
/// </list>
/// </para>
/// </summary>
public sealed class OverviewCardConfig
{
    public const string KindPending = "pending";
    public const string KindNextClass = "next-class";
    public const string KindUtility = "utility";
    public const string KindElectricity = "electricity";
    public const string KindWater = "water";
    public const string KindExams = "exams";
    public const string KindAnnouncements = "announcements";
    public const string KindCalendar = "calendar";
    public const string KindCustom = "custom";

    /// <summary>卡片唯一标识（内置卡片可用类型名或短 ID，自定义卡片用 GUID）。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];

    /// <summary>卡片类型：内置类型常量或 <see cref="KindCustom"/>。</summary>
    public string Kind { get; set; } = KindCustom;

    /// <summary>自定义标题（内置卡片留空时使用默认标题）。</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>自定义主数值文本（当未设置倒计时日期时显示）。</summary>
    public string Value { get; set; } = string.Empty;

    /// <summary>主数值旁的单位（如「天」「项」「kWh」）。</summary>
    public string Unit { get; set; } = string.Empty;

    /// <summary>底部说明文案。</summary>
    public string Subtitle { get; set; } = string.Empty;

    /// <summary>右上角胶囊标签文本。</summary>
    public string TagText { get; set; } = string.Empty;

    /// <summary>
    /// 可选倒计时目标日期（<c>yyyy-MM-dd</c>）。设置后自定义卡片自动计算距今剩余天数。
    /// </summary>
    public string? TargetDate { get; set; }

    /// <summary>可选快捷网址（仅 http/https，点击自定义卡片时打开）。</summary>
    public string? TargetUrl { get; set; }

    /// <summary>强调色语义：<c>accent</c>（默认蓝）、<c>warn</c>（警示）、<c>ok</c>（正常/绿色）。</summary>
    public string AccentKind { get; set; } = "accent";

    public static OverviewCardConfig CreatePreset(string kind) => kind switch
    {
        KindPending => new OverviewCardConfig { Id = "preset-pending", Kind = KindPending, Title = "待办进度" },
        KindNextClass => new OverviewCardConfig { Id = "preset-next-class", Kind = KindNextClass, Title = "当前 / 下节课程" },
        KindUtility or KindElectricity or KindWater => new OverviewCardConfig { Id = "preset-utility", Kind = KindUtility, Title = "宿舍水电费" },
        KindExams => new OverviewCardConfig { Id = "preset-exams", Kind = KindExams, Title = "近期考试" },
        KindAnnouncements => new OverviewCardConfig { Id = "preset-announcements", Kind = KindAnnouncements, Title = "未读公告" },
        KindCalendar => new OverviewCardConfig { Id = "preset-calendar", Kind = KindCalendar, Title = "节气与节假日" },
        _ => new OverviewCardConfig { Kind = KindCustom, Title = "自定义卡片" },
    };

    public static OverviewCardConfig[] CreateDefaults(bool includeUtility = false) =>
        includeUtility
            ? [
                CreatePreset(KindPending),
                CreatePreset(KindNextClass),
                CreatePreset(KindUtility),
              ]
            : [
                CreatePreset(KindPending),
                CreatePreset(KindNextClass),
                CreatePreset(KindExams),
              ];
}
