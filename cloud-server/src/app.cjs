'use strict';

const http = require('node:http');
const crypto = require('node:crypto');
const zlib = require('node:zlib');
const { authenticateContext, extractBearerToken, getClientIp, MIN_TOKEN_LENGTH, RateLimiter } = require('./auth.cjs');
const { DEVICE_ID_RE, resolveDeviceContext } = require('./device.cjs');
const { validateRegistration, validateDeviceSettingsPatch } = require('./validation.cjs');
const { resolveServiceAllocation } = require('./push-dispatcher.cjs');
const {
  dayStart,
  dueAt,
  examFinishAt,
  expandScheduleEvents,
  isExamPassed,
  isExamTodo,
  mergeDeviceWithSyncOverlay,
} = require('./reminders.cjs');
const { renderAdminHtml } = require('./admin-ui.cjs');
const { renderFeedbackAdminHtml } = require('./feedback-admin-ui.cjs');

const SYNC_MAX_BODY_BYTES = 1024 * 1024; // 1 MB
const PUSH_MAX_BODY_BYTES = 2 * 1024 * 1024; // 2 MB
const FEEDBACK_MAX_BODY_BYTES = 1536 * 1024; // 1.5 MB
const AUTH_MAX_BODY_BYTES = 32 * 1024; // 32 KB
const AVATAR_MAX_RAW_BYTES = 256 * 1024; // 256 KB
const AVATAR_MAX_JSON_BYTES = 400 * 1024; // Base64 JSON 封装上限
const BODY_READ_TIMEOUT_MS = 20_000;
const MAX_CHANGES_PER_SYNC = 500;
const MAX_SSE_CLIENTS_PER_USER = 32;

function sendJson(res, statusCode, payload) {
  const body = JSON.stringify(payload);
  res.writeHead(statusCode, {
    'Content-Type': 'application/json; charset=utf-8',
    'Cache-Control': 'no-store',
    'X-Content-Type-Options': 'nosniff',
    'Content-Length': Buffer.byteLength(body),
  });
  res.end(body);
}

function sendHtml(res, statusCode, html) {
  res.writeHead(statusCode, {
    'Content-Type': 'text/html; charset=utf-8',
    'Cache-Control': 'no-store',
    'X-Content-Type-Options': 'nosniff',
    'X-Frame-Options': 'DENY',
    'Referrer-Policy': 'no-referrer',
    'Content-Security-Policy': "default-src 'self'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; connect-src 'self'; img-src 'none'; frame-ancestors 'none'",
    'Content-Length': Buffer.byteLength(html),
  });
  res.end(html);
}

function readRawBody(req, maxBytes = AVATAR_MAX_RAW_BYTES) {
  return new Promise((resolve, reject) => {
    const contentLen = Number(req.headers['content-length']);
    if (Number.isFinite(contentLen) && contentLen > maxBytes) {
      const err = new Error('request body too large');
      err.statusCode = 413;
      reject(err);
      return;
    }

    const chunks = [];
    let total = 0;
    let settled = false;

    const fail = (err) => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      reject(err);
    };

    const timer = setTimeout(() => {
      const err = new Error('request body read timeout');
      err.statusCode = 408;
      fail(err);
      try { req.destroy(); } catch (_) {}
    }, BODY_READ_TIMEOUT_MS);
    if (typeof timer.unref === 'function') timer.unref();

    req.on('data', (chunk) => {
      if (settled) return;
      total += chunk.length;
      if (total > maxBytes) {
        const err = new Error('request body too large');
        err.statusCode = 413;
        fail(err);
        try { req.destroy(); } catch (_) {}
        return;
      }
      chunks.push(chunk);
    });

    req.on('end', () => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      resolve(Buffer.concat(chunks));
    });

    req.on('error', (err) => fail(err));
  });
}

function readJsonBody(req, maxBytes = SYNC_MAX_BODY_BYTES) {
  const declaredLen = Number.parseInt(String((req && req.headers && req.headers['content-length']) || ''), 10);
  if (Number.isFinite(declaredLen) && declaredLen > maxBytes) {
    const err = new Error('request body too large');
    err.statusCode = 413;
    return Promise.reject(err);
  }
  return new Promise((resolve, reject) => {
    const chunks = [];
    let total = 0;
    let settled = false;

    const fail = (err) => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      reject(err);
    };

    const timer = setTimeout(() => {
      const err = new Error('request body read timeout');
      err.statusCode = 408;
      fail(err);
      try { req.destroy(); } catch (_) {}
    }, BODY_READ_TIMEOUT_MS);
    if (typeof timer.unref === 'function') timer.unref();

    req.on('data', (chunk) => {
      total += chunk.length;
      if (total > maxBytes) {
        const err = new Error('request body too large');
        err.statusCode = 413;
        fail(err);
        try { req.destroy(); } catch (_) {}
        return;
      }
      chunks.push(chunk);
    });

    req.on('end', () => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      let rawBuf = Buffer.concat(chunks);
      const encoding = String(req.headers['content-encoding'] || '').trim().toLowerCase();
      if (encoding === 'gzip' && rawBuf.length > 0) {
        try {
          rawBuf = zlib.gunzipSync(rawBuf, { maxOutputLength: maxBytes * 2 });
        } catch (_) {
          const err = new Error('invalid gzip body');
          err.statusCode = 400;
          reject(err);
          return;
        }
      }
      const text = rawBuf.toString('utf8').trim();
      if (!text) {
        resolve({});
        return;
      }
      try {
        resolve(JSON.parse(text));
      } catch (_) {
        const err = new Error('invalid JSON body');
        err.statusCode = 400;
        reject(err);
      }
    });

    req.on('error', (err) => fail(err));
  });
}

function resolveBoundDeviceId(req, auth, queryDeviceId = '') {
  const requested = String(req.headers['x-device-id'] || queryDeviceId || '').trim();
  if (auth.authType === 'session' && auth.deviceId) {
    if (requested && requested !== auth.deviceId) {
      const err = new Error('请求头 X-Device-Id 与当前设备令牌绑定的设备不一致，请使用本机令牌或重新登录');
      err.statusCode = 403;
      err.extra = { expectedDeviceId: auth.deviceId };
      throw err;
    }
    return auth.deviceId;
  }
  if (!DEVICE_ID_RE.test(requested)) {
    const err = new Error('missing or invalid X-Device-Id header');
    err.statusCode = 400;
    throw err;
  }
  return requested;
}

