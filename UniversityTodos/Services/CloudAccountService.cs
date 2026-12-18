using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media.Imaging;

namespace UniversityTodos.Services;

/// <summary>云账号 HTTP 请求异常，附带服务端返回的状态码与细分状态（如 rejected / expired / consumed）。</summary>
public sealed class CloudAuthApiException : Exception
{
    public HttpStatusCode StatusCode { get; }
    public string? ServerStatus { get; }

    public CloudAuthApiException(string message, HttpStatusCode statusCode, string? serverStatus = null)
        : base(message)
    {
        StatusCode = statusCode;
        ServerStatus = serverStatus;
    }
}

/// <summary>头像下载结果（支持 ETag 304 省流量缓存）。</summary>
public sealed record CloudAvatarDownloadResult(
    bool Found,
    bool NotModified,
    byte[]? Bytes,
    string? MimeType,
    string? Etag);

/// <summary>当前设备的识别画像（自动适配 Windows / Android / macOS / Linux / iOS）。</summary>
public sealed record CloudDeviceIdentity(
    string Platform,
    string DeviceName,
    string OsInfo,
    string AppVersion)
{
    public static CloudDeviceIdentity DetectCurrent()
    {
        string platform;
        string osInfo;
        string deviceName;

        var rawMachine = (Environment.MachineName ?? string.Empty).Trim();
        var usableMachine = !string.IsNullOrWhiteSpace(rawMachine)
                            && !string.Equals(rawMachine, "localhost", StringComparison.OrdinalIgnoreCase)
            ? rawMachine
            : string.Empty;

        if (OperatingSystem.IsAndroid())
        {
            platform = "android";
            var ver = Environment.OSVersion.Version;
            osInfo = ver.Major > 0 ? $"Android {ver.Major}" : "Android";
            deviceName = usableMachine.Length > 0 ? usableMachine : "Android 手机";
        }
        else if (OperatingSystem.IsWindows())
        {
            platform = "windows";
            var ver = Environment.OSVersion.Version;
            osInfo = ver.Build >= 22000 ? "Windows 11" : (ver.Major >= 10 ? "Windows 10" : "Windows");
            deviceName = usableMachine.Length > 0 ? usableMachine : "Windows 电脑";
        }
        else if (OperatingSystem.IsIOS())
        {
            platform = "ios";
            osInfo = "iOS";
            deviceName = usableMachine.Length > 0 ? usableMachine : "iOS 设备";
        }
        else if (OperatingSystem.IsMacOS())
        {
            platform = "macos";
            osInfo = "macOS";
            deviceName = usableMachine.Length > 0 ? usableMachine : "Mac";
        }
        else if (OperatingSystem.IsLinux())
        {
            platform = "linux";
            osInfo = "Linux";
            deviceName = usableMachine.Length > 0 ? usableMachine : "Linux 设备";
        }
        else
        {
            platform = "unknown";
            osInfo = RuntimeInformation.OSDescription.Trim();
            deviceName = usableMachine.Length > 0 ? usableMachine : "UniversityTodos 客户端";
        }

        if (osInfo.Length > 64) osInfo = osInfo[..64];
        if (deviceName.Length > 64) deviceName = deviceName[..64];

        var asmVer = typeof(CloudDeviceIdentity).Assembly.GetName().Version;
        var appVersion = asmVer is not null
            ? $"{asmVer.Major}.{asmVer.Minor}.{Math.Max(0, asmVer.Build)}"
            : "1.6.3";

        return new CloudDeviceIdentity(platform, deviceName, osInfo, appVersion);
    }
}

/// <summary>待审批注册票据加密持久化（应用重启后仍可自动轮询审批并领取令牌）。</summary>
public sealed class CloudPendingRegistrationStore
{
    private readonly string _path;

    public CloudPendingRegistrationStore(string? directory = null)
    {
        var dir = directory ?? AppPaths.DataDirectory;
        _path = Path.Combine(dir, "cloud-pending-registration.json");
    }

