//! Optional MSN Weather adapter. Session state has no serialization or
//! Debug implementation. The saved model contains only normalized values.
use super::*;
use chrono::{DateTime, Timelike};
use std::collections::BTreeMap;

pub(super) const UNAVAILABLE: &str =
    "MSN недоступен или отклонил запрос. Проверьте ключ или вернитесь к Open-Meteo.";

#[derive(Default)]
pub(super) struct Session {
    pub enabled: bool,
    pub target: Option<City>,
    key: String,
    backup: bool,
}

fn valid_key(key: &str) -> bool {
    (1..=256).contains(&key.len())
        && key
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || b"-._~".contains(&b))
}

impl Session {
    pub fn selector(&mut self, ui: &mut Ui, busy: bool, compact: bool) -> bool {
        let previous = self.enabled;
        let label = if self.enabled {
            "MSN"
        } else if compact {
            "···"
        } else {
            "Open-Meteo"
        };
        ui.add_enabled_ui(!busy, |ui| {
            ui.menu_button(label, |ui| {
                ui.weak("Источник прогноза");
                if ui
                    .selectable_value(&mut self.enabled, false, "Open-Meteo")
                    .clicked()
                {
                    ui.close();
                }
                if ui
                    .selectable_value(&mut self.enabled, true, "MSN · свой ключ")
                    .clicked()
                {
                    ui.close();
                }
            })
            .response
            .on_hover_text("Источник прогноза");
        });
        if !self.enabled && previous {
            *self = Self::default();
        }
        previous != self.enabled
    }
    pub fn safe_query(&self, query: &str) -> bool {
        !query.to_ascii_lowercase().contains("apikey=")
            && (self.key.is_empty() || !query.contains(&self.key))
    }
}

impl Weather {
    pub(super) fn msn_form(&mut self, ui: &mut Ui, busy: bool) {
        let Some(city) = self.msn.target.clone() else {
            return;
        };
        ui.heading("MSN Weather");
        ui.label(city.label());
        ui.weak(format!("Координаты {:.4}, {:.4} и ваш ключ получит api.msn.com. Ключ действует в Glide только до выхода или смены источника.",city.latitude,city.longitude));
        ui.add_space(6.);
        let input = ui.add_enabled(
            !busy,
            TextEdit::singleline(&mut self.msn.key)
                .id_salt("msn-session-credential")
                .hint_text("Ваш API-ключ MSN")
                .password(true)
                .char_limit(257)
                .desired_width(ui.available_width()),
        );
        // Never leave a recoverable secret behind in a text field's undo
        // stack, including after switching providers or forgetting the key.
        if let Some(mut state) = TextEdit::load_state(ui.ctx(), input.id) {
            state.clear_undoer();
            TextEdit::store_state(ui.ctx(), input.id, state);
        }
        if input.changed() {
            self.error = None;
        }
        ui.checkbox(&mut self.msn.backup,"Заполнить пробелы из Open-Meteo")
            .on_hover_text("Если данных MSN не хватит, разрешить один запрос с координатами города в Open-Meteo. Ключ MSN туда не передаётся.");
        let valid = valid_key(&self.msn.key);
        if !valid && !self.msn.key.is_empty() {
            ui.colored_label(ui.visuals().error_fg_color,"Вставьте сам ключ без адреса и пробелов. До 256 латинских букв, цифр и символов - . _ ~");
        }
        ui.horizontal_wrapped(|ui| {
            if ui
                .add_enabled(
                    !busy && valid && !crate::testing(),
                    Button::new("Отправить в MSN"),
                )
                .clicked()
            {
                let key = self.msn.key.clone();
                let allow = self.msn.backup;
                self.request(move || {
                    refresh::finish(fetch(city.clone(), key), || refresh::open(city), allow)
                });
            }
            if ui
                .add_enabled(
                    !busy && !self.msn.key.is_empty(),
                    Button::new("Забыть ключ"),
                )
                .clicked()
            {
                self.msn.key = String::new();
                self.error = None;
            }
            if ui.add_enabled(!busy, Button::new("Назад")).clicked() {
                self.msn.target = None;
                self.error = None;
            }
        });
        if self.error.is_some() {
            ui.colored_label(ui.visuals().error_fg_color, UNAVAILABLE);
        }
        if ui
            .add_enabled(!busy, Button::new("Вернуться к Open-Meteo"))
            .on_hover_text("Забыть ключ без сетевого запроса")
            .clicked()
        {
            self.msn = Session::default();
            self.error = None;
        }
    }
}

