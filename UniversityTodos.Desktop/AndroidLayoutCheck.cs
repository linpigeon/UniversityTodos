using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using UniversityTodos.Models;
using UniversityTodos.ViewModels;
using UniversityTodos.Views;

namespace UniversityTodos.Desktop;

/// <summary>
/// Android 手机尺寸的**界面遮挡审计**（<c>--androidcheck &lt;outDir&gt;</c>）。
/// <para>
/// 存在的理由：本项目反复栽在同一类问题上——「某个控件铺满整行时压住了旁边的列」。
/// 实测踩到过的：课表空状态提示压住节次刻度与星期列头、工具栏按钮被挤出屏幕、
/// 列表行徽标被标题盖住。这些**数据层断言不出来，桌面 1180x760 也复现不了**，
/// 只有「在手机宽度下渲染并量坐标」才看得见。
/// </para>
/// <para>
/// 做法：把移动外壳（<see cref="MainView"/> + <see cref="App.MobileShellFactory"/>，
/// 与 Android 头走同一条路径）放进一个指定尺寸的窗口，逐屏渲染成 PNG，
/// 同时遍历可视树量出三类越界：
/// <list type="number">
///   <item>视口越界：控件落在窗口矩形之外（被屏幕裁掉）。</item>
///   <item>祖先裁剪：控件超出最近的 <c>ClipToBounds</c> 祖先（被容器裁掉）。
///       落在 <see cref="ScrollViewer"/> 里的内容不算——那是滚动，不是缺陷。</item>
///   <item>文字截断：<see cref="TextBlock"/> 的实测内容尺寸大于被分配到的尺寸
///       （不换行的长文本会被裁成半句，且没有任何省略号提示）。</item>
/// </list>
/// </para>
/// <para>
/// 与 <c>--selfcheck</c> 的分工：那边验「XAML/绑定能不能建起来」，这边验
/// <b>「在 360dp 宽的手机上谁压住了谁」</b>。
/// </para>
/// </summary>
internal static class AndroidLayoutCheck
{
    // ---------------- 缺陷模型 ----------------

    private enum Severity
    {
        /// <summary>内容被裁掉或超出屏幕：用户看不到完整内容。</summary>
        Error,

        /// <summary>叠在别的元素上：能看到，但读不清。</summary>
        Warning,
    }

    private sealed record Defect(Severity Severity, string State, string Where, string What);

    /// <summary>一节审计（一个屏幕状态）的渲染结果。</summary>
    private sealed record Sheet(int Width, int Height, string State, string Path, IReadOnlyList<Defect> Defects);

    // ---------------- 屏幕状态 ----------------

    /// <summary>
    /// 一个待审计的屏幕状态。
    /// </summary>
    /// <param name="Name">用于文件名与报告，ASCII 短名。</param>
    /// <param name="Description">中文说明，写进报告。</param>
    /// <param name="Apply">把 ViewModel 置成该状态（在窗口显示后调用，与用户操作路径一致）。</param>
    /// <param name="NeedsWebView">该状态会实例化原生 WebView，需要额外等待其适配器就绪。</param>
    /// <param name="AfterShown">可选：窗口显示后再触发的二级菜单 / 弹窗 / 折叠面板交互。</param>
    private sealed record ScreenState(
        string Name,
        string Description,
        Action<MainViewModel> Apply,
        bool NeedsWebView = false,
        Action<Control, Window, MainViewModel>? AfterShown = null);

    // ---------------- 入口 ----------------

    /// <summary>
    /// 跑一遍审计。返回进程退出码：0 = 无缺陷，2 = 有缺陷，1 = 抛异常。
    /// </summary>
    public static int Run(string outDir, bool includeWebViewStates, bool includeDesktopShell)
    {
        Console.OutputEncoding = Encoding.UTF8;

        App.DeferInitialLoad = true;
        App.MobileShellFactory = () => new MobileShellView();
        // 与 AndroidApp 完全相同的主题钩子：审计必须真实覆盖 MaterialTheme + MobileTheme，
        // 否则截图验到的是桌面 Fluent 样式，对 Android 上线界面没有说服力。
        App.MobileThemeHook = MobileMaterialTheme.Apply;

        var builder = Program.BuildAvaloniaApp();
        builder.SetupWithoutStarting();

        var app = (App)Application.Current!;
        var vm = app.ViewModel ?? throw new InvalidOperationException("App 没有创建 ViewModel");

        // 用样本数据渲染：审计要看的正是「长课程名 / 多徽标 / 跨节次课块」这些
        // 真正把布局撑破的内容。没有数据时列表只有空状态，等于什么都没测。
        // （实际注入在 ResetState 里逐屏做——见那里的注释。）
        vm.State = AppState.Ready;

        Directory.CreateDirectory(outDir);

        var sizes = ParseSizes();
        var sheets = new List<Sheet>();
        var fatal = new List<string>();
        var navChecks = new List<string>();

        try
        {
            AuditShell(vm, mobile: true, sizes, outDir, includeWebViewStates, sheets, fatal);

            // 深色主题单独补一张主流尺寸列表截图：浅色通过不代表 Material 的深色配色正确。
            AuditDarkList(vm, new Size(393, 851), outDir, sheets, fatal);

            if (includeDesktopShell)
            {
                // 960 覆盖最小桌面尺寸，1440 额外覆盖水电费等宽屏双栏页面。
                // 注意：审计里**直接构造 TodoShellView**，不走 MainView 的工厂——
                // 工厂是应用启动时读一次的静态字段，同一进程里第二次审计拿到的
                // 还是上一次那个外壳（实测这里踩过：桌面那轮量的是移动外壳）。
                AuditShell(vm, mobile: false, [new Size(960, 760), new Size(1440, 900)], outDir, false, sheets, fatal);
            }

            // 放在所有截图之后：这里会调用 OnNavChanged 改 EmptyMessage，
            // 提前跑会让后面的桌面空状态屏继承「还没有雨课堂账号…」这句长文案。
            RunMobileNavSelfCheck(vm, navChecks, fatal);
        }
        catch (Exception ex)
        {
            Console.WriteLine("审计过程中抛出异常：");
            Console.WriteLine(ex);
            return 1;
        }

        var report = BuildReport(sheets, fatal, navChecks);
        var reportPath = Path.Combine(outDir, "android-layout-report.md");
        File.WriteAllText(reportPath, report, Encoding.UTF8);
        Console.WriteLine(report);
        Console.WriteLine($"报告：{reportPath}");

        var errors = sheets.SelectMany(s => s.Defects).Count(d => d.Severity == Severity.Error);
        return errors == 0 && fatal.Count == 0 ? 0 : 2;
    }

