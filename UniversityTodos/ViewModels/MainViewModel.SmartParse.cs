using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UniversityTodos.Models;
using UniversityTodos.Services;

namespace UniversityTodos.ViewModels;

public partial class MainViewModel
{
    private readonly AiParserKeyStore _aiParserKeyStore = new();
    private readonly OpenAiMessageParserService _aiMessageParser = new();

    private string? _lastSeenClipboardHash;
    private string? _dismissedClipboardHash;
    private static string? _pendingSmartImportText;

    /// <summary>Android 系统分享 / 划词菜单或桌面快捷方式请求打开「群消息智能识别」时触发。</summary>
    public static event EventHandler<string>? SmartImportRequested;

    /// <summary>向当前应用投递一段需要立即弹出识别框的群消息文本。</summary>
    public static void RequestSmartImportText(string? rawText)
    {
        var clean = (rawText ?? string.Empty).Trim();
        if (clean.Length == 0) return;

        Volatile.Write(ref _pendingSmartImportText, clean);
        if (Avalonia.Application.Current is not null)
        {
            Dispatcher.UIThread.Post(() => SmartImportRequested?.Invoke(null, clean));
        }
    }

    /// <summary>取出并清空待处理的群消息识别文本。</summary>
    public static string? ConsumePendingSmartImportText() =>
        Interlocked.Exchange(ref _pendingSmartImportText, null);

    /// <summary>由 Android MainActivity.OnResume 投递剪贴板纯文本进行轻量检测（仅当开启自动检测时生效）。</summary>
    public static void NotifyClipboardTextForSmartParse(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return;
        if (_activeInstanceForPush is { } weak && weak.TryGetTarget(out var vm))
        {
            Dispatcher.UIThread.Post(() => vm.TryInspectClipboardText(rawText));
        }
    }

    // ==================== 剪贴板自动检测提示条 ====================

    [ObservableProperty]
    private bool _hasClipboardBanner;

    [ObservableProperty]
    private string _clipboardBannerTitle = string.Empty;

    [ObservableProperty]
    private string _clipboardBannerDetail = string.Empty;

    [ObservableProperty]
    private string _clipboardBannerRawText = string.Empty;

    [RelayCommand]
    private void DismissClipboardBanner()
    {
        if (!string.IsNullOrEmpty(ClipboardBannerRawText))
            _dismissedClipboardHash = ComputeShortSha256(ClipboardBannerRawText);
        HasClipboardBanner = false;
        ClipboardBannerTitle = string.Empty;
        ClipboardBannerDetail = string.Empty;
        ClipboardBannerRawText = string.Empty;
    }

    /// <summary>
    /// 供桌面窗口激活 / Android 前台恢复调用：轻量检测剪贴板文本是否像微信群通知。
    /// 同一段文本只提示一次，关闭后绝不反复打扰；零网络消耗（纯本地规则判定）。
    /// </summary>
    public void TryInspectClipboardText(string? rawText)
    {
        if (!SmartParseAutoDetectClipboard) return;
        var clean = (rawText ?? string.Empty).Trim();
        if (clean.Length < 6 || clean.Length > 3000) return;

        var hash = ComputeShortSha256(clean);
        if (string.Equals(hash, _lastSeenClipboardHash, StringComparison.Ordinal)
            || string.Equals(hash, _dismissedClipboardHash, StringComparison.Ordinal))
        {
            return;
        }
        _lastSeenClipboardHash = hash;

        var ctx = BuildSmartParseContext(includePersonalContext: false);
        if (!LocalMessageParser.LooksLikeActionableMessage(clean, ctx))
            return;

        var parsed = LocalMessageParser.Parse(clean, ctx);
        if (parsed.Items.Count == 0)
            return;

        var first = parsed.Items[0];
        var parts = new List<string>();
        if (first.DueAt is { } due)
        {
            parts.Add(first.EndAt is { } end
                ? $"{due:MM-dd HH:mm}–{end:HH:mm}"
                : due.ToString("MM-dd HH:mm"));
        }
        if (!string.IsNullOrWhiteSpace(first.Location))
            parts.Add(first.Location);

        ClipboardBannerTitle = parsed.Items.Count > 1
            ? $"检测到群通知（{parsed.Items.Count} 项待办）：{first.Title}"
            : $"检测到群通知：{first.Title}";
        ClipboardBannerDetail = parts.Count > 0
            ? string.Join(" · ", parts)
            : "点击「识别并导入」快速预填待办";
        ClipboardBannerRawText = clean;
        HasClipboardBanner = true;
    }

