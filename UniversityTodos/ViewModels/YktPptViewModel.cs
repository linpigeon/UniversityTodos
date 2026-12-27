using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using UniversityTodos.Models;
using UniversityTodos.Services;

namespace UniversityTodos.ViewModels;

public sealed class YktPptCourseOption
{
    public required YktCourse RawCourse { get; init; }
    public long ClassroomId => RawCourse.ClassroomId;
    public string CourseName { get; init; } = string.Empty;
    public string ClassName { get; init; } = string.Empty;
    public bool IsArchived { get; init; }

    public string DisplayName
    {
        get
        {
            var title = string.IsNullOrWhiteSpace(CourseName) ? ClassName : CourseName;
            var suffix = !string.IsNullOrWhiteSpace(CourseName) && !string.IsNullOrWhiteSpace(ClassName)
                         && !string.Equals(CourseName, ClassName, StringComparison.OrdinalIgnoreCase)
                ? $"（{ClassName}）"
                : string.Empty;
            var archived = IsArchived ? " [已归档]" : string.Empty;
            return $"{title}{suffix}{archived}";
        }
    }

    public override string ToString() => DisplayName;
}

public sealed partial class YktPptLessonOption : ObservableObject
{
    public required YktPptLessonItem Model { get; init; }
    public string Title => Model.Title;
    public string DateText => Model.DateText;
    public string ShortDateText => Model.ShortDateText;
    public string KindLabel => Model.KindLabel;
    public bool IsCoursewareCard => Model.IsCoursewareCard;

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private bool _isChecked;
}

public sealed partial class YktPptPresentationOption : ObservableObject
{
    public required YktPresentation Model { get; init; }
    public string Title => string.IsNullOrWhiteSpace(Model.Title) ? "课堂课件" : Model.Title;
    public string SlideCountText => $"{Model.SlideCount} 页";

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private bool _isChecked;
}

public sealed partial class YktPptSlideChip : ObservableObject
{
    public int PageNumber { get; init; }
    public string Label => PageNumber.ToString();

    [ObservableProperty]
    private bool _isCurrent;
}

/// <summary>
/// 雨课堂历史课堂 PPT 浏览与导出 ViewModel（桌面端与 Android 端共用）。
/// <para>
/// 业务状态与网络加载完全由 <see cref="IYktApi"/> 驱动，不直接持有窗口或平台文件对话框，
/// 便于离线自检通过假实现验证完整交互状态机。
/// </para>
/// </summary>
public sealed partial class YktPptViewModel : ViewModelBase, IDisposable
{
    private const int MaxCachedSlides = 16;

    private IYktApi? _api;
    private readonly List<YktPptLessonItem> _allLessons = [];
    private readonly HashSet<string> _checkedLessonKeys = new(StringComparer.Ordinal);
    private readonly Dictionary<string, byte[]> _slideByteCache = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _slideCacheLru = new();

    private CancellationTokenSource? _coursesCts;
    private CancellationTokenSource? _lessonsCts;
    private CancellationTokenSource? _presentationsCts;
    private CancellationTokenSource? _slideCts;
    private CancellationTokenSource? _exportCts;
    private bool _suppressCourseSelection;

    public ObservableCollection<YktPptCourseOption> Courses { get; } = [];
    public ObservableCollection<YktPptLessonOption> Lessons { get; } = [];
    public ObservableCollection<YktPptPresentationOption> Presentations { get; } = [];
    public ObservableCollection<YktPptSlideChip> SlideChips { get; } = [];

    /// <summary>是否已登录雨课堂（无会话时显示登录引导卡片）。</summary>
    [ObservableProperty]
    private bool _hasYktAccount;

    /// <summary>是否一并加载已归档课程。</summary>
    [ObservableProperty]
    private bool _includeArchivedCourses;

    [ObservableProperty]
    private YktPptCourseOption? _selectedCourse;

    [ObservableProperty]
    private YktPptLessonOption? _selectedLesson;

    [ObservableProperty]
    private YktPptPresentationOption? _selectedPresentation;

    [ObservableProperty]
    private string _lessonSearchText = string.Empty;

    /// <summary>0=全部，1=仅历史课堂，2=仅独立课件。</summary>
    [ObservableProperty]
    private int _lessonFilterIndex;

    [ObservableProperty]
    private bool _isLoadingCourses;

    [ObservableProperty]
    private bool _isLoadingLessons;

    [ObservableProperty]
    private bool _isLoadingPresentations;

    [ObservableProperty]
    private bool _isLoadingSlide;

    [ObservableProperty]
    private bool _isExporting;

    [ObservableProperty]
    private double _exportProgressPercent;

    [ObservableProperty]
    private string _exportProgressText = string.Empty;

    [ObservableProperty]
    private string _statusMessage = "选择课程即可查看历史课堂与课件 PPT。";

    [ObservableProperty]
    private string _presentationNotice = string.Empty;

    [ObservableProperty]
    private string _slideErrorText = string.Empty;

    [ObservableProperty]
    private int _currentSlideIndex;

    [ObservableProperty]
    private Bitmap? _currentSlideBitmap;

    public bool IsBusy => IsLoadingCourses || IsLoadingLessons || IsLoadingPresentations;
    public bool HasCourses => Courses.Count > 0;
    public bool HasLessons => Lessons.Count > 0;
    public bool ShowEmptyLessons => HasYktAccount && SelectedCourse is not null && !IsLoadingLessons && Lessons.Count == 0;
    public bool HasMultiplePresentations => Presentations.Count > 1;
    public bool HasPresentation => SelectedPresentation is { Model.SlideCount: > 0 };
    public bool HasSelectedLesson => SelectedLesson is not null;
    public bool HasPresentationNotice => !string.IsNullOrWhiteSpace(PresentationNotice);
    public bool HasSlideError => !string.IsNullOrWhiteSpace(SlideErrorText);
    public bool CanExport => HasPresentation && !IsExporting && !IsLoadingPresentations;
    public bool CanOpenInWeb => SelectedLesson is not null;

