'use strict';

const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');
const { encryptText, decryptText } = require('./crypto.cjs');

const KEY_AI_CONFIG = 'ai_config';
const KEY_MAIL_CONFIG = 'mail_config';
const KEY_MAIL_STATUS = 'mail_status';

const EMAIL_RE = /^[^\s@<>(),;:"'[\]\\]+@[^\s@<>(),;:"'[\]\\]+\.[^\s@<>(),;:"'[\]\\]+$/;

function maskSecret(secret) {
  const s = String(secret || '').trim();
  if (!s) return '';
  if (s.length <= 8) return `${s.slice(0, 2)}****`;
  return `${s.slice(0, 4)}****${s.slice(-4)}`;
}

function resolveSettingsEncryptionKey({ encryptionKey, dbPath }) {
  if (Buffer.isBuffer(encryptionKey) && encryptionKey.length === 32) {
    return encryptionKey;
  }
  if (dbPath && dbPath !== ':memory:') {
    const keyFile = path.join(path.dirname(dbPath), '.adapt-settings.key');
    try {
      if (fs.existsSync(keyFile)) {
        const raw = fs.readFileSync(keyFile, 'utf8').trim();
        const buf = Buffer.from(raw, 'base64');
        if (buf.length === 32) return buf;
      }
      const generated = crypto.randomBytes(32);
      fs.mkdirSync(path.dirname(keyFile), { recursive: true });
      fs.writeFileSync(keyFile, generated.toString('base64') + '\n', { mode: 0o600 });
      return generated;
    } catch (_) {
      // 落盘失败时退化到基于 dbPath 的派生密钥（确保仍可运行）
    }
  }
  return crypto.createHash('sha256').update(`utodo-adapt-settings:${dbPath || ':memory:'}`).digest();
}

function normalizeSecureMode(value, port = 465) {
  if (value === true) return 'ssl';
  if (value === false) return port === 587 ? 'starttls' : 'none';
  const text = String(value || '').trim().toLowerCase();
  if (text === 'ssl' || text === 'tls' || text === 'smtps' || text === 'true' || text === '1') return 'ssl';
  if (text === 'starttls') return 'starttls';
  if (text === 'none' || text === 'plain' || text === 'false' || text === '0') return 'none';
  return port === 465 ? 'ssl' : (port === 587 ? 'starttls' : 'none');
}

function parseEmailList(raw) {
  const list = [];
  const seen = new Set();
  for (const part of String(raw || '').split(/[,;，；\s]+/)) {
    const clean = part.trim();
    if (!clean) continue;
    const lower = clean.toLowerCase();
    if (seen.has(lower)) continue;
    seen.add(lower);
    list.push(clean);
  }
  return list;
}

class AdaptSettingsStore {
  constructor(db, { encryptionKey = null, dbPath = ':memory:' } = {}) {
    this.db = db;
    this.encryptionKey = resolveSettingsEncryptionKey({ encryptionKey, dbPath });
    this.stmtGet = db.prepare('SELECT key, value_json, updated_by, updated_at FROM adapt_settings WHERE key = ?');
    this.stmtUpsert = db.prepare(`
      INSERT INTO adapt_settings (key, value_json, updated_by, updated_at)
      VALUES (?, ?, ?, ?)
      ON CONFLICT(key) DO UPDATE SET
        value_json = excluded.value_json,
        updated_by = excluded.updated_by,
        updated_at = excluded.updated_at
    `);
  }

  _readRaw(key) {
    const row = this.stmtGet.get(key);
    if (!row) return null;
    try {
      return {
        value: JSON.parse(row.value_json),
        updatedBy: String(row.updated_by || ''),
        updatedAt: Number(row.updated_at) || 0,
      };
    } catch (_) {
      return null;
    }
  }

  _writeRaw(key, valueObj, updatedBy = 'admin', nowMs = Date.now()) {
    this.stmtUpsert.run(key, JSON.stringify(valueObj), String(updatedBy || 'admin'), Number(nowMs) || Date.now());
  }

  _encryptSecret(plain, aad) {
    const clean = String(plain || '').trim();
    if (!clean) return '';
    return encryptText(clean, this.encryptionKey, aad);
  }

