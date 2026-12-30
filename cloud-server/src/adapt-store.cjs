'use strict';

const crypto = require('node:crypto');
const zlib = require('node:zlib');

const VALID_CATEGORIES = new Set(['schedule', 'exam', 'grade', 'other']);
const VALID_STATUSES = new Set(['pending', 'in_progress', 'done', 'ignored']);
const MAX_HTML_CHARS = 1_200_000;

function trimText(value, maxLen) {
  const s = String(value ?? '').trim();
  return s.length > maxLen ? s.slice(0, maxLen) : s;
}

function buildTicketNo(nowMs) {
  const d = new Date(nowMs);
  const y = d.getFullYear();
  const m = String(d.getMonth() + 1).padStart(2, '0');
  const day = String(d.getDate()).padStart(2, '0');
  const rand = crypto.randomBytes(3).toString('hex').toUpperCase();
  return `AD-${y}${m}${day}-${rand}`;
}

/**
 * 服务端兜底 URL 清洗：剥离查询参数与片段，仅保留 scheme://host/path，防止意外携带登录票据。
 */
function sanitizePageUrl(rawUrl) {
  const text = trimText(rawUrl, 512);
  if (!text) return '';
  try {
    const parsed = new URL(text);
    if (parsed.protocol !== 'http:' && parsed.protocol !== 'https:') return '';
    return `${parsed.protocol}//${parsed.host}${parsed.pathname}`.slice(0, 400);
  } catch (_) {
    return text.split('?')[0].split('#')[0].slice(0, 400);
  }
}

/**
 * 服务端二次轻量脱敏：确保即使旧版或外部客户端漏脱敏，也不会把 Cookie / 身份证号 / 隐藏 CSRF 存盘。
 */
