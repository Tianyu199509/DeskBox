//! Glide Rust task notifications. GPL-3.0-only.
//! Adapted from DeskBox 1.6.5 TodoNotificationActivationRouter and
//! TryShowNativeTodoReminderNotification, © 2026 Tianyu Zhu.
//! One current in-app alert, no persistent registrations or command-line activation.
#[path = "extras/tasks/reminders/native.rs"]
mod native;
#[path = "extras/tasks/reminders/router.rs"]
mod router;

use crate::{
    extras::Extras,
    widgets::{Key, Tool},
    workspace::{Desk, Page},
};
use chrono::{DateTime, Local, NaiveDateTime, TimeDelta, TimeZone, Timelike};
use eframe::egui::{Context, Id, Ui, ViewportCommand, ViewportId};
use router::{Action, Delay, Gate, Target};

#[derive(Default)]
pub(crate) struct Notifications {
    gate: Gate,
    delivery: Option<native::Delivery>,
    status: Option<String>,
}

struct Offer<'a> {
    target: Target,
    title: &'a str,
    today: bool,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Outcome {
    Opened,
    Completed,
    Snoozed(NaiveDateTime),
}

// The owner is supplied by the workspace, never by the button's arguments.
// In particular an absent or duplicate widget cannot fall back to the main list.
fn journal(d: &mut Desk, owner: Option<u64>) -> Option<&mut Extras> {
    let Some(id) = owner else {
        return Some(&mut d.tools);
    };
    let mut matches = d.instances.iter_mut().filter(|r| r.id == id);
    let primary = matches.next()?;
    if matches.next().is_some() {
        return None;
    }
    primary.task_data()
}

fn current(d: &mut Desk, now: NaiveDateTime) -> Option<Offer<'_>> {
    if d.alert.is_none() || d.timer_notice.is_some() {
        return None;
    }
    let owner = d.alert_owner;
    let (token, title, today) = journal(d, owner)?.notification_target(now)?;
    Some(Offer {
        target: Target::new(owner, token)?,
        title,
        today,
    })
}

// Relative presets are elapsed time, tomorrow is a calendar date. The existing
// journal stores local wall time to the second, so it cannot represent a fold.
fn until<T: TimeZone>(now: &DateTime<T>, choice: Delay) -> Option<NaiveDateTime> {
    let local = now.naive_local();
    let relative = |minutes| {
        now.clone()
            .checked_add_signed(TimeDelta::minutes(minutes))?
            .naive_local()
            .with_nanosecond(0)
    };
    let at = match choice {
        Delay::Tomorrow => local.date().succ_opt()?.and_hms_opt(9, 0, 0)?,
        Delay::Ten => relative(10)?,
        Delay::Thirty => relative(30)?,
        Delay::Hour => relative(60)?,
    };
    (at > local && now.timezone().from_local_datetime(&at).single().is_some()).then_some(at)
}

impl Notifications {
    /// This control belongs only to the local UI. No import, saved preference,
    /// remote settings delta or restored profile can opt the user in.
    pub(crate) fn settings(&mut self, ui: &mut Ui) {
        let mut allow = self.gate.allowed();
        ui.weak("В уведомлении Windows будет видна первая строка задачи, в том числе на экране блокировки, если это разрешено в Windows. Кнопки работают, пока открыто исходное напоминание.");
        if ui
            .checkbox(
                &mut allow,
                "Разрешить уведомления Windows о задачах до выхода из Glide Rust",
            )
            .changed()
        {
            self.gate.consent(allow);
            self.delivery = None;
            self.status = None;
        }
        if allow {
            ui.weak(
                self.status
                    .as_deref()
                    .unwrap_or("Встроенные напоминания остаются включёнными."),
            );
        }
    }

