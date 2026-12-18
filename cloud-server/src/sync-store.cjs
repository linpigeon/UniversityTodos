'use strict';

const { openDatabase } = require('./db.cjs');

const MAX_FUTURE_SKEW_MS = 5 * 60 * 1000;
const VALID_KINDS = new Set(['manual_todo', 'local_flag', 'schedule', 'overview_cards']);
const ID_RE = /^[A-Za-z0-9:._-]{1,160}$/;

class SyncStore {
  /**
   * @param {import('node:sqlite').DatabaseSync | string} dbOrPath
   */
  constructor(dbOrPath) {
    if (typeof dbOrPath === 'string') {
      this.db = openDatabase(dbOrPath);
      this.ownsDb = true;
    } else {
      this.db = dbOrPath;
      this.ownsDb = false;
    }

    this.stmtGetCursor = this.db.prepare(
      'SELECT current_rev, updated_at_ms FROM user_cursors WHERE user_id = ?'
    );
    this.stmtUpsertCursor = this.db.prepare(`
      INSERT INTO user_cursors (user_id, current_rev, updated_at_ms)
      VALUES (?, ?, ?)
      ON CONFLICT(user_id) DO UPDATE SET
        current_rev = excluded.current_rev,
        updated_at_ms = excluded.updated_at_ms
    `);
    this.stmtGetRecord = this.db.prepare(`
      SELECT kind, record_id, rev, updated_at_ms, updated_by, deleted, payload_json
      FROM sync_records
      WHERE user_id = ? AND kind = ? AND record_id = ?
    `);
    this.stmtUpsertRecord = this.db.prepare(`
      INSERT INTO sync_records (user_id, kind, record_id, rev, updated_at_ms, updated_by, deleted, payload_json)
      VALUES (?, ?, ?, ?, ?, ?, ?, ?)
      ON CONFLICT(user_id, kind, record_id) DO UPDATE SET
        rev = excluded.rev,
        updated_at_ms = excluded.updated_at_ms,
        updated_by = excluded.updated_by,
        deleted = excluded.deleted,
        payload_json = excluded.payload_json
    `);
    this.stmtPullSince = this.db.prepare(`
      SELECT kind, record_id, rev, updated_at_ms, updated_by, deleted, payload_json
      FROM sync_records
      WHERE user_id = ? AND rev > ?
      ORDER BY rev ASC
    `);
    this.stmtCountByKind = this.db.prepare(`
      SELECT kind, COUNT(*) AS active_count
      FROM sync_records
      WHERE user_id = ? AND deleted = 0
      GROUP BY kind
    `);
    this.stmtSelectOverlay = this.db.prepare(`
      SELECT kind, record_id, updated_at_ms, deleted, payload_json
      FROM sync_records
      WHERE user_id = ? AND kind IN ('manual_todo', 'local_flag', 'schedule')
    `);
  }

  close() {
    if (this.ownsDb) {
      this.db.close();
    }
  }

  getServerRev(userId) {
    const row = this.stmtGetCursor.get(userId);
    return row ? Number(row.current_rev) : 0;
  }

  getUserSummary(userId) {
    const cursorRow = this.stmtGetCursor.get(userId);
    const counts = {
      manual_todo: 0,
      local_flag: 0,
      schedule: 0,
      overview_cards: 0,
    };
    for (const row of this.stmtCountByKind.all(userId)) {
      if (Object.prototype.hasOwnProperty.call(counts, row.kind)) {
        counts[row.kind] = Number(row.active_count) || 0;
      }
    }
    return {
      serverRev: cursorRow ? Number(cursorRow.current_rev) : 0,
      updatedAtMs: cursorRow ? Number(cursorRow.updated_at_ms) : 0,
      countsByKind: counts,
    };
  }

