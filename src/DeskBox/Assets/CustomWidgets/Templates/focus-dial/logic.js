// Each scene remembers its blend. Levels are percentages of the master level,
// never system volume. The original two track IDs remain scoped to this widget.
const SCENES = {
  rain:  { primary: 'rain',  layer: 'pink',  mix: 0,  hex: '#079DC2', tone: 'day',     emoji: '🌧️' },
  pink:  { primary: 'pink',  layer: 'rain',  mix: 0,  hex: '#12A477', tone: 'emerald', emoji: '🌿' },
  brown: { primary: 'brown', layer: 'white', mix: 0,  hex: '#3581E8', tone: 'cyan',    emoji: '🌊' },
  night: { primary: 'rain',  layer: 'brown', mix: 48, hex: '#9361E4', tone: 'night',   emoji: '🌙' }
};
const MIN_MINS = 5;
const MAX_MINS = 90;
const START_ANGLE = 135;
const SWEEP_SPAN = 270;
const CX = 104;
const CY = 69;
const RING_R = 55;

function clampInt(value, fallback, minimum, maximum) {
  const n = Number(value);
  return Number.isFinite(n) ? Math.max(minimum, Math.min(maximum, Math.round(n))) : fallback;
}

function flag(value, fallback = false) {
  if (value == null || value === '') return fallback;
  return value === true || value === 1 || value === '1' || value === 'true';
}

function clock(ctx) {
  const now = Number(ctx.env.nowMs);
  return Number.isFinite(now) ? now : Date.now();
}

function pad2(n) {
  return String(Math.max(0, Math.floor(n))).padStart(2, '0');
}

function formatMMSS(totalSec) {
  return pad2(totalSec / 60) + ':' + pad2(totalSec % 60);
}

function todayKey(nowMs) {
  const d = new Date(nowMs);
  return d.getFullYear() + '-' + pad2(d.getMonth() + 1) + '-' + pad2(d.getDate());
}

function finishTime(endMs) {
  const d = new Date(endMs);
  return pad2(d.getHours()) + ':' + pad2(d.getMinutes());
}

function syncToday(state, nowMs) {
  const today = todayKey(nowMs);
  if (state.todayDateKey !== today) {
    state.todayDateKey = today;
    state.todayMinutes = 0;
    state.todaySessions = 0;
  }
}

function scene(key, fallback = 'off') {
  const name = String(key || '').trim().toLowerCase();
  return Object.prototype.hasOwnProperty.call(SCENES, name) ? name : fallback;
}

function label(ctx, key) {
  if (key === 'rain') return ctx.t('sceneRain', 'Rain');
  if (key === 'pink') return ctx.t('sceneForest', 'Breeze');
  if (key === 'brown') return ctx.t('sceneOcean', 'Waves');
  if (key === 'night') return ctx.t('sceneNight', 'Night rain');
  return ctx.t('noiseMutedShort', 'Muted');
}

function sourceLabel(ctx, key) {
  if (key === 'rain') return ctx.t('sceneRain', 'Rain');
  if (key === 'pink') return ctx.t('sourcePink', 'Pink noise');
  if (key === 'brown') return ctx.t('sourceBrown', 'Brown noise');
  return ctx.t('sourceWhite', 'White noise');
}

function blend(state, key) {
  return clampInt(state[key + 'Mix'], SCENES[key].mix, 0, 100);
}

function sendAudio(ctx, actions) {
  // A gallery or detached studio preview may exercise playback and countdown
  // logic. It must never claim the user's actual ambient audio session.
  if (!ctx.env.isPreview) ctx.dispatch(actions);
}

function stopAudio(ctx) {
  const s = ctx.state;
  if (scene(s.noiseMode) !== 'off') sendAudio(ctx, { type: 'audio.stopAll' });
  s.noiseMode = 'off';
  s.fadeStep = 0;
}

function playTrack(name, noise, volume) {
  return { type: 'audio.play', trackId: name, src: 'noise:' + noise, loop: true, volume: String(volume) };
}

