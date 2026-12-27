using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace UniversityTodos.Services;

/// <summary>
/// 进程内按规范路径串行化的原子落盘工具。
/// <para>
/// 解决多个 Store 实例（例如主界面与安卓小组件、防抖保存与手动保存）并发写同一 JSON 文件时的
/// 共享 <c>.tmp</c> 冲突与旧快照反写问题：同一路径共用一把静态 <see cref="SemaphoreSlim"/>，
/// 且每次写入使用带随机后缀的独立临时文件并原子 <see cref="File.Move(string, string, bool)"/>。
/// </para>
/// </summary>
public static class AtomicFileStore
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates =
        new(StringComparer.OrdinalIgnoreCase);

    public static SemaphoreSlim GetGate(string path)
    {
        var full = Path.GetFullPath(path);
        return Gates.GetOrAdd(full, static _ => new SemaphoreSlim(1, 1));
    }

    public static async Task WriteTextAsync(
        string path,
        Func<string> serialize,
        CancellationToken ct = default)
    {
        var gate = GetGate(path);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (DataCompatibility.IsReadOnly) return;
            var json = serialize();
            await WriteTextUnlockedAsync(path, json, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public static async Task WriteTextUnlockedAsync(
        string path,
        string content,
        CancellationToken ct = default)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(tmp, content, ct).ConfigureAwait(false);
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tmp)) File.Delete(tmp);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    public static void WriteTextSync(string path, Func<string> serialize)
    {
        var gate = GetGate(path);
        gate.Wait();
        try
        {
            if (DataCompatibility.IsReadOnly) return;
            var json = serialize();
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(tmp, json);
                File.Move(tmp, path, overwrite: true);
            }
            finally
            {
                try
                {
                    if (File.Exists(tmp)) File.Delete(tmp);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        finally
        {
            gate.Release();
        }
    }
}
