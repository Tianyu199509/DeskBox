const DRINK_EMOJIS = { water: '💧', tea: '🍵', coffee: '☕', milk: '🥛', custom: '💧' };
const MINUTE = 60000;
const cupDefaults = {
  smallWater: { kind: 'water', key: 'cupSmallMl', value: 250, min: 50, max: 1000 },
  largeBottle: { kind: 'water', key: 'cupLargeMl', value: 350, min: 100, max: 1500 },
  teaCup: { kind: 'tea', key: 'cupTeaMl', value: 300, min: 50, max: 1000 },
  coffeeMug: { kind: 'coffee', key: 'cupCoffeeMl', value: 200, min: 50, max: 1000 }
};

function clamp(v, lo, hi) {
  return Math.min(hi, Math.max(lo, v));
}

function parseIntSafe(raw, fallback) {
  if (raw == null || raw === '') return fallback;
  const n = Number(raw);
  return Number.isFinite(n) ? Math.round(n) : fallback;
}

function readBool(val, fallback) {
  if (typeof val === 'boolean') return val;
  const s = String(val ?? '').trim().toLowerCase();
  if (s === 'true' || s === '1') return true;
  if (s === 'false' || s === '0') return false;
  return Boolean(fallback);
}

function cupAmount(ctx, cup) {
  return clamp(parseIntSafe(ctx.settings?.[cup.key], cup.value), cup.min, cup.max);
}

function goal(ctx) {
  return clamp(parseIntSafe(ctx.settings?.dailyGoalMl, 2000), 500, 6000);
}

function progress(amount, target) {
  return amount >= target ? 100 : Math.min(99, Math.round(amount * 100 / target));
}

function now(ctx) {
  return Number(ctx.env?.nowMs) || Date.now();
}

function pad2(n) {
  return String(n).padStart(2, '0');
}

function localDay(d) {
  return `${d.getFullYear()}-${pad2(d.getMonth() + 1)}-${pad2(d.getDate())}`;
}

function localTime(ms) {
  const d = new Date(ms);
  return `${pad2(d.getHours())}:${pad2(d.getMinutes())}`;
}

function validDay(day) {
  if (!/^\d{4}-\d{2}-\d{2}$/.test(day)) return false;
  const [y, m, d] = day.split('-').map(Number);
  return localDay(new Date(y, m - 1, d, 12)) === day;
}

function validTime(time) {
  return /^(?:[01]\d|2[0-3]):[0-5]\d$/.test(time);
}

function localInstant(day, time) {
  const [y, m, d] = day.split('-').map(Number);
  const [hour, minute] = time.split(':').map(Number);
  return new Date(y, m - 1, d, hour, minute).getTime();
}

function resolveTodayIso(ctx) {
  return ctx.env?.isoDate || localDay(new Date(now(ctx)));
}

function shiftIsoDate(day, delta) {
  const [y, m, d] = day.split('-').map(Number);
  return localDay(new Date(y, m - 1, d + delta, 12));
}

function resolveRecordDay(rec) {
  if (validDay(rec.day)) return rec.day;
  const instant = Number(rec.loggedAtMs) || Date.parse(rec.createdAt || '');
  return Number.isFinite(instant) ? localDay(new Date(instant)) : '';
}

function resolveRecordKind(rec) {
  const raw = String(rec?.kind || '').trim().toLowerCase();
  return Object.prototype.hasOwnProperty.call(DRINK_EMOJIS, raw) ? raw : 'water';
}

function resolveDrinkLabel(ctx, kind) {
  if (kind === 'tea') return ctx.t('drinkTea', 'Tea');
  if (kind === 'coffee') return ctx.t('drinkCoffee', 'Coffee');
  if (kind === 'milk') return ctx.t('drinkMilk', 'Milk');
  return ctx.t('drinkWater', 'Water');
}

function ensurePreviewDemoSeed(ctx, today) {
  if (!ctx.env?.isPreview || readBool(ctx.state.seeded, false)) return;
  ctx.state.seeded = true;
  if (ctx.collections.get('logs').length) return;
  const history = [2050, 2150, 1750, 2000, 2100, 1850, 1650, 1500, 1950, 2000, 1700, 1850, 1300];
  for (let i = 0; i < history.length; i++) {
    const day = shiftIsoDate(today, -i - 1);
    for (const [loggedTime, amount, kind] of [
      ['19:10', history[i] - 1300, 'water'], ['16:30', 300, 'tea'], ['13:00', 400, 'water'],
      ['11:15', 200, 'coffee'], ['08:30', 400, 'water']
    ]) {
      if (amount > 0) ctx.collections.append('logs', { day, loggedTime, amountMl: String(amount), kind, note: '' });
    }
  }
  for (const [loggedTime, amountMl, kind, note] of [
    ['09:05', '350', 'water', ctx.t('demoMorningNote', 'Morning water')],
    ['11:15', '200', 'coffee', ''],
    ['14:20', '400', 'water', ctx.t('demoNoonNote', 'Afternoon water')],
    ['16:05', '300', 'tea', '']
  ]) ctx.collections.prepend('logs', { day: today, loggedTime, amountMl, kind, note });
}

