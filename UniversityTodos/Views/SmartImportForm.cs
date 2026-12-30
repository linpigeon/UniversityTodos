using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using UniversityTodos.Models;
using UniversityTodos.Services;
using UniversityTodos.ViewModels;

namespace UniversityTodos.Views;

/// <summary>
/// 微信群消息智能识别共享表单（桌面弹窗与 Android 全屏页共用）。
/// <para>
/// 支持粘贴/传入文本 → 离线本地校园规则秒级识别 + 可选 OpenAI 兼容 API（如 DeepSeek）深度识别，
/// 识别结果可逐条核对/微调并批量导入自建待办（或手动考试）。
/// </para>
/// </summary>
internal sealed class SmartImportForm
{
    private sealed class EditableItemCard
    {
        public required CheckBox IncludeCheck { get; init; }
        public required TextBox TitleBox { get; init; }
        public required TextBox LocationBox { get; init; }
        public required DateTimeField DueField { get; init; }
        public required DateTimeField RemindField { get; init; }
        public required ComboBox PriorityCombo { get; init; }
        public required TextBox TagsBox { get; init; }
        public required TextBox NoteBox { get; init; }
        public required CheckBox SaveAsExamCheck { get; init; }
        public DateTimeOffset? OriginalDueAt { get; init; }
        public DateTimeOffset? OriginalEndAt { get; init; }
    }

    private readonly MainViewModel _vm;
    private readonly bool _mobile;
    private readonly TextBox _inputBox;
    private readonly Button _pasteBtn;
    private readonly Button _localParseBtn;
    private readonly Button _aiParseBtn;
    private readonly TextBlock _engineStatusText;
    private readonly Border _warningBanner;
    private readonly TextBlock _warningText;
    private readonly StackPanel _resultsHost;
    private readonly TextBlock _emptyHint;
    private readonly TextBlock _errorText;
    private readonly Button _importBtn;
    private readonly Button _cancelBtn;

    private readonly List<EditableItemCard> _cards = [];
    private CancellationTokenSource? _aiCts;
    private bool _isSubmitted;
    private bool _userEditedCard;

    public Control View { get; }

    public IReadOnlyList<MainViewModel.SmartImportEntry>? Result { get; private set; }

    public event EventHandler? Completed;

    public SmartImportForm(MainViewModel vm, bool mobile, string? initialText = null)
    {
        _vm = vm;
        _mobile = mobile;

        _inputBox = new TextBox
        {
            Text = initialText ?? string.Empty,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = mobile ? 108 : 96,
            PlaceholderText = "粘贴微信群通知、课程群消息或辅导员通知，例如：\n「各位同学，明天下午两点半在博文楼阶梯E303开年级大会，请准时到场」",
            VerticalContentAlignment = VerticalAlignment.Top,
        };
        if (mobile)
        {
            _inputBox.Classes.Add("m3-form-input");
            _inputBox.Classes.Add("m3-form-multiline");
            _inputBox.FontSize = 14;
            _inputBox.Padding = new Thickness(12, 10);
        }

        _pasteBtn = new Button
        {
            Content = "粘贴并识别",
            Classes = { mobile ? "m3-tonal-btn" : "outline" },
            Padding = mobile ? new Thickness(12, 8) : new Thickness(10, 6),
            FontSize = mobile ? 13 : 12,
        };
        _localParseBtn = new Button
        {
            Content = "本地识别",
            Classes = { mobile ? "m3-subtle-btn" : "outline" },
            Padding = mobile ? new Thickness(12, 8) : new Thickness(10, 6),
            FontSize = mobile ? 13 : 12,
        };
        _aiParseBtn = new Button
        {
            Content = vm.CanUseAiParser ? "AI 深度识别" : "AI 识别（未配置）",
            Classes = { vm.CanUseAiParser ? "primary" : (mobile ? "m3-subtle-btn" : "outline") },
            Padding = mobile ? new Thickness(12, 8) : new Thickness(10, 6),
            FontSize = mobile ? 13 : 12,
        };

        _engineStatusText = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Res("TodoTextSecondary", "#5C5C5C"),
            IsVisible = false,
        };

