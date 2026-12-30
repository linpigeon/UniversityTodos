using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace UniversityTodos.Models;

/// <summary>智能消息解析上下文（引入当前时间、学期第一周与作息节次，支持高校专属语义换算）。</summary>
public sealed class SmartParseContext
{
    public DateTimeOffset ReferenceNow { get; init; } = DateTimeOffset.Now;

    /// <summary>学期第一周周一；用于把「第 18 周周三」换算为精确公历日期。</summary>
    public DateOnly? TermStartDate { get; init; }

    /// <summary>作息节次表；用于把「3-4 节」换算为精确起止时刻。</summary>
    public IReadOnlyList<PeriodSlot>? Periods { get; init; }

    /// <summary>用户当前课表或网课中的已知课程名称，用于自动补齐标签。</summary>
    public IReadOnlyList<string>? KnownCourses { get; init; }

    /// <summary>
    /// 用户可选填写的个人情景/背景说明（身份、校区、固定安排、近期目标等）；
    /// 仅在调用 AI 深度识别时作为参考上下文拼入 system prompt，不参与离线规则引擎。
    /// </summary>
    public string? PersonalContext { get; init; }
}

/// <summary>单条从群消息/通知文本中识别出的待办候选。</summary>
public sealed class SmartParsedTodo
{
    public string Title { get; set; } = string.Empty;

    /// <summary>开始时间或截止时间（北京时间/本地时间）。</summary>
    public DateTimeOffset? DueAt { get; set; }

    /// <summary>可选结束时间（用于会议、活动、考试等明确时间区间）。</summary>
    public DateTimeOffset? EndAt { get; set; }

    /// <summary>可选地点（教学楼教室、报告厅、腾讯会议号等）。</summary>
    public string? Location { get; set; }

    public TodoPriority Priority { get; set; } = TodoPriority.Normal;

    public List<string> Tags { get; set; } = [];

    /// <summary>备注（通常保留原通知内容或关键补充要求）。</summary>
    public string? Note { get; set; }

    /// <summary>建议的提醒时间（可为空）。</summary>
    public DateTimeOffset? RemindAt { get; set; }

    /// <summary>是否疑似考试/测验安排（便于界面提供一键保存为手动考试）。</summary>
    public bool LooksLikeExam { get; set; }

    /// <summary>置信度（0~1）。</summary>
    public double Confidence { get; set; }

    /// <summary>识别引擎标识：<c>local</c> 或 <c>ai</c>。</summary>
    public string Engine { get; set; } = "local";

    /// <summary>命中的原始时间线索摘要，便于用户在确认框核对换算是否正确。</summary>
    public string? MatchedTimeHint { get; set; }
}

/// <summary>智能识别结果（支持从单条长通知中拆出多条待办）。</summary>
public sealed class SmartParseResult
{
    public List<SmartParsedTodo> Items { get; set; } = [];

    /// <summary>最终产出结果的引擎：<c>local</c> 或 <c>ai</c>。</summary>
    public string Engine { get; set; } = "local";

    /// <summary>实际使用的模型名（仅 AI 引擎有效）。</summary>
    public string? Model { get; set; }

    /// <summary>耗时（毫秒）。</summary>
    public long ElapsedMs { get; set; }

    /// <summary>降级或提示信息（例如 AI 超时后已自动回退本地规则）。</summary>
    public string? Warning { get; set; }

    /// <summary>参与解析的原始消息文本。</summary>
    public string RawText { get; set; } = string.Empty;
}

/// <summary>本地加密落盘的 AI API Key 载体（绝不参与云同步）。</summary>
public sealed class AiParserKeyFile
{
    public string ApiKey { get; set; } = string.Empty;
}

/// <summary>AI 服务商预设定义。</summary>
public sealed record AiParserPreset(
    string Id,
    string DisplayName,
    string BaseUrl,
    string DefaultModel);

/// <summary>AI 解析连接测试结果。</summary>
public sealed record AiParserConnectionTestResult(
    bool Ok,
    string Message,
    long ElapsedMs);

// ---- OpenAI 兼容 Chat Completions 请求/响应 DTO（AOT 源生成友好） ----

internal sealed class OpenAiChatRequest
{
    [JsonPropertyName("model")]
    public string Model { get; set; } = string.Empty;

    [JsonPropertyName("messages")]
    public List<OpenAiChatMessage> Messages { get; set; } = [];

    [JsonPropertyName("temperature")]
    public double Temperature { get; set; } = 0.1;

    [JsonPropertyName("max_tokens")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxTokens { get; set; }

    [JsonPropertyName("response_format")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OpenAiResponseFormat? ResponseFormat { get; set; }
}

internal sealed class OpenAiChatMessage
{
    [JsonPropertyName("role")]
    public string Role { get; set; } = string.Empty;

    [JsonPropertyName("content")]
    public string Content { get; set; } = string.Empty;
}

internal sealed class OpenAiResponseFormat
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "json_object";
}

internal sealed class OpenAiChatResponse
{
    [JsonPropertyName("choices")]
    public List<OpenAiChatChoice>? Choices { get; set; }

    [JsonPropertyName("model")]
    public string? Model { get; set; }
}

internal sealed class OpenAiChatChoice
{
    [JsonPropertyName("message")]
    public OpenAiChatMessage? Message { get; set; }
}

internal sealed class OpenAiChatErrorEnvelope
{
    [JsonPropertyName("error")]
    public OpenAiChatErrorBody? Error { get; set; }
}

internal sealed class OpenAiChatErrorBody
{
    [JsonPropertyName("message")]
    public string? Message { get; set; }

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("code")]
    public string? Code { get; set; }
}

/// <summary>AI 结构化输出 JSON 反序列化模型。</summary>
internal sealed class AiParsedResponseDto
{
    [JsonPropertyName("items")]
    public List<AiParsedItemDto>? Items { get; set; }
}

internal sealed class AiParsedItemDto
{
    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("dueAt")]
    public string? DueAt { get; set; }

    [JsonPropertyName("endAt")]
    public string? EndAt { get; set; }

    [JsonPropertyName("location")]
    public string? Location { get; set; }

    [JsonPropertyName("priority")]
    public string? Priority { get; set; }

    [JsonPropertyName("tags")]
    public List<string>? Tags { get; set; }

    [JsonPropertyName("note")]
    public string? Note { get; set; }

    [JsonPropertyName("isExam")]
    public bool IsExam { get; set; }

    [JsonPropertyName("matchedTimeHint")]
    public string? MatchedTimeHint { get; set; }
}