function serverSideSanitizeHtml(html) {
  let out = String(html ?? '');
  if (out.length > MAX_HTML_CHARS) {
    out = out.slice(0, MAX_HTML_CHARS) + '\n<!-- truncated by server -->';
  }
  out = out.replace(/((?:JSESSIONID|sessionid|csrftoken|CASTGC|MOD_AUTH_CAS|BIGipServer[^=]*)\s*=\s*)[A-Za-z0-9._\-]{8,}/gi, '$1[REDACTED]');
  out = out.replace(/(<input\b[^>]*name=["'](?:_csrf|csrf_token|__VIEWSTATE|__EVENTVALIDATION|authenticity_token|token|ticket)["'][^>]*value=["'])([^"']+)(["'])/gi, '$1[REDACTED]$3');
  out = out.replace(/\b([1-9]\d{5}(?:19|20)\d{2}(?:0[1-9]|1[0-2])(?:0[1-9]|[12]\d|3[01])\d{3}[\dXx])\b/g, '[ID_REDACTED]');
  return out;
}

class AdaptFeedbackStore {
  constructor(db) {
    this.db = db;
  }

  create(input, { clientIp = '', nowMs = Date.now() } = {}) {
    const schoolName = trimText(input && input.schoolName, 120);
    if (!schoolName) {
      const err = new Error('请填写学校名称');
      err.statusCode = 400;
      throw err;
    }

    const rawCategory = trimText(input && input.category, 32).toLowerCase() || 'schedule';
    const category = VALID_CATEGORIES.has(rawCategory) ? rawCategory : 'other';

    const rawHtml = typeof (input && input.html) === 'string' ? input.html : '';
    const cleanedHtml = serverSideSanitizeHtml(rawHtml).trim();
    if (!cleanedHtml || cleanedHtml.length < 20) {
      const err = new Error('页面 HTML 内容为空或过短，请先在教务页打开目标页面后再抓取提交');
      err.statusCode = 400;
      throw err;
    }

    const htmlBuf = Buffer.from(cleanedHtml, 'utf8');
    const htmlGzip = zlib.gzipSync(htmlBuf, { level: 6 });

    const pageUrl = sanitizePageUrl(input && input.pageUrl);
    const parserNote = trimText(input && input.parserNote, 1000);
    const userNote = trimText(input && input.userNote, 1500);
    const contact = trimText(input && input.contact, 120);
    const appVersion = trimText(input && input.appVersion, 64);
    const platform = trimText(input && input.platform, 40);
    const redactionSummary = trimText(input && input.redactionSummary, 300);
    const frameCount = Math.max(1, Math.min(32, Number.parseInt(String(input && input.frameCount ? input.frameCount : 1), 10) || 1));

    const ticketNo = buildTicketNo(nowMs);
    const stmt = this.db.prepare(`
      INSERT INTO adapt_feedback (
        ticket_no, school_name, category, page_url, parser_note, user_note, contact,
        app_version, platform, html_gzip, html_size_bytes, frame_count, redaction_summary,
        status, admin_note, client_ip, created_at, updated_at
      ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, 'pending', '', ?, ?, ?)
    `);
    const info = stmt.run(
      ticketNo,
      schoolName,
      category,
      pageUrl,
      parserNote,
      userNote,
      contact,
      appVersion,
      platform,
      htmlGzip,
      htmlBuf.length,
      frameCount,
      redactionSummary,
      trimText(clientIp, 64),
      nowMs,
      nowMs
    );

    return {
      id: Number(info.lastInsertRowid),
      ticketNo,
      schoolName,
      category,
      pageUrl,
      htmlSizeBytes: htmlBuf.length,
      compressedBytes: htmlGzip.length,
      status: 'pending',
      createdAt: nowMs,
    };
  }

  getSummaryCounts() {
    const rows = this.db.prepare(`
      SELECT status, COUNT(*) AS cnt FROM adapt_feedback GROUP BY status
    `).all();
    const counts = { total: 0, pending: 0, in_progress: 0, done: 0, ignored: 0 };
    for (const r of rows) {
      const c = Number(r.cnt) || 0;
      counts.total += c;
      if (r.status in counts) counts[r.status] = c;
    }
    return counts;
  }

  list({ status = '', category = '', q = '', limit = 50, offset = 0 } = {}) {
    const where = [];
    const params = [];

    const st = trimText(status, 32).toLowerCase();
    if (st && st !== 'all' && VALID_STATUSES.has(st)) {
      where.push('status = ?');
      params.push(st);
    }

    const cat = trimText(category, 32).toLowerCase();
    if (cat && cat !== 'all' && VALID_CATEGORIES.has(cat)) {
      where.push('category = ?');
      params.push(cat);
    }

    const keyword = trimText(q, 100);
    if (keyword) {
      where.push('(school_name LIKE ? OR ticket_no LIKE ? OR page_url LIKE ? OR user_note LIKE ? OR admin_note LIKE ?)');
      const like = `%${keyword}%`;
      params.push(like, like, like, like, like);
    }

    const whereSql = where.length > 0 ? `WHERE ${where.join(' AND ')}` : '';
    const safeLimit = Math.max(1, Math.min(200, Number.parseInt(String(limit), 10) || 50));
    const safeOffset = Math.max(0, Number.parseInt(String(offset), 10) || 0);

    const totalRow = this.db.prepare(`SELECT COUNT(*) AS cnt FROM adapt_feedback ${whereSql}`).get(...params);
    const rows = this.db.prepare(`
      SELECT id, ticket_no, school_name, category, page_url, parser_note, user_note, contact,
             app_version, platform, html_size_bytes, length(html_gzip) AS compressed_bytes,
             frame_count, redaction_summary, status, admin_note, client_ip, created_at, updated_at
      FROM adapt_feedback
      ${whereSql}
      ORDER BY created_at DESC, id DESC
      LIMIT ? OFFSET ?
    `).all(...params, safeLimit, safeOffset);

    return {
      total: Number(totalRow && totalRow.cnt) || 0,
      counts: this.getSummaryCounts(),
      items: rows.map(mapMetaRow),
    };
  }

  getById(id, { includeHtml = true } = {}) {
    const numId = Number.parseInt(String(id), 10);
    if (!Number.isFinite(numId) || numId <= 0) return null;

    const row = this.db.prepare(`
      SELECT id, ticket_no, school_name, category, page_url, parser_note, user_note, contact,
             app_version, platform, html_gzip, html_size_bytes, length(html_gzip) AS compressed_bytes,
             frame_count, redaction_summary, status, admin_note, client_ip, created_at, updated_at
      FROM adapt_feedback
      WHERE id = ?
    `).get(numId);
    if (!row) return null;

    const item = mapMetaRow(row);
    if (includeHtml) {
      const buf = Buffer.isBuffer(row.html_gzip) ? row.html_gzip : Buffer.from(row.html_gzip);
      item.html = zlib.gunzipSync(buf).toString('utf8');
    }
    return item;
  }

  getByTicketNo(ticketNo) {
    const clean = trimText(ticketNo, 64).toUpperCase();
    if (!/^AD-\d{8}-[0-9A-F]{6}$/.test(clean)) return null;

    const row = this.db.prepare(`
      SELECT id, ticket_no, school_name, category, page_url, parser_note, user_note, contact,
             app_version, platform, html_size_bytes, length(html_gzip) AS compressed_bytes,
             frame_count, redaction_summary, status, admin_note, client_ip, created_at, updated_at
      FROM adapt_feedback
      WHERE ticket_no = ?
    `).get(clean);
    return row ? mapMetaRow(row) : null;
  }

  update(id, { status, adminNote }, nowMs = Date.now()) {
    const numId = Number.parseInt(String(id), 10);
    if (!Number.isFinite(numId) || numId <= 0) return null;

    const existing = this.getById(numId, { includeHtml: false });
    if (!existing) return null;

    let nextStatus = existing.status;
    if (status !== undefined) {
      const st = trimText(status, 32).toLowerCase();
      if (!VALID_STATUSES.has(st)) {
        const err = new Error('无效的状态值（允许：pending / in_progress / done / ignored）');
        err.statusCode = 400;
        throw err;
      }
      nextStatus = st;
    }

    const nextAdminNote = adminNote !== undefined ? trimText(adminNote, 2000) : existing.adminNote;
    this.db.prepare(`
      UPDATE adapt_feedback
      SET status = ?, admin_note = ?, updated_at = ?
      WHERE id = ?
    `).run(nextStatus, nextAdminNote, nowMs, numId);

    return this.getById(numId, { includeHtml: false });
  }

  remove(id) {
    const numId = Number.parseInt(String(id), 10);
    if (!Number.isFinite(numId) || numId <= 0) return false;
    const info = this.db.prepare('DELETE FROM adapt_feedback WHERE id = ?').run(numId);
    return Number(info.changes) > 0;
  }
}

function mapMetaRow(row) {
  return {
    id: Number(row.id),
    ticketNo: String(row.ticket_no || ''),
    schoolName: String(row.school_name || ''),
    category: String(row.category || 'schedule'),
    pageUrl: String(row.page_url || ''),
    parserNote: String(row.parser_note || ''),
    userNote: String(row.user_note || ''),
    contact: String(row.contact || ''),
    appVersion: String(row.app_version || ''),
    platform: String(row.platform || ''),
    htmlSizeBytes: Number(row.html_size_bytes) || 0,
    compressedBytes: Number(row.compressed_bytes) || 0,
    frameCount: Number(row.frame_count) || 1,
    redactionSummary: String(row.redaction_summary || ''),
    status: String(row.status || 'pending'),
    adminNote: String(row.admin_note || ''),
    clientIp: String(row.client_ip || ''),
    createdAt: Number(row.created_at) || 0,
    updatedAt: Number(row.updated_at) || 0,
  };
}

module.exports = {
  AdaptFeedbackStore,
  VALID_CATEGORIES,
  VALID_STATUSES,
  sanitizePageUrl,
  serverSideSanitizeHtml,
};
