using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using UniversityTodos.Models;
using UniversityTodos.Services;

namespace UniversityTodos.ViewModels;

/// <summary>学习通课程资料页的课程下拉选项。</summary>
public sealed class ChaoxingMaterialCourseOption
{
    public required ChaoxingCourse Model { get; init; }

    public long CourseId => Model.CourseId;
    public long ClazzId => Model.ClazzId;
    public long PersonId => Model.PersonId;
    public string CourseName => Model.CourseName;
    public string ClazzName => Model.ClazzName;
    public bool IsRetired => Model.IsRetired;

    public string DisplayName
    {
        get
        {
            var baseName = string.IsNullOrWhiteSpace(CourseName) ? ClazzName : CourseName;
            var parts = new List<string> { baseName };
            if (!string.IsNullOrWhiteSpace(ClazzName)
                && !string.Equals(ClazzName, baseName, StringComparison.Ordinal))
                parts.Add(ClazzName);
            var text = string.Join(" · ", parts);
            return IsRetired ? $"{text}（已结课）" : text;
        }
    }
}

/// <summary>文件夹面包屑节点。</summary>
public sealed class ChaoxingMaterialBreadcrumb
{
    public string? FolderId { get; init; }
    public string Name { get; init; } = "全部资料";
    public string? Enc { get; init; }
    public int Index { get; init; }
    public bool IsCurrent { get; init; }
    public bool ShowSeparator => Index > 0;
}

/// <summary>资料列表中的单行条目展示模型。</summary>
public sealed class ChaoxingMaterialOption
{
    public required ChaoxingMaterialItem Model { get; init; }

    public string Name => Model.Name;
    public bool IsFolder => Model.IsFolder;
    public bool CanDownload => Model.CanDownload;
    public bool IsLink => Model.IsLink;
    public bool IsReading => Model.Kind == ChaoxingMaterialKind.Reading;

    public string IconGlyph => Model.Kind switch
    {
        ChaoxingMaterialKind.Folder => "\uF07B",
        ChaoxingMaterialKind.Link => "\uF0C1",
        ChaoxingMaterialKind.Reading => "\uF02D",
        _ => Model.FileExtension switch
        {
            "pdf" => "\uF1C1",
            "ppt" or "pptx" => "\uF1C4",
            "doc" or "docx" => "\uF1C2",
            "xls" or "xlsx" or "csv" => "\uF1C3",
            "zip" or "rar" or "7z" or "tar" or "gz" => "\uF1C6",
            "mp4" or "mkv" or "avi" or "mov" or "webm" or "flv" => "\uF1C8",
            "mp3" or "wav" or "m4a" or "aac" => "\uF1C7",
            "png" or "jpg" or "jpeg" or "gif" or "webp" or "bmp" => "\uF1C5",
            _ => "\uF15B",
        },
    };

    public string TypeBadgeText => Model.Kind switch
    {
        ChaoxingMaterialKind.Folder => "文件夹",
        ChaoxingMaterialKind.Link => "链接",
        ChaoxingMaterialKind.Reading => "阅读",
        _ => string.IsNullOrEmpty(Model.FileExtension) ? "文件" : Model.FileExtension.ToUpperInvariant(),
    };

    public string MetaText
    {
        get
        {
            var parts = new List<string>();
            if (IsFolder) parts.Add("点击进入文件夹");
            if (!string.IsNullOrWhiteSpace(Model.SizeText)) parts.Add(Model.SizeText);
            if (!string.IsNullOrWhiteSpace(Model.Uploader)) parts.Add(Model.Uploader);
            if (!string.IsNullOrWhiteSpace(Model.UploadTimeText)) parts.Add(Model.UploadTimeText);
            return parts.Count > 0 ? string.Join(" · ", parts) : (IsLink ? "外部网页链接" : "学习通课程资料");
        }
    }

    public string PrimaryActionText => Model.Kind switch
    {
        ChaoxingMaterialKind.Folder => "打开目录",
        ChaoxingMaterialKind.Link or ChaoxingMaterialKind.Reading => "网页查看",
        _ => "下载打开",
    };

    public bool ShowSaveAsButton => CanDownload;
    public bool ShowWebOpenButton => !IsFolder && !CanDownload && !string.IsNullOrWhiteSpace(Model.OpenUrl);
}

