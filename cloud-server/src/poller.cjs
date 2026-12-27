'use strict';

const { collectReminders, toSyncTargetId } = require('./reminders.cjs');

const SOURCES = ['ykt', 'chaoxing', 'pigai'];
const SENT_TTL_MS = 45 * 86400000;
const SENT_LIMIT = 5000;
const INVALID_TOKEN_THROTTLED_MESSAGE = 'Push Token 已失效（80300007），等待客户端更新 Token';

function pruneSent(sent, now) {
  const entries = Object.entries(sent || {})
    .filter(([, time]) => typeof time === 'number' && Number.isFinite(time) && now - time <= SENT_TTL_MS)
    .sort((left, right) => right[1] - left[1])
    .slice(0, SENT_LIMIT);
  const result = {};
  for (const [key, time] of entries) result[key] = time;
  return result;
}

function uniqueItems(items) {
  const result = new Map();
  for (const item of items) {
    if (item && typeof item.id === 'string' && item.id && typeof item.title === 'string' && item.title && !result.has(item.id)) {
      result.set(item.id, item);
    }
  }
  return Array.from(result.values());
}

function safeErrorMessage(error) {
  const message = String(error && error.message ? error.message : error);
  if (/Request constructor|header value|invalid header/i.test(message)) {
    return '平台会话或响应包含不支持的字符，已阻止错误信息泄露';
  }
  return message.slice(0, 300);
}

function isSessionExpired(error) {
  return (error && error.code === 'SESSION_EXPIRED') || /登录态已失效/.test(String(error && error.message ? error.message : error));
}

function sourceLabel(source) {
  if (source === 'ykt') return '雨课堂';
  if (source === 'chaoxing') return '学习通';
  if (source === 'pigai') return '批改网';
  return '统一认证';
}

function addPushError(pushErrors, message) {
  if (message && !pushErrors.includes(message)) {
    pushErrors.push(message);
  }
}

class Poller {
  constructor(store, platforms, pushClient, options = {}) {
    this.store = store;
    this.platforms = platforms;
    this.pushClient = pushClient;
    this.syncStore = options.syncStore || null;
    this.now = typeof options.now === 'function' ? options.now : () => Date.now();
    this.concurrency = Math.max(1, Number(options.concurrency) || 4);
    this.invalidTokenCooldownMs = Number.isFinite(options.invalidTokenCooldownMs)
      ? Math.max(0, options.invalidTokenCooldownMs)
      : 6 * 3600000;
    this.locks = new Set();
    this.timer = null;
    this.running = false;
    this.stopped = false;
    this.activeRun = null;
  }

  getSyncOverlay(userId) {
    if (!this.syncStore || typeof this.syncStore.getSyncOverlayForUser !== 'function') {
      return null;
    }
    try {
      return this.syncStore.getSyncOverlayForUser(userId);
    } catch (error) {
      console.error(`[poller] 读取云同步投影失败（user=${userId}）：${safeErrorMessage(error)}`);
      return null;
    }
  }

  isTokenThrottled(device, now = this.now()) {
    return Boolean(device && device.tokenInvalidatedAt > 0 && now - device.tokenInvalidatedAt < this.invalidTokenCooldownMs);
  }

  hasNonHuaweiDelivery(device) {
    if (!device || device.pushEnabled === false) return false;
    const cat = device.pushCategory || 'auto';
    if (cat === 'huawei_direct' || cat === 'huawei_relay') return false;
    if (cat === 'android_pull') return true;
    const hasChannels = Array.isArray(device.channels) && device.channels.some((c) => c && c.enabled !== false && c.url);
    if (cat === 'webhook') return hasChannels;
    if (cat === 'sse_only') return device.enableSseNotifications !== false;
    return hasChannels || device.enableSseNotifications !== false;
  }