// The ring shows the exact ratio. The wave is a bounded circular segment in the
// native Canvas. Only an overdue reminder uses the host's low-frequency sway.
function waterLevel(percent, reminder) {
  const ratio = clamp(percent / 100, 0, 1);
  const color = ratio === 1 ? '#10B981' : '#0EA5E9';
  const shapes = [
    { type: 'circle', cx: 36, cy: 36, r: 32, fill: 'transparent', stroke: '#8193A6', strokeWidth: 4, opacity: 0.23 }
  ];
  if (!ratio) return shapes;
  shapes.push({ type: 'arc', cx: 36, cy: 36, r: 32, startAngle: -90,
    sweepAngle: 359.9 * ratio, strokeWidth: 4, stroke: color, strokeCap: 'round' });
  if (ratio === 1) {
    shapes.push({ type: 'circle', cx: 36, cy: 36, r: 27, fill: color, opacity: 0.21 });
    return shapes;
  }
  const y = 63 - 54 * ratio;
  const half = Math.sqrt(27 * 27 - (y - 36) ** 2);
  const left = 36 - half;
  const right = 36 + half;
  const amplitude = Math.min(7, half * 0.45);
  for (const dir of [1, -1]) {
    const d = `M ${left} ${y} C 29 ${y + dir * amplitude} 43 ${y - dir * amplitude} ${right} ${y} A 27 27 0 ${y < 36 ? 1 : 0} 1 ${left} ${y} Z`;
    shapes.push({ type: 'path', id: dir > 0 && reminder ? 'sway:water' : `wave${dir}`,
      x: 0, y: 0, cx: 36, cy: 36, d, fill: color, opacity: dir > 0 ? 0.19 : 0.11 });
  }
  return shapes;
}

function projectLog(ctx, row, day, amount) {
  const kind = resolveRecordKind(row);
  const loggedMs = Number(row.loggedAtMs);
  const time = validTime(row.loggedTime) ? row.loggedTime : loggedMs ? localTime(loggedMs) : '--:--';
  return {
    id: row.id, day, amountMl: String(amount), drinkTime: time, emoji: DRINK_EMOJIS[kind],
    noteOrLabel: String(row.note || '').trim() || resolveDrinkLabel(ctx, kind),
    order: loggedMs || (validTime(time) ? localInstant(day, time) : 0)
  };
}

function collect(ctx, logs, today, selected, clock) {
  const dayTotals = Object.create(null);
  const todayLogs = [];
  const historyLogs = [];
  let latestTodayMs = 0;
  for (const row of logs) {
    const amount = parseIntSafe(row.amountMl, 0);
    if (amount <= 0) continue;
    const day = resolveRecordDay(row);
    if (!day || day > today) continue;
    dayTotals[day] = (dayTotals[day] || 0) + amount;
    if (day !== today && day !== selected) continue;
    const entry = projectLog(ctx, row, day, amount);
    if (day === today) {
      todayLogs.push(entry);
      // Demo rows have no reminder anchor. Displaying a sample day cannot
      // trigger notifications or manufacture overdue reminders on first open.
      if (entry.order <= clock && (!ctx.env?.isPreview || row.loggedAtMs)) {
        latestTodayMs = Math.max(latestTodayMs, entry.order);
      }
    }
    if (day === selected) historyLogs.push(entry);
  }
  todayLogs.sort((a, b) => b.order - a.order);
  historyLogs.sort((a, b) => b.order - a.order);
  return { dayTotals, todayLogs, historyLogs, latestTodayMs };
}

