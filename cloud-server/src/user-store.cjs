'use strict';

const crypto = require('node:crypto');
const { openDatabase } = require('./db.cjs');
const {
  DEVICE_ID_RE,
  PLATFORM_LABELS,
  normalizePlatform,
  generateDeviceId,
  cleanText,
} = require('./device.cjs');

const USERNAME_RE = /^[a-z0-9._-]{2,32}$/;
const MAX_PENDING_USERS = 100;
const LAST_SEEN_TOUCH_INTERVAL_MS = 60_000;
const REGISTRATION_TICKET_TTL_MS = 7 * 24 * 60 * 60 * 1000; // 7 天内可等待审批并自动领取令牌
const PAIR_CODE_TTL_MS = 5 * 60 * 1000; // 一次性设备配对码有效期 5 分钟
const MAX_ACTIVE_PAIR_CODES_PER_USER = 10;
const MAX_AVATAR_BYTES = 256 * 1024; // 头像最大 256 KB

function sniffImageMime(buf) {
  if (!Buffer.isBuffer(buf) || buf.length < 12) return '';
  // PNG: 89 50 4E 47 0D 0A 1A 0A
  if (
    buf[0] === 0x89 && buf[1] === 0x50 && buf[2] === 0x4e && buf[3] === 0x47 &&
    buf[4] === 0x0d && buf[5] === 0x0a && buf[6] === 0x1a && buf[7] === 0x0a
  ) {
    return 'image/png';
  }
  // JPEG: FF D8 FF
  if (buf[0] === 0xff && buf[1] === 0xd8 && buf[2] === 0xff) {
    return 'image/jpeg';
  }
  // WebP: RIFF....WEBP
  if (
    buf[0] === 0x52 && buf[1] === 0x49 && buf[2] === 0x46 && buf[3] === 0x46 &&
    buf[8] === 0x57 && buf[9] === 0x45 && buf[10] === 0x42 && buf[11] === 0x50
  ) {
    return 'image/webp';
  }
  return '';
}

const SCRYPT_N = 16384;
const SCRYPT_R = 8;
const SCRYPT_P = 1;
const SCRYPT_KEYLEN = 64;

function httpError(statusCode, message, extra = null) {
  const err = Object.assign(new Error(message), { statusCode });
  if (extra && typeof extra === 'object') {
    err.extra = extra;
  }
  return err;
}

function normalizeUsername(raw) {
  const clean = String(raw || '').trim().toLowerCase();
  if (!USERNAME_RE.test(clean)) {
    throw httpError(400, '用户名仅支持 2–32 位字母、数字、点、下划线或连字符');
  }
  return clean;
}

function validatePassword(raw) {
  if (typeof raw !== 'string' || raw.length < 8 || raw.length > 128) {
    throw httpError(400, '密码长度需在 8–128 个字符之间');
  }
  return raw;
}

function hashPassword(password) {
  const salt = crypto.randomBytes(16);
  const dk = crypto.scryptSync(password, salt, SCRYPT_KEYLEN, {
    N: SCRYPT_N,
    r: SCRYPT_R,
    p: SCRYPT_P,
    maxmem: 64 * 1024 * 1024,
  });
  return `scrypt$${SCRYPT_N}$${SCRYPT_R}$${SCRYPT_P}$${salt.toString('base64')}$${dk.toString('base64')}`;
}

// 预计算的伪哈希，用于用户名不存在时执行同等开销的 scrypt 校验，消除用户名时序枚举差异。
const DUMMY_PASSWORD_HASH = hashPassword('utodo-timing-equalizer-placeholder-secret');

function verifyPassword(password, storedHash) {
  if (typeof password !== 'string' || typeof storedHash !== 'string') return false;
  const parts = storedHash.split('$');
  if (parts.length !== 6 || parts[0] !== 'scrypt') return false;
  const N = Number(parts[1]);
  const r = Number(parts[2]);
  const p = Number(parts[3]);
  if (!Number.isInteger(N) || !Number.isInteger(r) || !Number.isInteger(p) || N < 1024) return false;
  const salt = Buffer.from(parts[4], 'base64');
  const expected = Buffer.from(parts[5], 'base64');
  if (salt.length < 8 || expected.length < 16) return false;
  const derived = crypto.scryptSync(password, salt, expected.length, {
    N,
    r,
    p,
    maxmem: 64 * 1024 * 1024,
  });
  return crypto.timingSafeEqual(derived, expected);
}

function sha256Hex(token) {
  return crypto.createHash('sha256').update(String(token), 'utf8').digest('hex');
}

function generateDeviceToken() {
  return `utd_${crypto.randomBytes(32).toString('hex')}`;
}

function generateRegistrationTicket() {
  return `reg_${crypto.randomBytes(32).toString('hex')}`;
}

function generatePairCode() {
  return `utp_${crypto.randomBytes(24).toString('hex')}`;
}

function normalizeDeviceInput(input = {}) {
  const src = input && typeof input === 'object' ? input : {};
  const platform = normalizePlatform(src.platform) || 'unknown';
  const rawDeviceId = String(src.deviceId || '').trim();
  let deviceId = rawDeviceId;
  let deviceIdGenerated = Boolean(src.deviceIdGenerated);
  if (rawDeviceId) {
    if (!DEVICE_ID_RE.test(rawDeviceId)) {
      throw httpError(400, 'deviceId 格式无效（仅支持 1–128 位字母、数字、._-）');
    }
  } else {
    deviceId = generateDeviceId(platform);
    deviceIdGenerated = true;
  }
  const osInfo = cleanText(src.osInfo, 64);
  const appVersion = cleanText(src.appVersion, 32);
  const userAgent = cleanText(src.userAgent, 256);
  const deviceName = cleanText(src.deviceName, 64) || PLATFORM_LABELS[platform] || deviceId;

  return {
    deviceId,
    deviceIdGenerated,
    deviceName,
    platform,
    osInfo,
    appVersion,
    userAgent,
  };
}