// Fixed TLS destination, redirects disabled by the shared HTTP client. Do
// not log the request, raw response or provider-supplied error strings.
fn fetch(city: City, key: String) -> Result<Box<Snapshot>> {
    if crate::testing() || !city.valid() || !valid_key(&key) {
        return Err(UNAVAILABLE);
    }
    let path = format!(
        "/weather/overview?apikey={key}&lat={:.4}&lon={:.4}&units=C",
        city.latitude, city.longitude
    );
    let bytes = crate::http::request(
        w!("api.msn.com"),
        443,
        &path,
        "GET",
        "",
        &[],
        2 * 1024 * 1024,
    )
    .map_err(|_| UNAVAILABLE)?;
    let data = parse(&bytes).ok_or(UNAVAILABLE)?;
    Ok(Box::new(Snapshot {
        city,
        data,
        received: Local::now().timestamp(),
        from_msn: true,
    }))
}

fn local(value: &Value) -> Option<NaiveDateTime> {
    let text = value.as_str()?;
    DateTime::parse_from_rfc3339(text)
        .ok()
        .map(|d| d.naive_local())
        .or_else(|| stamp(text))
        .or_else(|| NaiveDateTime::parse_from_str(text, "%Y-%m-%dT%H:%M:%S%.f").ok())
}
fn number(v: &Value) -> Option<f32> {
    v.as_f64().map(|n| n as f32).filter(|n| n.is_finite())
}
fn percent(v: &Value) -> Option<u8> {
    number(v)
        .filter(|n| (0.0..=100.).contains(n))
        .map(|n| n.round() as u8)
}
fn day(row: &Value, time: NaiveDateTime) -> u8 {
    match row["daytime"]
        .as_str()
        .or_else(|| row["symbol"].as_str())
        .and_then(|v| v.bytes().next())
    {
        Some(b'd' | b'D') => 1,
        Some(b'n' | b'N') => 0,
        _ => u8::from((6..18).contains(&time.hour())),
    }
}