    // ==================== 设置页配置项 ====================

    [ObservableProperty]
    private bool _smartParseAutoDetectClipboard = true;

    [ObservableProperty]
    private bool _smartParseUseAi;

    [ObservableProperty]
    private string _aiParserProvider = OpenAiMessageParserService.ProviderDeepSeek;

    [ObservableProperty]
    private string _aiParserBaseUrl = "https://api.deepseek.com/v1";

    [ObservableProperty]
    private string _aiParserModel = "deepseek-chat";

    [ObservableProperty]
    private string _aiParserApiKeyInput = string.Empty;

    [ObservableProperty]
    private string _aiParserPersonalContext = string.Empty;

    [ObservableProperty]
    private bool _hasSavedAiParserKey;

    [ObservableProperty]
    private bool _isAiParserTesting;

    [ObservableProperty]
    private string _aiParserStatusText = string.Empty;

    [ObservableProperty]
    private bool _aiParserStatusIsError;

    public bool IsAiProviderDeepSeek => string.Equals(AiParserProvider, OpenAiMessageParserService.ProviderDeepSeek, StringComparison.OrdinalIgnoreCase);
    public bool IsAiProviderQwen => string.Equals(AiParserProvider, OpenAiMessageParserService.ProviderQwen, StringComparison.OrdinalIgnoreCase);
    public bool IsAiProviderSiliconFlow => string.Equals(AiParserProvider, OpenAiMessageParserService.ProviderSiliconFlow, StringComparison.OrdinalIgnoreCase);
    public bool IsAiProviderOpenAi => string.Equals(AiParserProvider, OpenAiMessageParserService.ProviderOpenAi, StringComparison.OrdinalIgnoreCase);
    public bool IsAiProviderCustom => string.Equals(AiParserProvider, OpenAiMessageParserService.ProviderCustom, StringComparison.OrdinalIgnoreCase);

    public bool CanUseAiParser =>
        SmartParseUseAi
        && !string.IsNullOrWhiteSpace(AiParserBaseUrl)
        && !string.IsNullOrWhiteSpace(AiParserModel)
        && (HasSavedAiParserKey || !string.IsNullOrWhiteSpace(AiParserApiKeyInput));

    public string AiParserKeyBadgeText => HasSavedAiParserKey
        ? "已在本机加密保存 API Key（仅存本机，不参与云同步）"
        : "未配置 API Key（内置离线神经引擎始终免费可用）";

    public bool HasAiParserPersonalContext => !string.IsNullOrWhiteSpace(AiParserPersonalContext);

    public string AiParserPersonalContextCountText =>
        $"{AppSettings.NormalizeAiParserPersonalContext(AiParserPersonalContext).Length} / {AppSettings.MaxAiParserPersonalContextLength}";

    public string SettingsSmartParseSummary
    {
        get
        {
            var auto = SmartParseAutoDetectClipboard ? "剪贴板自动检测开" : "手动粘贴/分享识别";
            if (SmartParseUseAi && HasSavedAiParserKey)
            {
                var preset = OpenAiMessageParserService.FindPreset(AiParserProvider);
                var name = preset is not null && preset.Id != OpenAiMessageParserService.ProviderCustom
                    ? preset.DisplayName
                    : (string.IsNullOrWhiteSpace(AiParserModel) ? "自定义 AI" : AiParserModel);
                return $"离线神经引擎 + {name} · {auto}";
            }
            return $"内置离线神经引擎 · {auto}";
        }
    }

    private bool _initializingSmartParse;

