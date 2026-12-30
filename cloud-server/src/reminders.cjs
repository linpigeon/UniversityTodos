'use strict';

const DAY_MS = 86400000;
const HORIZON_MS = 10 * 60000;
const MISSED_MS = 30 * 60000;

function chinaParts(now) {
  const date = new Date(now + 8 * 3600000);
  return {
    year: date.getUTCFullYear(),
    month: date.getUTCMonth() + 1,
    day: date.getUTCDate(),
    hour: date.getUTCHours(),
    minute: date.getUTCMinutes(),
    weekday: date.getUTCDay() || 7,
  };
}

function chinaTimestamp(year, month, day, hour = 0, minute = 0) {
  return Date.UTC(year, month - 1, day, hour - 8, minute, 0, 0);
}

function dayStart(now) {
  const parts = chinaParts(now);
  return chinaTimestamp(parts.year, parts.month, parts.day);
}

function formatTime(value) {
  const parts = chinaParts(value);
  return `${parts.year}-${`${parts.month}`.padStart(2, '0')}-${`${parts.day}`.padStart(2, '0')} ` +
    `${`${parts.hour}`.padStart(2, '0')}:${`${parts.minute}`.padStart(2, '0')}`;
}

function dateKey(now) {
  const parts = chinaParts(now);
  return `${parts.year}-${`${parts.month}`.padStart(2, '0')}-${`${parts.day}`.padStart(2, '0')}`;
}

function shouldSend(target, now) {
  return Number.isFinite(target) && target - now <= HORIZON_MS && now - target <= MISSED_MS;
}

function dueAt(item) {
  if (Number.isFinite(item.dueAt)) return item.dueAt;
  if (Number.isFinite(item.deadlineAnchor) && Number.isFinite(item.remainingAtSync)) {
    return item.deadlineAnchor + item.remainingAtSync;
  }
  return null;
}

function monday(value) {
  const match = /^(\d{4})-(\d{2})-(\d{2})$/.exec(String(value || ''));
  if (!match) return null;
  const year = Number(match[1]);
  const month = Number(match[2]);
  const day = Number(match[3]);
  const date = new Date(Date.UTC(year, month - 1, day));
  if (date.getUTCFullYear() !== year || date.getUTCMonth() !== month - 1 || date.getUTCDate() !== day) return null;
  const timestamp = chinaTimestamp(year, month, day);
  const weekday = chinaParts(timestamp).weekday;
  return timestamp - (weekday - 1) * DAY_MS;
}

function minutesOfDay(value) {
  const match = /^(\d{2}):(\d{2})$/.exec(String(value || ''));
  if (!match) return NaN;
  const hour = Number(match[1]);
  const minute = Number(match[2]);
  return hour < 24 && minute < 60 ? hour * 60 + minute : NaN;
}

function periodTime(periods, period, fallback) {
  const slot = periods.find((value) => value.period === period);
  if (!slot || (slot.startTime === '00:00' && slot.endTime === '00:00')) return fallback;
  return slot;
}

/**
 * 将推送爬虫的平台作业 ID 映射到三端云同步协议统一的目标 ID，用于跨端 done 标记去重：
 * - chaoxing:work:<id>  -> hw-cx-work-<id>
 * - chaoxing:exam:<id>  -> hw-cx-exam-<id>
 * - pigai:<rid>         -> hw-pg-<rid>
 * - ykt:<cid>:<type>:<leafId> -> hw-<cid>-<leafId>
 */
function toSyncTargetId(polledItemId) {
  const text = String(polledItemId || '');
  let m = /^chaoxing:(work|exam):(.+)$/.exec(text);
  if (m) return `hw-cx-${m[1]}-${m[2]}`;
  m = /^pigai:(.+)$/.exec(text);
  if (m) return `hw-pg-${m[1]}`;
  m = /^ykt:([^:]+):[^:]+:(.+)$/.exec(text);
  if (m) return `hw-${m[1]}-${m[2]}`;
  return text;
}

/**
 * 将云同步库（SyncStore）中该用户的最新状态叠加到推送设备快照上：
 * 1. 任一端勾选 done:<id> = true 时立即抑制该事项的截止/逾期提醒；
 * 2. 任一端新建/修改/删除的 manual_todo 无需鸿蒙重新上报即可参与提醒计算；
 * 3. 云同步更新的 termStartDate / periods 实时生效于上下课提醒。
 */
