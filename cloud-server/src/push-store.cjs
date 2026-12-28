'use strict';

const fs = require('node:fs');
const { openDatabase } = require('./db.cjs');
const { encryptText, decryptText } = require('./crypto.cjs');
const { VALID_PUSH_CATEGORIES } = require('./push-dispatcher.cjs');

const SOURCE_KEYS = ['ykt', 'chaoxing', 'pigai', 'electricity', 'water'];
const REMINDER_STATE_KEY_LIMIT = 1024;

function emptySource() {
  return {
    initialized: false,
    knownIds: [],
    lastAttemptAt: 0,
    lastSuccessAt: 0,
    lastError: '',
    itemCount: 0,
    sessionExpired: false,
    sessionExpiryNotifiedAt: 0,
  };
}

function emptyUtility() {
  return {
    electricityAccount: '',
    electricityLowThreshold: 20,
    notifyElectricityLowBalance: true,
    notifyWaterBill: true,
  };
}

function emptyReminders() {
  return {
    notifyOnNewHomework: true,
    notifyDueSoon: true,
    dueSoonMinutes: 60,
    notifyOverdue: true,
    overdueDigestTime: '08:00',
    classReminderMinutes: 15,
  };
}

function emptySchedule() {
  return { schemaVersion: 1, items: [], periods: [] };
}

function emptyLocalState() {
  return { done: [], readAnnouncements: [], starred: [], inMyDay: [] };
}

function emptyReminderState() {
  return { sent: {} };
}

function hydrateSources(sources = {}) {
  const result = {};
  for (const source of SOURCE_KEYS) {
    const value = sources && typeof sources === 'object' ? (sources[source] || {}) : {};
    result[source] = {
      ...emptySource(),
      ...value,
      knownIds: Array.isArray(value.knownIds) ? value.knownIds.filter((id) => typeof id === 'string') : [],
    };
  }
  return result;
}

function hydrateReminderState(value) {
  const result = emptyReminderState();
  if (!value || typeof value !== 'object' || Array.isArray(value) ||
    !value.sent || typeof value.sent !== 'object' || Array.isArray(value.sent)) {
    return result;
  }
  for (const [key, time] of Object.entries(value.sent)) {
    if (typeof key !== 'string' || key.length === 0 || key.length > REMINDER_STATE_KEY_LIMIT) continue;
    if (typeof time !== 'number' || !Number.isFinite(time) || time < 0) continue;
    result.sent[key] = time;
  }
  return result;
}

function hydrateLocalState(value) {
  const result = emptyLocalState();
  if (!value || typeof value !== 'object' || Array.isArray(value)) return result;
  for (const key of Object.keys(result)) {
    if (Array.isArray(value[key])) {
      result[key] = value[key].filter((id) => typeof id === 'string');
    }
  }
  return result;
}

function hydrateSchedule(value) {
  if (!value || typeof value !== 'object' || Array.isArray(value)) return emptySchedule();
  return {
    schemaVersion: Number.isInteger(value.schemaVersion) ? value.schemaVersion : 1,
    items: Array.isArray(value.items) ? value.items : [],
    periods: Array.isArray(value.periods) ? value.periods : [],
  };
}

function buildAad(userId, deviceId) {
  return `${userId}:${deviceId}`;
}

