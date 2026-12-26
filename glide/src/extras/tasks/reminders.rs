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

pub(super) fn ready(task: &Task, now: NaiveDateTime) -> bool {
    if !task.due_reminder(now) {
        return false;
    }
    let Some(day) = task.due() else { return false };
    if task.generated && day > task.schedule_date(now) {
        return false;
    }
    // Explicitly requested snoozes survive both the due date and a restart.
    if task
        .snooze
        .as_deref()
        .is_some_and(|s| NaiveDateTime::parse_from_str(s, "%Y-%m-%dT%H:%M:%S").is_ok())
    {
        return true;
    }
    let grace = TimeDelta::minutes(1);
    if let Some(clock) = task.clock() {
        return now - day.and_time(clock) <= grace;
    }
    let Some(morning) = day.and_hms_opt(9, 0, 0).and_then(|d| {
        d.checked_sub_signed(TimeDelta::minutes(i64::from(
            task.reminder.unwrap_or_default(),
        )))
    }) else {
        return false;
    };
    if now - morning <= grace {
        return true;
    }
    let created = task.created_at.as_deref().and_then(|s| {
        NaiveDateTime::parse_from_str(s, "%Y-%m-%d %H:%M:%S%.f")
            .or_else(|_| s.parse::<NaiveDateTime>())
            .or_else(|_| chrono::DateTime::parse_from_rfc3339(s).map(|d| d.naive_local()))
            .ok()
    });
    now.date() == morning.date() && created.is_none_or(|start| start <= morning)
}

impl Extras {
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