function applyVolume(name, volume) {
  return { type: 'audio.setVolume', trackId: name, value: String(volume) };
}

function renderMix(ctx, start, volume, previousBlend) {
  const s = ctx.state;
  const key = scene(s.noiseMode);
  if (key === 'off') return;
  const meta = SCENES[key];
  const ratio = blend(s, key);
  const level = clampInt(volume, 0, 0, 100);
  const actions = [start ? playTrack('ambient', meta.primary, level) : applyVolume('ambient', level)];
  if (ratio > 0) {
    const sub = Math.round(level * ratio / 100);
    actions.push(start || previousBlend === 0 ? playTrack('sub', meta.layer, sub) : applyVolume('sub', sub));
  } else if (start || previousBlend > 0) {
    actions.push({ type: 'audio.stop', trackId: 'sub' });
  }
  sendAudio(ctx, actions);
}

function fadeVolume(ctx, fadeInFactor = 1) {
  const s = ctx.state;
  const window = clampInt(ctx.settings.fadeSeconds, 5, 0, 60);
  const fadeOutFactor = flag(s.isRunning) && window > 0 ? s.remainingSec / window : 1;
  return Math.round(s.level * Math.min(1, fadeInFactor, fadeOutFactor));
}

function playScene(ctx, key, fadeIn = false) {
  const s = ctx.state;
  s.lastSoundscape = key;
  s.pausedSound = 'off';
  s.userMuted = false;
  s.restoreAfterZero = false;
  if (s.level <= 0) {
    stopAudio(ctx);
    s.restoreAfterZero = true;
    return;
  }
  s.noiseMode = key;
  s.fadeStep = fadeIn ? 3 : 0;
  renderMix(ctx, true, fadeVolume(ctx, fadeIn ? 0.25 : 1));
}

function muteScene(ctx) {
  stopAudio(ctx);
  ctx.state.userMuted = true;
  ctx.state.pausedSound = 'off';
  ctx.state.restoreAfterZero = false;
}

function polar(r, deg) {
  const angle = deg * Math.PI / 180;
  return {
    x: Number((CX + r * Math.cos(angle)).toFixed(2)),
    y: Number((CY + r * Math.sin(angle)).toFixed(2))
  };
}

function dialShapes(s, color, nowMs, playing) {
  const active = flag(s.hasStarted) && s.pointerZone !== 'ring';
  const total = s.durationMin * 60;
  const ratio = active ? Math.min(total, s.remainingSec) / total : s.durationMin / MAX_MINS;
  const sweep = Math.max(0.1, Math.round(SWEEP_SPAN * ratio * 10) / 10);
  const thumb = polar(RING_R, START_ANGLE + sweep);
  const arc = { type: 'arc', cx: CX, cy: CY, r: RING_R, startAngle: START_ANGLE,
    strokeWidth: 5, strokeCap: 'round' };
  const shapes = [
    { ...arc, sweepAngle: SWEEP_SPAN, stroke: '#8A94A6', opacity: 0.20 },
    { ...arc, sweepAngle: sweep, stroke: color, opacity: 0.96 }
  ];
  for (let i = 0; i <= 18; i++) {
    const angle = START_ANGLE + i * 15;
    const a = polar(61, angle), b = polar(i % 3 === 0 ? 66 : 63, angle);
    shapes.push({ type: 'line', x1: a.x, y1: a.y, x2: b.x, y2: b.y, stroke: color,
      strokeWidth: i % 3 === 0 ? 2 : 1.4, opacity: i % 3 === 0 ? 0.77 : 0.38, strokeCap: 'round' });
  }
  // Gentle activity markers, not a microphone level or a measured spectrum.
  const phase = playing ? Math.floor(nowMs / 1000) * 0.75 : 0;
  for (let i = 0; i < 5; i++) {
    const x = 8 + i * 5;
    const swing = playing ? Math.sin(phase + i * 1.1) * 0.28 : 0;
    const h = Math.round([3, 7, 13, 9, 4][i] * (1 + swing));
    for (const edge of [x, 2 * CX - x]) {
      shapes.push({ type: 'line', x1: edge, y1: CY - h, x2: edge, y2: CY + h,
        stroke: color, strokeWidth: 2.4, strokeCap: 'round', opacity: playing ? 0.85 : 0.26 });
    }
  }
  shapes.push({ type: 'circle', cx: thumb.x, cy: thumb.y, r: 8, fill: color, opacity: 0.20 },
    { type: 'circle', cx: thumb.x, cy: thumb.y, r: 4.5, fill: color });
  return shapes;
}

