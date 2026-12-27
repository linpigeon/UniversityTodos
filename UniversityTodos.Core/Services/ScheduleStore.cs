using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using UniversityTodos.Models;

namespace UniversityTodos.Services;

/// <summary>课表文件（schedule.json）的整体结构。</summary>
public sealed class ScheduleFile
{
    /// <summary>数据格式版本；高于程序支持版本时进入只读（见 <see cref="DataCompatibility"/>）。</summary>
    public int SchemaVersion { get; set; } = DataCompatibility.CurrentSchemaVersion;

    public List<ScheduleItem> Items { get; set; } = [];

    /// <summary>兼容旧版的默认节次时间表。为空/非法时整体回退 <see cref="Timetable.DefaultPeriods"/>。</summary>
    public List<PeriodSlot> Periods { get; set; } = [];

    /// <summary>
    /// 多套命名节次时间表（可按周启用）。为空时加载层会自动由 <see cref="Periods"/> 迁移生成默认时间表。
    /// </summary>
    public List<PeriodScheduleProfile> PeriodSchedules { get; set; } = [];

    /// <summary>当前课表的单次调课 / 停课 / 节假日调休记录。</summary>
    public List<ScheduleOverride> Overrides { get; set; } = [];

    /// <summary>当前课表总周数（常见 16~22 周，默认 20）。</summary>
    public int TotalWeeks { get; set; } = 20;

    /// <summary>当前激活的多课表 Id（兼容旧文件：为空时默认 <c>default</c>）。</summary>
    public string ActiveTimetableId { get; set; } = "default";

    /// <summary>多套命名课表集合（为空时由顶层 <see cref="Items"/> 自动初始化默认主课表）。</summary>
    public List<NamedTimetable> Timetables { get; set; } = [];
}

/// <summary>教务系统配置（jw-profile.json）。<b>只存网址，不存任何凭据</b>。</summary>
public sealed class JwProfile
{
    /// <summary>学校教务系统登录页网址（https）。</summary>
    public string LoginUrl { get; set; } = string.Empty;

    /// <summary>最近一次抓取时间（仅用于界面提示）。</summary>
    public DateTimeOffset? LastFetchAt { get; set; }

    /// <summary>最近一次抓取结果摘要（如「新增 12、更新 3、跳过 20」）。</summary>
    public string? LastFetchSummary { get; set; }
}

public interface IScheduleStore
{
    Task<ScheduleFile> LoadAsync(CancellationToken ct = default);
    Task SaveAsync(ScheduleFile file, CancellationToken ct = default);
}

/// <summary>
/// 课表持久化（<c>schedule.json</c>）。
/// <para>
/// 读取时对条目做合法性校验并丢弃坏数据——教务系统导入的条目会经手多个环节，
/// 一条坏数据不该让整张课表打不开。节次时间表非法则整体回退默认值。
/// </para>
/// </summary>
public sealed class ScheduleStore : IScheduleStore
{
    private readonly string _path;

    public ScheduleStore(string? directory = null)
    {
        var dir = directory ?? AppPaths.DataDirectory;
        _path = Path.Combine(dir, "schedule.json");
    }

    public string Location => _path;

    public async Task<ScheduleFile> LoadAsync(CancellationToken ct = default)
    {
        if (!File.Exists(_path)) return NewFile();
        try
        {
            var text = await File.ReadAllTextAsync(_path, ct).ConfigureAwait(false);
            var file = JsonSerializer.Deserialize(text, AppJsonContext.Default.ScheduleFile);
            if (file is null) return NewFile();
            DataCompatibility.Observe(file.SchemaVersion, _path);

            file.Items = Validate(file.Items);
            file.Overrides = ValidateOverrides(file.Overrides);
            file.TotalWeeks = Math.Clamp(file.TotalWeeks <= 0 ? 20 : file.TotalWeeks, 1, Timetable.MaxWeek);
            file.Periods = Timetable.NormalizePeriods(file.Periods);
            file.PeriodSchedules = Timetable.NormalizePeriodSchedules(file.PeriodSchedules, file.Periods);
            NormalizeTimetables(file);
            return file;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // 损坏的课表文件不该让应用起不来；返回空课表而不是抛异常。
            return NewFile();
        }
    }

