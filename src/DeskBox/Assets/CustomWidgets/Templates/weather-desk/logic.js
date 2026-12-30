function clean(value) {
  const text = String(value ?? '').trim();
  return !text || text === '--' || text === '—' || text === '--:--' ? '' : text;
}

// A missing number, a real zero and a stale observation are different states.
function numeric(value, min = -Infinity, max = Infinity) {
  const text = clean(value).replace(/%$/, '');
  if (!text) return null;
  const n = Number(text);
  return Number.isFinite(n) && n >= min && n <= max ? n : null;
}

function truth(value) {
  return value === true || value === 1 || value === 'true' || value === '1';
}

function degrees(celsius, useF) {
  if (celsius == null) return null;
  const n = useF ? celsius * 9 / 5 + 32 : celsius;
  // Match WeatherData.RoundedDegrees, including midpoint ties.
  const floor = Math.floor(n);
  return n - floor === 0.5 && floor % 2 === 0 ? floor : Math.round(n);
}

function temperature(celsius, useF) {
  return celsius == null ? '—' : degrees(celsius, useF) + '°';
}

function percentage(value) {
  return value == null ? '—' : Math.round(value) + '%';
}

function rangeLabel(ctx, high, low, useF) {
  const fields = [];
  if (high != null) fields.push(ctx.t('highPrefix') + ' ' + temperature(high, useF));
  if (low != null) fields.push(ctx.t('lowPrefix') + ' ' + temperature(low, useF));
  return fields.join('  ');
}

function todayOffset(iso, today) {
  if (!/^\d{4}-\d{2}-\d{2}$/.test(iso)) return null;
  const delta = Date.parse(iso) - Date.parse(today);
  return Number.isFinite(delta) ? Math.round(delta / 86400000) : null;
}

function weekdayLabel(ctx, row, index, firstIsToday) {
  const date = clean(row.date);
  if (!index && firstIsToday) return ctx.t('dayToday');
  if (index === 1 && firstIsToday && todayOffset(date, ctx.env.isoDate) === 1) return ctx.t('dayTomorrow');
  const raw = clean(row.weekday);
  if (raw && raw !== date) return raw;
  const labels = ctx.t('weekdaysShort').split(',');
  const day = new Date(date).getUTCDay();
  return clean(labels[day]) || clean(row.shortDate) || date || '—';
}

function previewForecast(ctx, w) {
  const sample = [
    [numeric(w.highNum) ?? 24, numeric(w.lowNum) ?? 15, clean(w.icon) || '⛅', numeric(w.precipNum) ?? 10, 'condSampleSunnyCloudy'],
    [25, 16, '⛅', 20, 'condSampleCloudy'],
    [23, 14, '☀️', 5, 'condSampleClear'],
    [19, 13, '🌦️', 65, 'condSampleRain'],
    [18, 11, '☁️', 30, 'condSampleOvercast'],
    [21, 12, '🌤️', 10, 'condSampleSunnyCloudy'],
    [24, 15, '☀️', 0, 'condSampleClear']
  ];
  return sample.map(([high, low, icon, precip, key], index) => {
    const day = new Date(Date.parse(ctx.env.isoDate) + index * 86400000);
    return {
      id: 'sample-' + index, date: day.toISOString().slice(0, 10), high, low, icon, precip,
      condition: index === 0 && clean(w.condition) ? clean(w.condition) : ctx.t(key)
    };
  });
}

