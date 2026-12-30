using System;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using CommunityToolkit.Mvvm.ComponentModel;
using UniversityTodos.Models;

namespace UniversityTodos.ViewModels;

/// <summary>
/// 列表中的一条待办。
/// <para>
/// <see cref="IsDone"/> 是应用内的本地勾选，不代表雨课堂的完成状态——
/// <see cref="Status"/> 才是接口给出的真实进度。两者分开显示，避免把
/// "我勾掉了" 误读成 "雨课堂认为我做完了"。
/// </para>
/// </summary>
public partial class TodoItemViewModel : ViewModelBase
{
    /// <summary>
    /// 列表行预缓存冻结画刷表（对应 App.axaml Light / Dark 两套 ThemeDictionaries）。
    /// 直接暴露给待办行 DataTemplate 绑定，彻底消除虚拟化回收时 10+ 个 Classes.* 与后代组合器样式重算。
    /// </summary>
    private sealed class RowBrushPalette
    {
        public static readonly RowBrushPalette Light = new(
            textPrimary: "#1B1B1B",
            textSecondary: "#5C5C5C",
            textTertiary: "#7A7A7A",
            overdue: "#C42B1C",
            accent: "#005FB8",
            accentSoft: "#E6F1FC",
            success: "#0F7B0F",
            successBg: "#E7F6E7",
            errorBg: "#FDE7E9",
            warningBg: "#FFF4CE",
            warningFg: "#9D5D00",
            toolHover: "#0F000000",
            badgeBg: "#10000000",
            srcYktBg: "#1A005FB8",
            srcYktFg: "#005FB8",
            srcCxBg: "#187E3AF2",
            srcCxFg: "#7E3AF2",
            srcPgBg: "#180E7C66",
            srcPgFg: "#0E7C66",
            srcManualBg: "#12000000",
            srcManualFg: "#5C5C5C",
            srcExamBg: "#1AEA580C",
            srcExamFg: "#C2410C",
            mobileCardNormal: "#FFFFFF",
            mobileCardCompleted: "#E9EDF6",
            mobileCardSelected: "#DCE7FD",
            desktopCardNormal: "#EEFFFFFF",
            desktopCardSelected: "#FFFFFFFF",
            checkRing: "#8A8886",
            checkTickOnAccent: "#FFFFFF",
            starActive: "#9D5D00",
            starIdle: "#22000000");

        public static readonly RowBrushPalette Dark = new(
            textPrimary: "#F5F6F8",
            textSecondary: "#B8BDC7",
            textTertiary: "#8A909C",
            overdue: "#FF99A4",
            accent: "#60CDFF",
            accentSoft: "#203854",
            success: "#6CCB5F",
            successBg: "#1D3824",
            errorBg: "#442726",
            warningBg: "#433519",
            warningFg: "#FCE100",
            toolHover: "#16FFFFFF",
            badgeBg: "#18FFFFFF",
            srcYktBg: "#2460CDFF",
            srcYktFg: "#60CDFF",
            srcCxBg: "#24D5A6FF",
            srcCxFg: "#D5A6FF",
            srcPgBg: "#245CE0C0",
            srcPgFg: "#5CE0C0",
            srcManualBg: "#18FFFFFF",
            srcManualFg: "#C0C5CE",
            srcExamBg: "#28FB923C",
            srcExamFg: "#FDBA74",
            mobileCardNormal: "#1D1F27",
            mobileCardCompleted: "#181A22",
            mobileCardSelected: "#1E3758",
            desktopCardNormal: "#EB2E323A",
            desktopCardSelected: "#F5363B45",
            checkRing: "#8A8886",
            checkTickOnAccent: "#001B2E",
            starActive: "#FCE100",
            starIdle: "#28FFFFFF");

        public IBrush TextPrimary { get; }
        public IBrush TextSecondary { get; }
        public IBrush TextTertiary { get; }
        public IBrush Overdue { get; }
        public IBrush Accent { get; }
        public IBrush AccentSoft { get; }
        public IBrush Success { get; }
        public IBrush SuccessBg { get; }
        public IBrush ErrorBg { get; }
        public IBrush WarningBg { get; }
        public IBrush WarningFg { get; }
        public IBrush ToolHover { get; }
        public IBrush BadgeBg { get; }
        public IBrush SrcYktBg { get; }
        public IBrush SrcYktFg { get; }
        public IBrush SrcCxBg { get; }
        public IBrush SrcCxFg { get; }
        public IBrush SrcPgBg { get; }
        public IBrush SrcPgFg { get; }
        public IBrush SrcManualBg { get; }
        public IBrush SrcManualFg { get; }
        public IBrush SrcExamBg { get; }
        public IBrush SrcExamFg { get; }
        public IBrush MobileCardNormal { get; }
        public IBrush MobileCardCompleted { get; }
        public IBrush MobileCardSelected { get; }
        public IBrush DesktopCardNormal { get; }
        public IBrush DesktopCardSelected { get; }
        public IBrush CheckRing { get; }
        public IBrush CheckTickOnAccent { get; }
        public IBrush CheckTickWhite { get; }
        public IBrush StarActive { get; }
        public IBrush StarIdle { get; }
        public IBrush Transparent { get; } = Brushes.Transparent;

