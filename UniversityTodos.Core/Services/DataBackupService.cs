using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace UniversityTodos.Services;

/// <summary>
/// 数据备份与恢复（导出统一目录下的业务 JSON）。
/// <para>
/// 便携程序的数据只在本机，误删/换机/升级出问题时没有云端可回滚。
/// 这里只备份「用户自己的状态」：设置、登录态、待办缓存、自建待办、课表、本地标记与提醒状态；
/// 日志、WebView 缓存等一律不进包。
/// </para>
/// <para>
/// Windows 登录态和账密凭据是 DPAPI 密文，只能在同一台机器的同一 Windows 用户下解密；
/// Android 凭据同样依赖原 Keystore 密钥。换机、换用户或密钥不可用后需要重新登录并保存凭据。
/// </para>
/// </summary>
public static class DataBackupService
{
    /// <summary>备份包含的文件（顺序即写入顺序）。</summary>
    public static readonly IReadOnlyList<string> BusinessFiles =
    [
        "settings.json",
        "session.json",
        "chaoxing-session.json",
        "pigai-session.json",
        "todos.json",
        "manual-todos.json",
        "local-state.json",
        "reminder-state.json",
        "electricity.json",
        "electricity-reminder-state.json",
        "water.json",
        "water-session.json",
        "water-credentials.json",
        "chaoxing-credentials.json",
        "pigai-credentials.json",
        "schedule.json",
        "exams.json",
        "grades.json",
        "jw-profile.json",
        "jw-session.json",
    ];

    /// <summary>默认文件名（带时间戳，避免覆盖上一次备份）。</summary>
    public static string SuggestedFileName() => $"UniversityTodos-backup-{DateTime.Now:yyyyMMdd-HHmm}.zip";

    /// <summary>
    /// 把业务文件打包到 <paramref name="zipPath"/>，返回写入的文件数。
    /// 同目录下的旧备份不会被误打包（白名单固定）。
    /// </summary>
    public static int CreateBackup(string dataDirectory, string zipPath)
    {
        var dir = Path.GetFullPath(dataDirectory);
        var target = Path.GetFullPath(zipPath);
        var targetDir = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(targetDir)) Directory.CreateDirectory(targetDir);