function mergeDeviceWithSyncOverlay(device, overlay) {
  if (!device || !overlay) return device;

  const deviceUpdatedAt = Number(device.snapshotUpdatedAt) || Number(device.updatedAt) || 0;
  const doneSet = new Set(
    device.localState && Array.isArray(device.localState.done) ? device.localState.done : []
  );

  if (overlay.doneFlags instanceof Map) {
    for (const [targetId, entry] of overlay.doneFlags.entries()) {
      if (!entry) continue;
      if (entry.enabled === true) {
        doneSet.add(targetId);
      } else if (entry.enabled === false && entry.updatedAtMs >= deviceUpdatedAt) {
        doneSet.delete(targetId);
      }
    }
  }

  const todoMap = new Map();
  for (const todo of device.todos || []) {
    if (todo && typeof todo.id === 'string') {
      todoMap.set(todo.id, { ...todo });
    }
  }

  if (overlay.manualTodos instanceof Map) {
    for (const [id, entry] of overlay.manualTodos.entries()) {
      if (!entry) continue;
      const existing = todoMap.get(id);
      if (entry.deleted) {
        if (!existing || entry.updatedAtMs >= deviceUpdatedAt) {
          todoMap.delete(id);
        }
        continue;
      }
      if (!entry.payload || typeof entry.payload !== 'object') continue;
      if (!existing || entry.updatedAtMs >= deviceUpdatedAt) {
        todoMap.set(id, {
          ...(existing || {}),
          id,
          kind: 0,
          status: 0,
          title: entry.payload.title,
          dueAt: Number.isFinite(entry.payload.dueAtMs) ? entry.payload.dueAtMs : null,
          remindAt: Number.isFinite(entry.payload.remindAtMs) ? entry.payload.remindAtMs : null,
          priority: typeof entry.payload.priority === 'string' ? entry.payload.priority : 'normal',
          tags: Array.isArray(entry.payload.tags) ? entry.payload.tags : [],
          note: typeof entry.payload.note === 'string' ? entry.payload.note : '',
        });
      }
    }
  }

  let termStartDate = device.termStartDate || '';
  let schedule = device.schedule
    ? {
        ...device.schedule,
        items: Array.isArray(device.schedule.items) ? device.schedule.items : [],
        periods: Array.isArray(device.schedule.periods) ? device.schedule.periods : [],
      }
    : { schemaVersion: 1, items: [], periods: [] };

  if (overlay.schedule && (overlay.schedule.updatedAtMs >= deviceUpdatedAt || schedule.items.length === 0)) {
    if (overlay.schedule.termStartDate) {
      termStartDate = overlay.schedule.termStartDate;
    }
    if (Array.isArray(overlay.schedule.periods) && overlay.schedule.periods.length > 0) {
      schedule = { ...schedule, periods: overlay.schedule.periods };
    }
    if (Array.isArray(overlay.schedule.items) && overlay.schedule.items.length > 0) {
      schedule = { ...schedule, items: overlay.schedule.items };
    }
    if (Array.isArray(overlay.schedule.overrides)) {
      schedule = { ...schedule, overrides: overlay.schedule.overrides };
    }
    if (Number.isInteger(overlay.schedule.totalWeeks)) {
      schedule = { ...schedule, totalWeeks: overlay.schedule.totalWeeks };
    }
  }

  return {
    ...device,
    termStartDate,
    schedule,
    todos: Array.from(todoMap.values()),
    localState: {
      ...(device.localState || {}),
      done: Array.from(doneSet),
    },
  };
}