function project(ctx, nowMs = clock(ctx)) {
  const s = ctx.state, c = ctx.computed;
  syncToday(s, nowMs);
  const running = flag(s.isRunning);
  const started = flag(s.hasStarted);
  const mode = scene(s.noiseMode);
  const audible = mode !== 'off' && s.level > 0;
  const key = audible ? mode : scene(s.lastSoundscape, 'rain');
  const meta = SCENES[key];
  const last = label(ctx, key);
  const willStart = !started && !flag(s.userMuted) && s.level > 0 && flag(ctx.settings.autoSoundOnStart, true);
  const selected = audible || willStart || scene(s.pausedSound) !== 'off';
  const duration = clampInt(s.durationMin, 30, MIN_MINS, MAX_MINS);
  const total = duration * 60;
  const remaining = running && Number(s.endUnixSec) > 0
    ? Math.max(0, Math.min(total, Number(s.endUnixSec) - Math.floor(nowMs / 1000)))
    : started ? clampInt(s.remainingSec, total, 0, total) : total;
  const paused = started && !running;
  const minLabel = ctx.t('unitMinWord', 'min');
  const minutes = clampInt(s.todayMinutes, 0, 0, 1440);
  const sessions = clampInt(s.todaySessions, 0, 0, 288);
  c.activeScene = selected ? key : 'off';
  c.heroCardTone = selected ? meta.tone : 'subtle';
  c.centerSceneLabel = selected ? meta.emoji + ' ' + last : ctx.t('noiseMuted', 'Silent focus');
  c.headerStatusText = audible
    ? last + '  ·  ' + s.level + '%'
    : minutes > 0 ? ctx.t('todaySummaryFmt', '{0} min today', minutes)
    : ctx.t('headerReadyHint', 'Drag to set time · Tap center to start');
  c.timeDisplay = ctx.settings.displayStyle === 'calm'
    ? Math.ceil(remaining / 60) + ' ' + minLabel : formatMMSS(remaining);
  c.subStatusText = paused ? ctx.t('subPausedHint', 'Paused')
    : ctx.t('finishAtFmt', 'Ends at {0}', finishTime(nowMs + remaining * 1000));
  c.primaryActionIcon = running ? 'pause' : 'play';
  c.primaryActionLabel = running ? ctx.t('btnPause', 'Pause')
    : paused ? ctx.t('btnResume', 'Resume') : ctx.t('btnStartFmt', 'Start focus · {0}m', duration);
  c.secondaryActionIcon = started ? 'reset' : 'sliders';
  c.secondaryActionLabel = started ? ctx.t('btnReset', 'Reset') : s.level + '%';
  c.todaySummaryText = ctx.t('mixerStatsFmt', '{0}m today · {1} sessions', minutes, sessions);
  c.muteTooltip = audible ? ctx.t('tooltipMute', 'Mute sound') : ctx.t('tooltipUnmute', 'Play sound');
  c.keepAwakeTooltip = ctx.env.device && flag(ctx.env.device.keepAwake)
    ? ctx.t('tooltipAwakeOn', 'Keep awake on') : ctx.t('tooltipAwakeOff', 'Keep awake off');
  c.mixPrimary = ctx.t('volumeLabel', 'Volume') + ' · ' + sourceLabel(ctx, meta.primary);
  c.mixLayer = ctx.t('mixLayer', 'Layer') + ' · ' + sourceLabel(ctx, meta.layer);
  c.layerLevel = blend(s, key);
  c.minDuration = Math.max(MIN_MINS, Math.floor((total - remaining) / 60) + 1);
  c.capsuleTitle = c.timeDisplay + ' · ' + (paused ? ctx.t('subPausedHint', 'Paused')
    : audible ? last : ctx.t('widgetName', 'Ambient focus'));
  c.capsuleSummary = started && !paused ? c.subStatusText : c.todaySummaryText;
  c.capsuleBadge = audible ? s.level + '%' : ctx.t('noiseMutedShort', 'Muted');
  c.capsuleProgress = Math.max(0, Math.min(100, Math.round((1 - remaining / total) * 100)));
  c.capsulePrimaryIcon = c.primaryActionIcon;
  c.idleMinute = Math.floor(nowMs / 60000);
  c.dialShapes = dialShapes(s, meta.hex, nowMs, audible);
}

