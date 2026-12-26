//! Task scheduling follows DeskBox 1.6.5 TodoRecurrenceService. Local wall time.
use super::*;
use chrono::{Days, NaiveDateTime, NaiveTime, TimeDelta, Weekday};
use std::path::PathBuf;

#[derive(Clone, Copy, Debug, Default, Serialize, Deserialize, PartialEq, Eq)]
pub(super) enum Repeat {
    #[default]
    None,
    Daily,
    Weekdays,
    Weekly,
    Monthly,
}

impl Repeat {
    pub fn caption(self) -> &'static str {
        match self {
            Self::None => "Без повтора",
            Self::Daily => "Каждый день",
            Self::Weekdays => "По будням",
            Self::Weekly => "Каждую неделю",
            Self::Monthly => "Каждый месяц",
        }
    }
}

#[derive(Default, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(default)]
#[cfg_attr(test, derive(Debug))]
pub(super) struct Task {
    #[serde(default, skip_serializing_if = "Value::is_null")]
    pub mcp: Value,
    pub text: String,
    pub done: bool,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub created_at: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub completed_at: Option<String>,
    pub important: bool,
    pub date: Option<String>,
    pub time: Option<String>,
    pub repeat: Repeat,
    pub every: u16,
    pub weekday_mask: u8,
    pub day_start_hour: u8,
    pub external_source: String,
    pub external_id: String,
    pub snooze: Option<String>,
    #[serde(skip)]
    pub reminder_id: u64,
    // Observed while another alert was on screen. Never persist or import the queue.
    #[serde(skip)]
    pub queued: Option<NaiveDateTime>,
    pub anchor: u32,
    pub reminder: Option<u16>,
    pub notified: bool,
    pub marker: u8,
    pub notes: String,
    pub steps: Vec<(bool, String)>,
    pub files: Vec<PathBuf>,
    pub series: u64,
    pub generated_date: Option<String>,
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub generated: bool,
}

pub(super) fn read_tasks<'de, D: serde::Deserializer<'de>>(d: D) -> Result<Vec<Task>, D::Error> {
    let mut tasks = Vec::<Task>::deserialize(d)?;
    // Profiles predating the flag still point to their next occurrence
    // by the series plus date. Never infer this from a similar title.
    let linked = tasks
        .iter()
        .filter(|t| t.done && t.series != 0)
        .filter_map(|t| Some((t.series, t.generated_date.clone()?)))
        .collect::<std::collections::BTreeSet<_>>();
    for t in &mut tasks {
        if t.series != 0
            && let Some(day) = &t.date
            && linked.contains(&(t.series, day.clone()))
        {
            t.generated = true;
        }
    }
    Ok(tasks)
}

// Explicit, unambiguous forms only. Unknown words and malformed dates stay in
// the title. All indexes refer to whole words, not UTF-8 byte offsets.
fn explicit_date(word: &str, today: NaiveDate) -> Option<NaiveDate> {
    for fmt in ["%d.%m.%Y", "%Y-%m-%d"] {
        if let Ok(day) = NaiveDate::parse_from_str(word, fmt) {
            return Some(day);
        }
    }
    let (day, month) = word.split_once('.')?;
    if day.len() != 2 || month.len() != 2 {
        return None;
    }
    let (day, month) = (day.parse().ok()?, month.parse().ok()?);
    (0..=4)
        .filter_map(|n| NaiveDate::from_ymd_opt(today.year() + n, month, day))
        .find(|&d| d >= today)
}

fn weekday(s: &str) -> Option<u32> {
    Some(match s {
        "пн" | "понедельник" => 0,
        "вт" | "вторник" => 1,
        "ср" | "среду" | "среда" => 2,
        "чт" | "четверг" => 3,
        "пт" | "пятницу" | "пятница" => 4,
        "сб" | "субботу" | "суббота" => 5,
        "вс" | "воскресенье" => 6,
        _ => return None,
    })
}

pub(super) fn time(s: &str) -> Option<NaiveTime> {
    let (h, m) = s.split_once(':')?;
    if !(1..=2).contains(&h.len()) || m.len() != 2 {
        return None;
    }
    NaiveTime::from_hms_opt(h.parse().ok()?, m.parse().ok()?, 0)
}