function projectStats(ctx, totals, today, target, reached) {
  const c = ctx.computed;
  const days = Array.from({ length: 28 }, (_, i) => shiftIsoDate(today, -i));
  const amounts = days.map(day => totals[day] || 0);
  const avg = start => Math.round(amounts.slice(start, start + 7).reduce((a, b) => a + b, 0) / 7);
  const met = value => value >= target;
  const avgNow = avg(0);
  const avgPrevious = avg(7);
  const delta = avgNow - avgPrevious;
  c.trend7Days = [];
  for (let i = 6; i >= 0; i--) {
    const iso = days[i];
    c.trend7Days.push({
      label: `${Number(iso.slice(5, 7))}/${Number(iso.slice(8))}`,
      value: amounts[i], previous: amounts[i + 7]
    });
  }
  c.avg7Text = ctx.t('avg7SummaryFmt', 'Avg {0} ml/d · {1}/7 days met', avgNow, amounts.slice(0, 7).filter(met).length);
  c.changeLabel = avgPrevious ? `${delta > 0 ? '+' : ''}${delta} ml` : '—';
  c.changeTooltip = avgPrevious ? ctx.t('comparison', 'Daily average vs previous 7 days ({0} ml)', avgPrevious) : ctx.t('noComparison');
  const metDays = amounts.filter(met).length;
  c.heatSummaryText = ctx.t('heatSummaryFmt', '{0}/28 days met', metDays);
  c.heatGoalFraction = `${metDays}/28`;
  let streak = 0;
  const from = reached ? 0 : 1;
  while (streak < 400 && met(totals[shiftIsoDate(today, -(from + streak))] || 0)) streak++;
  c.streakLabel = ctx.t('streak', '{0}-day streak', streak);
  return streak;
}

function projectReminder(ctx, clock, latest, remaining, allowNotify) {
  const s = ctx.state;
  const c = ctx.computed;
  const interval = Math.max(0, parseIntSafe(ctx.settings?.reminderMinutes, 60)) * MINUTE;
  const hour = new Date(clock).getHours();
  const anchor = latest || Number(s.dayStartedAtMs) || clock;
  const scheduled = Math.max(anchor + interval, Number(s.snoozeUntilMs) || 0);
  const quiet = hour < 8 || hour >= 23;
  const active = interval > 0 && remaining > 0 && clock >= scheduled && !quiet;
  c.reminderActive = String(active);
  c.canSnooze = String(active);
  c.reminderLabel = '';
  if (!remaining) return;
  if (!interval) c.reminderLabel = ctx.t('reminderOff');
  else if (quiet || new Date(scheduled).getHours() >= 23 || localDay(new Date(scheduled)) !== resolveTodayIso(ctx)) {
    c.reminderLabel = ctx.t('quietHours');
  } else c.reminderLabel = ctx.t('nextReminder', 'Next reminder {0}', localTime(scheduled));

  if (!active || !allowNotify || ctx.env?.isPreview) return;
  if (clock - parseIntSafe(s.lastReminderAt, 0) >= interval) {
    s.lastReminderAt = String(clock);
    ctx.ui.notify(ctx.t('remindNotifyTitle', 'Hydration Reminder'),
      ctx.t('remindNotifyBodyFmt', '{0} ml left to reach your daily goal.', remaining));
  }
}

