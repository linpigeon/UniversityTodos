using System;

namespace UniversityTodos.Services;

/// <summary>
/// 学习通页面与接口地址。集中在一处，避免「任务点请求」「互动活动」与「界面直达按钮」各拼一份后悄悄分叉。
/// </summary>
public static class ChaoxingUrls
{
    /// <summary>超星统一登录页（refer 使用 HTTPS，避免移动端 WebView 明文跳转报错）。</summary>
    public const string LoginPage =
        "https://passport2.chaoxing.com/login?loginType=4&newversion=true&refer=https://i.chaoxing.com";

    /// <summary>学习通全局作业列表页（跨课程「我的作业」兜底入口，无需课程签名）。</summary>
    public const string HomeworkList = "https://mooc1-api.chaoxing.com/work/stu-work";

    /// <summary>学习通全局考试列表页（服务端渲染 HTML）。</summary>
    public const string ExamList = "https://mooc1-api.chaoxing.com/exam-ans/exam/phone/examcode";

    /// <summary>课程列表接口（JSON）。</summary>
    public const string CourseList = "https://mooc1-api.chaoxing.com/mycourse/backclazzdata?view=json&rss=1";

    /// <summary>
    /// 课程首页（<c>stucoursemiddle</c>）。
    /// <para>
    /// courseId / clazzId / personId 三元组缺一不可且不能混用；
    /// 任一 id 不成立时返回 null，宁可禁用入口也不拼一个会打开空白页（或别的课）的地址。
    /// </para>
    /// </summary>
    public static string? CoursePage(long courseId, long clazzId, long personId)
    {
        if (courseId <= 0 || clazzId <= 0 || personId <= 0) return null;

        return FormattableString.Invariant(
            $"https://mooc1-2.chaoxing.com/visit/stucoursemiddle?courseid={courseId}&clazzid={clazzId}&vc=1&cpi={personId}");
    }

    /// <summary>课程「任务」页活动列表接口（用于提取分组任务 activeType=35 与主题讨论 activeType=5）。</summary>
    public static string? ActiveList(long courseId, long clazzId, string fid, long? timestampMs = null)
    {
        if (courseId <= 0 || clazzId <= 0) return null;
        var ts = timestampMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var safeFid = Uri.EscapeDataString(string.IsNullOrWhiteSpace(fid) ? "0" : fid.Trim());

        return FormattableString.Invariant(
            $"https://mobilelearn.chaoxing.com/v2/apis/active/student/activelist?fid={safeFid}&courseId={courseId}&classId={clazzId}&showNotStartedActive=0&_={ts}");
    }

    /// <summary>分组任务学生端详情页地址。</summary>
    public static string GroupTaskDetail(long activeId, long courseId, long clazzId, string fid)
    {
        var safeFid = Uri.EscapeDataString(string.IsNullOrWhiteSpace(fid) ? "0" : fid.Trim());
        return FormattableString.Invariant(
            $"https://mobilelearn.chaoxing.com/page/renwuNew/stu/taskDetailStuForAnswer_new?activeId={activeId}&courseId={courseId}&classId={clazzId}&fid={safeFid}&timetable=0");
    }

    /// <summary>分组任务个人/小组提交状态核验接口。</summary>
    public static string? GroupTaskMyInfo(long activeId, string puid)
    {
        if (activeId <= 0 || string.IsNullOrWhiteSpace(puid)) return null;
        var safePuid = Uri.EscapeDataString(puid.Trim());
        return FormattableString.Invariant(
            $"https://mobilelearn.chaoxing.com/v2/apis/taskStu/getMyGroupInfo?activeId={activeId}&puid={safePuid}");
    }

    /// <summary>主题讨论详情信息接口（用于获取 <c>topicV3Url</c> 跳转地址）。</summary>
    public static string? TopicDiscussInfo(long activeId)
    {
        if (activeId <= 0) return null;
        return FormattableString.Invariant(
            $"https://mobilelearn.chaoxing.com/v2/apis/discuss/getTopicDiscussInfo?activeId={activeId}");
    }

    /// <summary>课程任务列表页兜底地址。</summary>
    public static string ActiveListPage(long courseId, long clazzId, long personId) =>
        FormattableString.Invariant(
            $"https://mobilelearn.chaoxing.com/page/active/stuActiveList?courseid={courseId}&clazzid={clazzId}&cpi={personId}&ut=s");

    /// <summary>
    /// 课程资料列表页（MOOC 2.0 <c>mooc2-ans/coursedata/stu-datalist</c> 或 MOOC 1.0 兜底）。
    /// 支持传入 <paramref name="dataId"/> / <paramref name="dataName"/> / <paramref name="enc"/> 下钻子文件夹。
    /// </summary>
    public static string? CourseDataList(
        long courseId,
        long clazzId,
        long personId,
        string? dataId = null,
        string? dataName = null,
        string? enc = null,
        bool mooc2 = true)
    {
        if (courseId <= 0 || clazzId <= 0 || personId <= 0) return null;

        var prefix = mooc2
            ? "https://mooc2-ans.chaoxing.com/mooc2-ans/coursedata/stu-datalist"
            : "https://mooc1-2.chaoxing.com/coursedata/stu-datalist";

        var url = FormattableString.Invariant(
            $"{prefix}?courseid={courseId}&clazzid={clazzId}&cpi={personId}&ut=s");

        if (!string.IsNullOrWhiteSpace(dataId))
            url += $"&dataId={Uri.EscapeDataString(dataId.Trim())}";
        if (!string.IsNullOrWhiteSpace(dataName))
            url += $"&dataName={Uri.EscapeDataString(dataName.Trim())}";
        if (!string.IsNullOrWhiteSpace(enc))
            url += $"&enc={Uri.EscapeDataString(enc.Trim())}";

        return url;
    }

    /// <summary>课程资料文件下载接口（MOOC 1.0 主通道，返回 302 跳转云盘 CDN 直链）。</summary>
    public static string? CourseDataDownload(
        string dataId,
        long courseId,
        long clazzId,
        long personId,
        string? enc = null)
    {
        if (string.IsNullOrWhiteSpace(dataId) || courseId <= 0 || clazzId <= 0 || personId <= 0)
            return null;

        var url = FormattableString.Invariant(
            $"https://mooc1.chaoxing.com/coursedata/downloadData?dataId={Uri.EscapeDataString(dataId.Trim())}&classId={clazzId}&cpi={personId}&courseId={courseId}&ut=s");
        if (!string.IsNullOrWhiteSpace(enc))
            url += $"&enc={Uri.EscapeDataString(enc.Trim())}";
        return url;
    }

    /// <summary>课程资料文件下载接口（MOOC 2.0 备选通道）。</summary>
    public static string? CourseDataDownloadMooc2(
        string dataId,
        long courseId,
        long clazzId,
        long personId,
        string? enc = null)
    {
        if (string.IsNullOrWhiteSpace(dataId) || courseId <= 0 || clazzId <= 0 || personId <= 0)
            return null;

        var url = FormattableString.Invariant(
            $"https://mooc2-ans.chaoxing.com/mooc2-ans/coursedata/downloadData?dataId={Uri.EscapeDataString(dataId.Trim())}&classId={clazzId}&cpi={personId}&courseId={courseId}&ut=s");
        if (!string.IsNullOrWhiteSpace(enc))
            url += $"&enc={Uri.EscapeDataString(enc.Trim())}";
        return url;
    }
}
