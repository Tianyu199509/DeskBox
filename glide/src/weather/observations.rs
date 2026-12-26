//! Weather samples are joined on city-local timestamps. Never filter
//! independent arrays separately: a null temperature belongs to its own hour.
use super::*;
use chrono::{TimeDelta, Timelike};
use std::collections::BTreeMap;

#[derive(Default, Clone, Serialize, Deserialize, PartialEq)]
#[serde(default)]
pub(super) struct Details {
    pub offset: Option<i32>,
    pub zone: Option<String>,
    pub pressure: Option<f32>,
    pub clouds: Option<u8>,
    pub visibility_m: Option<f32>,
    pub precipitation_mm: Option<f32>,
    pub uv: Option<f32>,
    pub sunrise: Option<String>,
    pub sunset: Option<String>,
    pub backup_hours: Vec<String>,
    pub backup_days: Vec<String>,
    pub backup_current: bool,
    pub fallback: bool,
}
impl Details {
    pub fn empty(&self) -> bool {
        self == &Self::default()
    }
    pub fn mixed(&self) -> bool {
        self.backup_current || !self.backup_hours.is_empty() || !self.backup_days.is_empty()
    }
}
#[derive(Default, Clone, Serialize, Deserialize, PartialEq)]
#[serde(default)]
pub(super) struct DayDetails {
    pub precip: Option<u8>,
    pub uv: Option<f32>,
    pub sunrise: Option<String>,
    pub sunset: Option<String>,
}
impl DayDetails {
    pub fn valid(&self) -> bool {
        self.precip.is_none_or(|n| n <= 100)
            && self.uv.is_none_or(|v| (0.0..=50.).contains(&v))
            && [&self.sunrise, &self.sunset]
                .into_iter()
                .flatten()
                .all(|s| s.len() == 5 && chrono::NaiveTime::parse_from_str(s, "%H:%M").is_ok())
    }
}
impl Daily {
    pub(super) fn index(&self, day: NaiveDate) -> Option<usize> {
        self.time
            .iter()
            .position(|key| key.parse::<NaiveDate>().ok() == Some(day))
    }
    pub(super) fn precip(&self, i: usize) -> Option<u8> {
        self.extra.get(i)?.precip
    }
}
impl Forecast {
    pub(super) fn day_details(&self, day: NaiveDate) -> DayDetails {
        let Some(i) = self.daily.index(day) else {
            return DayDetails::default();
        };
        if let Some(extra) = self.daily.extra.get(i) {
            return extra.clone();
        }
        // Older profiles only stored the observation day's solar data.
        if stamp(&self.current.time).is_some_and(|t| t.date() == day) {
            return self.details.legacy();
        }
        DayDetails::default()
    }
}
impl Details {
    fn legacy(&self) -> DayDetails {
        DayDetails {
            precip: None,
            uv: self.uv,
            sunrise: self.sunrise.clone(),
            sunset: self.sunset.clone(),
        }
    }
    pub fn valid(&self) -> bool {
        self.legacy().valid()
            && self
                .offset
                .is_none_or(|s| (-50400..=50400).contains(&s) && s % 60 == 0)
    }
    pub fn set_day(&mut self, day: &DayDetails) {
        self.sunrise.clone_from(&day.sunrise);
        self.sunset.clone_from(&day.sunset);
        self.uv = day.uv;
    }
}