  async deliverBatch(device, items, now = this.now()) {
    if (device && device.pushEnabled === false) {
      return { throttled: false, disabled: true, sentIds: [], failedIds: items.map((i) => i.id), error: '设备已停用云推送', invalidToken: false };
    }
    const throttled = this.isTokenThrottled(device, now);
    if (typeof this.pushClient.sendForDevice === 'function') {
      if (throttled && !this.hasNonHuaweiDelivery(device)) {
        return { throttled: true, sentIds: [], failedIds: items.map((i) => i.id), error: INVALID_TOKEN_THROTTLED_MESSAGE, invalidToken: false };
      }
      const delivery = await this.pushClient.sendForDevice(device, items, { skipHuawei: throttled });
      if (throttled && !delivery.error && delivery.failedIds.length > 0) {
        delivery.error = INVALID_TOKEN_THROTTLED_MESSAGE;
      }
      return { throttled: false, ...delivery };
    }
    if (throttled) {
      return { throttled: true, sentIds: [], failedIds: items.map((i) => i.id), error: INVALID_TOKEN_THROTTLED_MESSAGE, invalidToken: false };
    }
    const delivery = await this.pushClient.sendNewHomework(device.pushToken, items);
    return { throttled: false, ...delivery };
  }

  async pollDevice(userId, deviceId, options = {}) {
    const lockKey = `${userId}\0${deviceId}`;
    if (this.locks.has(lockKey)) return { skipped: true };
    const initial = this.store.getDevice(userId, deviceId);
    if (!initial) throw Object.assign(new Error('设备不存在'), { statusCode: 404 });
    if (initial.pushEnabled === false && options.force !== true) {
      return { skipped: true, disabled: true, reason: '设备已停用云推送', id: deviceId, pushEnabled: false };
    }

    this.locks.add(lockKey);
    const pending = [];
    const pushErrors = [];

    try {
      const overlay = this.getSyncOverlay(userId);
      const isMarkedDoneInSync = (itemId) => {
        if (!overlay || !(overlay.doneFlags instanceof Map)) return false;
        const targetId = toSyncTargetId(itemId);
        const flag = overlay.doneFlags.get(targetId);
        return Boolean(flag && flag.enabled === true);
      };

      for (const source of SOURCES) {
        const device = this.store.getDevice(userId, deviceId);
        if (!device) return { removed: true };
        const cookie = device.sessions[source];
        if (!cookie) {
          this.store.updateDevice(userId, deviceId, (current) => {
            if (current.sessions[source]) return;
            current.sources[source] = {
              ...current.sources[source],
              initialized: false,
              knownIds: [],
              itemCount: 0,
              lastError: '',
              sessionExpired: false,
              sessionExpiryNotifiedAt: 0,
            };
          }, this.now());
          continue;
        }
        try {
          const items = uniqueItems(await this.platforms.fetch(source, cookie, device));
          const latest = this.store.getDevice(userId, deviceId);
          if (!latest) return { removed: true };
          if (latest.sessions[source] !== cookie) continue;
          const previous = latest.sources[source];
          const freshAll = previous.initialized ? items.filter((item) => !previous.knownIds.includes(item.id)) : [];
          // 已在其他端勾选完成的作业不重复推送，直接沉淀到 knownIds
          const fresh = freshAll.filter((item) => !isMarkedDoneInSync(item.id));
          const skippedDoneIds = freshAll.filter((item) => isMarkedDoneInSync(item.id)).map((item) => item.id);
          const notifyNew = !(latest.reminders && latest.reminders.notifyOnNewHomework === false);
          let knownIds = items.map((item) => item.id);
          if (previous.initialized && notifyNew) {
            knownIds = Array.from(new Set(
              items.filter((item) => previous.knownIds.includes(item.id)).map((item) => item.id).concat(skippedDoneIds)
            ));
          }
          const ts = this.now();
          this.store.updateDevice(userId, deviceId, (current) => {
            if (current.sessions[source] !== cookie) return;
            current.sources[source] = {
              ...current.sources[source],
              initialized: true,
              knownIds,
              lastAttemptAt: ts,
              lastSuccessAt: ts,
              lastError: '',
              itemCount: items.length,
              sessionExpired: false,
              sessionExpiryNotifiedAt: 0,
            };
          }, ts);
          if (fresh.length > 0 && notifyNew) pending.push({ source, items: fresh });
        } catch (error) {
          const ts = this.now();
          this.store.updateDevice(userId, deviceId, (current) => {
            if (current.sessions[source] !== cookie) return;
            current.sources[source] = {
              ...current.sources[source],
              lastAttemptAt: ts,
              lastError: safeErrorMessage(error),
              sessionExpired: isSessionExpired(error) || current.sources[source].sessionExpired,
            };
          }, ts);
        }
      }

      let newHomeworkCount = 0;
      let sentCount = 0;
      if (pending.length > 0) {
        const currentForPush = this.store.getDevice(userId, deviceId);
        if (!currentForPush) return { removed: true };
        const items = pending.flatMap((entry) => entry.items);
        newHomeworkCount = items.length;
        try {
          const delivery = await this.deliverBatch(currentForPush, items);
          if (delivery.throttled) {
            addPushError(pushErrors, INVALID_TOKEN_THROTTLED_MESSAGE);
          } else {
            sentCount += Array.isArray(delivery.sentIds) ? delivery.sentIds.length : 0;
            if (delivery.failedIds.length > 0) {
              addPushError(pushErrors, safeErrorMessage(delivery.error));
            }
            const ts = this.now();
            this.store.updateDevice(userId, deviceId, (current) => {
              for (const entry of pending) {
                const ids = entry.items.filter((item) => delivery.sentIds.includes(item.id)).map((item) => item.id);
                current.sources[entry.source].knownIds = Array.from(new Set(current.sources[entry.source].knownIds.concat(ids)));
              }
              if (delivery && delivery.invalidToken === true) {
                current.tokenInvalidatedAt = ts;
              }
            }, ts);
          }
        } catch (error) {
          addPushError(pushErrors, safeErrorMessage(error));
          if (error && error.invalidToken === true) {
            const ts = this.now();
            this.store.updateDevice(userId, deviceId, (current) => {
              current.tokenInvalidatedAt = ts;
            }, ts);
          }
        }
      }

      const utilityPending = await this.pollUtilities(userId, deviceId);
      if (utilityPending.length > 0) {
        const currentForUtility = this.store.getDevice(userId, deviceId);
        if (!currentForUtility) return { removed: true };
        const items = utilityPending.flatMap((entry) => entry.items);
        try {
          const delivery = await this.deliverBatch(currentForUtility, items);
          if (delivery.throttled) {
            addPushError(pushErrors, INVALID_TOKEN_THROTTLED_MESSAGE);
          } else {
            sentCount += Array.isArray(delivery.sentIds) ? delivery.sentIds.length : 0;
            if (delivery.failedIds.length > 0) {
              addPushError(pushErrors, safeErrorMessage(delivery.error));
            }
            const ts = this.now();
            this.store.updateDevice(userId, deviceId, (current) => {
              for (const entry of utilityPending) {
                const ids = entry.items.filter((item) => delivery.sentIds.includes(item.id)).map((item) => item.id);
                current.sources[entry.source].knownIds = Array.from(new Set(current.sources[entry.source].knownIds.concat(ids)));
              }
              if (delivery && delivery.invalidToken === true) {
                current.tokenInvalidatedAt = ts;
              }
            }, ts);
          }
        } catch (error) {
          addPushError(pushErrors, safeErrorMessage(error));
          if (error && error.invalidToken === true) {
            const ts = this.now();
            this.store.updateDevice(userId, deviceId, (current) => {
              current.tokenInvalidatedAt = ts;
            }, ts);
          }
        }
      }

      const expiryError = await this.deliverSessionExpiry(userId, deviceId);
      addPushError(pushErrors, expiryError);

      const reminderError = await this.deliverReminders(userId, deviceId);
      addPushError(pushErrors, reminderError);

      const finishTs = this.now();
      const errorText = pushErrors.join('；');
      this.store.updateDevice(userId, deviceId, (current) => {
        current.lastPollAt = finishTs;
        current.pushError = errorText;
      }, finishTs);
      const status = this.store.status(userId, deviceId);
      return {
        ...(status || {}),
        ok: true,
        newHomeworkCount,
        sentCount,
        error: errorText,
      };
    } finally {
      this.locks.delete(lockKey);
    }
  }