    public int CheckedLessonCount => _checkedLessonKeys.Count;
    public bool HasCheckedLessons => _checkedLessonKeys.Count > 0;
    public bool CanBatchExport => HasCheckedLessons && !IsExporting && !IsLoadingCourses && !IsLoadingLessons;

    public string SelectAllVisibleButtonText =>
        Lessons.Count > 0 && Lessons.All(l => l.IsChecked) ? "取消全选" : "全选";

    public string BatchSummaryText => HasCheckedLessons
        ? $"已勾选 {CheckedLessonCount} 节课堂/课件，可一键合并或逐课批量导出"
        : string.Empty;

    public string SuggestedBatchFileNameBase
    {
        get
        {
            var course = !string.IsNullOrWhiteSpace(SelectedCourse?.CourseName)
                ? SelectedCourse!.CourseName
                : (!string.IsNullOrWhiteSpace(SelectedCourse?.ClassName) ? SelectedCourse!.ClassName : "雨课堂");
            return SanitizeFileName($"{course}-合集({Math.Max(1, CheckedLessonCount)}课)");
        }
    }

    public int TotalSlides => SelectedPresentation?.Model.SlideCount ?? 0;
    public bool CanGoPrev => HasPresentation && CurrentSlideIndex > 0;
    public bool CanGoNext => HasPresentation && CurrentSlideIndex + 1 < TotalSlides;

    public string SlideCounterText => HasPresentation
        ? $"第 {CurrentSlideIndex + 1} / {TotalSlides} 页"
        : "未选择 PPT";

    public string CourseCountBadge => Courses.Count > 0 ? $"{Courses.Count} 门课" : string.Empty;
    public string LessonCountBadge => _allLessons.Count > 0 ? $"{Lessons.Count} / {_allLessons.Count} 条" : string.Empty;

    public string CurrentPresentationTitle => SelectedPresentation is not null
        ? $"{SelectedLesson?.Title} · {SelectedPresentation.Title}"
        : SelectedLesson?.Title ?? "请先从列表选择一节历史课堂";