        private RowBrushPalette(
            string textPrimary,
            string textSecondary,
            string textTertiary,
            string overdue,
            string accent,
            string accentSoft,
            string success,
            string successBg,
            string errorBg,
            string warningBg,
            string warningFg,
            string toolHover,
            string badgeBg,
            string srcYktBg,
            string srcYktFg,
            string srcCxBg,
            string srcCxFg,
            string srcPgBg,
            string srcPgFg,
            string srcManualBg,
            string srcManualFg,
            string srcExamBg,
            string srcExamFg,
            string mobileCardNormal,
            string mobileCardCompleted,
            string mobileCardSelected,
            string desktopCardNormal,
            string desktopCardSelected,
            string checkRing,
            string checkTickOnAccent,
            string starActive,
            string starIdle)
        {
            TextPrimary = Frozen(textPrimary);
            TextSecondary = Frozen(textSecondary);
            TextTertiary = Frozen(textTertiary);
            Overdue = Frozen(overdue);
            Accent = Frozen(accent);
            AccentSoft = Frozen(accentSoft);
            Success = Frozen(success);
            SuccessBg = Frozen(successBg);
            ErrorBg = Frozen(errorBg);
            WarningBg = Frozen(warningBg);
            WarningFg = Frozen(warningFg);
            ToolHover = Frozen(toolHover);
            BadgeBg = Frozen(badgeBg);
            SrcYktBg = Frozen(srcYktBg);
            SrcYktFg = Frozen(srcYktFg);
            SrcCxBg = Frozen(srcCxBg);
            SrcCxFg = Frozen(srcCxFg);
            SrcPgBg = Frozen(srcPgBg);
            SrcPgFg = Frozen(srcPgFg);
            SrcManualBg = Frozen(srcManualBg);
            SrcManualFg = Frozen(srcManualFg);
            SrcExamBg = Frozen(srcExamBg);
            SrcExamFg = Frozen(srcExamFg);
            MobileCardNormal = Frozen(mobileCardNormal);
            MobileCardCompleted = Frozen(mobileCardCompleted);
            MobileCardSelected = Frozen(mobileCardSelected);
            DesktopCardNormal = Frozen(desktopCardNormal);
            DesktopCardSelected = Frozen(desktopCardSelected);
            CheckRing = Frozen(checkRing);
            CheckTickOnAccent = Frozen(checkTickOnAccent);
            CheckTickWhite = Frozen("#FFFFFF");
            StarActive = Frozen(starActive);
            StarIdle = Frozen(starIdle);
        }

        private static ImmutableSolidColorBrush Frozen(string hex) =>
            new(Color.Parse(hex));
    }

    private static bool s_isDarkTheme;
    private static RowBrushPalette Palette => s_isDarkTheme ? RowBrushPalette.Dark : RowBrushPalette.Light;
    private static bool IsMobileTheme => App.MobileThemeHook is not null;

    /// <summary>同步列表行预缓存画刷表的深浅色主题；返回是否发生切换。</summary>
    public static bool UpdateTheme(bool isDark)
    {
        if (s_isDarkTheme == isDark) return false;
        s_isDarkTheme = isDark;
        return true;
    }

    /// <summary>通知当前条目刷新全部主题相关画刷属性（仅在深浅色切换时调用）。</summary>
    public void NotifyThemeBrushesChanged()
    {
        OnPropertyChanged(nameof(CardTitleForeground));
        OnPropertyChanged(nameof(CardMetaForeground));
        OnPropertyChanged(nameof(SourcePillBackground));
        OnPropertyChanged(nameof(SourcePillForeground));
        OnPropertyChanged(nameof(AnnCatBackground));
        OnPropertyChanged(nameof(AnnCatForeground));
        OnPropertyChanged(nameof(PriorityBadgeBackground));
        OnPropertyChanged(nameof(PriorityBadgeForeground));
        OnPropertyChanged(nameof(RightBadgeBackground));
        OnPropertyChanged(nameof(RightBadgeForeground));
        OnPropertyChanged(nameof(CardRowBackground));
        OnPropertyChanged(nameof(CheckCircleBackground));
        OnPropertyChanged(nameof(CheckCircleBorderBrush));
        OnPropertyChanged(nameof(CheckTickForeground));
        OnPropertyChanged(nameof(StarForeground));
    }
    private string _displayTitle = string.Empty;
    private string _displaySubject = string.Empty;
    private string _simplifiedSubject = string.Empty;
    private string _cardTitle = string.Empty;
    private string _courseDisplayName = string.Empty;
    private string _fullCourseClassHint = string.Empty;
    private AnnouncementCategory _announcementCategory;
    private string _announcementCategoryKey = string.Empty;
    private string _announcementCategoryText = string.Empty;
    private string _displayTimeText = string.Empty;
    private string _remainingText = string.Empty;
    private bool _isOverdue;
    private string _priorityText = string.Empty;
    private bool _isHighPriority;
    private string _cardMetaLine = string.Empty;
    private bool _isCardMetaOverdue;

    public TodoItemViewModel(TodoItem model)
    {
        Model = model;
        RebuildStaticCache();
        RebuildDynamicCache();
    }

    public TodoItem Model { get; }

