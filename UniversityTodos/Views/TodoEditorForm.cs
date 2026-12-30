using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using UniversityTodos.Models;
using UniversityTodos.Services;
using UniversityTodos.ViewModels;

namespace UniversityTodos.Views;

/// <summary>自建待办的共享表单；桌面窗口与 Android 全屏页共用字段和校验。</summary>
internal sealed class TodoEditorForm
{
    public TodoEditorForm(TodoItem? existing, bool mobile, DateTimeOffset? defaultDueAt = null)
    {
        var title = new TextBox
        {
            Text = existing?.Title ?? string.Empty,
            PlaceholderText = "例如：打印实验报告",
            MaxLength = 200,
        };
        if (mobile)
        {
            title.Classes.Add("m3-form-input");
            title.MinHeight = 46;
            title.FontSize = 14.5;
            title.Padding = new Thickness(14, 10);
        }

        var location = new TextBox
        {
            Text = existing?.Location ?? string.Empty,
            PlaceholderText = "可选，例如：博文楼 E303 / 腾讯会议 123-456-789",
            MaxLength = 120,
        };
        if (mobile)
        {
            location.Classes.Add("m3-form-input");
            location.MinHeight = 46;
            location.FontSize = 14;
            location.Padding = new Thickness(14, 10);
        }

        var now = DateTime.Now;
        var initialDue = existing?.DueAt ?? defaultDueAt;
        var tomorrowSameTime = now.AddDays(1);
        var defaultDate = initialDue?.LocalDateTime.Date ?? tomorrowSameTime.Date;
        var defaultTime = initialDue is { } initDue
            ? initDue.LocalDateTime.TimeOfDay
            : new TimeSpan(tomorrowSameTime.Hour, tomorrowSameTime.Minute, 0);
        var dueField = new DateTimeField(
            "截止时间",
            initialDue,
            initiallySet: existing is null || defaultDueAt.HasValue,
            defaultDate,
            defaultTime,
            "Due",
            mobile);
        var remindDefault = DateTimeSelection.NextHalfHour(now);
        var remindField = new DateTimeField(
            "提醒时间",
            existing?.RemindAt,
            initiallySet: false,
            remindDefault.Date,
            remindDefault.TimeOfDay,
            "Remind",
            mobile);

        var selectedPriority = existing?.Priority ?? TodoPriority.Normal;
        Control priorityInput;
        ComboBox? priorityCombo = null;
        if (mobile)
        {
            priorityInput = BuildMobilePrioritySegment(selectedPriority, p => selectedPriority = p);
        }
        else
        {
            priorityCombo = new ComboBox
            {
                ItemsSource = new List<string> { "高", "普通", "低" },
                SelectedIndex = existing is null ? 1
                    : existing.Priority switch
                    {
                        TodoPriority.High => 0,
                        TodoPriority.Low => 2,
                        _ => 1,
                    },
                MinWidth = 120,
            };
            priorityInput = priorityCombo;
        }

        var tags = new TextBox
        {
            Text = existing is null ? string.Empty : string.Join(", ", existing.Tags),
            PlaceholderText = "用逗号分隔，例如：实验, 本周",
        };
        if (mobile)
        {
            tags.Classes.Add("m3-form-input");
            tags.MinHeight = 46;
            tags.FontSize = 14;
            tags.Padding = new Thickness(14, 10);
        }

        var note = new TextBox
        {
            Text = existing?.Note ?? string.Empty,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = mobile ? 96 : 70,
            PlaceholderText = "备注（可选）",
        };
        if (mobile)
        {
            note.Classes.Add("m3-form-input");
            note.Classes.Add("m3-form-multiline");
            note.FontSize = 14;
            note.Padding = new Thickness(14, 12);
            note.VerticalContentAlignment = VerticalAlignment.Top;
        }

        var error = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Res("TodoOverdue", "#C42B1C"),
            IsVisible = false,
        };

        var save = new Button
        {
            Content = "保存",
            Classes = { "primary" },
            MinWidth = 88,
            HorizontalContentAlignment = HorizontalAlignment.Center,
        };
        var cancel = new Button
        {
            Content = "取消",
            Classes = { mobile ? "m3-subtle-btn" : "outline" },
            MinWidth = 88,
            HorizontalContentAlignment = HorizontalAlignment.Center,
        };