class UserStore {
  /**
   * @param {import('node:sqlite').DatabaseSync | string} dbOrPath
   * @param {{ reservedUserIds?: Iterable<string>, adminUserIds?: Iterable<string> }} [options]
   */
  constructor(dbOrPath, options = {}) {
    if (typeof dbOrPath === 'string') {
      this.db = openDatabase(dbOrPath);
      this.ownsDb = true;
    } else {
      this.db = dbOrPath;
      this.ownsDb = false;
    }
    this.reservedUserIds = new Set(
      Array.from(options.reservedUserIds || []).map((u) => String(u).trim().toLowerCase()).filter(Boolean)
    );
    this.adminUserIds = new Set(
      Array.from(options.adminUserIds || []).map((u) => String(u).trim().toLowerCase()).filter(Boolean)
    );

    this.stmtGetUser = this.db.prepare(
      'SELECT user_id, password_hash, role, status, display_name, subtitle, avatar_updated_at, note, created_at, updated_at, approved_at, approved_by FROM users WHERE user_id = ?'
    );
    this.stmtCountUsers = this.db.prepare('SELECT COUNT(*) AS cnt FROM users');
    this.stmtCountPending = this.db.prepare("SELECT COUNT(*) AS cnt FROM users WHERE status = 'pending'");
    this.stmtListUsers = this.db.prepare(`
      SELECT u.user_id, u.role, u.status, u.display_name, u.note, u.created_at, u.updated_at, u.approved_at, u.approved_by,
             COALESCE(c.current_rev, 0) AS server_rev,
             (SELECT COUNT(*) FROM device_sessions s WHERE s.user_id = u.user_id AND s.revoked_at = 0 AND s.platform != 'web') AS active_session_count,
             (SELECT COUNT(*) FROM push_devices p WHERE p.user_id = u.user_id) AS push_device_count
      FROM users u
      LEFT JOIN user_cursors c ON c.user_id = u.user_id
      ORDER BY CASE u.status WHEN 'pending' THEN 0 WHEN 'active' THEN 1 ELSE 2 END, u.created_at DESC
    `);
    this.stmtLatestPendingTicketByUser = this.db.prepare(`
      SELECT device_id, device_name, platform, os_info, app_version, created_ip, created_at
      FROM registration_tickets
      WHERE user_id = ? AND consumed_at = 0
      ORDER BY created_at DESC
      LIMIT 1
    `);
    this.stmtInsertUser = this.db.prepare(`
      INSERT INTO users (user_id, password_hash, role, status, display_name, note, created_at, updated_at, approved_at, approved_by)
      VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
    `);
    this.stmtUpdatePassword = this.db.prepare(
      'UPDATE users SET password_hash = ?, updated_at = ? WHERE user_id = ?'
    );
    this.stmtUpdateRole = this.db.prepare(
      'UPDATE users SET role = ?, updated_at = ? WHERE user_id = ?'
    );
    this.stmtUpdateStatus = this.db.prepare(
      'UPDATE users SET status = ?, updated_at = ?, approved_at = ?, approved_by = ? WHERE user_id = ?'
    );
    this.stmtDeletePairCodesForUser = this.db.prepare('DELETE FROM device_pair_codes WHERE user_id = ?');
    this.stmtDeleteRegTicketsForUser = this.db.prepare('DELETE FROM registration_tickets WHERE user_id = ?');
    this.stmtDeleteSessionsForUser = this.db.prepare('DELETE FROM device_sessions WHERE user_id = ?');
    this.stmtDeleteSyncRecordsForUser = this.db.prepare('DELETE FROM sync_records WHERE user_id = ?');
    this.stmtDeleteUserCursor = this.db.prepare('DELETE FROM user_cursors WHERE user_id = ?');
    this.stmtDeletePushDevicesForUser = this.db.prepare('DELETE FROM push_devices WHERE user_id = ?');
    this.stmtUpdateProfile = this.db.prepare(
      'UPDATE users SET display_name = ?, subtitle = ?, updated_at = ? WHERE user_id = ?'
    );
    this.stmtUpdateAvatarTimestamp = this.db.prepare(
      'UPDATE users SET avatar_updated_at = ?, updated_at = ? WHERE user_id = ?'
    );
    this.stmtUpsertAvatar = this.db.prepare(`
      INSERT INTO user_avatars (user_id, mime_type, data, size_bytes, etag, updated_at)
      VALUES (?, ?, ?, ?, ?, ?)
      ON CONFLICT(user_id) DO UPDATE SET
        mime_type = excluded.mime_type,
        data = excluded.data,
        size_bytes = excluded.size_bytes,
        etag = excluded.etag,
        updated_at = excluded.updated_at
    `);
    this.stmtGetAvatar = this.db.prepare(
      'SELECT user_id, mime_type, data, size_bytes, etag, updated_at FROM user_avatars WHERE user_id = ?'
    );
    this.stmtDeleteAvatar = this.db.prepare('DELETE FROM user_avatars WHERE user_id = ?');
    this.stmtDeleteUser = this.db.prepare('DELETE FROM users WHERE user_id = ?');

    this.stmtRevokeUserDevice = this.db.prepare(
      'UPDATE device_sessions SET revoked_at = ? WHERE user_id = ? AND device_id = ? AND revoked_at = 0'
    );
    this.stmtRevokeAllForUser = this.db.prepare(
      'UPDATE device_sessions SET revoked_at = ? WHERE user_id = ? AND revoked_at = 0'
    );
    this.stmtListOtherActiveDeviceIds = this.db.prepare(
      'SELECT device_id FROM device_sessions WHERE user_id = ? AND revoked_at = 0 AND token_hash != ?'
    );
    this.stmtRevokeOtherSessions = this.db.prepare(
      'UPDATE device_sessions SET revoked_at = ? WHERE user_id = ? AND revoked_at = 0 AND token_hash != ?'
    );
    this.stmtRevokeByTokenHash = this.db.prepare(
      'UPDATE device_sessions SET revoked_at = ? WHERE token_hash = ? AND revoked_at = 0'
    );
    this.stmtInsertSession = this.db.prepare(`
      INSERT INTO device_sessions (
        token_hash, user_id, device_id, device_name, platform, os_info, app_version, user_agent,
        created_at, last_seen_at, last_ip, revoked_at
      )
      VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, 0)
    `);
    this.stmtFindActiveSession = this.db.prepare(`
      SELECT s.token_hash, s.user_id, s.device_id, s.device_name, s.platform, s.os_info, s.app_version,
             s.created_at, s.last_seen_at, s.last_ip,
             u.role, u.status, u.display_name, u.subtitle, u.avatar_updated_at
      FROM device_sessions s
      JOIN users u ON u.user_id = s.user_id
      WHERE s.token_hash = ? AND s.revoked_at = 0
    `);
    this.stmtGetActiveSessionByDevice = this.db.prepare(`
      SELECT token_hash, user_id, device_id, device_name, platform, os_info, app_version, created_at, last_seen_at, last_ip
      FROM device_sessions
      WHERE user_id = ? AND device_id = ? AND revoked_at = 0
    `);
    this.stmtUpdateSessionMeta = this.db.prepare(`
      UPDATE device_sessions
      SET device_name = ?, os_info = ?, app_version = ?
      WHERE user_id = ? AND device_id = ? AND revoked_at = 0
    `);
    this.stmtTouchSession = this.db.prepare(
      'UPDATE device_sessions SET last_seen_at = ?, last_ip = ? WHERE token_hash = ? AND revoked_at = 0'
    );
    this.stmtListActiveSessions = this.db.prepare(`
      SELECT token_hash, user_id, device_id, device_name, platform, os_info, app_version, created_at, last_seen_at, last_ip
      FROM device_sessions
      WHERE user_id = ? AND revoked_at = 0
      ORDER BY last_seen_at DESC, device_id ASC
    `);
    this.stmtListClientSessions = this.db.prepare(`
      SELECT token_hash, user_id, device_id, device_name, platform, os_info, app_version, created_at, last_seen_at, last_ip
      FROM device_sessions
      WHERE user_id = ? AND revoked_at = 0 AND platform != 'web'
      ORDER BY last_seen_at DESC, device_id ASC
    `);
    this.stmtListWebLoginRecords = this.db.prepare(`
      SELECT token_hash, user_id, device_id, device_name, platform, os_info, app_version, created_at, last_seen_at, last_ip, revoked_at
      FROM device_sessions
      WHERE user_id = ? AND platform = 'web'
      ORDER BY last_seen_at DESC, created_at DESC
      LIMIT 20
    `);

    // 注册待审批票据
    this.stmtInsertRegTicket = this.db.prepare(`
      INSERT INTO registration_tickets (
        ticket_hash, user_id, device_id, device_name, platform, os_info, app_version, user_agent,
        created_ip, created_at, expires_at, consumed_at, revoked_reason
      )
      VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, 0, '')
    `);
    this.stmtGetRegTicket = this.db.prepare(`
      SELECT ticket_hash, user_id, device_id, device_name, platform, os_info, app_version, user_agent,
             created_ip, created_at, expires_at, consumed_at, revoked_reason
      FROM registration_tickets
      WHERE ticket_hash = ?
    `);
    this.stmtConsumeRegTicket = this.db.prepare(`
      UPDATE registration_tickets
      SET consumed_at = ?, revoked_reason = ?
      WHERE ticket_hash = ? AND consumed_at = 0
    `);
    this.stmtRevokeRegTicketsForUser = this.db.prepare(`
      UPDATE registration_tickets
      SET consumed_at = ?, revoked_reason = ?
      WHERE user_id = ? AND consumed_at = 0
    `);
    this.stmtRevokeRegTicketsForUserDevice = this.db.prepare(`
      UPDATE registration_tickets
      SET consumed_at = ?, revoked_reason = ?
      WHERE user_id = ? AND device_id = ? AND consumed_at = 0
    `);

    // 一次性设备配对码
    this.stmtPrunePairCodes = this.db.prepare(`
      DELETE FROM device_pair_codes
      WHERE user_id = ? AND (consumed_at > 0 OR expires_at <= ?)
    `);
    this.stmtCountActivePairCodes = this.db.prepare(`
      SELECT COUNT(*) AS cnt FROM device_pair_codes
      WHERE user_id = ? AND consumed_at = 0 AND expires_at > ?
    `);
    this.stmtInsertPairCode = this.db.prepare(`
      INSERT INTO device_pair_codes (code_hash, user_id, created_by_device_id, created_at, expires_at, consumed_at, consumed_by_device_id)
      VALUES (?, ?, ?, ?, ?, 0, '')
    `);
    this.stmtGetPairCode = this.db.prepare(`
      SELECT code_hash, user_id, created_by_device_id, created_at, expires_at, consumed_at, consumed_by_device_id
      FROM device_pair_codes
      WHERE code_hash = ?
    `);
    this.stmtConsumePairCode = this.db.prepare(`
      UPDATE device_pair_codes
      SET consumed_at = ?, consumed_by_device_id = ?
      WHERE code_hash = ? AND consumed_at = 0
    `);
  }

