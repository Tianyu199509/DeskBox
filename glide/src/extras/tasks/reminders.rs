//! In-app reminder actions are always scoped to the current journal and alert.
use super::{Extras, Task};
use chrono::{NaiveDateTime, TimeDelta};

// Also keep the shorter intervals and 24-hour option from earlier versions.
pub(super) const CHOICES: [(&str, i64); 6] = [
    ("5 мин", 5),
    ("10 мин", 10),
    ("15 мин", 15),
    ("30 мин", 30),
    ("1 ч", 60),
    ("Сутки", 1440),
];

// DeskBox TodoOptionKinds and TodoReminderService.ComputeAllDayReminderAt.
// Keep this per task list. No Windows notification or shell permission is stored.
#[derive(Clone, Copy, Debug, serde::Serialize, serde::Deserialize, PartialEq, Eq)]
#[serde(default)]
pub(super) struct AllDay {
    enabled: bool,
    #[serde(deserialize_with = "minute_of_day")]
    minute: u16,
}
impl Default for AllDay {
    fn default() -> Self {
        Self {
            enabled: true,
            minute: 9 * 60,
        }
    }
}
fn minute_of_day<'de, D: serde::Deserializer<'de>>(data: D) -> Result<u16, D::Error> {
    let minute = <serde_json::Value as serde::Deserialize>::deserialize(data)?;
    Ok(minute
        .as_u64()
        .filter(|n| *n < 1440)
        .map(|n| n as u16)
        .unwrap_or_else(|| AllDay::default().minute))
}
impl AllDay {
    pub(super) fn standard(&self) -> bool {
        *self == Self::default()
    }
    pub(super) fn label(&self) -> String {
        if self.enabled {
            format!(
                "Базовое время напоминания — {:02}:{:02}",
                self.minute / 60,
                self.minute % 60
            )
        } else {
            "Напоминания без времени выключены".to_owned()
        }
    }
    pub(super) fn ui(&mut self, ui: &mut eframe::egui::Ui) {
        ui.menu_button("Напоминания на весь день", |ui| {
            ui.set_width(265.);
            self.controls(ui);
        });
    }

    fn controls(&mut self, ui: &mut eframe::egui::Ui) {
        use eframe::egui::DragValue;
        ui.checkbox(&mut self.enabled, "Напоминать о задачах без времени");
        ui.horizontal_wrapped(|ui| {
            ui.add_enabled_ui(self.enabled, |ui| {
                let (mut h, mut m) = (self.minute / 60, self.minute % 60);
                ui.label("Время");
                for part in 0..2 {
                    let (v, limit, hint) = if part == 0 {
                        (&mut h, 23, "Часы")
                    } else {
                        ui.label(":");
                        (&mut m, 59, "Минуты")
                    };
                    let value = DragValue::new(v)
                        .range(0..=limit)
                        .custom_formatter(|n, _| format!("{n:02.0}"));
                    ui.add(value).on_hover_text(hint);
                }
                self.minute = h * 60 + m;
            });
            if ui.button("Вернуть 09:00").clicked() {
                *self = Self::default();
            }
        });
        ui.weak("Интервал из задачи вычитается из этого времени. Настройка «Без напоминания» в задаче сохраняется. Отложенные напоминания сработают в выбранный час.");
    }

    pub(super) fn trigger<T: chrono::TimeZone>(
        &self,
        zone: &T,
        day: chrono::NaiveDate,
        lead: u16,
    ) -> Option<NaiveDateTime> {
        let when = self.instant(zone, day, lead)?;
        when.naive_utc()
            .checked_add_offset(chrono::Offset::fix(when.offset()))
    }
    fn instant<T: chrono::TimeZone>(
        &self,
        zone: &T,
        day: chrono::NaiveDate,
        lead: u16,
    ) -> Option<chrono::DateTime<T>> {
        if !self.enabled {
            return None;
        }
        let local = day.and_hms_opt((self.minute / 60).into(), (self.minute % 60).into(), 0)?;
        let base = zone.from_local_datetime(&local).latest().or_else(|| {
            let after = local.checked_add_signed(TimeDelta::hours(1))?;
            zone.from_local_datetime(&after).latest()
        })?;
        base.checked_sub_signed(TimeDelta::minutes(lead.into()))
    }
}

