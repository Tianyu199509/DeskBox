function trimText(value) {
  return String(value === undefined || value === null ? '' : value).trim();
}

function parseBool(value) {
  if (value === true || value === 1) return true;
  const s = trimText(value).toLowerCase();
  return s === 'true' || s === '1' || s === 'yes';
}

function pad2(n) {
  return String(n).padStart(2, '0');
}

function toIsoDate(d) {
  return `${d.getFullYear()}-${pad2(d.getMonth() + 1)}-${pad2(d.getDate())}`;
}

function parseIsoParts(iso) {
  const m = /^(\d{4})-(\d{2})-(\d{2})$/.exec(trimText(iso));
  if (!m) return null;
  const y = Number(m[1]);
  const mon = Number(m[2]);
  const day = Number(m[3]);
  const d = new Date(y, mon - 1, day);
  if (d.getFullYear() !== y || d.getMonth() !== mon - 1 || d.getDate() !== day) {
    return null;
  }
  return { y, m: mon, d: day, date: d };
}

function extractIsoDate(rec) {
  const raw = trimText((rec && (rec.dueIso || rec.dueDate)) || '');
  if (!raw) return '';
  const m = /^(\d{4})-(\d{1,2})-(\d{1,2})/.exec(raw);
  if (!m) return '';
  const cand = `${m[1]}-${pad2(Number(m[2]))}-${pad2(Number(m[3]))}`;
  return parseIsoParts(cand) ? cand : '';
}

function addDaysIso(iso, deltaDays) {
  const parts = parseIsoParts(iso);
  const base = parts ? parts.date : new Date();
  const next = new Date(base.getFullYear(), base.getMonth(), base.getDate() + deltaDays);
  return toIsoDate(next);
}

function diffDaysIso(fromIso, toIso) {
  const a = parseIsoParts(fromIso);
  const b = parseIsoParts(toIso);
  if (!a || !b) return 0;
  const utcA = Date.UTC(a.y, a.m - 1, a.d);
  const utcB = Date.UTC(b.y, b.m - 1, b.d);
  return Math.round((utcB - utcA) / 86400000);
}

function getTodayIso(ctx) {
  const env = (ctx && ctx.env) || {};
  const candidate = trimText(env.isoDate || env.date || (env.time && env.time.dateIso) || '');
  if (parseIsoParts(candidate)) return candidate;
  return toIsoDate(new Date());
}

function isPreviewOfflineMode(ctx) {
  const env = (ctx && ctx.env) || {};
  // A preview must never dispatch an edit to an installed Todo widget.
  return parseBool(env.isPreview);
}

function splitTitleAndTag(rawTitle) {
  const raw = String(rawTitle === undefined || rawTitle === null ? '' : rawTitle);
  const m = /^\[([^\[\]\r\n]{1,16})\]\s+(.+)$/.exec(raw.trim());
  if (m) {
    return { tag: trimText(m[1]), cleanTitle: trimText(m[2]), rawTitle: raw.trim() };
  }
  return { tag: '', cleanTitle: trimText(raw), rawTitle: trimText(raw) };
}

function buildStoredTitle(cleanTitle, tag) {
  const clean = trimText(cleanTitle);
  const cleanTag = trimText(tag);
  if (!clean) return '';
  return cleanTag ? `[${cleanTag}] ${clean}` : clean;
}

function normalizePriority(rec) {
  const p = trimText(rec && rec.priority).toLowerCase();
  if (p === 'high' || p === 'p1') return 'high';
  if (p === 'medium' || p === 'p2') return 'medium';
  if (parseBool(rec && rec.important)) return 'high';
  return 'normal';
}

function formatShortMmDd(iso, todayIso, ctx) {
  if (!iso) return '';
  if (iso === todayIso) return ctx.t('todayPrefix');
  if (iso === addDaysIso(todayIso, 1)) return ctx.t('tomorrowLabel');
  const parts = parseIsoParts(iso);
  if (!parts) return iso;
  return `${pad2(parts.m)}-${pad2(parts.d)}`;
}

function upcomingWeekdayIso(todayIso, targetDow, forceNextWeek) {
  const parts = parseIsoParts(todayIso);
  const base = parts ? parts.date : new Date();
  const curDow = base.getDay();
  const delta = (targetDow - curDow + 7) % 7;
  if (forceNextWeek) {
    const curMonDelta = curDow === 0 ? 6 : curDow - 1;
    const monday = new Date(base.getFullYear(), base.getMonth(), base.getDate() - curMonDelta);
    const nextMonday = new Date(monday.getFullYear(), monday.getMonth(), monday.getDate() + 7);
    const targetOffset = targetDow === 0 ? 6 : targetDow - 1;
    return toIsoDate(new Date(nextMonday.getFullYear(), nextMonday.getMonth(), nextMonday.getDate() + targetOffset));
  }
  return addDaysIso(todayIso, delta);
}