  close() {
    if (this.ownsDb) this.db.close();
  }

  hasAnyUsers() {
    const row = this.stmtCountUsers.get();
    return Boolean(row && Number(row.cnt) > 0);
  }

  getUser(userId) {
    const row = this.stmtGetUser.get(String(userId || '').trim().toLowerCase());
    if (!row) return null;
    return {
      userId: String(row.user_id),
      passwordHash: String(row.password_hash),
      role: String(row.role),
      status: String(row.status),
      displayName: String(row.display_name || ''),
      subtitle: String(row.subtitle || ''),
      avatarUpdatedAt: Number(row.avatar_updated_at) || 0,
      hasAvatar: (Number(row.avatar_updated_at) || 0) > 0,
      note: String(row.note || ''),
      createdAt: Number(row.created_at) || 0,
      updatedAt: Number(row.updated_at) || 0,
      approvedAt: Number(row.approved_at) || 0,
      approvedBy: String(row.approved_by || ''),
    };
  }

  /**
   * 在已有事务内签发独立设备会话 Token（同 userId+deviceId 旧会话自动吊销轮换）。
   */
  _issueDeviceSessionInTx(user, device, ip, nowMs) {
    const cleanIp = cleanText(ip, 64);
    const rawToken = generateDeviceToken();
    const tokenHash = sha256Hex(rawToken);

    this.stmtRevokeUserDevice.run(nowMs, user.userId, device.deviceId);
    this.stmtInsertSession.run(
      tokenHash,
      user.userId,
      device.deviceId,
      device.deviceName,
      device.platform,
      device.osInfo,
      device.appVersion,
      device.userAgent,
      nowMs,
      nowMs,
      cleanIp
    );

    const deviceInfo = {
      deviceId: device.deviceId,
      deviceIdGenerated: Boolean(device.deviceIdGenerated),
      deviceName: device.deviceName,
      platform: device.platform,
      osInfo: device.osInfo,
      appVersion: device.appVersion,
    };

    return {
      token: rawToken,
      userId: user.userId,
      role: user.role,
      displayName: user.displayName || '',
      subtitle: user.subtitle || '',
      avatarUpdatedAt: Number(user.avatarUpdatedAt) || 0,
      hasAvatar: (Number(user.avatarUpdatedAt) || 0) > 0,
      deviceId: deviceInfo.deviceId,
      deviceIdGenerated: deviceInfo.deviceIdGenerated,
      deviceName: deviceInfo.deviceName,
      platform: deviceInfo.platform,
      osInfo: deviceInfo.osInfo,
      appVersion: deviceInfo.appVersion,
      device: deviceInfo,
    };
  }

