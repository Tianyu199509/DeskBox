//! Time-zone functions used by flat widget expressions. Shift the UTC instant
//! first, then resolve the zone's offset at that instant, including DST.
use super::runtime::{number, text};
use chrono::{DateTime, Datelike, FixedOffset, Local, TimeDelta, Timelike, Utc};
use chrono_tz::Tz;
use serde::Deserialize;
use serde_json::Value;
use std::{collections::BTreeMap, sync::OnceLock};

pub(super) const NAMES: &[&str] = &[
    "tz",
    "tzDiffLabel",
    "tzShortDiff",
    "tzWorkState",
    "tzCity",
    "tzHourFloat",
    "tzDayPhase",
    "tzSolarProgress",
    "tzFloorHour",
];

#[derive(Deserialize)]
struct Catalog {
    locales: Vec<String>,
    words: Vec<[String; 6]>,
    cities: BTreeMap<String, Vec<String>>,
    windows: BTreeMap<String, String>,
}
fn catalog() -> &'static Catalog {
    static DATA: OnceLock<Catalog> = OnceLock::new();
    DATA.get_or_init(|| {
        serde_json::from_str(include_str!("../../assets/zones.json")).expect("zone catalog")
    })
}
fn locale_id(locale: &str) -> usize {
    let data = catalog();
    data.locales
        .iter()
        .position(|s| s.eq_ignore_ascii_case(locale))
        .or_else(|| {
            let lang = locale.split(['-', '_']).next()?;
            data.locales.iter().position(|s| {
                s.split('-')
                    .next()
                    .is_some_and(|v| v.eq_ignore_ascii_case(lang))
            })
        })
        .unwrap_or(0)
}
pub(super) fn city(zone: &str, locale: &str) -> String {
    if zone.eq_ignore_ascii_case("utc") {
        return "UTC".into();
    }
    catalog()
        .cities
        .iter()
        .find(|(k, _)| k.eq_ignore_ascii_case(zone))
        .map_or_else(|| zone.to_owned(), |(_, v)| v[locale_id(locale)].clone())
}
fn fixed(zone: &str) -> Option<FixedOffset> {
    let raw = zone
        .get(..3)
        .filter(|v| v.eq_ignore_ascii_case("UTC"))
        .map_or(zone, |_| zone[3..].trim());
    let sign = match raw.as_bytes().first()? {
        b'+' => 1,
        b'-' => -1,
        _ => return None,
    };
    let (h, m) = raw[1..].split_once(':').unwrap_or((&raw[1..], "0"));
    let hours: i32 = h.parse().ok()?;
    let mins: i32 = m.parse().ok()?;
    if !(0..=14).contains(&hours) || !(0..60).contains(&mins) || hours == 14 && mins != 0 {
        return None;
    }
    FixedOffset::east_opt(sign * (hours * 3600 + mins * 60))
}
fn at(zone: &str, t: DateTime<Utc>) -> DateTime<FixedOffset> {
    let zone = zone.trim();
    if zone.is_empty() || zone.eq_ignore_ascii_case("local") {
        return t.with_timezone(&Local).fixed_offset();
    }
    if let Some(fixed) = fixed(zone) {
        return t.with_timezone(&fixed);
    }
    let zone = catalog()
        .windows
        .iter()
        .find(|(k, _)| k.eq_ignore_ascii_case(zone))
        .map_or(zone, |(_, s)| s.as_str());
    let tz = zone
        .parse::<Tz>()
        .ok()
        .or_else(|| {
            chrono_tz::TZ_VARIANTS
                .iter()
                .find(|v| v.name().eq_ignore_ascii_case(zone))
                .copied()
        })
        .unwrap_or(chrono_tz::UTC);
    t.with_timezone(&tz).fixed_offset()
}
fn clock_minutes(s: &str) -> Option<u32> {
    let trimmed = s.trim();
    let (hh, mm) = trimmed.split_once(':').unwrap_or((trimmed, "0"));
    let h = hh.parse::<u32>().ok()?;
    let m = mm.parse::<u32>().ok()?;
    (h <= 23 && m <= 59).then_some(h * 60 + m)
}
pub(super) fn schedule(s: &str) -> (u32, u32) {
    s.split_once('-')
        .and_then(|(l, r)| clock_minutes(l).zip(clock_minutes(r)))
        .filter(|(l, r)| l < r)
        .unwrap_or((540, 1080))
}
fn display(t: DateTime<FixedOffset>, pattern: &str) -> String {
    let pattern = pattern.trim();
    if pattern.is_empty() || pattern.len() > 32 {
        return t.format("%H:%M").to_string();
    }
    let mut raw = pattern;
    let mut result = String::new();
    while let Some(c) = raw.chars().next() {
        if c == '\'' || c == '"' {
            let Some((literal, tail)) = raw[1..].split_once(c) else {
                return t.format("%H:%M").to_string();
            };
            result.push_str(literal);
            raw = tail;
            continue;
        }
        if let Some((token, fmt)) = [
            ("yyyy", "%Y"),
            ("yyy", "%Y"),
            ("yy", "%y"),
            ("MMMM", "%B"),
            ("MMM", "%b"),
            ("MM", "%m"),
            ("M", "%-m"),
            ("dddd", "%A"),
            ("ddd", "%a"),
            ("dd", "%d"),
            ("d", "%-d"),
            ("HH", "%H"),
            ("H", "%-H"),
            ("hh", "%I"),
            ("h", "%-I"),
            ("mm", "%M"),
            ("m", "%-M"),
            ("ss", "%S"),
            ("s", "%-S"),
            ("tt", "%p"),
            ("zzz", "%:z"),
            ("fff", "%3f"),
        ]
        .into_iter()
        .find(|(token, _)| raw.starts_with(token))
        {
            let wd = t.weekday().num_days_from_monday() as usize;
            result.push_str(&match token {
                "dddd" => [
                    "понедельник",
                    "вторник",
                    "среда",
                    "четверг",
                    "пятница",
                    "суббота",
                    "воскресенье",
                ][wd]
                    .to_owned(),
                "ddd" => ["пн", "вт", "ср", "чт", "пт", "сб", "вс"][wd].to_owned(),
                "MMMM" => [
                    "января",
                    "февраля",
                    "марта",
                    "апреля",
                    "мая",
                    "июня",
                    "июля",
                    "августа",
                    "сентября",
                    "октября",
                    "ноября",
                    "декабря",
                ][t.month0() as usize]
                    .to_owned(),
                "MMM" => [
                    "янв", "фев", "мар", "апр", "май", "июн", "июл", "авг", "сен", "окт", "ноя",
                    "дек",
                ][t.month0() as usize]
                    .to_owned(),
                _ => t.format(fmt).to_string(),
            });
            raw = &raw[token.len()..];
        } else {
            result.push(c);
            raw = &raw[c.len_utf8()..];
        }
    }
    result
}
fn diff(
    t: DateTime<FixedOffset>,
    local: DateTime<FixedOffset>,
    short: bool,
    locale: &str,
) -> String {
    let [ahead, behind, same, today, prev, next] = &catalog().words[locale_id(locale)];
    let minutes = (t.offset().local_minus_utc() - local.offset().local_minus_utc()) / 60;
    let day = match t.date_naive().cmp(&local.date_naive()) {
        std::cmp::Ordering::Less => prev,
        std::cmp::Ordering::Equal => today,
        std::cmp::Ordering::Greater => next,
    };
    let label = if minutes == 0 {
        same.clone()
    } else {
        let prefix = match (short, minutes > 0) {
            (true, true) => "+".to_owned(),
            (true, false) => "-".to_owned(),
            (false, true) => format!("{ahead} "),
            (false, false) => format!("{behind} "),
        };
        let h = (minutes.abs() as f64 / 60. * 100.).round() / 100.;
        let unit = if locale_id(locale) == 9 { " ч" } else { "h" };
        format!("{prefix}{h}{unit}")
    };
    format!("{label} · {day}")
}