fn ready(
    task: &Task,
    trigger: NaiveDateTime,
    now: NaiveDateTime,
    policy: AllDay,
    utc: Option<NaiveDateTime>,
) -> bool {
    let Some(day) = task.due() else { return false };
    if task.generated && day > task.schedule_date(now) {
        return false;
    }
    let snoozed = task
        .snooze
        .as_deref()
        .is_some_and(|s| NaiveDateTime::parse_from_str(s, "%Y-%m-%dT%H:%M:%S").is_ok());
    // During the autumn fold, compare real instants. Equal clock readings may
    // represent two different hours, especially with a positive lead interval.
    if task.time.is_none()
        && !snoozed
        && let Some(utc) = utc
    {
        let Some(target) = policy.instant(&chrono::Local, day, task.reminder.unwrap_or_default())
        else {
            return false;
        };
        if utc < target.naive_utc() {
            return false;
        }
    } else if now < trigger {
        return false;
    }
    if snoozed || task.queued == Some(trigger) {
        return true;
    }
    let grace = TimeDelta::minutes(1);
    if let Some(clock) = task.clock() {
        return now - day.and_time(clock) <= grace;
    }
    if now - trigger <= grace {
        return true;
    }
    let created = task.created_at.as_deref().and_then(|s| {
        NaiveDateTime::parse_from_str(s, "%Y-%m-%d %H:%M:%S%.f")
            .or_else(|_| s.parse::<NaiveDateTime>())
            .or_else(|_| chrono::DateTime::parse_from_rfc3339(s).map(|d| d.naive_local()))
            .ok()
    });
    now.date() == trigger.date() && created.is_none_or(|start| start <= trigger)
}

impl Extras {
    pub(super) fn collect_due(&mut self, now: NaiveDateTime, utc: Option<NaiveDateTime>) {
        let policy = self.journal.all_day;
        for task in &mut self.journal.tasks {
            task.queued = task
                .reminder_trigger(policy)
                .filter(|at| ready(task, *at, now, policy, utc));
        }
    }

    pub(crate) fn all_day_settings(&mut self, ui: &mut eframe::egui::Ui) {
        ui.strong("Основной список задач");
        ui.add_enabled_ui(self.unreadable.is_none(), |ui| {
            self.journal.all_day.controls(ui);
            self.journal.natural_input.controls(ui);
        });
    }

    /// Only the first line of the title may be copied into an opted-in toast.
    /// Never expose notes, attachments, imported action metadata or a disk ID.
    pub(crate) fn notification_target(&self, now: NaiveDateTime) -> Option<(u64, &str, bool)> {
        if self.unreadable.is_some() {
            return None;
        }
        let token = self.active_reminder;
        let task = &self.journal.tasks[self.reminder_index(token)?];
        if task.text.trim().is_empty() {
            return None;
        }
        Some((
            token,
            task.text.as_str(),
            task.due()? == task.schedule_date(now),
        ))
    }

    // Transient IDs do not survive restart. Bind to the entire persisted row
    // and reminder policy instead. A title, index or imported ID alone is
    // insufficient. Neither the row nor its fingerprint enters a public URI.
    fn reminder_digest(&self, task: &Task) -> Option<[u8; 32]> {
        use sha2::{Digest, Sha256};
        if self.unreadable.is_some()
            || task.done
            || !task.notified
            || task.reminder.is_none()
            || task.snooze.is_some()
            || task.due().is_none()
            || task.text.trim().is_empty()
        {
            return None;
        }
        let content = serde_json::to_vec(&(task, self.journal.all_day)).ok()?;
        Some(Sha256::digest(content).into())
    }

    fn matching_notification(&self, digest: [u8; 32]) -> Option<usize> {
        let mut candidates = self
            .journal
            .tasks
            .iter()
            .enumerate()
            .filter(|(_, t)| self.reminder_digest(t) == Some(digest));
        let (index, _) = candidates.next()?;
        candidates.next().is_none().then_some(index)
    }