    private void RebuildStaticCache()
    {
        _displayTitle = DisplayText.StripTermPrefix(Model.Title);
        _courseDisplayName = DisplayText.StripTermPrefix(Model.CourseName);
        _displaySubject = IsManual
            ? "自建待办"
            : Model.Subject ?? _courseDisplayName;
        _simplifiedSubject = IsManual
            ? string.Empty
            : DisplayText.SimplifySubject(Model.Subject ?? Model.CourseName);
        _cardTitle = !string.IsNullOrWhiteSpace(_displayTitle)
            ? _displayTitle
            : (!string.IsNullOrWhiteSpace(_simplifiedSubject) ? _simplifiedSubject : "未命名待办");

        if (IsManual || IsExam)
        {
            _fullCourseClassHint = string.Empty;
        }
        else
        {
            var raw = _courseDisplayName.Trim();
            _fullCourseClassHint = string.Equals(raw, _simplifiedSubject, StringComparison.OrdinalIgnoreCase)
                ? string.Empty
                : raw;
        }

        if (Kind == TodoKind.Announcement)
        {
            _announcementCategory = AnnouncementClassifier.Classify(Model);
            _announcementCategoryKey = AnnouncementClassifier.ToKey(_announcementCategory);
            _announcementCategoryText = AnnouncementClassifier.ToLabel(_announcementCategory);
        }
        else
        {
            _announcementCategory = AnnouncementCategory.CourseNotice;
            _announcementCategoryKey = AnnouncementClassifier.KeyCourse;
            _announcementCategoryText = "课程通知";
        }
    }

    private void RebuildDynamicCache()
    {
        if (Kind == TodoKind.Announcement && Model.PublishedAt is { } pub)
        {
            _displayTimeText = pub.ToString("MM-dd HH:mm");
        }
        else if (Model.EffectiveDueAt is { } start && Model.EndAt is { } end)
        {
            _displayTimeText = $"{start:MM-dd HH:mm}–{end:HH:mm}";
        }
        else
        {
            _displayTimeText = Model.DueText;
        }
        _isOverdue = Model.IsOverdue;
        _remainingText = Model.RemainingText;
        _priorityText = Model.PriorityText;
        _isHighPriority = Model.EffectivePriority is TodoPriority.Urgent or TodoPriority.High;
        RebuildCardMetaLine();
    }

    private void RebuildCardMetaLine()
    {
        var lead = Kind == TodoKind.Exam || (Kind == TodoKind.Custom && !string.IsNullOrWhiteSpace(Model.Location))
            ? (Model.Location ?? string.Empty).Trim()
            : _simplifiedSubject;
        var hasLead = !string.IsNullOrWhiteSpace(lead);
        var time = _displayTimeText;
        string? tail = null;
        var overdueHighlight = false;

        if (IsEffectivelyCompleted)
        {
            tail = EffectiveStatusText;
        }
        else if (Model.EffectiveDueAt is not null && !string.IsNullOrWhiteSpace(_remainingText))
        {
            tail = _remainingText;
            overdueHighlight = _isOverdue;
        }
        else if (Kind == TodoKind.Announcement && Model.Attachments is { Count: > 0 } att)
        {
            tail = $"{att.Count} 个附件";
        }

        _isCardMetaOverdue = overdueHighlight;
        if (hasLead)
        {
            _cardMetaLine = !string.IsNullOrWhiteSpace(tail)
                ? $"{lead} · {time} · {tail}"
                : $"{lead} · {time}";
        }
        else
        {
            _cardMetaLine = !string.IsNullOrWhiteSpace(tail)
                ? $"{time} · {tail}"
                : time;
        }
    }

    [ObservableProperty]
    private bool _isDone;

    partial void OnIsDoneChanged(bool value)
    {
        RebuildCardMetaLine();
        OnPropertyChanged(nameof(DoneLabel));
        OnPropertyChanged(nameof(IsEffectivelyCompleted));
        OnPropertyChanged(nameof(IsCheckedForDisplay));
        OnPropertyChanged(nameof(CheckBoxTooltip));
        OnPropertyChanged(nameof(EffectiveStatusText));
        OnPropertyChanged(nameof(ShowRemaining));
        OnPropertyChanged(nameof(ShowRemainingNotOverdue));
        OnPropertyChanged(nameof(ShowRemainingOverdue));
        OnPropertyChanged(nameof(ShowPriorityBadge));
        OnPropertyChanged(nameof(ShowProgress));
        OnPropertyChanged(nameof(ShowOverdueBadge));
        OnPropertyChanged(nameof(CardMetaLine));
        OnPropertyChanged(nameof(IsCardMetaOverdue));
        OnPropertyChanged(nameof(CardTitleForeground));
        OnPropertyChanged(nameof(CardMetaForeground));
        OnPropertyChanged(nameof(CardMetaFontWeight));
        OnPropertyChanged(nameof(HasRightStatusBadge));
        OnPropertyChanged(nameof(RightStatusBadgeText));
        OnPropertyChanged(nameof(RightBadgeBackground));
        OnPropertyChanged(nameof(RightBadgeForeground));
        OnPropertyChanged(nameof(RightBadgeFontWeight));
        OnPropertyChanged(nameof(CardRowBackground));
        OnPropertyChanged(nameof(CheckCircleBackground));
        OnPropertyChanged(nameof(CheckCircleBorderBrush));
        OnPropertyChanged(nameof(CheckTickForeground));
    }

