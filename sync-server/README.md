# UniversityTodos 自建云同步服务端（SyncServer）

> **提示**：如果你同时需要部署三端云同步与鸿蒙云推送，或希望使用统一状态控制台（`/admin`、`/v1/status`）与跨端完成状态实时联动，推荐直接使用全新的统一云服务端 [cloud-server](../cloud-server/README.md)（100% 兼容本服务协议并自动复用 `sync.db`）。

零第三方依赖的轻量自建同步服务端（基于 **Node.js 22 内置 `node:sqlite`** + WAL 模式），支持 **Windows / Android / HarmonyOS** 三端同步：

- **自建事项**（标题、截止/提醒时间、优先级、标签、备注与墓碑删除）
- **本地状态标记**（已完成勾选、星标、我的一天、公告已读）
- **课程时间表与学期基准**（多套错峰作息时间表、默认节次与学期第一周周一）
- **自定义 Bento 卡片**（「我的一天」顶部概览卡片，桌面与 Android 互通）
- **SSE 实时跨端通知（`GET /v1/events`）**：任一端新建或修改后，服务端亚秒级广播通知同账号下其余在线设备自动拉取增量

协议细节详见 [docs/云同步协议v1.md](../docs/云同步协议v1.md)。

---

## 一、Docker Compose 一键部署（推荐）

需要一台支持 Docker 的 Linux 服务器（或 NAS / 家庭服务器，内存占用约 20–30 MB）：

```bash
# 1. 复制 sync-server 目录到服务器（例如 /opt/university-todos-sync）
cd /opt/university-todos-sync

# 2. 创建 .env 并生成高强度随机 Token（至少 32 位）
cp .env.example .env
python3 -c "import secrets; print('SYNC_TOKEN=' + secrets.token_hex(24))"
# 将生成的 SYNC_TOKEN 填入 .env（建议 chmod 600 .env）

# 3. 构建并后台启动（默认仅监听本机 127.0.0.1:18081，供反代接入 HTTPS）
docker compose up -d --build

# 4. 验证健康状态
curl http://127.0.0.1:18081/healthz
```

### 多用户配置（可选）

如果希望与室友或朋友共用同一台服务器，在 `.env` 中使用 `SYNC_TOKENS`（逗号分隔 `userId:token`，各用户数据与实时广播完全隔离）：

```env
SYNC_TOKENS=alice:你的第一个48位随机Token,bob:你的第二个48位随机Token
```

---

## 二、反向代理配置 HTTPS（关键：关闭 `/v1/events` 缓冲）

客户端默认要求 `https://`（仅本机调试允许 `http://127.0.0.1`）。

### Nginx 示例

```nginx
server {
    listen 443 ssl;
    http2 on;
    server_name sync.example.com;

    ssl_certificate     /path/to/fullchain.pem;
    ssl_certificate_key /path/to/privkey.pem;

    # SSE 实时通知通道：必须关闭缓冲与压缩，并拉长读超时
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
        client_max_body_size 1m;
    }
}
```

### Caddy 示例（自动申请 HTTPS 证书）

```caddyfile
sync.example.com {
    reverse_proxy 127.0.0.1:18081 {
        flush_interval -1
    }
}
```

---

## 三、在客户端接入（Windows / Android / HarmonyOS）

1. 在第一台设备打开 **设置 → 关于与备份（或 备份与关于）→ 自建事项云同步**；
2. 填写你的 HTTPS 地址（如 `https://sync.example.com`）与 `.env` 中的 Token，点击 **「测试并保存」**；
3. 点击 **「复制配对链接」**，在其他设备一键粘贴导入即可完成多端绑定（主界面同步按钮旁的云朵图标将实时显示状态与最近同步时间）。

---

## 四、本地运行与测试

```bash
# 运行服务端单元测试（需要 Node.js 22+）
npm test
```

> 数据持久化在 Docker 卷 `university-todos-sync-data` 内的 `/data/sync.db`（SQLite WAL 模式），建议定期备份该文件。
