using System;
using System.Collections.Generic;
using System.Linq;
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
            "把校园里的作业、课程、考试与个人待办收拢在一个轻巧的界面里。",
            [
                new("\uF0AE", "多平台作业自动聚合", "统一拉取长江雨课堂、学习通、批改网的待交作业与课程公告，也支持随时自建待办。"),
                new("\uF0F3", "精准截止与课前提醒", "支持临近截止提醒、每日逾期汇总、上课前提醒，并可通过云推送多端触达。"),
                new("\uF023", "本地加密与可控备份", "全部平台 Cookie 与账密仅在本机加密存储，支持一键导出/恢复完整数据备份。"),
            ]),
        new(
            "\uF2BD",
            "第一步：绑定你的学习平台账号",
            "前往「设置 → 账号」登录常用平台，之后软件会自动后台同步并保活会话。",
            [
                new("\uF029", "雨课堂 · 扫码 / Cookie 登录", "支持微信扫码与手动导入 Cookie，自动拉取全部课程作业与公告。"),
                new("\uF02D", "学习通 & 批改网 · 账密静默直登", "保存凭据后会自动续期，同步网课任务点、作业与作文截止时间。"),
                new("\uF0C2", "云账号 · 个人资料与多端衔接", "登录云账号可自定义头像，并自动下发本机同步令牌。"),
            ],
            "立即去绑定账号"),
        new(
            "\uF073",
            "课表、考试成绩与宿舍水电",
            "不止是待办清单，常用教务与校园生活信息也能一站查看。",
            [
                new("\uF19C", "教务课表一键导入", "在「课表」页导入教务系统课表，并在设置里填好「学期第一周周一」即可开启课前提醒。"),
                new("\uF518", "考试安排与成绩查询", "侧边栏独立「考试与成绩」入口，支持按学期筛选与考试倒计时卡片。"),
                new("\uF0E7", "宿舍水电费与低电量预警", "在「水电费」页绑定宿舍账号，电量低于阈值会在「我的一天」主动提醒。"),
            ],
            "去看看课表页"),
        new(
            "\uF002",
            "效率技巧：全站秒搜与平台多开",
            "几个顺手的小技巧，让你在查课、写作业与切页面时更省心。",
            [
                new("\uF002", "Ctrl+K 任意页面全站搜", "在课表、设置、考试等任何页面输入关键词都会立刻切出全站匹配结果，按 Esc 自动返回原页。"),
                new("\uF24D", "常用平台免登多开窗口", "点击侧栏底部的「打开雨课堂」及展开后的学习通 / 批改网 / 教务系统 / 信息门户，均可独立多开窗口且共享登录态。"),
                new("\uF009", "可自定义「我的一天」Bento 卡片", "按需增删、排序顶部实时概览卡片，也能新建考试或项目专属倒计时卡片。"),
            ]),
        new(
            "\uF0C2",
            "云同步、桌面小组件与随时重看",
            "配好跨端同步与提醒后，Windows、Android 与鸿蒙设备都能保持一致。",
            [
                new("\uF0EE", "三端双向云同步", "在「设置 → 关于」开启自建事项云同步，实时同步自建待办、勾选状态、作息表与卡片布局。"),
                new("\uF2D2", "透明悬浮桌面小组件", "桌面端可在「设置 → 通用」开启常驻桌面的轻量待办小组件，随时勾选与查看下节课。"),
                new("\uF059", "随时重新打开向导", "之后随时可以点击顶部栏的帮助图标，或在「设置 → 关于」里再次打开本新手向导。"),
            ],
            "前往云同步设置"),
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
            case 1:
                OpenAccountSettings();
                break;
            case 2:
                var timetableNav = NavItems.FirstOrDefault(n => n.Key == "timetable");
                if (timetableNav is not null)
                {
                    SelectedNav = timetableNav;
                    OnNavChanged();
                }
                else
                {
                    OpenTimetable();
                }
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
