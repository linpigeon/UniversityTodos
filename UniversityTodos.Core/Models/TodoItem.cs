using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace UniversityTodos.Models;

/// <summary>
/// 一条待办。作业与公告统一到这个模型，界面按 <see cref="Kind"/> 分流。
/// </summary>
public sealed class TodoItem
{
    /// <summary>稳定标识，用于去重与增量同步；改标题不会产生重复项。</summary>
    public required string Id { get; init; }

    public required TodoKind Kind { get; init; }

    public required string Title { get; set; }

    /// <summary>课程名（雨课堂的 classroom name，可能含多个班级）。</summary>
    public string CourseName { get; init; } = string.Empty;

    /// <summary>学科名（courses/list 内嵌 course.name，如「概率论与数理统计B」）。旧缓存没有时为空。</summary>
    public string? Subject { get; set; }

    public long ClassroomId { get; init; }

    /// <summary>
    /// 绝对截止时间（北京时间）。null 表示无期限——接口确实会返回空串，
    /// 或因来源只给了相对时间而见 <see cref="DeadlineAnchor"/>。
    /// 取值请用 <see cref="EffectiveDueAt"/>，它会覆盖相对时间那种形态。
    /// </summary>
    public DateTimeOffset? DueAt { get; set; }

    /// <summary>
    /// 相对剩余时间的基准时刻。仅「来源只给相对时间」的条目（学习通列表页）会填：
    /// 此时 <see cref="DueAt"/> 为空，截止时间 = <see cref="DeadlineAnchor"/> + <see cref="RemainingAtSync"/>。
    /// <para>
    /// 为什么要存这份而不只存推算出的绝对时间：页面上写的是「剩余 2 天」，绝对时间是我们
    /// 用同步那一刻加上去的。若把它当作既定事实落盘，应用关掉三天再打开，缓存首屏就会
    /// 显示「剩余 2 天」而实际只剩几小时——倒计时提醒类应用里这是会误事的错。
    /// 存下基准与相对量，任何时刻重新读取都能还原出正确的剩余时间。
    /// </para>
    /// </summary>
    public DateTimeOffset? DeadlineAnchor { get; set; }

    /// <summary>同步时刻的剩余时间，配合 <see cref="DeadlineAnchor"/> 使用。</summary>
    public TimeSpan? RemainingAtSync { get; set; }

    /// <summary>
    /// 实际生效的截止时间：优先绝对时间，其次由「基准 + 相对剩余」推算。
    /// </summary>
    public DateTimeOffset? EffectiveDueAt =>
        DueAt ?? (DeadlineAnchor is { } anchor && RemainingAtSync is { } left ? anchor + left : null);

    /// <summary>发布时间（北京时间）。</summary>
    public DateTimeOffset? PublishedAt { get; init; }

    /// <summary>结束时间（仅考试等带时间区间的事项有值，用于展示起止时间与自动判定考完归档）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? EndAt { get; set; }

    /// <summary>地点摘要（如考场与座号：「博文楼阶梯E303 · 座号 31」）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Location { get; set; }

    // 增量同步会在「签名未变」的课程上就地把完成状态刷新为最新校验结果，因此是可写的。
    public TodoStatus Status { get; set; } = TodoStatus.Unknown;

    /// <summary>
    /// 平台原始细粒度状态（如学习通的「待批阅」「已完成 · 95 分」「打回重做」「待互评」）。
    /// 为空时退回通用 <see cref="Status"/> 枚举文案。
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PlatformStatusText { get; set; }

    /// <summary>已完成题数。</summary>
    public int? Done { get; set; }

    /// <summary>总题数。0 表示题目尚未组卷（此时 done/total 显示为 0/0）。</summary>
    public int? Total { get; set; }

    public double? Score { get; set; }

    /// <summary>雨课堂站内的原始链接，便于跳回原页面。增量校验路径会按新日志重建，故可写。</summary>
    public string? SourceUrl { get; set; }

    /// <summary>
    /// 公告详情页使用的 notice id（学习日志 type=9 的 <c>courseware_id</c>）。
    /// 只有公告有值；持久化它是为了让冷启动缓存能重建正确深链——
    /// 旧缓存没有这个字段，不能用日志 id 反推。
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? NoticeId { get; set; }

