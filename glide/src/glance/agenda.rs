//! Share a read-only, time-sorted projection between the date cards. It is
//! never written to a card's profile or included in a widget export.
use super::*;
use chrono::{Days, Months, NaiveTime};
use std::{cmp::Reverse, sync::Arc};

#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) struct AgendaItem {
    pub date: NaiveDate,
    pub time: Option<NaiveTime>,
    pub important: bool,
    pub marker: u8,
    pub text: String,
    pub source: String,
}
impl AgendaItem {
    pub(super) fn color(&self, ui: &Ui) -> Color32 {
        if (1..=8).contains(&self.marker) {
            crate::extras::task_marker(self.marker)
        } else {
            accent(ui)
        }
    }
}
pub(crate) type Agenda = Arc<[AgendaItem]>;
pub(crate) fn sorted(mut items: Vec<AgendaItem>) -> Agenda {
    items.sort_by(|a, b| {
        (
            a.date,
            a.time.is_none(),
            a.time,
            Reverse(a.important),
            &a.text,
        )
            .cmp(&(
                b.date,
                b.time.is_none(),
                b.time,
                Reverse(b.important),
                &b.text,
            ))
    });
    items.into()
}
pub(super) fn on(items: &[AgendaItem], date: NaiveDate) -> &[AgendaItem] {
    &items[items.partition_point(|item| item.date < date)
        ..items.partition_point(|item| item.date <= date)]
}
pub(super) fn summary(items: &[AgendaItem], day: NaiveDate, today: NaiveDate) -> Option<String> {
    let slice = if day == today {
        &items[..items.partition_point(|item| item.date <= today)]
    } else {
        on(items, day)
    };
    let first = &slice.first()?.text;
    Some(match slice.len() {
        1 => first.clone(),
        n => format!("{first} · ещё {}", n - 1),
    })
}

#[derive(Default)]
pub(super) struct Browser {
    last: Option<NaiveDate>,
    selected: Option<NaiveDate>,
    wheel_time: Option<f64>,
}
impl Browser {
    pub fn day(&mut self, today: NaiveDate) -> NaiveDate {
        if let Some(last) = self.last
            && let Some(selected) = self.selected
            && (selected == last
                || (last.with_day(1) != today.with_day(1)
                    && last.with_day(1) == selected.with_day(1)))
        {
            self.selected = Some(today);
        }
        self.last = Some(today);
        *self.selected.get_or_insert(today)
    }
    pub fn choose(&mut self, day: NaiveDate) {
        if Self::supported(day) {
            self.selected = Some(day);
        }
    }
    pub fn supported(day: NaiveDate) -> bool {
        (1900..=2100).contains(&day.year())
    }
    pub fn target(day: NaiveDate, months: bool, forward: bool) -> Option<NaiveDate> {
        let next = match (months, forward) {
            (true, true) => day.checked_add_months(Months::new(1)),
            (true, false) => day.checked_sub_months(Months::new(1)),
            (false, true) => day.checked_add_days(Days::new(7)),
            (false, false) => day.checked_sub_days(Days::new(7)),
        };
        next.filter(|d| Self::supported(*d))
    }
    pub fn change(&mut self, day: NaiveDate, months: bool, forward: bool) {
        if let Some(d) = Self::target(day, months, forward) {
            self.choose(d)
        }
    }
    // A trackpad can send a stream of deltas for one gesture, including inertia.
    pub fn wheel(&mut self, day: NaiveDate, delta: f32, time: f64) {
        if delta == 0. || !delta.is_finite() {
            return;
        }
        if self
            .wheel_time
            .replace(time)
            .is_some_and(|last| (0.0..0.18).contains(&(time - last)))
        {
            return;
        }
        self.change(day.with_day(1).unwrap(), true, delta < 0.);
    }
}
pub(super) fn grid(day: NaiveDate, monthly: bool, sunday: bool) -> (NaiveDate, usize) {
    let start = if monthly {
        day.with_day(1).unwrap()
    } else {
        day
    };
    let skip = if sunday {
        start.weekday().num_days_from_sunday()
    } else {
        start.weekday().num_days_from_monday()
    };
    let len = if monthly {
        (start + Months::new(1) - start).num_days() as usize
    } else {
        1
    };
    let rows = if monthly {
        (len + skip as usize).div_ceil(7)
    } else {
        1
    };
    (start - Days::new(skip as u64), rows)
}
#[cfg(test)]
mod tests {
    use super::*;
    fn date(d: &str) -> NaiveDate {
        d.parse().unwrap()
    }
    #[test]
    fn agenda_sort_timed_first_and_important_then_title() {
        let d = date("2026-05-25");
        let t = NaiveTime::from_hms_opt(10, 0, 0);
        let task = |date, time, important, text: &str| AgendaItem {
            date,
            time,
            important,
            marker: 0,
            text: text.into(),
            source: "Список".into(),
        };
        let items = sorted(vec![
            task(d, None, true, "Весь день"),
            task(d, t, false, "Задача"),
            task(d, t, true, "Оплата"),
            task(d, t, true, "Аренда"),
            task(d - Days::new(1), None, false, "Раньше"),
        ]);
        assert_eq!(
            on(&items, d)
                .iter()
                .map(|i| i.text.as_str())
                .collect::<Vec<_>>(),
            ["Аренда", "Оплата", "Задача", "Весь день"]
        );
        assert_eq!(items.partition_point(|i| i.date < d), 1);
        assert_eq!(on(&items, d + Days::new(1)).len(), 0);
    }
    #[test]
    fn browsed_month_survives_midnight_and_rollover_follows_current() {
        let mut browser = Browser::default();
        let a = date("2026-12-31");
        let b = date("2027-01-01");
        assert_eq!(browser.day(a), a);
        assert_eq!(browser.day(b), b);
        browser.change(b, true, false);
        assert_eq!(browser.day(date("2027-02-03")), date("2026-12-01"));
        browser.change(a, false, true);
        assert_eq!(browser.day(date("2027-02-03")), date("2027-01-07"));
    }
    #[test]
    fn full_week_rows_follow_locale_and_leap_year() {
        assert_eq!(
            grid(date("2021-02-13"), true, false),
            (date("2021-02-01"), 4)
        );
        assert_eq!(
            grid(date("2024-02-27"), true, false),
            (date("2024-01-29"), 5)
        );
        assert_eq!(
            grid(date("2025-03-23"), true, false),
            (date("2025-02-24"), 6)
        );
        assert_eq!(
            grid(date("2026-12-31"), false, true),
            (date("2026-12-27"), 1)
        );
    }
}
