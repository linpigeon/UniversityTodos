using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using UniversityTodos.Models;

namespace UniversityTodos.ViewModels;

public sealed partial class MainViewModel
{
    public const string NavKeyYkt = "ykt";
    public const string NavKeyChaoxing = "chaoxing";
    public const string NavKeyPigai = "pigai";

    public const string SubTabHomework = "homework";
    public const string SubTabAnnouncement = "announcement";
    public const string SubTabPpt = "ppt";
    public const string SubTabExam = "exam";
    public const string SubTabCourse = "course";
    public const string SubTabMaterials = "materials";
    public const string SubTabPending = "pending";
    public const string SubTabCompleted = "completed";

    private readonly List<PlatformSubTab> _yktTabs =
    [
        new(SubTabHomework, "作业", "\uF044"),
        new(SubTabAnnouncement, "公告", "\uF0A1"),
        new(SubTabPpt, "课堂课件", "\uF02D"),
    ];

    private readonly List<PlatformSubTab> _chaoxingTabs =
    [
        new(SubTabHomework, "作业", "\uF044"),
        new(SubTabExam, "考试", "\uF073"),
        new(SubTabCourse, "网课", "\uF19D"),
        new(SubTabMaterials, "资料", "\uF07B"),
        new(SubTabAnnouncement, "公告", "\uF0A1"),
    ];

    private readonly List<PlatformSubTab> _pigaiTabs =
    [
        new(SubTabPending, "待完成", "\uF304"),
        new(SubTabCompleted, "已完成", "\uF058"),
    ];

    private string _yktSubTab = SubTabHomework;
    private string _chaoxingSubTab = SubTabHomework;
    private string _pigaiSubTab = SubTabPending;

    /// <summary>当前平台专页显示的顶部小项标签集合。</summary>
    public ObservableCollection<PlatformSubTab> ActivePlatformTabs { get; } = [];

    /// <summary>当前是否处于任一平台专页（雨课堂 / 学习通 / 批改网，非搜索态）。</summary>
    public bool IsPlatformView => !IsSearching && SelectedNav?.Key is NavKeyYkt or NavKeyChaoxing or NavKeyPigai;

    /// <summary>是否显示平台顶部的二级小项 Tab 条。</summary>
    public bool ShowPlatformTabs => IsPlatformView && ActivePlatformTabs.Count > 0;

    /// <summary>当前是否显示内嵌的雨课堂历史课堂课件页。</summary>
    public bool ShowEmbeddedYktPpt => !IsSearching && SelectedNav?.Key == NavKeyYkt && _yktSubTab == SubTabPpt;

    /// <summary>当前是否显示内嵌的学习通课程资料页。</summary>
    public bool ShowEmbeddedChaoxingMaterials => !IsSearching && SelectedNav?.Key == NavKeyChaoxing && _chaoxingSubTab == SubTabMaterials;

    /// <summary>是否显示「全部标为已读」按钮（仅在雨课堂 → 公告且有未读公告时显示）。</summary>
    public bool ShowMarkAllReadButton =>
        !IsSearching
        && SelectedNav?.Key == NavKeyYkt
        && _yktSubTab == SubTabAnnouncement
        && _cache.Any(i => i.Model.Source == TodoSource.Ykt && i.Kind == TodoKind.Announcement && !i.IsDone);

    /// <summary>当前是否处于平台专页（雨课堂 / 学习通）的「公告」小项（非搜索态）。</summary>
    public bool ShowAnnouncementFilters =>
        !IsSearching
        && SelectedNav?.Key is NavKeyYkt or NavKeyChaoxing
        && ActivePlatformSubTabKey == SubTabAnnouncement;

    /// <summary>当前桌面工具栏是否需要显示（来源筛选、分组/排序、隐藏已完成、或公告分类任一可见）。</summary>
    public bool ShowDesktopFilterBar =>
        !ShowPlannedCalendar && (ShowQuickFilterChips || ShowListLayoutControls || ShowHideDoneToggle || ShowAnnouncementFilters);