impl Task {
    pub fn parse(text: &str, day: Option<NaiveDate>, now: NaiveDateTime) -> Self {
        let today = now.date();
        let mut task = Self {
            created_at: Some(now.to_string()),
            ..Self::default()
        };
        let mut date = None;
        let source: Vec<_> = text.split_whitespace().collect();
        let words: Vec<_> = source.iter().map(|s| s.to_lowercase()).collect();
        let mut rest = Vec::new();
        let mut i = 0;
        while i < words.len() {
            let word = words[i].as_str();
            let next = words.get(i + 1).map_or("", String::as_str);
            let last = words.get(i + 2).map_or("", String::as_str);
            if word == "через"
                && matches!(
                    last,
                    "минуту" | "минуты" | "минут" | "мин" | "час" | "часа" | "часов"
                )
                && let Ok(number) = next.parse::<u16>()
                && let Some(when) = now.checked_add_signed(TimeDelta::minutes(
                    i64::from(number) * if last.starts_with("час") { 60 } else { 1 },
                ))
            {
                date = Some(when.date());
                task.time = Some(when.format("%H:%M").to_string());
                task.reminder = Some(0);
                i += 3;
                continue;
            }
            if matches!(word, "по" | "каждые" | "каждый" | "каждую") && task.repeat == Repeat::None
            {
                let mut index = i + 1;
                let mut mask = 0;
                while let Some(s) = words.get(index) {
                    let Some(d) = weekday(s.trim_matches(',')) else {
                        break;
                    };
                    mask |= 1 << ((d + 1) % 7);
                    index += 1;
                    if words.get(index).is_some_and(|s| s == "и")
                        && words.get(index + 1).and_then(|s| weekday(s)).is_some()
                    {
                        index += 1;
                    }
                }
                if mask != 0 {
                    task.repeat = Repeat::Weekly;
                    task.weekday_mask = mask;
                    i = index;
                    continue;
                }
            }
            let mut skip = 1;
            let (repeat, span) = match (word, next) {
                ("ежедневно", _) => (Repeat::Daily, 1),
                ("еженедельно", _) => (Repeat::Weekly, 1),
                ("ежемесячно", _) => (Repeat::Monthly, 1),
                ("каждый", "день") => (Repeat::Daily, 2),
                ("по", "будням") => (Repeat::Weekdays, 2),
                ("каждую", "неделю") => (Repeat::Weekly, 2),
                ("каждый", "месяц") => (Repeat::Monthly, 2),
                ("каждые" | "каждых", n)
                    if matches!(last, "дня" | "дней")
                        && n.parse::<u16>().is_ok_and(|n| (2..=365).contains(&n)) =>
                {
                    (Repeat::Daily, 3)
                }
                _ => (Repeat::None, 0),
            };
            if repeat != Repeat::None && task.repeat == Repeat::None {
                task.repeat = repeat;
                if span == 3 {
                    task.every = next.parse().unwrap_or_default();
                }
                i += span;
                continue;
            }
            let prefixed = matches!(word, "в" | "во" | "на");
            let token = if prefixed { next } else { word };
            if task.time.is_none()
                && let Some(value) = time(token)
            {
                task.time = Some(value.format("%H:%M").to_string());
                task.reminder = Some(0);
                i += 1 + usize::from(prefixed);
                continue;
            }
            let when = match token {
                "сегодня" => Some(today),
                "завтра" => today.succ_opt(),
                "послезавтра" => today.checked_add_days(Days::new(2)),
                "через" if !prefixed && matches!(last, "день" | "дня" | "дней") => {
                    skip = 3;
                    next.parse::<u16>()
                        .ok()
                        .and_then(|n| today.checked_add_days(Days::new(n.into())))
                }
                s if weekday(s).is_some() && (prefixed || s.len() > 4) => {
                    let ahead =
                        (weekday(s).unwrap() + 7 - today.weekday().num_days_from_monday()) % 7;
                    today.checked_add_days(Days::new(if ahead == 0 { 7 } else { ahead.into() }))
                }
                s => explicit_date(s, today),
            };
            if date.is_none()
                && let Some(value) = when
            {
                date = Some(value);
                i += skip + usize::from(prefixed);
                continue;
            }
            rest.push(source[i]);
            i += 1;
        }
        if rest.is_empty() {
            return Self {
                text: text.trim().to_owned(),
                date: day.map(|d| d.to_string()),
                created_at: Some(now.to_string()),
                ..Default::default()
            };
        }
        task.text = rest.join(" ");
        date = date.or(day);
        if date.is_none() && (task.repeat != Repeat::None || task.time.is_some()) {
            date = if task.clock().is_some_and(|clock| clock < now.time()) {
                today.succ_opt()
            } else {
                Some(today)
            };
            if task.repeat == Repeat::Weekdays {
                date = date.and_then(business_day);
            }
            if task.repeat == Repeat::Weekly && task.weekday_mask != 0 {
                date = date.and_then(|d| masked(d, task.weekday_mask));
            }
        }
        task.date = date.map(|d| d.to_string());
        task
    }