  /**
   * 公开注册入口（管理员审批模式）：
   * - 识别并记录当前设备（未传 deviceId 时由服务端生成）；
   * - 若属于 .env 预占静态用户（如 lin）且尚未认领，禁止匿名抢注；
   * - 若无任何静态预占用户且数据库尚无任何用户，首位注册者自动激活为 admin 并当场下发设备 Token；
   * - 其余一律进入 pending 状态，同时签发绑定当前设备的一次性 registrationTicket，
   *   管理员批准后当前设备可凭票据直接领取正式设备 Token（无需二次输密码）。
   */
  register({ username, password, displayName = '', note = '', device = null, ip = '' }, nowMs = Date.now()) {
    const userId = normalizeUsername(username);
    validatePassword(password);
    const cleanDisplayName = cleanText(displayName, 40);
    const cleanNote = cleanText(note, 120);
    const cleanIp = cleanText(ip, 64);
    const resolvedDevice = normalizeDeviceInput(device || {});

    this.db.exec('BEGIN IMMEDIATE');
    try {
      if (this.stmtGetUser.get(userId)) {
        throw httpError(409, '该用户名已被注册');
      }
      if (this.reservedUserIds.has(userId)) {
        throw httpError(409, '该用户名已被既有服务账号保留，请使用原令牌登录控制台设置密码');
      }

      const existingCount = Number(this.stmtCountUsers.get().cnt) || 0;
      const bootstrapFirstAdmin = existingCount === 0 && this.reservedUserIds.size === 0;

      if (!bootstrapFirstAdmin) {
        const pendingCount = Number(this.stmtCountPending.get().cnt) || 0;
        if (pendingCount >= MAX_PENDING_USERS) {
          throw httpError(429, '待审批注册申请已达上限，请联系管理员处理');
        }
      }

      const role = bootstrapFirstAdmin || this.adminUserIds.has(userId) ? 'admin' : 'user';
      const status = bootstrapFirstAdmin ? 'active' : 'pending';
      const passwordHash = hashPassword(password);

      this.stmtInsertUser.run(
        userId,
        passwordHash,
        role,
        status,
        cleanDisplayName,
        cleanNote,
        nowMs,
        nowMs,
        status === 'active' ? nowMs : 0,
        status === 'active' ? 'system' : ''
      );

      let session = null;
      let registrationTicket = '';
      let ticketExpiresAt = 0;

      if (status === 'active') {
        session = this._issueDeviceSessionInTx(
          { userId, role, displayName: cleanDisplayName },
          resolvedDevice,
          cleanIp,
          nowMs
        );
      } else {
        registrationTicket = generateRegistrationTicket();
        ticketExpiresAt = nowMs + REGISTRATION_TICKET_TTL_MS;
        this.stmtInsertRegTicket.run(
          sha256Hex(registrationTicket),
          userId,
          resolvedDevice.deviceId,
          resolvedDevice.deviceName,
          resolvedDevice.platform,
          resolvedDevice.osInfo,
          resolvedDevice.appVersion,
          resolvedDevice.userAgent,
          cleanIp,
          nowMs,
          ticketExpiresAt
        );
      }

      this.db.exec('COMMIT');

      const deviceSummary = {
        deviceId: resolvedDevice.deviceId,
        deviceIdGenerated: resolvedDevice.deviceIdGenerated,
        deviceName: resolvedDevice.deviceName,
        platform: resolvedDevice.platform,
        osInfo: resolvedDevice.osInfo,
        appVersion: resolvedDevice.appVersion,
      };

      if (session) {
        return {
          ...session,
          status: 'active',
          createdAt: nowMs,
        };
      }

      return {
        userId,
        role,
        status: 'pending',
        displayName: cleanDisplayName,
        createdAt: nowMs,
        registrationTicket,
        ticketExpiresAt,
        deviceId: deviceSummary.deviceId,
        deviceIdGenerated: deviceSummary.deviceIdGenerated,
        deviceName: deviceSummary.deviceName,
        platform: deviceSummary.platform,
        osInfo: deviceSummary.osInfo,
        appVersion: deviceSummary.appVersion,
        device: deviceSummary,
      };
    } catch (err) {
      try { this.db.exec('ROLLBACK'); } catch (_) {}
      throw err;
    }
  }

  /**
   * 凭注册时下发的一次性票据查询审批进度；若管理员已批准，原子消费票据并签发该设备专属 Token。
   */
  claimRegistrationTicket({ ticket, deviceOverride = {}, ip = '' }, nowMs = Date.now()) {
    const rawTicket = String(ticket || '').trim();
    if (rawTicket.length < 32) {
      throw httpError(400, 'registrationTicket 缺失或格式无效');
    }
    const ticketHash = sha256Hex(rawTicket);
    const row = this.stmtGetRegTicket.get(ticketHash);
    if (!row) {
      throw httpError(404, '注册票据无效或不存在', { status: 'invalid' });
    }
    if (String(row.revoked_reason) === 'rejected') {
      throw httpError(403, '注册申请已被管理员拒绝', { status: 'rejected' });
    }
    if (Number(row.consumed_at) > 0) {
      throw httpError(410, '该注册票据已使用，请直接使用账号密码登录', { status: 'consumed' });
    }
    if (Number(row.expires_at) <= nowMs) {
      throw httpError(410, '注册票据已过期，请使用账号密码登录或重新注册', { status: 'expired' });
    }

    const user = this.getUser(String(row.user_id));
    if (!user) {
      throw httpError(403, '注册申请已被管理员拒绝', { status: 'rejected' });
    }

    const baseDevice = {
      deviceId: String(row.device_id),
      deviceIdGenerated: false,
      deviceName: cleanText(deviceOverride.deviceName, 64) || String(row.device_name || row.device_id),
      platform: normalizePlatform(deviceOverride.platform) || String(row.platform || 'unknown'),
      osInfo: cleanText(deviceOverride.osInfo, 64) || String(row.os_info || ''),
      appVersion: cleanText(deviceOverride.appVersion, 32) || String(row.app_version || ''),
      userAgent: cleanText(deviceOverride.userAgent, 256) || String(row.user_agent || ''),
    };

    if (user.status === 'pending') {
      return {
        status: 'pending',
        userId: user.userId,
        ticketExpiresAt: Number(row.expires_at) || 0,
        deviceId: baseDevice.deviceId,
        deviceName: baseDevice.deviceName,
        platform: baseDevice.platform,
        osInfo: baseDevice.osInfo,
        appVersion: baseDevice.appVersion,
        device: {
          deviceId: baseDevice.deviceId,
          deviceIdGenerated: false,
          deviceName: baseDevice.deviceName,
          platform: baseDevice.platform,
          osInfo: baseDevice.osInfo,
          appVersion: baseDevice.appVersion,
        },
      };
    }

    if (user.status !== 'active') {
      throw httpError(403, '该账号已被停用，请联系管理员', { status: 'disabled' });
    }

    this.db.exec('BEGIN IMMEDIATE');
    try {
      const updated = this.stmtConsumeRegTicket.run(nowMs, 'claimed', ticketHash);
      if (Number(updated.changes) === 0) {
        throw httpError(410, '该注册票据已使用，请直接使用账号密码登录', { status: 'consumed' });
      }
      const session = this._issueDeviceSessionInTx(user, baseDevice, ip || String(row.created_ip || ''), nowMs);
      this.db.exec('COMMIT');
      return {
        ...session,
        status: 'active',
      };
    } catch (err) {
      try { this.db.exec('ROLLBACK'); } catch (_) {}
      throw err;
    }
  }

  /**
   * 既有静态 Token 用户首次认领同名账号并设置密码（安全接管历史同步与推送数据）。
   */
  claimPasswordForLegacyUser(userId, newPassword, displayName = '', nowMs = Date.now()) {
    const cleanUserId = normalizeUsername(userId);
    validatePassword(newPassword);
    const cleanDisplayName = cleanText(displayName, 40);

    this.db.exec('BEGIN IMMEDIATE');
    try {
      const existing = this.getUser(cleanUserId);
      if (existing) {
        throw httpError(409, '该账号已设置过密码，请使用修改密码功能');
      }
      // 仅 ADMIN_USERS 名单中的用户可获得 admin 角色，绝不因 reservedUserIds 赋予普通静态令牌用户管理员权限。
      const role = this.adminUserIds.has(cleanUserId) ? 'admin' : 'user';
      const passwordHash = hashPassword(newPassword);
      this.stmtInsertUser.run(
        cleanUserId,
        passwordHash,
        role,
        'active',
        cleanDisplayName,
        '由静态令牌认领升级',
        nowMs,
        nowMs,
        nowMs,
        'self-claim'
      );
      this.db.exec('COMMIT');
      return { userId: cleanUserId, role, status: 'active' };
    } catch (err) {
      try { this.db.exec('ROLLBACK'); } catch (_) {}
      throw err;
    }
  }

