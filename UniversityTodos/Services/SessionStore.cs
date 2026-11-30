using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace UniversityTodos.Services;

/// <summary>
/// 登录态与本地设置的持久化。
/// <para>
/// 存放在 <c>%LOCALAPPDATA%\UniversityTodos</c>。会话凭据等价于雨课堂登录凭证，
/// 因此 <c>session.json</c> 的落盘格式按平台区分：
/// </para>
/// <list type="bullet">
/// <item>
/// <b>Windows</b>：用 DPAPI（<c>CryptProtectData</c>，CurrentUser 作用域语义，
/// 见 <see cref="Dpapi"/>）加密后写
/// envelope JSON：<c>{ "protected": true, "data": "&lt;base64&gt;" }</c>。
/// 只有本机当前用户能解密，文件被拷走也无法复原凭据。
/// </item>
/// <item>
/// <b>非 Windows</b>（无 DPAPI）：回落为明文，顶层直接是 <see cref="SessionFile"/> 字段
/// （与加密前的旧格式一致）。在这些平台上请自行依赖 OS 的用户目录权限保护。
/// </item>
/// </list>
/// <para>
/// 向后兼容：<see cref="ISessionStore.LoadAsync"/> 仍能读取加密前的旧明文格式；
/// 读取成功后下一次 <see cref="ISessionStore.SaveAsync"/> 会自动升级为加密格式（Windows）。
/// </para>
/// </summary>
public interface ISessionStore
{
    Task<SessionFile?> LoadAsync(CancellationToken ct = default);
    Task SaveAsync(SessionFile file, CancellationToken ct = default);
    Task ClearAsync(CancellationToken ct = default);
    string Location { get; }
}

/// <inheritdoc />
public sealed class SessionStore : ISessionStore
{
    /// <summary>Windows 上落盘的加密信封格式。internal：源生成上下文需要引用它。</summary>
    internal sealed class ProtectedEnvelope
    {
        [JsonPropertyName("protected")] public bool Protected { get; set; } = true;
        [JsonPropertyName("data")] public string Data { get; set; } = string.Empty;
    }

    private readonly string _dir;
    private readonly string _path;

    public SessionStore(string? directory = null)
    {
        _dir = directory ?? AppPaths.DataDirectory;
        _path = Path.Combine(_dir, "session.json");
    }

    public string Location => _path;

    public async Task<SessionFile?> LoadAsync(CancellationToken ct = default)
    {
        var file = await ProtectedJsonStore.LoadAsync(
            _path, AppJsonContext.Default.SessionFile, allowPlaintext: true, ct: ct).ConfigureAwait(false);
        return file is { HasValue: true } ? file : null;
    }

    public async Task SaveAsync(SessionFile file, CancellationToken ct = default)
    {
        await ProtectedJsonStore.SaveAsync(
            _path, file, AppJsonContext.Default.SessionFile, allowPlaintextFallback: true, ct: ct).ConfigureAwait(false);
    }

    public Task ClearAsync(CancellationToken ct = default) =>
        ProtectedJsonStore.ClearAsync(_path, swallowIoError: true, ct: ct);
}

/// <summary>
/// 雨课堂会话的非敏感时间线。日志不包含 Cookie、姓名或接口响应，仅用于区分
/// 本地到期、服务端提前失效和数据目录变化。写日志失败不影响登录或同步。
/// </summary>
public static class SessionDiagnostics
{
    private const string LogName = "session-history.log";
    private const long MaxLogBytes = 256 * 1024;
    private static readonly object Gate = new();

    public static string LogPath => Path.Combine(AppPaths.DataDirectory, LogName);

    public static void Write(
        string eventName, SessionFile? file, string? detail = null, string? directory = null)
    {
        try
        {
            var targetDirectory = directory ?? AppPaths.DataDirectory;
            var logPath = Path.Combine(targetDirectory, LogName);
            static string Time(DateTimeOffset? value) => value?.ToString("O") ?? "-";
            var platform = OperatingSystem.IsAndroid() ? "Android"
                : OperatingSystem.IsWindows() ? "Windows"
                : "Other";
            var line = $"{DateTimeOffset.Now:O} event={eventName} platform={platform}"
                + $" data={targetDirectory} saved={Time(file?.SavedAt)}"
                + $" expires={Time(file?.ExpiresAt)} last-valid={Time(file?.LastValidatedAt)}"
                + $" last-auth-failure={Time(file?.LastAuthFailureAt)}"
                + $" auth-code={file?.LastAuthFailureCode?.ToString() ?? "-"}"
                + (string.IsNullOrWhiteSpace(detail) ? string.Empty : $" detail={detail}")
                + Environment.NewLine;

            lock (Gate)
            {
                Directory.CreateDirectory(targetDirectory);
                if (File.Exists(logPath) && new FileInfo(logPath).Length >= MaxLogBytes)
                    File.Move(logPath, logPath + ".old", overwrite: true);
                File.AppendAllText(logPath, line, Encoding.UTF8);
            }
        }
        catch
        {
            // 诊断通道不能反过来破坏业务链路。
        }
    }
}
