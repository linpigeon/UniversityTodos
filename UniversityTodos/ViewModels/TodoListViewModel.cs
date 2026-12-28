using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using UniversityTodos.Models;
namespace UniversityTodos.ViewModels;

/// <summary>
/// 支持单次 Reset 批量替换的 <see cref="ObservableCollection{T}"/>：
/// 视图切换（大量条目整体更换）时只发一次 Reset 通知，避免逐条 Remove/Insert 触发上百次布局刷新；
/// 小幅增量变化与重排仍走逐项 Move/Remove/Insert，保留平滑无闪烁体验。
/// </summary>
public sealed class BulkObservableCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(IReadOnlyList<T> items)
    {
        CheckReentrancy();
        Items.Clear();
        for (var i = 0; i < items.Count; i++)
            Items.Add(items[i]);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}

/// <summary>左侧导航项。</summary>
public sealed partial class NavItem(
    string key,
    string label,
    string glyph,
    string description,
    string groupHeader = "") : ViewModelBase
{
    public string Key { get; } = key;
    public string Label { get; } = label;

    /// <summary>Segoe Fluent Icons / Segoe MDL2 Assets 字形。</summary>
    public string Glyph { get; } = glyph;
    public string Description { get; } = description;

    /// <summary>分组小标题（仅每组第一项可见成员非空，用于在侧边栏呈现 Fluent 2 分组间距）。</summary>
    [ObservableProperty]
    private string _groupHeader = groupHeader;

    public bool HasGroupHeader => !string.IsNullOrEmpty(GroupHeader);

    partial void OnGroupHeaderChanged(string value) => OnPropertyChanged(nameof(HasGroupHeader));

    /// <summary>是否在侧边栏显示（随功能模块开关动态切换）。</summary>
    [ObservableProperty]
    private bool _isVisible = true;

    /// <summary>是否是当前选中的导航项（由 MainViewModel 维护）。</summary>
    [ObservableProperty]
    private bool _isSelected;

    /// <summary>右侧的计数角标，空字符串表示不显示。</summary>
    [ObservableProperty]
    private string _badgeText = string.Empty;

    public bool HasBadge => !string.IsNullOrEmpty(BadgeText);

    partial void OnBadgeTextChanged(string value) => OnPropertyChanged(nameof(HasBadge));
}

/// <summary>平台专页（雨课堂 / 学习通 / 批改网）顶部的二级小项标签。</summary>
public sealed partial class PlatformSubTab(string key, string label, string glyph) : ViewModelBase
{
    public string Key { get; } = key;
    public string Label { get; } = label;
    public string Glyph { get; } = glyph;

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private string _badgeText = string.Empty;

    public bool HasBadge => !string.IsNullOrEmpty(BadgeText);

    partial void OnBadgeTextChanged(string value) => OnPropertyChanged(nameof(HasBadge));
}

/// <summary>「计划内 / 作业 / 公告」列表的分组方式。</summary>
public enum TodoGroupMode
{
    /// <summary>平铺（默认）。</summary>
    None = 0,

    /// <summary>按来源：雨课堂 / 学习通 / 批改网 / 自建。</summary>
    Source = 1,

    /// <summary>按课程：学科名；自建事项归到「自建待办」。</summary>
    Course = 2,

    /// <summary>按公告分类：调课考勤 / 作业考试 / 课件资料 / 课程通知 / 系统通知。</summary>
    AnnouncementCategory = 3,
}

/// <summary>
/// 中间栏的待办列表：持有一个过滤器下的全部事项，并派生计数。
/// </summary>
public sealed partial class TodoListViewModel : ViewModelBase
{
    public ObservableCollection<TodoItemViewModel> Items { get; } = new BulkObservableCollection<TodoItemViewModel>();

    public ObservableCollection<TodoItemViewModel> VisibleItems { get; } = new BulkObservableCollection<TodoItemViewModel>();

    /// <summary>
    /// 当前分组方式（仅计划内 / 作业使用；其他视图由 MainViewModel 强制 None）。
    /// <para>
    /// 改这个属性本身不触发重排——调用方先设它再 <see cref="Replace"/>，
    /// 避免一次筛选触发两遍布局。
    /// </para>
    /// </summary>
    public TodoGroupMode GroupMode { get; set; } = TodoGroupMode.None;

    /// <summary>
    /// 「课程」视图的条目（学习通课程维度的任务点汇总）。
    /// <para>
    /// 与 <see cref="Items"/> 分开两条通道：课程行没有截止时间/勾选/进度，
    /// 混进待办集合会污染 <see cref="Rebuild"/> 与各项派生计数。
    /// 视图按 <c>ShowCourseList</c> 决定渲染哪一条。
    /// </para>
    /// </summary>
    public ObservableCollection<ChaoxingCourseViewModel> Courses { get; } = [];

    /// <summary>当前是否展示课程列表（由 MainViewModel 在切换导航时设置）。</summary>
    [ObservableProperty]
    private bool _showCourseList;

