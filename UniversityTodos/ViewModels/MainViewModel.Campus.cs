using System;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UniversityTodos.Services;

namespace UniversityTodos.ViewModels;

public partial class MainViewModel
{
    private bool _suppressCampusHooks;

    /// <summary>校园预设：<c>general</c>（全国高校通用）或 <c>zcst</c>（珠海科技学院预设）。</summary>
    [ObservableProperty]
    private string _campusProfile = CampusProfiles.General;

    /// <summary>雨课堂站点选择下标：0 长江 / 1 荷塘 / 2 黄河 / 3 标准版 / 4 自定义校域。</summary>
    [ObservableProperty]
    private int _yktEditionIndex;

    /// <summary>自定义雨课堂校域输入框（如 https://xxx.yuketang.cn 或 xxx.yuketang.cn）。</summary>
    [ObservableProperty]
    private string _yktCustomBaseUrlInput = string.Empty;

    /// <summary>雨课堂站点切换提示文本。</summary>
    [ObservableProperty]
    private string _yktConfigStatus = string.Empty;

    /// <summary>本校信息门户网址输入框（通用模式默认留空）。</summary>
    [ObservableProperty]
    private string _schoolOaUrlInput = string.Empty;

    /// <summary>信息门户网址保存反馈。</summary>
    [ObservableProperty]
    private string _schoolOaStatus = string.Empty;

    /// <summary>是否启用学习通模块。</summary>
    [ObservableProperty]
    private bool _enableChaoxing = true;

    /// <summary>是否启用批改网模块。</summary>
    [ObservableProperty]
    private bool _enablePigai = true;

    /// <summary>是否启用教务课表与考试成绩模块。</summary>
    [ObservableProperty]
    private bool _enableJwAcademic = true;

    /// <summary>是否启用宿舍水电费模块（通用模式默认关闭）。</summary>
    [ObservableProperty]
    private bool _enableUtilityModule;

    /// <summary>是否启用珠科专属校内服务（珠科水费与统一认证门户保活）。</summary>
    [ObservableProperty]
    private bool _enableZcstCampusServices;

    public bool IsCampusGeneral => !IsCampusZcst;
    public bool IsCampusZcst => string.Equals(CampusProfile, CampusProfiles.Zcst, StringComparison.OrdinalIgnoreCase);

    public bool IsYktCustomEdition => YktEditionIndex == 4;
    public bool IsYktChangjiang => YktEditionIndex == 0;
    public bool IsYktHetang => YktEditionIndex == 1;
    public bool IsYktHuanghe => YktEditionIndex == 2;
    public bool IsYktStandard => YktEditionIndex == 3;

    public string YktEditionName => YktUrls.GetEditionName(AppSettings.Current.YktBaseUrl);
    public string YktAccountCardTitle => $"雨课堂（{YktEditionName}）";
    public string YktOpenTooltip => $"点击直达{YktEditionName}（支持多开独立窗口）；点右侧箭头展开常用平台快捷入口";
    public string YktAccountOpenTooltip => $"在应用内免登打开{YktEditionName}，共用当前会话不互踢";

    public bool HasSchoolOaUrl => PlatformUrlValidator.TryGetSafeWebUri(AppSettings.Current.SchoolOaUrl, out _);
    public bool ShowPortalQuickLink => HasSchoolOaUrl || EnableZcstCampusServices;
    public string SchoolOaTooltip => HasSchoolOaUrl
        ? $"打开本校信息门户（{AppSettings.Current.SchoolOaUrl}，支持多开独立窗口）"
        : "前往设置配置并打开本校信息门户";

    public bool ShowUtilityNav => EnableUtilityModule;
    public bool ShowWaterService => EnableUtilityModule && EnableZcstCampusServices;
    public bool HasYktConfigStatus => !string.IsNullOrWhiteSpace(YktConfigStatus);
    public bool HasSchoolOaStatus => !string.IsNullOrWhiteSpace(SchoolOaStatus);

