'use strict';

const crypto = require('node:crypto');

const MAX_PACK_JSON_BYTES = 2 * 1024 * 1024; // 2 MB

function trimText(value, maxLen) {
  const s = String(value ?? '').trim();
  return s.length > maxLen ? s.slice(0, maxLen) : s;
}

function normalizeAliasesMap(raw) {
  const out = {};
  if (!raw || typeof raw !== 'object' || Array.isArray(raw)) return out;
  for (const [key, val] of Object.entries(raw)) {
    const k = trimText(key, 48);
    if (!k || !Array.isArray(val)) continue;
    const cleaned = [];
    const seen = new Set();
    for (const item of val) {
      const s = trimText(item, 64);
      if (s && !seen.has(s)) {
        seen.add(s);
        cleaned.push(s);
      }
    }
    if (cleaned.length > 0) out[k] = cleaned;
  }
  return out;
}

function normalizeExtraSchools(raw) {
  if (!Array.isArray(raw)) return [];
  const out = [];
  for (const s of raw) {
    if (!s || typeof s !== 'object') continue;
    const id = trimText(s.id, 80);
    const name = trimText(s.name, 120);
    if (!id || !name) continue;
    const initial = trimText(s.initial, 8);
    const resourceFolder = trimText(s.resourceFolder, 120);
    const adapters = [];
    if (Array.isArray(s.adapters)) {
      for (const a of s.adapters) {
        if (!a || typeof a !== 'object') continue;
        adapters.push({
          adapterId: trimText(a.adapterId, 100) || id,
          adapterName: trimText(a.adapterName, 120) || name,
          category: trimText(a.category, 40) || 'BACHELOR_AND_ASSOCIATE',
          assetJsPath: trimText(a.assetJsPath, 200),
          importUrl: trimText(a.importUrl, 400),
          description: trimText(a.description, 500),
          maintainer: trimText(a.maintainer, 80),
          repo: trimText(a.repo, 120),
          inlineScript: typeof a.inlineScript === 'string' ? a.inlineScript.slice(0, 120_000) : '',
        });
      }
    }
    if (adapters.length > 0) {
      out.push({ id, name, initial, resourceFolder, adapters });
    }
  }
  return out;
}

function normalizeSchoolAcademicScripts(raw) {
  if (!Array.isArray(raw)) return [];
  const out = [];
  for (const item of raw) {
    if (!item || typeof item !== 'object') continue;
    const hostPattern = trimText(item.hostPattern, 160).toLowerCase();
    const schoolName = trimText(item.schoolName, 120);
    if (!hostPattern) continue;
    out.push({
      id: trimText(item.id, 80) || hostPattern,
      schoolName,
      hostPattern,
      examPagePath: trimText(item.examPagePath, 240),
      gradePagePath: trimText(item.gradePagePath, 240),
      examScript: typeof item.examScript === 'string' ? item.examScript.slice(0, 120_000) : '',
      gradeScript: typeof item.gradeScript === 'string' ? item.gradeScript.slice(0, 120_000) : '',
      note: trimText(item.note, 300),
    });
  }
  return out;
}

function countAliasItems(examAliases, gradeAliases) {
  let n = 0;
  for (const list of Object.values(examAliases)) n += list.length;
  for (const list of Object.values(gradeAliases)) n += list.length;
  return n;
}

function defaultBaselinePack() {
  const pack = {
    schemaVersion: 1,
    rulesVersion: '2026.12.22.0',
    updatedAt: '2026-12-22T00:00:00Z',
    changelog: '初始内置基线（已含全国 474 所高校索引与六大教务考试/成绩通用识别）',
    extraSchools: [],
    examHeaderAliases: {},
    gradeHeaderAliases: {},
    schoolAcademicScripts: [],
  };
  const json = JSON.stringify(pack);
  const sha256 = crypto.createHash('sha256').update(json, 'utf8').digest('hex');
  return {
    id: 0,
    rulesVersion: pack.rulesVersion,
    schemaVersion: 1,
    changelog: pack.changelog,
    sha256,
    extraSchoolsCount: 0,
    aliasRulesCount: 0,
    scriptsCount: 0,
    publishedBy: 'builtin',
    createdAt: 0,
    pack,
    packJson: json,
  };
}

class AcademicRulesStore {
  constructor(db) {
    this.db = db;
  }

  getLatest() {
    const row = this.db.prepare(`
      SELECT id, rules_version, schema_version, changelog, pack_json, sha256,
             extra_schools_count, alias_rules_count, scripts_count, published_by, created_at
      FROM academic_rules_packs
      ORDER BY created_at DESC, id DESC
      LIMIT 1
    `).get();
    if (!row) return defaultBaselinePack();

    let pack = null;
    try {
      pack = JSON.parse(row.pack_json);
    } catch (_) {
      return defaultBaselinePack();
    }
    return {
      id: Number(row.id),
      rulesVersion: String(row.rules_version),
      schemaVersion: Number(row.schema_version) || 1,
      changelog: String(row.changelog || ''),
      sha256: String(row.sha256 || ''),
      extraSchoolsCount: Number(row.extra_schools_count) || 0,
      aliasRulesCount: Number(row.alias_rules_count) || 0,
      scriptsCount: Number(row.scripts_count) || 0,
      publishedBy: String(row.published_by || ''),
      createdAt: Number(row.created_at) || 0,
      pack,
      packJson: String(row.pack_json),
    };
  }