    public string SuggestedFileNameBase
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(SelectedCourse?.CourseName))
                parts.Add(SelectedCourse!.CourseName);
            if (!string.IsNullOrWhiteSpace(SelectedLesson?.Title))
                parts.Add(SelectedLesson!.Title);
            if (SelectedPresentation is { } p
                && !string.IsNullOrWhiteSpace(p.Title)
                && !string.Equals(p.Title, SelectedLesson?.Title, StringComparison.OrdinalIgnoreCase))
            {
                parts.Add(p.Title);
            }
            var joined = parts.Count > 0 ? string.Join("-", parts) : "雨课堂课件";
            return SanitizeFileName(joined);
        }
    }

    public event Action<YktAuthExpiredException>? AuthExpiredDetected;

    partial void OnIsLoadingCoursesChanged(bool value)
    {
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(CanBatchExport));
    }
    partial void OnIsLoadingLessonsChanged(bool value)
    {
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(ShowEmptyLessons));
        OnPropertyChanged(nameof(CanBatchExport));
    }
    partial void OnIsLoadingPresentationsChanged(bool value)
    {
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(CanExport));
    }
    partial void OnIsExportingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanExport));
        OnPropertyChanged(nameof(CanBatchExport));
    }
    partial void OnPresentationNoticeChanged(string value) => OnPropertyChanged(nameof(HasPresentationNotice));
    partial void OnSlideErrorTextChanged(string value) => OnPropertyChanged(nameof(HasSlideError));
    partial void OnHasYktAccountChanged(bool value) => OnPropertyChanged(nameof(ShowEmptyLessons));

    partial void OnLessonSearchTextChanged(string value) => ApplyLessonFilter();
    partial void OnLessonFilterIndexChanged(int value) => ApplyLessonFilter();

    partial void OnSelectedCourseChanged(YktPptCourseOption? value)
    {
        OnPropertyChanged(nameof(ShowEmptyLessons));
        if (_suppressCourseSelection) return;
        _ = LoadLessonsForCourseAsync(value);
    }

    partial void OnCurrentSlideIndexChanged(int value)
    {
        UpdateSlideChipHighlight();
        OnPropertyChanged(nameof(CanGoPrev));
        OnPropertyChanged(nameof(CanGoNext));
        OnPropertyChanged(nameof(SlideCounterText));
    }

    /// <summary>同步雨课堂 API 引用。切换账号或登出时自动清理旧课程与缓存。</summary>
    public void BindApi(IYktApi? api)
    {
        var changed = !ReferenceEquals(_api, api);
        _api = api;
        HasYktAccount = api is not null;

        if (!changed) return;

        CancelPendingLoads();
        ClearAllData();
        StatusMessage = api is null
            ? "尚未登录雨课堂，请先在「设置 → 账号」完成登录后再获取历史课堂 PPT。"
            : "点击「刷新课程」即可拉取历史课堂与课件列表。";
    }

    /// <summary>加载雨课堂课程列表（可选附带已归档课程）。</summary>
    public async Task LoadCoursesAsync(bool forceRefresh = false)
    {
        var api = _api;
        HasYktAccount = api is not null;
        if (api is null)
        {
            StatusMessage = "尚未登录雨课堂，请先登录后获取历史课堂 PPT。";
            return;
        }

        if (!forceRefresh && Courses.Count > 0)
            return;

        CancelCts(ref _coursesCts);
        var cts = new CancellationTokenSource();
        _coursesCts = cts;

        IsLoadingCourses = true;
        StatusMessage = "正在拉取雨课堂课程列表…";
        try
        {
            var active = await api.GetCoursesAsync(cts.Token).ConfigureAwait(true);
            IReadOnlyList<YktCourse> archived = [];
            if (IncludeArchivedCourses)
            {
                try
                {
                    archived = await api.GetArchivedCoursesAsync(cts.Token).ConfigureAwait(true);
                }
                catch (YktAuthExpiredException)
                {
                    throw;
                }
                catch (Exception)
                {
                    // 已归档课程接口异常不阻断在修课程展示。
                }
            }

            cts.Token.ThrowIfCancellationRequested();

            var merged = new List<YktPptCourseOption>();
            var seen = new HashSet<long>();
            void AddRange(IReadOnlyList<YktCourse> src, bool isArchived)
            {
                foreach (var c in src)
                {
                    if (c.ClassroomId <= 0 || !seen.Add(c.ClassroomId)) continue;
                    merged.Add(new YktPptCourseOption
                    {
                        RawCourse = c,
                        CourseName = (c.Course?.Name ?? string.Empty).Trim(),
                        ClassName = (c.Name ?? string.Empty).Trim(),
                        IsArchived = isArchived,
                    });
                }
            }

            AddRange(active, isArchived: false);
            AddRange(archived, isArchived: true);

            var prevId = SelectedCourse?.ClassroomId;
            _suppressCourseSelection = true;
            try
            {
                Courses.Clear();
                foreach (var opt in merged) Courses.Add(opt);
                OnPropertyChanged(nameof(HasCourses));
                OnPropertyChanged(nameof(CourseCountBadge));

                var next = merged.FirstOrDefault(c => c.ClassroomId == prevId) ?? merged.FirstOrDefault();
                SelectedCourse = next;
            }
            finally
            {
                _suppressCourseSelection = false;
            }

            if (SelectedCourse is null)
            {
                ClearLessonsAndPreview();
                StatusMessage = "当前雨课堂账号下没有读取到课程。";
                return;
            }

            StatusMessage = $"已加载 {Courses.Count} 门课程，正在读取「{SelectedCourse.DisplayName}」的历史课堂…";
            await LoadLessonsForCourseAsync(SelectedCourse).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // 被新请求替代，无需报错。
        }
        catch (YktAuthExpiredException ex)
        {
            StatusMessage = ex.Message;
            AuthExpiredDetected?.Invoke(ex);
        }
        catch (Exception ex)
        {
            StatusMessage = $"课程列表读取失败：{ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_coursesCts, cts))
            {
                IsLoadingCourses = false;
                _coursesCts = null;
            }
            cts.Dispose();
        }
    }

    /// <summary>加载指定课程的历史课堂与独立课件卡片。</summary>
    public async Task LoadLessonsForCourseAsync(YktPptCourseOption? course)
    {
        CancelCts(ref _lessonsCts);
        CancelCts(ref _presentationsCts);
        CancelCts(ref _slideCts);
        ClearLessonsAndPreview();

        var api = _api;
        if (api is null || course is null) return;

        var cts = new CancellationTokenSource();
        _lessonsCts = cts;
        IsLoadingLessons = true;
        StatusMessage = $"正在获取「{course.DisplayName}」的历史课堂记录…";

        try
        {
            var items = await api.GetPptLessonsAsync(course.RawCourse, cts.Token).ConfigureAwait(true);
            cts.Token.ThrowIfCancellationRequested();

            _allLessons.Clear();
            _allLessons.AddRange(items);
            ApplyLessonFilter();

            if (_allLessons.Count == 0)
            {
                StatusMessage = $"「{course.DisplayName}」暂无历史课堂或 PPT 课件记录。";
            }
            else
            {
                var classCount = _allLessons.Count(i => !i.IsCoursewareCard);
                var cardCount = _allLessons.Count - classCount;
                StatusMessage = cardCount > 0
                    ? $"共找到 {classCount} 节历史课堂、{cardCount} 份独立课件，点击任一条目即可预览或导出。"
                    : $"共找到 {classCount} 节历史课堂，点击任一条目即可预览或导出 PPT。";
            }
        }
        catch (OperationCanceledException)
        {
            // 已切换课程。
        }
        catch (YktAuthExpiredException ex)
        {
            StatusMessage = ex.Message;
            AuthExpiredDetected?.Invoke(ex);
        }
        catch (Exception ex)
        {
            StatusMessage = $"读取历史课堂失败：{ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_lessonsCts, cts))
            {
                IsLoadingLessons = false;
                _lessonsCts = null;
            }
            cts.Dispose();
        }
    }

    /// <summary>选中一节历史课堂或课件卡片，加载其全部 PPT 列表与首页预览。</summary>
    public async Task SelectLessonAsync(YktPptLessonOption? lesson)
    {
        CancelCts(ref _presentationsCts);
        CancelCts(ref _slideCts);

        foreach (var item in Lessons)
            item.IsSelected = ReferenceEquals(item, lesson);

        SelectedLesson = lesson;
        OnPropertyChanged(nameof(HasSelectedLesson));
        OnPropertyChanged(nameof(CanOpenInWeb));
        OnPropertyChanged(nameof(CurrentPresentationTitle));
        ClearPreviewOnly();

        var api = _api;
        if (api is null || lesson is null) return;

        var cts = new CancellationTokenSource();
        _presentationsCts = cts;
        IsLoadingPresentations = true;
        StatusMessage = $"正在提取「{lesson.Title}」的 PPT 幻灯片…";

        try
        {
            var list = await api.GetLessonPresentationsAsync(lesson.Model, cts.Token).ConfigureAwait(true);
            cts.Token.ThrowIfCancellationRequested();

            Presentations.Clear();
            foreach (var p in list)
                Presentations.Add(new YktPptPresentationOption { Model = p });

            OnPropertyChanged(nameof(HasMultiplePresentations));

            if (Presentations.Count == 0)
            {
                StatusMessage = $"「{lesson.Title}」没有检测到可导出的 PPT 页面（可能该节课未放映课件）。";
                return;
            }

            await SelectPresentationAsync(Presentations[0]).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // 已切换到其它课堂。
        }
        catch (YktAuthExpiredException ex)
        {
            StatusMessage = ex.Message;
            AuthExpiredDetected?.Invoke(ex);
        }
        catch (Exception ex)
        {
            StatusMessage = $"PPT 提取失败：{ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_presentationsCts, cts))
            {
                IsLoadingPresentations = false;
                _presentationsCts = null;
            }
            cts.Dispose();
        }
    }

    /// <summary>切换当前课堂内的某一份 PPT，并自动加载第 1 页预览。</summary>
    public async Task SelectPresentationAsync(YktPptPresentationOption? presentation)
    {
        CancelCts(ref _slideCts);
        foreach (var p in Presentations)
            p.IsSelected = ReferenceEquals(p, presentation);

        SelectedPresentation = presentation;
        SlideChips.Clear();
        ReplaceSlideBitmap(null);
        SlideErrorText = string.Empty;
        PresentationNotice = presentation?.Model.SourceNote ?? string.Empty;

        if (presentation is not null)
        {
            foreach (var s in presentation.Model.Slides)
                SlideChips.Add(new YktPptSlideChip { PageNumber = s.PageNumber });
        }

        CurrentSlideIndex = 0;
        OnPropertyChanged(nameof(HasPresentation));
        OnPropertyChanged(nameof(CanExport));
        OnPropertyChanged(nameof(TotalSlides));
        OnPropertyChanged(nameof(CanGoPrev));
        OnPropertyChanged(nameof(CanGoNext));
        OnPropertyChanged(nameof(SlideCounterText));
        OnPropertyChanged(nameof(CurrentPresentationTitle));

        if (presentation is { Model.SlideCount: > 0 })
        {
            StatusMessage = $"已提取「{presentation.Title}」共 {presentation.Model.SlideCount} 页。";
            await LoadSlidePreviewAsync(0).ConfigureAwait(true);
        }
    }

    public Task PrevSlideAsync() => CanGoPrev ? LoadSlidePreviewAsync(CurrentSlideIndex - 1) : Task.CompletedTask;

    public Task NextSlideAsync() => CanGoNext ? LoadSlidePreviewAsync(CurrentSlideIndex + 1) : Task.CompletedTask;

    public Task GoToSlidePageAsync(int pageNumber)
    {
        var idx = pageNumber - 1;
        if (idx < 0 || idx >= TotalSlides) return Task.CompletedTask;
        return LoadSlidePreviewAsync(idx);
    }

    /// <summary>加载指定 0 基索引的幻灯片预览图。</summary>
    public async Task LoadSlidePreviewAsync(int index, bool decodeBitmap = true)
    {
        var presentation = SelectedPresentation?.Model;
        var api = _api;
        if (presentation is null || api is null || index < 0 || index >= presentation.Slides.Count)
            return;

        CancelCts(ref _slideCts);
        var cts = new CancellationTokenSource();
        _slideCts = cts;

        CurrentSlideIndex = index;
        SlideErrorText = string.Empty;
        IsLoadingSlide = true;

        var slide = presentation.Slides[index];
        try
        {
            var bytes = await GetSlideBytesAsync(api, slide.ImageUrl, cts.Token).ConfigureAwait(true);
            cts.Token.ThrowIfCancellationRequested();

            if (decodeBitmap)
            {
                using var ms = new MemoryStream(bytes, writable: false);
                var bmp = new Bitmap(ms);
                ReplaceSlideBitmap(bmp);
            }
        }
        catch (OperationCanceledException)
        {
            // 用户快速翻页。
        }
        catch (Exception ex)
        {
            ReplaceSlideBitmap(null);
            SlideErrorText = $"第 {slide.PageNumber} 页预览加载失败：{ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_slideCts, cts))
            {
                IsLoadingSlide = false;
                _slideCts = null;
            }
            cts.Dispose();
        }
    }

    /// <summary>同步单条课堂的勾选状态。</summary>
    public void SetLessonChecked(YktPptLessonOption option, bool isChecked)
    {
        ArgumentNullException.ThrowIfNull(option);
        var key = LessonKeyOf(option.Model);
        if (isChecked) _checkedLessonKeys.Add(key);
        else _checkedLessonKeys.Remove(key);
        option.IsChecked = isChecked;
        NotifyBatchSelectionChanged();
    }

    /// <summary>一键全选或取消全选当前筛选列表中的所有课堂。</summary>
    public void ToggleCheckAllVisibleLessons()
    {
        if (Lessons.Count == 0) return;
        var shouldCheck = !Lessons.All(l => l.IsChecked);
        foreach (var opt in Lessons)
        {
            opt.IsChecked = shouldCheck;
            var key = LessonKeyOf(opt.Model);
            if (shouldCheck) _checkedLessonKeys.Add(key);
            else _checkedLessonKeys.Remove(key);
        }
        NotifyBatchSelectionChanged();
    }

    /// <summary>清空全部勾选的课堂。</summary>
    public void ClearCheckedLessons()
    {
        _checkedLessonKeys.Clear();
        foreach (var opt in Lessons) opt.IsChecked = false;
        NotifyBatchSelectionChanged();
    }

    /// <summary>
    /// 下载当前 PPT 全部页面并合成为标准单文件 <c>.pptx</c> 写入 <paramref name="output"/>。
    /// </summary>
    public async Task<(bool Success, int PageCount, string Message)> ExportCurrentPptxAsync(
        Stream output,
        Func<byte[], byte[]?>? pngConverter = null,
        CancellationToken externalCt = default)
    {
        var presentation = SelectedPresentation?.Model;
        var api = _api;
        if (api is null || presentation is null || presentation.Slides.Count == 0)
            return (false, 0, "当前没有可导出的 PPT 页面。");

        if (IsExporting)
            return (false, 0, "正在导出中，请稍候…");

        CancelCts(ref _exportCts);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        _exportCts = linkedCts;
        var ct = linkedCts.Token;

        IsExporting = true;
        ExportProgressPercent = 0;
        ExportProgressText = $"准备下载 {presentation.Slides.Count} 页幻灯片…";
        try
        {
            var total = presentation.Slides.Count;
            var buffers = new List<byte[]>(total);
            for (var i = 0; i < total; i++)
            {
                ct.ThrowIfCancellationRequested();
                ExportProgressText = $"正在下载幻灯片 {i + 1} / {total}…";
                ExportProgressPercent = Math.Round((double)i / total * 90.0, 1);

                var bytes = await GetSlideBytesAsync(api, presentation.Slides[i].ImageUrl, ct).ConfigureAwait(true);
                buffers.Add(bytes);
            }

            ExportProgressText = "正在合成 PPTX 文件…";
            ExportProgressPercent = 95;

            var docTitle = SuggestedFileNameBase;
            var written = await Task.Run(
                () => SimplePptxBuilder.WritePptx(buffers, output, docTitle, pngConverter),
                ct).ConfigureAwait(true);

            ExportProgressPercent = 100;
            var msg = $"已成功导出 PPTX（共 {written} 页）。";
            StatusMessage = msg;
            return (true, written, msg);
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "已取消 PPTX 导出。";
            return (false, 0, "已取消 PPTX 导出。");
        }
        catch (Exception ex)
        {
            var msg = $"PPTX 导出失败：{ex.Message}";
            StatusMessage = msg;
            return (false, 0, msg);
        }
        finally
        {
            if (ReferenceEquals(_exportCts, linkedCts))
                _exportCts = null;
            IsExporting = false;
            ExportProgressText = string.Empty;
            ExportProgressPercent = 0;
        }
    }

    /// <summary>
    /// 将已勾选的多节历史课堂/课件按上课时间顺序批量合并为一个 <c>.pptx</c> 文件。
    /// </summary>
    public Task<(bool Success, int LessonCount, int PageCount, string Message)> ExportBatchMergedPptxAsync(
        Stream output,
        Func<byte[], byte[]?>? pngConverter = null,
        CancellationToken externalCt = default)
        => ExportBatchMergedCoreAsync(
            asPptx: true,
            output,
            rawRgbDecoder: null,
            pngConverter: pngConverter,
            externalCt: externalCt);

    /// <summary>
    /// 将已勾选的多节历史课堂/课件按上课时间顺序批量合并为一个 <c>.pdf</c> 文件。
    /// </summary>
    public Task<(bool Success, int LessonCount, int PageCount, string Message)> ExportBatchMergedPdfAsync(
        Stream output,
        Func<byte[], RawRgbImage?>? rawRgbDecoder = null,
        CancellationToken externalCt = default)
        => ExportBatchMergedCoreAsync(
            asPptx: false,
            output,
            rawRgbDecoder: rawRgbDecoder,
            pngConverter: null,
            externalCt: externalCt);

    /// <summary>
    /// 将已勾选的多节历史课堂/课件逐节导出为独立的 <c>.pptx</c> 或 <c>.pdf</c> 文件到指定目录。
    /// </summary>
    public async Task<(bool Success, int FileCount, int TotalPages, string Message)> ExportBatchSeparateFilesAsync(
        string targetFolder,
        bool asPptx,
        Func<byte[], RawRgbImage?>? rawRgbDecoder = null,
        Func<byte[], byte[]?>? pngConverter = null,
        CancellationToken externalCt = default)
    {
        var api = _api;
        var selected = GetCheckedLessonsChronological();
        if (api is null || selected.Count == 0)
            return (false, 0, 0, "请先勾选至少一节历史课堂或课件。");
        if (string.IsNullOrWhiteSpace(targetFolder))
            return (false, 0, 0, "未选择保存目录。");
        if (IsExporting)
            return (false, 0, 0, "正在导出中，请稍候…");

        var formatLabel = asPptx ? "PPTX" : "PDF";
        var ext = asPptx ? ".pptx" : ".pdf";

        CancelCts(ref _exportCts);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        _exportCts = linkedCts;
        var ct = linkedCts.Token;

        IsExporting = true;
        ExportProgressPercent = 0;
        try
        {
            var courseFolder = SanitizeFileName(
                !string.IsNullOrWhiteSpace(SelectedCourse?.CourseName)
                    ? $"{SelectedCourse!.CourseName}-雨课堂课件"
                    : "雨课堂历史课件");
            var outDir = Path.Combine(targetFolder, courseFolder);
            Directory.CreateDirectory(outDir);

            var fileCount = 0;
            var totalPages = 0;
            var skippedLessons = 0;
            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (var li = 0; li < selected.Count; li++)
            {
                ct.ThrowIfCancellationRequested();
                var lesson = selected[li];
                var basePct = (double)li / selected.Count * 100.0;
                var slicePct = 100.0 / selected.Count;
                ExportProgressText = $"批量导出 ({li + 1}/{selected.Count}) 正在读取「{lesson.Title}」…";
                ExportProgressPercent = Math.Round(basePct, 1);

                IReadOnlyList<YktPresentation> presentations;
                try
                {
                    presentations = await api.GetLessonPresentationsAsync(lesson, ct).ConfigureAwait(true);
                }
                catch (YktAuthExpiredException ex)
                {
                    AuthExpiredDetected?.Invoke(ex);
                    throw;
                }
                catch (YktApiException)
                {
                    skippedLessons++;
                    continue;
                }

                var validPres = presentations.Where(p => p.SlideCount > 0).ToList();
                if (validPres.Count == 0)
                {
                    skippedLessons++;
                    continue;
                }

                for (var pi = 0; pi < validPres.Count; pi++)
                {
                    ct.ThrowIfCancellationRequested();
                    var pres = validPres[pi];
                    var buffers = new List<byte[]>(pres.Slides.Count);
                    for (var si = 0; si < pres.Slides.Count; si++)
                    {
                        ct.ThrowIfCancellationRequested();
                        ExportProgressText =
                            $"批量导出 ({li + 1}/{selected.Count}) {lesson.Title} · 第 {si + 1}/{pres.Slides.Count} 页…";
                        var frac = (pi + (double)(si + 1) / pres.Slides.Count) / validPres.Count;
                        ExportProgressPercent = Math.Round(basePct + slicePct * frac * 0.9, 1);

                        var bytes = await GetSlideBytesAsync(api, pres.Slides[si].ImageUrl, ct).ConfigureAwait(true);
                        buffers.Add(bytes);
                    }

                    var rawName = validPres.Count > 1 && !string.IsNullOrWhiteSpace(pres.Title)
                        ? $"{li + 1:00}-{lesson.Title}-{pres.Title}"
                        : $"{li + 1:00}-{lesson.Title}";
                    var fileBase = SanitizeFileName(rawName);
                    var candidate = fileBase;
                    var dupIdx = 2;
                    while (!usedNames.Add(candidate))
                        candidate = $"{fileBase}_{dupIdx++}";

                    var filePath = Path.Combine(outDir, candidate + ext);
                    var written = await Task.Run(() =>
                    {
                        using var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None);
                        return asPptx
                            ? SimplePptxBuilder.WritePptx(buffers, fs, candidate, pngConverter)
                            : SimplePdfBuilder.WritePdf(buffers, fs, rawRgbDecoder);
                    }, ct).ConfigureAwait(true);

                    fileCount++;
                    totalPages += written;
                }
            }

            if (fileCount == 0)
            {
                var emptyMsg = $"所选 {selected.Count} 节课堂均未检测到可导出的幻灯片。";
                StatusMessage = emptyMsg;
                return (false, 0, 0, emptyMsg);
            }

            ExportProgressPercent = 100;
            var skipText = skippedLessons > 0 ? $"（跳过 {skippedLessons} 节无课件课堂）" : string.Empty;
            var msg = $"已批量导出 {fileCount} 份 {formatLabel}（共 {totalPages} 页）{skipText}：{outDir}";
            StatusMessage = msg;
            return (true, fileCount, totalPages, msg);
        }
        catch (OperationCanceledException)
        {
            StatusMessage = $"已取消批量导出 {formatLabel}。";
            return (false, 0, 0, $"已取消批量导出 {formatLabel}。");
        }
        catch (Exception ex)
        {
            var msg = $"批量导出 {formatLabel} 失败：{ex.Message}";
            StatusMessage = msg;
            return (false, 0, 0, msg);
        }
        finally
        {
            if (ReferenceEquals(_exportCts, linkedCts))
                _exportCts = null;
            IsExporting = false;
            ExportProgressText = string.Empty;
            ExportProgressPercent = 0;
        }
    }

    private async Task<(bool Success, int LessonCount, int PageCount, string Message)> ExportBatchMergedCoreAsync(
        bool asPptx,
        Stream output,
        Func<byte[], RawRgbImage?>? rawRgbDecoder,
        Func<byte[], byte[]?>? pngConverter,
        CancellationToken externalCt)
    {
        var api = _api;
        var selected = GetCheckedLessonsChronological();
        if (api is null || selected.Count == 0)
            return (false, 0, 0, "请先勾选至少一节历史课堂或课件。");
        if (IsExporting)
            return (false, 0, 0, "正在导出中，请稍候…");

        var formatLabel = asPptx ? "PPTX" : "PDF";
        CancelCts(ref _exportCts);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        _exportCts = linkedCts;
        var ct = linkedCts.Token;

        IsExporting = true;
        ExportProgressPercent = 0;
        try
        {
            var allSlideBuffers = new List<byte[]>();
            var includedLessons = 0;
            var skippedLessons = 0;

            for (var li = 0; li < selected.Count; li++)
            {
                ct.ThrowIfCancellationRequested();
                var lesson = selected[li];
                var basePct = (double)li / selected.Count * 88.0;
                var slicePct = 88.0 / selected.Count;
                ExportProgressText = $"批量合并 ({li + 1}/{selected.Count}) 正在读取「{lesson.Title}」…";
                ExportProgressPercent = Math.Round(basePct, 1);

                IReadOnlyList<YktPresentation> presentations;
                try
                {
                    presentations = await api.GetLessonPresentationsAsync(lesson, ct).ConfigureAwait(true);
                }
                catch (YktAuthExpiredException ex)
                {
                    AuthExpiredDetected?.Invoke(ex);
                    throw;
                }
                catch (YktApiException)
                {
                    skippedLessons++;
                    continue;
                }

                var slides = presentations.SelectMany(p => p.Slides).ToList();
                if (slides.Count == 0)
                {
                    skippedLessons++;
                    continue;
                }

                includedLessons++;
                for (var si = 0; si < slides.Count; si++)
                {
                    ct.ThrowIfCancellationRequested();
                    ExportProgressText =
                        $"批量合并 ({li + 1}/{selected.Count}) {lesson.Title} · 第 {si + 1}/{slides.Count} 页…";
                    ExportProgressPercent = Math.Round(basePct + slicePct * (si + 1) / slides.Count, 1);

                    var bytes = await GetSlideBytesAsync(api, slides[si].ImageUrl, ct).ConfigureAwait(true);
                    allSlideBuffers.Add(bytes);
                }
            }

            if (allSlideBuffers.Count == 0)
            {
                var emptyMsg = $"所选 {selected.Count} 节课堂均未检测到可合并的幻灯片。";
                StatusMessage = emptyMsg;
                return (false, 0, 0, emptyMsg);
            }

            ExportProgressText = $"正在合成合并后的 {formatLabel}（共 {allSlideBuffers.Count} 页）…";
            ExportProgressPercent = 94;

            var docTitle = SuggestedBatchFileNameBase;
            var written = await Task.Run(
                () => asPptx
                    ? SimplePptxBuilder.WritePptx(allSlideBuffers, output, docTitle, pngConverter)
                    : SimplePdfBuilder.WritePdf(allSlideBuffers, output, rawRgbDecoder),
                ct).ConfigureAwait(true);

            ExportProgressPercent = 100;
            var skipText = skippedLessons > 0 ? $"（跳过 {skippedLessons} 节无课件课堂）" : string.Empty;
            var msg = $"已合并 {includedLessons} 节课堂为 {formatLabel}（共 {written} 页）{skipText}。";
            StatusMessage = msg;
            return (true, includedLessons, written, msg);
        }
        catch (OperationCanceledException)
        {
            StatusMessage = $"已取消批量合并 {formatLabel}。";
            return (false, 0, 0, $"已取消批量合并 {formatLabel}。");
        }
        catch (Exception ex)
        {
            var msg = $"批量合并 {formatLabel} 失败：{ex.Message}";
            StatusMessage = msg;
            return (false, 0, 0, msg);
        }
        finally
        {
            if (ReferenceEquals(_exportCts, linkedCts))
                _exportCts = null;
            IsExporting = false;
            ExportProgressText = string.Empty;
            ExportProgressPercent = 0;
        }
    }

    private List<YktPptLessonItem> GetCheckedLessonsChronological() =>
        _allLessons
            .Where(i => _checkedLessonKeys.Contains(LessonKeyOf(i)))
            .OrderBy(i => i.CreatedAt ?? DateTimeOffset.MaxValue)
            .ThenBy(i => i.ActivityId)
            .ToList();

    private static string LessonKeyOf(YktPptLessonItem item) =>
        $"{item.IsCoursewareCard}:{item.LessonId}";

    private void NotifyBatchSelectionChanged()
    {
        OnPropertyChanged(nameof(CheckedLessonCount));
        OnPropertyChanged(nameof(HasCheckedLessons));
        OnPropertyChanged(nameof(CanBatchExport));
        OnPropertyChanged(nameof(SelectAllVisibleButtonText));
        OnPropertyChanged(nameof(BatchSummaryText));
        OnPropertyChanged(nameof(SuggestedBatchFileNameBase));
    }

    /// <summary>
    /// 下载当前 PPT 全部页面并合成为单文件多页 PDF 写入 <paramref name="output"/>。
    /// </summary>
    public async Task<(bool Success, int PageCount, string Message)> ExportCurrentPdfAsync(
        Stream output,
        Func<byte[], RawRgbImage?>? rawRgbDecoder = null,
        CancellationToken externalCt = default)
    {
        var presentation = SelectedPresentation?.Model;
        var api = _api;
        if (api is null || presentation is null || presentation.Slides.Count == 0)
            return (false, 0, "当前没有可导出的 PPT 页面。");

        if (IsExporting)
            return (false, 0, "正在导出中，请稍候…");

        CancelCts(ref _exportCts);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        _exportCts = linkedCts;
        var ct = linkedCts.Token;

        IsExporting = true;
        ExportProgressPercent = 0;
        ExportProgressText = $"准备下载 {presentation.Slides.Count} 页幻灯片…";
        try
        {
            var total = presentation.Slides.Count;
            var buffers = new List<byte[]>(total);
            for (var i = 0; i < total; i++)
            {
                ct.ThrowIfCancellationRequested();
                ExportProgressText = $"正在下载幻灯片 {i + 1} / {total}…";
                ExportProgressPercent = Math.Round((double)i / total * 90.0, 1);

                var bytes = await GetSlideBytesAsync(api, presentation.Slides[i].ImageUrl, ct).ConfigureAwait(true);
                buffers.Add(bytes);
            }

            ExportProgressText = "正在合成 PDF 文件…";
            ExportProgressPercent = 95;

            var written = await Task.Run(
                () => SimplePdfBuilder.WritePdf(buffers, output, rawRgbDecoder),
                ct).ConfigureAwait(true);

            ExportProgressPercent = 100;
            var msg = $"已成功导出 PDF（共 {written} 页）。";
            StatusMessage = msg;
            return (true, written, msg);
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "已取消 PDF 导出。";
            return (false, 0, "已取消 PDF 导出。");
        }
        catch (Exception ex)
        {
            var msg = $"PDF 导出失败：{ex.Message}";
            StatusMessage = msg;
            return (false, 0, msg);
        }
        finally
        {
            if (ReferenceEquals(_exportCts, linkedCts))
                _exportCts = null;
            IsExporting = false;
            ExportProgressText = string.Empty;
            ExportProgressPercent = 0;
        }
    }

    /// <summary>将当前 PPT 全部页面按页码批量保存为图片文件到指定目录。</summary>
    public async Task<(bool Success, int PageCount, string Message)> ExportCurrentImagesAsync(
        string targetFolder,
        CancellationToken externalCt = default)
    {
        var presentation = SelectedPresentation?.Model;
        var api = _api;
        if (api is null || presentation is null || presentation.Slides.Count == 0)
            return (false, 0, "当前没有可导出的 PPT 页面。");

        if (string.IsNullOrWhiteSpace(targetFolder))
            return (false, 0, "未选择保存目录。");

        if (IsExporting)
            return (false, 0, "正在导出中，请稍候…");

        CancelCts(ref _exportCts);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        _exportCts = linkedCts;
        var ct = linkedCts.Token;

        IsExporting = true;
        ExportProgressPercent = 0;
        try
        {
            var subDir = Path.Combine(targetFolder, SuggestedFileNameBase);
            Directory.CreateDirectory(subDir);

            var total = presentation.Slides.Count;
            for (var i = 0; i < total; i++)
            {
                ct.ThrowIfCancellationRequested();
                ExportProgressText = $"正在保存图片 {i + 1} / {total}…";
                ExportProgressPercent = Math.Round((double)(i + 1) / total * 100.0, 1);

                var bytes = await GetSlideBytesAsync(api, presentation.Slides[i].ImageUrl, ct).ConfigureAwait(true);
                var ext = SimplePdfBuilder.DetectImageExtension(bytes);
                var filePath = Path.Combine(subDir, $"{i + 1:000}{ext}");
                await File.WriteAllBytesAsync(filePath, bytes, ct).ConfigureAwait(true);
            }

            var msg = $"已保存 {total} 张幻灯片图片到：{subDir}";
            StatusMessage = msg;
            return (true, total, msg);
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "已取消图片批量保存。";
            return (false, 0, "已取消图片批量保存。");
        }
        catch (Exception ex)
        {
            var msg = $"图片保存失败：{ex.Message}";
            StatusMessage = msg;
            return (false, 0, msg);
        }
        finally
        {
            if (ReferenceEquals(_exportCts, linkedCts))
                _exportCts = null;
            IsExporting = false;
            ExportProgressText = string.Empty;
            ExportProgressPercent = 0;
        }
    }

    public void CancelExport() => CancelCts(ref _exportCts);

    public void CancelPendingLoads()
    {
        CancelCts(ref _coursesCts);
        CancelCts(ref _lessonsCts);
        CancelCts(ref _presentationsCts);
        CancelCts(ref _slideCts);
        CancelCts(ref _exportCts);
    }

    public static string SanitizeFileName(string raw)
    {
        var trimmed = (raw ?? string.Empty).Trim();
        if (trimmed.Length == 0) return "雨课堂课件";

        var invalid = Path.GetInvalidFileNameChars();
        var chars = trimmed.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (Array.IndexOf(invalid, chars[i]) >= 0 || chars[i] is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|')
                chars[i] = '_';
        }
        var clean = new string(chars).Trim().Trim('.');
        if (clean.Length == 0) return "雨课堂课件";
        return clean.Length > 80 ? clean[..80] : clean;
    }

    private readonly object _slideCacheLock = new();

    private async Task<byte[]> GetSlideBytesAsync(IYktApi api, string url, CancellationToken ct)
    {
        lock (_slideCacheLock)
        {
            if (_slideByteCache.TryGetValue(url, out var cached))
                return cached;
        }

        var bytes = await api.DownloadMediaBytesAsync(url, ct).ConfigureAwait(false);
        if (bytes.Length > 0)
            PutSlideCache(url, bytes);
        return bytes;
    }

    private void PutSlideCache(string url, byte[] bytes)
    {
        lock (_slideCacheLock)
        {
            if (_slideByteCache.ContainsKey(url)) return;
            _slideByteCache[url] = bytes;
            _slideCacheLru.AddLast(url);
            while (_slideCacheLru.Count > MaxCachedSlides && _slideCacheLru.First is { } first)
            {
                _slideCacheLru.RemoveFirst();
                _slideByteCache.Remove(first.Value);
            }
        }
    }

    private void ApplyLessonFilter()
    {
        var keyword = (LessonSearchText ?? string.Empty).Trim();
        var prevLessonKey = SelectedLesson?.Model is { } m ? $"{m.IsCoursewareCard}:{m.LessonId}" : null;

        Lessons.Clear();
        foreach (var item in _allLessons)
        {
            if (LessonFilterIndex == 1 && item.IsCoursewareCard) continue;
            if (LessonFilterIndex == 2 && !item.IsCoursewareCard) continue;
            if (keyword.Length > 0
                && !item.Title.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                && !item.DateText.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var opt = new YktPptLessonOption
            {
                Model = item,
                IsSelected = prevLessonKey is not null && prevLessonKey == LessonKeyOf(item),
                IsChecked = _checkedLessonKeys.Contains(LessonKeyOf(item)),
            };
            Lessons.Add(opt);
        }

        OnPropertyChanged(nameof(HasLessons));
        OnPropertyChanged(nameof(ShowEmptyLessons));
        OnPropertyChanged(nameof(LessonCountBadge));
        NotifyBatchSelectionChanged();
    }

    private void UpdateSlideChipHighlight()
    {
        var page = CurrentSlideIndex + 1;
        foreach (var chip in SlideChips)
            chip.IsCurrent = chip.PageNumber == page;
    }

    private void ClearAllData()
    {
        _suppressCourseSelection = true;
        try
        {
            Courses.Clear();
            SelectedCourse = null;
        }
        finally
        {
            _suppressCourseSelection = false;
        }
        OnPropertyChanged(nameof(HasCourses));
        OnPropertyChanged(nameof(CourseCountBadge));
        ClearLessonsAndPreview();
        lock (_slideCacheLock)
        {
            _slideByteCache.Clear();
            _slideCacheLru.Clear();
        }
    }

    private void ClearLessonsAndPreview()
    {
        _allLessons.Clear();
        _checkedLessonKeys.Clear();
        Lessons.Clear();
        SelectedLesson = null;
        OnPropertyChanged(nameof(HasLessons));
        OnPropertyChanged(nameof(ShowEmptyLessons));
        OnPropertyChanged(nameof(LessonCountBadge));
        OnPropertyChanged(nameof(HasSelectedLesson));
        OnPropertyChanged(nameof(CanOpenInWeb));
        NotifyBatchSelectionChanged();
        ClearPreviewOnly();
    }

    private void ClearPreviewOnly()
    {
        Presentations.Clear();
        SelectedPresentation = null;
        SlideChips.Clear();
        CurrentSlideIndex = 0;
        PresentationNotice = string.Empty;
        SlideErrorText = string.Empty;
        ReplaceSlideBitmap(null);
        OnPropertyChanged(nameof(HasMultiplePresentations));
        OnPropertyChanged(nameof(HasPresentation));
        OnPropertyChanged(nameof(CanExport));
        OnPropertyChanged(nameof(TotalSlides));
        OnPropertyChanged(nameof(CanGoPrev));
        OnPropertyChanged(nameof(CanGoNext));
        OnPropertyChanged(nameof(SlideCounterText));
        OnPropertyChanged(nameof(CurrentPresentationTitle));
    }

    private void ReplaceSlideBitmap(Bitmap? next)
    {
        var old = CurrentSlideBitmap;
        CurrentSlideBitmap = next;
        if (old is not null && !ReferenceEquals(old, next))
            old.Dispose();
    }

    private static void CancelCts(ref CancellationTokenSource? slot)
    {
        var prev = Interlocked.Exchange(ref slot, null);
        if (prev is null) return;
        try { prev.Cancel(); } catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        CancelPendingLoads();
        ReplaceSlideBitmap(null);
    }
}
