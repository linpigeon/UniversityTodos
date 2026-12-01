using System.Text.RegularExpressions;

namespace UniversityTodos.Models;

/// <summary>展示层文本清洗。</summary>
public static partial class DisplayText
{
    /// <summary>
    /// 去掉课程名/作业标题开头的学期前缀（「2026秋-」「26-27-1学期 」「26-27-1 」等）。
    /// 这些前缀来自教师的命名习惯，对「这是哪门课」没有信息量，还挤占显示宽度。
    /// 只剥离开头的一段，不动中间内容。
    /// </summary>
    public static string StripTermPrefix(string text)
        => string.IsNullOrEmpty(text) ? text : TermPrefixRegex().Replace(text, "");

    /// <summary>
    /// 精简学科/课程名称：
    /// <list type="bullet">
    ///   <item>剥离开头学期前缀（如「2026秋-」「2026-2027-1 」）；</item>
    ///   <item>剥离末尾携带学期、班级、年级、专业或教学班编号的括号/后缀（如「（2026秋-计算机2301班）」「(软件工程2301)」「-03班」「[重修]」）；</item>
    ///   <item>保留课程本体（如「概率论与数理统计B」「大学物理」），若清洗后为空则回退原文。</item>
    /// </list>
    /// </summary>
    public static string SimplifySubject(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;

        var cleaned = StripTermPrefix(text.Trim()).Trim();
        var prev = string.Empty;
        while (cleaned.Length > 0 && cleaned != prev)
        {
            prev = cleaned;
            cleaned = TrailingClassBracketRegex().Replace(cleaned, string.Empty).Trim();
            cleaned = TrailingClassDashRegex().Replace(cleaned, string.Empty).Trim();
        }

        return string.IsNullOrWhiteSpace(cleaned) ? StripTermPrefix(text.Trim()).Trim() : cleaned;
    }

    [GeneratedRegex(@"^\s*(\d{4}[春秋]\s*[-—–]?\s*|\d{4}[-–]\d{4}[-–]\d\s*学期\s*|\d{2}[-–]\d{2}[-–]\d\s*(学期)?\s*)",
        RegexOptions.Compiled)]
    private static partial Regex TermPrefixRegex();

    // 末尾括号里含学期/班级/年级/教学班/线上线下/重修等行政信息时整体剥离（不影响纯课程后缀如「（上）」「（二）」）。
    [GeneratedRegex(@"\s*[（(\[【][^）)\]】]*(\d{2,4}[春秋级班]?|班|学期|专业|学院|教学|线上|线下|重修|公选|必修|选修|通识|网课|慕课|MOOC)[^）)\]】]*[）)\]】]\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex TrailingClassBracketRegex();

    // 末尾用短横/下划线接班级或教学班编号（如「-计算机2301班」「-03班」「_23级1班」）。
    [GeneratedRegex(@"\s*[-—–_]\s*([^\s\-—–_]*(\d{2,}班|级\d*班?|\d{2,4}[春秋])|\d{1,3}班)\s*$",
        RegexOptions.Compiled)]
    private static partial Regex TrailingClassDashRegex();
}