  listHistory(limit = 20) {
    const safeLimit = Math.max(1, Math.min(100, Number.parseInt(String(limit), 10) || 20));
    const rows = this.db.prepare(`
      SELECT id, rules_version, schema_version, changelog, sha256,
             extra_schools_count, alias_rules_count, scripts_count, published_by, created_at
      FROM academic_rules_packs
      ORDER BY created_at DESC, id DESC
      LIMIT ?
    `).all(safeLimit);

    return rows.map((row) => ({
      id: Number(row.id),
      rulesVersion: String(row.rules_version),
      schemaVersion: Number(row.schema_version) || 1,
      changelog: String(row.changelog || ''),
      sha256: String(row.sha256 || ''),
      extraSchoolsCount: Number(row.extra_schools_count) || 0,
      aliasRulesCount: Number(row.alias_rules_count) || 0,
      scriptsCount: Number(row.scripts_count) || 0,
      publishedBy: String(row.published_by || ''),
      createdAt: Number(row.created_at) || 0,
    }));
  }

  publish(input, { publishedBy = 'admin', nowMs = Date.now() } = {}) {
    if (!input || typeof input !== 'object') {
      const err = new Error('无效的资源包请求体');
      err.statusCode = 400;
      throw err;
    }

    const rulesVersion = trimText(input.rulesVersion, 64);
    if (!rulesVersion || !/^[A-Za-z0-9._\-]{3,64}$/.test(rulesVersion)) {
      const err = new Error('rulesVersion 格式无效（例如 2026.12.22.1）');
      err.statusCode = 400;
      throw err;
    }

    const changelog = trimText(input.changelog, 1500);
    const extraSchools = normalizeExtraSchools(input.extraSchools);
    const examHeaderAliases = normalizeAliasesMap(input.examHeaderAliases);
    const gradeHeaderAliases = normalizeAliasesMap(input.gradeHeaderAliases);
    const schoolAcademicScripts = normalizeSchoolAcademicScripts(input.schoolAcademicScripts);

    const pack = {
      schemaVersion: 1,
      rulesVersion,
      updatedAt: new Date(nowMs).toISOString(),
      changelog,
      extraSchools,
      examHeaderAliases,
      gradeHeaderAliases,
      schoolAcademicScripts,
    };

    const packJson = JSON.stringify(pack);
    if (Buffer.byteLength(packJson, 'utf8') > MAX_PACK_JSON_BYTES) {
      const err = new Error('资源包体积超过 2 MB 上限');
      err.statusCode = 413;
      throw err;
    }

    const sha256 = crypto.createHash('sha256').update(packJson, 'utf8').digest('hex');
    const extraSchoolsCount = extraSchools.length;
    const aliasRulesCount = countAliasItems(examHeaderAliases, gradeHeaderAliases);
    const scriptsCount = schoolAcademicScripts.length;

    try {
      const info = this.db.prepare(`
        INSERT INTO academic_rules_packs (
          rules_version, schema_version, changelog, pack_json, sha256,
          extra_schools_count, alias_rules_count, scripts_count, published_by, created_at
        ) VALUES (?, 1, ?, ?, ?, ?, ?, ?, ?, ?)
      `).run(
        rulesVersion,
        changelog,
        packJson,
        sha256,
        extraSchoolsCount,
        aliasRulesCount,
        scriptsCount,
        trimText(publishedBy, 64),
        nowMs
      );
      return {
        id: Number(info.lastInsertRowid),
        rulesVersion,
        schemaVersion: 1,
        changelog,
        sha256,
        extraSchoolsCount,
        aliasRulesCount,
        scriptsCount,
        publishedBy: trimText(publishedBy, 64),
        createdAt: nowMs,
        pack,
      };
    } catch (err) {
      if (String(err && err.message || '').includes('UNIQUE')) {
        const dup = new Error(`版本号 ${rulesVersion} 已存在，请递增版本号（如末尾 +1）`);
        dup.statusCode = 409;
        throw dup;
      }
      throw err;
    }
  }

  remove(id) {
    const numId = Number.parseInt(String(id), 10);
    if (!Number.isFinite(numId) || numId <= 0) return false;
    const info = this.db.prepare('DELETE FROM academic_rules_packs WHERE id = ?').run(numId);
    return Number(info.changes) > 0;
  }
}

module.exports = { AcademicRulesStore, defaultBaselinePack };
