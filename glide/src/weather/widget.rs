//! Offline projection for the studio. The host checks consent before calling it.
//! Never serialize a whole snapshot here, even for the active city.
use super::*;
use serde_json::json;

const NONE: &str = "—";

fn emoji(code: u16, day: bool) -> &'static str {
    match code {
        0 if day => "☀️",
        0 => "🌙",
        1 | 2 if day => "⛅",
        1..=3 => "☁️",
        45 | 48 => "🌫️",
        51 | 53 | 55..=57 => "🌦️",
        61 | 63 | 65..=67 | 80..=82 => "🌧️",
        71 | 73 | 75 | 77 | 85 | 86 => "❄️",
        95..=97 | 99 => "⛈️",
        RAIN_SNOW | RAIN_SNOW_SHOWERS => "🌨️",
        _ => NONE,
    }
}

fn glyph(code: u16, day: bool) -> &'static str {
    match code {
        0 | 1 if day => "\u{e706}",
        0 | 1 => "\u{e708}",
        95..=97 | 99 => "\u{e945}",
        _ if known(code) => "\u{e753}",
        _ => "\u{e9ce}",
    }
}

fn degrees(value: f32) -> i32 {
    value.round_ties_even() as i32
}
fn range(low: f32, high: f32) -> String {
    format!("{}° ~ {}°", degrees(low), degrees(high))
}
fn percent(value: Option<u8>) -> String {
    value.map_or_else(|| NONE.into(), |v| format!("{v}%"))
}

fn forecast(days: &Daily, today: Option<NaiveDate>) -> Vec<Value> {
    let Some(today) = today else {
        return Vec::new();
    };
    let mut rows = Vec::with_capacity(days.time.len());
    for (i, key) in days.time.iter().enumerate() {
        let Ok(date) = key.parse::<NaiveDate>() else {
            continue;
        };
        if !(0..DISPLAY_DAYS as i64).contains(&(date - today).num_days()) {
            continue;
        }
        let weekday = if date == today {
            "Сегодня"
        } else {
            ["пн", "вт", "ср", "чт", "пт", "сб", "вс"]
                [date.weekday().num_days_from_monday() as usize]
        };
        let code = days.weather_code[i];
        let (lo, hi) = (days.temperature_2m_min[i], days.temperature_2m_max[i]);
        rows.push(json!({
            "id":format!("weather-day-{}",rows.len()),"date":key,
            "shortDate":date.format("%m-%d").to_string(),"weekday":weekday,
            "low":degrees(lo).to_string(),"high":degrees(hi).to_string(),
            "range":range(lo,hi),"condition":condition(code),"icon":emoji(code,true),
            "precip":percent(days.precip(i)),
        }));
    }
    rows
}

impl Weather {
    pub(crate) fn widget_weather(&self, requested: &str) -> Value {
        self.widget_weather_at(requested, Local::now().timestamp())
    }

    pub(super) fn widget_weather_at(&self, requested: &str, utc: i64) -> Value {
        let query = requested.trim().to_lowercase();
        let selected = if query.is_empty() || query == "auto" {
            self.saved.as_deref()
        } else {
            let mut candidates = self
                .saved
                .as_deref()
                .into_iter()
                .chain(&self.others)
                .filter(|s| {
                    s.city.display().to_lowercase() == query
                        || s.city.name.trim().to_lowercase() == query
                });
            candidates.next().filter(|_| candidates.next().is_none())
        };
        let Some(s) = selected else {
            return json!({"status":"error","hasData":false,"forecast":[],"city":"",
                "error":"Выберите город и обновите прогноз в разделе «Погода». Если названия совпадают, укажите псевдоним."});
        };
        let c = &s.data.current;
        let days = &s.data.daily;
        let date = observations::city_clock(s, utc).map(|t| t.date());
        let today = date.and_then(|day| days.index(day));
        let extra = date.map(|day| s.data.day_details(day)).unwrap_or_default();
        let lo = today.map(|i| days.temperature_2m_min[i]);
        let hi = today.map(|i| days.temperature_2m_max[i]);
        let day = c.is_day == 1;
        let kmh = c.wind_speed_10m * 3.6;
        let speed = (kmh * 10.).round() / 10.;
        let temp = degrees(c.temperature_2m);
        let text = |n: Option<f32>| n.map_or_else(|| NONE.into(), |v| degrees(v).to_string());
        let updated = chrono::DateTime::from_timestamp(s.received, 0)
            .filter(|_| s.received > 0)
            .map_or_else(
                || NONE.into(),
                |t| t.with_timezone(&Local).format("%H:%M").to_string(),
            );
        let mut out = json!({
            "hasData":true,"status":if observations::city_time(s,utc).is_some() {"ok"} else {"stale"},
            "error":"","city":s.city.display(),"updatedAt":updated,
            "temp":temp.to_string(),"tempNum":c.temperature_2m,"tempExact":format!("{:.1}",c.temperature_2m),
            "tempText":format!("{temp}°C"),"feelsLike":text(c.apparent_temperature),
            "feelsLikeText":c.apparent_temperature.map_or_else(||NONE.into(),|v|format!("{}°C",degrees(v))),
            "high":text(hi),"low":text(lo),"range":lo.zip(hi).map_or_else(||NONE.into(),|(l,h)|range(l,h)),
            "condition":description(c.weather_code,day),"icon":emoji(c.weather_code,day),"glyph":glyph(c.weather_code,day),
            "isDay":day,"weatherCode":if known(c.weather_code){i32::from(c.weather_code)}else{-1},
            "wind":format!("{speed} km/h"),"windSpeed":speed.to_string(),"windSpeedKmh":kmh,
            "humidity":percent(c.relative_humidity_2m),"humidityValue":c.relative_humidity_2m.map_or_else(||NONE.into(),|v|v.to_string()),
            "precip":percent(extra.precip),"uv":extra.uv.map_or_else(||NONE.into(),|v|((v*10.).round()/10.).to_string()),
            "sunrise":extra.sunrise.as_deref().unwrap_or("--:--"),"sunset":extra.sunset.as_deref().unwrap_or("--:--"),
            "forecast":forecast(days,date)
        });
        // Number(null) is zero in JavaScript. Omit missing inputs so a template
        // can distinguish a missing forecast from a genuine zero.
        for (key, value) in [
            ("feelsLikeNum", json!(c.apparent_temperature)),
            ("highNum", json!(hi)),
            ("lowNum", json!(lo)),
            ("humidityNum", json!(c.relative_humidity_2m)),
            ("precipNum", json!(extra.precip)),
            ("uvNum", json!(extra.uv)),
        ] {
            if !value.is_null() {
                out[key] = value;
            }
        }
        for (name, aliases) in [
            ("city", &["name", "location"][..]),
            ("temp", &["temperature"]),
            ("feelsLike", &["apparentTemp"]),
            ("high", &["maxTemp", "tempMax"]),
            ("low", &["minTemp", "tempMin"]),
            ("range", &["rangeText"]),
            ("condition", &["summary", "weather", "weatherText", "desc"]),
            ("icon", &["emoji"]),
            ("wind", &["windText"]),
            ("precip", &["precipProb", "rainProb"]),
            ("uv", &["uvIndex"]),
        ] {
            for alias in aliases {
                out[*alias] = out[name].clone();
            }
        }
        out
    }
}
