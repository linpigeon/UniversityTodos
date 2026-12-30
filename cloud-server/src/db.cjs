'use strict';

const fs = require('node:fs');
const path = require('node:path');
const { DatabaseSync } = require('node:sqlite');

function ensureColumn(db, tableName, columnName, columnDef) {
  const cols = db.prepare(`PRAGMA table_info(${tableName})`).all();
  if (!cols.some((c) => String(c.name) === columnName)) {
    db.exec(`ALTER TABLE ${tableName} ADD COLUMN ${columnName} ${columnDef}`);
  }
}

/**
 * 打开并初始化统一 SQLite 数据库（无损兼容旧 sync.db / cloud.db，
 * 自动增量补齐 device_sessions 新列及 registration_tickets / device_pair_codes 表）。
 */
function openDatabase(dbPath) {
  if (dbPath !== ':memory:') {
    fs.mkdirSync(path.dirname(dbPath), { recursive: true });
  }
  const db = new DatabaseSync(dbPath);
  db.exec(`
    PRAGMA journal_mode = WAL;
    PRAGMA synchronous = NORMAL;
    PRAGMA busy_timeout = 5000;

    CREATE TABLE IF NOT EXISTS user_cursors (
      user_id TEXT PRIMARY KEY,
      current_rev INTEGER NOT NULL DEFAULT 0,
      updated_at_ms INTEGER NOT NULL DEFAULT 0
    );

    CREATE TABLE IF NOT EXISTS sync_records (
      user_id TEXT NOT NULL,
      kind TEXT NOT NULL,
      record_id TEXT NOT NULL,
      rev INTEGER NOT NULL,
      updated_at_ms INTEGER NOT NULL,
      updated_by TEXT NOT NULL,
      deleted INTEGER NOT NULL DEFAULT 0,
      payload_json TEXT,
      PRIMARY KEY (user_id, kind, record_id)
    );

    CREATE INDEX IF NOT EXISTS idx_sync_records_user_rev
      ON sync_records (user_id, rev);

    CREATE TABLE IF NOT EXISTS push_devices (
      user_id TEXT NOT NULL,
      device_id TEXT NOT NULL,
      credentials_enc TEXT NOT NULL,
      term INTEGER NOT NULL,
      university_id INTEGER NOT NULL,
      created_at INTEGER NOT NULL,
      updated_at INTEGER NOT NULL,
      last_poll_at INTEGER NOT NULL DEFAULT 0,
      push_error TEXT NOT NULL DEFAULT '',
      token_invalidated_at INTEGER NOT NULL DEFAULT 0,
      reminder_state_json TEXT NOT NULL,
      sources_json TEXT NOT NULL,
      push_enabled INTEGER NOT NULL DEFAULT 1,
      push_category TEXT NOT NULL DEFAULT 'auto',
      PRIMARY KEY (user_id, device_id)
    );

    CREATE INDEX IF NOT EXISTS idx_push_devices_user
      ON push_devices (user_id);

    CREATE TABLE IF NOT EXISTS users (
      user_id TEXT PRIMARY KEY,
      password_hash TEXT NOT NULL,
      role TEXT NOT NULL DEFAULT 'user',
      status TEXT NOT NULL DEFAULT 'pending',
      display_name TEXT NOT NULL DEFAULT '',
      note TEXT NOT NULL DEFAULT '',
      created_at INTEGER NOT NULL,
      updated_at INTEGER NOT NULL,
      approved_at INTEGER NOT NULL DEFAULT 0,
      approved_by TEXT NOT NULL DEFAULT ''
    );

    CREATE TABLE IF NOT EXISTS device_sessions (
      token_hash TEXT PRIMARY KEY,
      user_id TEXT NOT NULL,
      device_id TEXT NOT NULL,
      device_name TEXT NOT NULL DEFAULT '',
      platform TEXT NOT NULL DEFAULT 'unknown',
      os_info TEXT NOT NULL DEFAULT '',
      app_version TEXT NOT NULL DEFAULT '',
      user_agent TEXT NOT NULL DEFAULT '',
      created_at INTEGER NOT NULL,
      last_seen_at INTEGER NOT NULL,
      last_ip TEXT NOT NULL DEFAULT '',
      revoked_at INTEGER NOT NULL DEFAULT 0
    );

    CREATE INDEX IF NOT EXISTS idx_device_sessions_user
      ON device_sessions (user_id, revoked_at);

    CREATE UNIQUE INDEX IF NOT EXISTS idx_device_sessions_active_user_device
      ON device_sessions (user_id, device_id) WHERE revoked_at = 0;

    CREATE TABLE IF NOT EXISTS registration_tickets (
      ticket_hash TEXT PRIMARY KEY,
      user_id TEXT NOT NULL,
      device_id TEXT NOT NULL,
      device_name TEXT NOT NULL DEFAULT '',
      platform TEXT NOT NULL DEFAULT 'unknown',
      os_info TEXT NOT NULL DEFAULT '',
      app_version TEXT NOT NULL DEFAULT '',
      user_agent TEXT NOT NULL DEFAULT '',
      created_ip TEXT NOT NULL DEFAULT '',
      created_at INTEGER NOT NULL,
      expires_at INTEGER NOT NULL,
      consumed_at INTEGER NOT NULL DEFAULT 0,
      revoked_reason TEXT NOT NULL DEFAULT ''
    );

    CREATE INDEX IF NOT EXISTS idx_registration_tickets_user
      ON registration_tickets (user_id);

    CREATE TABLE IF NOT EXISTS device_pair_codes (
      code_hash TEXT PRIMARY KEY,
      user_id TEXT NOT NULL,
      created_by_device_id TEXT NOT NULL DEFAULT '',
      created_at INTEGER NOT NULL,
      expires_at INTEGER NOT NULL,
      consumed_at INTEGER NOT NULL DEFAULT 0,
      consumed_by_device_id TEXT NOT NULL DEFAULT ''
    );

    CREATE INDEX IF NOT EXISTS idx_device_pair_codes_user
      ON device_pair_codes (user_id, consumed_at);

    CREATE TABLE IF NOT EXISTS user_avatars (
      user_id TEXT PRIMARY KEY,
      mime_type TEXT NOT NULL,
      data BLOB NOT NULL,
      size_bytes INTEGER NOT NULL,
      etag TEXT NOT NULL,
      updated_at INTEGER NOT NULL
    );

    CREATE TABLE IF NOT EXISTS notification_inbox (
      seq INTEGER PRIMARY KEY AUTOINCREMENT,
      user_id TEXT NOT NULL,
      source_device_id TEXT NOT NULL DEFAULT '',
      item_id TEXT NOT NULL,
      kind TEXT NOT NULL DEFAULT 'homework',
      title TEXT NOT NULL,
      body TEXT NOT NULL,
      created_at INTEGER NOT NULL
    );

    CREATE INDEX IF NOT EXISTS idx_notification_inbox_user_seq
      ON notification_inbox (user_id, seq);

    CREATE TABLE IF NOT EXISTS adapt_feedback (
      id INTEGER PRIMARY KEY AUTOINCREMENT,
      ticket_no TEXT NOT NULL UNIQUE,
      school_name TEXT NOT NULL,
      category TEXT NOT NULL DEFAULT 'schedule',
      page_url TEXT NOT NULL DEFAULT '',
      parser_note TEXT NOT NULL DEFAULT '',
      user_note TEXT NOT NULL DEFAULT '',
      contact TEXT NOT NULL DEFAULT '',
      app_version TEXT NOT NULL DEFAULT '',
      platform TEXT NOT NULL DEFAULT '',
      html_gzip BLOB NOT NULL,
      html_size_bytes INTEGER NOT NULL DEFAULT 0,
      frame_count INTEGER NOT NULL DEFAULT 1,
      redaction_summary TEXT NOT NULL DEFAULT '',
      status TEXT NOT NULL DEFAULT 'pending',
      admin_note TEXT NOT NULL DEFAULT '',
      client_ip TEXT NOT NULL DEFAULT '',
      created_at INTEGER NOT NULL,
      updated_at INTEGER NOT NULL
    );

    CREATE INDEX IF NOT EXISTS idx_adapt_feedback_status_created
      ON adapt_feedback (status, created_at DESC);

    CREATE TABLE IF NOT EXISTS academic_rules_packs (
      id INTEGER PRIMARY KEY AUTOINCREMENT,
      rules_version TEXT NOT NULL UNIQUE,
      schema_version INTEGER NOT NULL DEFAULT 1,
      changelog TEXT NOT NULL DEFAULT '',
      pack_json TEXT NOT NULL,
      sha256 TEXT NOT NULL,
      extra_schools_count INTEGER NOT NULL DEFAULT 0,
      alias_rules_count INTEGER NOT NULL DEFAULT 0,
      scripts_count INTEGER NOT NULL DEFAULT 0,
      published_by TEXT NOT NULL DEFAULT '',
      created_at INTEGER NOT NULL
    );

    CREATE INDEX IF NOT EXISTS idx_academic_rules_packs_created
      ON academic_rules_packs (created_at DESC, id DESC);

    CREATE TABLE IF NOT EXISTS adapt_ai_jobs (
      id INTEGER PRIMARY KEY AUTOINCREMENT,
      ticket_id INTEGER NOT NULL,
      ticket_no TEXT NOT NULL DEFAULT '',
      school_name TEXT NOT NULL DEFAULT '',
      status TEXT NOT NULL DEFAULT 'running',
      model TEXT NOT NULL DEFAULT '',
      trigger_mode TEXT NOT NULL DEFAULT 'auto',
      detected_system TEXT NOT NULL DEFAULT '',
      strategy TEXT NOT NULL DEFAULT '',
      confidence REAL NOT NULL DEFAULT 0,
      analysis_summary TEXT NOT NULL DEFAULT '',
      reasoning_excerpt TEXT NOT NULL DEFAULT '',
      patch_json TEXT NOT NULL DEFAULT '',
      verification_json TEXT NOT NULL DEFAULT '',
      published_rules_version TEXT NOT NULL DEFAULT '',
      published_pack_id INTEGER NOT NULL DEFAULT 0,
      error_message TEXT NOT NULL DEFAULT '',
      attempts INTEGER NOT NULL DEFAULT 0,
      prompt_tokens INTEGER NOT NULL DEFAULT 0,
      completion_tokens INTEGER NOT NULL DEFAULT 0,
      elapsed_ms INTEGER NOT NULL DEFAULT 0,
      created_at INTEGER NOT NULL,
      updated_at INTEGER NOT NULL
    );

    CREATE INDEX IF NOT EXISTS idx_adapt_ai_jobs_ticket_created
      ON adapt_ai_jobs (ticket_id, created_at DESC, id DESC);

    CREATE TABLE IF NOT EXISTS adapt_settings (
      key TEXT PRIMARY KEY,
      value_json TEXT NOT NULL,
      updated_by TEXT NOT NULL DEFAULT '',
      updated_at INTEGER NOT NULL
    );
  `);

  // 无损升级既有表结构
  ensureColumn(db, 'users', 'subtitle', "TEXT NOT NULL DEFAULT ''");
  ensureColumn(db, 'users', 'avatar_updated_at', 'INTEGER NOT NULL DEFAULT 0');
  ensureColumn(db, 'device_sessions', 'os_info', "TEXT NOT NULL DEFAULT ''");
  ensureColumn(db, 'device_sessions', 'app_version', "TEXT NOT NULL DEFAULT ''");
  ensureColumn(db, 'device_sessions', 'user_agent', "TEXT NOT NULL DEFAULT ''");
  ensureColumn(db, 'push_devices', 'push_enabled', 'INTEGER NOT NULL DEFAULT 1');
  ensureColumn(db, 'push_devices', 'push_category', "TEXT NOT NULL DEFAULT 'auto'");

  return db;
}

module.exports = { openDatabase };
