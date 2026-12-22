using System;
using System.IO;

namespace UniversityTodos.Services;

/// <summary>教务与信息门户诊断日志（只在 UNIVERSITYTODOS_JW_DEBUG=1 时落盘）。</summary>
public static class JwLog
{
    public static bool DebugEnabled { get; set; } =
        Environment.GetEnvironmentVariable("UNIVERSITYTODOS_JW_DEBUG") == "1";

    public static void Log(string message)
    {
        if (!DebugEnabled) return;
        try
        {
            var path = Path.Combine(AppPaths.DataDirectory, "jw-import.log");
            File.AppendAllText(path, $"[{DateTime.Now:HH:mm:ss.fff}] {message}{Environment.NewLine}");
        }
        catch (Exception)
        {
            // 日志失败不能影响功能。
        }
    }
}