function sessionsForDate(device, timestamp) {
  const schedule = device.schedule || { items: [], periods: [] };
  const start = monday(device.termStartDate || schedule.termStartDate);
  if (start === null) return [];
  const week = Math.floor((timestamp - start) / (7 * DAY_MS)) + 1;
  if (week < 1) return [];
  const dk = dateKey(timestamp);
  const overrides = Array.isArray(schedule.overrides)
    ? schedule.overrides.filter((o) => o && o.date === dk)
    : [];
  let weekday = chinaParts(timestamp).weekday;
  const swap = overrides.find((o) => o.kind === 'SwapWeekday');
  if (swap) {
    if (!swap.substituteWeekday || swap.substituteWeekday < 1 || swap.substituteWeekday > 7) {
      return [];
    }
    weekday = swap.substituteWeekday;
  }
  const cancelledIds = new Set(
    overrides.filter((o) => o.kind === 'CancelCourse' && o.scheduleItemId).map((o) => o.scheduleItemId)
  );
  const modifiedMap = new Map();
  for (const o of overrides) {
    if (o.kind === 'ModifyCourse' && o.scheduleItemId) modifiedMap.set(o.scheduleItemId, o);
  }
  const sessions = [];
  for (const item of schedule.items || []) {
    if (!item || cancelledIds.has(item.id)) continue;
    if (item.weekday !== weekday || item.startWeek > week || item.endWeek < week) continue;
    if (item.term && device.term && item.term !== device.term) continue;
    const parity = item.weekParity;
    if ((parity === 1 || parity === 'Odd') && week % 2 === 0) continue;
    if ((parity === 2 || parity === 'Even') && week % 2 === 1) continue;
    const mod = modifiedMap.get(item.id);
    const sp = (mod && Number.isInteger(mod.overrideStartPeriod)) ? mod.overrideStartPeriod : item.startPeriod;
    const ep = (mod && Number.isInteger(mod.overrideEndPeriod)) ? mod.overrideEndPeriod : item.endPeriod;
    const startSlot = periodTime(schedule.periods || [], sp, { startTime: item.startTime, endTime: item.endTime });
    const endSlot = periodTime(schedule.periods || [], ep, { startTime: item.startTime, endTime: item.endTime });
    if (!startSlot || !endSlot) continue;
    let disabled = false;
    for (let period = sp; period <= ep; period++) {
      const slot = (schedule.periods || []).find((value) => value.period === period);
      if (slot && slot.startTime === '00:00' && slot.endTime === '00:00') disabled = true;
    }
    if (disabled) continue;
    const startAt = timestamp + minutesOfDay(startSlot.startTime) * 60000;
    const endAt = timestamp + minutesOfDay(endSlot.endTime) * 60000;
    if (!Number.isFinite(startAt) || !Number.isFinite(endAt) || endAt <= startAt) continue;
    sessions.push({
      id: `${item.id}:${dk}`,
      name: String(item.name || '未命名课程'),
      location: String((mod && mod.overrideLocation) || item.location || ''),
      startAt,
      endAt,
    });
  }
  return sessions.sort((left, right) => left.startAt - right.startAt);
}

/**
 * 将云端课表展开为按自然日排列的具体课程事件（供 ESP32 等轻量终端直接消费）。
 * @param {object} device 经 mergeDeviceWithSyncOverlay 融合后的设备对象
 * @param {number} nowMs 当前 UTC 毫秒时间戳
 * @param {{ pastDays?: number, futureDays?: number, maxEvents?: number }} [options]
 */
function expandScheduleEvents(device, nowMs = Date.now(), options = {}) {
  const pastDays = Math.max(0, Math.min(31, Number.isFinite(options.pastDays) ? Math.floor(options.pastDays) : 7));
  const futureDays = Math.max(1, Math.min(120, Number.isFinite(options.futureDays) ? Math.floor(options.futureDays) : 35));
  const maxEvents = Math.max(1, Math.min(200, Number.isFinite(options.maxEvents) ? Math.floor(options.maxEvents) : 180));
  const baseDay = dayStart(nowMs);
  const events = [];
  for (let offset = -pastDays; offset <= futureDays && events.length < maxEvents; offset++) {
    const ts = baseDay + offset * DAY_MS;
    const dk = dateKey(ts);
    const sessions = sessionsForDate(device, ts);
    for (const s of sessions) {
      if (events.length >= maxEvents) break;
      const sp = chinaParts(s.startAt);
      const ep = chinaParts(s.endAt);
      const startStr = `${`${sp.hour}`.padStart(2, '0')}:${`${sp.minute}`.padStart(2, '0')}`;
      const endStr = `${`${ep.hour}`.padStart(2, '0')}:${`${ep.minute}`.padStart(2, '0')}`;
      events.push({
        date: dk,
        start: startStr,
        end: endStr,
        title: String(s.name || '').trim().slice(0, 48),
        location: String(s.location || '').trim().slice(0, 32),
      });
    }
  }
  return events;
}

