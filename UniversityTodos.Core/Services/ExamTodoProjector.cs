using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using UniversityTodos.Models;

namespace UniversityTodos.Services;

/// <summary>
/// 将教务获取与手动添加的 <see cref="ExamInfo"/> 实时投影为只读待办 <see cref="TodoItem"/>。
/// <para>
/// 采用派生投影而非复制到自建待办，原因有三：
/// 1) 教务刷新或改考场/时间时不会产生重复或陈旧副本；
/// 2) 稳定 ID 保持不变，用户的星标、加入我的一天、本地勾选与提醒去重状态全部保留；
/// 3) 考试结束后（<c>now &gt;= EndAt</c>）自动归为已完成并移出「我的一天 / 计划内 / 小组件」，不误报「已过期」。
/// </para>
/// </summary>
public static class ExamTodoProjector
{
    public const string IdPrefix = "exam-jw-";

    /// <summary>根据考试元数据计算稳定去重 ID（改考场、座号、备注或刷新教务均不改变 ID）。</summary>
    public static string BuildStableId(ExamInfo exam)
    {
        var courseKey = !string.IsNullOrWhiteSpace(exam.CourseCode)
                        && !string.Equals(exam.CourseCode.Trim(), "MANUAL", StringComparison.OrdinalIgnoreCase)
            ? exam.CourseCode.Trim().ToUpperInvariant()
            : NormalizeKey(exam.CourseName);
        var raw = string.Create(
            CultureInfo.InvariantCulture,
            $"{exam.AcademicYear}|{exam.Semester}|{courseKey}|{exam.StartAt:yyyyMMddHHmm}");
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return IdPrefix + Convert.ToHexString(hash.AsSpan(0, 6)).ToLowerInvariant();
    }

    /// <summary>将考试列表按 <paramref name="now"/> 投影为待办条目集合。</summary>
    public static List<TodoItem> Project(IEnumerable<ExamInfo>? exams, DateTimeOffset now)
    {
        var result = new List<TodoItem>();
        if (exams is null) return result;

        var usedIds = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var exam in exams)
        {
            if (exam is null || string.IsNullOrWhiteSpace(exam.CourseName))
                continue;
            if (exam.StartAt.Year < 2000 || exam.StartAt.Year > 2100)
                continue;

            var startAt = ToLocalOffset(exam.StartAt);
            var endAt = exam.EndAt > exam.StartAt
                ? ToLocalOffset(exam.EndAt)
                : startAt.AddHours(2);

            var baseId = BuildStableId(exam);
            var id = baseId;
            if (usedIds.TryGetValue(baseId, out var count))
            {
                count++;
                usedIds[baseId] = count;
                id = $"{baseId}-{count}";
            }
            else
            {
                usedIds[baseId] = 1;
            }

            var courseName = DisplayText.StripTermPrefix(exam.CourseName.Trim());
            if (string.IsNullOrWhiteSpace(courseName))
                courseName = exam.CourseName.Trim();

            var cleanExamName = CleanExamName(exam.ExamName, courseName);
            var title = string.IsNullOrWhiteSpace(cleanExamName)
                ? $"{courseName}（考试）"
                : $"{courseName} · {cleanExamName}";

            var locationSummary = BuildLocationSummary(exam);
            var note = BuildDetailNote(exam, startAt, endAt);

            TodoStatus status;
            string statusText;
            if (now >= endAt)
            {
                status = TodoStatus.Completed;
                statusText = "已结束";
            }
            else if (now >= startAt)
            {
                status = TodoStatus.InProgress;
                statusText = "考试进行中";
            }
            else
            {
                status = TodoStatus.NotStarted;
                statusText = "未开始";
            }

            var tags = new List<string>();
            if (!string.IsNullOrWhiteSpace(exam.ExamMethod))
                tags.Add(exam.ExamMethod.Trim());
            if (string.Equals(exam.RetakeFlag?.Trim(), "是", StringComparison.Ordinal))
                tags.Add("重修");
            if (string.Equals(exam.CourseCode?.Trim(), "MANUAL", StringComparison.OrdinalIgnoreCase))
                tags.Add("手动补录");

            result.Add(new TodoItem
            {
                Id = id,
                Kind = TodoKind.Exam,
                Title = title,
                CourseName = courseName,
                Subject = courseName,
                DueAt = startAt,
                EndAt = endAt,
                Location = locationSummary,
                Status = status,
                PlatformStatusText = statusText,
                Note = note,
                Tags = tags,
            });
        }

