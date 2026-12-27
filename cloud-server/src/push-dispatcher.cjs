'use strict';

const net = require('node:net');
const dns = require('node:dns');
const { HuaweiPushClient, notificationContent } = require('./huawei-push.cjs');
const { isDeviceScopedNotification } = require('./notification-store.cjs');

const VALID_CHANNEL_TYPES = new Set(['webhook', 'bark', 'ntfy', 'gotify', 'dengdeng', 'wecom', 'feishu', 'dingtalk']);
const VALID_PUSH_CATEGORIES = new Set(['auto', 'huawei_direct', 'huawei_relay', 'android_pull', 'webhook', 'sse_only']);
const PUSH_CATEGORY_LABELS = {
  auto: '自动分配',
  huawei_direct: '华为 Push Kit 直连',
  huawei_relay: '华为 Push Relay 中继',
  android_pull: '安卓自适应（SSE + 后台收件箱）',
  webhook: '外部 Webhook 通道',
  sse_only: '仅 SSE 实时通知',
  disabled: '已停用云推送',
  unassigned: '待配置推送通道',
};

function isPrivateOrLoopbackIp(ip) {
  const clean = String(ip || '').trim().replace(/^\[|\]$/g, '').toLowerCase();
  if (!clean) return true;
  if (
    clean === '::1'
    || clean === '::'
    || clean.startsWith('fe80:')
    || clean.startsWith('fe9')
    || clean.startsWith('fea')
    || clean.startsWith('feb')
    || clean.startsWith('fc')
    || clean.startsWith('fd')
    || clean.startsWith('ff')
    || clean.startsWith('64:ff9b:')
  ) {
    return true;
  }
  if (clean.startsWith('::ffff:')) {
    const mapped = clean.slice(7);
    // Node URL 会把 [::ffff:127.0.0.1] 规范化为十六进制形式 ::ffff:7f00:1，需还原为 4 段十进制后再校验。
    const hexPair = mapped.match(/^([0-9a-f]{1,4}):([0-9a-f]{1,4})$/);
    if (hexPair) {
      const hi = Number.parseInt(hexPair[1], 16);
      const lo = Number.parseInt(hexPair[2], 16);
      const dotted = `${(hi >> 8) & 0xff}.${hi & 0xff}.${(lo >> 8) & 0xff}.${lo & 0xff}`;
      return isPrivateOrLoopbackIp(dotted);
    }
    return isPrivateOrLoopbackIp(mapped);
  }
  const v4 = clean.match(/^(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})$/);
  if (!v4) return false;
  const a = Number(v4[1]);
  const b = Number(v4[2]);
  if (a === 0 || a === 10 || a === 127 || a >= 224) return true;
  if (a === 169 && b === 254) return true;
  if (a === 172 && b >= 16 && b <= 31) return true;
  if (a === 192 && b === 168) return true;
  if (a === 100 && b >= 64 && b <= 127) return true;
  return false;
}

async function assertWebhookDnsAllowed(parsedUrl, options = {}) {
  const allowPrivate = Boolean(options.allowPrivateWebhooks);
  const allowedHosts = options.allowedWebhookHosts instanceof Set ? options.allowedWebhookHosts : new Set();
  const host = String(parsedUrl.hostname || '').trim().toLowerCase().replace(/^\[|\]$/g, '');
  if (allowPrivate || allowedHosts.has(host)) return;
  if (net.isIP(host)) {
    if (isPrivateOrLoopbackIp(host)) {
      throw Object.assign(new Error(`出于 SSRF 防护，已拒绝内网/本机 Webhook 主机：${host}`), { statusCode: 400 });
    }
    return;
  }
  let records;
  try {
    records = await dns.promises.lookup(host, { all: true, verbatim: true });
  } catch (_) {
    throw Object.assign(new Error(`Webhook 主机无法解析：${host}`), { statusCode: 400 });
  }
  if (!Array.isArray(records) || records.length === 0) {
    throw Object.assign(new Error(`Webhook 主机无有效解析记录：${host}`), { statusCode: 400 });
  }
  for (const rec of records) {
    if (isPrivateOrLoopbackIp(rec.address)) {
      throw Object.assign(new Error(`出于 SSRF 防护，已拒绝解析至内网地址的 Webhook 主机：${host}`), { statusCode: 400 });
    }
  }
}

