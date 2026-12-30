using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using UniversityTodos.Models;

namespace UniversityTodos.Services;

/// <summary>
/// 自定义 OpenAI 兼容 API Key 的本地加密存储（<c>ai-parser-key.json</c>）。
/// Windows 走 DPAPI，Android 走 AndroidKeyStore AES-GCM，绝不写入 <c>settings.json</c> 且绝不参与云同步。
/// </summary>
public sealed class AiParserKeyStore
{
    private readonly string _path;

    public AiParserKeyStore(string? directory = null)
    {
        var dir = directory ?? AppPaths.DataDirectory;
        _path = Path.Combine(dir, "ai-parser-key.json");
    }

    public string Location => _path;

    public bool HasSavedKey => File.Exists(_path);

    public async Task<string?> LoadAsync(CancellationToken ct = default)
    {
        var file = await ProtectedJsonStore.LoadAsync(
            _path,
            AppJsonContext.Default.AiParserKeyFile,
            allowPlaintext: true,
            ct: ct).ConfigureAwait(false);
        var key = file?.ApiKey?.Trim();
        return string.IsNullOrWhiteSpace(key) ? null : key;
    }

    public async Task SaveAsync(string apiKey, CancellationToken ct = default)
    {
        var clean = (apiKey ?? string.Empty).Trim();
        if (clean.Length == 0)
        {
            await ClearAsync(ct).ConfigureAwait(false);
            return;
        }

        await ProtectedJsonStore.SaveAsync(
            _path,
            new AiParserKeyFile { ApiKey = clean },
            AppJsonContext.Default.AiParserKeyFile,
            allowPlaintextFallback: true,
            ct: ct).ConfigureAwait(false);
    }

    public Task ClearAsync(CancellationToken ct = default) =>
        ProtectedJsonStore.ClearAsync(_path, swallowIoError: true, ct: ct);
}
