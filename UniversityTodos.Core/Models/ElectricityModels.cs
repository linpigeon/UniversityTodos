using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace UniversityTodos.Models;

public sealed class ElectricityBindRoomRequest
{
    [JsonPropertyName("cmd")] public string Cmd { get; set; } = string.Empty;
    [JsonPropertyName("account")] public string Account { get; set; } = string.Empty;
    [JsonPropertyName("timestamp")] public string Timestamp { get; set; } = string.Empty;
}

public sealed class ElectricityDailyUsageRequest
{
    [JsonPropertyName("cmd")] public string Cmd { get; set; } = "getstroomday";
    [JsonPropertyName("businesstype")] public string BusinessType { get; set; } = "0";
    [JsonPropertyName("roomverify")] public string RoomVerify { get; set; } = string.Empty;
    [JsonPropertyName("account")] public string Account { get; set; } = string.Empty;
    [JsonPropertyName("starttime")] public string StartTime { get; set; } = string.Empty;
    [JsonPropertyName("endtime")] public string EndTime { get; set; } = string.Empty;
    [JsonPropertyName("page")] public int Page { get; set; } = 1;
    [JsonPropertyName("pagesize")] public int PageSize { get; set; } = 250;
    [JsonPropertyName("timestamp")] public string Timestamp { get; set; } = string.Empty;
}

public sealed class ElectricityDailyRecord
{
    public string RoomVerify { get; set; } = string.Empty;
    public string Date { get; set; } = string.Empty;
    public double DayUse { get; set; }
    public double? Odd { get; set; }
    public double? SumUse { get; set; }
}

public sealed class ElectricityRoom
{
    public string RoomName { get; set; } = string.Empty;
    public string RoomVerify { get; set; } = string.Empty;
    public double Odd { get; set; }
    public double Use { get; set; }
    public int Status { get; set; }

    [JsonIgnore]
    public string StatusText => Status == 1 ? "正常" : "异常";
}

public sealed class ElectricityUsageSnapshot
{
    public string RoomVerify { get; set; } = string.Empty;
    public DateTimeOffset RecordedAt { get; set; }
    public double Use { get; set; }
}

public sealed class ElectricityCacheFile
{
    public int SchemaVersion { get; set; } = Services.DataCompatibility.CurrentSchemaVersion;
    public List<ElectricityRoom> Rooms { get; set; } = [];
    public List<ElectricityUsageSnapshot> UsageSnapshots { get; set; } = [];
    public List<ElectricityDailyRecord> DailyRecords { get; set; } = [];
    public DateTimeOffset? SyncedAt { get; set; }
}

public sealed class ElectricityReminderState
{
    public int SchemaVersion { get; set; } = Services.DataCompatibility.CurrentSchemaVersion;
    public bool BaselineEstablished { get; set; }
    public HashSet<string> LowRoomIds { get; set; } = [];
}
