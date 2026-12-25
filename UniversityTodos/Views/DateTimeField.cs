using System;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using UniversityTodos.Services;

namespace UniversityTodos.Views;

/// <summary>
/// 待办编辑框的日期时间字段：平时只显示摘要按钮，点击后在紧凑 Popup 卡片里选择。
/// <para>
/// 草稿只存在弹层控件里；点“确定”才写回字段，点外部（light dismiss）不会污染已保存值。
/// “清除 / 无日期”表示不设置，摘要显示“未设置”。
/// </para>
/// </summary>
internal sealed class DateTimeField
{
    private static readonly string[] WeekdayLabels = ["一", "二", "三", "四", "五", "六", "日"];
    private static readonly (string Label, int Hour, int Minute)[] TimePresets =
    [
        ("09:00", 9, 0),
        ("12:00", 12, 0),
        ("18:00", 18, 0),
        ("23:59", 23, 59),
    ];

    private readonly string _fieldName;
    private readonly DateTime _defaultDate;
    private readonly TimeSpan _defaultTime;
    private readonly TextBlock _summaryText;
    private readonly Button _summaryButton;
    private readonly Border _popupCard;
    private readonly Popup _popup;
    private readonly bool _mobile;
    private readonly Button _monthTitleButton;
    private readonly Button[] _dayButtons = new Button[42];
    private readonly DateTime[] _cellDates = new DateTime[42];
    private readonly Button _quickTodayBtn;
    private readonly Button _quickTomorrowBtn;
    private readonly Button _quickNextWeekBtn;
    private readonly TextBox _hourInput;
    private readonly TextBox _minuteInput;
    private readonly Button[] _timePresetButtons = new Button[TimePresets.Length];
    private readonly TextBlock _error;

    private DateTimeOffset? _value;
    private DateTime _displayMonth;
    private DateTime _draftDate;
    private int _draftHour;
    private int _draftMinute;
    private bool _syncingTimeInputs;

    public Control View { get; }

