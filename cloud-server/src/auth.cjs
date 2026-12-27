'use strict';

const crypto = require('node:crypto');

const MIN_TOKEN_LENGTH = 32;
const USER_ID_RE = /^[A-Za-z0-9._-]{1,64}$/;

/**
 * 解析环境变量中的静态用户 Token 映射（用于旧客户端平滑兼容）：
 * - CLOUD_TOKENS / SYNC_TOKENS: "alice:token1,bob:token2"
 * - CLOUD_TOKEN / SYNC_TOKEN / API_KEY: 单用户 Token
 */
function parseTokens(env = process.env) {
  const byUserAndToken = new Map();
  const entries = [];

  const addEntry = (userId, token) => {
    const cleanUser = String(userId || '').trim().toLowerCase();
    const cleanToken = String(token || '').trim();
    if (!USER_ID_RE.test(cleanUser) || cleanToken.length < MIN_TOKEN_LENGTH) return;
    const dedupeKey = `${cleanUser}\0${cleanToken}`;
    if (byUserAndToken.has(dedupeKey)) return;
    byUserAndToken.set(dedupeKey, true);
    entries.push({
      userId: cleanUser,
      hash: crypto.createHash('sha256').update(cleanToken, 'utf8').digest(),
    });
  };

  for (const multiKey of ['CLOUD_TOKENS', 'SYNC_TOKENS']) {
    const multi = String(env[multiKey] || '').trim();
    if (!multi) continue;
    for (const part of multi.split(',')) {
      const trimmed = part.trim();
      if (!trimmed) continue;
      const sep = trimmed.indexOf(':');
      if (sep > 0) {
        addEntry(trimmed.slice(0, sep), trimmed.slice(sep + 1));
      }
    }
  }

  const defaultUser = String(env.CLOUD_DEFAULT_USER || env.SYNC_DEFAULT_USER || 'default').trim().toLowerCase() || 'default';
  for (const singleKey of ['CLOUD_TOKEN', 'SYNC_TOKEN', 'API_KEY']) {
    const single = String(env[singleKey] || '').trim();
    if (single) {
      addEntry(defaultUser, single);
    }
  }

  return entries;
}

function extractBearerToken(req) {
  const auth = String((req && req.headers && req.headers.authorization) || '');
  if (!auth.startsWith('Bearer ')) return '';
  return auth.slice(7).trim();
}

function getClientIp(req, { trustProxy = /^(1|true|yes)$/i.test(String(process.env.TRUST_PROXY || '').trim()) } = {}) {
  const remote = String((req && req.socket && req.socket.remoteAddress) || '').trim();
  if (!trustProxy) {
    return (remote || 'unknown').slice(0, 64);
  }
  const realIp = String((req && req.headers && req.headers['x-real-ip']) || '').trim();
  const forwarded = String((req && req.headers && req.headers['x-forwarded-for']) || '').split(',')[0].trim();
  return (realIp || forwarded || remote || 'unknown').slice(0, 64);
}

/**
 * 仅校验静态 Token，返回 userId（保留向后兼容）。
 */
function authenticateRequest(req, tokenHashes) {
  const token = extractBearerToken(req);
  if (token.length < MIN_TOKEN_LENGTH) return null;
  const candidate = crypto.createHash('sha256').update(token, 'utf8').digest();
  let matchedUserId = null;
  for (const entry of tokenHashes || []) {
    if (crypto.timingSafeEqual(candidate, entry.hash) && matchedUserId === null) {
      matchedUserId = entry.userId;
    }
  }
  return matchedUserId;
}

/**
 * 双轨统一鉴权：
 * 1. 优先校验 device_sessions 中的设备会话 Token（注册/登录/配对签发）；
 * 2. 若未命中且允许兼容旧静态 Token，则回退校验 .env 静态 Token。
 */
function authenticateContext(req, {
  userStore = null,
  tokenHashes = [],
  adminUsers = new Set(),
  allowLegacyTokens = true,
  now = () => Date.now(),
}) {
  const token = extractBearerToken(req);
  if (token.length < MIN_TOKEN_LENGTH) return null;
  const ip = getClientIp(req);
  const nowMs = now();

  if (userStore) {
    const session = userStore.authenticateSessionToken(token, ip, nowMs);
    if (session) {
      const role = session.role === 'admin' || adminUsers.has(session.userId) ? 'admin' : 'user';
      return {
        ...session,
        role,
        hasPassword: true,
      };
    }
  }

  if (allowLegacyTokens && Array.isArray(tokenHashes) && tokenHashes.length > 0) {
    const legacyUserId = authenticateRequest(req, tokenHashes);
    if (legacyUserId) {
      const existingUser = userStore ? userStore.getUser(legacyUserId) : null;
      if (existingUser && existingUser.status === 'disabled') {
        return null;
      }
      const role =
        (existingUser && existingUser.role === 'admin') || adminUsers.has(legacyUserId)
          ? 'admin'
          : 'user';
      return {
        userId: legacyUserId,
        role,
        displayName: existingUser ? existingUser.displayName : '',
        subtitle: existingUser ? existingUser.subtitle : '',
        avatarUpdatedAt: existingUser ? existingUser.avatarUpdatedAt : 0,
        hasAvatar: Boolean(existingUser && existingUser.avatarUpdatedAt > 0),
        deviceId: null,
        deviceName: '',
        platform: 'legacy',
        osInfo: '',
        appVersion: '',
        createdAt: 0,
        lastSeenAt: nowMs,
        lastIp: ip,
        authType: 'legacy_token',
        tokenHash: '',
        hasPassword: Boolean(existingUser),
      };
    }
  }

  return null;
}

/**
 * 轻量内存滑动窗口限流器（防止登录爆破、配对码猜测与恶意批量注册）。
 */
class RateLimiter {
  constructor(maxHits, windowMs) {
    this.maxHits = maxHits;
    this.windowMs = windowMs;
    this.buckets = new Map();
  }

  prune(key, nowMs) {
    const list = this.buckets.get(key);
    if (!list) return [];
    const cutoff = nowMs - this.windowMs;
    const active = list.filter((ts) => ts > cutoff);
    if (active.length === 0) {
      this.buckets.delete(key);
    } else {
      this.buckets.set(key, active);
    }
    return active;
  }

  isLimited(key, nowMs = Date.now()) {
    return this.prune(key, nowMs).length >= this.maxHits;
  }

  hit(key, nowMs = Date.now()) {
    const active = this.prune(key, nowMs);
    active.push(nowMs);
    this.buckets.set(key, active);
    if (this.buckets.size > 4096) {
      const oldestKey = this.buckets.keys().next().value;
      if (oldestKey) this.buckets.delete(oldestKey);
    }
    return active.length;
  }

  reset(key) {
    this.buckets.delete(key);
  }
}

module.exports = {
  MIN_TOKEN_LENGTH,
  USER_ID_RE,
  parseTokens,
  extractBearerToken,
  getClientIp,
  authenticateRequest,
  authenticateContext,
  RateLimiter,
};