  async deliverSessionExpiry(userId, deviceId) {
    const latest = this.store.getDevice(userId, deviceId);
    if (!latest) return '';
    const items = ['ykt', 'chaoxing', 'pigai', 'water'].filter((source) =>
      latest.sessions[source] && latest.sources[source].sessionExpired &&
      !latest.sources[source].sessionExpiryNotifiedAt
    ).map((source) => ({
      id: `session-expired:${source}`,
      kind: 'sessionExpired',
      source,
      title: sourceLabel(source),
      body: `${sourceLabel(source)} Cookie 已过期，请打开应用，在“设置 → 账号”中重新登录。`,
    }));
    if (items.length === 0) return '';
    try {
      const delivery = await this.deliverBatch(latest, items);
      if (delivery.throttled) return INVALID_TOKEN_THROTTLED_MESSAGE;
      const sentIds = new Set(Array.isArray(delivery.sentIds) ? delivery.sentIds : []);
      const failedIds = Array.isArray(delivery.failedIds) ? delivery.failedIds : [];
      const errorMessage = failedIds.length > 0 ? safeErrorMessage(delivery.error) : '';
      const ts = this.now();
      this.store.updateDevice(userId, deviceId, (current) => {
        for (const item of items) {
          if (sentIds.has(item.id)) current.sources[item.source].sessionExpiryNotifiedAt = ts;
        }
        if (delivery && delivery.invalidToken === true) {
          current.tokenInvalidatedAt = ts;
        }
        current.pushError = errorMessage;
      }, ts);
      return errorMessage;
    } catch (error) {
      const errorMessage = safeErrorMessage(error);
      const ts = this.now();
      this.store.updateDevice(userId, deviceId, (current) => {
        if (error && error.invalidToken === true) {
          current.tokenInvalidatedAt = ts;
        }
        current.pushError = errorMessage;
      }, ts);
      return errorMessage;
    }
  }