function skyArt(code, isDay) {
  const fog = code === 45 || code === 48;
  const rain = [51, 53, 55, 56, 57, 61, 63, 65, 66, 67, 80, 81, 82].includes(code);
  const snow = [71, 73, 75, 77, 85, 86, 1001, 1002].includes(code);
  const storm = [95, 96, 97, 99].includes(code);
  const clear = code === 0;
  const partly = code === 1 || code === 2;
  if (!(clear || partly || code === 3 || fog || rain || snow || storm)) return [];
  const shapes = [];
  const circle = (cx, cy, r, fill, opacity = 1) => ({ type: 'circle', cx, cy, r, fill, opacity });
  const line = (x1, y1, x2, y2, stroke, strokeWidth) => ({ type: 'line', x1, y1, x2, y2, stroke, strokeWidth });
  if (clear || partly || fog) {
    const x = clear ? 46 : 35;
    const y = clear ? 38 : 30;
    if (isDay) {
      shapes.push(circle(x, y, 27, '#FDBA34', 0.13));
      for (let i = 0; i < 12; i++) {
        const angle = Math.PI * i / 6;
        const dx = Math.cos(angle);
        const dy = Math.sin(angle);
        shapes.push(line(x + dx * 23, y + dy * 23, x + dx * 28, y + dy * 28, '#F59E0B', 2.8));
      }
      shapes.push({ ...circle(x, y, 18, '#F59E0B'), linearGradient: { angle: 165, colors: ['#FFDE61', '#FB923C'] } });
    } else {
      shapes.push(circle(x, y, 29, '#95A7FF', 0.15));
      shapes.push({ type: 'path', x: x - 24, y: y - 24,
        d: 'M 23 2 A 22 22 0 1 0 46 29 A 22 22 0 0 1 23 2 Z',
        linearGradient: { angle: 155, colors: ['#FEF3C7', '#FBBF24'] } });
      shapes.push(circle(x + 15, y - 14, 2.3, '#FDBA34'), circle(x + 7, y - 8, 1.6, '#CBD5FF'));
    }
  }
  if (!clear) {
    const dark = rain || storm;
    const offset = partly ? 13 : 1;
    const cloud = 'M 18 52 C 2 52 2 29 19 28 C 23 6 55 5 62 28 C 85 25 88 52 68 52 Z';
    shapes.push({ type: 'path', x: 4, y: offset + 3, d: cloud, fill: '#32638A', opacity: 0.16 });
    shapes.push({ type: 'path', x: 4, y: offset, d: cloud,
      linearGradient: { angle: 165, colors: dark ? ['#B3CBE4','#6587AD'] : ['#F5FCFF','#A2CEEE'] },
      stroke: dark ? '#7398BA' : '#94BDE0', strokeWidth: 1.1 });
    if (storm) {
      shapes.push({ type: 'path', d: 'M 44 41 L 32 61 L 44 61 L 39 76 L 61 52 L 49 52 L 55 41 Z', fill: '#FBBF24' });
    } else if (rain || snow) {
      for (const x of [27, 46, 65]) {
        if (snow) shapes.push(circle(x, 63, 3.6, '#6BAADE'), circle(x - 6, 73, 2, '#7DD3FC'));
        else shapes.push(line(x, 59, x - 4, 68, '#0EA5E9', 3.4));
      }
    } else if (fog) {
      shapes.push(line(27, 61, 77, 61, '#8BAEC5', 3.2), line(12, 70, 61, 70, '#9CB7CD', 3.2));
    }
  }
  return shapes;
}

function forecastBar(day, min, max, temp, rainMode, today) {
  const shapes = [{ type: 'rect', x: 0, y: 4, width: 124, height: 5, rx: 2.5, fill: '#8C9BAD', opacity: 0.25 }];
  if (rainMode) {
    if (day.pop == null) return '[]';
    if (day.pop > 0) shapes.push({ type: 'rect', x: 0, y: 4, width: Math.max(2, day.pop * 1.24), height: 5,
      rx: 2.5, fill: day.pop >= 50 ? '#137EE1' : '#47B6E8' });
    return JSON.stringify(shapes);
  }
  if (day.high == null || day.low == null || day.high < day.low) return '[]';
  const span = Math.max(1, max - min);
  const point = n => Math.min(121, Math.max(3, Math.round((n - min) / span * 118) + 3));
  const x = point(day.low);
  const barColor = day.high >= 28 ? '#F97316' : day.high >= 20 ? '#ECA447' : '#36A6E0';
  shapes.push({ type: 'rect', x, y: 4, width: Math.max(3, point(day.high) - x), height: 5, rx: 2.5,
    linearGradient: { angle: 90, colors: [day.low < 12 ? '#4A9AE5' : '#1AB9AB', barColor] } });
  if (today && temp != null) {
    shapes.push({ type: 'circle', cx: point(Math.min(day.high, Math.max(day.low, temp))), cy: 6.5,
      r: 3.5, fill: '#F8FAFC', stroke: '#146F95', strokeWidth: 1.7 });
  }
  return JSON.stringify(shapes);
}

