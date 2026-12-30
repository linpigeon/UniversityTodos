namespace UniversityTodos.Services;

/// <summary>
/// 平台相关操作的抽象，由各平台头（Desktop/Android/…）实现并在启动时注入
/// （<see cref="UniversityTodos.ViewModels.MainViewModel.PlatformServices"/>）。
/// 共享项目不直接调用 Process.Start 之类的平台 API。
/// <para>
/// 已知取舍：登录用的 <c>Avalonia.Controls.NativeWebView</c> 仍直接出现在共享项目里
/// ——LoginView.axaml 直接宿主该控件，MainViewModel.CompleteLoginAsync 的签名也接收它。
/// 彻底抽离需要把登录视图整体挪到 Desktop 头（共享项目只剩抽象），改动面大，
/// 本次刻意不做，留待需要支持无 WebView 的平台时再评估。
/// </para>
/// </summary>
public interface IPlatformServices
{
    /// <summary>
    /// 在系统默认浏览器中打开 URL。
    /// 实现应自行吞掉异常：打不开浏览器不影响应用其它功能。
    /// </summary>
    void OpenUrl(string url);

    /// <summary>
    /// 尝试在雨课堂 App 中打开作业链接（仅移动端有意义）。返回 false = 未安装或失败，
    /// 调用方应回落到 <see cref="OpenUrl"/>。
    /// </summary>
    bool OpenInYktApp(string url) => false;

    /// <summary>当前平台是否支持直接拉起雨课堂 / 学习通 / 批改网原生客户端 App（仅 Android 为 true）。</summary>
    bool SupportsNativePlatformApps => false;

    /// <summary>
    /// 尝试直接跳转到对应来源的手机 App（雨课堂 / 学习通 / 批改网）。
    /// 返回 true 表示已成功拉起对应 App；返回 false 表示未安装或无法拉起，调用方可回落到网页。
    /// </summary>
    bool OpenInPlatformApp(Models.TodoSource source, string? url = null) => false;

    /// <summary>
    /// 打开应用内答题页**之前**的会话铺开（把雨课堂主域的 cookie 复制到答题子域）。
    /// <para>
    /// 存在的理由：移动外壳 <c>MobileShellView</c> 原本直接调用 Android 的
    /// <c>CookieManager</c>，于是它**只能编译进 Android 头**——而界面遮挡审计
    /// （<c>--androidcheck</c>，在桌面头离屏渲染手机尺寸）恰恰需要编译这同一个外壳。
    /// 把平台专属的那一句抽到这里，外壳就能留在共享项目里，两边编译的是同一份代码
    /// （否则审计的是副本，改一处漏一处，正是本仓库反复踩过的坑）。
    /// </para>
    /// <para>默认空实现：桌面/其它平台没有跨子域 cookie 这回事。</para>
    /// </summary>
    void PrepareExamWebSession() { }

    /// <summary>
    /// 将雨课堂会话 Cookie 同步写入平台 WebView（主要用于 Android 导入桌面端共享会话后直接免登打开雨课堂）。
    /// </summary>
    void SyncYktWebViewSession(YktSession session) { }

    /// <summary>
    /// 把导入或恢复的雨课堂会话同步写入平台原生 WebView 的 Cookie 存储（Android 端使用，
    /// 使跨端导入共享会话后应用内打开雨课堂与答题页同样免登录）。
    /// </summary>
    void SyncYktWebViewCookies(YktSession session) { }

    /// <summary>
    /// 「为安装更新而退出应用」。
    /// <para>
    /// 实现方应重写到本平台**正常的退出路径**上：桌面头要在退出前持久化小组件位置
    /// （见 <c>MainWindow.QuitForReal</c>），直接 <c>Shutdown()</c> 会丢掉那个位置。
    /// 默认实现是通用兜底：关闭 Avalonia 应用；非桌面生命周期下什么都不做。
    /// </para>
    /// </summary>
    void RequestExitForUpdate()
    {
        if (Avalonia.Application.Current?.ApplicationLifetime
            is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.Shutdown();
        }
    }

    /// <summary>当前平台是否支持「开机自启」。默认不支持（移动端没有这个概念）。</summary>
    bool SupportsAutoLaunch => false;

    /// <summary>
    /// 在系统文件管理器中打开一个目录。默认空实现：移动端没有「打开文件夹」。
    /// </summary>
    void OpenFolder(string path) { }

    /// <summary>
    /// 获取公告附件的默认本地保存目录（不存在时由调用方按需创建）。
    /// 桌面端优先用户下载目录子文件夹，Android 端落在 FileProvider 授权的缓存子目录。
    /// </summary>
    string GetAttachmentSaveDirectory() =>
        System.IO.Path.Combine(AppPaths.DataDirectory, "attachments");

