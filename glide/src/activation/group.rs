//! One notification per scan, as in DeskBox TodoReminderService.BuildNotification.
//! The first task is a navigation target only when the batch has multiple items.
use super::{Desk, NaiveDateTime, Offer, journal, router};
use crate::extras::DueBatch;

impl Desk {
    pub(crate) fn poll_task_alert(&mut self, now: NaiveDateTime, utc: Option<NaiveDateTime>) {
        let mut first: Option<(Option<u64>, DueBatch)> = None;
        let mut lists = Vec::new();
        let mut count = 0;
        let mut today = false;
        let mut include = |owner: Option<u64>, batch: Option<DueBatch>| {
            let Some(batch) = batch else {
                return;
            };
            count += batch.count;
            today |= batch.today;
            lists.push(owner);
            if first.is_none_or(|(_, old)| (batch.date, batch.clock) < (old.date, old.clock)) {
                first = Some((owner, batch));
            }
        };
        // All lists see the very same clock, including across a DST fold.
        // Preserve the previous stable tie order for equal due times.
        for r in &mut self.instances {
            let id = r.id;
            if let Some(tasks) = r.task_data() {
                include(Some(id), tasks.due_batch(now, utc));
            }
        }
        include(None, self.tools.due_batch(now, utc));
        if self.alert.is_some() || self.timer_notice.is_some() {
            // Entries have only been queued. Leave the existing task, timer,
            // native notification and its controls completely undisturbed.
            return;
        }
        self.task_summary = None;
        let Some((owner, earliest)) = first else {
            return;
        };
        if lists.iter().any(|id| journal(self, *id).is_none()) {
            return;
        }
        let Some(label) = journal(self, owner).and_then(|j| j.acknowledge_batch(true)) else {
            return;
        };
        for id in lists.into_iter().filter(|id| *id != owner) {
            if let Some(j) = journal(self, id) {
                j.acknowledge_batch(false);
            }
        }
        self.task_summary = (count > 1).then_some(DueBatch {
            count,
            today,
            ..earliest
        });
        self.alert_owner = owner;
        self.alert = Some(
            match owner.and_then(|id| self.instances.iter().find(|r| r.id == id)) {
                Some(r) => format!("{} · {label}", r.label),
                None => label,
            },
        );
    }
}

impl DueBatch {
    pub(crate) fn heading(self) -> String {
        let noun = match (self.count % 100, self.count % 10) {
            (11..=14, _) => "задач",
            (_, 1) => "задача",
            (_, 2..=4) => "задачи",
            _ => "задач",
        };
        format!("Напоминание · {} {noun}", self.count)
    }

    pub(super) fn xml(self, title: &str, activation: &str, launch: &str) -> String {
        let heading = self.heading();
        let date = self.date.format("%d.%m.%Y");
        let time = self
            .clock
            .map(|t| t.format(" %H:%M").to_string())
            .unwrap_or_default();
        let text = router::escape_title(title);
        format!(
            r#"<toast activationType="{activation}" launch="{launch}">
<visual><binding template="ToastGeneric"><text>{heading}</text><text>{date}{time} · {text}</text></binding></visual>
<actions><action content="Показать" activationType="{activation}" arguments="{launch}"/></actions></toast>"#
        )
    }
}

impl Offer<'_> {
    pub(super) fn foreground(&self) -> String {
        if let Some(summary) = self.summary {
            summary.xml(
                self.title,
                "foreground",
                &self.target.open_arguments(self.today),
            )
        } else {
            self.target.xml(self.title, self.today)
        }
    }
}
