'use strict';

const DEFAULT_RETENTION_MS = 7 * 24 * 3600 * 1000; // 7 天
const DEFAULT_MAX_PER_USER = 200;
const DEDUP_WINDOW_MS = 10 * 60 * 1000; // 10 分钟内同 item_id 不重复入箱

/**
 * 判断通知是否属于单设备专属提醒（测试推送、平台 Cookie 过期提醒）。
 * 这类通知只应投递给触发它的设备，不应跨设备串台展示。
 */
function isDeviceScopedNotification(item) {
  if (!item || typeof item !== 'object') return false;
  const kind = String(item.kind || '').trim().toLowerCase();
  if (kind === 'sessionexpired') return true;
  const id = String(item.id || item.item_id || '').trim().toLowerCase();
  if (id.startsWith('test-push:')) return true;
  return false;
}

/**
 * 离线通知收件箱（SQLite 持久化）：
 * - 供安卓后台 JobScheduler / WorkManager 定时轻量拉取（GET /v1/notifications?since=<seq>）
 * - 也供桌面端/移动端重连补拉错过的云端通知
 * - 仅存脱敏后的标题与正文，不存任何平台 Cookie 或 Push Token
 */
class NotificationStore {
  /**
   * @param {import('node:sqlite').DatabaseSync} db
   * @param {{ retentionMs?: number, maxPerUser?: number }} [options]
   */
  constructor(db, options = {}) {
    this.db = db;
    this.retentionMs = Number.isFinite(options.retentionMs) ? Math.max(60_000, options.retentionMs) : DEFAULT_RETENTION_MS;
    this.maxPerUser = Number.isInteger(options.maxPerUser) ? Math.max(20, options.maxPerUser) : DEFAULT_MAX_PER_USER;

    this.stmtFindRecent = this.db.prepare(`
      SELECT seq, item_id, kind, title, body, source_device_id, created_at
      FROM notification_inbox
      WHERE user_id = ? AND item_id = ? AND created_at >= ?
      ORDER BY seq DESC
      LIMIT 1
    `);
    this.stmtFindRecentForDevice = this.db.prepare(`
      SELECT seq, item_id, kind, title, body, source_device_id, created_at
      FROM notification_inbox
      WHERE user_id = ? AND source_device_id = ? AND item_id = ? AND created_at >= ?
      ORDER BY seq DESC
      LIMIT 1
    `);
    this.stmtInsert = this.db.prepare(`
      INSERT INTO notification_inbox (user_id, source_device_id, item_id, kind, title, body, created_at)
      VALUES (?, ?, ?, ?, ?, ?, ?)
    `);
    this.stmtLatestSeq = this.db.prepare(`
      SELECT COALESCE(MAX(seq), 0) AS latest_seq
      FROM notification_inbox
      WHERE user_id = ?
    `);
    this.stmtListSince = this.db.prepare(`
      SELECT seq, item_id, kind, title, body, source_device_id, created_at
      FROM notification_inbox
      WHERE user_id = ? AND seq > ?
      ORDER BY seq ASC
      LIMIT ?
    `);
    this.stmtPruneExpired = this.db.prepare(`
      DELETE FROM notification_inbox
      WHERE user_id = ? AND created_at < ?
    `);
    this.stmtPruneOverflow = this.db.prepare(`
      DELETE FROM notification_inbox
      WHERE user_id = ? AND seq NOT IN (
        SELECT seq FROM notification_inbox WHERE user_id = ? ORDER BY seq DESC LIMIT ?
      )
    `);
    this.stmtPurgeUser = this.db.prepare('DELETE FROM notification_inbox WHERE user_id = ?');
  }

  /**
   * 将一批通知写入用户离线收件箱，返回带单调递增 seq 的记录列表。
   */
  append(userId, sourceDeviceId, items, nowMs = Date.now()) {
    if (!userId || !Array.isArray(items) || items.length === 0) return [];
    const saved = [];
    const srcDev = String(sourceDeviceId || '').slice(0, 128);
    const dedupCutoff = nowMs - DEDUP_WINDOW_MS;

    this.db.exec('BEGIN IMMEDIATE');
    try {
      for (const raw of items) {
        if (!raw || typeof raw !== 'object') continue;
        const itemId = String(raw.id || `note:${nowMs}:${saved.length}`).slice(0, 256);
        const kind = String(raw.kind || 'homework').slice(0, 64);
        const title = String(raw.title || '新提醒').slice(0, 120);
        const body = String(raw.body || '').slice(0, 500);
        if (!title && !body) continue;

        const scoped = isDeviceScopedNotification({ id: itemId, kind });
        const existing = scoped && srcDev
          ? this.stmtFindRecentForDevice.get(userId, srcDev, itemId, dedupCutoff)
          : this.stmtFindRecent.get(userId, itemId, dedupCutoff);
        if (existing) {
          saved.push({
            seq: Number(existing.seq),
            id: String(existing.item_id),
            kind: String(existing.kind),
            title: String(existing.title),
            body: String(existing.body),
            sourceDeviceId: String(existing.source_device_id || ''),
            createdAt: Number(existing.created_at) || nowMs,
          });
          continue;
        }

        const info = this.stmtInsert.run(userId, srcDev, itemId, kind, title, body, nowMs);
        saved.push({
          seq: Number(info.lastInsertRowid),
          id: itemId,
          kind,
          title,
          body,
          sourceDeviceId: srcDev,
          createdAt: nowMs,
        });
      }

      this.stmtPruneExpired.run(userId, nowMs - this.retentionMs);
      this.stmtPruneOverflow.run(userId, userId, this.maxPerUser);
      this.db.exec('COMMIT');
    } catch (err) {
      try { this.db.exec('ROLLBACK'); } catch (_) {}
      throw err;
    }
    return saved;
  }

  /**
   * 增量拉取用户收件箱中 seq > sinceSeq 的通知。
   * 当传入 options.deviceId 时，自动过滤掉归属其他设备的专属通知（测试推送 / 会话过期）。
   */
  listSince(userId, sinceSeq = 0, limit = 50, options = {}) {
    const cleanSince = Number.isInteger(sinceSeq) && sinceSeq > 0 ? sinceSeq : 0;
    const cleanLimit = Number.isInteger(limit) ? Math.min(100, Math.max(1, limit)) : 50;
    const targetDeviceId = typeof options.deviceId === 'string' ? options.deviceId.trim() : '';
    const latestRow = this.stmtLatestSeq.get(userId);
    const latestSeq = Number(latestRow && latestRow.latest_seq) || 0;
    const rows = this.stmtListSince.all(userId, cleanSince, cleanLimit);
    const items = rows
      .filter((row) => {
        if (!targetDeviceId) return true;
        if (!isDeviceScopedNotification(row)) return true;
        const srcDev = String(row.source_device_id || '').trim();
        return !srcDev || srcDev === targetDeviceId;
      })
      .map((row) => ({
        seq: Number(row.seq),
        id: String(row.item_id),
        kind: String(row.kind || 'homework'),
        title: String(row.title || ''),
        body: String(row.body || ''),
        sourceDeviceId: String(row.source_device_id || ''),
        createdAt: Number(row.created_at) || 0,
      }));
    return { latestSeq, items };
  }

  purgeUser(userId) {
    if (!userId) return 0;
    const info = this.stmtPurgeUser.run(userId);
    return Number(info.changes) || 0;
  }
}

module.exports = { NotificationStore, isDeviceScopedNotification };