    pub(crate) fn notification_seal(&self, token: u64) -> Option<[u8; 32]> {
        let index = self.reminder_index(token)?;
        let digest = self.reminder_digest(&self.journal.tasks[index])?;
        (self.matching_notification(digest)? == index).then_some(digest)
    }

    /// Reuse the normal actions on a verified row, even after a cold start.
    /// Never replace unrelated active reminder state with a token from disk.
    pub(crate) fn with_saved_notification<R>(
        &mut self,
        digest: [u8; 32],
        f: impl FnOnce(&mut Self, u64) -> Option<R>,
    ) -> Option<R> {
        let index = self.matching_notification(digest)?;
        let token = self.journal.tasks[index].reminder_id;
        if token != 0 {
            return (self.reminder_index(token)? == index).then(|| f(self, token))?;
        }
        let token = super::next_transient_id();
        let previous = std::mem::replace(&mut self.active_reminder, token);
        self.journal.tasks[index].reminder_id = token;
        let result = f(self, token);
        self.active_reminder = previous;
        if let Some(task) = self
            .journal
            .tasks
            .iter_mut()
            .find(|t| t.reminder_id == token)
        {
            task.reminder_id = 0;
        }
        result
    }

    pub(crate) fn open_notification(
        &mut self,
        token: u64,
        prefer_today: bool,
        now: NaiveDateTime,
    ) -> bool {
        let Some((current, _, today)) = self.notification_target(now) else {
            return false;
        };
        if current != token || !self.open_reminder() {
            return false;
        }
        if prefer_today && today {
            self.task_ui.filter = "срок:сегодня".into();
        }
        true
    }

    #[cfg(test)]
    pub(crate) fn synthetic_reminder(&mut self, now: NaiveDateTime) -> Option<String> {
        self.reminder_at(now)
    }

    pub(super) fn reminder_index(&self, token: u64) -> Option<usize> {
        if token == 0 || token != self.active_reminder {
            return None;
        }
        let mut hits = self
            .journal
            .tasks
            .iter()
            .enumerate()
            .filter(|(_, t)| t.reminder_id == token);
        let (index, task) = hits.next()?;
        (hits.next().is_none()
            && task.notified
            && !task.done
            && task.reminder.is_some()
            && task.due().is_some())
        .then_some(index)
    }

    /// Serialized snapshots have no transient IDs. Ambiguous matches must never
    /// transfer an actionable reminder to a different task with the same text.
    pub(super) fn restore_reminder_target(&self, next: &mut [Task]) {
        let Some(index) = self.reminder_index(self.active_reminder) else {
            return;
        };
        let mut old = self.journal.tasks[index].clone();
        old.reminder_id = 0;
        if self.journal.tasks.contains(&old) {
            return;
        }
        let mut candidates = next.iter_mut().filter(|t| **t == old);
        if let Some(t) = candidates.next()
            && candidates.next().is_none()
        {
            t.reminder_id = self.active_reminder;
        }
    }

    pub(crate) fn complete_reminder(&mut self, token: u64, now: NaiveDateTime) -> bool {
        let Some(index) = self.reminder_index(token) else {
            return false;
        };
        self.active_reminder = 0;
        let task = &mut self.journal.tasks[index];
        task.reminder_id = 0;
        task.snooze = None;
        self.journal.toggle(index, now);
        self.task_ui.editing = None;
        self.task_epoch += 1;
        true
    }
    pub(super) fn snooze_tomorrow(&mut self, token: u64, now: NaiveDateTime) -> bool {
        let Some(at) = now
            .date()
            .succ_opt()
            .and_then(|day| day.and_hms_opt(9, 0, 0))
        else {
            return false;
        };
        self.snooze_until(token, at)
    }
    pub(crate) fn snooze_until(&mut self, token: u64, at: NaiveDateTime) -> bool {
        let Some(index) = self.reminder_index(token) else {
            return false;
        };
        let task = &mut self.journal.tasks[index];
        task.snooze = Some(at.format("%Y-%m-%dT%H:%M:%S").to_string());
        task.reminder_id = 0;
        task.notified = false;
        self.active_reminder = 0;
        true
    }
}
#[cfg(test)]
mod tests {
    use super::super::*;
    use chrono::NaiveDateTime;