    /// <summary>持久化的手动优先级。平台事项保持 Normal，展示与排序使用 <see cref="EffectivePriority"/>。</summary>
    public TodoPriority Priority { get; set; } = TodoPriority.Normal;

    /// <summary>
    /// 实际参与展示与排序的优先级：自建事项使用手动值；平台作业按剩余时间分为
    /// 3 天内（紧急）、3–5 天（高）、5–7 天（普通）、7 天以上（低）。
    /// 逾期作业归入 3 天内；无截止时间的平台作业保持普通。
    /// </summary>
    [JsonIgnore]
    public TodoPriority EffectivePriority => GetEffectivePriority(DateTimeOffset.Now);

    internal TodoPriority GetEffectivePriority(DateTimeOffset now)
    {
        if (Kind is not (TodoKind.Homework or TodoKind.Exam)) return Priority;
        if (EffectiveDueAt is not { } due) return TodoPriority.Normal;

        var remaining = due - now;
        if (remaining <= TimeSpan.FromDays(3)) return TodoPriority.Urgent;
        if (remaining <= TimeSpan.FromDays(5)) return TodoPriority.High;
        if (remaining <= TimeSpan.FromDays(7)) return TodoPriority.Normal;
        return TodoPriority.Low;
    }

    /// <summary>自建事项的标签（平台事项为空）。</summary>
    public List<string> Tags { get; set; } = [];

    /// <summary>自建事项的备注或公告正文内容。</summary>
    public string? Note { get; set; }

    /// <summary>公告携带的文件或图片附件列表（雨课堂 / 学习通公告支持）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<TodoAttachment>? Attachments { get; set; }

    /// <summary>
    /// 公告正文与附件是否已完成详情拉取。
    /// 学习通通知在列表同步时即已完整解析；雨课堂公告在首次点开详情时按需加载并置为 true，
    /// 避免无附件公告每次点开重复打接口。
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool DetailLoaded { get; set; }

    /// <summary>
    /// 自建事项的显式提醒时间；命中后不再按「提前量」重复提醒。
    /// 平台事项为 null，走统一的截止前提醒。
    /// </summary>
    public DateTimeOffset? RemindAt { get; set; }

    /// <summary>
    /// 来源（由稳定 Id 前缀 / 种类推导，不参与序列化）。
    /// <para>不单独落盘：旧缓存没有这个字段，推导能保证它们也能正确显示来源。</para>
    /// </summary>
    [JsonIgnore]
    public TodoSource Source =>
        Kind == TodoKind.Custom ? TodoSource.Manual
        : Kind == TodoKind.Exam || Id.StartsWith("exam-jw-", StringComparison.Ordinal) ? TodoSource.Exam
        : Id.StartsWith("hw-cx-", StringComparison.Ordinal)
          || Id.StartsWith("ann-cx-", StringComparison.Ordinal) ? TodoSource.Chaoxing
        : Id.StartsWith("hw-pg-", StringComparison.Ordinal) ? TodoSource.Pigai
        : TodoSource.Ykt;

    /// <summary>是否为用户自建事项（可编辑/删除）。</summary>
    [JsonIgnore]
    public bool IsManual => Kind == TodoKind.Custom;

    /// <summary>是否为教务/手动考试投影事项。</summary>
    [JsonIgnore]
    public bool IsExam => Kind == TodoKind.Exam;

    /// <summary>优先级的展示文本；平台作业与考试直接显示对应的截止/开考区间。</summary>
    [JsonIgnore]
    public string PriorityText => !IsManual && Kind is TodoKind.Homework or TodoKind.Exam && EffectiveDueAt is not null
        ? EffectivePriority switch
        {
            TodoPriority.Urgent => "3 天内",
            TodoPriority.High => "3–5 天",
            TodoPriority.Normal => "5–7 天",
            _ => "7 天以上",
        }
        : Priority switch
        {
            TodoPriority.Urgent => "紧急",
            TodoPriority.High => "高优先级",
            TodoPriority.Low => "低优先级",
            _ => "普通",
        };