function createCloudApp({
  tokenHashes = [],
  allowLegacyTokens = true,
  adminUsers = new Set(),
  userStore = null,
  syncStore = null,
  pushStore = null,
  notificationStore = null,
  adaptFeedbackStore = null,
  academicRulesStore = null,
  adaptAiJobStore = null,
  adaptSettingsStore = null,
  adaptAiService = null,
  poller = null,
  pushClient = null,
  huaweiRouter = null,
  pushCapabilities = null,
  relayServer = null,
  webhookOptions = {},
  enableSync = Boolean(syncStore),
  enablePush = Boolean(pushStore && poller),
  enableAdminUi = true,
  pollIntervalMs = 300_000,
  heartbeatMs = 25_000,
  now = () => Date.now(),
}) {
  /** @type {Map<string, Set<{ deviceId: string, connectedAtMs: number, res: http.ServerResponse }>>} */
  const sseClients = new Map();
  const adminHtml = enableAdminUi ? renderAdminHtml() : '';
  const feedbackAdminHtml = enableAdminUi ? renderFeedbackAdminHtml() : '';
  const loginLimiter = new RateLimiter(20, 15 * 60_000);
  const registerLimiter = new RateLimiter(10, 60 * 60_000);
  const claimLimiter = new RateLimiter(120, 15 * 60_000);
  const pairExchangeLimiter = new RateLimiter(20, 15 * 60_000);
  const relayLimiter = new RateLimiter(240, 60_000);
  const feedbackSubmitLimiter = new RateLimiter(15, 60 * 60_000);

  function addSseClient(userId, client) {
    let set = sseClients.get(userId);
    if (!set) {
      set = new Set();
      sseClients.set(userId, set);
    }
    for (const existing of set) {
      if (existing.deviceId === client.deviceId) {
        set.delete(existing);
        try { existing.res.end(); } catch (_) {}
      }
    }
    if (set.size >= MAX_SSE_CLIENTS_PER_USER) {
      const oldest = set.values().next().value;
      if (oldest) {
        set.delete(oldest);
        try { oldest.res.end(); } catch (_) {}
      }
    }
    set.add(client);
  }

  function removeSseClient(userId, client) {
    const set = sseClients.get(userId);
    if (!set) return;
    set.delete(client);
    if (set.size === 0) sseClients.delete(userId);
  }

  function disconnectSseForDevice(userId, deviceId) {
    const set = sseClients.get(userId);
    if (!set) return;
    for (const client of Array.from(set)) {
      if (!deviceId || client.deviceId === deviceId) {
        set.delete(client);
        try { client.res.end(); } catch (_) {}
      }
    }
    if (set.size === 0) sseClients.delete(userId);
  }

  function listSseClientsForUser(userId) {
    const set = sseClients.get(userId);
    if (!set || set.size === 0) return [];
    return Array.from(set)
      .filter((c) => !c.observer)
      .map((c) => ({
        deviceId: c.deviceId,
        connectedAtMs: c.connectedAtMs,
      }));
  }

  function writeSseEvent(res, eventName, dataObj) {
    res.write(`event: ${eventName}\ndata: ${JSON.stringify(dataObj)}\n\n`);
  }

  function broadcastSyncUpdate(userId, sourceDeviceId, serverRev, kinds, serverTimeMs) {
    const set = sseClients.get(userId);
    if (!set || set.size === 0) return;
    const payload = {
      serverRev,
      updatedBy: sourceDeviceId,
      kinds: Array.from(kinds),
      serverTimeMs,
    };
    for (const client of Array.from(set)) {
      if (client.deviceId === sourceDeviceId) continue;
      try {
        writeSseEvent(client.res, 'sync_update', payload);
      } catch (_) {
        removeSseClient(userId, client);
      }
    }
  }

  function broadcastProfileUpdate(userId, sourceDeviceId, profile, serverTimeMs) {
    const set = sseClients.get(userId);
    if (!set || set.size === 0) return;
    const payload = {
      updatedBy: sourceDeviceId || '',
      displayName: profile.displayName || '',
      subtitle: profile.subtitle || '',
      hasAvatar: Boolean(profile.hasAvatar),
      avatarUpdatedAt: Number(profile.avatarUpdatedAt) || 0,
      serverTimeMs,
    };
    for (const client of Array.from(set)) {
      if (sourceDeviceId && client.deviceId === sourceDeviceId) continue;
      try {
        writeSseEvent(client.res, 'profile_update', payload);
      } catch (_) {
        removeSseClient(userId, client);
      }
    }
  }

  function broadcastNotification(userId, sourceDeviceId, items, options = {}) {
    const set = sseClients.get(userId);
    if (!set || set.size === 0 || !Array.isArray(items) || items.length === 0) return 0;
    const targetDeviceId = options && typeof options.targetDeviceId === 'string'
      ? options.targetDeviceId.trim()
      : '';
    const payload = {
      sourceDeviceId: sourceDeviceId || '',
      items,
      serverTimeMs: now(),
    };
    let delivered = 0;
    for (const client of Array.from(set)) {
      if (targetDeviceId && client.deviceId !== targetDeviceId) continue;
      try {
        writeSseEvent(client.res, 'notification', payload);
        delivered += 1;
      } catch (_) {
        removeSseClient(userId, client);
      }
    }
    return delivered;
  }

  function broadcastPushTokenInvalid(userId, deviceId, reason = '') {
    const set = sseClients.get(userId);
    if (!set || set.size === 0) return 0;
    const payload = {
      deviceId,
      reason: String(reason || 'Push Token 已失效，请重新获取并上报'),
      serverTimeMs: now(),
    };
    let delivered = 0;
    for (const client of Array.from(set)) {
      try {
        writeSseEvent(client.res, 'push_token_invalid', payload);
        delivered += 1;
      } catch (_) {
        removeSseClient(userId, client);
      }
    }
    return delivered;
  }

  function authenticateRelayRequest(req) {
    if (!relayServer || !relayServer.enabled || !Array.isArray(relayServer.tokenHashes) || relayServer.tokenHashes.length === 0) {
      return false;
    }
    const token = extractBearerToken(req);
    if (token.length < MIN_TOKEN_LENGTH) return false;
    const candidate = crypto.createHash('sha256').update(token, 'utf8').digest();
    let matched = false;
    for (const expected of relayServer.tokenHashes) {
      if (crypto.timingSafeEqual(candidate, expected)) matched = true;
    }
    return matched;
  }

  function resolveAuth(req) {
    return authenticateContext(req, {
      userStore,
      tokenHashes,
      adminUsers,
      allowLegacyTokens,
      now,
    });
  }

  const heartbeatTimer = enableSync
    ? setInterval(() => {
        for (const [userId, set] of sseClients.entries()) {
          for (const client of Array.from(set)) {
            try {
              client.res.write(': ping\n\n');
            } catch (_) {
              removeSseClient(userId, client);
            }
          }
        }
      }, heartbeatMs)
    : null;
  if (heartbeatTimer && typeof heartbeatTimer.unref === 'function') {
    heartbeatTimer.unref();
  }

  const modules = {
    auth: Boolean(userStore),
    sync: Boolean(enableSync && syncStore),
    push: Boolean(enablePush && pushStore && poller),
    pushRelay: Boolean(relayServer && relayServer.enabled && huaweiRouter && huaweiRouter.hasDirectProfiles()),
    adaptFeedback: Boolean(adaptFeedbackStore),
    academicRules: Boolean(academicRulesStore),
    get adaptAi() {
      return Boolean(adaptAiService && adaptAiService.enabled);
    },
    adminUi: Boolean(enableAdminUi),
  };

  const effectivePushCapabilities = pushCapabilities || {
    huaweiDirect: Boolean(huaweiRouter && huaweiRouter.hasDirectProfiles()),
    huaweiProfiles: huaweiRouter ? huaweiRouter.listProfileNames() : [],
    relayClient: Boolean(huaweiRouter && typeof huaweiRouter.hasRelayClient === 'function' && huaweiRouter.hasRelayClient()),
    relayServer: modules.pushRelay,
    inbox: Boolean(notificationStore),
    webhooks: true,
    sse: modules.sync,
  };

  const STALE_DEVICE_MS = 3 * 24 * 3600 * 1000;

  function inferPlatformFromDeviceId(deviceId) {
    const lower = String(deviceId || '').trim().toLowerCase();
    if (lower.startsWith('win-')) return 'windows';
    if (lower.startsWith('android-')) return 'android';
    if (lower.startsWith('harmony-') || lower.startsWith('ohos-') || lower.startsWith('hm-') || lower.startsWith('device-')) {
      return 'harmonyos';
    }
    if (lower.startsWith('esp32-')) return 'esp32';
    if (lower.startsWith('mac-')) return 'macos';
    if (lower.startsWith('ios-')) return 'ios';
    if (lower.startsWith('linux-')) return 'linux';
    if (lower.startsWith('web-')) return 'web';
    return 'unknown';
  }

  function enrichPushDeviceSummary(dev, nowMs, sessionMap = null, onlineSet = null) {
    const allocation = resolveServiceAllocation(dev, effectivePushCapabilities);
    const snapshotTs = Number(dev.snapshotUpdatedAt) || Number(dev.updatedAt) || 0;
    const staleMs = snapshotTs > 0 ? Math.max(0, nowMs - snapshotTs) : 0;
    const session = sessionMap instanceof Map ? sessionMap.get(dev.deviceId) : null;
    const inferredPlatform = inferPlatformFromDeviceId(dev.deviceId);
    const platform = (session && session.platform && session.platform !== 'unknown')
      ? session.platform
      : (inferredPlatform !== 'unknown'
          ? inferredPlatform
          : (dev.hasPushToken ? 'harmonyos' : (dev.pushCategory === 'android_pull' ? 'android' : 'unknown')));
    return {
      ...dev,
      ...allocation,
      deviceName: (session && session.deviceName) || '',
      platform,
      osInfo: (session && session.osInfo) || '',
      appVersion: (session && session.appVersion) || '',
      sseOnline: onlineSet instanceof Set ? onlineSet.has(dev.deviceId) : false,
      staleDays: snapshotTs > 0 ? Math.floor(staleMs / 86400000) : 0,
      isStale: snapshotTs > 0 && staleMs >= STALE_DEVICE_MS,
    };
  }

  function buildServiceAllocationSummary(devices) {
    const byCategory = {
      huawei_direct: 0,
      huawei_relay: 0,
      android_pull: 0,
      webhook: 0,
      sse_only: 0,
      disabled: 0,
      unassigned: 0,
    };
    let enabledCount = 0;
    let disabledCount = 0;
    let staleCount = 0;
    for (const dev of devices) {
      if (dev.pushEnabled !== false) enabledCount += 1;
      else disabledCount += 1;
      if (dev.isStale) staleCount += 1;
      const key = dev.allocatedService in byCategory ? dev.allocatedService : 'unassigned';
      byCategory[key] += 1;
    }
    return {
      total: devices.length,
      enabledCount,
      disabledCount,
      staleCount,
      byCategory,
    };
  }

  const server = http.createServer(async (req, res) => {
    try {
      const url = new URL(req.url || '/', 'http://localhost');
      const pathname = url.pathname.replace(/\/+$/, '') || '/';

      // 1. 公开元信息与探活（若通过 feeback.* / feedback.* 域名访问根路径，直接呈现高校适配反馈管理后台）
      if (req.method === 'GET' && pathname === '/') {
        const reqHost = String(req.headers['x-forwarded-host'] || req.headers.host || '').split(',')[0].trim().toLowerCase();
        if (modules.adminUi && modules.adaptFeedback && (reqHost.startsWith('feeback.') || reqHost.startsWith('feedback.'))) {
          sendHtml(res, 200, feedbackAdminHtml);
          return;
        }
        const endpoints = ['/healthz', '/v1/status'];
        if (modules.auth) {
          endpoints.push(
            '/v1/auth/info',
            '/v1/auth/register',
            '/v1/auth/register/claim',
            '/v1/auth/login',
            '/v1/auth/me',
            '/v1/auth/profile',
            '/v1/auth/profile/avatar',
            '/v1/auth/pair-code',
            '/v1/auth/pair-exchange',
            '/v1/auth/logout',
            '/v1/auth/delete-account',
            '/v1/auth/password',
            '/v1/auth/devices',
            '/v1/admin/users'
          );
        }
        if (modules.sync) endpoints.push('/v1/health', '/v1/sync', '/v1/events', '/v1/device-brief', '/v1/device-schedule');
        if (notificationStore) endpoints.push('/v1/notifications');
        if (modules.push) endpoints.push('/v1/devices/:id', '/v1/devices/cleanup', '/v1/devices/:id/poll', '/v1/devices/:id/test-push');
        if (modules.pushRelay) endpoints.push('/v1/push/relay');
        if (modules.adaptFeedback) endpoints.push('/v1/adapt-feedback', '/v1/adapt-feedback/health', '/v1/admin/adapt-feedback');
        if (modules.adaptAi) endpoints.push('/v1/admin/adapt-ai/status', '/v1/admin/adapt-feedback/:id/ai-analyze', '/v1/admin/adapt-ai/jobs/:jobId/publish');
        if (modules.academicRules) endpoints.push('/v1/academic-rules/manifest', '/v1/academic-rules/latest', '/v1/admin/academic-rules');
        if (modules.adminUi) endpoints.push('/admin', '/feedback-admin');
        sendJson(res, 200, {
          service: 'UniversityTodos Cloud Server',
          status: 'ok',
          protocol: 1,
          modules,
          pushCapabilities: modules.push ? (pushCapabilities || { huaweiDirect: false, huaweiProfiles: [], relayClient: false, relayServer: modules.pushRelay, webhooks: true, sse: modules.sync }) : null,
          serverTimeMs: now(),
          endpoints,
        });
        return;
      }

      if (req.method === 'GET' && pathname === '/healthz') {
        sendJson(res, 200, {
          ok: true,
          protocol: 1,
          service: 'university-todos-cloud',
          modules,
          serverTimeMs: now(),
        });
        return;
      }

      if (req.method === 'GET' && pathname === '/admin' && modules.adminUi) {
        sendHtml(res, 200, adminHtml);
        return;
      }

      if (req.method === 'GET' && pathname === '/feedback-admin' && modules.adminUi && modules.adaptFeedback) {
        sendHtml(res, 200, feedbackAdminHtml);
        return;
      }

      // 1.5 高校教务适配反馈（公开提交 + 公开工单进度查询 + 管理员查看/下载/状态管理）
      if (req.method === 'GET' && (pathname === '/v1/adapt-feedback/health' || pathname === '/api/v1/adapt-feedback/health')) {
        sendJson(res, 200, {
          ok: true,
          enabled: modules.adaptFeedback,
          aiEnabled: modules.adaptAi,
          service: 'university-todos-adapt-feedback',
          serverTimeMs: now(),
        });
        return;
      }

      const statusMatch = req.method === 'GET'
        ? pathname.match(/^\/(?:api\/)?v1\/adapt-feedback\/status\/([A-Za-z0-9\-]+)$/)
        : null;
      if (statusMatch) {
        if (!modules.adaptFeedback) {
          sendJson(res, 503, { error: 'adapt feedback module is disabled' });
          return;
        }
        const ticketNo = statusMatch[1].toUpperCase();
        if (!/^AD-\d{8}-[0-9A-F]{6}$/.test(ticketNo)) {
          sendJson(res, 400, { ok: false, error: '无效的工单号格式' });
          return;
        }
        const ticket = adaptFeedbackStore.getByTicketNo(ticketNo);
        if (!ticket) {
          sendJson(res, 404, { ok: false, error: '未找到对应工单' });
          return;
        }
        const job = adaptAiJobStore ? adaptAiJobStore.getLatestByTicketId(ticket.id) : null;
        const isQueued = Boolean(adaptAiService && adaptAiService._queuedTicketIds && adaptAiService._queuedTicketIds.has(ticket.id));
        const dryRun = (job && job.verification && job.verification.dryRunSummary) || {};
        const coursesCount = Number(dryRun.coursesCount) || 0;
        const matchedTables = Number(dryRun.matchedTables) || 0;

        let stage = 'manual_pending';
        let stageLabel = '已收到反馈，等待人工适配跟进';
        let progressPercent = 20;
        let done = false;
        let succeeded = false;
        let summary = '';

        if (job) {
          if (job.status === 'running') {
            stage = 'running';
            stageLabel = `正在由 ${job.model || 'DeepSeek'} 分析页面结构并执行离线沙箱验证…`;
            progressPercent = 60;
          } else if (job.status === 'published') {
            stage = 'published';
            stageLabel = `AI 自动适配完成并已热发布（${job.publishedRulesVersion || '最新版'}）`;
            progressPercent = 100;
            done = true;
            succeeded = true;
            summary = coursesCount > 0
              ? `识别为「${job.detectedSystem || job.strategy}」，沙箱实测抽出 ${coursesCount} 条课程，已自动热发布`
              : (matchedTables > 0
                ? `识别为「${job.detectedSystem || job.strategy}」，表头别名命中 ${matchedTables} 张表格，已自动热发布`
                : (job.analysisSummary || '已完成热更新发布'));
          } else if (job.status === 'verified_draft') {
            stage = 'verified_draft';
            stageLabel = 'AI 已生成适配方案并通过沙箱验证，等待管理员确认发布';
            progressPercent = 90;
            done = true;
            succeeded = true;
            summary = job.analysisSummary || '适配草稿已通过离线校验';
          } else if (job.status === 'verification_failed' || job.status === 'failed') {
            stage = job.status;
            stageLabel = '自动沙箱验证未通过，已转交人工继续适配';
            progressPercent = 100;
            done = true;
            succeeded = false;
            summary = job.errorMessage || '未能自动验证通过，已保留样本供人工排查';
          }
        } else if (isQueued) {
          stage = 'queued';
          stageLabel = '已进入 DeepSeek 自动适配队列，即将开始分析…';
          progressPercent = 25;
        } else if (ticket.status === 'done') {
          stage = 'done';
          stageLabel = '该工单已完成适配，可刷新高校索引与规则包后重试';
          progressPercent = 100;
          done = true;
          succeeded = true;
          summary = ticket.adminNote || '已完成适配';
        } else if (ticket.status === 'in_progress') {
          stage = 'in_progress';
          stageLabel = '适配处理中，请稍候关注规则热更新';
          progressPercent = 50;
        } else if (ticket.status === 'ignored') {
          stage = 'ignored';
          stageLabel = '该反馈已关闭';
          progressPercent = 100;
          done = true;
        }

        sendJson(res, 200, {
          ok: true,
          ticketNo: ticket.ticketNo,
          schoolName: ticket.schoolName,
          category: ticket.category,
          ticketStatus: ticket.status,
          aiEnabled: modules.adaptAi,
          stage,
          stageLabel,
          progressPercent,
          done,
          succeeded,
          model: job ? job.model : (adaptAiService ? adaptAiService.getEffectiveConfig().model : ''),
          detectedSystem: job ? job.detectedSystem : '',
          strategy: job ? job.strategy : '',
          confidence: job ? job.confidence : 0,
          attempts: job ? job.attempts : 0,
          coursesCount,
          matchedTables,
          publishedRulesVersion: job ? job.publishedRulesVersion : '',
          summary,
          updatedAt: Math.max(ticket.updatedAt || 0, (job && job.updatedAt) || 0),
        });
        return;
      }

      if (req.method === 'POST' && (pathname === '/v1/adapt-feedback' || pathname === '/api/v1/adapt-feedback')) {
        if (!modules.adaptFeedback) {
          sendJson(res, 503, { error: 'adapt feedback module is disabled' });
          return;
        }
        const ip = getClientIp(req);
        if (feedbackSubmitLimiter.isLimited(ip, now())) {
          sendJson(res, 429, { error: '提交过于频繁，请稍后再试（每小时最多 15 次）' });
          return;
        }
        const body = await readJsonBody(req, FEEDBACK_MAX_BODY_BYTES);
        feedbackSubmitLimiter.hit(ip, now());
        const created = adaptFeedbackStore.create(body, { clientIp: ip, nowMs: now() });
        let aiQueued = false;
        const effAi = adaptAiService ? adaptAiService.getEffectiveConfig() : null;
        if (adaptAiService && effAi && effAi.enabled && effAi.autoAnalyze) {
          aiQueued = adaptAiService.enqueueTicket(created.id, { triggerMode: 'auto' });
        } else if (adaptAiService) {
          adaptAiService.notifyManualNeededForNewTicket(created);
        }
        sendJson(res, 201, {
          ok: true,
          ...created,
          aiQueued,
          message: aiQueued
            ? `已收到「${created.schoolName}」的适配申请（工单号 ${created.ticketNo}），已自动进入 DeepSeek 解析队列`
            : `已收到「${created.schoolName}」的适配申请（工单号 ${created.ticketNo}）`,
        });
        return;
      }

      if (pathname === '/v1/admin/adapt-settings' || pathname.startsWith('/v1/admin/adapt-settings/')) {
        if (!modules.adaptFeedback || !adaptSettingsStore) {
          sendJson(res, 503, { error: 'adapt settings module is disabled' });
          return;
        }
        const auth = resolveAuth(req);
        if (!auth) {
          sendJson(res, 401, { error: 'unauthorized' });
          return;
        }
        if (auth.role !== 'admin') {
          sendJson(res, 403, { error: '仅管理员可执行此操作' });
          return;
        }

        const aiEnvDefaults = adaptAiService ? adaptAiService.config : {};
        const mailEnvDefaults = adaptAiService ? adaptAiService.mailDefaults : {};

        if (req.method === 'GET' && pathname === '/v1/admin/adapt-settings') {
          sendJson(res, 200, {
            ok: true,
            ai: adaptSettingsStore.getPublicAiConfig(aiEnvDefaults),
            mail: adaptSettingsStore.getPublicMailConfig(mailEnvDefaults),
          });
          return;
        }

        if (req.method === 'PUT' && pathname === '/v1/admin/adapt-settings/ai') {
          const body = await readJsonBody(req, AUTH_MAX_BODY_BYTES);
          const ai = adaptSettingsStore.saveAiConfig(body, aiEnvDefaults, {
            updatedBy: auth.userId,
            nowMs: now(),
          });
          sendJson(res, 200, {
            ok: true,
            ai,
            status: adaptAiService ? adaptAiService.getStatus() : null,
          });
          return;
        }

        if (req.method === 'POST' && pathname === '/v1/admin/adapt-settings/ai/test') {
          if (!adaptAiService) {
            sendJson(res, 503, { error: 'adapt ai service unavailable' });
            return;
          }
          const body = await readJsonBody(req, AUTH_MAX_BODY_BYTES).catch(() => ({}));
          const result = await adaptAiService.testConnection(body);
          sendJson(res, 200, result);
          return;
        }

        if (req.method === 'PUT' && pathname === '/v1/admin/adapt-settings/mail') {
          const body = await readJsonBody(req, AUTH_MAX_BODY_BYTES);
          const mail = adaptSettingsStore.saveMailConfig(body, mailEnvDefaults, {
            updatedBy: auth.userId,
            nowMs: now(),
          });
          sendJson(res, 200, {
            ok: true,
            mail,
            status: adaptAiService ? adaptAiService.getStatus() : null,
          });
          return;
        }

        if (req.method === 'POST' && pathname === '/v1/admin/adapt-settings/mail/test') {
          if (!adaptAiService) {
            sendJson(res, 503, { error: 'adapt ai service unavailable' });
            return;
          }
          const body = await readJsonBody(req, AUTH_MAX_BODY_BYTES).catch(() => ({}));
          const result = await adaptAiService.sendTestMail(body);
          sendJson(res, 200, {
            ...result,
            mail: adaptSettingsStore.getPublicMailConfig(mailEnvDefaults),
          });
          return;
        }

        sendJson(res, 404, { error: 'not found' });
        return;
      }

      if (pathname === '/v1/admin/adapt-ai' || pathname.startsWith('/v1/admin/adapt-ai/')) {
        if (!modules.adaptFeedback) {
          sendJson(res, 503, { error: 'adapt feedback module is disabled' });
          return;
        }
        const auth = resolveAuth(req);
        if (!auth) {
          sendJson(res, 401, { error: 'unauthorized' });
          return;
        }
        if (auth.role !== 'admin') {
          sendJson(res, 403, { error: '仅管理员可执行此操作' });
          return;
        }

        if (req.method === 'GET' && pathname === '/v1/admin/adapt-ai/status') {
          sendJson(res, 200, {
            ok: true,
            ...(adaptAiService ? adaptAiService.getStatus() : { enabled: false }),
          });
          return;
        }

        const pubJobMatch = pathname.match(/^\/v1\/admin\/adapt-ai\/jobs\/(\d+)\/publish$/);
        if (req.method === 'POST' && pubJobMatch) {
          if (!adaptAiService) {
            sendJson(res, 503, { error: 'adapt ai service unavailable' });
            return;
          }
          const jobId = Number.parseInt(pubJobMatch[1], 10);
          const body = await readJsonBody(req, AUTH_MAX_BODY_BYTES).catch(() => ({}));
          const result = adaptAiService.publishDraftJob(jobId, {
            publishedBy: auth.userId,
            changelog: typeof body.changelog === 'string' ? body.changelog : '',
          });
          sendJson(res, 201, { ok: true, ...result });
          return;
        }

        sendJson(res, 404, { error: 'not found' });
        return;
      }

      if (pathname === '/v1/admin/adapt-feedback' || pathname.startsWith('/v1/admin/adapt-feedback/')) {
        if (!modules.adaptFeedback) {
          sendJson(res, 503, { error: 'adapt feedback module is disabled' });
          return;
        }
        const auth = resolveAuth(req);
        if (!auth) {
          sendJson(res, 401, { error: 'unauthorized' });
          return;
        }
        if (auth.role !== 'admin') {
          sendJson(res, 403, { error: '仅管理员可执行此操作' });
          return;
        }

        if (req.method === 'GET' && pathname === '/v1/admin/adapt-feedback') {
          const result = adaptFeedbackStore.list({
            status: url.searchParams.get('status') || '',
            category: url.searchParams.get('category') || '',
            q: url.searchParams.get('q') || '',
            limit: url.searchParams.get('limit') || '50',
            offset: url.searchParams.get('offset') || '0',
          });
          sendJson(res, 200, { ok: true, ...result });
          return;
        }

        const fbMatch = pathname.match(/^\/v1\/admin\/adapt-feedback\/(\d+)(?:\/(download|ai-jobs|ai-analyze))?$/);
        if (!fbMatch) {
          sendJson(res, 404, { error: 'not found' });
          return;
        }
        const fbId = Number.parseInt(fbMatch[1], 10);
        const subAction = fbMatch[2] || '';
        const isDownload = subAction === 'download';

        if (subAction === 'ai-jobs' && req.method === 'GET') {
          const jobs = adaptAiJobStore ? adaptAiJobStore.listByTicketId(fbId, 15) : [];
          sendJson(res, 200, { ok: true, jobs });
          return;
        }

        if (subAction === 'ai-analyze' && req.method === 'POST') {
          if (!adaptAiService || !adaptAiService.enabled) {
            sendJson(res, 503, { error: '未配置 DEEPSEEK_API_KEY / ADAPT_AI_API_KEY，DeepSeek 自动适配未启用' });
            return;
          }
          const body = await readJsonBody(req, AUTH_MAX_BODY_BYTES).catch(() => ({}));
          const job = await adaptAiService.analyzeTicketNow(fbId, {
            triggerMode: 'manual',
            model: typeof body.model === 'string' && body.model.trim() ? body.model.trim() : undefined,
            autoPublish: typeof body.autoPublish === 'string' && body.autoPublish.trim() ? body.autoPublish.trim() : undefined,
            publishedBy: `${auth.userId}+deepseek`,
          });
          sendJson(res, 200, { ok: true, job });
          return;
        }

        if (req.method === 'GET' && isDownload) {
          const item = adaptFeedbackStore.getById(fbId, { includeHtml: true });
          if (!item) {
            sendJson(res, 404, { error: '工单不存在' });
            return;
          }
          const fmt = String(url.searchParams.get('format') || 'html').toLowerCase();
          if (fmt === 'json') {
            const jsonText = JSON.stringify(item, null, 2);
            const buf = Buffer.from(jsonText, 'utf8');
            res.writeHead(200, {
              'Content-Type': 'application/json; charset=utf-8',
              'Content-Disposition': `attachment; filename="${item.ticketNo}.json"`,
              'Cache-Control': 'no-store',
              'X-Content-Type-Options': 'nosniff',
              'Content-Length': buf.length,
            });
            res.end(buf);
            return;
          }
          const htmlBuf = Buffer.from(item.html || '', 'utf8');
          res.writeHead(200, {
            'Content-Type': 'text/html; charset=utf-8',
            'Content-Disposition': `attachment; filename="${item.ticketNo}.html"`,
            'Cache-Control': 'no-store',
            'X-Content-Type-Options': 'nosniff',
            'Content-Security-Policy': "sandbox",
            'Content-Length': htmlBuf.length,
          });
          res.end(htmlBuf);
          return;
        }

        if (req.method === 'GET' && !subAction) {
          const item = adaptFeedbackStore.getById(fbId, { includeHtml: true });
          if (!item) {
            sendJson(res, 404, { error: '工单不存在' });
            return;
          }
          const aiJobs = adaptAiJobStore ? adaptAiJobStore.listByTicketId(fbId, 10) : [];
          sendJson(res, 200, { ok: true, item, aiJobs });
          return;
        }

        if (req.method === 'PATCH' && !isDownload) {
          const body = await readJsonBody(req, AUTH_MAX_BODY_BYTES);
          const updated = adaptFeedbackStore.update(fbId, {
            status: body.status,
            adminNote: body.adminNote,
          }, now());
          if (!updated) {
            sendJson(res, 404, { error: '工单不存在' });
            return;
          }
          sendJson(res, 200, { ok: true, item: updated });
          return;
        }

        if (req.method === 'DELETE' && !isDownload) {
          const removed = adaptFeedbackStore.remove(fbId);
          if (!removed) {
            sendJson(res, 404, { error: '工单不存在' });
            return;
          }
          sendJson(res, 200, { ok: true, id: fbId });
          return;
        }

        sendJson(res, 405, { error: '请求方法不允许' });
        return;
      }

      // 1.6 教务适配资源包热更新（公开只读拉取 + 管理员在线发布/历史管理）
      if (req.method === 'GET' && (pathname === '/v1/academic-rules/manifest' || pathname === '/api/v1/academic-rules/manifest')) {
        if (!modules.academicRules) {
          sendJson(res, 503, { error: 'academic rules module is disabled' });
          return;
        }
        const latest = academicRulesStore.getLatest();
        sendJson(res, 200, {
          ok: true,
          schemaVersion: latest.schemaVersion,
          rulesVersion: latest.rulesVersion,
          sha256: latest.sha256,
          changelog: latest.changelog,
          extraSchoolsCount: latest.extraSchoolsCount,
          aliasRulesCount: latest.aliasRulesCount,
          scriptsCount: latest.scriptsCount,
          updatedAt: latest.pack.updatedAt,
          downloadUrl: '/v1/academic-rules/latest',
        });
        return;
      }

      if (req.method === 'GET' && (pathname === '/v1/academic-rules/latest' || pathname === '/api/v1/academic-rules/latest')) {
        if (!modules.academicRules) {
          sendJson(res, 503, { error: 'academic rules module is disabled' });
          return;
        }
        const latest = academicRulesStore.getLatest();
        const etag = `"${latest.sha256}"`;
        const inm = String(req.headers['if-none-match'] || '').trim();
        if (inm && inm === etag) {
          res.writeHead(304, { ETag: etag, 'Cache-Control': 'no-cache' });
          res.end();
          return;
        }
        const buf = Buffer.from(latest.packJson, 'utf8');
        res.writeHead(200, {
          'Content-Type': 'application/json; charset=utf-8',
          ETag: etag,
          'Cache-Control': 'no-cache',
          'X-Content-Type-Options': 'nosniff',
          'Content-Length': buf.length,
        });
        res.end(buf);
        return;
      }

      if (pathname === '/v1/admin/academic-rules' || pathname.startsWith('/v1/admin/academic-rules/')) {
        if (!modules.academicRules) {
          sendJson(res, 503, { error: 'academic rules module is disabled' });
          return;
        }
        const auth = resolveAuth(req);
        if (!auth) {
          sendJson(res, 401, { error: 'unauthorized' });
          return;
        }
        if (auth.role !== 'admin') {
          sendJson(res, 403, { error: '仅管理员可执行此操作' });
          return;
        }

        if (req.method === 'GET' && pathname === '/v1/admin/academic-rules') {
          const latest = academicRulesStore.getLatest();
          const history = academicRulesStore.listHistory(30);
          sendJson(res, 200, {
            ok: true,
            latest: {
              id: latest.id,
              rulesVersion: latest.rulesVersion,
              schemaVersion: latest.schemaVersion,
              changelog: latest.changelog,
              sha256: latest.sha256,
              extraSchoolsCount: latest.extraSchoolsCount,
              aliasRulesCount: latest.aliasRulesCount,
              scriptsCount: latest.scriptsCount,
              publishedBy: latest.publishedBy,
              createdAt: latest.createdAt,
              pack: latest.pack,
            },
            history,
          });
          return;
        }

        if ((req.method === 'PUT' || req.method === 'POST') && pathname === '/v1/admin/academic-rules') {
          const body = await readJsonBody(req, PUSH_MAX_BODY_BYTES);
          const published = academicRulesStore.publish(body, { publishedBy: auth.userId, nowMs: now() });
          sendJson(res, 201, { ok: true, published });
          return;
        }

        const delRuleMatch = pathname.match(/^\/v1\/admin\/academic-rules\/(\d+)$/);
        if (req.method === 'DELETE' && delRuleMatch) {
          const rid = Number.parseInt(delRuleMatch[1], 10);
          const removed = academicRulesStore.remove(rid);
          if (!removed) {
            sendJson(res, 404, { error: '资源版本不存在' });
            return;
          }
          sendJson(res, 200, { ok: true, id: rid });
          return;
        }

        sendJson(res, 405, { error: '请求方法不允许' });
        return;
      }

      // 2. 账号注册 / 审批领令牌 / 登录 / 配对 / 当前设备识别与管理
      if (pathname === '/v1/auth/info' && req.method === 'GET') {
        sendJson(res, 200, {
          ok: true,
          passwordAuth: modules.auth,
          registrationMode: 'approval',
          supportsRegistrationTicket: modules.auth,
          supportsPairCode: modules.auth,
          legacyTokensEnabled: Boolean(allowLegacyTokens && tokenHashes.length > 0),
          hasUsers: userStore ? userStore.hasAnyUsers() : false,
        });
        return;
      }

      if (pathname.startsWith('/v1/auth/')) {
        if (!modules.auth) {
          sendJson(res, 503, { error: 'auth module is disabled' });
          return;
        }
        const ip = getClientIp(req);

        if (req.method === 'POST' && pathname === '/v1/auth/register') {
          if (registerLimiter.isLimited(ip, now())) {
            sendJson(res, 429, { error: '注册请求过于频繁，请稍后再试' });
            return;
          }
          const body = await readJsonBody(req, AUTH_MAX_BODY_BYTES);
          const device = resolveDeviceContext(req, body);
          registerLimiter.hit(ip, now());
          const created = userStore.register({
            username: body.username,
            password: body.password,
            displayName: body.displayName,
            note: body.note,
            device,
            ip,
          }, now());
          const isPending = created.status === 'pending';
          sendJson(res, isPending ? 202 : 201, {
            ok: true,
            ...created,
            message: isPending
              ? '注册申请已提交，等待管理员审批；批准后当前设备将自动领取令牌'
              : '注册成功，已自动激活为管理员账号并签发当前设备令牌',
          });
          return;
        }

        if (req.method === 'POST' && pathname === '/v1/auth/register/claim') {
          if (claimLimiter.isLimited(ip, now())) {
            sendJson(res, 429, { error: '状态查询过于频繁，请稍后再试' });
            return;
          }
          claimLimiter.hit(ip, now());
          const body = await readJsonBody(req, AUTH_MAX_BODY_BYTES);
          const ticket = body.registrationTicket || body.ticket || '';
          const result = userStore.claimRegistrationTicket({
            ticket,
            deviceOverride: {
              deviceName: body.deviceName || req.headers['x-device-name'],
              platform: body.platform || req.headers['x-device-platform'],
              osInfo: body.osInfo || req.headers['x-device-os'],
              appVersion: body.appVersion || req.headers['x-app-version'],
              userAgent: req.headers['user-agent'],
            },
            ip,
          }, now());
          if (result.status === 'pending') {
            sendJson(res, 202, {
              ok: true,
              ...result,
              message: '正在等待管理员审批',
            });
            return;
          }
          sendJson(res, 200, {
            ok: true,
            ...result,
            message: '审批已通过，已为当前设备签发令牌',
          });
          return;
        }

        if (req.method === 'POST' && pathname === '/v1/auth/login') {
          if (loginLimiter.isLimited(ip, now())) {
            sendJson(res, 429, { error: '登录尝试过于频繁，请 15 分钟后再试' });
            return;
          }
          const body = await readJsonBody(req, AUTH_MAX_BODY_BYTES);
          const userBucketKey = `user:${String(body.username || '').trim().toLowerCase()}`;
          if (userBucketKey.length > 5 && loginLimiter.isLimited(userBucketKey, now())) {
            sendJson(res, 429, { error: '该账号登录失败次数过多，请 15 分钟后再试' });
            return;
          }
          const device = resolveDeviceContext(req, body);
          try {
            const session = userStore.login({
              username: body.username,
              password: body.password,
              device,
              ip,
            }, now());
            // 仅重置该用户名桶，不清空整段 IP 桶，防止共享出口下用有效账号绕过暴力破解限流
            if (userBucketKey.length > 5) loginLimiter.reset(userBucketKey);
            sendJson(res, 200, { ok: true, ...session });
          } catch (err) {
            if (err && err.statusCode === 401) {
              loginLimiter.hit(ip, now());
              if (userBucketKey.length > 5) loginLimiter.hit(userBucketKey, now());
            }
            throw err;
          }
          return;
        }

        if (req.method === 'POST' && pathname === '/v1/auth/pair-exchange') {
          if (pairExchangeLimiter.isLimited(ip, now())) {
            sendJson(res, 429, { error: '配对码尝试过于频繁，请 15 分钟后再试' });
            return;
          }
          const body = await readJsonBody(req, AUTH_MAX_BODY_BYTES);
          const device = resolveDeviceContext(req, body);
          try {
            const session = userStore.exchangePairCode({
              pairCode: body.pairCode || body.code || '',
              device,
              ip,
            }, now());
            pairExchangeLimiter.reset(ip);
            sendJson(res, 200, { ok: true, ...session });
          } catch (err) {
            if (err && (err.statusCode === 401 || err.statusCode === 410)) {
              pairExchangeLimiter.hit(ip, now());
            }
            throw err;
          }
          return;
        }

        const auth = resolveAuth(req);
        if (!auth) {
          sendJson(res, 401, { error: 'unauthorized' });
          return;
        }

        if (req.method === 'GET' && pathname === '/v1/auth/me') {
          const onlineSet = new Set(listSseClientsForUser(auth.userId).map((c) => c.deviceId));
          const pushSet = new Set(
            modules.push ? pushStore.listSummariesForUser(auth.userId).map((d) => d.deviceId) : []
          );
          let devicePayload;
          if (auth.authType === 'session' && auth.deviceId) {
            devicePayload = {
              bound: true,
              deviceId: auth.deviceId,
              deviceName: auth.deviceName || auth.deviceId,
              platform: auth.platform || 'unknown',
              osInfo: auth.osInfo || '',
              appVersion: auth.appVersion || '',
              createdAt: auth.createdAt || 0,
              lastSeenAt: auth.lastSeenAt || 0,
              lastIp: auth.lastIp || '',
              sseOnline: onlineSet.has(auth.deviceId),
              hasPushRegistration: pushSet.has(auth.deviceId),
            };
          } else {
            const detected = resolveDeviceContext(req, {});
            const headerId = String(req.headers['x-device-id'] || '').trim();
            const effectiveId = DEVICE_ID_RE.test(headerId) ? headerId : null;
            devicePayload = {
              bound: false,
              deviceId: effectiveId,
              deviceName: detected.deviceName,
              platform: detected.platform,
              osInfo: detected.osInfo,
              appVersion: detected.appVersion,
              sseOnline: effectiveId ? onlineSet.has(effectiveId) : false,
              hasPushRegistration: effectiveId ? pushSet.has(effectiveId) : false,
            };
          }
          sendJson(res, 200, {
            ok: true,
            userId: auth.userId,
            role: auth.role,
            displayName: auth.displayName || '',
            subtitle: auth.subtitle || '',
            hasAvatar: Boolean(auth.hasAvatar),
            avatarUpdatedAt: Number(auth.avatarUpdatedAt) || 0,
            authType: auth.authType,
            hasPassword: auth.hasPassword,
            device: devicePayload,
          });
          return;
        }

        if (pathname === '/v1/auth/profile') {
          if (req.method === 'GET') {
            const profile = userStore.getProfile(auth.userId);
            sendJson(res, 200, { ok: true, profile });
            return;
          }
          if (req.method === 'PATCH' || req.method === 'PUT') {
            const body = await readJsonBody(req, AUTH_MAX_BODY_BYTES);
            const ts = now();
            const profile = userStore.updateProfile(
              auth.userId,
              { displayName: body.displayName, subtitle: body.subtitle },
              ts
            );
            broadcastProfileUpdate(auth.userId, auth.deviceId, profile, ts);
            sendJson(res, 200, { ok: true, profile });
            return;
          }
        }

        if (pathname === '/v1/auth/profile/avatar') {
          if (req.method === 'GET') {
            const avatar = userStore.getAvatar(auth.userId);
            if (!avatar) {
              sendJson(res, 404, { error: '尚未设置自定义头像' });
              return;
            }
            const inm = String(req.headers['if-none-match'] || '').trim();
            if (inm && avatar.etag && inm === avatar.etag) {
              res.writeHead(304, {
                ETag: avatar.etag,
                'Cache-Control': 'private, no-cache',
              });
              res.end();
              return;
            }
            res.writeHead(200, {
              'Content-Type': avatar.mimeType,
              'Content-Length': avatar.data.length,
              ETag: avatar.etag,
              'Cache-Control': 'private, no-cache',
              'X-Content-Type-Options': 'nosniff',
            });
            res.end(avatar.data);
            return;
          }
          if (req.method === 'PUT' || req.method === 'POST') {
            const ct = String(req.headers['content-type'] || '').toLowerCase();
            let imageBuf;
            if (ct.includes('application/json')) {
              const body = await readJsonBody(req, AVATAR_MAX_JSON_BYTES);
              const b64 = String(body.dataBase64 || '').trim();
              if (!b64) {
                sendJson(res, 400, { error: '缺少头像数据 dataBase64' });
                return;
              }
              imageBuf = Buffer.from(b64, 'base64');
            } else {
              imageBuf = await readRawBody(req, AVATAR_MAX_RAW_BYTES);
            }
            const ts = now();
            const result = userStore.setAvatar(auth.userId, imageBuf, ts);
            const profile = userStore.getProfile(auth.userId);
            broadcastProfileUpdate(auth.userId, auth.deviceId, profile, ts);
            sendJson(res, 200, { ok: true, ...result });
            return;
          }
          if (req.method === 'DELETE') {
            const ts = now();
            const result = userStore.deleteAvatar(auth.userId, ts);
            const profile = userStore.getProfile(auth.userId);
            broadcastProfileUpdate(auth.userId, auth.deviceId, profile, ts);
            sendJson(res, 200, { ok: true, ...result });
            return;
          }
        }

        if (req.method === 'POST' && pathname === '/v1/auth/pair-code') {
          const result = userStore.createPairCode(auth.userId, auth.deviceId || '', now());
          sendJson(res, 201, { ok: true, ...result });
          return;
        }

        if (req.method === 'POST' && pathname === '/v1/auth/logout') {
          if (auth.authType === 'session' && auth.tokenHash) {
            userStore.revokeSessionByTokenHash(auth.tokenHash, now());
            if (auth.deviceId) disconnectSseForDevice(auth.userId, auth.deviceId);
          }
          sendJson(res, 200, { ok: true });
          return;
        }

        if (
          (req.method === 'POST' && pathname === '/v1/auth/delete-account') ||
          (req.method === 'DELETE' && pathname === '/v1/auth/account')
        ) {
          let body = {};
          try {
            body = await readJsonBody(req, AUTH_MAX_BODY_BYTES);
          } catch (err) {
            if (req.method !== 'DELETE') throw err;
          }
          const currentPassword = typeof body.currentPassword === 'string' ? body.currentPassword : '';
          const result = userStore.deleteSelfAccount(auth.userId, currentPassword, {
            requirePassword: auth.hasPassword !== false,
          });
          if (notificationStore) {
            notificationStore.purgeUser(result.userId);
          }
          disconnectSseForDevice(result.userId, null);
          sendJson(res, 200, {
            ok: true,
            ...result,
            message: '云账号及全部云端数据已永久注销',
          });
          return;
        }

        if (req.method === 'POST' && pathname === '/v1/auth/password') {
          const body = await readJsonBody(req, AUTH_MAX_BODY_BYTES);
          if (auth.authType === 'legacy_token' && !auth.hasPassword) {
            const claimed = userStore.claimPasswordForLegacyUser(
              auth.userId,
              body.newPassword,
              body.displayName,
              now()
            );
            sendJson(res, 200, {
              ok: true,
              claimed: true,
              userId: claimed.userId,
              role: claimed.role,
              message: `账号 ${claimed.userId} 已成功设置密码并升级为正式账号`,
            });
            return;
          }
          const changed = userStore.changePassword(
            auth.userId,
            body.currentPassword,
            body.newPassword,
            {
              revokeOtherSessions: Boolean(body.revokeOtherSessions),
              keepTokenHash: auth.authType === 'session' ? auth.tokenHash : '',
            },
            now()
          );
          for (const kickedId of changed.revokedDeviceIds || []) {
            disconnectSseForDevice(auth.userId, kickedId);
          }
          sendJson(res, 200, {
            ok: true,
            revokedCount: (changed.revokedDeviceIds || []).length,
            message: changed.revokedDeviceIds.length > 0
              ? `密码修改成功，已下线其余 ${changed.revokedDeviceIds.length} 台设备`
              : '密码修改成功',
          });
          return;
        }

        if (req.method === 'GET' && pathname === '/v1/auth/devices') {
          const onlineSet = new Set(listSseClientsForUser(auth.userId).map((c) => c.deviceId));
          const pushSet = new Set(
            modules.push ? pushStore.listSummariesForUser(auth.userId).map((d) => d.deviceId) : []
          );
          const devices = userStore.listActiveSessions(auth.userId, auth.tokenHash).map((s) => ({
            ...s,
            sseOnline: onlineSet.has(s.deviceId),
            hasPushRegistration: pushSet.has(s.deviceId),
          }));
          const webLoginRecords = userStore.listWebLoginRecords(auth.userId, auth.tokenHash);
          sendJson(res, 200, { ok: true, userId: auth.userId, devices, webLoginRecords });
          return;
        }

        if (req.method === 'PATCH' && pathname === '/v1/auth/devices/current') {
          if (auth.authType !== 'session' || !auth.deviceId) {
            sendJson(res, 400, { error: '旧版静态令牌未绑定具体设备，请先使用账号登录' });
            return;
          }
          const body = await readJsonBody(req, AUTH_MAX_BODY_BYTES);
          const updated = userStore.updateDeviceMetadata(auth.userId, auth.deviceId, {
            deviceName: body.deviceName,
            osInfo: body.osInfo,
            appVersion: body.appVersion,
          });
          sendJson(res, 200, { ok: true, device: updated });
          return;
        }

        const authTestNotifyMatch = pathname.match(/^\/v1\/auth\/devices\/([A-Za-z0-9._-]{1,128})\/test-notify$/);
        if (authTestNotifyMatch && req.method === 'POST') {
          const targetDeviceId = authTestNotifyMatch[1];
          const sessions = userStore.listActiveSessions(auth.userId, '');
          const owned = sessions.some((s) => s.deviceId === targetDeviceId);
          if (!owned) {
            sendJson(res, 404, { error: '未找到该设备或无权操作' });
            return;
          }
          let body = {};
          try {
            body = await readJsonBody(req, AUTH_MAX_BODY_BYTES);
          } catch (_) {
            body = {};
          }
          const ts = now();
          const title = String((body && body.title) || '云推送测试').trim().slice(0, 100) || '云推送测试';
          const text = String((body && body.body) || '来自 UniversityToDo 云服务端的实时推送测试消息').trim().slice(0, 300);
          const item = {
            id: `test-push:sse-${ts}`,
            kind: 'test',
            title,
            body: text,
            createdAt: ts,
          };
          const delivered = broadcastNotification(auth.userId, targetDeviceId, [item], { targetDeviceId });
          if (delivered === 0) {
            sendJson(res, 409, { ok: false, delivered: 0, deviceId: targetDeviceId, error: '目标设备当前未建立 SSE 在线连接' });
            return;
          }
          sendJson(res, 200, { ok: true, delivered, deviceId: targetDeviceId, item });
          return;
        }

        const authDevMatch = pathname.match(/^\/v1\/auth\/devices\/([A-Za-z0-9._-]{1,128})$/);
        if (authDevMatch) {
          const targetDeviceId = authDevMatch[1];
          if (req.method === 'PATCH') {
            const body = await readJsonBody(req, AUTH_MAX_BODY_BYTES);
            const updated = userStore.updateDeviceMetadata(auth.userId, targetDeviceId, {
              deviceName: body.deviceName,
              osInfo: body.osInfo,
              appVersion: body.appVersion,
            });
            sendJson(res, 200, { ok: true, device: updated });
            return;
          }
          if (req.method === 'DELETE') {
            const revoked = userStore.revokeDevice(auth.userId, targetDeviceId, now());
            disconnectSseForDevice(auth.userId, targetDeviceId);
            sendJson(res, 200, { ok: true, revoked, deviceId: targetDeviceId });
            return;
          }
        }

        sendJson(res, 404, { error: 'not found' });
        return;
      }

      // 3. 管理员审批与用户管理路由
      if (pathname === '/v1/admin/users' || pathname.startsWith('/v1/admin/users/')) {
        if (!modules.auth) {
          sendJson(res, 503, { error: 'auth module is disabled' });
          return;
        }
        const auth = resolveAuth(req);
        if (!auth) {
          sendJson(res, 401, { error: 'unauthorized' });
          return;
        }
        if (auth.role !== 'admin') {
          sendJson(res, 403, { error: '仅管理员可执行此操作' });
          return;
        }

        if (req.method === 'GET' && pathname === '/v1/admin/users') {
          const users = userStore.listAllUsers();
          sendJson(res, 200, {
            ok: true,
            pendingCount: users.filter((u) => u.status === 'pending').length,
            users,
          });
          return;
        }

        if (req.method === 'POST' && pathname === '/v1/admin/users') {
          const body = await readJsonBody(req, AUTH_MAX_BODY_BYTES);
          const created = userStore.adminCreateUser({
            username: body.username,
            password: body.password,
            role: body.role,
            displayName: body.displayName,
            note: body.note,
          }, auth.userId, now());
          sendJson(res, 201, { ok: true, user: created });
          return;
        }

        const adminUserDevicesMatch = pathname.match(/^\/v1\/admin\/users\/([A-Za-z0-9._-]{2,32})\/devices$/);
        if (req.method === 'GET' && adminUserDevicesMatch) {
          const targetUserId = adminUserDevicesMatch[1].toLowerCase();
          if (!userStore.getUser(targetUserId)) {
            sendJson(res, 404, { error: '用户不存在' });
            return;
          }
          const onlineSet = new Set(listSseClientsForUser(targetUserId).map((c) => c.deviceId));
          const pushSet = new Set(
            modules.push ? pushStore.listSummariesForUser(targetUserId).map((d) => d.deviceId) : []
          );
          const devices = userStore.listActiveSessions(targetUserId, '').map((s) => ({
            ...s,
            sseOnline: onlineSet.has(s.deviceId),
            hasPushRegistration: pushSet.has(s.deviceId),
          }));
          const webLoginRecords = userStore.listWebLoginRecords(targetUserId, '');
          sendJson(res, 200, { ok: true, userId: targetUserId, devices, webLoginRecords });
          return;
        }

        const adminUserSingleMatch = pathname.match(/^\/v1\/admin\/users\/([A-Za-z0-9._-]{2,32})$/);
        if (req.method === 'DELETE' && adminUserSingleMatch) {
          const targetUserId = adminUserSingleMatch[1].toLowerCase();
          const purgeData = url.searchParams.get('purgeData') === '1' || url.searchParams.get('purgeData') === 'true';
          const result = userStore.adminDeleteUser(targetUserId, auth.userId, { purgeData });
          if (purgeData && notificationStore) {
            notificationStore.purgeUser(result.userId);
          }
          disconnectSseForDevice(result.userId, null);
          sendJson(res, 200, { ok: true, ...result });
          return;
        }

        const adminActionMatch = pathname.match(
          /^\/v1\/admin\/users\/([A-Za-z0-9._-]{2,32})\/(approve|reject|status|reset-password|role|revoke-sessions)$/
        );
        if (req.method === 'POST' && adminActionMatch) {
          const targetUserId = adminActionMatch[1];
          const action = adminActionMatch[2];
          if (action === 'approve') {
            const result = userStore.approveUser(targetUserId, auth.userId, now());
            sendJson(res, 200, { ok: true, ...result });
            return;
          }
          if (action === 'reject') {
            const result = userStore.rejectPendingUser(targetUserId, now());
            sendJson(res, 200, { ok: true, ...result });
            return;
          }
          if (action === 'status') {
            const body = await readJsonBody(req, AUTH_MAX_BODY_BYTES);
            const result = userStore.setUserStatus(targetUserId, body.status, auth.userId, now());
            if (result.status === 'disabled') {
              disconnectSseForDevice(result.userId, null);
            }
            sendJson(res, 200, { ok: true, ...result });
            return;
          }
          if (action === 'reset-password') {
            const body = await readJsonBody(req, AUTH_MAX_BODY_BYTES);
            const revokeSessions = body.revokeSessions !== false;
            const result = userStore.adminResetPassword(targetUserId, body.newPassword, { revokeSessions }, now());
            if (revokeSessions) {
              disconnectSseForDevice(result.userId, null);
            }
            sendJson(res, 200, { ok: true, ...result });
            return;
          }
          if (action === 'role') {
            const body = await readJsonBody(req, AUTH_MAX_BODY_BYTES);
            const result = userStore.adminSetUserRole(targetUserId, body.role, auth.userId, now());
            sendJson(res, 200, { ok: true, ...result });
            return;
          }
          if (action === 'revoke-sessions') {
            const result = userStore.adminRevokeAllSessions(targetUserId, now());
            disconnectSseForDevice(result.userId, null);
            sendJson(res, 200, { ok: true, ...result });
            return;
          }
        }

        sendJson(res, 404, { error: 'not found' });
        return;
      }

      // 4. 统一状态总览接口（当前 userId 隔离，脱敏不返回任何凭据）
      if (req.method === 'GET' && pathname === '/v1/status') {
        const auth = resolveAuth(req);
        if (!auth) {
          sendJson(res, 401, { error: 'unauthorized' });
          return;
        }
        const userId = auth.userId;
        const nowMs = now();
        const syncSummary = modules.sync ? syncStore.getUserSummary(userId) : null;
        const sseList = listSseClientsForUser(userId);
        const onlineSet = new Set(sseList.map((c) => c.deviceId));
        const rawSessions = modules.auth ? userStore.listActiveSessions(userId, auth.tokenHash) : [];
        const sessionMap = new Map(rawSessions.map((s) => [s.deviceId, s]));
        const pushDevices = modules.push
          ? pushStore.listSummariesForUser(userId).map((d) => enrichPushDeviceSummary(d, nowMs, sessionMap, onlineSet))
          : [];
        const serviceAllocation = modules.push ? buildServiceAllocationSummary(pushDevices) : null;
        const pushSet = new Set(pushDevices.map((d) => d.deviceId));
        const sessions = rawSessions.map((s) => ({
          ...s,
          sseOnline: onlineSet.has(s.deviceId),
          hasPushRegistration: pushSet.has(s.deviceId),
        }));
        const webLoginRecords = modules.auth ? userStore.listWebLoginRecords(userId, auth.tokenHash) : [];
        const pendingUserCount =
          modules.auth && auth.role === 'admin'
            ? userStore.listAllUsers().filter((u) => u.status === 'pending').length
            : 0;

        sendJson(res, 200, {
          ok: true,
          protocol: 1,
          userId,
          serverTimeMs: now(),
          modules,
          auth: {
            authType: auth.authType,
            role: auth.role,
            displayName: auth.displayName || '',
            subtitle: auth.subtitle || '',
            hasAvatar: Boolean(auth.hasAvatar),
            avatarUpdatedAt: Number(auth.avatarUpdatedAt) || 0,
            deviceId: auth.deviceId,
            deviceName: auth.deviceName || '',
            platform: auth.platform || 'unknown',
            osInfo: auth.osInfo || '',
            appVersion: auth.appVersion || '',
            hasPassword: auth.hasPassword,
            pendingUserCount,
          },
          sessions,
          webLoginRecords,
          sync: modules.sync
            ? {
                enabled: true,
                serverRev: syncSummary.serverRev,
                updatedAtMs: syncSummary.updatedAtMs,
                countsByKind: syncSummary.countsByKind,
                onlineSseDevices: sseList,
              }
            : { enabled: false },
          push: modules.push
            ? {
                enabled: true,
                pollIntervalMs,
                capabilities: effectivePushCapabilities,
                deviceCount: pushDevices.length,
                enabledDeviceCount: serviceAllocation.enabledCount,
                disabledDeviceCount: serviceAllocation.disabledCount,
                serviceAllocation,
                devices: pushDevices,
              }
            : { enabled: false },
        });
        return;
      }

      // 5. 云同步模块路由
      if (pathname === '/v1/health' || pathname === '/v1/events' || pathname === '/v1/sync' || pathname === '/v1/device-brief' || pathname === '/v1/device-schedule') {
        if (!modules.sync) {
          sendJson(res, 503, { error: 'sync module is disabled' });
          return;
        }
        const auth = resolveAuth(req);
        if (!auth) {
          sendJson(res, 401, { error: 'unauthorized' });
          return;
        }
        const userId = auth.userId;

        const buildUserBaseDevice = () => {
          const empty = {
            todos: [],
            localState: { done: [] },
            schedule: { schemaVersion: 1, items: [], periods: [] },
            termStartDate: '',
            snapshotUpdatedAt: 0,
            updatedAt: 0,
          };
          if (!modules.push || !pushStore || typeof pushStore.listDevicesForUser !== 'function') {
            return empty;
          }
          const devices = pushStore.listDevicesForUser(userId);
          if (!Array.isArray(devices) || devices.length === 0) {
            return empty;
          }
          // 按快照时间升序合并所有推送设备，同 ID 以较新设备为准，绝不让空快照设备冲空有数据的设备
          const sortedAsc = [...devices].sort(
            (a, b) => (Number(a.snapshotUpdatedAt) || Number(a.updatedAt) || 0) -
              (Number(b.snapshotUpdatedAt) || Number(b.updatedAt) || 0)
          );
          const todoMap = new Map();
          const doneSet = new Set();
          let schedule = empty.schedule;
          let termStartDate = '';
          let term;
          let latestSnapshotAt = 0;
          let latestUpdatedAt = 0;

          for (const dev of sortedAsc) {
            if (!dev || typeof dev !== 'object') continue;
            const snapTs = Number(dev.snapshotUpdatedAt) || 0;
            const updTs = Number(dev.updatedAt) || 0;
            if (Array.isArray(dev.todos) && dev.todos.length > 0) {
              for (const todo of dev.todos) {
                if (todo && typeof todo.id === 'string' && todo.id) {
                  todoMap.set(todo.id, todo);
                }
              }
              if (snapTs > latestSnapshotAt) latestSnapshotAt = snapTs;
              if (updTs > latestUpdatedAt) latestUpdatedAt = updTs;
            }
            if (dev.localState && Array.isArray(dev.localState.done)) {
              for (const id of dev.localState.done) {
                if (typeof id === 'string' && id) doneSet.add(id);
              }
            }
            if (dev.schedule && Array.isArray(dev.schedule.items) && dev.schedule.items.length > 0) {
              schedule = dev.schedule;
              if (dev.termStartDate) termStartDate = dev.termStartDate;
              if (dev.term) term = dev.term;
              if (snapTs > latestSnapshotAt) latestSnapshotAt = snapTs;
              if (updTs > latestUpdatedAt) latestUpdatedAt = updTs;
            } else if (!termStartDate && dev.termStartDate) {
              termStartDate = dev.termStartDate;
            }
          }

          return {
            todos: Array.from(todoMap.values()),
            localState: { done: Array.from(doneSet) },
            schedule,
            termStartDate,
            term,
            snapshotUpdatedAt: latestSnapshotAt,
            updatedAt: latestUpdatedAt,
          };
        };

        if (req.method === 'GET' && pathname === '/v1/device-brief') {
          const ts = now();
          const rawLimit = Number(url.searchParams.get('limit') || 12);
          const limit = Number.isFinite(rawLimit) ? Math.max(1, Math.min(20, Math.floor(rawLimit))) : 12;
          const overlay = syncStore.getSyncOverlayForUser(userId);
          const baseDevice = buildUserBaseDevice();
          const merged = mergeDeviceWithSyncOverlay(baseDevice, overlay);
          const doneSet = new Set(
            merged && merged.localState && Array.isArray(merged.localState.done) ? merged.localState.done : []
          );

          const todayStartMs = dayStart(ts);
          const tomorrowStartMs = todayStartMs + 86400000;
          const after3dMs = todayStartMs + 3 * 86400000;
          const prioRank = { urgent: 3, high: 2, normal: 1, low: 0 };

          function classifySource(item) {
            const id = String(item.id || '');
            const src = String(item.source || '').toLowerCase();
            if (item.kind === 3 || id.startsWith('exam-')) return { code: 'exam', label: '考试', platform: true };
            if (id.startsWith('hw-cx-') || src.includes('chaoxing')) return { code: 'chaoxing', label: '学习通', platform: true };
            if (id.startsWith('hw-pg-') || src.includes('pigai')) return { code: 'pigai', label: '批改网', platform: true };
            if (id.startsWith('hw-') || id.startsWith('ann-') || src.includes('ykt') || src.includes('yuketang')) {
              return { code: 'ykt', label: '雨课堂', platform: true };
            }
            return { code: 'manual', label: '自建', platform: false };
          }

          const pending = [];
          for (const raw of merged.todos || []) {
            if (!raw || typeof raw.id !== 'string' || !raw.id) continue;
            if (raw.kind === 1) continue; // 跳过公告类
            if (raw.status === 3 || raw.completed === true || doneSet.has(raw.id)) continue;
            const title = String(raw.title || '').trim();
            if (!title) continue;
            const dMs = dueAt(raw);
            const exam = isExamTodo(raw);
            const endAtMs = exam ? examFinishAt(raw) : null;
            // 考试类事项超过结束时间（无 endAt 则看开始时间）自动按已完成处理，不计入逾期
            if (exam && isExamPassed(raw, ts)) continue;
            const srcInfo = classifySource(raw);
            const subject = String(raw.subject || '').trim();
            const course = subject || String(raw.courseName || raw.course || '').trim();
            const tags = Array.isArray(raw.tags) ? raw.tags.filter((t) => typeof t === 'string' && t.trim()) : [];
            const meta = srcInfo.code === 'exam'
              ? ''
              : (course
                  ? `${srcInfo.label}·${course}`
                  : (tags.length > 0 ? `${srcInfo.label}·${tags[0]}` : srcInfo.label));
            const priority = typeof raw.priority === 'string' && Object.prototype.hasOwnProperty.call(prioRank, raw.priority)
              ? raw.priority
              : 'normal';
            const overdue = !exam && dMs !== null && dMs < ts;
            pending.push({
              id: raw.id.slice(0, 64),
              title: title.slice(0, 80),
              source: srcInfo.code,
              meta: meta.slice(0, 40),
              dueAtMs: dMs,
              endAtMs: endAtMs && endAtMs > 0 ? endAtMs : null,
              isExam: exam,
              priority,
              overdue,
              isPlatform: srcInfo.platform,
            });
          }

          let overdueCount = 0;
          let dueTodayCount = 0;
          let due3dCount = 0;
          for (const item of pending) {
            if (item.overdue) {
              overdueCount += 1;
            } else if (item.dueAtMs !== null) {
              if (item.dueAtMs < tomorrowStartMs) dueTodayCount += 1;
              if (item.dueAtMs < after3dMs) due3dCount += 1;
            }
          }

          pending.sort((a, b) => {
            if (a.overdue !== b.overdue) return a.overdue ? -1 : 1;
            if (a.dueAtMs !== null && b.dueAtMs !== null && a.dueAtMs !== b.dueAtMs) {
              return a.dueAtMs - b.dueAtMs;
            }
            if ((a.dueAtMs !== null) !== (b.dueAtMs !== null)) {
              return a.dueAtMs !== null ? -1 : 1;
            }
            const pa = prioRank[a.priority] || 1;
            const pb = prioRank[b.priority] || 1;
            if (pa !== pb) return pb - pa;
            return a.id.localeCompare(b.id);
          });

          sendJson(res, 200, {
            ok: true,
            protocol: 1,
            userId,
            serverRev: syncStore.getServerRev(userId),
            serverTimeMs: ts,
            stats: {
              totalPending: pending.length,
              overdue: overdueCount,
              dueToday: dueTodayCount,
              due3d: due3dCount,
            },
            todos: pending.slice(0, limit),
          });
          return;
        }

        if (req.method === 'GET' && pathname === '/v1/device-schedule') {
          const ts = now();
          const rawPast = Number(url.searchParams.get('past') || 7);
          const rawFuture = Number(url.searchParams.get('days') || 35);
          const rawLimit = Number(url.searchParams.get('limit') || 180);
          const pastDays = Number.isFinite(rawPast) ? Math.max(0, Math.min(31, Math.floor(rawPast))) : 7;
          const futureDays = Number.isFinite(rawFuture) ? Math.max(1, Math.min(120, Math.floor(rawFuture))) : 35;
          const maxEvents = Number.isFinite(rawLimit) ? Math.max(1, Math.min(195, Math.floor(rawLimit))) : 180;

          const overlay = syncStore.getSyncOverlayForUser(userId);
          const baseDevice = buildUserBaseDevice();
          const merged = mergeDeviceWithSyncOverlay(baseDevice, overlay);
          const items = expandScheduleEvents(merged, ts, { pastDays, futureDays, maxEvents });
          sendJson(res, 200, {
            ok: true,
            protocol: 1,
            userId,
            serverRev: syncStore.getServerRev(userId),
            serverTimeMs: ts,
            termStartDate: merged.termStartDate || '',
            count: items.length,
            items,
          });
          return;
        }

        if (req.method === 'GET' && pathname === '/v1/health') {
          sendJson(res, 200, {
            ok: true,
            protocol: 1,
            userId,
            role: auth.role,
            authType: auth.authType,
            deviceId: auth.deviceId,
            deviceName: auth.deviceName || '',
            platform: auth.platform || 'unknown',
            serverRev: syncStore.getServerRev(userId),
            serverTimeMs: now(),
            modules,
          });
          return;
        }

        if (req.method === 'GET' && pathname === '/v1/events') {
          const deviceId = resolveBoundDeviceId(req, auth, url.searchParams.get('deviceId') || '');
          const observer = url.searchParams.get('observer') === '1' || auth.platform === 'web';
          res.writeHead(200, {
            'Content-Type': 'text/event-stream; charset=utf-8',
            'Cache-Control': 'no-cache, no-transform',
            'Connection': 'keep-alive',
            'X-Accel-Buffering': 'no',
          });
          if (typeof res.flushHeaders === 'function') res.flushHeaders();
          const ts = now();
          const client = { deviceId, connectedAtMs: ts, observer, res };
          addSseClient(userId, client);
          writeSseEvent(res, 'connected', {
            protocol: 1,
            userId,
            deviceId,
            serverRev: syncStore.getServerRev(userId),
            serverTimeMs: ts,
          });
          const cleanup = () => removeSseClient(userId, client);
          req.on('close', cleanup);
          res.on('close', cleanup);
          res.on('error', cleanup);
          return;
        }

        if (req.method === 'POST' && pathname === '/v1/sync') {
          const deviceId = resolveBoundDeviceId(req, auth);
          const body = await readJsonBody(req, SYNC_MAX_BODY_BYTES);
          if (!body || typeof body !== 'object' || Array.isArray(body)) {
            sendJson(res, 400, { error: 'request body must be a JSON object' });
            return;
          }
          if (body.protocol !== undefined && body.protocol !== 1) {
            sendJson(res, 400, { error: `unsupported protocol version: ${body.protocol}` });
            return;
          }
          const cursorRev = body.cursorRev === undefined ? 0 : body.cursorRev;
          if (!Number.isInteger(cursorRev) || cursorRev < 0) {
            sendJson(res, 400, { error: 'cursorRev must be a non-negative integer' });
            return;
          }
          const changes = body.changes === undefined ? [] : body.changes;
          if (!Array.isArray(changes)) {
            sendJson(res, 400, { error: 'changes must be an array' });
            return;
          }
          if (changes.length > MAX_CHANGES_PER_SYNC) {
            sendJson(res, 400, { error: `too many changes (max ${MAX_CHANGES_PER_SYNC})` });
            return;
          }

          const revBefore = syncStore.getServerRev(userId);
          const result = syncStore.sync(userId, deviceId, cursorRev, changes, now());
          sendJson(res, 200, result);

          if (result.serverRev > revBefore) {
            const acceptedKinds = new Set();
            for (const ack of result.acks) {
              if (ack.accepted) acceptedKinds.add(ack.kind);
            }
            if (acceptedKinds.size > 0) {
              broadcastSyncUpdate(userId, deviceId, result.serverRev, acceptedKinds, result.serverTimeMs);
            }
          }
          return;
        }

        sendJson(res, 405, { error: 'method not allowed' });
        return;
      }

      // 5.2 离线通知收件箱拉取（供安卓 JobScheduler 后台定时轻量拉取与桌面/移动端重连补拉）
      if (pathname === '/v1/notifications') {
        if (!notificationStore) {
          sendJson(res, 503, { error: 'notification inbox is unavailable' });
          return;
        }
        if (req.method !== 'GET') {
          sendJson(res, 405, { error: 'method not allowed' });
          return;
        }
        const auth = resolveAuth(req);
        if (!auth) {
          sendJson(res, 401, { error: 'unauthorized' });
          return;
        }
        const sinceRaw = url.searchParams.get('since');
        const sinceSeq = sinceRaw ? Number.parseInt(sinceRaw, 10) : 0;
        const limitRaw = url.searchParams.get('limit');
        const limit = limitRaw ? Number.parseInt(limitRaw, 10) : 50;
        const callerDeviceId = String(
          (auth.authType === 'session' && auth.deviceId)
            ? auth.deviceId
            : (req.headers['x-device-id'] || url.searchParams.get('deviceId') || '')
        ).trim();
        const result = notificationStore.listSince(
          auth.userId,
          Number.isFinite(sinceSeq) && sinceSeq > 0 ? sinceSeq : 0,
          Number.isFinite(limit) && limit > 0 ? limit : 50,
          { deviceId: callerDeviceId }
        );
        sendJson(res, 200, {
          ok: true,
          latestSeq: result.latestSeq,
          serverTimeMs: now(),
          items: result.items,
        });
        return;
      }

      // 5.5 中心无状态华为 Push Kit 中继端点（供第三方自建实例代发脱敏通知，不接触任何 Cookie）
      if (pathname === '/v1/push/relay') {
        if (!modules.pushRelay || !huaweiRouter) {
          sendJson(res, 503, { error: 'push relay is disabled' });
          return;
        }
        if (req.method !== 'POST') {
          sendJson(res, 405, { error: 'method not allowed' });
          return;
        }
        const ip = getClientIp(req);
        if (relayLimiter.isLimited(ip, now())) {
          sendJson(res, 429, { error: 'relay rate limit exceeded' });
          return;
        }
        if (!authenticateRelayRequest(req)) {
          sendJson(res, 401, { error: 'invalid relay token' });
          return;
        }
        relayLimiter.hit(ip, now());
        const body = await readJsonBody(req, AUTH_MAX_BODY_BYTES);
        const pushToken = typeof body.pushToken === 'string' ? body.pushToken.trim() : '';
        const title = typeof body.title === 'string' ? body.title.trim() : '';
        const msgBody = typeof body.body === 'string' ? body.body.trim() : '';
        if (!pushToken || pushToken.length > 16384 || !title || !msgBody) {
          sendJson(res, 400, { error: 'pushToken、title 与 body 均为必填项' });
          return;
        }
        const profile = typeof body.profile === 'string' && body.profile.trim() ? body.profile.trim() : 'default';
        try {
          await huaweiRouter.sendNotification(pushToken, {
            id: typeof body.id === 'string' ? body.id : `relay:${now()}`,
            title,
            body: msgBody,
            category: typeof body.category === 'string' ? body.category : 'WORK',
            extraData: body.extraData,
          }, profile);
          sendJson(res, 200, { ok: true, profile, sentAtMs: now() });
        } catch (err) {
          const invalidToken = Boolean(err && err.invalidToken === true);
          sendJson(res, invalidToken ? 410 : 502, {
            ok: false,
            error: String(err && err.message ? err.message : err).slice(0, 200),
            invalidToken,
          });
        }
        return;
      }

      // 6. 云推送设备管理、批量清理、服务分配、轮询与测试推送路由（按 userId 严格隔离）
      if (pathname === '/v1/devices/cleanup') {
        if (!modules.push) {
          sendJson(res, 503, { error: 'push module is disabled' });
          return;
        }
        if (req.method !== 'POST') {
          sendJson(res, 405, { error: '请求方法不允许' });
          return;
        }
        const auth = resolveAuth(req);
        if (!auth) {
          sendJson(res, 401, { error: 'API 密钥无效' });
          return;
        }
        const userId = auth.userId;
        const body = await readJsonBody(req, AUTH_MAX_BODY_BYTES);
        const nowMs = now();
        const dryRun = body.dryRun === true;
        const summaries = pushStore.listSummariesForUser(userId).map((d) => enrichPushDeviceSummary(d, nowMs));
        let matched = [];

        if (Array.isArray(body.deviceIds)) {
          const wanted = new Set(body.deviceIds.map((id) => String(id || '').trim()).filter((id) => DEVICE_ID_RE.test(id)));
          matched = summaries.filter((d) => wanted.has(d.deviceId));
        } else {
          const staleDays = body.staleDays === undefined ? 7 : Number(body.staleDays);
          if (!Number.isFinite(staleDays) || staleDays < 1 || staleDays > 365) {
            sendJson(res, 400, { error: 'staleDays 必须为 1–365 之间的数字' });
            return;
          }
          const onlyDisabled = body.onlyDisabled === true;
          const cutoffMs = nowMs - staleDays * 86400000;
          matched = summaries.filter((d) => {
            if (onlyDisabled && d.pushEnabled !== false) return false;
            const snapshotTs = Number(d.snapshotUpdatedAt) || Number(d.updatedAt) || 0;
            return snapshotTs > 0 && snapshotTs <= cutoffMs;
          });
        }

        const matchedDeviceIds = matched.map((d) => d.deviceId);
        let removedCount = 0;
        if (!dryRun && matchedDeviceIds.length > 0) {
          const resCleanup = pushStore.removeDevices(userId, matchedDeviceIds);
          removedCount = resCleanup.removedCount;
        }
        sendJson(res, 200, {
          ok: true,
          dryRun,
          matchedCount: matchedDeviceIds.length,
          matchedDeviceIds,
          matchedDevices: matched.map((d) => ({
            deviceId: d.deviceId,
            pushEnabled: d.pushEnabled,
            allocatedService: d.allocatedService,
            allocationLabel: d.allocationLabel,
            snapshotUpdatedAt: d.snapshotUpdatedAt,
            staleDays: d.staleDays,
          })),
          removedCount,
        });
        return;
      }

      const deviceMatch = pathname.match(/^\/v1\/devices\/([A-Za-z0-9._-]{1,128})(\/poll|\/test-push)?$/);
      if (deviceMatch) {
        if (!modules.push) {
          sendJson(res, 503, { error: 'push module is disabled' });
          return;
        }
        const auth = resolveAuth(req);
        if (!auth) {
          sendJson(res, 401, { error: 'API 密钥无效' });
          return;
        }
        const userId = auth.userId;
        const deviceId = deviceMatch[1];
        const suffix = deviceMatch[2] || '';

        if (req.method === 'PUT' && !suffix) {
          const registration = validateRegistration(await readJsonBody(req, PUSH_MAX_BODY_BYTES), webhookOptions);
          const saved = pushStore.upsertDevice(userId, deviceId, registration, now());
          const allocation = resolveServiceAllocation(saved, effectivePushCapabilities);
          sendJson(res, 200, {
            ok: true,
            pushEnabled: saved.pushEnabled !== false,
            pushCategory: saved.pushCategory || 'auto',
            allocatedService: allocation.allocatedService,
          });
          return;
        }
        if (req.method === 'PATCH' && !suffix) {
          const patch = validateDeviceSettingsPatch(await readJsonBody(req, AUTH_MAX_BODY_BYTES), webhookOptions);
          const nowMs = now();
          const updated = pushStore.updateDeviceSettings(userId, deviceId, patch, nowMs);
          if (!updated) {
            sendJson(res, 404, { error: '设备不存在' });
            return;
          }
          sendJson(res, 200, {
            ok: true,
            device: enrichPushDeviceSummary(updated, nowMs),
          });
          return;
        }
        if (req.method === 'GET' && !suffix) {
          const status = pushStore.status(userId, deviceId);
          if (!status) {
            sendJson(res, 404, { error: '设备不存在' });
            return;
          }
          const fullDev = pushStore.getDevice(userId, deviceId);
          const allocation = fullDev ? resolveServiceAllocation(fullDev, effectivePushCapabilities) : null;
          const activeChannelCount = fullDev && Array.isArray(fullDev.channels)
            ? fullDev.channels.filter((c) => c && c.enabled !== false).length
            : 0;
          const sourceErrors = Object.entries(status.sources || {})
            .filter(([, s]) => s && typeof s.lastError === 'string' && s.lastError.trim())
            .map(([k, s]) => `${k}: ${s.lastError.trim()}`);
          sendJson(res, 200, {
            ...status,
            ...(allocation || {}),
            activeChannelCount,
            lastPushError: status.pushError || '',
            lastPollError: sourceErrors.join('；'),
          });
          return;
        }
        if (req.method === 'DELETE' && !suffix) {
          pushStore.removeDevice(userId, deviceId);
          sendJson(res, 200, { ok: true });
          return;
        }
        if (req.method === 'POST' && suffix === '/poll') {
          const dev = pushStore.getDevice(userId, deviceId);
          if (!dev) {
            sendJson(res, 404, { error: '设备不存在' });
            return;
          }
          const force = url.searchParams.get('force') === '1' || url.searchParams.get('force') === 'true';
          if (dev.pushEnabled === false && !force) {
            sendJson(res, 409, { error: '该设备当前已停用云推送，请先启用后再执行轮询' });
            return;
          }
          const result = await poller.pollDevice(userId, deviceId, { force });
          sendJson(res, 200, result);
          return;
        }
        if (req.method === 'POST' && suffix === '/test-push') {
          if (!pushClient) {
            sendJson(res, 503, { error: 'push client unavailable' });
            return;
          }
          const dev = pushStore.getDevice(userId, deviceId);
          if (!dev) {
            sendJson(res, 404, { error: '设备不存在' });
            return;
          }
          if (dev.pushEnabled === false) {
            sendJson(res, 409, { error: '该设备当前已停用云推送，请先启用后再发送测试通知' });
            return;
          }
          const ts = now();
          const testItems = [
            {
              id: `test-push:${deviceId}:${ts}`,
              kind: 'todo',
              title: '控制台测试通知',
              body: `来自 UniversityTodos 统一云服务的推送测试（设备 ${deviceId.slice(-6)}）`,
            },
          ];
          const delivery = typeof pushClient.sendForDevice === 'function'
            ? await pushClient.sendForDevice(dev, testItems)
            : await pushClient.sendNewHomework(dev.pushToken, testItems);
          if (delivery.failedIds && delivery.failedIds.length > 0) {
            sendJson(res, 502, {
              ok: false,
              error: delivery.error || '推送投递失败',
              invalidToken: Boolean(delivery.invalidToken),
              allocatedService: delivery.allocatedService || '',
            });
            return;
          }
          sendJson(res, 200, {
            ok: true,
            sentAtMs: ts,
            deviceId,
            allocatedService: delivery.allocatedService || '',
          });
          return;
        }
        sendJson(res, 405, { error: '请求方法不允许' });
        return;
      }

      sendJson(res, 404, { error: 'not found' });
    } catch (err) {
      const code = Number.isInteger(err && err.statusCode) ? err.statusCode : 500;
      const message = code >= 500 ? 'internal server error' : String(err.message || 'bad request');
      if (code >= 500) {
        console.error('[cloud-server] error:', err);
      }
      if (!res.headersSent) {
        sendJson(res, code, {
          error: message,
          ...(err && err.extra && typeof err.extra === 'object' ? err.extra : {}),
        });
      }
    }
  });

  // 关键：SSE 长连接要求关闭全局 requestTimeout，由 readJsonBody 单独保护非 SSE 请求读体超时
  server.headersTimeout = 15000;
  server.requestTimeout = 0;

  server.on('close', () => {
    if (heartbeatTimer) clearInterval(heartbeatTimer);
    for (const set of sseClients.values()) {
      for (const client of set) {
        try { client.res.end(); } catch (_) {}
      }
    }
    sseClients.clear();
  });

  return { server, modules, sseClients, broadcastNotification, broadcastPushTokenInvalid };
}

module.exports = { createCloudApp, DEVICE_ID_RE };