    public async Task SaveAsync(ScheduleFile file, CancellationToken ct = default)
    {
        if (DataCompatibility.IsReadOnly) return;
        file.Overrides = ValidateOverrides(file.Overrides);
        file.TotalWeeks = Math.Clamp(file.TotalWeeks <= 0 ? 20 : file.TotalWeeks, 1, Timetable.MaxWeek);
        SyncActiveTimetable(file);
        file.PeriodSchedules = Timetable.NormalizePeriodSchedules(file.PeriodSchedules, file.Periods);
        file.Periods = Timetable.ClonePeriods(Timetable.GetDefaultPeriods(file.PeriodSchedules, file.Periods));
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var json = JsonSerializer.Serialize(file, AppJsonContext.Default.ScheduleFile);

        // 按路径串行化 + 随机后缀临时文件原子替换，避免并发保存冲突。
        await AtomicFileStore.WriteTextAsync(_path, () => json, ct).ConfigureAwait(false);
    }

    private static ScheduleFile NewFile()
    {
        var defaultSchedules = Timetable.CreateDefaultPeriodSchedules();
        var defaultPeriods = Timetable.ClonePeriods(Timetable.GetDefaultPeriods(defaultSchedules));
        var file = new ScheduleFile
        {
            Items = [],
            Overrides = [],
            TotalWeeks = 20,
            Periods = defaultPeriods,
            PeriodSchedules = defaultSchedules,
            ActiveTimetableId = "default",
            Timetables =
            [
                new NamedTimetable
                {
                    Id = "default",
                    Name = "主课表",
                    Term = AppSettings.ResolveDisplayTerm(AppSettings.Current.Term),
                    TotalWeeks = 20,
                    Items = [],
                    Overrides = [],
                },
            ],
        };
        return file;
    }

