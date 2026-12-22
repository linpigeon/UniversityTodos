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
/// 批改网（pigai.org）的登录态文件。
/// <para>
/// 批改网只用 Cookie 认证：实测登录成功后服务端下发 <c>PHPSESSID</c> 与
/// <c>_JKU</c>（另有 <c>_JUKU_USER</c> 等附属项）。其中 <c>_JKU</c> 是可靠的
/// 「已登录」标志——凭据失效时受限页面不返回 302，而是照常返回 200 并渲染
/// 「使用此功能，请先登录」，所以只能靠这个 Cookie 判定，不能看状态码。
/// </para>
/// </summary>
public sealed class PigaiSessionFile
{
    /// <summary>整条 Cookie（含 HttpOnly 项：PHPSESSID 必须带上，否则会话不成立）。</summary>
    [JsonPropertyName("cookie")] public string? CookieHeader { get; set; }

    /// <summary>账号标识（Cookie <c>_JKU</c> 的值，通常是手机号/用户名），仅用于界面显示。</summary>
    [JsonPropertyName("account")] public string? Account { get; set; }

    [JsonPropertyName("savedAt")] public DateTimeOffset SavedAt { get; set; }

    [JsonIgnore]
    public bool HasValue => !string.IsNullOrWhiteSpace(CookieHeader);
}

/// <summary>
/// 批改网登录态的持久化（pigai-session.json）。
/// 与 <see cref="SessionStore"/>（雨课堂）、<see cref="ChaoxingSessionStore"/>（学习通）
/// 同款策略：Windows 用 DPAPI 加密信封，非 Windows 明文；损坏/无法解密按「未登录」处理。
/// </summary>
public sealed class PigaiSessionStore
{
    private readonly string _dir;
    private readonly string _path;

    public PigaiSessionStore(string? directory = null)
    {
        _dir = directory ?? AppPaths.DataDirectory;
        _path = Path.Combine(_dir, "pigai-session.json");
    }

    public string Location => _path;

    public async Task<PigaiSessionFile?> LoadAsync(CancellationToken ct = default)
    {
        var file = await ProtectedJsonStore.LoadAsync(
            _path,
            AppJsonContext.Default.PigaiSessionFile,
            allowPlaintext: true,
            onError: ex => PigaiSessionHelper.Log($"store: 读取会话失败 {ex.GetType().Name}: {ex.Message}"),
            ct: ct).ConfigureAwait(false);
        return file is { HasValue: true } ? file : null;
    }

    public async Task SaveAsync(PigaiSessionFile file, CancellationToken ct = default)
    {
        var (encrypted, length) = await ProtectedJsonStore.SaveAsync(
            _path, file, AppJsonContext.Default.PigaiSessionFile, allowPlaintextFallback: true, ct: ct).ConfigureAwait(false);
        // 落盘与否直接决定「重启后是否还算已登录」，但它在界面上看不出来，
        // 因此在诊断日志里明确记一行（只记路径与长度，不记内容）。
        PigaiSessionHelper.Log($"store: 已写入 {_path}（加密={encrypted}，{length} 字符）");
    }

    public Task ClearAsync(CancellationToken ct = default) =>
        ProtectedJsonStore.ClearAsync(_path, swallowIoError: true, ct: ct);
}