fn caption(s: &str) -> Option<u16> {
    let s = s
        .split_whitespace()
        .collect::<Vec<_>>()
        .join(" ")
        .to_lowercase();
    Some(match s.as_str() {
        "晴" | "sunny" | "clear" | "clear sky" | "ясно" | "солнечно" => 0,
        "晴间多云" | "mostly sunny" | "mainly clear" | "mostly clear" | "малооблачно" => {
            1
        }
        "多云"
        | "partly cloudy"
        | "partly sunny"
        | "scattered clouds"
        | "переменная облачность" => 2,
        "阴" | "overcast" | "cloudy" | "mostly cloudy" | "облачно" | "пасмурно" => {
            3
        }
        "雾" | "薄雾" | "沙尘暴" | "浮尘" | "扬沙" | "fog" | "foggy" | "mist" | "haze"
        | "sandstorm" | "dust" | "sand" | "туман" => 45,
        "冻雾" | "freezing fog" | "изморозь" => 48,
        "light drizzle" | "毛毛雨" | "drizzle" | "морось" => 51,
        "moderate drizzle" => 53,
        "heavy drizzle" => 55,
        "freezing drizzle" | "light freezing drizzle" | "ледяная морось" => 56,
        "heavy freezing drizzle" => 57,
        "雨夹雪"
        | "sleet"
        | "rain and snow"
        | "light rain and snow"
        | "heavy rain and snow"
        | "rain/snow"
        | "rain mixed with snow"
        | "snow and rain"
        | "wintry mix"
        | "rain and snow mix"
        | "дождь со снегом"
        | "мокрый снег" => RAIN_SNOW,
        "阵雨夹雪"
        | "rain and snow showers"
        | "light rain and snow showers"
        | "heavy rain and snow showers"
        | "rain/snow showers"
        | "sleet showers"
        | "ливень со снегом" => RAIN_SNOW_SHOWERS,
        "小雨" | "light rain" | "небольшой дождь" | "слабый дождь" => 61,
        "中雨" | "rain" | "moderate rain" | "дождь" | "умеренный дождь" => 63,
        "大雨"
        | "暴雨"
        | "heavy rain"
        | "torrential rain"
        | "very heavy rain"
        | "сильный дождь" => 65,
        "冻雨" | "freezing rain" | "light freezing rain" | "ice rain" | "ледяной дождь" => {
            66
        }
        "heavy freezing rain" => 67,
        "小雪" | "light snow" | "небольшой снег" | "слабый снег" => 71,
        "中雪" | "moderate snow" | "snow" | "снег" => 73,
        "大雪" | "heavy snow" | "сильный снег" | "снегопад" => 75,
        "米雪" | "snow grains" | "снежные зёрна" => 77,
        "阵雨"
        | "rain showers"
        | "showers"
        | "scattered showers"
        | "light rain showers"
        | "light showers"
        | "isolated showers"
        | "ливень"
        | "ливневый дождь" => 80,
        "moderate rain showers" => 81,
        "强阵雨" | "heavy rain showers" | "heavy showers" => 82,
        "阵雪"
        | "snow showers"
        | "light snow showers"
        | "snow flurries"
        | "flurries"
        | "снежные заряды" => 85,
        "强阵雪" | "heavy snow showers" => 86,
        "雷阵雨"
        | "thundershowers"
        | "thunderstorm"
        | "thunderstorms"
        | "thundershower"
        | "雷暴"
        | "thunder"
        | "scattered thunderstorms"
        | "гроза" => 95,
        "雷阵雨伴冰雹" | "thunderstorm with hail" | "гроза с градом" | "hail" | "град" => {
            96
        }
        "强雷暴" | "heavy thunderstorm" | "severe thunderstorms" | "сильная гроза" => {
            97
        }
        "雷阵雨伴大冰雹" | "thunderstorm with heavy hail" => 99,
        _ => return None,
    })
}
fn condition_code(row: &Value, extra: &Value) -> u16 {
    for value in [&row["cap"], &row["pvdrCap"], extra] {
        if let Some(c) = value.as_str().and_then(caption) {
            return c;
        }
    }
    match row["symbol"]
        .as_str()
        .and_then(|s| s.strip_prefix(['d', 'n']))
    {
        Some("0000") => 0,
        Some("1000") => 1,
        Some("2000") => 2,
        Some("3000" | "4000") => 3,
        Some("3100") => 80,
        Some("4100") => 61,
        Some("3120") => 85,
        Some("4120") => 71,
        Some("3110") => RAIN_SNOW_SHOWERS,
        Some("4110") => RAIN_SNOW,
        _ => match row["icon"].as_u64() {
            Some(1 | 28) => 0,
            Some(2 | 29) => 1,
            Some(3 | 30) => 2,
            Some(4 | 5 | 31 | 32) => 3,
            Some(19 | 46) => 61,
            Some(20 | 47) => 71,
            Some(75 | 76) => RAIN_SNOW,
            _ => 255,
        },
    }
}

