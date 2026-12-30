const SLOT_KEYS = ['city1', 'city2', 'city3', 'city4'];

function pad2(n) {
  const v = Math.floor(Math.abs(Number(n) || 0)) % 100;
  return v < 10 ? '0' + v : String(v);
}

function parseWorkWindow(raw) {
  const clean = String(raw || '09-18').trim();
  const dash = clean.indexOf('-');
  if (dash <= 0 || dash >= clean.length - 1) return [9, 18];
  const s = parseInt(clean.slice(0, dash), 10);
  const e = parseInt(clean.slice(dash + 1), 10);
  if (!Number.isFinite(s) || !Number.isFinite(e) || s < 0 || s > 23 || e <= s || e > 24) {
    return [9, 18];
  }
  return [s, e];
}

function polarPoint(cx, cy, r, deg) {
  const rad = ((deg - 90) * Math.PI) / 180;
  return {
    x: Number((cx + r * Math.cos(rad)).toFixed(2)),
    y: Number((cy + r * Math.sin(rad)).toFixed(2)),
  };
}

function buildModernDialMarks() {
  const marks = [];
  for (let i = 0; i < 12; i++) {
    const deg = i * 30;
    if (i % 3 === 0) {
      const p1 = polarPoint(50, 50, i === 0 ? 35.5 : 37, deg);
      const p2 = polarPoint(50, 50, 42.5, deg);
      marks.push({
        type: 'line',
        x1: p1.x,
        y1: p1.y,
        x2: p2.x,
        y2: p2.y,
        stroke: i === 0 ? 'accent' : 'secondary',
        strokeWidth: i === 0 ? 2.4 : 1.7,
        strokeCap: 'round',
        opacity: i === 0 ? 0.95 : 0.72,
      });
    } else {
      const p = polarPoint(50, 50, 39.5, deg);
      marks.push({
        type: 'circle',
        cx: p.x,
        cy: p.y,
        r: 1.25,
        fill: 'secondary',
        opacity: 0.45,
      });
    }
  }
  return marks;
}

function buildClassicDialMarks() {
  const marks = [];
  for (let i = 0; i < 60; i++) {
    const deg = i * 6;
    const isMajor = i % 15 === 0;
    const isHour = i % 5 === 0;
    const innerR = isMajor ? 36.2 : isHour ? 38.2 : 41.0;
    const p1 = polarPoint(50, 50, innerR, deg);
    const p2 = polarPoint(50, 50, 43.2, deg);
    marks.push({
      type: 'line',
      x1: p1.x,
      y1: p1.y,
      x2: p2.x,
      y2: p2.y,
      stroke: i === 0 ? 'accent' : isHour ? 'default' : 'secondary',
      strokeWidth: isMajor ? 2.0 : isHour ? 1.35 : 0.75,
      strokeCap: 'round',
      opacity: isMajor ? 0.92 : isHour ? 0.72 : 0.34,
    });
  }
  const numerals = [
    { text: '12', x: 50, y: 20.5 },
    { text: '3', x: 79.5, y: 50 },
    { text: '6', x: 50, y: 79.5 },
    { text: '9', x: 20.5, y: 50 },
  ];
  for (let i = 0; i < numerals.length; i++) {
    const item = numerals[i];
    marks.push({
      type: 'text',
      x: item.x,
      y: item.y,
      text: item.text,
      align: 'center',
      fontSize: 7.8,
      fontWeight: 'semiBold',
      fill: 'secondary',
      opacity: 0.8,
    });
  }
  return marks;
}

function buildHorizonTicks() {
  const ticks = [];
  const angles = [-22.62, -11.31, 0, 11.31, 22.62];
  for (let i = 0; i < angles.length; i++) {
    const deg = angles[i];
    const p1 = polarPoint(142, 321, 309.2, deg);
    const p2 = polarPoint(142, 321, 314.8, deg);
    ticks.push({
      type: 'line',
      x1: p1.x,
      y1: p1.y,
      x2: p2.x,
      y2: p2.y,
      stroke: 'secondary',
      strokeWidth: i === 2 ? 1.4 : 1.0,
      strokeCap: 'round',
      opacity: i === 2 ? 0.6 : 0.4,
    });
  }
  return ticks;
}

const MINUTE = 60000;
const HALF_HOUR = 30 * MINUTE;