  changePassword(userId, currentPassword, newPassword, optionsOrNowMs = {}, maybeNowMs = undefined) {
    let options = {};
    let nowMs = Date.now();
    if (typeof optionsOrNowMs === 'number') {
      nowMs = optionsOrNowMs;
    } else if (optionsOrNowMs && typeof optionsOrNowMs === 'object') {
      options = optionsOrNowMs;
      if (typeof maybeNowMs === 'number') nowMs = maybeNowMs;
    }

    const cleanUserId = normalizeUsername(userId);
    validatePassword(newPassword);
    const user = this.getUser(cleanUserId);
    if (!user) {
      throw httpError(404, '账号不存在');
    }
    if (!verifyPassword(currentPassword, user.passwordHash)) {
      throw httpError(401, '当前密码错误');
    }

    const nextHash = hashPassword(newPassword);
    const revokeOtherSessions = Boolean(options.revokeOtherSessions);
    const keepTokenHash = String(options.keepTokenHash || '');
    let revokedDeviceIds = [];

    this.db.exec('BEGIN IMMEDIATE');
    try {
      this.stmtUpdatePassword.run(nextHash, nowMs, cleanUserId);
      if (revokeOtherSessions) {
        if (keepTokenHash) {
          revokedDeviceIds = this.stmtListOtherActiveDeviceIds
            .all(cleanUserId, keepTokenHash)
            .map((r) => String(r.device_id));
          this.stmtRevokeOtherSessions.run(nowMs, cleanUserId, keepTokenHash);
        } else {
          revokedDeviceIds = this.stmtListActiveSessions
            .all(cleanUserId)
            .map((r) => String(r.device_id));
          this.stmtRevokeAllForUser.run(nowMs, cleanUserId);
        }
      }
      this.db.exec('COMMIT');
    } catch (err) {
      try { this.db.exec('ROLLBACK'); } catch (_) {}
      throw err;
    }

    return { ok: true, revokedDeviceIds };
  }

  /**
   * 账号密码登录并识别当前设备，签发独立设备会话 Token（若未提供 deviceId 则自动生成）。
   */
  login({
    username,
    password,
    device = null,
    deviceId = '',
    deviceName = '',
    platform = 'unknown',
    osInfo = '',
    appVersion = '',
    userAgent = '',
    ip = '',
  }, nowMs = Date.now()) {
    const userId = String(username || '').trim().toLowerCase();
    if (!USERNAME_RE.test(userId) || typeof password !== 'string' || password.length === 0) {
      throw httpError(401, '用户名或密码错误');
    }
    const resolvedDevice = normalizeDeviceInput(
      device || { deviceId, deviceName, platform, osInfo, appVersion, userAgent }
    );

    const user = this.getUser(userId);
    const passwordOk = user
      ? verifyPassword(password, user.passwordHash)
      : (verifyPassword(password, DUMMY_PASSWORD_HASH), false);
    if (!user || !passwordOk) {
      throw httpError(401, '用户名或密码错误');
    }
    if (user.status === 'pending') {
      throw httpError(403, '该账号正在等待管理员审批，批准后即可登录');
    }
    if (user.status !== 'active') {
      throw httpError(403, '该账号已被停用，请联系管理员');
    }

    this.db.exec('BEGIN IMMEDIATE');
    try {
      this.stmtRevokeRegTicketsForUserDevice.run(nowMs, 'logged_in', userId, resolvedDevice.deviceId);
      const session = this._issueDeviceSessionInTx(user, resolvedDevice, ip, nowMs);
      this.db.exec('COMMIT');
      return session;
    } catch (err) {
      try { this.db.exec('ROLLBACK'); } catch (_) {}
      throw err;
    }
  }

  /**
   * 生成一次性新设备配对码（5 分钟有效），供其他设备兑换独立设备 Token，避免共享当前设备 Token。
   */
  createPairCode(userId, createdByDeviceId = '', nowMs = Date.now()) {
    const cleanUserId = normalizeUsername(userId);
    const user = this.getUser(cleanUserId);
    if (!user) {
      throw httpError(409, '请先为当前账号设置登录密码，再生成一次性新设备配对码');
    }
    if (user.status !== 'active') {
      throw httpError(403, '当前账号状态不可生成设备配对码');
    }

    const rawCode = generatePairCode();
    const expiresAt = nowMs + PAIR_CODE_TTL_MS;

    this.db.exec('BEGIN IMMEDIATE');
    try {
      this.stmtPrunePairCodes.run(cleanUserId, nowMs);
      const activeCount = Number(this.stmtCountActivePairCodes.get(cleanUserId, nowMs).cnt) || 0;
      if (activeCount >= MAX_ACTIVE_PAIR_CODES_PER_USER) {
        throw httpError(429, '当前未使用的设备配对码过多，请稍后再试');
      }
      this.stmtInsertPairCode.run(
        sha256Hex(rawCode),
        cleanUserId,
        cleanText(createdByDeviceId, 128),
        nowMs,
        expiresAt
      );
      this.db.exec('COMMIT');
    } catch (err) {
      try { this.db.exec('ROLLBACK'); } catch (_) {}
      throw err;
    }

    return {
      pairCode: rawCode,
      expiresAt,
      expiresInSeconds: Math.round(PAIR_CODE_TTL_MS / 1000),
    };
  }

  /**
   * 新设备使用一次性配对码 + 本机设备信息兑换一枚独立设备 Token。
   */
  exchangePairCode({ pairCode, device = null, ip = '' }, nowMs = Date.now()) {
    const rawCode = String(pairCode || '').trim();
    if (rawCode.length < 16) {
      throw httpError(400, 'pairCode 缺失或格式无效');
    }
    const resolvedDevice = normalizeDeviceInput(device || {});
    const codeHash = sha256Hex(rawCode);

    this.db.exec('BEGIN IMMEDIATE');
    try {
      const row = this.stmtGetPairCode.get(codeHash);
      if (!row) {
        throw httpError(401, '设备配对码无效');
      }
      if (Number(row.consumed_at) > 0) {
        throw httpError(410, '设备配对码已被使用，请重新生成');
      }
      if (Number(row.expires_at) <= nowMs) {
        throw httpError(410, '设备配对码已过期，请重新生成');
      }

      const user = this.getUser(String(row.user_id));
      if (!user || user.status !== 'active') {
        throw httpError(403, '关联账号不可用，无法完成配对');
      }

      const updated = this.stmtConsumePairCode.run(nowMs, resolvedDevice.deviceId, codeHash);
      if (Number(updated.changes) === 0) {
        throw httpError(410, '设备配对码已被使用，请重新生成');
      }

      const session = this._issueDeviceSessionInTx(user, resolvedDevice, ip, nowMs);
      this.db.exec('COMMIT');
      return session;
    } catch (err) {
      try { this.db.exec('ROLLBACK'); } catch (_) {}
      throw err;
    }
  }