function isExamTodo(todo) {
  if (!todo || typeof todo !== 'object') return false;
  if (todo.kind === 3 || todo.kind === 'exam') return true;
  const id = String(todo.id || '').toLowerCase();
  if (id.startsWith('exam-') || id.startsWith('hw-cx-exam-')) return true;
  const title = String(todo.title || '');
  if (title.includes('考试') || title.includes('期末考') || title.includes('期中考')) return true;
  const tags = Array.isArray(todo.tags) ? todo.tags : [];
  return tags.some((t) => typeof t === 'string' && t.includes('考试'));
}

function examFinishAt(todo) {
  const end = Number(todo && todo.endAt);
  if (Number.isFinite(end) && end > 0) return end;
  return dueAt(todo);
}

function isExamPassed(todo, nowMs) {
  if (!isExamTodo(todo)) return false;
  const finish = examFinishAt(todo);
  return finish !== null && finish <= nowMs;
}

function collectReminders(device, now = Date.now(), syncOverlay = null) {
  const effective = syncOverlay ? mergeDeviceWithSyncOverlay(device, syncOverlay) : device;
  const rules = effective.reminders || {};
  const done = new Set(effective.localState && Array.isArray(effective.localState.done) ? effective.localState.done : []);
  const sent = effective.reminderState && effective.reminderState.sent ? effective.reminderState.sent : {};
  const result = [];
  const add = (item) => {
    if (!sent[item.id] && shouldSend(item.target, now)) result.push(item);
  };
  if (rules.notifyDueSoon ?? true) {
    for (const todo of effective.todos || []) {
      if (todo.kind === 1 || todo.status === 3 || done.has(todo.id) || isExamPassed(todo, now)) continue;
      const due = dueAt(todo);
      const hasCustomRemind = Number.isFinite(todo.remindAt);
      if (!hasCustomRemind && due === null) continue;
      const target = hasCustomRemind
        ? todo.remindAt
        : due - Number(rules.dueSoonMinutes ?? 60) * 60000;
      add({
        id: `todo:${todo.id}:${target}`,
        kind: 'todo',
        target,
        title: todo.title,
        body: due !== null ? `截止：${formatTime(due)}` : `提醒：${formatTime(target)}`,
      });
    }
  }
  if (rules.notifyOverdue ?? true) {
    const match = /^(\d{2}):(\d{2})$/.exec(rules.overdueDigestTime || '08:00');
    if (match) {
      const overdue = (effective.todos || []).filter((todo) => {
        if (isExamTodo(todo)) return false;
        const due = dueAt(todo);
        return todo.kind !== 1 && todo.status !== 3 && !done.has(todo.id) && due !== null && due < now;
      }).length;
      if (overdue > 0) {
        for (const offset of [-1, 0]) {
          const dayTimestamp = dayStart(now) + offset * DAY_MS;
          const parts = chinaParts(dayTimestamp);
          const target = chinaTimestamp(parts.year, parts.month, parts.day, Number(match[1]), Number(match[2]));
          add({
            id: `overdue:${dateKey(dayTimestamp)}`,
            kind: 'overdue',
            target,
            title: '每日逾期摘要',
            body: `当前有 ${overdue} 项事项已逾期，请及时处理。`,
          });
        }
      }
    }
  }
  const classReminderMinutes = Number(rules.classReminderMinutes ?? 15);
  for (let offset = -1; offset <= 1; offset++) {
    const timestamp = dayStart(now) + offset * DAY_MS;
    for (const session of sessionsForDate(effective, timestamp)) {
      if (classReminderMinutes > 0) {
        add({
          id: `class:${session.id}:start`,
          kind: 'classStart',
          target: session.startAt - classReminderMinutes * 60000,
          title: session.name,
          body: `${formatTime(session.startAt)} 上课${session.location ? ` · ${session.location}` : ''}`,
        });
      }
      add({
        id: `class:${session.id}:end`,
        kind: 'classEnd',
        target: session.endAt,
        title: `已下课 · ${session.name}`,
        body: `${formatTime(session.startAt)}–${formatTime(session.endAt)} 已结束，注意休息`,
      });
    }
  }
  return result.sort((left, right) => left.target - right.target);
}

module.exports = {
  collectReminders,
  sessionsForDate,
  expandScheduleEvents,
  shouldSend,
  chinaTimestamp,
  dayStart,
  dueAt,
  dateKey,
  toSyncTargetId,
  mergeDeviceWithSyncOverlay,
  isExamTodo,
  examFinishAt,
  isExamPassed,
};