function isHostBlocked(hostname, { allowPrivateWebhooks = false, allowedWebhookHosts = new Set() } = {}) {
  const host = String(hostname || '').trim().toLowerCase().replace(/^\[|\]$/g, '');
  if (!host) return true;
  if (allowedWebhookHosts && allowedWebhookHosts.has(host)) return false;
  if (allowPrivateWebhooks) return false;
  if (host === 'localhost' || host.endsWith('.localhost') || host.endsWith('.local') || host.endsWith('.internal')) {
    return true;
  }
  if (net.isIP(host) && isPrivateOrLoopbackIp(host)) {
    return true;
  }
  return false;
}

function assertWebhookUrlAllowed(rawUrl, options = {}) {
  let parsed;
  try {
    parsed = new URL(String(rawUrl || '').trim());
  } catch (_) {
    throw Object.assign(new Error('Webhook 地址格式无效'), { statusCode: 400 });
  }
  const allowPrivate = Boolean(options.allowPrivateWebhooks);
  const allowedHosts = options.allowedWebhookHosts instanceof Set ? options.allowedWebhookHosts : new Set();
  const host = parsed.hostname.toLowerCase();
  const isWhitelisted = allowedHosts.has(host);

  if (parsed.protocol !== 'https:' && !(parsed.protocol === 'http:' && (allowPrivate || isWhitelisted))) {
    throw Object.assign(new Error('Webhook 地址必须使用 https://'), { statusCode: 400 });
  }
  if (isHostBlocked(host, { allowPrivateWebhooks: allowPrivate, allowedWebhookHosts: allowedHosts })) {
    throw Object.assign(new Error(`出于 SSRF 防护，已拒绝内网/本机 Webhook 主机：${host}`), { statusCode: 400 });
  }
  return parsed;
}

/**
 * 远程推送中继客户端：供无华为私钥的自建实例将脱敏通知转发给中心 Push Relay 代发华为 Push Kit。
 */
class RelayPushClient {
  constructor({ relayUrl, relayToken, defaultProfile = 'default', fetch = globalThis.fetch } = {}) {
    this.relayUrl = String(relayUrl || '').trim().replace(/\/+$/, '');
    this.relayToken = String(relayToken || '').trim();
    this.defaultProfile = String(defaultProfile || 'default').trim() || 'default';
    this.fetch = fetch;
  }

  async sendNotification(token, notification, profile) {
    const response = await this.fetch(this.relayUrl, {
      method: 'POST',
      headers: {
        'Content-Type': 'application/json',
        Authorization: `Bearer ${this.relayToken}`,
      },
      body: JSON.stringify({
        profile: profile || this.defaultProfile,
        pushToken: token,
        id: notification.id,
        title: notification.title,
        body: notification.body,
        category: notification.category || 'WORK',
        extraData: notification.extraData || {},
      }),
      signal: AbortSignal.timeout(20000),
    });
    const text = await response.text();
    let data = {};
    try { data = text ? JSON.parse(text) : {}; } catch (_) {}
    if (!response.ok) {
      const err = new Error(data.error || `Push Relay 返回 HTTP ${response.status}`);
      if (data.invalidToken === true) err.invalidToken = true;
      throw err;
    }
    return data;
  }