  _decryptSecret(encoded, aad) {
    if (!encoded) return '';
    try {
      return decryptText(encoded, this.encryptionKey, aad);
    } catch (_) {
      return '';
    }
  }

  // ---------------- DeepSeek AI 配置 ----------------

  getEffectiveAiConfig(envDefaults = {}) {
    const stored = this._readRaw(KEY_AI_CONFIG);
    const val = (stored && stored.value && typeof stored.value === 'object') ? stored.value : {};

    const storedApiKey = this._decryptSecret(val.apiKeyEnc, 'adapt_settings:ai_api_key');
    const envApiKey = String(envDefaults.apiKey || '').trim();

    let apiKey = '';
    let apiKeySource = 'none';
    if (storedApiKey) {
      apiKey = storedApiKey;
      apiKeySource = 'admin';
    } else if (val.apiKeyCleared !== true && envApiKey) {
      apiKey = envApiKey;
      apiKeySource = 'env';
    }

    const baseUrl = String(val.baseUrl || envDefaults.baseUrl || 'https://api.deepseek.com/v1').trim()
      || 'https://api.deepseek.com/v1';
    const model = String(val.model || envDefaults.model || 'deepseek-flash').trim()
      || 'deepseek-flash';
    const autoAnalyze = typeof val.autoAnalyze === 'boolean'
      ? val.autoAnalyze
      : (envDefaults.autoAnalyze !== false);
    const rawAutoPublish = String(val.autoPublish || envDefaults.autoPublish || 'all').trim().toLowerCase();
    const autoPublish = (rawAutoPublish === 'all' || rawAutoPublish === 'aliases' || rawAutoPublish === 'off')
      ? rawAutoPublish
      : 'all';
    const rawConf = val.minConfidence !== undefined ? Number(val.minConfidence) : Number(envDefaults.minConfidence ?? 0.72);
    const minConfidence = Number.isFinite(rawConf) ? Math.max(0.1, Math.min(1, rawConf)) : 0.72;
    const rawRetries = val.maxRetries !== undefined ? Number.parseInt(String(val.maxRetries), 10) : Number(envDefaults.maxRetries ?? 1);
    const maxRetries = Number.isInteger(rawRetries) ? Math.max(0, Math.min(3, rawRetries)) : 1;
    const rawTimeout = val.timeoutMs !== undefined ? Number(val.timeoutMs) : Number(envDefaults.timeoutMs ?? 120_000);
    const timeoutMs = Number.isFinite(rawTimeout) ? Math.max(5000, Math.min(600_000, rawTimeout)) : 120_000;

    return {
      enabled: Boolean(apiKey),
      apiKey,
      apiKeySource,
      baseUrl,
      model,
      autoAnalyze,
      autoPublish,
      minConfidence,
      maxRetries,
      timeoutMs,
      updatedBy: stored ? stored.updatedBy : '',
      updatedAt: stored ? stored.updatedAt : 0,
    };
  }

  getPublicAiConfig(envDefaults = {}) {
    const eff = this.getEffectiveAiConfig(envDefaults);
    return {
      enabled: eff.enabled,
      hasApiKey: Boolean(eff.apiKey),
      apiKeyMasked: maskSecret(eff.apiKey),
      apiKeySource: eff.apiKeySource,
      baseUrl: eff.baseUrl,
      model: eff.model,
      autoAnalyze: eff.autoAnalyze,
      autoPublish: eff.autoPublish,
      minConfidence: eff.minConfidence,
      maxRetries: eff.maxRetries,
      timeoutMs: eff.timeoutMs,
      updatedBy: eff.updatedBy,
      updatedAt: eff.updatedAt,
    };
  }

