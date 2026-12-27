using System;
using System.Collections.Generic;
using System.Linq;
using UniversityTodos.Models;

namespace UniversityTodos.Services;

/// <summary>合并导入的结果统计。</summary>
public sealed record ScheduleMergeResult(int Added, int Updated, int Skipped, int Removed = 0)
{
    /// <summary>是否有净变更（用于决定要不要落盘与提示）。</summary>
    public bool HasChanges => Added > 0 || Updated > 0 || Removed > 0;

    public override string ToString() => Removed > 0
        ? $"新增 {Added}、更新 {Updated}、清理旧排课 {Removed}、跳过 {Skipped}"
        : $"新增 {Added}、更新 {Updated}、跳过 {Skipped}";
}

/// <summary>
/// 课表**合并导入**。
/// <para>
/// 为什么是「合并」而不是「覆盖」：教务系统重新导出时未必包含全部课程
/// （可能只导了一部分、或用户手动补录过课程），覆盖会**静默删掉**这些条目。
/// 因此这里只做增/改，**绝不删除**既有条目。
/// </para>
/// <para>
/// 匹配键为 `学期|课程名|星期|起始节|结束节|起始周|结束周|单双周`：
/// 命中且内容有变化 → 沿用既有 Id 更新；命中且完全一致 → 跳过；未命中 → 新增。
/// 跨学期同课程、同课程单周与双周都必须并存，因此学期与单双周也进入匹配键。
/// </para>
/// </summary>
public static class ScheduleMerge
{
    /// <summary>
    /// 归一化课程名：去掉教务调课/重修等前导标记（<c>【调】</c>、<c>【Tune】</c>、<c>【重修】</c>）
    /// 与首尾空白并转小写，用于识别「同一门课调课前后的新旧排课」。
    /// </summary>
    public static string NormalizeCourseName(string? name)
    {
        var s = (name ?? string.Empty).Trim();
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var prefix in new[] { "【调】", "【Tune】", "【重修】", "[调]", "（调）", "(调)" })
            {
                if (s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    s = s[prefix.Length..].TrimStart();
                    changed = true;
                }
            }
        }
        return s.Trim().ToLowerInvariant();
    }

    /// <summary>构造匹配键（课程名归一化：去调课标记/首尾空白 + 转小写，避免调课前后的同槽位重复导入）。</summary>
    public static string MatchKey(ScheduleItem item) => string.Join('|',
        item.Term,
        NormalizeCourseName(item.Name),
        item.Weekday,
        item.StartPeriod,
        item.EndPeriod,
        item.StartWeek,
        item.EndWeek,
        item.WeekParity);

    /// <summary>匹配键一致时，判断其余可编辑字段（含【调】显示名、教师、地点、时间）是否也一致。</summary>
    public static bool SameContent(ScheduleItem a, ScheduleItem b) =>
        a.Name.Trim() == b.Name.Trim()
        && a.WeekParity == b.WeekParity
        && (a.Teacher ?? string.Empty) == (b.Teacher ?? string.Empty)
        && (a.Location ?? string.Empty) == (b.Location ?? string.Empty)
        && a.StartTime == b.StartTime
        && a.EndTime == b.EndTime;

    /// <summary>
    /// 把解析出的条目合并进既有课表。
    /// <para>
    /// **整批先校验再写入**：任一条目不合法就一条都不写，避免留下「导入了一半」的课表。
    /// 写入中途出错时回滚本次新建的条目（更新既有条目的沿用原 Id，不动其数据）。
    /// </para>
    /// </summary>
    public static (List<ScheduleItem> Items, ScheduleMergeResult Result) Merge(
        IReadOnlyList<ScheduleItem> existing, IReadOnlyList<ScheduleItem> incoming, int term)
    {
        var normalized = incoming
            .Select(i => { i.Term = term != 0 ? term : i.Term; return i; })
            .ToList();

        // 整批先校验：不合法就一条都不写。
        foreach (var item in normalized) ScheduleStore.ValidateOne(item);

        var result = existing.ToList();
        var byKey = new Dictionary<string, ScheduleItem>(StringComparer.Ordinal);
        foreach (var item in result) byKey[MatchKey(item)] = item;

        var added = 0;
        var updated = 0;
        var skipped = 0;
        var createdIds = new List<string>();

        try
        {
            foreach (var item in normalized)
            {
                var key = MatchKey(item);
                if (!byKey.TryGetValue(key, out var hit))
                {
                    if (string.IsNullOrWhiteSpace(item.Id)) item.Id = Guid.NewGuid().ToString("N");
                    result.Add(item);
                    byKey[key] = item;
                    createdIds.Add(item.Id);
                    added++;
                    continue;
                }

                if (SameContent(hit, item))
                {
                    skipped++;
                    continue;
                }

                // 沿用既有 Id 原地更新，并保留用户手动设置的课程配色与备注。
                item.Id = hit.Id;
                if (string.IsNullOrWhiteSpace(item.CustomColor)) item.CustomColor = hit.CustomColor;
                if (string.IsNullOrWhiteSpace(item.Note)) item.Note = hit.Note;
                var index = result.IndexOf(hit);
                result[index] = item;
                byKey[key] = item;
                updated++;
            }
        }
        catch
        {
            // 回滚本次新建的条目，避免部分导入。
            foreach (var id in createdIds) result.RemoveAll(i => i.Id == id);
            throw;
        }

        return (result, new ScheduleMergeResult(added, updated, skipped));
    }

    /// <summary>
    /// 教务课表同步导入（支持调课/停课后的旧排课清理）：
    /// <para>
    /// 对本次教务导入中出现的每一门课程（按 <see cref="NormalizeCourseName"/> 归组），
    /// 清理本学期内已不在本次最新排课中的过期条目（例如原本 <c>1-16周</c> 调课后拆成了
    /// <c>1-5周</c>、<c>7-16周</c> + 周六 <c>6周</c>，旧的 <c>1-16周</c> 会被精准移除），
    /// 同时完整保留其他学期与用户手动添加的无关课程，绝不误删。
    /// </para>
    /// </summary>
    public static (List<ScheduleItem> Items, ScheduleMergeResult Result) SyncImportedTerm(
        IReadOnlyList<ScheduleItem> existing, IReadOnlyList<ScheduleItem> incoming, int term)
    {
        var normalized = incoming
            .Select(i => { i.Term = term != 0 ? term : i.Term; return i; })
            .ToList();
        foreach (var item in normalized) ScheduleStore.ValidateOne(item);

        var targetTerm = term != 0 ? term : (normalized.FirstOrDefault()?.Term ?? 0);
        var incomingCourses = new HashSet<string>(
            normalized.Select(i => NormalizeCourseName(i.Name)).Where(n => n.Length > 0),
            StringComparer.Ordinal);
        var incomingKeys = new HashSet<string>(normalized.Select(MatchKey), StringComparer.Ordinal);

        var retained = new List<ScheduleItem>(existing.Count);
        var removed = 0;
        foreach (var item in existing)
        {
            var sameTerm = targetTerm == 0 || item.Term == targetTerm;
            if (sameTerm
                && incomingCourses.Contains(NormalizeCourseName(item.Name))
                && !incomingKeys.Contains(MatchKey(item)))
            {
                removed++;
                continue;
            }
            retained.Add(item);
        }

        var (merged, mergeResult) = Merge(retained, normalized, term);
        return (merged, mergeResult with { Removed = removed });
    }
}