function reset(ctx) {
  const s = ctx.state;
  stopAudio(ctx);
  s.isRunning = false;
  s.hasStarted = false;
  s.endUnixSec = 0;
  s.remainingSec = s.durationMin * 60;
  s.pausedSound = 'off';
  s.restoreAfterZero = false;
  s.pointerZone = '';
}

// Use the host clock for both interaction and replay. If a tick is late, credit
// the day of the deadline, never today for a round that ended yesterday.
function settle(ctx, nowMs, notify) {
  const s = ctx.state;
  syncToday(s, nowMs);
  if (!flag(s.isRunning)) return false;
  const end = Number(s.endUnixSec);
  if (!Number.isFinite(end) || end <= 0) {
    reset(ctx);
    return true;
  }
  s.remainingSec = Math.max(0, Math.min(s.durationMin * 60, end - Math.floor(nowMs / 1000)));
  if (s.remainingSec > 0) return false;
  const sameDay = todayKey(end * 1000) === s.todayDateKey;
  if (sameDay) {
    s.todayMinutes = clampInt(Number(s.todayMinutes) + Number(s.durationMin), Number(s.durationMin), 0, 1440);
    s.todaySessions = clampInt(Number(s.todaySessions) + 1, 1, 0, 288);
  }
  reset(ctx);
  if (notify && sameDay && nowMs - end * 1000 < 60000 && !ctx.env.isPreview) {
    if (flag(ctx.settings.endCue, true)) sendAudio(ctx, { type: 'audio.cue', cue: 'bell', volume: '45' });
    ctx.dispatch({ type: 'toast.show', title: ctx.t('completeToastTitle', 'Focus complete'),
      message: ctx.t('completeToastBodyFmt', 'Completed {0} minutes of focus', s.durationMin) });
  }
  return true;
}

export function onInit(ctx) {
  const s = ctx.state;
  s.durationMin = clampInt(s.durationMin, 30, MIN_MINS, MAX_MINS);
  s.remainingSec = clampInt(s.remainingSec, s.durationMin * 60, 1, s.durationMin * 60);
  s.level = clampInt(s.level, 70, 0, 100);
  if (s.level > 0) s.lastAudibleLevel = s.level;
  s.isRunning = flag(s.isRunning);
  s.hasStarted = s.isRunning || flag(s.hasStarted);
  s.noiseMode = scene(s.noiseMode);
  s.lastSoundscape = scene(s.lastSoundscape, 'rain');
  s.pointerZone = '';
  if (!ctx.env.isPreview && !ctx.env.ambientPlaying) {
    s.noiseMode = 'off';
    s.fadeStep = 0;
  }
  settle(ctx, clock(ctx), false);
  project(ctx);
}

export function refreshView(ctx) {
  project(ctx);
}

export function onSettingsChange(ctx) {
  if (scene(ctx.state.noiseMode) !== 'off') renderMix(ctx, false, fadeVolume(ctx));
  project(ctx);
}

export function onAmbientPreempted(ctx) {
  ctx.state.noiseMode = 'off';
  muteScene(ctx);
  project(ctx);
}