    pub fn due(&self) -> Option<NaiveDate> {
        self.date.as_ref()?.parse().ok()
    }
    pub fn clock(&self) -> Option<NaiveTime> {
        time(self.time.as_deref()?)
    }
    pub fn overdue(&self, now: NaiveDateTime) -> bool {
        !self.done
            && self.due().is_some_and(|day| {
                day < self.schedule_date(now)
                    || (day == now.date() && self.clock().is_some_and(|t| t < now.time()))
            })
    }
    #[cfg(test)]
    pub fn due_reminder(&self, now: NaiveDateTime) -> bool {
        self.reminder_trigger(reminders::AllDay::default())
            .is_some_and(|at| now >= at)
    }
    pub(super) fn reminder_trigger(&self, all_day: reminders::AllDay) -> Option<NaiveDateTime> {
        if self.notified || self.done || self.text.trim().is_empty() {
            return None;
        }
        let day = self.due()?;
        let lead = self.reminder.filter(|m| *m <= 10080)?;
        if let Some(until) = self
            .snooze
            .as_deref()
            .and_then(|s| NaiveDateTime::parse_from_str(s, "%Y-%m-%dT%H:%M:%S").ok())
        {
            return Some(until);
        }
        if let Some(time) = self.clock() {
            day.and_time(time)
                .checked_sub_signed(TimeDelta::minutes(lead.into()))
        } else {
            all_day.trigger(&Local, day, lead)
        }
    }
    pub(super) fn schedule_date(&self, now: NaiveDateTime) -> NaiveDate {
        let day = now.date();
        if self.repeat != Repeat::Daily {
            return day;
        }
        let Some(boundary) = NaiveTime::from_hms_opt(self.day_start_hour.into(), 0, 0) else {
            return day;
        };
        if self.clock().is_none_or(|t| t >= boundary) && now.time() < boundary {
            day.pred_opt().unwrap_or(day)
        } else {
            day
        }
    }
    pub fn next_date(&self, now: NaiveDateTime) -> Option<NaiveDate> {
        let due = self.due()?;
        // DeskBox AdvanceDaily keeps an all-day slot through its effective
        // day. The other modes skip the entire calendar date of completion.
        let start = if self.repeat == Repeat::Daily {
            self.schedule_date(now).max(due.succ_opt()?)
        } else {
            now.date().max(due).succ_opt()?
        };
        match self.repeat {
            Repeat::None => None,
            Repeat::Weekly if self.weekday_mask & 127 != 0 => masked(start, self.weekday_mask),
            Repeat::Daily | Repeat::Weekly => {
                let interval = match self.repeat {
                    Repeat::Weekly => 7,
                    _ if (2..=365).contains(&self.every) => u64::from(self.every),
                    _ => 1,
                };
                let days = start.signed_duration_since(due).num_days() as u64;
                let next = due.checked_add_days(Days::new(days.div_ceil(interval) * interval))?;
                if self.repeat == Repeat::Daily
                    && self.clock().is_some_and(|t| next.and_time(t) <= now)
                {
                    next.checked_add_days(Days::new(interval))
                } else {
                    Some(next)
                }
            }
            Repeat::Weekdays => business_day(start),
            Repeat::Monthly => {
                let wanted = self.anchor_day()?;
                let first_month = due.with_day(1)?.checked_add_months(Months::new(1))?;
                let day = start.with_day(1)?.max(first_month);
                let date = |month: NaiveDate| {
                    let last = month.checked_add_months(Months::new(1))?.pred_opt()?;
                    month.with_day(wanted.min(last.day()))
                };
                let candidate = date(day)?;
                if candidate >= start {
                    Some(candidate)
                } else {
                    date(day.checked_add_months(Months::new(1))?)
                }
            }
        }
    }
    fn anchor_day(&self) -> Option<u32> {
        Some(if (1..=31).contains(&self.anchor) {
            self.anchor
        } else {
            self.due()?.day()
        })
    }
    fn next(&self, date: String) -> Self {
        let mut copy = self.clone();
        copy.anchor = self.anchor_day().unwrap_or_default();
        copy.date = Some(date);
        copy.done = false;
        copy.created_at = self.completed_at.clone();
        copy.completed_at = None;
        copy.notified = false;
        copy.snooze = None;
        copy.reminder_id = 0;
        copy.queued = None;
        copy.external_id.clear();
        copy.external_source.clear();
        copy.mcp = Value::Null;
        copy.generated_date = None;
        copy.generated = true;
        for step in &mut copy.steps {
            step.0 = false;
        }
        copy
    }
    pub fn markdown(&self) -> String {
        let mut output = format!("- [{}] {}", if self.done { "x" } else { " " }, self.text);
        if let Some(day) = &self.date {
            output.push_str(&format!("  ·  {day}"));
        }
        if let Some(clock) = &self.time {
            output.push_str(&format!(" {clock}"));
        }
        if self.repeat != Repeat::None {
            output.push_str(&format!("  ·  {}", self.repeat.caption()));
        }
        for (done, step) in &self.steps {
            output.push_str(&format!("\n  - [{}] {step}", if *done { "x" } else { " " }));
        }
        if !self.notes.is_empty() {
            output.push_str("\n\n");
            output.push_str(&self.notes);
        }
        output
    }
}