    public async Task<CloudPendingRegistrationFile?> LoadAsync(CancellationToken ct = default)
    {
        var file = await ProtectedJsonStore.LoadAsync(
            _path,
            AppJsonContext.Default.CloudPendingRegistrationFile,
            allowPlaintext: true,
            ct: ct).ConfigureAwait(false);
        if (file is null || string.IsNullOrWhiteSpace(file.Ticket) || string.IsNullOrWhiteSpace(file.ServerUrl))
            return null;
        return file;
    }

    public Task SaveAsync(CloudPendingRegistrationFile file, CancellationToken ct = default)
    {
        return ProtectedJsonStore.SaveAsync(
            _path,
            file,
            AppJsonContext.Default.CloudPendingRegistrationFile,
            allowPlaintextFallback: true,
            ct: ct);
    }

    public void Clear()
    {
        try
        {
            if (File.Exists(_path)) File.Delete(_path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>头像图片压缩、格式识别与本地缓存工具（控制体积在服务端 256 KB 上限内）。</summary>
public static class AvatarImageProcessor
{
    public const int MaxUploadBytes = 250 * 1024;
    private static readonly int[] TargetSizes = [256, 192, 160, 128, 96];

    public static string AvatarsDirectory => Path.Combine(AppPaths.DataDirectory, "avatars");

    public static string SniffMime(ReadOnlySpan<byte> data)
    {
        if (data.Length < 12) return string.Empty;
        if (data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47
            && data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A)
            return "image/png";
        if (data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
            return "image/jpeg";
        if (data[0] == 0x52 && data[1] == 0x49 && data[2] == 0x46 && data[3] == 0x46
            && data[8] == 0x57 && data[9] == 0x45 && data[10] == 0x42 && data[11] == 0x50)
            return "image/webp";
        return string.Empty;
    }

    public static string ExtensionForMime(string? mime) => (mime ?? string.Empty).ToLowerInvariant() switch
    {
        "image/jpeg" => ".jpg",
        "image/webp" => ".webp",
        _ => ".png",
    };

    /// <summary>
    /// 读取并规范化用户选择的图片，返回可直接上传且不超过 250 KB 的 PNG/JPEG/WebP 字节与 MIME。
    /// </summary>
    public static (byte[] Bytes, string MimeType, string Extension) PrepareAvatarBytes(byte[] rawBytes)
    {
        if (rawBytes is null || rawBytes.Length == 0)
            throw new InvalidOperationException("所选图片文件为空");

        using var srcStream = new MemoryStream(rawBytes, writable: false);
        using var decoded = new Bitmap(srcStream);
        var px = decoded.PixelSize;
        if (px.Width <= 0 || px.Height <= 0)
            throw new InvalidOperationException("无法识别的图片尺寸");

        var detectedMime = SniffMime(rawBytes);
        if (!string.IsNullOrEmpty(detectedMime)
            && rawBytes.Length <= MaxUploadBytes
            && px.Width <= 512
            && px.Height <= 512)
        {
            return (rawBytes, detectedMime, ExtensionForMime(detectedMime));
        }

        // 等比缩放为轻量 PNG，逐档收敛确保体积满足服务端 256 KB 限制
        foreach (var maxSide in TargetSizes)
        {
            var scale = Math.Min(1.0, (double)maxSide / Math.Max(px.Width, px.Height));
            var targetW = Math.Max(1, (int)Math.Round(px.Width * scale));
            var targetH = Math.Max(1, (int)Math.Round(px.Height * scale));
            using var scaled = decoded.CreateScaledBitmap(new PixelSize(targetW, targetH), BitmapInterpolationMode.HighQuality);
            using var outMs = new MemoryStream();
            scaled.Save(outMs, new PngBitmapEncoderOptions());
            if (outMs.Length <= MaxUploadBytes)
                return (outMs.ToArray(), "image/png", ".png");
        }

        throw new InvalidOperationException("图片体积过大，请选择更小或更简洁的图片");
    }

    /// <summary>将头像写入本地缓存目录并清理旧缓存文件（每次新文件名避免文件句柄占用）。</summary>
    public static string SaveToLocalCache(byte[] bytes, string? mimeType, string? previousPath = null)
    {
        var dir = AvatarsDirectory;
        Directory.CreateDirectory(dir);
        var ext = ExtensionForMime(mimeType);
        var dest = Path.Combine(dir, $"avatar-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}{ext}");
        File.WriteAllBytes(dest, bytes);
        CleanupOldCachedFiles(dest, previousPath);
        return dest;
    }

    public static void CleanupOldCachedFiles(string? keepPath = null, string? previousPath = null)
    {
        try
        {
            var dir = AvatarsDirectory;
            if (!Directory.Exists(dir)) return;
            foreach (var file in Directory.EnumerateFiles(dir, "avatar-*"))
            {
                if (!string.IsNullOrWhiteSpace(keepPath)
                    && string.Equals(file, keepPath, StringComparison.OrdinalIgnoreCase))
                    continue;
                try { File.Delete(file); } catch { }
            }
            if (!string.IsNullOrWhiteSpace(previousPath)
                && !string.Equals(previousPath, keepPath, StringComparison.OrdinalIgnoreCase)
                && previousPath.StartsWith(dir, StringComparison.OrdinalIgnoreCase)
                && File.Exists(previousPath))
            {
                try { File.Delete(previousPath); } catch { }
            }
        }
        catch { }
    }
}

/// <summary>UniversityTodos 统一云账号客户端（注册/审批领令牌/登录/配对码/个人资料与头像）。</summary>
public sealed class CloudAccountClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsClient;

    public CloudAccountClient(HttpMessageHandler? handler = null)
    {
        _http = handler is not null
            ? new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) }
            : new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        _ownsClient = true;
        var dev = CloudDeviceIdentity.DetectCurrent();
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"UniversityTodos/{dev.AppVersion} ({dev.OsInfo})");
    }

    public async Task<CloudAuthSessionResponse> RegisterAsync(
        string serverUrl,
        string username,
        string password,
        string displayName,
        string note,
        string deviceId,
        CancellationToken ct = default)
    {
        var baseUrl = CloudSyncProtocol.NormalizeServerUrl(serverUrl);
        var dev = CloudDeviceIdentity.DetectCurrent();
        var payload = new CloudAuthRegisterRequest
        {
            Username = (username ?? string.Empty).Trim(),
            Password = password ?? string.Empty,
            DisplayName = (displayName ?? string.Empty).Trim(),
            Note = (note ?? string.Empty).Trim(),
            DeviceId = (deviceId ?? string.Empty).Trim(),
            DeviceName = dev.DeviceName,
            Platform = dev.Platform,
            OsInfo = dev.OsInfo,
            AppVersion = dev.AppVersion,
        };
        var json = JsonSerializer.Serialize(payload, AppJsonContext.Default.CloudAuthRegisterRequest);
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/auth/register")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        EnsureSuccess(resp, body);
        return JsonSerializer.Deserialize(body, AppJsonContext.Default.CloudAuthSessionResponse)
               ?? throw new InvalidOperationException("服务端返回了空的注册响应");
    }

    public async Task<CloudAuthSessionResponse> ClaimRegistrationAsync(
        string serverUrl,
        string registrationTicket,
        CancellationToken ct = default)
    {
        var baseUrl = CloudSyncProtocol.NormalizeServerUrl(serverUrl);
        var dev = CloudDeviceIdentity.DetectCurrent();
        var payload = new CloudAuthClaimRequest
        {
            RegistrationTicket = (registrationTicket ?? string.Empty).Trim(),
            DeviceName = dev.DeviceName,
            Platform = dev.Platform,
            OsInfo = dev.OsInfo,
            AppVersion = dev.AppVersion,
        };
        var json = JsonSerializer.Serialize(payload, AppJsonContext.Default.CloudAuthClaimRequest);
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/auth/register/claim")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        EnsureSuccess(resp, body);
        return JsonSerializer.Deserialize(body, AppJsonContext.Default.CloudAuthSessionResponse)
               ?? throw new InvalidOperationException("服务端返回了空的审批查询响应");
    }

    public async Task<CloudAuthSessionResponse> LoginAsync(
        string serverUrl,
        string username,
        string password,
        string deviceId,
        CancellationToken ct = default)
    {
        var baseUrl = CloudSyncProtocol.NormalizeServerUrl(serverUrl);
        var dev = CloudDeviceIdentity.DetectCurrent();
        var payload = new CloudAuthLoginRequest
        {
            Username = (username ?? string.Empty).Trim(),
            Password = password ?? string.Empty,
            DeviceId = (deviceId ?? string.Empty).Trim(),
            DeviceName = dev.DeviceName,
            Platform = dev.Platform,
            OsInfo = dev.OsInfo,
            AppVersion = dev.AppVersion,
        };
        var json = JsonSerializer.Serialize(payload, AppJsonContext.Default.CloudAuthLoginRequest);
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/auth/login")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        EnsureSuccess(resp, body);
        return JsonSerializer.Deserialize(body, AppJsonContext.Default.CloudAuthSessionResponse)
               ?? throw new InvalidOperationException("服务端返回了空的登录响应");
    }

    public async Task<CloudAuthPairCodeResponse> CreatePairCodeAsync(
        string serverUrl,
        string token,
        CancellationToken ct = default)
    {
        var baseUrl = CloudSyncProtocol.NormalizeServerUrl(serverUrl);
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/auth/pair-code")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        EnsureSuccess(resp, body);
        return JsonSerializer.Deserialize(body, AppJsonContext.Default.CloudAuthPairCodeResponse)
               ?? throw new InvalidOperationException("服务端返回了空的配对码响应");
    }

    public async Task<CloudAuthSessionResponse> ExchangePairCodeAsync(
        string serverUrl,
        string pairCode,
        string deviceId,
        CancellationToken ct = default)
    {
        var baseUrl = CloudSyncProtocol.NormalizeServerUrl(serverUrl);
        var dev = CloudDeviceIdentity.DetectCurrent();
        var payload = new CloudAuthPairExchangeRequest
        {
            PairCode = (pairCode ?? string.Empty).Trim(),
            DeviceId = (deviceId ?? string.Empty).Trim(),
            DeviceName = dev.DeviceName,
            Platform = dev.Platform,
            OsInfo = dev.OsInfo,
            AppVersion = dev.AppVersion,
        };
        var json = JsonSerializer.Serialize(payload, AppJsonContext.Default.CloudAuthPairExchangeRequest);
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/auth/pair-exchange")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        EnsureSuccess(resp, body);
        return JsonSerializer.Deserialize(body, AppJsonContext.Default.CloudAuthSessionResponse)
               ?? throw new InvalidOperationException("服务端返回了空的配对兑换响应");
    }

    public async Task LogoutAsync(string serverUrl, string token, CancellationToken ct = default)
    {
        try
        {
            var baseUrl = CloudSyncProtocol.NormalizeServerUrl(serverUrl);
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/auth/logout")
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
            using var _ = await _http.SendAsync(req, ct).ConfigureAwait(false);
        }
        catch
        {
            // 退出登录时的网络失败不阻断本机清理
        }
    }

    public async Task<CloudAuthMeResponse> GetMeAsync(
        string serverUrl,
        string token,
        CancellationToken ct = default)
    {
        var baseUrl = CloudSyncProtocol.NormalizeServerUrl(serverUrl);
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/v1/auth/me");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        EnsureSuccess(resp, body);
        return JsonSerializer.Deserialize(body, AppJsonContext.Default.CloudAuthMeResponse)
               ?? throw new InvalidOperationException("服务端返回了空的账号信息");
    }

    public async Task<CloudAuthProfileDto> UpdateProfileAsync(
        string serverUrl,
        string token,
        string displayName,
        string subtitle,
        CancellationToken ct = default)
    {
        var baseUrl = CloudSyncProtocol.NormalizeServerUrl(serverUrl);
        var payload = new CloudAuthUpdateProfileRequest
        {
            DisplayName = (displayName ?? string.Empty).Trim(),
            Subtitle = (subtitle ?? string.Empty).Trim(),
        };
        var json = JsonSerializer.Serialize(payload, AppJsonContext.Default.CloudAuthUpdateProfileRequest);
        using var req = new HttpRequestMessage(HttpMethod.Patch, $"{baseUrl}/v1/auth/profile")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        EnsureSuccess(resp, body);
        var parsed = JsonSerializer.Deserialize(body, AppJsonContext.Default.CloudAuthProfileResponse);
        return parsed?.Profile ?? throw new InvalidOperationException("服务端返回了空的个人资料");
    }

    public async Task<CloudAuthAvatarResponse> UploadAvatarAsync(
        string serverUrl,
        string token,
        byte[] imageBytes,
        string mimeType,
        CancellationToken ct = default)
    {
        var baseUrl = CloudSyncProtocol.NormalizeServerUrl(serverUrl);
        using var content = new ByteArrayContent(imageBytes);
        content.Headers.ContentType = new MediaTypeHeaderValue(string.IsNullOrWhiteSpace(mimeType) ? "image/png" : mimeType);
        using var req = new HttpRequestMessage(HttpMethod.Put, $"{baseUrl}/v1/auth/profile/avatar")
        {
            Content = content
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        EnsureSuccess(resp, body);
        return JsonSerializer.Deserialize(body, AppJsonContext.Default.CloudAuthAvatarResponse)
               ?? throw new InvalidOperationException("服务端返回了空的头像上传响应");
    }

    public async Task<CloudAvatarDownloadResult> DownloadAvatarAsync(
        string serverUrl,
        string token,
        string? ifNoneMatch = null,
        CancellationToken ct = default)
    {
        var baseUrl = CloudSyncProtocol.NormalizeServerUrl(serverUrl);
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/v1/auth/profile/avatar");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
        if (!string.IsNullOrWhiteSpace(ifNoneMatch))
            req.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch.Trim());

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.NotFound)
            return new CloudAvatarDownloadResult(false, false, null, null, null);
        if (resp.StatusCode == HttpStatusCode.NotModified)
            return new CloudAvatarDownloadResult(true, true, null, null, resp.Headers.ETag?.Tag ?? ifNoneMatch);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            EnsureSuccess(resp, errBody);
        }