class PushStore {
  /**
   * @param {import('node:sqlite').DatabaseSync | string} dbOrPath
   * @param {Buffer} encryptionKey 32-byte AES-256-GCM key
   */
  constructor(dbOrPath, encryptionKey) {
    if (!Buffer.isBuffer(encryptionKey) || encryptionKey.length !== 32) {
      throw new Error('PushStore 需要 32 字节加密密钥');
    }
    if (typeof dbOrPath === 'string') {
      this.db = openDatabase(dbOrPath);
      this.ownsDb = true;
    } else {
      this.db = dbOrPath;
      this.ownsDb = false;
    }
    this.encryptionKey = encryptionKey;

    this.stmtGet = this.db.prepare(`
      SELECT user_id, device_id, credentials_enc, term, university_id,
             created_at, updated_at, last_poll_at, push_error, token_invalidated_at,
             reminder_state_json, sources_json, push_enabled, push_category
      FROM push_devices
      WHERE user_id = ? AND device_id = ?
    `);
    this.stmtExists = this.db.prepare(
      'SELECT 1 AS found FROM push_devices WHERE user_id = ? AND device_id = ?'
    );
    this.stmtListAllKeys = this.db.prepare(
      'SELECT user_id, device_id FROM push_devices ORDER BY user_id ASC, device_id ASC'
    );
    this.stmtListEnabledKeys = this.db.prepare(
      'SELECT user_id, device_id FROM push_devices WHERE push_enabled = 1 ORDER BY user_id ASC, device_id ASC'
    );
    this.stmtListForUser = this.db.prepare(`
      SELECT user_id, device_id, credentials_enc, term, university_id,
             created_at, updated_at, last_poll_at, push_error, token_invalidated_at,
             reminder_state_json, sources_json, push_enabled, push_category
      FROM push_devices
      WHERE user_id = ?
      ORDER BY push_enabled DESC, updated_at DESC, device_id ASC
    `);
    this.stmtUpsert = this.db.prepare(`
      INSERT INTO push_devices (
        user_id, device_id, credentials_enc, term, university_id,
        created_at, updated_at, last_poll_at, push_error, token_invalidated_at,
        reminder_state_json, sources_json, push_enabled, push_category
      )
      VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
      ON CONFLICT(user_id, device_id) DO UPDATE SET
        credentials_enc = excluded.credentials_enc,
        term = excluded.term,
        university_id = excluded.university_id,
        updated_at = excluded.updated_at,
        last_poll_at = excluded.last_poll_at,
        push_error = excluded.push_error,
        token_invalidated_at = excluded.token_invalidated_at,
        reminder_state_json = excluded.reminder_state_json,
        sources_json = excluded.sources_json,
        push_enabled = excluded.push_enabled,
        push_category = excluded.push_category
    `);
    this.stmtDelete = this.db.prepare(
      'DELETE FROM push_devices WHERE user_id = ? AND device_id = ?'
    );
  }

  close() {
    if (this.ownsDb) {
      this.db.close();
    }
  }

  decodeRow(row) {
    if (!row) return null;
    const userId = String(row.user_id);
    const deviceId = String(row.device_id);
    const decrypted = decryptText(String(row.credentials_enc), this.encryptionKey, buildAad(userId, deviceId));
    const credentials = JSON.parse(decrypted);
    let reminderState = emptyReminderState();
    try {
      reminderState = hydrateReminderState(JSON.parse(row.reminder_state_json));
    } catch (_) {}
    let sources = hydrateSources();
    try {
      sources = hydrateSources(JSON.parse(row.sources_json));
    } catch (_) {}

    const rawCat = typeof row.push_category === 'string' ? row.push_category.trim().toLowerCase() : 'auto';
    return {
      userId,
      id: deviceId,
      pushEnabled: row.push_enabled === undefined ? true : Number(row.push_enabled) !== 0,
      pushCategory: VALID_PUSH_CATEGORIES.has(rawCat) ? rawCat : 'auto',
      pushToken: typeof credentials.pushToken === 'string' ? credentials.pushToken : '',
      pushProfile: typeof credentials.pushProfile === 'string' && credentials.pushProfile ? credentials.pushProfile : 'default',
      enableSseNotifications: credentials.enableSseNotifications !== false,
      channels: Array.isArray(credentials.channels) ? credentials.channels : [],
      sessions: credentials.sessions && typeof credentials.sessions === 'object' ? credentials.sessions : {},
      utility: { ...emptyUtility(), ...(credentials.utility || {}) },
      term: Number(row.term),
      universityId: Number(row.university_id),
      termStartDate: typeof credentials.termStartDate === 'string' ? credentials.termStartDate : '',
      reminders: { ...emptyReminders(), ...(credentials.reminders || {}) },
      todos: Array.isArray(credentials.todos) ? credentials.todos : [],
      schedule: hydrateSchedule(credentials.schedule),
      localState: hydrateLocalState(credentials.localState),
      reminderState,
      createdAt: Number(row.created_at) || 0,
      updatedAt: Number(row.updated_at) || 0,
      snapshotUpdatedAt: Number(credentials.snapshotUpdatedAt) || Number(row.updated_at) || 0,
      lastPollAt: Number(row.last_poll_at) || 0,
      pushError: String(row.push_error || ''),
      tokenInvalidatedAt: Number(row.token_invalidated_at) || 0,
      sources,
    };
  }