  /**
   * 为推送提醒模块生成该用户云同步数据的只读投影，避免跨端勾选已完成或修改待办后仍误推送。
   */
  getSyncOverlayForUser(userId) {
    const doneFlags = new Map();
    const manualTodos = new Map();
    let schedule = null;

    const rows = this.stmtSelectOverlay.all(userId);
    for (const row of rows) {
      const kind = String(row.kind);
      const recordId = String(row.record_id);
      const updatedAtMs = Number(row.updated_at_ms) || 0;
      const deleted = Number(row.deleted) === 1;
      let payload = null;
      if (row.payload_json !== null && row.payload_json !== undefined) {
        try {
          payload = JSON.parse(row.payload_json);
        } catch (_) {
          payload = null;
        }
      }

      if (kind === 'local_flag' && recordId.startsWith('done:') && !deleted && payload && typeof payload.enabled === 'boolean') {
        const targetId = recordId.slice(5);
        if (targetId) {
          doneFlags.set(targetId, { enabled: payload.enabled, updatedAtMs });
        }
      } else if (kind === 'manual_todo') {
        manualTodos.set(recordId, { deleted, updatedAtMs, payload });
      } else if (kind === 'schedule' && recordId === 'periods-bundle' && !deleted && payload && typeof payload === 'object') {
        schedule = {
          updatedAtMs,
          termStartDate: typeof payload.termStartDate === 'string' ? payload.termStartDate : '',
          periods: Array.isArray(payload.periods) ? payload.periods : [],
        };
      }
    }

    return { doneFlags, manualTodos, schedule };
  }

  sync(userId, deviceId, cursorRev, incomingChanges, nowMs = Date.now()) {
    const safeCursor = Number.isInteger(cursorRev) && cursorRev >= 0 ? cursorRev : 0;
    const changes = Array.isArray(incomingChanges) ? incomingChanges : [];

    this.db.exec('BEGIN IMMEDIATE');
    try {
      let currentRev = this.getServerRev(userId);
      const acks = [];
      const acceptedKeys = new Set();
      const conflictWinners = new Map();

      for (const raw of changes) {
        const normalized = validateChange(raw, nowMs);
        const key = `${normalized.kind}\0${normalized.id}`;
        const existing = this.stmtGetRecord.get(userId, normalized.kind, normalized.id);

        if (!existing) {
          currentRev += 1;
          this.stmtUpsertRecord.run(
            userId,
            normalized.kind,
            normalized.id,
            currentRev,
            normalized.updatedAtMs,
            deviceId,
            normalized.deleted ? 1 : 0,
            normalized.payloadJson
          );
          acceptedKeys.add(key);
          acks.push({ kind: normalized.kind, id: normalized.id, rev: currentRev, accepted: true });
          continue;
        }

        const existingRev = Number(existing.rev);
        const existingUpdatedAt = Number(existing.updated_at_ms);
        const existingUpdatedBy = String(existing.updated_by || '');

        let incomingWins = false;
        if (normalized.baseRev >= existingRev) {
          incomingWins = true;
        } else if (normalized.updatedAtMs > existingUpdatedAt) {
          incomingWins = true;
        } else if (normalized.updatedAtMs === existingUpdatedAt && deviceId >= existingUpdatedBy) {
          incomingWins = true;
        }

        if (incomingWins) {
          const sameDeleted = (existing.deleted === 1) === normalized.deleted;
          const samePayload = (existing.payload_json ?? null) === normalized.payloadJson;
          if (sameDeleted && samePayload && normalized.updatedAtMs <= existingUpdatedAt) {
            acceptedKeys.add(key);
            acks.push({ kind: normalized.kind, id: normalized.id, rev: existingRev, accepted: true });
          } else {
            currentRev += 1;
            this.stmtUpsertRecord.run(
              userId,
              normalized.kind,
              normalized.id,
              currentRev,
              normalized.updatedAtMs,
              deviceId,
              normalized.deleted ? 1 : 0,
              normalized.payloadJson
            );
            acceptedKeys.add(key);
            acks.push({ kind: normalized.kind, id: normalized.id, rev: currentRev, accepted: true });
          }
        } else {
          conflictWinners.set(key, rowToWire(existing));
          acks.push({ kind: normalized.kind, id: normalized.id, rev: existingRev, accepted: false });
        }
      }

      if (currentRev > 0) {
        this.stmtUpsertCursor.run(userId, currentRev, nowMs);
      }

      const pulledRows = this.stmtPullSince.all(userId, safeCursor);
      const outMap = new Map();
      for (const row of pulledRows) {
        const key = `${row.kind}\0${row.record_id}`;
        if (acceptedKeys.has(key)) continue;
        outMap.set(key, rowToWire(row));
      }
      for (const [key, winner] of conflictWinners.entries()) {
        outMap.set(key, winner);
      }

      const outChanges = Array.from(outMap.values()).sort((a, b) => a.rev - b.rev);
      this.db.exec('COMMIT');

      return {
        protocol: 1,
        serverRev: currentRev,
        serverTimeMs: nowMs,
        changes: outChanges,
        acks,
      };
    } catch (err) {
      try { this.db.exec('ROLLBACK'); } catch (_) {}
      throw err;
    }
  }
}