    /// <summary>应用内的已读状态（雨课堂单条已读没有服务端接口，仅 user_read_all 可反写）。</summary>
    public bool IsRead { get; set; }

    /// <summary>已完成的作业不算待办。</summary>
    public bool IsActionable => Status != TodoStatus.Completed;

    /// <summary>是否已过截止时间但尚未完成（考试开考后为「进行中/已结束」，不按作业逾期标红）。</summary>
    public bool IsOverdue => IsActionable && Kind != TodoKind.Exam && EffectiveDueAt is { } d && d < DateTimeOffset.Now;

    /// <summary>距离截止的剩余时间，无期限时为 null。</summary>
    public TimeSpan? Remaining => EffectiveDueAt is { } d ? d - DateTimeOffset.Now : null;

    /// <summary>供界面直接绑定的进度文本，例如 "2/22"。</summary>
    public string ProgressText =>
        Done is { } done && Total is { } total ? $"{done}/{total}" : "—";

    /// <summary>供界面直接绑定的截止时间文本。</summary>
    public string DueText => EffectiveDueAt is { } d ? d.ToString("MM-dd HH:mm") : "无期限";

    /// <summary>供界面直接绑定的剩余时间文本。</summary>
    public string RemainingText
    {
        get
        {
            if (EffectiveDueAt is not { } due) return "无期限";
            var left = due - DateTimeOffset.Now;
            if (left < TimeSpan.Zero)
            {
                if (Kind == TodoKind.Exam)
                    return EndAt is { } end && DateTimeOffset.Now < end ? "正在考试" : "已结束";

                var overdue = -left;
                var oDays = (int)overdue.TotalDays;
                if (oDays >= 1)
                {
                    return overdue.Hours > 0 && oDays < 7
                        ? $"已过期 {oDays} 天 {overdue.Hours} 小时"
                        : $"已过期 {oDays} 天";
                }
                var oHours = (int)overdue.TotalHours;
                if (oHours >= 1)
                    return overdue.Minutes > 0 ? $"已过期 {oHours} 小时 {overdue.Minutes} 分钟" : $"已过期 {oHours} 小时";
                return $"已过期 {Math.Max(1, (int)overdue.TotalMinutes)} 分钟";
            }

            var days = (int)left.TotalDays;
            if (days >= 1)
            {
                return left.Hours > 0 && days < 7
                    ? $"剩 {days} 天 {left.Hours} 小时"
                    : $"剩 {days} 天";
            }

            var hours = (int)left.TotalHours;
            if (hours >= 1)
                return left.Minutes > 0 ? $"剩 {hours} 小时 {left.Minutes} 分钟" : $"剩 {hours} 小时";

            return $"剩 {Math.Max(1, (int)left.TotalMinutes)} 分钟";
        }
    }

    /// <summary>状态的中文标签（有平台细分状态时优先显示，如「待批阅」「已完成 · 95 分」）。</summary>
    public string StatusText => !string.IsNullOrWhiteSpace(PlatformStatusText)
        ? PlatformStatusText
        : Status switch
        {
            TodoStatus.NotStarted => "未开始",
            TodoStatus.InProgress => "进行中",
            TodoStatus.Completed => "已完成",
            _ => "未知",
        };

    /// <summary>
    /// 把相对剩余时间「续期」到新的基准时刻：截止时间不变，基准整体前移。
    /// 增量同步复用旧缓存条目时调用，避免被 <see cref="TodoCacheStore"/> 的
    /// 时间戳合法性校验当成脏数据丢弃。
    /// <para>
    /// 刻意不要求 <see cref="DeadlineAnchor"/> 已存在：旧缓存（本字段加入之前写入的）
    /// 只有 <see cref="RemainingAtSync"/>，正是最需要回填基准的情况。
    /// 条件写成「有旧基准」会让这些条目永远补不上基准、截止时间变成无期限。
    /// </para>
    /// </summary>
    public void Reanchor(DateTimeOffset newAnchor)
    {
        if (DueAt is not null) return;
        if (RemainingAtSync is not { } left) return;

        // 旧基准存在时，剩余量要扣掉「基准到新基准」流逝的部分，截止时间才不变；
        // 没有旧基准时，剩余量本身就是相对新基准而言的，原样保留。
        // 这与下面的 Rebase 等价（旧基准未知时视为新基准）。
        if (DeadlineAnchor is { } oldAnchor)
            RemainingAtSync = oldAnchor + left - newAnchor;

        DeadlineAnchor = newAnchor;
    }

