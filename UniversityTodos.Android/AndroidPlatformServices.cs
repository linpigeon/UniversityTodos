using System;
using System.IO;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using UniversityTodos.Services;

namespace UniversityTodos.Android;

/// <summary>
/// Android 平台的 <see cref="IPlatformServices"/> 实现。
/// </summary>
internal sealed class AndroidPlatformServices : IPlatformServices
{
    /// <summary>雨课堂（长江雨课堂）App 的包名。</summary>
    private const string YktPackage = "com.xuetangx.ykt";

    /// <summary>超星学习通 App 的包名。</summary>
    private const string ChaoxingPackage = "com.chaoxing.mobile";

    /// <summary>批改网（句酷）常见 Android 包名候选。</summary>
    private static readonly string[] PigaiPackages =
    [
        "com.pigai.android",
        "com.jukuu.pigai",
        "org.pigai.app",
        "com.pigai.student",
    ];

    private static Context Ctx => Application.Context;

    public void OpenUrl(string url)
    {
        if (!PlatformUrlValidator.TryGetSafeWebUri(url, out var safeUri)) return;
        try
        {
            var intent = new Intent(Intent.ActionView, global::Android.Net.Uri.Parse(safeUri.AbsoluteUri));
            intent.AddFlags(ActivityFlags.NewTask);
            Ctx.StartActivity(intent);
        }
        catch (Exception)
        {
            // 打不开浏览器不影响应用其它功能。
        }
    }

    /// <summary>
    /// 把雨课堂主域的会话 cookie 铺到移动答题页所在的子域。
    /// <para>
    /// <c>sessionid</c> 是 <c>changjiang.yuketang.cn</c> 的 cookie；移动答题页在
    /// <c>changjiang-exam</c> 子域，域名不同的 host-only cookie 不会自动带过去。
    /// </para>
    /// </summary>
    public void PrepareExamWebSession()
    {
        try
        {
            var cm = global::Android.Webkit.CookieManager.Instance;
            var baseOrigin = YktUrls.CurrentBase;
            var raw = cm?.GetCookie(baseOrigin);
            if (cm is null || string.IsNullOrEmpty(raw)) return;

            var targetExamOrigin = baseOrigin.Equals(YktUrls.ChangjiangBase, StringComparison.OrdinalIgnoreCase)
                ? "https://changjiang-exam.yuketang.cn"
                : baseOrigin;

            foreach (var part in raw.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var pair = part.Trim();
                if (pair.Length == 0 || !pair.Contains('=')) continue;
                cm.SetCookie(targetExamOrigin, pair);
            }
            cm.Flush();
        }
        catch (Exception)
        {
            // 铺 cookie 失败的最坏结果是答题页要求重新登录，不该把外壳拖崩。
        }
    }

    private static string[] GetYktCookieOrigins(YktSession session)
    {
        var primary = YktUrls.NormalizeBaseUrl(session.BaseUrl);
        return primary.Equals(YktUrls.ChangjiangBase, StringComparison.OrdinalIgnoreCase)
            ? [primary, "https://changjiang-exam.yuketang.cn"]
            : [primary];
    }

    public void SyncYktWebViewSession(YktSession session)
    {
        try
        {
            var cm = global::Android.Webkit.CookieManager.Instance;
            if (cm is null || string.IsNullOrWhiteSpace(session.SessionId)) return;

            foreach (var host in GetYktCookieOrigins(session))
            {
                cm.SetCookie(host, $"sessionid={session.SessionId}; path=/; Secure; HttpOnly");
                if (!string.IsNullOrWhiteSpace(session.CsrfToken))
                    cm.SetCookie(host, $"csrftoken={session.CsrfToken}; path=/; Secure");
                if (!string.IsNullOrWhiteSpace(session.LoginType))
                    cm.SetCookie(host, $"login_type={session.LoginType}; path=/; Secure");
                if (session.UniversityId > 0)
                    cm.SetCookie(host, $"university_id={session.UniversityId}; path=/; Secure");
                cm.SetCookie(host, "django_language=zh-cn; path=/; Secure");
            }
            cm.Flush();
        }
        catch (Exception)
        {
            // 写入失败不影响接口同步。
        }
    }