function rowToWire(row) {
  let payload = null;
  if (row.payload_json !== null && row.payload_json !== undefined) {
    try {
      payload = JSON.parse(row.payload_json);
    } catch (_) {
      payload = null;
    }
  }
  return {
    kind: String(row.kind),
    id: String(row.record_id),
    rev: Number(row.rev),
    updatedAtMs: Number(row.updated_at_ms),
    updatedBy: String(row.updated_by || ''),
    deleted: Number(row.deleted) === 1,
    payload,
  };
}

function validateChange(raw, nowMs) {
  if (!raw || typeof raw !== 'object' || Array.isArray(raw)) {
    throw createBadRequest('change must be an object');
  }
  const kind = typeof raw.kind === 'string' ? raw.kind.trim() : '';
  if (!VALID_KINDS.has(kind)) {
    throw createBadRequest(`unsupported record kind: ${kind}`);
  }
  const id = typeof raw.id === 'string' ? raw.id.trim() : '';
  if (!ID_RE.test(id)) {
    throw createBadRequest(`invalid record id: ${id}`);
  }
  const baseRev = Number.isInteger(raw.baseRev) && raw.baseRev >= 0 ? raw.baseRev : 0;
  let updatedAtMs = Number(raw.updatedAtMs);
  if (!Number.isFinite(updatedAtMs) || updatedAtMs < 0) {
    updatedAtMs = nowMs;
  }
  updatedAtMs = Math.min(Math.trunc(updatedAtMs), nowMs + MAX_FUTURE_SKEW_MS);
  const deleted = raw.deleted === true;

  let payloadJson = null;
  if (!deleted) {
    if (kind === 'manual_todo') {
      payloadJson = JSON.stringify(validateManualTodoPayload(raw.payload));
    } else if (kind === 'local_flag') {
      if (!/^(done|read|star|myday):.+/.test(id)) {
        throw createBadRequest(`invalid local_flag id: ${id}`);
      }
      if (!raw.payload || typeof raw.payload !== 'object' || typeof raw.payload.enabled !== 'boolean') {
        throw createBadRequest('local_flag payload must include boolean enabled');
      }
      payloadJson = JSON.stringify({ enabled: raw.payload.enabled });
    } else if (kind === 'schedule') {
      payloadJson = JSON.stringify(validateSchedulePayload(raw.payload));
    } else if (kind === 'overview_cards') {
      payloadJson = JSON.stringify(validateOverviewCardsPayload(raw.payload));
    } else if (raw.payload !== undefined && raw.payload !== null) {
      payloadJson = JSON.stringify(raw.payload);
    }
  }

  return { kind, id, baseRev, updatedAtMs, deleted, payloadJson };
}

function validatePeriodSlot(slot, fallbackPeriod) {
  if (!slot || typeof slot !== 'object') return null;
  const period = Number.isInteger(slot.period) && slot.period > 0 ? slot.period : fallbackPeriod;
  const timeRe = /^\d{2}:\d{2}$/;
  const startTime = typeof slot.startTime === 'string' && timeRe.test(slot.startTime.trim()) ? slot.startTime.trim() : null;
  const endTime = typeof slot.endTime === 'string' && timeRe.test(slot.endTime.trim()) ? slot.endTime.trim() : null;
  if (!startTime || !endTime) return null;
  return { period, startTime, endTime };
}

function validateSchedulePayload(payload) {
  if (!payload || typeof payload !== 'object' || Array.isArray(payload)) {
    throw createBadRequest('schedule payload must be an object');
  }
  const rawDate = typeof payload.termStartDate === 'string' ? payload.termStartDate.trim() : '';
  const termStartDate = /^\d{4}-\d{2}-\d{2}$/.test(rawDate) ? rawDate : '';
  const periods = [];
  if (Array.isArray(payload.periods)) {
    for (let i = 0; i < Math.min(payload.periods.length, 30); i++) {
      const s = validatePeriodSlot(payload.periods[i], i + 1);
      if (s) periods.push(s);
    }
  }
  const periodSchedules = [];
  if (Array.isArray(payload.periodSchedules)) {
    for (let i = 0; i < Math.min(payload.periodSchedules.length, 20); i++) {
      const prof = payload.periodSchedules[i];
      if (!prof || typeof prof !== 'object') continue;
      const slots = [];
      if (Array.isArray(prof.periods)) {
        for (let j = 0; j < Math.min(prof.periods.length, 30); j++) {
          const s = validatePeriodSlot(prof.periods[j], j + 1);
          if (s) slots.push(s);
        }
      }
      if (slots.length === 0) continue;
      periodSchedules.push({
        id: typeof prof.id === 'string' && prof.id.trim() ? prof.id.trim().slice(0, 64) : `profile-${i + 1}`,
        name: typeof prof.name === 'string' && prof.name.trim() ? prof.name.trim().slice(0, 64) : `时间表 ${i + 1}`,
        activeWeeks: typeof prof.activeWeeks === 'string' ? prof.activeWeeks.trim().slice(0, 120) : '',
        activeWeekdays: typeof prof.activeWeekdays === 'string' ? prof.activeWeekdays.trim().slice(0, 64) : '',
        locationKeywords: typeof prof.locationKeywords === 'string' ? prof.locationKeywords.trim().slice(0, 200) : '',
        periods: slots,
      });
    }
  }
  return { termStartDate, periods, periodSchedules };
}

