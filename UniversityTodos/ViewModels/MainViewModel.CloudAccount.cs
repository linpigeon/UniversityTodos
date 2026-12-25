using System;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UniversityTodos.Services;

namespace UniversityTodos.ViewModels;

public partial class MainViewModel
{
    private readonly CloudAccountClient _cloudAccountClient = new();
    private readonly CloudPendingRegistrationStore _pendingRegStore = new();
    private CloudPendingRegistrationFile? _pendingRegistration;
    private CancellationTokenSource? _pendingPollCts;

    [ObservableProperty]
    private bool _isCloudAccountSignedIn;

    [ObservableProperty]
    private bool _hasPendingCloudRegistration;

    [ObservableProperty]
    private bool _isCloudAccountBusy;

    [ObservableProperty]
    private int _cloudAuthModeIndex; // 0 = 登录, 1 = 注册, 2 = 配对码

    [ObservableProperty]
    private string _cloudAuthServerUrlInput = CloudSyncProtocol.DefaultServerUrl;

    [ObservableProperty]
    private string _cloudAuthUsernameInput = string.Empty;

    [ObservableProperty]
    private string _cloudAuthPasswordInput = string.Empty;

    [ObservableProperty]
    private string _cloudAuthConfirmPasswordInput = string.Empty;

    [ObservableProperty]
    private string _cloudAuthNoteInput = string.Empty;

    [ObservableProperty]
    private string _cloudAuthPairCodeInput = string.Empty;

    [ObservableProperty]
    private string _cloudAccountUserId = string.Empty;

    [ObservableProperty]
    private string _cloudAccountRole = string.Empty;

    [ObservableProperty]
    private string _cloudAccountAuthType = string.Empty;

    [ObservableProperty]
    private string _cloudAccountDeviceName = string.Empty;

    [ObservableProperty]
    private string _cloudAccountStatusText = string.Empty;

    [ObservableProperty]
    private bool _cloudAccountStatusIsError;

    [ObservableProperty]
    private string _pendingRegistrationSummary = string.Empty;

    [ObservableProperty]
    private string _avatarStatusText = string.Empty;

    public bool ShowCloudAuthForm => !IsCloudAccountSignedIn && !HasPendingCloudRegistration;
    public bool IsCloudAuthLoginMode => CloudAuthModeIndex == 0;
    public bool IsCloudAuthRegisterMode => CloudAuthModeIndex == 1;
    public bool IsCloudAuthPairMode => CloudAuthModeIndex == 2;
    public bool IsCloudAccountSessionAuth => IsCloudAccountSignedIn && string.Equals(CloudAccountAuthType, "session", StringComparison.OrdinalIgnoreCase);

    public string CloudAccountHeaderTitle => IsCloudAccountSignedIn
        ? (string.IsNullOrWhiteSpace(CloudAccountUserId) ? "UniversityTodos 云账号" : CloudAccountUserId)
        : "UniversityTodos 云账号";

    public string CloudAccountHeaderSubtitle
    {
        get
        {
            if (IsCloudAccountSignedIn)
            {
                var roleTag = string.Equals(CloudAccountRole, "admin", StringComparison.OrdinalIgnoreCase) ? "管理员" : "已登录";
                var syncTag = CloudSyncEnabled ? $"配置云同步：{CloudSyncStateLabel}" : "配置云同步已暂停";
                return $"{roleTag} · {syncTag}";
            }
            if (HasPendingCloudRegistration)
                return "注册申请已提交，等待管理员审批后自动领取本机令牌";
            return "登录或注册云账号，自动同步自建待办、课表作息与全部软件配置";
        }
    }

    public string CloudAccountDeviceSummary
    {
        get
        {
            if (!IsCloudAccountSignedIn) return string.Empty;
            var devName = !string.IsNullOrWhiteSpace(CloudAccountDeviceName)
                ? CloudAccountDeviceName
                : CloudDeviceIdentity.DetectCurrent().DeviceName;
            var devId = AppSettings.Current.CloudSyncDeviceId;
            var url = string.IsNullOrWhiteSpace(CloudSyncUrl) ? CloudSyncProtocol.DefaultServerUrl : CloudSyncUrl;
            return string.IsNullOrWhiteSpace(devId)
                ? $"当前设备：{devName} · 服务：{url}"
                : $"当前设备：{devName}（{devId}）· 服务：{url}";
        }
    }

