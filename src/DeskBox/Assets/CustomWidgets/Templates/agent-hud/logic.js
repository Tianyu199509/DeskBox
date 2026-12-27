// DeskBox Agent HUD 2.0. Keep exported operations and legacy telemetry aliases.
const demoProgress = [0, 25, 60, 88, 100];
const demoStatus = ['', 'simStatusRun', 'simStatusBuild', 'simStatusTest', 'simStatusDone'];
const demoTask = ['', 'simTask1', 'simTask2', 'simTask3', 'simTask4'];
const demoStep = ['', 'stepLabel1', 'stepLabel2', 'stepLabel3', 'stepLabel4'];
const demoBadge = ['', 'stepBadge1', 'stepBadge2', 'stepBadge3', 'stepBadge4'];
const demoEvent = ['', 'simEvt1', 'simEvt2', 'simEvt3', 'simEvt4'];
const flag = value => value === true || value === 'true' || value === 1 || value === '1';
const text = value => String(value ?? '').trim();
const short = (value, limit) => {
  const compact = text(value).replace(/\s+/g, ' ');
  if (compact.length <= limit) return compact;
  return compact.slice(0, limit - 1).replace(/[\ud800-\udbff]$/, '') + '…';
};

function progressOf(value) {
  const n = Number(text(value).replace(/%$/, ''));
  return Number.isFinite(n) ? Math.min(100, Math.max(0, Math.round(n))) : 0;
}

function timeLabel(raw) {
  const value = text(raw);
  if (/^\d\d?:\d\d(?::\d\d)?$/.test(value)) return value.slice(0, 5);
  const stamp = absoluteTime(raw);
  if (!stamp) return '';
  const d = new Date(stamp);
  return String(d.getHours()).padStart(2, '0') + ':' + String(d.getMinutes()).padStart(2, '0');
}

function absoluteTime(raw) {
  const value = text(raw);
  if (/^\d{13}$/.test(value)) return Number(value);
  if (/^\d{10}$/.test(value)) return Number(value) * 1000;
  if (!/^\d{4}-\d{2}-\d{2}[T ]/.test(value)) return 0;
  return Date.parse(value.replace(/(\.\d{3})\d+/, '$1')) || 0;
}

