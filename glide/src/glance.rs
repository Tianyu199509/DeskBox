//! Date and time card. Local albums and optional, explicitly selected photo feeds.
use crate::style::*;
mod agenda;
mod album;
mod calendar;
#[cfg(test)]
mod calendar_tests;
mod faces;
mod feeds;
pub(crate) mod holiday;
pub(crate) use agenda::{Agenda, AgendaItem, sorted};
use chinese_lunisolar_calendar::LunisolarDate;
use chrono::{Datelike, Local, NaiveDate, Timelike};
use eframe::egui::*;
use serde::{Deserialize, Serialize};
use std::{
    path::{Path, PathBuf},
    time::Duration,
};
#[derive(Default, Serialize, Deserialize)]
#[serde(default)]
pub struct Glance {
    photos: Vec<PathBuf>,
    seconds: bool,
    lunar: bool,
    calendar: CalendarMode,
    festivals: bool,
    solar_terms: bool,
    #[serde(skip)]
    pub(crate) agenda: Agenda,
    album: album::Album,
    prefs: faces::Display,
    #[serde(skip)]
    browse: agenda::Browser,
    #[serde(skip)]
    details: calendar::Details,
}
fn lunar_label(date: NaiveDate) -> Option<String> {
    let (month, day, leap) = lunar_parts(date)?;
    let suffix = if leap {
        "  ·  дополнительный месяц"
    } else {
        ""
    };
    Some(format!(
        "Лунный календарь   ·   день {day}, месяц {}{suffix}",
        month
    ))
}
#[derive(Clone, Copy, Default, PartialEq, Eq, Serialize, Deserialize)]
pub(crate) enum CalendarMode {
    #[default]
    Gregorian,
    Auto,
    Julian,
    Chinese,
    Indian,
    Bangla,
    UmAlQura,
    Hijri,
    Japanese,
    Hebrew,
    Persian,
    Thai,
}

impl CalendarMode {
    fn title(self) -> &'static str {
        match self {
            Self::Gregorian => "Календарь",
            Self::Auto => "Авто · старый стиль",
            Self::Julian => "Старый стиль",
            Self::Chinese => "Китайский лунный",
            Self::Indian => "Индийский Шака",
            Self::Bangla => "Бенгальский",
            Self::UmAlQura => "Умм аль-Кура",
            Self::Hijri => "Хиджра",
            Self::Japanese => "Японские эры",
            Self::Hebrew => "Еврейский",
            Self::Persian => "Персидский",
            Self::Thai => "Буддийский",
        }
    }
    pub fn picker(&mut self, ui: &mut Ui, festivals: &mut bool, terms: &mut bool) {
        ui.menu_button(self.title(), |ui| {
            for value in [
                Self::Gregorian,
                Self::Auto,
                Self::Julian,
                Self::Chinese,
                Self::Indian,
                Self::Bangla,
                Self::UmAlQura,
                Self::Hijri,
                Self::Japanese,
                Self::Hebrew,
                Self::Persian,
                Self::Thai,
            ] {
                let title = if value == Self::Gregorian {
                    "Только основная дата"
                } else {
                    value.title()
                };
                if ui.selectable_value(self, value, title).clicked() && value != Self::Chinese {
                    ui.close();
                }
            }
            if *self == Self::Chinese {
                ui.separator();
                ui.checkbox(festivals, "Китайские праздники");
                ui.checkbox(terms, "Солнечные периоды")
                    .on_hover_text("Приближённая дата по пекинскому времени");
            }
        });
    }
    pub fn event(self, date: NaiveDate, festivals: bool, terms: bool) -> Option<String> {
        if self != Self::Chinese {
            return None;
        }
        let fest = festivals.then(|| festival(date)).flatten();
        let term = terms.then(|| solar_term(date)).flatten();
        match (fest, term) {
            (Some(f), Some(t)) if t != f => Some(format!("{f} · около {t}")),
            (Some(f), _) => Some(f.to_owned()),
            (_, Some(t)) => Some(format!("Солнечный период · {t} (примерно)")),
            _ => None,
        }
    }
    pub fn label(self, date: NaiveDate) -> Option<String> {
        let mode = self.resolve(calendar::LANGUAGE);
        if mode == Self::Chinese {
            return lunar_label(date);
        }
        let (day, month, year, era) = mode.parts(date)?;
        Some(format!(
            "{}   ·   {day:02}.{month:02}.{year}{era}",
            mode.title()
        ))
    }
    fn parts(self, date: NaiveDate) -> Option<(i32, i32, i32, String)> {
        use windows::Globalization::{Calendar, CalendarIdentifiers as Id};
        Some(match self {
            Self::Gregorian | Self::Auto | Self::Chinese => return None,
            Self::Julian => {
                let (d, m, y) = crate::extras::julian(date)?;
                (d, m, y, String::new())
            }
            Self::Indian | Self::Bangla => {
                let (d, m, y) = regional(date, self == Self::Bangla)?;
                (d, m, y, String::new())
            }
            _ => {
                let id = match self {
                    Self::UmAlQura => Id::UmAlQura(),
                    Self::Hijri => Id::Hijri(),
                    Self::Japanese => Id::Japanese(),
                    Self::Hebrew => Id::Hebrew(),
                    Self::Persian => Id::Persian(),
                    Self::Thai => Id::Thai(),
                    _ => return None,
                }
                .ok()?;
                let cal = Calendar::new().ok()?;
                cal.ChangeTimeZone(&"UTC".into()).ok()?;
                let ticks = (date.and_hms_opt(12, 0, 0)?.and_utc().timestamp() + 11644473600)
                    .checked_mul(10_000_000)?;
                cal.SetDateTime(windows::Foundation::DateTime {
                    UniversalTime: ticks,
                })
                .ok()?;
                cal.ChangeCalendarSystem(&id).ok()?;
                let era = if self == Self::Japanese {
                    format!(" · {}", cal.EraAsString(4).ok()?)
                } else {
                    String::new()
                };
                (cal.Day().ok()?, cal.Month().ok()?, cal.Year().ok()?, era)
            }
        })
    }
}

