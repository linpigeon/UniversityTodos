'use strict';

function trimText(value, maxLen) {
  const s = String(value ?? '').trim();
  return s.length > maxLen ? s.slice(0, maxLen) : s;
}

function safeJsonParse(raw, fallback = null) {
  if (!raw) return fallback;
  try {
    return JSON.parse(raw);
  } catch (_) {
    return fallback;
  }
}

class AdaptAiJobStore {
  constructor(db) {
    this.db = db;
  }

  createJob({
    ticketId,
    ticketNo = '',
    schoolName = '',
    model = 'deepseek-flash',
    triggerMode = 'auto',
    nowMs = Date.now(),
  }) {
    const info = this.db.prepare(`
      INSERT INTO adapt_ai_jobs (
        ticket_id, ticket_no, school_name, status, model, trigger_mode,
        detected_system, strategy, confidence, analysis_summary, reasoning_excerpt,
        patch_json, verification_json, published_rules_version, published_pack_id,
        error_message, attempts, prompt_tokens, completion_tokens, elapsed_ms,
        created_at, updated_at
      ) VALUES (?, ?, ?, 'running', ?, ?, '', '', 0, '', '', '', '', '', 0, '', 0, 0, 0, 0, ?, ?)
    `).run(
      Number(ticketId),
      trimText(ticketNo, 64),
      trimText(schoolName, 120),
      trimText(model, 80),
      trimText(triggerMode, 24),
      nowMs,
      nowMs
    );
    return this.getById(Number(info.lastInsertRowid));
  }

  updateJob(id, fields, nowMs = Date.now()) {
    const existing = this.getById(id);
    if (!existing) return null;

    const status = fields.status !== undefined ? trimText(fields.status, 32) : existing.status;
    const model = fields.model !== undefined ? trimText(fields.model, 80) : existing.model;
    const detectedSystem = fields.detectedSystem !== undefined ? trimText(fields.detectedSystem, 120) : existing.detectedSystem;
    const strategy = fields.strategy !== undefined ? trimText(fields.strategy, 40) : existing.strategy;
    const confidence = fields.confidence !== undefined ? (Number(fields.confidence) || 0) : existing.confidence;
    const analysisSummary = fields.analysisSummary !== undefined ? trimText(fields.analysisSummary, 2000) : existing.analysisSummary;
    const reasoningExcerpt = fields.reasoningExcerpt !== undefined ? trimText(fields.reasoningExcerpt, 3000) : existing.reasoningExcerpt;
    const patchJson = fields.patch !== undefined
      ? (fields.patch ? JSON.stringify(fields.patch) : '')
      : (existing.patch ? JSON.stringify(existing.patch) : '');
    const verificationJson = fields.verification !== undefined
      ? (fields.verification ? JSON.stringify(fields.verification) : '')
      : (existing.verification ? JSON.stringify(existing.verification) : '');
    const publishedRulesVersion = fields.publishedRulesVersion !== undefined
      ? trimText(fields.publishedRulesVersion, 64)
      : existing.publishedRulesVersion;
    const publishedPackId = fields.publishedPackId !== undefined
      ? (Number(fields.publishedPackId) || 0)
      : existing.publishedPackId;
    const errorMessage = fields.errorMessage !== undefined ? trimText(fields.errorMessage, 2000) : existing.errorMessage;
    const attempts = fields.attempts !== undefined ? (Number(fields.attempts) || 0) : existing.attempts;
    const promptTokens = fields.promptTokens !== undefined ? (Number(fields.promptTokens) || 0) : existing.promptTokens;
    const completionTokens = fields.completionTokens !== undefined ? (Number(fields.completionTokens) || 0) : existing.completionTokens;
    const elapsedMs = fields.elapsedMs !== undefined ? (Number(fields.elapsedMs) || 0) : existing.elapsedMs;

    this.db.prepare(`
      UPDATE adapt_ai_jobs
      SET status = ?, model = ?, detected_system = ?, strategy = ?, confidence = ?,
          analysis_summary = ?, reasoning_excerpt = ?, patch_json = ?, verification_json = ?,
          published_rules_version = ?, published_pack_id = ?, error_message = ?,
          attempts = ?, prompt_tokens = ?, completion_tokens = ?, elapsed_ms = ?, updated_at = ?
      WHERE id = ?
    `).run(
      status,
      model,
      detectedSystem,
      strategy,
      confidence,
      analysisSummary,
      reasoningExcerpt,
      patchJson,
      verificationJson,
      publishedRulesVersion,
      publishedPackId,
      errorMessage,
      attempts,
      promptTokens,
      completionTokens,
      elapsedMs,
      nowMs,
      Number(id)
    );
    return this.getById(id);
  }

  getById(id) {
    const numId = Number.parseInt(String(id), 10);
    if (!Number.isFinite(numId) || numId <= 0) return null;
    const row = this.db.prepare('SELECT * FROM adapt_ai_jobs WHERE id = ?').get(numId);
    return row ? mapRow(row) : null;
  }

  listByTicketId(ticketId, limit = 10) {
    const numId = Number.parseInt(String(ticketId), 10);
    if (!Number.isFinite(numId) || numId <= 0) return [];
    const safeLimit = Math.max(1, Math.min(50, Number.parseInt(String(limit), 10) || 10));
    const rows = this.db.prepare(`
      SELECT * FROM adapt_ai_jobs
      WHERE ticket_id = ?
      ORDER BY created_at DESC, id DESC
      LIMIT ?
    `).all(numId, safeLimit);
    return rows.map(mapRow);
  }

  getLatestByTicketId(ticketId) {
    const list = this.listByTicketId(ticketId, 1);
    return list.length > 0 ? list[0] : null;
  }

  getStats() {
    const rows = this.db.prepare(`
      SELECT status, COUNT(*) AS cnt FROM adapt_ai_jobs GROUP BY status
    `).all();
    const counts = { total: 0, running: 0, published: 0, verified_draft: 0, verification_failed: 0, failed: 0 };
    for (const r of rows) {
      const c = Number(r.cnt) || 0;
      counts.total += c;
      if (r.status in counts) counts[r.status] = c;
    }
    return counts;
  }
}

function mapRow(row) {
  return {
    id: Number(row.id),
    ticketId: Number(row.ticket_id),
    ticketNo: String(row.ticket_no || ''),
    schoolName: String(row.school_name || ''),
    status: String(row.status || ''),
    model: String(row.model || ''),
    triggerMode: String(row.trigger_mode || 'auto'),
    detectedSystem: String(row.detected_system || ''),
    strategy: String(row.strategy || ''),
    confidence: Number(row.confidence) || 0,
    analysisSummary: String(row.analysis_summary || ''),
    reasoningExcerpt: String(row.reasoning_excerpt || ''),
    patch: safeJsonParse(row.patch_json, null),
    verification: safeJsonParse(row.verification_json, null),
    publishedRulesVersion: String(row.published_rules_version || ''),
    publishedPackId: Number(row.published_pack_id) || 0,
    errorMessage: String(row.error_message || ''),
    attempts: Number(row.attempts) || 0,
    promptTokens: Number(row.prompt_tokens) || 0,
    completionTokens: Number(row.completion_tokens) || 0,
    elapsedMs: Number(row.elapsed_ms) || 0,
    createdAt: Number(row.created_at) || 0,
    updatedAt: Number(row.updated_at) || 0,
  };
}

module.exports = { AdaptAiJobStore };
