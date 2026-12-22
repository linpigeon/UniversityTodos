// 汕头大学医学院教务系统（jwgl.med.stu.edu.cn · 强智教学服务平台）课表适配脚本
// 协议参考：csensicrigley-netizen/stu-assistant (MIT License)
// 仅调用只读课表查询接口 POST /dev-api/appapi/Studentkb/index，不触碰任何写接口，不落盘密码。

(async function () {
  const bridge = window.shiguangBridge;
  const bridgePromise = window.shiguangBridgePromise;

  function findToken() {
    const directKeys = ['token', 'Token', 'Admin-Token', 'admin-token', 'X-Token', 'access_token', 'satoken'];

    // 1. Cookies
    try {
      const cookies = (document.cookie || '').split(';');
      for (const raw of cookies) {
        const idx = raw.indexOf('=');
        if (idx <= 0) continue;
        const k = raw.slice(0, idx).trim();
        const v = decodeURIComponent(raw.slice(idx + 1).trim());
        if (v && directKeys.some(dk => dk.toLowerCase() === k.toLowerCase())) {
          return v;
        }
      }
    } catch (_) {}

    // 2. localStorage / sessionStorage（直接键或 JSON 对象内的 token / user.token）
    const storages = [];
    try { if (window.localStorage) storages.push(window.localStorage); } catch (_) {}
    try { if (window.sessionStorage) storages.push(window.sessionStorage); } catch (_) {}

    for (const st of storages) {
      for (const dk of directKeys) {
        try {
          const val = st.getItem(dk);
          if (val && val.trim().length >= 8 && !val.trim().startsWith('{')) {
            return val.trim().replace(/^"|"$/g, '');
          }
        } catch (_) {}
      }
      try {
        for (let i = 0; i < st.length; i++) {
          const k = st.key(i);
          if (!k) continue;
          const val = st.getItem(k);
          if (!val) continue;
          if (/token/i.test(k) && val.trim().length >= 8 && !val.trim().startsWith('{')) {
            return val.trim().replace(/^"|"$/g, '');
          }
          if (val.trim().startsWith('{')) {
            try {
              const obj = JSON.parse(val);
              const candidate = obj?.token || obj?.user?.token || obj?.data?.token;
              if (typeof candidate === 'string' && candidate.trim().length >= 8) {
                return candidate.trim();
              }
            } catch (_) {}
          }
        }
      } catch (_) {}
    }
    return '';
  }

  function parsePeriods(row, bucket) {
    const nums = [];
    const jcdm2 = String(row.jcdm2 || '').trim();
    if (jcdm2) {
      for (const p of jcdm2.replace(/，/g, ',').split(',')) {
        const n = parseInt(p.trim(), 10);
        if (n >= 1 && n <= 20) nums.push(n);
      }
    }
    if (nums.length === 0) {
      const jcdm = String(row.jcdm || '').trim();
      if (/^\d+$/.test(jcdm) && jcdm.length >= 2 && jcdm.length % 2 === 0) {
        for (let i = 0; i < jcdm.length; i += 2) {
          const n = parseInt(jcdm.slice(i, i + 2), 10);
          if (n >= 1 && n <= 20) nums.push(n);
        }
      }
    }
    if (nums.length === 0) {
      const b = parseInt(String(bucket || ''), 10);
      if (b >= 1 && b <= 20) nums.push(b);
    }
    return [...new Set(nums)].sort((a, b) => a - b);
  }

  function parseWeeks(row) {
    const raw = row.zc ?? row.zcmc ?? row.week ?? '';
    const s = String(raw).trim();
    if (!s) return [];
    if (/^\d+$/.test(s)) {
      const n = parseInt(s, 10);
      return n >= 1 && n <= 30 ? [n] : [];
    }
    const out = [];
    for (const seg of s.replace(/周/g, '').split(/[,，、\s]+/)) {
      const m = seg.match(/^(\d+)(?:-(\d+))?(?:\((单|双)\)|（(单|双)）)?$/);
      if (!m) continue;
      const a = parseInt(m[1], 10);
      const b = m[2] ? parseInt(m[2], 10) : a;
      const parity = m[3] || m[4] || '';
      for (let w = a; w <= b && w <= 30; w++) {
        if (parity === '单' && w % 2 === 0) continue;
        if (parity === '双' && w % 2 === 1) continue;
        if (w >= 1) out.push(w);
      }
    }
    return out;
  }

  function buildLocation(row) {
    const place = String(row.jxcdmc || '').trim();
    if (place) return place;
    const parts = [];
    const building = String(row.jzwmc || '').trim();
    const floor = String(row.lch || '').trim();
    const campus = String(row.szxqmc || '').trim();
    if (building) parts.push(building);
    if (floor) parts.push(floor + '层');
    if (campus && !parts.includes(campus)) parts.push(campus);
    return parts.join(' ');
  }

  function decodeKbList(raw) {
    let cur = raw;
    for (let i = 0; i < 3 && typeof cur === 'string'; i++) {
      const t = cur.trim();
      if (!t) return [];
      cur = JSON.parse(t);
    }
    return Array.isArray(cur) ? cur : [];
  }

  function collectRecords(days) {
    const out = [];
    const grouped7 = days.length === 7 && days.every(d => d && typeof d === 'object' && !Array.isArray(d));
    for (let i = 0; i < days.length; i++) {
      const entry = days[i];
      if (!entry || typeof entry !== 'object') continue;
      if (grouped7) {
        for (const [bucket, rows] of Object.entries(entry)) {
          if (!Array.isArray(rows)) continue;
          for (const row of rows) {
            if (row && typeof row === 'object') out.push({ hintDay: i + 1, bucket, row });
          }
        }
      } else if (Array.isArray(entry)) {
        for (const row of entry) {
          if (row && typeof row === 'object') out.push({ hintDay: i + 1, bucket: '', row });
        }
      } else {
        out.push({ hintDay: 0, bucket: '', row: entry });
      }
    }
    return out;
  }

  const token = findToken();
  if (!token) {
    await bridgePromise.showAlert(
      '请先登录汕大医学院教务',
      '尚未检测到医学院教务登录凭证（token）。\n请先在当前窗口完成账号登录，进入系统首页后再点击「一键获取课表」。',
      '知道了'
    );
    bridge.notifyTaskCompletion();
    return;
  }

  bridge.showToast('正在读取汕大医学院整学期课表…');

  const resp = await fetch('/dev-api/appapi/Studentkb/index', {
    method: 'POST',
    headers: {
      'Content-Type': 'application/json',
      'Accept': 'application/json, text/plain, */*',
      'token': token
    },
    credentials: 'include',
    body: JSON.stringify({ zc: 'all', jc: '', teadm: '' })
  });

  if (!resp.ok) {
    throw new Error('医学院课表接口返回 HTTP ' + resp.status);
  }

  const payload = await resp.json();
  if (payload && (payload.code === 401 || payload.code === 501)) {
    throw new Error('医学院教务登录已过期，请重新登录后再试');
  }

  const days = decodeKbList(payload?.kbList ?? payload?.data?.kbList ?? payload?.data);
  const records = collectRecords(days);

  const merged = new Map();
  const slotTimes = new Map();

  for (const { hintDay, bucket, row } of records) {
    const name = String(row.kcmc || '').trim();
    if (!name) continue;
    const xqRaw = parseInt(String(row.xq || ''), 10);
    const day = (xqRaw >= 1 && xqRaw <= 7) ? xqRaw : hintDay;
    if (day < 1 || day > 7) continue;

    const periods = parsePeriods(row, bucket);
    const weeks = parseWeeks(row);
    if (periods.length === 0 || weeks.length === 0) continue;

    const startSection = periods[0];
    const endSection = periods[periods.length - 1];
    const teacher = String(row.teaxms || row.jsxm || '').trim();
    const position = buildLocation(row);
    const note = String(row.tkbz || '').trim() === '2' ? '停课' : '';

    // 若为单节且带 qssj/jssj，顺便采集作息时间
    if (periods.length === 1 && row.qssj && row.jssj) {
      const st = String(row.qssj).trim().slice(0, 5);
      const et = String(row.jssj).trim().slice(0, 5);
      if (/^\d{2}:\d{2}$/.test(st) && /^\d{2}:\d{2}$/.test(et) && !slotTimes.has(startSection)) {
        slotTimes.set(startSection, { number: startSection, startTime: st, endTime: et });
      }
    }

    const key = [name, teacher, position, day, startSection, endSection, note].join('|');
    if (!merged.has(key)) {
      merged.set(key, {
        name,
        teacher,
        position,
        day,
        startSection,
        endSection,
        weeks: new Set(weeks),
        note
      });
    } else {
      const existing = merged.get(key);
      for (const w of weeks) existing.weeks.add(w);
    }
  }

  const courses = Array.from(merged.values()).map(c => ({
    name: c.name,
    teacher: c.teacher,
    position: c.position,
    day: c.day,
    startSection: c.startSection,
    endSection: c.endSection,
    weeks: Array.from(c.weeks).sort((a, b) => a - b),
    note: c.note || undefined
  }));

  if (courses.length === 0) {
    bridge.showToast('当前学期未查到排课记录，请确认已切换到有课的学期。');
    bridge.notifyTaskCompletion();
    return;
  }

  await bridgePromise.saveImportedCourses(JSON.stringify(courses));

  if (slotTimes.size >= 4) {
    const slots = Array.from(slotTimes.values()).sort((a, b) => a.number - b.number);
    await bridgePromise.savePresetTimeSlots(JSON.stringify(slots));
  }

  // 反推学期第一周周一与总周数
  const cfg = {};
  const maxZc = parseInt(String(payload?.maxzc || ''), 10);
  if (maxZc >= 1 && maxZc <= 30) cfg.semesterTotalWeeks = maxZc;
  const curZc = parseInt(String(payload?.zc || ''), 10);
  const firstDay = String(payload?.firstDayOfWeek || '').trim();
  if (/^\d{4}-\d{2}-\d{2}$/.test(firstDay) && curZc >= 1 && curZc <= 30) {
    const d = new Date(firstDay + 'T00:00:00');
    if (!Number.isNaN(d.getTime())) {
      d.setDate(d.getDate() - (curZc - 1) * 7);
      const y = d.getFullYear();
      const m = String(d.getMonth() + 1).padStart(2, '0');
      const dayNum = String(d.getDate()).padStart(2, '0');
      cfg.semesterStartDate = `${y}-${m}-${dayNum}`;
    }
  }
  if (Object.keys(cfg).length > 0) {
    await bridgePromise.saveCourseConfig(JSON.stringify(cfg));
  }

  bridge.showToast(`汕大医学院课表抓取完成，共 ${courses.length} 条排课！`);
  bridge.notifyTaskCompletion();
})();