    /// <summary>视口尺寸。仅保留主流现代手机竖屏尺寸（360x780 标准紧凑安卓屏、393x851 主流全面屏），不再覆盖已淘汰的 320 极窄屏。</summary>
    private static IReadOnlyList<Size> ParseSizes()
    {
        var raw = Environment.GetEnvironmentVariable("ANDROIDCHECK_SIZES");
        if (string.IsNullOrWhiteSpace(raw))
            return [new Size(360, 780), new Size(393, 851)];

        var list = new List<Size>();
        foreach (var part in raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var wh = part.Split('x', 'X');
            if (wh.Length == 2
                && double.TryParse(wh[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var w)
                && double.TryParse(wh[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var h))
            {
                list.Add(new Size(w, h));
            }
        }

        return list.Count > 0 ? list : [new Size(360, 780)];
    }

    /// <summary>
    /// 深色主题的列表截图。浅色通过不代表 Material 的深色配色没问题：
    /// 主题切换走生产同一条 <see cref="MainViewModel.ThemeModeIndex"/> 路径，
    /// MaterialTheme 的 BaseTheme=Inherit 会跟随 RequestedThemeVariant。
    /// 跑完恢复用户原来的主题设置。
    /// </summary>
    private static void AuditDarkList(
        MainViewModel vm, Size size, string outDir, List<Sheet> sheets, List<string> fatal)
    {
        var previous = vm.ThemeModeIndex;
        try
        {
            vm.ThemeModeIndex = 1;
            Pump(4);

            var state = new ScreenState("list-dark", "待办列表（深色主题 / Material 配色）", _ => { });
            sheets.Add(RenderOne(vm, state, size, outDir, v => new MainView { DataContext = v }));
        }
        catch (Exception ex)
        {
            fatal.Add($"深色列表 {size.Width:0}x{size.Height:0}：{ex.GetType().Name} {ex.Message}");
        }
        finally
        {
            vm.ThemeModeIndex = previous;
            Pump(2);
        }
    }

    /// <summary>
    /// 底部导航的真实 UI 事件自检：构造移动外壳后**实际点击**四个按钮，
    /// 断言 SelectedNav / SettingsOpen / TimetableOpen 与 selected class，
    /// 再用 <see cref="TopLevel.BackRequestedEvent"/> 走一遍原来的返回逻辑。
    /// 只构造按钮不点击是测不到 CodeBehind 接线的。
    /// </summary>
    private static void RunMobileNavSelfCheck(
        MainViewModel vm, List<string> checks, List<string> fatal)
    {
        ResetState(vm);
        vm.NavigateToPlatform(MainViewModel.NavKeyYkt, MainViewModel.SubTabHomework);
        vm.SettingsOpen = false;
        vm.TimetableOpen = false;
        vm.ElectricityOpen = false;
        vm.DrawerOpen = false;
        vm.SelectedItem = null;

        var shell = new MobileShellView { DataContext = vm };
        var window = new Window
        {
            Width = 400,
            Height = 820,
            CanResize = false,
            ShowInTaskbar = false,
            Background = Brushes.White,
            Content = shell,
            DataContext = vm,
        };

        var failures = 0;
        void Check(bool ok, string what)
        {
            checks.Add($"{(ok ? "PASS" : "FAIL")} · {what}");
            if (!ok) failures++;
        }

        try
        {
            window.Show();
            Pump(6);

            var todo = Find("TodoNavButton");
            var timetable = Find("TimetableNavButton");
            var electricity = Find("ElectricityNavButton");
            var settings = Find("SettingsNavButton");

            Button Find(string name) => shell.FindControl<Button>(name)
                ?? throw new InvalidOperationException($"找不到底部导航按钮 {name}");

            void Click(Button button)
            {
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Pump(2);
            }

            void Back()
            {
                window.RaiseEvent(new RoutedEventArgs(TopLevel.BackRequestedEvent));
                Pump(2);
            }

            static bool Selected(Button button) => button.Classes.Contains("selected");

            Check(Selected(todo) && !Selected(timetable) && !Selected(settings)
                  && vm.SelectedNav?.Key == MainViewModel.NavKeyYkt,
                "初始：雨课堂平台页下「待办」选中（课表/设置未选中）");

            Click(todo);
            Check(vm.SelectedNav?.Key == "myday" && !vm.SettingsOpen && !vm.TimetableOpen
                  && Selected(todo) && !Selected(timetable) && !Selected(settings),
                "点击「待办」：映射到 SelectedNav=myday，待办按钮选中");

            // 任意平台或列表筛选（不只 myday）都应保持待办选中。
            vm.NavigateToPlatform(MainViewModel.NavKeyChaoxing, MainViewModel.SubTabHomework);
            Pump(2);
            Check(vm.SelectedNav?.Key == MainViewModel.NavKeyChaoxing
                  && Selected(todo) && !Selected(timetable) && !Selected(settings),
                "切到学习通平台页：待办按钮仍选中");

            Click(timetable);
            Check(vm.TimetableOpen && vm.SelectedNav?.Key == "timetable"
                  && Selected(timetable) && !Selected(todo) && !Selected(settings),
                "点击「课表」：TimetableOpen=true，课表按钮选中");

            Click(settings);
            Check(vm.SettingsOpen && !vm.TimetableOpen && vm.SelectedNav?.Key == MainViewModel.NavKeyChaoxing
                  && Selected(settings) && !Selected(todo) && !Selected(timetable)
                  && vm.SettingsMobileAtHub,
                "点击「设置」：打开移动端独立设置主页（MobileSettingsView）并选中设置按钮");

            var mobileSettings = shell.GetVisualDescendants().OfType<MobileSettingsView>().FirstOrDefault();
            Check(mobileSettings is not null && !mobileSettings.GetVisualDescendants().OfType<Expander>().Any(),
                "移动端设置视图与电脑端解耦：使用 MobileSettingsView 且不含电脑端折叠下拉框（Expander）");

            vm.OpenMobileSettingsPage(MobileSettingsPage.Appearance);
            Pump(2);
            Check(vm.SettingsMobileInSubpage && vm.IsMobileSettingsAppearance && !vm.SettingsMobileAtHub,
                "点击设置分组项：直达「外观与壁纸」扁平子页");

            Back();
            Check(vm.SettingsOpen && vm.SettingsMobileAtHub,
                "设置子页按返回：回到移动端设置分组主页");

            Back();
            Check(!vm.SettingsOpen && vm.SelectedNav?.Key == MainViewModel.NavKeyChaoxing
                  && Selected(todo) && !Selected(settings) && !Selected(timetable),
                "设置主页按返回：关闭设置，待办按钮恢复选中");

            Click(timetable);
            Back();
            Check(!vm.TimetableOpen && vm.SelectedNav?.Key == MainViewModel.NavKeyChaoxing
                  && Selected(todo) && !Selected(timetable),
                "再进课表后返回：关闭课表，待办按钮恢复选中");

            Click(electricity);
            Check(vm.ElectricityOpen && vm.SelectedNav?.Key == "electricity"
                  && Selected(electricity) && !Selected(todo) && !Selected(timetable) && !Selected(settings),
                "点击「电费」：ElectricityOpen=true，电费按钮选中");

            Back();
            Check(!vm.ElectricityOpen && vm.SelectedNav?.Key == MainViewModel.NavKeyChaoxing
                  && Selected(todo) && !Selected(electricity),
                "电费页返回：关闭电费页并恢复原平台页");

            Click(todo);
            Check(vm.SelectedNav?.Key == "myday" && Selected(todo) && !Selected(timetable),
                "点击「待办」：再次映射到 SelectedNav=myday");

            // 经过浅色 → 深色 → 浅色多次切换后，主题样式仍应只有一份。
            var styles = Application.Current!.Styles;
            var materialCount = styles.Count(
                s => s.GetType().FullName == "Material.Styles.Themes.MaterialTheme");
            var mobileCount = styles.OfType<UniversityTodos.Styles.MobileTheme>().Count();
            Check(materialCount == 1 && mobileCount == 1,
                $"主题多次切换后未叠加样式：MaterialTheme={materialCount}，MobileTheme={mobileCount}");
        }
        catch (Exception ex)
        {
            checks.Add($"FAIL · 自检异常：{ex.GetType().Name} {ex.Message}");
            failures++;
        }
        finally
        {
            window.Close();
            Pump(2);
        }

        if (failures > 0)
            fatal.Add($"底部导航自检失败 {failures} 项（明细见报告「底部导航自检」）");
    }

    // ---------------- 外壳与逐屏渲染 ----------------

    private static void AuditShell(
        MainViewModel vm, bool mobile, IReadOnlyList<Size> sizes, string outDir,
        bool includeWebViewStates, List<Sheet> sheets, List<string> fatal)
    {
        // 外壳在 MainView 构造时就读掉了工厂，之后改工厂也影响不到已建好的视图。
        // 所以这里**直接把外壳控件构造出来**交给审计：移动端要的是 MainView
        // （Android 上就是它，里面还包着壁纸层与 ShellHost），桌面端要的是
        // TodoShellView 本身——用 MainView 会在同一进程里拿到上一次设的移动外壳。
        Func<MainViewModel, Control> build = mobile
            ? v => new MainView { DataContext = v }
            : v => new TodoShellView { DataContext = v };

        var states = BuildStates(includeWebViewStates);

        foreach (var size in sizes)
        {
            foreach (var state in states)
            {
                try
                {
                    sheets.Add(RenderOne(vm, state, size, outDir, build));
                }
                catch (Exception ex)
                {
                    // 单个状态失败不能终止整轮审计：WebView 状态在无头环境里本来就
                    // 可能建不起来，而其余屏幕仍然要看。
                    fatal.Add($"{(mobile ? "移动" : "桌面")} {size.Width:0}x{size.Height:0} {state.Name}：{ex.GetType().Name} {ex.Message}");
                }
            }
        }
    }

    private static Sheet RenderOne(
        MainViewModel vm, ScreenState state, Size size, string outDir, Func<MainViewModel, Control> build)
    {
        ResetState(vm);
        state.Apply(vm);

        var view = build(vm);

        // **用一个固定尺寸的框把视口钉死**，而不是直接给窗口设 Width/Height。
        // 直接设窗口尺寸会被平台的 DPI 取整改掉（实测 393x851 变成了 393.6x851.2），
        // 于是每个控件都"超出窗口 0.6dp"，报告被噪声淹没。
        // 框自己 Width/Height 固定 + ClipToBounds，量出来就是要求的那个尺寸；
        // 窗口给大一圈，纯粹当外壳。
        var frame = new Border
        {
            Width = size.Width,
            Height = size.Height,
            ClipToBounds = true,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
            Background = Brushes.White,
            Child = new Panel { Children = { view } },
            DataContext = vm,
        };

        // 探测框放进一个显式行列的 Grid，而不是直接当窗口内容：
        // 直接当内容时窗口的 ContentPresenter 会**用无穷大去测量**它，
        // 于是框里的 Grid（桌面外壳就是 Grid）按无穷宽度分配列宽，
        // 量出来的布局与真实窗口完全不是一回事
        //（实测：960 宽下 TodoDetailView 被放到 x=952，报「超出视口 272dp」的假缺陷）。
        var root = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions($"{size.Width:0},*"),
            RowDefinitions = new RowDefinitions($"{size.Height:0},*"),
            DataContext = vm,
        };
        root.Children.Add(frame);

        var window = new Window
        {
            Width = size.Width + 80,
            Height = size.Height + 80,
            CanResize = false,
            ShowInTaskbar = false,
            Background = Brushes.White,
            Content = root,
            DataContext = vm,
        };

        try
        {
            window.Show();
            Pump(state.NeedsWebView ? 40 : 6);
            Pump(3);

            if (state.Name is "electricity" or "water")
            {
                var descendants = view.GetVisualDescendants().ToArray();
                var scroller = descendants.OfType<ScrollViewer>()
                    .FirstOrDefault(sv => sv.Name == "UtilityScrollViewer")
                    ?? throw new InvalidOperationException("水电费页缺少统一滚动容器");
                if (state.Name == "water")
                {
                    var configButton = descendants.OfType<Button>()
                        .FirstOrDefault(button => button.Name == "ConfigViewButton");
                    if (configButton?.IsVisible == true)
                        configButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    else
                        scroller.ScrollToEnd();
                }
                else
                {
                    scroller.Offset = new Vector(0, 0);
                }
                Pump(3);
            }

            if (state.Name == "myday" && view is MainView)
            {
                var descendants = view.GetVisualDescendants().ToArray();
                var overview = descendants.OfType<Grid>()
                    .FirstOrDefault(g => g.Name == "TodayOverviewPanel")
                    ?? throw new InvalidOperationException("我的一天缺少今日课程与水电总览");
                var todos = descendants.OfType<ItemsControl>()
                    .FirstOrDefault(items => items.Name == "TodoItemsControl")
                    ?? throw new InvalidOperationException("我的一天缺少虚拟化待办列表");
                if (overview.GetVisualDescendants().OfType<ScrollViewer>()
                    .Any(sv => sv.VerticalScrollBarVisibility != ScrollBarVisibility.Disabled))
                {
                    throw new InvalidOperationException("移动端总览仍保留独立竖向滚动区");
                }
                if (todos.ItemsPanelRoot is not VirtualizingStackPanel)
                    throw new InvalidOperationException("待办列表未使用 VirtualizingStackPanel 真虚拟化");
                var listScroller = descendants.OfType<ScrollViewer>()
                    .FirstOrDefault(sv => sv.Name == "TodoItemsScroller")
                    ?? todos.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault()
                    ?? throw new InvalidOperationException("我的一天待办列表缺少内置虚拟化滚动容器");
                if (listScroller.Extent.Height <= listScroller.Viewport.Height)
                    throw new InvalidOperationException("审计样本未形成可滚动的今日待办内容");
                listScroller.ScrollToEnd();
                Pump(3);
                if (listScroller.Offset.Y <= 0)
                    throw new InvalidOperationException("虚拟化待办列表无法向下滑动");
                listScroller.Offset = new Vector(0, 0);
                Pump(3);
            }

            if (state.AfterShown is not null)
            {
                state.AfterShown(view, window, vm);
                Pump(5);
            }

            var defects = Inspect(frame, window, state).ToList();

            if (DebugEnabled)
            {
                DumpState(state, size, frame, vm, view);
            }

            var file = Path.Combine(outDir, $"{state.Name}-{(int)size.Width}x{(int)size.Height}.png");
            var pixel = new PixelSize((int)Math.Round(size.Width), (int)Math.Round(size.Height));
            using (var bitmap = new RenderTargetBitmap(pixel, new Vector(96, 96)))
            {
                bitmap.Render(frame);
                bitmap.Save(file, PngBitmapEncoderOptions.Default);
            }

            return new Sheet((int)size.Width, (int)size.Height, state.Name, file, defects);
        }
        finally
        {
            window.Close();
            Pump(2);
        }
    }

    /// <summary>把 ViewModel 复位到「刚进主界面」的干净状态，避免上一屏的残留串味。</summary>
    private static void ResetState(MainViewModel vm)
    {
        vm.SettingsOpen = false;
        vm.TimetableOpen = false;
        vm.ExamInfoOpen = false;
        vm.YktPptOpen = false;
        vm.ExamSectionIndex = 0;
        vm.ElectricityOpen = false;
        vm.DrawerOpen = false;
        vm.QuickLinksExpanded = false;
        vm.LoginPageOpen = null;
        vm.ExamWebUrl = null;
        vm.JwImportOpen = false;
        vm.AdaptFeedback.Close();
        vm.OnboardingOpen = false;
        vm.SelectedNav = vm.NavItems[0];
        vm.SelectedItem = null;
        vm.List.ClearCourseSelection();
        vm.IsBusy = false;
        vm.HasWarnings = false;
        vm.WarningText = string.Empty;
        vm.AuthWarning = string.Empty;
        vm.SearchText = string.Empty;

        // **每屏都要重灌样本数据**：`list-empty` 那一屏会把列表清空，
        // 而它跑完之后所有后续屏幕都只剩空状态（实测：只有第一屏有列表行，
        // 其余 12 屏全在测「空列表」——审计看起来跑了 13 屏，实际只测了 1 屏）。
        SeedForAudit(vm);

        // 课表数据同理每次都重灌：网格宽度依赖上一屏的窗口尺寸，
        // 重灌才能保证这一屏是按当前尺寸重算的。
        vm.LoadScheduleForCheck(SampleSchedule());
        vm.Timetable.HasTermAnchor = false;   // 与用户截图一致：未设学期第一周，列头无日期
        vm.Timetable.SelectedBlock = null;
        vm.Timetable.ShowOtherWeeks = false;
        vm.Timetable.ShowWeekend = true;

        vm.Electricity.Rooms =
        [
            new ElectricityRoom { RoomName = "桃李园 1 栋 501", RoomVerify = "room-1", Odd = 8.5, Use = 126.3, Status = 1 },
            new ElectricityRoom { RoomName = "榕园 3 栋 208", RoomVerify = "room-2", Odd = 36.8, Use = 89.4, Status = 1 },
        ];
        vm.Electricity.SelectedRoom = vm.Electricity.Rooms[0];
        vm.Electricity.ApplyUsageSnapshotsForCheck(
        [
            new ElectricityUsageSnapshot
            {
                RoomVerify = "room-1",
                RecordedAt = DateTimeOffset.Now.LocalDateTime.Date.AddDays(-17).AddHours(9),
                Use = 16.41,
            },
            new ElectricityUsageSnapshot
            {
                RoomVerify = "room-1", RecordedAt = DateTimeOffset.Now.LocalDateTime.Date.AddHours(9), Use = 126.3,
            },
        ]);
        vm.Electricity.LastUpdated = new DateTimeOffset(2026, 11, 7, 10, 30, 0, TimeSpan.FromHours(8));
        vm.Water.ApplyBills(
        [
            new WaterBill { Sequence = 105, RoomNumber = "313", WaterType = "冷水", StartDate = DateTimeOffset.Now.AddDays(-7).ToString("yyyy/MM/dd"), EndDate = DateTimeOffset.Now.ToString("yyyy/MM/dd"), Usage = 17, Fee = 46.75 },
            new WaterBill { Sequence = 106, RoomNumber = "313", WaterType = "热水", StartDate = DateTimeOffset.Now.AddDays(-7).ToString("yyyy/MM/dd"), EndDate = DateTimeOffset.Now.ToString("yyyy/MM/dd"), Usage = 9, Fee = 214.20 },
        ], vm.Electricity.LastUpdated);
        vm.Water.ApplyHistoryBills(
        [
            new WaterBill { Sequence = 103, RoomNumber = "313", WaterType = "冷水", StartDate = "2026/05/26", EndDate = "2026/06/25", Usage = 12, Fee = 33.00 },
            new WaterBill { Sequence = 104, RoomNumber = "313", WaterType = "热水", StartDate = "2026/05/26", EndDate = "2026/06/25", Usage = 7, Fee = 166.60 },
        ], vm.Electricity.LastUpdated);
        vm.Water.ShowHistory = true;
        vm.ExamInfo.ApplyItemsForCheck(
        [
            new ExamInfo
            {
                AcademicYear = vm.ExamInfo.AcademicYear, Semester = vm.ExamInfo.Semester,
                CourseName = "示例课程：考试信息完整字段", CourseCode = "B0000001",
                ExamName = "2026-2027-1学期期末考试", ExamMethod = "笔试",
                Location = "博文楼阶梯E202", Campus = "珠海", SeatNumber = "49",
                TeachingClass = "(2026-2027-1)-B0000001-03", College = "示例学院",
                StartAt = new DateTime(2026, 12, 20, 9, 0, 0),
                EndAt = new DateTime(2026, 12, 20, 11, 0, 0),
            },
            new ExamInfo
            {
                AcademicYear = vm.ExamInfo.AcademicYear, Semester = vm.ExamInfo.Semester,
                CourseName = "另一门考试课程", ExamName = "期末考试",
                Location = "明德楼A419", Campus = "珠海",
                StartAt = new DateTime(2026, 12, 22, 13, 30, 0),
                EndAt = new DateTime(2026, 12, 22, 15, 30, 0),
            },
        ]);
        vm.GradeInfo.ApplyItemsForCheck(
        [
            new GradeInfo
            {
                AcademicYear = vm.GradeInfo.AcademicYear, Semester = vm.GradeInfo.Semester,
                CourseCode = "B0000001", CourseName = "示例课程：成绩完整字段",
                CourseNature = "必修课", Credits = 3, GradeText = "92",
                PercentScore = 92, GradePoint = 4, CreditPoint = 12,
                Assessment = "考试", ExamNature = "正常考试", Teacher = "教师甲", College = "示例学院",
            },
            new GradeInfo
            {
                AcademicYear = vm.GradeInfo.AcademicYear, Semester = vm.GradeInfo.Semester,
                CourseCode = "B0000002", CourseName = "另一门课程",
                CourseNature = "任选课", Credits = 1, GradeText = "优秀",
                GradePoint = 4, CreditPoint = 4, Assessment = "考查",
            },
        ], new AcademicStats
        {
            MinimumGraduationCredits = 165,
            PlannedCourseCount = 91,
            EarnedCredits = 80,
            WeightedGradePoint = 3.52,
            AverageScore = 86.75,
        });
    }

    private static IReadOnlyList<ScreenState> BuildStates(bool includeWebViewStates)
    {
        var states = new List<ScreenState>
        {
            new("list", "待办列表（有内容：长标题 / 逾期 / 进度徽标 / 已完成）",
                _ => { }),
            new("list-search", "待办列表（展开搜索栏）",
                vm => vm.SearchText = "物理"),
            new("myday", "我的一天（今日课程、水电总览与今日待办统一滚动）",
                vm =>
                {
                    vm.SelectedNav = vm.NavItems.Single(item => item.Key == "myday");
                    vm.OnNavChanged();
                    vm.List.Replace(Enumerable.Range(0, 8).Select(i => Make(
                        $"今日课程 {i + 1}", $"需要在今天完成的待办 {i + 1}",
                        TodoStatus.NotStarted, 0, 0, DateTimeOffset.Now.AddHours(i + 1))).ToList());
                }),
            new("list-empty", "待办列表（空状态文案）",
                vm => vm.List.Replace([])),
            new("drawer", "抽屉（侧边栏导航 + 遮罩）",
                vm => vm.DrawerOpen = true),
            new("drawer-quicklinks", "二级菜单 · 侧边栏抽屉展开「快捷入口」子菜单",
                vm => { vm.QuickLinksExpanded = true; vm.DrawerOpen = true; }),
            new("manual-editor", "二级菜单 · 待办「新建待办」全屏表单",
                vm =>
                {
                    vm.SelectedNav = vm.NavItems.Single(item => item.Key == "myday");
                    vm.OnNavChanged();
                },
                AfterShown: (view, _, _) =>
                {
                    var fab = view.GetVisualDescendants().OfType<Button>()
                        .FirstOrDefault(b => b.Name == "MobileAddFab");
                    fab?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }),
            new("detail", "待办详情二级页（全屏覆盖 + 返回栏）",
                vm => vm.SelectedItem = vm.List.VisibleItems.FirstOrDefault()),
            new("settings-hub", "设置页 · Material 3 分组主页（MobileSettingsView）",
                vm => vm.OpenSettings()),
            new("settings-cloud", "设置直达子页 · 云账号与配置云同步（无下拉框扁平展开）",
                vm => { vm.OpenSettings(); vm.OpenMobileSettingsPage(MobileSettingsPage.CloudAccount); }),
            new("settings-accounts", "设置直达子页 · 学习平台与校园账号",
                vm => { vm.OpenSettings(); vm.OpenMobileSettingsPage(MobileSettingsPage.PlatformAccounts); }),
            new("settings-campus", "设置直达子页 · 校园环境与功能模块",
                vm => { vm.OpenSettings(); vm.OpenMobileSettingsPage(MobileSettingsPage.Campus); }),
            new("settings-appearance", "设置直达子页 · 外观与壁纸",
                vm => { vm.OpenSettings(); vm.OpenMobileSettingsPage(MobileSettingsPage.Appearance); }),
            new("settings-timetable", "设置直达子页 · 课程表与作息（含学期基准与节次编辑器）",
                vm => { vm.OpenSettings(); vm.OpenMobileSettingsPage(MobileSettingsPage.Timetable); }),
            new("settings-timetable-batch", "二级菜单 · 设置「课表」打开一键批量生成作息表弹窗",
                vm => { vm.OpenSettings(); vm.OpenMobileSettingsPage(MobileSettingsPage.Timetable); },
                AfterShown: (view, _, _) =>
                {
                    var btn = view.GetVisualDescendants().OfType<Button>()
                        .FirstOrDefault(b => b.Name == "BatchGenerateButton");
                    if (btn is null) return;
                    if (btn.Flyout is not null) btn.Flyout.ShowAt(btn);
                    else btn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, btn));
                }),
            new("settings-sync", "设置直达子页 · 同步与提醒",
                vm => { vm.OpenSettings(); vm.OpenMobileSettingsPage(MobileSettingsPage.SyncReminder); }),
            new("settings-push", "设置直达子页 · 云推送与实况通知",
                vm => { vm.OpenSettings(); vm.OpenMobileSettingsPage(MobileSettingsPage.CloudPush); }),
            new("settings-widgets", "设置直达子页 · 安卓桌面小组件",
                vm => { vm.OpenSettings(); vm.OpenMobileSettingsPage(MobileSettingsPage.Widgets); }),
            new("settings-utility", "设置直达子页 · 宿舍水电费配置",
                vm => { vm.OpenSettings(); vm.OpenMobileSettingsPage(MobileSettingsPage.Utility); }),
            new("settings-update", "设置直达子页 · 应用更新与关于（含高校规则热更新）",
                vm => { vm.OpenSettings(); vm.OpenMobileSettingsPage(MobileSettingsPage.UpdateAbout); }),
            new("settings-backup", "设置直达子页 · 数据备份与运行状态",
                vm => { vm.OpenSettings(); vm.OpenMobileSettingsPage(MobileSettingsPage.BackupStatus); }),
            new("timetable", "课表周视图（有课 + 未设学期基准提示条）",
                vm => vm.OpenTimetable()),
            new("timetable-empty", "课表周视图（本周无课——带空状态提示）",
                vm => { vm.LoadScheduleForCheck(new Services.ScheduleFile()); vm.OpenTimetable(); }),
            new("timetable-detail", "课表周视图 + 课程详情面板",
                vm =>
                {
                    vm.OpenTimetable();
                    vm.Timetable.SelectedBlock = vm.Timetable.Blocks.FirstOrDefault();
                }),
            new("timetable-quickadd", "二级菜单 · 课表「快速添加课程」弹窗",
                vm => vm.OpenTimetable(),
                AfterShown: (view, _, _) =>
                {
                    var btn = view.GetVisualDescendants().OfType<Button>()
                        .FirstOrDefault(b => b.Name == "MobileQuickAddButton");
                    btn?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }),
            new("timetable-menu", "二级菜单 · 课表顶栏「导入导出/多课表/调休」弹出菜单",
                vm => vm.OpenTimetable(),
                AfterShown: (view, _, _) =>
                {
                    var btn = view.GetVisualDescendants().OfType<Button>()
                        .FirstOrDefault(b => b.Name == "MobileMenuButton");
                    btn?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }),
            new("timetable-swap", "二级菜单 · 课表「节假日调休与停课管理」弹窗",
                vm => vm.OpenTimetable(),
                AfterShown: (view, _, _) =>
                {
                    var overlay = view.GetVisualDescendants().OfType<Grid>()
                        .FirstOrDefault(g => g.Name == "SwapOverrideOverlay");
                    if (overlay is not null) overlay.IsVisible = true;
                }),
            new("timetable-otherweeks", "课表周视图（显示非本周，最多栏数）",
                vm =>
                {
                    vm.Timetable.ShowOtherWeeks = true;
                    vm.OpenTimetable();
                }),
            new("jwimport-index", "二级菜单 · 教务导入「高校索引与手动网址」页",
                vm => vm.OpenJwImport()),
            new("jwimport-adapt", "二级菜单 · 教务导入「申请本校教务适配」反馈表单",
                vm =>
                {
                    vm.OpenJwImport();
                    vm.AdaptFeedback.Open("示例大学", 0, "https://jw.example.edu.cn/", "示例解析异常");
                }),
            new("exam-info", "考试信息（学期筛选 + 完整考试卡片 + 空字段回退）",
                vm => vm.OpenExamInfo()),
            new("grade-info", "学分与成绩（统计卡片 + 学期成绩列表）",
                vm => { vm.ExamSectionIndex = 1; vm.OpenExamInfo(); }),
            new("platform-ykt", "雨课堂专页（作业 / 公告 / 课堂课件小项 Tab）",
                vm =>
                {
                    vm.NavigateToPlatform(MainViewModel.NavKeyYkt, MainViewModel.SubTabHomework);
                    vm.List.Replace(Enumerable.Range(0, 4).Select(i => Make(
                        $"高等数学（2026秋）", $"第 {i + 1} 章课后练习",
                        TodoStatus.NotStarted, 2, 10, DateTimeOffset.Now.AddDays(i + 1))).ToList());
                }),
            new("platform-ykt-announcements", "雨课堂专页 · 公告分类（分类 / 分组 / 仅未读胶囊与公告微标签）",
                vm =>
                {
                    vm.NavigateToPlatform(MainViewModel.NavKeyYkt, MainViewModel.SubTabAnnouncement);
                    var now = DateTimeOffset.Now;
                    vm.List.Replace(
                    [
                        new TodoItemViewModel(new TodoItem
                        {
                            Id = "ann-audit-1",
                            Kind = TodoKind.Announcement,
                            Title = "本周四高等数学调课至教二 305 通知",
                            CourseName = "高等数学",
                            Subject = "高等数学",
                            ClassroomId = 1,
                            PublishedAt = now.AddHours(-2),
                        }),
                        new TodoItemViewModel(new TodoItem
                        {
                            Id = "ann-audit-2",
                            Kind = TodoKind.Announcement,
                            Title = "期中考试范围与复习 PPT 课件已发布",
                            CourseName = "大学物理",
                            Subject = "大学物理",
                            ClassroomId = 2,
                            PublishedAt = now.AddDays(-1),
                        }),
                    ]);
                }),
            new("platform-chaoxing", "学习通专页（作业 / 考试 / 网课 / 公告 4 项 Tab）",
                vm =>
                {
                    vm.NavigateToPlatform(MainViewModel.NavKeyChaoxing, MainViewModel.SubTabHomework);
                    vm.List.Replace(Enumerable.Range(0, 3).Select(i => Make(
                        $"信号与系统", $"学习通章节作业 {i + 1}",
                        TodoStatus.NotStarted, 0, 5, DateTimeOffset.Now.AddDays(i + 2))).ToList());
                }),
            new("platform-pigai", "批改网专页（待完成 / 已完成作文 Tab）",
                vm =>
                {
                    vm.NavigateToPlatform(MainViewModel.NavKeyPigai, MainViewModel.SubTabPending);
                    vm.List.Replace([Make("大学英语", "Essay 3: AI in Education",
                        TodoStatus.NotStarted, null, null, DateTimeOffset.Now.AddDays(3))]);
                }),
            new("ykt-ppt", "雨课堂 → 课堂课件（内嵌窄屏纵向自适应布局）",
                vm => vm.OpenYktPpt()),
            new("onboarding-setup", "新手向导 · 第 2 步交互式校园配置",
                vm => { vm.OpenOnboarding(); vm.OnboardingGoToStep(1); }),
            new("electricity", "宿舍电费（低电量提醒 + 宿舍列表）",
                vm => vm.OpenElectricity()),
            new("water", "宿舍水费（最近账期 + 冷热水合计，滚动到页底）",
                vm => vm.OpenElectricity()),
            new("warning-busy", "列表 + 警告条 + 忙碌条（最拥挤的头部）",
                vm =>
                {
                    vm.HasWarnings = true;
                    vm.WarningText = "批改网登录态已失效，本次未读取到作文任务。";
                    vm.AuthWarning = "雨课堂登录态已失效，请到 设置 → 账号 重新登录。";
                    vm.IsBusy = true;
                    vm.SyncStatus = "正在同步…";
                }),
        };