// Indian national calendar and the revised civil calendar of Bangladesh.
fn regional(date: NaiveDate, bangla: bool) -> Option<(i32, i32, i32)> {
    let leap = |y| NaiveDate::from_ymd_opt(y, 2, 29).is_some();
    let start = |y| {
        if bangla {
            NaiveDate::from_ymd_opt(y, 4, 14)
        } else {
            NaiveDate::from_ymd_opt(y, 3, if leap(y) { 21 } else { 22 })
        }
    };
    let year = date.year() - i32::from(date < start(date.year())?);
    let mut days = (date - start(year)?).num_days() as i32;
    let mut months = [31, 31, 31, 31, 31, 31, 30, 30, 30, 30, 30, 30];
    if bangla {
        months[10] = 29 + i32::from(leap(year + 1));
    } else {
        months[0] = 30 + i32::from(leap(year));
    }
    for (m, len) in months.into_iter().enumerate() {
        if days < len {
            return Some((days + 1, m as i32 + 1, year - if bangla { 593 } else { 78 }));
        }
        days -= len;
    }
    None
}

// GlanceFestivalService.GetChineseDate, DeskBox 1.6.5 (© 2026 Tianyu Zhu,
// GPL-3.0-only). Calendar compatibility dates, not astronomical predictions.
// In chinese-lunisolar-calendar 0.2.5 these two non-leap months begin a day
// later and have 29 days. The following month starts on the same date.
fn lunar_correction(year: i32) -> Option<(NaiveDate, u8)> {
    let (month, day, lunar_month) = match year {
        2089 => (9, 4, 8),
        2097 => (8, 7, 7),
        _ => return None,
    };
    Some((NaiveDate::from_ymd_opt(year, month, day)?, lunar_month))
}

pub(crate) fn lunar_parts(date: NaiveDate) -> Option<(u8, u8, bool)> {
    if let Some((start, lunar_month)) = lunar_correction(date.year()) {
        let offset = (date - start).num_days();
        if (0..30).contains(&offset) {
            return Some((lunar_month, offset as u8 + 1, false));
        }
    }

    let lunar = LunisolarDate::from_date(date).ok()?;
    let month = lunar.to_lunar_month();
    Some((
        month.to_u8(),
        lunar.to_lunar_day().to_u8(),
        month.is_leap_month(),
    ))
}

// Validate an exact calendar date before any repeat policy (short months
// or leap-month fallback). The editor must not accept a day from a different month.
pub(crate) fn lunar_date(year: i32, month: u32, day: u32, leap: bool) -> Option<NaiveDate> {
    if !(1..=12).contains(&month) || !(1..=30).contains(&day) {
        return None;
    }
    let m = month as u8;
    let first = if !leap
        && let Some((start, adjusted)) = lunar_correction(year)
        && adjusted == m
    {
        start
    } else {
        LunisolarDate::from_ymd(year.try_into().ok()?, m, leap, 1)
            .ok()?
            .to_naive_date()
    };
    let solar = first.checked_add_days(chrono::Days::new(u64::from(day - 1)))?;
    (lunar_parts(solar)? == (m, day as u8, leap)).then_some(solar)
}

fn lunar_key(date: NaiveDate) -> Option<(u8, u8)> {
    let (month, day, leap) = lunar_parts(date)?;
    (!leap).then_some((month, day))
}

fn qingming_day(year: i32) -> u32 {
    let short = year % 100;
    let c = if year < 2000 { 5.59 } else { 4.81 };
    ((short as f64 * 0.2422 + c).floor() as i32 - short / 4) as u32
}

fn festival(date: NaiveDate) -> Option<&'static str> {
    if date.month() == 4 && date.day() == qingming_day(date.year()) {
        return Some("Цинмин");
    }
    let (month, day, leap) = lunar_parts(date)?;
    match (!leap).then_some((month, day)) {
        Some((1, 1)) => Some("Китайский Новый год"),
        Some((1, 15)) => Some("Праздник фонарей"),
        Some((5, 5)) => Some("Праздник драконьих лодок"),
        Some((7, 7)) => Some("Циси"),
        Some((7, 15)) => Some("Чжунъюань"),
        Some((8, 15)) => Some("Праздник середины осени"),
        Some((9, 9)) => Some("Праздник двойной девятки"),
        Some((12, 8)) => Some("Лаба"),
        _ if lunar_key(date.succ_opt()?) == Some((1, 1)) => Some("Канун китайского Нового года"),
        _ => None,
    }
}