    public void SyncYktWebViewCookies(YktSession session)
    {
        try
        {
            var cm = global::Android.Webkit.CookieManager.Instance;
            if (cm is null || string.IsNullOrWhiteSpace(session.SessionId)) return;

            foreach (var origin in GetYktCookieOrigins(session))
            {
                cm.SetCookie(origin, $"sessionid={session.SessionId}; Path=/; Secure; HttpOnly");
                if (!string.IsNullOrWhiteSpace(session.CsrfToken))
                    cm.SetCookie(origin, $"csrftoken={session.CsrfToken}; Path=/; Secure");
                if (!string.IsNullOrWhiteSpace(session.LoginType))
                    cm.SetCookie(origin, $"login_type={session.LoginType}; Path=/; Secure");
                if (session.UniversityId > 0)
                    cm.SetCookie(origin, $"university_id={session.UniversityId}; Path=/; Secure");
                cm.SetCookie(origin, "django_language=zh-cn; Path=/; Secure");
            }
            cm.Flush();
        }
        catch (Exception)
        {
            // 写入失败不影响原生 HTTP 客户端使用会话。
        }
    }

    /// <summary>
    /// 拉起雨课堂 App。雨课堂只注册了 <c>app://yuketang</c> 这一个深链入口
    /// （manifest 里没有 https applinks）；试卷类作业的路由参数按它推送通知的
    /// 内部路由格式附带（exam?classroomId=..&amp;examId=..）——当前版本实测只解析不跳转，
    /// 参数为前向兼容保留，App 忽略时会落在首页。
    /// </summary>
    public bool OpenInYktApp(string url)
    {
        try
        {
            var deepLink = "app://yuketang";
            // https://changjiang.yuketang.cn/v2/web/exam/{classroomId}/{examId}
            var m = System.Text.RegularExpressions.Regex.Match(
                url, @"/v2/web/exam/(\d+)/(\d+)");
            if (m.Success)
            {
                deepLink = $"app://yuketang/exam?classroomId={m.Groups[1].Value}&examId={m.Groups[2].Value}";
            }

            var intent = new Intent(Intent.ActionView, global::Android.Net.Uri.Parse(deepLink));
            intent.SetPackage(YktPackage);
            intent.AddFlags(ActivityFlags.NewTask);
            Ctx.StartActivity(intent);
            return true;
        }
        catch (Exception)
        {
            // 未安装雨课堂 / 其它异常：调用方回落浏览器。
            return false;
        }
    }

    public bool SupportsNativePlatformApps => true;

    public bool OpenInPlatformApp(Models.TodoSource source, string? url = null)
    {
        return source switch
        {
            Models.TodoSource.Ykt =>
                (!string.IsNullOrWhiteSpace(url) && OpenInYktApp(url))
                || OpenInYktApp(string.Empty)
                || TryLaunchPackage(YktPackage),

            Models.TodoSource.Chaoxing =>
                TryLaunchPackage(ChaoxingPackage)
                || TryLaunchScheme("cxstudy://", ChaoxingPackage),

            Models.TodoSource.Pigai =>
                TryLaunchAnyPackage(PigaiPackages),

            _ => false,
        };
    }

    private static bool TryLaunchAnyPackage(string[] packages)
    {
        foreach (var pkg in packages)
        {
            if (TryLaunchPackage(pkg))
                return true;
        }
        return false;
    }

