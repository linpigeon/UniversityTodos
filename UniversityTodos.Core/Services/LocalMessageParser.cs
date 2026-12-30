using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using UniversityTodos.Models;

namespace UniversityTodos.Services;

/// <summary>
/// 离线校园微信群消息本地规则解析引擎（零网络、零外部依赖、AOT 兼容）。
/// <para>
/// 支持结构化通知（时间/地点/主题键值行）、口语短句、多条编号通知、线上会议号、
/// 学期周次（第 N 周周 X）与作息节次（第 3-4 节）换算。
/// </para>
/// </summary>
public static partial class LocalMessageParser
{
    private static readonly Regex WeChatForwardHeaderRegex = new(
        @"^[\u4e00-\u9fa5A-Za-z0-9_\-\(\)（）\s]{1,24}\s+(?:\d{4}[-/年]\d{1,2}[-/月]\d{1,2}日?\s+)?\d{1,2}:\d{2}(?::\d{2})?\s*[:：]?\s*$",
        RegexOptions.Compiled);

    private static readonly Regex MentionNoiseRegex = new(
        @"@(?:所有人|全体成员|[\u4e00-\u9fa5A-Za-z0-9_\-·]{1,16})[\s\u2005\u00A0]*",
        RegexOptions.Compiled);

    private static readonly Regex MediaTagRegex = new(
        @"\[(?:[\u4e00-\u9fa5]{1,6}|[A-Za-z]{2,12})\]",
        RegexOptions.Compiled);

    private static readonly Regex NumberedItemStartRegex = new(
        @"^(?:(?:\d{1,2}|[一二三四五六七八九十])[\.、\)\）]|[\(（]\d{1,2}[\)）]|[①②③④⑤⑥⑦⑧⑨⑩]|[•·▪\-—])\s*",
        RegexOptions.Compiled);

    private static readonly Regex StructuredKeyValueRegex = new(
        @"^(?:[【\[]\s*(?<k1>(?:[\u4e00-\u9fa5]{0,4}(?:时间|日期|截止时间|截止日期|截止|地点|地址|位置|教室|考场|会议室|场地|主题|事项|标题|内容|名称|要求|备注|说明|注意事项|主办单位|承办单位|主讲人|主讲|嘉宾|参与方式|参与对象|参加人员|报名方式|报名链接|通知链接))|腾讯会议|会议号|活动|会议|通知|课程|作业|任务)\s*[】\]]\s*[:：]?\s*|(?<k2>(?:[\u4e00-\u9fa5]{0,4}(?:时间|日期|截止时间|截止日期|截止|地点|地址|位置|教室|考场|会议室|场地|主题|事项|标题|内容|名称|要求|备注|说明|注意事项|主办单位|承办单位|主讲人|主讲|嘉宾|参与方式|参与对象|参加人员|报名方式|报名链接|通知链接))|腾讯会议|会议号|活动|会议|通知|课程|作业|任务)\s*[:：]\s*)(?<val>.+)$",
        RegexOptions.Compiled);

    private static readonly Regex BookTitleLectureRegex = new(
        @"《(?<t>[^》\r\n]{3,42})》(?<suf>(?:专题|学术|主题|科普|前沿){0,2}(?:讲座|报告|论坛|宣讲|分享会|研讨会|培训|沙龙|活动))?",
        RegexOptions.Compiled);

    // ---- 日期匹配 ----

    private static readonly Regex FullNumericDateRegex = new(
        @"(?<y>20\d{2})\s*[-/\.]\s*(?<m>\d{1,2})\s*[-/\.]\s*(?<d>\d{1,2})",
        RegexOptions.Compiled);

    private static readonly Regex FullChineseDateRegex = new(
        @"(?:(?<y>20\d{2})\s*年\s*)?(?<m>\d{1,2}|十[一二]|[一二三四五六七八九十])\s*月\s*(?<d>\d{1,2}|[一二三]?十[一二三四五六七八九]?|[一二三四五六七八九])\s*[日号]",
        RegexOptions.Compiled);

    private static readonly Regex ShortNumericDateRegex = new(
        @"(?<![\d\.:\-])(?<m>0?[1-9]|1[0-2])\s*[/\.月]\s*(?<d>0?[1-9]|[12]\d|3[01])(?![\d\.:\-年时点分秒度元])",
        RegexOptions.Compiled);

    private static readonly Regex SemesterWeekWeekdayRegex = new(
        @"第?\s*(?<w>\d{1,2}|[一二]?十[一二三四五六七八九]?|[一二三四五六七八九])\s*周\s*(?:的)?\s*(?:周|星期|礼拜)(?<wd>[一二三四五六日天末1-7])",
        RegexOptions.Compiled);

    private static readonly Regex RelativeDayRegex = new(
        @"(?<rel>大后天|后天|后日|明天|明日|明早|明晨|明午|明晚|今天|今日|今早|今晨|今晚|本日|当晚|今晚)",
        RegexOptions.Compiled);

    private static readonly Regex RelativeWeekdayRegex = new(
        @"(?<prefix>下下周|下下星期|下周|下星期|下礼拜|本周|这周|本星期|这星期|周|星期|礼拜)(?<wd>[一二三四五六日天末1-7])",
        RegexOptions.Compiled);

    // ---- 时间与节次匹配 ----

    private static readonly Regex PeriodRangeRegex = new(
        @"(?<tod>上午|早上|下午|晚上|晚)?\s*第?\s*(?<p1>\d{1,2}|十[一二]?|[一二三四五六七八九])\s*(?:[-~～至到、,，]\s*(?<p2>\d{1,2}|十[一二]?|[一二三四五六七八九]))?\s*节(?:课)?",
        RegexOptions.Compiled);

    private static readonly Regex ClockRangeRegex = new(
        @"(?<tod1>凌晨|早上|早晨|早|上午|中午|下午|午后|傍晚|晚上|晚间|晚|夜里|今晚|明晚|明早|今早)?\s*(?<h1>\d{1,2}|[一二两三四五六七八九十]{1,3})\s*(?:(?::|：)(?<m1>\d{2})|点(?<m1c>半|一刻|三刻|\d{1,2}分?|[一二三四五六七八九十]{1,3}分?)?)\s*(?:[-~～—–至到])\s*(?<tod2>凌晨|早上|早晨|早|上午|中午|下午|午后|傍晚|晚上|晚间|晚|夜里)?\s*(?<h2>\d{1,2}|[一二两三四五六七八九十]{1,3})\s*(?:(?::|：)(?<m2>\d{2})|点(?<m2c>半|一刻|三刻|\d{1,2}分?|[一二三四五六七八九十]{1,3}分?)?)",
        RegexOptions.Compiled);

    private static readonly Regex SingleClockColonRegex = new(
        @"(?<tod>凌晨|早上|早晨|早|上午|中午|下午|午后|傍晚|晚上|晚间|晚|夜里|今晚|明晚|明早|今早)?\s*(?<h>[01]?\d|2[0-4])\s*[:：]\s*(?<m>[0-5]\d)(?!\d)",
        RegexOptions.Compiled);

    private static readonly Regex SingleClockChineseRegex = new(
        @"(?<tod>凌晨|早上|早晨|早|上午|中午|下午|午后|傍晚|晚上|晚间|晚|夜里|今晚|明晚|明早|今早)?\s*(?<h>\d{1,2}|二十[一二三四]?|十[一二三四五六七八九]?|[零一二两三四五六七八九])\s*[点时](?<m>半|一刻|三刻|整|\d{1,2}\s*分?|[一二三四五六七八九十]{1,3}\s*分?)?",
        RegexOptions.Compiled);

    private static readonly Regex TimeOfDayOnlyRegex = new(
        @"(?<tod>明早|明晨|明午|明晚|今早|今晨|今晚|当晚|凌晨|早上|早晨|上午|中午|下午|午后|傍晚|晚上|晚间|夜里)",
        RegexOptions.Compiled);

    // ---- 地点匹配 ----

    private static readonly Regex OnlineMeetingRegex = new(
        @"(?<plat>腾讯会议|钉钉会议|飞书会议|Zoom会议|Zoom|雨课堂直播|腾讯课堂)\s*(?:号|ID|房间号|会议号)?\s*[:：#]?\s*(?<code>\d{3}[-\s]?\d{3}[-\s]?\d{3,4}(?:[-\s]?\d{1,4})?)?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex LeadingEmojiOrSymbolRegex = new(
        @"^[\s\p{So}\p{Cs}\uFE0E\uFE0F\u200D•·▪\*◆◇★☆▶▷➤➜➡]+",
        RegexOptions.Compiled);