    private void InitializeSmartParseSettings()
    {
        _initializingSmartParse = true;
        try
        {
            var s = AppSettings.Current;
            SmartParseAutoDetectClipboard = s.SmartParseAutoDetectClipboard;
            SmartParseUseAi = s.SmartParseUseAi;
            AiParserProvider = string.IsNullOrWhiteSpace(s.AiParserProvider)
                ? OpenAiMessageParserService.ProviderDeepSeek
                : s.AiParserProvider;
            AiParserBaseUrl = string.IsNullOrWhiteSpace(s.AiParserBaseUrl)
                ? "https://api.deepseek.com/v1"
                : s.AiParserBaseUrl;
            AiParserModel = string.IsNullOrWhiteSpace(s.AiParserModel)
                ? "deepseek-chat"
                : s.AiParserModel;
            AiParserPersonalContext = AppSettings.NormalizeAiParserPersonalContext(s.AiParserPersonalContext);
            HasSavedAiParserKey = _aiParserKeyStore.HasSavedKey;
        }
        finally
        {
            _initializingSmartParse = false;
        }
    }

    partial void OnSmartParseAutoDetectClipboardChanged(bool value)
    {
        if (_initializingSmartParse) return;
        AppSettings.Current.SmartParseAutoDetectClipboard = value;
        AppSettings.Current.Save();
        if (!value)
            HasClipboardBanner = false;
        OnPropertyChanged(nameof(SettingsSmartParseSummary));
    }

    partial void OnSmartParseUseAiChanged(bool value)
    {
        if (_initializingSmartParse) return;
        AppSettings.Current.SmartParseUseAi = value;
        AppSettings.Current.Save();
        OnPropertyChanged(nameof(CanUseAiParser));
        OnPropertyChanged(nameof(SettingsSmartParseSummary));
    }

    partial void OnAiParserProviderChanged(string value)
    {
        OnPropertyChanged(nameof(IsAiProviderDeepSeek));
        OnPropertyChanged(nameof(IsAiProviderQwen));
        OnPropertyChanged(nameof(IsAiProviderSiliconFlow));
        OnPropertyChanged(nameof(IsAiProviderOpenAi));
        OnPropertyChanged(nameof(IsAiProviderCustom));
        OnPropertyChanged(nameof(SettingsSmartParseSummary));
    }