function zoneMetadata(ctx, zone) {
  const zones = ctx.env.clockZones || {};
  return zones[zone] || zones.local || { offsetMinutes: 0 };
}

function offsetAt(meta, instant) {
  if (Number.isFinite(meta.transitionUnixMs) && Number.isFinite(meta.nextOffsetMinutes) &&
      instant >= meta.transitionUnixMs) return meta.nextOffsetMinutes;
  return Number(meta.offsetMinutes) || 0;
}

function utcLabel(minutes) {
  return 'UTC' + (minutes < 0 ? '-' : '+') + pad2(Math.abs(minutes) / 60) + ':' + pad2(minutes % 60);
}

function wallClock(meta, instant, hour12) {
  const offset = offsetAt(meta, instant);
  const d = new Date(instant + offset * MINUTE);
  const h = d.getUTCHours();
  const value = hour12 ? (h % 12 || 12) + ':' + pad2(d.getUTCMinutes()) + (h < 12 ? ' AM' : ' PM')
    : pad2(h) + ':' + pad2(d.getUTCMinutes());
  return { value, day: d.toISOString().slice(0, 10), offset };
}

function cities(ctx) {
  const result = [];
  for (const slot of SLOT_KEYS) {
    const zone = String(ctx.settings[slot] || '').trim();
    if (zone && zone.toLowerCase() !== 'none') result.push({ id: slot, slot, zone });
  }
  return result;
}

function uniqueLocations(ctx) {
  const locations = [{ zone: 'local', slot: 'local' }];
  const seen = new Set(['local']);
  for (const city of cities(ctx)) {
    if (seen.has(city.zone)) continue;
    seen.add(city.zone);
    locations.push(city);
  }
  return locations.map(city => ({ ...city, meta: zoneMetadata(ctx, city.zone) }));
}

function durationMinutes(ctx) {
  const minutes = Number(ctx.state.meetingMinutes);
  return minutes === 30 || minutes === 90 ? minutes : 60;
}

function scrubHours(ctx) {
  return Math.max(0, Math.min(23.5, Math.round((Number(ctx.state.scrubHours) || 0) * 2) / 2));
}

function selectedInstant(ctx) {
  const chosen = Number(ctx.state.meetingUnix) * 1000;
  if (chosen > 0 && chosen <= ctx.env.nowMs + 24 * 3600000) return chosen;
  return Math.floor(ctx.env.nowMs / MINUTE) * MINUTE + scrubHours(ctx) * 3600000;
}

// Classify the entire meeting. An otherwise good 17:30 start that runs past
// work hours must not count as a full working-hour match.
function availability(meta, instant, minutes, window) {
  function levelAt(time) {
    const minute = ((Math.floor(time / MINUTE) + offsetAt(meta, time)) % 1440 + 1440) % 1440;
    if (minute < 420 || minute >= 1320) return 0;
    return minute < window[0] * 60 || minute >= window[1] * 60 ? 1 : 2;
  }
  // Within each continuous segment a meeting of up to 90 minutes cannot
  // span an entire rest interval. Sample endpoints on both sides of a switch.
  const end = instant + minutes * MINUTE;
  let level = Math.min(levelAt(instant), levelAt(end - 1));
  const change = meta.transitionUnixMs;
  if (change > instant && change < end) level = Math.min(level, levelAt(change - 1), levelAt(change));
  return level;
}

function planText(ctx, work, awake, total) {
  return awake < total ? ctx.t('awakeFmt', '{0}/{1} awake', awake, total)
    : ctx.t('workFmt', '{0}/{1} working', work, total);
}

function rangeAt(meta, start, minutes, hour12) {
  const first = wallClock(meta, start, hour12);
  const last = wallClock(meta, start + minutes * MINUTE, hour12);
  const range = first.value + '–' + last.value + (last.day !== first.day ? ' +1d' : '');
  const utc = utcLabel(first.offset) + (last.offset === first.offset ? '' : ' → ' + utcLabel(last.offset));
  return { range, day: first.day, utc };
}

// Keep a numeric interval in chronological order inside right-to-left text.
function isolateRange(ctx, value) {
  return ctx.computed.isRtl ? '\u2066' + value + '\u2069' : value;
}