    public string UtilitySectionTitle => EnableZcstCampusServices ? "宿舍水电费" : "宿舍电费";
    public string UtilitySectionSubtitle => EnableZcstCampusServices
        ? "实时余额、低电量预警与日 / 月用量趋势"
        : "完美校园宿舍电量余额与低电量预警";

    private void InitCampusFromSettings()
    {
        var s = AppSettings.Current;
        _suppressCampusHooks = true;
        try
        {
            CampusProfile = string.Equals(s.CampusProfile, CampusProfiles.Zcst, StringComparison.OrdinalIgnoreCase)
                ? CampusProfiles.Zcst
                : CampusProfiles.General;
            var normalizedYkt = YktUrls.NormalizeBaseUrl(s.YktBaseUrl);
            YktEditionIndex = MapYktUrlToEditionIndex(normalizedYkt);
            YktCustomBaseUrlInput = YktEditionIndex == 4 ? normalizedYkt : string.Empty;
            SchoolOaUrlInput = s.SchoolOaUrl ?? string.Empty;
            EnableChaoxing = s.EnableChaoxing;
            EnablePigai = s.EnablePigai;
            EnableJwAcademic = s.EnableJwAcademic;
            EnableUtilityModule = s.EnableUtilityModule;
            EnableZcstCampusServices = s.EnableZcstCampusServices;
        }
        finally
        {
            _suppressCampusHooks = false;
        }

        ApplyNavVisibility();
        NotifyCampusComputed();
    }

    internal static int MapYktUrlToEditionIndex(string? baseUrl)
    {
        var norm = YktUrls.NormalizeBaseUrl(baseUrl);
        return norm switch
        {
            YktUrls.ChangjiangBase => 0,
            YktUrls.HetangBase => 1,
            YktUrls.HuangheBase => 2,
            YktUrls.StandardBase => 3,
            _ => 4,
        };
    }

    private void NotifyCampusComputed()
    {
        OnPropertyChanged(nameof(IsCampusGeneral));
        OnPropertyChanged(nameof(IsCampusZcst));
        OnPropertyChanged(nameof(IsYktCustomEdition));
        OnPropertyChanged(nameof(IsYktChangjiang));
        OnPropertyChanged(nameof(IsYktHetang));
        OnPropertyChanged(nameof(IsYktHuanghe));
        OnPropertyChanged(nameof(IsYktStandard));
        OnPropertyChanged(nameof(YktEditionName));
        OnPropertyChanged(nameof(YktAccountCardTitle));
        OnPropertyChanged(nameof(YktOpenTooltip));
        OnPropertyChanged(nameof(YktAccountOpenTooltip));
        OnPropertyChanged(nameof(HasSchoolOaUrl));
        OnPropertyChanged(nameof(ShowPortalQuickLink));
        OnPropertyChanged(nameof(SchoolOaTooltip));
        OnPropertyChanged(nameof(ShowUtilityNav));
        OnPropertyChanged(nameof(ShowWaterService));
        OnPropertyChanged(nameof(HasYktConfigStatus));
        OnPropertyChanged(nameof(HasSchoolOaStatus));
        OnPropertyChanged(nameof(UtilitySectionTitle));
        OnPropertyChanged(nameof(UtilitySectionSubtitle));
        OnPropertyChanged(nameof(SettingsCampusSummary));
    }