  async sendNewHomework(token, items, profile) {
    const result = { sentIds: [], failedIds: [], error: '', invalidToken: false };
    if (!token || !Array.isArray(items) || items.length === 0) return result;
    for (let i = 0; i < items.length; i++) {
      const item = items[i];
      const content = notificationContent(item);
      try {
        await this.sendNotification(token, {
          id: item.id,
          title: content.title,
          body: content.body,
          category: item.category || 'WORK',
          extraData: { kind: String(item.kind || 'homework'), itemId: String(item.id || '').slice(0, 128) },
        }, profile);
        result.sentIds.push(item.id);
      } catch (err) {
        if (!result.error) result.error = String(err && err.message ? err.message : err).slice(0, 300);
        if (err && err.invalidToken === true) {
          result.invalidToken = true;
          for (let rest = i; rest < items.length; rest++) result.failedIds.push(items[rest].id);
          break;
        }
        result.failedIds.push(item.id);
      }
    }
    return result;
  }
}

/**
 * 华为 Push Kit 多 Profile 路由器（支持同时挂载 release / debug 等多套华为服务账号，或回落中继模式）。
 */
class HuaweiPushRouter {
  constructor({ profiles = new Map(), relayClient = null } = {}) {
    this.profiles = profiles instanceof Map ? profiles : new Map();
    this.relayClient = relayClient || null;
  }

  static fromConfigs(profileConfigs = {}, options = {}) {
    const profiles = new Map();
    for (const [name, cfg] of Object.entries(profileConfigs || {})) {
      if (!cfg || !cfg.serviceAccount) continue;
      profiles.set(
        name,
        new HuaweiPushClient(cfg.serviceAccount, {
          testMessage: cfg.testMessage === true,
          defaultCategory: cfg.category || 'WORK',
          fetch: options.fetch,
          endpoint: options.endpoint,
        })
      );
    }
    return new HuaweiPushRouter({ profiles, relayClient: options.relayClient || null });
  }

  hasDirectProfiles() {
    return this.profiles.size > 0;
  }

  hasRelayClient() {
    return Boolean(this.relayClient);
  }

  listProfileNames() {
    return Array.from(this.profiles.keys());
  }

  resolveClient(profileName = 'default', preferredMode = 'auto') {
    const key = String(profileName || 'default').trim() || 'default';
    if (preferredMode === 'relay') {
      return this.relayClient ? { mode: 'relay', client: this.relayClient, profile: key } : null;
    }
    if (this.profiles.has(key)) return { mode: 'direct', client: this.profiles.get(key), profile: key };
    if (this.profiles.has('default')) return { mode: 'direct', client: this.profiles.get('default'), profile: 'default' };
    if (this.profiles.size > 0) {
      const [firstName, firstClient] = this.profiles.entries().next().value;
      return { mode: 'direct', client: firstClient, profile: firstName };
    }
    if (preferredMode === 'direct') return null;
    if (this.relayClient) return { mode: 'relay', client: this.relayClient, profile: key };
    return null;
  }

  async sendNotification(token, notification, profileName = 'default', preferredMode = 'auto') {
    const resolved = this.resolveClient(profileName, preferredMode);
    if (!resolved) {
      throw Object.assign(new Error('服务端未配置华为 Push Kit 服务账号或推送中继'), { statusCode: 503 });
    }
    if (resolved.mode === 'relay') {
      return resolved.client.sendNotification(token, notification, resolved.profile);
    }
    return resolved.client.sendNotification(token, notification);
  }

  async sendNewHomework(token, items, profileName = 'default', preferredMode = 'auto') {
    const resolved = this.resolveClient(profileName, preferredMode);
    if (!resolved) {
      return {
        sentIds: [],
        failedIds: items.map((i) => i.id),
        error: preferredMode === 'relay'
          ? '服务端未配置 Push Relay 中继客户端'
          : (preferredMode === 'direct' ? '服务端未配置华为 Push Kit 直连账号' : '服务端未配置华为 Push Kit 服务账号或推送中继'),
        invalidToken: false,
      };
    }
    if (resolved.mode === 'relay') {
      return resolved.client.sendNewHomework(token, items, resolved.profile);
    }
    return resolved.client.sendNewHomework(token, items);
  }
}