function recomputeAll(ctx, allowNotify = false) {
  const s = ctx.state;
  const c = ctx.computed;
  const today = resolveTodayIso(ctx);
  const clock = now(ctx);
  const target = goal(ctx);
  ensurePreviewDemoSeed(ctx, today);
  if (s.lastDate !== today) {
    if (!s.historyDate || s.historyDate === s.lastDate) s.historyDate = today;
    s.lastDate = today;
    s.dayStartedAtMs = clock;
    s.lastReminderAt = '';
    s.snoozeUntilMs = 0;
  }
  if (!validDay(s.historyDate) || s.historyDate > today) s.historyDate = today;
  if (s.removedLog?.id && clock >= Number(s.restoreUntilMs)) clearRestore(ctx);
  const logs = ctx.collections.get('logs');
  const { dayTotals, todayLogs, historyLogs, latestTodayMs } = collect(ctx, logs, today, s.historyDate, clock);
  const todayMl = dayTotals[today] || 0;
  const cups = todayLogs.length;
  const remaining = Math.max(target - todayMl, 0);
  const reached = todayMl >= target;
  const selectedMl = dayTotals[s.historyDate] || 0;
  s.todayMl = todayMl;
  c.goalMl = String(target);
  c.todayMlDisplay = String(todayMl);
  c.rtlVolume = String(/^ar(?:-|$)/i.test(ctx.env?.locale || ''));
  c.todayCups = cups;
  c.pctClamped = progress(todayMl, target);
  c.percentText = c.pctClamped + '%';
  c.todayLogs = todayLogs.slice(0, 2);
  c.logsLabel = `${ctx.t('logsTitle')} · ${cups}`;
  c.historyLogs = historyLogs;
  c.isPastDay = String(s.historyDate !== today);
  c.historySummary = ctx.t('historyTotal', '{0} ml · {1} cups', selectedMl, historyLogs.length);
  c.historyPercent = progress(selectedMl, target);
  c.historyTone = selectedMl >= target ? 'emerald' : 'cyan';
  c.canRestore = String(Boolean(s.removedLog?.id));
  c.undoTooltip = s.removedLog?.id ? `${ctx.t('restore')} · ${s.removedLog.amountMl} ml` : ctx.t('tipUndo');
  const streak = projectStats(ctx, dayTotals, today, target, reached);
  projectReminder(ctx, clock, latestTodayMs, remaining, allowNotify);
  c.heroTone = reached ? 'success' : 'cyan';
  c.waterShapes = waterLevel(c.pctClamped, c.reminderActive === 'true');
  c.statusColor = reached ? 'emerald' : 'secondary';
  if (reached) {
    c.statusLine = streak > 1 ? ctx.t('statusGoalStreakFmt', 'Goal reached · {0}-day streak', streak)
      : ctx.t('statusGoalDoneFmt', 'Daily goal reached · {0} cups', cups);
  } else if (!cups) c.statusLine = ctx.t('statusEmptyHint');
  else c.statusLine = ctx.t('statusProgressFmt', '{0} cups · {1} ml to go', cups, remaining);
  for (const [id, name] of [['smallWater', 'water'], ['largeBottle', 'bottle'], ['teaCup', 'tea'], ['coffeeMug', 'coffee']]) {
    const cup = cupDefaults[id];
    c[name + 'Ml'] = String(cupAmount(ctx, cup));
    const label = id === 'largeBottle' ? ctx.t('vesselBottleTitle') : resolveDrinkLabel(ctx, cup.kind);
    c[name + 'Tip'] = `${label} · +${c[name + 'Ml']} ml`;
  }
  c.capsuleSummary = reached ? ctx.t('capDoneFmt', 'Goal reached · {0} cups', cups)
    : ctx.t('capSummaryFmt', '{0} cups · {1} ml left', cups, remaining);
}

export function onInit(ctx) {
  recomputeAll(ctx);
}

export function onTick(ctx) {
  recomputeAll(ctx, true);
}

export function onSettingsChange(ctx) {
  recomputeAll(ctx);
}

export function snoozeReminder(ctx) {
  ctx.state.snoozeUntilMs = now(ctx) + 15 * MINUTE;
  ctx.state.lastReminderAt = '';
  recomputeAll(ctx);
}

export function showTodayLogs(ctx) {
  ctx.state.activeTab = 'history';
  ctx.state.historyDate = resolveTodayIso(ctx);
  recomputeAll(ctx);
}

export function shiftHistoryDay(ctx) {
  const by = Number(ctx.args?.by);
  if (by !== 1 && by !== -1) return;
  const day = ctx.state.historyDate;
  ctx.state.historyDate = shiftIsoDate(validDay(day) ? day : resolveTodayIso(ctx), by);
  recomputeAll(ctx);
}

export function pickHistoryDate(ctx) {
  const day = ctx.state.historyDate;
  if (!validDay(day) || day > resolveTodayIso(ctx)) ctx.ui.toast(ctx.t('pastTimeOnly'), 'info');
  recomputeAll(ctx);
}

export function prepareCustom(ctx) {
  const s = ctx.state;
  if (s.editingId) {
    s.customNote = '';
    s.customMl = 300;
    s.drinkKind = 'water';
  }
  s.editingId = '';
  s.entryDay = ctx.args?.scope === 'history' && validDay(s.historyDate) ? s.historyDate : resolveTodayIso(ctx);
  s.customTime = localTime(now(ctx));
}

export function editDrink(ctx) {
  const row = ctx.collections.get('logs').find(r => r.id === ctx.args?.id);
  if (!row) return;
  const s = ctx.state;
  s.editingId = row.id;
  s.entryDay = resolveRecordDay(row);
  s.customTime = validTime(row.loggedTime) ? row.loggedTime : localTime(Number(row.loggedAtMs) || now(ctx));
  s.customMl = clamp(parseIntSafe(row.amountMl, 300), 50, 2000);
  s.drinkKind = resolveRecordKind(row);
  s.customNote = String(row.note || '');
}

