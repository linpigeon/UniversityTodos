using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using UniversityTodos.Services;

namespace UniversityTodos.Models;

/// <summary>
/// 雨课堂单节历史课堂（type=14）或独立课件卡片（type=2）的摘要条目。
/// </summary>
public sealed class YktPptLessonItem
{
    public long ActivityId { get; init; }
    public string LessonId { get; init; } = string.Empty;
    public long ClassroomId { get; init; }
    public int UniversityId { get; init; }
    public string CourseName { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public DateTimeOffset? CreatedAt { get; init; }

    /// <summary>true = 独立课件卡片（type=2，走 cards/detlist）；false = 历史课堂回放（type=14，走 lesson-summary / review）。</summary>
    public bool IsCoursewareCard { get; init; }

    public string KindLabel => IsCoursewareCard ? "课件" : "历史课堂";

    public string DateText => CreatedAt is { } dt
        ? dt.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
        : "未知时间";

    public string ShortDateText => CreatedAt is { } dt
        ? dt.ToLocalTime().ToString("MM-dd HH:mm")
        : string.Empty;
}

/// <summary>单页幻灯片信息。</summary>
public sealed class YktSlideItem
{
    /// <summary>1 基页码。</summary>
    public int PageNumber { get; init; }

    /// <summary>原始幻灯片索引（来自服务端，可能从 0 或 1 开始）。</summary>
    public int RawIndex { get; init; }

    /// <summary>高清封面图地址（已统一升级为 https）。</summary>
    public string ImageUrl { get; init; } = string.Empty;

    /// <summary>缩略图地址（缺失时复用 <see cref="ImageUrl"/>）。</summary>
    public string ThumbnailUrl { get; init; } = string.Empty;

    public int Width { get; init; }
    public int Height { get; init; }
    public bool HasProblem { get; init; }
}

/// <summary>一节历史课堂或课件卡片内的一份 PPT（单节课可能先后放映多份 PPT）。</summary>
public sealed class YktPresentation
{
    public string PresentationId { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public IReadOnlyList<YktSlideItem> Slides { get; init; } = [];

    /// <summary>true 表示新版完整接口不可用，当前结果来自旧版课堂回顾时间线（可能仅含课上展示过的页面）。</summary>
    public bool IsPartialFallback { get; init; }

    /// <summary>从 detail 接口读到的理论总页数（仅回退模式下用于对比提示）。</summary>
    public int? ExpectedTotalSlides { get; init; }

    /// <summary>面向用户的来源或完整性补充说明。</summary>
    public string SourceNote { get; init; } = string.Empty;

    public int SlideCount => Slides.Count;
}

/// <summary>
/// 雨课堂历史课堂 PPT 接口响应的纯函数解析器（无外部状态、裁剪安全，供客户端与离线自检共用）。
/// </summary>
public static class YktPptParser
{
    /// <summary>从学习日志中提取历史课堂（type=14）与独立课件卡片（type=2）。</summary>
    public static IReadOnlyList<YktPptLessonItem> ExtractLessonsFromActivities(
        IReadOnlyList<YktActivity> activities,
        long classroomId,
        int universityId,
        string courseName)
    {
        if (activities.Count == 0) return [];

        var list = new List<YktPptLessonItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var act in activities)
        {
            if (act.Type != YktActivityType.Lesson && act.Type != YktActivityType.Courseware)
                continue;

            var lessonId = act.CoursewareId?.Trim();
            if (string.IsNullOrEmpty(lessonId)) continue;

            var isCard = act.Type == YktActivityType.Courseware;
            var dedupKey = $"{(isCard ? "card" : "lesson")}:{lessonId}";
            if (!seen.Add(dedupKey)) continue;

            var title = string.IsNullOrWhiteSpace(act.Title)
                ? (isCard ? $"课件 #{lessonId}" : $"课堂 #{lessonId}")
                : act.Title.Trim();

            list.Add(new YktPptLessonItem
            {
                ActivityId = act.Id,
                LessonId = lessonId,
                ClassroomId = classroomId,
                UniversityId = universityId,
                CourseName = courseName,
                Title = title,
                CreatedAt = ParseTimestamp(act.CreateTime.Milliseconds),
                IsCoursewareCard = isCard,
            });
        }