/**
 * 通用外部推送通道发送器（Webhook / Bark / ntfy / Gotify / Dengdeng），带 SSRF 防护。
 */
class WebhookChannelSender {
  constructor(options = {}) {
    this.fetch = options.fetch || globalThis.fetch;
    this.allowPrivateWebhooks = Boolean(options.allowPrivateWebhooks);
    this.allowedWebhookHosts = options.allowedWebhookHosts instanceof Set
      ? options.allowedWebhookHosts
      : new Set(options.allowedWebhookHosts || []);
  }

  async send(channel, item, deviceId) {
    const parsed = assertWebhookUrlAllowed(channel.url, {
      allowPrivateWebhooks: this.allowPrivateWebhooks,
      allowedWebhookHosts: this.allowedWebhookHosts,
    });
    const content = notificationContent(item);
    const type = String(channel.type || 'webhook').toLowerCase();
    const token = String(channel.token || '').trim();

    let targetUrl = parsed.toString();
    const headers = { 'Content-Type': 'application/json; charset=utf-8' };
    let payload;

    if (type === 'bark') {
      payload = {
        title: content.title.slice(0, 100),
        body: content.body.slice(0, 500),
        group: 'UniversityTodos',
      };
      if (token) payload.device_key = token;
    } else if (type === 'ntfy') {
      const segs = parsed.pathname.split('/').filter(Boolean);
      const topic = segs.length > 0 ? segs[segs.length - 1] : 'university-todos';
      targetUrl = `${parsed.origin}/`;
      payload = {
        topic,
        title: content.title.slice(0, 100),
        message: content.body.slice(0, 500),
      };
      if (token) headers.Authorization = `Bearer ${token}`;
    } else if (type === 'gotify') {
      const base = targetUrl.replace(/\/+$/, '');
      targetUrl = base.endsWith('/message') ? base : `${base}/message`;
      if (token) headers['X-Gotify-Key'] = token;
      payload = {
        title: content.title.slice(0, 100),
        message: content.body.slice(0, 500),
        priority: 5,
      };
    } else if (type === 'dengdeng') {
      if (token) {
        headers.Authorization = token.startsWith('Bearer ') ? token : `Bearer ${token}`;
        headers['X-API-Key'] = token;
      }
      payload = {
        title: content.title.slice(0, 100),
        content: content.body.slice(0, 500),
        body: content.body.slice(0, 500),
        group: 'UniversityTodos',
      };
    } else if (type === 'wecom') {
      payload = {
        msgtype: 'text',
        text: {
          content: `${content.title.slice(0, 100)}\n${content.body.slice(0, 500)}`,
        },
      };
    } else if (type === 'feishu') {
      payload = {
        msg_type: 'text',
        content: {
          text: `${content.title.slice(0, 100)}\n${content.body.slice(0, 500)}`,
        },
      };
    } else if (type === 'dingtalk') {
      payload = {
        msgtype: 'text',
        text: {
          content: `${content.title.slice(0, 100)}\n${content.body.slice(0, 500)}`,
        },
      };
    } else {
      if (token) headers.Authorization = `Bearer ${token}`;
      payload = {
        event: 'university_todos.notification',
        deviceId,
        id: item.id,
        kind: item.kind || 'homework',
        title: content.title.slice(0, 100),
        body: content.body.slice(0, 500),
        timestampMs: Date.now(),
      };
    }

    const parsedTarget = assertWebhookUrlAllowed(targetUrl, {
      allowPrivateWebhooks: this.allowPrivateWebhooks,
      allowedWebhookHosts: this.allowedWebhookHosts,
    });
    if (this.fetch === globalThis.fetch) {
      await assertWebhookDnsAllowed(parsedTarget, {
        allowPrivateWebhooks: this.allowPrivateWebhooks,
        allowedWebhookHosts: this.allowedWebhookHosts,
      });
    }

    const resp = await this.fetch(targetUrl, {
      method: 'POST',
      headers,
      body: JSON.stringify(payload),
      redirect: 'error',
      signal: AbortSignal.timeout(15000),
    });
    if (!resp.ok) {
      // 不回显上游原始响应体，防止将内网或第三方服务响应体泄漏给调用方
      throw new Error(`${type} 通道投递失败（HTTP ${resp.status}）`);
    }
  }
}