fn num(v: &Value, min: f32, max: f32) -> Option<f32> {
    let n = v.as_f64()? as f32;
    (min..=max).contains(&n).then_some(n)
}
fn pct(v: &Value) -> Option<u8> {
    num(v, 0., 100.).map(|v| v.round() as u8)
}
fn code(v: &Value) -> u16 {
    v.as_u64()
        .and_then(|v| u16::try_from(v).ok())
        .filter(|&v| v <= 99 && known(v))
        .unwrap_or(255)
}
fn date_at(v: &Value) -> Option<NaiveDateTime> {
    stamp(v.as_str()?)
}
fn light(explicit: &Value, now: NaiveDateTime, d: &Value) -> u8 {
    if let Some(day) = explicit.as_u64().filter(|c| *c <= 1) {
        return day as u8;
    }
    if let Some(idx) = d["time"].as_array().and_then(|dates| {
        dates
            .iter()
            .position(|s| s.as_str().and_then(|t| t.parse::<NaiveDate>().ok()) == Some(now.date()))
    }) && let (Some(rise), Some(set)) = (date_at(&d["sunrise"][idx]), date_at(&d["sunset"][idx]))
        && rise.date() == now.date()
        && set.date() == now.date()
        && rise < set
    {
        return u8::from((rise..set).contains(&now));
    }
    u8::from((6..18).contains(&now.hour()))
}
pub(super) fn parse(bytes: &[u8]) -> Result<Forecast> {
    let v: Value = serde_json::from_slice(bytes).map_err(|_| INVALID)?;
    let c = &v["current"];
    let d = &v["daily"];
    let h = &v["hourly"];
    let now = date_at(&c["time"]).ok_or(INVALID)?;
    let current = Current {
        time: now.format("%Y-%m-%dT%H:%M").to_string(),
        temperature_2m: num(&c["temperature_2m"], -150., 100.).ok_or(INVALID)?,
        weather_code: code(&c["weather_code"]),
        wind_speed_10m: num(&c["wind_speed_10m"], 0., 200.).ok_or(INVALID)?,
        is_day: light(&c["is_day"], now, d),
        relative_humidity_2m: pct(&c["relative_humidity_2m"]),
        apparent_temperature: num(&c["apparent_temperature"], -150., 100.),
    };
    let mut details = Details {
        offset: if v["utc_offset_seconds"].is_null() {
            None
        } else {
            Some(
                i32::try_from(v["utc_offset_seconds"].as_i64().ok_or(INVALID)?)
                    .map_err(|_| INVALID)?,
            )
        },
        zone: v["timezone"]
            .as_str()
            .and_then(|z| z.parse::<chrono_tz::Tz>().ok())
            .map(|tz| tz.name().to_owned()),
        pressure: num(&c["pressure_msl"], 700., 1250.),
        clouds: pct(&c["cloud_cover"]),
        visibility_m: num(&c["visibility"], 0., 1_000_000.),
        precipitation_mm: num(&c["precipitation"], 0., 1000.),
        ..Default::default()
    };
    let mut daily = Daily::default();
    let days = d["time"].as_array().ok_or(INVALID)?;
    for (i, s) in days.iter().take(DISPLAY_DAYS + 2).enumerate() {
        let Some(day) = s.as_str().and_then(|s| s.parse::<NaiveDate>().ok()) else {
            continue;
        };
        if day < now.date() || daily.time.len() >= DISPLAY_DAYS {
            continue;
        }
        let local = |field: &str| {
            date_at(&d[field][i])
                .filter(|t| t.date() == day)
                .map(|t| t.format("%H:%M").to_string())
        };
        let extra = DayDetails {
            sunrise: local("sunrise"),
            sunset: local("sunset"),
            uv: num(&d["uv_index_max"][i], 0., 50.),
            precip: pct(&d["precipitation_probability_max"][i]),
        };
        if day == now.date() {
            details.set_day(&extra);
        }
        if let (Some(lo), Some(hi)) = (
            num(&d["temperature_2m_min"][i], -150., 100.),
            num(&d["temperature_2m_max"][i], -150., 100.),
        ) && lo <= hi
        {
            daily.extra.push(extra);
            daily.time.push(day.to_string());
            daily.temperature_2m_min.push(lo);
            daily.temperature_2m_max.push(hi);
            daily.weather_code.push(code(&d["weather_code"][i]));
        }
    }
    let mut hourly = Hourly::default();
    for (i, time) in h["time"]
        .as_array()
        .into_iter()
        .flatten()
        .take(DISPLAY_DAYS * 25)
        .enumerate()
    {
        let Some(t) = date_at(time) else { continue };
        if t.date() < now.date() {
            continue;
        }
        let Some(temp) = num(&h["temperature_2m"][i], -150., 100.) else {
            continue;
        };
        hourly.time.push(t.format("%Y-%m-%dT%H:%M").to_string());
        hourly.temperature_2m.push(temp);
        hourly.weather_code.push(code(&h["weather_code"][i]));
        hourly
            .precipitation_probability
            .push(pct(&h["precipitation_probability"][i]));
        hourly.is_day.push(light(&h["is_day"][i], t, d));
    }
    let data = Forecast {
        daily,
        current,
        hourly: (!hourly.time.is_empty()).then_some(hourly),
        details,
    };
    data.valid().then_some(data).ok_or(INVALID)
}
pub(super) fn city_clock(s: &Snapshot, utc: i64) -> Option<NaiveDateTime> {
    let details = &s.data.details;
    let instant = chrono::DateTime::from_timestamp(utc, 0)?;
    if let Some(tz) = details
        .zone
        .as_deref()
        .and_then(|z| z.parse::<chrono_tz::Tz>().ok())
    {
        use chrono::Offset;
        return instant
            .naive_utc()
            .checked_add_offset(instant.with_timezone(&tz).offset().fix());
    }
    if let Some(offset) = details.offset {
        return instant
            .naive_utc()
            .checked_add_signed(TimeDelta::seconds(i64::from(offset)));
    }
    stamp(&s.data.current.time)?
        .checked_add_signed(TimeDelta::try_seconds(utc.checked_sub(s.received)?)?)
}
pub(super) fn city_time(s: &Snapshot, utc: i64) -> Option<NaiveDateTime> {
    if !(0..3 * 3600).contains(&utc.saturating_sub(s.received)) {
        return None;
    }
    city_clock(s, utc)
}

