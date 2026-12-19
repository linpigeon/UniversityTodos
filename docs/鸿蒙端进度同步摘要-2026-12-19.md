# UniversityToDo 主仓进展同步摘要（供 UniversityToDO_HarmonyOS 对齐）

> 整理日期：2026-12-19  
> 来源仓库：`D:\Project\UniversityToDo`（基线 `v1.7.0` `59f9163` + 2026-12-18~19 工作区最新进展）  
> 目标仓库：`D:\Project\UniversityToDO_HarmonyOS`（对照交接基线 `2026-12-13` / `v1.7`）  
> 安全声明：本文档不含任何令牌、密钥、密码或 Cookie。

---

## 一、同步优先级总览

| 优先级 | 模块 | 核心变化 | 鸿蒙端建议动作 |
| --- | --- | --- | --- |
| **P0** | 统一云服务端 `cloud-server` & 云账号/头像/推送协议 | 合并同步与推送后端，新增账密注册审批、头像同步、设备推送分类治理、离线通知收件箱与 SSE 新事件 | 接入云账号登录/审批与头像同步；监听 `push_token_invalid` / `profile_updated` SSE；对接 `pushEnabled` / `pushCategory` / `pushProfile` |
| **P0** | 「已完成」统一语义与复选框状态修复 | 自建待办与手动勾选作业统一按「已完成」归类并清理矛盾角标，锁定平台已完成勾选态 | 核对列表筛选、统计角标与勾选锁定逻辑，确保跨端状态一致 |
| **P1** | 校内信息门户替换 + 教务/门户双保活 | 原「学校 OA (`oa.zcst.edu.cn`)」更换为「珠海科技学院信息门户 (`my.zcst.edu.cn`)」；新增教务 10 分钟心跳与信息门户 CAS 无感换票保活 | 更新快捷入口 URL/文案；复用统一认证 Cookie 池并接入 `checkUser.jsp` + 教务心跳 |
| **P1** | 全局搜索跨页直达与返回原页 | 在课表/水电/考试/设置/网课等任意页面搜索时自动切出全站结果，清空自动返回原页 | 对齐全站搜索范围（含已完成与公告）及搜索态交互 |
| **P1** | 新手向导 & 紧凑日期时间选择 | 新增 5 步可重看新手向导（含一键直达）；待办时间选择合并为紧凑单视图（含快捷时间 `09:00/12:00/18:00/23:59`） | 对照更新鸿蒙新手向导文案与直达跳转；按需简化日期时间选择交互 |
| **P2** | 桌面端快捷平台多开 & UI 细节 | 桌面端应用内浏览器支持多开独立窗口并共享 WebView2 登录态 | 鸿蒙端按移动端形态决定是否做多标签/多窗，非强制 |

---

## 二、P0 · 统一云服务端 `cloud-server` 与协议升级（已部署于 `https://sync.pigeon-lin.top`）

原 `sync-server` 与鸿蒙独立推送后端已整合为单一零第三方依赖的 `cloud-server/`（Node.js 22 + SQLite WAL），同一域名同时提供 **三端实时云同步 + 云账号/头像 + 鸿蒙 Push Kit 推送 + 离线通知收件箱 + Web 管理面板 `/admin`**，并 100% 向下兼容旧版 `/v1/sync`、`/v1/events` 与 `/v1/devices/:id`。

### 2.1 云账号、审批与设备治理 API
- `GET /v1/auth/info`：获取服务端注册策略（当前采用**管理员审批模式，无邀请码**）与模块启用状态。
- `POST /v1/auth/register`：用户名 + 密码注册，自动识别当前设备信息；若处于待审批状态返回一次性 `registrationTicket`。
- `POST /v1/auth/register/claim`：轮询审批结果，审批通过后凭 `registrationTicket` 自动领取设备专属 Token。
- `POST /v1/auth/login` / `POST /v1/auth/logout` / `POST /v1/auth/password`：账密登录、登出与改密。
- `POST /v1/auth/pair-code` & `POST /v1/auth/pair-exchange`：生成/兑换 5 分钟一次性新设备配对码。
- `GET /v1/auth/me`、`GET /v1/auth/devices`、`PATCH /v1/auth/devices/current`、`PATCH/DELETE /v1/auth/devices/:id`：强绑定 `X-Device-Id`，支持查看设备列表、重命名与远程踢出下线。
- 客户端预设默认云服务地址：`https://sync.pigeon-lin.top`（允许用户自建/修改）。