    /// <summary>完成/已读状态的可读文本。</summary>
    public string DoneLabel => Kind == TodoKind.Announcement
        ? (IsDone ? "已读" : "未读")
        : (IsEffectivelyCompleted ? "已完成" : "未完成");

    /// <summary>
    /// 打开按钮文案：作业直达答题页，公告直达公告详情，其他类型落到课程页。
    /// Android 上优先拉起雨课堂 App。
    /// </summary>
    public string OpenButtonText => Model.Source switch
    {
        TodoSource.Chaoxing => Kind switch
        {
            TodoKind.Homework => Model.Id.StartsWith("hw-cx-exam-", StringComparison.Ordinal)
                ? "在学习通中打开该考试"
                : "在学习通中打开作业列表",
            TodoKind.Announcement => "在学习通中打开该公告",
            _ => "在学习通中打开该课程",
        },
        TodoSource.Pigai => "在批改网中打开该作文",
        _ => OperatingSystem.IsAndroid()
            ? Kind switch
            {
                TodoKind.Homework => "在雨课堂中打开该作业",
                TodoKind.Announcement => "在雨课堂中打开该公告",
                _ => "在雨课堂中打开该课程",
            }
            : Kind switch
            {
                TodoKind.Homework => "在浏览器中打开该作业",
                TodoKind.Announcement => "在浏览器中打开该公告",
                _ => "在浏览器中打开该课程",
            },
    };

    /// <summary>详情页平台状态行标签：按来源区分学习通 / 批改网 / 教务考试 / 雨课堂。</summary>
    public string PlatformStatusLabel => Model.Source switch
    {
        TodoSource.Chaoxing => "学习通状态",
        TodoSource.Pigai => "批改网状态",
        TodoSource.Exam => "考试状态",
        _ => "雨课堂完成状态",
    };

    /// <summary>详情页正文/备注卡标题：公告显示「公告内容」，考试显示「考试详情」，其余显示「备注与要点」。</summary>
    public string NoteHeaderText => Kind switch
    {
        TodoKind.Announcement => "公告内容",
        TodoKind.Exam => "考试详情",
        _ => "备注与要点",
    };

    /// <summary>详情页时间行标签：公告显示「发布时间」，考试显示「考试时间」，其余显示「截止时间」。</summary>
    public string TimeFieldLabel => Kind switch
    {
        TodoKind.Announcement => "发布时间",
        TodoKind.Exam => "考试时间",
        _ => "截止时间",
    };

    /// <summary>列表与详情统一时间文本：公告优先显示发布时间，其余显示截止时间（已缓存）。</summary>
    public string DisplayTimeText => _displayTimeText;

    /// <summary>卡片第二行预合成元信息（科目 · 时间 · 剩余时间/状态），避免在列表行内创建 7 个 TextBlock 与 WrapPanel。</summary>
    public string CardMetaLine => _cardMetaLine;

    /// <summary>卡片第二行元信息是否使用逾期警示色。</summary>
    public bool IsCardMetaOverdue => _isCardMetaOverdue;

    /// <summary>主标题前景色（预缓存冻结画刷，替代 Border.row.localdone / serverdone 后代选择器）。</summary>
    public IBrush CardTitleForeground => (IsMobileTheme ? (IsEffectivelyCompleted || IsDone) : IsDone)
        ? Palette.TextTertiary
        : Palette.TextPrimary;

    /// <summary>单行元信息前景色（预缓存冻结画刷，替代 TextBlock.meta.overdue 与 serverdone 后代选择器）。</summary>
    public IBrush CardMetaForeground => IsMobileTheme && IsEffectivelyCompleted
        ? Palette.TextTertiary
        : _isCardMetaOverdue
            ? Palette.Overdue
            : Palette.TextSecondary;

    /// <summary>单行元信息字重（逾期非完成态为 Medium）。</summary>
    public FontWeight CardMetaFontWeight => !(IsMobileTheme && IsEffectivelyCompleted) && _isCardMetaOverdue
        ? FontWeight.Medium
        : FontWeight.Normal;

    /// <summary>来源微徽标背景（预缓存冻结画刷，替代 Classes.ykt/cx/pg）。</summary>
    public IBrush SourcePillBackground => Model.Source switch
    {
        TodoSource.Chaoxing => Palette.SrcCxBg,
        TodoSource.Pigai => Palette.SrcPgBg,
        TodoSource.Manual => Palette.SrcManualBg,
        TodoSource.Exam => Palette.SrcExamBg,
        _ => Palette.SrcYktBg,
    };

    /// <summary>来源微徽标文字前景色（预缓存冻结画刷）。</summary>
    public IBrush SourcePillForeground => Model.Source switch
    {
        TodoSource.Chaoxing => Palette.SrcCxFg,
        TodoSource.Pigai => Palette.SrcPgFg,
        TodoSource.Manual => Palette.SrcManualFg,
        TodoSource.Exam => Palette.SrcExamFg,
        _ => Palette.SrcYktFg,
    };

    /// <summary>公告分类微徽标背景（预缓存冻结画刷，替代 Classes.schedule/exam/material）。</summary>
    public IBrush AnnCatBackground => _announcementCategory switch
    {
        AnnouncementCategory.ScheduleAndAttendance => Palette.WarningBg,
        AnnouncementCategory.ExamAndHomework => Palette.AccentSoft,
        AnnouncementCategory.MaterialAndCourseware => Palette.SrcCxBg,
        _ => Palette.ToolHover,
    };

