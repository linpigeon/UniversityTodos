using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using UniversityTodos.Models;

namespace UniversityTodos.Services;

public sealed partial class ChaoxingApiClient
{
    private const string PanYzReferer = "https://pan-yz.chaoxing.com/";
    private const string Mooc2Referer = "https://mooc2-ans.chaoxing.com/";
    private const long MaxCourseMaterialBytes = 150L * 1024 * 1024;

    /// <summary>
    /// 从课程首页 <c>stucoursemiddle</c> HTML 中提取带签名的「资料」入口地址（如 <c>coursedata/stu-datalist?...</c>）。
    /// </summary>
    internal static string? ExtractCourseDataUrl(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;

        var patterns = new[]
        {
            @"(?:href|data-url|data)\s*=\s*[""']((?:https?://[^""'\s<>]+)?/[^""'\s<>]*coursedata/(?:stu-datalist|datalist|index)[^""'\s<>]*)[""']",
            @"(?:href|data-url|data)\s*=\s*[""']((?:https?://[^""'\s<>]+)?/[^""'\s<>]*coursedata\?[^""'\s<>]+)[""']",
            @"((?:https?://[^""'\s<>]+)?/mooc2-ans/coursedata/stu-datalist\?[^""'\s<>]+)",
            @"((?:https?://[^""'\s<>]+)?/coursedata/stu-datalist\?[^""'\s<>]+)",
        };

        foreach (var pattern in patterns)
        {
            var m = Regex.Match(html, pattern, RegexOptions.IgnoreCase);
            if (!m.Success) continue;

            var raw = WebUtility.HtmlDecode(m.Groups[1].Value).Trim();
            if (string.IsNullOrWhiteSpace(raw)) continue;

            if (raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                return raw;

            if (raw.StartsWith("//", StringComparison.Ordinal))
                return "https:" + raw;

            if (raw.StartsWith("/mooc2-ans/", StringComparison.OrdinalIgnoreCase))
                return "https://mooc2-ans.chaoxing.com" + raw;

            if (raw.StartsWith("/", StringComparison.Ordinal))
                return "https://mooc1-2.chaoxing.com" + raw;
        }

        return null;
    }

    /// <summary>
    /// 拉取指定学习通课程（或子文件夹）的「课程资料」列表。
    /// <para>
    /// 策略：
    /// 1) 根目录未缓存签名地址时，先尝试访问 <c>stucoursemiddle</c> 提取带 <c>enc</c>/<c>stuenc</c> 的资料入口；
    /// 2) 优先请求带签名地址或 MOOC 2.0 <c>stu-datalist</c>，若页面无资料条目或请求失败自动回退 MOOC 1.0；
    /// 3) 子文件夹下钻时在基址上保留 <c>courseid</c>/<c>clazzid</c>/<c>cpi</c>/<c>stuenc</c> 并注入 <c>dataId</c>/<c>dataName</c>/<c>enc</c>。
    /// </para>
    /// </summary>
    public async Task<ChaoxingMaterialPageResult> GetCourseMaterialsAsync(
        long courseId,
        long clazzId,
        long personId,
        string? folderId = null,
        string? folderName = null,
        string? folderEnc = null,
        string? cachedCourseDataUrl = null,
        string? pageEnc = null,
        CancellationToken ct = default)
    {
        if (courseId <= 0 || clazzId <= 0 || personId <= 0)
            throw new ArgumentException("课程三元组（courseId / clazzId / personId）不完整，无法读取课程资料。");

        var baseUrl = cachedCourseDataUrl;
        if (string.IsNullOrWhiteSpace(baseUrl) && string.IsNullOrWhiteSpace(folderId))
        {
            var coursePageUrl = ChaoxingUrls.CoursePage(courseId, clazzId, personId);
            if (!string.IsNullOrWhiteSpace(coursePageUrl))
            {
                try
                {
                    var courseHtml = await GetAsync(coursePageUrl, ct, referer: CoursePageReferer).ConfigureAwait(false);
                    baseUrl = ExtractCourseDataUrl(courseHtml);
                }
                catch (ChaoxingAuthExpiredException)
                {
                    throw;
                }
                catch (ChaoxingApiException)
                {
                    // 课程首页偶发超时/异常时直接走直连 stu-datalist 兜底。
                }
            }
        }

        var effectiveEnc = !string.IsNullOrWhiteSpace(folderEnc) ? folderEnc : pageEnc;
        var candidates = BuildMaterialCandidateUrls(
            courseId, clazzId, personId, baseUrl, folderId, folderName, effectiveEnc);

        ChaoxingMaterialPageResult? fallbackEmpty = null;
        Exception? lastError = null;

        foreach (var candidateUrl in candidates)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var referer = candidateUrl.Contains("mooc2-ans.chaoxing.com", StringComparison.OrdinalIgnoreCase)
                    ? Mooc2Referer
                    : CoursePageReferer;
                var body = await GetAsync(candidateUrl, ct, referer: referer).ConfigureAwait(false);
                var parsed = ParseCourseMaterials(body, courseId, clazzId, personId, candidateUrl, baseUrl ?? candidateUrl);

                if (parsed.Items.Count > 0)
                    return parsed;

                // 记录首个成功响应的空目录结果；若另一个版本（MOOC 1.0 / 2.0）有内容则优胜，全空则返回空列表。
                fallbackEmpty ??= parsed;
            }
            catch (ChaoxingAuthExpiredException)
            {
                throw;
            }
            catch (Exception ex) when (ex is ChaoxingApiException or HttpRequestException)
            {
                lastError = ex;
            }
        }

