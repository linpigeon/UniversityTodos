using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace UniversityTodos.Services;

/// <summary>
/// 应用内的本地状态（勾选完成、已读）。
/// <para>
/// 雨课堂没有「学生把作业标记为完成」的接口——完成状态由作答进度决定。所以应用里的
/// 勾选只影响本地视图，不改动雨课堂。这样勾选不会撒谎成 "已完成"，但也能让你把
/// 不想再看到的事项收起来。文件里记录的 id 是稳定 id，改标题不会丢。
/// </para>
/// </summary>
public interface ILocalStateStore
{
    Task<LocalState> LoadAsync(CancellationToken ct = default);
    Task SaveAsync(LocalState state, CancellationToken ct = default);
}

public sealed class LocalState
{
    /// <summary>数据格式版本；高于程序支持版本时进入只读（见 <see cref="DataCompatibility"/>）。</summary>
    public int SchemaVersion { get; set; } = DataCompatibility.CurrentSchemaVersion;

    /// <summary>在应用里被勾掉的事项 id。</summary>
    public HashSet<string> Done { get; set; } = [];

    /// <summary>在应用里标记为已读的公告 id。</summary>
    public HashSet<string> ReadAnnouncements { get; set; } = [];

    /// <summary>星标的事项 id（本地标记，不影响平台数据）。</summary>
    public HashSet<string> Starred { get; set; } = [];

    /// <summary>被用户手动加入「我的一天」的事项 id。</summary>
    public HashSet<string> InMyDay { get; set; } = [];
}
/// <inheritdoc />
public sealed class LocalStateStore : ILocalStateStore
{
    private readonly string _path;

    public LocalStateStore(string? directory = null)
    {
        var dir = directory ?? AppPaths.DataDirectory;
        _path = Path.Combine(dir, "local-state.json");
    }

    private static LocalState Normalize(LocalState? state)
    {
        state ??= new LocalState();
        state.Done ??= [];
        state.ReadAnnouncements ??= [];
        state.Starred ??= [];
        state.InMyDay ??= [];
        return state;
    }

    public async Task<LocalState> LoadAsync(CancellationToken ct = default)
    {
        var gate = AtomicFileStore.GetGate(_path);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await LoadUnlockedAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<LocalState> LoadUnlockedAsync(CancellationToken ct)
    {
        if (!File.Exists(_path)) return new LocalState();
        try
        {
            var text = await File.ReadAllTextAsync(_path, ct).ConfigureAwait(false);
            var state = Normalize(JsonSerializer.Deserialize(text, AppJsonContext.Default.LocalState));
            DataCompatibility.Observe(state.SchemaVersion, _path);
            return state;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new LocalState();
        }
    }

    /// <summary>在按路径互斥锁内执行原子「读-改-写」，防止跨实例并发勾选丢失更新。</summary>
    public async Task<bool> UpdateAsync(Func<LocalState, bool> mutator, CancellationToken ct = default)
    {
        if (DataCompatibility.IsReadOnly) return false;
        var gate = AtomicFileStore.GetGate(_path);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (DataCompatibility.IsReadOnly) return false;
            var state = await LoadUnlockedAsync(ct).ConfigureAwait(false);
            if (!mutator(state)) return false;
            var json = JsonSerializer.Serialize(state, AppJsonContext.Default.LocalState);
            await AtomicFileStore.WriteTextUnlockedAsync(_path, json, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task SaveAsync(LocalState state, CancellationToken ct = default)
    {
        if (DataCompatibility.IsReadOnly) return;
        // 在调用方线程先拍下浅快照，避免后台写盘时 UI 线程修改 HashSet 抛 CollectionModified。
        var snapshot = new LocalState
        {
            SchemaVersion = state.SchemaVersion,
            Done = [.. (state.Done ?? [])],
            ReadAnnouncements = [.. (state.ReadAnnouncements ?? [])],
            Starred = [.. (state.Starred ?? [])],
            InMyDay = [.. (state.InMyDay ?? [])],
        };
        try
        {
            await AtomicFileStore.WriteTextAsync(
                _path,
                () => JsonSerializer.Serialize(snapshot, AppJsonContext.Default.LocalState),
                ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 本地状态写不进去不影响本次会话的使用。
        }
    }
}
