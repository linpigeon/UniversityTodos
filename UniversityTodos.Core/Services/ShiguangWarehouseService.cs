using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using UniversityTodos.Models;

namespace UniversityTodos.Services;

/// <summary>拾光适配仓库（<c>ShiGuangSchedule/shiguang_warehouse</c>）适配器类别，与 proto3 枚举编号严格一致。</summary>
public enum SchoolAdapterCategory
{
    Unknown = 0,
    GeneralTool = 1,
    BachelorAndAssociate = 2,
    Postgraduate = 3,
}

/// <summary>单个高校/工具适配器元数据。</summary>
public sealed class SchoolAdapterEntry
{
    public string AdapterId { get; init; } = string.Empty;
    public string AdapterName { get; init; } = string.Empty;
    public SchoolAdapterCategory Category { get; init; }
    public string AssetJsPath { get; init; } = string.Empty;
    public string ImportUrl { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string Maintainer { get; init; } = string.Empty;

    public string SchoolId { get; init; } = string.Empty;
    public string SchoolName { get; init; } = string.Empty;
    public string ResourceFolder { get; init; } = string.Empty;

    /// <summary>适配脚本所属开源仓库（如 <c>ShiGuangSchedule/shiguang_warehouse</c> 或 <c>Mutx163/qingyu_warehouse</c>）；为空表示无需拉取 JS，直接使用内置六大教务通用解析器。</summary>
    public string RepoSlug { get; init; } = ShiguangWarehouseService.DefaultRepoSlug;

    /// <summary>可选：来自热更新资源包的内联 JS 适配脚本（非空时无需外网拉取脚本，直接运行）。</summary>
    public string InlineScript { get; init; } = string.Empty;

    /// <summary>是否走内置六大教务通用解析器（只提供官方教务网址，无需拉取外部 JS 脚本）。</summary>
    public bool IsUniversalParserAdapter => string.IsNullOrWhiteSpace(AssetJsPath) && string.IsNullOrWhiteSpace(InlineScript);

    public bool HasImportUrl => !string.IsNullOrWhiteSpace(ImportUrl);

    public string CategoryLabel => Category switch
    {
        SchoolAdapterCategory.BachelorAndAssociate => "本科/专科",
        SchoolAdapterCategory.Postgraduate => "研究生",
        SchoolAdapterCategory.GeneralTool => "通用工具",
        _ => "教务适配",
    };

    public string SourceBadge => !string.IsNullOrWhiteSpace(InlineScript)
        || string.Equals(RepoSlug, AcademicRulesService.HotfixRepoSlug, StringComparison.OrdinalIgnoreCase)
        ? "热更新适配"
        : IsUniversalParserAdapter
            ? "内置通用解析"
            : string.Equals(RepoSlug, ShiguangWarehouseService.BuiltInRepoSlug, StringComparison.OrdinalIgnoreCase)
                ? "内置专属适配"
                : string.Equals(RepoSlug, ShiguangWarehouseService.QingyuRepoSlug, StringComparison.OrdinalIgnoreCase)
                    ? "轻屿适配"
                    : "拾光适配";

    public string MaintainerDisplay => string.IsNullOrWhiteSpace(Maintainer) ? string.Empty : $"维护：{Maintainer}";
}

/// <summary>索引中的一所高校或一个通用教务分组。</summary>
public sealed class SchoolIndexEntry
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Initial { get; init; } = string.Empty;
    public string ResourceFolder { get; init; } = string.Empty;
    public List<SchoolAdapterEntry> Adapters { get; init; } = [];

    public string InitialBadge => string.IsNullOrWhiteSpace(Initial) ? "#" : Initial.Trim().ToUpperInvariant()[..1];
    public string AdapterCountText => $"{Adapters.Count} 个适配";
    public bool IsGeneralGroup =>
        string.Equals(Id, "GLOBAL_TOOLS", StringComparison.OrdinalIgnoreCase)
        || Id.EndsWith("_jiaowu", StringComparison.OrdinalIgnoreCase)
        || Adapters.All(a => a.Category == SchoolAdapterCategory.GeneralTool);
}

/// <summary>解码后的完整高校适配索引。</summary>
public sealed class SchoolIndexData
{
    public int ProtocolVersion { get; init; }
    public string VersionId { get; init; } = string.Empty;
    public List<SchoolIndexEntry> Schools { get; init; } = [];
    public bool IsFromOnlineCache { get; init; }
}

/// <summary>拾光桥接脚本执行后回传的完整课表与作息数据包。</summary>
public sealed record ShiguangImportPayload(
    List<ScheduleItem> Items,
    List<PeriodSlot> Periods,
    string? TermStartDate,
    int? TotalWeeks,
    List<string> Warnings);