        if (mobile)
        {
            save.HorizontalAlignment = HorizontalAlignment.Stretch;
            save.MinHeight = 44;
            save.FontSize = 14.5;
            cancel.HorizontalAlignment = HorizontalAlignment.Stretch;
            cancel.MinHeight = 44;
            cancel.FontSize = 14.5;

            var backBtn = new Button
            {
                Classes = { "tool" },
                Width = 38,
                Height = 38,
                Content = new TextBlock
                {
                    Classes = { "icon" },
                    Text = "\uF060",
                    FontSize = 15,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            };
            var completed = false;
            void FinishOnce(bool clearResult)
            {
                if (completed) return;
                completed = true;
                save.IsEnabled = false;
                cancel.IsEnabled = false;
                if (clearResult) Result = null;
                Completed?.Invoke(this, EventArgs.Empty);
            }

            backBtn.Click += (_, _) => FinishOnce(clearResult: true);

            var topBar = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*"),
                ColumnSpacing = 6,
                Margin = new Thickness(12, 12, 20, 4),
                Children =
                {
                    backBtn,
                    new TextBlock
                    {
                        Text = existing is null ? "新建待办" : "编辑待办",
                        FontSize = 20,
                        FontWeight = FontWeight.SemiBold,
                        VerticalAlignment = VerticalAlignment.Center,
                        Foreground = Res("TodoTextPrimary", "#1B1B1B"),
                    },
                },
            };
            Grid.SetColumn(topBar.Children[1], 1);

            var formCard = new Border
            {
                Classes = { "detail-card" },
                Child = new StackPanel
                {
                    Spacing = 14,
                    Children =
                    {
                        Field("标题", title, mobile: true),
                        Field("地点", location, mobile: true),
                        Field("截止时间", dueField.View, mobile: true),
                        Field("提醒时间", remindField.View, mobile: true),
                        Field("优先级", priorityInput, mobile: true),
                        Field("标签", tags, mobile: true),
                        Field("备注", note, mobile: true),
                        error,
                    },
                },
            };

            var scrollBody = new StackPanel
            {
                Margin = new Thickness(16, 8, 16, 20),
                Spacing = 12,
                Children = { formCard },
            };

            var footerButtons = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,12,*"),
                Children = { cancel, save },
            };
            Grid.SetColumn(save, 2);

            var footer = new Border
            {
                Padding = new Thickness(16, 12, 16, 16),
                BorderBrush = Res("TodoBorder", "#1A000000"),
                BorderThickness = new Thickness(0, 1, 0, 0),
                Background = Res("M3PageBackground", "#F5F7FA"),
                Child = footerButtons,
            };

            var scroller = new ScrollViewer
            {
                VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                Content = scrollBody,
            };

