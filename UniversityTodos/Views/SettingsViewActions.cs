using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using UniversityTodos.Services;
using UniversityTodos.ViewModels;

namespace UniversityTodos.Views;

/// <summary>
/// 桌面端 <see cref="SettingsView"/> 与移动端 <see cref="MobileSettingsView"/> 共用的文件选择、
/// 剪贴板、备份恢复与二次确认操作，避免双端代码后置重复维护同一套业务逻辑。
/// </summary>
internal static class SettingsViewActions
{
    public static async Task<bool> ConfirmAsync(
        Control host,
        string title,
        string message,
        string confirmLabel = "确定",
        string cancelLabel = "取消")
    {
        try
        {
            if (TopLevel.GetTopLevel(host) is Window owner)
                return await MessageBox.ConfirmAsync(owner, title, message);

            if (MainViewModel.PlatformServices?.ConfirmAsync(title, message, confirmLabel, cancelLabel) is { } platformConfirm)
                return await platformConfirm;

            return false;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static async Task NotifyAsync(
        Control host, MainViewModel? vm, string title, string message, bool blockingOnMobile = false)
    {
        try
        {
            if (TopLevel.GetTopLevel(host) is Window owner)
            {
                await MessageBox.ShowAsync(owner, title, message);
                return;
            }

            if (blockingOnMobile
                && MainViewModel.PlatformServices?.AlertAsync(title, message) is { } alertTask)
            {
                await alertTask;
                return;
            }

            if (vm is not null)
            {
                vm.SyncStatus = $"{title}：{message.Replace('\n', ' ')}";
                vm.ShowToast($"{title}：{message.Split('\n')[0]}");
            }
        }
        catch (Exception)
        {
            // 非关键通知失败不影响设置页运行。
        }
    }

    public static Task<bool> ConfirmUpdateAsync(Control host, string title, string message) =>
        ConfirmAsync(host, title, message, "立即更新", "稍后再说");

    public static async Task ExportBackupAsync(Control host, MainViewModel? vm)
    {
        if (TopLevel.GetTopLevel(host) is not { } top) return;
        try
        {
            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "导出数据备份",
                SuggestedFileName = DataBackupService.SuggestedFileName(),
                DefaultExtension = "zip",
                FileTypeChoices =
                [
                    new FilePickerFileType("备份文件")
                    {
                        Patterns = ["*.zip"],
                        MimeTypes = ["application/zip"],
                    },
                ],
            });
            if (file is null) return;

            var localPath = file.TryGetLocalPath();
            int count;
            if (!string.IsNullOrWhiteSpace(localPath))
            {
                count = DataBackupService.CreateBackup(AppPaths.DataDirectory, localPath);
            }
            else
            {
                var tempZip = Path.Combine(
                    AppPaths.DataDirectory,
                    $"export-backup-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}.zip");
                try
                {
                    count = DataBackupService.CreateBackup(AppPaths.DataDirectory, tempZip);
                    await using var src = File.OpenRead(tempZip);
                    await using var dst = await file.OpenWriteAsync();
                    await src.CopyToAsync(dst);
                    await dst.FlushAsync();
                }
                finally
                {
                    try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
                }
            }

            await NotifyAsync(host, vm, "备份完成",
                count > 0 ? $"已导出 {count} 个数据文件。" : "没有可备份的数据文件。");
        }
        catch (Exception ex)
        {
            await NotifyAsync(host, vm, "备份失败", ex.Message);
        }
    }