    private string _announcementCategoryFilter = AnnouncementClassifier.KeyAll;

    /// <summary>公告分类筛选键：all / schedule / exam / material / course / system。</summary>
    public string AnnouncementCategoryFilter
    {
        get => _announcementCategoryFilter;
        private set
        {
            var normalized = AnnouncementClassifier.NormalizeKey(value);
            if (_announcementCategoryFilter == normalized) return;
            _announcementCategoryFilter = normalized;
            NotifyAnnouncementFilterProperties();
            ApplyFilter();
        }
    }

    public bool IsAnnCatAll => _announcementCategoryFilter == AnnouncementClassifier.KeyAll;
    public bool IsAnnCatSchedule => _announcementCategoryFilter == AnnouncementClassifier.KeySchedule;
    public bool IsAnnCatExam => _announcementCategoryFilter == AnnouncementClassifier.KeyExam;
    public bool IsAnnCatMaterial => _announcementCategoryFilter == AnnouncementClassifier.KeyMaterial;
    public bool IsAnnCatCourse => _announcementCategoryFilter == AnnouncementClassifier.KeyCourse;
    public bool IsAnnCatSystem => _announcementCategoryFilter == AnnouncementClassifier.KeySystem;

    public string AnnouncementCategoryButtonText =>
        $"分类：{AnnouncementClassifier.KeyToLabel(_announcementCategoryFilter)}";

    private int _announcementGroupModeIndex;

