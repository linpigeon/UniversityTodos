using System;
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
public partial class TodoItemViewModel(TodoItem model) : ViewModelBase
{
    public TodoItem Model { get; } = model;

    [ObservableProperty]
    private bool _isDone;

    partial void OnIsDoneChanged(bool value)
    {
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

    /// <summary>详情页平台状态行标签：按来源区分学习通 / 批改网 / 雨课堂。</summary>
    public string PlatformStatusLabel => Model.Source switch
    {
        TodoSource.Chaoxing => "学习通状态",
        TodoSource.Pigai => "批改网状态",
        _ => "雨课堂完成状态",
    };

    /// <summary>详情页正文/备注卡标题：公告显示「公告内容」，其余显示「备注与要点」。</summary>
    public string NoteHeaderText => Kind == TodoKind.Announcement ? "公告内容" : "备注与要点";

    /// <summary>详情页时间行标签：公告显示「发布时间」，作业/待办显示「截止时间」。</summary>
    public string TimeFieldLabel => Kind == TodoKind.Announcement ? "发布时间" : "截止时间";

    /// <summary>列表与详情统一时间文本：公告优先显示发布时间，其余显示截止时间。</summary>
    public string DisplayTimeText => Kind == TodoKind.Announcement && Model.PublishedAt is { } pub
        ? pub.ToString("MM-dd HH:mm")
        : DueText;

    [ObservableProperty]
    private bool _isSelected;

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

    /// <summary>来源平台的彩色微徽标文案。</summary>
    public string SourceBadgeText => Model.Source switch
    {
        TodoSource.Chaoxing => "学习通",
        TodoSource.Pigai => "批改网",
        TodoSource.Manual => "自建",
        _ => "雨课堂",
    };

    public bool IsSourceYkt => Model.Source is not (TodoSource.Chaoxing or TodoSource.Pigai or TodoSource.Manual);
    public bool IsSourceChaoxing => Model.Source == TodoSource.Chaoxing;
    public bool IsSourcePigai => Model.Source == TodoSource.Pigai;
    public bool IsSourceManual => Model.Source == TodoSource.Manual;

    /// <summary>是否为用户自建事项（可编辑/删除）。</summary>
    public bool IsManual => Model.IsManual;

    /// <summary>自建事项显示手动优先级；平台作业显示截止区间。</summary>
    public string PriorityText => Model.PriorityText;

    public bool ShowPriority => IsManual
        ? Model.Priority != TodoPriority.Normal
        : Kind == TodoKind.Homework && Model.EffectiveDueAt is not null;

    /// <summary>列表显示待办紧急度等级；已过期或已完成的事项不再叠「3 天内」等矛盾徽标。</summary>
    public bool ShowPriorityBadge => IsManual
        ? Model.Priority == TodoPriority.High && !IsEffectivelyCompleted
        : ShowPriority && !IsEffectivelyCompleted && !IsOverdue;

    public bool HasNote => !string.IsNullOrWhiteSpace(Model.Note);

    public string NoteText => Model.Note ?? string.Empty;

    public bool HasTags => Model.Tags.Count > 0;

    public string TagsText => HasTags ? "# " + string.Join("  # ", Model.Tags) : string.Empty;

    /// <summary>紧急与高优先级使用强调色。</summary>
    public bool IsHighPriority => Model.EffectivePriority is TodoPriority.Urgent or TodoPriority.High;

    public string Id => Model.Id;
    public TodoKind Kind => Model.Kind;
    public string Title => Model.Title;
    public string CourseName => Model.CourseName;

    /// <summary>展示用标题：剥离学期前缀（「2026秋-」「26-27-1学期 」等）。</summary>
    public string DisplayTitle => DisplayText.StripTermPrefix(Model.Title);

    /// <summary>展示用学科名：优先 courses/list 内嵌 course.name（如「概率论与数理统计B」），
    /// 旧缓存没有时退回剥离学期前缀的班级名。自建事项没有课程，统一显示「自建待办」。</summary>
    public string DisplaySubject => IsManual
        ? "自建待办"
        : Model.Subject ?? DisplayText.StripTermPrefix(Model.CourseName);

    /// <summary>精简后的科目名（剥离学期前缀与班级/教学班尾巴，用于卡片元信息与按科目分组）。</summary>
    public string SimplifiedSubject => IsManual
        ? string.Empty
        : DisplayText.SimplifySubject(Model.Subject ?? Model.CourseName);

    public bool HasSimplifiedSubject => !string.IsNullOrWhiteSpace(SimplifiedSubject);

    /// <summary>卡片主标题：优先展示具体待办/作业标题，不再把冗长班级名当主标题。</summary>
    public string CardTitle => !string.IsNullOrWhiteSpace(DisplayTitle)
        ? DisplayTitle
        : (HasSimplifiedSubject ? SimplifiedSubject : "未命名待办");

    /// <summary>详情页展示的原始班级补充说明（仅当与精简科目不同时显示，避免重复）。</summary>
    public string FullCourseClassHint
    {
        get
        {
            if (IsManual) return string.Empty;
            var raw = DisplayText.StripTermPrefix(Model.CourseName).Trim();
            return string.Equals(raw, SimplifiedSubject, StringComparison.OrdinalIgnoreCase) ? string.Empty : raw;
        }
    }

    public bool HasFullCourseClassHint => !string.IsNullOrWhiteSpace(FullCourseClassHint);

    /// <summary>
    /// 兼容属性：保留原语义（平台事项显示学科、自建事项显示标题）。
    /// </summary>
    public string HeaderPrimary => IsManual ? DisplayText.StripTermPrefix(Model.Title) : DisplaySubject;

    /// <summary>兼容属性：保留原语义。</summary>
    public string HeaderSecondary => IsManual ? "自建待办" : DisplayTitle;

    /// <summary>展示用课程名：剥离学期前缀。</summary>
    public string CourseDisplayName => DisplayText.StripTermPrefix(Model.CourseName);

    public string DueText => Model.DueText;
    public string RemainingText => Model.RemainingText;
    public string ProgressText => Model.ProgressText;
    public string StatusText => Model.StatusText;
    public bool IsOverdue => Model.IsOverdue;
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
            ? "平台已判定完成"
            : (IsDone ? "取消已完成标记" : "标记为已完成");

    /// <summary>统一状态展示文案：平台有细粒度状态（如「待批阅」「已完成 · 95 分」）时优先展示，本地勾选则显示「已完成」。</summary>
    public string EffectiveStatusText =>
        IsCompletedOnServer && !string.IsNullOrWhiteSpace(Model.PlatformStatusText)
            ? Model.PlatformStatusText
            : IsEffectivelyCompleted ? "已完成" : StatusText;

    /// <summary>右侧绿色完成徽标文案：待批阅显示「待批阅」，其余已完成显示「已完成」。</summary>
    public string CompletedBadgeText =>
        IsCompletedOnServer && Model.PlatformStatusText is { Length: > 0 } s && s.StartsWith("待批阅", StringComparison.Ordinal)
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
        _ => "\uF19D",
    };

    /// <summary>自建事项没有平台页面可打开。</summary>
    public bool ShowOpenButton => !IsManual;

    /// <summary>未开始 vs 进行中，用于列表里的进度徽标着色；已完成时不再叠加「15/15」与「已完成」双徽标。</summary>
    public bool ShowProgress => Kind == TodoKind.Homework && Model.Total is > 0 && !IsEffectivelyCompleted;

    public void RefreshModelBindings() => OnPropertyChanged(string.Empty);

    public void Refresh()
    {
        OnPropertyChanged(nameof(IsOverdue));
        OnPropertyChanged(nameof(ShowOverdueBadge));
        OnPropertyChanged(nameof(RemainingText));
        OnPropertyChanged(nameof(ShowRemaining));
        OnPropertyChanged(nameof(ShowRemainingNotOverdue));
        OnPropertyChanged(nameof(ShowRemainingOverdue));
        OnPropertyChanged(nameof(PriorityText));
        OnPropertyChanged(nameof(ShowPriorityBadge));
        OnPropertyChanged(nameof(IsHighPriority));
    }
}
