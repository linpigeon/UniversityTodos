# UniversityTodos 统一云服务端（Cloud Server）

零第三方依赖的统一自建后端（基于 **Node.js 22 内置 `node:sqlite`** + WAL 模式），将 **三端实时云同步（Windows / Android / HarmonyOS）** 与 **云推送轮询（HarmonyOS Push Kit V3）** 合并为单一容器与统一管理入口：

- **模块按需启用**：只部署云同步的用户无需任何华为私钥（零门槛）；配置加密密钥与华为服务账号后自动激活云推送模块。
- **跨端状态实时联动（合并核心收益）**：推送轮询器在计算截止/逾期/上下课提醒与新作业通知时，会自动融合当前用户在云同步库中的最新 `manual_todo`、`local_flag(done)` 与 `schedule`：
  - 在 Windows / Android 端勾选完成的作业，即使鸿蒙端未打开重新上报，云端推送也会立即停止提醒；
  - 在 Windows / Android 端新建或修改的自建待办，无需打开鸿蒙即可准时收到云推送提醒。
- **统一安全与多用户隔离**：采用 `userId:token` 多租户鉴权，推送设备按 `(user_id, device_id)` 隔离；Cookie 与 Push Token 使用 **AES-256-GCM + AAD(`userId:deviceId`)** 加密落盘于 SQLite；容器启用 `read_only`、`cap_drop: ALL`、`no-new-privileges`。
- **统一管理界面**：内置 `GET /v1/status` 脱敏状态 API 与零外链轻量 Web 控制台（`GET /admin`），可查看同步版本、在线 SSE 设备、推送各数据源健康灯并触发立即轮询。
- **100% 向下兼容**：完全保留现有同步协议 v1（`GET /v1/health`、`POST /v1/sync`、`GET /v1/events`）与推送协议 v1/v2（`PUT/GET/DELETE /v1/devices/:id`、`POST /v1/devices/:id/poll`），现有三端客户端无需改代码即可直接切换至同一域名。

---

## 一、快速部署

### 场景 1：仅启用三端云同步（无需华为推送密钥）

```bash
cd /opt/university-todos-cloud
cp .env.example .env

# 生成 48 位随机 CLOUD_TOKEN 写入 .env
python3 -c "import secrets; print('CLOUD_TOKEN=' + secrets.token_hex(24))"
chmod 600 .env

docker compose up -d --build
curl http://127.0.0.1:18081/healthz
```

### 场景 2：同时启用云同步 + 鸿蒙云推送

1. 将华为开发者联盟下载的服务账号密钥放到 `cloud-server/service-account.json`，并收紧权限（容器以 UID 1000 运行）：
   ```bash
   chown 1000:1000 service-account.json
   chmod 400 service-account.json
   ```
2. 生成访问令牌与 32 字节加密密钥并写入 `.env`：
   ```bash
   openssl rand -hex 24      # 填入 CLOUD_TOKEN
   openssl rand -base64 32   # 填入 DATA_ENCRYPTION_KEY
   ```
3. 使用 overlay 启动（自动挂载私钥并开启推送模块）：
   ```bash
   docker compose -f compose.yaml -f compose.push.yaml up -d --build
   curl http://127.0.0.1:18081/healthz
   ```

> 响应中的 `modules` 会明确显示 `{"sync": true, "push": true, "adminUi": true}`。

### 场景 3：第三方自建 / 自签兼容模式（无华为 Push Kit 私钥或同时维护多套签名）

`cloud-server` 针对鸿蒙 Push Kit 的开发者签名绑定限制，内置 4 种兼容方案（均向下兼容现有 v1/v2 客户端）：

