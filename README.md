# 大学事项综合待办 · UniversityTodos

基于 Avalonia（.NET 10）构建的 **Windows / Linux / Android** 跨平台校园待办与工具应用：自动聚合 **长江雨课堂**、**学习通（超星）**、**批改网（句酷）** 的作业、考试与公告，整合课程表、成绩/考试查询、宿舍水电费与自建事项。

桌面端采用 **Windows 11 Fluent 2 × Bento** 半透明界面，移动端采用 **Android Material 3 Expressive** 风格。

> 仓库：GitHub `linpigeon/UniversityTodos` · Gitea `lin/UniversityTodos`  
> 更新日志见 [CHANGELOG.md](CHANGELOG.md)；本地开发、打包发版与自检手册已拆分至 [docs/](docs/开发指南.md)。

![主界面预览（Windows 11 Fluent 2 × Bento）](docs/screenshots/app-main.png)

<details>
<summary>查看更多界面截图（自适应课表 / 宿舍水电费 / Android Material 3）</summary>

#### Windows 桌面端

| 自适应课程表 | 宿舍水电费与用量趋势 |
|---|---|
| ![课程表](docs/screenshots/app-timetable.png) | ![宿舍水电费](docs/screenshots/app-electricity.png) |

#### Android 移动端（Material 3 Expressive）

| 我的一天（横向概览 + FAB） | 深色任务列表 | 课表底部详情弹窗 | 分组设置主页 |
|---|---|---|---|
| ![Android 我的一天](docs/screenshots/android-myday.png) | ![Android 深色列表](docs/screenshots/android-list-dark.png) | ![Android 课表](docs/screenshots/android-timetable.png) | ![Android 设置](docs/screenshots/android-settings.png) |

</details>

---

## 核心功能

### 多平台待办与提醒
- **三源聚合**：自动拉取雨课堂、学习通、批改网的作业/作文与考试，真实同步作答进度，逾期自动标红，公告支持未读分组与一键已读。
- **分组、排序与自动优先级**：支持按来源或科目分组、按时间或优先级排序；平台作业按剩余时间自动划分 3 天内 / 3–5 天 / 5–7 天 / 7 天以上，自建待办支持截止时间、提醒时间、标签、备注、星标与「我的一天」。
- **定时同步与多维提醒**：默认每 30 分钟静默同步，支持新作业通知、临近截止提前提醒、上课前提醒与每日逾期汇总，休眠恢复 30 分钟内自动补发。
- **跨端共享与应用内免登**：支持雨课堂跨端共享会话避免电脑与手机互踢；侧边栏「打开雨课堂」旁提供折叠式二级快捷入口，一键免登直达 **学习通 / 批改网 / 教务系统 / 学校 OA**。
- **自建三端实时云同步（Windows / Android / 鸿蒙）**：仓库内置零依赖 Docker + SQLite 同步服务端 [sync-server/](sync-server/README.md)，支持用户自行部署并双向同步自建待办、勾选/星标/我的一天/已读标记、多套错峰课程时间表与自定义 Bento 卡片；支持 SSE 跨端实时推送、独立定时周期与一键配对链接，主界面同步按钮旁提供多状态云朵图标与最近同步时间悬停提示。

### 课表、教务与校园工具
- **自适应课程表**：支持正方教务一键导入、手工编辑与 CSV/TSV 模板批量导入；网格宽高随窗口尺寸实时自适应，支持**多套错峰作息时间表**（按教室、星期与周次自动匹配，内置图示预设并支持 JSON 导入导出）。
- **考试与成绩**：复用教务会话查询分学期考试安排、课程成绩及专业执行计划，汇总最低毕业学分、已获学分、加权平均绩点与百分制平均分，均支持离线缓存。
- **宿舍水电费**：通过完美校园学号查询宿舍剩余电量、近 7 日用量与低电量系统提醒；通过统一身份认证查询本学期与往期冷热水账单，支持离线缓存。

### 双端体验与隐私安全
- **Windows 桌面端**：Fluent 2 三栏布局、自定义 Bento 今日概览卡片、亚克力/Mica 磨砂、自定义壁纸与透明度滑块、浅色/深色/跟随系统、托盘常驻与独立**桌面小组件**。
- **Android 移动端**：Material 3 Expressive 表面色阶、拼接圆角设置主页、折叠搜索栏与右下角 FAB、横向滑动今日概览条、课表底部弹窗及原生 M3 表单控件。
- **本地加密与数据备份**：全部会话 Cookie 与可选账密凭据仅存本机，分别通过 **Windows DPAPI** 与 **Android Keystore** 加密；支持一键导出/恢复数据备份 zip。

---

## 下载与安装

前往 GitHub / Gitea 的 Releases 页面下载对应平台的发行包：

