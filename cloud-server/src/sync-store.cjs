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
          items: Array.isArray(payload.items) ? payload.items : [],
          overrides: Array.isArray(payload.overrides) ? payload.overrides : [],
          totalWeeks: Number.isInteger(payload.totalWeeks) ? payload.totalWeeks : 20,
          activeTimetableId: typeof payload.activeTimetableId === 'string' ? payload.activeTimetableId : '',
          timetables: Array.isArray(payload.timetables) ? payload.timetables : [],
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
          let effectivePayloadJson = normalized.payloadJson;
          let preservedExistingSchedule = false;
          if (normalized.kind === 'schedule'
              && normalized.id === 'periods-bundle'
              && !normalized.deleted
              && existing.deleted !== 1
              && existing.payload_json) {
            const mergedSchedule = mergeSchedulePayloadSafely(
              existing.payload_json,
              normalized.payloadJson,
              { baseRev: normalized.baseRev, existingRev }
            );
            effectivePayloadJson = mergedSchedule.payloadJson;
            preservedExistingSchedule = mergedSchedule.preservedExistingCourses;
          }

          const sameDeleted = (existing.deleted === 1) === normalized.deleted;
          const samePayload = (existing.payload_json ?? null) === effectivePayloadJson;
          if (sameDeleted && samePayload && normalized.updatedAtMs <= existingUpdatedAt) {
            acceptedKeys.add(key);
            acks.push({ kind: normalized.kind, id: normalized.id, rev: existingRev, accepted: true });
            if (preservedExistingSchedule) {
              conflictWinners.set(key, rowToWire(existing));
            }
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
              effectivePayloadJson
            );
            acceptedKeys.add(key);
            acks.push({ kind: normalized.kind, id: normalized.id, rev: currentRev, accepted: true });
            if (preservedExistingSchedule) {
              // 把合并保留了既有课程的新快照立刻回传给推送端，避免推送端留在空/旧课表态
              const refreshed = this.stmtGetRecord.get(userId, normalized.kind, normalized.id);
              if (refreshed) conflictWinners.set(key, rowToWire(refreshed));
            }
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

function countScheduleCourses(payload) {
  if (!payload || typeof payload !== 'object') return 0;
  let total = Array.isArray(payload.items) ? payload.items.length : 0;
  if (Array.isArray(payload.timetables)) {
    for (const tt of payload.timetables) {
      if (tt && Array.isArray(tt.items)) total += tt.items.length;
    }
  }
  return total;
}

/**
 * 防止多端课表云同步互相覆写清空：
 * 1) 若某端仅修改开学第一周或作息时间表（未携带 items/timetables），无损保留服务端既有课程与多课表；
 * 2) 若旧游标设备（baseRev < existingRev）推送了 0 门课的空课表，而服务端已有非空课程，保留服务端既有课程仅合并作息/日期，
 *    避免刚拉好的课表被另一台未同步完的设备直接清空。
 */