    partial void OnAiParserBaseUrlChanged(string value) => OnPropertyChanged(nameof(CanUseAiParser));
    partial void OnAiParserModelChanged(string value)
    {
        OnPropertyChanged(nameof(CanUseAiParser));
        OnPropertyChanged(nameof(SettingsSmartParseSummary));
    }
    partial void OnAiParserApiKeyInputChanged(string value) => OnPropertyChanged(nameof(CanUseAiParser));
    partial void OnAiParserPersonalContextChanged(string value)
    {
        OnPropertyChanged(nameof(HasAiParserPersonalContext));
        OnPropertyChanged(nameof(AiParserPersonalContextCountText));
    }
    partial void OnHasSavedAiParserKeyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanUseAiParser));
        OnPropertyChanged(nameof(AiParserKeyBadgeText));
        OnPropertyChanged(nameof(SettingsSmartParseSummary));
    }

    [RelayCommand]
    private void SelectAiParserProvider(string? providerId)
    {
        var id = string.IsNullOrWhiteSpace(providerId)
            ? OpenAiMessageParserService.ProviderDeepSeek
            : providerId.Trim().ToLowerInvariant();
        AiParserProvider = id;

        if (OpenAiMessageParserService.FindPreset(id) is { } preset
            && preset.Id != OpenAiMessageParserService.ProviderCustom)
        {
            AiParserBaseUrl = preset.BaseUrl;
            AiParserModel = preset.DefaultModel;
        }

        AppSettings.Current.AiParserProvider = AiParserProvider;
        AppSettings.Current.AiParserBaseUrl = AiParserBaseUrl.Trim();
        AppSettings.Current.AiParserModel = AiParserModel.Trim();
        AppSettings.Current.Save();
    }

    [RelayCommand]
    private async Task SaveAiParserSettingsAsync()
    {
        var baseUrl = (AiParserBaseUrl ?? string.Empty).Trim();
        var model = (AiParserModel ?? string.Empty).Trim();
        var keyInput = (AiParserApiKeyInput ?? string.Empty).Trim();
        var personalContext = AppSettings.NormalizeAiParserPersonalContext(AiParserPersonalContext);

        if (!string.IsNullOrEmpty(baseUrl))
        {
            try
            {
                _ = OpenAiMessageParserService.NormalizeChatCompletionsEndpoint(baseUrl);
            }
            catch (ArgumentException ex)
            {
                AiParserStatusIsError = true;
                AiParserStatusText = ex.Message;
                return;
            }
        }

        AiParserBaseUrl = baseUrl;
        AiParserModel = model;
        AiParserPersonalContext = personalContext;

        AppSettings.Current.AiParserProvider = AiParserProvider;
        AppSettings.Current.AiParserBaseUrl = baseUrl;
        AppSettings.Current.AiParserModel = model;
        AppSettings.Current.AiParserPersonalContext = personalContext;

        try
        {
            if (keyInput.Length > 0)
            {
                await _aiParserKeyStore.SaveAsync(keyInput).ConfigureAwait(true);
                AiParserApiKeyInput = string.Empty;
                HasSavedAiParserKey = true;
                if (!SmartParseUseAi && baseUrl.Length > 0 && model.Length > 0)
                    SmartParseUseAi = true;
            }

            // 无论本次是否输入了新 API Key，均统一落盘 provider / baseUrl / model / personalContext，
            // 防止首次填写自定义地址、模型与 Key 点保存后只存了 Key、重启回退旧配置（Issue #4）。
            AppSettings.Current.Save();

            AiParserStatusIsError = false;
            AiParserStatusText = HasSavedAiParserKey
                ? "AI 解析配置已保存（API Key 已本地加密存储）"
                : "接口与模型配置已保存（未填 API Key，当前仅使用本地规则）";
            ShowToast("群消息识别配置已保存");
        }
        catch (Exception ex)
        {
            AiParserStatusIsError = true;
            AiParserStatusText = $"保存失败：{ex.Message}";
        }
    }

    [RelayCommand]
    private async Task TestAiParserConnectionAsync()
    {
        if (IsAiParserTesting) return;
        IsAiParserTesting = true;
        AiParserStatusIsError = false;
        AiParserStatusText = "正在测试 API 连接…";
        try
        {
            var baseUrl = (AiParserBaseUrl ?? string.Empty).Trim();
            var model = (AiParserModel ?? string.Empty).Trim();
            var key = !string.IsNullOrWhiteSpace(AiParserApiKeyInput)
                ? AiParserApiKeyInput.Trim()
                : await _aiParserKeyStore.LoadAsync().ConfigureAwait(true);

            var res = await _aiMessageParser.TestConnectionAsync(baseUrl, model, key ?? string.Empty).ConfigureAwait(true);
            AiParserStatusIsError = !res.Ok;
            AiParserStatusText = res.Message;

            if (res.Ok && !string.IsNullOrWhiteSpace(AiParserApiKeyInput))
            {
                await SaveAiParserSettingsAsync().ConfigureAwait(true);
                AiParserStatusIsError = false;
                AiParserStatusText = res.Message;
            }
        }
        catch (Exception ex)
        {
            AiParserStatusIsError = true;
            AiParserStatusText = $"连接测试异常：{ex.Message}";
        }
        finally
        {
            IsAiParserTesting = false;
        }
    }

    [RelayCommand]
    private async Task ClearAiParserKeyAsync()
    {
        await _aiParserKeyStore.ClearAsync().ConfigureAwait(true);
        AiParserApiKeyInput = string.Empty;
        HasSavedAiParserKey = false;
        SmartParseUseAi = false;
        AiParserStatusIsError = false;
        AiParserStatusText = "已清除本地保存的 API Key（本地规则引擎不受影响）";
        ShowToast("已清除 AI API Key");
    }

    [RelayCommand]
    private void ClearAiParserPersonalContext()
    {
        AiParserPersonalContext = string.Empty;
        AppSettings.Current.AiParserPersonalContext = string.Empty;
        AppSettings.Current.Save();
        AiParserStatusIsError = false;
        AiParserStatusText = "已清空个人情景描述（API Key 与接口配置保留）";
        ShowToast("已清空个人情景描述");
    }

    // ==================== 解析与批量导入 ====================

    public SmartParseContext BuildSmartParseContext(bool includePersonalContext = true)
    {
        DateOnly? termStart = null;
        var rawStart = AppSettings.Current.TermStartDate;
        if (!string.IsNullOrWhiteSpace(rawStart)
            && DateOnly.TryParseExact(rawStart.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDate))
        {
            termStart = parsedDate;
        }

        var courses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_scheduleFile?.Items is { Count: > 0 } schedItems)
        {
            foreach (var c in schedItems)
            {
                var name = (c.Name ?? string.Empty).Trim();
                if (name.Length >= 2) courses.Add(name);
            }
        }

        var personalContext = includePersonalContext
            ? AppSettings.NormalizeAiParserPersonalContext(AppSettings.Current.AiParserPersonalContext)
            : string.Empty;

        return new SmartParseContext
        {
            ReferenceNow = DateTimeOffset.Now,
            TermStartDate = termStart,
            Periods = _scheduleFile?.Periods,
            KnownCourses = courses.Take(40).ToList(),
            PersonalContext = personalContext.Length > 0 ? personalContext : null,
        };
    }

    public SmartParseResult ParseSmartMessageLocal(string rawText) =>
        LocalMessageParser.Parse(rawText, BuildSmartParseContext(includePersonalContext: false));

    public async Task<SmartParseResult> ParseSmartMessageAsync(
        string rawText,
        bool preferAi,
        CancellationToken ct = default)
    {
        var ctx = BuildSmartParseContext(includePersonalContext: preferAi);
        if (!preferAi)
            return LocalMessageParser.Parse(rawText, ctx);

        var key = !string.IsNullOrWhiteSpace(AiParserApiKeyInput)
            ? AiParserApiKeyInput.Trim()
            : await _aiParserKeyStore.LoadAsync(ct).ConfigureAwait(true);

        return await _aiMessageParser.ParseHybridAsync(
            rawText,
            ctx,
            preferAi: true,
            baseUrl: AiParserBaseUrl,
            model: AiParserModel,
            apiKey: key,
            ct: ct).ConfigureAwait(true);
    }

    public sealed record SmartImportEntry(
        ManualTodoDraft Draft,
        bool SaveAsManualExam);

    /// <summary>批量导入用户确认后的识别条目（支持普通自建待办与手动考试分流）。</summary>
    public async Task<int> ImportSmartParsedEntriesAsync(IReadOnlyList<SmartImportEntry> entries)
    {
        if (entries is not { Count: > 0 }) return 0;

        var importedTodos = 0;
        var importedExams = 0;

        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry.Draft.Title)) continue;

            if (entry.SaveAsManualExam && entry.Draft.DueAt is { } start)
            {
                var end = entry.Draft.EndAt is { } e && e > start ? e : start.AddHours(2);
                var (ok, _) = await ExamInfo.AddManualExamAsync(
                    courseName: entry.Draft.Title,
                    dateText: start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    startClock: start.ToString("HH:mm", CultureInfo.InvariantCulture),
                    endClock: end.ToString("HH:mm", CultureInfo.InvariantCulture),
                    location: entry.Draft.Location,
                    seatNumber: null,
                    remark: entry.Draft.Note).ConfigureAwait(true);
                if (ok)
                {
                    importedExams++;
                    continue;
                }
            }

            var id = await AddManualTodoAsync(entry.Draft).ConfigureAwait(true);
            if (id is not null) importedTodos++;
        }

        var total = importedTodos + importedExams;
        if (total > 0)
        {
            DismissClipboardBanner();
            if (importedExams > 0 && importedTodos > 0)
                ShowToast($"已导入 {importedTodos} 项待办、{importedExams} 场考试");
            else if (importedExams > 0)
                ShowToast($"已导入 {importedExams} 场手动考试（已同步至待办）");
            else
                ShowToast(importedTodos == 1 ? "已识别并添加待办" : $"已批量导入 {importedTodos} 项待办");
        }

        return total;
    }

    private static string ComputeShortSha256(string text)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(bytes, 0, 8);
    }
}