        return result;
    }

    /// <summary>生成列表卡片与小组件上展示的精简「考场 · 座号」摘要。</summary>
    public static string? BuildLocationSummary(ExamInfo exam)
    {
        var parts = new List<string>(3);
        var loc = exam.Location?.Trim();
        var campus = exam.Campus?.Trim();
        var seat = exam.SeatNumber?.Trim();

        if (!string.IsNullOrWhiteSpace(loc))
        {
            if (!string.IsNullOrWhiteSpace(campus) && !loc.Contains(campus, StringComparison.OrdinalIgnoreCase))
                parts.Add($"{loc}（{campus}）");
            else
                parts.Add(loc);
        }
        else if (!string.IsNullOrWhiteSpace(campus))
        {
            parts.Add(campus);
        }

        if (!string.IsNullOrWhiteSpace(seat))
            parts.Add($"座号 {seat}");

        return parts.Count > 0 ? string.Join(" · ", parts) : null;
    }

    private static string CleanExamName(string? raw, string courseName)
    {
        var s = (raw ?? string.Empty).Trim();
        if (s.Length == 0) return string.Empty;
        if (string.Equals(s, "考试", StringComparison.Ordinal)
            || string.Equals(s, "手动添加", StringComparison.Ordinal))
            return string.Empty;

        s = DisplayText.StripTermPrefix(s).Trim();
        // 剥离正方常见「2026-2027-1学期期末考试」里的学年学期前缀
        var idx = s.IndexOf("学期", StringComparison.Ordinal);
        if (idx >= 0 && idx + 2 < s.Length)
            s = s[(idx + 2)..].Trim();

        if (s.Length == 0 || string.Equals(s, courseName, StringComparison.OrdinalIgnoreCase))
            return string.Empty;
        return s;
    }

    private static string BuildDetailNote(ExamInfo exam, DateTimeOffset startAt, DateTimeOffset endAt)
    {
        var lines = new List<string>();
        var zh = CultureInfo.GetCultureInfo("zh-CN");
        lines.Add($"考试时间：{startAt.ToString("yyyy-MM-dd ddd", zh)} {startAt:HH:mm} – {endAt:HH:mm}");

        var loc = exam.Location?.Trim();
        var campus = exam.Campus?.Trim();
        if (!string.IsNullOrWhiteSpace(loc) || !string.IsNullOrWhiteSpace(campus))
        {
            var place = !string.IsNullOrWhiteSpace(loc) && !string.IsNullOrWhiteSpace(campus)
                ? $"{loc} · {campus}"
                : (!string.IsNullOrWhiteSpace(loc) ? loc! : campus!);
            lines.Add($"考场地点：{place}");
        }

        if (!string.IsNullOrWhiteSpace(exam.SeatNumber))
            lines.Add($"座位号：{exam.SeatNumber.Trim()}");

        if (!string.IsNullOrWhiteSpace(exam.ExamName)
            && !string.Equals(exam.ExamName.Trim(), "手动添加", StringComparison.Ordinal))
            lines.Add($"考试名称：{exam.ExamName.Trim()}");

        if (!string.IsNullOrWhiteSpace(exam.ExamMethod))
            lines.Add($"考试方式：{exam.ExamMethod.Trim()}");

        if (string.Equals(exam.RetakeFlag?.Trim(), "是", StringComparison.Ordinal))
            lines.Add("修读类型：重修");

        var isManual = string.Equals(exam.CourseCode?.Trim(), "MANUAL", StringComparison.OrdinalIgnoreCase);
        if (!isManual && !string.IsNullOrWhiteSpace(exam.CourseCode))
            lines.Add($"课程代码：{exam.CourseCode.Trim()}");

        if (!string.IsNullOrWhiteSpace(exam.College))
            lines.Add($"开课学院：{exam.College.Trim()}");

        if (!string.IsNullOrWhiteSpace(exam.TeachingClass))
            lines.Add($"教学班：{exam.TeachingClass.Trim()}");

        if (!string.IsNullOrWhiteSpace(exam.Remark))
            lines.Add($"备注：{exam.Remark.Trim()}");

        return string.Join(Environment.NewLine, lines);
    }

    private static DateTimeOffset ToLocalOffset(DateTime dt) =>
        dt.Kind == DateTimeKind.Utc
            ? new DateTimeOffset(dt).ToLocalTime()
            : new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Local));

    private static string NormalizeKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw.Trim())
        {
            if (!char.IsWhiteSpace(ch))
                sb.Append(char.ToLowerInvariant(ch));
        }
        return sb.ToString();
    }
}
