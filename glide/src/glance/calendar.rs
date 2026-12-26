//! Date layers and size rules shared by the Russian week and month cards.
use super::*;
use chrono::Days;

// Calendar auto-selection follows the language of Glide Rust, not the OS.
pub(super) const LANGUAGE: &str = "ru-RU";

impl CalendarMode {
    pub(super) fn resolve(self, locale: &str) -> Self {
        if self != Self::Auto {
            return self;
        }
        let language = locale.split(['-', '_']).next().unwrap_or_default();
        match language.to_ascii_lowercase().as_str() {
            "zh" => Self::Chinese,
            "ar" => Self::UmAlQura,
            "hi" => Self::Indian,
            "ja" => Self::Japanese,
            "bn" => Self::Bangla,
            "ru" => Self::Julian,
            "he" => Self::Hebrew,
            "fa" => Self::Persian,
            "th" => Self::Thai,
            _ => Self::Gregorian,
        }
    }

    fn day_number(self, date: NaiveDate) -> Option<String> {
        let (day, month, leap) = match self {
            // These two systems only change the year or era.
            Self::Gregorian | Self::Japanese | Self::Thai => return None,
            Self::Chinese => {
                let lunar = LunisolarDate::from_date(date).ok()?;
                let month = lunar.to_lunar_month();
                (
                    i32::from(lunar.to_lunar_day().to_u8()),
                    i32::from(month.to_u8()),
                    month.is_leap_month(),
                )
            }
            _ => {
                let (day, month, _, _) = self.parts(date)?;
                (day, month, false)
            }
        };
        // Use the same day/month order as the Russian date above the grid.
        Some(if day == 1 {
            format!("1/{month}{}", if leap { "+" } else { "" })
        } else {
            day.to_string()
        })
    }

    pub(super) fn secondary(self, date: NaiveDate, festivals: bool, terms: bool) -> Option<String> {
        let mode = self.resolve(LANGUAGE);
        mode.event(date, festivals, terms)
            .or_else(|| mode.day_number(date))
    }
}

pub(super) struct Detail {
    pub text: Option<String>,
    pub festival: bool,
}

// In particular, do not construct up to 42 Windows Calendar objects per frame.
#[derive(Default)]
pub(super) struct Details {
    key: Option<(NaiveDate, usize, CalendarMode, bool, bool)>,
    cells: Vec<Detail>,
}
impl Details {
    pub fn days(
        &mut self,
        start: NaiveDate,
        count: usize,
        mode: CalendarMode,
        festivals: bool,
        terms: bool,
    ) -> &[Detail] {
        let mode = mode.resolve(LANGUAGE);
        let key = (start, count, mode, festivals, terms);
        if self.key != Some(key) {
            self.cells.clear();
            self.cells.extend((0..count).map(|i| {
                let date = start + Days::new(i as u64);
                let event = mode.event(date, festivals, terms);
                Detail {
                    festival: event.is_some(),
                    text: event.or_else(|| mode.secondary(date, false, false)),
                }
            }));
            self.key = Some(key);
        }
        &self.cells
    }
}

pub(super) fn opacity(in_month: bool, festival: bool) -> (f32, f32) {
    match (in_month, festival) {
        (false, _) => (0.42, 0.34),
        (true, true) => (1., 0.88),
        (true, false) => (1., 0.62),
    }
}

pub(super) fn month_fits(width: f32, height: f32) -> bool {
    width >= 236. && height >= 200.
}

pub(super) fn agenda_capacity(width: f32, height: f32) -> usize {
    if width < 200. || height < 210. {
        0
    } else if height < 260. {
        1
    } else if height < 320. {
        2
    } else if height < 400. {
        3
    } else {
        5
    }
}

pub(super) fn sync_clock(time: &mut bool, seconds: &mut bool, seconds_changed: bool) {
    if seconds_changed && *seconds {
        *time = true;
    } else if !*time {
        *seconds = false;
    }
}

pub(super) struct Layout {
    pub clock: f32,
    pub head: f32,
    pub weekdays: f32,
    pub cell: f32,
    pub details: bool,
}
impl Layout {
    pub fn new(width: f32, height: f32, rows: usize, time: bool, tasks: bool) -> Self {
        let week = rows == 1;
        let compact = height < 320.;
        let clock = if !time || (week && height < 130.) || (!week && height < 260.) {
            0.
        } else if week {
            (height * 0.23).clamp(28., 64.)
        } else if compact {
            46.
        } else {
            62.
        };
        let head = (height * 0.14).clamp(18., 32.);
        let weekdays = (height * 0.09).clamp(12., 23.);
        let room = height - clock - head - weekdays;
        // Leave at least 24 points per day before reserving room for a task.
        let agenda = if tasks && (!week || height >= 190.) && room >= rows as f32 * 24. + 46. {
            46.
        } else {
            0.
        };
        let cell = ((room - agenda) / rows as f32).min(if week { 75. } else { 42. });
        let details = if week {
            width >= 300. && height >= 150.
        } else {
            width >= 260. && cell >= if compact { 30. } else { 28. }
        };
        Self {
            clock,
            head,
            weekdays,
            cell,
            details,
        }
    }
}

pub(super) fn caption(
    mode: CalendarMode,
    day: NaiveDate,
    festivals: bool,
    terms: bool,
    holidays: bool,
) -> Option<String> {
    let event = mode.event(day, festivals, terms);
    if !holidays {
        return event;
    }
    let schedule = match holiday::mark(day) {
        Some(holiday::Mark::Shift) => Some("Рабочий день по переносу в Китае".to_owned()),
        Some(holiday::Mark::Off) => holiday::countdown(day),
        None => return event.or_else(|| holiday::countdown(day)),
    };
    match (event, schedule) {
        (Some(event), Some(info)) if !info.starts_with(&event) => Some(format!("{event} · {info}")),
        (event, info) => info.or(event),
    }
}