    public DateTimeField(
        string fieldName,
        DateTimeOffset? existing,
        bool initiallySet,
        DateTime defaultDate,
        TimeSpan defaultTime,
        string namePrefix,
        bool mobile = false)
    {
        _fieldName = fieldName;
        _mobile = mobile;
        _defaultDate = defaultDate.Date;
        _defaultTime = new TimeSpan(defaultTime.Hours, defaultTime.Minutes, 0);

        // 已有值统一按本地时分归一化：界面展示到分钟，保存也必须把秒/毫秒归零。
        _value = existing is { } old
            ? DateTimeSelection.Compose(
                fieldName, true, old.LocalDateTime.Date, old.LocalDateTime.TimeOfDay, out _)
            : initiallySet
                ? DateTimeSelection.Compose(fieldName, true, _defaultDate, _defaultTime, out _)
                : null;

        _draftDate = _defaultDate;
        _displayMonth = new DateTime(_defaultDate.Year, _defaultDate.Month, 1);
        _draftHour = _defaultTime.Hours;
        _draftMinute = _defaultTime.Minutes;

        var calIcon = new TextBlock
        {
            Text = namePrefix.Equals("Remind", StringComparison.OrdinalIgnoreCase) ? "\uF0F3" : "\uF133",
            Classes = { "icon" },
            FontSize = mobile ? 13.5 : 12,
            Margin = new Thickness(0, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Res("TodoTextTertiary", "#7A7A7A"),
        };
        _summaryText = new TextBlock
        {
            Name = $"{namePrefix}SummaryText",
            FontSize = mobile ? 14 : 13,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var chevron = new TextBlock
        {
            Text = "\uF078",
            Classes = { "icon" },
            FontSize = 11,
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Res("TodoTextTertiary", "#7A7A7A"),
        };
        var summaryContent = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Children = { calIcon, _summaryText, chevron },
        };
        Grid.SetColumn(_summaryText, 1);
        Grid.SetColumn(chevron, 2);

        _summaryButton = new Button
        {
            Name = $"{namePrefix}SummaryButton",
            Content = summaryContent,
            Classes = { "outline", "dt-summary-btn" },
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = mobile ? new Thickness(14, 10) : new Thickness(11, 7),
        };
        if (mobile)
        {
            _summaryButton.MinHeight = 46;
            _summaryButton.CornerRadius = new CornerRadius(14);
        }
        ToolTip.SetTip(_summaryButton, "点击选择日期和时间");
        _summaryButton.Click += (_, _) => TogglePopup();

        // 1. 顶部快捷日期行（4 列均分，避免右侧参差不齐）
        _quickTodayBtn = QuickChip("今天", $"{namePrefix}QuickToday", () => SetDraftDate(DateTime.Today));
        _quickTomorrowBtn = QuickChip("明天", $"{namePrefix}QuickTomorrow", () => SetDraftDate(DateTime.Today.AddDays(1)));
        _quickNextWeekBtn = QuickChip("下周", $"{namePrefix}QuickNextWeek", () => SetDraftDate(DateTime.Today.AddDays(7)));
        var quickNoneBtn = QuickChip("无日期", $"{namePrefix}QuickNone", ClearValue);

        var quickRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,4,*,4,*,4,*"),
            Children = { _quickTodayBtn, _quickTomorrowBtn, _quickNextWeekBtn, quickNoneBtn },
        };
        Grid.SetColumn(_quickTodayBtn, 0);
        Grid.SetColumn(_quickTomorrowBtn, 2);
        Grid.SetColumn(_quickNextWeekBtn, 4);
        Grid.SetColumn(quickNoneBtn, 6);

        // 2. 紧凑月份导航栏
        var prevMonthBtn = NavButton("\uF053", "上个月", () => ShiftMonth(-1));
        var nextMonthBtn = NavButton("\uF054", "下个月", () => ShiftMonth(1));
        _monthTitleButton = new Button
        {
            Name = $"{namePrefix}MonthTitle",
            Classes = { "dt-month-title" },
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        ToolTip.SetTip(_monthTitleButton, "点击回到本月");
        _monthTitleButton.Click += (_, _) =>
        {
            var today = DateTime.Today;
            _displayMonth = new DateTime(today.Year, today.Month, 1);
            RenderCalendar();
        };

        var monthHeader = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            Children = { prevMonthBtn, _monthTitleButton, nextMonthBtn },
        };
        Grid.SetColumn(_monthTitleButton, 1);
        Grid.SetColumn(nextMonthBtn, 2);

        // 3. 星期标题行 + 7×6 紧凑日历网格
        var weekdayRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*,*,*,*,*") };
        for (var col = 0; col < 7; col++)
        {
            var label = new TextBlock
            {
                Text = WeekdayLabels[col],
                FontSize = 11,
                Height = 18,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = Res("TodoTextTertiary", "#7A7A7A"),
            };
            Grid.SetColumn(label, col);
            weekdayRow.Children.Add(label);
        }

        var dayGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*,*,*,*,*,*"),
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,Auto,Auto"),
        };
        for (var i = 0; i < 42; i++)
        {
            var index = i;
            var btn = new Button
            {
                Classes = { "dt-day" },
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            btn.Click += (_, _) => OnDayCellClick(index);
            Grid.SetRow(btn, i / 7);
            Grid.SetColumn(btn, i % 7);
            _dayButtons[i] = btn;
            dayGrid.Children.Add(btn);
        }

        var calendarPanel = new StackPanel
        {
            Spacing = 3,
            Children = { monthHeader, weekdayRow, dayGrid },
        };

        // 4. 内联时间选择区（无需切换超大 Tab，一眼同时调整日期和 24h 时间）
        var divider = new Border
        {
            Height = 1,
            Margin = new Thickness(0, 1),
            Background = Res("TodoBorder", "#18000000"),
        };

        var timeLabel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock
                {
                    Text = "\uF017",
                    Classes = { "icon" },
                    FontSize = 11.5,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = Res("TodoTextTertiary", "#7A7A7A"),
                },
                new TextBlock
                {
                    Text = "时间",
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = Res("TodoTextSecondary", "#5C5C5C"),
                },
            },
        };

        _hourInput = CreateTimeInput($"{namePrefix}HourInput", isHour: true);
        _minuteInput = CreateTimeInput($"{namePrefix}MinuteInput", isHour: false);

        var hourBox = CreateStepperBox(_hourInput, () => StepHour(-1), () => StepHour(1));
        var minuteBox = CreateStepperBox(_minuteInput, () => StepMinute(-5), () => StepMinute(5));

        var colon = new TextBlock
        {
            Text = ":",
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 4, 1),
            Foreground = Res("TodoTextSecondary", "#5C5C5C"),
        };

        var timeControls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { hourBox, colon, minuteBox },
        };

        var timeRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            Children = { timeLabel, timeControls },
        };
        Grid.SetColumn(timeControls, 2);

        // 常用截止/提醒时间一键快捷项
        var timePresetRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,4,*,4,*,4,*"),
        };
        for (var i = 0; i < TimePresets.Length; i++)
        {
            var preset = TimePresets[i];
            var btn = new Button
            {
                Content = preset.Label,
                Classes = { "dt-timechip" },
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            btn.Click += (_, _) => SetDraftTime(preset.Hour, preset.Minute);
            Grid.SetColumn(btn, i * 2);
            _timePresetButtons[i] = btn;
            timePresetRow.Children.Add(btn);
        }

        _error = new TextBlock
        {
            Name = $"{namePrefix}PopupError",
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Res("TodoOverdue", "#C42B1C"),
            IsVisible = false,
        };

        // 5. 底部按钮行（统一居中对齐）
        var clear = new Button
        {
            Name = $"{namePrefix}Clear",
            Content = "清除",
            Classes = { "outline", "dt-footer-btn" },
            MinWidth = 60,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        clear.Click += (_, _) => ClearValue();

        var confirm = new Button
        {
            Name = $"{namePrefix}Confirm",
            Content = "确定",
            Classes = { "primary", "dt-footer-btn" },
            MinWidth = 64,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        confirm.Click += (_, _) => Confirm();

        var footer = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(0, 2, 0, 0),
            Children = { clear, confirm },
        };
        Grid.SetColumn(confirm, 1);

        _popupCard = new Border
        {
            Name = $"{namePrefix}PopupCard",
            Width = mobile ? 304 : 252,
            // 为 BoxShadow（0 8 24 0）预留外边距，避免 Popup 宿主边界在左下/右下圆角处把阴影硬切出棱角。
            Margin = mobile ? new Thickness(12, 8, 12, 20) : new Thickness(12, 4, 12, 20),
            Classes = { "dt-popup" },
            Child = new StackPanel
            {
                Spacing = mobile ? 10 : 6,
                Children = { quickRow, calendarPanel, divider, timeRow, timePresetRow, _error, footer },
            },
        };
        if (mobile)
            _popupCard.Classes.Add("mobile");

        _popup = new Popup
        {
            Name = $"{namePrefix}Popup",
            PlacementTarget = _summaryButton,
            Placement = mobile ? PlacementMode.Bottom : PlacementMode.BottomEdgeAlignedLeft,
            HorizontalOffset = mobile ? 0 : -12,
            VerticalOffset = mobile ? 2 : 0,
            IsLightDismissEnabled = true,
            ShouldUseOverlayLayer = true,
            Child = _popupCard,
        };

        View = new Panel { Children = { _summaryButton, _popup } };
        UpdateSummary();
    }

    /// <summary>读取已提交的值；未设置时返回 null。</summary>
    public bool TryGetValue(out DateTimeOffset? value, out string? error)
    {
        value = _value;
        error = null;
        return true;
    }

    private static Button QuickChip(string text, string name, Action action)
    {
        var button = new Button
        {
            Name = name,
            Content = text,
            Classes = { "dt-chip" },
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        button.Click += (_, _) => action();
        return button;
    }

    private static Button NavButton(string glyph, string tip, Action action)
    {
        var button = new Button
        {
            Classes = { "dt-nav" },
            Content = new TextBlock
            {
                Text = glyph,
                Classes = { "icon" },
                FontSize = 10,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        ToolTip.SetTip(button, tip);
        button.Click += (_, _) => action();
        return button;
    }

    private static Border CreateStepperBox(TextBox input, Action onMinus, Action onPlus)
    {
        var minus = new Button { Content = "−", Classes = { "dt-step" } };
        minus.Click += (_, _) => onMinus();

        var plus = new Button { Content = "+", Classes = { "dt-step" } };
        plus.Click += (_, _) => onPlus();

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { minus, input, plus },
        };

        return new Border
        {
            Classes = { "dt-timebox" },
            Child = row,
        };
    }

    private TextBox CreateTimeInput(string name, bool isHour)
    {
        var box = new TextBox
        {
            Name = name,
            Classes = { "dt-time-input" },
        };
        box.LostFocus += (_, _) => CommitTimeInputs();
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Up)
            {
                if (isHour) StepHour(1); else StepMinute(1);
                e.Handled = true;
            }
            else if (e.Key == Key.Down)
            {
                if (isHour) StepHour(-1); else StepMinute(-1);
                e.Handled = true;
            }
            else if (e.Key == Key.Enter)
            {
                CommitTimeInputs();
                e.Handled = true;
            }
        };
        box.PointerWheelChanged += (_, e) =>
        {
            var delta = e.Delta.Y > 0 ? 1 : e.Delta.Y < 0 ? -1 : 0;
            if (delta == 0) return;
            if (isHour) StepHour(delta); else StepMinute(delta);
            e.Handled = true;
        };
        return box;
    }

    private void TogglePopup()
    {
        if (_popup.IsOpen)
        {
            // 弹层已开时再点摘要按钮视为收起，不提交草稿。
            _popup.IsOpen = false;
            return;
        }

        var draft = _value ?? DateTimeSelection.Compose(
            _fieldName, true, _defaultDate, _defaultTime, out _);
        var local = draft?.LocalDateTime ?? _defaultDate.Add(_defaultTime);

        _draftDate = local.Date;
        _displayMonth = new DateTime(local.Year, local.Month, 1);
        _draftHour = local.Hour;
        _draftMinute = local.Minute;

        RenderCalendar();
        SyncTimeInputs();
        HideError();
        if (_mobile && _summaryButton.Bounds.Width > 0)
            _popupCard.Width = Math.Clamp(_summaryButton.Bounds.Width, 280, 360);
        _popup.IsOpen = true;
    }

    private void ShiftMonth(int deltaMonths)
    {
        _displayMonth = _displayMonth.AddMonths(deltaMonths);
        RenderCalendar();
    }

    private void SetDraftDate(DateTime date)
    {
        _draftDate = date.Date;
        _displayMonth = new DateTime(_draftDate.Year, _draftDate.Month, 1);
        RenderCalendar();
        HideError();
    }

    private void OnDayCellClick(int index)
    {
        var picked = _cellDates[index];
        _draftDate = picked;
        if (picked.Year != _displayMonth.Year || picked.Month != _displayMonth.Month)
            _displayMonth = new DateTime(picked.Year, picked.Month, 1);
        RenderCalendar();
        HideError();
    }

    private void RenderCalendar()
    {
        _monthTitleButton.Content = $"{_displayMonth.Year}年{_displayMonth.Month}月";

        var firstOfMonth = _displayMonth;
        // 周一为每周第一天：Monday(1)->0, ..., Saturday(6)->5, Sunday(0)->6
        var leadingDays = ((int)firstOfMonth.DayOfWeek + 6) % 7;
        var gridStart = firstOfMonth.AddDays(-leadingDays);
        var today = DateTime.Today;

        for (var i = 0; i < 42; i++)
        {
            var date = gridStart.AddDays(i);
            _cellDates[i] = date;

            var btn = _dayButtons[i];
            btn.Content = date.Day.ToString(CultureInfo.InvariantCulture);

            var isOtherMonth = date.Month != _displayMonth.Month || date.Year != _displayMonth.Year;
            var isToday = date == today;
            var isSelected = date == _draftDate;

            btn.Classes.Set("other", isOtherMonth && !isSelected);
            btn.Classes.Set("today", isToday && !isSelected);
            btn.Classes.Set("selected", isSelected);
        }

        _quickTodayBtn.Classes.Set("active", _draftDate == today);
        _quickTomorrowBtn.Classes.Set("active", _draftDate == today.AddDays(1));
        _quickNextWeekBtn.Classes.Set("active", _draftDate == today.AddDays(7));
    }

    private void StepHour(int delta)
    {
        CommitTimeInputs();
        _draftHour = (_draftHour + delta + 24) % 24;
        SyncTimeInputs();
        HideError();
    }

    private void StepMinute(int delta)
    {
        CommitTimeInputs();
        if (Math.Abs(delta) == 5)
        {
            // 按 5 分钟对齐步进（例如 13 -> +5 得 15，13 -> -5 得 10，59 -> +5 得 00）
            var next = delta > 0
                ? ((_draftMinute / 5) + 1) * 5
                : (_draftMinute % 5 == 0 ? _draftMinute - 5 : (_draftMinute / 5) * 5);
            _draftMinute = (next + 60) % 60;
        }
        else
        {
            _draftMinute = (_draftMinute + delta + 60) % 60;
        }
        SyncTimeInputs();
        HideError();
    }

    private void SetDraftTime(int hour, int minute)
    {
        _draftHour = Math.Clamp(hour, 0, 23);
        _draftMinute = Math.Clamp(minute, 0, 59);
        SyncTimeInputs();
        HideError();
    }

    private void CommitTimeInputs()
    {
        if (_syncingTimeInputs) return;
        if (int.TryParse(_hourInput.Text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var h))
            _draftHour = Math.Clamp(h, 0, 23);
        if (int.TryParse(_minuteInput.Text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var m))
            _draftMinute = Math.Clamp(m, 0, 59);
        SyncTimeInputs();
    }

    private void SyncTimeInputs()
    {
        _syncingTimeInputs = true;
        try
        {
            _hourInput.Text = _draftHour.ToString("00", CultureInfo.InvariantCulture);
            _minuteInput.Text = _draftMinute.ToString("00", CultureInfo.InvariantCulture);
        }
        finally
        {
            _syncingTimeInputs = false;
        }

        for (var i = 0; i < TimePresets.Length; i++)
        {
            var preset = TimePresets[i];
            _timePresetButtons[i].Classes.Set("active", _draftHour == preset.Hour && _draftMinute == preset.Minute);
        }
    }

    private void Confirm()
    {
        CommitTimeInputs();
        var composed = DateTimeSelection.Compose(
            _fieldName, true, _draftDate, new TimeSpan(_draftHour, _draftMinute, 0), out var error);
        if (composed is null)
        {
            ShowError(error ?? $"{_fieldName}：请选择完整的日期和时间。");
            return;
        }

        _value = composed;
        UpdateSummary();
        HideError();
        _popup.IsOpen = false;
    }

    private void ClearValue()
    {
        _value = null;
        UpdateSummary();
        HideError();
        _popup.IsOpen = false;
    }

    private void UpdateSummary()
    {
        if (_value is { } value)
        {
            _summaryText.Text = FormatSummary(value);
            _summaryText.Foreground = Res("TodoTextPrimary", "#1B1B1B");
        }
        else
        {
            _summaryText.Text = "未设置";
            _summaryText.Foreground = Res("TodoTextTertiary", "#7A7A7A");
        }
    }

    private static string FormatSummary(DateTimeOffset value)
    {
        var local = value.LocalDateTime;
        var time = local.ToString("HH:mm", CultureInfo.InvariantCulture);
        return (local.Date - DateTime.Today).Days switch
        {
            0 => $"今天 {time}",
            1 => $"明天 {time}",
            _ => local.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
        };
    }

    private void ShowError(string message)
    {
        _error.Text = message;
        _error.IsVisible = true;
    }

    private void HideError()
    {
        _error.Text = string.Empty;
        _error.IsVisible = false;
    }

    private static IBrush Res(string key, string fallback)
    {
        var app = Application.Current;
        if (app?.TryGetResource(key, app.ActualThemeVariant, out var value) == true
            && value is IBrush brush)
            return brush;
        return SolidColorBrush.Parse(fallback);
    }
}
