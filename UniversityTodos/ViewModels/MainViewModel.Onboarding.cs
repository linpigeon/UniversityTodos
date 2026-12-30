using System;
using System.Collections.Generic;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UniversityTodos.Services;

namespace UniversityTodos.ViewModels;

public sealed record OnboardingHighlight(string Glyph, string Title, string Description);

public sealed partial class MainViewModel
{
    public const int OnboardingTotalSteps = 5;

    private sealed record OnboardingStepDef(
        string Glyph,
        string Title,
        string Subtitle,
        IReadOnlyList<OnboardingHighlight> Highlights,
        string? ActionLabel = null);

    private static readonly OnboardingStepDef[] OnboardingSteps =
    [
        new(
            "\uF19D",
            "欢迎使用大学事项综合待办",
            "把作业、公告附件、课表、月历与考试成绩收进一个通透轻巧的界面，全国高校通用。",
            [
                new("\uF0AE", "多平台作业、公告与附件一站聚合", "自动同步雨课堂、学习通、批改网待办；公告正文与附件可直接下载打开，历史已完成按天自动归档保持列表秒开。"),
                new("\uF073", "课表、月历与考试成绩全打通", "内置 474 所高校教务适配，导入的考试自动生成待办并在「计划内 → 月历」中同屏展示，成绩按学期自动算绩点。"),
                new("\uF0EA", "微信群通知智能识别", "内置离线端侧神经引擎，复制群消息后秒级提取时间、地点与事项；也可按需接入自定义 AI 接口做深度提炼。"),
            ]),
        new(
            "\uF19C",
            "快速配置你的校园环境",
            "选好雨课堂站点与常用模块即可立刻生效，通用模式已支持全国正方教务；随时可在「设置 → 通用」微调。",
            []),
        new(
            "\uF2BD",
            "登录学习平台、看课件与下附件",
            "在「设置 → 账号」登录一次，后续自动后台同步，所有登录态与凭据均仅在本机加密保存。",
            [
                new("\uF029", "雨课堂 · 跨端共用不互踢", "扫码登录自动识别高校与学期；支持复制会话到另一台设备导入，电脑与手机共用同一登录态。"),
                new("\uF02D", "历史课堂 PPT 与公告附件直取", "侧栏「课堂课件」可预览并导出 PPTX / PDF；点开雨课堂或学习通公告即可直接下载并用系统应用打开附件。"),
                new("\uF304", "学习通 & 批改网自动同步续期", "汇总学习通网课任务点、作业、考试、分组讨论与批改网作文，支持应用内免登直达。"),
            ],
            "立即去绑定账号"),
        new(
            "\uF51B",
            "导入课表、考试成绩与申请适配",
            "支持全国高校教务直取、手动编辑与 CSV 导入；未收录或解析异常可一键脱敏反馈。",
            [
                new("\uF19C", "474 所高校索引 + 自定义网址兜底", "搜索本校进入教务页一键抓取课表、考试与成绩，也支持自定义教务网址、手动编辑或 CSV 导入。"),
                new("\uF017", "多套作息自动匹配与开考提醒", "支持按教学周/校区自动切换作息表；抓取的考试会自动同步进待办，带考场座号与开考提醒。"),
                new("\uF019", "脱敏反馈 & 适配规则独立热更新", "反馈前本地自动隐藏学号、姓名与成绩；在「设置 → 关于」点更新资源即可秒级生效新规则，免重装软件。"),
            ],
            "去导入高校课表"),
        new(
            "\uF0C2",
            "顺手技巧、云同步与外观定制",
            "掌握这几个小技巧，日常查课、记事和跨设备切换会省心很多。",
            [
                new("\uF002", "秒搜、月历视图与右下角「+」入口", "按 Ctrl+K 全站秒搜（含已归档历史）；「计划内」可切换月历视图并双击日期建待办；点右下角「+」新建待办或识别群消息。"),
                new("\uF0EE", "可选云同步、实时推送与小组件", "连接自建服务端即可同步待办、课表作息与软件配置；支持 SSE / 外部推送通道与桌面小组件。"),
                new("\uF53F", "半透明玻璃外观 & 随时重看向导", "支持自定义壁纸与背景透明度（同步作用于待办、月历、课表、考试与水电）；随时可在顶栏帮助图标或「设置 → 关于」重看本向导。"),
            ],
            "前往设置与更新"),
    ];

    /// <summary>新手向导浮层是否打开。</summary>
    [ObservableProperty]
    private bool _onboardingOpen;

    /// <summary>当前向导步骤索引（0..4）。</summary>
    [ObservableProperty]
    private int _onboardingStepIndex;

    private OnboardingStepDef CurrentOnboardingStep =>
        OnboardingSteps[Math.Clamp(OnboardingStepIndex, 0, OnboardingSteps.Length - 1)];

    public string OnboardingStepCounter => $"步骤 {OnboardingStepIndex + 1} / {OnboardingTotalSteps}";
    public double OnboardingProgressPercent => (OnboardingStepIndex + 1) * 100.0 / OnboardingTotalSteps;
    public string OnboardingIconGlyph => CurrentOnboardingStep.Glyph;
    public string OnboardingTitle => CurrentOnboardingStep.Title;
    public string OnboardingSubtitle => CurrentOnboardingStep.Subtitle;
    public IReadOnlyList<OnboardingHighlight> OnboardingHighlights => CurrentOnboardingStep.Highlights;
    public string? OnboardingActionLabel => CurrentOnboardingStep.ActionLabel;
    public bool HasOnboardingAction => !string.IsNullOrWhiteSpace(CurrentOnboardingStep.ActionLabel);
    public bool CanOnboardingBack => OnboardingStepIndex > 0;
    public bool IsOnboardingLastStep => OnboardingStepIndex >= OnboardingTotalSteps - 1;
    public string OnboardingNextButtonText => IsOnboardingLastStep ? "开始使用" : "下一步";