  saveDeviceRecord(device) {
    const credentialsEnc = encryptText(
      JSON.stringify({
        pushToken: device.pushToken,
        pushProfile: device.pushProfile || 'default',
        enableSseNotifications: device.enableSseNotifications !== false,
        channels: Array.isArray(device.channels) ? device.channels : [],
        sessions: device.sessions,
        utility: device.utility,
        termStartDate: device.termStartDate,
        reminders: device.reminders,
        todos: device.todos,
        schedule: device.schedule,
        localState: device.localState,
        snapshotUpdatedAt: device.snapshotUpdatedAt || device.updatedAt || 0,
      }),
      this.encryptionKey,
      buildAad(device.userId, device.id)
    );
    const pushEnabledInt = device.pushEnabled === false ? 0 : 1;
    const rawCat = typeof device.pushCategory === 'string' ? device.pushCategory.trim().toLowerCase() : 'auto';
    const pushCategory = VALID_PUSH_CATEGORIES.has(rawCat) ? rawCat : 'auto';
    this.stmtUpsert.run(
      device.userId,
      device.id,
      credentialsEnc,
      device.term,
      device.universityId,
      device.createdAt,
      device.updatedAt,
      device.lastPollAt,
      device.pushError || '',
      device.tokenInvalidatedAt || 0,
      JSON.stringify(device.reminderState || emptyReminderState()),
      JSON.stringify(device.sources || hydrateSources()),
      pushEnabledInt,
      pushCategory
    );
  }

  getDevice(userId, deviceId) {
    const row = this.stmtGet.get(userId, deviceId);
    return row ? this.decodeRow(row) : null;
  }

  listAllDeviceKeys() {
    return this.stmtListAllKeys.all().map((row) => ({
      userId: String(row.user_id),
      deviceId: String(row.device_id),
    }));
  }

  listEnabledDeviceKeys() {
    return this.stmtListEnabledKeys.all().map((row) => ({
      userId: String(row.user_id),
      deviceId: String(row.device_id),
    }));
  }