/// <summary>学习通课程资料浏览与下载 ViewModel（内嵌于「学习通 → 资料」）。</summary>
public sealed partial class ChaoxingMaterialsViewModel : ViewModelBase, IDisposable
{
    private readonly List<ChaoxingCourse> _allCourses = [];
    private readonly List<ChaoxingMaterialItem> _currentFolderItems = [];
    private readonly Dictionary<(long CourseId, long ClazzId), (string? BaseUrl, string? PageEnc)> _courseDataUrlCache = [];
    private readonly List<(string? FolderId, string Name, string? Enc)> _folderStack = [];

    private string? _cookieHeader;
    private string? _currentPageUrl;
    private bool _suppressCourseSelection;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _downloadCts;

    /// <summary>当拉取资料或下载发现学习通会话失效时通知主界面提示重新登录。</summary>
    public event Action? AuthExpiredDetected;

    public ObservableCollection<ChaoxingMaterialCourseOption> Courses { get; } = [];
    public ObservableCollection<ChaoxingMaterialOption> Items { get; } = [];
    public ObservableCollection<ChaoxingMaterialBreadcrumb> Breadcrumbs { get; } = [];

    [ObservableProperty]
    private bool _hasChaoxingAccount;

    [ObservableProperty]
    private bool _includeRetiredCourses;

    [ObservableProperty]
    private ChaoxingMaterialCourseOption? _selectedCourse;

    [ObservableProperty]
    private string _searchText = string.Empty;

    /// <summary>0 = 全部，1 = 文件夹，2 = 文档课件，3 = 音视频与压缩包。</summary>
    [ObservableProperty]
    private int _typeFilterIndex;

    [ObservableProperty]
    private bool _isLoadingCourses;

    [ObservableProperty]
    private bool _isLoadingMaterials;

    [ObservableProperty]
    private bool _isDownloading;

    [ObservableProperty]
    private double _downloadProgressPercent;

    [ObservableProperty]
    private string _downloadProgressText = string.Empty;

    [ObservableProperty]
    private string _statusMessage = "选择一门学习通课程即可查看并下载课程资料";

    public bool IsBusy => IsLoadingCourses || IsLoadingMaterials;
    public bool HasCourses => Courses.Count > 0;
    public bool HasItems => Items.Count > 0;
    public bool CanNavigateUp => _folderStack.Count > 1;
    public bool ShowEmptyItems => HasChaoxingAccount && SelectedCourse is not null && !IsLoadingMaterials && Items.Count == 0;
    public bool CanOpenCurrentWeb => SelectedCourse is not null
        && (!string.IsNullOrWhiteSpace(_currentPageUrl)
            || ChaoxingUrls.CourseDataList(SelectedCourse.CourseId, SelectedCourse.ClazzId, SelectedCourse.PersonId) is not null);

    public string CourseCountBadge => HasCourses ? $"{Courses.Count} 门课" : string.Empty;

    public string ItemCountBadge
    {
        get
        {
            if (_currentFolderItems.Count == 0) return string.Empty;
            var folderCount = _currentFolderItems.Count(i => i.IsFolder);
            var fileCount = _currentFolderItems.Count - folderCount;
            if (Items.Count != _currentFolderItems.Count)
                return $"筛选 {Items.Count} / 共 {_currentFolderItems.Count} 项";
            if (folderCount > 0 && fileCount > 0)
                return $"{folderCount} 个文件夹 · {fileCount} 个文件";
            if (folderCount > 0)
                return $"{folderCount} 个文件夹";
            return $"{fileCount} 个资料";
        }
    }

    public string EmptyItemsHint => string.IsNullOrWhiteSpace(SearchText) && TypeFilterIndex == 0
        ? "当前目录下暂无公开课程资料（部分课程资料可能放在章节任务点或课程公告中，也可点「网页查看」核对）。"
        : "当前筛选条件下没有匹配的资料。";