| 平台 | 推荐文件 | 说明 |
|---|---|---|
| **Windows（首次安装）** | `UniversityTodos-<tag>-Setup.exe` | 按用户安装（无需管理员权限），默认装到 `%LOCALAPPDATA%\Programs\大学事项综合待办`，自动建快捷方式并可迁移旧版数据 |
| **Windows（绿色/更新）** | `UniversityTodos-<tag>-win-x64.zip` | 单文件免安装版本，也是应用内自动更新使用的包 |
| **Linux（x64）** | `UniversityTodos-<tag>-linux-x64.tar.gz` | .NET 10 自包含单文件发行包（解压后 `chmod +x ./UniversityTodos.Desktop` 即可运行） |
| **Android** | `UniversityTodos-<tag>-android.apk` | 直接安装；后续可在应用内 **设置 → 关于** 一键检查并覆盖更新 |

> 安装包目前未做商业代码签名，Windows SmartScreen 提示时选择「更多信息 → 仍要运行」即可。已在用旧版时，可在 **设置 → 关于 → 下载安装版…** 自动下载，下载后先退出再运行安装向导。

---

## 快速上手

启动后**直接进入主界面**，无需前置登录；点击顶部「去登录」或进入 **设置 → 账号**，按需登录任意平台即可合并展示待办：

1. **雨课堂**：点「扫码登录 / 重新登录」手动扫码或账密登录（Android 端自动切至账密/短信登录）；支持跨端共享会话，桌面缺少 WebView2 时可粘贴 Cookie 兜底。
2. **学习通（超星）**：支持 WebView 手动登录，或加密保存账密后一键登录（优先静默直登，遇验证码自动切回当前页面）。
3. **批改网（句酷）**：支持 WebView 网页登录、微信授权与可选加密账密一键登录，登录后自动同步未完成作文。
4. **教务与水电费**：教务系统在课表 / 考试页复用加密会话 Cookie（不存教务账密）；宿舍电费仅需填写完美校园学号，水费通过统一身份认证后台读取并本地缓存。

### 桌面小组件（Windows）

从 **托盘菜单 → 显示桌面小组件**（或设置页）开启：无边框半透明玻璃面板，可拖动与缩放并记忆位置，直接复用主程序数据不额外发请求，双击直达原页面、点选复选框同步本地标记。

<img src="docs/screenshots/widget.png" alt="桌面小组件" width="280" />

---

## 数据存放与迁移

- **安装 / 便携模式**（exe 旁存在 `portable.flag`）：业务 JSON 存于 `<安装目录>\Data\`，WebView2 缓存存于 `<安装目录>\Cache\WebView2\`，卸载默认保留 `Data`。
- **兼容模式**（无 `portable.flag`，如直接解压 zip）：业务 JSON 存于 `%LOCALAPPDATA%\UniversityTodos\`；首次启动检测到旧版 `%LOCALAPPDATA%\HomeworkReminder` 时会自动复制迁移。

全部 21 个数据/日志文件说明、`settings.json` 配置项及手工迁移步骤详见 **[docs/数据与迁移说明.md](docs/数据与迁移说明.md)**。

---

## 已知限制

- 雨课堂不提供「学生侧标记作业完成」接口，应用内勾选仅用于本地待办管理，不回写远端状态。
- 各平台接口均来自网页端实测，站点前端改版时可能出现单源异常；同步引擎已做单源容错与缓存保留，不会影响其他平台。
- Windows 与 Android 两端已实测可用；iOS / Browser 工程仅保留模板，尚未验证。

---

## 开发者与专题文档

开发、构建、发版、自检与各模块规格文档均已整理在 `docs/` 目录下：

| 文档 | 说明 |
|---|---|
| [docs/开发指南.md](docs/开发指南.md) | 本地开发、离线 NuGet 缓存策略、项目结构与关键实现备忘 |
| [docs/发布与自检指南.md](docs/发布与自检指南.md) | 打包模式、代码签名、双端发版流程、全量 CLI 自检命令与调试环境变量 |
| [docs/数据与迁移说明.md](docs/数据与迁移说明.md) | 数据模式、文件清单、`settings.json` 字段与旧版迁移说明 |
| [docs/三源作业获取实现规格.md](docs/三源作业获取实现规格.md) | 雨课堂 / 学习通 / 批改网接口端点、参数、解析规则与注意事项 |
| [docs/数据源获取逻辑.md](docs/数据源获取逻辑.md) | 整体同步架构与多源缓存合并逻辑 |
| [docs/界面设计规格.md](docs/界面设计规格.md) | 桌面与移动端色板令牌、控件规范与响应式布局 |
| [docs/安卓端实现逻辑.md](docs/安卓端实现逻辑.md) | Android 宿主架构与 WebView Cookie 桥接说明 |
| [docs/教务课表导入.md](docs/教务课表导入.md) | 正方教务课表解析内核与安全边界 |
| [docs/云同步协议v1.md](docs/云同步协议v1.md) | Windows / Android / 鸿蒙三端云同步协议 v1 与 SSE 实时推送规范 |
| [sync-server/README.md](sync-server/README.md) | 零依赖自建云同步服务端（Docker Compose + SQLite + Nginx/Caddy）部署指南 |
| [CHANGELOG.md](CHANGELOG.md) | 历史版本变更记录 |