  upsertDevice(userId, deviceId, input, nowMs = Date.now()) {
    this.db.exec('BEGIN IMMEDIATE');
    try {
      const previous = this.getDevice(userId, deviceId);
      const sessions = { ...input.sessions };
      if (
        (!input.contractVersion || input.contractVersion < 2) &&
        input.utility === undefined &&
        previous &&
        previous.sessions.water &&
        sessions.water === undefined
      ) {
        sessions.water = previous.sessions.water;
      }
      const sources = previous ? hydrateSources(previous.sources) : hydrateSources();
      for (const source of ['ykt', 'chaoxing', 'pigai', 'water']) {
        if (!previous || previous.sessions[source] !== sessions[source]) {
          sources[source].sessionExpired = false;
          sources[source].sessionExpiryNotifiedAt = 0;
        }
      }
      const next = {
        userId,
        id: deviceId,
        pushEnabled: input.pushEnabled !== undefined
          ? Boolean(input.pushEnabled)
          : (previous ? previous.pushEnabled !== false : true),
        pushCategory: input.pushCategory !== undefined
          ? input.pushCategory
          : (previous ? (previous.pushCategory || 'auto') : 'auto'),
        pushToken: input.pushToken,
        pushProfile: input.pushProfile !== undefined
          ? input.pushProfile
          : (previous ? (previous.pushProfile || 'default') : 'default'),
        enableSseNotifications: input.enableSseNotifications !== undefined
          ? Boolean(input.enableSseNotifications)
          : (previous ? previous.enableSseNotifications !== false : true),
        channels: input.channels !== undefined
          ? input.channels
          : (previous && Array.isArray(previous.channels) ? previous.channels : []),
        sessions,
        utility: input.utility !== undefined ? input.utility : (previous ? previous.utility : emptyUtility()),
        term: input.term,
        universityId: input.universityId,
        termStartDate: input.termStartDate !== undefined
          ? input.termStartDate
          : (previous ? previous.termStartDate : ''),
        reminders: input.reminders !== undefined
          ? { ...emptyReminders(), ...input.reminders }
          : (previous ? previous.reminders : emptyReminders()),
        todos: input.todos !== undefined ? input.todos : (previous ? previous.todos : []),
        schedule: input.schedule !== undefined
          ? hydrateSchedule(input.schedule)
          : (previous ? previous.schedule : emptySchedule()),
        localState: input.localState !== undefined
          ? { ...emptyLocalState(), ...input.localState }
          : (previous ? previous.localState : emptyLocalState()),
        reminderState: previous ? previous.reminderState : emptyReminderState(),
        createdAt: previous ? previous.createdAt : nowMs,
        updatedAt: nowMs,
        snapshotUpdatedAt: nowMs,
        lastPollAt: previous ? previous.lastPollAt : 0,
        pushError: previous ? previous.pushError : '',
        tokenInvalidatedAt: previous && previous.pushToken === input.pushToken
          ? (previous.tokenInvalidatedAt || 0)
          : 0,
        sources,
      };
      this.saveDeviceRecord(next);
      this.db.exec('COMMIT');
      return next;
    } catch (err) {
      try { this.db.exec('ROLLBACK'); } catch (_) {}
      throw err;
    }
  }

  updateDevice(userId, deviceId, updater, nowMs = Date.now()) {
    this.db.exec('BEGIN IMMEDIATE');
    try {
      const device = this.getDevice(userId, deviceId);
      if (!device) {
        this.db.exec('COMMIT');
        return false;
      }
      updater(device);
      device.updatedAt = nowMs;
      this.saveDeviceRecord(device);
      this.db.exec('COMMIT');
      return true;
    } catch (err) {
      try { this.db.exec('ROLLBACK'); } catch (_) {}
      throw err;
    }
  }

  updateDeviceSettings(userId, deviceId, patch, nowMs = Date.now()) {
    this.db.exec('BEGIN IMMEDIATE');
    try {
      const device = this.getDevice(userId, deviceId);
      if (!device) {
        this.db.exec('COMMIT');
        return null;
      }
      if (patch.pushEnabled !== undefined) {
        device.pushEnabled = Boolean(patch.pushEnabled);
        if (device.pushEnabled) {
          device.pushError = '';
        }
      }
      if (patch.pushCategory !== undefined) {
        device.pushCategory = patch.pushCategory;
        device.pushError = '';
      }
      if (patch.pushProfile !== undefined) {
        device.pushProfile = patch.pushProfile || 'default';
      }
      if (patch.enableSseNotifications !== undefined) {
        device.enableSseNotifications = Boolean(patch.enableSseNotifications);
      }
      if (patch.channels !== undefined) {
        device.channels = Array.isArray(patch.channels) ? patch.channels : [];
      }
      device.updatedAt = nowMs;
      this.saveDeviceRecord(device);
      this.db.exec('COMMIT');
      return this.summarizeDevice(device);
    } catch (err) {
      try { this.db.exec('ROLLBACK'); } catch (_) {}
      throw err;
    }
  }

  removeDevice(userId, deviceId) {
    const info = this.stmtDelete.run(userId, deviceId);
    return Number(info.changes) > 0;
  }