### 2.2 个人资料与自定义头像（跨端实时同步）
- **字段精简**：个人信息统一为「用户名即显示姓名/昵称」，**已移除学号字段**。
- `GET /v1/auth/profile` / `PATCH /v1/auth/profile`：读写个人资料。
- `GET /v1/auth/profile/avatar`：下载头像（支持 `ETag` / `304 Not Modified` 本地缓存）。
- `PUT /v1/auth/profile/avatar`：上传本地/相册图片（服务端校验 PNG/JPEG/WebP）；`DELETE /v1/auth/profile/avatar` 恢复默认首字头像。
- 头像变更后服务端通过 SSE 广播 `profile_updated`，其他在线设备自动刷新头像。

### 2.3 云推送设备服务分配、鸿蒙 Push Kit 兼容与离线收件箱
- **按设备控制推送与类别**：`PUT /v1/devices/:id` 与 `PATCH /v1/devices/:id` 新增字段：
  - `pushEnabled`（布尔）：停用后服务端对该设备零轮询消耗；
  - `pushCategory`：`auto` | `huawei_direct` | `huawei_relay` | `android_pull` | `webhook` | `sse_only`；
  - `pushProfile`：支持多套华为服务账号配置（`HUAWEI_PUSH_PROFILES_JSON`，如 `release` / `debug` 自签包隔离路由）；
  - `channels`：零华为私钥的外部推送通道（`webhook` / `bark` / `ntfy` / `gotify` / `dengdeng` / `wecom` / `feishu` / `dingtalk`，AES-256-GCM 加密存储 + SSRF 防护）。
- **无状态 Push Relay**：支持自建站通过 `POST /v1/push/relay` 借用主站代发（平台 Cookie 留在自建站本地，仅转发脱敏标题与正文）。
- **离线通知收件箱**：新增 `GET /v1/notifications?since=<seq>` 增量拉取未送达通知；前台恢复/启动时补拉并按通知 ID 去重。
- **SSE 新增事件**（`GET /v1/events`）：
  - `event: notification`：在线设备秒级接收云端推送并本地弹窗；
  - `event: push_token_invalid`：华为 Push Kit 返回 `80300007/80300008` Token 失效时，服务端实时下发该事件——**建议鸿蒙端监听后立即重新获取 Push Token 并 `PUT /v1/devices/:id` 上报续期**。
- **跨端状态联动**：服务端推送轮询器已融合云同步库中的 `manual_todo`、`local_flag(done)` 与 `schedule`；桌面/Android 勾选完成的作业会自动停止鸿蒙端催缴推送，新建的自建待办也会自动触发鸿蒙推送。

---

## 三、P0 · 「已完成」逻辑统一与复选框状态修复

- **统一判定口径**（`IsEffectivelyCompleted`）：
  - `平台已完成作业` ∪ `用户手动勾选的作业` ∪ `用户勾选的自建待办`，三者按完全一致的「已完成」语义处理：
    1. 自动移出「我的一天」「计划内」「全部」，统一收纳至「已完成」视图；
    2. 在「已完成」视图中**不受「隐藏已完成」开关过滤**，确保手动勾选的作业完整可见；
    3. 已完成事项自动隐藏「已过期」「剩余时间」「进度」等矛盾徽标，统一展示语义绿完成态；
    4. 平台已完成作业的复选框显示绿色打勾并锁定（禁止取消勾选导致前后端失步）。
- **视觉修复**：修正复选框内对勾路径的居中偏移问题，保证圆环/方框内对勾严格居中。

---

