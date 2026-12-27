using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using UniversityTodos.Models;
using UniversityTodos.Services;

namespace UniversityTodos.Views;

/// <summary>
/// 课表管理对话框：手工增删改课程 + 从 CSV/TSV 模板导入。
/// <para>
/// 支持调整窗口大小与最大化；左右分栏自适应伸缩，避免长课程名与时间控件被裁切；
/// 「新增」与「编辑」模式有明确标题、按钮文案与焦点切换。
/// </para>
/// </summary>
internal static class ScheduleManagerWindow
{
    private static IBrush Res(string key, string fallback)
    {
        var app = Application.Current;
        if (app?.TryGetResource(key, app.ActualThemeVariant, out var v) == true && v is IBrush b)
            return b;
        return SolidColorBrush.Parse(fallback);
    }

    /// <summary>返回编辑后的课表；取消返回 null。</summary>
    public static async Task<ScheduleFile?> ShowAsync(Window owner, ScheduleFile source, int term)
    {
        var file = new ScheduleFile
        {
            Items = source.Items.Select(Clone).ToList(),
            Overrides = (source.Overrides ?? []).Select(CloneOverride).ToList(),
            TotalWeeks = Math.Clamp(source.TotalWeeks <= 0 ? 20 : source.TotalWeeks, 1, Timetable.MaxWeek),
            ActiveTimetableId = string.IsNullOrWhiteSpace(source.ActiveTimetableId) ? "default" : source.ActiveTimetableId,
            Timetables = (source.Timetables ?? []).Select(t => new NamedTimetable
            {
                Id = t.Id,
                Name = t.Name,
                Term = t.Term,
                TermStartDate = t.TermStartDate,
                TotalWeeks = t.TotalWeeks,
                Items = (t.Items ?? []).Select(Clone).ToList(),
                Overrides = (t.Overrides ?? []).Select(CloneOverride).ToList(),
            }).ToList(),
            Periods = Timetable.ClonePeriods(source.Periods),
            PeriodSchedules = Timetable.NormalizePeriodSchedules(source.PeriodSchedules, source.Periods),
        };

        var searchBox = new TextBox
        {
            PlaceholderText = "按课程名、星期或地点筛选…",
            FontSize = 12,
        };
        var countLabel = new TextBlock
        {
            FontSize = 12,
            Foreground = Res("TodoTextSecondary", "#5C5C5C"),
        };
        var list = new ListBox
        {
            MinHeight = 220,
        };
        var error = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Res("TodoOverdue", "#C42B1C"),
            IsVisible = false,
        };
        var modeHint = new TextBlock
        {
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Res("TodoAccent", "#0067C0"),
            Text = "当前为新建模式：填写课程信息后点击「添加课程」。",
        };
        var formHeader = new TextBlock
        {
            Text = "新建课程",
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            Foreground = Res("TodoTextPrimary", "#1B1B1B"),
        };