        if (fallbackEmpty is not null)
            return fallbackEmpty;

        throw lastError ?? new ChaoxingApiException("无法读取学习通课程资料列表");
    }

    internal static List<string> BuildMaterialCandidateUrls(
        long courseId,
        long clazzId,
        long personId,
        string? signedBaseUrl,
        string? folderId,
        string? folderName,
        string? enc)
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? url)
        {
            if (!string.IsNullOrWhiteSpace(url) && seen.Add(url))
                list.Add(url);
        }

        if (!string.IsNullOrWhiteSpace(signedBaseUrl))
        {
            if (string.IsNullOrWhiteSpace(folderId))
            {
                Add(signedBaseUrl);
            }
            else
            {
                Add(AppendOrReplaceFolderQuery(signedBaseUrl, folderId, folderName, enc));
            }
        }

        Add(ChaoxingUrls.CourseDataList(courseId, clazzId, personId, folderId, folderName, enc, mooc2: true));
        Add(ChaoxingUrls.CourseDataList(courseId, clazzId, personId, folderId, folderName, enc, mooc2: false));
        return list;
    }

    internal static string AppendOrReplaceFolderQuery(
        string baseUrl, string folderId, string? folderName, string? folderEnc)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri))
            return baseUrl;

        var pairs = new List<(string Key, string Value)>();
        var rawQuery = uri.Query.TrimStart('?');
        if (!string.IsNullOrWhiteSpace(rawQuery))
        {
            foreach (var part in rawQuery.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = part.IndexOf('=');
                var k = eq >= 0 ? Uri.UnescapeDataString(part[..eq]) : Uri.UnescapeDataString(part);
                var v = eq >= 0 ? Uri.UnescapeDataString(part[(eq + 1)..]) : string.Empty;
                if (string.Equals(k, "dataId", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(k, "dataName", StringComparison.OrdinalIgnoreCase)
                    || (string.Equals(k, "enc", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(folderEnc)))
                    continue;
                pairs.Add((k, v));
            }
        }

        pairs.Add(("dataId", folderId.Trim()));
        if (!string.IsNullOrWhiteSpace(folderName))
            pairs.Add(("dataName", folderName.Trim()));
        if (!string.IsNullOrWhiteSpace(folderEnc))
            pairs.Add(("enc", folderEnc.Trim()));

        var query = string.Join("&", pairs.Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value)}"));
        var left = uri.GetLeftPart(UriPartial.Path);
        return string.IsNullOrEmpty(query) ? left : $"{left}?{query}";
    }

    /// <summary>
    /// 解析学习通课程资料列表（同时兼容 MOOC 2.0 HTML、MOOC 1.0 HTML 及 JSON 数组载荷）。
    /// </summary>
    internal static ChaoxingMaterialPageResult ParseCourseMaterials(
        string body,
        long courseId,
        long clazzId,
        long personId,
        string? pageUrl = null,
        string? courseDataBaseUrl = null)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return new ChaoxingMaterialPageResult
            {
                Items = [],
                CourseDataBaseUrl = courseDataBaseUrl,
                PageUrl = pageUrl,
            };
        }

        var trimmed = body.TrimStart();
        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
        {
            var jsonItems = ParseCourseMaterialsJson(trimmed, courseId, clazzId, personId);
            return new ChaoxingMaterialPageResult
            {
                Items = SortAndDeduplicateMaterials(jsonItems),
                CourseDataBaseUrl = courseDataBaseUrl,
                PageUrl = pageUrl,
            };
        }

        var pageEnc = ExtractPageEnc(body);
        var items = ParseCourseMaterialsHtml(body, courseId, clazzId, personId, pageUrl);
        return new ChaoxingMaterialPageResult
        {
            Items = SortAndDeduplicateMaterials(items),
            CourseDataBaseUrl = courseDataBaseUrl,
            PageEnc = pageEnc,
            PageUrl = pageUrl,
        };
    }

    private static string? ExtractPageEnc(string html)
    {
        var patterns = new[]
        {
            @"<input\b[^>]*\b(?:id|name)\s*=\s*[""'](?:stuenc|enc|dataEnc)[""'][^>]*\bvalue\s*=\s*[""']([A-Za-z0-9_\-]{8,128})[""']",
            @"<input\b[^>]*\bvalue\s*=\s*[""']([A-Za-z0-9_\-]{8,128})[""'][^>]*\b(?:id|name)\s*=\s*[""'](?:stuenc|enc|dataEnc)[""']",
            @"\b(?:stuenc|dataEnc)\s*[:=]\s*[""']([A-Za-z0-9_\-]{8,128})[""']",
        };
        foreach (var p in patterns)
        {
            var m = Regex.Match(html, p, RegexOptions.IgnoreCase);
            if (m.Success) return m.Groups[1].Value.Trim();
        }
        return null;
    }

    private static List<ChaoxingMaterialItem> ParseCourseMaterialsJson(
        string json, long courseId, long clazzId, long personId)
    {
        var result = new List<ChaoxingMaterialItem>();
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return result;
        }

        using (doc)
        {
            JsonElement arrayEl = default;
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                arrayEl = doc.RootElement;
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in new[] { "data", "list", "dataList", "items", "records" })
                {
                    if (doc.RootElement.TryGetProperty(prop, out var candidate))
                    {
                        if (candidate.ValueKind == JsonValueKind.Array)
                        {
                            arrayEl = candidate;
                            break;
                        }
                        if (candidate.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var nested in new[] { "list", "dataList", "items", "records" })
                            {
                                if (candidate.TryGetProperty(nested, out var inner) && inner.ValueKind == JsonValueKind.Array)
                                {
                                    arrayEl = inner;
                                    break;
                                }
                            }
                            if (arrayEl.ValueKind == JsonValueKind.Array) break;
                        }
                    }
                }
            }

            if (arrayEl.ValueKind != JsonValueKind.Array) return result;

            foreach (var el in arrayEl.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                var name = (ReadText(el, "name")
                            ?? ReadText(el, "dataName")
                            ?? ReadText(el, "fileName")
                            ?? ReadText(el, "title")
                            ?? string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(name)) continue;

                var dataId = ReadText(el, "dataId") ?? ReadText(el, "id") ?? string.Empty;
                var typeStr = (ReadText(el, "type") ?? ReadText(el, "dataType") ?? string.Empty).Trim().ToLowerInvariant();
                var isFolder = typeStr is "folder" or "dir" or "afolder" or "1"
                               || (el.TryGetProperty("isFolder", out var ifEl) && ifEl.ValueKind == JsonValueKind.True)
                               || (el.TryGetProperty("isdir", out var idEl) && (idEl.ValueKind == JsonValueKind.True || (idEl.ValueKind == JsonValueKind.Number && idEl.TryGetInt32(out var iv) && iv == 1)));
                var isLink = !isFolder && (typeStr is "link" or "url" or "href");
                var isReading = !isFolder && !isLink && (typeStr is "read" or "book" or "reading");

                var kind = isFolder ? ChaoxingMaterialKind.Folder
                    : isLink ? ChaoxingMaterialKind.Link
                    : isReading ? ChaoxingMaterialKind.Reading
                    : ChaoxingMaterialKind.File;

                var objectId = ReadText(el, "objectId") ?? ReadText(el, "objectid");
                var enc = ReadText(el, "enc") ?? ReadText(el, "dataEnc");
                var downloadUrl = ReadText(el, "downloadUrl") ?? ReadText(el, "download");
                var openUrl = ReadText(el, "url") ?? ReadText(el, "openUrl") ?? ReadText(el, "link");
                var uploader = (ReadText(el, "creator") ?? ReadText(el, "uploader") ?? ReadText(el, "creatorName") ?? string.Empty).Trim();
                var uploadTime = (ReadText(el, "uploadTime") ?? ReadText(el, "createTime") ?? ReadText(el, "date") ?? string.Empty).Trim();
                if (long.TryParse(uploadTime, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms) && ms > 1_000_000_000_000L)
                    uploadTime = DateTimeOffset.FromUnixTimeMilliseconds(ms).ToOffset(ChinaOffset).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

                long? sizeBytes = null;
                var sizeRaw = ReadText(el, "size") ?? ReadText(el, "fileSize");
                string sizeText;
                if (long.TryParse(sizeRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedBytes) && parsedBytes > 0)
                {
                    sizeBytes = parsedBytes;
                    sizeText = TodoAttachment.FormatSize(parsedBytes);
                }
                else
                {
                    sizeText = (sizeRaw ?? string.Empty).Trim();
                }

                var ext = kind == ChaoxingMaterialKind.File
                    ? ChaoxingMaterialItem.ExtractExtension(name)
                    : string.Empty;

                result.Add(new ChaoxingMaterialItem
                {
                    DataId = dataId.Trim(),
                    Name = name,
                    Kind = kind,
                    FileExtension = ext,
                    SizeText = sizeText,
                    SizeBytes = sizeBytes,
                    Uploader = uploader,
                    UploadTimeText = uploadTime,
                    Enc = string.IsNullOrWhiteSpace(enc) ? null : enc.Trim(),
                    ObjectId = string.IsNullOrWhiteSpace(objectId) ? null : objectId.Trim(),
                    DownloadUrl = NormalizeMaterialUrl(downloadUrl, null),
                    OpenUrl = NormalizeMaterialUrl(openUrl, null),
                    CourseId = courseId,
                    ClazzId = clazzId,
                    PersonId = personId,
                });
            }
        }

        return result;
    }

    private static List<ChaoxingMaterialItem> ParseCourseMaterialsHtml(
        string html, long courseId, long clazzId, long personId, string? pageUrl)
    {
        var items = new List<ChaoxingMaterialItem>();

        // 优先切取资料表 tbody / dataBody 区域，避免把顶部导航或侧栏链接误识别为资料。
        var bodyRegion = html;
        var tbodyMatch = Regex.Match(
            html,
            @"<tbody\b[^>]*\b(?:id|class)\s*=\s*[""'][^""']*(?:dataBody|dataList|fileList|list)[^""']*[""'][^>]*>([\s\S]*?)</tbody>",
            RegexOptions.IgnoreCase);
        if (tbodyMatch.Success)
        {
            bodyRegion = tbodyMatch.Groups[1].Value;
        }
        else
        {
            var tableMatch = Regex.Match(
                html,
                @"<table\b[^>]*\bclass\s*=\s*[""'][^""']*(?:data|file|list|table)[^""']*[""'][^>]*>([\s\S]*?)</table>",
                RegexOptions.IgnoreCase);
            if (tableMatch.Success)
                bodyRegion = tableMatch.Groups[1].Value;
        }

        // 1) 表格行 <tr>（MOOC 2.0 & MOOC 1.0 主流结构）
        foreach (Match trMatch in Regex.Matches(bodyRegion, @"<tr\b([^>]*)>([\s\S]*?)</tr>", RegexOptions.IgnoreCase))
        {
            var attrs = trMatch.Groups[1].Value;
            var inner = trMatch.Groups[2].Value;
            if (inner.Contains("<th", StringComparison.OrdinalIgnoreCase)
                && !inner.Contains("<td", StringComparison.OrdinalIgnoreCase))
                continue;

            var parsed = TryParseMaterialRow(attrs, inner, courseId, clazzId, personId, pageUrl);
            if (parsed is not null)
                items.Add(parsed);
        }

        if (items.Count > 0) return items;

        // 2) 列表项 <li> / <div>（部分移动端或自定义皮肤的资料列表）
        var listMatches = Regex.Matches(
            html,
            @"<(?:li|div)\b([^>]*\b(?:data-id|dataid|data-type|objectid|class\s*=\s*[""'][^""']*(?:data-item|datalist-item|file-item|dataRow))[^>]*)>([\s\S]*?)</(?:li|div)>",
            RegexOptions.IgnoreCase);
        foreach (Match m in listMatches)
        {
            var parsed = TryParseMaterialRow(m.Groups[1].Value, m.Groups[2].Value, courseId, clazzId, personId, pageUrl);
            if (parsed is not null)
                items.Add(parsed);
        }

        return items;
    }

    private static ChaoxingMaterialItem? TryParseMaterialRow(
        string rowAttrs,
        string rowInner,
        long courseId,
        long clazzId,
        long personId,
        string? pageUrl)
    {
        var combined = rowAttrs + " " + rowInner;

        // 跳过纯表头、空提示行或操作栏占位行
        if (combined.Contains("暂无资料", StringComparison.Ordinal)
            || combined.Contains("暂无数据", StringComparison.Ordinal))
            return null;

        // 提取 dataId（兼容 data-id / dataid / <tr type="..." id="1069827741"> / openFolder / toOpen / downloadData / checkbox）
        var dataId = ExtractFirstGroup(combined,
            @"\bdata-id\s*=\s*[""'](\d+)[""']",
            @"\bdataid\s*=\s*[""'](\d+)[""']",
            @"\bid\s*=\s*[""'](?:data[_-]?|tr[_-]?|file[_-]?)(\d+)[""']")
            ?? ExtractFirstGroup(rowAttrs,
                @"\bid\s*=\s*[""'](\d{4,20})[""']")
            ?? ExtractFirstGroup(combined,
                @"\btoOpen\s*\(\s*['""][^'""]*['""]\s*,\s*['""][^'""]*['""]\s*,\s*['""]?(\d+)['""]?",
                @"\b(?:openFolder|enterFolder|toFolder|downloadData|toDownload|download|readData|openData|previewData)\s*\(\s*['""]?(\d+)['""]?",
                @"[?&]dataId=(\d+)",
                @"<input\b[^>]*\btype\s*=\s*[""']checkbox[""'][^>]*\bvalue\s*=\s*[""'](\d+)[""']");

        // 提取 objectId
        var objectId = ExtractFirstGroup(combined,
            @"\b(?:data-)?objectid\s*=\s*[""']([A-Za-z0-9_\-]{12,64})[""']",
            @"d0\.ananas\.chaoxing\.com/download/([A-Za-z0-9_\-]{12,64})",
            @"[?&]objectId=([A-Za-z0-9_\-]{12,64})");

        // 提取 enc（文件夹下钻或单项下载可能携带；兼容 toOpen 里的 32 位十六进制 enc 参数）
        var enc = ExtractFirstGroup(combined,
            @"\bdata-enc\s*=\s*[""']([A-Za-z0-9_\-]{8,128})[""']",
            @"\b(?:openFolder|enterFolder|toFolder)\s*\([^)]*,\s*['""]([A-Za-z0-9_\-]{8,128})['""]\s*\)",
            @"\btoOpen\s*\([^)]*,\s*['""]([0-9a-fA-F]{16,64})['""]",
            @"[?&]enc=([A-Za-z0-9_\-]{8,128})");

        // 提取显式下载/打开链接
        var rawDownloadHref = ExtractFirstGroup(combined,
            @"\bhref\s*=\s*[""']([^""']*downloadData[^""']*)[""']",
            @"\bhref\s*=\s*[""'](https?://d0\.ananas\.chaoxing\.com/download/[^""']+)[""']",
            @"\bdata-download\s*=\s*[""']([^""']+)[""']");

        var rawOpenHref = ExtractFirstGroup(rowAttrs,
            @"\burl\s*=\s*[""'](https?://[^""']+)[""']")
            ?? ExtractFirstGroup(combined,
                @"<a\b[^>]*\bhref\s*=\s*[""']((?:https?://|/)[^""']+)[""']");
        if (rawOpenHref is not null && rawOpenHref.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase))
            rawOpenHref = null;

        // 既无 dataId、又无 objectId、又无有效链接时不是有效资料行
        if (string.IsNullOrWhiteSpace(dataId)
            && string.IsNullOrWhiteSpace(objectId)
            && string.IsNullOrWhiteSpace(rawDownloadHref)
            && string.IsNullOrWhiteSpace(rawOpenHref))
            return null;

        // 判定类型：文件夹 / 外链 / 在线阅读 / 文件
        var typeAttr = ExtractFirstGroup(rowAttrs,
            @"\b(?:data-)?type\s*=\s*[""']([^""']+)[""']")
            ?? ExtractFirstGroup(rowInner, @"\bdata-type\s*=\s*[""']([^""']+)[""']")
            ?? ExtractFirstGroup(combined, @"\btoOpen\s*\(\s*['""][^'""]*['""]\s*,\s*['""]([^'""]+)['""]")
            ?? string.Empty;
        var typeLower = typeAttr.Trim().ToLowerInvariant();

        var isFolder = typeLower is "folder" or "dir" or "afolder" or "1"
            || Regex.IsMatch(combined, @"\b(?:openFolder|enterFolder|toFolder)\s*\(", RegexOptions.IgnoreCase)
            || Regex.IsMatch(combined, @"\btoOpen\s*\(\s*['""][^'""]*['""]\s*,\s*['""]afolder['""]", RegexOptions.IgnoreCase)
            || Regex.IsMatch(combined, @"\bclass\s*=\s*[""'][^""']*(?:icon[-_]?folder|afolder|wenjianjia|data-folder|folder-icon)[^""']*[""']", RegexOptions.IgnoreCase)
            || combined.Contains("/folder.gif", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("/folder.png", StringComparison.OrdinalIgnoreCase)
            || (rawOpenHref is not null
                && rawOpenHref.Contains("stu-datalist", StringComparison.OrdinalIgnoreCase)
                && rawOpenHref.Contains("dataId=", StringComparison.OrdinalIgnoreCase));

        var isLink = !isFolder && (typeLower is "link" or "url" or "href"
            || Regex.IsMatch(combined, @"\bclass\s*=\s*[""'][^""']*(?:icon[-_]?link|data-link)[^""']*[""']", RegexOptions.IgnoreCase));

        var isReading = !isFolder && !isLink && (typeLower is "read" or "book" or "reading"
            || Regex.IsMatch(combined, @"\b(?:readData|openBook)\s*\(", RegexOptions.IgnoreCase));

        var kind = isFolder ? ChaoxingMaterialKind.Folder
            : isLink ? ChaoxingMaterialKind.Link
            : isReading ? ChaoxingMaterialKind.Reading
            : ChaoxingMaterialKind.File;

        // 提取名称：优先 title 属性（避免前端截断成 ...），再回落名称元素或首列文本
        var name = ExtractMaterialName(rowInner, dataId);
        if (string.IsNullOrWhiteSpace(name)) return null;

        // 从列/元素提取大小、上传者、时间
        var (sizeText, uploader, uploadTime) = ExtractRowMetadata(rowInner, name);

        // 推断文件扩展名（先从文件名取，再从图标 class 如 icon-pdf / icon-ppt 补齐）
        var ext = kind == ChaoxingMaterialKind.File
            ? ChaoxingMaterialItem.ExtractExtension(name)
            : string.Empty;
        if (kind == ChaoxingMaterialKind.File && string.IsNullOrEmpty(ext))
            ext = InferExtensionFromIconClass(combined);

        var downloadUrl = NormalizeMaterialUrl(rawDownloadHref, pageUrl);
        var openUrl = NormalizeMaterialUrl(rawOpenHref, pageUrl);

        return new ChaoxingMaterialItem
        {
            DataId = (dataId ?? string.Empty).Trim(),
            Name = name,
            Kind = kind,
            FileExtension = ext,
            SizeText = sizeText,
            Uploader = uploader,
            UploadTimeText = uploadTime,
            Enc = string.IsNullOrWhiteSpace(enc) ? null : enc.Trim(),
            ObjectId = string.IsNullOrWhiteSpace(objectId) ? null : objectId.Trim(),
            DownloadUrl = downloadUrl,
            OpenUrl = openUrl,
            CourseId = courseId,
            ClazzId = clazzId,
            PersonId = personId,
        };
    }

    private static string ExtractMaterialName(string rowInner, string? dataId)
    {
        // 1) openFolder('id', '名称', ...) 或 data-name="名称"
        var dataNameAttr = ExtractFirstGroup(rowInner,
            @"\bdata-name\s*=\s*[""']([^""']+)[""']",
            @"\b(?:openFolder|enterFolder|toFolder)\s*\(\s*['""]?\d+['""]?\s*,\s*['""]([^'""]+)['""]");
        if (!string.IsNullOrWhiteSpace(dataNameAttr))
        {
            var decoded = CleanText(dataNameAttr);
            if (decoded.Length > 0) return decoded;
        }

        // 2) 带 class 的文件名容器的 title 或文本
        var namedBlock = Regex.Match(
            rowInner,
            @"<(?:a|span|div|p)\b[^>]*\bclass\s*=\s*[""'][^""']*(?:file[-_]?name|data[-_]?name|folder[-_]?name|title|name|overHidden)[^""']*[""'][^>]*>([\s\S]*?)</(?:a|span|div|p)>",
            RegexOptions.IgnoreCase);
        if (namedBlock.Success)
        {
            var titleInTag = ExtractFirstGroup(namedBlock.Value, @"\btitle\s*=\s*[""']([^""']+)[""']");
            var candidate = CleanText(titleInTag ?? StripHtmlTags(namedBlock.Groups[1].Value));
            if (IsMeaningfulMaterialName(candidate)) return candidate;
        }

        // 3) 首个有意义的 <a title="..."> 或 <a>文本</a>
        foreach (Match aMatch in Regex.Matches(rowInner, @"<a\b([^>]*)>([\s\S]*?)</a>", RegexOptions.IgnoreCase))
        {
            var title = ExtractFirstGroup(aMatch.Groups[1].Value, @"\btitle\s*=\s*[""']([^""']+)[""']");
            var text = CleanText(title ?? StripHtmlTags(aMatch.Groups[2].Value));
            if (IsMeaningfulMaterialName(text)) return text;
        }

        // 4) 回退首个有意义的 <td> 文本
        foreach (Match tdMatch in Regex.Matches(rowInner, @"<td\b[^>]*>([\s\S]*?)</td>", RegexOptions.IgnoreCase))
        {
            var text = CleanText(StripHtmlTags(tdMatch.Groups[1].Value));
            if (IsMeaningfulMaterialName(text)) return text;
        }

        return string.IsNullOrWhiteSpace(dataId) ? string.Empty : $"资料_{dataId}";
    }

    private static bool IsMeaningfulMaterialName(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 220) return false;
        return text is not ("下载" or "预览" or "打开" or "查看" or "删除" or "重命名" or "更多" or "操作" or "全选" or "—");
    }

    private static (string SizeText, string Uploader, string UploadTime) ExtractRowMetadata(string rowInner, string name)
    {
        var sizeText = string.Empty;
        var uploader = string.Empty;
        var uploadTime = string.Empty;

        var cells = Regex.Matches(rowInner, @"<td\b[^>]*>([\s\S]*?)</td>", RegexOptions.IgnoreCase)
            .Select(m => CleanText(StripHtmlTags(m.Groups[1].Value)))
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .ToList();

        if (cells.Count == 0)
        {
            cells = Regex.Matches(rowInner, @"<span\b[^>]*>([\s\S]*?)</span>", RegexOptions.IgnoreCase)
                .Select(m => CleanText(StripHtmlTags(m.Groups[1].Value)))
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .ToList();
        }

        var namePrefix = name.Trim();
        foreach (var cell in cells)
        {
            if (string.Equals(cell, namePrefix, StringComparison.Ordinal)) continue;
            var untrimmedEllipsis = cell.TrimEnd('.', '…', ' ');
            if (untrimmedEllipsis.Length >= 2 && namePrefix.StartsWith(untrimmedEllipsis, StringComparison.OrdinalIgnoreCase))
                continue;
            if (cell is "下载" or "预览" or "打开" or "查看" or "更多" or "操作" or "—" or "-" or "- -" or "--") continue;

            if (string.IsNullOrEmpty(uploadTime))
            {
                var tm = Regex.Match(cell, @"\b(\d{4}[-/]\d{1,2}[-/]\d{1,2}(?:\s+\d{1,2}:\d{2}(?::\d{2})?)?)\b");
                if (tm.Success)
                {
                    uploadTime = tm.Groups[1].Value.Replace('/', '-');
                    continue;
                }
            }

            if (string.IsNullOrEmpty(sizeText))
            {
                var sm = Regex.Match(cell, @"^\s*(\d+(?:\.\d+)?\s*(?:KB|MB|GB|TB|B|K|M|G))\s*$", RegexOptions.IgnoreCase);
                if (sm.Success)
                {
                    sizeText = NormalizeSizeLabel(sm.Groups[1].Value);
                    continue;
                }
            }

            if (string.IsNullOrEmpty(uploader)
                && cell.Length is >= 2 and <= 24
                && !cell.Contains("下载", StringComparison.Ordinal)
                && !cell.Contains("预览", StringComparison.Ordinal)
                && !Regex.IsMatch(cell, @"^\d+$")
                && !cell.Contains("KB", StringComparison.OrdinalIgnoreCase)
                && !cell.Contains("MB", StringComparison.OrdinalIgnoreCase))
            {
                uploader = cell;
            }
        }

        return (sizeText, uploader, uploadTime);
    }

    private static string NormalizeSizeLabel(string raw)
    {
        var s = Regex.Replace(raw.Trim(), @"\s+", " ").ToUpperInvariant();
        if (s.EndsWith(" K", StringComparison.Ordinal)) return s + "B";
        if (s.EndsWith(" M", StringComparison.Ordinal)) return s + "B";
        if (s.EndsWith(" G", StringComparison.Ordinal)) return s + "B";
        return s;
    }

    private static string InferExtensionFromIconClass(string html)
    {
        var m = Regex.Match(html, @"\b(?:icon|file|type)[-_]?(pptx?|docx?|xlsx?|pdf|zip|rar|7z|mp4|mp3|txt|png|jpg|jpeg)\b",
            RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value.ToLowerInvariant() : string.Empty;
    }

    private static List<ChaoxingMaterialItem> SortAndDeduplicateMaterials(List<ChaoxingMaterialItem> items)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unique = new List<ChaoxingMaterialItem>(items.Count);
        foreach (var item in items)
        {
            var key = !string.IsNullOrWhiteSpace(item.DataId)
                ? $"{item.Kind}|{item.DataId}"
                : $"{item.Kind}|{item.ObjectId}|{item.Name}";
            if (seen.Add(key))
                unique.Add(item);
        }

        return unique
            .OrderBy(i => i.IsFolder ? 0 : 1)
            .ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private static string? NormalizeMaterialUrl(string? raw, string? pageUrl)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var decoded = WebUtility.HtmlDecode(raw).Trim();
        if (decoded.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)
            || decoded.StartsWith("#", StringComparison.Ordinal))
            return null;

        if (decoded.StartsWith("//", StringComparison.Ordinal))
            decoded = "https:" + decoded;
        else if (decoded.StartsWith("/", StringComparison.Ordinal))
        {
            if (Uri.TryCreate(pageUrl, UriKind.Absolute, out var baseUri))
                decoded = $"{baseUri.Scheme}://{baseUri.Authority}{decoded}";
            else if (decoded.StartsWith("/mooc2-ans/", StringComparison.OrdinalIgnoreCase))
                decoded = "https://mooc2-ans.chaoxing.com" + decoded;
            else
                decoded = "https://mooc1.chaoxing.com" + decoded;
        }

        return PlatformUrlValidator.TryGetSafeWebUri(decoded, out var safe) ? safe.AbsoluteUri : null;
    }

    private static string? ExtractFirstGroup(string input, params string[] patterns)
    {
        foreach (var pattern in patterns)
        {
            var m = Regex.Match(input, pattern, RegexOptions.IgnoreCase);
            if (m.Success && m.Groups.Count > 1 && !string.IsNullOrWhiteSpace(m.Groups[1].Value))
                return WebUtility.HtmlDecode(m.Groups[1].Value).Trim();
        }
        return null;
    }

    private static string StripHtmlTags(string html) =>
        Regex.Replace(html, @"<[^>]+>", " ");

    private static string CleanText(string text) =>
        Regex.Replace(WebUtility.HtmlDecode(text ?? string.Empty), @"\s+", " ").Trim();

    /// <summary>
    /// 下载学习通课程资料文件（手动跟踪 302 跳转并按域名切换 <c>Referer: https://pan-yz.chaoxing.com/</c> 防 403，
    /// 仅向 <c>*.chaoxing.com</c> 域携带会话 Cookie，自动修正超星 CDN 的 Latin-1/UTF-8 文件名乱码）。
    /// </summary>
    public async Task<(byte[] Bytes, string? SuggestedFileName)> DownloadCourseMaterialAsync(
        ChaoxingMaterialItem item,
        IProgress<(long DownloadedBytes, long? TotalBytes)>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.IsFolder)
            throw new InvalidOperationException("文件夹不支持直接下载，请先点开进入子目录选择文件。");

        var candidateUrls = new List<string>();
        void AddCandidate(string? url)
        {
            if (!string.IsNullOrWhiteSpace(url)
                && PlatformUrlValidator.TryGetSafeWebUri(url, out var safe)
                && !candidateUrls.Contains(safe.AbsoluteUri, StringComparer.OrdinalIgnoreCase))
                candidateUrls.Add(safe.AbsoluteUri);
        }

        // 优先使用页面直接给出的 downloadData 链接，其次按四件套拼装 MOOC 1.0 / MOOC 2.0，最后用 objectId 云盘直链兜底。
        AddCandidate(item.DownloadUrl);
        if (!string.IsNullOrWhiteSpace(item.DataId))
        {
            AddCandidate(ChaoxingUrls.CourseDataDownload(item.DataId, item.CourseId, item.ClazzId, item.PersonId, item.Enc));
            AddCandidate(ChaoxingUrls.CourseDataDownloadMooc2(item.DataId, item.CourseId, item.ClazzId, item.PersonId, item.Enc));
        }
        if (!string.IsNullOrWhiteSpace(item.ObjectId))
            AddCandidate($"https://d0.ananas.chaoxing.com/download/{Uri.EscapeDataString(item.ObjectId)}");

        if (candidateUrls.Count == 0)
            throw new ChaoxingApiException("该资料缺少可下载标识，请尝试在网页中打开。");

        using var noRedirectClient = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            UseCookies = false,
            AllowAutoRedirect = false,
        })
        {
            Timeout = TimeSpan.FromMinutes(3),
        };

        Exception? lastError = null;
        foreach (var startUrl in candidateUrls)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return await DownloadMaterialFollowingRedirectsAsync(noRedirectClient, startUrl, progress, ct)
                    .ConfigureAwait(false);
            }
            catch (ChaoxingAuthExpiredException)
            {
                throw;
            }
            catch (Exception ex) when (ex is ChaoxingApiException or HttpRequestException)
            {
                lastError = ex;
            }
        }

        throw lastError ?? new ChaoxingApiException("课程资料下载失败");
    }

    private async Task<(byte[] Bytes, string? SuggestedFileName)> DownloadMaterialFollowingRedirectsAsync(
        HttpClient client,
        string startUrl,
        IProgress<(long DownloadedBytes, long? TotalBytes)>? progress,
        CancellationToken ct)
    {
        var currentUri = new Uri(startUrl);
        const int maxHops = 6;

        for (var hop = 0; hop <= maxHops; hop++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, currentUri);
            req.Headers.TryAddWithoutValidation("User-Agent", DesktopUserAgent);

            var isCdnHost = currentUri.Host.Contains("cldisk.com", StringComparison.OrdinalIgnoreCase)
                            || currentUri.Host.Contains("ananas.chaoxing.com", StringComparison.OrdinalIgnoreCase)
                            || currentUri.Host.Contains("pan-yz.chaoxing.com", StringComparison.OrdinalIgnoreCase)
                            || hop > 0;
            req.Headers.TryAddWithoutValidation("Referer", isCdnHost ? PanYzReferer : Mooc2Referer);

            if (ChaoxingCookieHelper.IsChaoxingDomain(currentUri.Host))
                req.Headers.TryAddWithoutValidation("Cookie", _cookieHeader);

            HttpResponseMessage resp;
            try
            {
                resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new ChaoxingApiException("课程资料下载超时");
            }
            catch (HttpRequestException ex)
            {
                throw new ChaoxingApiException($"课程资料下载失败：{ex.Message}");
            }

            using (resp)
            {
                var statusCode = (int)resp.StatusCode;
                if (statusCode is 301 or 302 or 303 or 307 or 308 && resp.Headers.Location is { } loc)
                {
                    var nextUri = loc.IsAbsoluteUri ? loc : new Uri(currentUri, loc);
                    if (nextUri.AbsoluteUri.Contains("passport2.chaoxing.com/login", StringComparison.OrdinalIgnoreCase))
                        throw new ChaoxingAuthExpiredException("学习通登录态已失效，无法下载课程资料");
                    if (!PlatformUrlValidator.TryGetSafeWebUri(nextUri.AbsoluteUri, out var safeNext))
                        throw new ChaoxingApiException("课程资料跳转地址无效");
                    currentUri = safeNext;
                    continue;
                }

                if (!resp.IsSuccessStatusCode)
                    throw new ChaoxingApiException($"课程资料下载失败（HTTP {statusCode}）");

                var totalLength = resp.Content.Headers.ContentLength;
                if (totalLength is { } len && len > MaxCourseMaterialBytes)
                    throw new ChaoxingApiException($"资料体积超过 150 MB（{TodoAttachment.FormatSize(len)}），请改用浏览器下载");

                var suggested = TryExtractCourseMaterialFileName(resp);
                var bytes = await ReadBoundedBytesWithProgressAsync(
                    resp.Content, MaxCourseMaterialBytes, totalLength, progress, ct).ConfigureAwait(false);

                var mediaType = resp.Content.Headers.ContentType?.MediaType;
                if (string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase) && bytes.Length < 64 * 1024)
                {
                    var head = Encoding.UTF8.GetString(bytes);
                    if (head.Contains("passport2.chaoxing.com/login", StringComparison.OrdinalIgnoreCase)
                        || head.Contains("<title>登录</title>", StringComparison.Ordinal))
                        throw new ChaoxingAuthExpiredException("学习通登录态已失效，无法下载课程资料");
                    if (head.Contains("无权限", StringComparison.Ordinal) || head.Contains("不存在", StringComparison.Ordinal))
                        throw new ChaoxingApiException("当前账号暂无权限下载该资料，或资料已被老师撤回");
                }

                return (bytes, suggested);
            }
        }

        throw new ChaoxingApiException("课程资料下载重定向次数过多");
    }

    /// <summary>
    /// 提取并修正超星云盘 CDN 返回的 <c>Content-Disposition</c> 文件名（兼容标准 RFC 5987 与超星常见的 Latin-1 错编 UTF-8）。
    /// </summary>
    internal static string? TryExtractCourseMaterialFileName(HttpResponseMessage resp)
    {
        var raw = TryExtractContentDispositionFileName(resp);
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return RecoverLatin1Utf8FileName(raw);
    }

    internal static string RecoverLatin1Utf8FileName(string raw)
    {
        var cleaned = raw.Trim().Trim('"');
        if (string.IsNullOrEmpty(cleaned)) return cleaned;

        // 若已经包含中文字符，说明解码正常，直接返回
        if (cleaned.Any(c => c is >= '\u4E00' and <= '\u9FFF'))
            return cleaned;

        // 超星云盘常把 UTF-8 字节直接按 ISO-8859-1 塞进 filename="..."，表现为 0x80..0xFF 字符序列
        var hasExtendedLatin1 = cleaned.Any(c => c >= '\u0080' && c <= '\u00FF');
        var allLatin1 = cleaned.All(c => c <= '\u00FF');
        if (hasExtendedLatin1 && allLatin1)
        {
            try
            {
                var bytes = Encoding.Latin1.GetBytes(cleaned);
                var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
                var recovered = utf8.GetString(bytes);
                if (!string.IsNullOrWhiteSpace(recovered))
                    return recovered;
            }
            catch (DecoderFallbackException)
            {
                // 并非 UTF-8 字节流时保留原值
            }
        }

        return cleaned;
    }

    internal Task<string> FetchRawCourseDataHtmlForDiagnosticAsync(string url, CancellationToken ct = default) =>
        GetAsync(url, ct, referer: url.Contains("mooc2-ans.chaoxing.com", StringComparison.OrdinalIgnoreCase)
            ? Mooc2Referer
            : CoursePageReferer);

    private static async Task<byte[]> ReadBoundedBytesWithProgressAsync(
        HttpContent content,
        long maxBytes,
        long? totalBytes,
        IProgress<(long DownloadedBytes, long? TotalBytes)>? progress,
        CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = totalBytes is > 0 and <= 32 * 1024 * 1024
            ? new MemoryStream((int)totalBytes.Value)
            : new MemoryStream();
        var buffer = new byte[64 * 1024];
        long total = 0;
        var lastReport = 0L;
        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read <= 0) break;
            total += read;
            if (total > maxBytes)
                throw new ChaoxingApiException("资料体积超过 150 MB 上限，请改用浏览器下载");
            ms.Write(buffer, 0, read);

            if (progress is not null && (total - lastReport >= 64 * 1024 || (totalBytes is { } tb && total >= tb)))
            {
                lastReport = total;
                progress.Report((total, totalBytes));
            }
        }
        progress?.Report((total, totalBytes ?? total));
        return ms.ToArray();
    }
}