function projectForecast(ctx, observations, weather, useF, temp, currentHigh) {
  const c = ctx.computed;
  const rainfall = ctx.state.forecastMode === 'rain';
  const fullWeek = truth(ctx.state.showWeek);
  const days = observations.slice(0, 7).map((row, i) => ({
    id: clean(row.id) || 'day-' + i,
    date: clean(row.date), shortDate: clean(row.shortDate), weekday: clean(row.weekday),
    condition: clean(row.condition) || '—', icon: clean(row.icon) || '—',
    high: numeric(row.high), low: numeric(row.low), pop: numeric(row.precip ?? row.precipProb, 0, 100)
  }));
  const valid = days.filter(day => day.low != null && day.high != null && day.high >= day.low);
  const min = valid.length ? Math.min(...valid.map(day => day.low)) : 0;
  const max = valid.length ? Math.max(...valid.map(day => day.high)) : 0;
  const firstDate = days[0]?.date;
  const firstIsToday = firstDate === ctx.env.isoDate ||
    (firstDate && weather.status !== 'stale' && currentHigh != null && firstDate !== '' && days[0].weekday === ctx.t('dayToday'));
  const rows = days.slice(0, fullWeek ? 7 : 5).map((d, i) => {
    const isToday = Boolean(firstIsToday && !i);
    const label = weekdayLabel(ctx, d, i, firstIsToday);
    const lowText = temperature(d.low, useF);
    const highText = temperature(d.high, useF);
    const details = `${d.date}  ${d.condition} · ${lowText} – ${highText} · ${ctx.t('lblPrecip')} ${percentage(d.pop)}`;
    return {
      id: d.id, isToday: String(isToday), label, icon: d.icon, details, lowText, highText,
      pop: !rainfall && d.pop >= 30 ? percentage(d.pop) : '',
      leftValue: rainfall ? '' : lowText, rightValue: rainfall ? percentage(d.pop) : highText,
      barJson: forecastBar(d, min, max, temp, rainfall, isToday)
    };
  });
  c.forecastRows = rows;
  // Share one date track across the week so bars align, including longer
  // labels such as “Tomorrow” and “আগামীকাল”.
  const dayLength = Math.max(ctx.t('dayToday').length, ctx.t('dayTomorrow').length,
    ...rows.map(row => row.label.length));
  const labelWidth = dayLength >= 7 ? 64 : dayLength >= 6 ? 54 : 42;
  c.forecastColumns = labelWidth + (rainfall ? ',22,1,*,36' : ',46,27,*,30');
  c.hasForecast = String(c.showWeather === 'true' && rows.length > 0);
  c.hasMoreDays = String(days.length > 5);
  c.forecastTitle = ctx.t('forecastDays', '{0}-day forecast', rows.length);
  c.weekIcon = fullWeek ? 'chevron-up' : 'chevron-down';
  c.weekTip = ctx.t('forecastDays', '{0}-day forecast', fullWeek ? 5 : days.length);
  c.modeLabel = rainfall ? ctx.t('rainMode') : ctx.t('temperatureMode');
  c.switchModeTip = rainfall ? ctx.t('temperatureMode') : ctx.t('rainMode');
  const selected = days.find(row => row.id === ctx.state.selectedForecastId) || days[0];
  c.dayTitle = selected?.date || c.forecastTitle;
  c.dayCondition = selected ? `${selected.icon}  ${selected.condition}` : '—';
  c.dayRange = selected ? rangeLabel(ctx, selected.high, selected.low, useF) || '—' : '—';
  c.dayPrecipitation = percentage(selected?.pop);
  c.hasDayPrecip = String(selected?.pop != null);
  c.dayPrecipValue = selected?.pop ?? 0;
  c.dayDelta = '';
  if (selected && selected !== days[0] && firstIsToday && selected.high != null && currentHigh != null) {
    const delta = degrees(selected.high, useF) - degrees(currentHigh, useF);
    c.dayDelta = ctx.t('compareToday', 'High vs. today {0}', `${delta > 0 ? '+' : ''}${delta}${c.unit}`);
  }
}

