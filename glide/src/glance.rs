//! Date and time card. Photos are loaded from explicit local selections only.
use crate::style::*;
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
    loaded: Option<(usize, Option<TextureHandle>)>,
}
fn lunar_label(date: NaiveDate) -> Option<String> {
    let lunar = LunisolarDate::from_date(date).ok()?;
    let m = lunar.to_lunar_month();
    let day = lunar.to_lunar_day().to_u8();
    let suffix = if m.is_leap_month() {
        "  ·  дополнительный месяц"
    } else {
        ""
    };
    Some(format!(
        "Лунный календарь   ·   день {day}, месяц {}{suffix}",
        m.to_u8()
    ))
}
fn photo(ctx: &Context, path: &Path) -> Option<TextureHandle> {
    if !path.is_absolute()
        || path.to_string_lossy().starts_with(['\\', '/'])
        || path.metadata().ok()?.len() > 32 << 20
    {
        return None;
    }
    let mut limits = image::Limits::default();
    limits.max_alloc = Some(96 << 20);
    limits.max_image_height = Some(7500);
    limits.max_image_width = Some(7500);
    let mut reader = image::ImageReader::open(path).ok()?;
    reader.limits(limits);
    let p = reader.decode().ok()?.thumbnail(1200, 850).into_rgba8();
    Some(ctx.load_texture(
        "glance",
        ColorImage::from_rgba_unmultiplied([p.width() as usize, p.height() as usize], &p),
        TextureOptions::LINEAR,
    ))
}
impl Glance {
    pub fn ui(&mut self, ui: &mut Ui) {
        const MONTHS: [&str; 12] = [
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
        ];
        let now = Local::now();
        let weekday = [
            "Понедельник",
            "Вторник",
            "Среда",
            "Четверг",
            "Пятница",
            "Суббота",
            "Воскресенье",
        ][now.weekday().num_days_from_monday() as usize];
        let label = format!("{weekday}, {} {}", now.day(), MONTHS[now.month0() as usize]);
        let clock = now
            .format(if self.seconds { "%H:%M:%S" } else { "%H:%M" })
            .to_string();
        let hour = now.hour();
        let greeting = match hour {
            5..=11 => "Доброе утро",
            12..=17 => "Добрый день",
            18..=22 => "Добрый вечер",
            _ => "Доброй ночи",
        };
        let h = (ui.available_height() - 44.).clamp(130., 420.);
        let (r, _) = ui.allocate_exact_size(vec2(ui.available_width(), h), Sense::hover());
        let paint = ui.painter();
        paint.rect_filled(r, 21, well(ui));
        let idx = (now.timestamp().unsigned_abs() / 300) as usize % self.photos.len().max(1);
        if !crate::testing() && self.loaded.as_ref().map(|x| x.0) != Some(idx) {
            self.loaded = Some((idx, self.photos.get(idx).and_then(|p| photo(ui.ctx(), p))));
        }
        let mut fg = ui.visuals().text_color();
        if let Some((_, Some(tex))) = &self.loaded {
            let sz = tex.resolution_vec2();
            let ratio = (r.width() / sz.x).max(r.height() / sz.y);
            let uv = Rect::from_center_size(pos2(0.5, 0.5), r.size() / sz / ratio);
            paint.image(tex.id(), r, uv, Color32::WHITE);
            paint.rect_filled(r, 0, Color32::from_black_alpha(126));
            fg = Color32::WHITE;
        }
        let t = r.center();
        let scale = (h / 235.).clamp(0.58, 1.3).min(r.width() / 350.);
        paint.text(
            t - vec2(0., 72. * scale),
            Align2::CENTER_CENTER,
            greeting,
            bold(20. * scale),
            fg,
        );
        paint.text(
            t - vec2(0., 18. * scale),
            Align2::CENTER_CENTER,
            clock,
            bold(60. * scale),
            fg,
        );
        paint.text(
            t + vec2(0., 36. * scale),
            Align2::CENTER_CENTER,
            label,
            bold(20. * scale),
            fg,
        );
        if self.lunar && self.calendar == CalendarMode::Gregorian {
            self.calendar = CalendarMode::Chinese;
        }
        let foot = self.calendar.label(now.date_naive()).unwrap_or_else(|| {
            format!("Неделя {}   ·   {} год", now.iso_week().week(), now.year())
        });
        let event = self
            .calendar
            .event(now.date_naive(), self.festivals, self.solar_terms);
        let font = FontId::proportional(14. * scale);
        paint.text(
            t + vec2(0., 70. * scale),
            Align2::CENTER_CENTER,
            ellipsis(ui, &foot, font.clone(), r.width() - 12.),
            font.clone(),
            fg,
        );
        if let Some(event) = event {
            paint.text(
                t + vec2(0., 93. * scale),
                Align2::CENTER_CENTER,
                ellipsis(ui, &event, font.clone(), r.width() - 12.),
                font,
                fg,
            );
        }
        ui.horizontal_wrapped(|ui| {
            ui.checkbox(&mut self.seconds, "Секунды");
            self.calendar
                .picker(ui, &mut self.festivals, &mut self.solar_terms);
            self.lunar = self.calendar == CalendarMode::Chinese;
            ui.menu_button("Фон", |ui| {
                ui.weak("Выбранные фотографии сменяют друг друга каждые 5 минут.");
                if ui.button("Выбрать фото…").clicked()
                    && let Some(paths) = rfd::FileDialog::new()
                        .add_filter("Фото", &["png", "jpg", "jpeg", "webp"])
                        .pick_files()
                {
                    self.photos = paths.into_iter().take(64).collect();
                    self.loaded = None;
                    ui.close();
                }
                if ui.button("Однотонный фон").clicked() {
                    self.photos.clear();
                    self.loaded = None;
                    ui.close();
                }
            });
        });
        ui.ctx().request_repaint_after(Duration::from_secs(1));
    }
}
#[derive(Clone, Copy, Default, PartialEq, Eq, Serialize, Deserialize)]
pub(crate) enum CalendarMode {
    #[default]
    Gregorian,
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
        use windows::Globalization::{Calendar, CalendarIdentifiers as Id};
        let (day, month, year, era) = match self {
            Self::Gregorian => return None,
            Self::Chinese => return lunar_label(date),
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
        };
        Some(format!(
            "{}   ·   {day:02}.{month:02}.{year}{era}",
            self.title()
        ))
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

fn festival(date: NaiveDate) -> Option<&'static str> {
    let short = date.year() % 100;
    let c = if date.year() < 2000 { 5.59 } else { 4.81 };
    if date.month() == 4
        && date.day() as i32 == (short as f64 * 0.2422 + c).floor() as i32 - short / 4
    {
        return Some("Цинмин");
    }
    let key = |date| {
        let lunar = LunisolarDate::from_date(date).ok()?;
        let m = lunar.to_lunar_month();
        (!m.is_leap_month()).then_some((m.to_u8(), lunar.to_lunar_day().to_u8()))
    };
    match key(date) {
        Some((1, 1)) => Some("Китайский Новый год"),
        Some((1, 15)) => Some("Праздник фонарей"),
        Some((5, 5)) => Some("Праздник драконьих лодок"),
        Some((7, 7)) => Some("Циси"),
        Some((7, 15)) => Some("Чжунъюань"),
        Some((8, 15)) => Some("Праздник середины осени"),
        Some((9, 9)) => Some("Праздник двойной девятки"),
        Some((12, 8)) => Some("Лаба"),
        _ if key(date.succ_opt()?) == Some((1, 1)) => Some("Канун китайского Нового года"),
        _ => None,
    }
}

// Approximate the Sun's apparent ecliptic longitude at successive local
// midnights (UTC+8). A crossing of a multiple of 15 degrees starts a term.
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
    let days = (date - NaiveDate::from_ymd_opt(2000, 1, 1)?).num_days() as f64 - 20. / 24.;
    let sector = |d: f64| {
        let a = (357.529 + 0.98560028 * d).to_radians();
        let lon = 280.459 + 0.98564736 * d + 1.915 * a.sin() + 0.020 * (2. * a).sin()
            - 0.00569
            - 0.00478 * (125.04 - 0.052954 * d).to_radians().sin();
        (lon.rem_euclid(360.) / 15.).floor() as usize
    };
    let next = sector(days + 1.);
    (sector(days) != next).then(|| NAMES[next % 24])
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
