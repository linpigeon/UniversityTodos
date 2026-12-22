using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace UniversityTodos.Services;

public sealed class JwSessionCookie
{
    public string Name { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public string Domain { get; set; } = string.Empty;
    public string Path { get; set; } = "/";
    public bool Secure { get; set; }
    public bool HttpOnly { get; set; }
    public DateTime? ExpiresAt { get; set; }
}

public sealed class JwSessionFile
{
    public int SchemaVersion { get; set; } = DataCompatibility.CurrentSchemaVersion;
    public List<JwSessionCookie> Cookies { get; set; } = [];
    public DateTimeOffset SavedAt { get; set; }
}

public sealed class JwSessionStore
{
    private readonly string _path;

    public JwSessionStore(string? directory = null)
    {
        _path = Path.Combine(directory ?? AppPaths.DataDirectory, "jw-session.json");
    }

    public string Location => _path;

    public async Task<JwSessionFile?> LoadAsync(CancellationToken ct = default)
    {
        var file = await ProtectedJsonStore.LoadAsync(
            _path, AppJsonContext.Default.JwSessionFile, allowPlaintext: false, ct: ct).ConfigureAwait(false);
        if (file is null) return null;
        DataCompatibility.Observe(file.SchemaVersion, _path);
        return file.Cookies.Any(cookie => cookie.Name == "JSESSIONID") ? file : null;
    }

    public async Task SaveAsync(JwSessionFile file, CancellationToken ct = default)
    {
        file.SavedAt = DateTimeOffset.Now;
        await ProtectedJsonStore.SaveAsync(
            _path, file, AppJsonContext.Default.JwSessionFile, allowPlaintextFallback: false, ct: ct).ConfigureAwait(false);
    }

    public Task ClearAsync(CancellationToken ct = default) =>
        ProtectedJsonStore.ClearAsync(_path, swallowIoError: false, ct: ct);
}
