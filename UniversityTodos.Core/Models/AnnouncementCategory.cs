using System;

namespace UniversityTodos.Models;

/// <summary>平台公告（雨课堂 / 学习通）的语义分类。</summary>
public enum AnnouncementCategory
{
    /// <summary>调课、停补课、换教室、线上会议、签到与考勤类通知。</summary>
    ScheduleAndAttendance = 0,

    /// <summary>考试、测验、作业、实验报告、论文答辩、成绩与截止提醒。</summary>
    ExamAndHomework = 1,

    /// <summary>课件、PPT/PDF、讲义、复习资料、视频回放与课程群链接。</summary>
    MaterialAndCourseware = 2,

    /// <summary>归属具体课程的一般教学通知。</summary>
    CourseNotice = 3,

    /// <summary>无具体课程归属的系统、学院或老师通用通知。</summary>
    SystemAndOther = 4,
}

/// <summary>
/// 平台公告本地分类器：基于标题、正文与课程归属将雨课堂 / 学习通公告归入 5 类，
/// 无需额外网络请求，完全兼容历史缓存。
/// </summary>
public static class AnnouncementClassifier
{
    public const string KeyAll = "all";
    public const string KeySchedule = "schedule";
    public const string KeyExam = "exam";
    public const string KeyMaterial = "material";
    public const string KeyCourse = "course";
    public const string KeySystem = "system";

    private static readonly string[] ScheduleKeywords =
    [
        "调课", "停课", "补课", "换教室", "教室变更", "改到", "上课地点", "上课时间",
        "线上上课", "线上授课", "腾讯会议", "会议号", "直播课", "签到", "考勤",
        "点名", "请假", "放假", "节假日", "实验时间", "上机时间", "实验地点",
    ];

    private static readonly string[] ExamKeywords =
    [
        "考试", "期中", "期末", "补考", "缓考", "重修", "测验", "小测", "随堂测",
        "作业", "实验报告", "大作业", "论文", "答辩", "结课", "提交", "截止",
        "成绩", "查分", "分数", "互评", "打回", "重做", "学习任务", "考核",
    ];

    private static readonly string[] MaterialKeywords =
    [
        "课件", "ppt", "pdf", "讲义", "资料", "教材", "题库", "复习", "提纲",
        "重点", "答案", "解析", "参考", "视频", "录屏", "回放", "网盘", "提取码",
        "群号", "qq群", "微信群", "加群",
    ];

    public static AnnouncementCategory Classify(TodoItem item)
    {
        if (item.Kind != TodoKind.Announcement)
            return AnnouncementCategory.CourseNotice;

        var title = item.Title ?? string.Empty;
        var note = item.Note ?? string.Empty;

        // 标题优先于正文：标题明确写出「调课」「期末考试」「课件」时，不被正文里附带词汇带偏。
        if (ContainsAny(title, ScheduleKeywords)) return AnnouncementCategory.ScheduleAndAttendance;
        if (ContainsAny(title, ExamKeywords)) return AnnouncementCategory.ExamAndHomework;
        if (ContainsAny(title, MaterialKeywords)) return AnnouncementCategory.MaterialAndCourseware;

        if (ContainsAny(note, ScheduleKeywords)) return AnnouncementCategory.ScheduleAndAttendance;
        if (ContainsAny(note, ExamKeywords)) return AnnouncementCategory.ExamAndHomework;
        if (ContainsAny(note, MaterialKeywords)) return AnnouncementCategory.MaterialAndCourseware;

        var hasCourse = item.Source == TodoSource.Ykt
                        || item.ClassroomId > 0
                        || !string.IsNullOrWhiteSpace(item.Subject);
        return hasCourse ? AnnouncementCategory.CourseNotice : AnnouncementCategory.SystemAndOther;
    }

    public static string ToKey(AnnouncementCategory category) => category switch
    {
        AnnouncementCategory.ScheduleAndAttendance => KeySchedule,
        AnnouncementCategory.ExamAndHomework => KeyExam,
        AnnouncementCategory.MaterialAndCourseware => KeyMaterial,
        AnnouncementCategory.CourseNotice => KeyCourse,
        _ => KeySystem,
    };

    public static string ToLabel(AnnouncementCategory category) => category switch
    {
        AnnouncementCategory.ScheduleAndAttendance => "调课考勤",
        AnnouncementCategory.ExamAndHomework => "作业考试",
        AnnouncementCategory.MaterialAndCourseware => "课件资料",
        AnnouncementCategory.CourseNotice => "课程通知",
        _ => "系统通知",
    };

    public static string KeyToLabel(string? key) => key switch
    {
        KeySchedule => "调课考勤",
        KeyExam => "作业考试",
        KeyMaterial => "课件资料",
        KeyCourse => "课程通知",
        KeySystem => "系统通知",
        _ => "全部",
    };

    public static string NormalizeKey(string? key) => key switch
    {
        KeySchedule or KeyExam or KeyMaterial or KeyCourse or KeySystem => key,
        _ => KeyAll,
    };

    private static bool ContainsAny(string text, string[] keywords)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        foreach (var kw in keywords)
        {
            if (text.Contains(kw, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