function adviceFor(temp, low, rain, uv, wind, humidity, code) {
  if (rain >= 45 || [51,53,55,56,57,61,63,65,66,67,80,81,82,95,96,97,99].includes(code))
    return ['cyan', 'tagUmbrella', 'advRain'];
  if (wind >= 28) return ['accent', 'tagWind', 'advWind'];
  if (temp == null) return null;
  if (uv >= 6 && temp >= 20) return ['warning', 'tagUv', 'advUv'];
  if (temp <= 7) return ['accent', 'tagWarm', 'advCold'];
  if (temp <= 14 || low != null && low <= 9) return ['accent', 'tagCoolMorning', 'advCoolMorning'];
  if (temp >= 29) return ['warning', 'tagCool', 'advHot'];
  if (code >= 0 && code <= 3 && humidity != null && humidity >= 35 && humidity <= 75 &&
      rain != null && wind != null) return ['emerald', 'tagComfort', 'advComfort'];
  return null;
}

function recentCities(ctx) {
  return Array.isArray(ctx.state.recentCities) ? ctx.state.recentCities : [];
}

function rememberedCity(city) {
  return city && city.length <= 70 && city.toLowerCase() !== 'auto' &&
    !/^[+-]?[\d.]+\s*,\s*[+-]?[\d.]+$/.test(city);
}