function validateOverviewCardsPayload(payload) {
  if (!payload || typeof payload !== 'object' || Array.isArray(payload)) {
    throw createBadRequest('overview_cards payload must be an object');
  }
  if (!Array.isArray(payload.cards)) {
    throw createBadRequest('overview_cards.cards must be an array');
  }
  const cards = [];
  for (let i = 0; i < Math.min(payload.cards.length, 24); i++) {
    const c = payload.cards[i];
    if (!c || typeof c !== 'object') continue;
    cards.push({
      id: typeof c.id === 'string' && c.id.trim() ? c.id.trim().slice(0, 64) : `card-${i + 1}`,
      kind: typeof c.kind === 'string' && c.kind.trim() ? c.kind.trim().slice(0, 32) : 'custom',
      title: typeof c.title === 'string' ? c.title.trim().slice(0, 80) : '',
      value: typeof c.value === 'string' ? c.value.trim().slice(0, 64) : '',
      unit: typeof c.unit === 'string' ? c.unit.trim().slice(0, 24) : '',
      subtitle: typeof c.subtitle === 'string' ? c.subtitle.trim().slice(0, 160) : '',
      tagText: typeof c.tagText === 'string' ? c.tagText.trim().slice(0, 40) : '',
      targetDate: typeof c.targetDate === 'string' && c.targetDate.trim() ? c.targetDate.trim().slice(0, 20) : null,
      targetUrl: typeof c.targetUrl === 'string' && c.targetUrl.trim() ? c.targetUrl.trim().slice(0, 500) : null,
      accentKind: typeof c.accentKind === 'string' && ['accent', 'warn', 'ok'].includes(c.accentKind) ? c.accentKind : 'accent',
    });
  }
  return { cards };
}

function validateManualTodoPayload(payload) {
  if (!payload || typeof payload !== 'object' || Array.isArray(payload)) {
    throw createBadRequest('manual_todo payload must be an object');
  }
  const title = typeof payload.title === 'string' ? payload.title.trim().slice(0, 200) : '';
  if (!title) {
    throw createBadRequest('manual_todo title is required');
  }
  const dueAtMs = payload.dueAtMs === null || payload.dueAtMs === undefined
    ? null
    : Number.isFinite(Number(payload.dueAtMs)) ? Math.trunc(Number(payload.dueAtMs)) : null;
  const remindAtMs = payload.remindAtMs === null || payload.remindAtMs === undefined
    ? null
    : Number.isFinite(Number(payload.remindAtMs)) ? Math.trunc(Number(payload.remindAtMs)) : null;
  const rawPriority = typeof payload.priority === 'string' ? payload.priority.trim().toLowerCase() : 'normal';
  const priority = ['low', 'normal', 'high', 'urgent'].includes(rawPriority) ? rawPriority : 'normal';
  const tags = [];
  if (Array.isArray(payload.tags)) {
    for (const rawTag of payload.tags) {
      if (typeof rawTag !== 'string') continue;
      const t = rawTag.trim().slice(0, 20);
      if (!t) continue;
      if (tags.some((x) => x.toLowerCase() === t.toLowerCase())) continue;
      tags.push(t);
      if (tags.length >= 8) break;
    }
  }
  const note = typeof payload.note === 'string' ? payload.note.trim().slice(0, 4000) : '';
  return { title, dueAtMs, remindAtMs, priority, tags, note };
}

function createBadRequest(message) {
  const err = new Error(message);
  err.statusCode = 400;
  return err;
}

module.exports = { SyncStore, validateChange, MAX_FUTURE_SKEW_MS };
