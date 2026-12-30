'use strict';

const { loadConfig } = require('./config.cjs');
const { openDatabase } = require('./db.cjs');
const { UserStore } = require('./user-store.cjs');
const { SyncStore } = require('./sync-store.cjs');
const { PushStore } = require('./push-store.cjs');
const { NotificationStore } = require('./notification-store.cjs');
const { AdaptFeedbackStore } = require('./adapt-store.cjs');
const { AcademicRulesStore } = require('./academic-rules-store.cjs');
const { AdaptAiJobStore } = require('./adapt-ai-store.cjs');
const { AdaptSettingsStore } = require('./adapt-settings-store.cjs');
const { AdaptAiService } = require('./adapt-ai-service.cjs');
const { PlatformClient } = require('./platforms.cjs');
const { UtilityClient } = require('./utilities.cjs');
const {
  RelayPushClient,
  HuaweiPushRouter,
  WebhookChannelSender,
  PushDispatcher,
} = require('./push-dispatcher.cjs');
const { Poller } = require('./poller.cjs');
const { createCloudApp } = require('./app.cjs');

/**
 * 根据配置组装完整统一云服务实例（供生产启动与集成测试复用）。
 */
function bootstrapServer(config, overrides = {}) {
  const now = overrides.now || (() => Date.now());
  const db = openDatabase(config.dbPath);

  const reservedUserIds = new Set((config.tokenHashes || []).map((t) => t.userId));
  const userStore = new UserStore(db, {
    reservedUserIds,
    adminUserIds: config.adminUsers || [],
  });
  const syncStore = config.enableSync ? new SyncStore(db) : null;
  const notificationStore = new NotificationStore(db);
  const adaptFeedbackStore = new AdaptFeedbackStore(db);
  const academicRulesStore = new AcademicRulesStore(db);
  const adaptAiJobStore = new AdaptAiJobStore(db);
  const adaptSettingsStore = new AdaptSettingsStore(db, {
    encryptionKey: config.encryptionKey || (config.push && config.push.encryptionKey) || null,
    dbPath: config.dbPath,
  });
  const adaptAiService = new AdaptAiService({
    config: config.adaptAi || { enabled: false },
    mailDefaults: config.adaptMail || {},
    settingsStore: adaptSettingsStore,
    adaptFeedbackStore,
    academicRulesStore,
    aiJobStore: adaptAiJobStore,
    fetchImpl: overrides.adaptAiFetch || overrides.fetch,
    mailSender: overrides.mailSender,
    now,
  });
  let pushStore = null;
  let poller = null;
  let pushClient = null;
  let huaweiRouter = null;
  let migrationReport = null;
  let pushCapabilities = null;

  let sseHooks = {
    notify: () => 0,
    tokenInvalid: () => {},
  };

  if (config.enablePush && config.push) {
    pushStore = new PushStore(db, config.push.encryptionKey);
    if (config.push.legacyDevicesFile && overrides.skipMigration !== true) {
      migrationReport = pushStore.migrateFromLegacyJson(
        config.push.legacyDevicesFile,
        config.push.legacyPushUser,
        now()
      );
      if (migrationReport.migrated > 0 || migrationReport.skipped > 0) {
        console.log(
          `[cloud-server] 已自动迁移旧推送数据 ${migrationReport.sourceFile} -> SQLite (user=${config.push.legacyPushUser}, migrated=${migrationReport.migrated}, skipped=${migrationReport.skipped})`
        );
      }
    }

    const relayClient = config.push.relayClient
      ? new RelayPushClient({
          relayUrl: config.push.relayClient.relayUrl,
          relayToken: config.push.relayClient.relayToken,
          defaultProfile: config.push.relayClient.defaultProfile,
          fetch: overrides.fetch,
        })
      : null;

    huaweiRouter = overrides.huaweiRouter || HuaweiPushRouter.fromConfigs(config.push.huaweiProfiles || {}, {
      relayClient,
      fetch: overrides.fetch,
    });

    const webhookSender = overrides.webhookSender || new WebhookChannelSender({
      fetch: overrides.fetch,
      allowPrivateWebhooks: config.push.allowPrivateWebhooks,
      allowedWebhookHosts: config.push.allowedWebhookHosts,
    });

    pushClient = overrides.pushClient || new PushDispatcher({
      huaweiRouter,
      webhookSender,
      onSseNotify: (userId, deviceId, items, options) => sseHooks.notify(userId, deviceId, items, options),
      onInboxSave: (userId, deviceId, items) => notificationStore.append(userId, deviceId, items, now()),
      onInvalidToken: (userId, deviceId, reason) => sseHooks.tokenInvalid(userId, deviceId, reason),
    });

    pushCapabilities = {
      huaweiDirect: huaweiRouter.hasDirectProfiles(),
      huaweiProfiles: huaweiRouter.listProfileNames(),
      relayClient: Boolean(relayClient),
      relayServer: Boolean(config.push.relayServer && config.push.relayServer.enabled),
      inbox: true,
      webhooks: true,
      sse: Boolean(config.enableSync),
    };

    const platformClient = overrides.platformClient || new PlatformClient();
    const utilityClient = overrides.utilityClient || new UtilityClient();
    const platforms = overrides.platforms || {
      fetch: platformClient.fetch.bind(platformClient),
      fetchElectricity: utilityClient.fetchElectricity.bind(utilityClient),
      fetchWaterBills: utilityClient.fetchWaterBills.bind(utilityClient),
    };

    poller = new Poller(pushStore, platforms, pushClient, {
      syncStore,
      concurrency: config.push.pollConcurrency,
      now,
    });
  }

  const app = createCloudApp({
    tokenHashes: config.tokenHashes,
    allowLegacyTokens: config.allowLegacyTokens,
    adminUsers: config.adminUsers,
    userStore,
    syncStore,
    pushStore,
    notificationStore,
    adaptFeedbackStore,
    academicRulesStore,
    adaptAiJobStore,
    adaptSettingsStore,
    adaptAiService,
    poller,
    pushClient,
    huaweiRouter,
    pushCapabilities,
    relayServer: config.push ? config.push.relayServer : null,
    webhookOptions: config.push
      ? {
          allowPrivateWebhooks: config.push.allowPrivateWebhooks,
          allowedWebhookHosts: config.push.allowedWebhookHosts,
        }
      : {},
    enableSync: config.enableSync,
    enablePush: config.enablePush,
    enableAdminUi: config.enableAdminUi,
    pollIntervalMs: config.push ? config.push.pollIntervalMs : 300_000,
    heartbeatMs: config.sseHeartbeatMs,
    now,
  });

  sseHooks = {
    notify: app.broadcastNotification,
    tokenInvalid: app.broadcastPushTokenInvalid,
  };

  const { server, modules } = app;

  async function close() {
    const serverClosed = new Promise((resolve) => server.close(resolve));
    if (typeof server.closeIdleConnections === 'function') {
      server.closeIdleConnections();
    }
    if (poller) {
      await poller.stop();
    }
    if (adaptAiService) {
      await adaptAiService.close();
    }
    await serverClosed;
    try { db.close(); } catch (_) {}
  }

  return { server, db, userStore, syncStore, pushStore, notificationStore, adaptFeedbackStore, academicRulesStore, adaptAiJobStore, adaptSettingsStore, adaptAiService, poller, huaweiRouter, modules, migrationReport, close };
}

function main() {
  const config = loadConfig(process.env);
  const instance = bootstrapServer(config);

  instance.server.listen(config.port, config.host, () => {
    const enabledList = Object.entries(instance.modules)
      .filter(([, on]) => on)
      .map(([name]) => name)
      .join(',');
    console.log(
      `[cloud-server] listening on http://${config.host}:${config.port} (modules=[${enabledList}], legacyTokens=${config.tokenHashes.length}, db=${config.dbPath})`
    );
  });

  if (instance.poller && config.push) {
    instance.poller.start(config.push.pollIntervalMs);
  }

  let shuttingDown = false;
  const shutdown = async () => {
    if (shuttingDown) return;
    shuttingDown = true;
    setTimeout(() => process.exit(1), 10000).unref();
    await instance.close();
    process.exit(0);
  };
  process.on('SIGTERM', shutdown);
  process.on('SIGINT', shutdown);
}

if (require.main === module) {
  try {
    main();
  } catch (err) {
    console.error(`[cloud-server] fatal: ${err.message}`);
    process.exit(1);
  }
}

module.exports = { bootstrapServer };