function quotePowerShell(value) {
  return "'" + String(value).replace(/'/g, "''") + "'";
}

function bridgeHints(ctx) {
  const c = ctx.computed;
  const id = ctx.env.isPreview ? 'agent-hud' : text(ctx.env.widgetId) || 'agent-hud';
  const exe = text(ctx.env.cliPath) || 'DeskBox.exe';
  const command = '& ' + quotePowerShell(exe) + ' widget push --id ' + quotePowerShell(id);
  const event = 'events:tag=PING;tone=cyan;text=' + ctx.t('pingText');
  c.widgetId = id;
  c.bridgeTypes = 'MCP · CLI';
  c.widgetIdChip = 'ID · ' + id;
  c.cliQuickCmd = command + ' --prepend ' + quotePowerShell(event);
  c.copyPromptText = [
    ctx.t('copyPromptText'),
    'deskbox_push_widget_data · widgetId=' + JSON.stringify(id),
    'state: agentName, taskTitle, statusText, stepLabel, progress (0–100), isBusy (true/false), level (info/warning/error/ok), updatedAt (ISO 8601)',
    'collection="events", mode="prepend", items=[{tag, tone, text, timeText}]',
    'PowerShell · ' + ctx.t('cliSnippetLabel') + '\n' + c.cliQuickCmd
  ].join('\n');
}

function classify(level, tone, tag) {
  const normalized = [level, tone, tag].map(v => text(v).toLowerCase());
  if (normalized.some(v => ['error', 'err', 'danger', 'failed', 'fail', 'fatal', 'blocked'].includes(v))) return 'error';
  if (normalized.some(v => ['warning', 'warn', 'amber', 'attention'].includes(v))) return 'warning';
  if (normalized.some(v => ['success', 'done', 'ok', 'passed', 'completed', 'complete'].includes(v))) return 'success';
  return 'info';
}

function eventRow(ctx, item, sample = false) {
  const stage = Number(item.demoStep);
  const rawTag = text(item.tag || item.badge || item.level || item.status) || 'INFO';
  const tag = sample ? ctx.t(demoBadge[stage]) : rawTag;
  const kind = classify(item.level, item.tone, rawTag);
  const issue = kind === 'error' || kind === 'warning';
  const rawTone = text(item.tone).toLowerCase();
  const tone = issue ? (kind === 'error' ? 'danger' : 'warning') :
    kind === 'success' ? 'emerald' :
    ['emerald', 'violet', 'cyan', 'accent', 'subtle'].includes(rawTone) ? rawTone : 'subtle';
  const key = issue || kind === 'success' || sample || ['emerald', 'violet'].includes(tone) ||
    ['PLAN', 'BUILD', 'TEST', 'DEPLOY', 'START', 'STEP', 'REVIEW', 'CHECKPOINT'].includes(rawTag.toUpperCase());
  return {
    id: text(item.id),
    badgeText: tag,
    badgeTone: tone,
    bodyText: sample ? ctx.t(demoEvent[stage]) : text(item.text || item.title || item.message || item.detail) || tag,
    timeDisplay: timeLabel(item.timeText || item.time || item.timestamp || item.createdAt),
    isKey: key ? 'true' : 'false',
    issue
  };
}

function stageNumber(value) {
  const n = Number(value);
  return Number.isInteger(n) && n >= 1 && n <= 4 ? n : 0;
}

// v1 wrote a very distinctive { demoStep, tone: 'emerald', timeText } record.
// Exclude only that exact shape from the timeline, retaining every stored row.
// A real event carrying a demoStep field plus any payload is still a real event.
const legacyKeys = new Set(['demoStep', 'tone', 'timeText', 'id', 'createdAt', 'createdAtUtcTicks']);
function legacySample(item) {
  return stageNumber(item.demoStep) > 0 && item.tone === 'emerald' && /^\d{2}:\d{2}$/.test(item.timeText || '') &&
    Object.keys(item).every(key => legacyKeys.has(key));
}

function readTelemetry(ctx) {
  const s = ctx.state;
  const all = ctx.collections.get('events');
  const events = all.filter(row => !legacySample(row));
  const old = stageNumber(s.demoStage);
  // Ignore a persisted v1 walk-through only when its matching row, time, stage,
  // progress, level and busy flag agree. Never erase fields on a real push.
  const legacy = old && !text(s.taskTitle || s.currentTask || s.statusText || s.status || s.stepLabel) &&
    progressOf(s.progress) === demoProgress[old] && flag(s.isBusy) === (old !== 4) &&
    s.level === (old === 4 ? 'ok' : 'info') &&
    all.some(row => legacySample(row) && stageNumber(row.demoStep) === old && row.timeText === s.updatedAt);
  if (legacy) {
    // Clear only the matched synthetic header during the v1 → v2 migration.
    // Otherwise a later task-title-only update would inherit simulated progress.
    s.demoStage = '0';
    s.progress = '0';
    s.isBusy = 'false';
    s.updatedAt = '';
    s.level = '';
    if (s.agentName === 'Claude Code' && !events.length && (!ctx.settings.defaultAgentName || ctx.settings.defaultAgentName === 'Agent Bridge')) {
      s.agentName = 'Agent Bridge';
    }
  }
  const active = Boolean(text(s.taskTitle || s.currentTask || s.statusText || s.status || s.stepLabel) ||
    events.length || progressOf(s.progress) || flag(s.isBusy) || text(s.updatedAt) || text(s.level));
  return { events, active };
}

// Only observed changes and dated records can tell us how old an update is.
// A restored HH:mm label alone cannot establish an active connection.
function refreshAge(ctx) {
  const c = ctx.computed;
  const stamp = Number(c.receivedAt);
  const age = Math.max(0, Math.floor((ctx.env.nowMs - stamp) / 60000));
  const stale = c.busy && !c.demo && stamp > 0 && age >= 5;
  c.stale = stale;
  c.eyebrow = stale ? ctx.t('stale', { n: String(age) }) : c.originLabel;
  c.headerTip = c.agentTitle + ' · ' + c.eyebrow;
  if (c.demo && Number(ctx.env.windowWidth || 348) < 330) c.eyebrow = ctx.t(demoBadge[c.previewStage]);
  c.capsuleWarning = stale || c.alert;
}

function recompute(ctx, observe = false) {
  const s = ctx.state;
  const c = ctx.computed;
  const live = readTelemetry(ctx);
  if (live.active) {
    if (c.previewStage) {
      if (c.eventId) ctx.dispatch({ type: 'popover.close', popoverId: 'eventPopover' });
      c.eventText = c.eventTag = c.eventId = c.eventTime = '';
      c.confirmKind = '';
    }
    c.previewStage = 0;
    c.walkthrough = [];
  }
  const stage = stageNumber(c.previewStage);
  c.previewStage = stage;
  const sample = stage > 0;
  const events = sample ? c.walkthrough : live.events;
  const busy = sample ? stage !== 4 : flag(s.isBusy);
  const progress = sample ? demoProgress[stage] : progressOf(s.progress);
  const task = text(s.taskTitle || s.currentTask);
  const status = text(s.statusText || s.status);
  const step = text(s.stepLabel);
  const hasData = sample || live.active;
  const signature = JSON.stringify([s.agentName, task, status, step, s.level, progress, busy, s.updatedAt,
    events.length, events[0]?.id, events[0]?.time, events[0]?.timeText, short(events[0]?.text || events[0]?.title, 128)]);
  const changed = !!c.observed && c.observed !== signature;
  if (observe && changed && live.active) {
    c.receivedAt = ctx.env.nowMs;
    c.confirmKind = '';
  } else if (!c.observed || !hasData || sample) {
    c.receivedAt = hasData && !sample ? (absoluteTime(s.updatedAt) || absoluteTime(events[0]?.createdAt)) : 0;
  }
  c.observed = signature;
  const latest = timeLabel(s.updatedAt) || timeLabel(c.receivedAt) ||
    timeLabel(events[0]?.timeText || events[0]?.time || events[0]?.createdAt);
  const heroKind = classify(s.level, '', status);
  const error = heroKind === 'error';
  const warning = heroKind === 'warning';
  const complete = !busy && (heroKind === 'success' || progress === 100);
  c.ready = hasData;
  c.demo = sample;
  c.busy = busy;
  c.alert = warning || error;
  c.normalizedProgress = String(progress);
  c.percent = String(progress) + '%';
  c.hasProgress = hasData && (progress > 0 || busy);
  const defaultAgent = text(ctx.settings.defaultAgentName) || 'Agent Bridge';
  const agent = text(s.agentName);
  c.agentTitle = sample ? ctx.t('demoTitle') : agent && agent !== 'Agent Bridge' ? agent : defaultAgent;
  c.heroTask = task || (sample ? ctx.t(demoTask[stage]) : hasData ? short(events[0]?.text || events[0]?.title || status || step || ctx.t('received'), 120) : ctx.t('defaultTask'));
  c.heroTaskColor = hasData ? 'default' : 'secondary';
  c.heroTone = error ? 'danger' : warning ? 'warning' : complete ? 'emerald' : busy ? 'accent' : 'subtle';
  c.statusIcon = error || warning ? 'warning' : complete ? 'check' : busy ? 'sparkles' : 'clock';
  c.barTone = error ? 'danger' : warning ? 'warning' : complete ? 'emerald' : 'accent';
  c.heroStatus = sample ? ctx.t(demoStatus[stage]) : status || ctx.t(error ? 'failed' : warning ? 'warning' :
    complete ? 'simStatusDone' : busy ? 'running' : hasData ? 'received' : 'defaultStatus');
  c.stepLabel = sample ? ctx.t(demoStep[stage]) : step;
  c.originLabel = sample ? ctx.t('demoHint') : !hasData ? ctx.t('bridgeReadyHint') :
    latest ? ctx.t('updated', { time: latest }) : ctx.t('received');
  c.capsuleTitle = c.agentTitle + ' · ' + c.heroStatus;
  c.capsuleBadge = c.hasProgress ? c.percent : events.length ? String(events.length) : '';
  c.canReset = hasData && !sample && !busy;
  c.confirmKind = c.confirmKind || '';
  c.confirmText = ctx.t(c.confirmKind === 'finish' ? 'confirmFinish' : 'confirmReset');
  c.hasUndo = !!c.deleted;
  c.demoAction = ctx.t(stage >= 4 ? 'exitDemo' : sample ? 'nextStep' : 'demoLabel');
  c.eventText = c.eventText || '';
  c.eventTag = c.eventTag || '';
  c.eventTime = c.eventTime || '';
  c.eventTone = c.eventTone || 'subtle';
  c.eventId = c.eventId || '';

  const filter = text(s.eventFilter);
  const query = flag(s.searching) ? text(s.query).toLowerCase() : '';
  const projected = [];
  let issueCount = 0;
  for (const item of events) {
    const row = eventRow(ctx, item, sample);
    if (row.issue) issueCount++;
    if (filter === 'key' && row.isKey !== 'true') continue;
    if (filter === 'issues' && !row.issue) continue;
    if (query && ![row.bodyText, row.badgeText, row.timeDisplay].some(v => v.toLowerCase().includes(query))) continue;
    row.bodyText = short(row.bodyText, 140);
    row.badgeText = short(row.badgeText, 14);
    projected.push(row);
  }
  c.hasEvents = events.length > 0;
  c.displayEvents = projected;
  c.countText = projected.length === events.length ? String(events.length) : projected.length + '/' + events.length;
  c.alertCount = issueCount;
  c.issueFilter = ctx.t('filterIssues') + (issueCount ? ' ' + issueCount : '');
  c.emptyTitle = ctx.t(events.length ? 'noMatches' : 'emptyTitle');
  c.summary = [c.agentTitle, c.heroStatus, c.heroTask, c.hasProgress ? c.percent : '', c.stepLabel, c.originLabel]
    .filter(Boolean).join(' · ');
  bridgeHints(ctx);
  refreshAge(ctx);
}

export function onInit(ctx) {
  recompute(ctx, true);
}

export function onTick(ctx) {
  if (ctx.computed.ready) refreshAge(ctx);
}

export function onSettingsChange(ctx) {
  recompute(ctx);
}

export function refreshView(ctx) {
  recompute(ctx);
}

export function toggleSearch(ctx) {
  ctx.state.searching = !flag(ctx.state.searching);
  ctx.state.query = '';
  recompute(ctx);
}

export function openEvent(ctx) {
  const sample = ctx.computed.demo;
  const entry = (sample ? ctx.computed.walkthrough : ctx.collections.get('events')).find(item => item.id === ctx.args.id);
  if (!entry) return;
  const row = eventRow(ctx, entry, sample);
  Object.assign(ctx.computed, {
    eventId: row.id, eventText: row.bodyText, eventTag: row.badgeText,
    eventTime: row.timeDisplay, eventTone: row.badgeTone
  });
  ctx.dispatch({ type: 'popover.open', popoverId: 'eventPopover' });
}

export function copyEvent(ctx) {
  const sample = ctx.computed.demo;
  const entry = (sample ? ctx.computed.walkthrough : ctx.collections.get('events')).find(item => item.id === ctx.args.id);
  if (entry) ctx.ui.copy(eventRow(ctx, entry, sample).bodyText);
}

export function removeEvent(ctx) {
  if (ctx.computed.demo) return;
  const rows = ctx.collections.get('events');
  const index = rows.findIndex(row => row.id === ctx.args.id);
  if (index < 0) return;
  ctx.computed.deleted = { index, record: rows[index] };
  ctx.collections.remove('events', ctx.args.id);
  recompute(ctx);
}

export function undoEvent(ctx) {
  const deleted = ctx.computed.deleted;
  if (!deleted) return;
  const rows = ctx.collections.get('events');
  if (!rows.some(row => row.id === deleted.record.id)) {
    if (rows.length >= 80) {
      ctx.ui.toast(ctx.t('full'), 'warning');
      return;
    }
    rows.splice(deleted.index, 0, deleted.record);
    ctx.collections.set('events', rows);
  }
  dismissUndo(ctx);
}

export function dismissUndo(ctx) {
  ctx.computed.deleted = null;
  recompute(ctx);
}

function setDemoStage(ctx, stage) {
  const c = ctx.computed;
  c.previewStage = stage;
  c.walkthrough = [{
    id: 'demo-' + stage,
    demoStep: String(stage), tone: stage === 4 ? 'emerald' : 'accent', timeText: timeLabel(ctx.env.time)
  }, ...(c.walkthrough || [])];
  recompute(ctx);
}

export function simulateStep(ctx) {
  if (readTelemetry(ctx).active) return recompute(ctx, true);
  const step = stageNumber(ctx.computed.previewStage);
  if (step === 4) return exitDemo(ctx);
  setDemoStage(ctx, step + 1);
}

export function exitDemo(ctx) {
  ctx.computed.previewStage = 0;
  ctx.computed.walkthrough = [];
  ctx.computed.eventText = ctx.computed.eventId = '';
  recompute(ctx);
}

export function requestAction(ctx) {
  ctx.computed.confirmKind = ctx.args.kind === 'finish' ? 'finish' : 'reset';
  recompute(ctx);
}

export function cancelAction(ctx) {
  ctx.computed.confirmKind = '';
  recompute(ctx);
}

export function confirmAction(ctx) {
  const confirm = ctx.computed.confirmKind;
  ctx.computed.confirmKind = '';
  if (confirm === 'finish') markComplete(ctx);
  else if (confirm === 'reset' && !flag(ctx.state.isBusy)) resetHud(ctx);
}

export function markComplete(ctx) {
  if (ctx.computed.demo) return setDemoStage(ctx, 4);
  if (!flag(ctx.state.isBusy)) return;
  const s = ctx.state;
  s.isBusy = 'false';
  s.progress = '100';
  s.statusText = ctx.t('manualDone');
  s.level = 'ok';
  s.updatedAt = timeLabel(ctx.env.time);
  ctx.collections.prepend('events', {
    tag: 'LOCAL', tone: 'emerald', text: ctx.t('manualDone'), timeText: s.updatedAt
  });
  recompute(ctx);
}

export function resetHud(ctx) {
  if (ctx.computed.demo) return exitDemo(ctx);
  Object.assign(ctx.state, {
    taskTitle: '', currentTask: '', statusText: '', status: '', stepLabel: '', level: '',
    progress: '0', isBusy: 'false', updatedAt: '', demoStage: '0', eventFilter: 'all',
    searching: false, query: ''
  });
  ctx.computed.deleted = null;
  ctx.computed.confirmKind = '';
  ctx.computed.eventText = '';
  ctx.computed.eventId = '';
  ctx.collections.clear('events');
  recompute(ctx);
}
