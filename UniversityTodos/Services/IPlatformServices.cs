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
}

/// <summary>一条可由移动端本地闹钟（AlarmManager）离线准时触发的提醒计划。</summary>
public sealed class LocalAlarmSpec
{
    public string Id { get; set; } = string.Empty;
    public long TriggerAtUnixMs { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    public string Attribution { get; set; } = string.Empty;
}

/// <summary>
/// 外部链接安全校验：仅允许 <c>http</c> / <c>https</c> 绝对地址进入系统浏览器或 Shell 执行，
/// 防止来自外部接口的 <c>file://</c>、本地可执行文件路径或危险自定义协议被 <c>UseShellExecute</c> 拉起。
/// </summary>
public static class PlatformUrlValidator
{
    public static bool TryGetSafeWebUri(string? url, out System.Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!System.Uri.TryCreate(url.Trim(), System.UriKind.Absolute, out var parsed)) return false;
        if (!string.Equals(parsed.Scheme, System.Uri.UriSchemeHttp, System.StringComparison.OrdinalIgnoreCase)
            && !string.Equals(parsed.Scheme, System.Uri.UriSchemeHttps, System.StringComparison.OrdinalIgnoreCase))
            return false;
        uri = parsed;
        return true;
    }
}
