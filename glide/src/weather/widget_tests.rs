use super::*;
use serde_json::json;

fn fresh() -> Value {
    let mut v = super::tests::fixture();
    v["received"] = Local::now().timestamp().into();
    v["city"]["name"] = "Тест".into();
    v["city"]["alias"] = "Дом".into();
    v["data"]["current"]["wind_speed_10m"] = 5.into();
    v["data"]["current"]["temperature_2m"] = json!(-0.5);
    v["data"]["current"]["apparent_temperature"] = json!(-2.75);
    v["data"]["current"]["relative_humidity_2m"] = 65.into();
    v["data"]["details"] =
        json!({"precipitation_mm":1.8,"uv":5.5,"sunrise":"05:44","sunset":"18:35"});
    v
}

#[test]
fn studio_reads_only_the_requested_saved_city_and_has_no_side_effects() {
    let mut v = fresh();
    let mut other = fresh();
    other["city"] = json!({"name":"Озёрск","latitude":23.4567,"longitude":32.1123});
    v["cities"] = json!([other]);
    let w = Weather::new(&v);
    let before = w.value();
    let out = w.widget_weather(" AuTo ");
    assert_eq!(out["city"], "Дом");
    assert_eq!(w.widget_weather(" тест "), out);
    assert_eq!(w.widget_weather("ДОМ"), out);
    assert_eq!(w.widget_weather("озёрск")["city"], "Озёрск");
    for city in ["Нет такого", "52,13", "Озёр"] {
        let missing = w.widget_weather(city);
        assert_eq!(missing["status"], "error");
        assert_eq!(missing["hasData"], false);
        assert_eq!(missing["forecast"], json!([]));
        assert!(!missing.to_string().contains("Дом"));
    }
    for private in [
        "latitude",
        "longitude",
        "Озёрск",
        "23.4567",
        "admin1",
        "country",
        "apikey",
        "from_msn",
        "received",
    ] {
        assert!(!out.to_string().contains(private));
    }
    assert!(w.pending.is_none());
    assert_eq!(w.value(), before);
}

#[test]
fn script_numbers_and_text_tokens_do_not_inherit_panel_units() {
    let mut w = Weather::new(&fresh());
    w.units.fahrenheit = true;
    w.units.wind = Wind::Mph;
    let out = w.widget_weather("");
    assert_eq!(out["hasData"], true);
    assert_eq!(out["status"], "ok");
    assert_eq!(out["temp"], "0");
    assert_eq!(out["tempNum"], -0.5);
    assert_eq!(out["tempText"], "0°C");
    assert_eq!(out["feelsLikeNum"], -2.75);
    assert_eq!(out["feelsLikeText"], "-3°C");
    assert_eq!(out["humidityNum"], 65);
    assert_eq!(out["windSpeedKmh"], 18.0);
    assert_eq!(out["precip"], "—");
    assert!(out.get("precipNum").is_none());
    assert_eq!(out["sunrise"], "05:44");
    assert_eq!(out["sunset"], "18:35");
    assert_eq!(out["uvNum"], 5.5);
    assert_eq!(out["icon"], "⛅");
    assert_eq!(out["glyph"], "\u{e753}");
    assert_eq!(out["weatherCode"], 2);
    assert_eq!(out["isDay"], true);
    assert_eq!(out["range"], "6° ~ 17°");
    assert_eq!(out["weatherText"], out["condition"]);
    assert_eq!(out["maxTemp"], out["high"]);
    assert_eq!(out["name"], out["city"]);
    assert_eq!(out["updatedAt"].as_str().unwrap().len(), 5);
}

#[test]
fn open_meteo_forecast_keeps_dates_and_percentages_aligned_after_gaps() {
    let mut v = fresh();
    let d = &mut v["data"];
    d["current"]["precipitation"] = json!(2.5);
    d["daily"] = json!({"time":["2026-09-06","2026-09-07","2026-09-08","2026-09-09","2026-09-10"],
        "temperature_2m_min":[4,6,null,-3,1],"temperature_2m_max":[7,17,8,7,9],
        "weather_code":[3,0,45,61,73],"precipitation_probability_max":[99,0,71,82,105],
        "sunrise":[null,"2026-09-07T05:10"],"uv_index_max":[null,6]});
    let data = observations::parse(&serde_json::to_vec(d).unwrap()).unwrap();
    *d = json!(data);
    let w = Weather::new(&v);
    let out = Weather::new(&w.value()).widget_weather("");
    assert_eq!(out["precip"], "0%");
    assert_eq!(out["precipNum"], 0);
    assert_eq!(out["sunrise"], "05:10");
    let rows = out["forecast"].as_array().unwrap();
    assert_eq!(rows.len(), 3);
    assert_eq!(rows[0]["weekday"], "Сегодня");
    assert_eq!(
        rows[1],
        json!({"id":"weather-day-1","date":"2026-09-09","shortDate":"09-09","weekday":"ср",
        "high":"7","low":"-3","range":"-3° ~ 7°","condition":condition(61),"icon":"🌧️","precip":"82%"})
    );
    assert_eq!(rows[2]["precip"], "—");
    assert!(
        w.saved
            .unwrap()
            .city
            .forecast_path()
            .contains("precipitation_probability_max")
    );
}