    /// <summary>根据模块开关动态刷新侧边栏显示项与「学习平台 / 校园工具」分组小标题。</summary>
    internal void ApplyNavVisibility()
    {
        foreach (var nav in NavItems)
        {
            nav.IsVisible = nav.Key switch
            {
                NavKeyChaoxing => EnableChaoxing,
                NavKeyPigai => EnablePigai,
                "timetable" => EnableJwAcademic,
                "exam-info" => EnableJwAcademic,
                "electricity" => EnableUtilityModule,
                _ => true,
            };
        }

        // 动态把分组标题挂在每组第一个可见项上，避免首个项隐藏后分组标题一起消失。
        AssignGroupHeader([NavKeyYkt, NavKeyChaoxing, NavKeyPigai], "学习平台");
        AssignGroupHeader(["timetable", "exam-info", "electricity"], "校园工具");

        // 若当前打开的页面被用户关闭，自动退回默认任务列表。
        if (!EnableUtilityModule && ElectricityOpen)
            ElectricityOpen = false;
        if (!EnableJwAcademic && (TimetableOpen || ExamInfoOpen))
        {
            TimetableOpen = false;
            ExamInfoOpen = false;
        }
        if (SelectedNav is not null && !SelectedNav.IsVisible)
        {
            SelectedNav = NavItems[0];
            OnNavChanged();
        }
    }

    private void AssignGroupHeader(string[] keys, string header)
    {
        var assigned = false;
        foreach (var key in keys)
        {
            var nav = NavItems.FirstOrDefault(n => n.Key == key);
            if (nav is null) continue;
            if (nav.IsVisible && !assigned)
            {
                nav.GroupHeader = header;
                assigned = true;
            }
            else
            {
                nav.GroupHeader = string.Empty;
            }
        }
    }

    /// <summary>仅在内存调整模块可见性（供 --androidcheck 等无副作用自检使用，不写盘）。</summary>
    internal void SetAuditCampusFlags(bool enableUtility, bool enableZcstCampus)
    {
        _suppressCampusHooks = true;
        try
        {
            EnableUtilityModule = enableUtility;
            EnableZcstCampusServices = enableZcstCampus;
        }
        finally
        {
            _suppressCampusHooks = false;
        }
        ApplyNavVisibility();
        NotifyCampusComputed();
    }

    [RelayCommand]
    public void SelectCampusGeneral() => ApplyCampusProfileSelection(CampusProfiles.General);

    [RelayCommand]
    public void SelectCampusZcst() => ApplyCampusProfileSelection(CampusProfiles.Zcst);

    public void ApplyCampusProfileSelection(string profile)
    {
        var s = AppSettings.Current;
        s.ApplyCampusProfile(profile);
        s.Save();

        if (!s.EnableZcstCampusServices)
            PortalKeepAlive.Stop();

        InitCampusFromSettings();
        SyncOverviewUtilityVisibility();
        SchoolOaStatus = string.Empty;
        YktConfigStatus = IsCampusZcst
            ? "已切换为「珠海科技学院预设」：已自动配置长江雨课堂、门户与校内水电模块。"
            : "已切换为「全国高校通用模式」：雨课堂高校 ID 将自动识别，已隐藏珠科专属服务。";
        OnPropertyChanged(nameof(HasYktConfigStatus));
    }

    partial void OnYktEditionIndexChanged(int value)
    {
        NotifyCampusComputed();
        if (_suppressCampusHooks) return;

        string? presetUrl = value switch
        {
            0 => YktUrls.ChangjiangBase,
            1 => YktUrls.HetangBase,
            2 => YktUrls.HuangheBase,
            3 => YktUrls.StandardBase,
            _ => null,
        };

        if (presetUrl is not null)
        {
            ApplyYktBaseUrl(presetUrl);
        }
        else if (string.IsNullOrWhiteSpace(YktCustomBaseUrlInput))
        {
            YktConfigStatus = "请输入本校雨课堂子域（如 https://xxx.yuketang.cn）后点击「保存站点」";
            OnPropertyChanged(nameof(HasYktConfigStatus));
        }
    }

    [RelayCommand]
    public void SelectYktEditionPreset(string key)
    {
        YktEditionIndex = key switch
        {
            "changjiang" => 0,
            "pro" => 1,
            "huanghe" => 2,
            "www" => 3,
            "custom" => 4,
            _ => 0,
        };
    }

