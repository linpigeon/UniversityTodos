using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace UniversityTodos.Services;

/// <summary>热更新资源包中的单个高校适配器定义。</summary>
public sealed class RemoteSchoolAdapter
{
    [JsonPropertyName("adapterId")] public string AdapterId { get; set; } = string.Empty;
    [JsonPropertyName("adapterName")] public string AdapterName { get; set; } = string.Empty;
    [JsonPropertyName("category")] public string Category { get; set; } = "BACHELOR_AND_ASSOCIATE";
    [JsonPropertyName("assetJsPath")] public string AssetJsPath { get; set; } = string.Empty;
    [JsonPropertyName("importUrl")] public string ImportUrl { get; set; } = string.Empty;
    [JsonPropertyName("description")] public string Description { get; set; } = string.Empty;
    [JsonPropertyName("maintainer")] public string Maintainer { get; set; } = string.Empty;
    [JsonPropertyName("repo")] public string Repo { get; set; } = string.Empty;
    [JsonPropertyName("inlineScript")] public string InlineScript { get; set; } = string.Empty;
}

/// <summary>热更新资源包中的高校索引条目。</summary>
public sealed class RemoteSchoolEntry
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("initial")] public string Initial { get; set; } = string.Empty;
    [JsonPropertyName("resourceFolder")] public string ResourceFolder { get; set; } = string.Empty;
    [JsonPropertyName("adapters")] public List<RemoteSchoolAdapter> Adapters { get; set; } = [];
}

/// <summary>热更新资源包中的高校专属考试/成绩提取脚本规则。</summary>
public sealed class SchoolAcademicScriptRule
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("schoolName")] public string SchoolName { get; set; } = string.Empty;
    [JsonPropertyName("hostPattern")] public string HostPattern { get; set; } = string.Empty;
    [JsonPropertyName("examPagePath")] public string ExamPagePath { get; set; } = string.Empty;
    [JsonPropertyName("gradePagePath")] public string GradePagePath { get; set; } = string.Empty;
    [JsonPropertyName("examScript")] public string ExamScript { get; set; } = string.Empty;
    [JsonPropertyName("gradeScript")] public string GradeScript { get; set; } = string.Empty;
    [JsonPropertyName("note")] public string Note { get; set; } = string.Empty;
}

/// <summary>课表 / 考试 / 成绩独立热更新适配资源包（与程序本体更新完全分离）。</summary>
public sealed class AcademicRulesPack
{
    [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; set; } = 1;
    [JsonPropertyName("rulesVersion")] public string RulesVersion { get; set; } = "builtin";
    [JsonPropertyName("updatedAt")] public string UpdatedAt { get; set; } = string.Empty;
    [JsonPropertyName("changelog")] public string Changelog { get; set; } = string.Empty;
    [JsonPropertyName("extraSchools")] public List<RemoteSchoolEntry> ExtraSchools { get; set; } = [];
    [JsonPropertyName("examHeaderAliases")] public Dictionary<string, List<string>> ExamHeaderAliases { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    [JsonPropertyName("gradeHeaderAliases")] public Dictionary<string, List<string>> GradeHeaderAliases { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    [JsonPropertyName("schoolAcademicScripts")] public List<SchoolAcademicScriptRule> SchoolAcademicScripts { get; set; } = [];

    [JsonIgnore]
    public bool IsHotLoaded => !string.Equals(RulesVersion, "builtin", StringComparison.OrdinalIgnoreCase)
                               && !string.IsNullOrWhiteSpace(RulesVersion);

    [JsonIgnore]
    public int AliasCount =>
        (ExamHeaderAliases?.Values.Sum(v => v?.Count ?? 0) ?? 0)
        + (GradeHeaderAliases?.Values.Sum(v => v?.Count ?? 0) ?? 0);
}

/// <summary>服务端返回的轻量适配资源清单。</summary>
public sealed class AcademicRulesManifest
{
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; set; } = 1;
    [JsonPropertyName("rulesVersion")] public string RulesVersion { get; set; } = string.Empty;
    [JsonPropertyName("sha256")] public string Sha256 { get; set; } = string.Empty;
    [JsonPropertyName("changelog")] public string Changelog { get; set; } = string.Empty;
    [JsonPropertyName("extraSchoolsCount")] public int ExtraSchoolsCount { get; set; }
    [JsonPropertyName("aliasRulesCount")] public int AliasRulesCount { get; set; }
    [JsonPropertyName("scriptsCount")] public int ScriptsCount { get; set; }
    [JsonPropertyName("updatedAt")] public string UpdatedAt { get; set; } = string.Empty;
    [JsonPropertyName("downloadUrl")] public string DownloadUrl { get; set; } = string.Empty;
}

/// <summary>一次资源检查与热更新的执行结果。</summary>
public sealed record AcademicRulesUpdateResult(
    bool Success,
    bool Updated,
    string PreviousVersion,
    string CurrentVersion,
    string Changelog,
    string Message);

/// <summary>
/// 教务适配资源包（课表 / 考试 / 成绩）热更新管理器。
/// <para>
/// 完全独立于程序更新（<see cref="UpdateService"/>）：
/// 每次适配新高校或补充考试/成绩表头规则时，只需在服务端热发布新版资源包，
/// 客户端秒级拉取落盘并立即热生效，无需重新发版安装软件。
/// </para>
/// </summary>
public static class AcademicRulesService
{
    public const string DefaultBaseUrl = AdaptFeedbackService.DefaultEndpointBaseUrl;
    public const string HotfixRepoSlug = "hotfix";

