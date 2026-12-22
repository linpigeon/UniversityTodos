using System;
using System.IO;
using System.Linq;

namespace UniversityTodos.Services;

/// <summary>批改网纯逻辑诊断日志与会话构造辅助（无 Avalonia/WebView 依赖）。</summary>
public static class PigaiSessionHelper
{
    public static bool DebugLoggingEnabled { get; set; } =
        Environment.GetEnvironmentVariable("UNIVERSITYTODOS_PIGAI_DEBUG") == "1";

    internal static void Log(string message)
    {
        if (!DebugLoggingEnabled) return;
        try
        {
            File.AppendAllText(
                Path.Combine(AppPaths.DataDirectory, "pigai-login.log"),
                $"{DateTimeOffset.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
        catch (Exception)
        {
            // 日志失败不能影响登录。
        }
    }

    internal static PigaiSessionFile? BuildSessionFromVerifiedLogin(
        string? cookieHeader, Uri? source = null)
    {
        if (string.IsNullOrWhiteSpace(cookieHeader))
        {
            Log("session: pigai 域内没有任何 cookie");
            return null;
        }

        Log($"session: 采用探测确认过的登录态，cookie 项={DescribeCookies(cookieHeader)}" +
            (source is null ? string.Empty : $"，页面={source}"));

        return new PigaiSessionFile
        {
            CookieHeader = cookieHeader,
            Account = ExtractAccount(cookieHeader)
                      ?? source?.Host
                      ?? "批改网",
            SavedAt = DateTimeOffset.Now,
        };
    }

    internal static string? ExtractAccount(string cookieHeader)
    {
        foreach (var part in cookieHeader.Split(';'))
        {
            var kv = part.Split('=', 2);
            if (kv.Length == 2 && kv[0].Trim() == "_JKU")
            {
                var v = kv[1].Trim();
                if (!string.IsNullOrWhiteSpace(v)) return v;
            }
        }
        return null;
    }

    internal static string DescribeCookies(string cookieHeader)
    {
        var names = cookieHeader
            .Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2)[0].Trim())
            .Where(n => n.Length > 0);
        return string.Join(",", names);
    }
}