  /**
   * 更新设备名称、系统信息或应用版本。
   */
  updateDeviceMetadata(userId, deviceId, { deviceName, osInfo, appVersion } = {}) {
    const cleanUserId = String(userId || '').trim().toLowerCase();
    const cleanDeviceId = String(deviceId || '').trim();
    const existing = this.stmtGetActiveSessionByDevice.get(cleanUserId, cleanDeviceId);
    if (!existing) {
      throw httpError(404, '目标设备会话不存在或已下线');
    }

    const nextName = deviceName !== undefined
      ? (cleanText(deviceName, 64) || String(existing.device_name || cleanDeviceId))
      : String(existing.device_name || cleanDeviceId);
    const nextOsInfo = osInfo !== undefined
      ? cleanText(osInfo, 64)
      : String(existing.os_info || '');
    const nextAppVersion = appVersion !== undefined
      ? cleanText(appVersion, 32)
      : String(existing.app_version || '');

    this.stmtUpdateSessionMeta.run(nextName, nextOsInfo, nextAppVersion, cleanUserId, cleanDeviceId);
    return {
      deviceId: cleanDeviceId,
      deviceName: nextName,
      platform: String(existing.platform || 'unknown'),
      osInfo: nextOsInfo,
      appVersion: nextAppVersion,
      createdAt: Number(existing.created_at) || 0,
      lastSeenAt: Number(existing.last_seen_at) || 0,
      lastIp: String(existing.last_ip || ''),
    };
  }

  /**
   * 通过设备会话 Bearer Token 鉴权，并按节流周期更新 last_seen_at。
   */
  authenticateSessionToken(rawToken, ip = '', nowMs = Date.now()) {
    if (typeof rawToken !== 'string' || rawToken.length < 32) return null;
    const hash = sha256Hex(rawToken);
    const row = this.stmtFindActiveSession.get(hash);
    if (!row) return null;
    if (String(row.status) !== 'active') return null;

    const lastSeenAt = Number(row.last_seen_at) || 0;
    const cleanIp = cleanText(ip, 64);
    let effectiveLastSeen = lastSeenAt;
    let effectiveIp = String(row.last_ip || '');
    if (nowMs - lastSeenAt >= LAST_SEEN_TOUCH_INTERVAL_MS) {
      try {
        this.stmtTouchSession.run(nowMs, cleanIp, hash);
        effectiveLastSeen = nowMs;
        effectiveIp = cleanIp;
      } catch (_) {}
    }

    return {
      userId: String(row.user_id),
      role: String(row.role),
      displayName: String(row.display_name || ''),
      subtitle: String(row.subtitle || ''),
      avatarUpdatedAt: Number(row.avatar_updated_at) || 0,
      hasAvatar: (Number(row.avatar_updated_at) || 0) > 0,
      deviceId: String(row.device_id),
      deviceName: String(row.device_name || ''),
      platform: String(row.platform || 'unknown'),
      osInfo: String(row.os_info || ''),
      appVersion: String(row.app_version || ''),
      createdAt: Number(row.created_at) || 0,
      lastSeenAt: effectiveLastSeen,
      lastIp: effectiveIp,
      authType: 'session',
      tokenHash: hash,
    };
  }

  getProfile(userId) {
    const cleanUserId = String(userId || '').trim().toLowerCase();
    const user = this.getUser(cleanUserId);
    if (!user) {
      return {
        userId: cleanUserId,
        role: 'user',
        displayName: '',
        subtitle: '',
        hasAvatar: false,
        avatarUpdatedAt: 0,
      };
    }
    return {
      userId: user.userId,
      role: user.role,
      displayName: user.displayName,
      subtitle: user.subtitle,
      hasAvatar: user.avatarUpdatedAt > 0,
      avatarUpdatedAt: user.avatarUpdatedAt,
    };
  }

  updateProfile(userId, { displayName, subtitle } = {}, nowMs = Date.now()) {
    const cleanUserId = normalizeUsername(userId);
    const user = this.getUser(cleanUserId);
    if (!user) {
      throw httpError(409, '请先为当前账号设置密码或使用账号密码登录后再编辑云端个人资料');
    }
    const nextDisplayName = displayName !== undefined ? cleanText(displayName, 40) : user.displayName;
    const nextSubtitle = subtitle !== undefined ? cleanText(subtitle, 80) : user.subtitle;
    this.stmtUpdateProfile.run(nextDisplayName, nextSubtitle, nowMs, cleanUserId);
    return {
      userId: cleanUserId,
      role: user.role,
      displayName: nextDisplayName,
      subtitle: nextSubtitle,
      hasAvatar: user.avatarUpdatedAt > 0,
      avatarUpdatedAt: user.avatarUpdatedAt,
    };
  }

  setAvatar(userId, imageBuffer, nowMs = Date.now()) {
    const cleanUserId = normalizeUsername(userId);
    const user = this.getUser(cleanUserId);
    if (!user) {
      throw httpError(409, '请先为当前账号设置密码或使用账号密码登录后再上传云端头像');
    }
    if (!Buffer.isBuffer(imageBuffer) || imageBuffer.length === 0) {
      throw httpError(400, '头像图片内容为空');
    }
    if (imageBuffer.length > MAX_AVATAR_BYTES) {
      throw httpError(413, `头像文件过大（最大允许 ${Math.round(MAX_AVATAR_BYTES / 1024)} KB）`);
    }
    const mimeType = sniffImageMime(imageBuffer);
    if (!mimeType) {
      throw httpError(400, '仅支持 PNG、JPEG 或 WebP 格式的头像图片');
    }
    const etag = `"${crypto.createHash('sha256').update(imageBuffer).digest('hex').slice(0, 24)}"`;

    this.db.exec('BEGIN IMMEDIATE');
    try {
      this.stmtUpsertAvatar.run(cleanUserId, mimeType, imageBuffer, imageBuffer.length, etag, nowMs);
      this.stmtUpdateAvatarTimestamp.run(nowMs, nowMs, cleanUserId);
      this.db.exec('COMMIT');
    } catch (err) {
      try { this.db.exec('ROLLBACK'); } catch (_) {}
      throw err;
    }

    return {
      userId: cleanUserId,
      hasAvatar: true,
      mimeType,
      sizeBytes: imageBuffer.length,
      etag,
      avatarUpdatedAt: nowMs,
    };
  }

  getAvatar(userId) {
    const cleanUserId = String(userId || '').trim().toLowerCase();
    const row = this.stmtGetAvatar.get(cleanUserId);
    if (!row || !row.data) return null;
    return {
      userId: String(row.user_id),
      mimeType: String(row.mime_type),
      data: Buffer.from(row.data),
      sizeBytes: Number(row.size_bytes) || 0,
      etag: String(row.etag || ''),
      updatedAt: Number(row.updated_at) || 0,
    };
  }

  deleteAvatar(userId, nowMs = Date.now()) {
    const cleanUserId = normalizeUsername(userId);
    const user = this.getUser(cleanUserId);
    if (!user) {
      throw httpError(409, '请先为当前账号设置密码或使用账号密码后再操作云端头像');
    }
    this.db.exec('BEGIN IMMEDIATE');
    try {
      this.stmtDeleteAvatar.run(cleanUserId);
      this.stmtUpdateAvatarTimestamp.run(0, nowMs, cleanUserId);
      this.db.exec('COMMIT');
    } catch (err) {
      try { this.db.exec('ROLLBACK'); } catch (_) {}
      throw err;
    }
    return {
      userId: cleanUserId,
      hasAvatar: false,
      avatarUpdatedAt: 0,
    };
  }