    [RelayCommand]
    public void SaveYktCustomBaseUrl()
    {
        if (!YktUrls.TryNormalizeBaseUrl(YktCustomBaseUrlInput, out var normalized))
        {
            YktConfigStatus = "请输入合法的雨课堂域名（须以 yuketang.cn 结尾，如 https://xxx.yuketang.cn）";
            OnPropertyChanged(nameof(HasYktConfigStatus));
            return;
        }

        YktCustomBaseUrlInput = normalized;
        ApplyYktBaseUrl(normalized);
    }

    private void ApplyYktBaseUrl(string normalized)
    {
        var s = AppSettings.Current;
        var changed = !string.Equals(YktUrls.NormalizeBaseUrl(s.YktBaseUrl), normalized, StringComparison.OrdinalIgnoreCase);
        s.YktBaseUrl = normalized;
        if (changed && !IsCampusZcst)
            s.UniversityId = 0; // 换雨课堂站点时自动重新探测高校 ID
        s.Save();

        var edition = YktUrls.GetEditionName(normalized);
        var hostMismatch = _session is not null
            && !YktUrls.NormalizeBaseUrl(_session.BaseUrl).Equals(normalized, StringComparison.OrdinalIgnoreCase);

        YktConfigStatus = hostMismatch
            ? $"已切换为 {edition}（{normalized}），请重新登录雨课堂以使用新站点会话。"
            : $"当前雨课堂站点：{edition}（{normalized}）";
        NotifyCampusComputed();
    }

    [RelayCommand]
    public void SaveSchoolOaUrl()
    {
        var raw = (SchoolOaUrlInput ?? string.Empty).Trim();
        if (raw.Length == 0)
        {
            AppSettings.Current.SchoolOaUrl = string.Empty;
            AppSettings.Current.Save();
            SchoolOaStatus = "已清除本校信息门户网址（侧栏将隐藏信息门户入口）";
            NotifyCampusComputed();
            return;
        }

        if (!PlatformUrlValidator.TryGetSafeWebUri(raw, out var safeUri))
        {
            SchoolOaStatus = "网址格式无效，请输入完整的 https:// 或 http:// 地址";
            OnPropertyChanged(nameof(HasSchoolOaStatus));
            return;
        }

        AppSettings.Current.SchoolOaUrl = safeUri.AbsoluteUri;
        AppSettings.Current.Save();
        SchoolOaUrlInput = safeUri.AbsoluteUri;
        SchoolOaStatus = "已保存本校信息门户网址";
        NotifyCampusComputed();
    }

    partial void OnEnableChaoxingChanged(bool value)
    {
        if (_suppressCampusHooks) return;
        AppSettings.Current.EnableChaoxing = value;
        AppSettings.Current.Save();
        ApplyNavVisibility();
    }

    partial void OnEnablePigaiChanged(bool value)
    {
        if (_suppressCampusHooks) return;
        AppSettings.Current.EnablePigai = value;
        AppSettings.Current.Save();
        ApplyNavVisibility();
    }

    partial void OnEnableJwAcademicChanged(bool value)
    {
        if (_suppressCampusHooks) return;
        AppSettings.Current.EnableJwAcademic = value;
        AppSettings.Current.Save();
        ApplyNavVisibility();
    }

    partial void OnEnableUtilityModuleChanged(bool value)
    {
        if (_suppressCampusHooks) return;
        AppSettings.Current.EnableUtilityModule = value;
        AppSettings.Current.Save();
        ApplyNavVisibility();
        SyncOverviewUtilityVisibility();
        NotifyCampusComputed();
    }

    partial void OnEnableZcstCampusServicesChanged(bool value)
    {
        if (_suppressCampusHooks) return;
        AppSettings.Current.EnableZcstCampusServices = value;
        if (value && !EnableUtilityModule)
        {
            EnableUtilityModule = true;
            AppSettings.Current.EnableUtilityModule = true;
        }
        AppSettings.Current.Save();
        if (!value) PortalKeepAlive.Stop();
        ApplyNavVisibility();
        SyncOverviewUtilityVisibility();
        NotifyCampusComputed();
    }
}