function addDrinkRecord(ctx, row) {
  const s = ctx.state;
  const today = resolveTodayIso(ctx);
  const before = s.lastDate === today ? Number(s.todayMl) : 0;
  if (row.day === today) s.snoozeUntilMs = 0;
  ctx.collections.prepend('logs', row);
  clearRestore(ctx);
  recomputeAll(ctx);
  const reached = row.day === today && before < goal(ctx) && s.todayMl >= goal(ctx);
  if (readBool(ctx.settings?.soundCue, true)) ctx.dispatch({ type: 'audio.cue', value: reached ? 'complete' : 'pop' });
  if (reached) ctx.ui.toast(ctx.t('toastGoalReached'), 'success');
  else ctx.ui.toast(ctx.t('toastLoggedFmt', 'Logged {0} +{1} ml', resolveDrinkLabel(ctx, row.kind), row.amountMl), 'info');
}

export function logPresetVessel(ctx) {
  const key = ctx.args?.vessel;
  const cup = Object.prototype.hasOwnProperty.call(cupDefaults, key) ? cupDefaults[key] : cupDefaults.smallWater;
  const clock = now(ctx);
  addDrinkRecord(ctx, {
    day: resolveTodayIso(ctx), loggedAtMs: String(clock), loggedTime: localTime(clock),
    amountMl: String(cupAmount(ctx, cup)), kind: cup.kind,
    note: key === 'largeBottle' ? ctx.t('vesselBottleTitle', 'Large cup') : ''
  });
}

export function logCustomCup(ctx) {
  const s = ctx.state;
  const day = s.entryDay || resolveTodayIso(ctx);
  const time = s.customTime || localTime(now(ctx));
  const instant = validDay(day) && validTime(time) ? localInstant(day, time) : NaN;
  if (!Number.isFinite(instant) || instant > now(ctx)) {
    ctx.ui.toast(ctx.t('pastTimeOnly'), 'warning');
    return;
  }
  const row = {
    day, loggedTime: time, loggedAtMs: String(instant),
    amountMl: String(clamp(parseIntSafe(s.customMl, 300), 50, 2000)),
    kind: resolveRecordKind({ kind: s.drinkKind }),
    note: String(s.customNote || '').trim().slice(0, 32)
  };
  if (s.editingId) {
    const original = ctx.collections.get('logs').find(r => r.id === s.editingId);
    if (!original || resolveRecordDay(original) !== day) {
      ctx.ui.toast(ctx.t('entryChanged'), 'warning');
      return;
    }
    if (time === original.loggedTime && original.loggedAtMs) row.loggedAtMs = original.loggedAtMs;
    ctx.collections.update('logs', s.editingId, row);
    recomputeAll(ctx);
    ctx.ui.toast(ctx.t('saved'), 'success');
  } else addDrinkRecord(ctx, row);
  s.editingId = s.customNote = s.entryDay = s.customTime = '';
  ctx.dispatch({ type: 'popover.close', popoverId: 'customPourPopover' });
}

function clearRestore(ctx) {
  ctx.state.removedLog = {};
  ctx.state.restoreUntilMs = 0;
}

function removeDrink(ctx, row, undo) {
  if (!row?.id || !ctx.collections.remove('logs', row.id)) return;
  ctx.state.removedLog = row;
  ctx.state.restoreUntilMs = now(ctx) + 5 * MINUTE;
  recomputeAll(ctx);
  ctx.ui.toast(ctx.t(undo ? 'toastUndone' : 'deleted'), 'info');
}

export function undoLastToday(ctx) {
  // The last render can still show the restore icon just after the deadline.
  // An expired restore must never remove another drink.
  if (ctx.state.removedLog?.id) {
    restoreDrink(ctx);
    return;
  }
  const today = resolveTodayIso(ctx);
  // New entries are prepended. A backfill or a preview row can have a
  // different drinking time from its entry order. Only the display is sorted.
  const lastEntry = ctx.collections.get('logs').find(row =>
    row.id && resolveRecordDay(row) === today && parseIntSafe(row.amountMl, 0) > 0);
  removeDrink(ctx, lastEntry, true);
}

export function deleteLog(ctx) {
  const row = ctx.collections.get('logs').find(r => r.id === ctx.args?.id);
  removeDrink(ctx, row, false);
}

export function restoreDrink(ctx) {
  const s = ctx.state;
  const row = s.removedLog;
  if (!row?.id) return;
  if (now(ctx) < Number(s.restoreUntilMs) && !ctx.collections.get('logs').some(r => r.id === row.id)) {
    ctx.collections.prepend('logs', row);
    if (s.activeTab === 'history') s.historyDate = resolveRecordDay(row);
    ctx.ui.toast(ctx.t('restored'), 'success');
  }
  clearRestore(ctx);
  recomputeAll(ctx);
}
