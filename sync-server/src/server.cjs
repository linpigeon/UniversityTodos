'use strict';

const http = require('node:http');
const crypto = require('node:crypto');
const path = require('node:path');
const { SyncStore } = require('./store.cjs');

const MAX_BODY_BYTES = 1024 * 1024; // 1 MB
const MAX_CHANGES_PER_SYNC = 500;
const DEVICE_ID_RE = /^[A-Za-z0-9._-]{1,128}$/;
const SSE_HEARTBEAT_MS = 25_000;
const MAX_SSE_CLIENTS_PER_USER = 32;

function parseTokens(env = process.env) {
  const entries = [];
  const multi = (env.SYNC_TOKENS || '').trim();
  if (multi) {
    for (const part of multi.split(',')) {
      const trimmed = part.trim();
      if (!trimmed) continue;
      const sep = trimmed.indexOf(':');
      if (sep > 0) {
        const userId = trimmed.slice(0, sep).trim();
        const token = trimmed.slice(sep + 1).trim();
        if (userId && token.length >= 32) entries.push({ userId, token });
      }
    }
  }
  const single = (env.SYNC_TOKEN || '').trim();
  if (single && single.length >= 32) {
    const userId = (env.SYNC_DEFAULT_USER || 'default').trim() || 'default';
    entries.push({ userId, token: single });
  }
  return entries.map((e) => ({
    userId: e.userId,
    hash: crypto.createHash('sha256').update(e.token, 'utf8').digest(),
  }));
}

function authenticate(req, tokenHashes) {
  const auth = String(req.headers.authorization || '');
  if (!auth.startsWith('Bearer ')) return null;
  const token = auth.slice(7).trim();
  if (token.length < 32) return null;
  const candidate = crypto.createHash('sha256').update(token, 'utf8').digest();
  for (const entry of tokenHashes) {
    if (crypto.timingSafeEqual(candidate, entry.hash)) {
      return entry.userId;
    }
  }
  return null;
}

function sendJson(res, statusCode, payload) {
  const body = JSON.stringify(payload);
  res.writeHead(statusCode, {
    'Content-Type': 'application/json; charset=utf-8',
    'Cache-Control': 'no-store',
    'Content-Length': Buffer.byteLength(body),
  });
  res.end(body);
}

function readJsonBody(req) {
  return new Promise((resolve, reject) => {
    const chunks = [];
    let total = 0;
    req.on('data', (chunk) => {
      total += chunk.length;
      if (total > MAX_BODY_BYTES) {
        const err = new Error('request body too large');
        err.statusCode = 413;
        reject(err);
        req.destroy();
        return;
      }
      chunks.push(chunk);
    });
    req.on('end', () => {
      const text = Buffer.concat(chunks).toString('utf8').trim();
      if (!text) {
        resolve({});
        return;
      }
      try {
        resolve(JSON.parse(text));
      } catch (_) {
        const err = new Error('invalid JSON body');
        err.statusCode = 400;
        reject(err);
      }
    });
    req.on('error', reject);
  });
}