    private static readonly object Gate = new();
    private static AcademicRulesPack? _current;

    private static readonly HttpClient SharedHttp = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    })
    {
        Timeout = TimeSpan.FromSeconds(15),
    };

    public static string DefaultPackPath => Path.Combine(AppPaths.DataDirectory, "academic-rules-pack.json");

    /// <summary>热更新资源包发生变化（更新成功或恢复默认）时触发。</summary>
    public static event Action<AcademicRulesPack>? PackUpdated;

    /// <summary>当前生效的适配资源包（首次访问时自动从本地缓存加载，不存在则回退内置基线）。</summary>
    public static AcademicRulesPack CurrentPack
    {
        get
        {
            lock (Gate)
            {
                _current ??= LoadFromDiskOrBaseline(DefaultPackPath);
                return _current;
            }
        }
    }

    /// <summary>在内存中直接应用一份资源包（供热更新完成或离线自检注入使用）。</summary>
    public static void ApplyPackInMemory(AcademicRulesPack pack)
    {
        ArgumentNullException.ThrowIfNull(pack);
        lock (Gate)
        {
            _current = pack;
        }
        try { PackUpdated?.Invoke(pack); } catch { /* 订阅方异常不影响热更新 */ }
    }

    /// <summary>从指定文件重新加载本地缓存资源包。</summary>
    public static AcademicRulesPack ReloadFromDisk(string? packPath = null)
    {
        var loaded = LoadFromDiskOrBaseline(string.IsNullOrWhiteSpace(packPath) ? DefaultPackPath : packPath);
        ApplyPackInMemory(loaded);
        return loaded;
    }

    /// <summary>删除本地热更新缓存，恢复为软件内置基线。</summary>
    public static AcademicRulesPack ResetToBuiltIn(string? packPath = null)
    {
        var path = string.IsNullOrWhiteSpace(packPath) ? DefaultPackPath : packPath;
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        var baseline = CreateBaselinePack();
        ApplyPackInMemory(baseline);
        return baseline;
    }

    /// <summary>面向用户展示的当前资源包状态摘要。</summary>
    public static string BuildStatusSummary(AcademicRulesPack? pack = null)
    {
        var p = pack ?? CurrentPack;
        if (!p.IsHotLoaded)
            return "当前使用软件内置基线（474 所高校索引 + 六大教务通用考试/成绩识别）";

        var parts = new List<string>();
        if (p.ExtraSchools.Count > 0) parts.Add($"热更新高校 {p.ExtraSchools.Count} 所");
        if (p.AliasCount > 0) parts.Add($"表头识别别名 {p.AliasCount} 项");
        if (p.SchoolAcademicScripts.Count > 0) parts.Add($"专属脚本 {p.SchoolAcademicScripts.Count} 套");
        var detail = parts.Count > 0 ? $"（{string.Join(" · ", parts)}）" : "（与内置基线一致）";
        return $"当前资源版本：{p.RulesVersion}{detail}";
    }

    /// <summary>检查远程适配资源更新；如有新版本（或 <paramref name="forceDownload"/>=true）立即下载落盘并热生效。</summary>
    public static async Task<AcademicRulesUpdateResult> CheckAndApplyUpdateAsync(
        string? baseUrl = null,
        HttpClient? http = null,
        string? packPath = null,
        bool forceDownload = false,
        CancellationToken ct = default)
    {
        var root = string.IsNullOrWhiteSpace(baseUrl) ? DefaultBaseUrl : baseUrl.Trim().TrimEnd('/');
        var path = string.IsNullOrWhiteSpace(packPath) ? DefaultPackPath : packPath;
        var client = http ?? SharedHttp;
        var prevVer = CurrentPack.RulesVersion;

        try
        {
            using var manifestReq = new HttpRequestMessage(HttpMethod.Get, $"{root}/v1/academic-rules/manifest");
            manifestReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var manifestResp = await client.SendAsync(manifestReq, HttpCompletionOption.ResponseContentRead, ct)
                .ConfigureAwait(false);
            if (!manifestResp.IsSuccessStatusCode)
            {
                return new AcademicRulesUpdateResult(
                    false, false, prevVer, prevVer, string.Empty,
                    $"检查适配资源失败（HTTP {(int)manifestResp.StatusCode}）");
            }

            var manifestJson = await manifestResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var manifest = JsonSerializer.Deserialize(manifestJson, AppJsonContext.Default.AcademicRulesManifest);
            if (manifest is null || !manifest.Ok || string.IsNullOrWhiteSpace(manifest.RulesVersion))
            {
                return new AcademicRulesUpdateResult(
                    false, false, prevVer, prevVer, string.Empty,
                    "适配资源清单格式异常，请稍后重试。");
            }

            if (manifest.SchemaVersion != 1)
            {
                return new AcademicRulesUpdateResult(
                    false, false, prevVer, prevVer, string.Empty,
                    $"适配资源包架构版本不受支持（schemaVersion={manifest.SchemaVersion}），请先更新应用。");
            }

            var expectedSha256 = (manifest.Sha256 ?? string.Empty).Trim();
            if (expectedSha256.Length != 64 || !expectedSha256.All(Uri.IsHexDigit))
            {
                return new AcademicRulesUpdateResult(
                    false, false, prevVer, prevVer, string.Empty,
                    "适配资源清单缺少有效的 SHA256 校验值，已拒绝加载以防篡改。");
            }

            if (!forceDownload
                && CurrentPack.IsHotLoaded
                && string.Equals(CurrentPack.RulesVersion, manifest.RulesVersion, StringComparison.OrdinalIgnoreCase))
            {
                return new AcademicRulesUpdateResult(
                    true, false, prevVer, prevVer, manifest.Changelog,
                    $"教务适配资源已是最新版本（{manifest.RulesVersion}）。");
            }

            var downloadPath = string.IsNullOrWhiteSpace(manifest.DownloadUrl)
                ? "/v1/academic-rules/latest"
                : manifest.DownloadUrl.Trim();
            if (!Uri.TryCreate(root, UriKind.Absolute, out var rootUri))
            {
                return new AcademicRulesUpdateResult(
                    false, false, prevVer, prevVer, string.Empty,
                    "适配资源服务地址无效。");
            }

            Uri? resolvedDownloadUri;
            if (downloadPath.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || downloadPath.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                if (!Uri.TryCreate(downloadPath, UriKind.Absolute, out resolvedDownloadUri))
                    return new AcademicRulesUpdateResult(false, false, prevVer, prevVer, string.Empty, "适配资源下载地址格式无效。");

                var sameOrigin = string.Equals(resolvedDownloadUri.Scheme, rootUri.Scheme, StringComparison.OrdinalIgnoreCase)
                                 && string.Equals(resolvedDownloadUri.Host, rootUri.Host, StringComparison.OrdinalIgnoreCase)
                                 && resolvedDownloadUri.Port == rootUri.Port;
                var isLocalHttp = string.Equals(resolvedDownloadUri.Scheme, "http", StringComparison.OrdinalIgnoreCase)
                                  && (string.Equals(resolvedDownloadUri.Host, "127.0.0.1", StringComparison.OrdinalIgnoreCase)
                                      || string.Equals(resolvedDownloadUri.Host, "localhost", StringComparison.OrdinalIgnoreCase));
                if (!sameOrigin || (!string.Equals(resolvedDownloadUri.Scheme, "https", StringComparison.OrdinalIgnoreCase) && !isLocalHttp))
                {
                    return new AcademicRulesUpdateResult(
                        false, false, prevVer, prevVer, string.Empty,
                        "已拦截不安全或跨域的适配资源下载地址。");
                }
            }
            else
            {
                resolvedDownloadUri = new Uri($"{root}/{downloadPath.TrimStart('/')}");
            }

            using var packReq = new HttpRequestMessage(HttpMethod.Get, resolvedDownloadUri);
            packReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var packResp = await client.SendAsync(packReq, HttpCompletionOption.ResponseContentRead, ct)
                .ConfigureAwait(false);
            if (!packResp.IsSuccessStatusCode)
            {
                return new AcademicRulesUpdateResult(
                    false, false, prevVer, prevVer, string.Empty,
                    $"下载适配资源包失败（HTTP {(int)packResp.StatusCode}）");
            }

            var packBytes = await packResp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            var actualSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(packBytes)).ToLowerInvariant();
            if (!string.Equals(actualSha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                return new AcademicRulesUpdateResult(
                    false, false, prevVer, prevVer, string.Empty,
                    "适配资源包 SHA256 完整性校验未通过，已拒绝加载并保留当前本地规则。");
            }

            var packJson = System.Text.Encoding.UTF8.GetString(packBytes);
            var downloaded = JsonSerializer.Deserialize(packJson, AppJsonContext.Default.AcademicRulesPack);
            if (downloaded is null || string.IsNullOrWhiteSpace(downloaded.RulesVersion))
            {
                return new AcademicRulesUpdateResult(
                    false, false, prevVer, prevVer, string.Empty,
                    "下载的适配资源包无效，已保留当前本地配置。");
            }

            NormalizePackInPlace(downloaded);
            SavePackAtomically(path, downloaded);
            ApplyPackInMemory(downloaded);

            var changeNote = string.IsNullOrWhiteSpace(downloaded.Changelog)
                ? string.Empty
                : $" · {downloaded.Changelog}";
            return new AcademicRulesUpdateResult(
                true, true, prevVer, downloaded.RulesVersion, downloaded.Changelog,
                $"已热更新教务适配资源至 {downloaded.RulesVersion}（免重启立即生效）{changeNote}");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return new AcademicRulesUpdateResult(
                false, false, prevVer, prevVer, string.Empty,
                "检查适配资源超时，已继续使用本地规则。");
        }
        catch (Exception ex)
        {
            return new AcademicRulesUpdateResult(
                false, false, prevVer, prevVer, string.Empty,
                $"适配资源更新失败：{ex.Message}");
        }
    }

    /// <summary>将热更新包中的表头别名与内置关键词合并，供 <see cref="UniversalAcademicParser"/> 实时使用。</summary>
    public static string[] MergeHeaderKeywords(string kind, string fieldKey, params string[] builtIn)
    {
        var pack = CurrentPack;
        var map = string.Equals(kind, "grade", StringComparison.OrdinalIgnoreCase)
            ? pack.GradeHeaderAliases
            : pack.ExamHeaderAliases;
        if (map is null || map.Count == 0) return builtIn;

        List<string>? extra = null;
        if (!map.TryGetValue(fieldKey, out extra))
        {
            foreach (var kv in map)
            {
                if (kv.Key.Equals(fieldKey, StringComparison.OrdinalIgnoreCase))
                {
                    extra = kv.Value;
                    break;
                }
            }
        }
        if (extra is null || extra.Count == 0) return builtIn;

        var merged = new List<string>(builtIn.Length + extra.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // 热更新别名排在前面或后面均可；放内置后作为增量补齐，保证不破坏已有高频命中优先级。
        foreach (var k in builtIn)
        {
            if (!string.IsNullOrWhiteSpace(k) && seen.Add(k)) merged.Add(k);
        }
        foreach (var k in extra)
        {
            var trimmed = k?.Trim();
            if (!string.IsNullOrWhiteSpace(trimmed) && seen.Add(trimmed)) merged.Add(trimmed);
        }
        return [.. merged];
    }

    /// <summary>按教务 URL 主机名查找热更新包中匹配的专属考试/成绩脚本规则。</summary>
    public static SchoolAcademicScriptRule? FindAcademicScriptForUrl(string? pageUrl)
    {
        if (string.IsNullOrWhiteSpace(pageUrl)) return null;
        var scripts = CurrentPack.SchoolAcademicScripts;
        if (scripts is null || scripts.Count == 0) return null;

        var host = Uri.TryCreate(pageUrl.Trim(), UriKind.Absolute, out var uri)
            ? uri.Host.ToLowerInvariant()
            : pageUrl.Trim().ToLowerInvariant();
        if (host.Length == 0) return null;

        foreach (var rule in scripts)
        {
            var pat = (rule.HostPattern ?? string.Empty).Trim().ToLowerInvariant();
            if (pat.Length == 0) continue;
            // 仅允许精确域名或合法子域名后缀匹配，杜绝 host.Contains 造成的邪恶子串碰撞（如 jw.edu.cn.evil.com）。
            if (host.Equals(pat, StringComparison.OrdinalIgnoreCase)
                || host.EndsWith("." + pat, StringComparison.OrdinalIgnoreCase))
            {
                return rule;
            }
        }
        return null;
    }

    /// <summary>将热更新包中的新增/更新高校转为标准 <see cref="SchoolIndexEntry"/> 列表，供高校索引优先合并。</summary>
    public static List<SchoolIndexEntry> GetExtraSchoolEntries()
    {
        var src = CurrentPack.ExtraSchools;
        if (src is null || src.Count == 0) return [];

        var list = new List<SchoolIndexEntry>(src.Count);
        foreach (var s in src)
        {
            if (string.IsNullOrWhiteSpace(s.Name) || s.Adapters is null || s.Adapters.Count == 0)
                continue;
            var id = string.IsNullOrWhiteSpace(s.Id) ? s.Name.Trim() : s.Id.Trim();
            var name = s.Name.Trim();
            var initial = string.IsNullOrWhiteSpace(s.Initial) ? "#" : s.Initial.Trim();
            var adapters = new List<SchoolAdapterEntry>(s.Adapters.Count);
            foreach (var a in s.Adapters)
            {
                var cat = (a.Category ?? string.Empty).Trim().ToUpperInvariant() switch
                {
                    "GENERAL_TOOL" => SchoolAdapterCategory.GeneralTool,
                    "POSTGRADUATE" => SchoolAdapterCategory.Postgraduate,
                    _ => SchoolAdapterCategory.BachelorAndAssociate,
                };
                adapters.Add(new SchoolAdapterEntry
                {
                    AdapterId = string.IsNullOrWhiteSpace(a.AdapterId) ? id : a.AdapterId.Trim(),
                    AdapterName = string.IsNullOrWhiteSpace(a.AdapterName) ? name : a.AdapterName.Trim(),
                    Category = cat,
                    AssetJsPath = (a.AssetJsPath ?? string.Empty).Trim(),
                    ImportUrl = (a.ImportUrl ?? string.Empty).Trim(),
                    Description = (a.Description ?? string.Empty).Trim(),
                    Maintainer = string.IsNullOrWhiteSpace(a.Maintainer) ? "热更新规则包" : a.Maintainer.Trim(),
                    SchoolId = id,
                    SchoolName = name,
                    ResourceFolder = (s.ResourceFolder ?? string.Empty).Trim(),
                    RepoSlug = string.IsNullOrWhiteSpace(a.Repo) ? HotfixRepoSlug : a.Repo.Trim(),
                    InlineScript = a.InlineScript ?? string.Empty,
                });
            }

            list.Add(new SchoolIndexEntry
            {
                Id = id,
                Name = name,
                Initial = initial,
                ResourceFolder = (s.ResourceFolder ?? string.Empty).Trim(),
                Adapters = adapters,
            });
        }
        return list;
    }

    private static AcademicRulesPack LoadFromDiskOrBaseline(string path)
    {
        if (File.Exists(path))
        {
            try
            {
                var text = File.ReadAllText(path, Encoding.UTF8);
                var parsed = JsonSerializer.Deserialize(text, AppJsonContext.Default.AcademicRulesPack);
                if (parsed is not null && !string.IsNullOrWhiteSpace(parsed.RulesVersion))
                {
                    NormalizePackInPlace(parsed);
                    return parsed;
                }
            }
            catch
            {
                // 缓存损坏时安全回退内置基线
            }
        }
        return CreateBaselinePack();
    }

    private static AcademicRulesPack CreateBaselinePack() => new()
    {
        SchemaVersion = 1,
        RulesVersion = "builtin",
        Changelog = "软件内置基线",
    };

    private static void NormalizePackInPlace(AcademicRulesPack pack)
    {
        pack.ExtraSchools ??= [];
        pack.ExamHeaderAliases ??= new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        pack.GradeHeaderAliases ??= new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        pack.SchoolAcademicScripts ??= [];
    }

    private static void SavePackAtomically(string path, AcademicRulesPack pack)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        var tmp = path + ".tmp";
        var json = JsonSerializer.Serialize(pack, AppJsonContext.Default.AcademicRulesPack);
        File.WriteAllText(tmp, json, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }
}