  saveAiConfig(input, envDefaults = {}, { updatedBy = 'admin', nowMs = Date.now() } = {}) {
    if (!input || typeof input !== 'object' || Array.isArray(input)) {
      const err = new Error('请求体必须为 JSON 对象');
      err.statusCode = 400;
      throw err;
    }

    const prev = this._readRaw(KEY_AI_CONFIG);
    const prevVal = (prev && prev.value && typeof prev.value === 'object') ? prev.value : {};

    const baseUrl = String(input.baseUrl !== undefined ? input.baseUrl : (prevVal.baseUrl || envDefaults.baseUrl || 'https://api.deepseek.com/v1')).trim();
    if (!/^https?:\/\/[^\s/$.?#].[^\s]*$/i.test(baseUrl)) {
      const err = new Error('API 地址（Base URL）必须是合法的 http:// 或 https:// 地址');
      err.statusCode = 400;
      throw err;
    }

    const model = String(input.model !== undefined ? input.model : (prevVal.model || envDefaults.model || 'deepseek-flash')).trim();
    if (!model || model.length > 100) {
      const err = new Error('模型名称不能为空且不能超过 100 个字符');
      err.statusCode = 400;
      throw err;
    }

    const rawPub = String(input.autoPublish !== undefined ? input.autoPublish : (prevVal.autoPublish || envDefaults.autoPublish || 'all')).trim().toLowerCase();
    if (!['all', 'aliases', 'off'].includes(rawPub)) {
      const err = new Error('autoPublish 仅支持 all / aliases / off');
      err.statusCode = 400;
      throw err;
    }

    const minConfidence = input.minConfidence !== undefined
      ? Number(input.minConfidence)
      : (prevVal.minConfidence !== undefined ? Number(prevVal.minConfidence) : Number(envDefaults.minConfidence ?? 0.72));
    if (!Number.isFinite(minConfidence) || minConfidence < 0.1 || minConfidence > 1) {
      const err = new Error('最低置信度必须在 0.10 ~ 1.00 之间');
      err.statusCode = 400;
      throw err;
    }

    const maxRetries = input.maxRetries !== undefined
      ? Number.parseInt(String(input.maxRetries), 10)
      : (prevVal.maxRetries !== undefined ? Number(prevVal.maxRetries) : Number(envDefaults.maxRetries ?? 1));
    if (!Number.isInteger(maxRetries) || maxRetries < 0 || maxRetries > 3) {
      const err = new Error('自修复重试次数必须在 0 ~ 3 之间');
      err.statusCode = 400;
      throw err;
    }

    const autoAnalyze = input.autoAnalyze !== undefined
      ? Boolean(input.autoAnalyze)
      : (prevVal.autoAnalyze !== undefined ? Boolean(prevVal.autoAnalyze) : (envDefaults.autoAnalyze !== false));

    let apiKeyEnc = prevVal.apiKeyEnc || '';
    let apiKeyCleared = prevVal.apiKeyCleared === true;
    if (input.clearApiKey === true) {
      apiKeyEnc = '';
      apiKeyCleared = true;
    } else if (typeof input.apiKey === 'string' && input.apiKey.trim()) {
      const cleanKey = input.apiKey.trim();
      if (cleanKey.length < 8 || cleanKey.length > 256) {
        const err = new Error('API Key 长度无效（应为 8~256 个字符）');
        err.statusCode = 400;
        throw err;
      }
      apiKeyEnc = this._encryptSecret(cleanKey, 'adapt_settings:ai_api_key');
      apiKeyCleared = false;
    }

    this._writeRaw(KEY_AI_CONFIG, {
      apiKeyEnc,
      apiKeyCleared,
      baseUrl,
      model,
      autoAnalyze,
      autoPublish: rawPub,
      minConfidence: Math.round(minConfidence * 100) / 100,
      maxRetries,
      timeoutMs: prevVal.timeoutMs || envDefaults.timeoutMs || 120_000,
    }, updatedBy, nowMs);

    return this.getPublicAiConfig(envDefaults);
  }

  // ---------------- SMTP 邮件通知配置 ----------------

  getEffectiveMailConfig(envDefaults = {}) {
    const stored = this._readRaw(KEY_MAIL_CONFIG);
    const val = (stored && stored.value && typeof stored.value === 'object') ? stored.value : {};
    const statusRow = this._readRaw(KEY_MAIL_STATUS);
    const status = (statusRow && statusRow.value && typeof statusRow.value === 'object') ? statusRow.value : {};

    const storedPass = this._decryptSecret(val.passwordEnc, 'adapt_settings:smtp_password');
    const envPass = String(envDefaults.password || '').trim();

    let password = '';
    let passwordSource = 'none';
    if (storedPass) {
      password = storedPass;
      passwordSource = 'admin';
    } else if (val.passwordCleared !== true && envPass) {
      password = envPass;
      passwordSource = 'env';
    }

    const host = String(val.host !== undefined ? val.host : (envDefaults.host || '')).trim();
    const rawPort = val.port !== undefined ? Number.parseInt(String(val.port), 10) : Number(envDefaults.port || 465);
    const port = Number.isInteger(rawPort) && rawPort >= 1 && rawPort <= 65535 ? rawPort : 465;
    const secure = normalizeSecureMode(val.secure !== undefined ? val.secure : envDefaults.secure, port);
    const username = String(val.username !== undefined ? val.username : (envDefaults.username || '')).trim();
    const from = String(val.from !== undefined ? val.from : (envDefaults.from || username)).trim() || username;
    const to = String(val.to !== undefined ? val.to : (envDefaults.to || '')).trim();
    const adminUrl = String(val.adminUrl !== undefined ? val.adminUrl : (envDefaults.adminUrl || 'https://feeback.pigeon-lin.top/')).trim();
    const enabled = typeof val.enabled === 'boolean' ? val.enabled : Boolean(envDefaults.enabled);
    const notifyOnPublished = typeof val.notifyOnPublished === 'boolean'
      ? val.notifyOnPublished
      : (envDefaults.notifyOnPublished !== false);
    const notifyOnManualNeeded = typeof val.notifyOnManualNeeded === 'boolean'
      ? val.notifyOnManualNeeded
      : (envDefaults.notifyOnManualNeeded !== false);

    const recipients = parseEmailList(to);
    const ready = Boolean(enabled && host && recipients.length > 0 && from);

    return {
      enabled,
      ready,
      host,
      port,
      secure,
      username,
      password,
      passwordSource,
      from,
      to: recipients.join(', '),
      recipients,
      adminUrl,
      notifyOnPublished,
      notifyOnManualNeeded,
      lastSentAt: Number(status.lastSentAt) || 0,
      lastOk: status.lastOk === true,
      lastError: String(status.lastError || ''),
      lastSubject: String(status.lastSubject || ''),
      updatedBy: stored ? stored.updatedBy : '',
      updatedAt: stored ? stored.updatedAt : 0,
    };
  }

  getPublicMailConfig(envDefaults = {}) {
    const eff = this.getEffectiveMailConfig(envDefaults);
    return {
      enabled: eff.enabled,
      ready: eff.ready,
      host: eff.host,
      port: eff.port,
      secure: eff.secure,
      username: eff.username,
      hasPassword: Boolean(eff.password),
      passwordMasked: maskSecret(eff.password),
      passwordSource: eff.passwordSource,
      from: eff.from,
      to: eff.to,
      adminUrl: eff.adminUrl,
      notifyOnPublished: eff.notifyOnPublished,
      notifyOnManualNeeded: eff.notifyOnManualNeeded,
      lastSentAt: eff.lastSentAt,
      lastOk: eff.lastOk,
      lastError: eff.lastError,
      lastSubject: eff.lastSubject,
      updatedBy: eff.updatedBy,
      updatedAt: eff.updatedAt,
    };
  }

  saveMailConfig(input, envDefaults = {}, { updatedBy = 'admin', nowMs = Date.now() } = {}) {
    if (!input || typeof input !== 'object' || Array.isArray(input)) {
      const err = new Error('请求体必须为 JSON 对象');
      err.statusCode = 400;
      throw err;
    }

    const prev = this._readRaw(KEY_MAIL_CONFIG);
    const prevVal = (prev && prev.value && typeof prev.value === 'object') ? prev.value : {};

    const enabled = input.enabled !== undefined
      ? Boolean(input.enabled)
      : (prevVal.enabled !== undefined ? Boolean(prevVal.enabled) : Boolean(envDefaults.enabled));
    const host = String(input.host !== undefined ? input.host : (prevVal.host ?? envDefaults.host ?? '')).trim();
    const port = Number.parseInt(String(input.port !== undefined ? input.port : (prevVal.port ?? envDefaults.port ?? 465)), 10);
    if (!Number.isInteger(port) || port < 1 || port > 65535) {
      const err = new Error('SMTP 端口必须在 1 ~ 65535 之间');
      err.statusCode = 400;
      throw err;
    }
    const secure = normalizeSecureMode(
      input.secure !== undefined ? input.secure : (prevVal.secure ?? envDefaults.secure),
      port
    );
    const username = String(input.username !== undefined ? input.username : (prevVal.username ?? envDefaults.username ?? '')).trim();
    const from = String(input.from !== undefined ? input.from : (prevVal.from ?? envDefaults.from ?? '')).trim();
    const toRaw = String(input.to !== undefined ? input.to : (prevVal.to ?? envDefaults.to ?? '')).trim();
    const recipients = parseEmailList(toRaw);
    const adminUrl = String(input.adminUrl !== undefined ? input.adminUrl : (prevVal.adminUrl ?? envDefaults.adminUrl ?? 'https://feeback.pigeon-lin.top/')).trim();
    const notifyOnPublished = input.notifyOnPublished !== undefined
      ? Boolean(input.notifyOnPublished)
      : (prevVal.notifyOnPublished !== undefined ? Boolean(prevVal.notifyOnPublished) : true);
    const notifyOnManualNeeded = input.notifyOnManualNeeded !== undefined
      ? Boolean(input.notifyOnManualNeeded)
      : (prevVal.notifyOnManualNeeded !== undefined ? Boolean(prevVal.notifyOnManualNeeded) : true);

    if (host && !/^[A-Za-z0-9._-]+$/.test(host)) {
      const err = new Error('SMTP 服务器地址格式无效');
      err.statusCode = 400;
      throw err;
    }
    if (from && !EMAIL_RE.test(from)) {
      const err = new Error('发件人邮箱格式无效');
      err.statusCode = 400;
      throw err;
    }
    for (const addr of recipients) {
      if (!EMAIL_RE.test(addr)) {
        const err = new Error(`收件人邮箱格式无效：${addr}`);
        err.statusCode = 400;
        throw err;
      }
    }
    if (adminUrl && !/^https?:\/\/[^\s]+$/i.test(adminUrl)) {
      const err = new Error('管理后台链接必须以 http:// 或 https:// 开头');
      err.statusCode = 400;
      throw err;
    }
    if (enabled) {
      if (!host) {
        const err = new Error('启用邮件通知时必须填写 SMTP 服务器地址');
        err.statusCode = 400;
        throw err;
      }
      if (recipients.length === 0) {
        const err = new Error('启用邮件通知时必须填写至少一个收件人邮箱');
        err.statusCode = 400;
        throw err;
      }
      if (!from && !username) {
        const err = new Error('启用邮件通知时必须填写发件账号或发件人邮箱');
        err.statusCode = 400;
        throw err;
      }
    }

    let passwordEnc = prevVal.passwordEnc || '';
    let passwordCleared = prevVal.passwordCleared === true;
    if (input.clearPassword === true) {
      passwordEnc = '';
      passwordCleared = true;
    } else if (typeof input.password === 'string' && input.password.trim()) {
      passwordEnc = this._encryptSecret(input.password.trim(), 'adapt_settings:smtp_password');
      passwordCleared = false;
    }

    this._writeRaw(KEY_MAIL_CONFIG, {
      enabled,
      host,
      port,
      secure,
      username,
      passwordEnc,
      passwordCleared,
      from,
      to: recipients.join(', '),
      adminUrl,
      notifyOnPublished,
      notifyOnManualNeeded,
    }, updatedBy, nowMs);

    return this.getPublicMailConfig(envDefaults);
  }

  recordMailResult({ ok, subject = '', error = '', nowMs = Date.now() }) {
    this._writeRaw(KEY_MAIL_STATUS, {
      lastSentAt: Number(nowMs) || Date.now(),
      lastOk: Boolean(ok),
      lastSubject: String(subject || '').slice(0, 200),
      lastError: ok ? '' : String(error || '').slice(0, 500),
    }, 'system', nowMs);
  }
}

module.exports = {
  AdaptSettingsStore,
  maskSecret,
  parseEmailList,
  normalizeSecureMode,
};