function recomputeOverlap(ctx) {
  const locations = uniqueLocations(ctx);
  const total = locations.length;
  const work = parseWorkWindow(ctx.settings.workWindow);
  const duration = durationMinutes(ctx);
  const local = locations[0].meta;
  const localOffset = offsetAt(local, ctx.env.nowMs) * MINUTE;
  const anchor = (Math.floor((ctx.env.nowMs + localOffset) / HALF_HOUR) + 1) * HALF_HOUR - localOffset;
  const timeline = [];
  const bars = [];
  let best;
  // Each column spans a real hour. Evaluate both half-hour starts on the UTC
  // timeline so local hours can be skipped or repeated on a DST boundary.
  for (let i = 0; i < 48; i++) {
    const start = anchor + i * HALF_HOUR;
    let working = 0, awake = 0, localLevel = 0;
    for (const location of locations) {
      const level = availability(location.meta, start, duration, work);
      if (location.slot === 'local') localLevel = level;
      if (level === 2) working++;
      if (level > 0) awake++;
    }
    const score = awake * 100 + working * 10 + localLevel;
    const item = { start, working, awake, score };
    const index = Math.floor(i / 2);
    if (!timeline[index] || timeline[index].score < score) timeline[index] = item;
    if (!best || score > best.score) best = item;
  }
  for (let i = 0; i < timeline.length; i++) {
    const item = timeline[i];
    const height = 4 + Math.round(18 * (item.working + item.awake) / (2 * total));
    const fill = item.working === total ? '#10B981' : item.awake === total ? '#079DB9'
      : item.awake * 2 > total ? '#DF9634' : '#8090A5';
    bars.push({
      type: 'rect', x: 5 + i * 11.25, y: 26 - height, width: 8.4, height,
      rx: 2, fill, opacity: item === best ? 1 : 0.69
    });
  }
  const currentDay = wallClock(local, ctx.env.nowMs, false).day;
  const chosen = rangeAt(local, best.start, duration, false);
  const startLabel = wallClock(local, best.start, false);
  const c = ctx.computed;
  c.overlapBars = bars;
  c.timelineStarts = timeline.map(item => item.start);
  c.timelineAnchor = anchor;
  c.axisStart = wallClock(local, timeline[0].start, false).value;
  c.axisMid = wallClock(local, timeline[12].start, false).value;
  c.axisEnd = wallClock(local, timeline[23].start, false).value;
  c.bestOverlapStartHour = Number(startLabel.value.slice(0, 2));
  c.bestOverlapUnix = best.start / 1000;
  c.bestOverlapRange = chosen.range;
  c.bestOverlapWhen = (chosen.day === currentDay ? ctx.t('daySame') : ctx.t('dayNext')) + ' ' + isolateRange(ctx, chosen.range);
  c.bestOverlapSummary = planText(ctx, best.working, best.awake, total);
}

function projectMeeting(ctx) {
  const c = ctx.computed;
  const instant = selectedInstant(ctx);
  const minutes = durationMinutes(ctx);
  const work = parseWorkWindow(ctx.settings.workWindow);
  const hour12 = ctx.settings.hourFormat === '12h';
  const locations = uniqueLocations(ctx);
  const local = rangeAt(locations[0].meta, instant, minutes, hour12);
  c.localRange = isolateRange(ctx, local.day.slice(5) + '  ' + local.range);
  c.localOffset = local.utc;
  c.selectedIndex = Math.max(0, Math.min(23, Math.floor((instant - Number(c.timelineAnchor)) / 3600000)));
  c.selectedAxisX = Math.max(17, Math.min(263, 9 + c.selectedIndex * 11.25));
  c.selectedClock = wallClock(locations[0].meta, instant, false).value;
  c.meetingRows = locations.slice(1).map(city => {
    const view = rangeAt(city.meta, instant, minutes, hour12);
    const level = availability(city.meta, instant, minutes, work);
    return {
      id: city.slot, slot: city.slot, zone: city.zone, level,
      time: view.range, date: view.day.slice(5), utc: view.utc,
      nextDay: view.day !== local.day
    };
  });
}

function refreshAll(ctx) {
  const active = cities(ctx);
  const focus = active.find(city => city.slot === ctx.state.focusSlot);
  ctx.state.focusSlot = focus ? focus.slot : 'local';
  ctx.state.focusZone = focus ? focus.zone : 'local';
  const c = ctx.computed;
  c.isRtl = /^ar(?:-|$)/i.test(ctx.env.locale || '');
  c.modernDialMarks = buildModernDialMarks();
  c.classicDialMarks = buildClassicDialMarks();
  c.dialMarks = ctx.settings.dialStyle === 'classic' ? c.classicDialMarks : c.modernDialMarks;
  c.horizonTicks = buildHorizonTicks();
  c.cities = active;
  c.devTimestamps = [
    { kind: 'utcSeconds', label: 'UTC' },
    { kind: 'unixSeconds', label: 'Unix s' },
    { kind: 'unixMs', label: 'Unix ms' },
    { kind: 'iso', label: 'ISO 8601' }
  ];
  refreshPlanner(ctx);
}