    fn now() -> NaiveDateTime {
        NaiveDate::from_ymd_opt(2028, 2, 28)
            .unwrap()
            .and_hms_opt(23, 50, 30)
            .unwrap()
    }
    fn due() -> Task {
        Task {
            text: "Напомнить".into(),
            date: Some("2028-02-28".into()),
            time: Some("23:50".into()),
            reminder: Some(0),
            ..Default::default()
        }
    }
    fn notified() -> Extras {
        let mut e = Extras::default();
        e.journal.tasks.push(due());
        assert!(e.reminder_at(now()).is_some());
        e
    }
    #[test]
    fn notification_open_is_exact_uses_today_and_does_not_change_the_journal() {
        let mut e = notified();
        let token = e.active_reminder;
        e.journal.tasks.insert(0, due());
        let before = e.journal.tasks.clone();
        assert_eq!(
            e.notification_target(now()),
            Some((token, "Напомнить", true))
        );
        assert!(!e.open_notification(token + 1, true, now()));
        assert!(e.task_ui.editing.is_none());
        assert!(e.open_notification(token, true, now()));
        assert_eq!(e.task_ui.editing, Some(1));
        assert_eq!(e.task_ui.filter, "срок:сегодня");
        assert_eq!(e.journal.tasks, before);
        assert!(e.open_notification(token, true, now() + chrono::TimeDelta::days(1)));
        assert!(e.task_ui.filter.is_empty());
    }
    #[test]
    fn notification_target_rejects_ambiguous_unreadable_or_expired_records() {
        let mut e = notified();
        let token = e.active_reminder;
        e.journal.tasks.push(e.journal.tasks[0].clone());
        assert!(e.notification_target(now()).is_none());
        e.journal.tasks.pop();
        e.unreadable = Some(serde_json::Value::Null);
        assert!(e.notification_target(now()).is_none());
        assert!(!e.open_notification(token, false, now()));
        e.unreadable = None;
        e.journal.tasks[0].notified = false;
        assert!(e.notification_target(now()).is_none());
    }
    #[test]
    fn parity09_relative_snooze_rejects_unsupported_input_without_mutating() {
        for minutes in [-1, 0, 7, 120, 1441] {
            let mut e = notified();
            let initial = e.journal.tasks.clone();
            let token = e.active_reminder;
            assert!(!e.snooze_at(now(), minutes));
            assert_eq!(e.journal.tasks, initial);
            assert_eq!(e.active_reminder, token);
        }
    }
    #[test]
    fn parity09_ambiguous_target_cannot_be_snoozed() {
        let mut e = notified();
        e.journal.tasks.push(e.journal.tasks[0].clone());
        let initial = e.journal.tasks.clone();
        assert!(!e.snooze_at(now(), 10));
        assert_eq!(e.journal.tasks, initial);
    }
    #[test]
    fn parity09_valid_presets_clear_token_and_allow_only_one_activation() {
        for minutes in [5, 10, 15, 30, 60, 1440] {
            let mut e = notified();
            assert!(e.snooze_at(now(), minutes));
            let target = now() + chrono::TimeDelta::minutes(minutes);
            let task = &e.journal.tasks[0];
            assert_eq!(task.reminder_id, 0);
            assert!(!task.notified);
            assert!(!task.due_reminder(target - chrono::TimeDelta::seconds(1)));
            assert!(task.due_reminder(target));
            assert!(!e.snooze_at(now(), 10));
        }
    }
    #[test]
    fn parity09_expired_due_time_is_skipped_while_explicit_snooze_still_fires() {
        let mut e = Extras::default();
        e.journal.tasks.push(due());
        let end = now() + chrono::TimeDelta::seconds(30);
        let late = end + chrono::TimeDelta::seconds(1);
        assert!(e.reminder_at(late).is_none());
        assert!(e.reminder_at(end).is_some());
        assert!(e.snooze_at(end, 30));
        assert!(e.reminder_at(end + chrono::TimeDelta::hours(2)).is_some());
    }
    #[test]
    fn parity09_all_day_reminder_skips_new_afternoon_item_but_not_morning_item() {
        let mut e = Extras::default();
        let mut t = due();
        t.time = None;
        t.created_at = Some("2028-02-28 14:00:00".into());
        e.journal.tasks.push(t);
        assert!(e.reminder_at(now()).is_none());
        e.journal.tasks[0].created_at = Some("2028-02-28 08:30:00".into());
        assert!(e.reminder_at(now()).is_some());
    }
    #[test]
    fn parity09_complete_is_single_use_after_move_and_next_reminder_is_distinct() {
        let mut e = notified();
        let old = e.active_reminder;
        e.journal.tasks.insert(0, due());
        assert_eq!(e.reminder_index(old), Some(1));
        assert!(e.complete_reminder(old, now()));
        assert!(e.journal.tasks[1].done);
        assert_eq!(e.journal.tasks[1].completed_at, Some(now().to_string()));
        assert!(!e.journal.tasks[0].done);
        assert!(!e.complete_reminder(old, now()));
        assert!(e.reminder_at(now()).is_some());
        let next = e.active_reminder;
        assert_ne!(old, next);
        assert!(!e.complete_reminder(old, now()));
        assert!(!e.journal.tasks[0].done);
        assert!(e.complete_reminder(next, now()));
    }