        var count = 0;
        using (var zip = ZipFile.Open(target, ZipArchiveMode.Create))
        {
            foreach (var name in BusinessFiles)
            {
                var source = Path.Combine(dir, name);
                if (!File.Exists(source)) continue;
                if (string.Equals(name, "settings.json", StringComparison.OrdinalIgnoreCase))
                {
                    WriteSanitizedSettingsEntry(zip, source, name);
                }
                else
                {
                    zip.CreateEntryFromFile(source, name, CompressionLevel.Optimal);
                }
                count++;
            }
        }
        return count;
    }

    /// <summary>
    /// 备份导出 <c>settings.json</c> 时剥离纯本机隐私字段（如 <see cref="AppSettings.AiParserPersonalContext"/>），
    /// 避免含个人身份与固定安排的背景说明随配置备份文件外泄。
    /// </summary>
    private static void WriteSanitizedSettingsEntry(ZipArchive zip, string sourcePath, string entryName)
    {
        try
        {
            var raw = File.ReadAllText(sourcePath, Encoding.UTF8);
            var parsed = JsonSerializer.Deserialize(raw, AppJsonContext.Default.AppSettings);
            if (parsed is not null && !string.IsNullOrEmpty(parsed.AiParserPersonalContext))
            {
                parsed.AiParserPersonalContext = string.Empty;
                var sanitized = JsonSerializer.Serialize(parsed, AppJsonContext.Default.AppSettings);
                var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
                using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                writer.Write(sanitized);
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // 若原 settings.json 异常不可解析，退回原样打包以免阻断紧急备份。
        }

        zip.CreateEntryFromFile(sourcePath, entryName, CompressionLevel.Optimal);
    }

    /// <summary>
    /// 从备份恢复业务文件，返回恢复的文件数。
    /// <para>
    /// 只接受白名单里的**文件名**（忽略 zip 内路径），因此恶意 zip 无法写出数据目录。
    /// </para>
    /// </summary>
    public static int RestoreBackup(string zipPath, string dataDirectory)
    {
        var dir = Path.GetFullPath(dataDirectory);
        Directory.CreateDirectory(dir);

        var stagingDir = Path.Combine(
            Path.GetTempPath(), "UniversityTodos-restore-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stagingDir);

        var staged = new List<(string Name, string TempPath)>();
        var changed = new List<(string Target, string? BackupPath)>();
        try
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var zip = ZipFile.OpenRead(zipPath))
            {
                foreach (var entry in zip.Entries)
                {
                    // 只认白名单文件名：entry.Name 去掉目录部分，配合白名单即可杜绝路径穿越。
                    if (!BusinessFiles.Contains(entry.Name, StringComparer.OrdinalIgnoreCase)) continue;
                    if (!seen.Add(entry.Name))
                        throw new InvalidDataException($"备份中存在重复条目：{entry.Name}");

                    var name = BusinessFiles.Single(n =>
                        string.Equals(n, entry.Name, StringComparison.OrdinalIgnoreCase));
                    var tempPath = Path.Combine(stagingDir, name);
                    entry.ExtractToFile(tempPath, overwrite: false);
                    staged.Add((name, tempPath));
                }
            }

            foreach (var (name, tempPath) in staged)
            {
                var target = Path.Combine(dir, name);
                string? backupPath = null;
                if (File.Exists(target))
                {
                    backupPath = Path.Combine(stagingDir, "backup-" + name);
                    File.Copy(target, backupPath);
                }

                // 在写入前登记，目标被部分覆盖后抛出异常时也必须回滚。
                changed.Add((target, backupPath));
                var atomicTmp = $"{target}.{Guid.NewGuid():N}.restore.tmp";
                try
                {
                    File.Copy(tempPath, atomicTmp, overwrite: true);
                    File.Move(atomicTmp, target, overwrite: true);
                }
                finally
                {
                    try { if (File.Exists(atomicTmp)) File.Delete(atomicTmp); } catch { }
                }
            }

            // 清理不在备份包内的白名单业务文件及旧云同步游标状态，防止恢复后残留新数据或游标错位。
            var toRemove = BusinessFiles
                .Where(n => !seen.Contains(n))
                .Append("cloud-sync-state.json");
            foreach (var name in toRemove)
            {
                var target = Path.Combine(dir, name);
                if (!File.Exists(target)) continue;
                var backupPath = Path.Combine(stagingDir, "removed-" + name);
                File.Copy(target, backupPath, overwrite: true);
                changed.Add((target, backupPath));
                File.Delete(target);
            }

            return staged.Count;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            var rollbackErrors = new List<string>();
            for (var i = changed.Count - 1; i >= 0; i--)
            {
                var (target, backupPath) = changed[i];
                try
                {
                    if (backupPath is null)
                    {
                        if (File.Exists(target)) File.Delete(target);
                    }
                    else
                    {
                        File.Copy(backupPath, target, overwrite: true);
                    }
                }
                catch (Exception rollbackEx) when (rollbackEx is IOException or UnauthorizedAccessException)
                {
                    rollbackErrors.Add($"{Path.GetFileName(target)}：{rollbackEx.Message}");
                }
            }

            if (rollbackErrors.Count > 0)
                throw new IOException(
                    $"恢复失败，且回滚未完成：{ex.Message}；回滚失败：{string.Join("；", rollbackErrors)}", ex);
            throw new IOException($"恢复失败（已回滚本次改动）：{ex.Message}", ex);
        }
        finally
        {
            try { Directory.Delete(stagingDir, recursive: true); } catch { }
        }
    }

    /// <summary>恢复前把当前数据另存一份到临时目录，返回路径（失败返回 null）。</summary>
    public static string? BackupBeforeRestore(string dataDirectory)
    {
        try
        {
            var path = Path.Combine(Path.GetTempPath(),
                $"UniversityTodos-before-restore-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
            CreateBackup(dataDirectory, path);
            return path;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