export function onInit(ctx) {
  if (!Number(ctx.state.meetingUnix) && scrubHours(ctx) > 0) {
    ctx.state.meetingUnix = Math.floor(ctx.env.nowMs / MINUTE) * 60 + scrubHours(ctx) * 3600;
  }
  refreshAll(ctx);
}

export function onSettingsChange(ctx) {
  refreshAll(ctx);
}

export function onTick(ctx) {
  refreshPlanner(ctx);
}

export function refreshPlanner(ctx) {
  const target = Number(ctx.state.meetingUnix) * 1000;
  if (target > 0 && (target < ctx.env.nowMs - MINUTE || target > ctx.env.nowMs + 24 * 3600000)) {
    ctx.state.meetingUnix = 0;
    ctx.state.scrubHours = '0';
  }
  recomputeOverlap(ctx);
  projectMeeting(ctx);
}

export function refreshScrub(ctx) {
  const hours = scrubHours(ctx);
  ctx.state.meetingUnix = hours > 0 ? Math.floor(ctx.env.nowMs / MINUTE) * 60 + hours * 3600 : 0;
  projectMeeting(ctx);
}

export function toggleFocus(ctx) {
  const slot = String((ctx.args && ctx.args.slot) || '').trim();
  if (!SLOT_KEYS.includes(slot)) return;
  ctx.state.focusSlot = ctx.state.focusSlot === slot ? 'local' : slot;
  refreshAll(ctx);
}

export function focusLocal(ctx) {
  ctx.state.focusSlot = 'local';
  refreshAll(ctx);
}

function selectInstant(ctx, instant) {
  if (!Number.isFinite(instant)) return;
  ctx.state.meetingUnix = instant / 1000;
  // Preserve the original slider's half-hour contract. Exact picks stay fixed
  // to a timestamp rather than sliding forward with the desktop clock.
  ctx.state.scrubHours = String(Math.max(0.5, Math.min(23.5,
    Math.round((instant - ctx.env.nowMs) / HALF_HOUR) / 2)));
  projectMeeting(ctx);
}

export function jumpBestOverlap(ctx) {
  recomputeOverlap(ctx);
  selectInstant(ctx, ctx.computed.bestOverlapUnix * 1000);
}

export function chooseHour(ctx) {
  const ev = ctx.event || {};
  const x = Number.isFinite(ev.normX) ? ev.normX * 280 : ev.x;
  if (!Number.isFinite(x)) return;
  const index = Math.max(0, Math.min(23, Math.floor((x - 5) / 11.25)));
  if (!Array.isArray(ctx.computed.timelineStarts)) recomputeOverlap(ctx);
  selectInstant(ctx, ctx.computed.timelineStarts[index]);
}

export function copyMeetingTimes(ctx) {
  const args = ctx.args || {};
  const start = selectedInstant(ctx);
  const minutes = durationMinutes(ctx);
  const hour12 = ctx.settings.hourFormat === '12h';
  const delta = (start - Math.floor(ctx.env.nowMs / MINUTE) * MINUTE) / MINUTE;
  const tag = delta > 0 ? ' (+' + (delta % 60 === 0 ? (delta / 60) + 'h' : delta + 'm') + ')' : '';
  const lines = [ctx.t('meetingAt') + tag + ' · ' + ctx.t('minutesFmt', '{0} min', minutes)];
  for (const city of uniqueLocations(ctx)) {
    const view = rangeAt(city.meta, start, minutes, hour12);
    const label = city.slot === 'local' ? args.localLabel || ctx.t('localNow')
      : args['c' + city.slot.slice(-1) + 'Label'] || city.zone.split('/').pop().replace(/_/g, ' ');
    lines.push(label + ' ' + isolateRange(ctx, view.range + ' · ' + view.day + ' · ' + view.utc));
  }
  ctx.ui.copy(lines.join('\n'));
  ctx.ui.toast(ctx.t('copiedToast'), 'success');
}