/// <summary>
/// 全国高校课表适配索引服务（兼容 MIT 开源仓库 <c>ShiGuangSchedule/shiguang_warehouse</c>）：
/// <list type="bullet">
///   <item>内置离线 Protobuf 索引快照（零依赖纯 C# wire 解码），首次打开零延迟搜索全国 300+ 所高校；</item>
///   <item>支持多镜像在线刷新最新 <c>school_index.pb</c> 并按需拉取/缓存高校 <c>.js</c> 适配脚本；</item>
///   <item>负责把 <c>shiguangBridge</c> 采集回来的课程、作息与学期配置 JSON 转换为本应用 <see cref="ScheduleItem"/>。</item>
/// </list>
/// </summary>
public static class ShiguangWarehouseService
{
    public const string DefaultRepoSlug = "ShiGuangSchedule/shiguang_warehouse";
    public const string QingyuRepoSlug = "Mutx163/qingyu_warehouse";
    public const string BuiltInRepoSlug = "builtin";

    private const string EmbeddedResourceName = "UniversityTodos.Assets.shiguang_school_index.pb";
    private const string ExtraDirectoryResourceName = "UniversityTodos.Assets.extra_schools_directory.json";
    private const string BuiltInAdapterPrefix = "UniversityTodos.Assets.adapters.";

    private static readonly string[] IndexMirrorUrls =
    [
        "https://raw.githubusercontent.com/ShiGuangSchedule/shiguang_warehouse/index-pb-release/school_index.pb",
        "https://cdn.jsdelivr.net/gh/ShiGuangSchedule/shiguang_warehouse@index-pb-release/school_index.pb",
        "https://ghfast.top/https://raw.githubusercontent.com/ShiGuangSchedule/shiguang_warehouse/index-pb-release/school_index.pb",
    ];

    private static string[] BuildScriptMirrorsForRepo(string repoSlug)
    {
        var slug = string.IsNullOrWhiteSpace(repoSlug) ? DefaultRepoSlug : repoSlug.Trim();
        return
        [
            $"https://raw.githubusercontent.com/{slug}/main/resources/",
            $"https://cdn.jsdelivr.net/gh/{slug}@main/resources/",
            $"https://ghfast.top/https://raw.githubusercontent.com/{slug}/main/resources/",
        ];
    }

    private static string CacheRoot => Path.Combine(AppPaths.DataDirectory, "shiguang");
    private static string CachedIndexPath => Path.Combine(CacheRoot, "school_index.pb");

    private static HttpClient CreateDefaultClient() => new()
    {
        Timeout = TimeSpan.FromSeconds(12),
        DefaultRequestHeaders = { { "User-Agent", "UniversityToDo/1.7 (ShiguangWarehouseClient)" } },
    };

    /// <summary>
    /// 同步加载本地缓存或内嵌的离线高校索引快照（0 网络依赖、毫秒级启动）。
    /// </summary>
    public static SchoolIndexData LoadLocalOrBundledIndex(string? cacheDirectory = null)
    {
        var indexPath = string.IsNullOrWhiteSpace(cacheDirectory)
            ? CachedIndexPath
            : Path.Combine(cacheDirectory, "school_index.pb");

        if (File.Exists(indexPath))
        {
            try
            {
                var bytes = File.ReadAllBytes(indexPath);
                var cached = DecodeProtobuf(bytes, isFromOnlineCache: true);
                if (cached.Schools.Count > 0) return MergeExtraDirectory(cached);
            }
            catch (Exception)
            {
                // 缓存损坏时静默回退到内置离线快照
            }
        }

        return LoadBundledIndex();
    }

