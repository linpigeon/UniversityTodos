namespace UniversityTodos.ViewModels;

/// <summary>
/// 移动端（Android）设置页的导航目标：
/// <see cref="Hub"/> 为 Material 3 Expressive 分组主页，其余每项对应一张独立扁平子页，
/// 点击后直接呈现该模块自己的卡片，不再复用桌面端的折叠下拉框（Expander）。
/// </summary>
public enum MobileSettingsPage
{
    Hub = -1,
    CloudAccount = 0,
    PlatformAccounts = 1,
    Campus = 2,
    Timetable = 3,
    Utility = 4,
    Appearance = 5,
    SyncReminder = 6,
    CloudPush = 7,
    Widgets = 8,
    UpdateAbout = 9,
    BackupStatus = 10,
    SmartParse = 11,
}
