'use strict';

const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');
const { parseTokens, MIN_TOKEN_LENGTH } = require('./auth.cjs');

const PROFILE_NAME_RE = /^[A-Za-z0-9._-]{1,32}$/;

function parseBool(value, fallback) {
  if (value === undefined || value === null || String(value).trim() === '') return fallback;
  const text = String(value).trim().toLowerCase();
  if (text === 'true' || text === '1' || text === 'yes' || text === 'on') return true;
  if (text === 'false' || text === '0' || text === 'no' || text === 'off') return false;
  return fallback;
}

function parseMode(value, fallback = 'auto') {
  if (value === undefined || value === null || String(value).trim() === '') return fallback;
  const text = String(value).trim().toLowerCase();
  if (text === 'auto') return 'auto';
  if (text === 'true' || text === '1' || text === 'yes' || text === 'on') return 'on';
  if (text === 'false' || text === '0' || text === 'no' || text === 'off') return 'off';
  throw new Error(`ENABLE_PUSH 取值无效：${value}（仅支持 auto / true / false）`);
}

function parseRelayTokens(raw) {
  const seen = new Set();
  const list = [];
  for (const part of String(raw || '').split(',')) {
    const clean = part.trim();
    if (clean.length < MIN_TOKEN_LENGTH || seen.has(clean)) continue;
    seen.add(clean);
    list.push(crypto.createHash('sha256').update(clean, 'utf8').digest());
  }
  return list;
}

function loadServiceAccount(env) {
  if (env.HUAWEI_SERVICE_ACCOUNT_JSON && String(env.HUAWEI_SERVICE_ACCOUNT_JSON).trim()) {
    return JSON.parse(String(env.HUAWEI_SERVICE_ACCOUNT_JSON));
  }
  const filePath = String(env.HUAWEI_SERVICE_ACCOUNT_PATH || '').trim();
  if (!filePath) return null;
  if (!fs.existsSync(filePath)) return null;
  return JSON.parse(fs.readFileSync(filePath, 'utf8'));
}

function validateServiceAccount(account) {
  if (!account || typeof account !== 'object' || Array.isArray(account)) {
    throw new Error('华为服务账号 JSON 格式无效');
  }
  for (const field of ['project_id', 'key_id', 'private_key', 'sub_account']) {
    if (typeof account[field] !== 'string' || !account[field].trim()) {
      throw new Error(`华为服务账号缺少必填字段：${field}`);
    }
  }
  return account;
}

function loadHuaweiProfiles(env) {
  const profiles = {};
  const defaultTestMessage = parseBool(env.HUAWEI_TEST_MESSAGE, false);
  const defaultCategory = String(env.HUAWEI_DEFAULT_CATEGORY || 'WORK').trim() || 'WORK';

  const defaultAccount = loadServiceAccount(env);
  if (defaultAccount) {
    profiles.default = {
      serviceAccount: validateServiceAccount(defaultAccount),
      testMessage: defaultTestMessage,
      category: defaultCategory,
    };
  }

  const rawProfiles = String(env.HUAWEI_PUSH_PROFILES_JSON || '').trim();
  if (rawProfiles) {
    const parsed = JSON.parse(rawProfiles);
    if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) {
      throw new Error('HUAWEI_PUSH_PROFILES_JSON 必须是对象（profileName -> 服务账号配置）');
    }
    for (const [name, entry] of Object.entries(parsed)) {
      if (!PROFILE_NAME_RE.test(name)) {
        throw new Error(`华为推送 Profile 名称无效：${name}`);
      }
      if (!entry || typeof entry !== 'object' || Array.isArray(entry)) {
        throw new Error(`华为推送 Profile ${name} 配置无效`);
      }
      let sa = entry.serviceAccount || entry;
      if (typeof entry.path === 'string' && entry.path.trim()) {
        const filePath = entry.path.trim();
        if (!fs.existsSync(filePath)) {
          throw new Error(`华为推送 Profile ${name} 指定的密钥文件不存在：${filePath}`);
        }
        sa = JSON.parse(fs.readFileSync(filePath, 'utf8'));
      }
      profiles[name] = {
        serviceAccount: validateServiceAccount(sa),
        testMessage: entry.testMessage !== undefined ? Boolean(entry.testMessage) : defaultTestMessage,
        category: String(entry.category || defaultCategory).trim() || 'WORK',
      };
    }
  }

  return profiles;
}