fn parse(bytes: &[u8]) -> Option<Forecast> {
    let root: Value = serde_json::from_slice(bytes).ok()?;
    let body = root.pointer("/value/0/responses/0/weather/0")?;
    let c = &body["current"];
    // Some responses use UTC for the observation but local timestamps for
    // the forecast. Display the observation in the city's forecast offset.
    let raw_now = c["created"].as_str()?;
    let groups = body.pointer("/forecast/days")?.as_array()?;
    let explicit = |v: &Value| {
        DateTime::parse_from_rfc3339(v.as_str()?)
            .ok()
            .map(|t| *t.offset())
    };
    let offset = groups
        .iter()
        .take(16)
        .flat_map(|g| g["hourly"].as_array().into_iter().flatten().take(32))
        .find_map(|h| explicit(&h["valid"]))
        .or_else(|| {
            groups.iter().take(16).find_map(|g| {
                explicit(&g["daily"]["valid"])
                    .or_else(|| explicit(&g["almanac"]["sunrise"]))
                    .or_else(|| explicit(&g["almanac"]["sunset"]))
            })
        })
        .or_else(|| explicit(&c["created"]).filter(|_| !raw_now.ends_with('Z')));
    let now = match (DateTime::parse_from_rfc3339(raw_now), offset) {
        (Ok(t), Some(zone)) => t.naive_utc().checked_add_offset(zone)?,
        _ => local(&c["created"])?,
    };
    let current = Current {
        time: now.format("%Y-%m-%dT%H:%M").to_string(),
        temperature_2m: number(&c["temp"])?,
        weather_code: condition_code(c, &Value::Null),
        // Metric MSN supplies km/h. The common model stores m/s.
        wind_speed_10m: number(&c["windSpd"])? / 3.6,
        is_day: day(c, now),
        relative_humidity_2m: percent(&c["rh"]),
        apparent_temperature: number(&c["feels"]),
    };
    let mut dates = BTreeMap::new();
    let mut times = BTreeMap::new();
    for group in groups.iter().take(16) {
        let d = &group["daily"];
        if let (Some(time), Some(min), Some(max)) = (
            local(&d["valid"]).or_else(|| {
                d["valid"]
                    .as_str()?
                    .parse::<NaiveDate>()
                    .ok()?
                    .and_hms_opt(0, 0, 0)
            }),
            number(&d["tempLo"]),
            number(&d["tempHi"]),
        ) {
            let period = if d["day"].is_object() {
                &d["day"]
            } else {
                &d["night"]
            };
            let clock = |field: &str| {
                local(&group["almanac"][field])
                    .filter(|t| t.date() == time.date())
                    .map(|t| t.format("%H:%M").to_string())
            };
            let extra = observations::DayDetails {
                precip: percent(&d["day"]["precip"]).max(percent(&d["night"]["precip"])),
                uv: number(&d["uv"]).filter(|n| (0.0..=50.).contains(n)),
                sunrise: clock("sunrise"),
                sunset: clock("sunset"),
            };
            if time.date() >= now.date() && valid_temp(min) && valid_temp(max) && min <= max {
                dates.entry(time.date()).or_insert((
                    min,
                    max,
                    condition_code(period, &d["pvdrCap"]),
                    extra,
                ));
            }
        }
        for hour in group["hourly"].as_array().into_iter().flatten().take(32) {
            if let (Some(time), Some(temp)) = (local(&hour["valid"]), number(&hour["temp"])) {
                times
                    .entry(time.format("%Y-%m-%dT%H:%M").to_string())
                    .or_insert((
                        temp,
                        condition_code(hour, &Value::Null),
                        percent(&hour["precip"]),
                        day(hour, time),
                    ));
            }
        }
    }
    let mut daily = Daily::default();
    let mut details = observations::Details {
        offset: offset.map(|o| o.local_minus_utc()),
        pressure: number(&c["baro"]).filter(|x| (700.0..=1250.).contains(x)),
        clouds: percent(&c["cloudCover"]).or_else(|| percent(&c["cldCvr"])),
        visibility_m: number(&c["vis"])
            .filter(|x| (0.0..=1000.).contains(x))
            .map(|n| n * 1000.),
        ..Default::default()
    };
    for (date, (low, high, code, extra)) in dates.into_iter().take(DISPLAY_DAYS) {
        if date == now.date() {
            details.set_day(&extra);
        }
        daily.extra.push(extra);
        daily.time.push(date.to_string());
        daily.temperature_2m_min.push(low);
        daily.temperature_2m_max.push(high);
        daily.weather_code.push(code);
    }
    // The panel may still display an observed UV reading if no peak is
    // available. Keep it out of the studio daily forecast.
    if details.uv.is_none() {
        details.uv = number(&c["uv"]).filter(|n| (0.0..=50.).contains(n));
    }
    let mut hourly = Hourly {
        time: vec![],
        temperature_2m: vec![],
        weather_code: vec![],
        precipitation_probability: vec![],
        is_day: vec![],
    };
    for (time, (temp, code, prob, light)) in times.into_iter().take(DISPLAY_DAYS * 24) {
        hourly.time.push(time);
        hourly.temperature_2m.push(temp);
        hourly.weather_code.push(code);
        hourly.precipitation_probability.push(prob);
        hourly.is_day.push(light);
    }
    let hourly = (!hourly.time.is_empty()).then_some(hourly);
    let data = Forecast {
        details,
        current,
        daily,
        hourly,
    };
    data.valid().then_some(data)
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    fn fixture() -> Value {
        json!({"value":[{"responses":[{"weather":[{
            "current":{"created":"2027-01-03T00:15:00+06:00","temp":-5,"feels":-7,"rh":81,"windSpd":18,"symbol":"n0000","daytime":"n"},
            "forecast":{"days":[
                {"daily":{"valid":"2027-01-03T00:00:00+06:00","tempLo":-9,"tempHi":-2,"day":{"cap":"Light snow"}}},
                {"daily":{"valid":"2027-01-04T00:00:00+06:00","tempLo":-7,"tempHi":2,"night":{"icon":31}},
                "hourly":[
                    {"valid":"2027-01-04T01:00:00+06:00","temp":-2,"symbol":"n3100","precip":34.9},
                    {"valid":"2027-01-04T00:00:00+06:00","temp":-3,"icon":46},
                    {"valid":"2027-01-04T01:00:00+06:00","temp":45}
                ]}
            ]}
        }]}]}]})
    }
    #[test]
    fn mixed_precipitation_and_specific_captions_precede_generic_icons() {
        for (caption, symbol, expected) in [
            ("Light rain and snow", "d4110", 1001),
            ("雨夹雪", "", 1001),
            ("Light rain and snow showers", "d3110", 1002),
            ("unknown", "n3110", 1002),
            ("Light snow showers", "", 85),
            ("Freezing rain", "", 66),
            ("Heavy thunderstorm", "", 97),
            ("Thunderstorm with heavy hail", "", 99),
            ("  Light   RAIN ", "", 61),
        ] {
            let code = condition_code(
                &json!({"cap":caption,"symbol":symbol,"icon":76}),
                &Value::Null,
            );
            assert_eq!(i32::from(code), expected, "{caption}");
        }
    }

    #[test]
    fn msn_days_use_the_larger_valid_probability_and_local_almanac() {
        let mut sample = fixture();
        let body = &mut sample["value"][0]["responses"][0]["weather"][0];
        let days = &mut body["forecast"]["days"];
        days[0]["daily"]["day"]["precip"] = 15.into();
        days[0]["daily"]["night"] = json!({"precip":68});
        days[0]["daily"]["uv"] = 3.into();
        days[0]["almanac"] =
            json!({"sunrise":"2027-01-03T08:18:00+06:00","sunset":"2027-01-03T17:56:00+06:00"});
        days[1]["daily"]["night"]["precip"] = 0.into();
        let mut v = super::super::tests::fixture();
        let utc = chrono::DateTime::parse_from_rfc3339("2027-01-03T00:15:00+06:00")
            .unwrap()
            .timestamp();
        v["received"] = utc.into();
        v["data"] = json!(parse(&serde_json::to_vec(&sample).unwrap()).unwrap());
        let out = Weather::new(&v).widget_weather_at("", utc);
        assert_eq!(out["precip"], "68%");
        assert_eq!(out["uvNum"], 3.0);
        assert_eq!(out["sunrise"], "08:18");
        assert_eq!(out["sunset"], "17:56");
        assert_eq!(out["forecast"][1]["precip"], "0%");
    }

    #[test]
    fn current_uv_survives_without_confusing_it_with_the_daily_peak() {
        let mut sample = fixture();
        let body = &mut sample["value"][0]["responses"][0]["weather"][0];
        body["current"]["uv"] = json!(2.5);
        let data = parse(&serde_json::to_vec(&sample).unwrap()).unwrap();
        assert_eq!(data.details.uv, Some(2.5));
        assert_eq!(
            data.day_details(stamp(&data.current.time).unwrap().date())
                .uv,
            None
        );
    }

    #[test]
    fn normalized_times_and_units() {
        let data = parse(&serde_json::to_vec(&fixture()).unwrap()).unwrap();
        assert_eq!(data.current.time, "2027-01-03T00:15");
        assert_eq!(data.current.wind_speed_10m, 5.);
        assert_eq!(data.current.is_day, 0);
        assert_eq!(data.daily.weather_code, [71, 3]);
        let h = data.hourly.unwrap();
        assert_eq!(h.time, ["2027-01-04T00:00", "2027-01-04T01:00"]);
        assert_eq!(h.precipitation_probability, [None, Some(35)]);
        assert_eq!(h.temperature_2m, [-3., -2.]);
        assert_eq!(h.weather_code, [61, 80]);
    }
    #[test]
    fn malformed_and_out_of_range_data_rejected() {
        assert!(parse(b"{}").is_none());
        let mut data = fixture();
        data["value"][0]["responses"][0]["weather"][0]["current"]["temp"] = json!(-201);
        assert!(parse(&serde_json::to_vec(&data).unwrap()).is_none());
    }
    #[test]
    fn cached_msn_survives_failure_without_enabling_the_source() {
        let mut sample = fixture();
        sample["value"][0]["responses"][0]["weather"][0]["current"]["created"] =
            json!("2027-01-02T18:15:00Z");
        let data = parse(&serde_json::to_vec(&sample).unwrap()).unwrap();
        assert_eq!(data.current.time, "2027-01-03T00:15");
        let mut weather = Weather::new(&super::super::tests::fixture());
        let city = weather.saved.as_ref().unwrap().city.clone();
        weather.activate(Box::new(Snapshot {
            city: city.clone(),
            received: 1,
            data,
            from_msn: true,
        }));
        let cached = weather.value();
        let mut restored = Weather::new(&cached);
        assert!(restored.saved.as_ref().unwrap().from_msn);
        assert!(!restored.msn.enabled && restored.msn.key.is_empty());
        restored.msn.enabled = true;
        restored.msn.target = Some(city);
        let (tx, rx) = mpsc::channel();
        restored.pending = Some(rx);
        tx.send(Err(UNAVAILABLE)).ok();
        restored.poll();
        assert_eq!(restored.error, Some(UNAVAILABLE));
        let ctx = egui::Context::default();
        crate::style::fonts(&ctx);
        let size = vec2(350., 190.);
        let out = ctx.run_ui(
            egui::RawInput {
                screen_rect: Some(egui::Rect::from_min_size(egui::Pos2::ZERO, size)),
                ..Default::default()
            },
            |ui| {
                restored.ui(ui);
                assert!(ui.min_rect().width() <= size.x + 1.);
            },
        );
        out.drop_without_applying_deltas();
        assert!(restored.pending.is_none());
        assert_eq!(restored.value(), cached);
    }
    #[test]
    fn synthetic_key_cannot_be_restored_logged_or_sent_in_tests() {
        let mut weather = Weather::new(&super::super::tests::fixture());
        let before = weather.value();
        weather.msn.enabled = true;
        weather.msn.key = "synthetic_session_only".to_owned();
        assert!(valid_key(&weather.msn.key));
        for invalid in [
            "",
            "bad key",
            "a&x=hello",
            "test?lat=2",
            "bad%20value",
            "x\n",
        ] {
            assert!(!valid_key(invalid));
        }
        assert!(!weather.msn.safe_query(&weather.msn.key));
        let city = weather.saved.as_ref().unwrap().city.clone();
        weather.msn.target = Some(city.clone());
        assert!(matches!(
            fetch(city, weather.msn.key.clone()),
            Err(UNAVAILABLE)
        ));
        assert_eq!(before, weather.value());
        assert!(!Weather::new(&weather.value()).msn.enabled);
        assert!(weather.pending.is_none());
    }
}
