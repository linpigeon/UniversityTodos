using System;
using System.Collections.Generic;

namespace UniversityTodos.Services;

/// <summary>
/// 雨课堂网页端站点配置与链接构造（支持长江 / 荷塘 / 黄河 / 标准版及各高校自定义 <c>*.yuketang.cn</c> 子域）。
/// <para>
/// 这些路径来自前端路由表实测，不要凭直觉拼：
/// </para>
/// <code>
/// /studentLog/:classroomid                         name=studentLog-view   课程日志页（作业/公告都在这里）
/// /noticeView/:classroomid/:noticeid               name=notice-view       单条公告
/// /exam/:cid/:eid                                  name=exam              考试/试卷类作业
/// /cloud/student/exercise/:classroomId/:leafId/:skuId name=exercise       章节作业（type=19，与 studentLog 跳转完全一致）
/// </code>
/// <para>
/// 特别注意：<c>/studentLog/{room}/homework</c> 与 <c>/studentLog/{room}/announcement</c>
/// <b>不是路由</b>，直接打开会落到 <c>/v2/web/errpage</c>。
/// </para>
/// </summary>
public static class YktUrls
{
    /// <summary>长江雨课堂主站（默认）。</summary>
    public const string ChangjiangBase = "https://changjiang.yuketang.cn";

    /// <summary>荷塘雨课堂。</summary>
    public const string HetangBase = "https://pro.yuketang.cn";

    /// <summary>黄河雨课堂。</summary>
    public const string HuangheBase = "https://huanghe.yuketang.cn";

    /// <summary>雨课堂标准版 / 主站。</summary>
    public const string StandardBase = "https://www.yuketang.cn";

    /// <summary>默认站点（向后兼容旧引用）。</summary>
    public const string DefaultBase = ChangjiangBase;

    /// <summary>向后兼容常量，指向默认长江雨课堂主站；运行时请优先使用 <see cref="CurrentBase"/>。</summary>
    public const string Base = ChangjiangBase;

    /// <summary>常见雨课堂版本预设列表。</summary>
    public static readonly IReadOnlyList<(string Key, string Label, string BaseUrl)> Presets =
    [
        ("changjiang", "长江雨课堂", ChangjiangBase),
        ("pro", "荷塘雨课堂", HetangBase),
        ("huanghe", "黄河雨课堂", HuangheBase),
        ("www", "雨课堂标准版", StandardBase),
    ];

    /// <summary>当前生效的雨课堂站点根地址（来自 <see cref="AppSettings.Current"/>）。</summary>
    public static string CurrentBase => NormalizeBaseUrl(AppSettings.Current.YktBaseUrl);

    /// <summary>当前生效的雨课堂主机名（如 <c>changjiang.yuketang.cn</c>、<c>pro.yuketang.cn</c>）。</summary>
    public static string CurrentHost => GetHost(CurrentBase);

