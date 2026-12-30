using System;
using System.Collections.Generic;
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
    private readonly HashSet<string> _loadingAnnouncementIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _downloadingAttachmentKeys = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 按需加载单条雨课堂公告的正文与附件列表（已缓存则零网络秒开）。
    /// 学习通公告在通知中心同步阶段已完整拿到正文和附件，此处直接跳过。
    /// </summary>
    public async Task EnsureAnnouncementDetailLoadedAsync(TodoItemViewModel item, bool forceRefresh = false)
    {
        if (item.Kind != TodoKind.Announcement || !item.IsSourceYkt) return;
        if (!forceRefresh && item.Model.DetailLoaded) return;
        if (item.Model.ClassroomId <= 0 || item.Model.NoticeId is not { } noticeId || noticeId <= 0)
            return;

        if (!_loadingAnnouncementIds.Add(item.Id)) return;

        try
        {
            var api = _api;
            if (api is null)
            {
                item.DetailStatusMessage = "当前未登录雨课堂，登录后可自动获取公告正文与附件。";
                return;
            }

            item.DetailStatusMessage = null;
            item.IsLoadingDetail = true;

            var detail = await api.GetAnnouncementDetailAsync(item.Model.ClassroomId, noticeId).ConfigureAwait(true);
            if (detail is null)
            {
                item.DetailStatusMessage = "未能获取该公告的正文与附件，可点下方按钮重试或在网页查看。";
                return;
            }

            ApplyYktAnnouncementDetail(item, detail);
            await PersistAnnouncementDetailToCacheAsync(item.Model).ConfigureAwait(true);
        }
        catch (YktAuthExpiredException)
        {
            item.DetailStatusMessage = "雨课堂登录态已失效，请重新登录后再加载公告正文与附件。";
        }
        catch (Exception ex)
        {
            item.DetailStatusMessage = $"公告正文与附件加载失败：{ex.Message}";
        }
        finally
        {
            item.IsLoadingDetail = false;
            _loadingAnnouncementIds.Remove(item.Id);
        }
    }

    private static void ApplyYktAnnouncementDetail(TodoItemViewModel item, YktAnnouncementDetail detail)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(detail.PublisherName))
            sb.AppendLine($"发布人：{detail.PublisherName}");
        if (!string.IsNullOrWhiteSpace(detail.Text))
        {
            if (sb.Length > 0) sb.AppendLine();
            sb.Append(detail.Text.Trim());
        }

        var composedNote = sb.ToString().Trim();
        if (!string.IsNullOrWhiteSpace(composedNote))
            item.Model.Note = composedNote;

        item.Model.Attachments = detail.Attachments.Count > 0 ? [.. detail.Attachments] : null;
        item.Model.DetailLoaded = true;
        item.DetailStatusMessage = null;
        item.RefreshModelBindings();
    }

    private async Task PersistAnnouncementDetailToCacheAsync(TodoItem updated)
    {
        if (_cacheFile is null) return;
        try
        {
            var target = _cacheFile.Announcements.FirstOrDefault(a => a.Id == updated.Id);
            if (target is not null && !ReferenceEquals(target, updated))
            {
                target.Note = updated.Note;
                target.Attachments = updated.Attachments is { Count: > 0 } ? [.. updated.Attachments] : null;
                target.DetailLoaded = updated.DetailLoaded;
            }

            await _todoCacheStore.SaveAsync(_cacheFile).ConfigureAwait(true);
        }
        catch (Exception)
        {
            // 缓存写回失败不影响当前界面展示。
        }
    }

    /// <summary>
    /// 下载并调用系统应用打开公告附件（支持雨课堂与学习通带鉴权下载，已下载过的附件直接打开）。
    /// </summary>
    public async Task DownloadAndOpenAttachmentAsync(
        TodoItemViewModel item,
        TodoAttachment attachment,
        bool openFolderOnly = false,
        CancellationToken ct = default)
    {
        if (attachment is null || string.IsNullOrWhiteSpace(attachment.Url))
        {
            ShowToast("该附件缺少有效下载地址");
            return;
        }

        var downloadKey = $"{item.Id}|{attachment.Url}";
        if (!_downloadingAttachmentKeys.Add(downloadKey))
        {
            ShowToast($"正在下载：{attachment.Name}");
            return;
        }

        try
        {
            var saveDir = PlatformServices?.GetAttachmentSaveDirectory()
                          ?? Path.Combine(AppPaths.DataDirectory, "attachments");
            Directory.CreateDirectory(saveDir);

            var localPath = BuildLocalAttachmentPath(saveDir, attachment.Url, attachment.Name);
            var hasCached = File.Exists(localPath) && new FileInfo(localPath).Length > 0;

            if (!hasCached)
            {
                ShowToast($"正在下载附件：{attachment.Name}…");
                var (bytes, suggestedName) = await FetchAttachmentBytesAsync(item, attachment, ct).ConfigureAwait(true);
                if (bytes.Length == 0)
                {
                    ShowToast("下载到的附件内容为空，可尝试在网页中查看");
                    return;
                }

                // 若服务端 Content-Disposition 提供了带扩展名的真实文件名，且原名缺少扩展名，则优先采用。
                var finalName = ResolveFinalAttachmentFileName(attachment.Name, suggestedName);
                localPath = BuildLocalAttachmentPath(saveDir, attachment.Url, finalName);

                var tempPath = localPath + ".part";
                await File.WriteAllBytesAsync(tempPath, bytes, ct).ConfigureAwait(true);
                File.Move(tempPath, localPath, overwrite: true);
            }

            if (openFolderOnly)
            {
                PlatformServices?.OpenFolder(saveDir);
                ShowToast($"已保存至：{saveDir}");
                return;
            }

            var openError = PlatformServices?.OpenLocalFile(localPath);
            if (openError is null)
            {
                ShowToast(hasCached ? $"已打开附件：{Path.GetFileName(localPath)}" : $"已下载并打开：{Path.GetFileName(localPath)}");
            }
            else
            {
                ShowToast($"附件已保存，但打开失败：{openError}");
            }
        }
        catch (ChaoxingAuthExpiredException)
        {
            ShowToast("学习通登录态已失效，请重新登录后再下载附件");
        }
        catch (YktAuthExpiredException)
        {
            ShowToast("雨课堂登录态已失效，请重新登录后再下载附件");
        }
        catch (OperationCanceledException)
        {
            // 用户取消。
        }
        catch (Exception ex)
        {
            ShowToast($"附件下载失败：{ex.Message}");
        }
        finally
        {
            _downloadingAttachmentKeys.Remove(downloadKey);
        }
    }

    private async Task<(byte[] Bytes, string? SuggestedFileName)> FetchAttachmentBytesAsync(
        TodoItemViewModel item,
        TodoAttachment attachment,
        CancellationToken ct)
    {
        if (item.IsSourceChaoxing)
        {
            var cookie = _chaoxingCookie;
            if (string.IsNullOrWhiteSpace(cookie))
            {
                var saved = await _chaoxingStore.LoadAsync(ct).ConfigureAwait(true);
                cookie = saved?.CookieHeader;
            }

            using var cxApi = new ChaoxingApiClient(cookie ?? string.Empty);
            return await cxApi.DownloadAttachmentAsync(attachment, ct).ConfigureAwait(true);
        }

        if (_api is { } yktApi)
            return await yktApi.DownloadAttachmentAsync(attachment.Url, attachment.Name, ct).ConfigureAwait(true);

        // 未登录雨课堂但附件为公开 CDN 直链时，仍允许无 Cookie 直接下载。
        if (!PlatformUrlValidator.TryGetSafeWebUri(attachment.Url, out var uri))
            throw new InvalidOperationException("附件下载地址无效");

        using var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, uri);
        req.Headers.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        using var resp = await s_http.SendAsync(req, System.Net.Http.HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(true);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"HTTP {(int)resp.StatusCode}，请先登录雨课堂后重试");

        var suggested = ChaoxingApiClient.TryExtractContentDispositionFileName(resp);
        var bytes = await ChaoxingApiClient.ReadBoundedBytesAsync(resp.Content, 80L * 1024 * 1024, ct).ConfigureAwait(true);
        return (bytes, suggested);
    }

    internal static string ResolveFinalAttachmentFileName(string originalName, string? suggestedName)
    {
        var orig = (originalName ?? string.Empty).Trim();
        var sug = (suggestedName ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(sug)) return string.IsNullOrWhiteSpace(orig) ? "attachment" : orig;

        var origHasExt = Path.HasExtension(orig);
        var sugHasExt = Path.HasExtension(sug);
        if (!origHasExt && sugHasExt) return sug;
        if (string.IsNullOrWhiteSpace(orig) || orig.StartsWith("公告附件_", StringComparison.Ordinal))
            return sug;
        return orig;
    }

    internal static string BuildLocalAttachmentPath(string saveDir, string url, string fileName)
    {
        var cleanName = SanitizeAttachmentFileName(fileName);
        var ext = Path.GetExtension(cleanName);
        var stem = Path.GetFileNameWithoutExtension(cleanName);
        if (stem.Length > 60) stem = stem[..60].TrimEnd('.', ' ');
        if (string.IsNullOrWhiteSpace(stem)) stem = "attachment";

        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(url ?? string.Empty));
        var shortHash = Convert.ToHexString(hashBytes.AsSpan(0, 3)).ToLowerInvariant();
        return Path.Combine(saveDir, $"{stem}_{shortHash}{ext}");
    }

    private static string SanitizeAttachmentFileName(string? raw)
    {
        var name = Path.GetFileName((raw ?? string.Empty).Trim());
        if (string.IsNullOrWhiteSpace(name)) return "attachment";

        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            if (Array.IndexOf(invalid, ch) >= 0 || char.IsControl(ch))
                sb.Append('_');
            else
                sb.Append(ch);
        }

        var cleaned = sb.ToString().Trim().Trim('.');
        return string.IsNullOrWhiteSpace(cleaned) ? "attachment" : cleaned;
    }
}
