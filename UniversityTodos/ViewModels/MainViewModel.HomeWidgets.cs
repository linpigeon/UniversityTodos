using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace UniversityTodos.ViewModels;

public partial class MainViewModel
{
    private static string? _pendingMobileLaunchTarget;

    /// <summary>由 Android 原生桌面小组件点击触发的页面跳转请求（timetable / myday / quick_add）。</summary>
    public static event EventHandler<string>? MobileLaunchTargetRequested;

    /// <summary>当前平台是否支持原生系统桌面小组件（仅 Android 返回 true）。</summary>
    public bool SupportsHomeScreenWidgets => PlatformServices?.SupportsHomeScreenWidgets == true;

    [ObservableProperty]
    private string _homeWidgetStatus = "可一键添加到桌面，或在手机桌面长按空白处 → 添加小组件 → 大学事项综合待办。";

    /// <summary>记录并广播来自 Android 桌面小组件的快捷跳转意图。</summary>
    public static void RequestMobileLaunchTarget(string? target)
    {
        if (string.IsNullOrWhiteSpace(target)) return;
        var normalized = target.Trim().ToLowerInvariant();
        if (normalized is not ("timetable" or "myday" or "quick_add")) return;

        Volatile.Write(ref _pendingMobileLaunchTarget, normalized);
        if (Avalonia.Application.Current is not null)
        {
            Dispatcher.UIThread.Post(() => MobileLaunchTargetRequested?.Invoke(null, normalized));
        }
    }

    /// <summary>取出并清空待处理的桌面小组件深链跳转目标。</summary>
    public static string? ConsumePendingMobileLaunchTarget() =>
        Interlocked.Exchange(ref _pendingMobileLaunchTarget, null);

    [RelayCommand]
    private void PinScheduleWidget()
    {
        var error = PlatformServices?.RequestPinHomeWidget("schedule");
        HomeWidgetStatus = error is null
            ? "已请求系统桌面添加「今日课表 (4×2)」小组件，请在系统弹窗中确认。"
            : error;
    }

    [RelayCommand]
    private void PinTodoWidget()
    {
        var error = PlatformServices?.RequestPinHomeWidget("todo");
        HomeWidgetStatus = error is null
            ? "已请求系统桌面添加「待办清单 (4×2)」小组件，请在系统弹窗中确认。"
            : error;
    }

    [RelayCommand]
    private void PinNextClassWidget()
    {
        var error = PlatformServices?.RequestPinHomeWidget("next_class");
        HomeWidgetStatus = error is null
            ? "已请求系统桌面添加「下节课 (2×2)」小尺寸小组件，请在系统弹窗中确认。"
            : error;
    }

    [RelayCommand]
    private void PinTodoMiniWidget()
    {
        var error = PlatformServices?.RequestPinHomeWidget("todo_mini");
        HomeWidgetStatus = error is null
            ? "已请求系统桌面添加「待办概览 (2×2)」小尺寸小组件，请在系统弹窗中确认。"
            : error;
    }

    [RelayCommand]
    private void RefreshHomeWidgetsNow()
    {
        PlatformServices?.RefreshHomeWidgets();
        HomeWidgetStatus = $"已刷新桌面小组件（{DateTime.Now:HH:mm:ss}）";
    }

    private CancellationTokenSource? _homeWidgetRefreshDebounceCts;

    /// <summary>通知平台刷新所有已放置的系统桌面小组件（400ms 防抖合并，避免同步/对账连续触发多次重绘）。</summary>
    internal void NotifyHomeWidgetsDirty()
    {
        if (App.DeferInitialLoad || Avalonia.Application.Current is null) return;
        if (PlatformServices?.SupportsHomeScreenWidgets != true) return;

        var cts = new CancellationTokenSource();
        var token = cts.Token;
        var prev = Interlocked.Exchange(ref _homeWidgetRefreshDebounceCts, cts);
        try { prev?.Cancel(); } catch { }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(400, token).ConfigureAwait(false);
                if (token.IsCancellationRequested) return;
                PlatformServices?.RefreshHomeWidgets();
            }
            catch (OperationCanceledException) { }
            catch
            {
                // 小组件刷新失败不阻塞主界面
            }
            finally
            {
                cts.Dispose();
            }
        });
    }

    /// <summary>同进程内收到小组件勾选完成事件时，立即更新内存与界面状态，无需等到 OnResume。</summary>
    internal void OnWidgetTodoMarkedDoneInProcess(string itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId)) return;
        if (App.DeferInitialLoad || Avalonia.Application.Current is null) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_localState.Done.Add(itemId)) return;
            _localStateVersion++;
            foreach (var vm in _cache)
            {
                if (vm.Kind != Models.TodoKind.Announcement && vm.Id == itemId)
                    vm.IsDone = true;
            }
            EnqueueCloudLocalFlag("done", itemId, true);
            RefreshReminderSnapshot();
            RefreshBackgroundReminders();
            ApplyFilter();
            RefreshNavState();
            RefreshOverviewCards();
            OnPropertyChanged(nameof(ListSubtitle));
            Synced?.Invoke(this, EventArgs.Empty);
        });
    }

    /// <summary>
    /// 从后台返回前台时对账 <c>local-state.json</c>：
    /// 若用户在安卓桌面待办小组件上直接勾选完成了事项，将其合并进内存视图并排队云同步。
    /// </summary>
    internal async Task ReconcileLocalStateFromDiskAsync()
    {
        if (App.DeferInitialLoad || Avalonia.Application.Current is null) return;
        try
        {
            var disk = await _localStateStore.LoadAsync().ConfigureAwait(false);
            if (disk.Done.Count == 0) return;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var newlyDone = new List<string>();
                foreach (var id in disk.Done)
                {
                    if (_localState.Done.Add(id))
                        newlyDone.Add(id);
                }
                if (newlyDone.Count == 0) return;

                _localStateVersion++;
                var newlySet = newlyDone.ToHashSet(StringComparer.Ordinal);
                foreach (var vm in _cache)
                {
                    if (vm.Kind != Models.TodoKind.Announcement && newlySet.Contains(vm.Id))
                        vm.IsDone = true;
                }

                foreach (var id in newlyDone)
                    EnqueueCloudLocalFlag("done", id, true);

                RefreshReminderSnapshot();
                ApplyFilter();
                RefreshNavState();
                OnPropertyChanged(nameof(ListSubtitle));
            });
        }
        catch
        {
            // 对账失败不阻塞恢复流程
        }
    }
}
