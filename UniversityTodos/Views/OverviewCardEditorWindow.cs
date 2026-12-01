using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using UniversityTodos.Models;
using UniversityTodos.Services;

namespace UniversityTodos.Views;

/// <summary>
/// 「我的一天」顶部自定义 Bento 卡片编辑器（桌面端弹窗）。
/// 支持两种主内容：自定义数值文本，或填写目标日期自动计算倒计时天数。
/// </summary>
internal static class OverviewCardEditorWindow
{
    public static async Task<OverviewCardConfig?> ShowAsync(Window owner)
    {
        OverviewCardConfig? result = null;

        var titleBox = new TextBox
        {
            PlaceholderText = "例如：期末倒计时 / 英语六级 / 个人目标",
        };
        var valueBox = new TextBox
        {
            PlaceholderText = "例如：12 或 冲刺中（填了下方日期会自动算天数）",
        };
        var unitBox = new TextBox
        {
            PlaceholderText = "可选单位，例如：天 / 项 / %",
            Width = 140,
        };
        var datePicker = new CalendarDatePicker
        {
            SelectedDateFormat = CalendarDatePickerFormat.Custom,
            CustomDateFormatString = "yyyy-MM-dd",
            PlaceholderText = "可选：设目标日期自动倒计时",
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var tagBox = new TextBox
        {
            PlaceholderText = "可选右上角徽标，例如：重要 / 每日",
        };
        var subtitleBox = new TextBox
        {
            PlaceholderText = "可选底部说明，例如：每天背 50 个单词",
        };
        var urlBox = new TextBox
        {
            PlaceholderText = "可选快捷链接（https://...，点击卡片直接打开）",
        };
        var accentCombo = new ComboBox
        {
            SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Left,
            MinWidth = 180,
            ItemsSource = new[] { "主题蓝（默认）", "警示提醒（橙红）", "完成/正常（绿色）" },
        };

        var errorText = new TextBlock
        {
            FontSize = 12,
            Foreground = Res("TodoOverdue", "#C42B1C"),
            IsVisible = false,
            TextWrapping = TextWrapping.Wrap,
        };

        var cancelBtn = new Button
        {
            Content = "取消",
            Padding = new Thickness(14, 7),
        };
        cancelBtn.Classes.Add("outline");

        var okBtn = new Button
        {
            Content = "添加到顶部",
            Padding = new Thickness(16, 7),
        };
        okBtn.Classes.Add("primary");

        var valueRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 8,
        };
        valueRow.Children.Add(valueBox);
        Grid.SetColumn(unitBox, 1);
        valueRow.Children.Add(unitBox);

        var buttonRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(0, 6, 0, 0),
        };
        buttonRow.Children.Add(cancelBtn);
        buttonRow.Children.Add(okBtn);

        var root = new StackPanel
        {
            Margin = new Thickness(22, 18),
            Spacing = 12,
        };

        root.Children.Add(new TextBlock
        {
            Text = "添加自定义顶部卡片",
            FontSize = 17,
            FontWeight = FontWeight.SemiBold,
            Foreground = Res("TodoTextPrimary", "#1B1B1B"),
        });
        root.Children.Add(Field("卡片标题 *", titleBox));
        root.Children.Add(Field("主数值与单位", valueRow));
        root.Children.Add(Field("倒计时目标日期（可选，优先于主数值）", datePicker));
        root.Children.Add(Field("右上角标签（可选）", tagBox));
        root.Children.Add(Field("底部说明（可选）", subtitleBox));
        root.Children.Add(Field("点击跳转链接（可选）", urlBox));
        root.Children.Add(Field("徽标色调", accentCombo));
        root.Children.Add(errorText);
        root.Children.Add(buttonRow);

        var window = new Window
        {
            Title = "自定义顶部卡片",
            Width = 460,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Res("TodoDialogBackground", "#FFFFFF"),
            Icon = MessageBox.LoadIcon(),
            Content = root,
        };

        cancelBtn.Click += (_, _) => window.Close();
        okBtn.Click += (_, _) =>
        {
            var title = (titleBox.Text ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(title))
            {
                errorText.Text = "请填写卡片标题。";
                errorText.IsVisible = true;
                titleBox.Focus();
                return;
            }

            var rawUrl = (urlBox.Text ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(rawUrl) && !PlatformUrlValidator.TryGetSafeWebUri(rawUrl, out _))
            {
                errorText.Text = "跳转链接仅支持 http:// 或 https:// 网址。";
                errorText.IsVisible = true;
                urlBox.Focus();
                return;
            }

            result = new OverviewCardConfig
            {
                Kind = OverviewCardConfig.KindCustom,
                Title = title,
                Value = (valueBox.Text ?? string.Empty).Trim(),
                Unit = (unitBox.Text ?? string.Empty).Trim(),
                TargetDate = datePicker.SelectedDate?.ToString("yyyy-MM-dd"),
                TagText = (tagBox.Text ?? string.Empty).Trim(),
                Subtitle = (subtitleBox.Text ?? string.Empty).Trim(),
                TargetUrl = string.IsNullOrEmpty(rawUrl) ? null : rawUrl,
                AccentKind = accentCombo.SelectedIndex switch
                {
                    1 => "warn",
                    2 => "ok",
                    _ => "accent",
                },
            };
            window.Close();
        };

        await window.ShowDialog(owner);
        return result;
    }

    private static Control Field(string label, Control input)
    {
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 12,
            Foreground = Res("TodoTextSecondary", "#5C5C5C"),
        });
        panel.Children.Add(input);
        return panel;
    }

    private static IBrush Res(string key, string fallback)
    {
        var app = Application.Current;
        if (app?.TryGetResource(key, app.ActualThemeVariant, out var v) == true && v is IBrush b)
            return b;
        return SolidColorBrush.Parse(fallback);
    }
}
