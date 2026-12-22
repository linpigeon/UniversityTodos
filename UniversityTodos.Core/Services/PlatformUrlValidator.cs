namespace UniversityTodos.Services;

/// <summary>
/// 外部链接安全校验：仅允许 <c>http</c> / <c>https</c> 绝对地址进入系统浏览器或 Shell 执行，
/// 防止来自外部接口的 <c>file://</c>、本地可执行文件路径或危险自定义协议被 <c>UseShellExecute</c> 拉起。
/// </summary>
public static class PlatformUrlValidator
{
    public static bool TryGetSafeWebUri(string? url, out System.Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!System.Uri.TryCreate(url.Trim(), System.UriKind.Absolute, out var parsed)) return false;
        if (!string.Equals(parsed.Scheme, System.Uri.UriSchemeHttp, System.StringComparison.OrdinalIgnoreCase)
            && !string.Equals(parsed.Scheme, System.Uri.UriSchemeHttps, System.StringComparison.OrdinalIgnoreCase))
            return false;
        uri = parsed;
        return true;
    }
}