function resolveDbPath(env, dataDir) {
  const explicit = String(env.DB_PATH || '').trim();
  if (explicit) return explicit;
  const unifiedPath = path.join(dataDir, 'cloud.db');
  const legacySyncPath = path.join(dataDir, 'sync.db');
  if (!fs.existsSync(unifiedPath) && fs.existsSync(legacySyncPath)) {
    return legacySyncPath;
  }
  return unifiedPath;
}

function loadConfig(env = process.env) {
  const port = Number(env.PORT || 8080);
  if (!Number.isInteger(port) || port < 1 || port > 65535) {
    throw new Error(`PORT 无效：${env.PORT}`);
  }
  const host = String(env.HOST || '0.0.0.0').trim() || '0.0.0.0';
  const dataDir = String(env.DATA_DIR || '/data').trim() || '/data';
  const dbPath = resolveDbPath(env, dataDir);
  const legacyDevicesFile = String(env.LEGACY_DEVICES_FILE || env.DATA_FILE || path.join(dataDir, 'devices.json')).trim();

  const tokenHashes = parseTokens(env);
  const allowLegacyTokens = parseBool(env.ALLOW_LEGACY_TOKENS, true);
  const defaultUser = String(
    env.CLOUD_DEFAULT_USER || env.SYNC_DEFAULT_USER || (tokenHashes[0] && tokenHashes[0].userId) || 'default'
  ).trim().toLowerCase();
  const legacyPushUser = String(env.LEGACY_PUSH_USER || defaultUser).trim().toLowerCase() || defaultUser;

  const adminUsers = new Set();
  const rawAdmins = String(env.ADMIN_USERS || '').trim();
  if (rawAdmins) {
    for (const part of rawAdmins.split(',')) {
      const clean = part.trim().toLowerCase();
      if (clean) adminUsers.add(clean);
    }
  } else if (tokenHashes.length > 0 && defaultUser) {
    adminUsers.add(defaultUser);
  }

  const enableSync = parseBool(env.ENABLE_SYNC, true);
  const enableAdminUi = parseBool(env.ENABLE_ADMIN_UI, true);
  const pushMode = parseMode(env.ENABLE_PUSH, 'auto');

  const rawEncKey = String(env.DATA_ENCRYPTION_KEY || '').trim();
  const huaweiProfiles = loadHuaweiProfiles(env);
  const hasHuaweiDirect = Object.keys(huaweiProfiles).length > 0;

  const relayUrl = String(env.PUSH_RELAY_URL || '').trim();
  const relayClientToken = String(env.PUSH_RELAY_TOKEN || '').trim();
  const hasRelayClient = Boolean(relayUrl && relayClientToken.length >= MIN_TOKEN_LENGTH);
  const enablePushWebhooks = parseBool(env.ENABLE_PUSH_WEBHOOKS, false);

  const hasPushSecretsConfigured = Boolean(rawEncKey) || hasHuaweiDirect || Boolean(relayUrl);

  let enablePush = false;
  if (pushMode === 'on') {
    enablePush = true;
  } else if (pushMode === 'auto') {
    enablePush = Boolean(rawEncKey) && (hasHuaweiDirect || hasRelayClient || enablePushWebhooks);
  }

  if (!enableSync && !enablePush) {
    throw new Error('ENABLE_SYNC 与 ENABLE_PUSH 不能同时关闭');
  }

  const allowPrivateWebhooks = parseBool(env.ALLOW_PRIVATE_WEBHOOKS, false);
  const allowedWebhookHosts = new Set(
    String(env.ALLOWED_WEBHOOK_HOSTS || '')
      .split(',')
      .map((s) => s.trim().toLowerCase())
      .filter(Boolean)
  );

  const enablePushRelayServer = parseBool(env.ENABLE_PUSH_RELAY, false);
  const relayServerTokenHashes = parseRelayTokens(env.PUSH_RELAY_TOKENS || env.PUSH_RELAY_TOKEN);
  if (enablePushRelayServer) {
    if (!hasHuaweiDirect) {
      throw new Error('启用中心推送中继（ENABLE_PUSH_RELAY=true）需要配置至少一套华为服务账号');
    }
    if (relayServerTokenHashes.length === 0) {
      throw new Error('启用中心推送中继（ENABLE_PUSH_RELAY=true）需要配置至少 32 位的 PUSH_RELAY_TOKEN(S)');
    }
  }

  let push = null;
  if (enablePush) {
    if (rawEncKey.length < 32) {
      throw new Error('启用推送模块需要配置 DATA_ENCRYPTION_KEY（32 字节 Base64）');
    }
    const encryptionKey = Buffer.from(rawEncKey, 'base64');
    if (encryptionKey.length !== 32) {
      throw new Error('DATA_ENCRYPTION_KEY 必须是 32 字节的 Base64');
    }

    if (relayUrl && relayClientToken.length < MIN_TOKEN_LENGTH) {
      throw new Error('配置 PUSH_RELAY_URL 时必须同时提供至少 32 位的 PUSH_RELAY_TOKEN');
    }

    const pollMinutes = Number(env.POLL_INTERVAL_MINUTES || 5);
    if (!Number.isFinite(pollMinutes) || pollMinutes < 1 || pollMinutes > 1440) {
      throw new Error('POLL_INTERVAL_MINUTES 必须在 1–1440 之间');
    }
    const pollConcurrency = Math.max(1, Math.min(32, Number(env.POLL_CONCURRENCY || 4) || 4));

    const firstProfile = huaweiProfiles.default || Object.values(huaweiProfiles)[0] || null;
    push = {
      encryptionKey,
      serviceAccount: firstProfile ? firstProfile.serviceAccount : null,
      huaweiProfiles,
      relayClient: hasRelayClient
        ? {
            relayUrl,
            relayToken: relayClientToken,
            defaultProfile: String(env.PUSH_RELAY_PROFILE || 'default').trim() || 'default',
          }
        : null,
      relayServer: {
        enabled: enablePushRelayServer,
        tokenHashes: relayServerTokenHashes,
      },
      allowPrivateWebhooks,
      allowedWebhookHosts,
      pollIntervalMs: Math.round(pollMinutes * 60000),
      pollConcurrency,
      testMessage: parseBool(env.HUAWEI_TEST_MESSAGE, false),
      legacyDevicesFile,
      legacyPushUser,
    };
  } else if (pushMode === 'auto' && hasPushSecretsConfigured) {
    console.warn('[cloud-server] 检测到部分推送配置，但缺少 DATA_ENCRYPTION_KEY 或推送通道（华为服务账号 / PUSH_RELAY_URL / ENABLE_PUSH_WEBHOOKS=true），推送模块未自动启用');
  }

  const sseHeartbeatMs = Math.max(5000, Number(env.SSE_HEARTBEAT_MS || 25000) || 25000);

  // 高校教务反馈 DeepSeek 自动化适配流水线（默认对接 DeepSeek V4.1 Flash: deepseek-flash）
  const adaptAiApiKey = String(env.ADAPT_AI_API_KEY || env.DEEPSEEK_API_KEY || '').trim();
  const adaptAiMode = parseMode(env.ENABLE_ADAPT_AI, 'auto');
  const adaptAiEnabled = adaptAiMode === 'on'
    ? Boolean(adaptAiApiKey)
    : (adaptAiMode === 'auto' ? Boolean(adaptAiApiKey) : false);
  const adaptAiBaseUrl = String(env.ADAPT_AI_BASE_URL || env.DEEPSEEK_BASE_URL || 'https://api.deepseek.com/v1').trim()
    || 'https://api.deepseek.com/v1';
  const adaptAiModel = String(env.ADAPT_AI_MODEL || env.DEEPSEEK_MODEL || 'deepseek-flash').trim()
    || 'deepseek-flash';
  const adaptAiAutoAnalyze = parseBool(env.ADAPT_AI_AUTO_ANALYZE, true);
  const rawAutoPublish = String(env.ADAPT_AI_AUTO_PUBLISH || 'all').trim().toLowerCase();
  const adaptAiAutoPublish = (rawAutoPublish === 'all' || rawAutoPublish === 'aliases' || rawAutoPublish === 'off')
    ? rawAutoPublish
    : 'all';
  const adaptAiMinConfidenceRaw = Number(env.ADAPT_AI_MIN_CONFIDENCE ?? 0.72);
  const adaptAiMinConfidence = Number.isFinite(adaptAiMinConfidenceRaw)
    ? Math.max(0.1, Math.min(1, adaptAiMinConfidenceRaw))
    : 0.72;
  const adaptAiMaxRetries = Math.max(0, Math.min(3, Number.parseInt(String(env.ADAPT_AI_MAX_RETRIES ?? '1'), 10) || 0));
  const adaptAiTimeoutMs = Math.max(5000, Math.min(600_000, Number(env.ADAPT_AI_TIMEOUT_MS || 120_000) || 120_000));

  const adaptAi = {
    enabled: adaptAiEnabled,
    apiKey: adaptAiApiKey,
    baseUrl: adaptAiBaseUrl,
    model: adaptAiModel,
    autoAnalyze: adaptAiAutoAnalyze,
    autoPublish: adaptAiAutoPublish,
    minConfidence: adaptAiMinConfidence,
    maxRetries: adaptAiMaxRetries,
    timeoutMs: adaptAiTimeoutMs,
  };

  let sharedEncryptionKey = null;
  if (push && push.encryptionKey) {
    sharedEncryptionKey = push.encryptionKey;
  } else if (rawEncKey.length >= 32) {
    try {
      const buf = Buffer.from(rawEncKey, 'base64');
      if (buf.length === 32) sharedEncryptionKey = buf;
    } catch (_) {}
  }

  const smtpPortRaw = Number.parseInt(String(env.SMTP_PORT || '465'), 10);
  const smtpPort = Number.isInteger(smtpPortRaw) && smtpPortRaw >= 1 && smtpPortRaw <= 65535 ? smtpPortRaw : 465;
  const rawSmtpSecure = String(env.SMTP_SECURE || (smtpPort === 465 ? 'ssl' : (smtpPort === 587 ? 'starttls' : 'none'))).trim().toLowerCase();
  const smtpSecure = (rawSmtpSecure === 'ssl' || rawSmtpSecure === 'tls' || rawSmtpSecure === 'true' || rawSmtpSecure === '1')
    ? 'ssl'
    : (rawSmtpSecure === 'starttls' ? 'starttls' : 'none');
  const smtpHost = String(env.SMTP_HOST || '').trim();
  const smtpTo = String(env.ADAPT_NOTIFY_EMAIL || env.SMTP_TO || '').trim();
  const adaptMail = {
    enabled: parseBool(env.ADAPT_MAIL_ENABLED, Boolean(smtpHost && smtpTo)),
    host: smtpHost,
    port: smtpPort,
    secure: smtpSecure,
    username: String(env.SMTP_USER || '').trim(),
    password: String(env.SMTP_PASS || '').trim(),
    from: String(env.SMTP_FROM || env.SMTP_USER || '').trim(),
    to: smtpTo,
    adminUrl: String(env.ADAPT_ADMIN_URL || 'https://feeback.pigeon-lin.top/').trim(),
    notifyOnPublished: parseBool(env.ADAPT_MAIL_ON_PUBLISHED, true),
    notifyOnManualNeeded: parseBool(env.ADAPT_MAIL_ON_MANUAL, true),
  };

  return {
    port,
    host,
    dataDir,
    dbPath,
    encryptionKey: sharedEncryptionKey,
    tokenHashes,
    allowLegacyTokens,
    adminUsers,
    defaultUser,
    enableSync,
    enablePush,
    enableAdminUi,
    sseHeartbeatMs,
    push,
    adaptAi,
    adaptMail,
  };
}

module.exports = { loadConfig, resolveDbPath, validateServiceAccount, loadHuaweiProfiles };