    #[test]
    fn parity09_complete_recurring_creates_exactly_one_next_occurrence() {
        let mut e = notified();
        let old = e.active_reminder;
        e.journal.tasks[0].repeat = Repeat::Daily;
        e.journal.tasks[0].every = 1;
        assert!(e.complete_reminder(old, now()));
        assert!(!e.complete_reminder(old, now()));
        assert_eq!(e.journal.tasks.len(), 2);
        let next = &e.journal.tasks[1];
        assert_eq!(next.date.as_deref(), Some("2028-02-29"));
        assert!(!next.done && !next.notified);
        assert_eq!(next.reminder_id, 0);
        assert!(next.snooze.is_none());
        assert!(next.due_reminder(now() + chrono::TimeDelta::days(1)));
    }

    #[test]
    fn parity09_tomorrow_nine_uses_the_next_calendar_date_after_2350() {
        let mut e = notified();
        let old = e.active_reminder;
        assert!(e.snooze_tomorrow(old, now()));
        assert_eq!(
            e.journal.tasks[0].snooze.as_deref(),
            Some("2028-02-29T09:00:00")
        );
        assert!(!e.snooze_tomorrow(old, now()));
        let restored: Task =
            serde_json::from_value(serde_json::to_value(&e.journal.tasks[0]).unwrap()).unwrap();
        let morning = now()
            .date()
            .succ_opt()
            .unwrap()
            .and_hms_opt(9, 0, 0)
            .unwrap();
        assert!(!restored.due_reminder(morning - chrono::TimeDelta::seconds(1)));
        assert!(restored.due_reminder(morning));
        assert!(!e.complete_reminder(old, morning));
    }

    #[test]
    fn parity09_removed_or_completed_record_cannot_mutate_a_neighbour() {
        let mut e = notified();
        let token = e.active_reminder;
        e.journal.tasks[0].done = true;
        e.journal.tasks.push(due());
        assert!(!e.complete_reminder(token, now()));
        e.journal.tasks.remove(0);
        assert!(!e.snooze_tomorrow(token, now()));
        assert!(!e.complete_reminder(token, now()));
        assert_eq!(e.journal.tasks, vec![due()]);
    }