  removeDevices(userId, deviceIds) {
    if (!Array.isArray(deviceIds) || deviceIds.length === 0) {
      return { removedIds: [], removedCount: 0 };
    }
    const removedIds = [];
    this.db.exec('BEGIN IMMEDIATE');
    try {
      for (const id of deviceIds) {
        if (typeof id !== 'string' || !id) continue;
        const info = this.stmtDelete.run(userId, id);
        if (Number(info.changes) > 0) removedIds.push(id);
      }
      this.db.exec('COMMIT');
      return { removedIds, removedCount: removedIds.length };
    } catch (err) {
      try { this.db.exec('ROLLBACK'); } catch (_) {}
      throw err;
    }
  }

  /**
   * 兼容原 GET /v1/devices/:id 响应格式（绝不返回 Token、Cookie、待办或课表）。
   */
  status(userId, deviceId) {
    const row = this.stmtGet.get(userId, deviceId);
    if (!row) return null;
    let sources = hydrateSources();
    try {
      sources = hydrateSources(JSON.parse(row.sources_json));
    } catch (_) {}
    const rawCat = typeof row.push_category === 'string' ? row.push_category.trim().toLowerCase() : 'auto';
    return {
      id: String(row.device_id),
      pushEnabled: row.push_enabled === undefined ? true : Number(row.push_enabled) !== 0,
      pushCategory: VALID_PUSH_CATEGORIES.has(rawCat) ? rawCat : 'auto',
      updatedAt: Number(row.updated_at) || 0,
      lastPollAt: Number(row.last_poll_at) || 0,
      pushError: String(row.push_error || ''),
      tokenInvalidatedAt: Number(row.token_invalidated_at) || 0,
      sources,
    };
  }

  summarizeDevice(device) {
    const configuredSessions = Object.keys(device.sessions || {}).filter(
      (key) => typeof device.sessions[key] === 'string' && device.sessions[key].length > 0
    );
    const channelSummaries = (Array.isArray(device.channels) ? device.channels : []).map((ch) => {
      let host = '';
      try { host = new URL(ch.url).host; } catch (_) {}
      return {
        type: String(ch.type || 'webhook'),
        name: String(ch.name || ''),
        host,
        enabled: ch.enabled !== false,
      };
    });
    return {
      deviceId: device.id,
      pushEnabled: device.pushEnabled !== false,
      pushCategory: device.pushCategory || 'auto',
      term: device.term,
      universityId: device.universityId,
      termStartDate: device.termStartDate || '',
      createdAt: device.createdAt,
      updatedAt: device.updatedAt,
      snapshotUpdatedAt: device.snapshotUpdatedAt || device.updatedAt || 0,
      lastPollAt: device.lastPollAt,
      pushError: device.pushError,
      tokenInvalidatedAt: device.tokenInvalidatedAt,
      hasPushToken: device.pushToken.length > 0,
      pushProfile: device.pushProfile || 'default',
      enableSseNotifications: device.enableSseNotifications !== false,
      channels: channelSummaries,
      configuredSessions,
      hasElectricityAccount: Boolean(device.utility && device.utility.electricityAccount),
      todoCount: Array.isArray(device.todos) ? device.todos.length : 0,
      scheduleCount: device.schedule && Array.isArray(device.schedule.items) ? device.schedule.items.length : 0,
      reminders: { ...device.reminders },
      sources: device.sources,
    };
  }

  /**
   * 面向 GET /v1/status 和 Web 管理页的脱敏设备列表（仅暴露元数据与健康状态，绝不泄露 Cookie/Token）。
   */
  listSummariesForUser(userId) {
    const rows = this.stmtListForUser.all(userId);
    return rows.map((row) => this.summarizeDevice(this.decodeRow(row)));
  }

  /**
   * 仅供服务端内部聚合（如 /v1/device-brief）读取用户已解密的设备快照，不得直接透传给外部响应。
   */
  listDevicesForUser(userId) {
    const rows = this.stmtListForUser.all(userId);
    return rows.map((row) => this.decodeRow(row));
  }