export function onInit(ctx) {
  const settings = ctx.settings || {};
  const useF = String(settings.tempUnit).toLowerCase() === 'f';
  const w = ctx.env.weather || {};
  const c = ctx.computed;
  const requested = clean(settings.city);
  if (ctx.state.lastCity !== requested) {
    ctx.state.draftCity = requested;
    ctx.state.lastCity = requested;
    ctx.state.selectedForecastId = '';
  }

  const updatedAt = clean(w.updatedAt);
  const stale = w.status === 'stale' || (w.status === 'error' && truth(w.hasData));
  const loading = w.status === 'loading';
  const live = truth(w.hasData);
  // Only isolated, undated preview fixtures may use demo values. A real partial
  // report stays partial, even on a failed refresh or the first empty launch.
  const demo = truth(ctx.env.isPreview) && !stale && !loading && w.status !== 'error' && !updatedAt;
  const show = live || demo;
  const sample = demo && !live;
  c.unit = useF ? '°F' : '°C';
  c.showWeather = String(show);
  c.isLive = String(live && !stale && !demo);
  c.hasError = String(!show && !loading);
  c.cityName = (live && clean(w.city)) || requested ||
    (demo ? ctx.t('defaultSampleCity') : ctx.t('autoLocate'));
  c.statusMeta = loading ? ctx.t('previewSyncHint') : demo ? ctx.t('sample')
    : stale ? [ctx.t('cached'), updatedAt].filter(Boolean).join(' · ')
    : !live ? ctx.t('unavailable') : updatedAt ? ctx.t('lastUpdate', 'Updated {0}', updatedAt) : '';
  c.statusColor = stale || !show ? 'warning' : 'secondary';
  // The transport error can include internal paths and provider diagnostics.
  c.errorMessage = ctx.t('errFetch');

  const value = (key, example, min, max) => sample ? example : live ? numeric(w[key], min, max) : null;
  const temp = value('tempNum', 22);
  const feels = value('feelsLikeNum', 21);
  const high = value('highNum', 24);
  const low = value('lowNum', 15);
  const humidity = value('humidityNum', 52, 0, 100);
  const wind = value('windSpeedKmh', 11, 0);
  const rain = value('precipNum', 10, 0, 100);
  const uv = value('uvNum', 5, 0);
  const code = value('weatherCode', 1);
  const day = sample || w.isDay !== false;
  const condition = sample ? ctx.t('condSampleSunnyCloudy') : live ? clean(w.condition) || '—' : '';
  c.conditionText = condition;
  c.tempHero = temperature(temp, useF);
  c.heroIcon = sample ? '⛅' : live ? clean(w.icon) || '🌡️' : '📍';
  c.skyShapes = show ? skyArt(code, day) : [];
  c.hasSkyArt = String(c.skyShapes.length > 0);
  c.skyTone = !show || !c.skyShapes.length ? 'subtle' : !day ? 'night' : code === 0 ? 'dawn' : code <= 2 ? 'day' : 'cyan';
  const feelsText = feels != null ? ctx.t('feelsPrefix') + ' ' + temperature(feels, useF) : '';
  c.conditionAndFeels = [condition, feelsText].filter(Boolean).join(' · ');
  c.rangeLabel = rangeLabel(ctx, high, low, useF);
  c.rangeAndFeels = [c.rangeLabel, feelsText].filter(Boolean).join(' · ');
  const moveFeels = feelsText && c.conditionAndFeels.length > 25;
  const shortRange = high != null && low != null
    ? temperature(low, useF) + '–' + temperature(high, useF) : c.rangeLabel;
  c.displayCondition = moveFeels ? condition : c.conditionAndFeels;
  c.displayRange = moveFeels ? [shortRange, feelsText].filter(Boolean).join(' · ') : c.rangeLabel;
  const rise = sample ? '06:28' : live ? clean(w.sunrise) : '';
  const set = sample ? '18:42' : live ? clean(w.sunset) : '';
  c.sunLine = [rise && ctx.t('sunRisePrefix') + ' ' + rise, set && ctx.t('sunSetPrefix') + ' ' + set].filter(Boolean).join(' · ');
  c.sunTimes = rise && set ? `☀ ${rise} – ${set}` : c.sunLine;

  const advice = show && !stale && settings.showAdvice !== false && settings.showAdvice !== 'false'
    ? adviceFor(temp, low, rain, uv, wind, humidity, code) : null;
  c.hasAdvice = String(Boolean(advice));
  c.adviceTone = advice?.[0] || 'subtle';
  c.adviceTag = advice ? ctx.t(advice[1]) : '';
  c.adviceText = advice ? ctx.t(advice[2]) : '';

  // Collections may be hydrated before weather metadata. Build their projection
  // immediately, but never display it until the matching snapshot is available.
  let forecast = show || w.status === 'idle' ? ctx.collections.get('forecast') : [];
  if (demo && !forecast.length) forecast = previewForecast(ctx, sample ? {} : w);
  projectForecast(ctx, forecast, w, useF, temp, high);

  const windUnit = ctx.t(useF ? 'windUnitMph' : 'windUnitKmh');
  const uvLevel = uv >= 8 ? 'uvVeryHigh' : uv >= 6 ? 'uvHigh' : uv >= 3 ? 'uvMod' : 'uvLow';
  const humidityLevel = humidity < 35 ? 'humDry' : humidity > 75 ? 'humWet' : 'humComfort';
  c.hasMetrics = String([humidity, wind, rain, uv].some(v => v != null));
  c.humidityValue = percentage(humidity);
  c.windValue = wind == null ? '—' : `${Math.round(useF ? wind * 0.621371 : wind)} ${windUnit}`;
  c.precipValue = percentage(rain);
  c.uvValue = uv == null ? '—' : String(Math.round(uv * 10) / 10);
  c.humidityDisplay = humidity == null ? '—' : `${c.humidityValue} · ${ctx.t(humidityLevel)}`;
  c.windDisplay = `${ctx.t('lblWind')} · ${c.windValue}`;
  c.precipDisplay = `${ctx.t('lblPrecip')} · ${c.precipValue}`;
  c.uvDisplay = uv == null ? '—' : `${ctx.t(uvLevel)} (${c.uvValue})`;

  c.capsuleTitle = show ? `${c.cityName} ${c.tempHero}` : c.cityName;
  c.capsuleSummary = !show ? c.errorMessage : [condition, c.adviceTag].filter(Boolean).join(' · ');
  c.capsuleBadge = !show || demo || stale ? c.statusMeta : rain >= 30 ? '☔ ' + c.precipValue
    : low != null && high != null ? `${temperature(low, useF)}~${temperature(high, useF)}` : c.unit;
  c.recentCityList = recentCities(ctx).filter(city => typeof city === 'string' && rememberedCity(city) &&
    city.toLowerCase() !== requested.toLowerCase()).slice(0, 4).map((name, i) => ({ id: 'city-' + i, name }));
  c.showRecent = String(c.recentCityList.length > 0);
}