function mergeSchedulePayloadSafely(existingPayloadJson, incomingPayloadJson, { baseRev, existingRev }) {
  let existingObj = null;
  let incomingObj = null;
  try {
    existingObj = existingPayloadJson ? JSON.parse(existingPayloadJson) : null;
    incomingObj = incomingPayloadJson ? JSON.parse(incomingPayloadJson) : null;
  } catch (_) {
    return { payloadJson: incomingPayloadJson, preservedExistingCourses: false };
  }
  if (!existingObj || typeof existingObj !== 'object' || !incomingObj || typeof incomingObj !== 'object') {
    return { payloadJson: incomingPayloadJson, preservedExistingCourses: false };
  }

  const existingCourses = countScheduleCourses(existingObj);
  const incomingHasCourseFields = Array.isArray(incomingObj.items) || Array.isArray(incomingObj.timetables);
  const incomingCourses = countScheduleCourses(incomingObj);

  const shouldPreserve =
    existingCourses > 0
    && (!incomingHasCourseFields || (incomingCourses === 0 && baseRev < existingRev));

  if (!shouldPreserve) {
    return { payloadJson: incomingPayloadJson, preservedExistingCourses: false };
  }

  const merged = { ...incomingObj };
  if (Array.isArray(existingObj.items)) merged.items = existingObj.items;
  if (Array.isArray(existingObj.overrides) && !Array.isArray(incomingObj.overrides)) {
    merged.overrides = existingObj.overrides;
  } else if (Array.isArray(existingObj.overrides) && incomingCourses === 0 && baseRev < existingRev) {
    merged.overrides = existingObj.overrides;
  }
  if (Number.isInteger(existingObj.totalWeeks) && !Number.isInteger(incomingObj.totalWeeks)) {
    merged.totalWeeks = existingObj.totalWeeks;
  }
  if (typeof existingObj.activeTimetableId === 'string' && existingObj.activeTimetableId) {
    merged.activeTimetableId = existingObj.activeTimetableId;
  }
  if (Array.isArray(existingObj.timetables)) merged.timetables = existingObj.timetables;

  return {
    payloadJson: JSON.stringify(merged),
    preservedExistingCourses: true,
  };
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

function validateScheduleItemDto(raw, fallbackIdx) {
  if (!raw || typeof raw !== 'object' || Array.isArray(raw)) return null;
  const name = typeof raw.name === 'string' ? raw.name.trim().slice(0, 120) : '';
  if (!name) return null;
  const weekday = Number.isInteger(raw.weekday) ? Math.min(7, Math.max(1, raw.weekday)) : 1;
  const startPeriod = Number.isInteger(raw.startPeriod) ? Math.min(30, Math.max(1, raw.startPeriod)) : 1;
  const endPeriod = Number.isInteger(raw.endPeriod) ? Math.min(30, Math.max(startPeriod, raw.endPeriod)) : startPeriod;
  const startWeek = Number.isInteger(raw.startWeek) ? Math.min(30, Math.max(1, raw.startWeek)) : 1;
  const endWeek = Number.isInteger(raw.endWeek) ? Math.min(30, Math.max(startWeek, raw.endWeek)) : startWeek;
  const rawParity = typeof raw.weekParity === 'string' ? raw.weekParity.trim() : 'Every';
  const weekParity = ['Every', 'Odd', 'Even'].includes(rawParity) ? rawParity : 'Every';
  const timeRe = /^\d{2}:\d{2}$/;
  const startTime = typeof raw.startTime === 'string' && timeRe.test(raw.startTime.trim()) ? raw.startTime.trim() : '08:00';
  const endTime = typeof raw.endTime === 'string' && timeRe.test(raw.endTime.trim()) ? raw.endTime.trim() : '09:40';
  const out = {
    id: typeof raw.id === 'string' && raw.id.trim() ? raw.id.trim().slice(0, 96) : `item-${fallbackIdx + 1}`,
    name,
    weekday,
    startPeriod,
    endPeriod,
    startWeek,
    endWeek,
    weekParity,
    startTime,
    endTime,
    term: Number.isInteger(raw.term) ? raw.term : 0,
  };
  if (typeof raw.teacher === 'string' && raw.teacher.trim()) out.teacher = raw.teacher.trim().slice(0, 80);
  if (typeof raw.location === 'string' && raw.location.trim()) out.location = raw.location.trim().slice(0, 120);
  if (typeof raw.customColor === 'string' && /^#[0-9A-Fa-f]{6}$/.test(raw.customColor.trim())) {
    out.customColor = raw.customColor.trim();
  }
  if (typeof raw.credit === 'number' && Number.isFinite(raw.credit) && raw.credit >= 0 && raw.credit <= 100) {
    out.credit = raw.credit;
  }
  if (typeof raw.note === 'string' && raw.note.trim()) out.note = raw.note.trim().slice(0, 500);
  return out;
}

function validateScheduleOverrideDto(raw, fallbackIdx) {
  if (!raw || typeof raw !== 'object' || Array.isArray(raw)) return null;
  const rawDate = typeof raw.date === 'string' ? raw.date.trim() : '';
  if (!/^\d{4}-\d{2}-\d{2}$/.test(rawDate)) return null;
  const rawKind = typeof raw.kind === 'string' ? raw.kind.trim() : '';
  if (!['CancelCourse', 'ModifyCourse', 'SwapWeekday'].includes(rawKind)) return null;
  const out = {
    id: typeof raw.id === 'string' && raw.id.trim() ? raw.id.trim().slice(0, 64) : `ov-${fallbackIdx + 1}`,
    date: rawDate,
    kind: rawKind,
    substituteWeekday: Number.isInteger(raw.substituteWeekday) ? Math.min(7, Math.max(0, raw.substituteWeekday)) : 0,
  };
  if (typeof raw.scheduleItemId === 'string' && raw.scheduleItemId.trim()) {
    out.scheduleItemId = raw.scheduleItemId.trim().slice(0, 96);
  }
  if (typeof raw.overrideLocation === 'string' && raw.overrideLocation.trim()) {
    out.overrideLocation = raw.overrideLocation.trim().slice(0, 120);
  }
  if (Number.isInteger(raw.overrideStartPeriod) && raw.overrideStartPeriod >= 1 && raw.overrideStartPeriod <= 30) {
    out.overrideStartPeriod = raw.overrideStartPeriod;
  }
  if (Number.isInteger(raw.overrideEndPeriod) && raw.overrideEndPeriod >= 1 && raw.overrideEndPeriod <= 30) {
    out.overrideEndPeriod = raw.overrideEndPeriod;
  }
  if (typeof raw.note === 'string' && raw.note.trim()) {
    out.note = raw.note.trim().slice(0, 200);
  }
  return out;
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

  const out = { termStartDate, periods, periodSchedules };

  if (Array.isArray(payload.items)) {
    const items = [];
    for (let i = 0; i < Math.min(payload.items.length, 400); i++) {
      const item = validateScheduleItemDto(payload.items[i], i);
      if (item) items.push(item);
    }
    out.items = items;
  }

  if (Array.isArray(payload.overrides)) {
    const overrides = [];
    for (let i = 0; i < Math.min(payload.overrides.length, 200); i++) {
      const ov = validateScheduleOverrideDto(payload.overrides[i], i);
      if (ov) overrides.push(ov);
    }
    out.overrides = overrides;
  }

  if (Number.isInteger(payload.totalWeeks) && payload.totalWeeks >= 1 && payload.totalWeeks <= 30) {
    out.totalWeeks = payload.totalWeeks;
  }

  if (typeof payload.activeTimetableId === 'string' && payload.activeTimetableId.trim()) {
    out.activeTimetableId = payload.activeTimetableId.trim().slice(0, 64);
  }

  if (Array.isArray(payload.timetables)) {
    const timetables = [];
    for (let i = 0; i < Math.min(payload.timetables.length, 12); i++) {
      const tt = payload.timetables[i];
      if (!tt || typeof tt !== 'object' || Array.isArray(tt)) continue;
      const ttItems = [];
      if (Array.isArray(tt.items)) {
        for (let j = 0; j < Math.min(tt.items.length, 400); j++) {
          const item = validateScheduleItemDto(tt.items[j], j);
          if (item) ttItems.push(item);
        }
      }
      const ttOverrides = [];
      if (Array.isArray(tt.overrides)) {
        for (let j = 0; j < Math.min(tt.overrides.length, 200); j++) {
          const ov = validateScheduleOverrideDto(tt.overrides[j], j);
          if (ov) ttOverrides.push(ov);
        }
      }
      const ttRawDate = typeof tt.termStartDate === 'string' ? tt.termStartDate.trim() : '';
      const ttEntry = {
        id: typeof tt.id === 'string' && tt.id.trim() ? tt.id.trim().slice(0, 64) : `tt-${i + 1}`,
        name: typeof tt.name === 'string' && tt.name.trim() ? tt.name.trim().slice(0, 64) : `课表 ${i + 1}`,
        term: Number.isInteger(tt.term) ? tt.term : 0,
        totalWeeks: Number.isInteger(tt.totalWeeks) ? Math.min(30, Math.max(1, tt.totalWeeks)) : 20,
        items: ttItems,
        overrides: ttOverrides,
      };
      if (/^\d{4}-\d{2}-\d{2}$/.test(ttRawDate)) {
        ttEntry.termStartDate = ttRawDate;
      }
      timetables.push(ttEntry);
    }
    out.timetables = timetables;
  }

  return out;
}

function validateAppConfigPayload(raw) {
  if (!raw || typeof raw !== 'object' || Array.isArray(raw)) return null;
  const cfg = {};
  const strField = (key, maxLen) => {
    if (typeof raw[key] === 'string') cfg[key] = raw[key].trim().slice(0, maxLen);
  };
  const boolField = (key) => {
    if (typeof raw[key] === 'boolean') cfg[key] = raw[key];
  };
  const intField = (key, min, max) => {
    if (Number.isInteger(raw[key])) cfg[key] = Math.min(max, Math.max(min, raw[key]));
  };
  const numField = (key, min, max) => {
    if (typeof raw[key] === 'number' && Number.isFinite(raw[key])) {
      cfg[key] = Math.min(max, Math.max(min, raw[key]));
    }
  };

  strField('campusProfile', 32);
  strField('yktBaseUrl', 300);
  intField('universityId', 0, 100000000);
  intField('term', 0, 999999);
  strField('termStartDate', 20);
  strField('schoolOaUrl', 500);
  strField('jwLoginUrl', 500);
  boolField('enableChaoxing');
  boolField('enablePigai');
  boolField('enableJwAcademic');
  boolField('enableUtilityModule');
  boolField('enableZcstCampusServices');
  intField('themeModeIndex', 0, 10);
  numField('wallpaperOpacityPercent', 0, 100);
  boolField('openLinksInApp');
  intField('listGroupModeIndex', 0, 10);
  intField('listSortModeIndex', 0, 10);
  intField('completedAutoArchiveDays', 0, 3650);
  intField('autoRefreshMinutes', 0, 1440);
  intField('classReminderMinutes', 0, 240);
  boolField('notifyOnNewHomework');
  boolField('notifyDueSoon');
  intField('dueSoonMinutes', 1, 10080);
  boolField('notifyOverdueDaily');
  strField('overdueDailyTime', 16);
  boolField('cloudPushEnabled');
  strField('electricityAccount', 64);
  strField('electricityRoomLabel', 120);
  numField('electricityLowThreshold', 0, 100000);
  strField('updateSource', 16);

  const examCache = validateExamCachePayload(raw.examCache);
  if (examCache) {
    cfg.examCache = examCache;
  }

  return Object.keys(cfg).length > 0 ? cfg : null;
}

function validateExamCachePayload(raw) {
  if (!raw || typeof raw !== 'object' || Array.isArray(raw)) return null;
  const rawItems = Array.isArray(raw.items) ? raw.items : (Array.isArray(raw.Items) ? raw.Items : null);
  if (!rawItems) return null;

  const pickStr = (obj, k1, k2, maxLen) => {
    const v = typeof obj[k1] === 'string' ? obj[k1] : (typeof obj[k2] === 'string' ? obj[k2] : '');
    return v.trim().slice(0, maxLen);
  };
  const pickInt = (obj, k1, k2, min, max, fallback) => {
    const v = Number.isInteger(obj[k1]) ? obj[k1] : (Number.isInteger(obj[k2]) ? obj[k2] : fallback);
    return Number.isInteger(v) ? Math.min(max, Math.max(min, v)) : fallback;
  };

  const items = [];
  for (let i = 0; i < Math.min(rawItems.length, 200); i++) {
    const it = rawItems[i];
    if (!it || typeof it !== 'object' || Array.isArray(it)) continue;
    const courseName = pickStr(it, 'courseName', 'CourseName', 160);
    const startAt = pickStr(it, 'startAt', 'StartAt', 64);
    if (!courseName || !startAt) continue;
    items.push({
      academicYear: pickInt(it, 'academicYear', 'AcademicYear', 2000, 2100, 2026),
      semester: pickInt(it, 'semester', 'Semester', 1, 3, 1),
      courseName,
      courseCode: pickStr(it, 'courseCode', 'CourseCode', 64),
      examName: pickStr(it, 'examName', 'ExamName', 160),
      examMethod: pickStr(it, 'examMethod', 'ExamMethod', 64),
      location: pickStr(it, 'location', 'Location', 160),
      campus: pickStr(it, 'campus', 'Campus', 64),
      seatNumber: pickStr(it, 'seatNumber', 'SeatNumber', 32),
      teachingClass: pickStr(it, 'teachingClass', 'TeachingClass', 120),
      college: pickStr(it, 'college', 'College', 120),
      retakeFlag: pickStr(it, 'retakeFlag', 'RetakeFlag', 16),
      remark: pickStr(it, 'remark', 'Remark', 400),
      startAt,
      endAt: pickStr(it, 'endAt', 'EndAt', 64),
    });
  }

  const out = { items };
  const lastYear = pickInt(raw, 'lastAcademicYear', 'LastAcademicYear', 2000, 2100, null);
  if (lastYear !== null) out.lastAcademicYear = lastYear;
  const lastSem = pickInt(raw, 'lastSemester', 'LastSemester', 1, 3, null);
  if (lastSem !== null) out.lastSemester = lastSem;
  const syncedAt = pickStr(raw, 'syncedAt', 'SyncedAt', 64);
  if (syncedAt) out.syncedAt = syncedAt;
  const schemaVer = pickInt(raw, 'schemaVersion', 'SchemaVersion', 1, 100, null);
  if (schemaVer !== null) out.schemaVersion = schemaVer;
  return out;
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
  const out = { cards };
  if (Array.isArray(payload.widgetMiniCards)) {
    const mini = [];
    for (let i = 0; i < Math.min(payload.widgetMiniCards.length, 16); i++) {
      if (typeof payload.widgetMiniCards[i] === 'string' && payload.widgetMiniCards[i].trim()) {
        mini.push(payload.widgetMiniCards[i].trim().slice(0, 40));
      }
    }
    out.widgetMiniCards = mini;
  }
  const appConfig = validateAppConfigPayload(payload.appConfig);
  if (appConfig) {
    out.appConfig = appConfig;
  }
  return out;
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
  const out = { title, dueAtMs, remindAtMs, priority, tags, note };
  if (typeof payload.location === 'string' && payload.location.trim()) {
    out.location = payload.location.trim().slice(0, 200);
  }
  if (payload.endAtMs !== null && payload.endAtMs !== undefined && Number.isFinite(Number(payload.endAtMs))) {
    out.endAtMs = Math.trunc(Number(payload.endAtMs));
  }
  return out;
}

function createBadRequest(message) {
  const err = new Error(message);
  err.statusCode = 400;
  return err;
}

module.exports = { SyncStore, validateChange, MAX_FUTURE_SKEW_MS };