    /// <summary>课程数（用于列表头副标题）。</summary>
    public int CourseCount => Courses.Count;

    /// <summary>有未完成任务点的课程数。</summary>
    public int CoursesWithPending => Courses.Count(c => c.HasPending);

    /// <summary>按课程稳定键增量更新，保留未变化的行与当前选中课程。</summary>
    public void ReplaceCourseModels(IEnumerable<ChaoxingCourse> courses) =>
        ReplaceCourses(courses.Select(c => new ChaoxingCourseViewModel(c)));

    /// <summary>按课程稳定键增量更新，保留未变化的行与当前选中课程。</summary>
    public void ReplaceCourses(IEnumerable<ChaoxingCourseViewModel> courses)
    {
        var previous = SelectedCourse;
        var previousKey = previous is null ? (0L, 0L) : (previous.Model.CourseId, previous.Model.ClazzId);
        if (previous is not null)
        {
            previous.IsSelected = false;
            SelectedCourse = null;
        }
        var existing = Courses
            .GroupBy(c => (c.Model.CourseId, c.Model.ClazzId))
            .ToDictionary(g => g.Key, g => g.First());
        var desired = courses.Select(incoming =>
        {
            if (existing.TryGetValue((incoming.Model.CourseId, incoming.Model.ClazzId), out var current)
                && (ReferenceEquals(current.Model, incoming.Model) || CourseEquivalent(current.Model, incoming.Model)))
            {
                if (ReferenceEquals(current.Model, incoming.Model)) current.RefreshModelBindings();
                return current;
            }
            return incoming;
        }).ToList();

        SynchronizeCollection(Courses, desired);
        if (previous is not null)
            SelectedCourse = Courses.FirstOrDefault(c =>
                (c.Model.CourseId, c.Model.ClazzId) == previousKey);

        OnPropertyChanged(nameof(CourseCount));
        OnPropertyChanged(nameof(CoursesWithPending));
        OnPropertyChanged(nameof(HasAnyContent));
    }

    private static bool CourseEquivalent(ChaoxingCourse left, ChaoxingCourse right) =>
        left.CourseId == right.CourseId
        && left.ClazzId == right.ClazzId
        && left.PersonId == right.PersonId
        && left.CourseName == right.CourseName
        && left.ClazzName == right.ClazzName
        && left.IsRetired == right.IsRetired
        && left.PendingTaskPoints == right.PendingTaskPoints
        && left.Leaves.Count == right.Leaves.Count
        && left.Leaves.Zip(right.Leaves).All(pair =>
            pair.First.ChapterNumber == pair.Second.ChapterNumber
            && pair.First.Name == pair.Second.Name
            && pair.First.PendingCount == pair.Second.PendingCount);

    /// <summary>当前选中的课程（课程视图的详情栏依据）。</summary>
    [ObservableProperty]
    private ChaoxingCourseViewModel? _selectedCourse;

    /// <summary>是否选中了课程（详情栏切换用）。</summary>
    public bool HasSelectedCourse => SelectedCourse is not null;

    partial void OnSelectedCourseChanged(ChaoxingCourseViewModel? oldValue, ChaoxingCourseViewModel? newValue)
    {
        OnPropertyChanged(nameof(HasSelectedCourse));
        // O(1) 切换课程高亮，避免每次点击遍历整张课程集合。
        if (oldValue is not null) oldValue.IsSelected = false;
        if (newValue is not null) newValue.IsSelected = true;
    }

    /// <summary>
    /// 清掉课程选中态（含行高亮）。切换视图或选中待办时调用——
    /// 两个详情面板各绑一个属性，不清会让两块详情叠加显示。
    /// </summary>
    public void ClearCourseSelection() => SelectedCourse = null;

    /// <summary>
    /// 当前视图是否有内容（空状态文案的显隐依据）。
    /// 课程视图看课程数，其余看待办数——两条通道不能只看一边。
    /// </summary>
    public bool HasAnyContent => ShowCourseList ? Courses.Count > 0 : VisibleItems.Count > 0;

    partial void OnShowCourseListChanged(bool value) => OnPropertyChanged(nameof(HasAnyContent));

    /// <summary>勾选后隐藏（仅在非「已完成」视图下生效）。</summary>
    [ObservableProperty]
    private bool _hideLocallyDone = true;

    /// <summary>当前是否处于「已完成」视图（该视图始终展示全部已完成与已勾选事项，不受隐藏开关过滤）。</summary>
    public bool IsCompletedView { get; set; }

    /// <summary>当前是否处于全局搜索视图（允许搜到已完成与已勾选事项，不受隐藏开关过滤）。</summary>
    public bool IsSearchView { get; set; }

    [ObservableProperty]
    private string _emptyMessage = "这里没有待办事项。";

    public int Count => VisibleItems.Count;

    /// <summary>列表是否有内容，用于在空列表时隐藏滚动区域、只显示空状态文案。</summary>
    public bool HasItems => VisibleItems.Count > 0;

    public int OverdueCount => VisibleItems.Count(i => i.ShowOverdueBadge);

