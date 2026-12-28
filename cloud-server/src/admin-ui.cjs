'use strict';

/**
 * 零外部依赖的统一云服务 Web 管理面板（GET /admin）。
 * - 经典侧边栏 + 顶栏 + 分页视图管理面板架构（总览 / 用户管理 / 设备会话 / 云同步 / 云推送 / 账号安全）；
 * - 完整用户管理：筛选与搜索、管理员新建用户、审批/拒绝（含来源设备）、查看用户设备、重置密码、角色切换、启停、删除（可选清数据）；
 * - 全部动态内容仅通过 DOM textContent 渲染，零外链，兼容严格 CSP 与暗黑模式。
 */
function renderAdminHtml() {
  return `<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>UniversityTodos 统一云服务控制台</title>
<style>
  :root {
    --bg: #f3f5f9;
    --sidebar-bg: #ffffff;
    --card: #ffffff;
    --surface: #f8fafc;
    --border: #e5e7eb;
    --border-strong: #d1d5db;
    --text: #0f172a;
    --text-2: #475569;
    --muted: #64748b;
    --accent: #2563eb;
    --accent-hover: #1d4ed8;
    --accent-soft: #eff6ff;
    --ok: #15803d;
    --ok-bg: #dcfce7;
    --warn: #b45309;
    --warn-bg: #fef3c7;
    --err: #dc2626;
    --err-bg: #fee2e2;
    --neutral-bg: #f1f5f9;
    --shadow-sm: 0 1px 2px rgba(15, 23, 42, 0.05);
    --shadow-md: 0 10px 30px rgba(15, 23, 42, 0.12);
    --radius: 12px;
    --sidebar-w: 244px;
  }
  @media (prefers-color-scheme: dark) {
    :root {
      --bg: #0b1120;
      --sidebar-bg: #0f172a;
      --card: #111c33;
      --surface: #16223d;
      --border: #1e293b;
      --border-strong: #334155;
      --text: #f1f5f9;
      --text-2: #cbd5e1;
      --muted: #94a3b8;
      --accent: #3b82f6;
      --accent-hover: #60a5fa;
      --accent-soft: rgba(59, 130, 246, 0.16);
      --ok: #4ade80;
      --ok-bg: rgba(34, 197, 94, 0.16);
      --warn: #fbbf24;
      --warn-bg: rgba(245, 158, 11, 0.18);
      --err: #f87171;
      --err-bg: rgba(239, 68, 68, 0.18);
      --neutral-bg: #1e293b;
      --shadow-sm: 0 1px 2px rgba(0, 0, 0, 0.35);
      --shadow-md: 0 16px 40px rgba(0, 0, 0, 0.5);
    }
  }
  * { box-sizing: border-box; }
  html, body { height: 100%; margin: 0; }
  body {
    font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", "PingFang SC", "Microsoft YaHei", sans-serif;
    background: var(--bg);
    color: var(--text);
    line-height: 1.5;
    font-size: 13.5px;
  }
  .hidden { display: none !important; }
  .mono { font-family: ui-monospace, SFMono-Regular, Menlo, Consolas, monospace; font-size: 12px; }
  .muted { color: var(--muted); font-size: 12px; }
  .ok-text { color: var(--ok); font-size: 12px; margin-top: 8px; }
  .err-text { color: var(--err); font-size: 12px; margin-top: 8px; word-break: break-word; }

  /* 通用控件 */
  input[type="text"], input[type="password"], select {
    width: 100%;
    padding: 9px 12px;
    border: 1px solid var(--border);
    border-radius: 8px;
    background: var(--surface);
    color: var(--text);
    font-size: 13px;
    outline: none;
    transition: border-color 0.15s, box-shadow 0.15s;
  }
  input[type="text"]:focus, input[type="password"]:focus, select:focus {
    border-color: var(--accent);
    box-shadow: 0 0 0 3px var(--accent-soft);
  }
  button {
    display: inline-flex;
    align-items: center;
    justify-content: center;
    gap: 6px;
    padding: 8px 14px;
    border-radius: 8px;
    border: 1px solid var(--border);
    background: var(--card);
    color: var(--text);
    font-size: 13px;
    font-weight: 500;
    cursor: pointer;
    transition: background 0.12s, border-color 0.12s, opacity 0.12s;
    white-space: nowrap;
  }
  button:hover:not(:disabled) { background: var(--surface); border-color: var(--border-strong); }
  button.primary { background: var(--accent); border-color: var(--accent); color: #fff; }
  button.primary:hover:not(:disabled) { background: var(--accent-hover); border-color: var(--accent-hover); }
  button.danger { color: var(--err); border-color: rgba(220, 38, 38, 0.35); background: transparent; }
  button.danger:hover:not(:disabled) { background: var(--err-bg); border-color: var(--err); }
  button.danger-solid { background: var(--err); border-color: var(--err); color: #fff; }
  button.ghost { background: transparent; border-color: transparent; }
  button.ghost:hover:not(:disabled) { background: var(--neutral-bg); }
  button.sm { padding: 5px 10px; font-size: 12px; border-radius: 7px; }
  button:disabled { opacity: 0.55; cursor: not-allowed; }
  .badge {
    display: inline-flex;
    align-items: center;
    gap: 5px;
    padding: 2px 9px;
    border-radius: 999px;
    font-size: 11.5px;
    font-weight: 600;
    line-height: 1.4;
  }
  .b-ok { background: var(--ok-bg); color: var(--ok); }
  .b-warn { background: var(--warn-bg); color: var(--warn); }
  .b-err { background: var(--err-bg); color: var(--err); }
  .b-accent { background: var(--accent-soft); color: var(--accent); }
  .b-muted { background: var(--neutral-bg); color: var(--muted); }
  .dot { width: 7px; height: 7px; border-radius: 50%; display: inline-block; }
  .dot-ok { background: var(--ok); }
  .dot-warn { background: var(--warn); }
  .dot-err { background: var(--err); }
  .dot-muted { background: var(--muted); }

  .row { display: flex; flex-wrap: wrap; gap: 10px; align-items: center; }
  .between { justify-content: space-between; }
  .field { margin-bottom: 12px; }
  .field label { display: block; font-size: 12px; font-weight: 500; color: var(--text-2); margin-bottom: 5px; }
  label.check-row { display: inline-flex; align-items: center; gap: 7px; font-size: 12.5px; color: var(--text-2); cursor: pointer; user-select: none; }

  /* 登录 / 注册页 */
  .auth-view {
    min-height: 100vh;
    display: flex;
    flex-direction: column;
    align-items: center;
    justify-content: center;
    padding: 24px 16px;
  }
  .auth-card {
    width: 100%;
    max-width: 440px;
    background: var(--card);
    border: 1px solid var(--border);
    border-radius: 16px;
    padding: 26px 26px 22px;
    box-shadow: var(--shadow-md);
  }
  .auth-brand { display: flex; align-items: center; gap: 12px; margin-bottom: 18px; }
  .brand-logo {
    width: 38px;
    height: 38px;
    border-radius: 10px;
    background: var(--accent);
    color: #fff;
    display: flex;
    align-items: center;
    justify-content: center;
    font-weight: 800;
    font-size: 16px;
    flex-shrink: 0;
  }
  .auth-brand h1 { margin: 0; font-size: 17px; font-weight: 700; }
  .auth-brand .sub { font-size: 12px; color: var(--muted); margin-top: 1px; }
  .seg-tabs {
    display: grid;
    grid-template-columns: 1fr 1fr;
    gap: 4px;
    padding: 4px;
    background: var(--neutral-bg);
    border-radius: 10px;
    margin-bottom: 18px;
  }
  .seg-tab {
    border: 0;
    background: transparent;
    color: var(--muted);
    font-weight: 600;
    padding: 7px 12px;
    border-radius: 7px;
  }
  .seg-tab.active {
    background: var(--card);
    color: var(--text);
    box-shadow: var(--shadow-sm);
  }
  .pending-box {
    background: var(--warn-bg);
    border: 1px solid rgba(217, 119, 6, 0.28);
    border-radius: 10px;
    padding: 12px 14px;
    margin-bottom: 16px;
  }
  details { margin-top: 14px; border-top: 1px solid var(--border); padding-top: 12px; }
  summary { cursor: pointer; font-size: 12px; color: var(--muted); user-select: none; }

  /* 管理面板主壳 */
  .app-shell {
    display: flex;
    min-height: 100vh;
  }
  .sidebar {
    width: var(--sidebar-w);
    background: var(--sidebar-bg);
    border-right: 1px solid var(--border);
    display: flex;
    flex-direction: column;
    position: fixed;
    top: 0;
    bottom: 0;
    left: 0;
    z-index: 40;
    transition: transform 0.2s ease;
  }
  .sidebar-head {
    padding: 18px 18px 14px;
    display: flex;
    align-items: center;
    gap: 10px;
    border-bottom: 1px solid var(--border);
  }
  .sidebar-head .brand-logo { width: 32px; height: 32px; border-radius: 9px; font-size: 14px; }
  .sidebar-title { font-size: 14px; font-weight: 700; line-height: 1.25; }
  .sidebar-sub { font-size: 11px; color: var(--muted); }
  .sidebar-nav {
    flex: 1;
    overflow-y: auto;
    padding: 12px 10px;
  }
  .nav-group-label {
    font-size: 11px;
    font-weight: 600;
    color: var(--muted);
    text-transform: uppercase;
    letter-spacing: 0.04em;
    padding: 10px 10px 6px;
  }
  .nav-item {
    width: 100%;
    justify-content: space-between;
    padding: 9px 12px;
    margin-bottom: 3px;
    border-radius: 9px;
    border: 0;
    background: transparent;
    color: var(--text-2);
    font-size: 13px;
    font-weight: 500;
    text-align: left;
  }
  .nav-item:hover { background: var(--neutral-bg); color: var(--text); }
  .nav-item.active { background: var(--accent-soft); color: var(--accent); font-weight: 600; }
  .nav-item-left { display: inline-flex; align-items: center; gap: 9px; }
  .nav-icon { width: 16px; height: 16px; flex-shrink: 0; opacity: 0.85; }
  .nav-count {
    font-size: 11px;
    font-weight: 700;
    padding: 1px 7px;
    border-radius: 999px;
    background: var(--neutral-bg);
    color: var(--muted);
  }
  .nav-count.alert { background: var(--warn-bg); color: var(--warn); }

  .sidebar-foot {
    padding: 12px 14px;
    border-top: 1px solid var(--border);
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: 8px;
  }
  .user-chip { display: flex; align-items: center; gap: 9px; min-width: 0; }
  .avatar-circle {
    width: 32px;
    height: 32px;
    border-radius: 50%;
    background: var(--accent);
    color: #fff;
    font-weight: 700;
    font-size: 13px;
    display: flex;
    align-items: center;
    justify-content: center;
    flex-shrink: 0;
  }
  .avatar-circle.sm { width: 28px; height: 28px; font-size: 12px; }
  .user-chip-name { font-size: 13px; font-weight: 600; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
  .user-chip-role { font-size: 11px; color: var(--muted); }

  .main-area {
    flex: 1;
    margin-left: var(--sidebar-w);
    min-width: 0;
    display: flex;
    flex-direction: column;
  }
  .topbar {
    position: sticky;
    top: 0;
    z-index: 20;
    background: var(--card);
    border-bottom: 1px solid var(--border);
    padding: 12px 24px;
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: 12px;
  }
  .topbar-left { display: flex; align-items: center; gap: 10px; min-width: 0; }
  .page-title { margin: 0; font-size: 17px; font-weight: 700; }
  .page-sub { font-size: 12px; color: var(--muted); }
  .menu-btn { display: none; padding: 6px 9px; }

  .content {
    padding: 20px 24px 48px;
    max-width: 1240px;
    width: 100%;
  }

  /* 卡片与统计 */
  .card {
    background: var(--card);
    border: 1px solid var(--border);
    border-radius: var(--radius);
    padding: 18px 20px;
    margin-bottom: 16px;
    box-shadow: var(--shadow-sm);
  }
  .card-head {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    justify-content: space-between;
    gap: 10px;
    margin-bottom: 14px;
  }
  .card-head h2 { margin: 0; font-size: 15px; font-weight: 650; }
  .banner {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    justify-content: space-between;
    gap: 12px;
    padding: 14px 16px;
    border-radius: var(--radius);
    border: 1px solid var(--accent);
    background: var(--accent-soft);
    margin-bottom: 16px;
  }
  .banner.warn {
    border-color: rgba(217, 119, 6, 0.45);
    background: var(--warn-bg);
  }

  .kpi-grid {
    display: grid;
    grid-template-columns: repeat(auto-fit, minmax(175px, 1fr));
    gap: 12px;
    margin-bottom: 16px;
  }
  .kpi {
    background: var(--card);
    border: 1px solid var(--border);
    border-radius: var(--radius);
    padding: 15px 16px;
    box-shadow: var(--shadow-sm);
  }
  .kpi-label { font-size: 12px; color: var(--muted); display: flex; align-items: center; justify-content: space-between; }
  .kpi-val { font-size: 24px; font-weight: 750; margin-top: 6px; font-variant-numeric: tabular-nums; }
  .kpi-foot { font-size: 11.5px; color: var(--muted); margin-top: 4px; }

  .two-col {
    display: grid;
    grid-template-columns: repeat(auto-fit, minmax(300px, 1fr));
    gap: 16px;
  }

  /* 筛选条与表格 */
  .toolbar {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    justify-content: space-between;
    gap: 10px;
    margin-bottom: 14px;
  }
  .filter-pills { display: flex; flex-wrap: wrap; gap: 6px; }
  .pill {
    padding: 5px 11px;
    border-radius: 999px;
    border: 1px solid var(--border);
    background: var(--surface);
    color: var(--text-2);
    font-size: 12px;
    font-weight: 500;
  }
  .pill.active {
    background: var(--accent-soft);
    border-color: var(--accent);
    color: var(--accent);
    font-weight: 600;
  }
  .search-input { width: 220px !important; padding: 7px 11px !important; }

  .table-wrap { width: 100%; overflow-x: auto; }
  table { width: 100%; border-collapse: collapse; font-size: 13px; }
  th, td { text-align: left; padding: 10px 12px; border-bottom: 1px solid var(--border); vertical-align: middle; }
  th { color: var(--muted); font-weight: 600; font-size: 12px; background: var(--surface); white-space: nowrap; }
  tbody tr:hover { background: var(--surface); }
  tbody tr:last-child td { border-bottom: 0; }
  .empty-state { text-align: center; padding: 28px 16px; color: var(--muted); font-size: 13px; }

  /* 推送设备卡片 */
  .device-card {
    border: 1px solid var(--border);
    border-radius: 10px;
    padding: 14px 16px;
    margin-bottom: 12px;
    background: var(--surface);
  }
  .device-card.disabled-card {
    opacity: 0.72;
    border-style: dashed;
  }
  .device-card.stale-card {
    border-color: #f59e0b;
  }
  .source-grid {
    display: grid;
    grid-template-columns: repeat(auto-fit, minmax(175px, 1fr));
    gap: 8px;
    margin-top: 10px;
  }
  .source-box {
    background: var(--card);
    border: 1px solid var(--border);
    border-radius: 8px;
    padding: 9px 11px;
    font-size: 12px;
  }

  /* 弹窗 Modal */
  .modal-backdrop {
    position: fixed;
    inset: 0;
    background: rgba(15, 23, 42, 0.55);
    z-index: 80;
    display: flex;
    align-items: center;
    justify-content: center;
    padding: 16px;
  }
  .modal {
    width: 100%;
    max-width: 500px;
    background: var(--card);
    border: 1px solid var(--border);
    border-radius: 14px;
    box-shadow: var(--shadow-md);
    overflow: hidden;
  }
  .modal.wide { max-width: 680px; }
  .modal-head {
    padding: 15px 18px;
    border-bottom: 1px solid var(--border);
    display: flex;
    align-items: center;
    justify-content: space-between;
  }
  .modal-head h3 { margin: 0; font-size: 15px; font-weight: 700; }
  .modal-body { padding: 16px 18px; max-height: 70vh; overflow-y: auto; }
  .modal-foot {
    padding: 12px 18px;
    border-top: 1px solid var(--border);
    display: flex;
    justify-content: flex-end;
    gap: 8px;
    background: var(--surface);
  }
  .code-box {
    background: var(--surface);
    border: 1px solid var(--border);
    border-radius: 8px;
    padding: 10px 12px;
    word-break: break-all;
    font-size: 12px;
    margin: 8px 0;
  }

  /* Toast 通知 */
  .toast-host {
    position: fixed;
    top: 16px;
    right: 16px;
    z-index: 100;
    display: flex;
    flex-direction: column;
    gap: 8px;
    max-width: 380px;
    pointer-events: none;
  }
  .toast {
    pointer-events: auto;
    background: var(--card);
    color: var(--text);
    border: 1px solid var(--border);
    border-left: 4px solid var(--accent);
    border-radius: 10px;
    padding: 10px 14px;
    font-size: 13px;
    box-shadow: var(--shadow-md);
  }
  .toast.ok { border-left-color: var(--ok); }
  .toast.err { border-left-color: var(--err); }

  /* 移动端抽屉遮罩 */
  .drawer-mask {
    position: fixed;
    inset: 0;
    background: rgba(15, 23, 42, 0.45);
    z-index: 35;
  }
  @media (max-width: 880px) {
    .sidebar { transform: translateX(-100%); }
    .sidebar.open { transform: translateX(0); }
    .main-area { margin-left: 0; }
    .menu-btn { display: inline-flex; }
    .topbar { padding: 10px 14px; }
    .content { padding: 14px 14px 40px; }
    .search-input { width: 100% !important; }
  }
</style>
</head>
<body>
<div id="toastHost" class="toast-host"></div>

<!-- ==================== 未登录：居中认证视图 ==================== -->
<div id="authView" class="auth-view">
  <section class="auth-card">
    <div class="auth-brand">
      <div class="brand-logo">UT</div>
      <div>
        <h1>UniversityTodos 统一云服务控制台</h1>
        <div class="sub">账号与设备治理 · 实时云同步 · 华为云推送</div>
      </div>
    </div>
    <div id="authModuleBadges" class="row" style="margin-bottom: 14px;"></div>

    <div id="pendingTicketBox" class="pending-box hidden">
      <div class="row between" style="margin-bottom: 6px;">
        <strong style="font-size: 13px;">注册申请等待管理员审批中</strong>
        <span class="badge b-warn">待审批</span>
      </div>
      <div id="pendingTicketDesc" class="muted"></div>
      <div class="row" style="margin-top: 10px;">
        <button id="checkTicketBtn" class="sm primary" type="button">检查审批并领取令牌</button>
        <button id="cancelTicketBtn" class="sm" type="button">清除等待记录</button>
      </div>
      <div id="pendingTicketMsg"></div>
    </div>

    <div class="seg-tabs">
      <button id="tabLogin" class="seg-tab active" type="button">账号密码登录</button>
      <button id="tabRegister" class="seg-tab" type="button">注册新账号</button>
    </div>

    <div id="loginPane">
      <div class="field">
        <label for="loginUsername">用户名</label>
        <input id="loginUsername" type="text" placeholder="例如 lin" autocomplete="username">
      </div>
      <div class="field">
        <label for="loginPassword">密码</label>
        <input id="loginPassword" type="password" placeholder="输入登录密码" autocomplete="current-password">
      </div>
      <div class="field">
        <label for="loginDeviceName">当前设备名称（ID：<span id="browserDeviceIdLabel" class="mono"></span>）</label>
        <input id="loginDeviceName" type="text" placeholder="自动识别当前设备">
      </div>
      <button id="loginBtn" class="primary" style="width: 100%;" type="button">登录控制台</button>
      <div id="loginMsg"></div>

      <details id="legacyBox">
        <summary>使用旧版静态 Token 登录（兼容过渡 / 首次认领密码）</summary>
        <div class="row" style="margin-top: 10px;">
          <input id="legacyTokenInput" class="mono" style="flex: 1 1 180px; width: auto;" type="password" placeholder="粘贴 SYNC_TOKEN 或 API_KEY" autocomplete="off">
          <button id="legacyLoginBtn" type="button">令牌登录</button>
        </div>
      </details>
    </div>

    <div id="registerPane" class="hidden">
      <div class="muted" style="margin-bottom: 12px;">提交注册后由管理员审批；批准后本机自动领取专属令牌。</div>
      <div class="field">
        <label for="regUsername">用户名（2–32 位字母、数字、._-）</label>
        <input id="regUsername" type="text" placeholder="例如 zhangsan" autocomplete="username">
      </div>
      <div class="field">
        <label for="regPassword">密码（至少 8 位）</label>
        <input id="regPassword" type="password" placeholder="设置登录密码" autocomplete="new-password">
      </div>
      <div class="field">
        <label for="regPassword2">确认密码</label>
        <input id="regPassword2" type="password" placeholder="再次输入密码" autocomplete="new-password">
      </div>
      <div class="field">
        <label for="regDeviceName">当前设备名称</label>
        <input id="regDeviceName" type="text" placeholder="自动识别当前设备">
      </div>
      <div class="field">
        <label for="regNote">身份备注（可选，便于管理员核对）</label>
        <input id="regNote" type="text" placeholder="例如 302 室友 / 个人备用号">
      </div>
      <button id="registerBtn" class="primary" style="width: 100%;" type="button">提交注册申请</button>
      <div id="registerMsg"></div>
    </div>
  </section>
</div>

<!-- ==================== 已登录：标准双栏管理面板 ==================== -->
<div id="drawerMask" class="drawer-mask hidden"></div>
<div id="appShell" class="app-shell hidden">
  <aside id="sidebar" class="sidebar">
    <div class="sidebar-head">
      <div class="brand-logo">UT</div>
      <div>
        <div class="sidebar-title">UniversityTodos</div>
        <div class="sidebar-sub">Cloud Admin Console</div>
      </div>
    </div>

    <nav class="sidebar-nav">
      <div class="nav-group-label">工作台</div>
      <button class="nav-item active" data-page="overview" type="button">
        <span class="nav-item-left"><span>总览</span></span>
      </button>
      <button class="nav-item" data-page="devices" type="button">
        <span class="nav-item-left"><span>设备会话</span></span>
        <span id="navDeviceCount" class="nav-count">0</span>
      </button>
      <button class="nav-item" data-page="sync" type="button">
        <span class="nav-item-left"><span>云同步</span></span>
      </button>
      <button class="nav-item" data-page="push" type="button">
        <span class="nav-item-left"><span>云推送</span></span>
        <span id="navPushCount" class="nav-count">0</span>
      </button>

      <div id="adminNavGroup" class="hidden">
        <div class="nav-group-label">系统管理</div>
        <button class="nav-item" data-page="users" type="button">
          <span class="nav-item-left"><span>用户管理</span></span>
          <span id="navPendingCount" class="nav-count hidden">0</span>
        </button>
      </div>

      <div class="nav-group-label">个人</div>
      <button class="nav-item" data-page="security" type="button">
        <span class="nav-item-left"><span>账号安全</span></span>
      </button>
    </nav>

    <div class="sidebar-foot">
      <div class="user-chip">
        <div id="sidebarAvatar" class="avatar-circle">U</div>
        <div style="min-width: 0;">
          <div id="sidebarUsername" class="user-chip-name">-</div>
          <div id="sidebarRole" class="user-chip-role">-</div>
        </div>
      </div>
      <button id="logoutBtn" class="sm ghost" type="button" title="退出登录">退出</button>
    </div>
  </aside>

  <div class="main-area">
    <header class="topbar">
      <div class="topbar-left">
        <button id="menuBtn" class="menu-btn sm" type="button">菜单</button>
        <div>
          <h1 id="pageTitle" class="page-title">系统总览</h1>
          <div id="pageSub" class="page-sub">服务状态、同步与设备运行概览</div>
        </div>
      </div>
      <div class="row">
        <span id="serverTimeLabel" class="muted"></span>
        <button id="createPairBtn" class="sm" type="button">生成配对码</button>
        <button id="refreshBtn" class="sm primary" type="button">刷新</button>
      </div>
    </header>

    <main class="content">
      <!-- 提示条：旧静态令牌尚未认领密码 -->
      <div id="claimBanner" class="banner hidden">
        <div>
          <strong>检测到旧版静态令牌登录</strong>
          <div class="muted">建议尽快设置账号密码以启用独立设备会话与一次性配对码，既有数据会自动保留。</div>
        </div>
        <button id="goClaimBtn" class="sm primary" type="button">前往设置密码</button>
      </div>

      <!-- 提示条：管理员有待审批注册 -->
      <div id="pendingBanner" class="banner warn hidden">
        <div>
          <strong id="pendingBannerTitle">有待审批的新用户注册申请</strong>
          <div class="muted">批准后申请用户的设备将自动领取令牌并启用云同步。</div>
        </div>
        <button id="goUsersBtn" class="sm primary" type="button">立即审批</button>
      </div>

      <!-- Page 1: 总览 -->
      <section id="page-overview">
        <div id="overviewKpis" class="kpi-grid"></div>
        <div class="two-col">
          <div class="card">
            <div class="card-head">
              <h2>当前会话与设备</h2>
              <span id="overviewAuthBadge" class="badge b-ok"></span>
            </div>
            <div id="overviewCurrentDevice"></div>
          </div>
          <div class="card">
            <div class="card-head">
              <h2>服务模块健康状态</h2>
              <div id="moduleBadges" class="row" style="gap: 6px;"></div>
            </div>
            <div id="overviewModulesInfo"></div>
          </div>
        </div>
      </section>

      <!-- Page 2: 用户管理（管理员专属） -->
      <section id="page-users" class="hidden">
        <div class="card">
          <div class="toolbar">
            <div class="filter-pills" id="userFilterPills">
              <button class="pill active" data-filter="all" type="button">全部</button>
              <button class="pill" data-filter="pending" type="button">待审批</button>
              <button class="pill" data-filter="active" type="button">正常</button>
              <button class="pill" data-filter="disabled" type="button">已停用</button>
            </div>
            <div class="row">
              <input id="userSearchInput" class="search-input" type="text" placeholder="搜索用户名或备注...">
              <button id="newUserBtn" class="primary sm" type="button">+ 新建用户</button>
            </div>
          </div>
          <div id="adminUsersContainer" class="table-wrap"></div>
        </div>
      </section>

      <!-- Page 3: 设备会话 -->
      <section id="page-devices" class="hidden">
        <div class="card">
          <div class="card-head">
            <div>
              <h2>已登录设备会话</h2>
              <div class="muted">每台设备拥有独立令牌并严格绑定 deviceId，可单独重命名或踢出下线</div>
            </div>
            <button id="devicesPairBtn" class="sm primary" type="button">+ 配对新设备</button>
          </div>
          <div id="sessionsContainer" class="table-wrap"></div>
        </div>
        <div class="card">
          <div class="card-head">
            <h2>在线 SSE 实时连接</h2>
          </div>
          <div id="sseContainerDevices" class="table-wrap"></div>
        </div>
      </section>

      <!-- Page 4: 云同步 -->
      <section id="page-sync" class="hidden">
        <div id="syncStats" class="kpi-grid"></div>
        <div class="card">
          <div class="card-head">
            <h2>实时同步通道（SSE）</h2>
          </div>
          <div id="sseContainerSync" class="table-wrap"></div>
        </div>
      </section>

      <!-- Page 5: 云推送 -->
      <section id="page-push" class="hidden">
        <div id="pushAllocationKpis" class="kpi-grid"></div>
        <div class="card">
          <div class="card-head">
            <div>
              <h2>云推送设备与服务分配</h2>
              <div id="pollIntervalLabel" class="muted"></div>
            </div>
            <div class="row">
              <button id="cleanupPushBtn" class="sm danger" type="button">清理陈旧设备</button>
            </div>
          </div>
          <div class="toolbar">
            <div class="filter-pills" id="pushFilterPills">
              <button class="pill active" data-filter="all" type="button">全部</button>
              <button class="pill" data-filter="enabled" type="button">已启用</button>
              <button class="pill" data-filter="disabled" type="button">已停用</button>
              <button class="pill" data-filter="huawei_direct" type="button">华为直连</button>
              <button class="pill" data-filter="huawei_relay" type="button">华为中继</button>
              <button class="pill" data-filter="android_pull" type="button">安卓自适应</button>
              <button class="pill" data-filter="webhook" type="button">Webhook</button>
              <button class="pill" data-filter="sse_only" type="button">仅 SSE</button>
              <button class="pill" data-filter="stale" type="button">长期未上报</button>
            </div>
          </div>
          <div id="pushContainer"></div>
        </div>
      </section>

      <!-- Page 6: 账号安全 -->
      <section id="page-security" class="hidden">
        <div id="claimCard" class="card hidden">
          <div class="card-head"><h2>为既有账号设置登录密码</h2></div>
          <div class="muted" style="margin-bottom: 12px;">
            设置密码后即可使用「用户名 + 密码」登录三端客户端与控制台，既有同步与推送数据完整保留。
          </div>
          <div class="field">
            <label for="claimPwd">新密码（至少 8 位）</label>
            <input id="claimPwd" type="password" autocomplete="new-password" placeholder="输入新密码">
          </div>
          <div class="field">
            <label for="claimPwd2">确认新密码</label>
            <input id="claimPwd2" type="password" autocomplete="new-password" placeholder="再次输入新密码">
          </div>
          <button id="claimBtn" class="primary" type="button">立即设置密码</button>
          <div id="claimMsg"></div>
        </div>

        <div id="changePwdCard" class="card">
          <div class="card-head"><h2>修改当前账号密码</h2></div>
          <div style="max-width: 460px;">
            <div class="field">
              <label for="oldPwdInput">当前密码</label>
              <input id="oldPwdInput" type="password" autocomplete="current-password" placeholder="输入当前密码">
            </div>
            <div class="field">
              <label for="newPwdInput">新密码（至少 8 位）</label>
              <input id="newPwdInput" type="password" autocomplete="new-password" placeholder="输入新密码">
            </div>
            <div class="field">
              <label class="check-row">
                <input id="revokeOthersCheck" type="checkbox">
                同时下线除当前设备外的其他所有已登录设备
              </label>
            </div>
            <button id="savePwdBtn" class="primary" type="button">保存新密码</button>
            <div id="changePwdMsg"></div>
          </div>
        </div>
      </section>
    </main>
  </div>
</div>

<!-- 通用弹窗 -->
<div id="modalBackdrop" class="modal-backdrop hidden">
  <div id="modalBox" class="modal">
    <div class="modal-head">
      <h3 id="modalTitle">操作</h3>
      <button id="modalCloseBtn" class="sm ghost" type="button">关闭</button>
    </div>
    <div id="modalBody" class="modal-body"></div>
    <div id="modalFoot" class="modal-foot"></div>
  </div>
</div>

<script>
(function () {
  const TOKEN_KEY = 'utodo_cloud_admin_token';
  const DEVICE_ID_KEY = 'utodo_cloud_web_device_id';
  const PENDING_TICKET_KEY = 'utodo_cloud_pending_ticket';

  const PAGE_META = {
    overview: ['系统总览', '服务状态、同步与设备运行概览'],
    users: ['用户管理', '审批注册申请、新建账号、角色权限与会话治理'],
    devices: ['设备会话', '管理当前账号下所有独立设备令牌与在线连接'],
    sync: ['云同步', 'Windows / Android / HarmonyOS 三端双向增量同步状态'],
    push: ['云推送', '华为 Push Kit V3 后台轮询与数据源健康监控'],
    security: ['账号安全', '密码管理与旧版静态令牌升级']
  };

  const SOURCE_NAMES = {
    ykt: '雨课堂',
    chaoxing: '学习通',
    pigai: '批改网',
    electricity: '宿舍电费',
    water: '宿舍水费'
  };

  const PLATFORM_NAMES = {
    windows: 'Windows',
    android: 'Android',
    harmonyos: 'HarmonyOS',
    ios: 'iOS',
    macos: 'macOS',
    linux: 'Linux',
    web: 'Web 控制台',
    unknown: '未知'
  };

  const PUSH_CATEGORY_OPTIONS = [
    ['auto', '自动分配（按可用通道优先级）'],
    ['huawei_direct', '华为 Push Kit 直连'],
    ['huawei_relay', '华为 Push Relay 中继'],
    ['android_pull', '安卓自适应（在线 SSE 秒达 + 后台收件箱拉取）'],
    ['webhook', '外部 Webhook / Bark / ntfy / Gotify / 企微 / 飞书 / 钉钉'],
    ['sse_only', '仅 SSE 实时通知']
  ];

  const PUSH_CATEGORY_NAMES = {
    auto: '自动分配',
    huawei_direct: '华为直连',
    huawei_relay: '华为中继',
    android_pull: '安卓自适应',
    webhook: 'Webhook 通道',
    sse_only: '仅 SSE',
    disabled: '已停用',
    unassigned: '待分配'
  };

  function getOrCreateWebDeviceId() {
    let id = localStorage.getItem(DEVICE_ID_KEY);
    if (!id || !/^[A-Za-z0-9._-]{4,64}$/.test(id)) {
      const rand = new Uint8Array(6);
      crypto.getRandomValues(rand);
      const hex = Array.from(rand).map((b) => b.toString(16).padStart(2, '0')).join('');
      id = 'web-' + hex;
      localStorage.setItem(DEVICE_ID_KEY, id);
    }
    return id;
  }

  function detectBrowserName() {
    const ua = navigator.userAgent || '';
    const lower = ua.toLowerCase();
    let browser = '浏览器';
    if (lower.includes('edg/') || lower.includes('edga/') || lower.includes('edgios/')) browser = 'Edge';
    else if (lower.includes('opr/') || lower.includes('opera')) browser = 'Opera';
    else if (lower.includes('huaweibrowser')) browser = '华为浏览器';
    else if (lower.includes('firefox/') || lower.includes('fxios/')) browser = 'Firefox';
    else if (lower.includes('chrome/') || lower.includes('crios/')) browser = 'Chrome';
    else if (lower.includes('safari/')) browser = 'Safari';

    let os = '';
    if (lower.includes('openharmony') || lower.includes('harmonyos')) os = 'HarmonyOS';
    else if (lower.includes('android')) os = 'Android';
    else if (lower.includes('iphone') || lower.includes('ipad')) os = 'iOS';
    else if (lower.includes('windows nt')) os = 'Windows';
    else if (lower.includes('mac os x') || lower.includes('macintosh')) os = 'macOS';
    else if (lower.includes('linux')) os = 'Linux';

    return os ? (browser + ' · ' + os) : (browser + '控制台');
  }

  const webDeviceId = getOrCreateWebDeviceId();
  const defaultDeviceName = detectBrowserName();
  document.getElementById('browserDeviceIdLabel').textContent = webDeviceId;
  document.getElementById('loginDeviceName').value = defaultDeviceName;
  document.getElementById('regDeviceName').value = defaultDeviceName;

  const authView = document.getElementById('authView');
  const appShell = document.getElementById('appShell');
  const sidebar = document.getElementById('sidebar');
  const drawerMask = document.getElementById('drawerMask');
  const toastHost = document.getElementById('toastHost');
  const pendingTicketBox = document.getElementById('pendingTicketBox');
  const pendingTicketDesc = document.getElementById('pendingTicketDesc');
  const tabLogin = document.getElementById('tabLogin');
  const tabRegister = document.getElementById('tabRegister');
  const loginPane = document.getElementById('loginPane');
  const registerPane = document.getElementById('registerPane');
  const authModuleBadges = document.getElementById('authModuleBadges');
  const moduleBadges = document.getElementById('moduleBadges');
  const pageTitle = document.getElementById('pageTitle');
  const pageSub = document.getElementById('pageSub');
  const serverTimeLabel = document.getElementById('serverTimeLabel');
  const sidebarAvatar = document.getElementById('sidebarAvatar');
  const sidebarUsername = document.getElementById('sidebarUsername');
  const sidebarRole = document.getElementById('sidebarRole');
  const adminNavGroup = document.getElementById('adminNavGroup');
  const navPendingCount = document.getElementById('navPendingCount');
  const navDeviceCount = document.getElementById('navDeviceCount');
  const navPushCount = document.getElementById('navPushCount');
  const claimBanner = document.getElementById('claimBanner');
  const pendingBanner = document.getElementById('pendingBanner');
  const pendingBannerTitle = document.getElementById('pendingBannerTitle');
  const claimCard = document.getElementById('claimCard');
  const changePwdCard = document.getElementById('changePwdCard');
  const overviewKpis = document.getElementById('overviewKpis');
  const overviewAuthBadge = document.getElementById('overviewAuthBadge');
  const overviewCurrentDevice = document.getElementById('overviewCurrentDevice');
  const overviewModulesInfo = document.getElementById('overviewModulesInfo');
  const adminUsersContainer = document.getElementById('adminUsersContainer');
  const userSearchInput = document.getElementById('userSearchInput');
  const sessionsContainer = document.getElementById('sessionsContainer');
  const sseContainerDevices = document.getElementById('sseContainerDevices');
  const sseContainerSync = document.getElementById('sseContainerSync');
  const syncStats = document.getElementById('syncStats');
  const pollIntervalLabel = document.getElementById('pollIntervalLabel');
  const pushAllocationKpis = document.getElementById('pushAllocationKpis');
  const cleanupPushBtn = document.getElementById('cleanupPushBtn');
  const pushContainer = document.getElementById('pushContainer');

  const modalBackdrop = document.getElementById('modalBackdrop');
  const modalBox = document.getElementById('modalBox');
  const modalTitle = document.getElementById('modalTitle');
  const modalBody = document.getElementById('modalBody');
  const modalFoot = document.getElementById('modalFoot');

  let currentPage = 'overview';
  let currentAuth = null;
  let lastStatusData = null;
  let lastPushData = null;
  let pushFilter = 'all';
  let cachedUsers = [];
  let userStatusFilter = 'all';
  let ticketPollTimer = null;

  function el(tag, attrs, text) {
    const node = document.createElement(tag);
    if (attrs) {
      for (const [k, v] of Object.entries(attrs)) {
        if (k === 'className') node.className = v;
        else node.setAttribute(k, v);
      }
    }
    if (text !== undefined && text !== null) node.textContent = String(text);
    return node;
  }

  function clear(node) {
    while (node.firstChild) node.removeChild(node.firstChild);
  }

  function fmtTime(ms) {
    if (!ms || ms <= 0) return '从未';
    try {
      return new Date(ms).toLocaleString('zh-CN', { hour12: false });
    } catch (_) {
      return String(ms);
    }
  }

  function toast(text, type) {
    const node = el('div', { className: 'toast ' + (type || '') }, text);
    toastHost.appendChild(node);
    setTimeout(() => {
      if (node.parentNode) node.parentNode.removeChild(node);
    }, 3600);
  }

  function getToken() {
    return sessionStorage.getItem(TOKEN_KEY) || '';
  }

  function setMsg(targetId, text, isError) {
    const node = document.getElementById(targetId);
    node.textContent = text || '';
    node.className = text ? (isError ? 'err-text' : 'ok-text') : '';
  }

  function closeModal() {
    modalBackdrop.classList.add('hidden');
    modalBox.classList.remove('wide');
    clear(modalBody);
    clear(modalFoot);
  }

  function openModal(title, bodyBuilder, footButtons, options) {
    modalTitle.textContent = title;
    modalBox.classList.toggle('wide', Boolean(options && options.wide));
    clear(modalBody);
    clear(modalFoot);
    if (typeof bodyBuilder === 'function') bodyBuilder(modalBody);
    for (const btnCfg of (footButtons || [])) {
      const b = el('button', { className: btnCfg.className || '', type: 'button' }, btnCfg.label);
      b.addEventListener('click', () => {
        if (btnCfg.onClick) btnCfg.onClick(b);
      });
      modalFoot.appendChild(b);
    }
    modalBackdrop.classList.remove('hidden');
  }

  document.getElementById('modalCloseBtn').addEventListener('click', closeModal);
  modalBackdrop.addEventListener('click', (e) => {
    if (e.target === modalBackdrop) closeModal();
  });

  async function apiFetch(path, options, useAuth) {
    const headers = {
      Accept: 'application/json',
      ...((options && options.headers) || {})
    };
    if (useAuth !== false) {
      headers.Authorization = 'Bearer ' + getToken();
    }
    const resp = await fetch(path, { ...(options || {}), headers });
    const text = await resp.text();
    let data = {};
    try { data = text ? JSON.parse(text) : {}; } catch (_) {}
    if (!resp.ok) {
      const err = new Error(data.error || ('HTTP ' + resp.status));
      err.status = resp.status;
      err.data = data;
      throw err;
    }
    return data;
  }

  function toggleDrawer(open) {
    sidebar.classList.toggle('open', open);
    drawerMask.classList.toggle('hidden', !open);
  }
  document.getElementById('menuBtn').addEventListener('click', () => toggleDrawer(true));
  drawerMask.addEventListener('click', () => toggleDrawer(false));

  function switchPage(page) {
    if (page === 'users' && (!currentAuth || currentAuth.role !== 'admin')) {
      page = 'overview';
    }
    currentPage = page;
    const pages = ['overview', 'users', 'devices', 'sync', 'push', 'security'];
    for (const p of pages) {
      const sec = document.getElementById('page-' + p);
      if (sec) sec.classList.toggle('hidden', p !== page);
    }
    const navButtons = document.querySelectorAll('.nav-item[data-page]');
    for (const btn of navButtons) {
      btn.classList.toggle('active', btn.getAttribute('data-page') === page);
    }
    const meta = PAGE_META[page] || ['控制台', ''];
    pageTitle.textContent = meta[0];
    pageSub.textContent = meta[1];
    toggleDrawer(false);
    if (page === 'users' && currentAuth && currentAuth.role === 'admin') {
      loadAdminUsers();
    }
  }

  for (const btn of document.querySelectorAll('.nav-item[data-page]')) {
    btn.addEventListener('click', () => switchPage(btn.getAttribute('data-page')));
  }
  document.getElementById('goClaimBtn').addEventListener('click', () => switchPage('security'));
  document.getElementById('goUsersBtn').addEventListener('click', () => {
    userStatusFilter = 'pending';
    updateUserFilterPills();
    switchPage('users');
  });

  function loadPendingTicket() {
    try {
      const raw = localStorage.getItem(PENDING_TICKET_KEY);
      if (!raw) return null;
      const parsed = JSON.parse(raw);
      if (!parsed || !parsed.ticket || !parsed.userId) return null;
      return parsed;
    } catch (_) {
      return null;
    }
  }

  function savePendingTicket(obj) {
    if (!obj) localStorage.removeItem(PENDING_TICKET_KEY);
    else localStorage.setItem(PENDING_TICKET_KEY, JSON.stringify(obj));
    renderPendingTicketBox();
  }

  function stopTicketPolling() {
    if (ticketPollTimer) {
      clearInterval(ticketPollTimer);
      ticketPollTimer = null;
    }
  }

  function renderPendingTicketBox() {
    const pending = loadPendingTicket();
    if (!pending || getToken()) {
      pendingTicketBox.classList.add('hidden');
      stopTicketPolling();
      return;
    }
    pendingTicketBox.classList.remove('hidden');
    pendingTicketDesc.textContent =
      '账号 ' + pending.userId + '（设备 ' + (pending.deviceName || pending.deviceId || webDeviceId) +
      '）正在等待管理员审批，批准后将自动领取令牌并进入控制台。';
    if (!ticketPollTimer) {
      ticketPollTimer = setInterval(() => {
        if (!getToken() && loadPendingTicket()) checkPendingTicket(true);
        else stopTicketPolling();
      }, 5000);
    }
  }

  async function checkPendingTicket(silent) {
    const pending = loadPendingTicket();
    if (!pending) return;
    const btn = document.getElementById('checkTicketBtn');
    if (!silent) {
      btn.disabled = true;
      setMsg('pendingTicketMsg', '正在查询审批状态...', false);
    }
    try {
      const res = await apiFetch('/v1/auth/register/claim', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ registrationTicket: pending.ticket })
      }, false);
      if (res.status === 'active' && res.token) {
        sessionStorage.setItem(TOKEN_KEY, res.token);
        if (res.deviceId) localStorage.setItem(DEVICE_ID_KEY, res.deviceId);
        savePendingTicket(null);
        setMsg('pendingTicketMsg', '', false);
        await loadDashboard();
        toast('审批已通过，已自动为当前设备签发令牌', 'ok');
      } else if (!silent) {
        setMsg('pendingTicketMsg', res.message || '仍在等待管理员审批', false);
      }
    } catch (err) {
      const st = err.data && err.data.status;
      if (st === 'rejected' || st === 'expired' || st === 'consumed' || st === 'invalid' || err.status === 404 || err.status === 410) {
        savePendingTicket(null);
        setMsg('loginMsg', err.message, true);
      } else if (!silent) {
        setMsg('pendingTicketMsg', err.message, true);
      }
    } finally {
      if (!silent) btn.disabled = false;
    }
  }

  function switchAuthTab(mode) {
    const isLogin = mode === 'login';
    tabLogin.classList.toggle('active', isLogin);
    tabRegister.classList.toggle('active', !isLogin);
    loginPane.classList.toggle('hidden', !isLogin);
    registerPane.classList.toggle('hidden', isLogin);
  }
  tabLogin.addEventListener('click', () => switchAuthTab('login'));
  tabRegister.addEventListener('click', () => switchAuthTab('register'));

  function renderModuleBadges(target, modules) {
    clear(target);
    if (!modules) return;
    const items = [
      ['云同步', modules.sync],
      ['云推送', modules.push]
    ];
    for (const [label, on] of items) {
      const badge = el('span', { className: 'badge ' + (on ? 'b-ok' : 'b-muted') });
      badge.appendChild(el('span', { className: 'dot ' + (on ? 'dot-ok' : 'dot-muted') }));
      badge.appendChild(document.createTextNode(label + (on ? ' 运行中' : ' 未启用')));
      target.appendChild(badge);
    }
  }

  function renderOverview(data) {
    clear(overviewKpis);
    const sync = data.sync || {};
    const counts = sync.countsByKind || {};
    const sessions = data.sessions || [];
    const onlineSse = (sync.onlineSseDevices || []).length;
    const pushCount = data.push && data.push.enabled ? (data.push.deviceCount || 0) : 0;
    const pushEnabledCount = data.push && data.push.enabled
      ? (data.push.enabledDeviceCount !== undefined ? data.push.enabledDeviceCount : pushCount)
      : 0;

    const kpis = [
      ['同步版本', '#' + (sync.serverRev || 0), '最近更新：' + fmtTime(sync.updatedAtMs)],
      ['云端自建待办', String(counts.manual_todo || 0), '状态标记 ' + (counts.local_flag || 0) + ' 条'],
      ['活跃登录设备', String(sessions.length), '在线 SSE 连接 ' + onlineSse + ' 台'],
      ['云推送设备', data.push && data.push.enabled ? (pushEnabledCount + ' / ' + pushCount) : '未启用',
        data.push && data.push.enabled ? ('启用 ' + pushEnabledCount + ' 台 · 每 ' + Math.round((data.push.pollIntervalMs || 300000) / 60000) + ' 分钟轮询') : '未启用云推送模块']
    ];
    if (currentAuth && currentAuth.role === 'admin') {
      kpis.push([
        '待审批注册',
        String(currentAuth.pendingUserCount || 0),
        currentAuth.pendingUserCount > 0 ? '点击左侧「用户管理」处理' : '当前无待审批申请'
      ]);
    }
    for (const [label, val, foot] of kpis) {
      const card = el('div', { className: 'kpi' });
      card.appendChild(el('div', { className: 'kpi-label' }, label));
      card.appendChild(el('div', { className: 'kpi-val' }, val));
      card.appendChild(el('div', { className: 'kpi-foot' }, foot));
      overviewKpis.appendChild(card);
    }

    overviewAuthBadge.textContent = currentAuth.authType === 'session' ? '独立设备会话' : '旧版静态令牌';
    overviewAuthBadge.className = 'badge ' + (currentAuth.authType === 'session' ? 'b-ok' : 'b-warn');

    clear(overviewCurrentDevice);
    const devLines = [
      ['当前账号', data.userId + '（' + (currentAuth.role === 'admin' ? '管理员' : '普通用户') + '）'],
      ['设备名称', currentAuth.deviceName || currentAuth.deviceId || '未绑定设备'],
      ['设备 ID', currentAuth.deviceId || '静态共享令牌'],
      ['平台 / 系统', [PLATFORM_NAMES[currentAuth.platform] || currentAuth.platform, currentAuth.osInfo].filter(Boolean).join(' · ') || '-']
    ];
    for (const [k, v] of devLines) {
      const r = el('div', { className: 'row between', style: 'padding: 6px 0; border-bottom: 1px solid var(--border);' });
      r.appendChild(el('span', { className: 'muted' }, k));
      r.appendChild(el('span', { className: k === '设备 ID' ? 'mono' : '' }, v));
      overviewCurrentDevice.appendChild(r);
    }

    clear(overviewModulesInfo);
    const modLines = [
      ['账号与审批', '管理员审批模式 · 支持审批后自动领取本机令牌'],
      ['三端实时云同步', sync.enabled ? ('已启用 · 作息表 ' + (counts.schedule || 0) + ' · Bento 卡片 ' + (counts.overview_cards || 0)) : '已关闭'],
      ['云推送服务分配', data.push && data.push.enabled ? ('已启用 · 共 ' + pushCount + ' 台设备（运行中 ' + pushEnabledCount + ' 台）') : '云推送模块未启用']
    ];
    for (const [k, v] of modLines) {
      const r = el('div', { style: 'padding: 7px 0; border-bottom: 1px solid var(--border);' });
      r.appendChild(el('div', { style: 'font-weight: 600; font-size: 13px;' }, k));
      r.appendChild(el('div', { className: 'muted' }, v));
      overviewModulesInfo.appendChild(r);
    }
  }

  function renderSseTable(container, devices) {
    clear(container);
    if (!devices || devices.length === 0) {
      container.appendChild(el('div', { className: 'empty-state' }, '当前无在线 SSE 实时连接设备'));
      return;
    }
    const table = el('table');
    const thead = el('thead');
    const hr = el('tr');
    hr.appendChild(el('th', null, '设备 ID'));
    hr.appendChild(el('th', null, '建立连接时间'));
    thead.appendChild(hr);
    table.appendChild(thead);
    const tbody = el('tbody');
    for (const d of devices) {
      const tr = el('tr');
      tr.appendChild(el('td', { className: 'mono' }, d.deviceId));
      tr.appendChild(el('td', null, fmtTime(d.connectedAtMs)));
      tbody.appendChild(tr);
    }
    table.appendChild(tbody);
    container.appendChild(table);
  }

  function renderSessions(sessions) {
    clear(sessionsContainer);
    navDeviceCount.textContent = String((sessions || []).length);
    if (!sessions || sessions.length === 0) {
      sessionsContainer.appendChild(el('div', { className: 'empty-state' },
        '暂无设备会话（使用账号密码登录、审批领令牌或一次性配对码接入后将显示在此处）'));
      return;
    }
    const table = el('table');
    const thead = el('thead');
    const hr = el('tr');
    for (const h of ['设备名称 / ID', '平台与系统', '状态', '最近活跃 / IP', '操作']) {
      hr.appendChild(el('th', null, h));
    }
    thead.appendChild(hr);
    table.appendChild(thead);

    const tbody = el('tbody');
    for (const s of sessions) {
      const tr = el('tr');
      const tdName = el('td');
      const nameRow = el('div', { className: 'row', style: 'gap: 6px;' });
      nameRow.appendChild(el('strong', null, s.deviceName || s.deviceId));
      if (s.isCurrent) nameRow.appendChild(el('span', { className: 'badge b-accent' }, '当前设备'));
      tdName.appendChild(nameRow);
      tdName.appendChild(el('div', { className: 'mono muted' }, s.deviceId));
      tr.appendChild(tdName);

      const tdPlat = el('td');
      tdPlat.appendChild(el('div', null, PLATFORM_NAMES[s.platform] || s.platform));
      const meta = [s.osInfo, s.appVersion ? ('v' + s.appVersion) : ''].filter(Boolean).join(' · ');
      if (meta) tdPlat.appendChild(el('div', { className: 'muted' }, meta));
      tr.appendChild(tdPlat);

      const tdState = el('td');
      const stRow = el('div', { className: 'row', style: 'gap: 6px;' });
      if (s.sseOnline) stRow.appendChild(el('span', { className: 'badge b-ok' }, 'SSE 在线'));
      if (s.hasPushRegistration) stRow.appendChild(el('span', { className: 'badge b-ok' }, '已绑推送'));
      if (!s.sseOnline && !s.hasPushRegistration) stRow.appendChild(el('span', { className: 'badge b-muted' }, '空闲'));
      tdState.appendChild(stRow);
      tr.appendChild(tdState);

      const tdTime = el('td');
      tdTime.appendChild(el('div', null, fmtTime(s.lastSeenAt)));
      if (s.lastIp) tdTime.appendChild(el('div', { className: 'mono muted' }, s.lastIp));
      tr.appendChild(tdTime);

      const tdAct = el('td');
      const actRow = el('div', { className: 'row', style: 'gap: 6px;' });
      if (s.sseOnline) {
        const testBtn = el('button', { className: 'sm', type: 'button' }, '测试推送');
        testBtn.addEventListener('click', async () => {
          testBtn.disabled = true;
          try {
            const res = await apiFetch('/v1/auth/devices/' + encodeURIComponent(s.deviceId) + '/test-notify', {
              method: 'POST',
              body: JSON.stringify({
                title: '云推送测试',
                body: '收到来自控制台的实时推送通知（设备：' + (s.deviceName || s.deviceId) + '）',
              }),
            });
            toast('已发送实时测试推送到 ' + (s.deviceName || s.deviceId) + '（送达 ' + (res.delivered || 1) + '）', 'ok');
          } catch (err) {
            toast('测试推送失败：' + err.message, 'err');
          } finally {
            testBtn.disabled = false;
          }
        });
        actRow.appendChild(testBtn);
      }
      const renameBtn = el('button', { className: 'sm', type: 'button' }, '重命名');
      renameBtn.addEventListener('click', () => openRenameDeviceModal(s));
      actRow.appendChild(renameBtn);

      const kickBtn = el('button', { className: 'sm danger', type: 'button' }, s.isCurrent ? '注销本机' : '踢出');
      kickBtn.addEventListener('click', async () => {
        kickBtn.disabled = true;
        try {
          await apiFetch('/v1/auth/devices/' + encodeURIComponent(s.deviceId), { method: 'DELETE' });
          if (s.isCurrent) {
            sessionStorage.removeItem(TOKEN_KEY);
            showAuthView();
            return;
          }
          toast('已踢出设备 ' + (s.deviceName || s.deviceId), 'ok');
          await loadDashboard();
        } catch (err) {
          toast('操作失败：' + err.message, 'err');
          kickBtn.disabled = false;
        }
      });
      actRow.appendChild(kickBtn);
      tdAct.appendChild(actRow);
      tr.appendChild(tdAct);
      tbody.appendChild(tr);
    }
    table.appendChild(tbody);
    sessionsContainer.appendChild(table);
  }

  function openRenameDeviceModal(session) {
    let inputEl = null;
    openModal('重命名设备', (body) => {
      const f = el('div', { className: 'field' });
      f.appendChild(el('label', null, '设备名称（ID：' + session.deviceId + '）'));
      inputEl = el('input', { type: 'text', value: session.deviceName || session.deviceId });
      f.appendChild(inputEl);
      body.appendChild(f);
    }, [
      { label: '取消', onClick: closeModal },
      {
        label: '保存名称',
        className: 'primary',
        onClick: async (btn) => {
          const nextName = (inputEl.value || '').trim();
          if (!nextName) return;
          btn.disabled = true;
          try {
            await apiFetch('/v1/auth/devices/' + encodeURIComponent(session.deviceId), {
              method: 'PATCH',
              headers: { 'Content-Type': 'application/json' },
              body: JSON.stringify({ deviceName: nextName })
            });
            closeModal();
            toast('设备名称已更新为 ' + nextName, 'ok');
            await loadDashboard();
          } catch (err) {
            toast('重命名失败：' + err.message, 'err');
            btn.disabled = false;
          }
        }
      }
    ]);
  }

  async function triggerCreatePairCode() {
    try {
      const res = await apiFetch('/v1/auth/pair-code', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: '{}'
      });
      const pairUrl = 'utodo-sync://v1?url=' + encodeURIComponent(window.location.origin) + '&pairCode=' + encodeURIComponent(res.pairCode);
      openModal('一次性新设备配对码', (body) => {
        body.appendChild(el('div', { className: 'muted', style: 'margin-bottom: 10px;' },
          '有效期 5 分钟，仅限单次使用。新设备兑换后会获得独立令牌，不会共享当前浏览器会话。'));
        body.appendChild(el('div', { style: 'font-weight: 600; font-size: 12px;' }, '完整配对链接（推荐复制到客户端）'));
        body.appendChild(el('div', { className: 'code-box mono' }, pairUrl));
        body.appendChild(el('div', { style: 'font-weight: 600; font-size: 12px; margin-top: 10px;' }, '纯配对码'));
        body.appendChild(el('div', { className: 'code-box mono' }, res.pairCode));
      }, [
        { label: '关闭', onClick: closeModal },
        {
          label: '复制配对链接',
          className: 'primary',
          onClick: async () => {
            try {
              await navigator.clipboard.writeText(pairUrl);
              toast('已复制一次性新设备配对链接到剪贴板', 'ok');
            } catch (_) {
              toast('当前浏览器不允许自动写入剪贴板，请手动复制上方链接', 'err');
            }
          }
        }
      ]);
    } catch (err) {
      toast('生成配对码失败：' + err.message, 'err');
    }
  }

  function renderSync(sync) {
    clear(syncStats);
    const devices = (sync && sync.onlineSseDevices) || [];
    renderSseTable(sseContainerDevices, devices);
    renderSseTable(sseContainerSync, devices);
    if (!sync || !sync.enabled) {
      syncStats.appendChild(el('div', { className: 'empty-state' }, '云同步模块当前已关闭'));
      return;
    }
    const c = sync.countsByKind || {};
    const stats = [
      ['当前版本 (serverRev)', '#' + (sync.serverRev || 0), '上次同步：' + fmtTime(sync.updatedAtMs)],
      ['自建待办', String(c.manual_todo || 0), 'manual_todo'],
      ['状态标记', String(c.local_flag || 0), '完成 / 星标 / 已读 / 我的一天'],
      ['课程时间表', String(c.schedule || 0), 'schedule'],
      ['Bento 卡片', String(c.overview_cards || 0), 'overview_cards'],
      ['在线 SSE 设备', String(devices.length), '实时变更推送']
    ];
    for (const [label, val, foot] of stats) {
      const box = el('div', { className: 'kpi' });
      box.appendChild(el('div', { className: 'kpi-label' }, label));
      box.appendChild(el('div', { className: 'kpi-val' }, val));
      box.appendChild(el('div', { className: 'kpi-foot' }, foot));
      syncStats.appendChild(box);
    }
  }

  function updatePushFilterPills() {
    for (const p of document.querySelectorAll('#pushFilterPills .pill')) {
      p.classList.toggle('active', p.getAttribute('data-filter') === pushFilter);
    }
  }

  for (const p of document.querySelectorAll('#pushFilterPills .pill')) {
    p.addEventListener('click', () => {
      pushFilter = p.getAttribute('data-filter') || 'all';
      updatePushFilterPills();
      renderPush(lastPushData);
    });
  }

  function openPushAllocationModal(dev, caps) {
    let enabledCheck;
    let categorySelect;
    let profileInput;
    let sseCheck;
    const profiles = (caps && Array.isArray(caps.huaweiProfiles) && caps.huaweiProfiles.length > 0)
      ? caps.huaweiProfiles
      : ['default'];

    openModal('云推送服务分配：' + dev.deviceId, (body) => {
      body.appendChild(el('div', { className: 'muted', style: 'margin-bottom: 12px;' },
        '按设备是否启用云推送及指定的云推送类别分配后台轮询与投递服务；暂停后将立即跳过后台轮询，客户端上报快照不会覆盖此处分配。'));

      const fEnable = el('div', { className: 'field' });
      const lEnable = el('label', { className: 'check-row' });
      enabledCheck = el('input', { type: 'checkbox' });
      enabledCheck.checked = dev.pushEnabled !== false;
      lEnable.appendChild(enabledCheck);
      lEnable.appendChild(document.createTextNode('启用该设备的云推送轮询与消息投递'));
      fEnable.appendChild(lEnable);
      body.appendChild(fEnable);

      const fCat = el('div', { className: 'field' });
      fCat.appendChild(el('label', null, '云推送服务类别'));
      categorySelect = el('select');
      for (const [val, lbl] of PUSH_CATEGORY_OPTIONS) {
        const opt = el('option', { value: val }, lbl);
        if ((dev.pushCategory || 'auto') === val) opt.selected = true;
        categorySelect.appendChild(opt);
      }
      fCat.appendChild(categorySelect);
      body.appendChild(fCat);

      const fProf = el('div', { className: 'field' });
      fProf.appendChild(el('label', null, '华为 Push Kit Profile（当前可用：' + profiles.join(', ') + '）'));
      profileInput = el('input', { type: 'text', value: dev.pushProfile || 'default', placeholder: 'default' });
      fProf.appendChild(profileInput);
      body.appendChild(fProf);

      const fSse = el('div', { className: 'field' });
      const lSse = el('label', { className: 'check-row' });
      sseCheck = el('input', { type: 'checkbox' });
      sseCheck.checked = dev.enableSseNotifications !== false;
      lSse.appendChild(sseCheck);
      lSse.appendChild(document.createTextNode('同时允许通过 SSE 向在线端镜像实时通知'));
      fSse.appendChild(lSse);
      body.appendChild(fSse);
    }, [
      { label: '取消', onClick: closeModal },
      {
        label: '保存服务分配',
        className: 'primary',
        onClick: async (btn) => {
          btn.disabled = true;
          try {
            await apiFetch('/v1/devices/' + encodeURIComponent(dev.deviceId), {
              method: 'PATCH',
              headers: { 'Content-Type': 'application/json' },
              body: JSON.stringify({
                pushEnabled: enabledCheck.checked,
                pushCategory: categorySelect.value,
                pushProfile: (profileInput.value || '').trim() || 'default',
                enableSseNotifications: sseCheck.checked
              })
            });
            closeModal();
            toast('已更新设备 ' + dev.deviceId + ' 的云推送服务分配', 'ok');
            await loadDashboard();
          } catch (err) {
            toast('保存失败：' + err.message, 'err');
            btn.disabled = false;
          }
        }
      }
    ]);
  }

  function openDeletePushDeviceModal(dev) {
    openModal('删除云推送设备', (body) => {
      body.appendChild(el('p', { style: 'margin: 0 0 8px; font-size: 13px;' },
        '确定删除推送设备 ' + dev.deviceId + ' 吗？'));
      body.appendChild(el('div', { className: 'muted' },
        '删除后服务端将立即清除该设备的加密会话凭据与轮询记录，不会影响云同步待办数据；若旧设备后续再次打开应用可重新注册。'));
    }, [
      { label: '取消', onClick: closeModal },
      {
        label: '确认删除',
        className: 'danger',
        onClick: async (btn) => {
          btn.disabled = true;
          try {
            await apiFetch('/v1/devices/' + encodeURIComponent(dev.deviceId), { method: 'DELETE' });
            closeModal();
            toast('已清理推送设备 ' + dev.deviceId, 'ok');
            await loadDashboard();
          } catch (err) {
            toast('删除失败：' + err.message, 'err');
            btn.disabled = false;
          }
        }
      }
    ]);
  }

  function openCleanupPushModal() {
    let daysSelect;
    let onlyDisabledCheck;
    let previewBox;
    let lastPreviewIds = [];

    async function refreshPreview() {
      clear(previewBox);
      previewBox.appendChild(el('div', { className: 'muted' }, '正在检索符合条件的设备...'));
      try {
        const res = await apiFetch('/v1/devices/cleanup', {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({
            staleDays: Number(daysSelect.value) || 3,
            onlyDisabled: onlyDisabledCheck.checked,
            dryRun: true
          })
        });
        lastPreviewIds = res.matchedDeviceIds || [];
        clear(previewBox);
        if (lastPreviewIds.length === 0) {
          previewBox.appendChild(el('div', { className: 'muted' }, '当前条件下没有可清理的陈旧设备。'));
          return;
        }
        previewBox.appendChild(el('div', { style: 'font-weight: 600; font-size: 13px; margin-bottom: 6px;' },
          '将清理以下 ' + lastPreviewIds.length + ' 台设备：'));
        for (const item of (res.matchedDevices || [])) {
          const line = el('div', { className: 'code-box' });
          line.textContent = item.deviceId + ' · ' + (item.allocationLabel || item.allocatedService) +
            ' · 上次上报：' + fmtTime(item.snapshotUpdatedAt) + '（约 ' + (item.staleDays || 0) + ' 天前）';
          previewBox.appendChild(line);
        }
      } catch (err) {
        clear(previewBox);
        previewBox.appendChild(el('div', { className: 'err-text' }, '检索失败：' + err.message));
      }
    }

    openModal('清理长期未上报的云推送设备', (body) => {
      body.appendChild(el('div', { className: 'muted', style: 'margin-bottom: 12px;' },
        '根据「客户端上次上报时间」批量清理已卸载、换机或旧版迁移遗留的失效推送设备。'));

      const fDays = el('div', { className: 'field' });
      fDays.appendChild(el('label', null, '未上报时间阈值'));
      daysSelect = el('select');
      for (const [val, txt] of [['1', '超过 1 天未上报'], ['3', '超过 3 天未上报（推荐）'], ['7', '超过 7 天未上报'], ['30', '超过 30 天未上报']]) {
        const opt = el('option', { value: val }, txt);
        if (val === '3') opt.selected = true;
        daysSelect.appendChild(opt);
      }
      daysSelect.addEventListener('change', refreshPreview);
      fDays.appendChild(daysSelect);
      body.appendChild(fDays);

      const fOnly = el('div', { className: 'field' });
      const lOnly = el('label', { className: 'check-row' });
      onlyDisabledCheck = el('input', { type: 'checkbox' });
      onlyDisabledCheck.addEventListener('change', refreshPreview);
      lOnly.appendChild(onlyDisabledCheck);
      lOnly.appendChild(document.createTextNode('仅清理已停用云推送的设备'));
      fOnly.appendChild(lOnly);
      body.appendChild(fOnly);

      previewBox = el('div', { style: 'margin-top: 10px;' });
      body.appendChild(previewBox);
      refreshPreview();
    }, [
      { label: '取消', onClick: closeModal },
      {
        label: '确认清理',
        className: 'danger',
        onClick: async (btn) => {
          if (lastPreviewIds.length === 0) {
            toast('当前没有可清理的设备', 'err');
            return;
          }
          btn.disabled = true;
          try {
            const res = await apiFetch('/v1/devices/cleanup', {
              method: 'POST',
              headers: { 'Content-Type': 'application/json' },
              body: JSON.stringify({ deviceIds: lastPreviewIds, dryRun: false })
            });
            closeModal();
            toast('已清理 ' + (res.removedCount || 0) + ' 台陈旧推送设备', 'ok');
            await loadDashboard();
          } catch (err) {
            toast('清理失败：' + err.message, 'err');
            btn.disabled = false;
          }
        }
      }
    ]);
  }

  cleanupPushBtn.addEventListener('click', openCleanupPushModal);

  function renderPush(push) {
    lastPushData = push;
    clear(pushContainer);
    clear(pushAllocationKpis);
    const devices = (push && push.devices) || [];
    const alloc = (push && push.serviceAllocation) || {};
    const byCat = alloc.byCategory || {};
    navPushCount.textContent = push && push.enabled ? String(devices.length) : '-';
    cleanupPushBtn.classList.toggle('hidden', !push || !push.enabled || devices.length === 0);

    if (!push || !push.enabled) {
      pollIntervalLabel.textContent = '未配置推送密钥或已关闭';
      pushContainer.appendChild(el('div', { className: 'empty-state' },
        '推送模块当前未启用。若需开启，请配置 DATA_ENCRYPTION_KEY 与推送服务后重启。'));
      return;
    }

    const mins = Math.round((push.pollIntervalMs || 300000) / 60000);
    const caps = push.capabilities || {};
    const modeTags = [];
    if (caps.huaweiDirect) modeTags.push('华为 Push Kit 直连 (' + ((caps.huaweiProfiles || []).join(', ') || 'default') + ')');
    if (caps.relayClient) modeTags.push('Push Relay 中继');
    if (caps.relayServer) modeTags.push('已开启中继服务端');
    if (caps.inbox) modeTags.push('安卓离线收件箱');
    if (caps.webhooks) modeTags.push('Webhook / Bark / ntfy / Gotify / 企微飞书钉钉');
    if (caps.sse) modeTags.push('SSE 实时通知');
    pollIntervalLabel.textContent = '轮询周期：每 ' + mins + ' 分钟 · 可用服务：' + (modeTags.join(' + ') || '基础');

    const kpiRows = [
      ['已启用云推送', String(alloc.enabledCount || 0), '停用 ' + (alloc.disabledCount || 0) + ' 台 · 总计 ' + devices.length + ' 台'],
      ['华为直连 / 中继', String((byCat.huawei_direct || 0) + (byCat.huawei_relay || 0)), '直连 ' + (byCat.huawei_direct || 0) + ' · 中继 ' + (byCat.huawei_relay || 0)],
      ['安卓自适应 / Webhook / SSE', String((byCat.android_pull || 0) + (byCat.webhook || 0) + (byCat.sse_only || 0)), '安卓 ' + (byCat.android_pull || 0) + ' · Hook ' + (byCat.webhook || 0) + ' · SSE ' + (byCat.sse_only || 0)],
      ['长期未上报 (>3天)', String(alloc.staleCount || 0), (alloc.staleCount || 0) > 0 ? '建议核对后清理陈旧设备' : '所有设备均保持活跃']
    ];
    for (const [label, val, foot] of kpiRows) {
      const box = el('div', { className: 'kpi' });
      box.appendChild(el('div', { className: 'kpi-label' }, label));
      box.appendChild(el('div', { className: 'kpi-val' }, val));
      box.appendChild(el('div', { className: 'kpi-foot' }, foot));
      pushAllocationKpis.appendChild(box);
    }

    if (devices.length === 0) {
      pushContainer.appendChild(el('div', { className: 'empty-state' }, '尚未注册任何推送设备。鸿蒙端、Webhook 或纯 SSE 轮询设备注册后将显示在此处。'));
      return;
    }

    const filtered = devices.filter((dev) => {
      if (pushFilter === 'all') return true;
      if (pushFilter === 'enabled') return dev.pushEnabled !== false;
      if (pushFilter === 'disabled') return dev.pushEnabled === false;
      if (pushFilter === 'stale') return Boolean(dev.isStale);
      return dev.allocatedService === pushFilter;
    });

    if (filtered.length === 0) {
      pushContainer.appendChild(el('div', { className: 'empty-state' }, '当前筛选条件下没有匹配的云推送设备'));
      return;
    }

    for (const dev of filtered) {
      const isEnabled = dev.pushEnabled !== false;
      const cardCls = 'device-card' + (!isEnabled ? ' disabled-card' : (dev.isStale ? ' stale-card' : ''));
      const card = el('div', { className: cardCls });
      const top = el('div', { className: 'row between' });
      const titleBox = el('div', { className: 'row', style: 'gap: 8px; flex-wrap: wrap;' });
      const platLabel = PLATFORM_NAMES[dev.platform] || '';
      if (platLabel && dev.platform && dev.platform !== 'unknown') {
        titleBox.appendChild(el('span', { className: 'badge b-muted' }, platLabel));
      }
      if (dev.deviceName) {
        titleBox.appendChild(el('span', { style: 'font-weight: 700;' }, dev.deviceName));
        titleBox.appendChild(el('span', { className: 'mono muted', style: 'font-size: 12px;' }, dev.deviceId));
      } else {
        titleBox.appendChild(el('span', { className: 'mono', style: 'font-weight: 700;' }, dev.deviceId));
      }
      if (dev.sseOnline) {
        titleBox.appendChild(el('span', { className: 'badge b-ok' }, 'SSE 在线'));
      }

      titleBox.appendChild(el('span', { className: 'badge ' + (isEnabled ? 'b-ok' : 'b-muted') },
        isEnabled ? '云推送已启用' : '已停用云推送'));

      const svcName = PUSH_CATEGORY_NAMES[dev.allocatedService] || dev.allocationLabel || dev.allocatedService || '待分配';
      const reqSuffix = dev.pushCategory === 'auto' ? ' (自动)' : ' (指定)';
      const svcBadgeCls = !isEnabled ? 'b-muted' : (dev.allocationReady ? 'b-accent' : 'b-warn');
      titleBox.appendChild(el('span', { className: 'badge ' + svcBadgeCls },
        '服务：' + svcName + (isEnabled ? reqSuffix : '')));

      if (dev.isStale) {
        titleBox.appendChild(el('span', { className: 'badge b-warn' }, (dev.staleDays || 3) + ' 天未上报'));
      }
      if (dev.hasPushToken && dev.tokenInvalidatedAt > 0) {
        titleBox.appendChild(el('span', { className: 'badge b-err' }, 'Push Token 已失效'));
      }
      for (const ch of (dev.channels || [])) {
        if (ch.enabled === false) continue;
        titleBox.appendChild(el('span', { className: 'badge b-muted' },
          (ch.name || ch.type) + (ch.host ? (' · ' + ch.host) : '')));
      }
      top.appendChild(titleBox);

      const actRow = el('div', { className: 'row', style: 'gap: 6px;' });

      const toggleBtn = el('button', { className: 'sm', type: 'button' }, isEnabled ? '停用推送' : '启用推送');
      toggleBtn.addEventListener('click', async () => {
        toggleBtn.disabled = true;
        try {
          await apiFetch('/v1/devices/' + encodeURIComponent(dev.deviceId), {
            method: 'PATCH',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ pushEnabled: !isEnabled })
          });
          toast((isEnabled ? '已停用设备 ' : '已启用设备 ') + dev.deviceId + ' 的云推送', 'ok');
          await loadDashboard();
        } catch (err) {
          toast('操作失败：' + err.message, 'err');
          toggleBtn.disabled = false;
        }
      });
      actRow.appendChild(toggleBtn);

      const allocBtn = el('button', { className: 'sm', type: 'button' }, '服务分配');
      allocBtn.addEventListener('click', () => openPushAllocationModal(dev, caps));
      actRow.appendChild(allocBtn);

      const testBtn = el('button', { className: 'sm', type: 'button' }, '测试通知');
      testBtn.disabled = !isEnabled;
      testBtn.addEventListener('click', async () => {
        testBtn.disabled = true;
        testBtn.textContent = '发送中...';
        try {
          const res = await apiFetch('/v1/devices/' + encodeURIComponent(dev.deviceId) + '/test-push', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: '{}'
          });
          const svcLabel = PUSH_CATEGORY_NAMES[res.allocatedService] || res.allocatedService || '云推送';
          toast('已通过「' + svcLabel + '」向设备 ' + dev.deviceId + ' 发送测试通知', 'ok');
        } catch (err) {
          toast('测试推送失败：' + err.message, 'err');
        } finally {
          testBtn.disabled = !isEnabled;
          testBtn.textContent = '测试通知';
        }
      });
      actRow.appendChild(testBtn);

      const pollBtn = el('button', { className: 'sm primary', type: 'button' }, '立即轮询');
      pollBtn.disabled = !isEnabled;
      pollBtn.addEventListener('click', async () => {
        pollBtn.disabled = true;
        pollBtn.textContent = '轮询中...';
        try {
          await apiFetch('/v1/devices/' + encodeURIComponent(dev.deviceId) + '/poll', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: '{}'
          });
          toast('设备 ' + dev.deviceId + ' 轮询完成', 'ok');
          await loadDashboard();
        } catch (err) {
          toast('轮询失败：' + err.message, 'err');
        } finally {
          pollBtn.disabled = !isEnabled;
          pollBtn.textContent = '立即轮询';
        }
      });
      actRow.appendChild(pollBtn);

      const delBtn = el('button', { className: 'sm danger', type: 'button' }, '删除');
      delBtn.addEventListener('click', () => openDeletePushDeviceModal(dev));
      actRow.appendChild(delBtn);

      top.appendChild(actRow);
      card.appendChild(top);

      card.appendChild(el('div', { className: 'muted', style: 'margin-top: 6px;' },
        '服务分配说明：' + (dev.allocationReason || '-') +
        (dev.enableSseNotifications !== false ? ' · SSE 镜像已开' : ' · SSE 镜像已关')));

      card.appendChild(el('div', { className: 'muted', style: 'margin-top: 4px;' },
        '学期 ' + dev.term + ' · 学校 #' + dev.universityId +
        ' · 已上传待办 ' + dev.todoCount + ' 条 · 课表 ' + dev.scheduleCount + ' 项' +
        ' · 客户端上报：' + fmtTime(dev.snapshotUpdatedAt) +
        ' · 最近轮询：' + fmtTime(dev.lastPollAt)));

      if (dev.pushError) {
        card.appendChild(el('div', { className: 'err-text' }, '推送异常：' + dev.pushError));
      }

      const sGrid = el('div', { className: 'source-grid' });
      const sources = dev.sources || {};
      for (const key of Object.keys(SOURCE_NAMES)) {
        const s = sources[key] || {};
        const box = el('div', { className: 'source-box' });
        const head = el('div', { className: 'row between' });
        head.appendChild(el('strong', null, SOURCE_NAMES[key]));
        const configured = key === 'electricity'
          ? Boolean(dev.hasElectricityAccount)
          : (dev.configuredSessions || []).includes(key);
        let bCls = 'b-muted';
        let bTxt = '未配置';
        if (configured) {
          if (s.sessionExpired) { bCls = 'b-err'; bTxt = '会话过期'; }
          else if (s.lastError) { bCls = 'b-warn'; bTxt = '异常'; }
          else if (s.initialized) { bCls = 'b-ok'; bTxt = '正常 (' + (s.itemCount || 0) + ')'; }
          else { bCls = 'b-muted'; bTxt = '待首次轮询'; }
        }
        head.appendChild(el('span', { className: 'badge ' + bCls }, bTxt));
        box.appendChild(head);
        if (s.lastSuccessAt > 0) {
          box.appendChild(el('div', { className: 'muted', style: 'margin-top: 4px;' }, '成功：' + fmtTime(s.lastSuccessAt)));
        }
        if (s.lastError) {
          box.appendChild(el('div', { className: 'err-text' }, s.lastError));
        }
        sGrid.appendChild(box);
      }
      card.appendChild(sGrid);
      pushContainer.appendChild(card);
    }
  }

  /* ==================== 用户管理（管理员） ==================== */
  function updateUserFilterPills() {
    for (const p of document.querySelectorAll('#userFilterPills .pill')) {
      p.classList.toggle('active', p.getAttribute('data-filter') === userStatusFilter);
    }
  }

  for (const p of document.querySelectorAll('#userFilterPills .pill')) {
    p.addEventListener('click', () => {
      userStatusFilter = p.getAttribute('data-filter') || 'all';
      updateUserFilterPills();
      renderUsersTable();
    });
  }
  userSearchInput.addEventListener('input', () => renderUsersTable());

  function updatePendingIndicators(pendingCount) {
    if (pendingCount > 0) {
      navPendingCount.textContent = String(pendingCount);
      navPendingCount.className = 'nav-count alert';
      navPendingCount.classList.remove('hidden');
      pendingBannerTitle.textContent = '当前有 ' + pendingCount + ' 个待审批的新用户注册申请';
      pendingBanner.classList.remove('hidden');
    } else {
      navPendingCount.classList.add('hidden');
      pendingBanner.classList.add('hidden');
    }
  }

  function renderUsersTable() {
    clear(adminUsersContainer);
    const q = (userSearchInput.value || '').trim().toLowerCase();
    const list = cachedUsers.filter((u) => {
      if (userStatusFilter !== 'all' && u.status !== userStatusFilter) return false;
      if (q) {
        const hay = [u.userId, u.note, u.displayName].join(' ').toLowerCase();
        if (!hay.includes(q)) return false;
      }
      return true;
    });

    if (list.length === 0) {
      adminUsersContainer.appendChild(el('div', { className: 'empty-state' }, '当前筛选条件下没有匹配的用户'));
      return;
    }

    const table = el('table');
    const thead = el('thead');
    const hr = el('tr');
    for (const h of ['用户', '状态', '备注 / 注册来源设备', '数据与会话', '创建时间', '操作']) {
      hr.appendChild(el('th', null, h));
    }
    thead.appendChild(hr);
    table.appendChild(thead);

    const tbody = el('tbody');
    for (const u of list) {
      const tr = el('tr');
      const isSelf = Boolean(currentAuth && u.userId === currentAuth.userId);

      // 用户列
      const tdUser = el('td');
      const uWrap = el('div', { className: 'row', style: 'gap: 9px; flex-wrap: nowrap;' });
      uWrap.appendChild(el('div', { className: 'avatar-circle sm' }, (u.userId || 'U').slice(0, 1).toUpperCase()));
      const uInfo = el('div');
      const uTitle = el('div', { className: 'row', style: 'gap: 6px;' });
      uTitle.appendChild(el('strong', { className: 'mono' }, u.userId));
      if (u.role === 'admin') uTitle.appendChild(el('span', { className: 'badge b-accent' }, '管理员'));
      if (isSelf) uTitle.appendChild(el('span', { className: 'badge b-muted' }, '本人'));
      uInfo.appendChild(uTitle);
      uWrap.appendChild(uInfo);
      tdUser.appendChild(uWrap);
      tr.appendChild(tdUser);

      // 状态列
      const tdSt = el('td');
      const stCls = u.status === 'active' ? 'b-ok' : (u.status === 'pending' ? 'b-warn' : 'b-err');
      const stTxt = u.status === 'active' ? '正常' : (u.status === 'pending' ? '待审批' : '已停用');
      tdSt.appendChild(el('span', { className: 'badge ' + stCls }, stTxt));
      tr.appendChild(tdSt);

      // 备注与来源设备
      const tdNote = el('td');
      tdNote.appendChild(el('div', { className: 'muted' }, u.note || '-'));
      if (u.pendingDevice) {
        const pd = u.pendingDevice;
        const devDesc = [pd.deviceName, PLATFORM_NAMES[pd.platform] || pd.platform, pd.osInfo].filter(Boolean).join(' · ');
        tdNote.appendChild(el('div', { className: 'mono muted' }, '来源：' + devDesc));
      }
      tr.appendChild(tdNote);

      // 数据统计
      const tdStat = el('td');
      tdStat.appendChild(el('div', { className: 'muted' }, '同步 #' + u.serverRev + ' · 推送 ' + u.pushDeviceCount));
      tdStat.appendChild(el('div', { className: 'muted' }, '活跃会话 ' + u.activeSessionCount + ' 台'));
      tr.appendChild(tdStat);

      // 创建时间
      tr.appendChild(el('td', { className: 'muted' }, fmtTime(u.createdAt)));

      // 操作
      const tdAct = el('td');
      const actRow = el('div', { className: 'row', style: 'gap: 6px;' });
      if (u.status === 'pending') {
        const okBtn = el('button', { className: 'sm primary', type: 'button' }, '批准');
        okBtn.addEventListener('click', async () => {
          okBtn.disabled = true;
          try {
            await apiFetch('/v1/admin/users/' + encodeURIComponent(u.userId) + '/approve', { method: 'POST', body: '{}' });
            toast('已批准账号 ' + u.userId + '（用户设备将自动领取令牌）', 'ok');
            await loadAdminUsers();
          } catch (err) {
            toast('批准失败：' + err.message, 'err');
            okBtn.disabled = false;
          }
        });
        const rejBtn = el('button', { className: 'sm danger', type: 'button' }, '拒绝');
        rejBtn.addEventListener('click', async () => {
          rejBtn.disabled = true;
          try {
            await apiFetch('/v1/admin/users/' + encodeURIComponent(u.userId) + '/reject', { method: 'POST', body: '{}' });
            toast('已拒绝并移除注册申请 ' + u.userId, 'ok');
            await loadAdminUsers();
          } catch (err) {
            toast('拒绝失败：' + err.message, 'err');
            rejBtn.disabled = false;
          }
        });
        actRow.appendChild(okBtn);
        actRow.appendChild(rejBtn);
      } else {
        const devBtn = el('button', { className: 'sm', type: 'button' }, '设备');
        devBtn.addEventListener('click', () => openUserDevicesModal(u));
        actRow.appendChild(devBtn);

        const pwdBtn = el('button', { className: 'sm', type: 'button' }, '改密');
        pwdBtn.addEventListener('click', () => openResetPasswordModal(u));
        actRow.appendChild(pwdBtn);

        if (!isSelf) {
          const nextRole = u.role === 'admin' ? 'user' : 'admin';
          const roleBtn = el('button', { className: 'sm', type: 'button' }, nextRole === 'admin' ? '设为管理员' : '降为普通');
          roleBtn.addEventListener('click', async () => {
            roleBtn.disabled = true;
            try {
              await apiFetch('/v1/admin/users/' + encodeURIComponent(u.userId) + '/role', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ role: nextRole })
              });
              toast('已更新 ' + u.userId + ' 角色为 ' + (nextRole === 'admin' ? '管理员' : '普通用户'), 'ok');
              await loadAdminUsers();
            } catch (err) {
              toast('角色修改失败：' + err.message, 'err');
              roleBtn.disabled = false;
            }
          });
          actRow.appendChild(roleBtn);

          const nextStatus = u.status === 'active' ? 'disabled' : 'active';
          const stBtn = el('button', { className: 'sm ' + (nextStatus === 'disabled' ? 'danger' : ''), type: 'button' },
            nextStatus === 'disabled' ? '停用' : '启用');
          stBtn.addEventListener('click', async () => {
            stBtn.disabled = true;
            try {
              await apiFetch('/v1/admin/users/' + encodeURIComponent(u.userId) + '/status', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ status: nextStatus })
              });
              toast('已' + (nextStatus === 'disabled' ? '停用' : '启用') + '账号 ' + u.userId, 'ok');
              await loadAdminUsers();
            } catch (err) {
              toast('状态更新失败：' + err.message, 'err');
              stBtn.disabled = false;
            }
          });
          actRow.appendChild(stBtn);

          const delBtn = el('button', { className: 'sm danger', type: 'button' }, '删除');
          delBtn.addEventListener('click', () => openDeleteUserModal(u));
          actRow.appendChild(delBtn);
        }
      }
      tdAct.appendChild(actRow);
      tr.appendChild(tdAct);
      tbody.appendChild(tr);
    }
    table.appendChild(tbody);
    adminUsersContainer.appendChild(table);
  }

  async function loadAdminUsers() {
    try {
      const data = await apiFetch('/v1/admin/users');
      cachedUsers = data.users || [];
      const pendingCount = data.pendingCount || 0;
      if (currentAuth) currentAuth.pendingUserCount = pendingCount;
      updatePendingIndicators(pendingCount);
      if (lastStatusData) renderOverview(lastStatusData);
      renderUsersTable();
    } catch (err) {
      clear(adminUsersContainer);
      adminUsersContainer.appendChild(el('div', { className: 'err-text' }, '加载用户列表失败：' + err.message));
    }
  }

  function openCreateUserModal() {
    let uInput, pInput, rSelect, nInput, msgEl;
    openModal('新建用户（立即激活）', (body) => {
      const f1 = el('div', { className: 'field' });
      f1.appendChild(el('label', null, '用户名（2–32 位字母、数字、._-）'));
      uInput = el('input', { type: 'text', placeholder: '例如 lisi' });
      f1.appendChild(uInput);
      body.appendChild(f1);

      const f2 = el('div', { className: 'field' });
      f2.appendChild(el('label', null, '初始密码（至少 8 位）'));
      pInput = el('input', { type: 'password', placeholder: '设置初始登录密码' });
      f2.appendChild(pInput);
      body.appendChild(f2);

      const f3 = el('div', { className: 'field' });
      f3.appendChild(el('label', null, '角色'));
      rSelect = el('select');
      rSelect.appendChild(el('option', { value: 'user' }, '普通用户'));
      rSelect.appendChild(el('option', { value: 'admin' }, '管理员'));
      f3.appendChild(rSelect);
      body.appendChild(f3);

      const f4 = el('div', { className: 'field' });
      f4.appendChild(el('label', null, '备注（可选）'));
      nInput = el('input', { type: 'text', placeholder: '例如 室友 / 测试账号' });
      f4.appendChild(nInput);
      body.appendChild(f4);

      msgEl = el('div', { className: 'err-text' });
      body.appendChild(msgEl);
    }, [
      { label: '取消', onClick: closeModal },
      {
        label: '创建账号',
        className: 'primary',
        onClick: async (btn) => {
          msgEl.textContent = '';
          btn.disabled = true;
          try {
            await apiFetch('/v1/admin/users', {
              method: 'POST',
              headers: { 'Content-Type': 'application/json' },
              body: JSON.stringify({
                username: (uInput.value || '').trim(),
                password: pInput.value || '',
                role: rSelect.value,
                note: (nInput.value || '').trim()
              })
            });
            closeModal();
            toast('已创建用户 ' + (uInput.value || '').trim(), 'ok');
            await loadAdminUsers();
          } catch (err) {
            msgEl.textContent = err.message;
            btn.disabled = false;
          }
        }
      }
    ]);
  }
  document.getElementById('newUserBtn').addEventListener('click', openCreateUserModal);

  function openResetPasswordModal(user) {
    let pInput, revokeCheck, msgEl;
    openModal('重置密码 · ' + user.userId, (body) => {
      const f1 = el('div', { className: 'field' });
      f1.appendChild(el('label', null, '新密码（至少 8 位）'));
      pInput = el('input', { type: 'password', placeholder: '输入新密码' });
      f1.appendChild(pInput);
      body.appendChild(f1);

      const chkWrap = el('label', { className: 'check-row' });
      revokeCheck = el('input', { type: 'checkbox' });
      revokeCheck.checked = true;
      chkWrap.appendChild(revokeCheck);
      chkWrap.appendChild(document.createTextNode('重置后强制下线该用户的全部已登录设备'));
      body.appendChild(chkWrap);

      msgEl = el('div', { className: 'err-text' });
      body.appendChild(msgEl);
    }, [
      { label: '取消', onClick: closeModal },
      {
        label: '确认重置',
        className: 'primary',
        onClick: async (btn) => {
          msgEl.textContent = '';
          btn.disabled = true;
          try {
            const res = await apiFetch('/v1/admin/users/' + encodeURIComponent(user.userId) + '/reset-password', {
              method: 'POST',
              headers: { 'Content-Type': 'application/json' },
              body: JSON.stringify({
                newPassword: pInput.value || '',
                revokeSessions: Boolean(revokeCheck.checked)
              })
            });
            closeModal();
            toast('已重置 ' + user.userId + ' 密码' + (res.revokedCount > 0 ? ('（已下线 ' + res.revokedCount + ' 台设备）') : ''), 'ok');
            await loadAdminUsers();
          } catch (err) {
            msgEl.textContent = err.message;
            btn.disabled = false;
          }
        }
      }
    ]);
  }

  async function openUserDevicesModal(user) {
    openModal('活跃设备 · ' + user.userId, (body) => {
      body.appendChild(el('div', { className: 'muted' }, '正在加载设备列表...'));
    }, [
      { label: '关闭', onClick: closeModal },
      {
        label: '全部强制下线',
        className: 'danger',
        onClick: async (btn) => {
          btn.disabled = true;
          try {
            const res = await apiFetch('/v1/admin/users/' + encodeURIComponent(user.userId) + '/revoke-sessions', {
              method: 'POST',
              body: '{}'
            });
            closeModal();
            toast('已下线 ' + user.userId + ' 的 ' + (res.revokedCount || 0) + ' 台设备', 'ok');
            await loadAdminUsers();
          } catch (err) {
            toast('操作失败：' + err.message, 'err');
            btn.disabled = false;
          }
        }
      }
    ], { wide: true });

    try {
      const data = await apiFetch('/v1/admin/users/' + encodeURIComponent(user.userId) + '/devices');
      clear(modalBody);
      const list = data.devices || [];
      if (list.length === 0) {
        modalBody.appendChild(el('div', { className: 'empty-state' }, '该用户当前没有活跃登录设备'));
        return;
      }
      const wrap = el('div', { className: 'table-wrap' });
      const table = el('table');
      const thead = el('thead');
      const hr = el('tr');
      for (const h of ['设备名称 / ID', '平台与系统', '状态', '最近活跃 / IP']) hr.appendChild(el('th', null, h));
      thead.appendChild(hr);
      table.appendChild(thead);
      const tbody = el('tbody');
      for (const d of list) {
        const tr = el('tr');
        const td1 = el('td');
        td1.appendChild(el('div', { style: 'font-weight: 600;' }, d.deviceName || d.deviceId));
        td1.appendChild(el('div', { className: 'mono muted' }, d.deviceId));
        tr.appendChild(td1);

        tr.appendChild(el('td', null, [PLATFORM_NAMES[d.platform] || d.platform, d.osInfo, d.appVersion ? ('v' + d.appVersion) : ''].filter(Boolean).join(' · ')));

        const tdSt = el('td');
        if (d.sseOnline) tdSt.appendChild(el('span', { className: 'badge b-ok' }, 'SSE 在线'));
        else if (d.hasPushRegistration) tdSt.appendChild(el('span', { className: 'badge b-ok' }, '已绑推送'));
        else tdSt.appendChild(el('span', { className: 'badge b-muted' }, '空闲'));
        tr.appendChild(tdSt);

        const tdT = el('td');
        tdT.appendChild(el('div', null, fmtTime(d.lastSeenAt)));
        if (d.lastIp) tdT.appendChild(el('div', { className: 'mono muted' }, d.lastIp));
        tr.appendChild(tdT);
        tbody.appendChild(tr);
      }
      table.appendChild(tbody);
      wrap.appendChild(table);
      modalBody.appendChild(wrap);
    } catch (err) {
      clear(modalBody);
      modalBody.appendChild(el('div', { className: 'err-text' }, '加载失败：' + err.message));
    }
  }

  function openDeleteUserModal(user) {
    let purgeCheck;
    openModal('删除账号 · ' + user.userId, (body) => {
      body.appendChild(el('div', { style: 'margin-bottom: 12px;' },
        '确定永久删除账号 ' + user.userId + ' 吗？该用户的全部设备令牌将立即失效且无法恢复。'));
      const chkWrap = el('label', { className: 'check-row' });
      purgeCheck = el('input', { type: 'checkbox' });
      chkWrap.appendChild(purgeCheck);
      chkWrap.appendChild(document.createTextNode('同时清空该用户的云同步记录与推送设备数据（不可撤销）'));
      body.appendChild(chkWrap);
    }, [
      { label: '取消', onClick: closeModal },
      {
        label: '确认删除',
        className: 'danger-solid',
        onClick: async (btn) => {
          btn.disabled = true;
          try {
            const q = purgeCheck.checked ? '?purgeData=1' : '';
            await apiFetch('/v1/admin/users/' + encodeURIComponent(user.userId) + q, { method: 'DELETE' });
            closeModal();
            toast('已删除用户 ' + user.userId, 'ok');
            await loadAdminUsers();
          } catch (err) {
            toast('删除失败：' + err.message, 'err');
            btn.disabled = false;
          }
        }
      }
    ]);
  }

  /* ==================== 登录态与主加载 ==================== */
  function showAuthView() {
    currentAuth = null;
    lastStatusData = null;
    appShell.classList.add('hidden');
    authView.classList.remove('hidden');
    toggleDrawer(false);
    renderPendingTicketBox();
  }

  async function loadDashboard() {
    const data = await apiFetch('/v1/status');
    lastStatusData = data;
    currentAuth = { ...(data.auth || {}), userId: data.userId };
    stopTicketPolling();

    authView.classList.add('hidden');
    appShell.classList.remove('hidden');

    sidebarAvatar.textContent = (data.userId || 'U').slice(0, 1).toUpperCase();
    sidebarUsername.textContent = data.userId;
    sidebarRole.textContent = currentAuth.role === 'admin' ? '管理员' : '普通用户';
    serverTimeLabel.textContent = '服务器时间 ' + fmtTime(data.serverTimeMs);

    renderModuleBadges(moduleBadges, data.modules);

    const needClaim = currentAuth.authType === 'legacy_token' && !currentAuth.hasPassword;
    claimBanner.classList.toggle('hidden', !needClaim);
    claimCard.classList.toggle('hidden', !needClaim);
    changePwdCard.classList.toggle('hidden', !currentAuth.hasPassword);

    const isAdmin = currentAuth.role === 'admin';
    adminNavGroup.classList.toggle('hidden', !isAdmin);
    updatePendingIndicators(isAdmin ? (currentAuth.pendingUserCount || 0) : 0);

    renderOverview(data);
    renderSessions(data.sessions || []);
    renderSync(data.sync);
    renderPush(data.push);

    if (isAdmin) {
      await loadAdminUsers();
    }
    switchPage(currentPage);
  }

  async function loadPublicInfo() {
    try {
      const [h, info] = await Promise.all([
        fetch('/healthz').then((r) => r.json()).catch(() => null),
        fetch('/v1/auth/info').then((r) => r.json()).catch(() => null)
      ]);
      if (h && h.modules) renderModuleBadges(authModuleBadges, h.modules);
      if (info && info.legacyTokensEnabled === false) {
        document.getElementById('legacyBox').classList.add('hidden');
      }
    } catch (_) {}
  }

  document.getElementById('checkTicketBtn').addEventListener('click', () => checkPendingTicket(false));
  document.getElementById('cancelTicketBtn').addEventListener('click', () => {
    savePendingTicket(null);
    setMsg('pendingTicketMsg', '', false);
  });

  document.getElementById('loginBtn').addEventListener('click', async () => {
    const username = document.getElementById('loginUsername').value.trim();
    const password = document.getElementById('loginPassword').value;
    const deviceName = document.getElementById('loginDeviceName').value.trim() || defaultDeviceName;
    setMsg('loginMsg', '', false);
    if (!username || !password) {
      setMsg('loginMsg', '请输入用户名和密码', true);
      return;
    }
    const btn = document.getElementById('loginBtn');
    btn.disabled = true;
    try {
      const res = await apiFetch('/v1/auth/login', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ username, password, deviceId: webDeviceId, deviceName, platform: 'web' })
      }, false);
      sessionStorage.setItem(TOKEN_KEY, res.token);
      if (res.deviceId) localStorage.setItem(DEVICE_ID_KEY, res.deviceId);
      savePendingTicket(null);
      document.getElementById('loginPassword').value = '';
      currentPage = 'overview';
      await loadDashboard();
      toast('登录成功，欢迎回来 ' + res.userId, 'ok');
    } catch (err) {
      setMsg('loginMsg', err.message, true);
    } finally {
      btn.disabled = false;
    }
  });

  document.getElementById('loginPassword').addEventListener('keydown', (e) => {
    if (e.key === 'Enter') document.getElementById('loginBtn').click();
  });

  document.getElementById('legacyLoginBtn').addEventListener('click', async () => {
    const token = document.getElementById('legacyTokenInput').value.trim();
    setMsg('loginMsg', '', false);
    if (token.length < 32) {
      setMsg('loginMsg', '旧版静态 Token 长度至少 32 位', true);
      return;
    }
    sessionStorage.setItem(TOKEN_KEY, token);
    try {
      currentPage = 'overview';
      await loadDashboard();
      document.getElementById('legacyTokenInput').value = '';
    } catch (err) {
      sessionStorage.removeItem(TOKEN_KEY);
      setMsg('loginMsg', '令牌验证失败：' + err.message, true);
    }
  });

  document.getElementById('registerBtn').addEventListener('click', async () => {
    const username = document.getElementById('regUsername').value.trim();
    const password = document.getElementById('regPassword').value;
    const password2 = document.getElementById('regPassword2').value;
    const deviceName = document.getElementById('regDeviceName').value.trim() || defaultDeviceName;
    const note = document.getElementById('regNote').value.trim();
    setMsg('registerMsg', '', false);
    if (password !== password2) {
      setMsg('registerMsg', '两次输入的密码不一致', true);
      return;
    }
    const btn = document.getElementById('registerBtn');
    btn.disabled = true;
    try {
      const res = await apiFetch('/v1/auth/register', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ username, password, note, deviceId: webDeviceId, deviceName, platform: 'web' })
      }, false);
      document.getElementById('regPassword').value = '';
      document.getElementById('regPassword2').value = '';
      if (res.status === 'active' && res.token) {
        sessionStorage.setItem(TOKEN_KEY, res.token);
        if (res.deviceId) localStorage.setItem(DEVICE_ID_KEY, res.deviceId);
        currentPage = 'overview';
        await loadDashboard();
        toast(res.message || '首个管理员账号已激活并自动登录', 'ok');
        return;
      }
      if (res.status === 'pending' && res.registrationTicket) {
        savePendingTicket({
          userId: res.userId,
          ticket: res.registrationTicket,
          expiresAt: res.ticketExpiresAt || 0,
          deviceId: res.deviceId || webDeviceId,
          deviceName: res.deviceName || deviceName
        });
      }
      setMsg('registerMsg', res.message || '注册申请已提交', false);
    } catch (err) {
      setMsg('registerMsg', err.message, true);
    } finally {
      btn.disabled = false;
    }
  });

  document.getElementById('claimBtn').addEventListener('click', async () => {
    const p1 = document.getElementById('claimPwd').value;
    const p2 = document.getElementById('claimPwd2').value;
    setMsg('claimMsg', '', false);
    if (p1 !== p2) {
      setMsg('claimMsg', '两次输入的密码不一致', true);
      return;
    }
    const btn = document.getElementById('claimBtn');
    btn.disabled = true;
    try {
      const res = await apiFetch('/v1/auth/password', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ newPassword: p1 })
      });
      document.getElementById('claimPwd').value = '';
      document.getElementById('claimPwd2').value = '';
      toast(res.message || '密码设置成功', 'ok');
      await loadDashboard();
    } catch (err) {
      setMsg('claimMsg', err.message, true);
    } finally {
      btn.disabled = false;
    }
  });

  document.getElementById('savePwdBtn').addEventListener('click', async () => {
    const currentPassword = document.getElementById('oldPwdInput').value;
    const newPassword = document.getElementById('newPwdInput').value;
    const revokeOtherSessions = document.getElementById('revokeOthersCheck').checked;
    setMsg('changePwdMsg', '', false);
    try {
      const res = await apiFetch('/v1/auth/password', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ currentPassword, newPassword, revokeOtherSessions })
      });
      document.getElementById('oldPwdInput').value = '';
      document.getElementById('newPwdInput').value = '';
      document.getElementById('revokeOthersCheck').checked = false;
      toast(res.message || '密码修改成功', 'ok');
      if (revokeOtherSessions) await loadDashboard();
    } catch (err) {
      setMsg('changePwdMsg', err.message, true);
    }
  });

  document.getElementById('createPairBtn').addEventListener('click', triggerCreatePairCode);
  document.getElementById('devicesPairBtn').addEventListener('click', triggerCreatePairCode);
  document.getElementById('refreshBtn').addEventListener('click', () => {
    loadDashboard().then(() => toast('状态已刷新', 'ok')).catch((err) => toast('刷新失败：' + err.message, 'err'));
  });
  document.getElementById('logoutBtn').addEventListener('click', async () => {
    try { await apiFetch('/v1/auth/logout', { method: 'POST', body: '{}' }); } catch (_) {}
    sessionStorage.removeItem(TOKEN_KEY);
    showAuthView();
  });

  loadPublicInfo();
  if (getToken()) {
    loadDashboard().catch(() => {
      sessionStorage.removeItem(TOKEN_KEY);
      showAuthView();
    });
  } else {
    renderPendingTicketBox();
  }
})();
</script>
</body>
</html>`;
}

module.exports = { renderAdminHtml };