  async deliverReminders(userId, deviceId) {
    const latest = this.store.getDevice(userId, deviceId);
    if (!latest) return '';
    const now = this.now();
    try {
      const overlay = this.getSyncOverlay(userId);
      const reminders = collectReminders(latest, now, overlay);
      if (reminders.length === 0) return '';
      const delivery = await this.deliverBatch(latest, reminders, now);
      if (delivery.throttled) return INVALID_TOKEN_THROTTLED_MESSAGE;
      const sentIds = new Set(Array.isArray(delivery.sentIds) ? delivery.sentIds : []);
      const failedIds = Array.isArray(delivery.failedIds) ? delivery.failedIds : [];
      const errorMessage = failedIds.length > 0 ? safeErrorMessage(delivery.error) : '';
      const ts = this.now();
      this.store.updateDevice(userId, deviceId, (current) => {
        const sent = current.reminderState && current.reminderState.sent ? current.reminderState.sent : {};
        for (const item of reminders) {
          if (sentIds.has(item.id)) sent[item.id] = now;
        }
        current.reminderState = { sent: pruneSent(sent, now) };
        if (delivery && delivery.invalidToken === true) {
          current.tokenInvalidatedAt = ts;
        }
        current.pushError = errorMessage;
      }, ts);
      return errorMessage;
    } catch (error) {
      const errorMessage = safeErrorMessage(error);
      const ts = this.now();
      this.store.updateDevice(userId, deviceId, (current) => {
        if (error && error.invalidToken === true) {
          current.tokenInvalidatedAt = ts;
        }
        current.pushError = errorMessage;
      }, ts);
      return errorMessage;
    }
  }