fn hour(t: NaiveDateTime) -> NaiveDateTime {
    t.with_minute(0)
        .unwrap()
        .with_second(0)
        .unwrap()
        .with_nanosecond(0)
        .unwrap()
}
pub(super) fn first_hour(s: &Snapshot, utc: i64) -> Option<usize> {
    let t = hour(city_time(s, utc).or_else(|| stamp(&s.data.current.time))?);
    let times = &s.data.hourly.as_ref()?.time;
    let index = times.partition_point(|v| stamp(v).is_some_and(|dt| dt < t));
    (index < times.len()).then_some(index)
}
pub(super) fn outlook(
    s: &Snapshot,
    utc: i64,
    units: Units,
    rain_enabled: bool,
    uv_enabled: bool,
) -> Option<String> {
    let now = city_time(s, utc)?;
    // Only cite real rain slots in the next five hours. A snow probability
    // must not turn into a rain alert.
    if let Some(h) = &s.data.hourly {
        let mut cooling = None;
        for (i, key) in h.time.iter().enumerate() {
            let t = stamp(key)?;
            if t <= now || t - now > TimeDelta::hours(5) {
                continue;
            }
            let when = t.format("%H:%M");
            if rain_enabled
                && matches!(h.weather_code[i], 51 | 53 | 55 | 61 | 63 | 65 | 80..=82)
                && let Some(Some(p @ 60..=100)) = h.precipitation_probability.get(i)
            {
                let rain = format!("К {when} вероятность дождя {p}%");
                return Some(
                    if s.data.current.temperature_2m - h.temperature_2m[i] >= 5. {
                        format!("{rain}, похолодает до {}", units.temp(h.temperature_2m[i]))
                    } else {
                        rain
                    },
                );
            }
            if cooling.is_none() && s.data.current.temperature_2m - h.temperature_2m[i] >= 5. {
                cooling = Some(format!(
                    "К {when} похолодает до {}",
                    units.temp(h.temperature_2m[i])
                ));
            }
        }
        if cooling.is_some() {
            return cooling;
        }
    }
    let d = &s.data.daily;
    let i = d.index(now.date())?;
    let high = d.temperature_2m_max[i];
    let temp = |t| format!("{}{}", units.temp(t), units.suffix());
    if let Some(j) = now.date().succ_opt().and_then(|day| d.index(day))
        && high - d.temperature_2m_max[j] >= 6.
    {
        return Some(format!(
            "Завтра прохладнее, до {}",
            temp(d.temperature_2m_max[j])
        ));
    }
    if uv_enabled
        && s.data.current.is_day == 1
        && now.hour() < 15
        && s.data.day_details(now.date()).uv.is_some_and(|v| v >= 6.)
    {
        return Some("Днём высокий УФ-индекс".into());
    }
    Some(format!(
        "Сегодня от {} до {}",
        temp(d.temperature_2m_min[i]),
        temp(high)
    ))
}