function createServer({ dbPath, tokenHashes, now = () => Date.now(), heartbeatMs = SSE_HEARTBEAT_MS }) {
  const store = new SyncStore(dbPath);
  /** @type {Map<string, Set<{ deviceId: string, res: http.ServerResponse }>>} */
  const sseClients = new Map();

  function addSseClient(userId, client) {
    let set = sseClients.get(userId);
    if (!set) {
      set = new Set();
      sseClients.set(userId, set);
    }
    // 同设备重连时关闭旧连接，避免僵尸连接堆积
    for (const existing of set) {
      if (existing.deviceId === client.deviceId) {
        set.delete(existing);
        try { existing.res.end(); } catch (_) {}
      }
    }
    if (set.size >= MAX_SSE_CLIENTS_PER_USER) {
      const oldest = set.values().next().value;
      if (oldest) {
        set.delete(oldest);
        try { oldest.res.end(); } catch (_) {}
      }
    }
    set.add(client);
  }

  function removeSseClient(userId, client) {
    const set = sseClients.get(userId);
    if (!set) return;
    set.delete(client);
    if (set.size === 0) sseClients.delete(userId);
  }

  function writeSseEvent(res, eventName, dataObj) {
    res.write(`event: ${eventName}\ndata: ${JSON.stringify(dataObj)}\n\n`);
  }

  function broadcastSyncUpdate(userId, sourceDeviceId, serverRev, kinds, serverTimeMs) {
    const set = sseClients.get(userId);
    if (!set || set.size === 0) return;
    const payload = {
      serverRev,
      updatedBy: sourceDeviceId,
      kinds: Array.from(kinds),
      serverTimeMs,
    };
    for (const client of Array.from(set)) {
      if (client.deviceId === sourceDeviceId) continue;
      try {
        writeSseEvent(client.res, 'sync_update', payload);
      } catch (_) {
        removeSseClient(userId, client);
      }
    }
  }

  const heartbeatTimer = setInterval(() => {
    for (const [userId, set] of sseClients.entries()) {
      for (const client of Array.from(set)) {
        try {
          client.res.write(': ping\n\n');
        } catch (_) {
          removeSseClient(userId, client);
        }
      }
    }
  }, heartbeatMs);
  if (typeof heartbeatTimer.unref === 'function') heartbeatTimer.unref();

  const server = http.createServer(async (req, res) => {
    try {
      const url = new URL(req.url || '/', 'http://localhost');
      const pathname = url.pathname.replace(/\/+$/, '') || '/';

      if (req.method === 'GET' && pathname === '/') {
        sendJson(res, 200, {
          service: 'UniversityTodos Sync Server',
          status: 'ok',
          protocol: 1,
          serverTimeMs: now(),
          endpoints: ['/healthz', '/v1/health', '/v1/sync', '/v1/events'],
        });
        return;
      }

      if (req.method === 'GET' && pathname === '/healthz') {
        sendJson(res, 200, { ok: true, protocol: 1, serverTimeMs: now() });
        return;
      }

      if (req.method === 'GET' && pathname === '/v1/health') {
        const userId = authenticate(req, tokenHashes);
        if (!userId) {
          sendJson(res, 401, { error: 'unauthorized' });
          return;
        }
        sendJson(res, 200, {
          ok: true,
          protocol: 1,
          userId,
          serverRev: store.getServerRev(userId),
          serverTimeMs: now(),
        });
        return;
      }

      if (req.method === 'GET' && pathname === '/v1/events') {
        const userId = authenticate(req, tokenHashes);
        if (!userId) {
          sendJson(res, 401, { error: 'unauthorized' });
          return;
        }
        const deviceId = String(req.headers['x-device-id'] || url.searchParams.get('deviceId') || '').trim();
        if (!DEVICE_ID_RE.test(deviceId)) {
          sendJson(res, 400, { error: 'missing or invalid X-Device-Id header' });
          return;
        }
        res.writeHead(200, {
          'Content-Type': 'text/event-stream; charset=utf-8',
          'Cache-Control': 'no-cache, no-transform',
          'Connection': 'keep-alive',
          'X-Accel-Buffering': 'no',
        });
        if (typeof res.flushHeaders === 'function') res.flushHeaders();
        const client = { deviceId, res };
        addSseClient(userId, client);
        writeSseEvent(res, 'connected', {
          protocol: 1,
          userId,
          serverRev: store.getServerRev(userId),
          serverTimeMs: now(),
        });
        const cleanup = () => removeSseClient(userId, client);
        req.on('close', cleanup);
        res.on('close', cleanup);
        res.on('error', cleanup);
        return;
      }

      if (req.method === 'POST' && pathname === '/v1/sync') {
        const userId = authenticate(req, tokenHashes);
        if (!userId) {
          sendJson(res, 401, { error: 'unauthorized' });
          return;
        }
        const deviceId = String(req.headers['x-device-id'] || '').trim();
        if (!DEVICE_ID_RE.test(deviceId)) {
          sendJson(res, 400, { error: 'missing or invalid X-Device-Id header' });
          return;
        }
        const body = await readJsonBody(req);
        if (!body || typeof body !== 'object' || Array.isArray(body)) {
          sendJson(res, 400, { error: 'request body must be a JSON object' });
          return;
        }
        if (body.protocol !== undefined && body.protocol !== 1) {
          sendJson(res, 400, { error: `unsupported protocol version: ${body.protocol}` });
          return;
        }
        const cursorRev = body.cursorRev === undefined ? 0 : body.cursorRev;
        if (!Number.isInteger(cursorRev) || cursorRev < 0) {
          sendJson(res, 400, { error: 'cursorRev must be a non-negative integer' });
          return;
        }
        const changes = body.changes === undefined ? [] : body.changes;
        if (!Array.isArray(changes)) {
          sendJson(res, 400, { error: 'changes must be an array' });
          return;
        }
        if (changes.length > MAX_CHANGES_PER_SYNC) {
          sendJson(res, 400, { error: `too many changes (max ${MAX_CHANGES_PER_SYNC})` });
          return;
        }

        const revBefore = store.getServerRev(userId);
        const result = store.sync(userId, deviceId, cursorRev, changes, now());
        sendJson(res, 200, result);

        if (result.serverRev > revBefore) {
          const acceptedKinds = new Set();
          for (const ack of result.acks) {
            if (ack.accepted) acceptedKinds.add(ack.kind);
          }
          if (acceptedKinds.size > 0) {
            broadcastSyncUpdate(userId, deviceId, result.serverRev, acceptedKinds, result.serverTimeMs);
          }
        }
        return;
      }

      sendJson(res, 404, { error: 'not found' });
    } catch (err) {
      const code = Number.isInteger(err && err.statusCode) ? err.statusCode : 500;
      const message = code >= 500 ? 'internal server error' : String(err.message || 'bad request');
      if (code >= 500) {
        console.error('[sync-server] error:', err);
      }
      if (!res.headersSent) {
        sendJson(res, code, { error: message });
      }
    }
  });

  server.on('close', () => {
    clearInterval(heartbeatTimer);
    for (const set of sseClients.values()) {
      for (const client of set) {
        try { client.res.end(); } catch (_) {}
      }
    }
    sseClients.clear();
    try { store.close(); } catch (_) {}
  });

  return { server, store };
}

if (require.main === module) {
  const port = Number(process.env.PORT || 8080);
  const host = process.env.HOST || '0.0.0.0';
  const dataDir = process.env.DATA_DIR || '/data';
  const dbPath = path.join(dataDir, 'sync.db');
  const tokenHashes = parseTokens(process.env);
  if (tokenHashes.length === 0) {
    console.error('[sync-server] fatal: set SYNC_TOKEN or SYNC_TOKENS (each token >= 32 chars)');
    process.exit(1);
  }
  const { server } = createServer({ dbPath, tokenHashes });
  server.listen(port, host, () => {
    console.log(`[sync-server] listening on http://${host}:${port} (users=${tokenHashes.length}, db=${dbPath})`);
  });
}

module.exports = { createServer, parseTokens };