    #[test]
    fn parity09_year_boundary_and_impossible_snooze_are_handled() {
        let mut e = notified();
        let token = e.active_reminder;
        assert!(!e.snooze_tomorrow(token, NaiveDateTime::MAX));
        assert!(!e.snooze_at(NaiveDateTime::MAX, 10));
        let end = NaiveDate::from_ymd_opt(2028, 12, 31)
            .unwrap()
            .and_hms_opt(23, 50, 0)
            .unwrap();
        assert!(e.snooze_tomorrow(token, end));
        assert_eq!(
            e.journal.tasks[0].snooze.as_deref(),
            Some("2029-01-01T09:00:00")
        );
    }
    #[test]
    fn parity09_generated_occurrence_waits_until_its_scheduled_day() {
        let mut task = due();
        task.generated = true;
        task.repeat = Repeat::Daily;
        task.date = Some("2028-02-29".into());
        task.reminder = Some(1440);
        task.day_start_hour = 4;
        let mut e = Extras::default();
        e.journal.tasks.push(task);
        assert!(e.reminder_at(now()).is_none());
        let start = now()
            .date()
            .succ_opt()
            .unwrap()
            .and_hms_opt(4, 0, 0)
            .unwrap();
        assert!(
            e.reminder_at(start - chrono::TimeDelta::seconds(1))
                .is_none()
        );
        assert!(e.reminder_at(start).is_some());
    }
    #[test]
    fn parity09_snapshot_may_rebind_only_a_single_unique_item() {
        let e = notified();
        let mut same = e.journal.tasks[0].clone();
        same.reminder_id = 0;
        let mut ambiguous = vec![same.clone(), same.clone()];
        e.restore_reminder_target(&mut ambiguous);
        assert!(ambiguous.iter().all(|t| t.reminder_id == 0));
        let mut reordered = vec![Task::default(), same];
        e.restore_reminder_target(&mut reordered);
        assert_eq!(reordered[1].reminder_id, e.active_reminder);
        assert_eq!(reordered[0].reminder_id, 0);
    }
}