pub(super) fn needs_backup(data: &Forecast) -> bool {
    if !known(data.current.weather_code)
        || data.daily.time.len() < DISPLAY_DAYS
        || data.daily.weather_code.iter().any(|&v| !known(v))
    {
        return true;
    }
    let Some(h) = &data.hourly else { return true };
    let Some(now) = stamp(&data.current.time).map(hour) else {
        return true;
    };
    if data.daily.time.iter().enumerate().any(|(i, date)| {
        date.parse::<NaiveDate>().ok() != now.date().checked_add_days(chrono::Days::new(i as u64))
    }) {
        return true;
    }
    let mut hours = h
        .time
        .iter()
        .zip(&h.weather_code)
        .filter_map(|(time, code)| Some((hour(stamp(time)?), *code)))
        .filter(|(t, _)| *t >= now);
    (0..24).any(|i| !matches!(hours.next(),Some((t,c))if t==now+TimeDelta::hours(i)&&known(c)))
}
/// A fallback carries entire rows from a single provider. Never combine one
/// source's temperature with the other's humidity, condition, or precipitation.
pub(super) fn blend(primary: &mut Snapshot, backup: &Snapshot) {
    if !primary.city.same(&backup.city)
        || !backup.valid()
        || !primary.valid()
        || primary.from_msn == backup.from_msn
        || matches!((primary.data.details.offset,backup.data.details.offset),(Some(a),Some(b)) if a!=b)
    {
        return;
    }
    let Some(now) = stamp(&primary.data.current.time) else {
        return;
    };
    let low = hour(now);
    let p = &mut primary.data;
    let b = &backup.data;
    if !known(p.current.weather_code)
        && known(b.current.weather_code)
        && stamp(&b.current.time).map(hour) == Some(low)
    {
        p.current = b.current.clone();
        p.details = b.details.clone();
        p.details.backup_current = true;
    }
    let mut days = BTreeMap::new();
    for (data, alt) in [(&p.daily, false), (&b.daily, true)] {
        for (i, key) in data.time.iter().enumerate() {
            let Ok(date) = key.parse::<NaiveDate>() else {
                continue;
            };
            if !(0..DISPLAY_DAYS as i64).contains(&(date - now.date()).num_days()) {
                continue;
            }
            if alt
                && (!known(data.weather_code[i])
                    || p.daily
                        .index(date)
                        .is_some_and(|j| known(p.daily.weather_code[j])))
            {
                continue;
            }
            days.insert(date, (data, i, alt));
        }
    }
    if !days.is_empty() {
        let mut daily = Daily::default();
        for (date, (row, i, alt)) in days {
            if alt {
                p.details.backup_days.push(date.to_string());
            }
            daily.time.push(date.to_string());
            daily.temperature_2m_min.push(row.temperature_2m_min[i]);
            daily.temperature_2m_max.push(row.temperature_2m_max[i]);
            daily.weather_code.push(row.weather_code[i]);
            let extra = if alt {
                b.day_details(date)
            } else {
                p.day_details(date)
            };
            if date == now.date() {
                p.details.set_day(&extra);
            }
            daily.extra.push(extra);
        }
        p.daily = daily;
    }
    let mut times = BTreeMap::new();
    for (data, alt) in [(&p.hourly, false), (&b.hourly, true)] {
        let Some(h) = data else { continue };
        for (i, key) in h.time.iter().enumerate() {
            if let Some(t) = stamp(key).map(hour)
                && (0..168).contains(&(t - low).num_hours())
            {
                let c = h.weather_code[i];
                if alt && (!known(c) || t - low >= TimeDelta::hours(24)) {
                    continue;
                }
                let day = h
                    .is_day
                    .get(i)
                    .copied()
                    .unwrap_or_else(|| u8::from((6..18).contains(&t.hour())));
                let row = (
                    h.temperature_2m[i],
                    c,
                    h.precipitation_probability.get(i).copied().flatten(),
                    day,
                    alt,
                );
                times
                    .entry(t)
                    .and_modify(|old: &mut (f32, u16, Option<u8>, u8, bool)| {
                        if !known(old.1) && known(c) {
                            *old = row
                        }
                    })
                    .or_insert(row);
            }
        }
    }
    let mut h = Hourly::default();
    for (key, (temp, code, precip, day, alt)) in times {
        let k = key.format("%Y-%m-%dT%H:%M").to_string();
        if alt {
            p.details.backup_hours.push(k.clone());
        }
        h.time.push(k);
        h.temperature_2m.push(temp);
        h.weather_code.push(code);
        h.precipitation_probability.push(precip);
        h.is_day.push(day);
    }
    if !h.time.is_empty() {
        p.hourly = Some(h);
    }
}
pub(super) fn insert_observation(data: &mut Forecast) {
    let Some(t) = stamp(&data.current.time).map(hour) else {
        return;
    };
    let h = data.hourly.get_or_insert_with(Hourly::default);
    let i = h
        .time
        .partition_point(|v| stamp(v).is_some_and(|slot| hour(slot) < t));
    let replace = h.time.get(i).and_then(|s| stamp(s)).map(hour) == Some(t);
    if replace && (known(h.weather_code[i]) || !known(data.current.weather_code)) {
        return;
    }
    if h.precipitation_probability.is_empty() {
        h.precipitation_probability.resize(h.time.len(), None);
    }
    if h.is_day.is_empty() {
        h.is_day = h
            .time
            .iter()
            .map(|s| u8::from(stamp(s).is_some_and(|v| (6..18).contains(&v.hour()))))
            .collect();
    }
    if replace {
        h.weather_code[i] = data.current.weather_code;
        h.temperature_2m[i] = data.current.temperature_2m;
        h.precipitation_probability[i] = None;
        h.is_day[i] = data.current.is_day;
        return;
    }
    if h.time.len() >= DISPLAY_DAYS * 25 {
        return;
    }
    h.time.insert(i, t.format("%Y-%m-%dT%H:%M").to_string());
    h.weather_code.insert(i, data.current.weather_code);
    h.temperature_2m.insert(i, data.current.temperature_2m);
    h.precipitation_probability.insert(i, None);
    h.is_day.insert(i, data.current.is_day);
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;
    fn data() -> Snapshot {
        let json = json!({"current":{"time":"2026-01-03T08:20","temperature_2m":2.2,"weather_code":null,"wind_speed_10m":2},
            "daily":{"time":["2026-01-02","2026-01-03"],"temperature_2m_min":[-5,-1],"temperature_2m_max":[0,3],"weather_code":[3,0],
            "sunrise":["2026-01-02T08:28","2026-01-03T08:27"],"sunset":["2026-01-02T16:29","2026-01-03T16:30"],"uv_index_max":[5,4]},
            "hourly":{"time":["2026-01-03T08:00","2026-01-03T09:00","2026-01-03T10:00","2026-01-03T11:00"],
                "weather_code":[3,45,null,61],"temperature_2m":[null,3,4,5],"is_day":[0,1,1,0],"precipitation_probability":[22,0,null,85]}});
        let mut s: Snapshot = serde_json::from_value(super::super::tests::fixture()).unwrap();
        s.data = parse(&serde_json::to_vec(&json).unwrap()).unwrap();
        s.received = 10000;
        s
    }
    #[test]
    fn missing_observations_leave_precipitation_unknown_and_days_aligned() {
        let mut s = data();
        assert!(needs_backup(&s.data));
        assert_eq!(s.data.current.is_day, 0);
        assert_eq!(s.data.current.weather_code, 255);
        assert_eq!(s.data.daily.time, ["2026-01-03"]);
        assert_eq!(s.data.details.uv, Some(4.));
        insert_observation(&mut s.data);
        insert_observation(&mut s.data);
        assert!(s.valid());
        assert_eq!(first_hour(&s, s.received), Some(0));
        assert_eq!(first_hour(&s, s.received + 2400), Some(1));
        let h = s.data.hourly.unwrap();
        assert_eq!(h.weather_code, [255, 45, 255, 61]);
        assert_eq!(h.temperature_2m, [2.2, 3., 4., 5.]);
        assert_eq!(h.precipitation_probability, [None, Some(0), None, Some(85)]);
        assert_eq!(h.is_day, [0, 1, 1, 0]);
    }
    #[test]
    fn merge_missing_hours_whole_and_keep_origin_in_profile() {
        let mut s = data();
        let mut backup = s.clone();
        backup.from_msn = true;
        backup.data.current.weather_code = 61;
        let h = backup.data.hourly.as_mut().unwrap();
        h.temperature_2m[1] = 18.;
        h.precipitation_probability[1] = Some(77);
        h.weather_code[1] = 3;
        blend(&mut s, &backup);
        assert!(s.valid());
        let h = s.data.hourly.as_ref().unwrap();
        assert_eq!(h.temperature_2m, [3., 18., 5.]);
        assert_eq!(h.precipitation_probability[1], Some(77));
        assert_eq!(h.weather_code, [45, 3, 61]);
        assert!(s.data.details.backup_current);
        let stored = Weather::new(&serde_json::to_value(s).unwrap()).value();
        assert_eq!(
            stored["data"]["details"]["backup_hours"],
            json!(["2026-01-03T10:00"])
        );
        let mut s = data();
        backup.city.latitude += 0.2;
        blend(&mut s, &backup);
        assert!(!s.data.details.mixed());
    }
    #[test]
    fn outlook_prefers_cooling_in_user_units_and_rejects_stale_data() {
        let mut s = data();
        let u = Units::default();
        assert!(
            outlook(&s, s.received, u, true, true)
                .unwrap()
                .contains("85%")
        );
        s.data.hourly.as_mut().unwrap().temperature_2m[2] = -5.;
        assert!(
            outlook(
                &s,
                s.received,
                Units {
                    fahrenheit: true,
                    ..u
                },
                true,
                true
            )
            .unwrap()
            .contains("23°")
        );
        assert!(outlook(&s, s.received + 10801, u, true, true).is_none());
        assert!(outlook(&s, s.received + 10800, u, true, true).is_none());
        assert_eq!(u.temp(-0.32), "0°");
    }
    #[test]
    fn city_time_uses_real_zone_across_dst_and_rejects_bad_offsets() {
        let mut s = data();
        let now = chrono::DateTime::parse_from_rfc3339("2026-03-29T01:10:00Z")
            .unwrap()
            .timestamp();
        let mut raw = json!({"timezone":"Europe/Berlin","utc_offset_seconds":3600,"current":{
              "time":"2026-03-29T01:55","temperature_2m":12,"weather_code":0,"wind_speed_10m":2},
              "daily":{"time":["2026-03-29"],"temperature_2m_min":[2],"temperature_2m_max":[15],"weather_code":[0]}});
        s.received = now - 900;
        s.data = parse(&serde_json::to_vec(&raw).unwrap()).unwrap();
        assert_eq!(city_time(&s, now), stamp("2026-03-29T03:10"));
        raw["utc_offset_seconds"] = 50460.into();
        assert!(parse(&serde_json::to_vec(&raw).unwrap()).is_err());
    }

    #[test]
    fn local_rain_slots_ignore_snow_and_out_of_window_probabilities() {
        let mut s = data();
        let h = s.data.hourly.as_mut().unwrap();
        h.weather_code = vec![73, 61, 61];
        h.precipitation_probability = vec![Some(90), Some(78), Some(99)];
        h.time[2] = "2026-01-03T14:00".into();
        assert!(
            outlook(&s, s.received, Units::default(), true, true)
                .unwrap()
                .contains("78%")
        );
        s.data.hourly.as_mut().unwrap().precipitation_probability[1] = None;
        assert!(
            !outlook(&s, s.received, Units::default(), true, true)
                .unwrap_or_default()
                .contains('%')
        );
    }

    #[test]
    fn daily_advice_uses_consecutive_days_and_daytime_uv() {
        let mut s = data();
        s.data.hourly = None;
        s.data.current.is_day = 1;
        s.data.details.uv = Some(7.);
        s.data.daily = serde_json::from_value(json!({"time":["2026-01-03","2026-01-04"],
            "temperature_2m_min":[6,3],"temperature_2m_max":[16,8],"weather_code":[0,3]}))
        .unwrap();
        let units = Units {
            fahrenheit: true,
            ..Units::default()
        };
        assert!(
            outlook(&s, s.received, units, true, true)
                .unwrap()
                .contains("46°F")
        );
        s.data.daily.time[1] = "2026-01-05".into();
        assert!(
            outlook(&s, s.received, units, true, true)
                .unwrap()
                .contains("УФ")
        );
        s.data.current.is_day = 0;
        assert!(
            outlook(&s, s.received, units, true, true)
                .unwrap()
                .contains("61°F")
        );
    }

    #[test]
    fn fallback_replaces_daily_extras_together_and_never_joins_different_offsets() {
        let mut s = data();
        let raw = |offset, code, chance| {
            let v = json!({"utc_offset_seconds":offset,"current":{"time":"2026-01-03T08:20","temperature_2m":3,"weather_code":3,"wind_speed_10m":2},
                "daily":{"time":["2026-01-03"],"weather_code":[code],"temperature_2m_min":[1],"temperature_2m_max":[5],
                "precipitation_probability_max":[chance],"uv_index_max":[chance / 10]}});
            parse(&serde_json::to_vec(&v).unwrap()).unwrap()
        };
        s.data = raw(3600, 42, 10);
        let mut backup = s.clone();
        backup.from_msn = true;
        backup.data = raw(7200, 61, 80);
        blend(&mut s, &backup);
        assert!(s.data.details.backup_days.is_empty());
        backup.data = raw(3600, 61, 80);
        blend(&mut s, &backup);
        assert_eq!(s.data.daily.weather_code, [61]);
        assert_eq!(s.data.details.backup_days, ["2026-01-03"]);
        s.received = chrono::DateTime::parse_from_rfc3339("2026-01-03T08:20:00+01:00")
            .unwrap()
            .timestamp();
        let out = Weather::new(&json!(s)).widget_weather_at("", s.received);
        assert_eq!(out["precip"], "80%");
        assert_eq!(out["uvNum"], 8.0);
    }

    #[test]
    fn hourly_gap_is_filled_before_asking_for_another_provider() {
        let mut s: Snapshot = serde_json::from_value(super::super::tests::week()).unwrap();
        s.from_msn = true;
        s.data.hourly.as_mut().unwrap().weather_code[12] = 255;
        let reply =
            super::super::refresh::finish(Ok(Box::new(s)), || panic!("unnecessary fallback"), true)
                .unwrap();
        let Reply::Weather(s) = reply else { panic!() };
        let h = s.data.hourly.unwrap();
        assert_eq!(h.weather_code[12], 2);
        assert_eq!(h.precipitation_probability[12], None);
    }
}
