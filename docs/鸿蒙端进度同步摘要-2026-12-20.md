# UniversityToDo 主仓进展同步摘要（2026-12-20 · 供 UniversityToDO_HarmonyOS 对齐）

> 整理日期：2026-12-20  
> 来源仓库：`D:\Project\UniversityToDo`（基线 `v1.7.1` `ba94e38` + 2026-12-20 工作区最新改动）  
> 目标仓库：`D:\Project\UniversityToDO_HarmonyOS`（接续 `sync-from-main-2026-12-19.md`）  
> 安全声明：本文档不含任何令牌、密钥、密码、个人学号或 Cookie。

---

## 一、同步优先级总览

| 优先级 | 模块 | 核心变化 | 鸿蒙端建议动作 |
| --- | --- | --- | --- |
| **P0** | 正方教务调课信息解析与同步清理 | 修复 `xskbcx.js` 调课 `<u class="title showJxbtkjl">【调】...</u>` 被丢弃为“空课块”的根因；增强混合周次解析；重导课表时自动清理同课程过期旧排课 | 同步更新正方列表视图标题正则、字段空格提取、周次按段单双周解析及调课同步合并策略 |
| **P0** | 完美水电历史电费免登录直连 | 实测确认旧版免登录 `SWAEServlet` 开放 `getstroomday` 接口，单次请求可直取近 200+ 天真实每日用电、剩余电量与累计读数 | 在电费刷新时追加 `getstroomday` 请求并持久化每日记录；当天未结算时用累计读数差补齐实时用电 |
| **P0** | 历史水费仅按月排列、全量获取与 4 人均摊 | 修复未设开学日历史水费为空的 bug；加固 DataTables 全量读取与翻页；水费图表固定仅按月展示；列表收缩为滑动列表并全链路计算 4 人均摊（人均水费） | 同步水费抓取/拆分/按月归组逻辑，水费图表去掉按天视图，补充 `÷4` 人均展示与紧凑滚动列表 |
| **P1** | 雨课堂 401000 稳定性、竞态隔离与应用内重登闭环（GitHub Issue #2） | 根治旧 `_api` 迟到 `Set-Cookie`/401 覆写或误杀新会话；补齐内置窗口重登后立即刷新与重启自动同步闭环；401000 增加 1.2 秒复核与脱敏诊断明细 | 对照检查鸿蒙端雨课堂会话代际隔离、WebView 重登回写后的自动刷新闭环与 401000 复核/日志诊断 |

---

## 二、P0 · 正方教务系统调课信息完整读取与旧排课清理

### 2.1 问题根因（已对照 ZCST 线上 `/js/comp/jwglxt/pkgl/kbcx/xskbcx.js` 确认）
1. **调课课程标题标签变更导致整块丢失**：
   - 正常课程在列表视图（`kblist_table`）中渲染为：
     `<span class="title"><font color="blue">课程名★</font></span>`
   - 当 `xskbsfxstkzt == 1 && item.jxbsftkbj == 1`（存在调课记录）时，渲染变为：
     `<u class='title showJxbtkjl' data-jxb_id='...' style='cursor: pointer;'><font color='blue'>【调】课程名★</font></u>`（部分学校/配置为 `title1`，英文环境为 `【Tune】`）。
   - 旧正则写死 `class="title"` + `</span>`，导致所有调课课程标题匹配失败、名称为空而被直接丢弃。
2. **字段值含空格被提前截断**：旧字段提取 `[^<\s]+` 遇到 `周数：1-5周, 7-16周` 或 `上课地点：六教 M305` 会在空格处截断。
3. **调课后混合单双周与带空格多段周次解析失败**：如 `2-14周(双),15周` 会把补课单周 `15` 误标成 `Even` 导致该周不可见；`1-5周, 7-16周` 逗号后空格导致正则失配。
4. **重新导入不清理旧周次导致新旧排课重叠**：原 `ScheduleMerge.Merge` 只增不删且匹配键含 `StartWeek|EndWeek`，例如 `1-16周` 调课后拆成 `1-5周`、`7-16周` + 周六 `6周`，重导后旧的 `1-16周` 仍残留。