        if (includeWebViewStates)
        {
            // 原生 WebView 在无头离屏渲染里页面内容不一定出得来，但宿主页的
            // 「返回栏 + 内容区」布局仍要看——它同样是整页覆盖。
            states.Add(new ScreenState("login-ykt", "登录页（雨课堂 WebView 宿主）",
                vm => vm.LoginPageOpen = "ykt", NeedsWebView: true));
            states.Add(new ScreenState("jwimport", "教务导入页（WebView + 悬浮球）",
                vm => vm.OpenJwImport(), NeedsWebView: true));
            states.Add(new ScreenState("examweb", "应用内答题页（WebView 宿主）",
                vm => vm.ExamWebUrl = "https://www.yuketang.cn/", NeedsWebView: true));
        }

        return states;
    }

    // ---------------- 几何检查 ----------------

    private static IEnumerable<Defect> Inspect(Border frame, Window window, ScreenState state)
    {
        var windowRect = new Rect(0, 0, frame.Bounds.Width, frame.Bounds.Height);
        var size = windowRect.Size;

        foreach (var control in frame.GetVisualDescendants().OfType<Control>())
        {
            if (!control.IsVisible || control.Bounds.Width <= 0 || control.Bounds.Height <= 0) continue;
            if (control is ScrollBar) continue;

            // ⑤ 无论是否在 ScrollViewer 内，都要检查 NumericUpDown 内嵌 TextBox 是否被步进按钮挤扁。
            if (control is NumericUpDown nud && NumericUpDownSqueezeDefect(nud, state) is { } nudDefect)
                yield return nudDefect;

            if (InsideScrollViewer(control)) continue;   // 滚动内容超出容器是正常的

            var topLeft = control.TranslatePoint(new Point(0, 0), frame);
            if (topLeft is not { } tl) continue;
            var rect = new Rect(tl, control.Bounds.Size);

            // ① 视口越界
            if (rect.X < -0.5 || rect.Y < -0.5
                || rect.Right > windowRect.Right + 0.5 || rect.Bottom > windowRect.Bottom + 0.5)
            {
                var over = new[]
                {
                    -rect.X, -rect.Y,
                    rect.Right - windowRect.Right,
                    rect.Bottom - windowRect.Bottom,
                }.Max();
                yield return new Defect(
                    Severity.Error, state.Name, Describe(control),
                    $"超出视口 {over:0.#}dp（控件 {rect.X:0.#},{rect.Y:0.#} {rect.Width:0.#}x{rect.Height:0.#}，"
                    + $"视口 {size.Width:0}x{size.Height:0}）");
            }

            // ② 祖先裁剪
            if (NearestClipper(control) is { } clipper)
            {
                var clip = ClipRectOf(clipper, frame);
                if (clip is { } c)
                {
                    var over = new[]
                    {
                        c.X - rect.X, c.Y - rect.Y,
                        rect.Right - c.Right, rect.Bottom - c.Bottom,
                    }.Max();
                    if (over > 0.5)
                    {
                        yield return new Defect(
                            Severity.Error, state.Name, Describe(control),
                            $"被祖先 {clipper.GetType().Name}{(string.IsNullOrEmpty(clipper.Name) ? string.Empty : $"#{clipper.Name}")} 裁剪 {over:0.#}dp");
                    }
                }
            }

            // ③ 文字截断
            if (control is TextBlock text && TextDefect(text, rect, state) is { } textDefect)
                yield return textDefect;
            // ④ 输入控件里的溢出（TextBlock 已由 ③ 覆盖）
            if (control is TextBox box && TextBoxDefect(box, rect, state) is { } boxDefect)
                yield return boxDefect;
        }

        // ⑥ 审计已打开的二级弹出层（Flyout / MenuFlyout / OverlayLayer）
        foreach (var popupDefect in InspectOpenPopups(frame, window, state))
            yield return popupDefect;
    }

    /// <summary>检查 NumericUpDown 内嵌文本框可用宽度是否被左右/右侧步进按钮挤扁导致数字不可见或难以输入。</summary>
    private static Defect? NumericUpDownSqueezeDefect(NumericUpDown nud, ScreenState state)
    {
        var innerBox = nud.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(tb => tb.IsVisible);
        if (innerBox is null || innerBox.Bounds.Width <= 0) return null;
        var usableWidth = innerBox.Bounds.Width - innerBox.Padding.Left - innerBox.Padding.Right;
        if (usableWidth >= 20) return null;

        return new Defect(
            Severity.Error, state.Name, Describe(nud),
            $"数字输入框内容区过窄：内嵌文本框可用宽仅 {usableWidth:0.#}dp（控件总宽 {nud.Bounds.Width:0.#}dp），数字容易被裁切或无法正常输入");
    }

    /// <summary>审计窗口当前打开的 Flyout / MenuFlyout / Popup（检查弹窗总宽不超屏幕、文字不硬裁、NumericUpDown 不被挤扁）。</summary>
    private static IEnumerable<Defect> InspectOpenPopups(Border frame, Window window, ScreenState state)
    {
        var maxWidth = frame.Bounds.Width;
        var seen = new HashSet<Control>();
        var roots = new List<Control>();

        if (OverlayLayer.GetOverlayLayer(window) is { } overlay)
        {
            foreach (var child in overlay.Children.OfType<Control>())
            {
                if (child.IsVisible && child.Bounds.Width > 0 && child.Bounds.Height > 0 && seen.Add(child))
                    roots.Add(child);
            }
        }

        foreach (var btn in frame.GetVisualDescendants().OfType<Button>())
        {
            if (btn.Flyout is { IsOpen: true } flyout && flyout is PopupFlyoutBase popupFlyout)
            {
                // 某些平台 Flyout 承载在独立 PopupRoot 中；通过逻辑/可视树查找已打开的 Presenter。
                if (popupFlyout is Flyout f && f.Content is Control content && content.IsVisible && seen.Add(content))
                    roots.Add(content);
            }
        }

        foreach (var root in roots)
        {
            if (root.Bounds.Width > maxWidth + 0.5)
            {
                yield return new Defect(
                    Severity.Error, state.Name, Describe(root),
                    $"二级弹出菜单过宽：弹窗宽 {root.Bounds.Width:0.#}dp 超出手机视口 {maxWidth:0}dp");
            }

            foreach (var control in root.GetVisualDescendants().OfType<Control>())
            {
                if (!control.IsVisible || control.Bounds.Width <= 0 || control.Bounds.Height <= 0) continue;
                if (control is ScrollBar) continue;

                if (control is NumericUpDown nud && NumericUpDownSqueezeDefect(nud, state) is { } nudDefect)
                    yield return nudDefect;

                var rect = new Rect(0, 0, control.Bounds.Width, control.Bounds.Height);
                if (control is TextBlock text && TextDefect(text, rect, state) is { } textDefect)
                    yield return textDefect;
            }
        }
    }

    private static Defect? TextDefect(TextBlock text, Rect rect, ScreenState state)
    {
        if (string.IsNullOrEmpty(text.Text) || text.TextLayout is not { } layout) return null;

        var padding = text.Padding;
        var availableWidth = rect.Width - padding.Left - padding.Right;
        var availableHeight = rect.Height - padding.Top - padding.Bottom;
        if (availableWidth <= 0 || availableHeight <= 0) return null;

        // 带省略号的截断是作者的选择（能看到「…」，用户知道后面还有内容）；
        // 不带省略号的截断是把一句话硬切掉，用户看不出丢了东西——那才是缺陷。
        var deliberate = text.TextTrimming != TextTrimming.None;

        // **横向**：不能拿 TextLayout.Width 比——它本身就是"按约束排完版"的结果，
        // 永远 ≤ 可用宽度，永远判不出溢出（实测这里差点让整套检测形同虚设：
        // 空状态那句「这里没有待办事项。」在 360dp 屏上被硬裁到 108dp，
        // 而 TextLayout.Width 报的就是 108）。必须另算**自然宽度**。
        // 只对不换行的文本判：换行的文本本来就会折行，不是缺陷。
        if (text.TextWrapping == TextWrapping.NoWrap && !deliberate)
        {
            var natural = MeasureNatural(text);
            if (natural is { } n && n.Width > availableWidth + 0.5)
            {
                return new Defect(Severity.Error, state.Name, Describe(text),
                    $"文字被硬裁：不换行需要 {n.Width:0.#}dp 宽，只分到 {availableWidth:0.#}dp（“{Shown(text.Text)}”）");
            }
        }

        // **纵向**：TextLayout.Height 是排版后的真实高度（MaxLines 截断也反映在这里），
        // 它超过布置高度就是真的画不下。
        if (layout.Height > availableHeight + 0.5)
        {
            return new Defect(
                deliberate ? Severity.Warning : Severity.Error, state.Name, Describe(text),
                $"文字被裁：排版需要 {layout.Height:0.#}dp 高，只分到 {availableHeight:0.#}dp（“{Shown(text.Text)}”）");
        }

        return null;
    }

    /// <summary>
    /// 一段文本在**不受约束**时的自然尺寸。只用于判断「硬裁」，不参与任何生产逻辑。
    /// </summary>
    private static Size? MeasureNatural(TextBlock text)
    {
        try
        {
            var formatted = new FormattedText(
                text.Text ?? string.Empty,
                System.Globalization.CultureInfo.CurrentCulture,
                text.FlowDirection,
                new Typeface(text.FontFamily, text.FontStyle, text.FontWeight, text.FontStretch),
                text.FontSize,
                null);
            return new Size(formatted.Width, formatted.Height);
        }
        catch (Exception)
        {
            // 字体不可用时宁可漏报，也不要让审计因为一个探测性调用而中断。
            return null;
        }
    }

    private static string Shown(string? s) =>
        s is null ? string.Empty : s.Length > 24 ? s[..24] + "…" : s;

    private static Defect? TextBoxDefect(TextBox box, Rect rect, ScreenState state)
    {
        if (string.IsNullOrEmpty(box.Text)) return null;
        var desired = box.DesiredSize;
        if (desired.Width <= rect.Width + 0.5 && desired.Height <= rect.Height + 0.5) return null;

        return new Defect(Severity.Error, state.Name, Describe(box),
            $"输入框内容被裁：需要 {desired.Width:0.#}x{desired.Height:0.#}，只有 {rect.Width:0.#}x{rect.Height:0.#}（“{box.Text}”）");
    }

    /// <summary>是否落在滚动区内（含自身）——滚动内容超出视口是正常的。</summary>
    private static bool InsideScrollViewer(Visual visual)
        => visual is ScrollViewer || visual.GetVisualAncestors().OfType<ScrollViewer>().Any();

    /// <summary>最近的一个会裁剪子元素的祖先。</summary>
    private static Control? NearestClipper(Visual visual)
        => visual.GetVisualAncestors().OfType<Control>().FirstOrDefault(c => c.ClipToBounds);

    private static Rect? ClipRectOf(Visual clipper, Visual root)
    {
        var tl = clipper.TranslatePoint(new Point(0, 0), root);
        return tl is { } p ? new Rect(p, clipper.Bounds.Size) : null;
    }

    private static string Describe(Control control)
    {
        var name = control.GetType().Name;
        if (!string.IsNullOrEmpty(control.Name)) name += $"#{control.Name}";
        if (control.Classes.Count > 0) name += $".{string.Join('.', control.Classes)}";
        if (control.DataContext is TodoItemViewModel item) name += $"({item.DisplaySubject})";
        else if (control.DataContext is TimetableBlockViewModel block) name += $"({block.Name})";
        return name;
    }

    /// <summary>
    /// 逐控件打印实测尺寸（<c>ANDROIDCHECK_DEBUG=1</c>）。
    /// <para>
    /// 排查「到底是谁被裁了」时，报告里的聚合信息不够用：得看到每个控件的
    /// 测量尺寸 / 布置尺寸 / 可视性 / 祖先链，才能判断是真缺陷还是判据本身太宽。
    /// 这个开关在定位噪声时救过一次（「节次」表头要 74dp 却只给 68dp，
    /// 但它的实际布置尺寸就是 74dp，根本没被裁——是判据用错了参照量）。
    /// </para>
    /// </summary>
    private static void DumpState(ScreenState state, Size size, Border frame, MainViewModel vm, Control shell)
    {
        Console.WriteLine($"--- {state.Name} {size.Width:0}x{size.Height:0} ---");
        Console.WriteLine($"  frame={frame.Bounds.Width:0.#}x{frame.Bounds.Height:0.#} shell={shell.GetType().Name}");
        foreach (var c in frame.GetVisualDescendants().OfType<Control>()
                     .Where(c => c.Name is "ShellGrid" or "TodoPane" || c is TodoDetailView or MobileShellView or SidebarView or TodoListView)
                     .Take(8))
        {
            var p = c.TranslatePoint(new Point(0, 0), frame);
            Console.WriteLine($"  BOX {Describe(c)} at={p?.X:0.#},{p?.Y:0.#} {c.Bounds.Width:0.#}x{c.Bounds.Height:0.#}");
        }
        Console.WriteLine(
            $"  VM: nav={vm.SelectedNav?.Key} items={vm.List.Items.Count} visible={vm.List.VisibleItems.Count} "
            + $"hasAnyContent={vm.List.HasAnyContent} hasItems={vm.List.HasItems} "
            + $"showCourseList={vm.List.ShowCourseList} hideDone={vm.List.HideLocallyDone} "
            + $"empty='{vm.List.EmptyMessage}'");

        foreach (var text in frame.GetVisualDescendants().OfType<TextBlock>())
        {
            var tl = text.TranslatePoint(new Point(0, 0), frame);
            var ancestors = string.Join(" < ", text.GetVisualAncestors().OfType<Control>().Take(4).Select(Describe));
            Console.WriteLine(
                $"  TB '{Clip(text.Text)}' vis={text.IsVisible} wrap={text.TextWrapping} trim={text.TextTrimming} "
                + $"layout={Layout(text)} "
                + $"desired={text.DesiredSize.Width:0.#}x{text.DesiredSize.Height:0.#} "
                + $"bounds={text.Bounds.Width:0.#}x{text.Bounds.Height:0.#} "
                + $"pad={text.Padding.Left:0.#},{text.Padding.Top:0.#},{text.Padding.Right:0.#},{text.Padding.Bottom:0.#} "
                + $"at={tl?.X:0.#},{tl?.Y:0.#} [{ancestors}]");
        }

        static string Layout(TextBlock t)
            => t.TextLayout is { } l ? $"{l.Width:0.#}x{l.Height:0.#}" : "(null)";

        static string Clip(string? s) => s is null ? string.Empty : s.Length > 22 ? s[..22] + "…" : s;    }

    /// <summary>把「谁是视口 / 谁被裁 / 谁只是文字截断」单独打出来（<c>ANDROIDCHECK_DEBUG=1</c>）。</summary>
    private static bool DebugEnabled => Environment.GetEnvironmentVariable("ANDROIDCHECK_DEBUG") == "1";

    // ---------------- 数据与泵 ----------------

    /// <summary>反复清空调度器队列，让绑定、容器生成、图片加载都跑完。</summary>
    private static void Pump(int rounds)
    {
        for (var i = 0; i < rounds; i++)
        {
            Dispatcher.UIThread.RunJobs();
            System.Threading.Thread.Sleep(25);
        }
    }

    /// <summary>
    /// 灌一组**刻意刁难布局**的样本数据。
    /// <para>
    /// 取长课程名 / 长标题 / 最长的剩余时间文案 / 三种徽标同时出现：
    /// 遮挡类问题只有在内容把行撑满时才暴露，用「数学作业」这种短标题测不出来。
    /// </para>
    /// </summary>
    private static void SeedForAudit(MainViewModel vm)
    {
        var now = DateTimeOffset.Now;
        var items = new List<TodoItemViewModel>
        {
            Make("概率论与数理统计B（2026秋-计算机2301班）", "第三章 随机变量及其分布 课后习题（共 22 题）",
                TodoStatus.InProgress, 8, 22, now.AddDays(2)),
            Make("大学物理（2026秋-电子信息2302班）", "第十二章 电磁感应 单元测试",
                TodoStatus.NotStarted, 0, 0, now.AddDays(-1)),
            Make("数据结构与算法（2026秋-软件工程2301班）", "实验六 平衡二叉树 AVL 的插入与删除",
                TodoStatus.Completed, 15, 15, now.AddDays(-5)),
            Make("马克思主义基本原理", "关于《资本论》第一卷的读书报告",
                TodoStatus.Unknown, null, null, null),
        };
        vm.List.Replace(items);

        vm.UserName = "张三";
        vm.UserSubtitle = "示例大学 · 20231234567";
        vm.SetAuditCampusFlags(enableUtility: true, enableZcstCampus: true);
        vm.NavigateToPlatform(MainViewModel.NavKeyYkt, MainViewModel.SubTabHomework);
        vm.List.Replace(items);
    }

    private static TodoItemViewModel Make(
        string subject, string title, TodoStatus status, int? done, int? total, DateTimeOffset? due)
        => new(new TodoItem
        {
            Id = $"{subject}|{title}",
            Kind = TodoKind.Homework,
            Title = title,
            CourseName = subject,
            Subject = subject,
            ClassroomId = 1,
            Status = status,
            Done = done,
            Total = total,
            DueAt = due,
        });

    /// <summary>
    /// 内置课表样本。与 <c>--ttcheck</c> 用的是同一组形状：
    /// 跨节次、单双周、同一天同一节两门课（分栏）、周六有课。
    /// </summary>
    private static Services.ScheduleFile SampleSchedule()
    {
        var periods = Services.Timetable.CreateDefaultPeriods();
        var items = new List<ScheduleItem>
        {
            MakeClass("高等数学A", 1, 1, 2, 1, 16, WeekParity.Every, "明德楼B107", "张三"),
            MakeClass("大学英语Ⅲ", 1, 3, 4, 1, 16, WeekParity.Every, "外语楼305", "李四"),
            MakeClass("体育（篮球）", 1, 7, 8, 1, 16, WeekParity.Every, "田径场", "王五"),
            MakeClass("程序设计基础", 2, 1, 2, 1, 16, WeekParity.Every, "机房A", "赵六"),
            MakeClass("线性代数", 2, 3, 4, 1, 8, WeekParity.Every, "博文楼203", "钱七"),
            MakeClass("大学物理", 2, 5, 6, 1, 15, WeekParity.Odd, "理科楼401", "孙八"),
            MakeClass("数据结构", 3, 1, 2, 1, 16, WeekParity.Every, "信息楼501", "周九"),
            MakeClass("数据结构实验", 3, 1, 2, 2, 16, WeekParity.Every, "机房B", "周九"),
            MakeClass("概率论与数理统计", 3, 5, 6, 1, 16, WeekParity.Every, "博文楼E203", "吴十"),
            MakeClass("模拟电子技术", 4, 3, 4, 1, 16, WeekParity.Every, "六教M305", "宋刚"),
            MakeClass("信号与系统", 4, 7, 8, 1, 16, WeekParity.Every, "六教M211", "邱杨"),
            MakeClass("中国近现代史纲要", 5, 1, 2, 1, 14, WeekParity.Every, "明德楼阶梯B107", "郑雨"),
            MakeClass("人工智能与法律", 5, 5, 6, 9, 16, WeekParity.Every, "博文楼A201", "陈一"),
            MakeClass("创新创业实践", 6, 3, 4, 1, 16, WeekParity.Even, "创业园", "林二"),
        };

        foreach (var item in items)
        {
            var time = Services.Timetable.ResolveSessionTime(item, periods);
            item.StartTime = time.StartTime;
            item.EndTime = time.EndTime;
        }

        return new Services.ScheduleFile { Items = items, Periods = periods };
    }

    private static ScheduleItem MakeClass(
        string name, int weekday, int startPeriod, int endPeriod, int startWeek, int endWeek,
        WeekParity parity, string location, string teacher) => new()
    {
        Id = $"{name}|{weekday}|{startPeriod}|{endPeriod}|{startWeek}|{endWeek}|{parity}",
        Name = name,
        Weekday = weekday,
        StartPeriod = startPeriod,
        EndPeriod = endPeriod,
        StartWeek = startWeek,
        EndWeek = endWeek,
        WeekParity = parity,
        Location = location,
        Teacher = teacher,
        Term = Services.AppSettings.ResolveDisplayTerm(Services.AppSettings.Current.Term),
    };

    // ---------------- 报告 ----------------

    private static string BuildReport(
        IReadOnlyList<Sheet> sheets, IReadOnlyList<string> fatal, IReadOnlyList<string> navChecks)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Android 窄屏界面遮挡审计");
        sb.AppendLine();
        sb.AppendLine($"> 生成时间：{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine("> 命令：`UniversityTodos.Desktop.exe --androidcheck <outDir>`");
        sb.AppendLine();
        sb.AppendLine("窗口采用移动外壳（`MainView` + `MobileShellFactory` → `MobileShellView`），"
                      + "与 Android 头同一条路径；数据为内置样本（含长标题、多徽标、跨节次课块）。");
        sb.AppendLine("本轮同时挂载了 Android 的 `MobileThemeHook`（MaterialTheme + MobileTheme），"
                      + "截图与 Android 生产主题一致；另含一张深色列表截图。");
        sb.AppendLine();

        var total = sheets.Sum(s => s.Defects.Count);
        var errors = sheets.Sum(s => s.Defects.Count(d => d.Severity == Severity.Error));
        var warnings = total - errors;
        sb.AppendLine($"**合计 {total} 处（越界 / 裁剪 / 硬截断 {errors} 处，带省略号的截断 {warnings} 处）**，共 {sheets.Count} 屏。");
        sb.AppendLine();

        if (fatal.Count > 0)
        {
            sb.AppendLine("## 渲染失败");
            sb.AppendLine();
            foreach (var f in fatal) sb.AppendLine($"- {f}");
            sb.AppendLine();
        }

        sb.AppendLine("## 底部导航自检");
        sb.AppendLine();
        if (navChecks.Count == 0)
        {
            sb.AppendLine("（未运行）");
        }
        else
        {
            foreach (var check in navChecks) sb.AppendLine($"- {check}");
        }
        sb.AppendLine();

        // 同一类缺陷会在 4 个尺寸上各报一次，按「状态 + 控件」聚合，报告才读得下去。
        var grouped = sheets
            .SelectMany(s => s.Defects.Select(d => (Sheet: s, Defect: d)))
            .GroupBy(x => (x.Defect.State, x.Defect.Where, x.Defect.What))
            .OrderByDescending(g => g.First().Defect.Severity)
            .ThenBy(g => g.First().Defect.State)
            .ToList();

        sb.AppendLine("## 缺陷");
        sb.AppendLine();
        if (grouped.Count == 0)
        {
            sb.AppendLine("（无）");
        }
        else
        {
            foreach (var g in grouped)
            {
                var first = g.First().Defect;
                var widths = string.Join(", ", g.Select(x => $"{x.Sheet.Width}").Distinct().OrderBy(w => w));
                sb.AppendLine($"- **[{first.Severity}] {first.State}** · `{first.Where}`  ");
                sb.AppendLine($"  {first.What}");
                sb.AppendLine($"  出现宽度：{widths}dp");
            }
        }

        sb.AppendLine();
        sb.AppendLine("## 逐屏截图");
        sb.AppendLine();
        sb.AppendLine("| 状态 | 尺寸 | 截图 | 缺陷数 |");
        sb.AppendLine("|---|---|---|---|");
        foreach (var s in sheets.OrderBy(s => s.State).ThenBy(s => s.Width))
        {
            sb.AppendLine($"| {s.State} | {s.Width}x{s.Height} | `{Path.GetFileName(s.Path)}` | {s.Defects.Count} |");
        }

        return sb.ToString();
    }
}