1. **多 Profile 华为 Push Kit 直连**：在 `.env` 配置 `HUAWEI_PUSH_PROFILES_JSON`，可同时挂载 `release`（正式上架签名）与 `debug`（自签测试包）等多套服务账号，设备注册时通过 `pushProfile` 字段自动路由；遇到 `80300007/80300008` Token 失效时，自动经由 SSE 下发 `push_token_invalid` 事件促使客户端即时续期。
2. **Push Relay 无状态中继模式**：
   - **主站（持有华为私钥）**：开启 `ENABLE_PUSH_RELAY=true` 并配置 `PUSH_RELAY_TOKENS` 暴露 `POST /v1/push/relay`；
   - **自建站（无华为私钥）**：配置 `DATA_ENCRYPTION_KEY`、`PUSH_RELAY_URL` 与 `PUSH_RELAY_TOKEN`；所有学习平台 Cookie 完全留在自建站本地，仅在发现新作业/预警时将脱敏后的 `{ pushToken, title, body }` 交给中继代发。
3. **通用 Webhook / 第三方推送通道（零华为门槛）**：
   - 仅配置 `DATA_ENCRYPTION_KEY` + `ENABLE_PUSH=true`（或 `ENABLE_PUSH_WEBHOOKS=true`）即可启动推送轮询；
   - 设备注册 `PUT /v1/devices/:id` 时可将 `pushToken` 留空，改为传入 `channels`（支持 `webhook`、`bark`、`ntfy`、`gotify`、`dengdeng`，URL 与密钥同样经 AES-256-GCM 加密存储，并内置 SSRF 内网拦截与 `ALLOWED_WEBHOOK_HOSTS` 白名单）。
4. **内置 SSE 实时通知兜底**：轮询触发的任何提醒会同步通过现有 `/v1/events` SSE 通道广播 `event: notification`，桌面端与在线客户端无需第三方推送也能实时提醒。

---

## 二、反向代理配置（Nginx / Caddy）

对外暴露时请务必使用 HTTPS。只需配置 **一个域名**，并确保 `/v1/events` 关闭缓冲且放宽超时：

### Nginx 示例

```nginx
server {
    listen 443 ssl;
    http2 on;
    server_name cloud.example.com;

    ssl_certificate     /path/to/fullchain.pem;
    ssl_certificate_key /path/to/privkey.pem;

    # SSE 实时同步通道：必须关闭缓冲与压缩
    location = /v1/events {
        proxy_pass http://127.0.0.1:18081;
        proxy_http_version 1.1;
        proxy_set_header Connection "";
        proxy_set_header Host $host;
        proxy_set_header X-Real-IP $remote_addr;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto $scheme;
        proxy_buffering off;
        proxy_cache off;
        gzip off;
        chunked_transfer_encoding on;
        proxy_read_timeout 3600s;
        proxy_send_timeout 3600s;
    }

    location / {
        proxy_pass http://127.0.0.1:18081;
        proxy_http_version 1.1;
        proxy_set_header Host $host;
        proxy_set_header X-Real-IP $remote_addr;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto $scheme;
        client_max_body_size 2m;
    }
}
```

### Caddy 示例

```caddyfile
cloud.example.com {
    reverse_proxy 127.0.0.1:18081 {
        flush_interval -1
    }
}
```

---

## 三、从旧版无痛迁移

### 1. 保留旧版云同步数据（`sync.db`）
将旧卷里的 `sync.db`（及可能存在的 `-wal` / `-shm`）复制到新容器的 `/data` 目录。当 `/data/cloud.db` 不存在而 `/data/sync.db` 存在时，服务会自动沿用 `sync.db` 并在同一库中无损追加 `push_devices` 表。

### 2. 自动导入旧版推送数据（`devices.json`）
在 `.env` 中保持与旧推送服务端一致的 `DATA_ENCRYPTION_KEY`，并把旧的 `devices.json` 复制到 `/data/devices.json`（可选指定 `LEGACY_PUSH_USER=lin`）。
启动时服务端会自动：
1. 使用旧格式 AAD（`deviceId`）解密每台设备；
2. 以新格式 AAD（`userId:deviceId`）重新加密写入 SQLite `push_devices` 表（已存在记录自动跳过）；
3. 将旧文件重命名为 `devices.json.migrated.<timestamp>`，避免重复导入。

