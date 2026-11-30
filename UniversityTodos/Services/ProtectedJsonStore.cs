using System;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;

namespace UniversityTodos.Services;

/// <summary>
/// 统一的加密 JSON 持久化核心：
/// <list type="bullet">
/// <item><b>全平台加密</b>：Windows 走 DPAPI，Android 走 <see cref="CredentialStore.ProtectOverride"/>（AndroidKeyStore AES-GCM）；</item>
/// <item><b>原子落盘 + 并发串行</b>：按文件路径加锁，写随机后缀 <c>.tmp</c> 后原子 <c>File.Move</c> 替换，避免并发覆盖或半截文件；</item>
/// <item><b>内存清零</b>：明文字节数组在 <c>finally</c> 中通过 <see cref="CryptographicOperations.ZeroMemory"/> 清零。</item>
/// </list>
/// </summary>
internal static class ProtectedJsonStore
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> FileLocks =
        new(StringComparer.OrdinalIgnoreCase);

    private static SemaphoreSlim GetLock(string path) =>
        FileLocks.GetOrAdd(Path.GetFullPath(path), static _ => new SemaphoreSlim(1, 1));

    internal static bool CanProtect(Func<byte[], byte[]>? customProtect = null) =>
        customProtect is not null || CredentialStore.SupportsSecureStorage;

    internal static async Task<T?> LoadAsync<T>(
        string path,
        JsonTypeInfo<T> typeInfo,
        bool allowPlaintext,
        Action<Exception>? onError = null,
        Func<byte[], byte[]>? customUnprotect = null,
        CancellationToken ct = default) where T : class
    {
        if (!File.Exists(path)) return null;
        if (!allowPlaintext && !CanProtect(customUnprotect)) return null;

        var gate = GetLock(path);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!File.Exists(path)) return null;
            var text = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("protected", out var flag)
                && flag.ValueKind == JsonValueKind.True)
            {
                if (!CanProtect(customUnprotect)) return null;
                var b64 = root.TryGetProperty("data", out var dataElement) ? dataElement.GetString() : null;
                if (string.IsNullOrWhiteSpace(b64)) return null;

                var protectedBytes = Convert.FromBase64String(b64);
                var plain = UnprotectBytes(protectedBytes, customUnprotect);
                try
                {
                    return JsonSerializer.Deserialize(Encoding.UTF8.GetString(plain), typeInfo);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(plain);
                }
            }

            if (!allowPlaintext) return null;
            return JsonSerializer.Deserialize(text, typeInfo);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException
                                       or FormatException or Win32Exception or ExternalException
                                       or CryptographicException or ArgumentException)
        {
            onError?.Invoke(ex);
            return null;
        }
        finally
        {
            gate.Release();
        }
    }

    internal static async Task<(bool Encrypted, int Length)> SaveAsync<T>(
        string path,
        T value,
        JsonTypeInfo<T> typeInfo,
        bool allowPlaintextFallback,
        Func<byte[], byte[]>? customProtect = null,
        CancellationToken ct = default) where T : class
    {
        var canProtect = CanProtect(customProtect);
        if (!canProtect && !allowPlaintextFallback)
            throw new PlatformNotSupportedException("当前平台不支持加密凭据/会话保存");

        var payload = JsonSerializer.Serialize(value, typeInfo);
        var encrypted = false;
        string text;

        if (canProtect)
        {
            var plain = Encoding.UTF8.GetBytes(payload);
            try
            {
                var blob = ProtectBytes(plain, customProtect);
                text = JsonSerializer.Serialize(
                    new SessionStore.ProtectedEnvelope { Data = Convert.ToBase64String(blob) },
                    AppJsonContext.Default.ProtectedEnvelope);
                encrypted = true;
            }
            catch (Exception ex) when (allowPlaintextFallback
                                       && ex is Win32Exception or ExternalException or CryptographicException)
            {
                StartupLog.Write(
                    $"{DateTimeOffset.Now:O} WARN: 加密保存 {Path.GetFileName(path)} 失败，已降级明文：{ex.GetType().Name}: {ex.Message}");
                text = payload;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
            }
        }
        else
        {
            text = payload;
        }

        var gate = GetLock(path);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        string? tempPath = null;
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
            await File.WriteAllTextAsync(tempPath, text, ct).ConfigureAwait(false);
            File.Move(tempPath, path, overwrite: true);
            tempPath = null;
            return (encrypted, text.Length);
        }
        finally
        {
            if (tempPath is not null)
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
            gate.Release();
        }
    }

    internal static async Task ClearAsync(string path, bool swallowIoError = true, CancellationToken ct = default)
    {
        var gate = GetLock(path);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException) when (swallowIoError)
        {
            // 删除失败不影响本次运行。
        }
        finally
        {
            gate.Release();
        }
    }

    private static byte[] ProtectBytes(byte[] plain, Func<byte[], byte[]>? customProtect)
    {
        if (customProtect is not null) return customProtect(plain);
        return OperatingSystem.IsWindows()
            ? Dpapi.Protect(plain)
            : CredentialStore.ProtectOverride!(plain);
    }

    private static byte[] UnprotectBytes(byte[] protectedBytes, Func<byte[], byte[]>? customUnprotect)
    {
        if (customUnprotect is not null) return customUnprotect(protectedBytes);
        return OperatingSystem.IsWindows()
            ? Dpapi.Unprotect(protectedBytes)
            : CredentialStore.UnprotectOverride!(protectedBytes);
    }
}
