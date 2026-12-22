namespace UniversityTodos.Services;

/// <summary>一条可由移动端本地闹钟（AlarmManager）离线准时触发的提醒计划。</summary>
public sealed class LocalAlarmSpec
{
    public string Id { get; set; } = string.Empty;
    public long TriggerAtUnixMs { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    public string Attribution { get; set; } = string.Empty;
}
