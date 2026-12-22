using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UniversityTodos.Services;

namespace UniversityTodos.ViewModels;

public partial class MainViewModel
{
    [ObservableProperty]
    private bool _isCheckingAcademicRules;

    [ObservableProperty]
    private string _academicRulesVersionSummary = AcademicRulesService.BuildStatusSummary();

    [ObservableProperty]
    private string _academicRulesStatus = string.Empty;

    public bool HasHotAcademicRules => AcademicRulesService.CurrentPack.IsHotLoaded;

    private void NotifyAcademicRulesChanged()
    {
        AcademicRulesVersionSummary = AcademicRulesService.BuildStatusSummary();
        OnPropertyChanged(nameof(HasHotAcademicRules));
    }

    /// <summary>
    /// 独立检查并热更新「课表 / 考试 / 成绩」教务适配资源包（不依赖程序本体发版，秒级热生效）。
    /// </summary>
    [RelayCommand]
    private async Task CheckAcademicRulesUpdateAsync()
    {
        if (IsCheckingAcademicRules) return;
        IsCheckingAcademicRules = true;
        AcademicRulesStatus = "正在检查最新教务适配资源（课表 / 考试 / 成绩）…";
        try
        {
            var result = await AcademicRulesService.CheckAndApplyUpdateAsync().ConfigureAwait(true);
            AcademicRulesStatus = result.Message;
            NotifyAcademicRulesChanged();

            if (result.Success && result.Updated)
            {
                ReloadSchoolIndexFromLocal();
                ShowToast($"教务适配资源已更新至 {result.CurrentVersion}");
            }
            else if (result.Success)
            {
                ShowToast("教务适配资源已是最新");
            }
        }
        catch (Exception ex)
        {
            AcademicRulesStatus = $"适配资源检查失败：{ex.Message}";
        }
        finally
        {
            IsCheckingAcademicRules = false;
        }
    }

    /// <summary>清除本地热更新缓存，恢复为软件内置基线适配规则。</summary>
    [RelayCommand]
    private void ResetAcademicRules()
    {
        AcademicRulesService.ResetToBuiltIn();
        NotifyAcademicRulesChanged();
        ReloadSchoolIndexFromLocal();
        AcademicRulesStatus = "已恢复为软件内置适配基线。";
        ShowToast("已恢复内置适配规则");
    }
}