### 3. 客户端无缝切换
- **Windows / Android / HarmonyOS 云同步**：服务端地址改为 `https://cloud.example.com`，Token 填 `CLOUD_TOKEN`（也可在浏览器打开 `https://cloud.example.com/admin` 登录后一键复制 `utodo-sync://` 配对链接）。
- **HarmonyOS 云推送**：服务端地址同样改为 `https://cloud.example.com`，API 密钥填同一个 `CLOUD_TOKEN`。

---

## 四、HTTP 接口总览

| 方法与路径 | 鉴权 | 所属模块 | 说明 |
|---|---|---|---|
| `GET /` | 无 | 公共 | 服务元信息、已启用模块与端点列表 |
| `GET /healthz` | 无 | 公共 | 容器健康探活（返回各模块启用状态） |
| `GET /admin` | 页面无，数据需认证 | 管理 | 轻量零外链 Web 控制台（账号登录/注册、设备管理、管理员审批、测试推送） |
| `GET /v1/auth/info` | 无 | 账号 | 认证能力、审批模式与配对能力元数据 |
| `POST /v1/auth/register` | 无（IP 限流） | 账号 | 提交注册并自动识别当前设备（空部署首号自动激活并直接下发设备 Token；其余进入待审批队列并返回绑定本机的一次性 `registrationTicket`） |
| `POST /v1/auth/register/claim` | 无（IP 限流） | 账号 | 凭注册返回的 `registrationTicket` 轮询审批进度；管理员批准后原子兑换为当前设备专属 Token |
| `POST /v1/auth/login` | 无（防爆破限流） | 账号 | 账号密码登录并识别当前设备（未传 `deviceId` 时由服务端生成）签发独立设备会话 Token |
| `GET /v1/auth/me` | Bearer | 账号 | 查询当前账号、个人资料与服务端识别/绑定的当前设备画像 |
| `GET / PATCH /v1/auth/profile` | Bearer | 账号 | 读取或更新当前账号的姓名（`displayName`）与学校·学号（`subtitle`），变更自动 SSE 广播 |
| `GET / PUT / DELETE /v1/auth/profile/avatar` | Bearer | 账号 | 下载（支持 `ETag`/`304`）、上传（PNG/JPEG/WebP，最大 256 KB）或清除自定义头像 |
| `POST /v1/auth/pair-code` | Bearer | 账号 | 生成 5 分钟有效的一次性新设备配对码（不共享本机 Token） |
| `POST /v1/auth/pair-exchange` | 无（防爆破限流） | 账号 | 新设备凭一次性配对码 + 本机设备信息兑换独立设备 Token |
| `POST /v1/auth/logout` | Bearer | 账号 | 注销当前设备会话并断开 SSE |
| `POST /v1/auth/password` | Bearer | 账号 | 修改密码（支持 `revokeOtherSessions` 一键下线其他设备，或由旧静态 Token 首次认领并设置密码） |
| `GET /v1/auth/devices` | Bearer | 账号 | 列出本账号下所有活跃登录设备会话（含平台、系统、版本、在线与推送状态） |
| `PATCH /v1/auth/devices/current` | Bearer | 账号 | 更新当前设备名称、系统信息或应用版本 |
| `PATCH /v1/auth/devices/:deviceId` | Bearer | 账号 | 更新指定设备的名称、系统信息或应用版本 |
| `DELETE /v1/auth/devices/:deviceId` | Bearer | 账号 | 单独踢出某台设备并吊销其令牌 |
| `GET /v1/admin/users` | 管理员 Bearer | 审批/用户管理 | 查看全部用户与待审批注册队列（含待审批注册来源设备信息） |
| `POST /v1/admin/users` | 管理员 Bearer | 用户管理 | 管理员直接创建已激活账号（指定角色与备注） |
| `GET /v1/admin/users/:userId/devices` | 管理员 Bearer | 用户管理 | 查看指定用户的全部活跃设备会话与在线状态 |
| `POST /v1/admin/users/:userId/approve` | 管理员 Bearer | 审批 | 批准待审批注册申请 |
| `POST /v1/admin/users/:userId/reject` | 管理员 Bearer | 审批 | 拒绝并移除待审批申请（同时作废其注册票据） |
| `POST /v1/admin/users/:userId/status` | 管理员 Bearer | 用户管理 | 停用/重新启用用户（停用时同步吊销其全部设备会话） |
| `POST /v1/admin/users/:userId/role` | 管理员 Bearer | 用户管理 | 切换用户角色（`admin` / `user`，禁止降级自身） |
| `POST /v1/admin/users/:userId/reset-password` | 管理员 Bearer | 用户管理 | 管理员重置用户密码（默认同时强制下线该用户所有设备） |
| `POST /v1/admin/users/:userId/revoke-sessions` | 管理员 Bearer | 用户管理 | 强制下线指定用户的全部设备会话并断开 SSE |
| `DELETE /v1/admin/users/:userId` | 管理员 Bearer | 用户管理 | 删除用户（禁止删自身；加 `?purgeData=1` 可同步清空云同步与推送数据） |
| `GET /v1/status` | Bearer | 管理 | 当前用户的账号信息、当前设备画像、登录设备、同步统计与推送脱敏状态总览 |
| `GET /v1/health` | Bearer | 云同步 | 校验令牌并返回当前 `serverRev` 及绑定的设备信息 |
| `POST /v1/sync` | Bearer（设备会话强绑定 `deviceId`） | 云同步 | 双向增量同步（协议 v1） |
| `GET /v1/events` | Bearer（设备会话强绑定 `deviceId`） | 云同步 | SSE 实时跨端通知（含 `sync_update` / `profile_update` / `notification` / `push_token_invalid`） |
| `GET /v1/notifications` | Bearer | 云推送 | 增量拉取离线通知收件箱（`?since=<seq>&limit=<n>`），供安卓后台 `JobScheduler` 与重连补拉 |
| `PUT /v1/devices/:id` | Bearer | 云推送 | 注册/更新推送设备（归属当前 `userId`，保留已有 `pushEnabled` / `pushCategory` 分配） |
| `PATCH /v1/devices/:id` | Bearer | 云推送 | 在线切换设备启用/停用云推送（`pushEnabled`）、指定服务类别（`pushCategory`: `auto` / `huawei_direct` / `huawei_relay` / `android_pull` / `webhook` / `sse_only`）、Profile 或 Webhook 通道（支持 `webhook / bark / ntfy / gotify / dengdeng / wecom / feishu / dingtalk`） |
| `POST /v1/devices/cleanup` | Bearer | 云推送 | 按未上报天数（`staleDays`）或指定 `deviceIds` 预览（`dryRun`）并批量清理陈旧推送设备 |
| `GET /v1/devices/:id` | Bearer | 云推送 | 查看设备轮询状态与服务分配元数据（不含敏感字段） |
| `POST /v1/devices/:id/poll` | Bearer | 云推送 | 立即触发一次轮询（已停用云推送的设备返回 409） |
| `POST /v1/devices/:id/test-push` | Bearer | 云推送 | 按当前分配的服务类别向指定设备发送测试通知（已停用设备返回 409） |
| `DELETE /v1/devices/:id` | Bearer | 云推送 | 删除单个设备与加密凭据 |
| `POST /v1/push/relay` | Relay Bearer（限流） | 中继 | 可选无状态华为 Push Kit 代发端点（供第三方自建实例使用，不接触任何用户 Cookie） |

---

## 五、本地开发与测试

```bash
# 需要 Node.js 22+
npm test
```