### 2.2 主仓实现方案（供鸿蒙端对照移植）
- **参考文件**：`Services/ZhengfangHtml.cs`、`Services/ZhengfangParser.cs`、`Services/ScheduleMerge.cs`、`Services/JwCaptureService.cs`
- **HTML 抽取修复**：
  - 标题正则改为兼容 `span`/`u`、单双引号及多类名：`<(span|u)\b[^>]*\bclass\s*=\s*["'][^"']*\btitle1?\b[^"']*["'][^>]*>([\s\S]*?)</\1>`（取第 2 捕获组）。
  - 字段提取改为匹配到下一个 `<`：`label + \s*[：:]\s*([^<]+)` 后做 HTML 实体解码与 `Trim()`。
- **JSON 与周次解析修复**：
  - `kbList` 单条记录补充读取 `jxbsftkbj`（支持数字 `1` 或字符串 `"1"`），为 `1` 且未带前缀时自动补 `【调】` 保持与列表视图口径一致。
  - `ParseWeekRange` 改为先剥离节次括号（如 `(1-2节)`），按分隔符拆分后逐段 `Trim()` 并独立判定各段单双周；仅当末段带 `(单)/(双)` 且前段均不含 `周` 与单双标注时（如 `1-8,10-16周(单)`）才共享奇偶；单周补课（`start == end` 且本段未标注单双）强制回归 `Every`。
- **教务整页同步清理（`SyncImportedTerm`）**：
  - 新增课程名归一化 `NormalizeCourseName(name)`：剥离前导 `【调】`、`【Tune】`、`【重修】`、`[调]`、`（调）`、`(调)` 后去空白转小写；`MatchKey` 改用归一化课程名，`SameContent` 纳入原始显示名比较以便更新 `【调】` 标题。
  - 整页导入时收集本次 `incoming` 出现的全部归一化课程名集合 `incomingCourses`：对于本学期内属于 `incomingCourses` 但其精确槽位（星期/节次/起止周/单双周）已不在本次最新课表中的旧条目**自动移除**；不属于 `incomingCourses` 的课程（如用户手动添加的课程、其他学期课程）**完整保留不误删**。

---

## 三、P0 · 完美水电历史电费免登录直连（`getstroomday`）

### 3.1 实测接口契约（已用 ZCST `customercode=1399` 真实房间验证）
完美水电旧版免登录接口 `SWAEServlet` 不仅支持 `getbindroom`，也**直接免登录开放以下历史接口**（无需完美校园 JWT）：
- **请求地址**：`POST https://xqh5.17wanxiao.com/smartWaterAndElectricityService/SWAEServlet`
- **请求头**：`Referer: https://xqh5.17wanxiao.com/userwaterelecmini/index.html`、`X-Requested-With: com.newcapec.mobile.ncp`
- **表单字段**（`application/x-www-form-urlencoded`）：
  - `customercode`: `1399`
  - `command`: `JBSWaterElecService`
  - `method`: `getstroomday`
  - `param`: JSON 字符串：
    ```json
    {
      "cmd": "getstroomday",
      "businesstype": "0",
      "roomverify": "<getbindroom 返回的 roomverify>",
      "account": "<学号>",
      "starttime": "2026-06-01",
      "endtime": "2026-12-20",
      "page": 1,
      "pagesize": 250,
      "timestamp": "yyyyMMddHHmmssfff"
    }
    ```
- **响应格式**：外层 `{ "code_": 0, "result_": "true", "body": "<内层 JSON 字符串>" }`；内层解析后：
  ```json
  {
    "result": "0",
    "message": "房间日报查询成功",
    "data": [
      {
        "statdate": "2026-12-19",
        "dayuse": "13.06",
        "odd": "134.12",
        "sumse": "6466.68",
        "day_sumbuy": "0.00",
        "day_sumbuyfare": "0.00"
      }
    ]
  }
  ```
  实测单次 `pagesize=250` 可一次返回近 6 个月全部 200+ 天真实抄表记录。