    /// <summary>
    /// 同上，但明确区分两个时刻：<paramref name="relativeOrigin"/> 是
    /// <see cref="RemainingAtSync"/> 的测量基准，<paramref name="newAnchor"/> 是落盘基准。
    /// 两者不同时（例如测量发生在同步开始、落盘对象带的却是另一个时刻）必须用这个，
    /// 否则算出的截止时间会静默偏移「两个时刻之差」。
    /// </summary>
    public void Rebase(DateTimeOffset relativeOrigin, DateTimeOffset newAnchor)
    {
        if (DueAt is not null) return;
        if (RemainingAtSync is not { } left) return;

        RemainingAtSync = relativeOrigin + left - newAnchor;
        DeadlineAnchor = newAnchor;
    }
}

/// <summary>
/// 公告携带的文件或图片附件元数据。
/// </summary>
public sealed class TodoAttachment
{
    /// <summary>展示与保存使用的原始文件名（含扩展名，尽量由接口提供）。</summary>
    public required string Name { get; set; }

    /// <summary>附件直链或下载地址（可能需附带平台 Cookie / Referer）。</summary>
    public required string Url { get; set; }

    /// <summary>字节大小（接口未返回时为 null）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? SizeBytes { get; set; }

    /// <summary>接口直接给出的可读大小文案（如 "1.2 MB"，缺失时由 <see cref="SizeBytes"/> 格式化）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SizeText { get; set; }

    /// <summary>小写扩展名（不含点号，如 pdf / docx / png）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FileExt { get; set; }

    /// <summary>是否为公告内嵌配图。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsImage { get; set; }

    /// <summary>超星云盘 / ananas 文件对象 ID（备用下载标识）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ObjectId { get; set; }

    /// <summary>用于详情页显示的大小文案。</summary>
    [JsonIgnore]
    public string DisplaySizeText
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(SizeText)) return SizeText.Trim();
            if (SizeBytes is not { } bytes || bytes <= 0) return IsImage ? "图片" : "文件";
            return FormatSize(bytes);
        }
    }

    /// <summary>用于详情页左侧胶囊的简短格式标签（如 PDF / DOCX / 图片）。</summary>
    [JsonIgnore]
    public string FormatBadgeText
    {
        get
        {
            var ext = ResolveExtension();
            if (string.IsNullOrEmpty(ext)) return IsImage ? "图片" : "附件";
            return ext.Length <= 5 ? ext.ToUpperInvariant() : ext[..5].ToUpperInvariant();
        }
    }

    public string ResolveExtension()
    {
        if (!string.IsNullOrWhiteSpace(FileExt))
            return FileExt.Trim().TrimStart('.').ToLowerInvariant();
        var dot = Name.LastIndexOf('.');
        if (dot > 0 && dot < Name.Length - 1)
        {
            var candidate = Name[(dot + 1)..].Trim().ToLowerInvariant();
            if (candidate.Length is >= 1 and <= 8) return candidate;
        }
        return IsImage ? "png" : string.Empty;
    }

    public static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.#} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):0.##} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):0.##} GB";
    }

    public bool ValueEquals(TodoAttachment? other) =>
        other is not null
        && string.Equals(Name, other.Name, StringComparison.Ordinal)
        && string.Equals(Url, other.Url, StringComparison.Ordinal)
        && SizeBytes == other.SizeBytes
        && string.Equals(SizeText, other.SizeText, StringComparison.Ordinal)
        && string.Equals(FileExt, other.FileExt, StringComparison.Ordinal)
        && IsImage == other.IsImage
        && string.Equals(ObjectId, other.ObjectId, StringComparison.Ordinal);
}