            var root = new Grid
            {
                RowDefinitions = new RowDefinitions("Auto,*,Auto"),
                Background = Res("M3PageBackground", "#F5F7FA"),
                Children = { topBar, scroller, footer },
            };
            Grid.SetRow(scroller, 1);
            Grid.SetRow(footer, 2);
            View = root;
        }
        else
        {
            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                HorizontalAlignment = HorizontalAlignment.Right,
                Children = { cancel, save },
            };

            var body = new StackPanel
            {
                Margin = new Thickness(22),
                Spacing = 12,
                Children =
                {
                    new TextBlock
                    {
                        Text = existing is null ? "新建待办" : "编辑待办",
                        FontSize = 17,
                        FontWeight = FontWeight.SemiBold,
                        Foreground = Res("TodoTextPrimary", "#1B1B1B"),
                    },
                    Field("标题", title, mobile: false),
                    Field("地点", location, mobile: false),
                    Field("截止时间", dueField.View, mobile: false),
                    Field("提醒时间", remindField.View, mobile: false),
                    Field("优先级", priorityInput, mobile: false),
                    Field("标签", tags, mobile: false),
                    Field("备注", note, mobile: false),
                    error,
                    buttons,
                },
            };

            View = new ScrollViewer
            {
                MaxHeight = 620,
                VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                Content = body,
            };
        }

        var isSubmitted = false;

        save.Click += (_, _) =>
        {
            if (isSubmitted) return;

            void Fail(string message)
            {
                error.Text = message;
                error.IsVisible = true;
            }

            error.IsVisible = false;
            var text = title.Text?.Trim() ?? string.Empty;
            if (text.Length == 0)
            {
                Fail("标题不能为空。");
                return;
            }

            if (!dueField.TryGetValue(out var dueAt, out var dueError))
            {
                Fail(dueError!);
                return;
            }

            if (!remindField.TryGetValue(out var remindAt, out var remindError))
            {
                Fail(remindError!);
                return;
            }

            if (remindAt is { } ra && dueAt is { } da && ra > da)
            {
                Fail("提醒时间不能晚于截止时间。");
                return;
            }

            var priorityValue = priorityCombo is not null
                ? priorityCombo.SelectedIndex switch
                {
                    0 => TodoPriority.High,
                    2 => TodoPriority.Low,
                    _ => TodoPriority.Normal,
                }
                : selectedPriority;

            var locationText = string.IsNullOrWhiteSpace(location.Text) ? null : location.Text.Trim();
            var preservedEndAt = existing?.EndAt is { } oldEnd && dueAt is { } newDue && oldEnd > newDue
                ? oldEnd
                : (DateTimeOffset?)null;

            isSubmitted = true;
            save.IsEnabled = false;
            cancel.IsEnabled = false;
            Result = new MainViewModel.ManualTodoDraft(
                text,
                dueAt,
                priorityValue,
                SplitTags(tags.Text),
                string.IsNullOrWhiteSpace(note.Text) ? null : note.Text.Trim(),
                remindAt,
                locationText,
                preservedEndAt);
            Completed?.Invoke(this, EventArgs.Empty);
        };

        cancel.Click += (_, _) =>
        {
            if (isSubmitted) return;
            isSubmitted = true;
            save.IsEnabled = false;
            cancel.IsEnabled = false;
            Result = null;
            Completed?.Invoke(this, EventArgs.Empty);
        };
    }

    public Control View { get; }

    public MainViewModel.ManualTodoDraft? Result { get; private set; }

    public event EventHandler? Completed;

    private static Control BuildMobilePrioritySegment(TodoPriority initial, Action<TodoPriority> onChanged)
    {
        var items = new (TodoPriority Value, string Label)[]
        {
            (TodoPriority.Low, "低"),
            (TodoPriority.Normal, "普通"),
            (TodoPriority.High, "高"),
        };

        var buttons = new Button[items.Length];
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*,*"),
            ColumnSpacing = 4,
        };

        void ApplyActive(TodoPriority current)
        {
            for (var i = 0; i < items.Length; i++)
                buttons[i].Classes.Set("active", items[i].Value == current);
        }

        for (var i = 0; i < items.Length; i++)
        {
            var entry = items[i];
            var btn = new Button
            {
                Content = entry.Label,
                Classes = { "m3-seg-btn" },
            };
            btn.Click += (_, _) =>
            {
                onChanged(entry.Value);
                ApplyActive(entry.Value);
            };
            Grid.SetColumn(btn, i);
            buttons[i] = btn;
            grid.Children.Add(btn);
        }

        ApplyActive(initial);
        return new Border
        {
            Classes = { "m3-seg-track" },
            Child = grid,
        };
    }

    private static IBrush Res(string key, string fallback)
    {
        var app = Application.Current;
        if (app?.TryGetResource(key, app.ActualThemeVariant, out var v) == true && v is IBrush b)
            return b;
        return SolidColorBrush.Parse(fallback);
    }

    private static Control Field(string label, Control input, bool mobile) => new StackPanel
    {
        Spacing = mobile ? 6 : 4,
        Children =
        {
            new TextBlock
            {
                Text = label,
                FontSize = mobile ? 12.5 : 12,
                FontWeight = mobile ? FontWeight.Medium : FontWeight.Normal,
                Foreground = Res("TodoTextSecondary", "#5C5C5C"),
            },
            input,
        },
    };

    private static IReadOnlyList<string> SplitTags(string? text) =>
        (text ?? string.Empty)
            .Split([',', '，', ';', '；'], StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim())
            .Where(t => t.Length > 0)
            .ToList();
}