    /// <summary>直接解码程序集内嵌的离线 <c>shiguang_school_index.pb</c> 并合并多源高校补充目录。</summary>
    public static SchoolIndexData LoadBundledIndex()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(EmbeddedResourceName);
        if (stream is null)
            return MergeExtraDirectory(new SchoolIndexData { ProtocolVersion = 2, VersionId = "empty", Schools = [] });

        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return MergeExtraDirectory(DecodeProtobuf(ms.ToArray(), isFromOnlineCache: false));
    }

    /// <summary>
    /// 合并内嵌的开源多源高校补充目录（<c>Mutx163/qingyu_warehouse</c> MIT 增量适配 +
    /// <c>WakeupSchedule_BUPT</c> Apache-2.0 去重高校网址目录）。
    /// 主索引已有的高校自动保留主索引的专属脚本，不重复出现。
    /// </summary>
    public static SchoolIndexData MergeExtraDirectory(SchoolIndexData primary)
    {
        var hotfixSchools = AcademicRulesService.GetExtraSchoolEntries();
        var extras = LoadExtraDirectorySchools();
        if (hotfixSchools.Count == 0 && extras.Count == 0) return primary;

        var merged = new List<SchoolIndexEntry>(hotfixSchools.Count + primary.Schools.Count + extras.Count);
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenNames = new HashSet<string>(StringComparer.Ordinal);

        // 1) 热更新资源包高校优先（允许覆盖同 Id/Name 的旧配置或新增外校适配）
        foreach (var hs in hotfixSchools)
        {
            merged.Add(hs);
            if (!string.IsNullOrWhiteSpace(hs.Id)) seenIds.Add(hs.Id);
            if (!string.IsNullOrWhiteSpace(hs.Name)) seenNames.Add(hs.Name);
        }

        // 2) 主索引（拾光 pb 快照）
        foreach (var s in primary.Schools)
        {
            if (seenNames.Contains(s.Name)) continue;
            if (!string.IsNullOrWhiteSpace(s.Id) && seenIds.Contains(s.Id)) continue;
            merged.Add(s);
            if (!string.IsNullOrWhiteSpace(s.Id)) seenIds.Add(s.Id);
            if (!string.IsNullOrWhiteSpace(s.Name)) seenNames.Add(s.Name);
        }

        // 3) 内置补充目录（轻屿 / WakeUp / 广东补充等）
        foreach (var ex in extras)
        {
            if (seenNames.Contains(ex.Name)) continue;
            if (!string.IsNullOrWhiteSpace(ex.Id) && seenIds.Contains(ex.Id)) continue;
            merged.Add(ex);
            seenNames.Add(ex.Name);
            if (!string.IsNullOrWhiteSpace(ex.Id)) seenIds.Add(ex.Id);
        }

        return new SchoolIndexData
        {
            ProtocolVersion = primary.ProtocolVersion,
            VersionId = primary.VersionId,
            Schools = merged,
            IsFromOnlineCache = primary.IsFromOnlineCache,
        };
    }

    private static List<SchoolIndexEntry> LoadExtraDirectorySchools()
    {
        var result = new List<SchoolIndexEntry>();
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ExtraDirectoryResourceName);
        if (stream is null) return result;

        try
        {
            using var doc = JsonDocument.Parse(stream);
            if (!doc.RootElement.TryGetProperty("schools", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return result;

            foreach (var s in arr.EnumerateArray())
            {
                if (s.ValueKind != JsonValueKind.Object) continue;
                var id = ReadJsonString(s, "id") ?? string.Empty;
                var name = ReadJsonString(s, "name") ?? string.Empty;
                var initial = ReadJsonString(s, "initial") ?? string.Empty;
                var folder = ReadJsonString(s, "resourceFolder") ?? string.Empty;
                if (string.IsNullOrWhiteSpace(name)) continue;

                var adapters = new List<SchoolAdapterEntry>();
                if (s.TryGetProperty("adapters", out var aArr) && aArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var a in aArr.EnumerateArray())
                    {
                        if (a.ValueKind != JsonValueKind.Object) continue;
                        var catStr = ReadJsonString(a, "category") ?? string.Empty;
                        var cat = catStr switch
                        {
                            "GENERAL_TOOL" => SchoolAdapterCategory.GeneralTool,
                            "POSTGRADUATE" => SchoolAdapterCategory.Postgraduate,
                            "BACHELOR_AND_ASSOCIATE" => SchoolAdapterCategory.BachelorAndAssociate,
                            _ => SchoolAdapterCategory.BachelorAndAssociate,
                        };
                        var jsPath = ReadJsonString(a, "assetJsPath") ?? string.Empty;
                        var repo = ReadJsonString(a, "repo") ?? string.Empty;
                        adapters.Add(new SchoolAdapterEntry
                        {
                            AdapterId = ReadJsonString(a, "adapterId") ?? id,
                            AdapterName = ReadJsonString(a, "adapterName") ?? name,
                            Category = cat,
                            AssetJsPath = jsPath,
                            ImportUrl = ReadJsonString(a, "importUrl") ?? string.Empty,
                            Description = ReadJsonString(a, "description") ?? string.Empty,
                            Maintainer = ReadJsonString(a, "maintainer") ?? string.Empty,
                            SchoolId = id,
                            SchoolName = name,
                            ResourceFolder = folder,
                            RepoSlug = repo,
                        });
                    }
                }

                if (adapters.Count > 0)
                {
                    result.Add(new SchoolIndexEntry
                    {
                        Id = id,
                        Name = name,
                        Initial = initial,
                        ResourceFolder = folder,
                        Adapters = adapters,
                    });
                }
            }
        }
        catch (JsonException)
        {
            // 内嵌补充目录解析异常时不阻断主索引
        }

        return result;
    }

    /// <summary>从开源仓库镜像拉取最新 <c>school_index.pb</c> 并写入本地缓存。</summary>
    public static async Task<(SchoolIndexData? Index, string? Error)> RefreshIndexAsync(
        HttpClient? client = null,
        string? cacheDirectory = null,
        CancellationToken ct = default)
    {
        var ownClient = client is null;
        client ??= CreateDefaultClient();
        var errors = new List<string>();
        try
        {
            foreach (var url in IndexMirrorUrls)
            {
                try
                {
                    using var resp = await client.GetAsync(url, ct).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode)
                    {
                        errors.Add($"{new Uri(url).Host}: HTTP {(int)resp.StatusCode}");
                        continue;
                    }

                    var bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                    var decoded = DecodeProtobuf(bytes, isFromOnlineCache: true);
                    if (decoded.Schools.Count == 0)
                    {
                        errors.Add($"{new Uri(url).Host}: 索引为空");
                        continue;
                    }

                    var targetDir = string.IsNullOrWhiteSpace(cacheDirectory) ? CacheRoot : cacheDirectory;
                    Directory.CreateDirectory(targetDir);
                    var targetFile = Path.Combine(targetDir, "school_index.pb");
                    var tmp = targetFile + ".tmp";
                    await File.WriteAllBytesAsync(tmp, bytes, ct).ConfigureAwait(false);
                    File.Move(tmp, targetFile, overwrite: true);
                    return (MergeExtraDirectory(decoded), null);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    errors.Add($"{new Uri(url).Host}: {ex.Message}");
                }
            }

            return (null, $"未能从镜像刷新高校索引（{string.Join("；", errors.Take(2))}），已继续使用本地快照。");
        }
        finally
        {
            if (ownClient) client.Dispose();
        }
    }

    /// <summary>按需获取指定适配器的 JS 源码（优先本地缓存，未命中时从多镜像拉取并缓存）。</summary>
    public static async Task<(string? Script, string? Error)> FetchAdapterScriptAsync(
        SchoolAdapterEntry adapter,
        bool forceRefresh = false,
        HttpClient? client = null,
        string? cacheDirectory = null,
        CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(adapter.InlineScript))
            return (adapter.InlineScript, null);

        if (adapter.IsUniversalParserAdapter)
            return (null, null);

        // 内置离线专属适配脚本（例如汕大医学院 stu_med.js）：直接从程序集资源读取，零网络依赖
        if (string.Equals(adapter.RepoSlug, BuiltInRepoSlug, StringComparison.OrdinalIgnoreCase))
        {
            var fileName = Path.GetFileName(adapter.AssetJsPath.Trim());
            using var resStream = Assembly.GetExecutingAssembly()
                .GetManifestResourceStream(BuiltInAdapterPrefix + fileName);
            if (resStream is null)
                return (null, $"内置适配脚本未找到：{fileName}");
            using var reader = new StreamReader(resStream, Encoding.UTF8);
            var builtInJs = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
            return (builtInJs, null);
        }

        if (string.IsNullOrWhiteSpace(adapter.ResourceFolder) || string.IsNullOrWhiteSpace(adapter.AssetJsPath))
            return (null, "该适配器未配置脚本路径");

        var repoSlug = string.IsNullOrWhiteSpace(adapter.RepoSlug) ? DefaultRepoSlug : adapter.RepoSlug.Trim();
        var repoKey = SanitizePathSegment(repoSlug.Replace('/', '_'));
        var safeFolder = SanitizePathSegment(adapter.ResourceFolder);
        var relPath = adapter.AssetJsPath.Trim().TrimStart('/').Replace('\\', '/');
        if (relPath.Contains("..", StringComparison.Ordinal))
            return (null, "适配器脚本路径非法");

        var rootDir = string.IsNullOrWhiteSpace(cacheDirectory) ? CacheRoot : cacheDirectory;
        var localPath = Path.Combine(rootDir, "scripts", repoKey, safeFolder, relPath.Replace('/', Path.DirectorySeparatorChar));

        if (!forceRefresh && File.Exists(localPath))
        {
            try
            {
                var cached = await File.ReadAllTextAsync(localPath, Encoding.UTF8, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(cached))
                    return (cached, null);
            }
            catch (IOException)
            {
                // 读取失败时回退网络拉取
            }
        }

        var ownClient = client is null;
        client ??= CreateDefaultClient();
        var errors = new List<string>();
        try
        {
            var encodedRel = string.Join('/',
                relPath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));
            var urlSuffix = $"{Uri.EscapeDataString(adapter.ResourceFolder.Trim())}/{encodedRel}";

            foreach (var mirror in BuildScriptMirrorsForRepo(repoSlug))
            {
                var url = mirror + urlSuffix;
                try
                {
                    using var resp = await client.GetAsync(url, ct).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode)
                    {
                        errors.Add($"{new Uri(url).Host}: HTTP {(int)resp.StatusCode}");
                        continue;
                    }

                    var js = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(js))
                    {
                        errors.Add($"{new Uri(url).Host}: 脚本内容为空");
                        continue;
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);
                    await File.WriteAllTextAsync(localPath, js, new UTF8Encoding(false), ct).ConfigureAwait(false);
                    return (js, null);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    errors.Add($"{new Uri(url).Host}: {ex.Message}");
                }
            }

            return (null, $"拉取高校适配脚本失败（{string.Join("；", errors.Take(2))}）。仍可在打开教务后使用「通用六大教务解析」兜底抓取。");
        }
        finally
        {
            if (ownClient) client.Dispose();
        }
    }

    /// <summary>按关键字、分类筛选高校索引（自动跳过组件测试占位适配器）。</summary>
    public static List<SchoolIndexEntry> SearchSchools(
        SchoolIndexData index,
        string? query,
        string? categoryFilter = null)
    {
        var q = (query ?? string.Empty).Trim();
        var results = new List<SchoolIndexEntry>();

        foreach (var school in index.Schools)
        {
            // 过滤掉开发者调试用的空占位脚本
            var usableAdapters = school.Adapters
                .Where(a => !string.Equals(a.AdapterId, "GENERAL_TOOL_01", StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(a.AdapterId, "GENERAL_TOOL_02", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (usableAdapters.Count == 0) continue;

            var filteredAdapters = categoryFilter switch
            {
                "general" => usableAdapters.Where(a => a.Category == SchoolAdapterCategory.GeneralTool).ToList(),
                "undergrad" => usableAdapters.Where(a => a.Category == SchoolAdapterCategory.BachelorAndAssociate).ToList(),
                "postgrad" => usableAdapters.Where(a => a.Category == SchoolAdapterCategory.Postgraduate).ToList(),
                _ => usableAdapters,
            };
            if (filteredAdapters.Count == 0) continue;

            if (q.Length > 0)
            {
                var hit = school.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                          || school.Id.Contains(q, StringComparison.OrdinalIgnoreCase)
                          || (q.Length == 1 && string.Equals(school.Initial, q, StringComparison.OrdinalIgnoreCase))
                          || filteredAdapters.Any(a =>
                              a.AdapterName.Contains(q, StringComparison.OrdinalIgnoreCase)
                              || a.Description.Contains(q, StringComparison.OrdinalIgnoreCase)
                              || a.ImportUrl.Contains(q, StringComparison.OrdinalIgnoreCase));
                if (!hit) continue;
            }

            results.Add(new SchoolIndexEntry
            {
                Id = school.Id,
                Name = school.Name,
                Initial = school.Initial,
                ResourceFolder = school.ResourceFolder,
                Adapters = filteredAdapters,
            });
        }

        // 通用教务与工具排在最前（无搜索词时），高校按拼音首字母 A-Z + 名称排序
        return results
            .OrderBy(s => q.Length == 0 && s.IsGeneralGroup ? 0 : 1)
            .ThenBy(s => q.Length > 0 && s.Name.StartsWith(q, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(s => q.Length > 0 && string.Equals(s.Id, q, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(s => s.InitialBadge, StringComparer.Ordinal)
            .ThenBy(s => s.Name, StringComparer.Ordinal)
            .ToList();
    }

    // ---------------- 纯 C# Protobuf Wire 解码（proto/school_index.proto v2） ----------------

    /// <summary>无外部依赖解码 <c>school_index.pb</c>。</summary>
    public static SchoolIndexData DecodeProtobuf(ReadOnlySpan<byte> data, bool isFromOnlineCache = false)
    {
        var protocolVersion = 0;
        var versionId = string.Empty;
        var schools = new List<SchoolIndexEntry>();
        var pos = 0;

        while (pos < data.Length)
        {
            if (!TryReadVarint(data, ref pos, out var tag)) break;
            var field = (int)(tag >> 3);
            var wireType = (int)(tag & 0x7);

            switch (field, wireType)
            {
                case (1, 0): // protocol_version (int32)
                    if (TryReadVarint(data, ref pos, out var pv)) protocolVersion = (int)pv;
                    break;
                case (2, 2): // version_id (string)
                    if (TryReadBytes(data, ref pos, out var vSpan)) versionId = Encoding.UTF8.GetString(vSpan);
                    break;
                case (3, 2): // repeated School schools
                    if (TryReadBytes(data, ref pos, out var sSpan))
                    {
                        var school = DecodeSchool(sSpan);
                        if (!string.IsNullOrWhiteSpace(school.Name))
                            schools.Add(school);
                    }
                    break;
                default:
                    if (!SkipField(data, ref pos, wireType)) return new SchoolIndexData
                    {
                        ProtocolVersion = protocolVersion,
                        VersionId = versionId,
                        Schools = schools,
                        IsFromOnlineCache = isFromOnlineCache,
                    };
                    break;
            }
        }

        return new SchoolIndexData
        {
            ProtocolVersion = protocolVersion,
            VersionId = versionId,
            Schools = schools,
            IsFromOnlineCache = isFromOnlineCache,
        };
    }

    private static SchoolIndexEntry DecodeSchool(ReadOnlySpan<byte> data)
    {
        var id = string.Empty;
        var name = string.Empty;
        var initial = string.Empty;
        var folder = string.Empty;
        var rawAdapters = new List<(string Id, string Name, SchoolAdapterCategory Cat, string Js, string Url, string Desc, string Maint)>();
        var pos = 0;

        while (pos < data.Length)
        {
            if (!TryReadVarint(data, ref pos, out var tag)) break;
            var field = (int)(tag >> 3);
            var wireType = (int)(tag & 0x7);

            switch (field, wireType)
            {
                case (1, 2):
                    if (TryReadBytes(data, ref pos, out var s1)) id = Encoding.UTF8.GetString(s1);
                    break;
                case (2, 2):
                    if (TryReadBytes(data, ref pos, out var s2)) name = Encoding.UTF8.GetString(s2);
                    break;
                case (3, 2):
                    if (TryReadBytes(data, ref pos, out var s3)) initial = Encoding.UTF8.GetString(s3);
                    break;
                case (4, 2):
                    if (TryReadBytes(data, ref pos, out var s4)) folder = Encoding.UTF8.GetString(s4);
                    break;
                case (5, 2):
                    if (TryReadBytes(data, ref pos, out var aSpan)) rawAdapters.Add(DecodeAdapterRaw(aSpan));
                    break;
                default:
                    if (!SkipField(data, ref pos, wireType)) pos = data.Length;
                    break;
            }
        }

        var adapters = rawAdapters.Select(a => new SchoolAdapterEntry
        {
            AdapterId = a.Id,
            AdapterName = string.IsNullOrWhiteSpace(a.Name) ? name : a.Name,
            Category = a.Cat,
            AssetJsPath = a.Js,
            ImportUrl = a.Url,
            Description = a.Desc,
            Maintainer = a.Maint,
            SchoolId = id,
            SchoolName = name,
            ResourceFolder = string.IsNullOrWhiteSpace(folder) ? id : folder,
        }).ToList();

        return new SchoolIndexEntry
        {
            Id = id,
            Name = name,
            Initial = initial,
            ResourceFolder = string.IsNullOrWhiteSpace(folder) ? id : folder,
            Adapters = adapters,
        };
    }

    private static (string Id, string Name, SchoolAdapterCategory Cat, string Js, string Url, string Desc, string Maint) DecodeAdapterRaw(
        ReadOnlySpan<byte> data)
    {
        var id = string.Empty;
        var name = string.Empty;
        var cat = SchoolAdapterCategory.Unknown;
        var js = string.Empty;
        var url = string.Empty;
        var desc = string.Empty;
        var maint = string.Empty;
        var pos = 0;

        while (pos < data.Length)
        {
            if (!TryReadVarint(data, ref pos, out var tag)) break;
            var field = (int)(tag >> 3);
            var wireType = (int)(tag & 0x7);

            switch (field, wireType)
            {
                case (1, 2):
                    if (TryReadBytes(data, ref pos, out var s1)) id = Encoding.UTF8.GetString(s1);
                    break;
                case (2, 2):
                    if (TryReadBytes(data, ref pos, out var s2)) name = Encoding.UTF8.GetString(s2);
                    break;
                case (3, 0):
                    if (TryReadVarint(data, ref pos, out var v3)) cat = (SchoolAdapterCategory)(int)v3;
                    break;
                case (4, 2):
                    if (TryReadBytes(data, ref pos, out var s4)) js = Encoding.UTF8.GetString(s4);
                    break;
                case (5, 2):
                    if (TryReadBytes(data, ref pos, out var s5)) url = Encoding.UTF8.GetString(s5);
                    break;
                case (6, 2):
                    if (TryReadBytes(data, ref pos, out var s6)) desc = Encoding.UTF8.GetString(s6);
                    break;
                case (7, 2):
                    if (TryReadBytes(data, ref pos, out var s7)) maint = Encoding.UTF8.GetString(s7);
                    break;
                default:
                    if (!SkipField(data, ref pos, wireType)) pos = data.Length;
                    break;
            }
        }

        return (id, name, cat, js, url, desc, maint);
    }

    private static bool TryReadVarint(ReadOnlySpan<byte> data, ref int pos, out ulong value)
    {
        value = 0;
        var shift = 0;
        while (pos < data.Length && shift < 64)
        {
            var b = data[pos++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return true;
            shift += 7;
        }
        return false;
    }

    private static bool TryReadBytes(ReadOnlySpan<byte> data, ref int pos, out ReadOnlySpan<byte> slice)
    {
        slice = default;
        if (!TryReadVarint(data, ref pos, out var len)) return false;
        if (len > (ulong)(data.Length - pos)) return false;
        slice = data.Slice(pos, (int)len);
        pos += (int)len;
        return true;
    }

    private static bool SkipField(ReadOnlySpan<byte> data, ref int pos, int wireType)
    {
        switch (wireType)
        {
            case 0: return TryReadVarint(data, ref pos, out _);
            case 1:
                if (pos + 8 > data.Length) return false;
                pos += 8;
                return true;
            case 2: return TryReadBytes(data, ref pos, out _);
            case 5:
                if (pos + 4 > data.Length) return false;
                pos += 4;
                return true;
            default: return false;
        }
    }

    // ---------------- 解析拾光桥接脚本回传的 JSON ----------------

    /// <summary>把 <c>shiguangBridgePromise</c> 采集回来的课程 / 作息 / 配置 JSON 转为强类型课表数据。</summary>
    public static ShiguangImportPayload ParseBridgePayload(
        string? coursesJson,
        string? timeSlotsJson,
        string? configJson,
        int term,
        IReadOnlyList<PeriodSlot>? fallbackPeriods = null)
    {
        var warnings = new List<string>();
        var periods = ParseTimeSlots(timeSlotsJson, warnings);
        var effectivePeriods = periods.Count > 0
            ? periods
            : (fallbackPeriods is { Count: > 0 } ? Timetable.ClonePeriods(fallbackPeriods) : Timetable.CreateDefaultPeriods());

        string? termStartDate = null;
        int? totalWeeks = null;
        ParseCourseConfig(configJson, out termStartDate, out totalWeeks);

        var items = new List<ScheduleItem>();
        if (!string.IsNullOrWhiteSpace(coursesJson))
        {
            // 先用通用适配器解析器解析标准节次课程，同时补充支持拾光独有的 isCustomTime 课程
            try
            {
                using var doc = JsonDocument.Parse(coursesJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in doc.RootElement.EnumerateArray())
                    {
                        if (el.ValueKind != JsonValueKind.Object) continue;
                        ParseSingleShiguangCourse(el, term, effectivePeriods, items);
                    }
                }
                else
                {
                    var fallback = UniversalJwParser.ParseAdapterScriptJson(coursesJson, term, effectivePeriods);
                    items.AddRange(fallback.Items);
                    warnings.AddRange(fallback.Warnings);
                }
            }
            catch (JsonException ex)
            {
                warnings.Add($"拾光课程 JSON 格式异常：{ex.Message}");
            }
        }

        return new ShiguangImportPayload(items, periods, termStartDate, totalWeeks, warnings);
    }

    private static void ParseSingleShiguangCourse(
        JsonElement el,
        int term,
        IReadOnlyList<PeriodSlot> periods,
        List<ScheduleItem> items)
    {
        var name = (ReadJsonString(el, "name") ?? ReadJsonString(el, "courseName"))?.Trim();
        if (string.IsNullOrWhiteSpace(name)) return;

        var day = ReadJsonInt(el, "day") ?? ReadJsonInt(el, "weekday") ?? 0;
        if (day < 1 || day > 7) return;

        var isCustomTime = el.TryGetProperty("isCustomTime", out var ctProp) && ctProp.ValueKind == JsonValueKind.True;
        var customStart = ReadJsonString(el, "customStartTime")?.Trim();
        var customEnd = ReadJsonString(el, "customEndTime")?.Trim();

        int sp, ep;
        string startTime, endTime;

        if (isCustomTime && Timetable.IsValidTime(customStart) && Timetable.IsValidTime(customEnd))
        {
            (sp, ep) = MatchNearestPeriods(periods, customStart!, customEnd!);
            startTime = customStart!;
            endTime = customEnd!;
        }
        else
        {
            sp = ReadJsonInt(el, "startSection") ?? ReadJsonInt(el, "startPeriod") ?? 0;
            ep = ReadJsonInt(el, "endSection") ?? ReadJsonInt(el, "endPeriod") ?? sp;
            if ((sp <= 0 || ep < sp) && el.TryGetProperty("sections", out var secs) && secs.ValueKind == JsonValueKind.Array)
            {
                var nums = new List<int>();
                foreach (var s in secs.EnumerateArray())
                {
                    if (s.ValueKind == JsonValueKind.Number && s.TryGetInt32(out var n)) nums.Add(n);
                    else if (s.ValueKind == JsonValueKind.Object && (ReadJsonInt(s, "section") ?? ReadJsonInt(s, "number")) is { } sn) nums.Add(sn);
                }
                if (nums.Count > 0) { sp = nums.Min(); ep = nums.Max(); }
            }
            if (sp < 1 || ep < sp || ep > Timetable.MaxPeriod) return;
            startTime = Timetable.ResolvePeriodTime(periods, sp)?.StartTime ?? "08:00";
            endTime = Timetable.ResolvePeriodTime(periods, ep)?.EndTime ?? "09:40";
        }

        var teacher = ReadJsonString(el, "teacher")?.Trim();
        var position = (ReadJsonString(el, "position") ?? ReadJsonString(el, "room") ?? ReadJsonString(el, "location"))?.Trim();
        var credit = ReadJsonDouble(el, "credit");
        var color = ReadJsonString(el, "color")?.Trim();
        var note = (ReadJsonString(el, "note") ?? ReadJsonString(el, "remark"))?.Trim();

        var weeks = new List<int>();
        if (el.TryGetProperty("weeks", out var wProp))
        {
            if (wProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var w in wProp.EnumerateArray())
                {
                    if (w.ValueKind == JsonValueKind.Number && w.TryGetInt32(out var wi) && wi is >= 1 and <= Timetable.MaxWeek)
                        weeks.Add(wi);
                }
            }
        }

        List<(int StartWeek, int EndWeek, WeekParity Parity)> segments;
        if (weeks.Count > 0)
        {
            segments = Timetable.CompressWeeksToSegments(weeks);
        }
        else if (ReadJsonInt(el, "startWeek") is { } sw && ReadJsonInt(el, "endWeek") is { } ew && sw >= 1 && ew >= sw)
        {
            var parity = (ReadJsonInt(el, "type") ?? 0) switch
            {
                1 => WeekParity.Odd,
                2 => WeekParity.Even,
                _ => WeekParity.Every,
            };
            segments = [(sw, ew, parity)];
        }
        else
        {
            segments = [(1, 16, WeekParity.Every)];
        }

        foreach (var (sw, ew, parity) in segments)
        {
            var item = new ScheduleItem
            {
                Name = name,
                Teacher = string.IsNullOrWhiteSpace(teacher) ? null : teacher,
                Location = string.IsNullOrWhiteSpace(position) ? null : position,
                Weekday = day,
                StartPeriod = sp,
                EndPeriod = ep,
                StartWeek = sw,
                EndWeek = ew,
                WeekParity = parity,
                StartTime = startTime,
                EndTime = endTime,
                Term = term,
                Credit = credit is > 0 ? credit : null,
                CustomColor = color is { Length: 7 } && color[0] == '#' ? color : null,
                Note = string.IsNullOrWhiteSpace(note) ? null : note,
            };
            item.Id = ScheduleStore.StableIdOf(item);
            items.Add(item);
        }
    }

    private static List<PeriodSlot> ParseTimeSlots(string? json, List<string> warnings)
    {
        var result = new List<PeriodSlot>();
        if (string.IsNullOrWhiteSpace(json)) return result;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return result;
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                var num = ReadJsonInt(el, "number") ?? ReadJsonInt(el, "section") ?? ReadJsonInt(el, "node") ?? 0;
                var st = ReadJsonString(el, "startTime")?.Trim();
                var et = ReadJsonString(el, "endTime")?.Trim();
                if (num is >= 1 and <= Timetable.MaxPeriod && Timetable.IsValidTime(st) && Timetable.IsValidTime(et))
                    result.Add(new PeriodSlot { Period = num, StartTime = st!, EndTime = et! });
            }
            result.Sort((a, b) => a.Period.CompareTo(b.Period));
        }
        catch (JsonException ex)
        {
            warnings.Add($"作息时间表 JSON 解析失败：{ex.Message}");
        }
        return result;
    }

    private static void ParseCourseConfig(string? json, out string? termStartDate, out int? totalWeeks)
    {
        termStartDate = null;
        totalWeeks = null;
        if (string.IsNullOrWhiteSpace(json)) return;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return;
            var sd = (ReadJsonString(doc.RootElement, "semesterStartDate") ?? ReadJsonString(doc.RootElement, "startDate"))?.Trim();
            if (Timetable.ParseDate(sd) is { } d)
                termStartDate = Timetable.MondayOf(d).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var tw = ReadJsonInt(doc.RootElement, "semesterTotalWeeks") ?? ReadJsonInt(doc.RootElement, "totalWeeks");
            if (tw is >= 1 and <= Timetable.MaxWeek)
                totalWeeks = tw.Value;
        }
        catch (JsonException)
        {
            // 忽略非关键配置解析异常
        }
    }

    private static (int StartPeriod, int EndPeriod) MatchNearestPeriods(
        IReadOnlyList<PeriodSlot> periods, string startClock, string endClock)
    {
        if (periods.Count == 0) return (1, 2);
        var sm = ClockToMin(startClock);
        var em = ClockToMin(endClock);
        var bestS = 1;
        var bestSDiff = int.MaxValue;
        var bestE = 1;
        var bestEDiff = int.MaxValue;
        foreach (var p in periods)
        {
            if (Timetable.IsPeriodDisabled(p)) continue;
            var ps = ClockToMin(p.StartTime);
            var pe = ClockToMin(p.EndTime);
            if (Math.Abs(ps - sm) < bestSDiff) { bestSDiff = Math.Abs(ps - sm); bestS = p.Period; }
            if (Math.Abs(pe - em) < bestEDiff) { bestEDiff = Math.Abs(pe - em); bestE = p.Period; }
        }
        if (bestE < bestS) bestE = bestS;
        return (bestS, bestE);
    }

    private static int ClockToMin(string hhmm) =>
        Timetable.IsValidTime(hhmm)
            ? int.Parse(hhmm.AsSpan(0, 2)) * 60 + int.Parse(hhmm.AsSpan(3, 2))
            : 0;

    private static string? ReadJsonString(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            _ => null,
        };
    }

    private static int? ReadJsonInt(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i)) return i;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out var si)) return si;
        return null;
    }

    private static double? ReadJsonDouble(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)) return d;
        if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var sd)) return sd;
        return null;
    }

    private static string SanitizePathSegment(string input)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(input.Length);
        foreach (var ch in input.Trim())
            sb.Append(invalid.Contains(ch) ? '_' : ch);
        return sb.Length == 0 ? "school" : sb.ToString();
    }
}
