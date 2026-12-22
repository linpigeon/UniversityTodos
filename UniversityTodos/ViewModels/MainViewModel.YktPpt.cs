using System;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using UniversityTodos.Services;

namespace UniversityTodos.ViewModels;

public partial class MainViewModel
{
    public YktPptViewModel YktPpt { get; } = new();

    /// <summary>是否显示雨课堂历史课堂 PPT 页（整页覆盖，桌面与移动端共用）。</summary>
    [ObservableProperty]
    private bool _yktPptOpen;

    private NavItem? _navBeforeYktPpt;

    partial void OnYktPptOpenChanged(bool value) => OnPropertyChanged(nameof(ShowTodoPane));

    private void InitYktPpt()
    {
        YktPpt.AuthExpiredDetected += ex =>
        {
            AuthWarning = FormatYktAuthFailureWarning(ex.ErrorCode);
            LoginStatusText = ex.ErrorCode == 401000 ? "会话已失效" : "登录已过期";
        };
    }

    /// <summary>打开雨课堂历史课堂 PPT 页，若已登录则自动拉取课程列表。</summary>
    public void OpenYktPpt()
    {
        ExitSearchForNavigation();
        var nav = NavItems.FirstOrDefault(item => item.Key == "ykt-ppt");
        if (nav is not null && !ReferenceEquals(SelectedNav, nav))
            SelectedNav = nav;

        SettingsOpen = false;
        TimetableOpen = false;
        ElectricityOpen = false;
        ExamInfoOpen = false;
        JwImportOpen = false;
        DrawerOpen = false;
        YktPptOpen = true;

        YktPpt.BindApi(_api);
        if (_api is not null && !YktPpt.HasCourses && !YktPpt.IsLoadingCourses)
            _ = YktPpt.LoadCoursesAsync();
    }

    /// <summary>关闭雨课堂历史课堂 PPT 页，返回打开它之前的导航项。</summary>
    public void CloseYktPpt()
    {
        YktPpt.CancelExport();
        var restore = _navBeforeYktPpt;
        _navBeforeYktPpt = null;
        if (restore is not null && !ReferenceEquals(restore, SelectedNav))
            SelectedNav = restore;
        else if (SelectedNav?.Key == "ykt-ppt")
            SelectedNav = NavItems[0];

        YktPptOpen = false;
        OnNavChanged();
    }

    /// <summary>刷新雨课堂历史课堂 PPT 的课程与课堂列表。</summary>
    public Task RefreshYktPptCoursesAsync()
    {
        YktPpt.BindApi(_api);
        return YktPpt.LoadCoursesAsync(forceRefresh: true);
    }

    /// <summary>在应用内免登打开当前选中的历史课堂回放页或课程日志页。</summary>
    public void OpenCurrentYktLessonInWeb()
    {
        var lesson = YktPpt.SelectedLesson?.Model;
        if (lesson is null) return;

        var baseUrl = _session?.BaseUrl ?? AppSettings.Current.YktBaseUrl;
        var url = lesson.IsCoursewareCard
            ? YktUrls.CourseLog(lesson.ClassroomId, lesson.UniversityId, baseUrl)
            : YktUrls.LessonReplay(lesson.ClassroomId, lesson.LessonId, lesson.ActivityId, baseUrl);
        OpenPortalSite(url, $"{lesson.CourseName} · {lesson.Title}", syncYktSession: true);
    }
}