  revokeSessionByTokenHash(tokenHash, nowMs = Date.now()) {
    const info = this.stmtRevokeByTokenHash.run(nowMs, tokenHash);
    return Number(info.changes) > 0;
  }

  revokeDevice(userId, deviceId, nowMs = Date.now()) {
    const info = this.stmtRevokeUserDevice.run(nowMs, userId, deviceId);
    return Number(info.changes) > 0;
  }

  listActiveSessions(userId, currentTokenHash = '', options = {}) {
    const stmt = options && options.includeWeb ? this.stmtListActiveSessions : this.stmtListClientSessions;
    return stmt.all(userId).map((row) => ({
      deviceId: String(row.device_id),
      deviceName: String(row.device_name || row.device_id),
      platform: String(row.platform || 'unknown'),
      osInfo: String(row.os_info || ''),
      appVersion: String(row.app_version || ''),
      createdAt: Number(row.created_at) || 0,
      lastSeenAt: Number(row.last_seen_at) || 0,
      lastIp: String(row.last_ip || ''),
      isCurrent: Boolean(currentTokenHash && String(row.token_hash) === currentTokenHash),
    }));
  }

  /**
   * 浏览器控制台登录记录（仅作审计记录展示，不计入客户端设备管理）。
   */
  listWebLoginRecords(userId, currentTokenHash = '') {
    return this.stmtListWebLoginRecords.all(userId).map((row) => ({
      deviceId: String(row.device_id),
      deviceName: String(row.device_name || '浏览器控制台'),
      osInfo: String(row.os_info || ''),
      createdAt: Number(row.created_at) || 0,
      lastSeenAt: Number(row.last_seen_at) || 0,
      lastIp: String(row.last_ip || ''),
      active: Number(row.revoked_at) === 0,
      revokedAt: Number(row.revoked_at) || 0,
      isCurrent: Boolean(currentTokenHash && String(row.token_hash) === currentTokenHash),
    }));
  }

  listAllUsers() {
    return this.stmtListUsers.all().map((row) => {
      const userId = String(row.user_id);
      const status = String(row.status);
      let pendingDevice = null;
      if (status === 'pending') {
        const ticketRow = this.stmtLatestPendingTicketByUser.get(userId);
        if (ticketRow) {
          pendingDevice = {
            deviceId: String(ticketRow.device_id),
            deviceName: String(ticketRow.device_name || ticketRow.device_id),
            platform: String(ticketRow.platform || 'unknown'),
            osInfo: String(ticketRow.os_info || ''),
            appVersion: String(ticketRow.app_version || ''),
            ip: String(ticketRow.created_ip || ''),
          };
        }
      }
      return {
        userId,
        role: String(row.role),
        status,
        displayName: String(row.display_name || ''),
        note: String(row.note || ''),
        createdAt: Number(row.created_at) || 0,
        updatedAt: Number(row.updated_at) || 0,
        approvedAt: Number(row.approved_at) || 0,
        approvedBy: String(row.approved_by || ''),
        serverRev: Number(row.server_rev) || 0,
        activeSessionCount: Number(row.active_session_count) || 0,
        pushDeviceCount: Number(row.push_device_count) || 0,
        pendingDevice,
      };
    });
  }

  approveUser(targetUserId, adminUserId, nowMs = Date.now()) {
    const cleanTarget = String(targetUserId || '').trim().toLowerCase();
    const user = this.getUser(cleanTarget);
    if (!user) throw httpError(404, '用户不存在');
    if (user.status !== 'pending') {
      throw httpError(409, `用户当前状态为 ${user.status}，无需审批`);
    }
    this.stmtUpdateStatus.run('active', nowMs, nowMs, String(adminUserId || 'admin'), cleanTarget);
    return { userId: cleanTarget, status: 'active' };
  }

  rejectPendingUser(targetUserId, nowMs = Date.now()) {
    const cleanTarget = String(targetUserId || '').trim().toLowerCase();
    const user = this.getUser(cleanTarget);
    if (!user) throw httpError(404, '用户不存在');
    if (user.status !== 'pending') {
      throw httpError(409, '仅可拒绝待审批状态的注册申请');
    }
    this.db.exec('BEGIN IMMEDIATE');
    try {
      this.stmtRevokeRegTicketsForUser.run(nowMs, 'rejected', cleanTarget);
      this.stmtDeleteUser.run(cleanTarget);
      this.db.exec('COMMIT');
    } catch (err) {
      try { this.db.exec('ROLLBACK'); } catch (_) {}
      throw err;
    }
    return { userId: cleanTarget, rejected: true };
  }

  setUserStatus(targetUserId, status, adminUserId, nowMs = Date.now()) {
    const cleanTarget = String(targetUserId || '').trim().toLowerCase();
    if (!['active', 'disabled'].includes(status)) {
      throw httpError(400, 'status 仅支持 active 或 disabled');
    }
    if (cleanTarget === String(adminUserId || '').trim().toLowerCase() && status === 'disabled') {
      throw httpError(400, '不能停用当前登录的管理员账号');
    }
    const user = this.getUser(cleanTarget);
    if (!user) throw httpError(404, '用户不存在');

    this.db.exec('BEGIN IMMEDIATE');
    try {
      const approvedAt = status === 'active' ? (user.approvedAt || nowMs) : user.approvedAt;
      const approvedBy = status === 'active' ? (user.approvedBy || String(adminUserId || 'admin')) : user.approvedBy;
      this.stmtUpdateStatus.run(status, nowMs, approvedAt, approvedBy, cleanTarget);
      if (status === 'disabled') {
        this.stmtRevokeAllForUser.run(nowMs, cleanTarget);
      }
      this.db.exec('COMMIT');
    } catch (err) {
      try { this.db.exec('ROLLBACK'); } catch (_) {}
      throw err;
    }
    return { userId: cleanTarget, status };
  }

  /**
   * 管理员直接创建已激活账号（跳过待审批队列）。
   */
  adminCreateUser({ username, password, role = 'user', displayName = '', note = '' }, adminUserId, nowMs = Date.now()) {
    const userId = normalizeUsername(username);
    validatePassword(password);
    const cleanRole = role === 'admin' ? 'admin' : 'user';
    const cleanDisplayName = cleanText(displayName, 40) || userId;
    const cleanNote = cleanText(note, 120);

    this.db.exec('BEGIN IMMEDIATE');
    try {
      if (this.stmtGetUser.get(userId)) {
        throw httpError(409, '该用户名已存在');
      }
      const passwordHash = hashPassword(password);
      this.stmtInsertUser.run(
        userId,
        passwordHash,
        cleanRole,
        'active',
        cleanDisplayName,
        cleanNote,
        nowMs,
        nowMs,
        nowMs,
        String(adminUserId || 'admin')
      );
      this.db.exec('COMMIT');
    } catch (err) {
      try { this.db.exec('ROLLBACK'); } catch (_) {}
      throw err;
    }

    return {
      userId,
      role: cleanRole,
      status: 'active',
      displayName: cleanDisplayName,
      note: cleanNote,
      createdAt: nowMs,
    };
  }