    /// <summary>
    /// 使用系统默认应用打开已下载到本地的文件（如 PDF / Office 文档 / 图片 / 压缩包）。
    /// 返回 null 表示已成功调起系统应用，否则返回给用户看的原因。
    /// </summary>
    string? OpenLocalFile(string filePath) => "当前平台不支持直接打开本地文件";

    /// <summary>
    /// 用系统安装器打开已下载并校验的 APK。返回 null 表示已调起安装器，
    /// 否则是给用户看的原因；文件路径由平台实现转换为可授权读取的 URI。
    /// </summary>
    string? InstallApk(string filePath) => "当前平台不支持 APK 安装";

    /// <summary>
    /// 平台原生确认框（用于没有桌面 Window 的单视图平台，如 Android 的 AlertDialog）。
    /// 返回 null 表示当前平台未提供原生确认框，调用方按桌面 MessageBox 或安全默认值处理。
    /// </summary>
    System.Threading.Tasks.Task<bool>? ConfirmAsync(
        string title, string message, string confirmText = "确定", string cancelText = "取消") => null;

    /// <summary>
    /// 平台原生单按钮提示框（用于关键完成/错误通知，例如备份恢复完成前等待用户确认）。
    /// 返回 null 表示当前平台未提供原生提示框。
    /// </summary>
    System.Threading.Tasks.Task? AlertAsync(
        string title, string message, string okText = "确定") => null;

    /// <summary>
    /// 设置/取消开机自启。返回 null 表示成功，否则是给用户看的原因。
    /// <para>默认空实现：不支持该能力的平台不应被调用（调用方先看 <see cref="SupportsAutoLaunch"/>）。</para>
    /// </summary>
    string? SetAutoLaunch(bool enabled) => null;

    /// <summary>当前平台是否支持移动端后台推送与本地闹钟调度（仅 Android 为 true）。</summary>
    bool SupportsBackgroundPush => false;

    /// <summary>当前应用是否已豁免系统电池优化（桌面端恒为 true；Android 端读取 PowerManager）。</summary>
    bool IsBatteryOptimizationIgnored => true;

    /// <summary>跳转到系统电池优化设置页，引导用户设为「无限制」以提升后台提醒准时度。</summary>
    string? OpenBatteryOptimizationSettings() => null;

    /// <summary>
    /// 将共享层规划好的未来本地精准闹钟（课表/作业截止/每日逾期）与云端后台拉取开关同步给平台调度器
    /// （Android 端写入 AlarmManager + JobScheduler 并落盘以支持重启后自动恢复）。
    /// </summary>
    void SyncBackgroundReminders(
        System.Collections.Generic.IReadOnlyList<LocalAlarmSpec> alarms,
        bool cloudPullEnabled,
        int pullIntervalMinutes) { }

    /// <summary>当前平台是否支持原生系统桌面小组件（如 Android AppWidget）。</summary>
    bool SupportsHomeScreenWidgets => false;

    /// <summary>触发刷新所有已添加到系统桌面的原生小组件。</summary>
    void RefreshHomeWidgets() { }

    /// <summary>
    /// 请求系统桌面将指定类型的原生小组件固定到主屏幕（<c>"schedule"</c> 或 <c>"todo"</c>）。
    /// 返回 null 表示系统已受理弹窗请求，否则返回给用户看的原因或手工添加指引。
    /// </summary>
    string? RequestPinHomeWidget(string widgetKind) => "当前平台不支持系统桌面小组件";

    /// <summary>当前平台是否支持「通用课程实况通知」（含 Android 16 Live Updates 自动升级胶囊，仅 Android 为 true）。</summary>
    bool SupportsLiveClassNotification => false;

    /// <summary>当前系统是否已授权 Android 16+ 原生实况胶囊（API 36 以下恒返回 true，按通用常驻进度实况展示）。</summary>
    bool CanPostPromotedLiveUpdates => true;

    /// <summary>是否运行在支持原生 Live Updates 胶囊升级的 Android 16（API 36）及以上系统。</summary>
    bool IsAndroid16LiveUpdatesSupported => false;

    /// <summary>跳转到 Android 16+ 实况通知权限页（或通用应用通知设置页）。</summary>
    string? OpenLiveUpdatesPermissionSettings() => null;

    /// <summary>同步启动、更新或停止安卓课程实况通知（及可选云推送保活前台服务）。</summary>
    void SyncLiveClassNotification() { }
}