    /// <summary>公告分类微徽标文字前景色（预缓存冻结画刷）。</summary>
    public IBrush AnnCatForeground => _announcementCategory switch
    {
        AnnouncementCategory.ScheduleAndAttendance => Palette.WarningFg,
        AnnouncementCategory.ExamAndHomework => Palette.Accent,
        AnnouncementCategory.MaterialAndCourseware => Palette.SrcCxFg,
        _ => Palette.TextSecondary,
    };

    /// <summary>优先级徽标背景（预缓存冻结画刷，替代 Classes.warn）。</summary>
    public IBrush PriorityBadgeBackground => _isHighPriority ? Palette.ErrorBg : Palette.BadgeBg;

    /// <summary>优先级徽标前景色（预缓存冻结画刷）。</summary>
    public IBrush PriorityBadgeForeground => _isHighPriority ? Palette.Overdue : Palette.TextSecondary;

    /// <summary>优先级徽标字重。</summary>
    public FontWeight PriorityBadgeFontWeight => _isHighPriority ? FontWeight.SemiBold : FontWeight.Normal;

    /// <summary>右侧状态徽标背景（预缓存冻结画刷，替代 Classes.progress/warn/ok）。</summary>
    public IBrush RightBadgeBackground => IsEffectivelyCompleted
        ? Palette.SuccessBg
        : ShowOverdueBadge
            ? Palette.ErrorBg
            : ShowProgress
                ? Palette.AccentSoft
                : Palette.BadgeBg;

    /// <summary>右侧状态徽标前景色（预缓存冻结画刷）。</summary>
    public IBrush RightBadgeForeground => IsEffectivelyCompleted
        ? Palette.Success
        : ShowOverdueBadge
            ? Palette.Overdue
            : ShowProgress
                ? Palette.Accent
                : Palette.TextSecondary;

    /// <summary>右侧状态徽标字重。</summary>
    public FontWeight RightBadgeFontWeight => (IsEffectivelyCompleted || ShowOverdueBadge || ShowProgress)
        ? FontWeight.SemiBold
        : FontWeight.Normal;

    /// <summary>右侧状态徽标（进度 / 已过期 / 已完成三选一）是否可见。</summary>
    public bool HasRightStatusBadge => ShowProgress || ShowOverdueBadge || IsEffectivelyCompleted;

    /// <summary>右侧状态徽标合并文案。</summary>
    public string RightStatusBadgeText => IsEffectivelyCompleted
        ? CompletedBadgeText
        : ShowOverdueBadge
            ? "已过期"
            : ShowProgress
                ? ProgressText
                : string.Empty;

    /// <summary>待办卡片背景色（预缓存冻结画刷，消除虚拟化回收时 Border.row.selected / serverdone 样式重算）。</summary>
    public IBrush CardRowBackground => IsMobileTheme
        ? (IsSelected
            ? Palette.MobileCardSelected
            : IsEffectivelyCompleted
                ? Palette.MobileCardCompleted
                : Palette.MobileCardNormal)
        : (IsSelected ? Palette.DesktopCardSelected : Palette.DesktopCardNormal);

    /// <summary>待办行左侧勾选圆圈填充色（预缓存冻结画刷，免去 CheckBox 模板与伪类重算）。</summary>
    public IBrush CheckCircleBackground => !IsCheckedForDisplay
        ? Palette.Transparent
        : (!CanToggleDone ? Palette.Success : Palette.Accent);

    /// <summary>待办行左侧勾选圆圈描边色（预缓存冻结画刷）。</summary>
    public IBrush CheckCircleBorderBrush => !IsCheckedForDisplay
        ? Palette.CheckRing
        : (!CanToggleDone ? Palette.Success : Palette.Accent);

    /// <summary>待办行左侧对勾前景色（平台完成绿圆固定纯白，其余跟随主题主色反白）。</summary>
    public IBrush CheckTickForeground => !CanToggleDone
        ? Palette.CheckTickWhite
        : Palette.CheckTickOnAccent;

    /// <summary>待办行右上星标图标前景色（预缓存冻结画刷，免去 Button 模板与 Classes.starred 样式重算）。</summary>
    public IBrush StarForeground => IsStarred ? Palette.StarActive : Palette.StarIdle;

    [ObservableProperty]
    private bool _isSelected;

    partial void OnIsSelectedChanged(bool value) => OnPropertyChanged(nameof(CardRowBackground));

    /// <summary>
    /// 这一条是否是当前分组的首行（分组标题画在它上面）。
    /// <para>
    /// 分组刻意不产生额外的行对象：标题贴在每组第一条上，勾选、选中与键盘导航仍然只面对真实条目。
    /// 由 <see cref="TodoListViewModel.Rebuild"/> 在每次重排后重新标记。
    /// </para>
    /// </summary>
    [ObservableProperty]
    private bool _isGroupStart;

    /// <summary>分组标题（如「雨课堂 · 3 项」）；非首行为空字符串。</summary>
    [ObservableProperty]
    private string _groupLabel = string.Empty;

    /// <summary>星标（本地标记）。</summary>
    [ObservableProperty]
    private bool _isStarred;

    /// <summary>是否被用户手动加入「我的一天」。</summary>
    [ObservableProperty]
    private bool _inMyDay;