function parseDraftNlp(rawDraft, todayIso, ctx) {
  const source = String(rawDraft === undefined || rawDraft === null ? '' : rawDraft);
  if (!source.trim()) {
    return {
      raw: source,
      cleanTitle: '',
      dueIso: '',
      dateLabel: '',
      dateSpan: null,
      priority: '',
      priorityLabel: '',
      prioritySpan: null,
      tag: '',
      tagSpan: null
    };
  }

  let priority = '';
  let prioritySpan = null;
  const prioRegex = /(?:^|\s)(!?p1|!1|!!|#p1|!?p2|!2|#p2|!?p3|!3|#p3|紧急|緊急|urgent|重要)(?=\s|$)/i;
  const pm = prioRegex.exec(source);
  if (pm) {
    const tokenOffset = pm[0].indexOf(pm[1]);
    const start = pm.index + tokenOffset;
    const end = start + pm[1].length;
    const tok = pm[1].toLowerCase();
    if (tok === 'p1' || tok === '緊急' || tok === '!p1' || tok === '!1' || tok === '!!' || tok === '#p1' || tok === '紧急' || tok === 'urgent') {
      priority = 'high';
    } else if (tok === 'p2' || tok === '!p2' || tok === '!2' || tok === '#p2' || tok === '重要') {
      priority = 'medium';
    } else {
      priority = 'normal';
    }
    prioritySpan = { start, end };
  }

  let tag = '';
  let tagSpan = null;
  const tagScanRegex = /(?:^|\s)(#[^\s#\[\]]{1,16})(?=\s|$)/g;
  let tm;
  while ((tm = tagScanRegex.exec(source)) !== null) {
    const token = tm[1];
    const low = token.toLowerCase();
    if (low === '#p1' || low === '#p2' || low === '#p3') continue;
    const tokenOffset = tm[0].indexOf(token);
    const start = tm.index + tokenOffset;
    const end = start + token.length;
    tag = token.slice(1).trim();
    tagSpan = { start, end };
    break;
  }

  let dueIso = '';
  let dateSpan = null;

  const tryMatchDate = (regex, resolver) => {
    if (dateSpan) return;
    const m = regex.exec(source);
    if (!m) return;
    const matched = m[1] || m[0];
    const tokenOffset = m[0].indexOf(matched);
    const resolved = resolver(m);
    if (!resolved) return;
    dueIso = resolved;
    dateSpan = { start: m.index + tokenOffset, end: m.index + tokenOffset + matched.length };
  };

  tryMatchDate(/(?:^|\s)(\d{4}-\d{1,2}-\d{1,2})(?=\s|$)/, (m) => {
    const p = m[1].split('-');
    const cand = `${p[0]}-${pad2(Number(p[1]))}-${pad2(Number(p[2]))}`;
    return parseIsoParts(cand) ? cand : '';
  });

  tryMatchDate(/(?:^|\s)(大后天|大後天|后天|後天|明天|明日|今天|今日)(?=\s|$|[，。,；;]|\d{1,2}[:：]\d{2})/, (m) => {
    const k = m[1];
    if (k === '今天' || k === '今日') return todayIso;
    if (k === '明天' || k === '明日') return addDaysIso(todayIso, 1);
    if (k === '后天' || k === '後天') return addDaysIso(todayIso, 2);
    if (k === '大后天' || k === '大後天') return addDaysIso(todayIso, 3);
    return '';
  });

  tryMatchDate(/(?:^|\s)(today|tdy|tomorrow|tmr)(?=\s|$)/i, (m) => {
    const k = m[1].toLowerCase();
    return (k === 'today' || k === 'tdy') ? todayIso : addDaysIso(todayIso, 1);
  });

  tryMatchDate(/(?:^|\s)((?:下|本)?(?:周|週|星期|礼拜|禮拜)[一二三四五六日天])(?=\s|$|[，。,；;]|\d{1,2}[:：]\d{2})/, (m) => {
    const tok = m[1];
    const isNext = tok.startsWith('下');
    const lastCh = tok.charAt(tok.length - 1);
    const dowMap = { '日': 0, '天': 0, '一': 1, '二': 2, '三': 3, '四': 4, '五': 5, '六': 6 };
    const dow = dowMap[lastCh];
    return typeof dow === 'number' ? upcomingWeekdayIso(todayIso, dow, isNext) : '';
  });

  tryMatchDate(/(?:^|\s)((?:next\s+)?(?:monday|mon|tuesday|tue|wednesday|wed|thursday|thu|friday|fri|saturday|sat|sunday|sun))(?=\s|$)/i, (m) => {
    const tok = m[1].toLowerCase().trim();
    const isNext = tok.startsWith('next');
    const word = tok.replace(/^next\s+/, '');
    const map = { sun: 0, sunday: 0, mon: 1, monday: 1, tue: 2, tuesday: 2, wed: 3, wednesday: 3, thu: 4, thursday: 4, fri: 5, friday: 5, sat: 6, saturday: 6 };
    const dow = map[word];
    return typeof dow === 'number' ? upcomingWeekdayIso(todayIso, dow, isNext) : '';
  });

  tryMatchDate(/(?:^|\s)(\d{1,2}月\d{1,2}[日号]?)(?=\s|$|[，。,；;]|\d{1,2}[:：]\d{2})/, (m) => {
    const nums = /(\d{1,2})月(\d{1,2})/.exec(m[1]);
    if (!nums) return '';
    const tp = parseIsoParts(todayIso);
    const year = tp ? tp.y : new Date().getFullYear();
    const mon = Number(nums[1]);
    const day = Number(nums[2]);
    let cand = `${year}-${pad2(mon)}-${pad2(day)}`;
    if (!parseIsoParts(cand)) return '';
    if (diffDaysIso(todayIso, cand) < -30) {
      const nextCand = `${year + 1}-${pad2(mon)}-${pad2(day)}`;
      if (parseIsoParts(nextCand)) cand = nextCand;
    }
    return cand;
  });

  tryMatchDate(/(?:^|\s)(\d{1,2}-\d{1,2})(?=\s|$)/, (m) => {
    const nums = m[1].split('-');
    const tp = parseIsoParts(todayIso);
    const year = tp ? tp.y : new Date().getFullYear();
    const mon = Number(nums[0]);
    const day = Number(nums[1]);
    let cand = `${year}-${pad2(mon)}-${pad2(day)}`;
    if (!parseIsoParts(cand)) return '';
    if (diffDaysIso(todayIso, cand) < -30) {
      const nextCand = `${year + 1}-${pad2(mon)}-${pad2(day)}`;
      if (parseIsoParts(nextCand)) cand = nextCand;
    }
    return cand;
  });

  if (!dateSpan) {
    const today = trimText(ctx.t('todayPrefix')).toLowerCase();
    const tomorrow = trimText(ctx.t('tomorrowLabel')).toLowerCase();
    for (const word of source.matchAll(/\S+/g)) {
      const term = word[0].toLowerCase();
      if (term !== today && term !== tomorrow) continue;
      dueIso = term === today ? todayIso : addDaysIso(todayIso, 1);
      dateSpan = { start: word.index, end: word.index + word[0].length };
      break;
    }
  }

  const spans = [prioritySpan, tagSpan, dateSpan].filter(Boolean).sort((a, b) => a.start - b.start);
  let clean = '';
  let cursor = 0;
  for (let i = 0; i < spans.length; i++) {
    const sp = spans[i];
    if (sp.start > cursor) {
      clean += source.slice(cursor, sp.start);
    }
    cursor = Math.max(cursor, sp.end);
  }
  if (cursor < source.length) {
    clean += source.slice(cursor);
  }
  clean = clean.replace(/\s{2,}/g, ' ').trim();

  let priorityLabel = '';
  if (priority === 'high') priorityLabel = ctx.t('prioTagHigh');
  else if (priority === 'medium') priorityLabel = ctx.t('prioTagMed');
  else if (priority === 'normal') priorityLabel = ctx.t('prioTagLow');

  return {
    raw: source,
    cleanTitle: clean,
    dueIso,
    dateLabel: formatShortMmDd(dueIso, todayIso, ctx),
    dateSpan,
    priority,
    priorityLabel,
    prioritySpan,
    tag,
    tagSpan
  };
}

function removeSpanFromString(text, span) {
  if (!span) return trimText(text);
  const before = text.slice(0, span.start);
  const after = text.slice(span.end);
  return `${before} ${after}`.replace(/\s{2,}/g, ' ').trim();
}

function ensurePreviewSeeds(ctx, todayIso) {
  const env = (ctx && ctx.env) || {};
  if (!env.isPreview || !ctx.collections || !ctx.state) return;
  if (parseBool(ctx.state.seeded)) return;

  const existing = ctx.collections.get('tasks') || [];
  if (existing.length > 0) {
    ctx.state.seeded = true;
    return;
  }

  const samples = [
    {
      id: 'seed-1',
      title: ctx.t('seedTask1'),
      priority: 'high',
      important: 'true',
      dueIso: todayIso,
      dueText: ctx.t('todayPrefix'),
      isOverdue: 'false',
      done: 'false'
    },
    {
      id: 'seed-2',
      title: ctx.t('seedTask2'),
      priority: 'medium',
      important: 'false',
      dueIso: todayIso,
      dueText: ctx.t('todayPrefix'),
      isOverdue: 'false',
      done: 'false'
    },
    {
      id: 'seed-3',
      title: ctx.t('seedTask3'),
      priority: 'normal',
      important: 'false',
      dueIso: todayIso,
      dueText: ctx.t('todayPrefix'),
      isOverdue: 'false',
      done: 'false'
    }
  ];

  for (let i = 0; i < samples.length; i++) {
    ctx.collections.append('tasks', samples[i]);
  }
  ctx.state.seeded = true;
}

function syncDayRolloverState(ctx, todayIso) {
  if (!ctx || !ctx.state) return;
  const lastToday = trimText(ctx.state.lastTodayIso);
  const selected = trimText(ctx.state.selectedDate);
  if (!parseIsoParts(selected) || (lastToday && lastToday !== todayIso && selected === lastToday)) {
    ctx.state.selectedDate = todayIso;
    ctx.state.calendarMonthOffset = 0;
  }
  if (!lastToday || lastToday !== todayIso) {
    ctx.state.lastTodayIso = todayIso;
  }
  if (!trimText(ctx.state.calMode)) {
    ctx.state.calMode = 'week';
  }
  const f = trimText(ctx.state.filter).toLowerCase();
  if (f !== 'day' && f !== 'all' && f !== 'p1' && f !== 'overdue') {
    ctx.state.filter = 'day';
  }
  const dp = trimText(ctx.state.draftPriority).toLowerCase();
  if (dp !== 'high' && dp !== 'medium' && dp !== 'normal') {
    ctx.state.draftPriority = 'normal';
  }
}

function applyComputed(ctx) {
  if (!ctx || !ctx.computed) return;
  const c = compute(ctx);
  const keys = Object.keys(c);
  for (let i = 0; i < keys.length; i++) {
    ctx.computed[keys[i]] = c[keys[i]];
  }
}

export function onInit(ctx) {
  const todayIso = getTodayIso(ctx);
  syncDayRolloverState(ctx, todayIso);
  ensurePreviewSeeds(ctx, todayIso);
  expireConfirmation(ctx);
  applyComputed(ctx);
}

export function onTick(ctx) {
  const todayIso = getTodayIso(ctx);
  syncDayRolloverState(ctx, todayIso);
  expireConfirmation(ctx);
  applyComputed(ctx);
}

export function onCalendarDatePicked(ctx) {
  if (!ctx || !ctx.state) return;
  clearConfirmation(ctx);
  ctx.state.calMode = 'week';
  if (ctx.state.editTaskId) ctx.state.editDate = ctx.state.selectedDate;
  changeFilter(ctx, 'day');
  applyComputed(ctx);
}

export function setFilter(ctx) {
  if (!ctx || !ctx.state) return;
  const next = trimText(ctx.args && (ctx.args.filter || ctx.args.value)).toLowerCase();
  if (next === 'day' || next === 'all' || next === 'p1' || next === 'overdue') {
    clearConfirmation(ctx);
    changeFilter(ctx, next);
  }
  applyComputed(ctx);
}

export function toggleCompletedDrawer(ctx) {
  if (!ctx || !ctx.state) return;
  clearConfirmation(ctx);
  const cur = parseBool(ctx.state.showCompletedDrawer);
  ctx.state.showCompletedDrawer = !cur;
  applyComputed(ctx);
}

export function clearParsedToken(ctx) {
  if (!ctx || !ctx.state) return;
  const kind = trimText(ctx.args && (ctx.args.kind || ctx.args.value)).toLowerCase();
  const todayIso = getTodayIso(ctx);
  const parsed = parseDraftNlp(ctx.state.draftTitle || '', todayIso, ctx);
  if (kind === 'date' && parsed.dateSpan) {
    ctx.state.draftTitle = removeSpanFromString(parsed.raw, parsed.dateSpan);
  } else if (kind === 'priority' && parsed.prioritySpan) {
    ctx.state.draftTitle = removeSpanFromString(parsed.raw, parsed.prioritySpan);
    ctx.state.draftPriority = 'normal';
  } else if (kind === 'tag' && parsed.tagSpan) {
    ctx.state.draftTitle = removeSpanFromString(parsed.raw, parsed.tagSpan);
  }
  applyComputed(ctx);
}

function changeFilter(ctx, next) {
  const s = ctx.state;
  if (!trimText(s.draftTitle) && next !== s.filter) {
    if (next === 'p1') s.draftPriority = 'high';
    else if (s.filter === 'p1') s.draftPriority = 'normal';
  }
  s.filter = next;
}

function showTaskDate(ctx, dueIso, priority) {
  const s = ctx.state;
  const todayIso = getTodayIso(ctx);
  if (s.filter === 'all' || (s.filter === 'p1' && priority === 'high') ||
      (s.filter === 'overdue' && dueIso && dueIso < todayIso)) return;
  if (!dueIso) {
    changeFilter(ctx, 'all');
    return;
  }
  const target = parseIsoParts(dueIso);
  const today = parseIsoParts(todayIso);
  if (!target || !today) return;
  s.selectedDate = dueIso;
  s.calendarMonthOffset = (target.y - today.y) * 12 + target.m - today.m;
  s.calMode = 'week';
  changeFilter(ctx, 'day');
}

function nextPriority(priority) {
  return priority === 'high' ? 'medium' : priority === 'medium' ? 'normal' : 'high';
}

function priorityCode(ctx, priority) {
  if (priority === 'high') return ctx.t('prioTagHigh');
  if (priority === 'medium') return ctx.t('prioTagMed');
  return ctx.t('prioTagLow');
}

export function cycleDraftPriority(ctx) {
  const s = ctx.state;
  const parsed = parseDraftNlp(s.draftTitle, getTodayIso(ctx), ctx);
  s.draftPriority = nextPriority(parsed.priority || s.draftPriority);
  if (parsed.prioritySpan) s.draftTitle = removeSpanFromString(parsed.raw, parsed.prioritySpan);
  applyComputed(ctx);
}

function allTasks(ctx) {
  return ctx.collections?.get('tasks') || [];
}

function taskById(ctx, id) {
  return id ? allTasks(ctx).find(r => r && r.id === id) : null;
}

function isDone(r) {
  return parseBool(r.done ?? r.completed ?? r.isCompleted);
}

function resolveDraft(ctx, todayIso) {
  const s = ctx.state;
  const parsed = parseDraftNlp(s.draftTitle, todayIso, ctx);
  const dueIso = parsed.dueIso || (s.filter === 'day' ? s.selectedDate : '') || todayIso;
  const priority = parsed.priority || s.draftPriority || 'normal';
  const title = buildStoredTitle(parsed.cleanTitle, parsed.tag);
  return { parsed, dueIso, priority, title };
}

export function submitDraft(ctx) {
  if (!ctx.state || ctx.state.editTaskId || ctx.state.confirmKind) return;
  const todayIso = getTodayIso(ctx);
  const { title, dueIso, priority } = resolveDraft(ctx, todayIso);
  if (!title) {
    ctx.ui.toast(ctx.t('needTitle'), 'info');
    return;
  }
  if (isPreviewOfflineMode(ctx)) {
    ctx.collections.prepend('tasks', {
      id: `preview-${Date.now()}-${Math.floor(Math.random() * 10000)}`,
      title, priority, dueIso, dueText: dueIso,
      important: String(priority === 'high'), isOverdue: String(dueIso < todayIso), done: 'false'
    });
    finishDraft(ctx);
    return;
  }
  // The host interpolates once. Bind user text through the projection so a literal
  // expression in the task title cannot be evaluated as a DeskBox expression.
  ctx.computed.draftStoredTitle = title;
  ctx.dispatch({
    type: 'todo.add', title: '${$computed.draftStoredTitle}', dueIso, priority,
    then: [{ type: 'script.run', fn: 'finishDraft' }]
  });
}

export function finishDraft(ctx) {
  const draft = resolveDraft(ctx, getTodayIso(ctx));
  if (!draft.title) return;
  ctx.state.draftTitle = '';
  showTaskDate(ctx, draft.dueIso, draft.priority);
  ctx.state.draftPriority = ctx.state.filter === 'p1' ? 'high' : 'normal';
  applyComputed(ctx);
}

export function beginEditTask(ctx) {
  const id = trimText(ctx.args?.id);
  const s = ctx.state;
  if (s.editTaskId || !id) return;
  const row = taskById(ctx, id);
  if (!row || isDone(row)) return;
  clearConfirmation(ctx);
  s.editTaskId = id;
  s.editOriginalTitle = s.editTitle = trimText(row.title);
  s.editOriginalDate = s.editDate = extractIsoDate(row);
  s.editOriginalPriority = s.editPriority = normalizePriority(row);
  s.calMode = 'week';
  applyComputed(ctx);
}

export function setEditDate(ctx) {
  if (!ctx.state.editTaskId) return;
  const todayIso = getTodayIso(ctx);
  switch (ctx.args?.date) {
    case 'today': ctx.state.editDate = todayIso; break;
    case 'tomorrow': ctx.state.editDate = addDaysIso(todayIso, 1); break;
    case 'none': ctx.state.editDate = ''; break;
    default: return;
  }
  applyComputed(ctx);
}

export function cycleEditPriority(ctx) {
  if (!ctx.state.editTaskId) return;
  ctx.state.editPriority = nextPriority(ctx.state.editPriority);
  applyComputed(ctx);
}

function closeEdit(ctx) {
  const s = ctx.state;
  s.editTaskId = s.editTitle = s.editOriginalTitle = '';
  s.editDate = s.editOriginalDate = '';
  s.editPriority = s.editOriginalPriority = 'normal';
}

export function cancelEdit(ctx) {
  closeEdit(ctx);
  applyComputed(ctx);
}

export function saveEdit(ctx) {
  const s = ctx.state;
  const id = trimText(s.editTaskId);
  if (!id) return;
  const title = trimText(s.editTitle);
  if (!title) {
    ctx.ui.toast(ctx.t('needTitle'), 'info');
    return;
  }
  const row = taskById(ctx, id);
  if (!row || isDone(row) || trimText(row.title) !== s.editOriginalTitle ||
      extractIsoDate(row) !== s.editOriginalDate || normalizePriority(row) !== s.editOriginalPriority) {
    ctx.ui.toast(ctx.t('editChanged'), 'warning');
    return;
  }
  // Omitted fields retain the host's timed due date, reminders and custom colors.
  const patch = {};
  if (title !== s.editOriginalTitle) {
    // The live bridge caps the title at 160 characters. Never overwrite a hidden suffix.
    if (!isPreviewOfflineMode(ctx) && s.editOriginalTitle.length >= 160) {
      ctx.ui.toast(ctx.t('editLongTitle'), 'warning');
      return;
    }
    patch.title = title;
  }
  if (s.editDate !== s.editOriginalDate) patch.dueIso = s.editDate || 'clear';
  if (s.editPriority !== s.editOriginalPriority) patch.priority = s.editPriority;
  if (!Object.keys(patch).length) {
    cancelEdit(ctx);
    return;
  }
  if (isPreviewOfflineMode(ctx)) {
    if (patch.dueIso) {
      patch.dueIso = patch.dueDate = patch.dueText = s.editDate;
      patch.isOverdue = String(Boolean(s.editDate && s.editDate < getTodayIso(ctx)));
    }
    if (patch.priority) patch.important = String(s.editPriority === 'high');
    ctx.collections.update('tasks', id, patch);
    finishEdit(ctx);
    return;
  }
  if (patch.title) patch.title = '${state.editTitle}';
  ctx.dispatch({ type: 'todo.update', id, ...patch, then: [{ type: 'script.run', fn: 'finishEdit' }] });
}

export function finishEdit(ctx) {
  const s = ctx.state;
  if (!s.editTaskId) return;
  if (s.editTaskId === s.focusTaskId) {
    const text = splitTitleAndTag(s.editTitle).cleanTitle;
    s.focusTaskTitle = s.currentTask = s['pomo.linkedTaskTitle'] = text;
  }
  showTaskDate(ctx, s.editDate, s.editPriority);
  closeEdit(ctx);
  applyComputed(ctx);
}

function clearConfirmation(ctx) {
  const s = ctx.state;
  s.confirmKind = s.confirmId = s.confirmSignature = '';
  s.confirmUntil = 0;
}

function expireConfirmation(ctx) {
  if (ctx.state?.confirmKind && Number(ctx.state.confirmUntil) <= Date.now()) clearConfirmation(ctx);
}

export function dismissConfirmation(ctx) {
  clearConfirmation(ctx);
  applyComputed(ctx);
}

function hasFullSnapshot(ctx, rows) {
  return isPreviewOfflineMode(ctx) || Number(ctx.env?.todo?.totalCount || 0) <= rows.length;
}

// The host only accepts date/all for bulk clearing, and rolls over dates before
// today (not today's timed tasks). Never expand a filtered or truncated view.
function confirmationTargets(ctx, kind, id, rows, today) {
  if (kind === 'delete') return rows.filter(row => row.id === id && !isDone(row));
  if (!hasFullSnapshot(ctx, rows)) return [];
  const s = ctx.state;
  if (kind === 'clear' && (s.filter === 'day' || s.filter === 'all')) {
    return rows.filter(row => isDone(row) && (s.filter === 'all' || extractIsoDate(row) === s.selectedDate));
  }
  if (kind === 'rollover' && s.filter === 'overdue') {
    return rows.filter(row => {
      const due = extractIsoDate(row);
      return !isDone(row) && due && due < today;
    });
  }
  return [];
}

function confirmationSignature(ctx, targets) {
  return JSON.stringify([ctx.state.filter, ctx.state.selectedDate,
    targets.map(row => [row.id, extractIsoDate(row)]), targets.length === 1 ? targets[0].title : '']);
}

export function removeTaskItem(ctx) {
  requestConfirmation(ctx, 'delete', trimText(ctx.args?.id));
}

export function clearCompletedTasks(ctx) {
  requestConfirmation(ctx, 'clear');
}

export function rolloverOverdueTasks(ctx) {
  requestConfirmation(ctx, 'rollover');
}

function requestConfirmation(ctx, kind, id = '') {
  const s = ctx.state;
  if (s.editTaskId) return;
  const targets = confirmationTargets(ctx, kind, id, allTasks(ctx), getTodayIso(ctx));
  if (!targets.length) return;
  s.confirmKind = kind;
  s.confirmId = id;
  s.confirmSignature = confirmationSignature(ctx, targets);
  s.confirmUntil = Date.now() + 30000;
  applyComputed(ctx);
}

export function commitConfirmation(ctx) {
  const s = ctx.state;
  const kind = s.confirmKind;
  if (!kind) return;
  const targets = confirmationTargets(ctx, kind, s.confirmId, allTasks(ctx), getTodayIso(ctx));
  if (!targets.length || Date.now() > Number(s.confirmUntil) ||
      s.confirmSignature !== confirmationSignature(ctx, targets)) {
    dismissConfirmation(ctx);
    ctx.ui.toast(ctx.t('editChanged'), 'warning');
    return;
  }
  clearConfirmation(ctx);
  if (kind === 'delete') deleteConfirmed(ctx, targets[0].id);
  else if (kind === 'rollover') rollOverConfirmed(ctx, targets);
  else if (kind === 'clear') clearConfirmed(ctx, targets);
  applyComputed(ctx);
}

export function toggleTaskItem(ctx) {
  const id = trimText(ctx.args?.id);
  const row = taskById(ctx, id);
  if (!row) return;
  clearConfirmation(ctx);
  if (id === ctx.state.editTaskId) closeEdit(ctx);
  if (id === ctx.state.focusTaskId) resetFocus(ctx);
  if (isPreviewOfflineMode(ctx)) ctx.collections.update('tasks', id, { done: String(!isDone(row)) });
  else ctx.dispatch({ type: 'todo.toggle', id });
  applyComputed(ctx);
}

function deleteConfirmed(ctx, id) {
  if (typeof id !== 'string' || !id) return;
  if (ctx.state.focusTaskId === id) resetFocus(ctx);
  if (isPreviewOfflineMode(ctx)) ctx.collections.remove('tasks', id);
  else ctx.dispatch({ type: 'todo.remove', id });
}

export function deferTaskTomorrow(ctx) {
  const id = trimText(ctx.args?.id);
  const row = taskById(ctx, id);
  if (!row || isDone(row) || id === ctx.state.editTaskId) return;
  clearConfirmation(ctx);
  const dueIso = addDaysIso(getTodayIso(ctx), 1);
  if (isPreviewOfflineMode(ctx)) {
    ctx.collections.update('tasks', id, { dueIso, dueText: dueIso, isOverdue: 'false' });
    ctx.ui.toast(ctx.t('deferTomorrowToast'), 'info');
  } else {
    ctx.dispatch({
      type: 'todo.update', id, dueIso,
      then: [{ type: 'toast.show', message: '${$i18n.deferTomorrowToast}' }]
    });
  }
  applyComputed(ctx);
}

function rollOverConfirmed(ctx, targets) {
  if (!Array.isArray(targets) || !targets.length) return;
  const dueIso = getTodayIso(ctx);
  if (isPreviewOfflineMode(ctx)) {
    for (const row of targets) {
      ctx.collections.update('tasks', row.id, { dueIso, dueText: dueIso, isOverdue: 'false' });
    }
    showTaskDate(ctx, dueIso, 'normal');
    ctx.ui.toast(ctx.t('rolloverToast', { count: String(targets.length) }), 'success');
  } else {
    ctx.dispatch({
      type: 'todo.rolloverOverdue', dueIso: 'today',
      then: [{ type: 'script.run', fn: 'jumpToday' }]
    });
  }
}

function clearConfirmed(ctx, targets) {
  if (!Array.isArray(targets) || !targets.length) return;
  if (isPreviewOfflineMode(ctx)) {
    const ids = new Set(targets.map(row => row.id));
    ctx.collections.remove('tasks', row => ids.has(row.id));
  } else {
    ctx.dispatch({ type: 'todo.clearCompleted', dueIso: ctx.state.filter === 'day' ? ctx.state.selectedDate : '' });
  }
  ctx.state.showCompletedDrawer = false;
}

export function startTaskFocus(ctx) {
  const s = ctx.state;
  const id = trimText(ctx.args?.id);
  const row = taskById(ctx, id);
  if (!row || isDone(row)) return;
  clearConfirmation(ctx);
  const same = s.focusTaskId === id;
  s.focusTaskId = id;
  s.focusTaskTitle = s.currentTask = s['pomo.linkedTaskTitle'] = splitTitleAndTag(row.title).cleanTitle;
  // Resume the same task without resetting a paused countdown.
  if (!same) ctx.dispatch({ type: 'pomodoro.setPhase', value: 'focus' });
  ctx.dispatch({ type: 'pomodoro.toggle' });
  applyComputed(ctx);
}

function resetFocus(ctx) {
  const s = ctx.state;
  s.focusTaskId = s.focusTaskTitle = s.currentTask = s['pomo.linkedTaskTitle'] = '';
  ctx.dispatch({ type: 'pomodoro.reset' });
}

export function stopTaskFocus(ctx) {
  resetFocus(ctx);
  applyComputed(ctx);
}

export function completeFocusTask(ctx) {
  const id = trimText(ctx.state.focusTaskId);
  const row = taskById(ctx, id);
  if (!row || isDone(row)) {
    stopTaskFocus(ctx);
    return;
  }
  toggleTaskItem({ ...ctx, args: { id } });
}

export function jumpToday(ctx) {
  ctx.state.selectedDate = getTodayIso(ctx);
  ctx.state.calendarMonthOffset = 0;
  ctx.state.calMode = 'week';
  clearConfirmation(ctx);
  changeFilter(ctx, 'day');
  applyComputed(ctx);
}

export function onCapsulePrimaryAction(ctx) {
  if (parseBool(ctx.state['pomo.running']) || ctx.state.focusTaskId) {
    ctx.dispatch({ type: 'pomodoro.toggle' });
    applyComputed(ctx);
    return;
  }
  const top = compute(ctx).pendingTasks[0];
  if (top?.id) toggleTaskItem({ ...ctx, args: { id: top.id } });
  else jumpToday(ctx);
}

function projectPending(ctx, row, task, todayIso, index) {
  const { id, title, tagText, dueIso, priority, isOverdue } = task;
  const high = priority === 'high';
  const medium = priority === 'medium';
  const code = priorityCode(ctx, priority);
  const marker = [high || medium ? code : '', tagText ? `#${tagText}` : ''].filter(Boolean).join(' · ');
  const daysLate = isOverdue && dueIso ? diffDaysIso(dueIso, todayIso) : 0;
  let dueBadge = '';
  if (daysLate > 0) dueBadge = ctx.t('overdueDaysTpl', { n: String(daysLate) });
  else if (isOverdue) dueBadge = ctx.t('filterOverdue');
  else if (dueIso && ctx.state.filter !== 'day') dueBadge = formatShortMmDd(dueIso, todayIso, ctx);

  // Respect a real timed due date. A clock in a title is presentation only,
  // never a reminder, and stays verbatim in the host item and the editor.
  const hostTime = /(?:^|\s)([01]\d|2[0-3]):([0-5]\d)$/.exec(trimText(row.dueText));
  const prefix = /^([01]?\d|2[0-3])[:：]([0-5]\d)\s+(.+)$/.exec(title);
  const match = hostTime || prefix;
  const scheduledTime = match ? `${pad2(match[1])}:${match[2]}` : '';
  const displayTitle = prefix && `${pad2(prefix[1])}:${prefix[2]}` === scheduledTime ? prefix[3] : title;
  const focused = ctx.state.focusTaskId === id;
  const running = parseBool(ctx.state['pomo.running']);
  return {
    ...task, displayTitle, scheduledTime, timeColor: isOverdue ? 'warning' : 'secondary',
    marker, markerTextColor: high ? 'danger' : medium ? 'default' : 'emerald', markerTone: high ? 'danger' : medium ? 'warning' : 'emerald',
    dueBadge, hasDueBadge: String(Boolean(dueBadge)), isOverdue: String(isOverdue),
    overdueRank: isOverdue ? 1 : 0, prioRank: high ? 0 : medium ? 1 : 2,
    orderIndex: index, railColor: high ? '#F43F5E' : medium ? '#F59E0B' : '#00000000',
    priorityCode: code, done: 'false',
    focusIcon: focused ? (running ? 'pause' : 'play') : 'timer',
    focusLabel: focused ? (running ? ctx.t('capsulePauseFocus') : ctx.t('capsuleResumeFocus')) : ctx.t('tipFocusTask')
  };
}

function comparePending(a, b) {
  if (a.overdueRank !== b.overdueRank) return b.overdueRank - a.overdueRank;
  if (a.prioRank !== b.prioRank) return a.prioRank - b.prioRank;
  if (a.dueIso !== b.dueIso) return (a.dueIso || '~') < (b.dueIso || '~') ? -1 : 1;
  if (a.scheduledTime !== b.scheduledTime) return (a.scheduledTime || '~') < (b.scheduledTime || '~') ? -1 : 1;
  return a.orderIndex - b.orderIndex;
}

function countLabel(text, n) {
  return n ? `${text} · ${n}` : text;
}

export function compute(ctx) {
  const s = ctx.state || {};
  const todayIso = getTodayIso(ctx);
  const selectedIso = trimText(s.selectedDate) || todayIso;
  const selectedLabel = formatShortMmDd(selectedIso, todayIso, ctx);
  const filter = s.filter || 'day';
  const rows = allTasks(ctx);
  const completedTasks = [];
  const pendingTasks = [];
  let dayPending = 0;
  let allPending = 0;
  let p1Pending = 0;
  let overduePending = 0;
  let previousDays = 0;
  let focusedRow = null;

  for (let i = 0; i < rows.length; i++) {
    const row = rows[i];
    if (!row) continue;
    const id = trimText(row.id);
    const split = splitTitleAndTag(row.title);
    if (!id || !split.cleanTitle) continue;
    const done = isDone(row);
    const dueIso = extractIsoDate(row);
    const priority = normalizePriority(row);
    const matchesDay = dueIso === selectedIso;
    const past = Boolean(dueIso && dueIso < todayIso);
    const isOverdue = !done && (past || parseBool(row.isOverdue));
    if (!done) {
      allPending++;
      if (matchesDay) dayPending++;
      if (priority === 'high') p1Pending++;
      if (past) previousDays++;
      if (isOverdue) overduePending++;
      if (id === s.focusTaskId) focusedRow = split;
    }
    if (filter === 'day' && !matchesDay || filter === 'p1' && priority !== 'high' ||
        filter === 'overdue' && !isOverdue) continue;

    const task = {
      id, title: split.cleanTitle, rawTitle: split.rawTitle, tagText: split.tag,
      hasTag: String(Boolean(split.tag)), dueIso
    };
    if (done) completedTasks.push({ ...task, done: 'true' });
    else pendingTasks.push(projectPending(ctx, row, { ...task, priority, isOverdue }, todayIso, i));
  }
  pendingTasks.sort(comparePending);

  const doneCount = completedTasks.length;
  const total = doneCount + pendingTasks.length;
  const progressPercent = total ? Math.round(doneCount / total * 100) : 0;
  const progressSummary = `${doneCount}/${total}`;
  const isComplete = total > 0 && doneCount === total;
  const fullSnapshot = hasFullSnapshot(ctx, rows);
  const dayPillText = countLabel(selectedIso === todayIso ? ctx.t('todayPrefix') : selectedLabel, dayPending);
  const allPillText = countLabel(ctx.t('filterAll'), allPending);
  const p1PillText = countLabel(ctx.t('prioTagHigh'), p1Pending);
  const overduePillText = countLabel(ctx.t('filterOverdue'), overduePending);
  const hideCompleted = parseBool(ctx.settings?.hideCompleted);
  const chevron = parseBool(s.showCompletedDrawer) ? '▾' : '▸';
  const completedDrawerLabel = `${chevron} ${ctx.t('doneUnit')} (${doneCount})`;
  const isToday = filter === 'day' && selectedIso === todayIso;
  const emptyHintTitle = isComplete ? ctx.t('emptyAllDoneTitle')
    : isToday ? ctx.t('emptyTitle') : ctx.t('emptyFilterTitle');
  const emptyHintSub = filter === 'day'
    ? (allPending ? ctx.t('emptySwitchAllSub') : ctx.t('emptySub'))
    : ctx.t('emptyFilterSub');

  const draft = resolveDraft(ctx, todayIso);
  const nlp = draft.parsed;
  const running = parseBool(s['pomo.running']);
  const focusActive = running || !!s.focusTaskId;
  const focusTitle = focusedRow?.cleanTitle || trimText(s.focusTaskTitle || s.currentTask) || ctx.t('focusDefaultTitle');
  const top = pendingTasks[0];
  const scopeLabel = filter === 'all' ? ctx.t('filterAll') : filter === 'overdue' ? ctx.t('filterOverdue')
    : filter === 'p1' ? ctx.t('filterP1') : selectedLabel;
  const capsuleTitle = focusActive ? focusTitle : `${scopeLabel} · ${pendingTasks.length} ${ctx.t('pendingUnit')}`;
  const capsuleSummary = focusActive
    ? (running ? ctx.t('capsuleFocusingSub') : ctx.t('capsulePausedSub'))
    : top ? top.title : overduePending ? overduePillText : isComplete ? ctx.t('allClearCapsule') : emptyHintTitle;
  const dayType = trimText(ctx.env?.dayType);
  const holidayPillText = dayType === 'holiday' ? ctx.t('badgeHoliday')
    : dayType === 'workday_swap' ? ctx.t('badgeSwapWork') : '';

  const confirmRow = s.confirmId ? rows.find(r => r.id === s.confirmId) : null;
  const confirmLabel = s.confirmKind === 'rollover' ? ctx.t('todayPrefix') : ctx.t('deleteLabel');
  const confirmPrompt = s.confirmKind === 'delete' ? ctx.t('confirmDelete', { task: trimText(confirmRow?.title) })
    : s.confirmKind === 'rollover' ? ctx.t('confirmRollover', { count: previousDays })
    : ctx.t('confirmClear', { count: doneCount });

  return {
    todayIso, holidayPillText, dayPillText, allPillText, p1PillText, overduePillText,
    overdueCount: String(overduePending),
    hasOverdue: String(overduePending > 0),
    showOverduePill: String(overduePending > 0 || filter === 'overdue'),
    canRollOver: String(fullSnapshot && filter === 'overdue' && previousDays > 0),
    canClearDone: String(fullSnapshot && (filter === 'all' || filter === 'day') && doneCount > 0),
    progressPercent, progressSummary, progressSummaryText: `${ctx.t('doneUnit')} ${progressSummary}`,
    draftStoredTitle: draft.title,
    canAdd: String(Boolean(draft.title)),
    draftPriorityCode: priorityCode(ctx, draft.priority),
    draftPriorityAccent: String(draft.priority === 'high'),
    draftPriorityColor: draft.priority === 'high' ? 'danger' : draft.priority === 'medium' ? 'warning' : 'secondary',
    hasParsedTokens: String(Boolean(nlp.dueIso || nlp.priority || nlp.tag)),
    hasParsedDate: String(Boolean(nlp.dueIso)),
    parsedDateChip: nlp.dateLabel,
    hasParsedPriority: String(Boolean(nlp.priority)),
    parsedPriorityChip: nlp.priorityLabel,
    hasParsedTag: String(Boolean(nlp.tag)),
    parsedTagChip: nlp.tag ? `#${nlp.tag}` : '',
    editActionLabel: ctx.t('editTask'),
    editDateLabel: formatShortMmDd(s.editDate, todayIso, ctx) || ctx.t('noDate'),
    editPriorityCode: priorityCode(ctx, s.editPriority),
    confirmPrompt, confirmLabel,
    focusActive: String(focusActive), canFinishFocus: String(Boolean(focusedRow)),
    focusTitle, focusPlayIcon: running ? 'pause' : 'play',
    pendingTasks, completedTasks, hasCompleted: String(!hideCompleted && doneCount > 0),
    completedDrawerLabel, emptyIcon: isComplete ? '✅' : '📆', emptyHintTitle, emptyHintSub,
    capsuleTitle, capsuleSummary, capsuleGlyph: focusActive ? '🍅' : '📅',
    capsuleBadge: focusActive ? ctx.t('focusBannerPrefix') : overduePending ? overduePillText : progressSummary,
    capsuleWarn: String(!focusActive && overduePending > 0),
    capsuleProgress: progressPercent,
    capsuleActionLabel: focusActive ? (running ? ctx.t('capsulePauseFocus') : ctx.t('capsuleResumeFocus'))
      : top ? ctx.t('capsuleQuickDone') : ctx.t('jumpTodayBtn'),
    capsuleActionIcon: focusActive ? (running ? 'pause' : 'play') : top ? 'check' : 'calendar-day'
  };
}