        var name = new TextBox { PlaceholderText = "课程名（必填）" };
        var teacher = new TextBox { PlaceholderText = "教师（可选）" };
        var location = new TextBox { PlaceholderText = "上课地点（可选）" };
        var weekday = new ComboBox
        {
            ItemsSource = Timetable.WeekdayLabels.ToList(),
            SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var parity = new ComboBox
        {
            ItemsSource = new List<string> { "每周", "单周", "双周" },
            SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var startPeriod = new NumericUpDown
        {
            Minimum = 1,
            Maximum = Timetable.MaxPeriod,
            Value = 1,
            FormatString = "0",
            MinWidth = 108,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var endPeriod = new NumericUpDown
        {
            Minimum = 1,
            Maximum = Timetable.MaxPeriod,
            Value = 2,
            FormatString = "0",
            MinWidth = 108,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var startWeek = new NumericUpDown
        {
            Minimum = 1,
            Maximum = Timetable.MaxWeek,
            Value = 1,
            FormatString = "0",
            MinWidth = 108,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var endWeek = new NumericUpDown
        {
            Minimum = 1,
            Maximum = Timetable.MaxWeek,
            Value = 16,
            FormatString = "0",
            MinWidth = 108,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        // 使用紧凑 24 小时制文本输入替代 Avalonia 默认极宽的 TimePicker，防止小窗口/高 DPI 下溢出裁切。
        var startTime = new TextBox
        {
            PlaceholderText = "如 08:00（可空）",
            MaxLength = 5,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var endTime = new TextBox
        {
            PlaceholderText = "如 09:35（可空）",
            MaxLength = 5,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        ToolTip.SetTip(startTime, "24 小时制 HH:mm；留空则按开始节次自动推导");
        ToolTip.SetTip(endTime, "24 小时制 HH:mm；留空则按结束节次自动推导");

        var saveRow = new Button { Content = "添加课程", Classes = { "primary" }, MinWidth = 96 };
        var newRow = new Button { Content = "新建条目", Classes = { "outline" }, MinWidth = 88 };
        var editRow = new Button { Content = "编辑选中", Classes = { "outline" }, MinWidth = 84 };
        var deleteRow = new Button { Content = "删除", Classes = { "outline" }, MinWidth = 72 };
        var import = new Button { Content = "从 CSV/TSV 导入…", Classes = { "outline" }, MinWidth = 136 };
        var done = new Button { Content = "保存全部并关闭", Classes = { "primary" }, MinWidth = 124 };
        var cancel = new Button { Content = "取消", Classes = { "outline" }, MinWidth = 88 };

        string? editingId = null;
        var displayedItems = new List<ScheduleItem>();
        var suppressSelectionLoad = false;

        void RefreshList(string? selectId = null)
        {
            var kw = (searchBox.Text ?? string.Empty).Trim();
            var ordered = file.Items
                .OrderBy(i => i.Weekday)
                .ThenBy(i => i.StartPeriod)
                .ThenBy(i => i.StartWeek)
                .ThenBy(i => i.Name, StringComparer.CurrentCulture)
                .Where(i => kw.Length == 0
                    || i.Name.Contains(kw, StringComparison.OrdinalIgnoreCase)
                    || (i.Location?.Contains(kw, StringComparison.OrdinalIgnoreCase) ?? false)
                    || (i.Teacher?.Contains(kw, StringComparison.OrdinalIgnoreCase) ?? false)
                    || DisplayText(i).Contains(kw, StringComparison.OrdinalIgnoreCase))
                .ToList();

            displayedItems = ordered;
            countLabel.Text = kw.Length == 0
                ? $"课程条目（共 {file.Items.Count} 条，点击可编辑）"
                : $"筛选结果（{ordered.Count} / {file.Items.Count} 条）";

            suppressSelectionLoad = true;
            try
            {
                list.ItemsSource = ordered.Select(DisplayText).ToList();
                if (selectId is not null)
                {
                    var index = ordered.FindIndex(i => i.Id == selectId);
                    list.SelectedIndex = index;
                }
                else
                {
                    list.SelectedIndex = -1;
                }
            }
            finally
            {
                suppressSelectionLoad = false;
            }
        }

        void ResetForm(bool focusName = false, string? customHint = null)
        {
            editingId = null;
            suppressSelectionLoad = true;
            try { list.SelectedIndex = -1; }
            finally { suppressSelectionLoad = false; }

            name.Text = string.Empty;
            teacher.Text = string.Empty;
            location.Text = string.Empty;
            weekday.SelectedIndex = 0;
            startPeriod.Value = 1;
            endPeriod.Value = 2;
            startWeek.Value = 1;
            endWeek.Value = 16;
            parity.SelectedIndex = 0;
            startTime.Text = string.Empty;
            endTime.Text = string.Empty;
            error.IsVisible = false;

            formHeader.Text = "新建课程";
            saveRow.Content = "添加课程";
            modeHint.Text = customHint ?? "当前为新建模式：填写课程信息后点击「添加课程」。";
            if (focusName) name.Focus();
        }

        void LoadForm(ScheduleItem item)
        {
            editingId = item.Id;
            name.Text = item.Name;
            teacher.Text = item.Teacher ?? string.Empty;
            location.Text = item.Location ?? string.Empty;
            weekday.SelectedIndex = Math.Clamp(item.Weekday - 1, 0, 6);
            startPeriod.Value = item.StartPeriod;
            endPeriod.Value = item.EndPeriod;
            startWeek.Value = item.StartWeek;
            endWeek.Value = item.EndWeek;
            parity.SelectedIndex = item.WeekParity switch
            {
                WeekParity.Odd => 1,
                WeekParity.Even => 2,
                _ => 0,
            };
            startTime.Text = item.StartTime ?? string.Empty;
            endTime.Text = item.EndTime ?? string.Empty;
            error.IsVisible = false;

            formHeader.Text = $"编辑课程：{item.Name}";
            saveRow.Content = "保存修改";
            modeHint.Text = "修改完成后点「保存修改」；若要另增一门课请点「新建条目」。";
        }

        void ShowError(string message)
        {
            error.Text = message;
            error.IsVisible = true;
        }

        static bool TryParseHourMinute(string? raw, out string? formatted)
        {
            var text = (raw ?? string.Empty).Trim().Replace('：', ':');
            if (text.Length == 0)
            {
                formatted = null;
                return true;
            }
            if (TimeSpan.TryParseExact(text, ["h\\:mm", "hh\\:mm"], CultureInfo.InvariantCulture, out var ts)
                && ts >= TimeSpan.Zero && ts < TimeSpan.FromDays(1))
            {
                formatted = $"{ts.Hours:00}:{ts.Minutes:00}";
                return true;
            }
            formatted = null;
            return false;
        }

        async Task<bool> SaveRowAsync()
        {
            error.IsVisible = false;
            var title = name.Text?.Trim() ?? string.Empty;
            if (title.Length == 0)
            {
                ShowError("课程名不能为空。");
                name.Focus();
                return false;
            }

            var sPeriod = (int)(startPeriod.Value ?? 1);
            var ePeriod = (int)(endPeriod.Value ?? 1);
            var sWeek = (int)(startWeek.Value ?? 1);
            var eWeek = (int)(endWeek.Value ?? 1);

            if (!TryParseHourMinute(startTime.Text, out var startText))
            {
                ShowError("开始时间格式无效，请使用 24 小时制 HH:mm（例如 08:00），或留空按节次推导。");
                startTime.Focus();
                return false;
            }
            if (!TryParseHourMinute(endTime.Text, out var endText))
            {
                ShowError("结束时间格式无效，请使用 24 小时制 HH:mm（例如 09:35），或留空按节次推导。");
                endTime.Focus();
                return false;
            }

            if (startText is null || endText is null)
            {
                var fromPeriods = Timetable.ResolvePeriodTime(file.Periods, sPeriod);
                var endFromPeriods = Timetable.ResolvePeriodTime(file.Periods, ePeriod);
                if (fromPeriods is null || endFromPeriods is null)
                {
                    ShowError($"第 {sPeriod}-{ePeriod} 节不在节次时间表内，请填写开始/结束时间（HH:mm）。");
                    return false;
                }
                startText ??= fromPeriods.Value.StartTime;
                endText ??= endFromPeriods.Value.EndTime;
            }

            var isUpdate = editingId is not null;
            var item = new ScheduleItem
            {
                Id = editingId ?? Guid.NewGuid().ToString("N"),
                Name = title,
                Teacher = string.IsNullOrWhiteSpace(teacher.Text) ? null : teacher.Text.Trim(),
                Location = string.IsNullOrWhiteSpace(location.Text) ? null : location.Text.Trim(),
                Weekday = weekday.SelectedIndex + 1,
                StartPeriod = sPeriod,
                EndPeriod = ePeriod,
                StartWeek = sWeek,
                EndWeek = eWeek,
                WeekParity = parity.SelectedIndex switch
                {
                    1 => WeekParity.Odd,
                    2 => WeekParity.Even,
                    _ => WeekParity.Every,
                },
                StartTime = startText,
                EndTime = endText,
                Term = term,
            };

            try
            {
                ScheduleStore.ValidateOne(item);
            }
            catch (ArgumentException ex)
            {
                ShowError(ex.Message);
                return false;
            }

            var conflicts = FindConflicts(file.Items, item).ToList();
            if (conflicts.Count > 0)
            {
                if (owner is null) return false;
                var names = string.Join("、", conflicts.Take(3).Select(c => c.Name));
                if (!await MessageBox.ConfirmAsync(owner, "时间冲突",
                        $"「{item.Name}」与 {names} 的上课时间重叠。仍要保存吗？"))
                    return false;
            }

            var index = file.Items.FindIndex(i => i.Id == item.Id);
            if (index >= 0) file.Items[index] = item;
            else file.Items.Add(item);

            RefreshList(item.Id);
            ResetForm(focusName: false, customHint: isUpdate
                ? $"已更新「{item.Name}」，最后记得点右下角「保存全部并关闭」。"
                : $"已添加「{item.Name}」，可继续新建，或点右下角「保存全部并关闭」。");
            return true;
        }

        searchBox.TextChanged += (_, _) => RefreshList(editingId);
        list.SelectionChanged += (_, _) =>
        {
            if (suppressSelectionLoad) return;
            if (list.SelectedIndex >= 0 && list.SelectedIndex < displayedItems.Count)
                LoadForm(displayedItems[list.SelectedIndex]);
        };

        saveRow.Click += async (_, _) => await SaveRowAsync();
        newRow.Click += (_, _) => ResetForm(
            focusName: true,
            customHint: "已切换到新建模式：请填写左侧光标处的课程名并点「添加课程」。");
        editRow.Click += (_, _) =>
        {
            if (list.SelectedIndex < 0 || list.SelectedIndex >= displayedItems.Count)
            {
                ShowError("请先在左侧列表中选中一条课程。");
                return;
            }
            LoadForm(displayedItems[list.SelectedIndex]);
            name.Focus();
        };
        deleteRow.Click += async (_, _) =>
        {
            if (list.SelectedIndex < 0 || list.SelectedIndex >= displayedItems.Count) return;
            var item = displayedItems[list.SelectedIndex];
            if (!await MessageBox.ConfirmAsync(owner, "删除课程", $"确定删除「{item.Name}」吗？")) return;
            file.Items.RemoveAll(i => i.Id == item.Id);
            if (editingId == item.Id) ResetForm();
            RefreshList();
        };

        import.Click += async (_, _) =>
        {
            try
            {
                var picker = owner.StorageProvider;
                var picked = await picker.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = "选择课表模板（CSV / TSV / 文本）",
                    AllowMultiple = false,
                    FileTypeFilter =
                    [
                        new FilePickerFileType("课表模板") { Patterns = ["*.csv", "*.tsv", "*.txt"] },
                    ],
                });
                if (picked.Count == 0) return;

                await using var stream = await picked[0].OpenReadAsync();
                using var reader = new StreamReader(stream);
                var text = await reader.ReadToEndAsync();
                var rows = ScheduleImport.Parse(text, term, file.Periods);
                var valid = rows.Where(r => r.Item is not null).Select(r => r.Item!).ToList();
                var invalid = rows.Where(r => r.Item is null).ToList();

                if (valid.Count == 0 && invalid.Count == 0)
                {
                    await MessageBox.ShowAsync(owner, "导入课表", "文件里没有可用的数据行。");
                    return;
                }

                var preview = $"可导入 {valid.Count} 行，无法识别 {invalid.Count} 行。";
                if (invalid.Count > 0)
                {
                    preview += "\n\n" + string.Join("\n",
                        invalid.Take(5).Select(r => $"第 {r.RowNumber} 行：{r.Error}"))
                        + (invalid.Count > 5 ? $"\n…另有 {invalid.Count - 5} 行" : string.Empty);
                }

                if (valid.Count == 0)
                {
                    await MessageBox.ShowAsync(owner, "导入课表", preview);
                    return;
                }

                if (!await MessageBox.ConfirmAsync(owner, "导入课表", preview + "\n\n现在导入这些课程吗？"))
                    return;

                foreach (var item in valid) file.Items.Add(item);
                RefreshList();
            }
            catch (Exception ex)
            {
                await MessageBox.ShowAsync(owner, "导入失败", ex.Message);
            }
        };

        var accepted = false;
        Window? dialog = null;
        done.Click += (_, _) => { accepted = true; dialog?.Close(); };
        cancel.Click += (_, _) => dialog?.Close();

        var form = new StackPanel
        {
            Spacing = 10,
            Children =
            {
                Row("课程名", name),
                Row("教师 / 地点", PairGrid(teacher, location)),
                Row("星期 / 单双周", PairGrid(weekday, parity)),
                Row("节次（开始 ~ 结束）", RangeGrid(startPeriod, endPeriod)),
                Row("周次（开始 ~ 结束；单次课起止周填相同数字）", RangeGrid(startWeek, endWeek)),
                Row("时间（可选，24h HH:mm，留空按节次推导）", RangeGrid(startTime, endTime)),
                error,
                modeHint,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    Children = { newRow, saveRow },
                },
            },
        };

        var leftActions = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            ItemSpacing = 8,
            LineSpacing = 6,
            Children = { editRow, deleteRow, import },
        };
        var left = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto"),
            RowSpacing = 8,
        };
        Grid.SetRow(countLabel, 0);
        Grid.SetRow(searchBox, 1);
        Grid.SetRow(list, 2);
        Grid.SetRow(leftActions, 3);
        left.Children.Add(countLabel);
        left.Children.Add(searchBox);
        left.Children.Add(list);
        left.Children.Add(leftActions);

        var rightScroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new StackPanel
            {
                Spacing = 10,
                Margin = new Thickness(0, 0, 10, 0),
                Children =
                {
                    formHeader,
                    form,
                },
            },
        };
        Grid.SetColumn(rightScroll, 1);

        var body = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("1.1*,*"),
            ColumnSpacing = 20,
            Children = { left, rightScroll },
        };
        Grid.SetRow(body, 1);

        var titleBlock = new TextBlock
        {
            Text = "课表管理",
            FontSize = 17,
            FontWeight = FontWeight.SemiBold,
            Foreground = Res("TodoTextPrimary", "#1B1B1B"),
        };
        Grid.SetRow(titleBlock, 0);

        var footerBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { cancel, done },
        };
        Grid.SetRow(footerBar, 2);