    public int DueTodayCount => VisibleItems.Count(i =>
        !i.IsEffectivelyCompleted && i.Model.EffectiveDueAt is { } d && d.Date == DateTimeOffset.Now.Date);

    public void Replace(IEnumerable<TodoItemViewModel> items)
    {
        SynchronizeCollection(Items, items.ToList());
        Rebuild();
    }

    public void Rebuild()
    {
        var query = Items.AsEnumerable();
        // 「隐藏已完成」只作用于非公告且非「已完成」/全局搜索视图：公告标记已读后保留可见（issue #1）；
        // 「已完成」与全局搜索视图下必须完整展示已勾选与平台已完成的事项。
        if (HideLocallyDone && !IsCompletedView && !IsSearchView)
            query = query.Where(i => i.Kind == TodoKind.Announcement || !i.IsEffectivelyCompleted);

        var visible = query.ToList();

        // 条目是复用的：每次重排先清掉上一次的分组标记，避免旧标题留到新位置。
        foreach (var i in Items)
        {
            i.IsGroupStart = false;
            i.GroupLabel = string.Empty;
        }

        var ordered = new List<TodoItemViewModel>(visible.Count);
        if (GroupMode == TodoGroupMode.None || visible.Count == 0)
        {
            ordered.AddRange(visible);
        }
        else
        {
            // 组顺序 = 组内第一条在排序结果里的位置：按时间排时「最近截止的组」在前，
            // 按优先级排时「优先级最高的组」在前；组内保持 MainViewModel 给的顺序。
            var groups = visible
                .Select((item, index) => (item, index))
                .GroupBy(x => GroupKey(x.item), StringComparer.CurrentCulture)
                .OrderBy(g => g.Min(x => x.index));

            foreach (var group in groups)
            {
                var members = group.Select(x => x.item).ToList();
                var label = $"{group.Key} · {members.Count} 项";
                members[0].IsGroupStart = true;
                members[0].GroupLabel = label;
                ordered.AddRange(members);
            }
        }

        SynchronizeCollection(VisibleItems, ordered);
        OnPropertyChanged(nameof(Count));
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(OverdueCount));
        OnPropertyChanged(nameof(DueTodayCount));
        OnPropertyChanged(nameof(HasAnyContent));
    }

    internal static void SynchronizeCollection<T>(ObservableCollection<T> target, IReadOnlyList<T> desired)
    {
        // 快速路径：引用与顺序完全一致时零分配零通知
        if (target.Count == desired.Count)
        {
            var identical = true;
            for (var i = 0; i < desired.Count; i++)
            {
                if (!ReferenceEquals(target[i], desired[i]))
                {
                    identical = false;
                    break;
                }
            }
            if (identical) return;
        }

        var desiredSet = new HashSet<T>(desired);

        // 批量重置快路径：切换导航视图或平台标签导致大部分条目变化时，
        // 用单次 Reset 替代数十/上百次 Remove/Insert，消除 Android 切页卡顿。
        if (target is BulkObservableCollection<T> bulk && (target.Count > 0 || desired.Count > 1))
        {
            var kept = 0;
            for (var i = 0; i < target.Count; i++)
            {
                if (desiredSet.Contains(target[i])) kept++;
            }
            var removed = target.Count - kept;
            var added = desired.Count - kept;
            if ((removed + added) > 8 && kept * 2 < Math.Max(target.Count, desired.Count))
            {
                bulk.ReplaceAll(desired);
                return;
            }
        }

        for (var i = target.Count - 1; i >= 0; i--)
        {
            if (!desiredSet.Contains(target[i])) target.RemoveAt(i);
        }

        for (var i = 0; i < desired.Count; i++)
        {
            if (i < target.Count && ReferenceEquals(target[i], desired[i])) continue;

            var existingIndex = -1;
            for (var j = i + 1; j < target.Count; j++)
            {
                if (ReferenceEquals(target[j], desired[i]))
                {
                    existingIndex = j;
                    break;
                }
            }

            if (existingIndex >= 0) target.Move(existingIndex, i);
            else target.Insert(i, desired[i]);
        }
    }

    /// <summary>分组键：按课程时自建事项统一归到「自建待办」，平台事项用学科名。</summary>
    private string GroupKey(TodoItemViewModel item) => GroupMode switch
    {
        TodoGroupMode.Source => item.Model.Source switch
        {
            TodoSource.Chaoxing => "学习通",
            TodoSource.Pigai => "批改网",
            TodoSource.Manual => "自建待办",
            TodoSource.Exam => "教务考试",
            _ => "雨课堂",
        },
        TodoGroupMode.Course => item.IsManual
            ? "自建待办"
            : (string.IsNullOrWhiteSpace(item.SimplifiedSubject) ? "未分类科目" : item.SimplifiedSubject),
        TodoGroupMode.AnnouncementCategory => item.AnnouncementCategoryText,
        _ => string.Empty,
    };

    partial void OnHideLocallyDoneChanged(bool value) => Rebuild();
}
