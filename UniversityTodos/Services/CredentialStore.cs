using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using UniversityTodos.Models;

namespace UniversityTodos.Services;

public sealed class CredentialStore
{
    internal sealed class CredentialEnvelope
    {
        [JsonPropertyName("protected")] public bool Protected { get; set; } = true;
        [JsonPropertyName("data")] public string Data { get; set; } = string.Empty;
    }

    public static Func<byte[], byte[]>? ProtectOverride { get; set; }
    public static Func<byte[], byte[]>? UnprotectOverride { get; set; }

    private readonly string _path;

    public CredentialStore(string fileName, string? directory = null)
    {
        if (string.IsNullOrWhiteSpace(fileName) || Path.GetFileName(fileName) != fileName)
            throw new ArgumentException("凭据文件名无效", nameof(fileName));
        _path = Path.Combine(directory ?? AppPaths.DataDirectory, fileName);
    }

    public string Location => _path;

    public static bool SupportsSecureStorage => OperatingSystem.IsWindows()
        || (ProtectOverride is not null && UnprotectOverride is not null);

    public async Task<CredentialFile?> LoadAsync(CancellationToken ct = default)
    {
        var file = await ProtectedJsonStore.LoadAsync(
            _path, AppJsonContext.Default.CredentialFile, allowPlaintext: false, ct: ct).ConfigureAwait(false);
        if (file is null) return null;
        DataCompatibility.Observe(file.SchemaVersion, _path);
        return string.IsNullOrWhiteSpace(file.Account) || string.IsNullOrEmpty(file.Password)
            ? null
            : file;
    }

    public async Task SaveAsync(CredentialFile file, CancellationToken ct = default)
    {
        file.SavedAt = DateTimeOffset.Now;
        await ProtectedJsonStore.SaveAsync(
            _path, file, AppJsonContext.Default.CredentialFile, allowPlaintextFallback: false, ct: ct).ConfigureAwait(false);
    }

    public Task ClearAsync(CancellationToken ct = default) =>
        ProtectedJsonStore.ClearAsync(_path, swallowIoError: false, ct: ct);
}