        var rootGrid = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto"),
            RowSpacing = 14,
            Margin = new Thickness(22),
            Children = { titleBlock, body, footerBar },
        };

        var window = new Window
        {
            Title = "课表管理",
            Width = 920,
            Height = 600,
            MinWidth = 820,
            MinHeight = 520,
            CanResize = true,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Res("TodoDialogBackground", "#FFFFFF"),
            Icon = MessageBox.LoadIcon(),
            Content = rootGrid,
        };

        RefreshList();
        dialog = window;
        await window.ShowDialog(owner);
        return accepted ? file : null;
    }

    private static Grid PairGrid(Control left, Control right)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*"),
            ColumnSpacing = 8,
        };
        Grid.SetColumn(left, 0);
        Grid.SetColumn(right, 1);
        grid.Children.Add(left);
        grid.Children.Add(right);
        return grid;
    }

    private static Grid RangeGrid(Control start, Control end)
    {
        var tilde = new TextBlock
        {
            Text = "~",
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = Res("TodoTextSecondary", "#5C5C5C"),
        };
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,*"),
            ColumnSpacing = 8,
        };
        Grid.SetColumn(start, 0);
        Grid.SetColumn(tilde, 1);
        Grid.SetColumn(end, 2);
        grid.Children.Add(start);
        grid.Children.Add(tilde);
        grid.Children.Add(end);
        return grid;
    }

    private static Control Row(string label, Control input) => new StackPanel
    {
        Spacing = 4,
        Children =
        {
            new TextBlock
            {
                Text = label,
                FontSize = 12,
                Foreground = Res("TodoTextSecondary", "#5C5C5C"),
            },
            input,
        },
    };

    /// <summary>同一星期、节次重叠、周次区间重叠、单双周不互斥 → 冲突。</summary>
    private static IEnumerable<ScheduleItem> FindConflicts(
        IEnumerable<ScheduleItem> items, ScheduleItem candidate)
    {
        foreach (var item in items)
        {
            if (item.Id == candidate.Id) continue;
            if (item.Weekday != candidate.Weekday) continue;
            if (item.StartPeriod > candidate.EndPeriod || candidate.StartPeriod > item.EndPeriod) continue;
            if (item.StartWeek > candidate.EndWeek || candidate.StartWeek > item.EndWeek) continue;

            // 一单一双在同一区间内不会同时上课。
            if (item.WeekParity != WeekParity.Every
                && candidate.WeekParity != WeekParity.Every
                && item.WeekParity != candidate.WeekParity)
                continue;

            yield return item;
        }
    }

    private static ScheduleItem Clone(ScheduleItem item) => new()
    {
        Id = item.Id,
        Name = item.Name,
        Teacher = item.Teacher,
        Location = item.Location,
        Weekday = item.Weekday,
        StartPeriod = item.StartPeriod,
        EndPeriod = item.EndPeriod,
        StartWeek = item.StartWeek,
        EndWeek = item.EndWeek,
        WeekParity = item.WeekParity,
        StartTime = item.StartTime,
        EndTime = item.EndTime,
        Term = item.Term,
        CustomColor = item.CustomColor,
        Credit = item.Credit,
        Note = item.Note,
    };

    private static ScheduleOverride CloneOverride(ScheduleOverride ov) => new()
    {
        Id = ov.Id,
        Date = ov.Date,
        Kind = ov.Kind,
        ScheduleItemId = ov.ScheduleItemId,
        SubstituteWeekday = ov.SubstituteWeekday,
        OverrideLocation = ov.OverrideLocation,
        OverrideStartPeriod = ov.OverrideStartPeriod,
        OverrideEndPeriod = ov.OverrideEndPeriod,
        Note = ov.Note,
    };

    private static string DisplayText(ScheduleItem item)
    {
        var parity = item.WeekParity switch
        {
            WeekParity.Odd => " 单周",
            WeekParity.Even => " 双周",
            _ => string.Empty,
        };
        var weekPart = item.StartWeek == item.EndWeek
            ? $"第 {item.StartWeek} 周"
            : $"{item.StartWeek}-{item.EndWeek} 周{parity}";
        var locPart = string.IsNullOrWhiteSpace(item.Location) ? string.Empty : $" · {item.Location}";
        return $"{item.Name}｜{item.Weekday switch
        {
            1 => "周一", 2 => "周二", 3 => "周三", 4 => "周四",
            5 => "周五", 6 => "周六", 7 => "周日", _ => "?",
        }} 第 {item.StartPeriod}-{item.EndPeriod} 节 · {weekPart}{locPart}";
    }
}