    public void BindCookie(string? cookieHeader)
    {
        var next = string.IsNullOrWhiteSpace(cookieHeader) ? null : cookieHeader.Trim();
        var changed = !string.Equals(_cookieHeader, next, StringComparison.Ordinal);
        _cookieHeader = next;
        HasChaoxingAccount = _cookieHeader is not null;

        if (_cookieHeader is null)
        {
            ResetAll();
            StatusMessage = "请先在 设置 → 账号 中登录学习通账号，再查看课程资料。";
        }
        else if (changed)
        {
            _courseDataUrlCache.Clear();
        }
    }

    /// <summary>复用主同步流程已经拉回的学习通课程列表，做到切到「资料」页秒出课程下拉。</summary>
    public void SeedFromSyncedCourses(IEnumerable<ChaoxingCourse> courses)
    {
        var valid = (courses ?? [])
            .Where(c => c.CourseId > 0 && c.ClazzId > 0 && c.PersonId > 0)
            .ToList();
        if (valid.Count == 0) return;

        var prevKey = SelectedCourse is { } sel ? (sel.CourseId, sel.ClazzId) : ((long, long)?)null;
        _allCourses.Clear();
        _allCourses.AddRange(valid);
        RebuildCourseOptions(prevKey);
    }

    partial void OnHasChaoxingAccountChanged(bool value) => OnPropertyChanged(nameof(ShowEmptyItems));
    partial void OnIsLoadingCoursesChanged(bool value) => OnPropertyChanged(nameof(IsBusy));
    partial void OnIsLoadingMaterialsChanged(bool value)
    {
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(ShowEmptyItems));
    }

    partial void OnIncludeRetiredCoursesChanged(bool value)
    {
        var prevKey = SelectedCourse is { } sel ? (sel.CourseId, sel.ClazzId) : ((long, long)?)null;
        RebuildCourseOptions(prevKey);
    }

    partial void OnSearchTextChanged(string value) => ApplyItemFilter();
    partial void OnTypeFilterIndexChanged(int value) => ApplyItemFilter();

    partial void OnSelectedCourseChanged(ChaoxingMaterialCourseOption? value)
    {
        OnPropertyChanged(nameof(ShowEmptyItems));
        OnPropertyChanged(nameof(CanOpenCurrentWeb));
        if (_suppressCourseSelection) return;
        if (value is null)
        {
            ClearFolderState();
            return;
        }
        _ = LoadCourseRootAsync(value);
    }

    /// <summary>按指定课程三元组选中并立即拉取该课资料根目录（供「网课详情 → 查看课程资料」跳转用）。</summary>
    public async Task SelectCourseAndLoadAsync(ChaoxingCourse target)
    {
        if (target.CourseId <= 0 || target.ClazzId <= 0 || target.PersonId <= 0) return;

        if (!_allCourses.Any(c => c.CourseId == target.CourseId && c.ClazzId == target.ClazzId))
            _allCourses.Insert(0, target);

        if (target.IsRetired && !IncludeRetiredCourses)
            IncludeRetiredCourses = true;

        RebuildCourseOptions((target.CourseId, target.ClazzId));
        if (SelectedCourse is { } selected)
            await LoadCourseRootAsync(selected).ConfigureAwait(true);
    }

    public async Task LoadCoursesAsync(bool forceRefresh = false)
    {
        if (string.IsNullOrWhiteSpace(_cookieHeader))
        {
            HasChaoxingAccount = false;
            StatusMessage = "请先在 设置 → 账号 中登录学习通账号，再查看课程资料。";
            return;
        }

        if (!forceRefresh && _allCourses.Count > 0)
        {
            if (SelectedCourse is null && Courses.Count > 0)
                SelectedCourse = Courses[0];
            else if (SelectedCourse is not null && _currentFolderItems.Count == 0 && !IsLoadingMaterials)
                await LoadCourseRootAsync(SelectedCourse).ConfigureAwait(true);
            return;
        }

        if (IsLoadingCourses) return;
        IsLoadingCourses = true;
        StatusMessage = "正在读取学习通课程列表…";

        try
        {
            var prevKey = SelectedCourse is { } sel ? (sel.CourseId, sel.ClazzId) : ((long, long)?)null;
            using var api = new ChaoxingApiClient(_cookieHeader);
            var rawCourses = await api.GetCoursesAsync().ConfigureAwait(true);
            _allCourses.Clear();
            foreach (var c in rawCourses)
            {
                _allCourses.Add(new ChaoxingCourse
                {
                    CourseId = c.CourseId,
                    ClazzId = c.ClazzId,
                    PersonId = c.PersonId,
                    CourseName = c.CourseName,
                    ClazzName = c.ClazzName,
                    IsRetired = c.IsRetired,
                    EndDate = c.EndDate,
                });
            }

            RebuildCourseOptions(prevKey);

            if (Courses.Count == 0)
            {
                ClearFolderState();
                StatusMessage = _allCourses.Count > 0
                    ? "所有课程均已结课，可勾选「含已结课课程」后浏览历史资料。"
                    : "未读取到学习通课程列表，请确认登录状态。";
                return;
            }

            if (SelectedCourse is not null)
                await LoadCourseRootAsync(SelectedCourse).ConfigureAwait(true);
        }
        catch (ChaoxingAuthExpiredException)
        {
            StatusMessage = "学习通登录态已失效，请前往 设置 → 账号 重新登录。";
            AuthExpiredDetected?.Invoke();
        }
        catch (Exception ex)
        {
            StatusMessage = $"课程列表读取失败：{ex.Message}";
        }
        finally
        {
            IsLoadingCourses = false;
        }
    }

    public Task RefreshCurrentFolderAsync()
    {
        if (SelectedCourse is not { } course)
            return LoadCoursesAsync(forceRefresh: true);

        if (_folderStack.Count == 0)
            return LoadCourseRootAsync(course);

        var top = _folderStack[^1];
        return LoadFolderInternalAsync(course, top.FolderId, top.Name, top.Enc, pushToStack: false);
    }

    public Task LoadCourseRootAsync(ChaoxingMaterialCourseOption course)
    {
        _folderStack.Clear();
        _folderStack.Add((null, "全部资料", null));
        RebuildBreadcrumbs();
        return LoadFolderInternalAsync(course, folderId: null, folderName: null, folderEnc: null, pushToStack: false);
    }

    public Task EnterFolderAsync(ChaoxingMaterialOption folder)
    {
        if (!folder.IsFolder || SelectedCourse is not { } course)
            return Task.CompletedTask;

        if (string.IsNullOrWhiteSpace(folder.Model.DataId))
        {
            StatusMessage = $"文件夹「{folder.Name}」缺少目录编号，无法展开，可点「网页查看」。";
            return Task.CompletedTask;
        }

        return LoadFolderInternalAsync(course, folder.Model.DataId, folder.Name, folder.Model.Enc, pushToStack: true);
    }

    public Task NavigateToBreadcrumbAsync(ChaoxingMaterialBreadcrumb crumb)
    {
        if (SelectedCourse is not { } course) return Task.CompletedTask;
        if (crumb.Index < 0 || crumb.Index >= _folderStack.Count || crumb.IsCurrent)
            return Task.CompletedTask;

        _folderStack.RemoveRange(crumb.Index + 1, _folderStack.Count - crumb.Index - 1);
        RebuildBreadcrumbs();
        var target = _folderStack[^1];
        return LoadFolderInternalAsync(course, target.FolderId, target.Name, target.Enc, pushToStack: false);
    }

    public Task NavigateUpAsync()
    {
        if (SelectedCourse is not { } course || _folderStack.Count <= 1)
            return Task.CompletedTask;

        _folderStack.RemoveAt(_folderStack.Count - 1);
        RebuildBreadcrumbs();
        var target = _folderStack[^1];
        return LoadFolderInternalAsync(course, target.FolderId, target.Name, target.Enc, pushToStack: false);
    }

    private async Task LoadFolderInternalAsync(
        ChaoxingMaterialCourseOption course,
        string? folderId,
        string? folderName,
        string? folderEnc,
        bool pushToStack)
    {
        if (string.IsNullOrWhiteSpace(_cookieHeader))
        {
            StatusMessage = "请先登录学习通账号后再查看课程资料。";
            return;
        }

        CancelPendingLoad();
        var cts = new CancellationTokenSource();
        _loadCts = cts;

        IsLoadingMaterials = true;
        var label = string.IsNullOrWhiteSpace(folderName) ? course.DisplayName : $"{course.CourseName} / {folderName}";
        StatusMessage = $"正在读取「{label}」的课程资料…";

        try
        {
            var key = (course.CourseId, course.ClazzId);
            _courseDataUrlCache.TryGetValue(key, out var cached);

            using var api = new ChaoxingApiClient(_cookieHeader);
            var page = await api.GetCourseMaterialsAsync(
                course.CourseId,
                course.ClazzId,
                course.PersonId,
                folderId: folderId,
                folderName: folderName,
                folderEnc: folderEnc,
                cachedCourseDataUrl: cached.BaseUrl,
                pageEnc: cached.PageEnc,
                ct: cts.Token).ConfigureAwait(true);

            if (cts.IsCancellationRequested) return;

            if (!string.IsNullOrWhiteSpace(page.CourseDataBaseUrl) || !string.IsNullOrWhiteSpace(page.PageEnc))
            {
                _courseDataUrlCache[key] = (
                    page.CourseDataBaseUrl ?? cached.BaseUrl,
                    page.PageEnc ?? cached.PageEnc);
            }

            _currentPageUrl = page.PageUrl
                              ?? ChaoxingUrls.CourseDataList(course.CourseId, course.ClazzId, course.PersonId, folderId, folderName, folderEnc);
            OnPropertyChanged(nameof(CanOpenCurrentWeb));

            if (pushToStack)
            {
                _folderStack.Add((folderId, folderName ?? "子文件夹", folderEnc));
                RebuildBreadcrumbs();
            }

            _currentFolderItems.Clear();
            _currentFolderItems.AddRange(page.Items);
            ApplyItemFilter();

            StatusMessage = _currentFolderItems.Count == 0
                ? $"「{label}」暂无课程资料。"
                : $"已加载「{label}」：{ItemCountBadge}。";
        }
        catch (OperationCanceledException)
        {
            // 用户切换课程或目录，静默忽略。
        }
        catch (ChaoxingAuthExpiredException)
        {
            StatusMessage = "学习通登录态已失效，请前往 设置 → 账号 重新登录。";
            AuthExpiredDetected?.Invoke();
        }
        catch (Exception ex)
        {
            StatusMessage = $"课程资料读取失败：{ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_loadCts, cts))
            {
                IsLoadingMaterials = false;
                _loadCts = null;
            }
            cts.Dispose();
        }
    }

    /// <summary>执行带进度回调的课程资料文件下载（返回原始字节与修正后的建议文件名）。</summary>
    public async Task<(byte[] Bytes, string? SuggestedFileName)> DownloadMaterialBytesAsync(
        ChaoxingMaterialItem item,
        CancellationToken externalCt = default)
    {
        if (string.IsNullOrWhiteSpace(_cookieHeader))
            throw new InvalidOperationException("请先登录学习通账号后再下载课程资料。");

        CancelDownload();
        var linked = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        _downloadCts = linked;

        IsDownloading = true;
        DownloadProgressPercent = 0;
        DownloadProgressText = $"正在下载：{item.Name}…";

        var progress = new Progress<(long Downloaded, long? Total)>(p =>
        {
            if (p.Total is { } total && total > 0)
            {
                var pct = Math.Clamp(p.Downloaded * 100.0 / total, 0, 100);
                DownloadProgressPercent = pct;
                DownloadProgressText = $"正在下载 {item.Name}（{TodoAttachment.FormatSize(p.Downloaded)} / {TodoAttachment.FormatSize(total)}）";
            }
            else
            {
                DownloadProgressText = $"正在下载 {item.Name}（已接收 {TodoAttachment.FormatSize(p.Downloaded)}）";
            }
        });

        try
        {
            using var api = new ChaoxingApiClient(_cookieHeader);
            var res = await api.DownloadCourseMaterialAsync(item, progress, linked.Token).ConfigureAwait(true);
            DownloadProgressPercent = 100;
            DownloadProgressText = $"下载完成：{item.Name}";
            return res;
        }
        catch (ChaoxingAuthExpiredException)
        {
            StatusMessage = "学习通登录态已失效，请前往 设置 → 账号 重新登录。";
            AuthExpiredDetected?.Invoke();
            throw;
        }
        finally
        {
            if (ReferenceEquals(_downloadCts, linked))
            {
                IsDownloading = false;
                _downloadCts = null;
            }
            linked.Dispose();
        }
    }

    public void CancelDownload()
    {
        var prev = Interlocked.Exchange(ref _downloadCts, null);
        if (prev is null) return;
        try { prev.Cancel(); } catch { }
        IsDownloading = false;
        DownloadProgressText = string.Empty;
    }

    public string? ResolveCurrentWebUrl()
    {
        if (!string.IsNullOrWhiteSpace(_currentPageUrl))
            return _currentPageUrl;
        if (SelectedCourse is not { } course) return null;
        return ChaoxingUrls.CourseDataList(course.CourseId, course.ClazzId, course.PersonId)
               ?? ChaoxingUrls.CoursePage(course.CourseId, course.ClazzId, course.PersonId);
    }

    private void RebuildCourseOptions((long CourseId, long ClazzId)? preferredKey)
    {
        var filtered = _allCourses
            .Where(c => IncludeRetiredCourses || !c.IsRetired)
            .OrderBy(c => c.IsRetired ? 1 : 0)
            .ThenBy(c => c.CourseName, StringComparer.CurrentCultureIgnoreCase)
            .Select(c => new ChaoxingMaterialCourseOption { Model = c })
            .ToList();

        _suppressCourseSelection = true;
        try
        {
            Courses.Clear();
            foreach (var opt in filtered)
                Courses.Add(opt);

            ChaoxingMaterialCourseOption? next = null;
            if (preferredKey is { } key)
                next = Courses.FirstOrDefault(c => c.CourseId == key.CourseId && c.ClazzId == key.ClazzId);
            next ??= Courses.FirstOrDefault();
            SelectedCourse = next;
        }
        finally
        {
            _suppressCourseSelection = false;
        }

        OnPropertyChanged(nameof(HasCourses));
        OnPropertyChanged(nameof(CourseCountBadge));
        OnPropertyChanged(nameof(ShowEmptyItems));
        OnPropertyChanged(nameof(CanOpenCurrentWeb));
    }

    private void ApplyItemFilter()
    {
        var q = (SearchText ?? string.Empty).Trim();
        var filtered = _currentFolderItems.Where(item =>
        {
            if (TypeFilterIndex == 1 && !item.IsFolder) return false;
            if (TypeFilterIndex == 2 && item.CategoryKey != "document") return false;
            if (TypeFilterIndex == 3 && item.CategoryKey != "media") return false;
            if (q.Length > 0
                && !item.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !item.Uploader.Contains(q, StringComparison.OrdinalIgnoreCase))
                return false;
            return true;
        });

        Items.Clear();
        foreach (var item in filtered)
            Items.Add(new ChaoxingMaterialOption { Model = item });

        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(ShowEmptyItems));
        OnPropertyChanged(nameof(ItemCountBadge));
        OnPropertyChanged(nameof(EmptyItemsHint));
    }

    private void RebuildBreadcrumbs()
    {
        Breadcrumbs.Clear();
        for (var i = 0; i < _folderStack.Count; i++)
        {
            var entry = _folderStack[i];
            Breadcrumbs.Add(new ChaoxingMaterialBreadcrumb
            {
                FolderId = entry.FolderId,
                Name = entry.Name,
                Enc = entry.Enc,
                Index = i,
                IsCurrent = i == _folderStack.Count - 1,
            });
        }
        OnPropertyChanged(nameof(CanNavigateUp));
    }

    private void ClearFolderState()
    {
        CancelPendingLoad();
        _folderStack.Clear();
        _currentFolderItems.Clear();
        _currentPageUrl = null;
        Breadcrumbs.Clear();
        Items.Clear();
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(CanNavigateUp));
        OnPropertyChanged(nameof(ShowEmptyItems));
        OnPropertyChanged(nameof(ItemCountBadge));
        OnPropertyChanged(nameof(CanOpenCurrentWeb));
    }

    private void ResetAll()
    {
        CancelDownload();
        ClearFolderState();
        _allCourses.Clear();
        _courseDataUrlCache.Clear();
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
    }

    private void CancelPendingLoad()
    {
        var prev = Interlocked.Exchange(ref _loadCts, null);
        if (prev is null) return;
        try { prev.Cancel(); } catch { }
        IsLoadingMaterials = false;
    }

    public void Dispose()
    {
        CancelPendingLoad();
        CancelDownload();
    }
}