    /// <summary>平台公告分组模式：0 = 无，1 = 按科目，2 = 按分类。</summary>
    public int AnnouncementGroupModeIndex
    {
        get => _announcementGroupModeIndex;
        set
        {
            var clamped = Math.Clamp(value, 0, 2);
            if (_announcementGroupModeIndex == clamped) return;
            _announcementGroupModeIndex = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(AnnouncementGroupButtonText));
            ApplyFilter();
        }
    }

    public string AnnouncementGroupButtonText => _announcementGroupModeIndex switch
    {
        1 => "分组：科目",
        2 => "分组：分类",
        _ => "分组：无",
    };

    private bool _announcementUnreadOnly;

    /// <summary>平台公告是否仅显示未读项。</summary>
    public bool AnnouncementUnreadOnly
    {
        get => _announcementUnreadOnly;
        set
        {
            if (_announcementUnreadOnly == value) return;
            _announcementUnreadOnly = value;
            OnPropertyChanged();
            ApplyFilter();
        }
    }

    public void SetAnnouncementCategoryFilter(string key) => AnnouncementCategoryFilter = key;

    public void ToggleAnnouncementUnreadOnly() => AnnouncementUnreadOnly = !AnnouncementUnreadOnly;

    public string AnnCatAllLabel => FormatAnnCatLabel("全部", null);
    public string AnnCatScheduleLabel => FormatAnnCatLabel("调课考勤", AnnouncementClassifier.KeySchedule);
    public string AnnCatExamLabel => FormatAnnCatLabel("作业考试", AnnouncementClassifier.KeyExam);
    public string AnnCatMaterialLabel => FormatAnnCatLabel("课件资料", AnnouncementClassifier.KeyMaterial);
    public string AnnCatCourseLabel => FormatAnnCatLabel("课程通知", AnnouncementClassifier.KeyCourse);
    public string AnnCatSystemLabel => FormatAnnCatLabel("系统通知", AnnouncementClassifier.KeySystem);

    private string FormatAnnCatLabel(string label, string? catKey)
    {
        if (SelectedNav?.Key is not (NavKeyYkt or NavKeyChaoxing))
            return label;

        var platformSource = SelectedNav.Key == NavKeyChaoxing ? TodoSource.Chaoxing : TodoSource.Ykt;
        var count = _cache.Count(i =>
            i.Model.Source == platformSource
            && i.Kind == TodoKind.Announcement
            && (!AnnouncementUnreadOnly || !i.IsDone)
            && (catKey is null || i.AnnouncementCategoryKey == catKey));

        return count > 0 ? $"{label} {count}" : label;
    }

    private IEnumerable<TodoItemViewModel> FilterPlatformAnnouncements(
        IEnumerable<TodoItemViewModel> source,
        TodoSource platformSource)
    {
        var query = source.Where(i =>
            i.Model.Source == platformSource
            && i.Kind == TodoKind.Announcement);

        if (AnnouncementUnreadOnly)
            query = query.Where(i => !i.IsDone);

        if (_announcementCategoryFilter != AnnouncementClassifier.KeyAll)
            query = query.Where(i => i.AnnouncementCategoryKey == _announcementCategoryFilter);

        return query
            .OrderBy(i => i.IsDone ? 1 : 0)
            .ThenByDescending(i => i.IsStarred)
            .ThenByDescending(i => i.Model.PublishedAt);
    }

    private void NotifyAnnouncementFilterProperties()
    {
        OnPropertyChanged(nameof(AnnouncementCategoryFilter));
        OnPropertyChanged(nameof(IsAnnCatAll));
        OnPropertyChanged(nameof(IsAnnCatSchedule));
        OnPropertyChanged(nameof(IsAnnCatExam));
        OnPropertyChanged(nameof(IsAnnCatMaterial));
        OnPropertyChanged(nameof(IsAnnCatCourse));
        OnPropertyChanged(nameof(IsAnnCatSystem));
        OnPropertyChanged(nameof(AnnouncementCategoryButtonText));
        OnPropertyChanged(nameof(AnnouncementGroupButtonText));
        OnPropertyChanged(nameof(AnnouncementUnreadOnly));
        OnPropertyChanged(nameof(AnnCatAllLabel));
        OnPropertyChanged(nameof(AnnCatScheduleLabel));
        OnPropertyChanged(nameof(AnnCatExamLabel));
        OnPropertyChanged(nameof(AnnCatMaterialLabel));
        OnPropertyChanged(nameof(AnnCatCourseLabel));
        OnPropertyChanged(nameof(AnnCatSystemLabel));
    }

    /// <summary>当前选中的平台二级小项 Key（非平台页返回空字符串）。</summary>
    public string ActivePlatformSubTabKey => SelectedNav?.Key switch
    {
        NavKeyYkt => _yktSubTab,
        NavKeyChaoxing => _chaoxingSubTab,
        NavKeyPigai => _pigaiSubTab,
        _ => string.Empty,
    };

    /// <summary>是否处于「学习通 → 网课任务点」视图。</summary>
    public bool IsChaoxingCourseSubView =>
        !IsSearching && SelectedNav?.Key == NavKeyChaoxing && _chaoxingSubTab == SubTabCourse;

    /// <summary>判断一条待办是否为学习通在线考试（<c>hw-cx-exam-*</c>）。</summary>
    public static bool IsChaoxingExam(TodoItemViewModel item) =>
        item.Model.Source == TodoSource.Chaoxing
        && item.Id.StartsWith("hw-cx-exam-", StringComparison.Ordinal);

    /// <summary>切换当前平台专页的小项标签。</summary>
    public void SelectPlatformSubTab(string subTabKey)
    {
        if (string.IsNullOrWhiteSpace(subTabKey)) return;

        var navKey = SelectedNav?.Key;
        var changed = false;
        switch (navKey)
        {
            case NavKeyYkt when _yktTabs.Any(t => t.Key == subTabKey):
                changed = _yktSubTab != subTabKey;
                _yktSubTab = subTabKey;
                break;
            case NavKeyChaoxing when _chaoxingTabs.Any(t => t.Key == subTabKey):
                changed = _chaoxingSubTab != subTabKey;
                _chaoxingSubTab = subTabKey;
                break;
            case NavKeyPigai when _pigaiTabs.Any(t => t.Key == subTabKey):
                changed = _pigaiSubTab != subTabKey;
                _pigaiSubTab = subTabKey;
                break;
            default:
                return;
        }

        if (!changed && !ShowEmbeddedYktPpt && !ShowEmbeddedChaoxingMaterials)
        {
            SyncActivePlatformTabs();
            return;
        }

        SelectedItem = null;
        List.ClearCourseSelection();

        if (ShowEmbeddedYktPpt)
            EnsureYktPptEmbeddedLoaded();
        else
            YktPpt.CancelExport();

        if (ShowEmbeddedChaoxingMaterials)
            EnsureChaoxingMaterialsEmbeddedLoaded();
        else
            ChaoxingMaterials.CancelDownload();

        SyncActivePlatformTabs();
        ApplyFilter();
        RefreshPlatformTabBadges();
        NotifyPlatformViewProperties();
    }

    /// <summary>一键跳转到指定平台专页及可选小项标签（供快捷菜单、Bento 卡片与自检调用）。</summary>
    public void NavigateToPlatform(string platformKey, string? subTabKey = null)
    {
        var nav = NavItems.FirstOrDefault(n => n.Key == platformKey && n.IsVisible)
                  ?? NavItems.FirstOrDefault(n => n.Key == platformKey);
        if (nav is null) return;

        if (!string.IsNullOrWhiteSpace(subTabKey))
        {
            switch (platformKey)
            {
                case NavKeyYkt when _yktTabs.Any(t => t.Key == subTabKey):
                    _yktSubTab = subTabKey;
                    break;
                case NavKeyChaoxing when _chaoxingTabs.Any(t => t.Key == subTabKey):
                    _chaoxingSubTab = subTabKey;
                    break;
                case NavKeyPigai when _pigaiTabs.Any(t => t.Key == subTabKey):
                    _pigaiSubTab = subTabKey;
                    break;
            }
        }

        SelectedNav = nav;
        OnNavChanged();
    }

    private void SyncActivePlatformTabs()
    {
        IReadOnlyList<PlatformSubTab> desired = SelectedNav?.Key switch
        {
            NavKeyYkt => _yktTabs,
            NavKeyChaoxing => _chaoxingTabs,
            NavKeyPigai => _pigaiTabs,
            _ => [],
        };

        var activeKey = ActivePlatformSubTabKey;
        foreach (var tab in desired)
            tab.IsSelected = tab.Key == activeKey;

        TodoListViewModel.SynchronizeCollection(ActivePlatformTabs, desired);
        OnPropertyChanged(nameof(IsPlatformView));
        OnPropertyChanged(nameof(ShowPlatformTabs));
        OnPropertyChanged(nameof(ActivePlatformSubTabKey));
    }

    private void RefreshPlatformTabBadges()
    {
        var yktPendingHw = _cache.Count(i =>
            i.Model.Source == TodoSource.Ykt && i.Kind == TodoKind.Homework && !i.IsEffectivelyCompleted);
        var yktUnreadAnn = _cache.Count(i =>
            i.Model.Source == TodoSource.Ykt && i.Kind == TodoKind.Announcement && !i.IsDone);
        SetSubTabBadge(_yktTabs, SubTabHomework, yktPendingHw);
        SetSubTabBadge(_yktTabs, SubTabAnnouncement, yktUnreadAnn);
        SetSubTabBadge(_yktTabs, SubTabPpt, 0);

        var cxPendingHw = _cache.Count(i =>
            i.Model.Source == TodoSource.Chaoxing
            && i.Kind == TodoKind.Homework
            && !IsChaoxingExam(i)
            && !i.IsEffectivelyCompleted);
        var cxPendingExam = _cache.Count(i =>
            IsChaoxingExam(i) && !i.IsEffectivelyCompleted);
        var cxCoursesWithPending = List.CoursesWithPending;
        var cxUnreadAnn = _cache.Count(i =>
            i.Model.Source == TodoSource.Chaoxing && i.Kind == TodoKind.Announcement && !i.IsDone);
        SetSubTabBadge(_chaoxingTabs, SubTabHomework, cxPendingHw);
        SetSubTabBadge(_chaoxingTabs, SubTabExam, cxPendingExam);
        SetSubTabBadge(_chaoxingTabs, SubTabCourse, cxCoursesWithPending);
        SetSubTabBadge(_chaoxingTabs, SubTabMaterials, 0);
        SetSubTabBadge(_chaoxingTabs, SubTabAnnouncement, cxUnreadAnn);

        var pgPending = _cache.Count(i =>
            i.Model.Source == TodoSource.Pigai && !i.IsEffectivelyCompleted);
        var pgCompleted = _cache.Count(i =>
            i.Model.Source == TodoSource.Pigai && i.IsEffectivelyCompleted);
        SetSubTabBadge(_pigaiTabs, SubTabPending, pgPending);
        SetSubTabBadge(_pigaiTabs, SubTabCompleted, pgCompleted);

        OnPropertyChanged(nameof(ShowMarkAllReadButton));
        NotifyAnnouncementFilterProperties();
    }

    private static void SetSubTabBadge(List<PlatformSubTab> tabs, string key, int count)
    {
        var tab = tabs.FirstOrDefault(t => t.Key == key);
        if (tab is not null)
            tab.BadgeText = count > 0 ? (count > 99 ? "99+" : count.ToString()) : string.Empty;
    }

    private void NotifyPlatformViewProperties()
    {
        OnPropertyChanged(nameof(IsPlatformView));
        OnPropertyChanged(nameof(ShowPlatformTabs));
        OnPropertyChanged(nameof(ShowEmbeddedYktPpt));
        OnPropertyChanged(nameof(ShowEmbeddedChaoxingMaterials));
        OnPropertyChanged(nameof(ShowMarkAllReadButton));
        OnPropertyChanged(nameof(ShowHideDoneToggle));
        OnPropertyChanged(nameof(ShowListLayoutControls));
        OnPropertyChanged(nameof(ShowQuickFilterChips));
        OnPropertyChanged(nameof(ShowAnnouncementFilters));
        OnPropertyChanged(nameof(ShowDesktopFilterBar));
        OnPropertyChanged(nameof(ShowQuickAddBar));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(ListTitle));
        OnPropertyChanged(nameof(ListSubtitle));
        OnPropertyChanged(nameof(ListGroupButtonText));
        OnPropertyChanged(nameof(ActivePlatformSubTabKey));
        OnPropertyChanged(nameof(IsChaoxingCourseSubView));
        NotifyAnnouncementFilterProperties();
    }

    private void EnsureYktPptEmbeddedLoaded()
    {
        YktPpt.BindApi(_api);
        if (_api is not null && !YktPpt.HasCourses && !YktPpt.IsLoadingCourses)
            _ = YktPpt.LoadCoursesAsync();
    }

    private string BuildPlatformSubtitle()
    {
        var count = List.Count;
        var groupSuffix = ShowListLayoutControls && ListGroupModeIndex == 2
            ? " · 按课程分组"
            : string.Empty;
        var annSuffix = _announcementCategoryFilter != AnnouncementClassifier.KeyAll
            ? $" · {AnnouncementClassifier.KeyToLabel(_announcementCategoryFilter)}"
            : string.Empty;
        if (AnnouncementUnreadOnly) annSuffix += " · 仅未读";
        if (AnnouncementGroupModeIndex == 1) annSuffix += " · 按科目分组";
        else if (AnnouncementGroupModeIndex == 2) annSuffix += " · 按分类分组";

        return (SelectedNav?.Key, ActivePlatformSubTabKey) switch
        {
            (NavKeyYkt, SubTabHomework) => $"{count} 项作业{groupSuffix}",
            (NavKeyYkt, SubTabAnnouncement) => $"{count} 条公告 · 未读 {List.Items.Count(i => !i.IsDone)} 条{annSuffix}",
            (NavKeyYkt, SubTabPpt) => "历史课堂 PPT 与独立课件",
            (NavKeyChaoxing, SubTabHomework) => $"{count} 项作业与互动{groupSuffix}",
            (NavKeyChaoxing, SubTabExam) => $"{count} 场在线考试{groupSuffix}",
            (NavKeyChaoxing, SubTabCourse) => BuildChaoxingCourseSubtitle(),
            (NavKeyChaoxing, SubTabMaterials) => "课程资料目录浏览与带鉴权下载",
            (NavKeyChaoxing, SubTabAnnouncement) => $"{count} 条公告 · 未读 {List.Items.Count(i => !i.IsDone)} 条{annSuffix}",
            (NavKeyPigai, SubTabPending) => $"{count} 篇待完成作文",
            (NavKeyPigai, SubTabCompleted) => $"{count} 篇已完成作文",
            _ => $"{count} 项",
        };
    }

    private string BuildChaoxingCourseSubtitle()
    {
        var withPending = List.CoursesWithPending;
        var points = List.Courses.Sum(c => c.PendingTaskPoints);
        var head = $"{List.CourseCount} 门课程";
        return withPending == 0
            ? $"{head} · 任务点已全部完成"
            : $"{head} · {withPending} 门有未完成任务点 · 合计 {points} 个";
    }

    private string BuildPlatformEmptyMessage(bool noYkt)
    {
        var noChaoxing = string.IsNullOrWhiteSpace(_chaoxingCookie);
        var noPigai = string.IsNullOrWhiteSpace(_pigaiCookie);

        return (SelectedNav?.Key, ActivePlatformSubTabKey) switch
        {
            (NavKeyYkt, SubTabHomework) => noYkt
                ? "还没有登录雨课堂。到 设置 → 账号 扫码登录后，这里会显示雨课堂作业。"
                : "雨课堂暂无作业。",
            (NavKeyYkt, SubTabAnnouncement) => noYkt
                ? "还没有登录雨课堂。到 设置 → 账号 扫码登录后，这里会显示课程公告。"
                : (_announcementCategoryFilter != AnnouncementClassifier.KeyAll || AnnouncementUnreadOnly
                    ? "当前筛选条件下暂无雨课堂公告。"
                    : "雨课堂暂无课程公告。"),
            (NavKeyChaoxing, SubTabHomework) => noChaoxing
                ? "还没有登录学习通。到 设置 → 账号 登录后，这里会显示作业、分组任务与主题讨论。"
                : "学习通暂无作业或互动任务。",
            (NavKeyChaoxing, SubTabExam) => noChaoxing
                ? "还没有登录学习通。到 设置 → 账号 登录后，这里会显示在线考试安排。"
                : "学习通暂无在线考试。",
            (NavKeyChaoxing, SubTabCourse) => noChaoxing
                ? "还没有登录学习通。到 设置 → 账号 登录后，这里会显示各门课的未完成任务点。"
                : "没有读到学习通课程，请点击左下角刷新或确认账号登录状态。",
            (NavKeyChaoxing, SubTabAnnouncement) => noChaoxing
                ? "还没有登录学习通。到 设置 → 账号 登录后，这里会显示课程通知与公告。"
                : (_announcementCategoryFilter != AnnouncementClassifier.KeyAll || AnnouncementUnreadOnly
                    ? "当前筛选条件下暂无学习通公告。"
                    : "学习通暂无课程公告。"),
            (NavKeyPigai, SubTabPending) => noPigai
                ? "还没有登录批改网。到 设置 → 账号 登录后，这里会显示待完成作文。"
                : "批改网暂无待完成作文，轻松一下。",
            (NavKeyPigai, SubTabCompleted) => noPigai
                ? "还没有登录批改网。到 设置 → 账号 登录后即可同步作文任务。"
                : "还没有已完成的批改网作文。",
            _ => "这里没有待办事项。",
        };
    }

    /// <summary>供离线自检在构造模拟缓存后刷新导航与平台小项角标。</summary>
    internal void RefreshNavStateForCheck() => RefreshNavState();
}
