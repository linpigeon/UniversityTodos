using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace UniversityTodos.Services;

public sealed class WaterSessionCookie
{
    public string Name { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public string Domain { get; set; } = string.Empty;
    public string Path { get; set; } = "/";
    public bool Secure { get; set; }
    public bool HttpOnly { get; set; }
    public DateTime? ExpiresAt { get; set; }
}

public sealed class WaterSessionFile
{
    public int SchemaVersion { get; set; } = DataCompatibility.CurrentSchemaVersion;
    public List<WaterSessionCookie> Cookies { get; set; } = [];
    public DateTimeOffset SavedAt { get; set; }
}

public sealed class WaterSessionStore
{
    private readonly string _path;

    public WaterSessionStore(string? directory = null)
    {
        _path = Path.Combine(directory ?? AppPaths.DataDirectory, "water-session.json");
    }

    public string Location => _path;

    public async Task<WaterSessionFile?> LoadAsync(CancellationToken ct = default)
    {
        var file = await ProtectedJsonStore.LoadAsync(
            _path, AppJsonContext.Default.WaterSessionFile, allowPlaintext: false, ct: ct).ConfigureAwait(false);
        if (file is null) return null;
        DataCompatibility.Observe(file.SchemaVersion, _path);
        return file.Cookies.Count > 0 ? file : null;
    }

    public async Task SaveAsync(WaterSessionFile file, CancellationToken ct = default)
    {
        file.SavedAt = DateTimeOffset.Now;
        await ProtectedJsonStore.SaveAsync(
            _path, file, AppJsonContext.Default.WaterSessionFile, allowPlaintextFallback: false, ct: ct).ConfigureAwait(false);
    }

    public Task ClearAsync(CancellationToken ct = default) =>
        ProtectedJsonStore.ClearAsync(_path, swallowIoError: false, ct: ct);
}