    public bool OnboardingStep0Active => OnboardingStepIndex == 0;
    public bool OnboardingStep1Active => OnboardingStepIndex == 1;
    public bool OnboardingStep2Active => OnboardingStepIndex == 2;
    public bool OnboardingStep3Active => OnboardingStepIndex == 3;
    public bool OnboardingStep4Active => OnboardingStepIndex == 4;
    public double OnboardingBar0Opacity => OnboardingStepIndex >= 0 ? 1.0 : 0.22;
    public double OnboardingBar1Opacity => OnboardingStepIndex >= 1 ? 1.0 : 0.22;
    public double OnboardingBar2Opacity => OnboardingStepIndex >= 2 ? 1.0 : 0.22;
    public double OnboardingBar3Opacity => OnboardingStepIndex >= 3 ? 1.0 : 0.22;
    public double OnboardingBar4Opacity => OnboardingStepIndex >= 4 ? 1.0 : 0.22;
    public bool IsOnboardingCampusSetupStep => OnboardingStepIndex == 1;
    public bool ShowOnboardingHighlights => !IsOnboardingCampusSetupStep;

    partial void OnOnboardingStepIndexChanged(int value)
    {
        var clamped = Math.Clamp(value, 0, OnboardingTotalSteps - 1);
        if (clamped != value)
        {
            OnboardingStepIndex = clamped;
            return;
        }
        NotifyOnboardingStepProperties();
    }

    private void NotifyOnboardingStepProperties()
    {
        OnPropertyChanged(nameof(OnboardingStepCounter));
        OnPropertyChanged(nameof(OnboardingProgressPercent));
        OnPropertyChanged(nameof(OnboardingIconGlyph));
        OnPropertyChanged(nameof(OnboardingTitle));
        OnPropertyChanged(nameof(OnboardingSubtitle));
        OnPropertyChanged(nameof(OnboardingHighlights));
        OnPropertyChanged(nameof(OnboardingActionLabel));
        OnPropertyChanged(nameof(HasOnboardingAction));
        OnPropertyChanged(nameof(CanOnboardingBack));
        OnPropertyChanged(nameof(IsOnboardingLastStep));
        OnPropertyChanged(nameof(OnboardingNextButtonText));
        OnPropertyChanged(nameof(OnboardingStep0Active));
        OnPropertyChanged(nameof(OnboardingStep1Active));
        OnPropertyChanged(nameof(OnboardingStep2Active));
        OnPropertyChanged(nameof(OnboardingStep3Active));
        OnPropertyChanged(nameof(OnboardingStep4Active));
        OnPropertyChanged(nameof(OnboardingBar0Opacity));
        OnPropertyChanged(nameof(OnboardingBar1Opacity));
        OnPropertyChanged(nameof(OnboardingBar2Opacity));
        OnPropertyChanged(nameof(OnboardingBar3Opacity));
        OnPropertyChanged(nameof(OnboardingBar4Opacity));
        OnPropertyChanged(nameof(IsOnboardingCampusSetupStep));
        OnPropertyChanged(nameof(ShowOnboardingHighlights));
    }

    /// <summary>首次启动时自动弹出新手向导（自检与强制登录模式跳过）。</summary>
    internal void MaybeOpenFirstRunOnboarding()
    {
        if (App.DeferInitialLoad || App.ForceLoginPage) return;
        if (AppSettings.Current.OnboardingCompleted) return;
        OnboardingStepIndex = 0;
        OnboardingOpen = true;
    }

    /// <summary>手动打开新手向导（顶部栏帮助按钮 / 设置 → 关于）。</summary>
    [RelayCommand]
    public void OpenOnboarding()
    {
        DrawerOpen = false;
        OnboardingStepIndex = 0;
        OnboardingOpen = true;
    }

    /// <summary>关闭新手向导并标记为已完成，后续启动不再自动弹出。</summary>
    [RelayCommand]
    public void CloseOnboarding()
    {
        OnboardingOpen = false;
        MarkOnboardingCompleted();
    }

    [RelayCommand]
    public void OnboardingNext()
    {
        if (IsOnboardingLastStep)
        {
            CloseOnboarding();
            return;
        }
        OnboardingStepIndex++;
    }

    [RelayCommand]
    public void OnboardingPrevious()
    {
        if (OnboardingStepIndex > 0)
            OnboardingStepIndex--;
    }

    public void OnboardingGoToStep(int index)
    {
        OnboardingStepIndex = Math.Clamp(index, 0, OnboardingTotalSteps - 1);
    }

    /// <summary>执行当前引导页的「一键直达」操作并关闭向导。</summary>
    [RelayCommand]
    public void OnboardingPrimaryAction()
    {
        var step = OnboardingStepIndex;
        CloseOnboarding();
        switch (step)
        {
            case 2:
                OpenAccountSettings();
                break;
            case 3:
                OpenJwImport();
                break;
            case 4:
                OpenSettings();
                ShowSettingsTab(3);
                break;
        }
    }

    private static void MarkOnboardingCompleted()
    {
        if (AppSettings.Current.OnboardingCompleted) return;
        AppSettings.Current.OnboardingCompleted = true;
        try
        {
            AppSettings.Current.Save();
        }
        catch
        {
            // 只读数据目录或测试沙箱下忽略写盘失败。
        }
    }
}