pub(super) fn call(name: &str, args: &[Value], now: DateTime<Utc>, locale: &str) -> Value {
    let Some(&func) = NAMES.iter().find(|s| s.eq_ignore_ascii_case(name)) else {
        return Value::Null;
    };
    let zone = args.first().map(text).unwrap_or_else(|| "UTC".into());
    if func == "tzCity" {
        return city(zone.trim(), locale).into();
    }
    let has_format = matches!(func, "tz" | "tzWorkState");
    let numeric_second = args.len() == 2 && args.get(1).and_then(number).is_some();
    let shift_slot = if has_format && !numeric_second { 2 } else { 1 };
    let offset = args
        .get(shift_slot)
        .and_then(number)
        .filter(|n| n.is_finite() && n.abs() <= 720.)
        .unwrap_or_default();
    let instant = now
        .checked_add_signed(TimeDelta::milliseconds((offset * 3_600_000.).round() as i64))
        .unwrap_or(now);
    let t = at(&zone, instant);
    let param = if has_format && !numeric_second {
        args.get(1).map(text).unwrap_or_default()
    } else {
        String::new()
    };
    let minutes = t.hour() * 60 + t.minute();
    let hour = (t.num_seconds_from_midnight() as f64 / 3600.).min(23.999722);
    match func {
        "tz" => display(t, &param).into(),
        "tzDiffLabel" | "tzShortDiff" => diff(
            t,
            instant.with_timezone(&Local).fixed_offset(),
            func == "tzShortDiff",
            locale,
        )
        .into(),
        "tzHourFloat" => Value::from(hour),
        "tzFloorHour" => t.hour().into(),
        "tzWorkState" => {
            let (start, end) = schedule(&param);
            if (start..end).contains(&minutes) {
                "work"
            } else if (420..1320).contains(&minutes) {
                "edge"
            } else {
                "sleep"
            }
            .into()
        }
        "tzDayPhase" => match t.hour() {
            5..=6 => "dawn",
            7..=16 => "day",
            17..=18 => "dusk",
            _ => "night",
        }
        .into(),
        "tzSolarProgress" => {
            let progress = if hour >= 19. {
                (hour - 19.) / 10.
            } else if hour < 5. {
                (hour + 5.) / 10.
            } else {
                (hour - 6.) / 12.
            };
            Value::from(progress.clamp(0., 1.))
        }
        _ => Value::Null,
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    use chrono::TimeZone;
    use serde_json::json;
    fn utc(month: u32, d: u32, h: u32, m: u32) -> DateTime<Utc> {
        Utc.with_ymd_and_hms(2026, month, d, h, m, 0).unwrap()
    }
    #[test]
    fn dst_gaps_ambiguous_hour_and_fixed_offsets() {
        let ny = [json!("America/New_York"), json!("HH:mm zzz")];
        assert_eq!(call("tz", &ny, utc(3, 8, 6, 59), "ru-RU"), "01:59 -05:00");
        assert_eq!(call("tz", &ny, utc(3, 8, 7, 0), "ru-RU"), "03:00 -04:00");
        for (hour, wall) in [(5, "01:30 -04:00"), (6, "01:30 -05:00")] {
            assert_eq!(call("tz", &ny, utc(11, 1, hour, 30), "ru-RU"), wall);
        }
        let t = utc(6, 1, 6, 0);
        for (zone, wall) in [
            ("Australia/Lord_Howe", "16:30"),
            ("Asia/Kolkata", "11:30"),
            ("Asia/Kathmandu", "11:45"),
            ("Mars/Missing", "06:00"),
            ("UTC-04:30", "01:30"),
            ("Russian Standard Time", "09:00"),
        ] {
            assert_eq!(call("tz", &[Value::from(zone)], t, "ru-RU"), wall, "{zone}");
        }
        assert_eq!(
            call("tz", &[json!("UTC"), json!("yyyy")], t, "ru-RU"),
            "2026"
        );
        assert_eq!(
            call("tz", &[json!("UTC"), json!("HHmm")], t, "ru-RU"),
            "0600"
        );
    }
    #[test]
    fn scrubbing_work_phases_and_day_crossings() {
        let t = utc(6, 1, 12, 0);
        assert_eq!(
            call("tzHourFloat", &[json!("UTC"), json!(0.5)], t, "ru"),
            12.5
        );
        assert_eq!(
            call(
                "tzFloorHour",
                &[json!("UTC"), json!(2.5)],
                utc(6, 1, 22, 45),
                "ru"
            ),
            1
        );
        assert_eq!(
            call("tzDayPhase", &[json!("UTC"), json!(6)], t, "ru"),
            "dusk"
        );
        assert_eq!(
            call(
                "tzWorkState",
                &[json!("UTC"), json!("08:30-16:00"), json!(4)],
                t,
                "ru"
            ),
            "edge"
        );
        assert_eq!(
            call("tzWorkState", &[json!("UTC"), json!(-6)], t, "ru"),
            "sleep"
        );
        assert_eq!(
            call("tzWorkState", &[json!("UTC"), json!("09-18")], t, "ru"),
            "work"
        );
        assert_eq!(call("tzSolarProgress", &[json!("UTC")], t, "ru"), 0.5);
        let evening = utc(6, 1, 22, 0);
        assert_eq!(
            diff(
                at("Asia/Tokyo", evening),
                evening.fixed_offset(),
                true,
                "en-US"
            ),
            "+9h · tomorrow"
        );
        assert_eq!(
            diff(
                at("Asia/Kolkata", evening),
                evening.fixed_offset(),
                false,
                "ru-RU"
            ),
            "впереди 5.5 ч · завтра"
        );
    }
    #[test]
    fn city_lexicon_and_iana_aliases() {
        assert_eq!(city("Asia/Tokyo", "ru"), "Токио");
        assert_eq!(city("Europe/Moscow", "en-US"), "Moscow");
        assert_eq!(city("Asia/Tokyo", "nonexistent"), "Tokyo");
        assert_eq!(city("local", "ru"), "Местное");
        assert_eq!(catalog().cities.len(), 25);
        for labels in catalog().cities.values() {
            assert_eq!(labels.len(), catalog().locales.len())
        }
        for value in catalog().windows.values() {
            assert!(value.parse::<Tz>().is_ok(), "{value}")
        }
    }
}