        return list
            .OrderByDescending(i => i.CreatedAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(i => i.ActivityId)
            .ToList();
    }

    /// <summary>解析 <c>/api/v3/lesson-summary/student</c> 返回的 <c>data.presentations[]</c>。</summary>
    public static IReadOnlyList<(string Id, string Title)> ParseLessonSummaryPresentations(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object) return [];
        if (!TryGetPropertyIgnoreCase(data, "presentations", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return [];

        var list = new List<(string Id, string Title)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var id = ReadIdString(item, "id") ?? ReadIdString(item, "presentationId") ?? ReadIdString(item, "presentation_id");
            if (string.IsNullOrWhiteSpace(id) || !seen.Add(id)) continue;
            var title = ReadString(item, "title") ?? ReadString(item, "name") ?? string.Empty;
            list.Add((id, title.Trim()));
        }
        return list;
    }

    /// <summary>
    /// 解析 <c>/api/v3/lesson-summary/student/presentation</c> 或 <c>/v2/api/web/cards/detlist</c>
    /// 返回的幻灯片列表（兼容大小写与 <c>cover</c>/<c>coverAlt</c>/<c>thumbnail</c>）。
    /// </summary>
    public static IReadOnlyList<YktSlideItem> ParsePresentationSlides(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object) return [];
        if (!TryGetPropertyIgnoreCase(data, "slides", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return [];

        var raw = new List<(int SortOrder, int RawIndex, string ImageUrl, string ThumbUrl, int Width, int Height, bool HasProblem)>();
        var seq = 0;
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var cover = NormalizeImageUrl(
                ReadString(item, "cover")
                ?? ReadString(item, "coverAlt")
                ?? ReadString(item, "cover_alt")
                ?? ReadString(item, "url")
                ?? ReadString(item, "img"));
            if (string.IsNullOrEmpty(cover)) continue;

            var thumb = NormalizeImageUrl(
                ReadString(item, "thumbnail")
                ?? ReadString(item, "thumb")
                ?? ReadString(item, "coverAlt")) ?? cover;

            var rawIndex = ReadInt(item, "index") ?? ReadInt(item, "page") ?? seq;
            var width = ReadInt(item, "width") ?? 0;
            var height = ReadInt(item, "height") ?? 0;
            var hasProblem = TryGetPropertyIgnoreCase(item, "problem", out var prob)
                             && prob.ValueKind == JsonValueKind.Object;

            raw.Add((seq, rawIndex, cover, thumb, width, height, hasProblem));
            seq++;
        }

        // 若接口给出了明确且互不相同的 index，按 index 升序；否则保持数组原顺序。
        var ordered = raw.Count > 1 && raw.Select(r => r.RawIndex).Distinct().Count() == raw.Count
            ? raw.OrderBy(r => r.RawIndex).ToList()
            : raw;

        var result = new List<YktSlideItem>(ordered.Count);
        for (var i = 0; i < ordered.Count; i++)
        {
            var r = ordered[i];
            result.Add(new YktSlideItem
            {
                PageNumber = i + 1,
                RawIndex = r.RawIndex,
                ImageUrl = r.ImageUrl,
                ThumbnailUrl = r.ThumbUrl,
                Width = r.Width,
                Height = r.Height,
                HasProblem = r.HasProblem,
            });
        }
        return result;
    }

    /// <summary>
    /// 解析旧版回退接口 <c>/api/v3/classroom-report/student/review</c> 的 <c>data.timelineList</c>：
    /// 仅取 <c>type == "slide"</c> 且 <c>visible != false</c> 的条目，按 <c>index</c> 去重（保留 <c>firstTime</c> 最早者）并升序排列。
    /// </summary>
    public static IReadOnlyList<YktSlideItem> ParseReviewTimelineSlides(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object) return [];
        if (!TryGetPropertyIgnoreCase(data, "timelineList", out var arr)
            && !TryGetPropertyIgnoreCase(data, "timeline_list", out arr))
            return [];
        if (arr.ValueKind != JsonValueKind.Array) return [];