## 四、P1 · 校内信息门户更新 + 教务与信息门户双保活

### 4.1 校内 OA 替换为「珠海科技学院信息门户」
- **新默认地址**：`https://my.zcst.edu.cn/_web/sopplus/sopplus/index.html`
- **入口名称**：原「学校 OA」改为「信息门户」
- **旧配置自动迁移**：若本地设置仍保存旧默认值 `https://oa.zcst.edu.cn`（含尾斜杠），加载或打开时自动迁移到新地址；用户自定义的第三方校内网址保持不变。

### 4.2 教务系统（`jw.zcst.edu.cn`）轻量滑动保活（不碰滑块验证码）
- **背景**：正方新教务 `JSESSIONID` + `route` 为 20–30 分钟服务端滑动会话，且登录页有正方盾滑块（`zfdun_captcha`），绝不做验证码绕过。
- **方案（纯 HTTP，零 WebView）**：
  1. 用户手动划过滑块登录成功后，每 **10 分钟**携带加密保存的 `JSESSIONID` + `route` 与标准浏览器 `User-Agent`，以 `AllowAutoRedirect = false` 对 `{jwAuthority}/xtgl/index_initMenu.html` 发一次只读 `GET`；
  2. 返回 `200` 且不含登录页特征（`login_slogin` / `dlsfbxyzm` / `zfdun_captcha`）→ 重置服务端空闲计时器；若响应带 `Set-Cookie` 轮换了 `JSESSIONID` 或 `route`，自动加密回写本地会话；
  3. 返回 `301/302/401` 或登录页特征 → **立刻熔断停止心跳**，更新状态为「已过期，请重新登录」，绝不反复撞接口触发风控；
  4. **重要防污染保护**：读取/保存 WebView Cookie 时，若当前 URL 处于 `login_slogin` / `login_logout` / `sos.zcst.edu.cn`，跳过保存，防止未登录空 `JSESSIONID` 覆盖有效会话；
  5. **全处共享**：将教务会话纳入应用内浏览器的双向 Cookie 桥接，课表导入、考试成绩查询与快捷打开教务窗口一次登录全处复用。

### 4.3 信息门户（`my.zcst.edu.cn`）+ 统一认证（`sos.zcst.edu.cn`）+ 水费（`mapp.zcst.edu.cn`）三层联动保活
- **统一校内 SSO 会话池**（与教务域 `jw.zcst.edu.cn` 隔离）：
  - 将 `zcst.edu.cn`、`sos.zcst.edu.cn`、`my.zcst.edu.cn`、`mapp.zcst.edu.cn`、`work.zcst.edu.cn`、`mucp.zcst.edu.cn` 纳入同一份加密 Cookie 池；
  - 保存时按 `(Name, Domain, Path)` 增量合并（信息门户登录不覆盖水费 Cookie，反之亦然），且跳过 `sos.zcst.edu.cn/login` 未登录态。
- **双层保活流程**（纯 HTTP，每 10 分钟）：
  1. **门户心跳**：以 `AllowAutoRedirect = false` 请求门户内置只读鉴权端点：
     `https://my.zcst.edu.cn/_web/fusionportal/checkUser.jsp?_p=YXM9MSZwPTEmbT1OJg__`
     返回 `200` 且非登录页 → 直接续期并回写轮换 Cookie；
  2. **CAS SSO 无感换票**：若返回 `302 → https://sos.zcst.edu.cn/login?service=...`，携带本地已保存的 `sos.zcst.edu.cn` Cookie 沿受信任校内域（`my/sos/mapp/work.zcst.edu.cn`）最多跟进 6 跳重定向：
     - 只要统一认证票据仍有效，`sos.zcst.edu.cn` 会返回 `302` 带 `?ticket=ST-...` 跳回 `my.zcst.edu.cn`，跟进后即可**零 WebView、零滑块**换回全新门户 `JSESSIONID` 并同时刷新统一认证 Cookie 写盘；
     - 若 `sos.zcst.edu.cn` 返回 `200` 登录页（或本地无 `sos.zcst.edu.cn` Cookie），**立刻熔断停止心跳**。