    public static async Task RestoreBackupAsync(Control host, MainViewModel? vm)
    {
        if (TopLevel.GetTopLevel(host) is not { } top) return;
        try
        {
            var picked = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择数据备份",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("备份文件")
                    {
                        Patterns = ["*.zip"],
                        MimeTypes = ["application/zip", "application/octet-stream", "*/*"],
                    },
                ],
            });
            if (picked.Count == 0 || picked[0] is not { } file) return;

            if (!await ConfirmAsync(host, "从备份恢复",
                    "这会覆盖当前设置、登录态、待办缓存、自建待办与课表。\n"
                    + "恢复前会自动把当前数据另存一份。继续吗？",
                    "继续恢复", "取消"))
                return;

            var safety = DataBackupService.BackupBeforeRestore(AppPaths.DataDirectory);
            if (safety is null)
            {
                await NotifyAsync(host, vm, "无法恢复",
                    "恢复前的自动备份失败，为保护当前数据，已中止恢复。\n"
                    + "请先手动导出一次备份，确认可写后再重试。");
                return;
            }

            var localPath = file.TryGetLocalPath();
            var enteredRestoringMode = false;
            int count;
            try
            {
                // 恢复落盘前先停掉全部后台同步/提醒循环并锁住进程内落盘开关，
                // 防止在恢复或退出前把旧内存快照反写覆盖刚恢复的数据。
                if (vm is not null)
                    await vm.StopBackgroundServicesForRestoreAsync();
                DataCompatibility.EnterRestoringMode();
                enteredRestoringMode = true;

                if (!string.IsNullOrWhiteSpace(localPath) && File.Exists(localPath))
                {
                    count = DataBackupService.RestoreBackup(localPath, AppPaths.DataDirectory);
                }
                else
                {
                    var tempZip = Path.Combine(
                        Path.GetTempPath(),
                        $"restore-backup-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}.zip");
                    try
                    {
                        await using (var src = await file.OpenReadAsync())
                        await using (var dst = File.Create(tempZip))
                        {
                            await src.CopyToAsync(dst);
                        }
                        count = DataBackupService.RestoreBackup(tempZip, AppPaths.DataDirectory);
                    }
                    finally
                    {
                        try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
                    }
                }
            }
            catch
            {
                if (enteredRestoringMode) DataCompatibility.ExitRestoringMode();
                throw;
            }

            await NotifyAsync(host, vm, "恢复完成",
                $"已恢复 {count} 个文件。\n\n恢复前的数据已备份到：\n{safety}"
                + "\n\n应用将退出，请重新打开。",
                blockingOnMobile: true);
            MainViewModel.PlatformServices?.RequestExitForUpdate();
        }
        catch (Exception ex)
        {
            await NotifyAsync(host, vm, "恢复失败", ex.Message, blockingOnMobile: true);
        }
    }

    public static async Task PickWallpaperAsync(Control host, MainViewModel vm)
    {
        if (TopLevel.GetTopLevel(host) is not { } top) return;
        try
        {
            var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择壁纸图片",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("图片")
                    {
                        Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp"],
                        MimeTypes = ["image/*"],
                        AppleUniformTypeIdentifiers = ["public.image"],
                    },
                ],
            });

            if (files.Count == 0 || files[0] is not { } file) return;

            var rawExt = Path.GetExtension(file.Name ?? string.Empty).ToLowerInvariant();
            var ext = rawExt is ".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp" ? rawExt : ".img";
            Directory.CreateDirectory(AppPaths.DataDirectory);
            var dest = Path.Combine(
                AppPaths.DataDirectory,
                $"wallpaper-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}{ext}");
            await using (var src = await file.OpenReadAsync())
            await using (var dst = File.Create(dest))
            {
                await src.CopyToAsync(dst);
            }

            var prev = AppSettings.Current.WallpaperPath;
            vm.SetWallpaper(dest);
            if (!string.Equals(AppSettings.Current.WallpaperPath, dest, StringComparison.OrdinalIgnoreCase))
            {
                try { File.Delete(dest); } catch { }
            }
            else if (!string.IsNullOrWhiteSpace(prev)
                     && !string.Equals(prev, dest, StringComparison.OrdinalIgnoreCase)
                     && prev.StartsWith(AppPaths.DataDirectory, StringComparison.OrdinalIgnoreCase))
            {
                try { if (File.Exists(prev)) File.Delete(prev); } catch { }
            }
        }
        catch (Exception ex)
        {
            vm.WallpaperStatus = $"壁纸读取失败：{ex.Message}";
            vm.SyncStatus = vm.WallpaperStatus;
        }
    }

    public static async Task PickAvatarAsync(Control host, MainViewModel vm)
    {
        if (TopLevel.GetTopLevel(host) is not { } top) return;
        try
        {
            var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择自定义头像图片",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("图片")
                    {
                        Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp"],
                        MimeTypes = ["image/*"],
                        AppleUniformTypeIdentifiers = ["public.image"],
                    },
                ],
            });

            if (files.Count == 0 || files[0] is not { } file) return;

            await using var src = await file.OpenReadAsync();
            using var ms = new MemoryStream();
            await src.CopyToAsync(ms);
            await vm.ApplyPickedAvatarAsync(ms.ToArray());
        }
        catch (Exception ex)
        {
            vm.AvatarStatusText = $"读取头像图片失败：{ex.Message}";
        }
    }

    public static async Task ExportPeriodSchedulesAsync(Control host, MainViewModel vm)
    {
        if (TopLevel.GetTopLevel(host) is not { } top) return;
        try
        {
            string json;
            try
            {
                json = vm.PeriodsEditor.ExportJson();
            }
            catch (ArgumentException ex)
            {
                vm.PeriodsEditor.Status = $"导出前校验失败：{ex.Message}";
                vm.PeriodsEditor.StatusIsError = true;
                return;
            }

            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "导出节次时间表",
                SuggestedFileName = "period-schedules.json",
                DefaultExtension = "json",
                FileTypeChoices =
                [
                    new FilePickerFileType("时间表 JSON")
                    {
                        Patterns = ["*.json"],
                        MimeTypes = ["application/json"],
                    },
                ],
            });
            if (file is null) return;

            await using var stream = await file.OpenWriteAsync();
            await using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            await writer.WriteAsync(json);
            await writer.FlushAsync();

            vm.PeriodsEditor.Status = $"已导出 {vm.PeriodsEditor.Profiles.Count} 套时间表到 {file.Name}。";
            vm.PeriodsEditor.StatusIsError = false;
            vm.ShowToast("时间表已导出");
        }
        catch (Exception ex)
        {
            vm.PeriodsEditor.Status = $"导出失败：{ex.Message}";
            vm.PeriodsEditor.StatusIsError = true;
        }
    }

    public static async Task ImportPeriodSchedulesAsync(Control host, MainViewModel vm)
    {
        if (TopLevel.GetTopLevel(host) is not { } top) return;
        try
        {
            var picked = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "导入节次时间表",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("时间表 JSON")
                    {
                        Patterns = ["*.json"],
                        MimeTypes = ["application/json", "text/plain", "*/*"],
                    },
                ],
            });
            if (picked.Count == 0 || picked[0] is not { } file) return;

            await using var stream = await file.OpenReadAsync();
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var json = await reader.ReadToEndAsync();
            if (await vm.PeriodsEditor.ImportJsonAsync(json))
                vm.ShowToast("时间表已导入并保存");
        }
        catch (Exception ex)
        {
            vm.PeriodsEditor.Status = $"导入失败：{ex.Message}";
            vm.PeriodsEditor.StatusIsError = true;
        }
    }

    public static async Task SavePeriodsAsync(MainViewModel vm)
    {
        try
        {
            await vm.PeriodsEditor.SaveAsync();
        }
        catch (Exception ex)
        {
            vm.PeriodsEditor.Status = $"保存失败：{ex.Message}";
            vm.PeriodsEditor.StatusIsError = true;
        }
    }

    public static async Task CopyYktSessionAsync(Control host, MainViewModel vm)
    {
        try
        {
            var shareText = vm.GetYktShareText();
            if (string.IsNullOrWhiteSpace(shareText))
            {
                vm.YktShareStatusIsError = true;
                vm.YktShareStatus = "当前尚未登录雨课堂，暂无可复制的会话。";
                return;
            }

            var clipboard = TopLevel.GetTopLevel(host)?.Clipboard;
            if (clipboard is null)
            {
                vm.YktShareStatusIsError = true;
                vm.YktShareStatus = "当前环境无法访问剪贴板。";
                return;
            }

            await clipboard.SetTextAsync(shareText);
            vm.YktShareStatusIsError = false;
            vm.YktShareStatus = "已复制雨课堂会话到剪贴板（仅限本人跨设备共用，切勿发给他人）。";
            vm.ShowToast("已复制雨课堂会话");
        }
        catch (Exception ex)
        {
            vm.YktShareStatusIsError = true;
            vm.YktShareStatus = $"复制失败：{ex.Message}";
        }
    }

    public static async Task ImportYktSessionFromClipboardAsync(Control host, MainViewModel vm, TextBox inputBox)
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(host)?.Clipboard;
            if (clipboard is null)
            {
                vm.YktShareStatusIsError = true;
                vm.YktShareStatus = "当前环境无法读取剪贴板，请直接粘贴到下方输入框后点「导入」。";
                return;
            }

            var text = await clipboard.TryGetTextAsync();
            if (string.IsNullOrWhiteSpace(text))
            {
                vm.YktShareStatusIsError = true;
                vm.YktShareStatus = "剪贴板为空，请先在另一台设备点击「复制当前会话」。";
                return;
            }

            if (await vm.ImportYktShareTextAsync(text))
                inputBox.Text = string.Empty;
        }
        catch (Exception ex)
        {
            vm.YktShareStatusIsError = true;
            vm.YktShareStatus = $"读取剪贴板失败：{ex.Message}";
        }
    }

    public static async Task ImportYktSessionFromInputAsync(MainViewModel vm, TextBox inputBox)
    {
        try
        {
            var text = inputBox.Text ?? string.Empty;
            if (await vm.ImportYktShareTextAsync(text))
                inputBox.Text = string.Empty;
        }
        catch (Exception ex)
        {
            vm.YktShareStatusIsError = true;
            vm.YktShareStatus = $"导入失败：{ex.Message}";
        }
    }

    public static async Task LogoutCloudAccountAsync(Control host, MainViewModel vm)
    {
        try
        {
            if (TopLevel.GetTopLevel(host) is Window || MainViewModel.PlatformServices is not null)
            {
                if (!await ConfirmAsync(host, "退出云账号",
                        "将吊销本机云账号令牌并停止云同步，本机已保存的待办、课表和学习平台登录态不会丢失。确定退出吗？",
                        "退出登录", "取消"))
                    return;
            }
            await vm.LogoutCloudAccountCommand.ExecuteAsync(null);
        }
        catch (Exception ex)
        {
            vm.CloudAccountStatusIsError = true;
            vm.CloudAccountStatusText = $"退出云账号失败：{ex.Message}";
        }
    }

    public static async Task LogoutYktAsync(Control host, MainViewModel vm)
    {
        try
        {
            if (TopLevel.GetTopLevel(host) is Window || MainViewModel.PlatformServices is not null)
            {
                if (!await ConfirmAsync(host, "退出登录",
                        "将清除本机保存的雨课堂登录态，需要重新扫码。确定吗？",
                        "退出登录", "取消"))
                    return;
            }
            await vm.LogoutCommand.ExecuteAsync(null);
        }
        catch (Exception ex)
        {
            SidebarView.ReportHandlerFailure(vm, "退出登录", ex);
        }
    }

    public static async Task LogoutChaoxingAsync(Control host, MainViewModel vm)
    {
        try
        {
            if (TopLevel.GetTopLevel(host) is Window || MainViewModel.PlatformServices is not null)
            {
                if (!await ConfirmAsync(host, "退出学习通",
                        "将清除本机保存的学习通登录态，需要重新登录。确定吗？",
                        "退出登录", "取消"))
                    return;
            }
            await vm.LogoutChaoxingAsync();
        }
        catch (Exception ex)
        {
            vm.SyncStatus = $"退出学习通失败：{ex.Message}";
        }
    }

    public static async Task LogoutPigaiAsync(Control host, MainViewModel vm)
    {
        try
        {
            if (TopLevel.GetTopLevel(host) is Window || MainViewModel.PlatformServices is not null)
            {
                if (!await ConfirmAsync(host, "退出批改网",
                        "将清除本机保存的批改网登录态，需要重新登录。确定吗？",
                        "退出登录", "取消"))
                    return;
            }
            await vm.LogoutPigaiAsync();
        }
        catch (Exception ex)
        {
            vm.SyncStatus = $"退出批改网失败：{ex.Message}";
        }
    }
}