#[test]
fn a_missing_today_does_not_promote_tomorrow_to_today() {
    let mut v = fresh();
    v["data"]["current"]["time"] = "2026-09-06T22:00".into();
    v["data"]["current"]["is_day"] = 0.into();
    v["data"]["current"]["weather_code"] = 0.into();
    let out = Weather::new(&v).widget_weather("");
    assert_eq!(out["high"], "—");
    assert_eq!(out["low"], "—");
    assert_eq!(out["range"], "—");
    assert_eq!(out["icon"], "🌙");
    assert_eq!(out["forecast"][0]["weekday"], "пн");
    assert!(out.get("highNum").is_none());
}

#[test]
fn stale_observations_are_marked_and_expired_days_are_removed() {
    let w = Weather::new(&super::tests::fixture());
    let out = w.widget_weather("");
    assert_eq!(out["status"], "stale");
    assert_eq!(out["hasData"], true);
    assert_eq!(out["forecast"], json!([]));
    assert_eq!(out["range"], "—");
    assert_eq!(out["sunrise"], "--:--");
}

#[test]
fn week_rolls_at_city_midnight_including_all_daily_fields() {
    let mut v = fresh();
    let mut raw = v["data"].clone();
    let utc = chrono::DateTime::parse_from_rfc3339("2026-09-07T23:59:00+05:30")
        .unwrap()
        .timestamp();
    raw["utc_offset_seconds"] = 19800.into();
    raw["current"]["time"] = "2026-09-07T23:59".into();
    raw["daily"] = json!({"time":(7..=13).map(|d|format!("2026-09-{d:02}")).collect::<Vec<_>>(),
        "temperature_2m_min":[5,3,7,6,6,2,1],"temperature_2m_max":[17,15,12,16,15,13,16],
        "weather_code":[0,3,61,73,3,3,0],"precipitation_probability_max":[5,66,79,81,1,3,0],
        "sunrise":["2026-09-07T05:10","2026-09-08T05:12"],"uv_index_max":[2,7]});
    v["received"] = utc.into();
    v["data"] = json!(observations::parse(&serde_json::to_vec(&raw).unwrap()).unwrap());
    let w = Weather::new(&v);
    assert_eq!(
        w.widget_weather_at("auto", utc)["forecast"]
            .as_array()
            .unwrap()
            .len(),
        7
    );
    let next = w.widget_weather_at("", utc + 60);
    assert_eq!(next["forecast"].as_array().unwrap().len(), 6);
    assert_eq!(next["forecast"][0]["date"], "2026-09-08");
    assert_eq!(next["forecast"][0]["weekday"], "Сегодня");
    assert_eq!(next["sunrise"], "05:12");
    assert_eq!(next["precip"], "66%");
    assert_eq!(next["uvNum"], 7.0);
    assert_eq!(next["high"], "15");
    assert_eq!(next["low"], "3");
    assert_eq!(w.widget_weather_at("", utc + 10800)["status"], "stale");
}

#[test]
fn ambiguous_names_and_invalid_optional_columns_do_not_leak_the_active_city() {
    let mut v = fresh();
    let mut other = fresh();
    other["city"]["latitude"] = 43.into();
    other["city"]["alias"] = "Поездка".into();
    v["cities"] = json!([other]);
    let w = Weather::new(&v);
    assert_eq!(w.widget_weather("Тест")["status"], "error");
    assert_eq!(w.widget_weather("поездка")["city"], "Поездка");
    let mut v = fresh();
    for extra in [
        json!([{}]),
        json!([{},{"precip":101},{}]),
        json!([{"sunrise":"25:90"},{},{}]),
    ] {
        v["data"]["daily"]["extra"] = extra;
        assert!(Weather::new(&v).saved.is_none());
    }
}