  /**
   * 自动检测并无痛导入旧版云推送服务端的加密 devices.json。
   * - 用旧 AAD (deviceId) 解密，再以新 AAD ("userId:deviceId") 重新加密存入 SQLite。
   * - 已存在的 (userId, deviceId) 会跳过不覆盖。
   * - 导入成功后将旧文件重命名为 *.migrated.<ts>，保证幂等。
   */
  migrateFromLegacyJson(filePath, targetUserId, nowMs = Date.now()) {
    if (!filePath || !targetUserId) {
      return { migrated: 0, skipped: 0, sourceFile: null };
    }
    const candidates = [filePath, `${filePath}.bak`];
    let loaded = null;
    let sourceFile = null;
    let lastErr = null;

    for (const candidate of candidates) {
      if (!fs.existsSync(candidate)) continue;
      try {
        const raw = fs.readFileSync(candidate, 'utf8');
        const parsed = JSON.parse(raw);
        if (!parsed || parsed.version !== 1 || !parsed.devices || typeof parsed.devices !== 'object' || Array.isArray(parsed.devices)) {
          throw new Error('旧 devices.json 格式无效');
        }
        loaded = parsed;
        sourceFile = candidate;
        break;
      } catch (err) {
        lastErr = err;
      }
    }

    if (!loaded) {
      if (lastErr) {
        throw new Error(`自动迁移旧推送数据失败（${filePath}）：${lastErr.message}`);
      }
      return { migrated: 0, skipped: 0, sourceFile: null };
    }

    let migrated = 0;
    let skipped = 0;

    this.db.exec('BEGIN IMMEDIATE');
    try {
      for (const [deviceId, record] of Object.entries(loaded.devices)) {
        if (!record || typeof record !== 'object') continue;
        if (this.stmtExists.get(targetUserId, deviceId)) {
          skipped += 1;
          continue;
        }
        // 旧版使用 deviceId 作为 AAD
        const credentials = JSON.parse(decryptText(record.credentials, this.encryptionKey, deviceId));
        const device = {
          userId: targetUserId,
          id: deviceId,
          pushToken: typeof credentials.pushToken === 'string' ? credentials.pushToken : '',
          sessions: credentials.sessions && typeof credentials.sessions === 'object' ? credentials.sessions : {},
          utility: { ...emptyUtility(), ...(credentials.utility || {}) },
          term: Number(record.term) || 202601,
          universityId: Number(record.universityId) || 1,
          termStartDate: typeof credentials.termStartDate === 'string' ? credentials.termStartDate : '',
          reminders: { ...emptyReminders(), ...(credentials.reminders || {}) },
          todos: Array.isArray(credentials.todos) ? credentials.todos : [],
          schedule: hydrateSchedule(credentials.schedule),
          localState: hydrateLocalState(credentials.localState),
          reminderState: hydrateReminderState(record.reminderState),
          createdAt: Number(record.createdAt) || nowMs,
          updatedAt: Number(record.updatedAt) || nowMs,
          snapshotUpdatedAt: Number(record.updatedAt) || nowMs,
          lastPollAt: Number(record.lastPollAt) || 0,
          pushError: String(record.pushError || ''),
          tokenInvalidatedAt: Number(record.tokenInvalidatedAt) || 0,
          sources: hydrateSources(record.sources),
        };
        this.saveDeviceRecord(device);
        migrated += 1;
      }
      this.db.exec('COMMIT');
    } catch (err) {
      try { this.db.exec('ROLLBACK'); } catch (_) {}
      throw err;
    }

    const suffix = `.migrated.${nowMs}`;
    for (const candidate of candidates) {
      if (fs.existsSync(candidate)) {
        try {
          fs.renameSync(candidate, `${candidate}${suffix}`);
        } catch (err) {
          console.warn(`[cloud-server] 无法重命名已迁移文件 ${candidate}：${err.message}`);
        }
      }
    }

    return { migrated, skipped, sourceFile };
  }
}

module.exports = {
  PushStore,
  SOURCE_KEYS,
  emptySource,
  emptyUtility,
  emptyReminders,
  emptySchedule,
  emptyLocalState,
  emptyReminderState,
  hydrateSources,
  hydrateSchedule,
  hydrateLocalState,
  hydrateReminderState,
  buildAad,
};