/**
 * 按设备是否启用云推送及指定的云推送类别（pushCategory），计算该设备实际分配的服务通道与就绪状态。
 * 同时兼容完整 device 记录与脱敏 summary 记录。
 */
function resolveServiceAllocation(device, capabilities = {}) {
  const pushEnabled = !device ? false : device.pushEnabled !== false;
  const rawCategory = device && typeof device.pushCategory === 'string' ? device.pushCategory.trim().toLowerCase() : 'auto';
  const requestedCategory = VALID_PUSH_CATEGORIES.has(rawCategory) ? rawCategory : 'auto';
  const profile = (device && typeof device.pushProfile === 'string' && device.pushProfile.trim()) || 'default';
  const hasPushToken = Boolean(device && (device.hasPushToken === true || (typeof device.pushToken === 'string' && device.pushToken.length > 0)));
  const tokenInvalidated = Number(device && device.tokenInvalidatedAt) > 0;
  const activeChannelCount = Array.isArray(device && device.channels)
    ? device.channels.filter((c) => c && c.enabled !== false && VALID_CHANNEL_TYPES.has(String(c.type || '').toLowerCase())).length
    : 0;
  const sseEnabled = device ? device.enableSseNotifications !== false : false;

  const directAvailable = Boolean(capabilities && capabilities.huaweiDirect);
  const relayAvailable = Boolean(capabilities && capabilities.relayClient);
  const sseAvailable = capabilities && capabilities.sse !== undefined ? Boolean(capabilities.sse) : true;

  const build = (allocatedService, ready, reason) => ({
    enabled: pushEnabled,
    requestedCategory,
    allocatedService,
    allocationLabel: PUSH_CATEGORY_LABELS[allocatedService] || allocatedService,
    allocationReady: ready,
    allocationReason: reason,
  });

  if (!pushEnabled) {
    return build('disabled', false, '设备已停用云推送（已暂停后台轮询与消息投递）');
  }

  if (requestedCategory === 'huawei_direct') {
    if (!directAvailable) return build('huawei_direct', false, '服务端未配置华为 Push Kit 直连服务账号');
    if (!hasPushToken) return build('huawei_direct', false, '设备尚未上报华为 Push Token');
    if (tokenInvalidated) return build('huawei_direct', false, '华为 Push Token 已失效，等待客户端刷新');
    return build('huawei_direct', true, `已分配至华为 Push Kit 直连（${profile}）`);
  }

  if (requestedCategory === 'huawei_relay') {
    if (!relayAvailable) return build('huawei_relay', false, '服务端未配置 Push Relay 中继客户端');
    if (!hasPushToken) return build('huawei_relay', false, '设备尚未上报华为 Push Token');
    if (tokenInvalidated) return build('huawei_relay', false, '华为 Push Token 已失效，等待客户端刷新');
    return build('huawei_relay', true, `已分配至华为 Push Relay 中继（${profile}）`);
  }

  if (requestedCategory === 'android_pull') {
    const inboxAvailable = capabilities && capabilities.inbox !== undefined ? Boolean(capabilities.inbox) : true;
    if (!inboxAvailable) return build('android_pull', false, '服务端离线通知收件箱不可用');
    return build('android_pull', true, '已分配至安卓自适应推送（在线 SSE 秒达 + 离线收件箱定时拉取）');
  }

  if (requestedCategory === 'webhook') {
    if (activeChannelCount === 0) {
      return build('webhook', false, '设备尚未配置启用的 Webhook / Bark / ntfy / Gotify / 噔噔 通道');
    }
    return build('webhook', true, `已分配至外部 Webhook 服务（${activeChannelCount} 个活跃通道）`);
  }

  if (requestedCategory === 'sse_only') {
    if (!sseEnabled) return build('sse_only', false, '设备未开启 SSE 实时通知');
    if (!sseAvailable) return build('sse_only', false, '服务端云同步 SSE 模块未启用');
    return build('sse_only', true, '已分配至 SSE 实时通知通道（仅在线客户端接收）');
  }

  // auto：按优先级自动分配最佳服务
  if (hasPushToken && directAvailable) {
    return build(
      'huawei_direct',
      !tokenInvalidated,
      tokenInvalidated ? '华为 Push Token 已失效，等待客户端刷新' : `自动分配至华为直连（${profile}）`
    );
  }
  if (hasPushToken && relayAvailable) {
    return build(
      'huawei_relay',
      !tokenInvalidated,
      tokenInvalidated ? '华为 Push Token 已失效，等待客户端刷新' : `自动分配至华为中继（${profile}）`
    );
  }
  if (activeChannelCount > 0) {
    return build('webhook', true, `自动分配至外部 Webhook 服务（${activeChannelCount} 个活跃通道）`);
  }
  if (sseEnabled && sseAvailable) {
    return build('sse_only', true, '自动分配至 SSE 实时通知通道');
  }
  return build('unassigned', false, '当前无可用推送服务，请上报 Push Token、配置 Webhook 或开启 SSE');
}

