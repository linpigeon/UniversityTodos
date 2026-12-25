using System;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using UniversityTodos.Services;

namespace UniversityTodos.ViewModels;

public partial class MainViewModel
{
    public YktPptViewModel YktPpt { get; } = new();

    /// <summary>保留属性供外壳兼容；历史课堂课件现已内嵌在「雨课堂 → 课堂课件」小项中。</summary>
    [ObservableProperty]
    private bool _yktPptOpen;

    partial void OnYktPptOpenChanged(bool value) => OnPropertyChanged(nameof(ShowTodoPane));

    private void InitYktPpt()
    {
        YktPpt.AuthExpiredDetected += ex =>
        {
            AuthWarning = FormatYktAuthFailureWarning(ex.ErrorCode);
            LoginStatusText = ex.ErrorCode == 401000 ? "会话已失效" : "登录已过期";
        };
    }

    /// <summary>打开雨课堂历史课堂 PPT：直接切到「雨课堂 → 课堂课件」标签并自动拉取课程列表。</summary>
    public void OpenYktPpt()
    {
        DrawerOpen = false;
        NavigateToPlatform(NavKeyYkt, SubTabPpt);
    }

    /// <summary>关闭雨课堂历史课堂 PPT：若当前停留在「雨课堂 → 课堂课件」，切回雨课堂作业列表。</summary>
    public void CloseYktPpt()
    {
        YktPpt.CancelExport();
        YktPptOpen = false;
        if (SelectedNav?.Key == NavKeyYkt && _yktSubTab == SubTabPpt)
            SelectPlatformSubTab(SubTabHomework);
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
