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
            "把作业、课表、考试、成绩与课堂课件收进一个轻巧界面，全国高校通用。",
            [
                new("\uF0AE", "多平台作业与公告聚合", "统一同步雨课堂、学习通、批改网待办，也支持随时自建事项与课前/截止提醒。"),
                new("\uF51B", "全国高校课表、考试与成绩", "内置 474 所高校索引与六大教务解析，适配规则支持独立热更新，免重装软件。"),
                new("\uF023", "本机加密与可控同步", "全部平台会话与账密仅在本机加密存储，支持完整备份与可选自建云同步。"),
            ]),
        new(
            "\uF19C",
            "快速配置你的校园环境",
            "选好雨课堂站点与需要的功能模块即可立刻生效，随时可在「设置 → 通用」调整。",
            []),
        new(
            "\uF2BD",
            "登录学习平台与获取历史课件",
            "在「设置 → 账号」登录一次，后续自动后台同步并支持应用内免登打开。",
            [
                new("\uF029", "雨课堂 · 自动识别高校与学期", "扫码或跨端共享会话即可同步作业公告；支持电脑与手机共用登录态不互踢。"),
                new("\uF02D", "雨课堂历史课堂 PPT 一键导出", "侧栏「课堂课件」可预览历次上课 PPT 与独立课件，并单份或批量合成 PPTX / PDF。"),
                new("\uF304", "学习通 & 批改网静默续期", "支持加密账密直登，自动汇总学习通网课任务点、作业、考试与批改网作文。"),
            ],
            "立即去绑定账号"),
        new(
            "\uF073",
            "导入课表、考试成绩与申请适配",
            "支持全国高校索引导入与手动补录，遇到未收录或无法解析的页面可一键反馈。",
            [
                new("\uF19C", "474 所高校索引 + 网址兜底", "搜索本校直接进入教务页抓取课表/考试/成绩，也可自填教务网址或导入 WakeUp / ICS。"),
                new("\uF059", "无法解析？一键脱敏申请适配", "本地自动隐藏学号、姓名、身份证、成绩与会话凭据，预览确认后直传适配后台。"),
                new("\uF019", "适配资源独立热更新", "在「设置 → 关于」或教务导入页点更新资源，新高校与解析规则秒级生效。"),
            ],
            "去导入高校课表"),
        new(
            "\uF0C2",
            "效率技巧、多端云同步与随时重看",
            "几个顺手功能，让查课、做作业和跨设备切换更省心。",
            [
                new("\uF002", "Ctrl+K 全站秒搜 & 平台免登多开", "任意页面可秒搜待办与课程；侧栏底部可独立多开雨课堂、学习通、批改网与教务窗口。"),
                new("\uF0EE", "可选三端云同步与桌面小组件", "连接自建服务端即可在 Windows / Android / 鸿蒙同步待办与作息；桌面端支持悬浮小组件。"),
                new("\uF009", "可自定义「我的一天」与随时重看", "自由编排顶部概览与倒计时卡片；随时可在顶栏帮助图标或「设置 → 关于」重看向导。"),
            ],
            "前往云同步与更新"),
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