        var bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        var mime = resp.Content.Headers.ContentType?.MediaType ?? AvatarImageProcessor.SniffMime(bytes);
        var etag = resp.Headers.ETag?.Tag;
        return new CloudAvatarDownloadResult(true, false, bytes, mime, etag);
    }

    public async Task<CloudAuthAvatarResponse> DeleteAvatarAsync(
        string serverUrl,
        string token,
        CancellationToken ct = default)
    {
        var baseUrl = CloudSyncProtocol.NormalizeServerUrl(serverUrl);
        using var req = new HttpRequestMessage(HttpMethod.Delete, $"{baseUrl}/v1/auth/profile/avatar");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        EnsureSuccess(resp, body);
        return JsonSerializer.Deserialize(body, AppJsonContext.Default.CloudAuthAvatarResponse)
               ?? new CloudAuthAvatarResponse { Ok = true, HasAvatar = false, AvatarUpdatedAt = 0 };
    }

    private static void EnsureSuccess(HttpResponseMessage resp, string body)
    {
        if (resp.IsSuccessStatusCode) return;
        string? serverMsg = null;
        string? serverStatus = null;
        try
        {
            var err = JsonSerializer.Deserialize(body, AppJsonContext.Default.CloudSyncErrorResponse);
            serverMsg = err?.Error;
            serverStatus = err?.Status;
        }
        catch (JsonException) { }

        var code = (int)resp.StatusCode;
        var detail = string.IsNullOrWhiteSpace(serverMsg) ? (resp.ReasonPhrase ?? $"HTTP {code}") : serverMsg;
        throw new CloudAuthApiException(detail, resp.StatusCode, serverStatus);
    }

    public void Dispose()
    {
        if (_ownsClient) _http.Dispose();
    }
}