    public static List<ScheduleOverride> ValidateOverrides(IEnumerable<ScheduleOverride>? overrides)
    {
        var valid = new List<ScheduleOverride>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ov in overrides ?? [])
        {
            if (ov is null) continue;
            if (Timetable.ParseDate(ov.Date) is null) continue;
            if (ov.Kind == ScheduleOverrideKind.SwapWeekday
                && (ov.SubstituteWeekday < 0 || ov.SubstituteWeekday > 7))
                continue;
            if (ov.Kind is ScheduleOverrideKind.CancelCourse or ScheduleOverrideKind.ModifyCourse
                && string.IsNullOrWhiteSpace(ov.ScheduleItemId))
                continue;
            if (string.IsNullOrWhiteSpace(ov.Id))
                ov.Id = $"ov-{Guid.NewGuid():N}"[..16];
            if (seen.Add(ov.Id))
                valid.Add(ov);
        }
        return valid;
    }

    public static void NormalizeTimetables(ScheduleFile file)
    {
        file.Items ??= [];
        file.Overrides ??= [];
        file.Timetables = (file.Timetables ?? []).Where(t => t is not null).ToList();
        if (file.Timetables.Count == 0)
        {
            file.ActiveTimetableId = "default";
            file.Timetables =
            [
                new NamedTimetable
                {
                    Id = "default",
                    Name = "主课表",
                    Term = AppSettings.ResolveDisplayTerm(AppSettings.Current.Term),
                    TermStartDate = AppSettings.Current.TermStartDate,
                    TotalWeeks = file.TotalWeeks,
                    Items = file.Items.ToList(),
                    Overrides = file.Overrides.ToList(),
                },
            ];
            return;
        }

        foreach (var tt in file.Timetables)
        {
            if (string.IsNullOrWhiteSpace(tt.Id)) tt.Id = $"tt-{Guid.NewGuid():N}"[..12];
            if (string.IsNullOrWhiteSpace(tt.Name)) tt.Name = "未命名课表";
            tt.TotalWeeks = Math.Clamp(tt.TotalWeeks <= 0 ? 20 : tt.TotalWeeks, 1, Timetable.MaxWeek);
            tt.Items = Validate(tt.Items);
            tt.Overrides = ValidateOverrides(tt.Overrides);
        }

        var active = file.Timetables.FirstOrDefault(t => string.Equals(t.Id, file.ActiveTimetableId, StringComparison.Ordinal))
                     ?? file.Timetables[0];
        file.ActiveTimetableId = active.Id;

        // 兼容直接改了顶层 Items/Overrides 的旧调用方：仅当 active 为空而顶层有数据时同步回 active。
        if (active.Items.Count == 0 && file.Items.Count > 0)
            active.Items = file.Items.ToList();
        else
            file.Items = active.Items.ToList();

        if (active.Overrides.Count == 0 && file.Overrides.Count > 0)
            active.Overrides = file.Overrides.ToList();
        else
            file.Overrides = active.Overrides.ToList();

        file.TotalWeeks = active.TotalWeeks;
    }

    public static void SyncActiveTimetable(ScheduleFile file)
    {
        file.Items ??= [];
        file.Overrides ??= [];
        file.Timetables = (file.Timetables ?? []).Where(t => t is not null).ToList();
        if (file.Timetables.Count == 0)
        {
            NormalizeTimetables(file);
            return;
        }

        var active = file.Timetables.FirstOrDefault(t => string.Equals(t.Id, file.ActiveTimetableId, StringComparison.Ordinal))
                     ?? file.Timetables[0];
        file.ActiveTimetableId = active.Id;
        active.Items = file.Items.ToList();
        active.Overrides = file.Overrides.ToList();
        active.TotalWeeks = file.TotalWeeks;
    }

    /// <summary>由课程排期稳定生成确定性 Id（导入器共享，跨次导入不漂移）。</summary>
    public static string StableIdOf(ScheduleItem item)
    {
        var key = ScheduleMerge.MatchKey(item);
        var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key));
        return $"sc-{Convert.ToHexString(bytes, 0, 8).ToLowerInvariant()}";
    }

    /// <summary>丢弃不合法条目（缺课程名、星期/节次/周次越界、时间格式错）。</summary>
    public static List<ScheduleItem> Validate(IEnumerable<ScheduleItem>? items)
    {
        var valid = new List<ScheduleItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var item in items ?? [])
        {
            if (!IsValid(item)) continue;

            // 无 Id 的条目补一个稳定 Id，否则后续无法匹配更新。
            if (string.IsNullOrWhiteSpace(item.Id))
                item.Id = Guid.NewGuid().ToString("N");

            if (!seen.Add(item.Id)) continue;
            valid.Add(item);
        }
        return valid;
    }

    /// <summary>
    /// 单条合法性判定。导入路径用它**整批先校验**：
    /// 任一条不合法就一条都不写，避免留下「导入了一半」的课表。
    /// </summary>
    public static bool IsValid(ScheduleItem? item)
    {
        if (item is null) return false;
        if (string.IsNullOrWhiteSpace(item.Name)) return false;
        if (item.Weekday is < 1 or > 7) return false;
        if (item.StartPeriod < 1 || item.EndPeriod > Timetable.MaxPeriod || item.StartPeriod > item.EndPeriod) return false;
        if (item.StartWeek < 1 || item.EndWeek > Timetable.MaxWeek || item.StartWeek > item.EndWeek) return false;
        if (!Timetable.IsValidTime(item.StartTime) || !Timetable.IsValidTime(item.EndTime)) return false;
        return true;
    }

    /// <summary>单条校验，不合法时抛出带中文说明的异常（导入路径用）。</summary>
    public static void ValidateOne(ScheduleItem? item)
    {
        if (item is null) throw new ArgumentException("课表条目为空");
        if (string.IsNullOrWhiteSpace(item.Name)) throw new ArgumentException("课程名不能为空");
        if (item.Weekday is < 1 or > 7) throw new ArgumentException($"「{item.Name}」星期需在 1-7 之间");
        if (item.StartPeriod < 1 || item.EndPeriod > Timetable.MaxPeriod || item.StartPeriod > item.EndPeriod)
            throw new ArgumentException($"「{item.Name}」节次范围无效");
        if (item.StartWeek < 1 || item.EndWeek > Timetable.MaxWeek || item.StartWeek > item.EndWeek)
            throw new ArgumentException($"「{item.Name}」周次范围无效");
        if (!Timetable.IsValidTime(item.StartTime) || !Timetable.IsValidTime(item.EndTime))
            throw new ArgumentException($"「{item.Name}」上课时间格式需为 HH:mm");
    }
}

/// <summary>教务配置的读写（<c>jw-profile.json</c>）。</summary>
public sealed class JwProfileStore
{
    private readonly string _path;

    public JwProfileStore(string? directory = null)
    {
        var dir = directory ?? AppPaths.DataDirectory;
        _path = Path.Combine(dir, "jw-profile.json");
    }

    public string Location => _path;

    public async Task<JwProfile> LoadAsync(CancellationToken ct = default)
    {
        if (!File.Exists(_path)) return new JwProfile();
        try
        {
            var text = await File.ReadAllTextAsync(_path, ct).ConfigureAwait(false);
            return JsonSerializer.Deserialize(text, AppJsonContext.Default.JwProfile) ?? new JwProfile();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new JwProfile();
        }
    }

    public async Task SaveAsync(JwProfile profile, CancellationToken ct = default)
    {
        if (DataCompatibility.IsReadOnly) return;
        var json = JsonSerializer.Serialize(profile, AppJsonContext.Default.JwProfile);
        await AtomicFileStore.WriteTextAsync(_path, () => json, ct).ConfigureAwait(false);
    }
}