    /// <summary>
    /// 尝试把用户输入归一化为合法的雨课堂根地址（<c>https://xxx.yuketang.cn</c>）。
    /// 支持只填主机名（如 <c>pro.yuketang.cn</c>）或贴完整网址（自动剥离路径与查询串）；
    /// 严格校验域名必须是 <c>yuketang.cn</c> 或其子域，防止误填无关站或注入。
    /// </summary>
    public static bool TryNormalizeBaseUrl(string? raw, out string normalized)
    {
        normalized = DefaultBase;
        var text = (raw ?? string.Empty).Trim();
        if (text.Length == 0 || text.Length > 256) return false;
        if (!text.Contains("://", StringComparison.Ordinal))
            text = "https://" + text.TrimStart('/');

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)) return false;
        if (!uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
            && !uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrEmpty(uri.UserInfo)) return false;

        var host = uri.Host.Trim().ToLowerInvariant();
        if (!IsYuketangHost(host)) return false;

        normalized = $"https://{host}";
        return true;
    }

    /// <summary>归一化雨课堂根地址；为空或无效时回落 <see cref="DefaultBase"/>。</summary>
    public static string NormalizeBaseUrl(string? raw)
        => TryNormalizeBaseUrl(raw, out var ok) ? ok : DefaultBase;

    public static bool IsYuketangHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        var h = host.Trim().TrimStart('.').ToLowerInvariant();
        return h.Equals("yuketang.cn", StringComparison.Ordinal)
            || (h.EndsWith(".yuketang.cn", StringComparison.Ordinal) && h.Length > ".yuketang.cn".Length);
    }

    public static string GetHost(string? baseUrl)
    {
        var norm = NormalizeBaseUrl(baseUrl);
        return new Uri(norm).Host.ToLowerInvariant();
    }

    /// <summary>返回当前雨课堂版本的人类可读名称（用于标题、菜单与提示文案）。</summary>
    public static string GetEditionName(string? baseUrl = null)
    {
        var norm = NormalizeBaseUrl(baseUrl ?? CurrentBase);
        return norm switch
        {
            ChangjiangBase => "长江雨课堂",
            HetangBase => "荷塘雨课堂",
            HuangheBase => "黄河雨课堂",
            StandardBase => "雨课堂标准版",
            _ => $"雨课堂（{GetHost(norm)}）",
        };
    }

    /// <summary>雨课堂登录页地址。</summary>
    public static string LoginUrl(string? baseUrl = null)
        => $"{NormalizeBaseUrl(baseUrl ?? CurrentBase)}/web?ykt_ai_login";

    /// <summary>雨课堂主页地址。</summary>
    public static string HomeUrl(string? baseUrl = null)
        => $"{NormalizeBaseUrl(baseUrl ?? CurrentBase)}/v2/web/index";

    /// <summary>
    /// 课程日志页（学生视角的课程主页）。作业、公告、课件都从这里进入。
    /// <para>
    /// 查询参数是必需的：前端自己跳转时会带上
    /// <c>university_id</c> / <c>platform_id</c> / <c>classroom_id</c>，
    /// 缺参数时页面无法定位课程。
    /// </para>
    /// </summary>
    /// <param name="universityId">高校 id；传 0（默认）表示取 <see cref="AppSettings.Current"/>。</param>
    public static string CourseLog(long classroomId, int universityId = 0, string? baseUrl = null)
    {
        if (universityId == 0) universityId = AppSettings.Current.UniversityId;
        var root = NormalizeBaseUrl(baseUrl ?? CurrentBase);
        return $"{root}/v2/web/studentLog/{classroomId}" +
               $"?university_id={universityId}&platform_id={PlatformId}&classroom_id={classroomId}";
    }

    /// <summary>
    /// 单条公告详情。<paramref name="noticeId"/> 取学习日志里 type=9 条目的
    /// <c>courseware_id</c>，不是日志自身的 <c>id</c>，也不是通知中心的 <c>notify_id</c>。
    /// </summary>
    public static string Notice(long classroomId, long noticeId, string? baseUrl = null)
        => $"{NormalizeBaseUrl(baseUrl ?? CurrentBase)}/v2/web/noticeView/{classroomId}/{noticeId}?identity=0&type=9";

    /// <summary>
    /// 考试 / 试卷类作业（type=5 的日志）的直达页。
    /// </summary>
    public static string Exam(long classroomId, long examId, string? baseUrl = null)
        => $"{NormalizeBaseUrl(baseUrl ?? CurrentBase)}/v2/web/exam/{classroomId}/{examId}";

    /// <summary>
    /// 章节测验 / 考试（type=20 的日志）的直达页。
    /// 实测前端 <c>studentLog</c> 点击 type=20 时跳转
    /// <c>/v2/web/exam/{classroomId}/{content.leaf_type_id}?leaf_id={content.leaf_id}</c>。
    /// </summary>
    public static string ChapterExam(long classroomId, long examId, long? leafId = null, string? baseUrl = null)
    {
        var root = NormalizeBaseUrl(baseUrl ?? CurrentBase);
        return leafId is { } lid && lid > 0
            ? $"{root}/v2/web/exam/{classroomId}/{examId}?leaf_id={lid}"
            : $"{root}/v2/web/exam/{classroomId}/{examId}";
    }

    /// <summary>
    /// 章节作业（type=19 的日志）的直达页。
    /// <para>
    /// 实测雨课堂前端 <c>studentLog</c> 点击 type=19 时跳转
    /// <c>/v2/web/cloud/student/exercise/{classroomId}/{leafId}/{skuId}</c>，
    /// 组件初始化先拿 <c>leafId</c> 调 <c>get_leaf_info/{classroom_id}/{leaf_id}/</c>，
    /// 再从响应的 <c>content_info.leaf_type_id</c> 取 <c>exercise_id</c> 去拉题目。
    /// 不能把 <c>leaf_type_id</c> 填进 <c>:leafId</c> 位置，否则 <c>get_leaf_info</c> 失败、页面打不开。
    /// </para>
    /// </summary>
    public static string Exercise(long classroomId, long leafId, long skuId, string? baseUrl = null)
        => $"{NormalizeBaseUrl(baseUrl ?? CurrentBase)}/v2/web/cloud/student/exercise/{classroomId}/{leafId}/{skuId}";

    /// <summary>历史课堂回放页（type=14）。</summary>
    public static string LessonReplay(long classroomId, string lessonId, long activityId, string? baseUrl = null)
    {
        var root = NormalizeBaseUrl(baseUrl ?? CurrentBase);
        var act = activityId > 0 ? $"/{activityId}" : string.Empty;
        return $"{root}/v2/web/student-v3/{classroomId}/{Uri.EscapeDataString(lessonId)}{act}";
    }

    /// <summary>平台标识。实测前端默认取 3。</summary>
    public const int PlatformId = 3;
}
