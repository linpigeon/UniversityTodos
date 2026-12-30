'use strict';

/**
 * 零外部依赖的统一云服务 Web 管理面板（GET /admin）。
 * - Win11 Fluent 2 × Bento 视觉语言（浅色暖灰 / 深色炭灰 Mica 毛玻璃 + 单一强调蓝 + 左侧指示条导航 + Bento 概览网格）；
 * - 严格区分「客户端设备管理」与「浏览器控制台登录记录（仅作记录）」；
 * - 完整保留：用户管理（筛选/搜索/新建/审批/拒绝/设备/改密/角色/启停/删除）、一次性配对码、注册待审批票据自动领令牌、
 *   设备测试推送/重命名/踢出、云推送服务分配与陈旧设备清理、账号安全与旧令牌认领、实时 SSE 观察者无刷新跳动；
 * - 全部动态内容仅通过 DOM textContent 渲染，零外链，兼容严格 CSP。
 */
function renderAdminHtml() {
  return `<!DOCTYPE html>
<html lang="zh-CN" data-theme="auto">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>UniversityTodos 统一云服务控制台</title>
<style>
  :root,
  html[data-theme="light"] {
    --bg: #FAF9F8;
    --bg-glow: radial-gradient(circle at 10% 6%, rgba(37, 100, 207, 0.11), transparent 42%),
               radial-gradient(circle at 90% 14%, rgba(96, 165, 250, 0.09), transparent 38%),
               radial-gradient(circle at 50% 100%, rgba(37, 100, 207, 0.05), transparent 45%);
    --sidebar-bg: rgba(243, 242, 241, 0.82);
    --topbar-bg: rgba(250, 249, 248, 0.78);
    --card: rgba(255, 255, 255, 0.84);
    --card-solid: #FFFFFF;
    --surface: rgba(243, 242, 241, 0.72);
    --hover: rgba(240, 239, 238, 0.9);
    --border: rgba(229, 227, 225, 0.95);
    --border-strong: rgba(200, 198, 196, 0.95);
    --text: #1B1B1B;
    --text-2: #5C5C5C;
    --muted: #8A8886;
    --accent: #2564CF;
    --accent-hover: #1B4EA8;
    --accent-soft: #E8F0FD;
    --accent-soft-hover: #D6E4FB;
    --ok: #107C10;
    --ok-bg: #DFF6DD;
    --warn: #9D5D00;
    --warn-bg: #FFF4CE;
    --err: #C42B1C;
    --err-bg: #FDE7E9;
    --neutral-bg: rgba(235, 234, 232, 0.78);
    --shadow-sm: 0 2px 10px rgba(0, 0, 0, 0.035), inset 0 1px 0 rgba(255, 255, 255, 0.75);
    --shadow-md: 0 14px 36px rgba(0, 0, 0, 0.12), inset 0 1px 0 rgba(255, 255, 255, 0.8);
    --blur: blur(20px);
    --radius: 12px;
    --sidebar-w: 248px;
  }
  @media (prefers-color-scheme: dark) {
    html[data-theme="auto"] {
      --bg: #1C1C1C;
      --bg-glow: radial-gradient(circle at 12% 8%, rgba(76, 141, 255, 0.15), transparent 44%),
                 radial-gradient(circle at 88% 18%, rgba(56, 189, 248, 0.08), transparent 40%),
                 radial-gradient(circle at 50% 100%, rgba(76, 141, 255, 0.06), transparent 45%);
      --sidebar-bg: rgba(38, 38, 38, 0.84);
      --topbar-bg: rgba(31, 31, 31, 0.78);
      --card: rgba(46, 46, 46, 0.78);
      --card-solid: #2B2B2B;
      --surface: rgba(56, 56, 56, 0.68);
      --hover: rgba(62, 62, 62, 0.9);
      --border: rgba(255, 255, 255, 0.09);
      --border-strong: rgba(255, 255, 255, 0.17);
      --text: #FFFFFF;
      --text-2: #D2D0CE;
      --muted: #9E9C9A;
      --accent: #4C8DFF;
      --accent-hover: #6FA5FF;
      --accent-soft: rgba(76, 141, 255, 0.18);
      --accent-soft-hover: rgba(76, 141, 255, 0.26);
      --ok: #6CCB5F;
      --ok-bg: rgba(108, 203, 95, 0.16);
      --warn: #FCE100;
      --warn-bg: rgba(252, 225, 0, 0.14);
      --err: #F1707B;
      --err-bg: rgba(241, 112, 123, 0.16);
      --neutral-bg: rgba(255, 255, 255, 0.07);
      --shadow-sm: 0 4px 18px rgba(0, 0, 0, 0.28), inset 0 1px 0 rgba(255, 255, 255, 0.06);
      --shadow-md: 0 18px 46px rgba(0, 0, 0, 0.52), inset 0 1px 0 rgba(255, 255, 255, 0.08);
    }
  }
  html[data-theme="dark"] {
    --bg: #1C1C1C;
    --bg-glow: radial-gradient(circle at 12% 8%, rgba(76, 141, 255, 0.15), transparent 44%),
               radial-gradient(circle at 88% 18%, rgba(56, 189, 248, 0.08), transparent 40%),
               radial-gradient(circle at 50% 100%, rgba(76, 141, 255, 0.06), transparent 45%);
    --sidebar-bg: rgba(38, 38, 38, 0.84);
    --topbar-bg: rgba(31, 31, 31, 0.78);
    --card: rgba(46, 46, 46, 0.78);
    --card-solid: #2B2B2B;
    --surface: rgba(56, 56, 56, 0.68);
    --hover: rgba(62, 62, 62, 0.9);
    --border: rgba(255, 255, 255, 0.09);
    --border-strong: rgba(255, 255, 255, 0.17);
    --text: #FFFFFF;
    --text-2: #D2D0CE;
    --muted: #9E9C9A;
    --accent: #4C8DFF;
    --accent-hover: #6FA5FF;
    --accent-soft: rgba(76, 141, 255, 0.18);
    --accent-soft-hover: rgba(76, 141, 255, 0.26);
    --ok: #6CCB5F;
    --ok-bg: rgba(108, 203, 95, 0.16);
    --warn: #FCE100;
    --warn-bg: rgba(252, 225, 0, 0.14);
    --err: #F1707B;
    --err-bg: rgba(241, 112, 123, 0.16);
    --neutral-bg: rgba(255, 255, 255, 0.07);
    --shadow-sm: 0 4px 18px rgba(0, 0, 0, 0.28), inset 0 1px 0 rgba(255, 255, 255, 0.06);
    --shadow-md: 0 18px 46px rgba(0, 0, 0, 0.52), inset 0 1px 0 rgba(255, 255, 255, 0.08);
  }

  * { box-sizing: border-box; }
  html, body { height: 100%; margin: 0; }
  body {
    font-family: "Segoe UI Variable", "Segoe UI", -apple-system, BlinkMacSystemFont, "PingFang SC", "Microsoft YaHei", sans-serif;
    background-color: var(--bg);
    background-image: var(--bg-glow);
    background-attachment: fixed;
    color: var(--text);
    line-height: 1.5;
    font-size: 13.5px;
    -webkit-font-smoothing: antialiased;
  }
  .hidden { display: none !important; }
  .mono { font-family: "Cascadia Code", ui-monospace, SFMono-Regular, Menlo, Consolas, monospace; font-size: 12px; }
  .tabular { font-variant-numeric: tabular-nums; }
  .muted { color: var(--muted); font-size: 12px; }
  .ok-text { color: var(--ok); font-size: 12px; margin-top: 8px; }
  .err-text { color: var(--err); font-size: 12px; margin-top: 8px; word-break: break-word; }

  /* Fluent 控件 */
  input[type="text"], input[type="password"], select {
    width: 100%;
    padding: 8.5px 12px;
    border: 1px solid var(--border);
    border-bottom: 1.5px solid var(--border-strong);
    border-radius: 7px;
    background: var(--card);
    color: var(--text);
    font-size: 13px;
    outline: none;
    transition: border-color 0.15s, box-shadow 0.15s, background 0.15s;
  }
  input[type="text"]:focus, input[type="password"]:focus, select:focus {
    border-color: var(--accent);
    border-bottom-color: var(--accent);
    box-shadow: 0 0 0 3px var(--accent-soft);
    background: var(--card-solid);
  }
  button {
    display: inline-flex;
    align-items: center;
    justify-content: center;
    gap: 6px;
    padding: 7.5px 13px;
    border-radius: 7px;
    border: 1px solid var(--border);
    background: var(--card);
    color: var(--text);
    font-size: 13px;
    font-weight: 500;
    cursor: pointer;
    transition: background 0.14s, border-color 0.14s, transform 0.1s, opacity 0.14s;
    white-space: nowrap;
  }
  button:hover:not(:disabled) { background: var(--hover); border-color: var(--border-strong); }
  button:active:not(:disabled) { transform: scale(0.98); }
  button.primary {
    background: var(--accent);
    border-color: var(--accent);
    color: #FFFFFF;
    box-shadow: 0 2px 8px rgba(37, 100, 207, 0.24);
  }
  button.primary:hover:not(:disabled) { background: var(--accent-hover); border-color: var(--accent-hover); }
  button.danger { color: var(--err); border-color: rgba(196, 43, 28, 0.35); background: transparent; }
  button.danger:hover:not(:disabled) { background: var(--err-bg); border-color: var(--err); }
  button.danger-solid { background: var(--err); border-color: var(--err); color: #FFFFFF; }
  button.ghost { background: transparent; border-color: transparent; }
  button.ghost:hover:not(:disabled) { background: var(--neutral-bg); border-color: transparent; }
  button.sm { padding: 5px 10px; font-size: 12px; border-radius: 6px; }
  button:disabled { opacity: 0.5; cursor: not-allowed; }

  .badge {
    display: inline-flex;
    align-items: center;
    gap: 5px;
    padding: 2px 9px;
    border-radius: 999px;
    font-size: 11.5px;
    font-weight: 600;
    line-height: 1.45;
  }
  .b-ok { background: var(--ok-bg); color: var(--ok); }
  .b-warn { background: var(--warn-bg); color: var(--warn); }
  .b-err { background: var(--err-bg); color: var(--err); }
  .b-accent { background: var(--accent-soft); color: var(--accent); }
  .b-muted { background: var(--neutral-bg); color: var(--text-2); }

  .dot { width: 7px; height: 7px; border-radius: 50%; display: inline-block; flex-shrink: 0; }
  .dot-ok { background: var(--ok); }
  .dot-warn { background: var(--warn); }
  .dot-err { background: var(--err); }
  .dot-muted { background: var(--muted); }
  .dot-pulse {
    background: var(--ok);
    box-shadow: 0 0 0 0 rgba(108, 203, 95, 0.55);
    animation: pulse 2.4s infinite;
  }
  @keyframes pulse {
    0% { box-shadow: 0 0 0 0 rgba(108, 203, 95, 0.55); }
    70% { box-shadow: 0 0 0 7px rgba(108, 203, 95, 0); }
    100% { box-shadow: 0 0 0 0 rgba(108, 203, 95, 0); }
  }
  .rev-pop { animation: revPop 0.5s ease; }
  @keyframes revPop {
    0% { transform: scale(1); }
    45% { transform: scale(1.14); color: var(--accent); }
    100% { transform: scale(1); }
  }

  .row { display: flex; flex-wrap: wrap; gap: 10px; align-items: center; }
  .between { justify-content: space-between; }
  .field { margin-bottom: 12px; }
  .field label { display: block; font-size: 12px; font-weight: 600; color: var(--text-2); margin-bottom: 5px; }
  label.check-row { display: inline-flex; align-items: center; gap: 7px; font-size: 12.5px; color: var(--text-2); cursor: pointer; user-select: none; }

  /* 登录 / 注册页（Acrylic 居中卡） */
  .auth-view {
    min-height: 100vh;
    display: flex;
    flex-direction: column;
    align-items: center;
    justify-content: center;
    padding: 24px 16px;
    position: relative;
  }
  .auth-theme-bar { position: fixed; top: 16px; right: 16px; z-index: 10; }
  .auth-card {
    width: 100%;
    max-width: 380px;
    background: var(--card);
    backdrop-filter: var(--blur);
    -webkit-backdrop-filter: var(--blur);
    border: 1px solid var(--border);
    border-radius: 16px;
    padding: 28px 26px 22px;
    box-shadow: var(--shadow-md);
  }
  .auth-brand { display: flex; align-items: center; gap: 12px; margin-bottom: 20px; }
  .brand-logo {
    width: 38px;
    height: 38px;
    border-radius: 10px;
    background: linear-gradient(135deg, var(--accent), var(--accent-hover));
    color: #FFFFFF;
    display: flex;
    align-items: center;
    justify-content: center;
    font-weight: 800;
    font-size: 15px;
    letter-spacing: -0.02em;
    flex-shrink: 0;
    box-shadow: 0 4px 12px rgba(37, 100, 207, 0.28);
  }
  .auth-brand h1 { margin: 0; font-size: 17px; font-weight: 700; }
  .auth-brand .sub { font-size: 12px; color: var(--muted); margin-top: 2px; }
  .seg-tabs {
    display: grid;
    grid-template-columns: 1fr 1fr;
    gap: 4px;
    padding: 4px;
    background: var(--neutral-bg);
    border-radius: 9px;
    margin-bottom: 18px;
  }
  .seg-tab {
    border: 0;
    background: transparent;
    color: var(--text-2);
    font-weight: 600;
    padding: 7px 12px;
    border-radius: 6px;
  }
  .seg-tab.active {
    background: var(--card-solid);
    color: var(--text);
    box-shadow: var(--shadow-sm);
  }
  .pending-box {
    background: var(--warn-bg);
    border: 1px solid rgba(157, 93, 0, 0.28);
    border-radius: 10px;
    padding: 12px 14px;
    margin-bottom: 16px;
  }
  details { margin-top: 14px; border-top: 1px solid var(--border); padding-top: 12px; }
  summary { cursor: pointer; font-size: 12px; color: var(--muted); user-select: none; }

  /* Fluent 2 主工作区壳 */
  .app-shell { display: flex; min-height: 100vh; }
  .sidebar {
    width: var(--sidebar-w);
    background: var(--sidebar-bg);
    backdrop-filter: var(--blur);
    -webkit-backdrop-filter: var(--blur);
    border-right: 1px solid var(--border);
    display: flex;
    flex-direction: column;
    position: fixed;
    top: 0;
    bottom: 0;
    left: 0;
    z-index: 40;
    transition: transform 0.22s cubic-bezier(0.16, 1, 0.3, 1);
  }
  .sidebar-head {
    padding: 18px 16px 14px;
    display: flex;
    align-items: center;
    gap: 10px;
    border-bottom: 1px solid var(--border);
  }
  .sidebar-head .brand-logo { width: 32px; height: 32px; border-radius: 8px; font-size: 13px; }
  .sidebar-title { font-size: 14px; font-weight: 700; line-height: 1.2; }
  .sidebar-sub { font-size: 11px; color: var(--muted); margin-top: 1px; }
  .sidebar-nav { flex: 1; overflow-y: auto; padding: 10px 10px; }
  .nav-group-label {
    font-size: 11px;
    font-weight: 600;
    color: var(--muted);
    letter-spacing: 0.04em;
    padding: 12px 12px 6px;
  }
  .nav-item {
    position: relative;
    width: 100%;
    justify-content: space-between;
    padding: 8.5px 12px;
    margin-bottom: 2px;
    border-radius: 7px;
    border: 0;
    background: transparent;
    color: var(--text-2);
    font-size: 13px;
    font-weight: 500;
    text-align: left;
  }
  .nav-item:hover:not(:disabled) { background: var(--hover); color: var(--text); border-color: transparent; }
  .nav-item.active {
    background: var(--accent-soft);
    color: var(--accent);
    font-weight: 600;
  }
  .nav-item.active::before {
    content: "";
    position: absolute;
    left: 0;
    top: 7px;
    bottom: 7px;
    width: 3px;
    border-radius: 99px;
    background: var(--accent);
  }
  .nav-item-left { display: inline-flex; align-items: center; gap: 9px; }
  .nav-ico { width: 16px; height: 16px; flex-shrink: 0; stroke: currentColor; fill: none; stroke-width: 1.8; stroke-linecap: round; stroke-linejoin: round; }
  .nav-count {
    font-size: 11px;
    font-weight: 700;
    padding: 1px 7px;
    border-radius: 999px;
    background: var(--neutral-bg);
    color: var(--text-2);
    font-variant-numeric: tabular-nums;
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
    background: linear-gradient(135deg, var(--accent), var(--accent-hover));
    color: #FFFFFF;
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
    background: var(--topbar-bg);
    backdrop-filter: var(--blur);
    -webkit-backdrop-filter: var(--blur);
    border-bottom: 1px solid var(--border);
    padding: 12px 24px;
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: 12px;
  }
  .topbar-left { display: flex; align-items: center; gap: 10px; min-width: 0; }
  .page-title { margin: 0; font-size: 18px; font-weight: 700; letter-spacing: -0.01em; }
  .page-sub { font-size: 12px; color: var(--muted); }
  .menu-btn { display: none; padding: 6px 9px; }

  .content { padding: 20px 24px 52px; max-width: 1260px; width: 100%; }

  /* Bento 卡片与统计 */
  .card {
    background: var(--card);
    backdrop-filter: var(--blur);
    -webkit-backdrop-filter: var(--blur);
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
    padding: 13px 16px;
    border-radius: var(--radius);
    border: 1px solid var(--accent);
    background: var(--accent-soft);
    margin-bottom: 16px;
  }
  .banner.warn { border-color: rgba(157, 93, 0, 0.42); background: var(--warn-bg); }

  .bento-grid {
    display: grid;
    grid-template-columns: repeat(12, minmax(0, 1fr));
    gap: 14px;
    margin-bottom: 16px;
  }
  .bento-hero {
    grid-column: span 4;
    background: linear-gradient(135deg, var(--accent-soft), var(--card));
    border: 1px solid var(--border);
    border-radius: var(--radius);
    padding: 18px 20px;
    box-shadow: var(--shadow-sm);
    display: flex;
    flex-direction: column;
    justify-content: space-between;
    min-height: 128px;
  }
  .bento-stat {
    grid-column: span 2;
    background: var(--card);
    backdrop-filter: var(--blur);
    -webkit-backdrop-filter: var(--blur);
    border: 1px solid var(--border);
    border-radius: var(--radius);
    padding: 15px 16px;
    box-shadow: var(--shadow-sm);
    display: flex;
    flex-direction: column;
    justify-content: space-between;
    min-height: 128px;
  }
  .kpi-grid {
    display: grid;
    grid-template-columns: repeat(auto-fit, minmax(180px, 1fr));
    gap: 12px;
    margin-bottom: 16px;
  }
  .kpi {
    background: var(--card);
    backdrop-filter: var(--blur);
    -webkit-backdrop-filter: var(--blur);
    border: 1px solid var(--border);
    border-radius: var(--radius);
    padding: 15px 16px;
    box-shadow: var(--shadow-sm);
  }
  .kpi-label { font-size: 12px; color: var(--muted); display: flex; align-items: center; justify-content: space-between; gap: 6px; }
  .kpi-val { font-size: 26px; font-weight: 750; margin-top: 6px; font-variant-numeric: tabular-nums; letter-spacing: -0.02em; }
  .kpi-val.accent { color: var(--accent); }
  .kpi-foot { font-size: 11.5px; color: var(--muted); margin-top: 4px; }

  .two-col {
    display: grid;
    grid-template-columns: repeat(auto-fit, minmax(320px, 1fr));
    gap: 16px;
  }

  /* 筛选条与表格 */
  .toolbar { display: flex; flex-wrap: wrap; align-items: center; justify-content: space-between; gap: 10px; margin-bottom: 14px; }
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
  .search-input { width: 230px !important; padding: 7px 11px !important; }

  .table-wrap { width: 100%; overflow-x: auto; }
  table { width: 100%; border-collapse: collapse; font-size: 13px; }
  th, td { text-align: left; padding: 10px 12px; border-bottom: 1px solid var(--border); vertical-align: middle; }
  th { color: var(--muted); font-weight: 600; font-size: 12px; background: var(--surface); white-space: nowrap; }
  tbody tr:hover { background: var(--hover); }
  tbody tr:last-child td { border-bottom: 0; }
  .empty-state { text-align: center; padding: 28px 16px; color: var(--muted); font-size: 13px; }

  /* 推送设备卡片与信号灯条 */
  .device-card {
    border: 1px solid var(--border);
    border-radius: 11px;
    padding: 15px 16px;
    margin-bottom: 12px;
    background: var(--surface);
  }
  .device-card.disabled-card { opacity: 0.72; border-style: dashed; }
  .device-card.stale-card { border-color: var(--warn); }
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

  /* 弹窗 Modal（不透明高对比表面） */
  .modal-backdrop {
    position: fixed;
    inset: 0;
    background: rgba(0, 0, 0, 0.48);
    backdrop-filter: blur(6px);
    -webkit-backdrop-filter: blur(6px);
    z-index: 80;
    display: flex;
    align-items: center;
    justify-content: center;
    padding: 16px;
  }
  .modal {
    width: 100%;
    max-width: 500px;
    background: var(--card-solid);
    border: 1px solid var(--border-strong);
    border-radius: 14px;
    box-shadow: var(--shadow-md);
    overflow: hidden;
  }
  .modal.wide { max-width: 720px; }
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
    background: var(--card-solid);
    color: var(--text);
    border: 1px solid var(--border-strong);
    border-left: 4px solid var(--accent);
    border-radius: 10px;
    padding: 10px 14px;
    font-size: 13px;
    box-shadow: var(--shadow-md);
  }
  .toast.ok { border-left-color: var(--ok); }
  .toast.err { border-left-color: var(--err); }

  /* 移动端抽屉与 Bento 响应式 */
  .drawer-mask { position: fixed; inset: 0; background: rgba(0, 0, 0, 0.42); z-index: 35; }
  @media (max-width: 1120px) {
    .bento-hero { grid-column: span 6; }
    .bento-stat { grid-column: span 3; }
  }
  @media (max-width: 880px) {
    .sidebar { transform: translateX(-100%); }
    .sidebar.open { transform: translateX(0); }
    .main-area { margin-left: 0; }
    .menu-btn { display: inline-flex; }
    .topbar { padding: 10px 14px; }
    .content { padding: 14px 14px 44px; }
    .search-input { width: 100% !important; }
    .bento-hero { grid-column: span 12; }
    .bento-stat { grid-column: span 6; }
  }
</style>
</head>
<body>
<div id="toastHost" class="toast-host"></div>

<!-- ==================== 未登录：Fluent Acrylic 认证视图 ==================== -->
<div id="authView" class="auth-view">
  <div class="auth-theme-bar">
    <button id="authThemeBtn" class="sm" type="button" title="切换浅色 / 深色 / 跟随系统">主题：自动</button>
  </div>
  <section class="auth-card">
    <div class="auth-brand">
      <div class="brand-logo">UT</div>
      <div>
        <h1>UniversityTodos</h1>
        <div class="sub">云服务控制台</div>
      </div>
    </div>

    <div id="pendingTicketBox" class="pending-box hidden">
      <div class="row between" style="margin-bottom: 6px;">
        <strong style="font-size: 13px;">注册申请等待审批中</strong>
        <span class="badge b-warn">待审批</span>
      </div>
      <div id="pendingTicketDesc" class="muted"></div>
      <div class="row" style="margin-top: 10px;">
        <button id="checkTicketBtn" class="sm primary" type="button">检查审批状态</button>
        <button id="cancelTicketBtn" class="sm" type="button">清除</button>
      </div>
      <div id="pendingTicketMsg"></div>
    </div>

    <div class="seg-tabs">
      <button id="tabLogin" class="seg-tab active" type="button">登录</button>
      <button id="tabRegister" class="seg-tab" type="button">注册</button>
    </div>

    <div id="loginPane">
      <div class="field">
        <label for="loginUsername">用户名</label>
        <input id="loginUsername" type="text" placeholder="输入用户名" autocomplete="username">
      </div>
      <div class="field">
        <label for="loginPassword">密码</label>
        <input id="loginPassword" type="password" placeholder="输入密码" autocomplete="current-password">
      </div>
      <button id="loginBtn" class="primary" style="width: 100%; margin-top: 4px;" type="button">登录</button>
      <div id="loginMsg"></div>

      <details id="legacyBox">
        <summary>使用静态令牌登录</summary>
        <div class="row" style="margin-top: 10px;">
          <input id="legacyTokenInput" class="mono" style="flex: 1 1 160px; width: auto;" type="password" placeholder="粘贴静态 Token" autocomplete="off">
          <button id="legacyLoginBtn" type="button">登录</button>
        </div>
      </details>
    </div>

    <div id="registerPane" class="hidden">
      <div class="field">
        <label for="regUsername">用户名</label>
        <input id="regUsername" type="text" placeholder="2–32 位字母、数字、._-" autocomplete="username">
      </div>
      <div class="field">
        <label for="regPassword">密码</label>
        <input id="regPassword" type="password" placeholder="至少 8 位" autocomplete="new-password">
      </div>
      <div class="field">
        <label for="regPassword2">确认密码</label>
        <input id="regPassword2" type="password" placeholder="再次输入密码" autocomplete="new-password">
      </div>
      <div class="field">
        <label for="regNote">备注（可选）</label>
        <input id="regNote" type="text" placeholder="便于管理员审批确认">
      </div>
      <button id="registerBtn" class="primary" style="width: 100%; margin-top: 4px;" type="button">提交注册申请</button>
      <div id="registerMsg"></div>
    </div>
  </section>
</div>

<!-- ==================== 已登录：Fluent 2 × Bento 管理面板 ==================== -->
<div id="drawerMask" class="drawer-mask hidden"></div>
<div id="appShell" class="app-shell hidden">
  <aside id="sidebar" class="sidebar">
    <div class="sidebar-head">
      <div class="brand-logo">UT</div>
      <div>
        <div class="sidebar-title">UniversityTodos</div>
        <div class="sidebar-sub">Unified Cloud Console</div>
      </div>
    </div>

    <nav class="sidebar-nav">
      <div class="nav-group-label">工作台</div>
      <button class="nav-item active" data-page="overview" type="button">
        <span class="nav-item-left">
          <svg class="nav-ico" viewBox="0 0 24 24"><rect x="3" y="3" width="8" height="8" rx="2"/><rect x="13" y="3" width="8" height="5" rx="2"/><rect x="13" y="10" width="8" height="11" rx="2"/><rect x="3" y="13" width="8" height="8" rx="2"/></svg>
          <span>总览 Bento</span>
        </span>
      </button>
      <button class="nav-item" data-page="devices" type="button">
        <span class="nav-item-left">
          <svg class="nav-ico" viewBox="0 0 24 24"><rect x="3" y="4" width="14" height="11" rx="2"/><path d="M7 19h6"/><rect x="15" y="9" width="6" height="11" rx="1.5"/></svg>
          <span>设备管理</span>
        </span>
        <span id="navDeviceCount" class="nav-count">0</span>
      </button>
      <button class="nav-item" data-page="sync" type="button">
        <span class="nav-item-left">
          <svg class="nav-ico" viewBox="0 0 24 24"><path d="M21 12a9 9 0 0 0-15.5-6.3L3 8"/><path d="M3 3v5h5"/><path d="M3 12a9 9 0 0 0 15.5 6.3L21 16"/><path d="M21 21v-5h-5"/></svg>
          <span>云同步</span>
        </span>
      </button>
      <button class="nav-item" data-page="push" type="button">
        <span class="nav-item-left">
          <svg class="nav-ico" viewBox="0 0 24 24"><path d="M18 8a6 6 0 0 0-12 0c0 7-3 9-3 9h18s-3-2-3-9"/><path d="M13.73 21a2 2 0 0 1-3.46 0"/></svg>
          <span>云推送</span>
        </span>
        <span id="navPushCount" class="nav-count">0</span>
      </button>

      <div id="adminNavGroup" class="hidden">
        <div class="nav-group-label">系统管理</div>
        <button class="nav-item" data-page="users" type="button">
          <span class="nav-item-left">
            <svg class="nav-ico" viewBox="0 0 24 24"><path d="M16 21v-2a4 4 0 0 0-4-4H6a4 4 0 0 0-4 4v2"/><circle cx="9" cy="7" r="4"/><path d="M22 21v-2a4 4 0 0 0-3-3.87"/><path d="M16 3.13a4 4 0 0 1 0 7.75"/></svg>
            <span>用户管理</span>
          </span>
          <span id="navPendingCount" class="nav-count hidden">0</span>
        </button>
      </div>

      <div class="nav-group-label">个人</div>
      <button class="nav-item" data-page="security" type="button">
        <span class="nav-item-left">
          <svg class="nav-ico" viewBox="0 0 24 24"><path d="M12 22s8-4 8-10V5l-8-3-8 3v7c0 6 8 10 8 10z"/></svg>
          <span>账号安全</span>
        </span>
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
      <div class="row" style="gap: 8px;">
        <span id="liveSseBadge" class="badge b-muted" title="控制台实时同步监听状态">
          <span class="dot dot-muted"></span>
          <span>实时监听</span>
        </span>
        <span id="serverTimeLabel" class="muted"></span>
        <button id="themeToggleBtn" class="sm" type="button" title="切换浅色 / 深色 / 跟随系统">主题：自动</button>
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

      <!-- Page 1: 总览 Bento -->
      <section id="page-overview">
        <div id="overviewBento" class="bento-grid"></div>
        <div class="two-col">
          <div class="card">
            <div class="card-head">
              <h2>当前控制台会话</h2>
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

      <!-- Page 3: 设备管理（仅客户端设备） + 浏览器登录记录（仅作记录） -->
      <section id="page-devices" class="hidden">
        <div class="card">
          <div class="card-head">
            <div>
              <h2>客户端设备管理</h2>
              <div class="muted">仅展示已接入的桌面端、移动端与硬件客户端（浏览器控制台登录不计入此处）</div>
            </div>
            <button id="devicesPairBtn" class="sm primary" type="button">+ 配对新设备</button>
          </div>
          <div id="sessionsContainer" class="table-wrap"></div>
        </div>
        <div class="card">
          <div class="card-head">
            <div>
              <h2>在线 SSE 实时同步连接</h2>
              <div class="muted">当前保持实时双向同步通道的客户端设备</div>
            </div>
          </div>
          <div id="sseContainerDevices" class="table-wrap"></div>
        </div>
        <div class="card">
          <div class="card-head">
            <div>
              <h2>浏览器登录记录</h2>
              <div class="muted">仅作控制台访问记录留存（最近 20 条），不计入设备管理数量</div>
            </div>
            <span id="webRecordsCountBadge" class="badge b-muted">0 条记录</span>
          </div>
          <div id="webRecordsContainer" class="table-wrap"></div>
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
          <div style="max-width: 460px;">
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
                同时下线除当前会话外的其他所有已登录设备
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
  const THEME_KEY = 'utodo_cloud_admin_theme';

  const PAGE_META = {
    overview: ['总览 Bento', '服务状态、同步版本与多端运行概览'],
    users: ['用户管理', '审批注册申请、新建账号、角色权限与会话治理'],
    devices: ['设备管理', '管理客户端独立设备令牌与实时连接（浏览器登录仅作审计记录）'],
    sync: ['云同步', 'Windows / Android / HarmonyOS 三端双向增量同步状态'],
    push: ['云推送', '多通道后台轮询、服务分配与数据源健康监控'],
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
    esp32: 'ESP32',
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

  const THEME_MODES = ['auto', 'light', 'dark'];
  const THEME_LABELS = { auto: '主题：自动', light: '主题：浅色', dark: '主题：深色' };

  function applyTheme(mode) {
    const clean = THEME_MODES.includes(mode) ? mode : 'auto';
    if (document.documentElement && typeof document.documentElement.setAttribute === 'function') {
      document.documentElement.setAttribute('data-theme', clean);
    }
    localStorage.setItem(THEME_KEY, clean);
    const label = THEME_LABELS[clean];
    const b1 = document.getElementById('themeToggleBtn');
    const b2 = document.getElementById('authThemeBtn');
    if (b1) b1.textContent = label;
    if (b2) b2.textContent = label;
  }

  function cycleTheme() {
    const cur = (document.documentElement && typeof document.documentElement.getAttribute === 'function'
      ? document.documentElement.getAttribute('data-theme')
      : localStorage.getItem(THEME_KEY)) || 'auto';
    const next = THEME_MODES[(THEME_MODES.indexOf(cur) + 1) % THEME_MODES.length];
    applyTheme(next);
  }

  applyTheme(localStorage.getItem(THEME_KEY) || 'auto');
  document.getElementById('themeToggleBtn').addEventListener('click', cycleTheme);
  document.getElementById('authThemeBtn').addEventListener('click', cycleTheme);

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
  const moduleBadges = document.getElementById('moduleBadges');
  const pageTitle = document.getElementById('pageTitle');
  const pageSub = document.getElementById('pageSub');
  const liveSseBadge = document.getElementById('liveSseBadge');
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
  const overviewBento = document.getElementById('overviewBento');
  const overviewAuthBadge = document.getElementById('overviewAuthBadge');
  const overviewCurrentDevice = document.getElementById('overviewCurrentDevice');
  const overviewModulesInfo = document.getElementById('overviewModulesInfo');
  const adminUsersContainer = document.getElementById('adminUsersContainer');
  const userSearchInput = document.getElementById('userSearchInput');
  const sessionsContainer = document.getElementById('sessionsContainer');
  const webRecordsContainer = document.getElementById('webRecordsContainer');
  const webRecordsCountBadge = document.getElementById('webRecordsCountBadge');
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
  let lastServerRev = null;
  let pushFilter = 'all';
  let cachedUsers = [];
  let userStatusFilter = 'all';
  let ticketPollTimer = null;
  let sseAbort = null;
  let sseReconnectTimer = null;
  let sseRefreshTimer = null;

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

  function setLiveSseState(connected) {
    clear(liveSseBadge);
    liveSseBadge.className = 'badge ' + (connected ? 'b-ok' : 'b-muted');
    liveSseBadge.appendChild(el('span', { className: 'dot ' + (connected ? 'dot-pulse' : 'dot-muted') }));
    liveSseBadge.appendChild(el('span', null, connected ? '实时同步在线' : '实时监听中'));
  }

  function stopLiveSse() {
    if (sseReconnectTimer) {
      clearTimeout(sseReconnectTimer);
      sseReconnectTimer = null;
    }
    if (sseRefreshTimer) {
      clearTimeout(sseRefreshTimer);
      sseRefreshTimer = null;
    }
    if (sseAbort) {
      try { sseAbort.abort(); } catch (_) {}
      sseAbort = null;
    }
    setLiveSseState(false);
  }

  function scheduleLiveRefresh() {
    if (sseRefreshTimer) return;
    sseRefreshTimer = setTimeout(() => {
      sseRefreshTimer = null;
      if (getToken()) loadDashboard({ silent: true }).catch(() => {});
    }, 500);
  }

  async function startLiveSse() {
    stopLiveSse();
    const token = getToken();
    if (!token || !lastStatusData || !lastStatusData.modules || !lastStatusData.modules.sync) return;

    const ac = new AbortController();
    sseAbort = ac;
    try {
      const resp = await fetch('/v1/events?observer=1&deviceId=' + encodeURIComponent(webDeviceId), {
        headers: {
          Authorization: 'Bearer ' + token,
          Accept: 'text/event-stream'
        },
        signal: ac.signal
      });
      if (!resp.ok || !resp.body) {
        if (resp.status === 401) return;
        throw new Error('HTTP ' + resp.status);
      }
      setLiveSseState(true);
      const reader = resp.body.getReader();
      const decoder = new TextDecoder();
      let buf = '';
      while (true) {
        const { done, value } = await reader.read();
        if (done) break;
        buf += decoder.decode(value, { stream: true });
        let sep;
        while ((sep = buf.indexOf('\\n\\n')) >= 0) {
          const frame = buf.slice(0, sep);
          buf = buf.slice(sep + 2);
          if (frame.includes('event: sync_update') || frame.includes('event: profile_update')) {
            scheduleLiveRefresh();
          }
        }
      }
    } catch (_) {
      if (ac.signal.aborted) return;
    }
    setLiveSseState(false);
    if (!ac.signal.aborted && getToken()) {
      sseReconnectTimer = setTimeout(() => {
        sseReconnectTimer = null;
        if (getToken()) startLiveSse();
      }, 6000);
    }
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
    for (const btn of document.querySelectorAll('.nav-item[data-page]')) {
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
      '账号 ' + pending.userId + '（' + (pending.deviceName || pending.deviceId || webDeviceId) +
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
        toast('审批已通过，已自动登录控制台', 'ok');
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
    clear(overviewBento);
    const sync = data.sync || {};
    const counts = sync.countsByKind || {};
    const sessions = data.sessions || [];
    const webRecords = data.webLoginRecords || [];
    const onlineSse = (sync.onlineSseDevices || []).length;
    const pushCount = data.push && data.push.enabled ? (data.push.deviceCount || 0) : 0;
    const pushEnabledCount = data.push && data.push.enabled
      ? (data.push.enabledDeviceCount !== undefined ? data.push.enabledDeviceCount : pushCount)
      : 0;
    const curRev = sync.serverRev || 0;
    const revChanged = lastServerRev !== null && curRev !== lastServerRev;
    lastServerRev = curRev;

    // Bento Hero 主卡：云同步实时版本
    const hero = el('div', { className: 'bento-hero' });
    const heroTop = el('div', { className: 'kpi-label' });
    heroTop.appendChild(el('span', null, '云同步版本 (serverRev)'));
    const liveBadge = el('span', { className: 'badge b-accent' }, '自建 ' + (counts.manual_todo || 0) + ' · 标记 ' + (counts.local_flag || 0));
    heroTop.appendChild(liveBadge);
    hero.appendChild(heroTop);
    const revVal = el('div', { className: 'kpi-val accent' + (revChanged ? ' rev-pop' : '') }, '#' + curRev);
    hero.appendChild(revVal);
    hero.appendChild(el('div', { className: 'kpi-foot' },
      '最近同步：' + fmtTime(sync.updatedAtMs) + ' · 作息 ' + (counts.schedule || 0) + ' · 卡片 ' + (counts.overview_cards || 0)));
    overviewBento.appendChild(hero);

    const stats = [
      {
        label: '客户端设备',
        val: String(sessions.length),
        foot: 'SSE 实时在线 ' + onlineSse + ' 台',
        dot: onlineSse > 0
      },
      {
        label: '云推送设备',
        val: data.push && data.push.enabled ? (pushEnabledCount + ' / ' + pushCount) : '未启用',
        foot: data.push && data.push.enabled ? ('每 ' + Math.round((data.push.pollIntervalMs || 300000) / 60000) + ' 分钟轮询') : '模块未开启'
      },
      {
        label: '浏览器记录',
        val: String(webRecords.length),
        foot: '仅作访问记录，不计入设备'
      }
    ];
    if (currentAuth && currentAuth.role === 'admin') {
      stats.push({
        label: '待审批注册',
        val: String(currentAuth.pendingUserCount || 0),
        foot: currentAuth.pendingUserCount > 0 ? '待管理员处理' : '全部已处理',
        warn: currentAuth.pendingUserCount > 0
      });
    } else {
      stats.push({
        label: '云端待办',
        val: String(counts.manual_todo || 0),
        foot: '本地状态标记 ' + (counts.local_flag || 0) + ' 条'
      });
    }

    for (const s of stats) {
      const card = el('div', { className: 'bento-stat' });
      const top = el('div', { className: 'kpi-label' });
      top.appendChild(el('span', null, s.label));
      if (s.dot) top.appendChild(el('span', { className: 'dot dot-pulse' }));
      if (s.warn) top.appendChild(el('span', { className: 'badge b-warn' }, '待处理'));
      card.appendChild(top);
      card.appendChild(el('div', { className: 'kpi-val' }, s.val));
      card.appendChild(el('div', { className: 'kpi-foot' }, s.foot));
      overviewBento.appendChild(card);
    }

    overviewAuthBadge.textContent = currentAuth.authType === 'session' ? '控制台会话（仅记录）' : '旧版静态令牌';
    overviewAuthBadge.className = 'badge ' + (currentAuth.authType === 'session' ? 'b-accent' : 'b-warn');

    clear(overviewCurrentDevice);
    const devLines = [
      ['当前账号', data.userId + '（' + (currentAuth.role === 'admin' ? '管理员' : '普通用户') + '）'],
      ['控制台备注', currentAuth.deviceName || defaultDeviceName],
      ['会话标识', currentAuth.deviceId || '静态共享令牌'],
      ['设备管理归类', currentAuth.platform === 'web' ? '浏览器登录记录（不计入客户端设备）' : (PLATFORM_NAMES[currentAuth.platform] || currentAuth.platform)]
    ];
    for (const [k, v] of devLines) {
      const r = el('div', { className: 'row between', style: 'padding: 7px 0; border-bottom: 1px solid var(--border);' });
      r.appendChild(el('span', { className: 'muted' }, k));
      r.appendChild(el('span', { className: k === '会话标识' ? 'mono' : '' }, v));
      overviewCurrentDevice.appendChild(r);
    }

    clear(overviewModulesInfo);
    const modLines = [
      ['账号与审批', '管理员审批模式 · 支持审批后自动领取客户端令牌'],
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
      container.appendChild(el('div', { className: 'empty-state' }, '当前无在线 SSE 客户端连接'));
      return;
    }
    const table = el('table');
    const thead = el('thead');
    const hr = el('tr');
    hr.appendChild(el('th', null, '客户端设备 ID'));
    hr.appendChild(el('th', null, '建立连接时间'));
    thead.appendChild(hr);
    table.appendChild(thead);
    const tbody = el('tbody');
    for (const d of devices) {
      const tr = el('tr');
      const tdId = el('td');
      const r = el('div', { className: 'row', style: 'gap: 8px;' });
      r.appendChild(el('span', { className: 'dot dot-pulse' }));
      r.appendChild(el('span', { className: 'mono' }, d.deviceId));
      tdId.appendChild(r);
      tr.appendChild(tdId);
      tr.appendChild(el('td', { className: 'tabular' }, fmtTime(d.connectedAtMs)));
      tbody.appendChild(tr);
    }
    table.appendChild(tbody);
    container.appendChild(table);
  }

  function renderWebLoginRecords(container, records) {
    clear(container);
    const list = Array.isArray(records) ? records : [];
    if (container === webRecordsContainer) {
      webRecordsCountBadge.textContent = list.length + ' 条记录';
    }
    if (list.length === 0) {
      container.appendChild(el('div', { className: 'empty-state' }, '暂无浏览器控制台登录记录'));
      return;
    }
    const table = el('table');
    const thead = el('thead');
    const hr = el('tr');
    for (const h of ['浏览器 / 备注', '登录时间', '最近活跃', '来源 IP', '状态']) {
      hr.appendChild(el('th', null, h));
    }
    thead.appendChild(hr);
    table.appendChild(thead);

    const tbody = el('tbody');
    for (const r of list) {
      const tr = el('tr');
      const tdName = el('td');
      const nr = el('div', { className: 'row', style: 'gap: 6px;' });
      nr.appendChild(el('strong', null, r.deviceName || '浏览器控制台'));
      if (r.isCurrent) nr.appendChild(el('span', { className: 'badge b-accent' }, '当前标签'));
      tdName.appendChild(nr);
      tdName.appendChild(el('div', { className: 'mono muted' }, r.deviceId));
      tr.appendChild(tdName);

      tr.appendChild(el('td', { className: 'muted tabular' }, fmtTime(r.createdAt)));
      tr.appendChild(el('td', { className: 'tabular' }, fmtTime(r.lastSeenAt)));
      tr.appendChild(el('td', { className: 'mono muted' }, r.lastIp || '-'));

      const tdSt = el('td');
      if (r.active) {
        tdSt.appendChild(el('span', { className: 'badge b-ok' }, '活跃中'));
      } else {
        tdSt.appendChild(el('span', { className: 'badge b-muted' }, '已退出 · ' + fmtTime(r.revokedAt)));
      }
      tr.appendChild(tdSt);
      tbody.appendChild(tr);
    }
    table.appendChild(tbody);
    container.appendChild(table);
  }

  function renderSessions(sessions) {
    clear(sessionsContainer);
    const clientSessions = (sessions || []).filter((s) => s.platform !== 'web');
    navDeviceCount.textContent = String(clientSessions.length);
    if (clientSessions.length === 0) {
      sessionsContainer.appendChild(el('div', { className: 'empty-state' },
        '暂无客户端设备会话（Windows / Android / HarmonyOS 等客户端登录或扫码配对后将显示在此处）'));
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
    for (const s of clientSessions) {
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
      if (s.sseOnline) {
        const sb = el('span', { className: 'badge b-ok' });
        sb.appendChild(el('span', { className: 'dot dot-pulse' }));
        sb.appendChild(document.createTextNode('SSE 在线'));
        stRow.appendChild(sb);
      }
      if (s.hasPushRegistration) stRow.appendChild(el('span', { className: 'badge b-ok' }, '已绑推送'));
      if (!s.sseOnline && !s.hasPushRegistration) stRow.appendChild(el('span', { className: 'badge b-muted' }, '空闲'));
      tdState.appendChild(stRow);
      tr.appendChild(tdState);

      const tdTime = el('td');
      tdTime.appendChild(el('div', { className: 'tabular' }, fmtTime(s.lastSeenAt)));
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

      const kickBtn = el('button', { className: 'sm danger', type: 'button' }, '踢出');
      kickBtn.addEventListener('click', async () => {
        kickBtn.disabled = true;
        try {
          await apiFetch('/v1/auth/devices/' + encodeURIComponent(s.deviceId), { method: 'DELETE' });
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
    openModal('重命名客户端设备', (body) => {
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
          '有效期 5 分钟，仅限单次使用。新设备兑换后会获得独立客户端令牌，不与浏览器会话共享。'));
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
      ['在线 SSE 客户端', String(devices.length), '实时变更推送']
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
      if (dev.sseOnline) titleBox.appendChild(el('span', { className: 'badge b-ok' }, 'SSE 在线'));

      titleBox.appendChild(el('span', { className: 'badge ' + (isEnabled ? 'b-ok' : 'b-muted') },
        isEnabled ? '云推送已启用' : '已停用云推送'));

      const svcName = PUSH_CATEGORY_NAMES[dev.allocatedService] || dev.allocationLabel || dev.allocatedService || '待分配';
      const reqSuffix = dev.pushCategory === 'auto' ? ' (自动)' : ' (指定)';
      const svcBadgeCls = !isEnabled ? 'b-muted' : (dev.allocationReady ? 'b-accent' : 'b-warn');
      titleBox.appendChild(el('span', { className: 'badge ' + svcBadgeCls },
        '服务：' + svcName + (isEnabled ? reqSuffix : '')));

      if (dev.isStale) titleBox.appendChild(el('span', { className: 'badge b-warn' }, (dev.staleDays || 3) + ' 天未上报'));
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
    for (const h of ['用户', '状态', '备注 / 注册来源设备', '数据与客户端设备', '创建时间', '操作']) {
      hr.appendChild(el('th', null, h));
    }
    thead.appendChild(hr);
    table.appendChild(thead);

    const tbody = el('tbody');
    for (const u of list) {
      const tr = el('tr');
      const isSelf = Boolean(currentAuth && u.userId === currentAuth.userId);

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

      const tdSt = el('td');
      const stCls = u.status === 'active' ? 'b-ok' : (u.status === 'pending' ? 'b-warn' : 'b-err');
      const stTxt = u.status === 'active' ? '正常' : (u.status === 'pending' ? '待审批' : '已停用');
      tdSt.appendChild(el('span', { className: 'badge ' + stCls }, stTxt));
      tr.appendChild(tdSt);

      const tdNote = el('td');
      tdNote.appendChild(el('div', { className: 'muted' }, u.note || '-'));
      if (u.pendingDevice) {
        const pd = u.pendingDevice;
        const devDesc = [pd.deviceName, PLATFORM_NAMES[pd.platform] || pd.platform, pd.osInfo].filter(Boolean).join(' · ');
        tdNote.appendChild(el('div', { className: 'mono muted' }, '来源：' + devDesc));
      }
      tr.appendChild(tdNote);

      const tdStat = el('td');
      tdStat.appendChild(el('div', { className: 'muted' }, '同步 #' + u.serverRev + ' · 推送 ' + u.pushDeviceCount));
      tdStat.appendChild(el('div', { className: 'muted' }, '客户端设备 ' + u.activeSessionCount + ' 台'));
      tr.appendChild(tdStat);

      tr.appendChild(el('td', { className: 'muted tabular' }, fmtTime(u.createdAt)));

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
            toast('已重置 ' + user.userId + ' 密码' + (res.revokedCount > 0 ? ('（已下线 ' + res.revokedCount + ' 个会话）') : ''), 'ok');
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
    openModal('客户端设备与登录记录 · ' + user.userId, (body) => {
      body.appendChild(el('div', { className: 'muted' }, '正在加载设备与访问记录...'));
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
            toast('已下线 ' + user.userId + ' 的 ' + (res.revokedCount || 0) + ' 个会话', 'ok');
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
      const list = (data.devices || []).filter((d) => d.platform !== 'web');
      const webList = data.webLoginRecords || [];

      modalBody.appendChild(el('div', { style: 'font-weight: 600; font-size: 13px; margin-bottom: 8px;' },
        '客户端设备（' + list.length + ' 台）'));
      if (list.length === 0) {
        modalBody.appendChild(el('div', { className: 'empty-state', style: 'padding: 14px;' }, '该用户当前没有活跃客户端设备'));
      } else {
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
          tdT.appendChild(el('div', { className: 'tabular' }, fmtTime(d.lastSeenAt)));
          if (d.lastIp) tdT.appendChild(el('div', { className: 'mono muted' }, d.lastIp));
          tr.appendChild(tdT);
          tbody.appendChild(tr);
        }
        table.appendChild(tbody);
        wrap.appendChild(table);
        modalBody.appendChild(wrap);
      }

      modalBody.appendChild(el('div', { style: 'font-weight: 600; font-size: 13px; margin: 16px 0 8px;' },
        '浏览器控制台登录记录（仅记录 · ' + webList.length + ' 条）'));
      const webWrap = el('div', { className: 'table-wrap' });
      renderWebLoginRecords(webWrap, webList);
      modalBody.appendChild(webWrap);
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
    stopLiveSse();
    currentAuth = null;
    lastStatusData = null;
    lastServerRev = null;
    appShell.classList.add('hidden');
    authView.classList.remove('hidden');
    toggleDrawer(false);
    renderPendingTicketBox();
  }

  async function loadDashboard(opts) {
    const data = await apiFetch('/v1/status');
    lastStatusData = data;
    currentAuth = { ...(data.auth || {}), userId: data.userId };
    stopTicketPolling();

    authView.classList.add('hidden');
    appShell.classList.remove('hidden');

    sidebarAvatar.textContent = (data.userId || 'U').slice(0, 1).toUpperCase();
    sidebarUsername.textContent = data.userId;
    sidebarRole.textContent = currentAuth.role === 'admin' ? '管理员' : '普通用户';
    serverTimeLabel.textContent = '服务器 ' + fmtTime(data.serverTimeMs);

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
    renderWebLoginRecords(webRecordsContainer, data.webLoginRecords || []);
    renderSync(data.sync);
    renderPush(data.push);

    if (isAdmin && !(opts && opts.silent)) {
      await loadAdminUsers();
    }
    if (!(opts && opts.silent)) {
      switchPage(currentPage);
    }
    if (!sseAbort && data.modules && data.modules.sync) {
      startLiveSse();
    }
  }

  async function loadPublicInfo() {
    try {
      const info = await fetch('/v1/auth/info').then((r) => r.json()).catch(() => null);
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
        body: JSON.stringify({ username, password, deviceId: webDeviceId, deviceName: defaultDeviceName, platform: 'web' })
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
        body: JSON.stringify({ username, password, note, deviceId: webDeviceId, deviceName: defaultDeviceName, platform: 'web' })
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
          deviceName: res.deviceName || defaultDeviceName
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
    stopLiveSse();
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
