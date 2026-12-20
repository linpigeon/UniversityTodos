using System;

namespace UniversityTodos.Services;

/// <summary>接口调用失败。</summary>
public class YktApiException : Exception
{
    public YktApiException(string message, int? errorCode = null, Exception? inner = null)
        : base(message, inner)
    {
        ErrorCode = errorCode;
    }

    public int? ErrorCode { get; }
}

/// <summary>登录态失效，需要重新扫码登录。</summary>
public sealed class YktAuthExpiredException : YktApiException
{
    public YktAuthExpiredException(
        string message,
        int? errorCode = null,
        int? httpStatusCode = null,
        string? endpointPath = null,
        string? serverMessage = null)
        : base(message, errorCode)
    {
        HttpStatusCode = httpStatusCode;
        EndpointPath = SanitizeEndpointPath(endpointPath);
        ServerMessage = SanitizeServerMessage(serverMessage);
    }

    /// <summary>响应的 HTTP 状态码（例如 401、200）。</summary>
    public int? HttpStatusCode { get; }

    /// <summary>触发鉴权失败的接口路径（已去掉 query 参数，不含敏感凭据）。</summary>
    public string? EndpointPath { get; }

    /// <summary>服务端返回的脱敏错误短语（如 Session not exists）。</summary>
    public string? ServerMessage { get; }

    /// <summary>格式化为写入 <c>session-history.log</c> 的非敏感诊断明细。</summary>
    public string? FormatDiagnosticDetail()
    {
        var parts = new System.Collections.Generic.List<string>(3);
        if (!string.IsNullOrEmpty(EndpointPath)) parts.Add($"endpoint={EndpointPath}");
        if (HttpStatusCode is { } http) parts.Add($"http={http}");
        if (!string.IsNullOrEmpty(ServerMessage)) parts.Add($"errmsg={ServerMessage}");
        return parts.Count > 0 ? string.Join(' ', parts) : null;
    }

    private static string? SanitizeEndpointPath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var path = raw.Trim();
        var q = path.IndexOf('?');
        if (q >= 0) path = path[..q];
        path = path.Replace('\r', '_').Replace('\n', '_').Replace(' ', '_');
        return path.Length == 0 ? null : (path.Length <= 120 ? path : path[..120]);
    }

    private static string? SanitizeServerMessage(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var clean = System.Text.RegularExpressions.Regex.Replace(raw.Trim(), @"\s+", "_");
        if (clean.Length > 80) clean = clean[..80];
        return clean.Length == 0 ? null : clean;
    }
}