export function onSettingsChange(ctx) {
  onInit(ctx);
}

export function onSourceData(ctx) {
  onInit(ctx);
}

export function switchForecastMode(ctx) {
  ctx.state.forecastMode = ctx.state.forecastMode === 'rain' ? 'temperature' : 'rain';
  onInit(ctx);
}

export function toggleWeek(ctx) {
  ctx.state.showWeek = !truth(ctx.state.showWeek);
  onInit(ctx);
}

export function selectForecastDay(ctx) {
  const id = clean(ctx.args?.id);
  if (!id) return;
  ctx.state.selectedForecastId = id;
  onInit(ctx);
}

export function toggleUnit(ctx) {
  ctx.dispatch({ type: 'settings.set', key: 'tempUnit', value: ctx.settings?.tempUnit === 'f' ? 'c' : 'f' });
}

function changeCity(ctx, value) {
  const nextCity = clean(value);
  const oldCity = clean(ctx.settings?.city);
  ctx.state.draftCity = nextCity;
  const history = recentCities(ctx).filter(city => typeof city === 'string' && rememberedCity(city) &&
    city.toLowerCase() !== nextCity.toLowerCase() && city.toLowerCase() !== oldCity.toLowerCase());
  // Only remember explicit names. Automatic location and raw coordinates stay
  // out of the recent-cities list.
  if (rememberedCity(oldCity) && oldCity.toLowerCase() !== nextCity.toLowerCase() && ctx.env.weather?.status !== 'error') {
    history.unshift(oldCity);
  }
  ctx.state.recentCities = history.slice(0, 4);
  ctx.dispatch({ type: 'popover.close', popoverId: 'cityPop' });
  // A changed city already triggers the host's weather subscription.
  if (nextCity === oldCity) ctx.dispatch({ type: 'source.refresh', targetId: 'weather' });
  else ctx.dispatch({ type: 'settings.set', key: 'city', value: '${state.draftCity}' });
}

export function applyCity(ctx) {
  changeCity(ctx, ctx.state.draftCity);
}

export function useAutoCity(ctx) {
  changeCity(ctx, '');
}

export function chooseRecentCity(ctx) {
  if (recentCities(ctx).includes(ctx.args?.city)) changeCity(ctx, ctx.args.city);
}

export function clearRecentCities(ctx) {
  ctx.state.recentCities = [];
  onInit(ctx);
}