  async pollUtilities(userId, deviceId) {
    const pending = [];
    for (const source of ['electricity', 'water']) {
      const device = this.store.getDevice(userId, deviceId);
      if (!device) return pending;
      const waterCookie = device.sessions.water;
      const enabled = source === 'electricity'
        ? device.utility.electricityAccount && device.utility.notifyElectricityLowBalance
        : waterCookie && device.utility.notifyWaterBill;
      if (!enabled) {
        this.store.updateDevice(userId, deviceId, (current) => {
          current.sources[source] = {
            ...current.sources[source],
            initialized: false,
            knownIds: [],
            itemCount: 0,
            lastError: '',
            sessionExpired: false,
            sessionExpiryNotifiedAt: 0,
          };
        }, this.now());
        continue;
      }
      try {
        let items;
        if (source === 'electricity') {
          const rooms = await this.platforms.fetchElectricity(device.utility.electricityAccount);
          items = rooms.filter((room) => room.odd < device.utility.electricityLowThreshold).map((room) => ({
            ...room,
            kind: 'electricity',
            id: `electricity:${room.roomVerify}`,
            threshold: device.utility.electricityLowThreshold,
          }));
        } else {
          const bills = await this.platforms.fetchWaterBills(waterCookie);
          items = bills.map((bill) => ({
            ...bill,
            kind: 'water',
            id: `water:${bill.sequence}|${bill.waterType}|${bill.startDate}|${bill.endDate}`,
          }));
        }
        const deviceNow = this.store.getDevice(userId, deviceId);
        if (!deviceNow) return pending;
        if (source === 'water' && deviceNow.sessions.water !== waterCookie) continue;
        const previous = deviceNow.sources[source];
        const fresh = previous.initialized ? items.filter((item) => !previous.knownIds.includes(item.id)) : [];
        const knownIds = previous.initialized
          ? items.filter((item) => previous.knownIds.includes(item.id)).map((item) => item.id)
          : items.map((item) => item.id);
        const ts = this.now();
        this.store.updateDevice(userId, deviceId, (current) => {
          if (source === 'water' && current.sessions.water !== waterCookie) return;
          current.sources[source] = {
            ...current.sources[source],
            initialized: true,
            knownIds,
            lastAttemptAt: ts,
            lastSuccessAt: ts,
            lastError: '',
            itemCount: items.length,
            sessionExpired: false,
            sessionExpiryNotifiedAt: 0,
          };
        }, ts);
        if (fresh.length > 0) pending.push({ source, items: fresh });
      } catch (error) {
        const ts = this.now();
        this.store.updateDevice(userId, deviceId, (current) => {
          if (source === 'water' && current.sessions.water !== waterCookie) return;
          current.sources[source] = {
            ...current.sources[source],
            lastAttemptAt: ts,
            lastError: safeErrorMessage(error),
            sessionExpired: source === 'water' &&
              (isSessionExpired(error) || current.sources[source].sessionExpired),
          };
        }, ts);
      }
    }
    return pending;
  }

  async pollAll() {
    if (this.running || this.stopped) return;
    this.running = true;
    const runPromise = (async () => {
      try {
        const keys = typeof this.store.listEnabledDeviceKeys === 'function'
          ? this.store.listEnabledDeviceKeys()
          : this.store.listAllDeviceKeys();
        let cursor = 0;
        const workerCount = Math.min(this.concurrency, keys.length);
        const workers = [];
        for (let index = 0; index < workerCount; index++) {
          workers.push((async () => {
            while (!this.stopped) {
              const nextIndex = cursor++;
              if (nextIndex >= keys.length) break;
              const { userId, deviceId } = keys[nextIndex];
              try {
                await this.pollDevice(userId, deviceId);
              } catch (error) {
                console.error(`[poller] 设备轮询失败（${userId}/${deviceId}）：${safeErrorMessage(error)}`);
              }
            }
          })());
        }
        await Promise.all(workers);
      } finally {
        this.running = false;
        this.activeRun = null;
      }
    })();
    this.activeRun = runPromise;
    return runPromise;
  }

  start(intervalMs) {
    this.stopped = false;
    const run = async () => {
      await this.pollAll();
      if (!this.stopped) {
        this.timer = setTimeout(run, intervalMs);
        this.timer.unref();
      }
    };
    run().catch((error) => console.error(`[poller] ${safeErrorMessage(error)}`));
  }

  stop() {
    this.stopped = true;
    if (this.timer) clearTimeout(this.timer);
    this.timer = null;
    return this.activeRun ? this.activeRun.catch(() => {}) : Promise.resolve();
  }
}

module.exports = { Poller, uniqueItems, isSessionExpired, safeErrorMessage };