    partial void OnIsStarredChanged(bool value)
    {
        OnPropertyChanged(nameof(StarGlyph));
        OnPropertyChanged(nameof(StarTooltip));
        OnPropertyChanged(nameof(StarButtonText));
        OnPropertyChanged(nameof(StarForeground));
    }

    /// <summary>列表行上的星标字形（只有星标时显示）。</summary>
    public string StarGlyph => "\uF005";

    public string StarTooltip => IsStarred ? "取消星标" : "星标";

    public string StarButtonText => IsStarred ? "取消星标" : "星标";

    public string MyDayTooltip => InMyDay ? "移出我的一天" : "加入我的一天";

    public string MyDayButtonText => InMyDay ? "移出我的一天" : "加入我的一天";

    partial void OnInMyDayChanged(bool value)
    {
        OnPropertyChanged(nameof(MyDayTooltip));
        OnPropertyChanged(nameof(MyDayButtonText));
    }

    /// <summary>移动端直跳对应学习软件 App 的按钮文案。</summary>
    public string OpenInNativeAppButtonText => Model.Source switch
    {
        TodoSource.Chaoxing => "直接打开学习通 App",
        TodoSource.Pigai => "直接打开批改网 App",
        _ => "直接打开雨课堂 App",
    };

    /// <summary>来源平台的彩色微徽标文案。</summary>
    public string SourceBadgeText => Model.Source switch
    {
        TodoSource.Chaoxing => "学习通",
        TodoSource.Pigai => "批改网",
        TodoSource.Manual => "自建",
        TodoSource.Exam => "考试",
        _ => "雨课堂",
    };

    public bool IsSourceYkt => Model.Source is not (TodoSource.Chaoxing or TodoSource.Pigai or TodoSource.Manual or TodoSource.Exam);
    public bool IsSourceChaoxing => Model.Source == TodoSource.Chaoxing;
    public bool IsSourcePigai => Model.Source == TodoSource.Pigai;
    public bool IsSourceManual => Model.Source == TodoSource.Manual;
    public bool IsSourceExam => Model.Source == TodoSource.Exam;
    public bool IsExam => Model.IsExam;
    public bool HasLocation => !string.IsNullOrWhiteSpace(Model.Location);
    public string LocationText => Model.Location ?? string.Empty;
    public string LocationFieldLabel => Kind == TodoKind.Exam ? "考场与座号" : "地点";

    /// <summary>公告语义分类（非公告条目忽略，已缓存）。</summary>
    public AnnouncementCategory AnnouncementCategory => _announcementCategory;

    /// <summary>公告分类稳定键（schedule / exam / material / course / system）。</summary>
    public string AnnouncementCategoryKey => _announcementCategoryKey;

    /// <summary>公告卡片上的分类微标签文案。</summary>
    public string AnnouncementCategoryText => _announcementCategoryText;

    /// <summary>是否显示公告分类微标签（仅公告条目显示）。</summary>
    public bool ShowAnnouncementCategoryBadge => Kind == TodoKind.Announcement;

    public bool IsAnnSchedule => Kind == TodoKind.Announcement && _announcementCategory == AnnouncementCategory.ScheduleAndAttendance;
    public bool IsAnnExam => Kind == TodoKind.Announcement && _announcementCategory == AnnouncementCategory.ExamAndHomework;
    public bool IsAnnMaterial => Kind == TodoKind.Announcement && _announcementCategory == AnnouncementCategory.MaterialAndCourseware;

    /// <summary>是否为用户自建事项（可编辑/删除）。</summary>
    public bool IsManual => Model.IsManual;

    /// <summary>自建事项显示手动优先级；平台作业显示截止区间（已缓存）。</summary>
    public string PriorityText => _priorityText;

    public bool ShowPriority => IsManual
        ? Model.Priority != TodoPriority.Normal
        : Kind is TodoKind.Homework or TodoKind.Exam && Model.EffectiveDueAt is not null;

    /// <summary>列表显示待办紧急度等级；已过期或已完成的事项不再叠「3 天内」等矛盾徽标。</summary>
    public bool ShowPriorityBadge => IsManual
        ? Model.Priority == TodoPriority.High && !IsEffectivelyCompleted
        : ShowPriority && !IsEffectivelyCompleted && !_isOverdue;

    public bool HasNote => !string.IsNullOrWhiteSpace(Model.Note);

    public string NoteText => Model.Note ?? string.Empty;

    public System.Collections.Generic.IReadOnlyList<TodoAttachment> Attachments =>
        Model.Attachments is { Count: > 0 } list ? list : [];

    public bool HasAttachments => Model.Attachments is { Count: > 0 };

    public string AttachmentHeaderText =>
        Model.Attachments is { Count: > 0 } list ? $"公告附件（{list.Count}）" : "公告附件";

    [ObservableProperty]
    private bool _isLoadingDetail;

    [ObservableProperty]
    private string? _detailStatusMessage;

