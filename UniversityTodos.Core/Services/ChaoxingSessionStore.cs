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

/// <summary>学习通（超星）的登录态文件。</summary>
public sealed class ChaoxingSessionFile
{
    /// <summary>登录成功后从 WebView 读出的整条 Cookie。</summary>
    [JsonPropertyName("cookie")] public string? CookieHeader { get; set; }

    /// <summary>超星用户 id（cookie 里的 _uid）。</summary>
    [JsonPropertyName("uid")] public string? Uid { get; set; }

    [JsonPropertyName("savedAt")] public DateTimeOffset SavedAt { get; set; }

    [JsonIgnore]
    public bool HasValue => !string.IsNullOrWhiteSpace(CookieHeader);
}

/// <summary>
/// 学习通登录态的持久化（chaoxing-session.json）。
/// 与雨课堂 <see cref="SessionStore"/> 同款策略：Windows 用 DPAPI 加密信封，
/// 非 Windows 明文；损坏/无法解密按「未登录」处理。
/// </summary>
public sealed class ChaoxingSessionStore
{
    private readonly string _dir;
    private readonly string _path;

    public ChaoxingSessionStore(string? directory = null)
    {
        _dir = directory ?? AppPaths.DataDirectory;
        _path = Path.Combine(_dir, "chaoxing-session.json");
    }

    public string Location => _path;

    public async Task<ChaoxingSessionFile?> LoadAsync(CancellationToken ct = default)
    {
        var file = await ProtectedJsonStore.LoadAsync(
            _path, AppJsonContext.Default.ChaoxingSessionFile, allowPlaintext: true, ct: ct).ConfigureAwait(false);
        return file is { HasValue: true } ? file : null;
    }

    public async Task SaveAsync(ChaoxingSessionFile file, CancellationToken ct = default)
    {
        await ProtectedJsonStore.SaveAsync(
            _path, file, AppJsonContext.Default.ChaoxingSessionFile, allowPlaintextFallback: true, ct: ct).ConfigureAwait(false);
    }

    public Task ClearAsync(CancellationToken ct = default) =>
        ProtectedJsonStore.ClearAsync(_path, swallowIoError: true, ct: ct);
}