### 3.2 主仓实现策略
- **参考文件**：`Models/ElectricityModels.cs`、`Services/ElectricityApiClient.cs`、`ViewModels/ElectricityViewModel.cs`
- 刷新 `getbindroom` 成功后，为每个绑定宿舍拉取 `[近 6 个月月初, 今天]` 的 `getstroomday` 日报并缓存到 `ElectricityCacheFile.DailyRecords`（按 `(RoomVerify, Date)` 去重，保留最近 220 天）；历史接口偶发失败时静默降级，不阻断余额更新。
- **日用电取值优先级**：
  1. 优先命中 `DailyRecords` 中对应日期的官方 `DayUse`；
  2. 当天尚未出日报（系统每晚 23:30 抄表结算）时，若存在昨日 `SumUse` 且今日刚刷新过余额，用 `Math.Round(Math.Max(0, room.Use - yesterday.SumUse), 2)` 补齐今日实时已用电量；
  3. 最后回退原有的本地快照读数差估算。
- **月用电**：累加当月每日用电即得到精准月总耗电。

---

## 四、P0 · 历史水费仅按月排列、全量获取修复、滑动列表与 4 人均摊

### 4.1 水费页面实情与根因
1. ZCST 水费页（`mapp.zcst.edu.cn/.../waterCharges/.../index.jsp`）表格按时间**正序排列**（第 1 页最早、尾页最新，10 条/页，可达 110+ 条），且部分用水量带原始浮点尾数（如 `6.000000000000002`）。
2. 旧逻辑在未设置「学期第一周周一（`TermStartDate`）」时：`FilterHistoryBySemester` 直接返回空列表，且 `FilterBySemester` 把全部 110 条历史都算进了当期合计；而未开启往期开关时仅截取最后一个抄表日，遗漏了本学期前几个月的账单。
3. 旧翻页脚本仅查 `.paginate_button.previous` 且单页等待偏短；图表层将按月抄表的水费强行摊分到近 7 天，列表层按冷水/热水散条平铺导致卡片过长。

### 4.2 主仓实现方案
- **参考文件**：`Models/WaterModels.cs`、`Services/WaterService.cs`、`ViewModels/WaterViewModel.cs`、`ViewModels/UtilityUsageViewModel.cs`、`Views/ElectricityView.axaml`、`ViewModels/MainViewModel.OverviewCards.cs`
- **全量获取加固**：
  - 优先探测页面 jQuery DataTables 实例（`dt.rows().nodes()` / `dt.rows().data()`），若为客户端分页一次直取全部 110+ 行；
  - 服务端分页回落时：尾页定位兼容 `.paginate_button, .pagination a/button`；回翻优先找当前激活页码 `curNum` 直接点击 `curNum - 1`，再回落 `<`/`‹`/`上一页`/`.previous`；单页等待放宽至 6 秒并按页签名去重；
  - 未开启往期开关但已设 `TermStartDate` 时，从尾页起按需回翻直到覆盖整个本学期全部账单；
  - 解析每行时对 `Usage` 与 `Fee` 执行 `Math.Round(val, 2)` 清洗浮点毛刺。
- **当期 / 历史拆分与按月归组**：
  - 新增 `SplitCurrentAndHistory(bills, semesterStart)`：已设 `TermStartDate` 按学期日切分；**未设 `TermStartDate` 时以最新抄表所在月份作为当期，其余更早月份全部归入历史**（不再返回空）。
  - 新增 `WaterMonthlySummary` 与 `GroupByMonth(bills)`：按账单归属月份（读表结束日 `EndDate` 的 `yyyy-MM`）合并同月冷水/热水，严格按月份**由近到远倒序排列**，生成 `MonthLabel`（`2026年11月`）、`PeriodText`、`TotalUsage`、`TotalFee`、`DetailText`（如 `冷水 15 m³ (¥46.20) · 热水 8 m³ (¥190.40)`）。
  - 月柱状图 `GetMonthlyUsage(year, month)` 直接汇总归属该月的账单用水量，不再跨月按天摊分。
- **UI 收缩滑动与 4 人均摊**：
  - **水费柱状图固定仅按月展示**（标题 `用水量（m³ · 仅按月）`，不再随电费切换到近 7 天按天视图；分段切换按钮明确作用于电费按天/按月）。
  - **收缩为纵向滑动列表**：本学期水费明细与历史水费（按月）均改为紧凑行高并套入定高滑动容器（桌面端分别 `MaxHeight="152"` 与 `260"`），避免多月账单把页面拉长。
  - **全链路 4 人均摊（`DefaultShareCount = 4`，`MidpointRounding.AwayFromZero` 保留 2 位小数）**：
    - 本学期合计卡展示 `4人均摊 · 人均 ¥ X.XX（Y m³）`；
    - 每条冷/热水明细与每个历史月份条目均展示对应的 `人均 ¥ X.XX`；
    - 首页概览卡片副标题同步展示人均水费。