export function onTick(ctx, nowUnixMs) {
  const now = Number.isFinite(nowUnixMs) ? nowUnixMs : clock(ctx);
  const s = ctx.state;
  if (!flag(s.isRunning) && scene(s.noiseMode) === 'off' &&
      ctx.computed.idleMinute === Math.floor(now / 60000)) return;
  if (!settle(ctx, now, true) && scene(s.noiseMode) !== 'off') {
    const stage = clampInt(s.fadeStep, 0, 0, 3);
    const fadeOut = clampInt(ctx.settings.fadeSeconds, 5, 0, 60);
    if (stage > 0 || (flag(s.isRunning) && s.remainingSec < fadeOut)) {
      renderMix(ctx, false, fadeVolume(ctx, stage > 0 ? [1, 1, 0.75, 0.5][stage] : 1));
      if (stage > 0) s.fadeStep = stage - 1;
    }
  }
  project(ctx, now);
}

export function toggleSession(ctx) {
  const s = ctx.state, now = clock(ctx);
  if (settle(ctx, now, true)) {
    project(ctx, now);
    return;
  }
  if (flag(s.isRunning)) {
    s.pausedSound = scene(s.noiseMode);
    stopAudio(ctx);
    s.isRunning = false;
    s.endUnixSec = 0;
    s.restoreAfterZero = false;
  } else {
    const resume = flag(s.hasStarted);
    s.remainingSec = resume ? clampInt(s.remainingSec, s.durationMin * 60, 1, s.durationMin * 60) : s.durationMin * 60;
    s.endUnixSec = Math.floor(now / 1000) + s.remainingSec;
    s.isRunning = true;
    s.hasStarted = true;
    if (scene(s.noiseMode) === 'off' && !flag(s.userMuted) && s.level > 0) {
      const key = resume ? scene(s.pausedSound)
        : flag(ctx.settings.autoSoundOnStart, true) ? scene(s.lastSoundscape, 'rain') : 'off';
      if (key !== 'off') playScene(ctx, key, true);
    }
  }
  project(ctx, now);
}

export function handleSecondaryAction(ctx) {
  if (flag(ctx.state.hasStarted) || flag(ctx.state.isRunning)) {
    if (!settle(ctx, clock(ctx), true)) reset(ctx);
  } else {
    ctx.dispatch({ type: 'popover.toggle', popoverId: 'mixer' });
  }
  project(ctx);
}

export function capsuleQuickAction(ctx) {
  toggleSession(ctx);
}

function changeDuration(ctx, desired, detent) {
  const s = ctx.state, now = clock(ctx);
  if (settle(ctx, now, true)) return;
  const elapsed = flag(s.hasStarted) ? Math.max(0, s.durationMin * 60 - s.remainingSec) : 0;
  const minimum = Math.max(MIN_MINS, Math.floor(elapsed / 60) + 1);
  const mins = clampInt(desired, s.durationMin, minimum, MAX_MINS);
  const step = Math.floor(mins / 5);
  if (detent && step !== Number(s.lastTickDetent) && flag(ctx.settings.hapticTicks, true)) {
    sendAudio(ctx, { type: 'audio.cue', cue: 'tick', volume: '35' });
  }
  s.lastTickDetent = step;
  if (mins === s.durationMin) return;
  s.durationMin = mins;
  s.remainingSec = mins * 60 - elapsed;
  if (flag(s.isRunning)) {
    s.endUnixSec = Math.floor(now / 1000) + s.remainingSec;
    if (s.noiseMode !== 'off') renderMix(ctx, false, fadeVolume(ctx));
  }
}

function applyPointer(ctx) {
  const ev = ctx.event;
  const dx = ev.x - CX, dy = ev.y - CY;
  if (Math.hypot(dx, dy) < 37) return;
  let angle = Math.atan2(dy, dx) * 180 / Math.PI;
  if (angle < 90) angle += 360;
  // The bottom gap is not a shortcut from 5 min to 90 min.
  const fraction = angle < START_ANGLE || angle > START_ANGLE + SWEEP_SPAN
    ? (ctx.state.durationMin > MAX_MINS / 2 ? 1 : 0)
    : (angle - START_ANGLE) / SWEEP_SPAN;
  let minutes = Math.round(MAX_MINS * fraction);
  const nearest = Math.round(minutes / 15) * 15;
  if (Math.abs(nearest - minutes) <= 1) minutes = nearest;
  changeDuration(ctx, minutes, true);
}

