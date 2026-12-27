function t(ctx, key, fallback, ...values) {
  const text = ctx.t(key, fallback) || fallback;
  return String(text).replace(/\{(\d+)\}/g, (placeholder, i) =>
    values[i] == null ? placeholder : String(values[i]));
}

function clampInt(val, fallback, min, max) {
  const n = parseInt(String(val == null ? '' : val), 10);
  return isNaN(n) ? fallback : Math.max(min, Math.min(max, n));
}

function flag(value) {
  return value === true || value === 1 || value === '1' || value === 'true';
}

function rows(ctx, name) {
  const list = ctx.collections && ctx.collections.get(name);
  return Array.isArray(list) ? list : [];
}

function getCleanPendingTodos(ctx) {
  const out = [];
  for (const item of rows(ctx, 'todos')) {
    if (!item || flag(item.done) || flag(item.completed) || flag(item.isCompleted)) continue;
    const title = String(item.title || '').trim();
    const id = String(item.id || '').trim();
    if (!id || !title || title === '开始管理第一项任务' || title === 'Start managing your first task') continue;
    out.push({ id, title, dueText: String(item.dueText || '').trim() });
  }
  return out;
}

function projectTask(ctx, inFocus) {
  const state = ctx.state;
  const pending = getCleanPendingTodos(ctx);
  const customTask = String(state.currentTask || '').trim();
  const linkedId = String(state.linkedTodoId || '').trim();
  // A pending list refresh may remove or reorder a row. Never silently retarget
  // the timer or the checkbox to another task once a session has a subject.
  const previous = String(state['pomo.linkedTaskTitle'] || '').trim();
  const linked = customTask || flag(state.taskCleared) ? null
    : linkedId ? pending.find(item => item.id === linkedId)
    : inFocus ? pending.find(item => item.title === previous) : pending[0];
  if (linked && !linkedId && inFocus) state.linkedTodoId = linked.id;
  const title = customTask || (linked && linked.title) ||
    (linkedId || (inFocus && !flag(state.taskCleared)) ? previous : '');
  if (title || !inFocus) {
    if (String(state['pomo.linkedTaskTitle'] || '') !== title) {
      state['pomo.linkedTaskTitle'] = title;
    }
  }
  ctx.computed.pickableTodos = pending;
  ctx.computed.hasCustomTask = customTask ? 'true' : 'false';
  ctx.computed.hasLinkedTodo = linked ? 'true' : 'false';
  ctx.computed.hasActiveTask = title ? 'true' : 'false';
  ctx.computed.effectiveTodoId = linked ? linked.id : '';
  ctx.computed.activeTaskLabel = title || t(ctx, 'emptyTaskPrompt', 'Link or enter a task');
  ctx.computed.taskHeading = (linkedId || title) && !linked && !customTask
    ? t(ctx, 'unavailableTask', 'Task unavailable')
    : t(ctx, 'modTask', 'Current task');
}

function projectReport(ctx, today, todayMinutes) {
  const week = [];
  const recent = [];
  const totals = Object.create(null);
  for (const row of rows(ctx, 'sessions')) {
    if (!row || !row.date) continue;
    const minutes = clampInt(row.duration, 0, 0, 180);
    totals[row.date] = (totals[row.date] || 0) + minutes;
    const title = String(row.task || '').trim();
    if (title && title !== ctx.computed.activeTaskLabel && recent.length < 3 &&
        !recent.some(item => item.title === title)) {
      recent.push({ id: row.id, title });
    }
  }
  // Dates stored by DeskBox are local calendar dates. UTC arithmetic on the
  // date fields keeps the seven labels stable across DST and month boundaries.
  const anchor = Date.parse(today + 'T00:00:00Z');
  let total = 0;
  if (Number.isFinite(anchor)) {
    for (let offset = 6; offset >= 0; offset--) {
      const key = new Date(anchor - offset * 86400000).toISOString().slice(0, 10);
      const minutes = offset === 0 ? todayMinutes : totals[key] || 0;
      week.push({ id: key, label: key.slice(-2), value: minutes });
      total += minutes;
    }
  }
  ctx.computed.recentTasks = recent;
  ctx.computed.hasRecentTasks = recent.length ? 'true' : 'false';
  ctx.computed.weekDays = week;
  ctx.computed.weekMinutes = total;
}