/**
 * 统一多通道投递调度器：
 * - 严格按设备启用状态与 pushCategory 进行服务分配
 * - 华为 Push Kit（直连多 Profile 或中心 Relay）
 * - 外部 Webhook / Bark / ntfy / Gotify / Dengdeng
 * - 内置 SSE 实时通知 + Token 失效即时通知
 */
class PushDispatcher {
  constructor({
    huaweiRouter = null,
    webhookSender = null,
    onSseNotify = null,
    onInboxSave = null,
    onInvalidToken = null,
  } = {}) {
    this.huaweiRouter = huaweiRouter || null;
    this.webhookSender = webhookSender || new WebhookChannelSender();
    this.onSseNotify = typeof onSseNotify === 'function' ? onSseNotify : null;
    this.onInboxSave = typeof onInboxSave === 'function' ? onInboxSave : null;
    this.onInvalidToken = typeof onInvalidToken === 'function' ? onInvalidToken : null;
  }

  getCapabilities() {
    return {
      huaweiDirect: Boolean(this.huaweiRouter && this.huaweiRouter.hasDirectProfiles()),
      huaweiProfiles: this.huaweiRouter ? this.huaweiRouter.listProfileNames() : [],
      relayClient: Boolean(this.huaweiRouter && typeof this.huaweiRouter.hasRelayClient === 'function' && this.huaweiRouter.hasRelayClient()),
      inbox: Boolean(this.onInboxSave),
      webhooks: true,
      sse: Boolean(this.onSseNotify),
    };
  }

  resolveAllocation(device) {
    return resolveServiceAllocation(device, this.getCapabilities());
  }

  // 向下兼容旧接口：仅传 pushToken 与 items
  async sendNewHomework(token, items, profileName = 'default') {
    if (!this.huaweiRouter) {
      return {
        sentIds: [],
        failedIds: items.map((i) => i.id),
        error: '服务端未配置华为 Push Kit 或推送中继',
        invalidToken: false,
      };
    }
    return this.huaweiRouter.sendNewHomework(token, items, profileName);
  }