        _warningText = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Res("TodoWarningForeground", "#9D5D00"),
        };
        _warningBanner = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10, 8),
            Background = Res("TodoWarningBackground", "#FFF4CE"),
            IsVisible = false,
            Child = _warningText,
        };

        _resultsHost = new StackPanel { Spacing = 10 };

        _emptyHint = new TextBlock
        {
            Text = "粘贴群消息后点击「本地识别」或「AI 深度识别」，自动提取事项、时间与地点。",
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Res("TodoTextTertiary", "#7A7A7A"),
            Margin = new Thickness(2, 4),
        };

        _errorText = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Res("TodoOverdue", "#C42B1C"),
            IsVisible = false,
        };

        _importBtn = new Button
        {
            Content = "导入待办",
            Classes = { "primary" },
            MinWidth = 104,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            IsEnabled = false,
        };
        _cancelBtn = new Button
        {
            Content = "取消",
            Classes = { mobile ? "m3-subtle-btn" : "outline" },
            MinWidth = 84,
            HorizontalContentAlignment = HorizontalAlignment.Center,
        };

        var actionWrap = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            ItemSpacing = 8,
            LineSpacing = 8,
            Children = { _pasteBtn, _localParseBtn, _aiParseBtn },
        };

        var inputCard = new Border
        {
            Classes = { "detail-card" },
            Child = new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    new TextBlock
                    {
                        Text = "群消息原文",
                        FontSize = mobile ? 13 : 12.5,
                        FontWeight = FontWeight.SemiBold,
                        Foreground = Res("TodoTextPrimary", "#1B1B1B"),
                    },
                    _inputBox,
                    actionWrap,
                    _engineStatusText,
                    _warningBanner,
                },
            },
        };

        var contentStack = new StackPanel
        {
            Spacing = 12,
            Children =
            {
                inputCard,
                _emptyHint,
                _resultsHost,
                _errorText,
            },
        };

        if (mobile)
        {
            _importBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
            _importBtn.MinHeight = 44;
            _importBtn.FontSize = 14.5;
            _cancelBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
            _cancelBtn.MinHeight = 44;
            _cancelBtn.FontSize = 14.5;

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
            backBtn.Click += (_, _) => CancelAndClose();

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
                        Text = "群消息智能识别",
                        FontSize = 20,
                        FontWeight = FontWeight.SemiBold,
                        VerticalAlignment = VerticalAlignment.Center,
                        Foreground = Res("TodoTextPrimary", "#1B1B1B"),
                    },
                },
            };
            Grid.SetColumn(topBar.Children[1], 1);

            contentStack.Margin = new Thickness(16, 8, 16, 20);
            var scroller = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = contentStack,
            };

            var footerButtons = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,12,*"),
                Children = { _cancelBtn, _importBtn },
            };
            Grid.SetColumn(_importBtn, 2);

            var footer = new Border
            {
                Padding = new Thickness(16, 12, 16, 16),
                BorderBrush = Res("TodoBorder", "#1A000000"),
                BorderThickness = new Thickness(0, 1, 0, 0),
                Background = Res("M3PageBackground", "#F5F7FA"),
                Child = footerButtons,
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
            var header = new StackPanel
            {
                Spacing = 2,
                Margin = new Thickness(22, 18, 22, 10),
                Children =
                {
                    new TextBlock
                    {
                        Text = "群消息智能识别",
                        FontSize = 17,
                        FontWeight = FontWeight.SemiBold,
                        Foreground = Res("TodoTextPrimary", "#1B1B1B"),
                    },
                    new TextBlock
                    {
                        Text = "支持微信群通知、课程群公告与多节点安排，离线本地秒级识别，可选自定义 AI 接口深度提炼。",
                        FontSize = 12,
                        TextWrapping = TextWrapping.Wrap,
                        Foreground = Res("TodoTextSecondary", "#5C5C5C"),
                    },
                },
            };

            contentStack.Margin = new Thickness(22, 4, 22, 16);
            var scroller = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = contentStack,
            };

            var footer = new Border
            {
                Padding = new Thickness(22, 12, 22, 16),
                BorderBrush = Res("TodoBorder", "#1A000000"),
                BorderThickness = new Thickness(0, 1, 0, 0),
                Child = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Children = { _cancelBtn, _importBtn },
                },
            };

            var root = new Grid
            {
                RowDefinitions = new RowDefinitions("Auto,*,Auto"),
                Children = { header, scroller, footer },
            };
            Grid.SetRow(scroller, 1);
            Grid.SetRow(footer, 2);
            View = root;
        }

        _pasteBtn.Click += async (_, _) => await PasteAndParseAsync();
        _localParseBtn.Click += (_, _) => RunLocalParse(clearWarning: true);
        _aiParseBtn.Click += async (_, _) => await RunAiParseAsync(userInitiated: true);
        _cancelBtn.Click += (_, _) => CancelAndClose();
        _importBtn.Click += (_, _) => SubmitSelected();

        if (!string.IsNullOrWhiteSpace(initialText))
        {
            RunLocalParse(clearWarning: true);
            if (_vm.CanUseAiParser)
            {
                Dispatcher.UIThread.Post(() => _ = RunAiParseAsync(userInitiated: false));
            }
        }
    }

    private async Task PasteAndParseAsync()
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(View)?.Clipboard;
            if (clipboard is null)
            {
                ShowWarning("当前环境无法访问剪贴板，请直接粘贴到上方文本框。");
                return;
            }

            var text = await clipboard.TryGetTextAsync();
            if (string.IsNullOrWhiteSpace(text))
            {
                ShowWarning("剪贴板里没有可用的纯文本内容。");
                return;
            }

            _inputBox.Text = text.Trim();
            RunLocalParse(clearWarning: true);
            if (_vm.CanUseAiParser)
                await RunAiParseAsync(userInitiated: false);
        }
        catch (Exception ex)
        {
            ShowWarning($"读取剪贴板失败：{ex.Message}");
        }
    }

    private void RunLocalParse(bool clearWarning)
    {
        CancelOngoingAi();
        if (clearWarning) HideWarning();
        _errorText.IsVisible = false;

        var raw = (_inputBox.Text ?? string.Empty).Trim();
        if (raw.Length == 0)
        {
            RenderResult(new SmartParseResult { Engine = "local", RawText = string.Empty });
            return;
        }

        var result = _vm.ParseSmartMessageLocal(raw);
        RenderResult(result);
    }

    private async Task RunAiParseAsync(bool userInitiated)
    {
        var raw = (_inputBox.Text ?? string.Empty).Trim();
        if (raw.Length == 0)
        {
            if (userInitiated) ShowWarning("请先粘贴微信群消息文本。");
            return;
        }

        if (!_vm.CanUseAiParser)
        {
            if (userInitiated)
            {
                ShowWarning("尚未启用或配置 AI API，可在「设置 → 群消息智能识别」填入 DeepSeek / 通义千问等 OpenAI 兼容密钥；当前已使用本地规则识别。");
                RunLocalParse(clearWarning: false);
            }
            return;
        }

        CancelOngoingAi();
        var cts = new CancellationTokenSource();
        _aiCts = cts;

        _aiParseBtn.IsEnabled = false;
        _aiParseBtn.Content = "AI 识别中…";
        _engineStatusText.Text = $"正在调用 AI（{_vm.AiParserModel}）深度识别…";
        _engineStatusText.IsVisible = true;
        HideWarning();

        try
        {
            var result = await _vm.ParseSmartMessageAsync(raw, preferAi: true, cts.Token);
            if (cts.IsCancellationRequested || _isSubmitted) return;

            // 若是后台自动 AI 精修且用户已经手动改过卡片内容，则不再覆盖用户的修改
            if (!userInitiated && _userEditedCard && _cards.Count > 0)
            {
                _engineStatusText.Text = "你已手动编辑识别结果，已保留当前修改。";
                return;
            }

            RenderResult(result);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!cts.IsCancellationRequested)
                ShowWarning($"AI 识别异常：{ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_aiCts, cts))
            {
                _aiParseBtn.IsEnabled = true;
                _aiParseBtn.Content = _vm.CanUseAiParser ? "AI 深度识别" : "AI 识别（未配置）";
            }
        }
    }

    private void RenderResult(SmartParseResult result)
    {
        _cards.Clear();
        _resultsHost.Children.Clear();
        _userEditedCard = false;
        _errorText.IsVisible = false;

        if (!string.IsNullOrWhiteSpace(result.Warning))
            ShowWarning(result.Warning);
        else
            HideWarning();

        if (result.Items.Count == 0)
        {
            _emptyHint.Text = string.IsNullOrWhiteSpace(result.RawText)
                ? "粘贴群消息后点击「本地识别」或「AI 深度识别」，自动提取事项、时间与地点。"
                : "暂未从这段文字中识别出明确事项，可尝试补充时间/地点信息或点击「AI 深度识别」。";
            _emptyHint.IsVisible = true;
            _engineStatusText.IsVisible = false;
            UpdateImportButtonState();
            return;
        }

        _emptyHint.IsVisible = false;
        var engineLabel = result.Engine switch
        {
            "ai" => $"AI 深度识别（{result.Model ?? _vm.AiParserModel}）",
            "neural+local" => NeuralMessageTagger.Default?.FormatVersion == 2
                ? "端侧中文 BERT 神经引擎 + 规则换算"
                : "端侧轻量神经引擎 + 规则换算",
            _ => "离线本地规则引擎",
        };
        _engineStatusText.Text = $"{engineLabel} · 耗时 {result.ElapsedMs} ms · 共识别 {result.Items.Count} 项（可核对微调后导入）";
        _engineStatusText.IsVisible = true;

        var multi = result.Items.Count > 1;
        for (var i = 0; i < result.Items.Count; i++)
        {
            var item = result.Items[i];
            var cardUi = BuildEditableCard(item, i, multi);
            _resultsHost.Children.Add(cardUi);
        }

        UpdateImportButtonState();
    }

    private Control BuildEditableCard(SmartParsedTodo item, int index, bool showIndexHeader)
    {
        var includeCheck = new CheckBox
        {
            IsChecked = true,
            Content = showIndexHeader ? $"事项 {index + 1}" : "导入此事项",
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
        };
        includeCheck.IsCheckedChanged += (_, _) => UpdateImportButtonState();

        var titleBox = new TextBox
        {
            Text = item.Title,
            PlaceholderText = "待办标题",
            MaxLength = 200,
        };
        StyleInput(titleBox, _mobile);
        var initialTitle = item.Title;
        titleBox.TextChanged += (_, _) =>
        {
            if (titleBox.IsFocused && !string.Equals(titleBox.Text, initialTitle, StringComparison.Ordinal))
                _userEditedCard = true;
        };

        var locationBox = new TextBox
        {
            Text = item.Location ?? string.Empty,
            PlaceholderText = "可选，如：博文楼 E303 / 腾讯会议",
            MaxLength = 120,
        };
        StyleInput(locationBox, _mobile);
        var initialLocation = item.Location ?? string.Empty;
        locationBox.TextChanged += (_, _) =>
        {
            if (locationBox.IsFocused && !string.Equals(locationBox.Text, initialLocation, StringComparison.Ordinal))
                _userEditedCard = true;
        };

        var now = DateTime.Now;
        var dueField = new DateTimeField(
            "时间",
            item.DueAt,
            initiallySet: item.DueAt is not null,
            now.Date.AddDays(1),
            new TimeSpan(9, 0, 0),
            $"SmartDue{index}",
            _mobile);

        var remindField = new DateTimeField(
            "提醒时间",
            item.RemindAt,
            initiallySet: item.RemindAt is not null,
            now.Date.AddDays(1),
            new TimeSpan(8, 30, 0),
            $"SmartRemind{index}",
            _mobile);

        var priorityCombo = new ComboBox
        {
            ItemsSource = new List<string> { "高", "普通", "低" },
            SelectedIndex = item.Priority switch
            {
                TodoPriority.High => 0,
                TodoPriority.Low => 2,
                _ => 1,
            },
            MinWidth = 110,
        };

        var tagsBox = new TextBox
        {
            Text = string.Join(", ", item.Tags),
            PlaceholderText = "用逗号分隔，例如：会议, 群通知",
        };
        StyleInput(tagsBox, _mobile);
        var initialTags = string.Join(", ", item.Tags);
        tagsBox.TextChanged += (_, _) =>
        {
            if (tagsBox.IsFocused && !string.Equals(tagsBox.Text, initialTags, StringComparison.Ordinal))
                _userEditedCard = true;
        };

        var noteBox = new TextBox
        {
            Text = item.Note ?? string.Empty,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = _mobile ? 76 : 62,
            PlaceholderText = "备注（默认保留原文）",
            VerticalContentAlignment = VerticalAlignment.Top,
        };
        StyleInput(noteBox, _mobile, multiline: true);
        var initialNote = item.Note ?? string.Empty;
        noteBox.TextChanged += (_, _) =>
        {
            if (noteBox.IsFocused && !string.Equals(noteBox.Text, initialNote, StringComparison.Ordinal))
                _userEditedCard = true;
        };

        var saveAsExamCheck = new CheckBox
        {
            IsChecked = item.LooksLikeExam && item.DueAt is not null,
            Content = "保存为手动考试（同步显示在考试页与待办）",
            FontSize = 12,
            IsVisible = item.LooksLikeExam,
        };

        var headerRow = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            ItemSpacing = 8,
            LineSpacing = 4,
            Children = { includeCheck },
        };

        if (!string.IsNullOrWhiteSpace(item.MatchedTimeHint))
        {
            headerRow.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(999),
                Padding = new Thickness(8, 2),
                Background = Res("TodoAccentSoft", "#E6F1FC"),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = $"时间线索：{item.MatchedTimeHint}",
                    FontSize = 11,
                    Foreground = Res("TodoAccent", "#005FB8"),
                },
            });
        }

        if (item.DueAt is { } start && item.EndAt is { } end)
        {
            headerRow.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(999),
                Padding = new Thickness(8, 2),
                Background = Res("TodoHover", "#10000000"),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = $"时段：{start:HH:mm}–{end:HH:mm}",
                    FontSize = 11,
                    Foreground = Res("TodoTextSecondary", "#5C5C5C"),
                },
            });
        }

        var stack = new StackPanel
        {
            Spacing = _mobile ? 10 : 8,
            Children =
            {
                headerRow,
                Field("事项标题", titleBox, _mobile),
                Field("地点", locationBox, _mobile),
                Field("时间 / 截止", dueField.View, _mobile),
                Field("提醒时间（可选）", remindField.View, _mobile),
                Field("优先级", priorityCombo, _mobile),
                Field("标签", tagsBox, _mobile),
                Field("备注", noteBox, _mobile),
                saveAsExamCheck,
            },
        };

        _cards.Add(new EditableItemCard
        {
            IncludeCheck = includeCheck,
            TitleBox = titleBox,
            LocationBox = locationBox,
            DueField = dueField,
            RemindField = remindField,
            PriorityCombo = priorityCombo,
            TagsBox = tagsBox,
            NoteBox = noteBox,
            SaveAsExamCheck = saveAsExamCheck,
            OriginalDueAt = item.DueAt,
            OriginalEndAt = item.EndAt,
        });

        return new Border
        {
            Classes = { "detail-card" },
            Child = stack,
        };
    }

    private void UpdateImportButtonState()
    {
        var selectedCount = _cards.Count(c => c.IncludeCheck.IsChecked == true);
        _importBtn.IsEnabled = selectedCount > 0 && !_isSubmitted;
        _importBtn.Content = selectedCount > 1 ? $"导入待办（{selectedCount} 项）" : "导入待办";
    }

    private void SubmitSelected()
    {
        if (_isSubmitted) return;
        _errorText.IsVisible = false;

        var entries = new List<MainViewModel.SmartImportEntry>();
        for (var i = 0; i < _cards.Count; i++)
        {
            var card = _cards[i];
            if (card.IncludeCheck.IsChecked != true) continue;

            var title = (card.TitleBox.Text ?? string.Empty).Trim();
            if (title.Length == 0)
            {
                Fail($"第 {i + 1} 项标题不能为空。");
                return;
            }

            if (!card.DueField.TryGetValue(out var dueAt, out var dueErr))
            {
                Fail($"第 {i + 1} 项：{dueErr}");
                return;
            }

            if (!card.RemindField.TryGetValue(out var remindAt, out var remErr))
            {
                Fail($"第 {i + 1} 项：{remErr}");
                return;
            }

            if (remindAt is { } ra && dueAt is { } da && ra > da)
            {
                Fail($"第 {i + 1} 项提醒时间不能晚于事项时间。");
                return;
            }

            var priority = card.PriorityCombo.SelectedIndex switch
            {
                0 => TodoPriority.High,
                2 => TodoPriority.Low,
                _ => TodoPriority.Normal,
            };

            DateTimeOffset? endAt = null;
            if (card.OriginalEndAt is { } origEnd && card.OriginalDueAt is { } origDue && dueAt is { } newDue)
            {
                var duration = origEnd - origDue;
                if (duration > TimeSpan.Zero && duration <= TimeSpan.FromHours(12))
                    endAt = newDue + duration;
            }

            var location = string.IsNullOrWhiteSpace(card.LocationBox.Text) ? null : card.LocationBox.Text.Trim();
            var note = string.IsNullOrWhiteSpace(card.NoteBox.Text) ? null : card.NoteBox.Text.Trim();
            var tags = (card.TagsBox.Text ?? string.Empty)
                .Split([',', '，', ';', '；'], StringSplitOptions.RemoveEmptyEntries)
                .Select(t => t.Trim())
                .Where(t => t.Length > 0)
                .ToList();

            var draft = new MainViewModel.ManualTodoDraft(
                title,
                dueAt,
                priority,
                tags,
                note,
                remindAt,
                location,
                endAt);
            entries.Add(new MainViewModel.SmartImportEntry(draft, card.SaveAsExamCheck.IsChecked == true));
        }

        if (entries.Count == 0)
        {
            Fail("请至少勾选一项要导入的待办。");
            return;
        }

        CancelOngoingAi();
        _isSubmitted = true;
        _importBtn.IsEnabled = false;
        _cancelBtn.IsEnabled = false;
        Result = entries;
        Completed?.Invoke(this, EventArgs.Empty);
    }

    private void CancelAndClose()
    {
        if (_isSubmitted) return;
        CancelOngoingAi();
        _isSubmitted = true;
        _importBtn.IsEnabled = false;
        _cancelBtn.IsEnabled = false;
        Result = null;
        Completed?.Invoke(this, EventArgs.Empty);
    }

    private void CancelOngoingAi()
    {
        if (_aiCts is { } cts)
        {
            _aiCts = null;
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
    }

    private void Fail(string msg)
    {
        _errorText.Text = msg;
        _errorText.IsVisible = true;
    }

    private void ShowWarning(string msg)
    {
        _warningText.Text = msg;
        _warningBanner.IsVisible = true;
    }

    private void HideWarning()
    {
        _warningBanner.IsVisible = false;
        _warningText.Text = string.Empty;
    }

    private static void StyleInput(TextBox box, bool mobile, bool multiline = false)
    {
        if (!mobile) return;
        box.Classes.Add("m3-form-input");
        if (multiline)
        {
            box.Classes.Add("m3-form-multiline");
            box.Padding = new Thickness(12, 10);
        }
        else
        {
            box.MinHeight = 44;
            box.Padding = new Thickness(12, 8);
        }
        box.FontSize = 14;
    }

    private static Control Field(string label, Control input, bool mobile) => new StackPanel
    {
        Spacing = mobile ? 5 : 4,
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

    private static IBrush Res(string key, string fallback)
    {
        var app = Application.Current;
        if (app?.TryGetResource(key, app.ActualThemeVariant, out var v) == true && v is IBrush b)
            return b;
        return SolidColorBrush.Parse(fallback);
    }
}