    partial void OnIsCloudAccountSignedInChanged(bool value) => NotifyCloudAccountComputed();
    partial void OnHasPendingCloudRegistrationChanged(bool value) => NotifyCloudAccountComputed();
    partial void OnCloudAuthModeIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsCloudAuthLoginMode));
        OnPropertyChanged(nameof(IsCloudAuthRegisterMode));
        OnPropertyChanged(nameof(IsCloudAuthPairMode));
        CloudAccountStatusText = string.Empty;
        CloudAccountStatusIsError = false;
    }

    partial void OnCloudAccountUserIdChanged(string value) => NotifyCloudAccountComputed();
    partial void OnCloudAccountRoleChanged(string value) => NotifyCloudAccountComputed();
    partial void OnCloudAccountAuthTypeChanged(string value) => NotifyCloudAccountComputed();
    partial void OnCloudAccountDeviceNameChanged(string value) => NotifyCloudAccountComputed();

    private void NotifyCloudAccountComputed()
    {
        OnPropertyChanged(nameof(ShowCloudAuthForm));
        OnPropertyChanged(nameof(IsCloudAccountSessionAuth));
        OnPropertyChanged(nameof(CloudAccountHeaderTitle));
        OnPropertyChanged(nameof(CloudAccountHeaderSubtitle));
        OnPropertyChanged(nameof(CloudAccountDeviceSummary));
        OnPropertyChanged(nameof(CloudPushDeviceBadgeText));
        OnPropertyChanged(nameof(SettingsAccountSummary));
        OnPropertyChanged(nameof(SettingsCloudAccountSummary));
        OnPropertyChanged(nameof(SettingsPlatformAccountsSummary));
    }

    private void InitCloudAccountFromSettings()
    {
        var s = AppSettings.Current;
        CloudAuthServerUrlInput = string.IsNullOrWhiteSpace(s.CloudSyncUrl)
            ? CloudSyncProtocol.DefaultServerUrl
            : s.CloudSyncUrl.Trim();
        CloudAccountUserId = s.CloudAccountUserId ?? string.Empty;
        CloudAccountRole = s.CloudAccountRole ?? string.Empty;
        CloudAccountAuthType = s.CloudAccountAuthType ?? string.Empty;
        CloudAccountDeviceName = !string.IsNullOrWhiteSpace(s.CloudAccountDeviceName)
            ? s.CloudAccountDeviceName
            : CloudDeviceIdentity.DetectCurrent().DeviceName;
        NotifyCloudAccountComputed();
    }

    private async Task InitializeCloudAccountAsync()
    {
        try
        {
            if (_cloudSyncToken.Length >= 32)
            {
                IsCloudAccountSignedIn = true;
                HasPendingCloudRegistration = false;
                _pendingRegistration = null;
                StopPendingRegistrationPolling();
                ApplyCustomProfile();
                NotifyCloudAccountComputed();
                _ = RefreshCloudAccountProfileAsync(forceAvatarCheck: false);
                return;
            }

            IsCloudAccountSignedIn = false;
            var pending = await _pendingRegStore.LoadAsync().ConfigureAwait(true);
            if (pending is not null)
            {
                _pendingRegistration = pending;
                HasPendingCloudRegistration = true;
                CloudAuthServerUrlInput = pending.ServerUrl;
                PendingRegistrationSummary =
                    $"账号 {pending.Username}（设备 {pending.DeviceName}）正在等待管理员审批，批准后将自动领取令牌并接入云同步。";
                StartPendingRegistrationPolling();
                _ = CheckPendingRegistrationAsync(silent: true);
            }
            else
            {
                HasPendingCloudRegistration = false;
            }
            NotifyCloudAccountComputed();
        }
        catch
        {
            // 启动初始化失败不阻断离线使用
        }
    }

    [RelayCommand]
    private void SelectCloudAuthMode(string? modeText)
    {
        if (int.TryParse(modeText, out var idx))
            CloudAuthModeIndex = Math.Clamp(idx, 0, 1);
    }

    [RelayCommand]
    private void OpenCloudAccountSettings()
    {
        OpenSettings();
        OpenSettingsSubpage(1, "cloud");
    }

    [RelayCommand]
    private void OpenCloudSyncSettings()
    {
        OpenSettings();
        OpenSettingsSubpage(1, "cloud");
    }

    [RelayCommand]
    private async Task LoginCloudAccountAsync()
    {
        if (IsCloudAccountBusy) return;
        CloudAccountStatusIsError = false;
        CloudAccountStatusText = string.Empty;

        var username = (CloudAuthUsernameInput ?? string.Empty).Trim();
        var password = CloudAuthPasswordInput ?? string.Empty;
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
        {
            CloudAccountStatusIsError = true;
            CloudAccountStatusText = "请输入用户名和密码";
            return;
        }

        string serverUrl;
        try
        {
            serverUrl = CloudSyncProtocol.NormalizeServerUrl(CloudAuthServerUrlInput);
        }
        catch (Exception ex)
        {
            CloudAccountStatusIsError = true;
            CloudAccountStatusText = ex.Message;
            return;
        }

        IsCloudAccountBusy = true;
        CloudAccountStatusText = "正在登录并识别当前设备…";
        try
        {
            var resp = await _cloudAccountClient.LoginAsync(
                serverUrl,
                username,
                password,
                AppSettings.Current.CloudSyncDeviceId).ConfigureAwait(true);

            CloudAuthPasswordInput = string.Empty;
            await AdoptCloudSessionAsync(serverUrl, resp, authType: "session").ConfigureAwait(true);
            CloudAccountStatusIsError = false;
            CloudAccountStatusText = $"登录成功（@{resp.UserId} · 设备 {resp.DeviceName}），已接通云同步";
            ShowToast("云账号登录成功");
        }
        catch (Exception ex)
        {
            CloudAccountStatusIsError = true;
            CloudAccountStatusText = $"登录失败：{ex.Message}";
        }
        finally
        {
            IsCloudAccountBusy = false;
        }
    }

    [RelayCommand]
    private async Task RegisterCloudAccountAsync()
    {
        if (IsCloudAccountBusy) return;
        CloudAccountStatusIsError = false;
        CloudAccountStatusText = string.Empty;

        var username = (CloudAuthUsernameInput ?? string.Empty).Trim();
        var password = CloudAuthPasswordInput ?? string.Empty;
        var confirm = CloudAuthConfirmPasswordInput ?? string.Empty;

        if (string.IsNullOrWhiteSpace(username))
        {
            CloudAccountStatusIsError = true;
            CloudAccountStatusText = "请输入用户名（2–32 位字母、数字、._-）";
            return;
        }
        if (password.Length < 8)
        {
            CloudAccountStatusIsError = true;
            CloudAccountStatusText = "密码长度至少需要 8 位";
            return;
        }
        if (!string.Equals(password, confirm, StringComparison.Ordinal))
        {
            CloudAccountStatusIsError = true;
            CloudAccountStatusText = "两次输入的密码不一致";
            return;
        }

        string serverUrl;
        try
        {
            serverUrl = CloudSyncProtocol.NormalizeServerUrl(CloudAuthServerUrlInput);
        }
        catch (Exception ex)
        {
            CloudAccountStatusIsError = true;
            CloudAccountStatusText = ex.Message;
            return;
        }

        IsCloudAccountBusy = true;
        CloudAccountStatusText = "正在提交注册并上报设备信息…";
        try
        {
            var resp = await _cloudAccountClient.RegisterAsync(
                serverUrl,
                username,
                password,
                username,
                CloudAuthNoteInput,
                AppSettings.Current.CloudSyncDeviceId).ConfigureAwait(true);

            CloudAuthPasswordInput = string.Empty;
            CloudAuthConfirmPasswordInput = string.Empty;

            if (!string.IsNullOrWhiteSpace(resp.DeviceId))
            {
                AppSettings.Current.CloudSyncDeviceId = resp.DeviceId.Trim();
                AppSettings.Current.CloudSyncUrl = serverUrl;
                AppSettings.Current.Save();
                OnPropertyChanged(nameof(CloudSyncDeviceIdText));
            }

            if (string.Equals(resp.Status, "active", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(resp.Token))
            {
                await AdoptCloudSessionAsync(serverUrl, resp, authType: "session").ConfigureAwait(true);
                CloudAccountStatusIsError = false;
                CloudAccountStatusText = resp.Message ?? "注册成功，已自动激活并签发当前设备令牌";
                ShowToast("注册成功，已自动登录");
                return;
            }

            if (!string.IsNullOrWhiteSpace(resp.RegistrationTicket))
            {
                var devName = !string.IsNullOrWhiteSpace(resp.DeviceName)
                    ? resp.DeviceName!
                    : CloudDeviceIdentity.DetectCurrent().DeviceName;
                var pending = new CloudPendingRegistrationFile
                {
                    ServerUrl = serverUrl,
                    Username = resp.UserId ?? username.ToLowerInvariant(),
                    Ticket = resp.RegistrationTicket.Trim(),
                    TicketExpiresAt = resp.TicketExpiresAt,
                    DeviceId = resp.DeviceId ?? AppSettings.Current.CloudSyncDeviceId,
                    DeviceName = devName,
                };
                _pendingRegistration = pending;
                await _pendingRegStore.SaveAsync(pending).ConfigureAwait(true);
                HasPendingCloudRegistration = true;
                PendingRegistrationSummary =
                    $"账号 {pending.Username}（设备 {pending.DeviceName}）正在等待管理员审批，批准后将自动领取令牌并接入云同步。";
                CloudAccountStatusIsError = false;
                CloudAccountStatusText = resp.Message ?? "注册申请已提交，等待管理员审批";
                StartPendingRegistrationPolling();
                ShowToast("注册申请已提交，等待管理员审批");
            }
            else
            {
                CloudAccountStatusIsError = false;
                CloudAccountStatusText = resp.Message ?? "注册申请已提交，请等待管理员批准后登录";
            }
        }
        catch (Exception ex)
        {
            CloudAccountStatusIsError = true;
            CloudAccountStatusText = $"注册失败：{ex.Message}";
        }
        finally
        {
            IsCloudAccountBusy = false;
        }
    }

    [RelayCommand]
    private Task CheckPendingRegistrationNowAsync() => CheckPendingRegistrationAsync(silent: false);

    private async Task CheckPendingRegistrationAsync(bool silent)
    {
        var pending = _pendingRegistration;
        if (pending is null || string.IsNullOrWhiteSpace(pending.Ticket))
            return;
        if (!silent && IsCloudAccountBusy) return;

        if (!silent)
        {
            IsCloudAccountBusy = true;
            CloudAccountStatusIsError = false;
            CloudAccountStatusText = "正在查询管理员审批状态…";
        }

        try
        {
            var resp = await _cloudAccountClient.ClaimRegistrationAsync(
                pending.ServerUrl,
                pending.Ticket).ConfigureAwait(true);

            if (string.Equals(resp.Status, "active", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(resp.Token))
            {
                ClearPendingRegistrationLocal();
                await AdoptCloudSessionAsync(pending.ServerUrl, resp, authType: "session").ConfigureAwait(true);
                CloudAccountStatusIsError = false;
                CloudAccountStatusText = "管理员已批准，已自动为当前设备签发令牌并开启云同步";
                ShowToast("审批已通过，已自动登录云账号");
                return;
            }

            if (!silent)
            {
                CloudAccountStatusIsError = false;
                CloudAccountStatusText = resp.Message ?? "仍在等待管理员审批，请稍后再试";
            }
        }
        catch (CloudAuthApiException ex) when (ex.ServerStatus is "rejected" or "expired" or "consumed" or "invalid"
                                               || ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            ClearPendingRegistrationLocal();
            CloudAccountStatusIsError = true;
            CloudAccountStatusText = ex.Message;
        }
        catch (Exception ex)
        {
            if (!silent)
            {
                CloudAccountStatusIsError = true;
                CloudAccountStatusText = $"查询审批状态失败：{ex.Message}";
            }
        }
        finally
        {
            if (!silent) IsCloudAccountBusy = false;
        }
    }

    [RelayCommand]
    private void CancelPendingRegistration()
    {
        ClearPendingRegistrationLocal();
        CloudAccountStatusIsError = false;
        CloudAccountStatusText = "已清除本地等待审批记录（若管理员已批准，可直接切换「账号登录」使用用户名密码登录）";
    }

    private void ClearPendingRegistrationLocal()
    {
        StopPendingRegistrationPolling();
        _pendingRegistration = null;
        _pendingRegStore.Clear();
        HasPendingCloudRegistration = false;
        PendingRegistrationSummary = string.Empty;
    }

    private void StartPendingRegistrationPolling()
    {
        StopPendingRegistrationPolling();
        if (App.DeferInitialLoad || Avalonia.Application.Current is null) return;
        if (!HasPendingCloudRegistration || _pendingRegistration is null) return;

        var cts = new CancellationTokenSource();
        _pendingPollCts = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(8));
                while (await timer.WaitForNextTickAsync(cts.Token).ConfigureAwait(false))
                {
                    if (cts.IsCancellationRequested || _pendingRegistration is null || IsCloudAccountSignedIn)
                        break;
                    await Dispatcher.UIThread.InvokeAsync(() => CheckPendingRegistrationAsync(silent: true));
                }
            }
            catch (OperationCanceledException) { }
        });
    }

    private void StopPendingRegistrationPolling()
    {
        var prev = Interlocked.Exchange(ref _pendingPollCts, null);
        try { prev?.Cancel(); prev?.Dispose(); } catch { }
    }

    [RelayCommand]
    private async Task ExchangeCloudPairCodeAsync()
    {
        if (IsCloudAccountBusy) return;
        var raw = (CloudAuthPairCodeInput ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(raw))
        {
            CloudAccountStatusIsError = true;
            CloudAccountStatusText = "请粘贴新设备配对链接或一次性配对码";
            return;
        }
        await ImportCloudAccountPairingAsync(raw).ConfigureAwait(true);
    }

    public async Task<string> ImportCloudAccountPairingAsync(string? raw)
    {
        var text = (raw ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(text))
            return "未找到有效的配对链接或配对码";

        // 1. 优先识别新版一次性配对码链接 utodo-sync://v1?url=...&pairCode=...
        if (CloudSyncProtocol.TryParsePairCodeUri(text, out var pairUrl, out var pairCode))
        {
            return await RedeemPairCodeCoreAsync(pairUrl, pairCode).ConfigureAwait(true);
        }

        // 2. 支持直接粘贴裸配对码 utp_...（配合当前服务器地址输入框）
        if (text.StartsWith("utp_", StringComparison.OrdinalIgnoreCase) && text.Length >= 16)
        {
            try
            {
                var targetUrl = CloudSyncProtocol.NormalizeServerUrl(CloudAuthServerUrlInput);
                return await RedeemPairCodeCoreAsync(targetUrl, text).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                CloudAccountStatusIsError = true;
                CloudAccountStatusText = ex.Message;
                return ex.Message;
            }
        }

        // 3. 向下兼容旧版静态 Token 配对链接 utodo-sync://v1?url=...&token=...
        if (CloudSyncProtocol.TryParsePairingUri(text, out var legacyUrl, out var legacyToken))
        {
            CloudSyncUrl = legacyUrl;
            CloudAuthServerUrlInput = legacyUrl;
            CloudSyncTokenInput = legacyToken;
            await SaveAndTestCloudSyncAsync().ConfigureAwait(true);
            return CloudSyncStatusText;
        }

        CloudAccountStatusIsError = true;
        CloudAccountStatusText = "未识别为有效的配对链接或配对码（支持 utodo-sync://v1?... 或 utp_...）";
        return CloudAccountStatusText;
    }

    private async Task<string> RedeemPairCodeCoreAsync(string serverUrl, string pairCode)
    {
        if (IsCloudAccountBusy) return "正在处理中，请稍候…";
        IsCloudAccountBusy = true;
        CloudAccountStatusIsError = false;
        CloudAccountStatusText = "正在兑换当前设备专属令牌…";
        try
        {
            var resp = await _cloudAccountClient.ExchangePairCodeAsync(
                serverUrl,
                pairCode,
                AppSettings.Current.CloudSyncDeviceId).ConfigureAwait(true);

            CloudAuthPairCodeInput = string.Empty;
            await AdoptCloudSessionAsync(serverUrl, resp, authType: "session").ConfigureAwait(true);
            CloudAccountStatusIsError = false;
            CloudAccountStatusText = $"设备配对成功（@{resp.UserId} · 设备 {resp.DeviceName}），已接通云同步";
            ShowToast("设备配对成功");
            return CloudAccountStatusText;
        }
        catch (Exception ex)
        {
            CloudAccountStatusIsError = true;
            CloudAccountStatusText = $"配对失败：{ex.Message}";
            return CloudAccountStatusText;
        }
        finally
        {
            IsCloudAccountBusy = false;
        }
    }

    /// <summary>生成安全的一次性新设备配对链接（5 分钟单次有效；若为未认领旧令牌则回落旧配对格式）。</summary>
    public async Task<(string? Uri, string Message, bool IsError)> CreateCloudPairingLinkAsync()
    {
        if (_cloudSyncToken.Length < 32)
            return (null, "请先登录云账号后再生成新设备配对链接", true);

        try
        {
            var serverUrl = CloudSyncProtocol.NormalizeServerUrl(CloudSyncUrl);
            var pair = await _cloudAccountClient.CreatePairCodeAsync(serverUrl, _cloudSyncToken).ConfigureAwait(true);
            if (!string.IsNullOrWhiteSpace(pair.PairCode))
            {
                var uri = CloudSyncProtocol.BuildPairCodeUri(serverUrl, pair.PairCode);
                return (uri, "已复制一次性新设备配对链接（5 分钟内有效，单次使用，不共享本机令牌）", false);
            }
            return (null, "服务端未返回有效配对码", true);
        }
        catch (CloudAuthApiException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            // 未认领密码的旧静态令牌回落旧格式，并提示升级
            var fallback = TryBuildCloudSyncPairingUri(out var err);
            return fallback is not null
                ? (fallback, "已复制旧版静态 Token 配对链接（建议在 Web 控制台设置密码以启用一次性配对码）", false)
                : (null, err, true);
        }
        catch (Exception ex)
        {
            return (null, $"生成配对码失败：{ex.Message}", true);
        }
    }

    private async Task AdoptCloudSessionAsync(string serverUrl, CloudAuthSessionResponse resp, string authType)
    {
        var token = (resp.Token ?? string.Empty).Trim();
        if (token.Length < 32)
            throw new InvalidOperationException("服务端未返回有效的设备令牌");

        ClearPendingRegistrationLocal();

        var s = AppSettings.Current;
        var prevUser = s.CloudAccountUserId;
        var newUser = (resp.UserId ?? string.Empty).Trim();
        if (!string.IsNullOrWhiteSpace(prevUser)
            && !string.IsNullOrWhiteSpace(newUser)
            && !string.Equals(prevUser, newUser, StringComparison.OrdinalIgnoreCase))
        {
            // 切换账号时重置云同步游标与旧头像版本，避免跨账号污染
            await _cloudSyncEngine.ClearLocalStateAsync().ConfigureAwait(true);
            s.CloudAvatarUpdatedAt = 0;
            s.CloudAvatarEtag = string.Empty;
        }

        _cloudSyncToken = token;
        CloudSyncTokenInput = token;
        await _cloudSyncTokenStore.SaveAsync(token).ConfigureAwait(true);

        CloudSyncUrl = serverUrl;
        CloudAuthServerUrlInput = serverUrl;
        s.CloudSyncUrl = serverUrl;
        s.CloudSyncEnabled = true;

        var boundDeviceId = !string.IsNullOrWhiteSpace(resp.DeviceId)
            ? resp.DeviceId!.Trim()
            : resp.Device?.DeviceId?.Trim();
        if (!string.IsNullOrWhiteSpace(boundDeviceId))
        {
            s.CloudSyncDeviceId = boundDeviceId;
            OnPropertyChanged(nameof(CloudSyncDeviceIdText));
        }

        CloudAccountUserId = newUser;
        CloudAccountRole = resp.Role ?? "user";
        CloudAccountAuthType = authType;
        CloudAccountDeviceName = !string.IsNullOrWhiteSpace(resp.DeviceName)
            ? resp.DeviceName!
            : (resp.Device?.DeviceName ?? CloudDeviceIdentity.DetectCurrent().DeviceName);

        s.CloudAccountUserId = CloudAccountUserId;
        s.CloudAccountRole = CloudAccountRole;
        s.CloudAccountAuthType = CloudAccountAuthType;
        s.CloudAccountDeviceName = CloudAccountDeviceName;
        s.Save();

        IsCloudAccountSignedIn = true;

        _suppressCloudSyncHooks = true;
        try
        {
            CloudSyncEnabled = true;
        }
        finally
        {
            _suppressCloudSyncHooks = false;
        }

        // 首次登录时双向衔接头像：云端有则拉取，云端空而本地有则自动上传
        ApplyCustomProfile();
        await SyncCloudAvatarOnSignInAsync(
            serverUrl,
            token,
            resp.HasAvatar,
            resp.AvatarUpdatedAt).ConfigureAwait(true);

        RestartCloudSyncPeriodicTimer();
        RestartCloudSyncRealtimeListener();
        RefreshCloudSyncStatusIndicators();
        NotifyCloudAccountComputed();
        _ = SyncCloudAsync(silent: true);
        _ = InitializeCloudPushAsync();
    }

    private async Task SyncCloudAvatarOnSignInAsync(
        string serverUrl,
        string token,
        bool cloudHasAvatar,
        long cloudAvatarUpdatedAt)
    {
        var s = AppSettings.Current;
        if (cloudHasAvatar)
        {
            await PullCloudAvatarIfNeededAsync(serverUrl, token, cloudAvatarUpdatedAt, force: true).ConfigureAwait(true);
        }
        else if (!string.IsNullOrWhiteSpace(s.CustomAvatarUrl)
                 && File.Exists(s.CustomAvatarUrl)
                 && string.Equals(CloudAccountAuthType, "session", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var raw = await File.ReadAllBytesAsync(s.CustomAvatarUrl).ConfigureAwait(true);
                var (prepared, mime, _) = AvatarImageProcessor.PrepareAvatarBytes(raw);
                var uploaded = await _cloudAccountClient.UploadAvatarAsync(serverUrl, token, prepared, mime).ConfigureAwait(true);
                s.CloudAvatarUpdatedAt = uploaded.AvatarUpdatedAt;
                s.CloudAvatarEtag = uploaded.Etag ?? string.Empty;
                s.Save();
            }
            catch { }
        }
    }

    public async Task RefreshCloudAccountProfileAsync(bool forceAvatarCheck = false)
    {
        if (_cloudSyncToken.Length < 32) return;
        string serverUrl;
        try
        {
            serverUrl = CloudSyncProtocol.NormalizeServerUrl(CloudSyncUrl);
        }
        catch
        {
            return;
        }

        try
        {
            var me = await _cloudAccountClient.GetMeAsync(serverUrl, _cloudSyncToken).ConfigureAwait(true);
            var s = AppSettings.Current;
            CloudAccountUserId = me.UserId ?? CloudAccountUserId;
            CloudAccountRole = me.Role ?? CloudAccountRole;
            CloudAccountAuthType = me.AuthType ?? CloudAccountAuthType;
            if (!string.IsNullOrWhiteSpace(me.Device?.DeviceName))
                CloudAccountDeviceName = me.Device.DeviceName!;
            if (me.Device is { Bound: true } && !string.IsNullOrWhiteSpace(me.Device.DeviceId))
            {
                s.CloudSyncDeviceId = me.Device.DeviceId!.Trim();
                OnPropertyChanged(nameof(CloudSyncDeviceIdText));
            }

            s.CloudAccountUserId = CloudAccountUserId;
            s.CloudAccountRole = CloudAccountRole;
            s.CloudAccountAuthType = CloudAccountAuthType;
            s.CloudAccountDeviceName = CloudAccountDeviceName;
            s.Save();

            IsCloudAccountSignedIn = true;
            ApplyCustomProfile();

            if (me.HasAvatar)
            {
                await PullCloudAvatarIfNeededAsync(serverUrl, _cloudSyncToken, me.AvatarUpdatedAt, force: forceAvatarCheck)
                    .ConfigureAwait(true);
            }
            else if (s.CloudAvatarUpdatedAt > 0 || forceAvatarCheck)
            {
                if (s.CloudAvatarUpdatedAt > 0)
                {
                    ClearLocalAvatarOnly();
                    s.CloudAvatarUpdatedAt = 0;
                    s.CloudAvatarEtag = string.Empty;
                    s.Save();
                }
            }

            NotifyCloudAccountComputed();
            RefreshCloudSyncStatusIndicators();
        }
        catch (CloudAuthApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            CloudAccountStatusIsError = true;
            CloudAccountStatusText = "当前设备会话已被吊销或已失效，请重新登录云账号";
            _cloudSyncLastFailed = true;
            CloudSyncStatusText = CloudAccountStatusText;
            RefreshCloudSyncStatusIndicators();
        }
        catch
        {
            // 离线或短暂网络抖动时保持本地缓存展示
        }
    }

    private async Task PullCloudAvatarIfNeededAsync(string serverUrl, string token, long remoteUpdatedAt, bool force)
    {
        var s = AppSettings.Current;
        var hasLocalFile = !string.IsNullOrWhiteSpace(s.CustomAvatarUrl) && File.Exists(s.CustomAvatarUrl);
        if (!force && hasLocalFile && remoteUpdatedAt > 0 && s.CloudAvatarUpdatedAt == remoteUpdatedAt)
            return;

        var etag = hasLocalFile ? s.CloudAvatarEtag : null;
        var dl = await _cloudAccountClient.DownloadAvatarAsync(serverUrl, token, etag).ConfigureAwait(true);
        if (!dl.Found)
        {
            if (s.CloudAvatarUpdatedAt > 0)
            {
                ClearLocalAvatarOnly();
                s.CloudAvatarUpdatedAt = 0;
                s.CloudAvatarEtag = string.Empty;
                s.Save();
            }
            return;
        }
        if (dl.NotModified && hasLocalFile)
        {
            s.CloudAvatarUpdatedAt = remoteUpdatedAt;
            if (!string.IsNullOrWhiteSpace(dl.Etag)) s.CloudAvatarEtag = dl.Etag!;
            s.Save();
            return;
        }
        if (dl.Bytes is { Length: > 0 })
        {
            var prev = s.CustomAvatarUrl;
            var cachedPath = AvatarImageProcessor.SaveToLocalCache(dl.Bytes, dl.MimeType, prev);
            s.CustomAvatarUrl = cachedPath;
            s.CloudAvatarUpdatedAt = remoteUpdatedAt;
            s.CloudAvatarEtag = dl.Etag ?? string.Empty;
            s.Save();
            ApplyCustomProfile();
        }
    }

    /// <summary>应用从本地/相册选择的新头像（自动压缩、写本地缓存，已登录时同步上传到云端）。</summary>
    public async Task ApplyPickedAvatarAsync(byte[] rawBytes)
    {
        AvatarStatusText = "正在处理头像图片…";
        try
        {
            var (prepared, mime, _) = await Task.Run(() => AvatarImageProcessor.PrepareAvatarBytes(rawBytes))
                .ConfigureAwait(true);

            var s = AppSettings.Current;
            var prev = s.CustomAvatarUrl;
            var localPath = AvatarImageProcessor.SaveToLocalCache(prepared, mime, prev);
            s.CustomAvatarUrl = localPath;
            s.Save();
            ApplyCustomProfile();

            if (!IsCloudAccountSignedIn || _cloudSyncToken.Length < 32)
            {
                AvatarStatusText = $"本地头像已更新（{Math.Max(1, prepared.Length / 1024)} KB）";
                ShowToast("头像已更新");
                return;
            }

            AvatarStatusText = "正在同步头像到云端…";
            var serverUrl = CloudSyncProtocol.NormalizeServerUrl(CloudSyncUrl);
            var uploaded = await _cloudAccountClient.UploadAvatarAsync(serverUrl, _cloudSyncToken, prepared, mime)
                .ConfigureAwait(true);
            s.CloudAvatarUpdatedAt = uploaded.AvatarUpdatedAt;
            s.CloudAvatarEtag = uploaded.Etag ?? string.Empty;
            s.Save();
            AvatarStatusText = $"头像已更新并同步到云端（{Math.Max(1, uploaded.SizeBytes / 1024)} KB）";
            ShowToast("头像已更新并同步到云端");
        }
        catch (Exception ex)
        {
            AvatarStatusText = $"更新头像失败：{ex.Message}";
        }
    }

    /// <summary>清除自定义头像并恢复姓名首字默认头像（已登录时同步清除云端头像）。</summary>
    [RelayCommand]
    private async Task ClearCustomAvatarAsync()
    {
        ClearLocalAvatarOnly();
        var s = AppSettings.Current;
        s.CloudAvatarUpdatedAt = 0;
        s.CloudAvatarEtag = string.Empty;
        s.Save();

        if (!IsCloudAccountSignedIn || _cloudSyncToken.Length < 32)
        {
            AvatarStatusText = "已恢复姓名首字默认头像";
            ShowToast("已恢复默认头像");
            return;
        }

        try
        {
            var serverUrl = CloudSyncProtocol.NormalizeServerUrl(CloudSyncUrl);
            await _cloudAccountClient.DeleteAvatarAsync(serverUrl, _cloudSyncToken).ConfigureAwait(true);
            AvatarStatusText = "已恢复默认头像并同步到云端";
            ShowToast("已恢复默认头像");
        }
        catch (Exception ex)
        {
            AvatarStatusText = $"本地已恢复默认头像，云端清除失败：{ex.Message}";
        }
    }

    private void ClearLocalAvatarOnly()
    {
        var s = AppSettings.Current;
        var prev = s.CustomAvatarUrl;
        s.CustomAvatarUrl = null;
        s.Save();
        ApplyCustomProfile();
        AvatarImageProcessor.CleanupOldCachedFiles(keepPath: null, previousPath: prev);
    }

    /// <summary>退出 UniversityTodos 云账号：吊销本机设备会话、断开云同步，保留本地全部待办与课表数据。</summary>
    [RelayCommand]
    private async Task LogoutCloudAccountAsync()
    {
        if (IsCloudAccountBusy) return;
        IsCloudAccountBusy = true;
        try
        {
            if (_cloudSyncToken.Length >= 32)
            {
                try
                {
                    var serverUrl = CloudSyncProtocol.NormalizeServerUrl(CloudSyncUrl);
                    await _cloudAccountClient.LogoutAsync(serverUrl, _cloudSyncToken).ConfigureAwait(true);
                }
                catch { }
            }

            await DisconnectCloudSyncAsync().ConfigureAwait(true);
            CloudAccountStatusIsError = false;
            CloudAccountStatusText = "已退出云账号（本地待办、课表和个人资料已保留）";
            ShowToast("已退出云账号");
        }
        finally
        {
            IsCloudAccountBusy = false;
        }
    }

    private void ResetCloudAccountSignedOutState()
    {
        StopPendingRegistrationPolling();
        IsCloudAccountSignedIn = false;
        CloudAccountUserId = string.Empty;
        CloudAccountRole = string.Empty;
        CloudAccountAuthType = string.Empty;
        CloudAccountDeviceName = CloudDeviceIdentity.DetectCurrent().DeviceName;

        var s = AppSettings.Current;
        s.CloudAccountUserId = string.Empty;
        s.CloudAccountRole = string.Empty;
        s.CloudAccountAuthType = string.Empty;
        s.CloudAccountDeviceName = string.Empty;
        s.CloudAvatarUpdatedAt = 0;
        s.CloudAvatarEtag = string.Empty;
        s.Save();

        ApplyCustomProfile();
        NotifyCloudAccountComputed();
    }
}