pub(super) fn masked(start: NaiveDate, mask: u8) -> Option<NaiveDate> {
    (0..7)
        .filter_map(|days| start.checked_add_days(Days::new(days)))
        .find(|day| mask & (1 << day.weekday().num_days_from_sunday()) != 0)
}
pub(super) fn business_day(date: NaiveDate) -> Option<NaiveDate> {
    match date.weekday() {
        Weekday::Sat => date.checked_add_days(Days::new(2)),
        Weekday::Sun => date.succ_opt(),
        _ => Some(date),
    }
}

impl Journal {
    /// Only newly composed recurring tasks get an ID at creation. Keep old
    /// journals and external series untouched, including the legacy zero.
    pub(super) fn prepend_new(&mut self, mut task: Task) {
        if task.repeat != Repeat::None && task.series == 0 {
            use std::hash::{BuildHasher, RandomState};
            // Avoid collisions when independent lists are merged. Limit the
            // identifier to the exact integer range of JSON/JavaScript.
            let mut id = RandomState::new().hash_one(0u8) & ((1u64 << 53) - 1);
            while id == 0 || self.tasks.iter().any(|t| t.series == id) {
                id = (id + 1) & ((1u64 << 53) - 1);
            }
            task.series = id;
        }
        self.tasks.insert(0, task);
    }