---

## 五、P1 · 雨课堂 401000 稳定性、竞态隔离与应用内重登闭环（GitHub Issue #2）

> 背景：用户反馈 Windows 端雨课堂频繁遇到服务端 `401000 (Session not exists)`，存在“重登后偶发仍不可用”及“应用内窗口重登后主界面变已登录但作业不刷新、自动同步未恢复”等问题。

### 5.1 关键修复点（参考文件：`Services/YktApiException.cs`、`Services/YktApiClient.cs`、`Services/SourceSyncCoordinator.cs`、`ViewModels/MainViewModel.cs`）
1. **会话代际隔离（杜绝旧会话覆写/误杀新会话）**：
   - 统一经 `ReplaceYktApi(next)` 切换/释放雨课堂 API 实例：销毁旧实例前先退订 `SessionRefreshed` 事件。
   - `OnYktSessionRefreshed(source, refreshed)` 切回 UI 线程后严格校验 `ReferenceEquals(_api, source)`，丢弃旧实例迟到的 `Set-Cookie`。
   - 手动与自动同步在落盘 `validated` / `auth-failed`、更新失效横幅及清理 `_api` 时，统一切回 UI 线程并校验发起同步的 `syncedYktApi` 是否仍是当前活跃 `_api`；同时消除自动同步 `batch.YktAuthFailure` 连续写两次 `auth-failed` 日志的缺陷。
2. **应用内窗口重登完整闭环（`AdoptInAppYktSessionAsync`）**：
   - 过滤“WebView 尚未完成扫码、仍残留上次已报 401000 失效的同一个旧 `sessionid`”的误触发；
   - 捕获到新 `sessionid` 或从失效态恢复时，与设置页登录走同一闭环：**停 `AutoSync` + 等在途同步停稳 → 替换 `_api` → 落盘 `inapp-webview-refreshed` → 调用不含“运行中即取消”语义的 `RunRefreshCoreAsync()` 立即刷新 → 成功后确保恢复 `AutoSync`**。
3. **401000 脱敏诊断与 1.2 秒二次复核**：
   - `YktAuthExpiredException` 保留 `HttpStatusCode`、`EndpointPath`（剥离 query 参数防泄露）与脱敏 `ServerMessage`，写入 `session-history.log` 的 `detail=`（如 `detail=endpoint=/v2/api/web/courses/list http=401 errmsg=Session_not_exists`）。
   - `SourceSyncCoordinator.SyncYktAsync` 首次收到 `YktAuthExpiredException` 时，延迟 `1200ms` 用 `GetCoursesAsync` 复核 1 次：若为网关瞬时抖动则自动重试本次同步，仅当复核仍鉴权失败才判死。
   - 提示文案改为客观表述：“雨课堂服务端会话已失效（可能因服务端定期回收，或在其他浏览器/微信端重新登录被顶掉），请到 设置 → 账号 或应用内雨课堂窗口重新登录。”

---

## 六、主仓验证状态与鸿蒙端对齐清单

- **主仓验证**：桌面端（0 警告 0 错误）、安卓端（0 错误）、`--jsoncheck` 离线自检（已补齐调课解析与旧排课清理、`getstroomday` 与今日实时补差、水费按月归组与 4 人均摊、Issue #2 诊断/竞态/内置窗口重登回归断言）全部通过。
- **鸿蒙端落地 Checklist**：
  - [ ] 正方课表解析支持 `<u class="title showJxbtkjl">【调】...</u>`、字段含空格、按段单双周及 `SyncImportedTerm` 旧排课清理
  - [ ] 完美水电接入免登录 `getstroomday` 历史日报 + 今日实时差值补齐 + 本地缓存
  - [ ] 水费支持 DataTables 全量提取/健壮翻页、无 `TermStartDate` 历史不清空、按月归组倒序、水费柱状图仅按月展示、列表改紧凑滑动并全链路计算 4 人均摊
  - [ ] 雨课堂补齐会话代际校验、应用内 WebView 重登自动刷新与自动同步闭环、401000 1.2 秒复核与脱敏 `detail` 日志
