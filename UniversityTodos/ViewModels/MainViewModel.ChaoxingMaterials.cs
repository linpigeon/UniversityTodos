using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UniversityTodos.Models;
using UniversityTodos.Services;

namespace UniversityTodos.ViewModels;

public partial class MainViewModel
{
    public ChaoxingMaterialsViewModel ChaoxingMaterials { get; } = new();

    private void InitChaoxingMaterials()
    {
        ChaoxingMaterials.AuthExpiredDetected += () =>
        {
            ChaoxingStatusText = "学习通登录态已失效，请重新登录。";
        };
    }

    private void EnsureChaoxingMaterialsEmbeddedLoaded()
    {
        ChaoxingMaterials.BindCookie(_chaoxingCookie);
        if (List.Courses.Count > 0)
            ChaoxingMaterials.SeedFromSyncedCourses(List.Courses.Select(c => c.Model));

        if (!string.IsNullOrWhiteSpace(_chaoxingCookie)
            && !ChaoxingMaterials.IsLoadingCourses
            && !ChaoxingMaterials.IsLoadingMaterials)
        {
            _ = ChaoxingMaterials.LoadCoursesAsync(forceRefresh: !ChaoxingMaterials.HasCourses);
        }
    }

    /// <summary>跳转到「学习通 → 资料」，可选直接定位并加载指定课程的资料目录。</summary>
    public void OpenChaoxingCourseMaterials(ChaoxingCourseViewModel? course = null)
    {
        DrawerOpen = false;
        NavigateToPlatform(NavKeyChaoxing, SubTabMaterials);
        ChaoxingMaterials.BindCookie(_chaoxingCookie);
        if (course is not null)
            _ = ChaoxingMaterials.SelectCourseAndLoadAsync(course.Model);
    }

    /// <summary>下载并调用系统应用打开学习通课程资料（本地按课程缓存，已下载过直接打开）。</summary>
    public async Task DownloadAndOpenChaoxingMaterialAsync(
        ChaoxingMaterialOption option,
        bool openFolderOnly = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(option);
        var item = option.Model;

        if (item.IsFolder)
        {
            await ChaoxingMaterials.EnterFolderAsync(option).ConfigureAwait(true);
            return;
        }

        if (!item.CanDownload)
        {
            OpenChaoxingMaterialInWeb(option);
            return;
        }

        try
        {
            var baseDir = PlatformServices?.GetAttachmentSaveDirectory()
                          ?? Path.Combine(AppPaths.DataDirectory, "attachments");
            var courseDir = Path.Combine(baseDir, "chaoxing-materials", item.CourseId.ToString());
            Directory.CreateDirectory(courseDir);

            var cacheKey = !string.IsNullOrWhiteSpace(item.DataId) ? item.DataId : (item.ObjectId ?? item.Name);
            var localPath = BuildChaoxingMaterialCachePath(courseDir, cacheKey, item.Name);
            var hasCached = File.Exists(localPath) && new FileInfo(localPath).Length > 0;

            if (!hasCached)
            {
                ShowToast($"正在下载：{item.Name}…");
                var (bytes, suggestedName) = await ChaoxingMaterials.DownloadMaterialBytesAsync(item, ct)
                    .ConfigureAwait(true);
                if (bytes.Length == 0)
                {
                    ShowToast("下载到的资料内容为空，可尝试在网页中查看");
                    return;
                }

                var finalName = ResolveFinalAttachmentFileName(item.Name, suggestedName);
                localPath = BuildChaoxingMaterialCachePath(courseDir, cacheKey, finalName);

                var tempPath = localPath + ".part";
                await File.WriteAllBytesAsync(tempPath, bytes, ct).ConfigureAwait(true);
                File.Move(tempPath, localPath, overwrite: true);
            }

            if (openFolderOnly)
            {
                PlatformServices?.OpenFolder(courseDir);
                ShowToast($"已保存至：{courseDir}");
                return;
            }

            var openError = PlatformServices?.OpenLocalFile(localPath);
            if (openError is null)
            {
                ShowToast(hasCached
                    ? $"已打开资料：{Path.GetFileName(localPath)}"
                    : $"已下载并打开：{Path.GetFileName(localPath)}");
            }
            else
            {
                ShowToast($"资料已保存，但打开失败：{openError}");
            }
        }
        catch (ChaoxingAuthExpiredException)
        {
            ShowToast("学习通登录态已失效，请重新登录后再下载资料");
        }
        catch (OperationCanceledException)
        {
            ShowToast("已取消资料下载");
        }
        catch (Exception ex)
        {
            ShowToast($"资料下载失败：{ex.Message}");
        }
    }

    /// <summary>桌面端「另存为…」：先下载资料字节，再写入用户选择的目标文件流。</summary>
    public async Task SaveChaoxingMaterialToStreamAsync(
        ChaoxingMaterialOption option,
        Func<string, Task<Stream?>> pickSaveStreamAsync,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(option);
        if (!option.CanDownload) return;

        try
        {
            var (bytes, suggestedName) = await ChaoxingMaterials.DownloadMaterialBytesAsync(option.Model, ct)
                .ConfigureAwait(true);
            if (bytes.Length == 0)
            {
                ShowToast("下载到的资料内容为空，未保存文件");
                return;
            }

            var finalName = YktPptViewModel.SanitizeFileName(
                ResolveFinalAttachmentFileName(option.Name, suggestedName));
            await using var stream = await pickSaveStreamAsync(finalName).ConfigureAwait(true);
            if (stream is null) return;

            await stream.WriteAsync(bytes, ct).ConfigureAwait(true);
            await stream.FlushAsync(ct).ConfigureAwait(true);
            ShowToast($"已保存资料：{finalName}");
        }
        catch (ChaoxingAuthExpiredException)
        {
            ShowToast("学习通登录态已失效，请重新登录后再下载资料");
        }
        catch (OperationCanceledException)
        {
            ShowToast("已取消资料下载");
        }
        catch (Exception ex)
        {
            ShowToast($"资料保存失败：{ex.Message}");
        }
    }

    /// <summary>在应用内/浏览器中打开指定资料条目或当前课程资料目录页。</summary>
    public void OpenChaoxingMaterialInWeb(ChaoxingMaterialOption? option = null)
    {
        var url = option?.Model.OpenUrl
                  ?? ChaoxingMaterials.ResolveCurrentWebUrl();
        if (string.IsNullOrWhiteSpace(url))
        {
            ShowToast("当前没有可打开的课程资料网页地址");
            return;
        }

        var title = option is not null
            ? $"{ChaoxingMaterials.SelectedCourse?.CourseName ?? "学习通"} · {option.Name}"
            : $"{ChaoxingMaterials.SelectedCourse?.CourseName ?? "学习通"} · 课程资料";
        OpenPortalSite(url, title, syncYktSession: false);
    }

    internal static string BuildChaoxingMaterialCachePath(string directory, string cacheKey, string fileName)
    {
        var safeName = YktPptViewModel.SanitizeFileName(string.IsNullOrWhiteSpace(fileName) ? "course-material" : fileName);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(cacheKey)))[..8].ToLowerInvariant();
        var stem = Path.GetFileNameWithoutExtension(safeName);
        var ext = Path.GetExtension(safeName);
        if (stem.Length > 72) stem = stem[..72];
        return Path.Combine(directory, $"{stem}_{hash}{ext}");
    }
}