  /**
   * 按设备启用状态与服务分配类别进行投递：
   * - pushEnabled=false -> 直接跳过
   * - pushCategory='huawei_direct' -> 仅走华为直连（可选 SSE 镜像）
   * - pushCategory='huawei_relay' -> 仅走华为中继（可选 SSE 镜像）
   * - pushCategory='webhook' -> 仅走外部 Webhook 通道（可选 SSE 镜像）
   * - pushCategory='sse_only' -> 仅走 SSE 实时通知
   * - pushCategory='auto' -> 自动按设备配置组合投递（向后兼容）
   */
  async sendForDevice(device, items, { skipHuawei = false } = {}) {
    const allocation = this.resolveAllocation(device);
    const result = {
      sentIds: [],
      failedIds: [],
      error: '',
      invalidToken: false,
      allocatedService: allocation.allocatedService,
    };
    if (!device || !Array.isArray(items) || items.length === 0) return result;
    if (!allocation.enabled) {
      result.failedIds = items.map((i) => i.id);
      result.error = '设备已停用云推送';
      result.disabled = true;
      return result;
    }

    const sentSet = new Set();
    const errors = [];
    const requestedCategory = allocation.requestedCategory;

    const allowHuawei = requestedCategory === 'auto' || requestedCategory === 'huawei_direct' || requestedCategory === 'huawei_relay';
    const huaweiPreferredMode = requestedCategory === 'huawei_direct'
      ? 'direct'
      : (requestedCategory === 'huawei_relay' ? 'relay' : 'auto');
    const allowWebhook = requestedCategory === 'auto' || requestedCategory === 'webhook';
    const ssePrimary = requestedCategory === 'sse_only';
    const androidPullPrimary = requestedCategory === 'android_pull';

    const resolvedHuawei = (allowHuawei && !skipHuawei && device.pushToken && this.huaweiRouter)
      ? this.huaweiRouter.resolveClient(device.pushProfile, huaweiPreferredMode)
      : null;
    const hasHuaweiTarget = Boolean(resolvedHuawei);

    const activeChannels = allowWebhook && Array.isArray(device.channels)
      ? device.channels.filter((c) => c && c.enabled !== false && VALID_CHANNEL_TYPES.has(c.type) && c.url)
      : [];

    // 1. 华为 Push Kit 通道（按分配模式直连或中继）
    if (hasHuaweiTarget) {
      try {
        const hwRes = await this.huaweiRouter.sendNewHomework(
          device.pushToken,
          items,
          device.pushProfile,
          huaweiPreferredMode
        );
        for (const id of hwRes.sentIds || []) sentSet.add(id);
        if (hwRes.error) errors.push(hwRes.error);
        if (hwRes.invalidToken === true) {
          result.invalidToken = true;
          if (this.onInvalidToken) {
            try { this.onInvalidToken(device.userId, device.id, hwRes.error); } catch (_) {}
          }
        }
      } catch (err) {
        errors.push(String(err && err.message ? err.message : err).slice(0, 200));
        if (err && err.invalidToken === true) {
          result.invalidToken = true;
          if (this.onInvalidToken) {
            try { this.onInvalidToken(device.userId, device.id, err.message); } catch (_) {}
          }
        }
      }
    } else if ((requestedCategory === 'huawei_direct' || requestedCategory === 'huawei_relay') && !skipHuawei) {
      errors.push(allocation.allocationReason);
    }

    // 2. 外部通用推送通道（Webhook / Bark / ntfy / Gotify / Dengdeng）
    if (allowWebhook) {
      if (activeChannels.length > 0) {
        for (const ch of activeChannels) {
          for (const item of items) {
            try {
              await this.webhookSender.send(ch, item, device.id);
              sentSet.add(item.id);
            } catch (err) {
              const msg = String(err && err.message ? err.message : err).slice(0, 200);
              if (!errors.includes(msg)) errors.push(msg);
            }
          }
        }
      } else if (requestedCategory === 'webhook') {
        errors.push(allocation.allocationReason);
      }
    }

    // 3. 离线收件箱 + 内置 SSE 实时通知通道（安卓自适应主通道 / 桌面端与前台端即时提醒）
    const normalizedNotifications = items.map((item) => {
      const content = notificationContent(item);
      return {
        id: item.id,
        kind: item.kind || 'homework',
        title: content.title,
        body: content.body,
      };
    });

    let inboxSaved = [];
    if ((androidPullPrimary || device.enableSseNotifications !== false) && this.onInboxSave) {
      try {
        const resSaved = this.onInboxSave(device.userId, device.id, normalizedNotifications);
        if (Array.isArray(resSaved)) inboxSaved = resSaved;
      } catch (_) {}
    }

    const ssePayloadItems = inboxSaved.length > 0 ? inboxSaved : normalizedNotifications;

    let sseDelivered = 0;
    if ((androidPullPrimary || device.enableSseNotifications !== false) && this.onSseNotify) {
      const scopedItems = ssePayloadItems.filter((it) => isDeviceScopedNotification(it));
      const sharedItems = ssePayloadItems.filter((it) => !isDeviceScopedNotification(it));
      if (scopedItems.length > 0) {
        try {
          sseDelivered += Number(this.onSseNotify(device.userId, device.id, scopedItems, { targetDeviceId: device.id })) || 0;
        } catch (_) {}
      }
      if (sharedItems.length > 0) {
        try {
          sseDelivered += Number(this.onSseNotify(device.userId, device.id, sharedItems)) || 0;
        } catch (_) {}
      }
    }

    // 安卓自适应模式：写入离线收件箱或在线 SSE 送达即视为投递成功（退后台由 JobScheduler 补拉）
    if (androidPullPrimary) {
      if (inboxSaved.length > 0 || sseDelivered > 0) {
        for (const item of items) sentSet.add(item.id);
      } else {
        errors.push('服务端离线通知收件箱未启用且当前无在线 SSE 客户端');
      }
    }

    // 纯 SSE 模式，或自动模式下既无华为目标也无外部通道时，SSE 投递成功即视为已送达
    if ((ssePrimary || (requestedCategory === 'auto' && !hasHuaweiTarget && activeChannels.length === 0)) && sseDelivered > 0) {
      for (const item of items) sentSet.add(item.id);
    }

    if (ssePrimary && sseDelivered === 0) {
      errors.push(device.enableSseNotifications === false ? '设备已关闭 SSE 通知' : '仅 SSE 模式下当前无在线客户端');
    } else if (requestedCategory === 'auto' && !hasHuaweiTarget && activeChannels.length === 0 && sseDelivered === 0) {
      if (device.pushToken && !skipHuawei && (!this.huaweiRouter || !this.huaweiRouter.resolveClient(device.pushProfile))) {
        errors.push('服务端未配置华为 Push Kit 或推送中继，且当前无在线 SSE 设备');
      } else if (!device.pushToken) {
        errors.push('未配置外部推送通道且当前无在线 SSE 客户端');
      }
    }

    for (const item of items) {
      if (sentSet.has(item.id)) result.sentIds.push(item.id);
      else result.failedIds.push(item.id);
    }
    if (errors.length > 0 && result.failedIds.length > 0) {
      result.error = errors.join('；').slice(0, 300);
    } else if (errors.length > 0 && result.invalidToken) {
      result.error = errors[0];
    }
    return result;
  }
}

module.exports = {
  VALID_CHANNEL_TYPES,
  VALID_PUSH_CATEGORIES,
  PUSH_CATEGORY_LABELS,
  resolveServiceAllocation,
  isPrivateOrLoopbackIp,
  isHostBlocked,
  assertWebhookUrlAllowed,
  RelayPushClient,
  HuaweiPushRouter,
  WebhookChannelSender,
  PushDispatcher,
};