    private static readonly Regex PrepositionLocationRegex = new(
        @"(?:前往(?:位于[\u4e00-\u9fa5]{2,8}的)?|位于[\u4e00-\u9fa5]{2,8}的|回到|在|(?<!改)到|于|去|回|集合地点(?:在|为)?|地点(?:在|为)?|教室(?:在|为)?|考场(?:在|为)?)\s*(?<loc>[\u4e00-\u9fa5A-Za-z0-9·\-]{2,32}?(?:教学楼|实验楼|实训楼|综合楼|行政楼|办公楼|科技楼|信息楼|图文信息中心|图书馆|博物馆|纪念馆|科技馆|展览馆|文化馆|美术馆|故居|遗址|研学基地|实践基地|基地|报告厅|音乐厅|大礼堂|礼堂|阶梯教室|阶梯|体育馆|运动场|操场|田径场|活动中心|会议室|实验室|机房|教研室|宿舍楼|宿舍|食堂|广场|大楼|校区|学院|楼|馆|厅|室)(?:(?:和|与|及)[\u4e00-\u9fa5A-Za-z0-9·\-]{2,18}?(?:博物馆|纪念馆|故居|基地|楼|馆|厅|室))?(?:\s*[·\-]?\s*(?:阶梯|东|西|南|北|主|副)?\s*[A-Za-z]?\d{2,4}[A-Za-z]?(?:室|教室|号)?)?)",
        RegexOptions.Compiled);

    private static readonly Regex StandaloneBuildingRoomRegex = new(
        @"(?<loc>(?:[\u4e00-\u9fa5]{1,8}(?:教学楼|实验楼|实训楼|综合楼|行政楼|科技楼|信息楼|图书馆|报告厅|礼堂|阶梯|楼|馆|厅|教|院|区)|[A-Za-z]区|\d教)\s*[·\-]?\s*(?:阶梯)?[A-Za-z]?\d{2,4}[A-Za-z]?(?:室|教室)?)",
        RegexOptions.Compiled);

    private static readonly Regex TrailingLocationVerbRegex = new(
        @"(?:找|联系|交给|递交给|开会|召开|举行|举办|进行|上课|补课|调课|考试|测验|答辩|集合|签到|参加|汇报|面试|宣讲|培训|讲座|活动|自习|提交|上交|领取|办理).*$",
        RegexOptions.Compiled);

    // ---- 语义关键词 ----

    private static readonly string[] ExamKeywords =
        ["期末考试", "期中考试", "补考", "缓考", "随堂测验", "随堂考试", "机考", "笔试", "考场", "座位号", "座号", "考试安排", "考试时间", "准考证"];

    private static readonly string[] DeadlineKeywords =
        ["截止", "截至", "ddl", "DDL", "之前", "前提交", "前交", "前完成", "前发", "前填", "前上传", "前报名", "交作业", "提交作业", "补交"];

    private static readonly string[] UrgentKeywords =
        ["紧急", "务必", "加急", "立刻", "马上", "最后期限", "逾期不候", "今晚截止", "今天截止", "必须按时"];

    private static readonly string[] ActionableCueKeywords =
        ["通知", "会议", "开会", "讲座", "答辩", "作业", "提交", "截止", "截至", "ddl", "DDL", "考试", "测验", "补考",
         "调课", "补课", "停课", "上课", "实验", "上机", "集合", "签到", "报名", "面试", "宣讲", "培训", "年级大会",
         "班会", "团日", "志愿", "比赛", "竞赛", "体检", "拍照", "领书", "缴费", "汇报", "值班", "腾讯会议", "地点", "教室", "考场"];

    private static readonly Regex UrlOnlyRegex = new(
        @"^\s*https?://\S+\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// 快速判断一段剪贴板文本是否「像一条值得识别的校园/微信群通知」。
    /// 用于切回前台自动提示条，过滤纯链接、快递单号、短闲聊、代码片段，避免误打扰。
    /// </summary>
    public static bool LooksLikeActionableMessage(string? rawText, SmartParseContext? context = null)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return false;
        var trimmed = rawText.Trim();
        if (trimmed.Length < 6 || trimmed.Length > 3000) return false;
        if (UrlOnlyRegex.IsMatch(trimmed)) return false;

        // 过滤纯数字/验证码/单号/纯英文代码
        var cjkCount = trimmed.Count(IsCjk);
        if (cjkCount < 3) return false;

        // 显式结构化字段（时间：/地点：）直接命中
        var lines = NormalizeAndCleanLines(trimmed);
        var hasStructuredField = lines.Any(l => StructuredKeyValueRegex.IsMatch(l));
        if (hasStructuredField) return true;

        var ctx = context ?? new SmartParseContext();
        var joined = string.Join('\n', lines);

        // 优先结合端侧轻量神经引擎的句级可操作概率，精准过滤「明天天气真好」「在明德楼门口看到猫」类闲聊
        var neural = NeuralMessageTagger.Default?.Predict(joined);
        if (neural is not null)
        {
            if (neural.ActionableProbability >= 0.72f
                && (neural.TimeExpressions.Count > 0 || neural.LocationExpressions.Count > 0))
            {
                return true;
            }
            if (neural.ActionableProbability < 0.22f)
            {
                return false;
            }
        }

        var time = ExtractTime(joined, ctx);
        var loc = ExtractLocation(joined);
        var hasCue = ActionableCueKeywords.Any(k => joined.Contains(k, StringComparison.OrdinalIgnoreCase));

        // 必须同时具备「时间或地点」+「通知/事项特征」，或同时具备明确时间+明确地点
        if (time.HasTime && (hasCue || !string.IsNullOrWhiteSpace(loc.Location))) return true;
        if (!string.IsNullOrWhiteSpace(loc.Location) && hasCue) return true;

        return false;
    }

    /// <summary>使用纯本地规则引擎解析微信群/校园通知文本（支持单条与多条拆分）。</summary>
    public static SmartParseResult Parse(string rawText, SmartParseContext? context = null)
    {
        var sw = Stopwatch.StartNew();
        var ctx = context ?? new SmartParseContext();
        var raw = (rawText ?? string.Empty).Trim();
        if (raw.Length == 0)
        {
            return new SmartParseResult
            {
                Engine = "local",
                ElapsedMs = sw.ElapsedMilliseconds,
                RawText = string.Empty,
            };
        }

        var cleanedLines = NormalizeAndCleanLines(raw);
        if (cleanedLines.Count == 0)
        {
            return new SmartParseResult
            {
                Engine = "local",
                ElapsedMs = sw.ElapsedMilliseconds,
                RawText = raw,
            };
        }

        var items = new List<SmartParsedTodo>();

        // 路径 1：结构化键值通知（时间：/地点：/主题：...）
        if (TryParseStructuredNotice(cleanedLines, raw, ctx, out var structuredItem))
        {
            items.Add(structuredItem);
        }
        else
        {
            // 路径 2：检测多条编号/分段通知（如 1. ... \n 2. ... 或逗号分隔的多时段安排）
            var segments = SplitMultiItemSegments(cleanedLines, ctx);
            if (segments.Count > 1)
            {
                // 顶部如果存在公共标题/课程前缀，传给每条作为补充上下文
                var headerContext = ExtractSharedHeaderContext(cleanedLines, segments);
                DateOnly? inheritedDate = null;
                foreach (var seg in segments.Take(8))
                {
                    var parsed = ParseSingleClause(seg, raw, ctx, headerContext, inheritedDate);
                    if (parsed is not null)
                    {
                        if (parsed.DueAt is { } d)
                            inheritedDate = DateOnly.FromDateTime(d.LocalDateTime);
                        items.Add(parsed);
                    }
                }
            }
            else
            {
                // 路径 3：自然口语单条消息
                var single = ParseSingleClause(string.Join('\n', cleanedLines), raw, ctx, sharedHeader: null, inheritedDate: null);
                if (single is not null)
                    items.Add(single);
            }
        }

        // 去重（防止多条拆分产生完全相同标题+时间）
        var deduped = Deduplicate(items);
        var usedNeural = deduped.Any(i => i.Engine == "neural+local");

        sw.Stop();
        return new SmartParseResult
        {
            Items = deduped,
            Engine = usedNeural ? "neural+local" : "local",
            ElapsedMs = sw.ElapsedMilliseconds,
            RawText = raw,
        };
    }