    partial void OnIsLoadingDetailChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowAnnouncementDetailStatusCard));
        OnPropertyChanged(nameof(ShowRetryDetailButton));
    }

    partial void OnDetailStatusMessageChanged(string? value)
    {
        OnPropertyChanged(nameof(HasDetailStatusMessage));
        OnPropertyChanged(nameof(ShowAnnouncementDetailStatusCard));
        OnPropertyChanged(nameof(ShowRetryDetailButton));
    }

    public bool HasDetailStatusMessage => !string.IsNullOrWhiteSpace(DetailStatusMessage);

    /// <summary>雨课堂公告正在拉取或拉取失败时显示轻量提示卡。</summary>
    public bool ShowAnnouncementDetailStatusCard =>
        Kind == TodoKind.Announcement && (IsLoadingDetail || HasDetailStatusMessage);

    public bool ShowRetryDetailButton =>
        Kind == TodoKind.Announcement && IsSourceYkt && !IsLoadingDetail && HasDetailStatusMessage;

    public bool HasTags => Model.Tags.Count > 0;

    public string TagsText => HasTags ? "# " + string.Join("  # ", Model.Tags) : string.Empty;

    /// <summary>紧急与高优先级使用强调色（已缓存）。</summary>
    public bool IsHighPriority => _isHighPriority;

    public string Id => Model.Id;
    public TodoKind Kind => Model.Kind;
    public string Title => Model.Title;
    public string CourseName => Model.CourseName;

    /// <summary>展示用标题：剥离学期前缀（「2026秋-」「26-27-1学期 」等，已缓存）。</summary>
    public string DisplayTitle => _displayTitle;

    /// <summary>展示用学科名（已缓存）。</summary>
    public string DisplaySubject => _displaySubject;

    /// <summary>精简后的科目名（剥离学期前缀与班级/教学班尾巴，已缓存）。</summary>
    public string SimplifiedSubject => _simplifiedSubject;

    public bool HasSimplifiedSubject => !string.IsNullOrWhiteSpace(_simplifiedSubject);

    /// <summary>卡片主标题：优先展示具体待办/作业标题（已缓存）。</summary>
    public string CardTitle => _cardTitle;

    /// <summary>详情页展示的原始班级补充说明（已缓存）。</summary>
    public string FullCourseClassHint => _fullCourseClassHint;

    public bool HasFullCourseClassHint => !string.IsNullOrWhiteSpace(_fullCourseClassHint);

    /// <summary>兼容属性：保留原语义（平台事项显示学科、自建事项显示标题）。</summary>
    public string HeaderPrimary => IsManual ? _displayTitle : _displaySubject;

    /// <summary>兼容属性：保留原语义。</summary>
    public string HeaderSecondary => IsManual ? "自建待办" : _displayTitle;

    /// <summary>展示用课程名：剥离学期前缀（已缓存）。</summary>
    public string CourseDisplayName => _courseDisplayName;

    public string DueText => Model.DueText;

    /// <summary>仅时间部分（用于月历当日议程，避免与顶部日期重复，如 19:00 / 09:00 / 全天）。</summary>
    public string DueClockText
    {
        get
        {
            if (Model.EffectiveDueAt is not { } due) return string.Empty;
            var local = due.LocalDateTime;
            if (local.Hour == 23 && local.Minute == 59) return "全天";
            if (Model.EndAt is { } end && end.LocalDateTime.Date == local.Date && end > due)
                return $"{local:HH:mm}-{end.LocalDateTime:HH:mm}";
            return $"{local:HH:mm}";
        }
    }
    public string RemainingText => _remainingText;
    public string ProgressText => Model.ProgressText;
    public string StatusText => Model.StatusText;
    public bool IsOverdue => _isOverdue;
    public string? SourceUrl => Model.SourceUrl;
    public long ClassroomId => Model.ClassroomId;

    /// <summary>作业的真实完成状态（来自接口）。</summary>
    public bool IsCompletedOnServer => Model.Status == TodoStatus.Completed;

    /// <summary>
    /// 统一「已完成」口径：平台已判定完成，或用户主动勾选的自建/作业事项均按已完成处理
    /// （公告的 IsDone 仅表示已读，不归入已完成）。
    /// </summary>
    public bool IsEffectivelyCompleted =>
        IsCompletedOnServer || (Kind != TodoKind.Announcement && IsDone);

    /// <summary>复选框显示状态：已完成（含平台完成与本地勾选）或公告已读均显示打勾。</summary>
    public bool IsCheckedForDisplay => Kind == TodoKind.Announcement ? IsDone : IsEffectivelyCompleted;

    /// <summary>平台已判定完成的作业不可在本地取消勾选；自建、本地勾选与公告均可自由切换。</summary>
    public bool CanToggleDone => !IsCompletedOnServer;

    /// <summary>复选框悬停提示。</summary>
    public string CheckBoxTooltip => Kind == TodoKind.Announcement
        ? (IsDone ? "取消已读标记" : "标记为已读")
        : IsCompletedOnServer
            ? (Kind == TodoKind.Exam ? "考试已结束" : "平台已判定完成")
            : (IsDone ? "取消已完成标记" : "标记为已完成");

    /// <summary>统一状态展示文案：平台有细粒度状态（如「待批阅」「已完成 · 95 分」）时优先展示，本地勾选则显示「已完成」。</summary>
    public string EffectiveStatusText =>
        IsCompletedOnServer && !string.IsNullOrWhiteSpace(Model.PlatformStatusText)
            ? Model.PlatformStatusText
            : IsEffectivelyCompleted ? "已完成" : StatusText;

    /// <summary>右侧绿色完成徽标文案：待批阅显示「待批阅」，已结束考试显示「已结束」，其余已完成显示「已完成」。</summary>
    public string CompletedBadgeText =>
        IsCompletedOnServer && Kind == TodoKind.Exam
            ? "已结束"
            : IsCompletedOnServer && Model.PlatformStatusText is { Length: > 0 } s && s.StartsWith("待批阅", StringComparison.Ordinal)
                ? "待批阅"
                : "已完成";

    /// <summary>是否显示「已过期」徽标：已完成事项不再显示已过期。</summary>
    public bool ShowOverdueBadge => !IsEffectivelyCompleted && IsOverdue;

    /// <summary>是否显示剩余时间。已完成或无截止时间的事项不显示，避免出现「已过期」或「无期限 · 无期限」。</summary>
    public bool ShowRemaining => !IsEffectivelyCompleted && Model.EffectiveDueAt is not null;

    public bool ShowRemainingNotOverdue => ShowRemaining && !IsOverdue;

    public bool ShowRemainingOverdue => ShowRemaining && IsOverdue;

    /// <summary>试卷类作业在标题上带「作业」字样，用它选图标。</summary>
    public string Glyph => Kind switch
    {
        TodoKind.Announcement => "\uF0A1",
        TodoKind.Custom => "\uF304",
        TodoKind.Exam => "\uF073",
        _ => "\uF19D",
    };

    /// <summary>自建事项与教务考试没有第三方学习平台页面可打开。</summary>
    public bool ShowOpenButton => !IsManual && !IsExam;

    /// <summary>教务考试条目在详情页提供直达「考试与成绩」页的快捷按钮。</summary>
    public bool ShowOpenExamInfoButton => IsExam;

    /// <summary>未开始 vs 进行中，用于列表里的进度徽标着色；已完成时不再叠加「15/15」与「已完成」双徽标。</summary>
    public bool ShowProgress => Kind == TodoKind.Homework && Model.Total is > 0 && !IsEffectivelyCompleted;

    public void RefreshModelBindings()
    {
        RebuildStaticCache();
        RebuildDynamicCache();
        OnPropertyChanged(string.Empty);
    }

    public void Refresh()
    {
        // 已完成或无截止时间的条目不会随分钟时钟变化（公告发布时间与已完结状态均静态），直接跳过零开销。
        if (IsEffectivelyCompleted || Model.EffectiveDueAt is null)
            return;

        var prevOverdue = _isOverdue;
        var prevRemaining = _remainingText;
        var prevPriority = _priorityText;
        var prevHighPriority = _isHighPriority;
        var prevCardMeta = _cardMetaLine;
        var prevCardMetaOverdue = _isCardMetaOverdue;
        var prevShowOverdue = ShowOverdueBadge;
        var prevShowRemaining = ShowRemaining;
        var prevShowPriority = ShowPriorityBadge;
        var prevHasRightBadge = HasRightStatusBadge;
        var prevRightBadge = RightStatusBadgeText;

        RebuildDynamicCache();

        if (_isOverdue != prevOverdue) OnPropertyChanged(nameof(IsOverdue));
        if (ShowOverdueBadge != prevShowOverdue)
        {
            OnPropertyChanged(nameof(ShowOverdueBadge));
            OnPropertyChanged(nameof(RightBadgeBackground));
            OnPropertyChanged(nameof(RightBadgeForeground));
            OnPropertyChanged(nameof(RightBadgeFontWeight));
        }
        if (!string.Equals(_remainingText, prevRemaining, StringComparison.Ordinal))
            OnPropertyChanged(nameof(RemainingText));
        if (ShowRemaining != prevShowRemaining) OnPropertyChanged(nameof(ShowRemaining));
        if (_isOverdue != prevOverdue || ShowRemaining != prevShowRemaining)
        {
            OnPropertyChanged(nameof(ShowRemainingNotOverdue));
            OnPropertyChanged(nameof(ShowRemainingOverdue));
        }
        if (!string.Equals(_priorityText, prevPriority, StringComparison.Ordinal))
            OnPropertyChanged(nameof(PriorityText));
        if (ShowPriorityBadge != prevShowPriority) OnPropertyChanged(nameof(ShowPriorityBadge));
        if (_isHighPriority != prevHighPriority)
        {
            OnPropertyChanged(nameof(IsHighPriority));
            OnPropertyChanged(nameof(PriorityBadgeBackground));
            OnPropertyChanged(nameof(PriorityBadgeForeground));
            OnPropertyChanged(nameof(PriorityBadgeFontWeight));
        }
        if (!string.Equals(_cardMetaLine, prevCardMeta, StringComparison.Ordinal))
            OnPropertyChanged(nameof(CardMetaLine));
        if (_isCardMetaOverdue != prevCardMetaOverdue)
        {
            OnPropertyChanged(nameof(IsCardMetaOverdue));
            OnPropertyChanged(nameof(CardMetaForeground));
            OnPropertyChanged(nameof(CardMetaFontWeight));
        }
        if (HasRightStatusBadge != prevHasRightBadge)
            OnPropertyChanged(nameof(HasRightStatusBadge));
        if (!string.Equals(RightStatusBadgeText, prevRightBadge, StringComparison.Ordinal))
            OnPropertyChanged(nameof(RightStatusBadgeText));
    }
}
