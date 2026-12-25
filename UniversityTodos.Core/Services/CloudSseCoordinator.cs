using System;

namespace UniversityTodos.Services;

/// <summary>
/// 进程级云推送 SSE 连接协调器。
/// <para>
/// 防止 Android 端在前台运行且开启「课程实况 + 云推送保活」时，
/// <c>MainViewModel</c> 与 <c>AndroidLiveClassService</c> 同时对服务端建立两条重复的
/// <c>GET /v1/events</c> 长连接（双倍心跳流量、双倍解析与抢写游标）。
/// 前台主循环在线时由主循环接管全部事件；前台断开或处于无 UI 后台态时，保活服务立即接管。
/// </para>
/// </summary>
public static class CloudSseCoordinator
{
    private static volatile bool _appSseRunning;
    private static volatile bool _appSseConnected;

    /// <summary>主界面 SSE 监听循环是否正在运行。</summary>
    public static bool IsAppSseRunning => _appSseRunning;

    /// <summary>主界面 SSE 长连接当前是否已连上服务端。</summary>
    public static bool IsAppSseConnected => _appSseConnected;

    /// <summary>当主界面 SSE 运行态或连接态变化时触发。</summary>
    public static event Action? StateChanged;

    public static void SetAppSseRunning(bool running)
    {
        var changed = _appSseRunning != running;
        _appSseRunning = running;
        if (!running && _appSseConnected)
        {
            _appSseConnected = false;
            changed = true;
        }
        if (changed) StateChanged?.Invoke();
    }

    public static void SetAppSseConnected(bool connected)
    {
        if (_appSseConnected == connected) return;
        _appSseConnected = connected;
        StateChanged?.Invoke();
    }
}
