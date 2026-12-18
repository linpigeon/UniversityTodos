'use strict';

const crypto = require('node:crypto');

function createServiceAccountJwt(account, now = Date.now()) {
  const issuedAt = Math.floor(now / 1000);
  const encode = (value) => Buffer.from(JSON.stringify(value)).toString('base64url');
  const header = encode({ kid: account.key_id, typ: 'JWT', alg: 'PS256' });
  const payload = encode({
    aud: 'https://oauth-login.cloud.huawei.com/oauth2/v3/token',
    iss: account.sub_account,
    exp: issuedAt + 3600,
    iat: issuedAt,
  });
  const unsigned = `${header}.${payload}`;
  const signature = crypto.sign('sha256', Buffer.from(unsigned), {
    key: account.private_key,
    padding: crypto.constants.RSA_PKCS1_PSS_PADDING,
    saltLength: crypto.constants.RSA_PSS_SALTLEN_DIGEST,
  }).toString('base64url');
  return `${unsigned}.${signature}`;
}

function sourceLabel(item) {
  if (item.id.startsWith('chaoxing:')) return '学习通';
  if (item.id.startsWith('pigai:')) return '批改网';
  return '雨课堂';
}

function homeworkCourse(item) {
  return String(item.subject || item.courseName || '未命名课程').replace(/\s+/g, ' ').trim();
}

function plainText(value) {
  return String(value === undefined || value === null ? '' : value).replace(/\s+/g, ' ').trim();
}

const REMINDER_TITLES = {
  todo: '【截止提醒】',
  overdue: '【逾期摘要】',
  classStart: '【上课提醒】',
  classEnd: '【下课提醒】',
  sessionExpired: '【登录过期】',
};

function notificationContent(item) {
  if (REMINDER_TITLES[item.kind]) {
    return {
      title: `${REMINDER_TITLES[item.kind]}${plainText(item.title)}`,
      body: plainText(item.body),
    };
  }
  if (item.kind === 'electricity') {
    return {
      title: `【电费预警】${item.roomName}`,
      body: `当前余额 ${Number(item.odd).toFixed(2)} 元，已低于 ${Number(item.threshold).toFixed(2)} 元阈值，请及时充值。`,
    };
  }
  if (item.kind === 'water') {
    return {
      title: `【水费账单】${item.roomNumber || '宿舍水费'}`,
      body: `${item.waterType}：${item.startDate} 至 ${item.endDate}，用水 ${item.usage} 吨，费用 ${Number(item.fee).toFixed(2)} 元。`,
    };
  }
  return {
    title: `【${sourceLabel(item)}】${homeworkCourse(item)}`,
    body: `作业：${String(item.title).replace(/\s+/g, ' ').trim()}`,
  };
}

class HuaweiPushClient {
  constructor(serviceAccount, options = {}) {
    this.serviceAccount = serviceAccount;
    this.testMessage = options.testMessage === true;
    this.defaultCategory = String(options.defaultCategory || 'WORK').trim() || 'WORK';
    this.fetch = options.fetch || globalThis.fetch;
    this.endpoint = options.endpoint || 'https://push-api.cloud.huawei.com';
    this.maxRetries = Number.isInteger(options.maxRetries) ? Math.max(0, options.maxRetries) : 2;
    this.retryDelaysMs = Array.isArray(options.retryDelaysMs) ? options.retryDelaysMs : [400, 1200];
    this.sleep = options.sleep || ((ms) => new Promise((resolve) => setTimeout(resolve, ms)));
    this.cachedJwt = '';
    this.cachedJwtExp = 0;
  }

  getJwt(now = Date.now()) {
    const nowSec = Math.floor(now / 1000);
    if (this.cachedJwt && this.cachedJwtExp - nowSec > 300) {
      return this.cachedJwt;
    }
    this.cachedJwt = createServiceAccountJwt(this.serviceAccount, now);
    this.cachedJwtExp = nowSec + 3600;
    return this.cachedJwt;
  }