function pointerDistance(ev) {
  return ev && Number.isFinite(ev.x) && Number.isFinite(ev.y) ? Math.hypot(ev.x - CX, ev.y - CY) : Infinity;
}

export function onDialPointerDown(ctx) {
  const ev = ctx.event;
  const distance = pointerDistance(ev);
  ctx.state.pointerZone = '';
  if (distance <= 36) {
    ctx.state.pointerZone = 'center';
  } else if (distance <= 72 && ev.y - CY <= Math.abs(ev.x - CX)) {
    ctx.state.pointerZone = 'ring';
    ctx.state.lastTickDetent = -1;
    applyPointer(ctx);
    project(ctx);
  }
}

export function onDialPointerMove(ctx) {
  const ev = ctx.event;
  if (!ev || !ev.isPressed) return;
  if (ctx.state.pointerZone === 'center' && pointerDistance(ev) > 36) ctx.state.pointerZone = '';
  if (ctx.state.pointerZone !== 'ring' || !Number.isFinite(pointerDistance(ev))) return;
  applyPointer(ctx);
  project(ctx);
}

export function onDialPointerUp(ctx) {
  const zone = ctx.state.pointerZone;
  ctx.state.pointerZone = '';
  if (zone === 'center' && pointerDistance(ctx.event) <= 36) {
    toggleSession(ctx);
  } else if (zone === 'ring' && Number.isFinite(pointerDistance(ctx.event))) {
    applyPointer(ctx);
    project(ctx);
  }
}

function argument(ctx, event, key) {
  if (ctx.args && ctx.args[key] != null) return ctx.args[key];
  if (typeof event === 'string' || typeof event === 'number') return event;
  const ev = event || ctx.event || {};
  return ev.arg !== '' && ev.arg != null ? ev.arg : ev.value;
}

export function setDuration(ctx, event) {
  changeDuration(ctx, argument(ctx, event, 'mins'), true);
  project(ctx);
}

export function selectSound(ctx, event) {
  const key = scene(argument(ctx, event, 'scene'));
  if (key === 'off' || key === scene(ctx.state.noiseMode)) muteScene(ctx);
  else playScene(ctx, key);
  project(ctx);
}

export function toggleMute(ctx) {
  const s = ctx.state;
  if (scene(s.noiseMode) !== 'off') muteScene(ctx);
  else {
    if (s.level <= 0) s.level = clampInt(s.lastAudibleLevel, 30, 1, 100);
    playScene(ctx, scene(s.lastSoundscape, 'rain'));
  }
  project(ctx);
}

export function setVolume(ctx, event) {
  const s = ctx.state;
  const level = clampInt(argument(ctx, event, 'level'), s.level, 0, 100);
  s.level = level;
  s.fadeStep = 0;
  if (level === 0) {
    if (scene(s.noiseMode) !== 'off') {
      stopAudio(ctx);
      s.restoreAfterZero = true;
    }
  } else {
    s.lastAudibleLevel = level;
    if (flag(s.restoreAfterZero)) playScene(ctx, scene(s.lastSoundscape, 'rain'));
    else if (s.noiseMode !== 'off') renderMix(ctx, false, fadeVolume(ctx));
  }
  project(ctx);
}

export function setLayer(ctx, event) {
  const s = ctx.state;
  const key = scene(s.noiseMode, scene(s.lastSoundscape, 'rain'));
  const before = blend(s, key);
  s[key + 'Mix'] = clampInt(argument(ctx, event, 'mix'), before, 0, 100);
  if (s.noiseMode !== 'off') renderMix(ctx, false, fadeVolume(ctx), before);
  project(ctx);
}