    private static bool TryLaunchPackage(string packageName)
    {
        try
        {
            var launchIntent = Ctx.PackageManager?.GetLaunchIntentForPackage(packageName);
            if (launchIntent is null) return false;
            launchIntent.AddFlags(ActivityFlags.NewTask);
            Ctx.StartActivity(launchIntent);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool TryLaunchScheme(string uriString, string? packageName = null)
    {
        try
        {
            var intent = new Intent(Intent.ActionView, global::Android.Net.Uri.Parse(uriString));
            if (!string.IsNullOrWhiteSpace(packageName))
                intent.SetPackage(packageName);
            intent.AddFlags(ActivityFlags.NewTask);
            Ctx.StartActivity(intent);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public Task<bool>? ConfirmAsync(
        string title, string message, string confirmText = "确定", string cancelText = "取消")
    {
        var activity = MainActivity.CurrentActivity;
        if (activity is null) return Task.FromResult(false);

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        activity.RunOnUiThread(() =>
        {
            try
            {
                if (activity.IsFinishing || activity.IsDestroyed)
                {
                    tcs.TrySetResult(false);
                    return;
                }

                var builder = new AlertDialog.Builder(activity);
                builder.SetTitle(title);
                builder.SetMessage(message);
                builder.SetCancelable(true);
                builder.SetPositiveButton(confirmText, (_, _) => tcs.TrySetResult(true));
                builder.SetNegativeButton(cancelText, (_, _) => tcs.TrySetResult(false));
                builder.SetOnCancelListener(new DialogCancelListener(() => tcs.TrySetResult(false)));
                var dialog = builder.Create();
                dialog?.SetOnDismissListener(new DialogDismissListener(() => tcs.TrySetResult(false)));
                dialog?.Show();
            }
            catch (Exception)
            {
                tcs.TrySetResult(false);
            }
        });
        return tcs.Task;
    }

    public Task? AlertAsync(string title, string message, string okText = "确定")
    {
        var activity = MainActivity.CurrentActivity;
        if (activity is null) return Task.CompletedTask;

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        activity.RunOnUiThread(() =>
        {
            try
            {
                if (activity.IsFinishing || activity.IsDestroyed)
                {
                    tcs.TrySetResult(true);
                    return;
                }

                var builder = new AlertDialog.Builder(activity);
                builder.SetTitle(title);
                builder.SetMessage(message);
                builder.SetCancelable(true);
                builder.SetPositiveButton(okText, (_, _) => tcs.TrySetResult(true));
                builder.SetOnCancelListener(new DialogCancelListener(() => tcs.TrySetResult(true)));
                var dialog = builder.Create();
                dialog?.SetOnDismissListener(new DialogDismissListener(() => tcs.TrySetResult(true)));
                dialog?.Show();
            }
            catch (Exception)
            {
                tcs.TrySetResult(true);
            }
        });
        return tcs.Task;
    }

    public void RequestExitForUpdate()
    {
        var activity = MainActivity.CurrentActivity;
        if (activity is not null)
        {
            activity.RunOnUiThread(() =>
            {
                try { activity.FinishAffinity(); } catch { }
                try { global::Android.OS.Process.KillProcess(global::Android.OS.Process.MyPid()); } catch { }
            });
        }
        else
        {
            try { global::Android.OS.Process.KillProcess(global::Android.OS.Process.MyPid()); } catch { }
        }
    }

    private sealed class DialogCancelListener(Action onCancel) : Java.Lang.Object, IDialogInterfaceOnCancelListener
    {
        public void OnCancel(IDialogInterface? dialog) => onCancel();
    }

    private sealed class DialogDismissListener(Action onDismiss) : Java.Lang.Object, IDialogInterfaceOnDismissListener
    {
        public void OnDismiss(IDialogInterface? dialog) => onDismiss();
    }

    public string? InstallApk(string filePath)
    {
        try
        {
            if (!File.Exists(filePath)) return "找不到已下载的 APK，请重新下载";

            if (OperatingSystem.IsAndroidVersionAtLeast(26)
                && Ctx.PackageManager is { } packageManager
                && !packageManager.CanRequestPackageInstalls())
            {
                var settings = new Intent(
                    global::Android.Provider.Settings.ActionManageUnknownAppSources,
                    global::Android.Net.Uri.Parse($"package:{Ctx.PackageName}"));
                settings.AddFlags(ActivityFlags.NewTask);
                Ctx.StartActivity(settings);
                return "请允许「大学事项综合待办」安装未知应用，然后返回并再次点击「下载并更新」；已下载的 APK 会继续保留";
            }

            // 强制确保 APK 落在 Context.CacheDir/UniversityTodos/update 下：
            // .NET 的 Path.GetTempPath() 在部分机型/系统版本上可能与 CacheDir 存在符号链接或目录差异，
            // 直接传给 FileProvider 会抛 IllegalArgumentException。
            var sharedFile = EnsureInFileProviderCache(filePath);
            var apkUri = global::AndroidX.Core.Content.FileProvider.GetUriForFile(
                Ctx, $"{Ctx.PackageName}.fileprovider", sharedFile);
            var install = new Intent(Intent.ActionView);
            install.SetDataAndType(apkUri, "application/vnd.android.package-archive");
            install.ClipData = ClipData.NewRawUri("APK", apkUri);
            install.AddFlags(ActivityFlags.NewTask | ActivityFlags.GrantReadUriPermission);
            Ctx.StartActivity(install);
            return null;
        }
        catch (Exception ex)
        {
            return $"无法调起系统安装器：{ex.Message}";
        }
    }

    private static Java.IO.File EnsureInFileProviderCache(string filePath)
    {
        var cacheDir = Ctx.CacheDir?.CanonicalPath ?? Ctx.CacheDir?.AbsolutePath;
        if (string.IsNullOrWhiteSpace(cacheDir))
            return new Java.IO.File(filePath);

        var targetDir = Path.Combine(cacheDir, "UniversityTodos", "update");
        Directory.CreateDirectory(targetDir);

        var srcJava = new Java.IO.File(filePath);
        var srcCanonical = srcJava.CanonicalPath ?? filePath;
        var targetPrefix = targetDir.EndsWith(Path.DirectorySeparatorChar)
            ? targetDir
            : targetDir + Path.DirectorySeparatorChar;
        if (srcCanonical.StartsWith(targetPrefix, StringComparison.Ordinal))
            return new Java.IO.File(srcCanonical);

        var fileName = Path.GetFileName(filePath);
        if (string.IsNullOrWhiteSpace(fileName)) fileName = "update.apk";
        var destPath = Path.Combine(targetDir, fileName);
        File.Copy(filePath, destPath, overwrite: true);
        return new Java.IO.File(destPath);
    }

    public string GetAttachmentSaveDirectory()
    {
        var cacheDir = Ctx.CacheDir?.CanonicalPath ?? Ctx.CacheDir?.AbsolutePath;
        if (!string.IsNullOrWhiteSpace(cacheDir))
            return Path.Combine(cacheDir, "UniversityTodos", "attachments");
        return Path.Combine(AppPaths.DataDirectory, "attachments");
    }

    public string? OpenLocalFile(string filePath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                return "找不到已下载的附件文件";

            var sharedFile = EnsureInAttachmentFileProviderCache(filePath);
            var contentUri = global::AndroidX.Core.Content.FileProvider.GetUriForFile(
                Ctx, $"{Ctx.PackageName}.fileprovider", sharedFile);
            var mime = ResolveMimeType(sharedFile.Name);

            var viewIntent = new Intent(Intent.ActionView);
            viewIntent.SetDataAndType(contentUri, mime);
            viewIntent.ClipData = ClipData.NewRawUri(sharedFile.Name, contentUri);
            viewIntent.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.NewTask);

            var chooser = Intent.CreateChooser(viewIntent, $"打开 {sharedFile.Name}");
            if (chooser is null)
                return "系统中没有可打开此文件的应用";
            chooser.AddFlags(ActivityFlags.NewTask);
            Ctx.StartActivity(chooser);
            return null;
        }
        catch (ActivityNotFoundException)
        {
            return "未找到可打开此类型文件的应用";
        }
        catch (Exception ex)
        {
            return $"无法打开附件：{ex.Message}";
        }
    }

    private static Java.IO.File EnsureInAttachmentFileProviderCache(string filePath)
    {
        var cacheDir = Ctx.CacheDir?.CanonicalPath ?? Ctx.CacheDir?.AbsolutePath;
        if (string.IsNullOrWhiteSpace(cacheDir))
            return new Java.IO.File(filePath);

        var targetDir = Path.Combine(cacheDir, "UniversityTodos", "attachments");
        Directory.CreateDirectory(targetDir);

        var srcJava = new Java.IO.File(filePath);
        var srcCanonical = srcJava.CanonicalPath ?? filePath;
        var targetPrefix = targetDir.EndsWith(Path.DirectorySeparatorChar)
            ? targetDir
            : targetDir + Path.DirectorySeparatorChar;
        if (srcCanonical.StartsWith(targetPrefix, StringComparison.Ordinal))
            return new Java.IO.File(srcCanonical);

        var fileName = Path.GetFileName(filePath);
        if (string.IsNullOrWhiteSpace(fileName)) fileName = "attachment";
        var destPath = Path.Combine(targetDir, fileName);
        File.Copy(filePath, destPath, overwrite: true);
        return new Java.IO.File(destPath);
    }

    private static string ResolveMimeType(string fileName)
    {
        var ext = Path.GetExtension(fileName).TrimStart('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(ext)) return "*/*";

        var known = ext switch
        {
            "pdf" => "application/pdf",
            "doc" => "application/msword",
            "docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            "xls" => "application/vnd.ms-excel",
            "xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            "ppt" => "application/vnd.ms-powerpoint",
            "pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
            "txt" or "md" or "csv" => "text/plain",
            "jpg" or "jpeg" => "image/jpeg",
            "png" => "image/png",
            "gif" => "image/gif",
            "webp" => "image/webp",
            "mp4" => "video/mp4",
            "mp3" => "audio/mpeg",
            "zip" => "application/zip",
            "rar" => "application/vnd.rar",
            "7z" => "application/x-7z-compressed",
            _ => null,
        };
        if (known is not null) return known;

        var fromSystem = global::Android.Webkit.MimeTypeMap.Singleton?.GetMimeTypeFromExtension(ext);
        return string.IsNullOrWhiteSpace(fromSystem) ? "*/*" : fromSystem;
    }

    public bool SupportsBackgroundPush => true;

    public bool IsBatteryOptimizationIgnored =>
        AndroidBackgroundPushManager.IsBatteryOptimizationIgnored(Ctx);

    public string? OpenBatteryOptimizationSettings() =>
        AndroidBackgroundPushManager.OpenBatteryOptimizationSettings(Ctx);

    public void SyncBackgroundReminders(
        System.Collections.Generic.IReadOnlyList<LocalAlarmSpec> alarms,
        bool cloudPullEnabled,
        int pullIntervalMinutes) =>
        AndroidBackgroundPushManager.Sync(Ctx, alarms, cloudPullEnabled, pullIntervalMinutes);

    public bool SupportsHomeScreenWidgets => true;

    public void RefreshHomeWidgets() =>
        Widgets.AndroidWidgetUpdater.RefreshAll(Ctx);

    public string? RequestPinHomeWidget(string widgetKind) =>
        Widgets.AndroidWidgetUpdater.RequestPin(Ctx, widgetKind);

    public bool SupportsLiveClassNotification => true;

    public bool IsAndroid16LiveUpdatesSupported =>
        AndroidLiveClassService.IsAndroid16LiveUpdatesSupported();

    public bool CanPostPromotedLiveUpdates =>
        AndroidLiveClassService.CanPostPromotedLiveUpdates(Ctx);

    public string? OpenLiveUpdatesPermissionSettings() =>
        AndroidLiveClassService.OpenLiveUpdatesPermissionSettings(Ctx);

    public void SyncLiveClassNotification() =>
        AndroidLiveClassService.Sync(Ctx);
}