        var byIndex = new Dictionary<int, (long FirstTime, string Cover, int Width, int Height)>();
        var fallbackOrder = 0;
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var type = ReadString(item, "type");
            if (!string.Equals(type, "slide", StringComparison.OrdinalIgnoreCase)) continue;

            if (TryGetPropertyIgnoreCase(item, "visible", out var vis) && vis.ValueKind == JsonValueKind.False)
                continue;

            var cover = NormalizeImageUrl(ReadString(item, "cover") ?? ReadString(item, "coverAlt"));
            if (string.IsNullOrEmpty(cover)) continue;

            var idx = ReadInt(item, "index") ?? fallbackOrder++;
            var firstTime = ReadLong(item, "firstTime") ?? ReadLong(item, "first_time") ?? long.MaxValue;
            var width = ReadInt(item, "width") ?? 0;
            var height = ReadInt(item, "height") ?? 0;

            if (!byIndex.TryGetValue(idx, out var existing) || firstTime < existing.FirstTime)
                byIndex[idx] = (firstTime, cover, width, height);
        }

        var sorted = byIndex.OrderBy(kv => kv.Key).ToList();
        var slides = new List<YktSlideItem>(sorted.Count);
        for (var i = 0; i < sorted.Count; i++)
        {
            var (idx, info) = sorted[i];
            slides.Add(new YktSlideItem
            {
                PageNumber = i + 1,
                RawIndex = idx,
                ImageUrl = info.Cover,
                ThumbnailUrl = info.Cover,
                Width = info.Width,
                Height = info.Height,
            });
        }
        return slides;
    }

    /// <summary>解析 <c>/api/v3/classroom-report/student/detail</c> 中的预期总页数。</summary>
    public static int? ParseDetailExpectedSlideCount(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object) return null;
        if (!TryGetPropertyIgnoreCase(data, "presentation", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return null;

        var total = 0;
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var count = ReadInt(item, "totalCount") ?? ReadInt(item, "total_count") ?? 0;
            if (count > 0) total += count;
        }
        return total > 0 ? total : null;
    }

    /// <summary>将图片 URL 统一提升为 HTTPS（避免混合内容或明文下载被拦截）。</summary>
    public static string? NormalizeImageUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        if (s.StartsWith("//", StringComparison.Ordinal))
            return "https:" + s;
        if (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            return "https://" + s[7..];
        return s.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? s : null;
    }

    private static DateTimeOffset? ParseTimestamp(long? raw)
    {
        if (raw is not { } v || v <= 0) return null;
        try
        {
            return v >= 1_000_000_000_000L
                ? DateTimeOffset.FromUnixTimeMilliseconds(v)
                : DateTimeOffset.FromUnixTimeSeconds(v);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value)) return true;
        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static string? ReadString(JsonElement obj, string name)
    {
        if (!TryGetPropertyIgnoreCase(obj, name, out var v)) return null;
        return v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }

    private static string? ReadIdString(JsonElement obj, string name)
    {
        if (!TryGetPropertyIgnoreCase(obj, name, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString()?.Trim(),
            JsonValueKind.Number when v.TryGetInt64(out var n) => n.ToString(),
            _ => null,
        };
    }

    private static int? ReadInt(JsonElement obj, string name)
    {
        if (!TryGetPropertyIgnoreCase(obj, name, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.Number when v.TryGetInt32(out var i) => i,
            JsonValueKind.String when int.TryParse(v.GetString(), out var i) => i,
            _ => null,
        };
    }

    private static long? ReadLong(JsonElement obj, string name)
    {
        if (!TryGetPropertyIgnoreCase(obj, name, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.Number when v.TryGetInt64(out var l) => l,
            JsonValueKind.String when long.TryParse(v.GetString(), out var l) => l,
            _ => null,
        };
    }
}