    /// Call from the main app loop. Neither the worker nor WinRT can borrow a journal.
    pub(crate) fn update(&mut self, d: &mut Desk, ctx: &Context) {
        if !self.gate.allowed() || crate::testing() || d.alert.is_none() || d.timer_notice.is_some()
        {
            self.gate.offer(None);
            self.delivery = None;
            return;
        }
        let now = Local::now();
        let Some(offer) = current(d, now.naive_local()) else {
            self.gate.offer(None);
            self.delivery = None;
            return;
        };
        let target = offer.target;
        let stamp = Id::unique(offer.title);
        if self.gate.offer(Some(target)) {
            self.delivery = None;
            self.status = None;
            let xml = target.xml(offer.title, offer.today);
            self.delivery = native::start(ctx, target, stamp, xml);
            if self.delivery.is_none() {
                self.gate.consume(target);
                self.unavailable(d);
            }
            return;
        }
        let Some(active) = &self.delivery else {
            return;
        };
        if active.target != target || active.stamp != stamp {
            self.delivery = None;
            self.gate.consume(target);
            self.status = Some("Задача изменилась. Используйте напоминание в Glide Rust.".into());
            return;
        }
        let Some(reply) = active.poll() else {
            return;
        };
        self.delivery = None;
        match reply {
            native::Reply::Action(action) => {
                if let Some(result) = self.accept(d, target, action, &now) {
                    self.present(d, ctx, target, result);
                } else {
                    self.status =
                        Some("Действие недоступно. Проверьте задачу в Glide Rust.".into());
                }
            }
            native::Reply::Unavailable => {
                self.gate.consume(target);
                self.unavailable(d);
            }
            native::Reply::Expired => {
                self.gate.consume(target);
                self.status = Some(
                    "Срок действия уведомления Windows истёк. Напоминание доступно в приложении."
                        .into(),
                );
            }
            native::Reply::Invalid => {
                self.gate.consume(target);
                self.status = Some("Действие не распознано. Выберите его в Glide Rust.".into());
            }
        }
    }

    fn unavailable(&mut self, d: &mut Desk) {
        let message = "Уведомления Windows недоступны. Напоминания остаются в Glide Rust.";
        self.status = Some(message.into());
        d.files.notice.set(message);
    }

    fn accept<T: TimeZone>(
        &mut self,
        d: &mut Desk,
        target: Target,
        action: Action,
        now: &DateTime<T>,
    ) -> Option<Outcome> {
        let local = now.naive_local();
        if !self.gate.consume(target) || current(d, local)?.target != target {
            return None;
        }
        let tasks = journal(d, target.owner)?;
        let result = match action {
            Action::Open { today } => tasks
                .open_notification(target.item, today, local)
                .then_some(Outcome::Opened)?,
            Action::Complete => tasks
                .complete_reminder(target.item, local)
                .then_some(Outcome::Completed)?,
            Action::Snooze(choice) => {
                let at = until(now, choice)?;
                tasks
                    .snooze_until(target.item, at)
                    .then_some(Outcome::Snoozed(at))?
            }
        };
        d.alert = None;
        d.alert_owner = None;
        Some(result)
    }

    fn present(&mut self, d: &mut Desk, ctx: &Context, target: Target, result: Outcome) {
        let message = match result {
            Outcome::Opened => {
                if let Some(id) = target.owner {
                    let key = Key::Instance(id);
                    d.expose(key);
                    d.raised = true;
                    let host = d.groups.focus(key);
                    d.expose(host);
                    ctx.send_viewport_cmd_to(host.id(), ViewportCommand::Focus);
                } else {
                    d.go(Page::Tool(Tool::Tasks));
                    d.show_manager(ctx);
                }
                None
            }
            Outcome::Completed => Some("Задача выполнена".to_owned()),
            Outcome::Snoozed(at) => Some(format!(
                "Напоминание отложено до {}",
                at.format("%d.%m.%Y %H:%M")
            )),
        };
        if let Some(text) = &message {
            d.files.notice.set(text.as_str());
        }
        self.status = message;
        ctx.request_repaint_of(ViewportId::ROOT);
    }
}
#[cfg(test)]
#[path = "extras/tasks/reminders/activation_tests.rs"]
mod tests;