- **收益**：信息门户与宿舍水费共享登录态，一次统一认证登录同时保活信息门户、水费与办事大厅。

---

## 五、P1 · 交互与体验优化

1. **全局搜索栏跨页直达与返回原页**：
   - 在课表 / 设置 / 水电费 / 考试成绩 / 学习通网课等页面输入关键词时，立即关闭覆盖层切出全站搜索视图（首次输入 0ms 响应，连续输入 120ms 防抖）；
   - 搜索范围改为**全站检索**（待办、作业、自建、公告、已完成事项全覆盖，不受当前侧栏 Tab 与「隐藏已完成」限制），按「未完成置顶 → 公告 → 已完成」排序，保留来源筛选胶囊并隐藏顶部概览/快捷新建占位区；
   - 清空搜索 / 点击「退出搜索」/ 按 `Esc` 时自动返回发起搜索前的原页面；若在搜索态下主动点击其他导航项，则静默退出搜索停留在新目标页。
2. **紧凑型日期时间选择器**：
   - 将原先独立的「日期 / 时间」双 Tab 与大号默认日历整合为单视图紧凑弹层：顶部 4 列等宽快捷日期芯片（`今天` / `明天` / `下周` / `无日期`）+ 紧凑 7×6 月历 + 内联 24 小时制时分步进/直输 + 快捷时间预设（`09:00` / `12:00` / `18:00` / `23:59`），面积缩减约 44%。
3. **5 步交互式新手向导**：
   - 覆盖：① 欢迎与核心能力 → ② 绑定学习平台与云账号（直达账号页） → ③ 课表/考试/水电（直达课表页） → ④ 全站秒搜与平台快捷入口 → ⑤ 三端云同步与随时重看（直达云同步设置）；
   - 新增持久化标记 `OnboardingCompleted`，首次启动自动弹出，随时可在顶部栏帮助按钮或「设置 → 关于 → 新手向导」重看。
4. **桌面端专属（鸿蒙端参考）**：
   - 侧栏「打开雨课堂 / 学习通 / 批改网 / 教务系统 / 信息门户」支持独立多开应用内窗口（共享 WebView2 登录态、自动错位排布、同源 `target="_blank"` 自动开新窗、退出主程序统一清理）；
   - 全局主/次要按钮补齐严格水平垂直居中对齐。

---

## 六、主仓参考实现文件索引

若鸿蒙端开发需要对照协议细节或实现逻辑，可直接查阅 `D:\Project\UniversityToDo` 下对应文件：

- **统一云服务端与协议**：`cloud-server/README.md`、`cloud-server/src/app.cjs`、`cloud-server/src/user-store.cjs`、`cloud-server/src/push-dispatcher.cjs`、`cloud-server/src/notification-store.cjs`
- **客户端云账号/头像/推送**：`UniversityTodos/Services/CloudAccountService.cs`、`UniversityTodos/Services/CloudNotificationService.cs`、`UniversityTodos/ViewModels/MainViewModel.CloudAccount.cs`、`UniversityTodos/ViewModels/MainViewModel.CloudPush.cs`
- **教务与信息门户双保活**：`UniversityTodos/Services/JwKeepAliveService.cs`、`UniversityTodos/Services/PortalKeepAliveService.cs`、`UniversityTodos/Services/JwSessionStore.cs`、`UniversityTodos/Services/WaterSessionStore.cs`、`UniversityTodos/Services/InAppWebSessionBridge.cs`
- **已完成逻辑与全局搜索**：`UniversityTodos/ViewModels/TodoItemViewModel.cs`、`UniversityTodos/ViewModels/TodoListViewModel.cs`、`UniversityTodos/ViewModels/MainViewModel.cs`
- **新手向导与紧凑时间选择**：`UniversityTodos/ViewModels/MainViewModel.Onboarding.cs`、`UniversityTodos/Views/OnboardingOverlayView.axaml`、`UniversityTodos/Views/DateTimeField.cs`
