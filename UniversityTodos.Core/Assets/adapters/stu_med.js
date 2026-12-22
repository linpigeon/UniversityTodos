// 汕头大学医学院教务系统（jwgl.med.stu.edu.cn · 乘方新教务 NTSS / ENTSS）课表适配脚本
// 仅调用只读课表与校历查询接口：
//   - GET  /new/student/xsgrkb/week.page（读取可选学期、13 节作息 businessHours 与总周数）
//   - POST /new/student/xsgrkb/getCalendarWeekDatas（整学期课表，含 jxcdmc2 分周多教室）
//   - POST /new/xlxx/getDatesOfWeek（第 1 周周一开学日期）
// 不触碰任何写接口，不落盘账号密码；若接口不可用自动回退解析已渲染的 FullCalendar lay-tips。

(async function () {
  const bridge = window.shiguangBridge;
  const bridgePromise = window.shiguangBridgePromise;

  function parseWeekNumbers(raw) {
    const s = String(raw ?? '').trim();
    if (!s) return [];
    const set = new Set();
    const cleaned = s.replace(/第/g, '').replace(/周/g, '');
    for (const seg of cleaned.split(/[,，、;\s]+/)) {
      const token = seg.trim();
      if (!token) continue;
      const m = token.match(/^(\d+)(?:\s*[-~—至]\s*(\d+))?(?:\s*[（(]?(单|双)[）)]?)?$/);
      if (!m) continue;
      const a = parseInt(m[1], 10);
      const b = m[2] ? parseInt(m[2], 10) : a;
      const parity = m[3] || '';
      if (a < 1 || b < a) continue;
      const maxW = Math.min(b, 30);
      for (let w = a; w <= maxW; w++) {
        if (parity === '单' && w % 2 === 0) continue;
        if (parity === '双' && w % 2 === 1) continue;
        set.add(w);
      }
    }
    return Array.from(set).sort((x, y) => x - y);
  }

  function dedupeTeachers(raw, flfzmc) {
    const s = String(raw ?? '').trim();
    const seen = new Set();
    const list = [];
    for (const part of s.split(/[,，、;；]+/)) {
      const name = part.trim();
      if (name && !seen.has(name)) {
        seen.add(name);
        list.push(name);
      }
    }
    let joined = list.join(',');
    const group = String(flfzmc ?? '').trim();
    if (group && group !== 'undefined' && group !== 'null') {
      joined = joined ? `${joined}[${group}]` : `[${group}]`;
    }
    return joined;
  }

  function cleanCourseName(raw) {
    let s = String(raw ?? '').trim();
    while (/^\[[^\]]+\]/.test(s)) {
      s = s.replace(/^\[[^\]]+\]\s*/, '').trim();
    }
    return s;
  }

  function parseTimeSlotsFromHtml(html) {
    const slots = [];
    const m = String(html || '').match(/var\s+businessHours\s*=\s*\$\.parseJSON\s*\(\s*'([^']+)'\s*\)/);
    if (!m) return slots;
    try {
      const arr = JSON.parse(m[1]);
      if (!Array.isArray(arr)) return slots;
      for (const item of arr) {
        const num = parseInt(String(item.jcdm ?? ''), 10);
        const st = String(item.qssj ?? item.start ?? '').trim().slice(0, 5);
        const et = String(item.jssj ?? item.end ?? '').trim().slice(0, 5);
        if (num >= 1 && num <= 20 && /^\d{2}:\d{2}$/.test(st) && /^\d{2}:\d{2}$/.test(et)) {
          slots.push({ number: num, startTime: st, endTime: et });
        }
      }
      slots.sort((a, b) => a.number - b.number);
    } catch (_) {}
    return slots;
  }

  function matchSectionByClock(slots, qssj, jssj) {
    if (!Array.isArray(slots) || slots.length === 0) return [0, 0];
    const st = String(qssj ?? '').trim().slice(0, 5);
    const et = String(jssj ?? '').trim().slice(0, 5);
    let sp = 0;
    let ep = 0;
    for (const s of slots) {
      if (s.startTime === st) sp = s.number;
      if (s.endTime === et) ep = s.number;
    }
    if (sp > 0 && ep >= sp) return [sp, ep];
    return [0, 0];
  }

  function parseTotalWeeksFromHtml(html) {
    const src = String(html || '');
    let maxW = 0;
    const zcSelect = src.match(/<select[^>]*id=["']zc["'][^>]*>([\s\S]*?)<\/select>/i);
    if (zcSelect) {
      const opts = zcSelect[1].matchAll(/<option[^>]*value=["'](\d+)["']/gi);
      for (const opt of opts) {
        const n = parseInt(opt[1], 10);
        if (n > maxW && n <= 30) maxW = n;
      }
    }
    if (maxW === 0) {
      const loopMatch = src.match(/for\s*\(\s*var\s+i\s*=\s*0\s*;\s*i\s*<\s*(\d+)\s*;\s*i\+\+\s*\)/);
      if (loopMatch) {
        const n = parseInt(loopMatch[1], 10);
        if (n >= 1 && n <= 30) maxW = n;
      }
    }
    return maxW;
  }

  function parseSemesterOptionsFromHtml(html) {
    const out = [];
    const selMatch = String(html || '').match(/<select[^>]*id=["']xnxqdm["'][^>]*>([\s\S]*?)<\/select>/i);
    if (!selMatch) return out;
    const optRegex = /<option\b([^>]*)>([\s\S]*?)<\/option>/gi;
    let m;
    while ((m = optRegex.exec(selMatch[1])) !== null) {
      const attrs = m[1] || '';
      const valM = attrs.match(/value=["']([^"']+)["']/i);
      if (!valM) continue;
      const value = valM[1].trim();
      if (!value) continue;
      const text = m[2].replace(/<[^>]+>/g, '').trim();
      const selected = /\bselected\b/i.test(attrs) || text.includes('(当前)') || text.includes('（当前）');
      out.push({ value, text: text || value, selected });
    }
    return out;
  }

  function collectAccessibleDocs(win, out, depth) {
    if (!win || depth > 4) return;
    try {
      if (win.document) out.push(win.document);
      const fs = win.frames;
      for (let i = 0; i < fs.length; i++) {
        collectAccessibleDocs(fs[i], out, depth + 1);
      }
    } catch (_) {}
  }

  function findLiveWeekPageHtml() {
    const docs = [];
    collectAccessibleDocs(window, docs, 0);
    for (const d of docs) {
      try {
        const html = d.documentElement ? d.documentElement.outerHTML : '';
        if (html && (html.includes('getCalendarWeekDatas') || (d.getElementById && d.getElementById('xnxqdm')))) {
          return { doc: d, html };
        }
      } catch (_) {}
    }
    return null;
  }

  function expandMultiLocation(row, allWeeks) {
    const fallbackRoom = String(row.jxcdmc ?? '').trim() || (String(row.bapjxcd ?? '') === '1' ? '不用场地' : '');
    const rawMulti = String(row.jxcdmc2 ?? '').trim();
    if (!rawMulti || !fallbackRoom.includes(',')) {
      return [{ room: fallbackRoom, weeks: allWeeks }];
    }

    const roomWeeks = new Map();
    const assigned = new Set();
    for (const token of rawMulti.split(',')) {
      const m = token.trim().match(/^(.*?)-(\d+)$/);
      if (!m) continue;
      const room = m[1].trim();
      const week = parseInt(m[2], 10);
      if (!room || week < 1 || week > 30) continue;
      if (!roomWeeks.has(room)) roomWeeks.set(room, new Set());
      roomWeeks.get(room).add(week);
      assigned.add(week);
    }

    if (roomWeeks.size === 0) {
      return [{ room: fallbackRoom, weeks: allWeeks }];
    }

    const result = [];
    for (const [room, wSet] of roomWeeks.entries()) {
      const weeks = Array.from(wSet).sort((a, b) => a - b);
      if (weeks.length > 0) result.push({ room, weeks });
    }
    const leftover = allWeeks.filter(w => !assigned.has(w));
    if (leftover.length > 0) {
      result.push({ room: fallbackRoom, weeks: leftover });
    }
    return result;
  }

  function mergeAndBuildCourses(entries) {
    const merged = new Map();
    for (const e of entries) {
      if (!e.name || e.day < 1 || e.day > 7 || e.startSection < 1 || e.endSection < e.startSection || e.weeks.length === 0) {
        continue;
      }
      const key = [e.name, e.teacher, e.position, e.day, e.startSection, e.endSection, e.note].join('|');
      if (!merged.has(key)) {
        merged.set(key, {
          name: e.name,
          teacher: e.teacher,
          position: e.position,
          day: e.day,
          startSection: e.startSection,
          endSection: e.endSection,
          weeks: new Set(e.weeks),
          note: e.note
        });
      } else {
        const cur = merged.get(key);
        for (const w of e.weeks) cur.weeks.add(w);
      }
    }
    return Array.from(merged.values()).map(c => ({
      name: c.name,
      teacher: c.teacher,
      position: c.position,
      day: c.day,
      startSection: c.startSection,
      endSection: c.endSection,
      weeks: Array.from(c.weeks).sort((a, b) => a - b),
      note: c.note || undefined
    }));
  }

  function parseRecordsFromApiData(rows, timeSlots) {
    const entries = [];
    for (const row of rows) {
      if (!row || typeof row !== 'object') continue;
      const name = cleanCourseName(row.kcmc);
      if (!name) continue;

      const day = parseInt(String(row.xq ?? row.qsxq ?? ''), 10);
      if (day < 1 || day > 7) continue;

      let sp = parseInt(String(row.ps ?? ''), 10);
      let ep = parseInt(String(row.pe ?? ''), 10);
      if (!(sp >= 1 && ep >= sp && ep <= 20)) {
        [sp, ep] = matchSectionByClock(timeSlots, row.qssj, row.jssj);
      }
      if (!(sp >= 1 && ep >= sp && ep <= 20)) continue;

      const weeks = parseWeekNumbers(row.zc);
      if (weeks.length === 0) continue;

      const teacher = dedupeTeachers(row.teaxms, row.flfzmc);
      const jxhj = String(row.jxhjmc ?? '').trim();
      const note = jxhj && jxhj !== 'undefined' && jxhj !== 'null' ? jxhj : '';

      const locGroups = expandMultiLocation(row, weeks);
      for (const lg of locGroups) {
        entries.push({
          name,
          teacher,
          position: lg.room,
          day,
          startSection: sp,
          endSection: ep,
          weeks: lg.weeks,
          note
        });
      }
    }
    return mergeAndBuildCourses(entries);
  }

  function parseRecordsFromDomFallback(doc) {
    if (!doc) return [];
    const nodes = doc.querySelectorAll('a.fc-time-grid-event[lay-tips]');
    const entries = [];
    const parser = new DOMParser();

    for (const node of nodes) {
      const tipsHtml = node.getAttribute('lay-tips') || '';
      if (!tipsHtml.includes('kb-tips')) continue;
      const tipsDoc = parser.parseFromString(tipsHtml, 'text/html');
      const map = new Map();
      const ths = tipsDoc.querySelectorAll('th');
      for (const th of ths) {
        const key = (th.textContent || '').replace(/[：:\s]+$/g, '').trim();
        const td = th.nextElementSibling;
        if (key && td) map.set(key, td);
      }

      const typeText = (map.get('类型')?.textContent || '').trim();
      if (typeText && !typeText.includes('上课任务')) continue;
      const typeM = typeText.match(/\[([^\]]+)\]/);
      const note = typeM ? typeM[1].trim() : '';

      const name = cleanCourseName(map.get('课程')?.textContent || '');
      if (!name) continue;

      const day = parseInt((map.get('星期')?.textContent || '').trim(), 10);
      if (day < 1 || day > 7) continue;

      const secText = (map.get('节次')?.textContent || '').trim();
      const secM = secText.match(/(\d{1,2})\s*[-~—至]\s*(\d{1,2})/);
      if (!secM) continue;
      const sp = parseInt(secM[1], 10);
      const ep = parseInt(secM[2], 10);
      if (!(sp >= 1 && ep >= sp && ep <= 20)) continue;

      const allWeeks = parseWeekNumbers(map.get('上课周次')?.textContent || '');
      if (allWeeks.length === 0) continue;

      const teacher = dedupeTeachers(map.get('授课教师')?.textContent || '', '');
      const locTd = map.get('教学场地');
      const locLines = locTd
        ? locTd.innerHTML.split(/<br\s*\/?>/i).map(s => s.replace(/<[^>]+>/g, '').trim()).filter(Boolean)
        : [];

      const tagged = [];
      const assigned = new Set();
      for (const line of locLines) {
        const lm = line.match(/^(.*?)\s*\[([^\]]+)周\]$/);
        if (!lm) continue;
        const room = lm[1].trim();
        const ws = parseWeekNumbers(lm[2]);
        if (ws.length > 0) {
          tagged.push({ room, weeks: ws });
          ws.forEach(w => assigned.add(w));
        }
      }

      if (tagged.length > 0) {
        for (const item of tagged) {
          entries.push({ name, teacher, position: item.room, day, startSection: sp, endSection: ep, weeks: item.weeks, note });
        }
        const leftover = allWeeks.filter(w => !assigned.has(w));
        if (leftover.length > 0) {
          entries.push({ name, teacher, position: tagged[0].room, day, startSection: sp, endSection: ep, weeks: leftover, note });
        }
      } else {
        const room = locLines.join(' ').trim();
        entries.push({ name, teacher, position: room, day, startSection: sp, endSection: ep, weeks: allWeeks, note });
      }
    }
    return mergeAndBuildCourses(entries);
  }

  bridge.showToast('正在读取汕大医学院教务学期与作息…');

  // 1. 获取 week.page HTML（优先从当前/iframe 读取，否则同源 fetch）
  let liveWeek = findLiveWeekPageHtml();
  let weekPageHtml = liveWeek ? liveWeek.html : '';
  if (!weekPageHtml || !weekPageHtml.includes('xnxqdm')) {
    try {
      const wpResp = await fetch('/new/student/xsgrkb/week.page', {
        method: 'GET',
        credentials: 'include',
        headers: { 'Accept': 'text/html,application/xhtml+xml,*/*;q=0.8' }
      });
      if (wpResp.ok) {
        weekPageHtml = await wpResp.text();
      }
    } catch (_) {}
  }

  const semesters = parseSemesterOptionsFromHtml(weekPageHtml);
  if (semesters.length === 0) {
    await bridgePromise.showAlert(
      '请先登录汕大医学院教务',
      '尚未检测到汕大医学院教务登录状态。\n请先在当前窗口完成账号登录进入教务首页后，再点击「一键获取课表」。',
      '知道了'
    );
    bridge.notifyTaskCompletion();
    return;
  }

  // 2. 选择学期（展示最近 10 个学期，默认选中当前学期）
  const recentSemesters = semesters.slice(0, 10);
  let defaultIndex = recentSemesters.findIndex(s => s.selected);
  if (defaultIndex < 0) defaultIndex = 0;

  let chosen = recentSemesters[defaultIndex];
  if (recentSemesters.length > 1) {
    const pickedIdx = await bridgePromise.showSingleSelection(
      '选择要导入的学期（汕大医学院）',
      JSON.stringify(recentSemesters.map(s => s.text)),
      defaultIndex
    );
    if (pickedIdx === null || pickedIdx === undefined || pickedIdx < 0 || pickedIdx >= recentSemesters.length) {
      bridge.notifyTaskCompletion();
      return;
    }
    chosen = recentSemesters[pickedIdx];
  }

  const timeSlots = parseTimeSlotsFromHtml(weekPageHtml);
  const totalWeeks = parseTotalWeeksFromHtml(weekPageHtml);

  bridge.showToast(`正在抓取 ${chosen.text} 整学期课表…`);

  // 3. 调用乘方新教务整学期课表接口（zc 为空即返回全学期）
  let courses = [];
  let apiError = '';
  try {
    const form = new URLSearchParams();
    form.set('xnxqdm', chosen.value);
    form.set('zc', '');
    form.set('szxqdm', '');
    form.set('yxdm', '');

    const kbResp = await fetch('/new/student/xsgrkb/getCalendarWeekDatas', {
      method: 'POST',
      credentials: 'include',
      headers: {
        'Content-Type': 'application/x-www-form-urlencoded; charset=UTF-8',
        'Accept': 'application/json, text/javascript, */*; q=0.01',
        'X-Requested-With': 'XMLHttpRequest'
      },
      body: form.toString()
    });

    if (!kbResp.ok) {
      apiError = 'HTTP ' + kbResp.status;
    } else {
      const text = await kbResp.text();
      if (text.trim().startsWith('{')) {
        const resData = JSON.parse(text);
        if (typeof resData.code === 'number' && resData.code < 0) {
          apiError = resData.message || ('接口错误 code=' + resData.code);
        } else if (Array.isArray(resData.data)) {
          courses = parseRecordsFromApiData(resData.data, timeSlots);
        }
      } else {
        apiError = '会话可能已过期（返回非 JSON）';
      }
    }
  } catch (err) {
    apiError = err && err.message ? err.message : String(err);
  }

  // 4. 若接口异常且当前页面已打开对应学期的 week.page iframe，自动回退 DOM 解析
  if (courses.length === 0 && liveWeek && liveWeek.doc) {
    const domCourses = parseRecordsFromDomFallback(liveWeek.doc);
    if (domCourses.length > 0) {
      courses = domCourses;
    }
  }

  if (courses.length === 0) {
    const tip = apiError ? `（${apiError}）` : '';
    bridge.showToast(`未在「${chosen.text}」查询到排课记录${tip}。`);
    bridge.notifyTaskCompletion();
    return;
  }

  // 5. 读取该学期第 1 周周一日期（准确计算开学日期）
  const cfg = {};
  if (totalWeeks >= 1 && totalWeeks <= 30) cfg.semesterTotalWeeks = totalWeeks;
  try {
    const dateForm = new URLSearchParams();
    dateForm.set('xnxqdm', chosen.value);
    dateForm.set('zc', '1');
    const dateResp = await fetch('/new/xlxx/getDatesOfWeek', {
      method: 'POST',
      credentials: 'include',
      headers: {
        'Content-Type': 'application/x-www-form-urlencoded; charset=UTF-8',
        'Accept': 'application/json, text/javascript, */*; q=0.01',
        'X-Requested-With': 'XMLHttpRequest'
      },
      body: dateForm.toString()
    });
    if (dateResp.ok) {
      const dates = await dateResp.json();
      if (Array.isArray(dates) && dates.length > 0) {
        const mon = dates.find(d => String(d?.xqmc ?? '') === '1') || dates[0];
        const rq = String(mon?.rq ?? '').trim().slice(0, 10);
        if (/^\d{4}-\d{2}-\d{2}$/.test(rq)) {
          cfg.semesterStartDate = rq;
        }
      }
    }
  } catch (_) {}

  await bridgePromise.saveImportedCourses(JSON.stringify(courses));

  if (timeSlots.length >= 4) {
    await bridgePromise.savePresetTimeSlots(JSON.stringify(timeSlots));
  }

  if (Object.keys(cfg).length > 0) {
    await bridgePromise.saveCourseConfig(JSON.stringify(cfg));
  }

  bridge.showToast(`汕大医学院课表抓取完成，共 ${courses.length} 条排课！`);
  bridge.notifyTaskCompletion();
})();