    pub fn toggle(&mut self, index: usize, now: NaiveDateTime) {
        let Some(task) = self.tasks.get_mut(index) else {
            return;
        };
        task.done = !task.done;
        if !task.done {
            let expected = task.generated_date.take().map(|date| task.next(date));
            task.completed_at = None;
            if let Some(expected) = expected
                && let Some(other) = self.tasks.iter().position(|t| t == &expected)
            {
                self.tasks.remove(other);
            }
            return;
        }
        task.completed_at = Some(now.to_string());
        let Some(date) = task.next_date(now).map(|d| d.to_string()) else {
            return;
        };
        if task.series == 0 {
            let Some(id) = self
                .tasks
                .iter()
                .map(|t| t.series)
                .max()
                .unwrap_or(0)
                .checked_add(1)
            else {
                return;
            };
            self.tasks[index].series = id;
        }
        let next = self.tasks[index].next(date.clone());
        if !self
            .tasks
            .iter()
            .any(|t| t.series == next.series && t.date == next.date)
        {
            self.tasks[index].generated_date = Some(date);
            self.tasks.insert(index + 1, next);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn at(day: &str) -> NaiveDateTime {
        day.parse::<NaiveDate>()
            .unwrap()
            .and_hms_opt(13, 0, 0)
            .unwrap()
    }

    #[test]
    fn weekdays_and_day_start_cross_midnight() {
        let now = at("2028-01-31");
        let t = Task::parse("Спорт по пн, ср и пт в 18:15", None, now);
        assert_eq!(t.weekday_mask, 42);
        assert_eq!(t.next_date(now), Some(at("2028-02-02").date()));
        let t = Task::parse("Чай через 20 минут", None, now);
        assert_eq!(t.time.as_deref(), Some("13:20"));
        let mut t = Task::parse("Спорт сегодня каждый день", None, now);
        t.day_start_hour = 5;
        let early = at("2028-02-01").date().and_hms_opt(3, 0, 0).unwrap();
        assert!(!t.overdue(early));
        assert_eq!(t.next_date(early), Some(early.date()));
    }
    #[test]
    fn russian_input_and_calendar_override() {
        let now = at("2028-02-28");
        let task = Task::parse("  Купить молоко завтра в 9:05 по будням ", None, now);
        assert_eq!(
            (
                task.text.as_str(),
                task.date.as_deref(),
                task.time.as_deref(),
                task.repeat
            ),
            (
                "Купить молоко",
                Some("2028-02-29"),
                Some("09:05"),
                Repeat::Weekdays
            )
        );
        assert_eq!(
            Task::parse("Встреча 12:30", None, now).due(),
            now.date().succ_opt()
        );
        assert_eq!(
            Task::parse("Обед в 12:30", Some(now.date()), now).due(),
            Some(now.date())
        );
        assert_eq!(
            Task::parse("Встреча в пятницу", None, now).date.as_deref(),
            Some("2028-03-03")
        );
        assert_eq!(
            Task::parse("Дела 30.02.2028 в 27:44", None, now).text,
            "Дела 30.02.2028 в 27:44"
        );
        assert_eq!(
            Task::parse("Дела через 4 дня", None, now).date.as_deref(),
            Some("2028-03-03")
        );
        assert_eq!(Task::parse("Дела каждые 3 дня", None, now).every, 3);
    }

    #[test]
    fn monthly_anchor_undo_and_duplicate_protection() {
        let mut j = Journal::default();
        let now = at("2028-01-31");
        let mut task = Task::parse("Платёж сегодня каждый месяц", None, now);
        task.steps.push((true, "Чек".into()));
        j.tasks.push(task);
        j.toggle(0, now);
        assert_eq!(j.tasks[1].date.as_deref(), Some("2028-02-29"));
        assert!(!j.tasks[1].steps[0].0);
        j.toggle(0, now);
        assert_eq!(j.tasks.len(), 1);
        j.toggle(0, now);
        j.tasks[1].notes = "чек".into();
        j.toggle(0, now);
        assert_eq!(j.tasks.len(), 2);
        j.toggle(0, now);
        assert_eq!(j.tasks.len(), 2);
        j.toggle(1, at("2028-02-29"));
        assert_eq!(j.tasks[2].date.as_deref(), Some("2028-03-31"));
    }

    #[test]
    fn overdue_daily_keeps_the_effective_day_unless_the_time_has_passed() {
        let today = at("2026-11-09").date();
        let morning = today.and_hms_opt(10, 0, 0).unwrap();
        let mut task = Task::parse("Спорт 08.11.2026 ежедневно", None, morning);
        assert_eq!(task.next_date(morning), Some(today));
        task.time = Some("18:00".into());
        assert_eq!(task.next_date(morning), Some(today));
        task.time = Some("10:00".into());
        assert_eq!(task.next_date(morning), today.succ_opt());
        task.time = Some("09:30".into());
        assert_eq!(task.next_date(morning), today.succ_opt());
    }

    #[test]
    fn overdue_daily_interval_respects_anchor_and_custom_rollover() {
        let today = at("2026-11-09").date();
        let early = today.and_hms_opt(3, 0, 0).unwrap();
        let mut task = Task::parse("Спорт 05.11.2026 каждые 3 дня", None, early);
        task.day_start_hour = 4;
        assert_eq!(task.next_date(early), today.pred_opt());
        task.time = Some("18:00".into());
        assert_eq!(task.next_date(early), Some(at("2026-11-11").date()));
        task.time = None;
        assert_eq!(
            task.next_date(today.and_hms_opt(4, 0, 0).unwrap()),
            Some(at("2026-11-11").date())
        );
        task.every = 366;
        assert_eq!(task.next_date(at("2026-11-09")), Some(today));
    }

    #[test]
    fn monthly_and_weekday_slots_exclude_the_whole_completion_date() {
        let now = at("2026-11-09");
        for (text, next) in [
            ("Платёж 09.10.2026 в 18:00 ежемесячно", "2026-12-09"),
            ("Зал 06.11.2026 в 18:00 по будням", "2026-11-10"),
            ("Зал 06.11.2026 в 18:00 по пн и ср", "2026-11-11"),
        ] {
            assert_eq!(
                Task::parse(text, None, now).next_date(now),
                Some(at(next).date()),
                "{text}"
            );
        }
        let mut task = Task::parse("Платёж 12.11.2026 ежемесячно", None, now);
        task.anchor = 25;
        assert_eq!(task.next_date(now), Some(at("2026-12-25").date()));
    }

    #[test]
    fn late_completion_skips_past_rounds() {
        let now = at("2028-01-31");
        let t = Task::parse("Зал 10.01.2028 в 18:00 каждую неделю", None, now);
        assert_eq!(t.next_date(now), Some(at("2028-02-07").date()));
        assert_eq!(
            Task::parse("Зал 10.01.2028 каждую неделю", None, now).next_date(now),
            Some(at("2028-02-07").date())
        );
        assert_eq!(
            Task::parse("Зал сегодня по будням", None, at("2028-02-04"))
                .next_date(at("2028-02-04")),
            Some(at("2028-02-07").date())
        );
    }
}