// Mathematical reference: A. K. Ibraheem & A. H. Salah, Iraqi Journal of
// Science 59(4B), 2150–2158 (2018), equations 20–29 and the corrections
// after (30). https://doi.org/10.24996/ijs.2018.59.4B.20
// Article: https://creativecommons.org/licenses/by/4.0/ . Original Rust
// implementation for UTC+8 calendar dates. We convert true longitude to
// apparent longitude and use only the solar terms, not Venus's position.
fn solar_sector(days_from_j2000: f64) -> usize {
    // Orbital elements in degrees, centuries from JD 2415020.0 (1900).
    let t = 1. + days_from_j2000 / 36525.;
    let mean = 279.69668 + t * (36000.76892 + 0.0003025 * t);
    let anomaly = (358.47583 + t * (35999.04975 - t * (0.000150 + t * 0.0000033))).to_radians();
    let center = (1.91946 - t * (0.004789 + 0.000014 * t)) * anomaly.sin()
        + (0.020094 - 0.0001 * t) * (2. * anomaly).sin()
        + 0.000293 * (3. * anomaly).sin();
    let venus = 0.00134 * (153.23 + 22518.7541 * t).to_radians().cos()
        + 0.00154 * (216.57 + 45037.5082 * t).to_radians().cos();
    let jupiter = 0.002 * (312.69 + 32964.3577 * t).to_radians().cos();
    let moon = 0.00179
        * (350.74 + t * (445267.1142 - 0.00144 * t))
            .to_radians()
            .sin();
    let long_period = 0.00178 * (231.19 + 20.2 * t).to_radians().sin();
    let geometric = mean + center + venus + jupiter + moon + long_period;
    let node = (125.04 - 0.052954 * days_from_j2000).to_radians();
    let apparent = geometric - 0.00569 - 0.00478 * node.sin();
    (apparent.rem_euclid(360.) / 15.).floor() as usize % 24
}

// Approximate at successive local midnights (UTC+8). A crossing of a
// multiple of 15 degrees starts a term. This is not a precise ephemeris.
fn solar_term(date: NaiveDate) -> Option<&'static str> {
    const NAMES: [&str; 24] = [
        "Весеннее равноденствие",
        "Цинмин",
        "Хлебные дожди",
        "Начало лета",
        "Малое изобилие",
        "Колошение хлебов",
        "Летнее солнцестояние",
        "Малая жара",
        "Большая жара",
        "Начало осени",
        "Конец жары",
        "Белые росы",
        "Осеннее равноденствие",
        "Холодные росы",
        "Выпадение инея",
        "Начало зимы",
        "Малые снега",
        "Большие снега",
        "Зимнее солнцестояние",
        "Малые холода",
        "Большие холода",
        "Начало весны",
        "Дождевая вода",
        "Пробуждение насекомых",
    ];
    if !(1901..=2100).contains(&date.year()) {
        return None;
    }
    // DeskBox gives Qingming an explicit calendar date. Avoid a second label when the approximation falls on a different day.
    if date.month() == 4 && date.day() == qingming_day(date.year()) {
        return Some(NAMES[1]);
    }
    let days = (date - NaiveDate::from_ymd_opt(2000, 1, 1)?).num_days() as f64 - 20. / 24.;
    let next = solar_sector(days + 1.);
    (next != 1 && solar_sector(days) != next).then(|| NAMES[next])
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn chinese_festivals_and_estimated_terms() {
        let d = NaiveDate::from_ymd_opt(2024, 2, 10).unwrap();
        assert_eq!(festival(d), Some("Китайский Новый год"));
        assert_eq!(
            festival(d.pred_opt().unwrap()),
            Some("Канун китайского Нового года")
        );
        assert_eq!(
            d.with_ordinal(1)
                .unwrap()
                .iter_days()
                .take(366)
                .filter_map(solar_term)
                .count(),
            24
        );
        assert_eq!(
            solar_term(NaiveDate::from_ymd_opt(2024, 3, 20).unwrap()),
            Some("Весеннее равноденствие")
        );
    }
    #[test]
    fn regional_year_start_and_leap_days() {
        for (y, m, d, b, year) in [
            (2024, 3, 21, false, 1946),
            (2025, 3, 22, false, 1947),
            (2024, 4, 14, true, 1431),
        ] {
            let day = NaiveDate::from_ymd_opt(y, m, d).unwrap();
            assert_eq!(regional(day, b), Some((1, 1, year)));
            assert_eq!(
                regional(day.pred_opt().unwrap(), b),
                Some((30, 12, year - 1))
            );
        }
    }
    #[test]
    fn new_moon() {
        assert_eq!(
            lunar_label(NaiveDate::from_ymd_opt(2024, 2, 10).unwrap()).as_deref(),
            Some("Лунный календарь   ·   день 1, месяц 1")
        );
    }
}