function project(ctx) {
  const { state, settings, computed } = ctx;
  const phase = state['pomo.phase'] || 'focus';
  const focus = phase === 'focus';
  const running = flag(state['pomo.running']);
  const remaining = Number(state['pomo.remainingSec']);
  const inFocus = focus && (running || (remaining > 0 && remaining < Number(state['pomo.totalSec'])));
  const cycle = clampInt(state['pomo.cycle'], 1, 1, 4);
  const breaks = String(settings.breakPreset || '5,15').split(',');
  const shortBreak = clampInt(breaks[0], 5, 1, 60);
  const longBreak = clampInt(breaks[1], 15, 1, 90);

  computed.phaseTone = focus ? 'coral' : 'emerald';
  computed.roundHintText = t(ctx, 'roundBadgeFmt', 'Round {0}/4', cycle);
  computed.timerSubtitle = focus
    ? t(ctx, 'focusSubFmt', '{0} min break afterwards', cycle === 4 ? longBreak : shortBreak)
    : phase === 'longBreak'
      ? t(ctx, 'longBreakRelaxHint', 'Stretch and recharge')
      : t(ctx, 'breakRelaxHint', 'Rest your eyes and stretch');

  const sound = settings.focusSoundscape;
  computed.soundChipLabel = sound === 'rain' ? t(ctx, 'soundShortRain', 'Rain')
    : sound === 'pink' ? t(ctx, 'soundShortPink', 'Pink')
    : sound === 'brown' ? t(ctx, 'soundShortBrown', 'Brown') : t(ctx, 'soundShortOff', 'Muted');

  const sedInterval = clampInt(settings.sedentaryIntervalMin, 50, 20, 180);
  const idleReset = clampInt(settings.idleAutoResetMin, 5, 0, 60);
  computed.sedRuleText = idleReset
    ? t(ctx, 'sedRuleFmt', 'Remind every {0}m · reset after {1}m away', sedInterval, idleReset)
    : t(ctx, 'sedRuleNoIdleFmt', 'Remind every {0}m', sedInterval);
  computed.eyeCareHint = t(ctx, 'eyeCareHintFmt', '{0}m break alert', sedInterval);
  computed.showHealthPreview = /(?:^|,)health:1(?:,|$)/.test(settings.modules || '') ? 'false' : 'true';

  const today = ctx.env.isoDate || ctx.env.date;
  const fresh = !state['pomo.todayDate'] || state['pomo.todayDate'] === today;
  const todayCompleted = fresh ? clampInt(state['pomo.todayCompleted'], 0, 0, 1440) : 0;
  const todayMinutes = fresh ? clampInt(state['pomo.todayMinutes'], 0, 0, 1440) : 0;
  const dailyGoal = clampInt(settings.dailyGoal, 6, 1, 30);
  const goalReached = todayCompleted >= dailyGoal;
  computed.dailyGoalSummary = t(ctx, 'dailyGoalSummaryFmt', '{0} min today · {1}/{2} rounds',
    todayMinutes, todayCompleted, dailyGoal);
  computed.goalReached = goalReached ? 'true' : 'false';
  computed.dailyGoalPct = Math.min(100, todayCompleted * 100 / dailyGoal);
  computed.goalSegments = Array.from({ length: dailyGoal }, (_, i) => ({
    id: 'round-' + (i + 1),
    tone: i < todayCompleted ? 'emerald' : 'idle',
    tooltip: (i + 1) + '/' + dailyGoal
  }));
  // The remaining time of a live round is read directly from the host by the
  // manifest. Do not run a JavaScript timer or project stale remainingSec here.
  const focusMin = clampInt(settings.focusMinutes, 25, 5, 180);
  const roundsLeft = Math.max(0, dailyGoal - todayCompleted);
  computed.futureFocusMinutes = Math.max(0, roundsLeft - (focus ? 1 : 0)) * focusMin;
  projectTask(ctx, inFocus);
  projectReport(ctx, today, todayMinutes);
}

export function onInit(ctx) {
  project(ctx);
}

export function onSourceData(ctx) {
  project(ctx);
}

export function onSettingsChange(ctx) {
  project(ctx);
}

export function refreshView(ctx) {
  project(ctx);
}

export function stepFocusDuration(ctx) {
  const choices = [15, 25, 35, 45, 60];
  const current = clampInt(ctx.settings.focusMinutes, 25, 5, 180);
  const next = Number(ctx.args && ctx.args.dir) < 0
    ? choices.slice().reverse().find(n => n < current)
    : choices.find(n => n > current);
  if (next == null) return;
  ctx.dispatch([
    { type: 'settings.set', key: 'focusMinutes', value: String(next) },
    { type: 'script.run', fn: 'refreshView' }
  ]);
}

function setTask(ctx, title, id) {
  ctx.state.currentTask = id ? '' : title;
  ctx.state.linkedTodoId = id;
  ctx.state.taskCleared = !title;
  ctx.state.taskDraft = '';
  ctx.state['pomo.linkedTaskTitle'] = title;
  project(ctx);
}

export function commitTask(ctx) {
  const title = String(ctx.state.taskDraft || '').trim();
  if (!title) return;
  setTask(ctx, title, '');
}

export function clearCustomTask(ctx) {
  setTask(ctx, '', '');
}

export function pickTodoTask(ctx) {
  const id = String((ctx.args && ctx.args.id) || '').trim();
  const picked = getCleanPendingTodos(ctx).find(item => item.id === id);
  if (picked) setTask(ctx, picked.title, picked.id);
  else project(ctx);
}

export function reuseSessionTask(ctx) {
  const title = String((ctx.args && ctx.args.title) || '').trim();
  if (title) setTask(ctx, title, '');
}

export function completeActiveTask(ctx) {
  const custom = String(ctx.state.currentTask || '').trim();
  if (custom) {
    taskCompleted(ctx);
    return;
  }
  const id = String((ctx.args && ctx.args.id) || '').trim();
  if (!id || (ctx.state.linkedTodoId && ctx.state.linkedTodoId !== id) ||
      !getCleanPendingTodos(ctx).some(item => item.id === id)) {
    project(ctx);
    return;
  }
  // Notify and detach only after the host confirms the write succeeded.
  ctx.dispatch([{ type: 'todo.toggle', targetId: id, then: [{ type: 'script.run', fn: 'taskCompleted' }] }]);
}

export function taskCompleted(ctx) {
  ctx.state.currentTask = '';
  ctx.state.linkedTodoId = '';
  ctx.state.taskCleared = true;
  ctx.state.taskDraft = '';
  // Keep the original subject for the running session's history record.
  project(ctx);
  ctx.ui.toast(t(ctx, 'taskCompletedToast', 'Completed focus task'), 'success');
}
