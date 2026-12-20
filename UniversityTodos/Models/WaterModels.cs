using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace UniversityTodos.Models;

public sealed class WaterBill
{
    /// <summary>默认宿舍水费均摊人数（四人寝）。</summary>
    public const int DefaultShareCount = 4;

    public int Sequence { get; set; }
    public string RoomNumber { get; set; } = string.Empty;
    public string WaterType { get; set; } = string.Empty;
    public string StartDate { get; set; } = string.Empty;
    public string EndDate { get; set; } = string.Empty;
    public double Usage { get; set; }
    public double Fee { get; set; }

    [JsonIgnore]
    public double PerPersonFee => Math.Round(Fee / DefaultShareCount, 2, MidpointRounding.AwayFromZero);

    [JsonIgnore]
    public string PerPersonFeeText => $"人均 ¥ {PerPersonFee:F2}";
}

/// <summary>
/// 按归属月份（<c>yyyy-MM</c>）汇总后的历史水费月度条目（自动合并同月冷水/热水）。
/// </summary>
public sealed class WaterMonthlySummary
{
    public int Year { get; init; }
    public int Month { get; init; }
    public string YearMonth { get; init; } = string.Empty;
    public string MonthLabel { get; init; } = string.Empty;
    public string PeriodText { get; init; } = string.Empty;
    public string RoomNumber { get; init; } = string.Empty;
    public double TotalUsage { get; init; }
    public double TotalFee { get; init; }
    public double? ColdUsage { get; init; }
    public double? ColdFee { get; init; }
    public double? HotUsage { get; init; }
    public double? HotFee { get; init; }
    public string DetailText { get; init; } = string.Empty;
    public IReadOnlyList<WaterBill> Bills { get; init; } = [];

    [JsonIgnore]
    public double PerPersonFee => Math.Round(TotalFee / WaterBill.DefaultShareCount, 2, MidpointRounding.AwayFromZero);

    [JsonIgnore]
    public string PerPersonFeeText => $"人均 ¥ {PerPersonFee:F2}";
}

public sealed class WaterCacheFile
{
    public int SchemaVersion { get; set; } = Services.DataCompatibility.CurrentSchemaVersion;
    public List<WaterBill> LatestBills { get; set; } = [];
    public List<WaterBill> HistoryBills { get; set; } = [];
    public DateTimeOffset? SyncedAt { get; set; }
}