  /**
   * 管理员重置指定用户密码，默认同时吊销该用户所有活跃设备会话。
   */
  adminResetPassword(targetUserId, newPassword, { revokeSessions = true } = {}, nowMs = Date.now()) {
    const cleanTarget = String(targetUserId || '').trim().toLowerCase();
    validatePassword(newPassword);
    const user = this.getUser(cleanTarget);
    if (!user) throw httpError(404, '用户不存在');

    const nextHash = hashPassword(newPassword);
    let revokedCount = 0;

    this.db.exec('BEGIN IMMEDIATE');
    try {
      this.stmtUpdatePassword.run(nextHash, nowMs, cleanTarget);
      if (revokeSessions) {
        const info = this.stmtRevokeAllForUser.run(nowMs, cleanTarget);
        revokedCount = Number(info.changes) || 0;
      }
      this.db.exec('COMMIT');
    } catch (err) {
      try { this.db.exec('ROLLBACK'); } catch (_) {}
      throw err;
    }

    return { userId: cleanTarget, revokedCount };
  }

  /**
   * 管理员调整指定用户角色（禁止降级当前操作管理员自身）。
   */
  adminSetUserRole(targetUserId, role, adminUserId, nowMs = Date.now()) {
    const cleanTarget = String(targetUserId || '').trim().toLowerCase();
    if (!['admin', 'user'].includes(role)) {
      throw httpError(400, 'role 仅支持 admin 或 user');
    }
    if (cleanTarget === String(adminUserId || '').trim().toLowerCase() && role !== 'admin') {
      throw httpError(400, '不能取消当前登录管理员自身的管理员权限');
    }
    const user = this.getUser(cleanTarget);
    if (!user) throw httpError(404, '用户不存在');
    this.stmtUpdateRole.run(role, nowMs, cleanTarget);
    return { userId: cleanTarget, role };
  }

  /**
   * 管理员强制下线指定用户的全部设备会话。
   */
  adminRevokeAllSessions(targetUserId, nowMs = Date.now()) {
    const cleanTarget = String(targetUserId || '').trim().toLowerCase();
    const user = this.getUser(cleanTarget);
    if (!user) throw httpError(404, '用户不存在');
    const info = this.stmtRevokeAllForUser.run(nowMs, cleanTarget);
    return { userId: cleanTarget, revokedCount: Number(info.changes) || 0 };
  }

  /**
   * 管理员删除用户（禁止删除当前管理员自身）；默认彻底清除会话/票据/配对码/头像及云同步/推送/收件箱数据，
   * 防止同名新注册用户继承前任用户的同步记录与加密凭证。
   */
  adminDeleteUser(targetUserId, adminUserId, { purgeData = true } = {}) {
    const cleanTarget = String(targetUserId || '').trim().toLowerCase();
    if (cleanTarget === String(adminUserId || '').trim().toLowerCase()) {
      throw httpError(400, '不能删除当前登录的管理员账号');
    }
    const user = this.getUser(cleanTarget);
    if (!user) throw httpError(404, '用户不存在');

    this.db.exec('BEGIN IMMEDIATE');
    try {
      this.stmtDeleteSessionsForUser.run(cleanTarget);
      this.stmtDeleteRegTicketsForUser.run(cleanTarget);
      this.stmtDeletePairCodesForUser.run(cleanTarget);
      this.stmtDeleteAvatar.run(cleanTarget);
      if (purgeData) {
        this.stmtDeleteSyncRecordsForUser.run(cleanTarget);
        this.stmtDeleteUserCursor.run(cleanTarget);
        this.stmtDeletePushDevicesForUser.run(cleanTarget);
        try {
          this.db.prepare('DELETE FROM notification_inbox WHERE user_id = ?').run(cleanTarget);
        } catch (_) {
          // 独立单测库未初始化 notification_inbox 表时忽略
        }
      }
      this.stmtDeleteUser.run(cleanTarget);
      this.db.exec('COMMIT');
    } catch (err) {
      try { this.db.exec('ROLLBACK'); } catch (_) {}
      throw err;
    }

    return { userId: cleanTarget, deleted: true, purgedData: Boolean(purgeData) };
  }

  deleteSelfAccount(userId, currentPassword, { requirePassword = true } = {}) {
    const cleanTarget = String(userId || '').trim().toLowerCase();
    const user = this.getUser(cleanTarget);
    if (!user) throw httpError(404, '账号不存在');
    if (requirePassword && user.passwordHash) {
      const ok = typeof currentPassword === 'string' && currentPassword.length > 0 &&
        verifyPassword(currentPassword, user.passwordHash);
      if (!ok) {
        throw httpError(401, '当前密码错误');
      }
    }
    if (user.role === 'admin') {
      const otherUsersRow = this.db.prepare('SELECT COUNT(*) AS cnt FROM users WHERE user_id != ?').get(cleanTarget);
      const otherActiveAdminsRow = this.db.prepare(
        "SELECT COUNT(*) AS cnt FROM users WHERE user_id != ? AND role = 'admin' AND status = 'active'"
      ).get(cleanTarget);
      const otherUsers = Number(otherUsersRow?.cnt || 0);
      const otherActiveAdmins = Number(otherActiveAdminsRow?.cnt || 0);
      if (otherUsers > 0 && otherActiveAdmins === 0) {
        throw httpError(400, '当前是唯一活跃管理员且存在其他用户，请先指定其他管理员后再注销');
      }
    }

    this.db.exec('BEGIN IMMEDIATE');
    try {
      this.stmtDeleteSessionsForUser.run(cleanTarget);
      this.stmtDeleteRegTicketsForUser.run(cleanTarget);
      this.stmtDeletePairCodesForUser.run(cleanTarget);
      this.stmtDeleteAvatar.run(cleanTarget);
      this.stmtDeleteSyncRecordsForUser.run(cleanTarget);
      this.stmtDeleteUserCursor.run(cleanTarget);
      this.stmtDeletePushDevicesForUser.run(cleanTarget);
      try {
        this.db.prepare('DELETE FROM notification_inbox WHERE user_id = ?').run(cleanTarget);
      } catch (_) {
        // 独立单测库未初始化 notification_inbox 表时忽略
      }
      this.stmtDeleteUser.run(cleanTarget);
      this.db.exec('COMMIT');
    } catch (err) {
      try { this.db.exec('ROLLBACK'); } catch (_) {}
      throw err;
    }

    return { userId: cleanTarget, deleted: true, purgedData: true };
  }
}

module.exports = {
  UserStore,
  hashPassword,
  verifyPassword,
  normalizeUsername,
  MAX_PENDING_USERS,
  REGISTRATION_TICKET_TTL_MS,
  PAIR_CODE_TTL_MS,
  MAX_AVATAR_BYTES,
  sniffImageMime,
};