  async sendNewHomework(token, items) {
    const result = { sentIds: [], failedIds: [], error: '', invalidToken: false };
    if (!token || items.length === 0) return result;
    for (let index = 0; index < items.length; index++) {
      const item = items[index];
      try {
        await this.sendHomework(token, item);
        result.sentIds.push(item.id);
      } catch (error) {
        if (!result.error) result.error = String(error && error.message ? error.message : error).slice(0, 300);
        if (error && error.invalidToken === true) {
          result.invalidToken = true;
          for (let rest = index; rest < items.length; rest++) {
            result.failedIds.push(items[rest].id);
          }
          break;
        }
        result.failedIds.push(item.id);
      }
    }
    return result;
  }

  async sendHomework(token, item) {
    const content = notificationContent(item);
    return this.sendNotification(token, {
      id: item.id,
      title: content.title,
      body: content.body,
      category: item.category || this.defaultCategory,
      extraData: {
        kind: String(item.kind || 'homework'),
        itemId: String(item.id || '').slice(0, 128),
        source: String(item.kind ? item.kind : sourceLabel(item)),
      },
    });
  }

  async sendNotification(token, { id, title, body, category, extraData } = {}) {
    const cleanId = String(id || `notify:${Date.now()}`);
    const idHash = crypto.createHash('sha256').update(cleanId).digest();
    const clickAction = { actionType: 0 };
    if (extraData && typeof extraData === 'object' && !Array.isArray(extraData)) {
      const safeData = {};
      for (const [k, v] of Object.entries(extraData)) {
        if (typeof k === 'string' && k.length > 0 && k.length <= 32 && v !== undefined && v !== null) {
          safeData[k] = String(v).slice(0, 160);
        }
      }
      if (Object.keys(safeData).length > 0) {
        clickAction.data = safeData;
      }
    }
    const payloadBody = {
      payload: {
        notification: {
          category: String(category || this.defaultCategory || 'WORK').slice(0, 32),
          title: plainText(title).slice(0, 100),
          body: plainText(body).slice(0, 500),
          clickAction,
          notifyId: idHash.readUInt32BE(0) & 0x7fffffff,
        },
      },
      target: { token: [token] },
      pushOptions: {
        testMessage: this.testMessage,
        ttl: 86400,
        biTag: idHash.toString('hex').slice(0, 32),
      },
    };
    const url = `${this.endpoint}/v3/${encodeURIComponent(this.serviceAccount.project_id)}/messages:send`;
    const bodyText = JSON.stringify(payloadBody);
    for (let attempt = 0; attempt <= this.maxRetries; attempt++) {
      let response;
      try {
        response = await this.fetch(url, {
          method: 'POST',
          headers: {
            'Content-Type': 'application/json',
            Authorization: `Bearer ${this.getJwt()}`,
            'push-type': '0',
          },
          body: bodyText,
          signal: AbortSignal.timeout(30000),
        });
      } catch (error) {
        if (attempt < this.maxRetries) {
          await this.sleep(this.retryDelaysMs[attempt] ?? 1000);
          continue;
        }
        throw error;
      }
      if (response.status === 429 || response.status >= 500) {
        if (attempt < this.maxRetries) {
          try { await response.text(); } catch (_) {}
          await this.sleep(this.retryDelaysMs[attempt] ?? 1000);
          continue;
        }
      }
      const text = await response.text();
      let result = {};
      let parseFailed = false;
      if (text) {
        try {
          result = JSON.parse(text);
        } catch (_) {
          parseFailed = true;
        }
      }
      if (parseFailed || !result || typeof result !== 'object' || Array.isArray(result)) {
        throw new Error(`Push Kit 响应解析失败（HTTP ${response.status}）`);
      }
      const code = result.code;
      const codeStr = code === undefined || code === null ? '' : String(code);
      if (codeStr === '80300007' || codeStr === '80300008') {
        throw Object.assign(new Error(`Push Kit Token 无效（${codeStr}）`), {
          invalidToken: true,
          pushCode: codeStr,
        });
      }
      const succeeded = response.ok && (code === undefined || code === '80000000' || code === 80000000 || code === 0 || code === '0');
      if (!succeeded) {
        const reason = result.msg || result.message || `HTTP ${response.status}`;
        throw new Error(`Push Kit 发送失败：${String(reason).slice(0, 200)}`);
      }
      return;
    }
  }
}

module.exports = { createServiceAccountJwt, HuaweiPushClient, notificationContent };