#[cfg(test)]
mod all_day_tests {
    use super::*;
    use serde_json::json;
    fn at(h: u32, m: u32) -> NaiveDateTime {
        chrono::NaiveDate::from_ymd_opt(2026, 12, 27)
            .unwrap()
            .and_hms_opt(h, m, 0)
            .unwrap()
    }
    fn book(minute: i32, enabled: bool) -> Extras {
        Extras::new(&json!({"all_day":{"enabled": enabled,"minute":minute},
         "tasks":[{"text":"День","date":"2026-12-27","reminder":15}]}))
    }
    #[test]
    fn new_days_have_a_trigger_while_legacy_and_explicit_opt_out_stay_silent() {
        let task = |s| crate::extras::natural::parse(s, None, at(8, 0)).task;
        assert_eq!(task("Отчёт завтра").reminder, Some(0));
        assert_eq!(task("Отчёт завтра без напоминания").reminder, None);
        let mut e = Extras::new(&json!({"tasks":[{"text":"Ранее","date":"2026-12-27"}]}));
        assert_eq!(e.reminder_at(at(9, 0)), None);
        e.draft = "Задача".into();
        e.add_task(Some(at(9, 0).date()));
        assert_eq!(e.journal.tasks[0].reminder, Some(0));
    }
    #[test]
    fn a_second_due_entry_survives_a_slow_first_response_but_not_edits_or_restart() {
        let new = || {
            Extras::new(&json!({"tasks":[
                {"text":"Одна","date":"2026-12-27","time":"09:00","reminder":0},
                {"text":"Другая","date":"2026-12-27","time":"09:00","reminder":0}
            ]}))
        };
        let mut e = new();
        assert!(e.reminder_at(at(9, 0)).unwrap().contains("Одна"));
        let mut restored = Extras::new(&e.value());
        assert_eq!(restored.reminder_at(at(9, 2)), None);
        assert!(
            e.reminder_at(at(9, 2))
                .is_some_and(|s| s.contains("Другая"))
        );
        assert_eq!(e.reminder_at(at(9, 2)), None);
        for action in 0..3 {
            let mut e = new();
            e.reminder_at(at(9, 0)).unwrap();
            let t = &mut e.journal.tasks[1];
            match action {
                0 => t.time = Some("10:00".into()),
                1 => t.done = true,
                _ => t.reminder = None,
            }
            assert_eq!(e.reminder_at(at(9, 2)), None);
        }
    }
    #[test]
    fn controls_render_without_mutating_the_profile() {
        let mut e = book(8 * 60 + 17, true);
        let before = e.value();
        let labels = crate::extras::rendered_labels(|ui| e.all_day_settings(ui));
        for label in [
            "Напоминать о задачах без времени",
            "08",
            "17",
            "Вернуть 09:00",
        ] {
            assert!(labels.contains(label), "{labels}");
        }
        assert_eq!(e.value(), before);
        let plain = Extras::new(&json!({"tasks":[]}));
        assert!(plain.value().get("all_day").is_none());
    }
    #[test]
    fn all_day_fold_chooses_actual_instant_for_each_lead() {
        let zone = chrono_tz::Europe::Berlin;
        let opt = AllDay {
            minute: 150,
            enabled: true,
        };
        let hour = |m| {
            opt.instant(&zone, "2026-10-25".parse().unwrap(), m)
                .unwrap()
                .naive_utc()
        };
        assert_eq!(hour(0).to_string(), "2026-10-25 01:30:00");
        assert_eq!(hour(60).to_string(), "2026-10-25 00:30:00");
    }
    #[test]
    fn late_creation_and_older_unopened_reminders() {
        let mut e = book(13 * 60, true);
        e.journal.tasks[0].created_at = Some("2026-12-27 12:46:50".into());
        assert_eq!(e.reminder_at(at(14, 0)), None);
        e.journal.tasks[0].created_at = Some("2026-12-27 12:44:00".into());
        assert!(e.reminder_at(at(14, 0)).is_some());
        let mut e = book(13 * 60, true);
        assert!(e.reminder_at(at(9, 0) + TimeDelta::days(1)).is_none());
    }
    #[test]
    fn local_times_follow_spring_gap_and_fall_overlap() {
        let berlin = chrono_tz::Europe::Berlin;
        let time = AllDay {
            minute: 150,
            enabled: true,
        };
        let stamp = |date: &str, lead| {
            time.trigger(&berlin, date.parse().unwrap(), lead)
                .unwrap()
                .to_string()
        };
        assert_eq!(stamp("2026-03-29", 0), "2026-03-29 03:30:00");
        assert_eq!(stamp("2026-03-29", 60), "2026-03-29 01:30:00");
        assert_eq!(stamp("2026-10-25", 60), "2026-10-25 02:30:00");
    }
    #[test]
    fn saved_time_respects_the_lead_interval() {
        let journal = book(14 * 60 + 17, true);
        let mut reloaded = Extras::new(&journal.value());
        assert_eq!(reloaded.reminder_at(at(14, 1)), None);
        assert!(reloaded.reminder_at(at(14, 2)).unwrap().contains("День"));
        assert_eq!(reloaded.reminder_at(at(14, 3)), None);
    }
    #[test]
    fn disabled_keeps_timed_entries_and_explicit_snoozes() {
        let mut e = book(300, false);
        assert_eq!(e.reminder_at(at(10, 0)), None);
        e.journal.tasks[0].snooze = Some("2026-12-27T10:11:00".into());
        assert!(e.reminder_at(at(10, 11)).is_some());
        let mut e = book(300, false);
        e.journal.tasks[0].time = Some("11:00".into());
        assert!(e.reminder_at(at(10, 45)).is_some());
    }
    #[test]
    fn midnight_advance_and_invalid_time_match_deskbox() {
        let mut e = book(10, true);
        let prev = at(23, 55) - TimeDelta::days(1);
        assert!(e.reminder_at(prev - TimeDelta::seconds(1)).is_none());
        assert!(e.reminder_at(prev).is_some());
        for v in [-1, 1440, 10000] {
            let mut e = book(v, true);
            assert!(e.reminder_at(at(8, 44)).is_none());
            assert!(e.reminder_at(at(8, 45)).is_some());
        }
    }
    #[test]
    fn concurrent_reminders_start_with_the_earliest_due_date() {
        let mut e = Extras::new(&json!({"tasks":[
            {"text":"Вечер","date":"2026-12-27","time":"19:00","reminder":600},
            {"text":"Начало","date":"2026-12-27","time":"09:00","reminder":0}
        ]}));
        assert!(e.reminder_at(at(9, 0)).unwrap().contains("Начало"));
        assert!(e.reminder_at(at(9, 0)).unwrap().contains("Вечер"));
    }
}