    private static List<string> NormalizeAndCleanLines(string raw)
    {
        var normalized = raw.Replace("\r\n", "\n").Replace('\r', '\n');
        var rawLines = normalized.Split('\n');
        var result = new List<string>(rawLines.Length);
        foreach (var line in rawLines)
        {
            var s = line.Trim();
            if (s.Length == 0) continue;
            if (WeChatForwardHeaderRegex.IsMatch(s)) continue;
            s = MentionNoiseRegex.Replace(s, " ");
            s = MediaTagRegex.Replace(s, " ");
            s = s.Replace("#接龙", " ", StringComparison.Ordinal);
            s = LeadingEmojiOrSymbolRegex.Replace(s, string.Empty);
            s = CollapseSpaces(s);
            if (s.Length > 0) result.Add(s);
        }
        return result;
    }

    private static bool TryParseStructuredNotice(
        List<string> lines,
        string raw,
        SmartParseContext ctx,
        out SmartParsedTodo item)
    {
        item = null!;
        string? titleField = null;
        string? contentField = null;
        string? timeField = null;
        string? registrationTimeField = null;
        string? locationField = null;
        string? courseField = null;
        var extraNotes = new List<string>();
        var unlabelledLines = new List<string>();
        var fieldHits = 0;

        foreach (var line in lines)
        {
            // 允许结构化字段行首带序号前缀（如「1.主办单位：」「2.活动时间：」「3.活动地点：」「• 时间：」）
            var candidateLine = NumberedItemStartRegex.Replace(line, string.Empty).Trim();
            var m = StructuredKeyValueRegex.Match(candidateLine.Length > 0 ? candidateLine : line);
            if (!m.Success)
            {
                unlabelledLines.Add(line);
                continue;
            }

            var key = m.Groups["k1"].Success ? m.Groups["k1"].Value : m.Groups["k2"].Value;
            var val = m.Groups["val"].Value.Trim();
            if (val.Length == 0) continue;
            fieldHits++;

            if (key is "腾讯会议" or "会议号")
            {
                var meetingVal = val.StartsWith("腾讯会议", StringComparison.Ordinal) ? val : $"腾讯会议 {val}";
                locationField = locationField is null ? meetingVal : $"{locationField} · {meetingVal}";
            }
            else if (key == "课程")
            {
                courseField ??= val;
            }
            else if (key.EndsWith("时间", StringComparison.Ordinal) || key.EndsWith("日期", StringComparison.Ordinal) || key.EndsWith("截止", StringComparison.Ordinal))
            {
                if (key.StartsWith("报名", StringComparison.Ordinal))
                    registrationTimeField = registrationTimeField is null ? val : $"{registrationTimeField} {val}";
                else
                    timeField = timeField is null ? val : $"{timeField} {val}";
            }
            else if (key.EndsWith("地点", StringComparison.Ordinal) || key.EndsWith("地址", StringComparison.Ordinal)
                     || key.EndsWith("位置", StringComparison.Ordinal) || key.EndsWith("教室", StringComparison.Ordinal)
                     || key.EndsWith("考场", StringComparison.Ordinal) || key.EndsWith("会议室", StringComparison.Ordinal)
                     || key.EndsWith("场地", StringComparison.Ordinal))
            {
                locationField = locationField is null ? val : $"{locationField} · {val}";
            }
            else if (key.EndsWith("主题", StringComparison.Ordinal) || key.EndsWith("事项", StringComparison.Ordinal)
                     || key.EndsWith("标题", StringComparison.Ordinal) || key.EndsWith("名称", StringComparison.Ordinal)
                     || key is "活动" or "会议" or "通知" or "作业" or "任务")
            {
                titleField ??= val;
            }
            else if (key.EndsWith("内容", StringComparison.Ordinal))
            {
                contentField ??= val;
                extraNotes.Add($"{key}：{val}");
            }
            else
            {
                extraNotes.Add($"{key}：{val}");
            }
        }

        // 若没有活动/讲座时间，再采用报名时间
        var effectiveTimeField = timeField ?? registrationTimeField;

        // 至少命中 2 个结构化字段，或者命中「时间/地点」之一且存在明确标题行
        if (fieldHits < 2 && !(fieldHits == 1 && (effectiveTimeField is not null || locationField is not null) && unlabelledLines.Count > 0))
            return false;

        var fullJoined = string.Join('\n', lines);
        var neural = NeuralMessageTagger.Default?.Predict(fullJoined);

        var timeResult = effectiveTimeField is not null
            ? ExtractTime(effectiveTimeField, ctx)
            : ExtractTimeWithNeuralAssist(fullJoined, neural, ctx, inheritedDate: null);

        if (!timeResult.HasTime && effectiveTimeField is not null)
        {
            // 时间字段只有钟点、日期写在开头行时，合起来再解析一次
            timeResult = ExtractTime($"{string.Join(' ', unlabelledLines)} {effectiveTimeField}", ctx);
        }

        var location = CleanLocationValue(locationField);
        if (string.IsNullOrWhiteSpace(location)
            && neural is { ActionableProbability: >= 0.45f }
            && IsSaneNeuralLocation(neural.PrimaryLocation))
        {
            location = CleanLocationValue(neural.PrimaryLocation);
        }
        if (string.IsNullOrWhiteSpace(location))
        {
            location = ExtractLocation(fullJoined).Location;
        }

        var title = titleField;
        if (string.IsNullOrWhiteSpace(title)
            && neural is { ActionableProbability: >= 0.5f, PrimaryTitle: { Length: >= 2 and <= 42 } neuralTitle }
            && IsSaneNeuralTitle(neuralTitle))
        {
            title = ExpandLeadingCjkWordIfClipped(CleanNeuralTitle(neuralTitle), fullJoined);
        }
        if (string.IsNullOrWhiteSpace(title))
        {
            // 若正文存在明确的《...》专题讲座/报告书名号标题，优先作为干净核心标题
            var unlabelledJoined = string.Join('\n', unlabelledLines);
            var bookMatch = BookTitleLectureRegex.Match(unlabelledJoined);
            if (bookMatch.Success)
            {
                title = bookMatch.Groups["suf"].Success
                    ? $"《{bookMatch.Groups["t"].Value.Trim()}》{bookMatch.Groups["suf"].Value}"
                    : bookMatch.Groups["t"].Value.Trim();
            }
        }
        if (string.IsNullOrWhiteSpace(title))
        {
            // 优先从首行通知标题提炼（如【关于召开年级大会的通知】/「现招募搬宿舍志愿者」/「形式与政策笔记」）
            var headerCandidate = unlabelledLines.FirstOrDefault(l => l.Length >= 3 && !IsPureGreeting(l));
            if (headerCandidate is not null)
            {
                // 若首行包含逗号且前半段已是干净的作业/事项短语（如「形式与政策笔记，大家以word的形式发给我」），优先取前半段
                var firstClause = headerCandidate.Split(['，', ',', '。', '！', '!'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .FirstOrDefault(c => c.Length >= 4 && !IsPureGreeting(c));
                var sourceLine = firstClause is { Length: >= 4 and <= 24 } && headerCandidate.Length > firstClause.Length + 6
                    ? firstClause
                    : headerCandidate;
                var headerTimeSpans = ExtractTime(sourceLine, ctx).MatchedSpans;
                var removeSpans = timeResult.MatchedSpans.Concat(headerTimeSpans).Distinct().ToList();
                title = CleanTitleText(sourceLine, removeSpans, location);
            }
        }
        if (string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(contentField))
            title = CleanTitleText(contentField, timeResult.MatchedSpans, location);
        if (!string.IsNullOrWhiteSpace(courseField) && !string.IsNullOrWhiteSpace(title)
            && !title.Contains(courseField, StringComparison.OrdinalIgnoreCase))
        {
            title = $"{courseField} {title}";
        }
        if (string.IsNullOrWhiteSpace(title))
            title = courseField ?? BuildFallbackTitle(fullJoined, location);

        title = TruncateTitle(title);
        var isExam = LooksLikeExamText(fullJoined);
        var tags = BuildTags(fullJoined, courseField, isExam, ctx, neural);
        var priority = InferPriority(fullJoined, timeResult.DueAt, ctx.ReferenceNow);

        var confidence = 0.72;
        if (timeResult.HasTime) confidence += 0.14;
        if (!string.IsNullOrWhiteSpace(location)) confidence += 0.08;
        if (!string.IsNullOrWhiteSpace(titleField) || neural is { PrimaryTitle.Length: >= 2 }) confidence += 0.06;

        item = new SmartParsedTodo
        {
            Title = title,
            DueAt = timeResult.DueAt,
            EndAt = timeResult.EndAt,
            Location = location,
            Priority = priority,
            Tags = tags,
            Note = raw,
            RemindAt = SuggestRemindAt(timeResult.DueAt, fullJoined, ctx.ReferenceNow),
            LooksLikeExam = isExam,
            Confidence = Math.Min(0.98, confidence),
            Engine = neural is not null ? "neural+local" : "local",
            MatchedTimeHint = timeResult.Hint,
        };
        return true;
    }

    private static List<string> SplitMultiItemSegments(List<string> lines, SmartParseContext ctx)
    {
        var numbered = new List<string>();
        var current = new StringBuilder();
        var sawNumbered = false;

        foreach (var line in lines)
        {
            if (NumberedItemStartRegex.IsMatch(line))
            {
                if (current.Length > 0 && sawNumbered)
                    numbered.Add(current.ToString().Trim());
                current.Clear();
                current.Append(NumberedItemStartRegex.Replace(line, string.Empty).Trim());
                sawNumbered = true;
            }
            else if (sawNumbered)
            {
                // 续行拼到当前编号项（排除末尾纯客套语行）
                if (!IsPureBoilerplateLine(line))
                    current.Append(' ').Append(line);
            }
        }
        if (sawNumbered && current.Length > 0)
            numbered.Add(current.ToString().Trim());

        // 仅当至少有 2 条编号项且其中至少 2 条含时间或地点时，才按多事项拆分
        if (numbered.Count >= 2)
        {
            var actionableCount = numbered.Count(seg =>
            {
                var t = ExtractTime(seg, ctx);
                var l = ExtractLocation(seg);
                return t.HasTime || !string.IsNullOrWhiteSpace(l.Location);
            });
            if (actionableCount >= 2)
                return numbered;
        }

        // 也检查单行内用分号/换行隔开的明显多节点（如「周三交初稿；周五下午2点在A301答辩」）
        var joined = string.Join('\n', lines);
        var clauses = joined.Split(['；', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (clauses.Length is >= 2 and <= 6)
        {
            var timedClauses = clauses
                .Where(c => c.Length >= 5 && ExtractTime(c, ctx).HasTime)
                .ToList();
            if (timedClauses.Count >= 2 && timedClauses.Count == clauses.Count(c => !IsPureGreeting(c) && !IsPureBoilerplateLine(c)))
                return timedClauses;
        }

        // 逗号分隔的并列多时段安排（如「2班明天上午8点半去实验楼420补实验四，3班10点去实验楼420补实验四，做完实验的同学回到实验楼505…」）
        var commaClauses = joined.Split(['，', ',', '。'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (commaClauses.Length is >= 2 and <= 8)
        {
            var timedCommaClauses = commaClauses
                .Where(c => c.Length >= 6 && HasExplicitClockOrPeriod(c))
                .ToList();
            if (timedCommaClauses.Count >= 2)
                return timedCommaClauses;
        }

        return [joined];
    }

    private static bool HasExplicitClockOrPeriod(string text) =>
        PeriodRangeRegex.IsMatch(text)
        || ClockRangeRegex.IsMatch(text)
        || SingleClockColonRegex.IsMatch(text)
        || SingleClockChineseRegex.IsMatch(text);

    private static string? ExtractSharedHeaderContext(List<string> lines, List<string> segments)
    {
        var first = lines.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(first)) return null;
        if (NumberedItemStartRegex.IsMatch(first)) return null;
        if (segments.Any(s => first.Contains(s, StringComparison.Ordinal))) return null;
        if (IsPureGreeting(first) || first.Length > 36) return null;
        return StripBracketWrapper(first);
    }

    private static SmartParsedTodo? ParseSingleClause(
        string text,
        string fullRaw,
        SmartParseContext ctx,
        string? sharedHeader,
        DateOnly? inheritedDate)
    {
        var clean = CollapseSpaces(text);
        if (clean.Length < 2) return null;

        var neural = NeuralMessageTagger.Default?.Predict(clean);
        var timeResult = ExtractTimeWithNeuralAssist(clean, neural, ctx, inheritedDate);
        var locResult = ExtractLocation(clean);

        var neuralLoc = neural is { ActionableProbability: >= 0.45f } && IsSaneNeuralLocation(neural.PrimaryLocation)
            ? CleanLocationValue(neural.PrimaryLocation)
            : null;
        // 优先信任端侧 BERT 精确抽取的地点；仅当规则结果干净（不含时间/介词碎片）且明显是更完整的复合场馆（如「中山市博物馆和孙中山故居」）时才采用规则结果
        var ruleLocLooksCleanExtension = !string.IsNullOrWhiteSpace(locResult.Location)
            && !string.IsNullOrWhiteSpace(neuralLoc)
            && locResult.Location.Length > neuralLoc.Length + 2
            && locResult.Location.Contains(neuralLoc, StringComparison.Ordinal)
            && !Regex.IsMatch(locResult.Location, @"(?:\d{1,2}\s*[点时分]|上午|下午|晚上|周[一二三四五六日天]|改到|在)");
        var finalLocation = string.IsNullOrWhiteSpace(neuralLoc)
            ? locResult.Location
            : (ruleLocLooksCleanExtension ? locResult.Location : neuralLoc);

        var spansToRemove = new List<string>(timeResult.MatchedSpans);
        if (!string.IsNullOrWhiteSpace(locResult.RawSpan))
            spansToRemove.Add(locResult.RawSpan);

        string title;
        if (neural is { ActionableProbability: >= 0.45f, PrimaryTitle: { Length: >= 2 and <= 42 } rawNeuralTitle }
            && IsSaneNeuralTitle(rawNeuralTitle))
        {
            title = ExpandLeadingCjkWordIfClipped(CleanNeuralTitle(rawNeuralTitle), clean);
            // 若句子以具体班次开头（如「2班」「软工1班」）而神经标题只抽出了动作（「补实验四」），保留班次前缀更清晰
            var classMatch = LeadingClassPrefixRegex.Match(clean);
            if (classMatch.Success && !title.Contains(classMatch.Value, StringComparison.Ordinal))
                title = $"{classMatch.Value} {title}";
        }
        else
        {
            title = CleanTitleText(clean, spansToRemove, finalLocation);
        }

        if (!string.IsNullOrWhiteSpace(sharedHeader) && title.Length < 16
            && !title.Contains(sharedHeader, StringComparison.OrdinalIgnoreCase)
            && !sharedHeader.Contains("通知", StringComparison.Ordinal))
        {
            title = $"{sharedHeader} · {title}";
        }
        if (string.IsNullOrWhiteSpace(title))
            title = BuildFallbackTitle(clean, finalLocation);

        title = TruncateTitle(title);
        var isExam = LooksLikeExamText(clean) || (!string.IsNullOrWhiteSpace(sharedHeader) && LooksLikeExamText(sharedHeader));
        var tags = BuildTags($"{sharedHeader} {clean}", null, isExam, ctx, neural);
        var priority = InferPriority(clean, timeResult.DueAt, ctx.ReferenceNow);

        var confidence = 0.45;
        if (timeResult.HasTime) confidence += 0.28;
        if (!string.IsNullOrWhiteSpace(finalLocation)) confidence += 0.14;
        if (neural is { ActionableProbability: >= 0.6f } || ActionableCueKeywords.Any(k => clean.Contains(k, StringComparison.OrdinalIgnoreCase)))
            confidence += 0.08;

        return new SmartParsedTodo
        {
            Title = title,
            DueAt = timeResult.DueAt,
            EndAt = timeResult.EndAt,
            Location = finalLocation,
            Priority = priority,
            Tags = tags,
            Note = fullRaw,
            RemindAt = SuggestRemindAt(timeResult.DueAt, clean, ctx.ReferenceNow),
            LooksLikeExam = isExam,
            Confidence = Math.Min(0.96, confidence),
            Engine = neural is not null ? "neural+local" : "local",
            MatchedTimeHint = timeResult.Hint,
        };
    }

    private static readonly Regex LeadingClassPrefixRegex = new(
        @"^(?:[\u4e00-\u9fa5]{0,4}\d{1,2}班)",
        RegexOptions.Compiled);

    private static TimeExtraction ExtractTimeWithNeuralAssist(
        string text,
        NeuralTagResult? neural,
        SmartParseContext ctx,
        DateOnly? inheritedDate)
    {
        if (neural is { TimeExpressions.Count: > 0 })
        {
            // 优先从神经模型圈出的时间片段里选最完整的一个交由精确换算器计算（0 幻觉）
            foreach (var expr in neural.TimeExpressions.OrderByDescending(e => e.Length))
            {
                var parsed = ExtractTime(expr, ctx, inheritedDate);
                if (parsed.HasTime)
                    return parsed;
            }
        }
        return ExtractTime(text, ctx, inheritedDate);
    }

    private static string CleanNeuralTitle(string raw)
    {
        var s = raw.Trim();
        s = Regex.Replace(s, @"^[\s，,。；;：:、！!—\-·~～将把对关于]+", string.Empty);
        s = Regex.Replace(s, @"(?:我院|我校|本院|本校|相关安排|通知给大家)+$", string.Empty);
        s = Regex.Replace(s, @"[\s，,。；;：:、！!—\-·~～]+$", string.Empty);
        return CollapseSpaces(s);
    }

    /// <summary>
    /// 若神经模型因生僻首字落入 &lt;UNK&gt; 而少标了句首 1~2 个紧邻汉字（如「形式与政策笔记」被标成「式与政策笔记」），
    /// 自动向左对齐到句首/标点边界补齐。
    /// </summary>
    private static string ExpandLeadingCjkWordIfClipped(string candidate, string contextText)
    {
        if (string.IsNullOrWhiteSpace(candidate) || string.IsNullOrWhiteSpace(contextText))
            return candidate;
        var idx = contextText.IndexOf(candidate, StringComparison.Ordinal);
        if (idx <= 0) return candidate;

        // 仅当紧邻左侧 1~2 个字符全是汉字，且再往前是句首/空白/标点时才补齐，避免把前面动词也吞进来
        for (var back = 1; back <= 2 && idx - back >= 0; back++)
        {
            var start = idx - back;
            if (!IsCjk(contextText[start])) break;
            var beforeIsBoundary = start == 0 || !IsCjk(contextText[start - 1]);
            if (beforeIsBoundary)
            {
                var prefix = contextText[start..idx];
                if (prefix is not ("在" or "到" or "于" or "去" or "回" or "将" or "把" or "现" or "开" or "请" or "为" or "对" or "的" or "于"
                                   or "举行" or "召开" or "进行" or "参加" or "关于" or "现将" or "组织" or "开展"))
                {
                    return contextText[start..(idx + candidate.Length)];
                }
            }
        }
        return candidate;
    }

    private static readonly Regex GenericOrBrokenNeuralTitleRegex = new(
        @"^(?:本次(?:讲座|活动|会议|考试|实验|比赛)|(?:[\u4e00-\u9fa5]{1,10}(?:教研室|学院|团委|学生会|辅导员|班委|老师))|.*(?:命名|发给我|格式|学号\+姓名|注意查收|按要求完成).*|件以.*)$",
        RegexOptions.Compiled);

    private static bool IsSaneNeuralTitle(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var s = CleanNeuralTitle(raw);
        if (s.Length < 3 || s.Length > 42) return false;
        if (GenericOrBrokenNeuralTitleRegex.IsMatch(s)) return false;
        return true;
    }

    private static bool IsSaneNeuralLocation(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var s = raw.Trim();
        if (s.Length < 3 || s.Length > 50) return false;
        // 拒绝截断碎片（如「中山的中」「位于」）
        if (s.EndsWith('的') || s.EndsWith('中') || s.EndsWith('在') || s.EndsWith('到')
            || s.EndsWith('于') || s.EndsWith('和') || s.EndsWith('与') || s.StartsWith("位于", StringComparison.Ordinal))
            return false;
        return true;
    }

    // ==================== 日期时间抽取 ====================

    private sealed record TimeExtraction(
        bool HasTime,
        DateTimeOffset? DueAt,
        DateTimeOffset? EndAt,
        string? Hint,
        List<string> MatchedSpans);

    private static TimeExtraction ExtractTime(string text, SmartParseContext ctx, DateOnly? inheritedDate = null)
    {
        var now = ctx.ReferenceNow;
        var offset = now.Offset;
        var spans = new List<string>();
        DateOnly? date = null;
        string? dateHint = null;
        string? implicitTod = null;

        // 1. 优先：完整 YYYY-MM-DD / YYYY/MM/DD
        var mFullNum = FullNumericDateRegex.Match(text);
        if (mFullNum.Success
            && int.TryParse(mFullNum.Groups["y"].Value, out var y1)
            && int.TryParse(mFullNum.Groups["m"].Value, out var mo1)
            && int.TryParse(mFullNum.Groups["d"].Value, out var d1)
            && TryMakeDate(y1, mo1, d1, out var dt1))
        {
            date = dt1;
            dateHint = mFullNum.Value.Trim();
            spans.Add(mFullNum.Value);
        }

        // 2. 中文日期（2026年12月30日 / 12月30号 / 一月五日）
        if (date is null)
        {
            var mCnDate = FullChineseDateRegex.Match(text);
            if (mCnDate.Success
                && TryParseChineseOrArabicInt(mCnDate.Groups["m"].Value, out var mo2)
                && TryParseChineseOrArabicInt(mCnDate.Groups["d"].Value, out var d2))
            {
                var explicitYear = mCnDate.Groups["y"].Success && int.TryParse(mCnDate.Groups["y"].Value, out var y2)
                    ? y2
                    : (int?)null;
                if (TryResolveMonthDay(explicitYear, mo2, d2, now, out var dt2))
                {
                    date = dt2;
                    dateHint = mCnDate.Value.Trim();
                    spans.Add(mCnDate.Value);
                }
            }
        }

        // 3. 学期周次 + 星期（第18周周三）—— 结合用户 TermStartDate 换算
        if (date is null && ctx.TermStartDate is { } termStart)
        {
            var mSem = SemesterWeekWeekdayRegex.Match(text);
            if (mSem.Success
                && TryParseChineseOrArabicInt(mSem.Groups["w"].Value, out var weekNum)
                && weekNum is >= 1 and <= 30
                && TryParseWeekday(mSem.Groups["wd"].Value, out var targetDow))
            {
                var offsetDays = (weekNum - 1) * 7 + ToMondayBasedIndex(targetDow);
                date = termStart.AddDays(offsetDays);
                dateHint = $"{mSem.Value.Trim()}({date:MM-dd})";
                spans.Add(mSem.Value);
            }
        }

        // 4. 相对日期（今天/明天/后天/大后天/明晚/今晚/明早）
        if (date is null)
        {
            var mRel = RelativeDayRegex.Match(text);
            if (mRel.Success)
            {
                var rel = mRel.Groups["rel"].Value;
                var delta = rel switch
                {
                    "大后天" => 3,
                    "后天" or "后日" => 2,
                    "明天" or "明日" or "明早" or "明晨" or "明午" or "明晚" => 1,
                    _ => 0,
                };
                date = DateOnly.FromDateTime(now.DateTime).AddDays(delta);
                dateHint = rel;
                spans.Add(mRel.Value);

                implicitTod = rel switch
                {
                    "明早" or "明晨" or "今早" or "今晨" => "早上",
                    "明午" => "中午",
                    "明晚" or "今晚" or "当晚" => "晚上",
                    _ => null,
                };
            }
        }

        // 5. 本周X / 下周X / 周X / 星期X
        if (date is null)
        {
            var mWd = RelativeWeekdayRegex.Match(text);
            if (mWd.Success && TryParseWeekday(mWd.Groups["wd"].Value, out var targetDow))
            {
                var prefix = mWd.Groups["prefix"].Value;
                var today = DateOnly.FromDateTime(now.DateTime);
                var todayIdx = ToMondayBasedIndex(today.DayOfWeek);
                var targetIdx = ToMondayBasedIndex(targetDow);
                var thisWeekMonday = today.AddDays(-todayIdx);

                int weekOffset;
                if (prefix.StartsWith("下下", StringComparison.Ordinal))
                    weekOffset = 2;
                else if (prefix.StartsWith("下", StringComparison.Ordinal))
                    weekOffset = 1;
                else if (prefix.StartsWith("本", StringComparison.Ordinal) || prefix.StartsWith("这", StringComparison.Ordinal))
                    weekOffset = 0;
                else
                    // 裸「周X」：若本周该日已过则自动顺延到下周
                    weekOffset = targetIdx < todayIdx ? 1 : 0;

                date = thisWeekMonday.AddDays(weekOffset * 7 + targetIdx);
                dateHint = $"{mWd.Value.Trim()}({date:MM-dd})";
                spans.Add(mWd.Value);
            }
        }

        // 6. 短数字日期（12.30 / 12/30）
        if (date is null)
        {
            var mShort = ShortNumericDateRegex.Match(text);
            if (mShort.Success
                && int.TryParse(mShort.Groups["m"].Value, out var mo3)
                && int.TryParse(mShort.Groups["d"].Value, out var d3)
                && TryResolveMonthDay(null, mo3, d3, now, out var dt3))
            {
                date = dt3;
                dateHint = mShort.Value.Trim();
                spans.Add(mShort.Value);
            }
        }

        // ---- 时刻与区间抽取 ----
        TimeSpan? startTod = null;
        TimeSpan? endTod = null;
        string? timeHint = null;

        // A. 优先：高校作息节次（第3-4节 / 3-4节 / 晚9-11节）
        var mPeriod = PeriodRangeRegex.Match(text);
        if (mPeriod.Success
            && TryParseChineseOrArabicInt(mPeriod.Groups["p1"].Value, out var p1)
            && p1 is >= 1 and <= 16)
        {
            var p2 = mPeriod.Groups["p2"].Success
                     && TryParseChineseOrArabicInt(mPeriod.Groups["p2"].Value, out var parsedP2)
                     && parsedP2 >= p1 && parsedP2 <= 16
                ? parsedP2
                : p1;

            if (TryResolvePeriodTimes(p1, p2, ctx.Periods, out var ps, out var pe))
            {
                startTod = ps;
                endTod = pe;
                timeHint = $"{mPeriod.Value.Trim()}({ps:hh\\:mm}-{pe:hh\\:mm})";
                spans.Add(mPeriod.Value);
            }
        }

        // B. 钟点区间（19:00-21:00 / 下午2点半-4点）
        if (startTod is null)
        {
            var mRange = ClockRangeRegex.Match(text);
            if (mRange.Success)
            {
                var tod1 = NonEmpty(mRange.Groups["tod1"].Value, implicitTod);
                var tod2 = NonEmpty(mRange.Groups["tod2"].Value, tod1);
                var m1Text = mRange.Groups["m1"].Success ? mRange.Groups["m1"].Value : mRange.Groups["m1c"].Value;
                var m2Text = mRange.Groups["m2"].Success ? mRange.Groups["m2"].Value : mRange.Groups["m2c"].Value;

                if (TryParseClock(mRange.Groups["h1"].Value, m1Text, tod1, out var s1)
                    && TryParseClock(mRange.Groups["h2"].Value, m2Text, tod2, out var s2))
                {
                    // 如「晚上7点-9点」中第二段未带 tod，已被 tod1 继承；若如「11:00-1:00」则顺推 +12h
                    if (s2 <= s1 && s2.Hours < 12)
                        s2 = s2.Add(TimeSpan.FromHours(12));
                    startTod = s1;
                    endTod = s2 > s1 ? s2 : null;
                    timeHint = mRange.Value.Trim();
                    spans.Add(mRange.Value);
                }
            }
        }

        // C. 单个冒号时间（14:30 / 23:59）
        if (startTod is null)
        {
            var mColon = SingleClockColonRegex.Match(text);
            if (mColon.Success)
            {
                var tod = NonEmpty(mColon.Groups["tod"].Value, implicitTod);
                if (TryParseClock(mColon.Groups["h"].Value, mColon.Groups["m"].Value, tod, out var s))
                {
                    startTod = s;
                    timeHint = mColon.Value.Trim();
                    spans.Add(mColon.Value);
                }
            }
        }

        // D. 单个中文钟点（下午两点半 / 明天8点 / 今晚7点一刻）
        if (startTod is null)
        {
            var mCnClock = SingleClockChineseRegex.Match(text);
            if (mCnClock.Success)
            {
                var tod = NonEmpty(mCnClock.Groups["tod"].Value, implicitTod);
                if (TryParseClock(mCnClock.Groups["h"].Value, mCnClock.Groups["m"].Value, tod, out var s))
                {
                    startTod = s;
                    timeHint = mCnClock.Value.Trim();
                    spans.Add(mCnClock.Value);
                }
            }
        }

        // E. 只有时段词没有具体钟点（如「明天下午」「今晚」）
        if (startTod is null)
        {
            var todWord = implicitTod;
            if (todWord is null)
            {
                var mTod = TimeOfDayOnlyRegex.Match(text);
                if (mTod.Success)
                {
                    todWord = mTod.Groups["tod"].Value;
                    spans.Add(mTod.Value);
                }
            }

            if (todWord is not null)
            {
                startTod = DefaultTimeForPeriodOfDay(todWord);
                timeHint = todWord;
            }
        }

        // 没有日期也没有时刻
        if (date is null && startTod is null)
            return new TimeExtraction(false, null, null, null, spans);

        // 只有时刻没有日期：若前文分段有继承日期（如「2班明天8点半…，3班10点…」），优先继承；否则默认今天（已过30分钟顺延明天）
        if (date is null && startTod is { } onlyTod)
        {
            if (inheritedDate is { } inh)
            {
                date = inh;
                dateHint = $"{inh:MM-dd}";
            }
            else
            {
                var today = DateOnly.FromDateTime(now.DateTime);
                var candidate = new DateTimeOffset(today.ToDateTime(TimeOnly.FromTimeSpan(onlyTod)), offset);
                date = candidate < now.AddMinutes(-30) ? today.AddDays(1) : today;
                dateHint = date == today ? "今天" : "明天";
            }
        }

        // 只有日期没有时刻：截止类默认 23:59，否则默认 09:00（会议/考试）或 18:00
        if (startTod is null && date is not null)
        {
            var isDeadline = DeadlineKeywords.Any(k => text.Contains(k, StringComparison.OrdinalIgnoreCase));
            startTod = isDeadline ? new TimeSpan(23, 59, 0) : new TimeSpan(9, 0, 0);
        }

        var finalDate = date!.Value;
        var dueAt = BuildDateTimeOffset(finalDate, startTod!.Value, offset);
        DateTimeOffset? endAt = endTod is { } et
            ? BuildDateTimeOffset(finalDate, et, offset)
            : null;

        var combinedHint = string.Join(' ', new[] { dateHint, timeHint }.Where(s => !string.IsNullOrWhiteSpace(s)));
        return new TimeExtraction(true, dueAt, endAt, string.IsNullOrWhiteSpace(combinedHint) ? null : combinedHint, spans);
    }

    private static DateTimeOffset BuildDateTimeOffset(DateOnly date, TimeSpan tod, TimeSpan offset)
    {
        if (tod.TotalHours >= 24)
            return new DateTimeOffset(date.ToDateTime(new TimeOnly(23, 59)), offset);
        return new DateTimeOffset(date.ToDateTime(TimeOnly.FromTimeSpan(tod)), offset);
    }

    // ==================== 地点抽取 ====================

    private sealed record LocationExtraction(string? Location, string? RawSpan);

    private static LocationExtraction ExtractLocation(string text)
    {
        // 1. 线上会议平台 + 会议号
        var mOnline = OnlineMeetingRegex.Match(text);
        if (mOnline.Success)
        {
            var plat = mOnline.Groups["plat"].Value.Trim();
            var code = mOnline.Groups["code"].Value.Trim();
            var loc = string.IsNullOrWhiteSpace(code) ? plat : $"{plat} {code}";
            return new LocationExtraction(loc, mOnline.Value);
        }

        // 2. 介词引导的校园地点（「在博文楼阶梯E303开会」）
        var mPrep = PrepositionLocationRegex.Match(text);
        if (mPrep.Success)
        {
            var cleaned = CleanLocationValue(mPrep.Groups["loc"].Value);
            if (!string.IsNullOrWhiteSpace(cleaned))
                return new LocationExtraction(cleaned, mPrep.Value);
        }

        // 3. 独立的楼栋+房间号（「明德楼B201」「教学楼A302」）
        var mRoom = StandaloneBuildingRoomRegex.Match(text);
        if (mRoom.Success)
        {
            var cleaned = CleanLocationValue(mRoom.Groups["loc"].Value);
            if (!string.IsNullOrWhiteSpace(cleaned))
                return new LocationExtraction(cleaned, mRoom.Value);
        }

        return new LocationExtraction(null, null);
    }

    private static string? CleanLocationValue(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        s = TrailingLocationVerbRegex.Replace(s, string.Empty);
        s = s.Trim(' ', '\t', '，', ',', '。', '.', '；', ';', '：', ':', '、', '！', '!', '（', '(');
        if (s.Length < 2) return null;
        return s.Length > 60 ? s[..60].Trim() : s;
    }

    // ==================== 标题、标签与优先级提炼 ====================

    private static string CleanTitleText(string text, List<string> matchedSpans, string? location)
    {
        var work = text;

        // 去掉常见群消息开头称呼、名单导语与目的状语（如「以上是报名了…」「为保障…工作顺利进行，现…」）
        work = Regex.Replace(work, @"^(?:【[^】]{1,14}】\s*)?(?:亲爱的同学们|各位(?:同学|老师|成员|小伙伴|同学大家好)|同学们|大家|小伙伴(?:们)?|全体同学|通知|温馨提示|重要通知|紧急通知)\s*[：:，,！!。.\s]*", string.Empty);
        work = Regex.Replace(work, @"^(?:以上(?:是|为)?(?:报名了?|参加|入选|通知)?|以下(?:是|为)?(?:报名了?|参加|通知)?|兹定于|关于|现将)\s*", string.Empty);
        work = Regex.Replace(work, @"^为(?:了)?(?:保障|确保|做好|方便|进一步|落实|加强|推进|促进)[^，,。；;]{2,30}[，,]\s*(?:现|特|拟)?", string.Empty);
        work = Regex.Replace(work, @"^[\u4e00-\u9fa5]{2,12}(?:教研室|学院|团委|学生会|辅导员)\s*(?:将于|定于|拟于|计划于)?\s*", string.Empty);

        // 剥离命中的时间与地点片段
        foreach (var span in matchedSpans.OrderByDescending(s => s.Length))
        {
            if (string.IsNullOrWhiteSpace(span)) continue;
            work = work.Replace(span, " ", StringComparison.Ordinal);
        }
        if (!string.IsNullOrWhiteSpace(location))
        {
            foreach (var prep in new[] { "前往", "回到", "在", "到", "于", "去", "回" })
                work = work.Replace($"{prep}{location}", " ", StringComparison.Ordinal);
            work = work.Replace(location, " ", StringComparison.Ordinal);
        }

        // 剥离尾部常见客套语/入场签到指令句
        work = Regex.Replace(
            work,
            @"[，,。；;！!\s]*(?:请(?:大家|各位(?:同学)?|务必)?(?:提前\s*\d+\s*分钟(?:入场|到场|到达|签到).*|准时(?:入场|到场|参加|出席|提交|上交|到达|签到).*|按时(?:提交|完成|参加|到场).*|遵守(?:会场|考场)?秩序.*|不要迟到.*|相互转告.*|互相转告.*|知悉.*|注意查收.*|及时查看.*|及时处理.*|积极参加.*)|收到请回复.*|望周知.*|谢谢配合.*|谢谢大家.*|辛苦大家.*|逾期不候.*|特此通知.*)$",
            string.Empty);

        // 若包含多个分句，优先取第一个有实质内容的短句
        if (work.Length > 30)
        {
            var parts = work.Split(['。', '！', '!', '；', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var best = parts.FirstOrDefault(p => p.Length >= 4);
            if (best is not null)
                work = best;
        }

        // 清理首尾残余介词、标点与「…讲座名单」末尾的「名单」
        work = Regex.Replace(work, @"^[\s，,。；;：:、！!—\-·~～的在到于去回请麻烦召开举行进行]+", string.Empty);
        work = Regex.Replace(work, @"(?<=讲座|活动|会议|比赛|培训|宣讲|答辩|志愿|考试)名单$", string.Empty);
        work = Regex.Replace(work, @"[\s，,。；;：:、！!—\-·~～在到于去回的]+$", string.Empty);
        work = Regex.Replace(work, @"\s+", " ").Trim();

        return work;
    }

    private static string BuildFallbackTitle(string text, string? location)
    {
        var firstLine = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? text;
        firstLine = StripBracketWrapper(firstLine);
        if (firstLine.Length >= 2) return firstLine;
        return string.IsNullOrWhiteSpace(location) ? "群通知事项" : $"{location} 事项";
    }

    private static string TruncateTitle(string title)
    {
        var s = CollapseSpaces(title);
        if (s.Length <= 48) return s;
        return s[..47].TrimEnd('，', ',', '、', ' ') + "…";
    }

    private static bool LooksLikeExamText(string text) =>
        ExamKeywords.Any(k => text.Contains(k, StringComparison.OrdinalIgnoreCase));

    private static TodoPriority InferPriority(string text, DateTimeOffset? dueAt, DateTimeOffset now)
    {
        if (UrgentKeywords.Any(k => text.Contains(k, StringComparison.OrdinalIgnoreCase)))
            return TodoPriority.High;
        if (LooksLikeExamText(text))
            return TodoPriority.High;
        if (dueAt is { } d && d >= now && d - now <= TimeSpan.FromHours(24))
            return TodoPriority.High;
        return TodoPriority.Normal;
    }

    private static DateTimeOffset? SuggestRemindAt(DateTimeOffset? dueAt, string text, DateTimeOffset now)
    {
        if (dueAt is not { } due || due <= now.AddMinutes(10)) return null;
        var lead = DeadlineKeywords.Any(k => text.Contains(k, StringComparison.OrdinalIgnoreCase))
            ? TimeSpan.FromHours(2)
            : TimeSpan.FromMinutes(30);
        var candidate = due - lead;
        return candidate > now.AddMinutes(2) ? candidate : null;
    }

    private static List<string> BuildTags(
        string text,
        string? explicitCourse,
        bool isExam,
        SmartParseContext ctx,
        NeuralTagResult? neural = null)
    {
        var tags = new List<string>();
        if (isExam) tags.Add("考试");

        if (!string.IsNullOrWhiteSpace(explicitCourse))
            tags.Add(explicitCourse.Trim());

        if (ctx.KnownCourses is { Count: > 0 })
        {
            foreach (var rawCourse in ctx.KnownCourses)
            {
                var course = (rawCourse ?? string.Empty).Trim();
                if (course.Length < 2) continue;
                if (text.Contains(course, StringComparison.OrdinalIgnoreCase))
                {
                    tags.Add(course);
                    break;
                }
            }
        }

        if (text.Contains("讲座", StringComparison.Ordinal) || text.Contains("宣讲", StringComparison.Ordinal) || text.Contains("讲坛", StringComparison.Ordinal))
            tags.Add("讲座");
        else if (text.Contains("会议", StringComparison.Ordinal) || text.Contains("开会", StringComparison.Ordinal) || text.Contains("班会", StringComparison.Ordinal) || text.Contains("大会", StringComparison.Ordinal))
            tags.Add("会议");
        else if (text.Contains("志愿", StringComparison.Ordinal))
            tags.Add("志愿");
        else if (text.Contains("实验", StringComparison.Ordinal) || text.Contains("上机", StringComparison.Ordinal))
            tags.Add("实验");
        else if (text.Contains("作业", StringComparison.Ordinal))
            tags.Add("作业");
        else if (neural is { ActionableProbability: >= 0.6f, CategoryIndex: > 0 })
            tags.Add(neural.CategoryLabel);
        else if (tags.Count == 0)
            tags.Add("群通知");

        return ManualTodoStore.NormalizeTags(tags);
    }

    private static List<SmartParsedTodo> Deduplicate(List<SmartParsedTodo> items)
    {
        var result = new List<SmartParsedTodo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            if (string.IsNullOrWhiteSpace(item.Title)) continue;
            var key = $"{item.Title.Trim()}|{(item.DueAt is { } d ? d.ToUnixTimeSeconds() / 60 : -1)}|{item.Location?.Trim() ?? ""}";
            if (seen.Add(key))
                result.Add(item);
        }
        return result;
    }

    // ==================== 辅助换算函数 ====================

    private static bool TryResolvePeriodTimes(
        int startPeriod,
        int endPeriod,
        IReadOnlyList<PeriodSlot>? periods,
        out TimeSpan start,
        out TimeSpan end)
    {
        var source = periods is { Count: > 0 } ? periods : Timetable.DefaultPeriods;
        var sSlot = source.FirstOrDefault(p => p.Period == startPeriod);
        var eSlot = source.FirstOrDefault(p => p.Period == endPeriod) ?? sSlot;
        if (sSlot is not null && eSlot is not null
            && TimeSpan.TryParse(sSlot.StartTime, CultureInfo.InvariantCulture, out start)
            && TimeSpan.TryParse(eSlot.EndTime, CultureInfo.InvariantCulture, out end))
        {
            return true;
        }
        start = default;
        end = default;
        return false;
    }

    private static bool TryParseClock(string hourStr, string? minuteStr, string? tod, out TimeSpan result)
    {
        result = default;
        if (!TryParseChineseOrArabicInt(hourStr, out var hour)) return false;
        if (hour is < 0 or > 24) return false;

        var minute = 0;
        var minClean = (minuteStr ?? string.Empty).Trim().TrimEnd('分');
        if (minClean.Length > 0)
        {
            minute = minClean switch
            {
                "半" => 30,
                "一刻" => 15,
                "三刻" => 45,
                "整" => 0,
                _ => TryParseChineseOrArabicInt(minClean, out var m) ? m : -1,
            };
            if (minute is < 0 or > 59) return false;
        }

        // 上下午歧义消解
        if (!string.IsNullOrWhiteSpace(tod))
        {
            var isPm = tod.Contains("下午", StringComparison.Ordinal)
                       || tod.Contains("午后", StringComparison.Ordinal)
                       || tod.Contains("傍晚", StringComparison.Ordinal)
                       || tod.Contains("晚", StringComparison.Ordinal)
                       || tod.Contains("夜", StringComparison.Ordinal);
            var isNoon = tod.Contains("中午", StringComparison.Ordinal) || tod.Contains("明午", StringComparison.Ordinal);
            var isMorning = tod.Contains("早", StringComparison.Ordinal) || tod.Contains("晨", StringComparison.Ordinal)
                            || tod.Contains("上午", StringComparison.Ordinal) || tod.Contains("凌晨", StringComparison.Ordinal);

            if (isPm && hour is >= 1 and <= 11)
                hour += 12;
            else if (isNoon && hour is >= 1 and <= 3)
                hour += 12;
            else if (isMorning && hour == 12)
                hour = 0;
        }

        if (hour == 24)
        {
            hour = 23;
            minute = 59;
        }
        if (hour > 23) return false;

        result = new TimeSpan(hour, minute, 0);
        return true;
    }

    private static TimeSpan DefaultTimeForPeriodOfDay(string tod) => tod switch
    {
        "凌晨" => new TimeSpan(1, 0, 0),
        "早上" or "早晨" or "早" or "明早" or "明晨" or "今早" or "今晨" => new TimeSpan(8, 30, 0),
        "上午" => new TimeSpan(9, 30, 0),
        "中午" or "明午" => new TimeSpan(12, 0, 0),
        "下午" or "午后" => new TimeSpan(14, 30, 0),
        "傍晚" => new TimeSpan(18, 0, 0),
        _ => new TimeSpan(19, 0, 0),
    };

    private static bool TryResolveMonthDay(int? explicitYear, int month, int day, DateTimeOffset now, out DateOnly date)
    {
        if (explicitYear is { } y)
            return TryMakeDate(y, month, day, out date);

        var today = DateOnly.FromDateTime(now.DateTime);
        if (!TryMakeDate(today.Year, month, day, out var candidate))
        {
            // 闰年 2 月 29 日等情况尝试下一年
            return TryMakeDate(today.Year + 1, month, day, out date);
        }

        // 跨年智能修正：例如 12 月 29 日提到「1 月 5 日」，自动归入下一年
        if (candidate < today.AddDays(-180) && TryMakeDate(today.Year + 1, month, day, out var nextYear))
        {
            date = nextYear;
            return true;
        }

        date = candidate;
        return true;
    }

    private static bool TryMakeDate(int year, int month, int day, out DateOnly date)
    {
        date = default;
        if (year is < 2000 or > 2100 || month is < 1 or > 12) return false;
        if (day < 1 || day > DateTime.DaysInMonth(year, month)) return false;
        date = new DateOnly(year, month, day);
        return true;
    }

    private static bool TryParseWeekday(string raw, out DayOfWeek dow)
    {
        dow = raw switch
        {
            "一" or "1" => DayOfWeek.Monday,
            "二" or "2" => DayOfWeek.Tuesday,
            "三" or "3" => DayOfWeek.Wednesday,
            "四" or "4" => DayOfWeek.Thursday,
            "五" or "5" => DayOfWeek.Friday,
            "六" or "6" => DayOfWeek.Saturday,
            "日" or "天" or "末" or "7" => DayOfWeek.Sunday,
            _ => (DayOfWeek)(-1),
        };
        return (int)dow >= 0;
    }

    private static int ToMondayBasedIndex(DayOfWeek dow) => dow == DayOfWeek.Sunday ? 6 : (int)dow - 1;

    internal static bool TryParseChineseOrArabicInt(string? raw, out int value)
    {
        value = 0;
        var s = (raw ?? string.Empty).Trim();
        if (s.Length == 0) return false;
        if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
            return true;

        var total = 0;
        var current = 0;
        var sawDigit = false;
        foreach (var ch in s)
        {
            var digit = ch switch
            {
                '零' or '〇' => 0,
                '一' => 1,
                '二' or '两' => 2,
                '三' => 3,
                '四' => 4,
                '五' => 5,
                '六' => 6,
                '七' => 7,
                '八' => 8,
                '九' => 9,
                _ => -1,
            };
            if (digit >= 0)
            {
                current = digit;
                sawDigit = true;
            }
            else if (ch == '十')
            {
                total += (sawDigit ? current : 1) * 10;
                current = 0;
                sawDigit = false;
            }
            else
            {
                return false;
            }
        }
        value = total + current;
        return value > 0 || s is "零" or "〇";
    }

    private static string? NonEmpty(string? a, string? b) =>
        !string.IsNullOrWhiteSpace(a) ? a.Trim() : (!string.IsNullOrWhiteSpace(b) ? b.Trim() : null);

    private static bool IsCjk(char c) => c is >= '\u4E00' and <= '\u9FFF';

    private static string CollapseSpaces(string s) => Regex.Replace(s.Trim(), @"\s+", " ");

    private static string StripBracketWrapper(string s)
    {
        var t = s.Trim();
        while (t.Length >= 2)
        {
            var paired = (t[0] == '【' && t[^1] == '】')
                         || (t[0] == '[' && t[^1] == ']')
                         || (t[0] == '《' && t[^1] == '》');
            if (!paired) break;
            t = t[1..^1].Trim();
        }
        return t;
    }

    private static bool IsPureGreeting(string line) =>
        Regex.IsMatch(line.Trim(), @"^(?:各位(?:同学|老师|成员|小伙伴)?|同学们|大家好?|通知|重要通知|温馨提示)[：:，,！!。.\s]*$");

    private static bool IsPureBoilerplateLine(string line) =>
        Regex.IsMatch(line.Trim(), @"^(?:请(?:大家|各位)?(?:准时(?:到场|参加)|互相转告|相互转告|注意查收)|收到请回复|望周知|谢谢(?:大家|配合)|辛苦大家)[！!。.\s]*$");
}
