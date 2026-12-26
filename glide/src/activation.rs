//! Glide Rust task notifications. GPL-3.0-only.
//! Adapted from DeskBox 1.6.5 TodoNotificationActivationRouter and
//! TryShowNativeTodoReminderNotification, © 2026 Tianyu Zhu.
//! Opt-in Windows notifications. Protocol activations carry a single opaque capability.
//! Aggregated reminders can only navigate, in either delivery mode.
mod group;
#[path = "extras/tasks/reminders/native.rs"]
mod native;
mod reopen;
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

const URI_PREFIX: &str = "glide-rust://reminder/";

/// A reminder is never a URL to be resolved, decoded or trimmed. No query,
/// Windows command, task identifier, alternative origin or profile may follow.
pub(crate) fn reminder_token(uri: &str) -> Option<[u8; 32]> {
    let text = uri.strip_prefix(URI_PREFIX)?;
    if text.len() != 64 || !text.bytes().all(|c| matches!(c, b'0'..=b'9' | b'a'..=b'f')) {
        return None;
    }
    let mut token = [0; 32];
    for (i, byte) in token.iter_mut().enumerate() {
        *byte = u8::from_str_radix(&text[i * 2..i * 2 + 2], 16).ok()?;
    }
    Some(token)
}

#[derive(Default)]
pub(crate) struct Notifications {
    gate: Gate,
    delivery: Option<native::Delivery>,
    status: Option<String>,
    after_exit: bool,
    outstanding: Option<reopen::Store>,
}

struct Offer<'a> {
    target: Target,
    title: &'a str,
    today: bool,
    summary: Option<crate::extras::DueBatch>,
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
    let summary = d.task_summary;
    let (token, title, today) = journal(d, owner)?.notification_target(now)?;
    Some(Offer {
        target: Target::new(owner, token)?,
        title,
        today: summary.map_or(today, |s| s.today),
        summary,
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

fn apply_action<T: TimeZone>(
    tasks: &mut Extras,
    item: u64,
    action: Action,
    now: &DateTime<T>,
) -> Option<Outcome> {
    let local = now.naive_local();
    match action {
        Action::Open { today } => tasks
            .open_notification(item, today, local)
            .then_some(Outcome::Opened),
        Action::Complete => tasks
            .complete_reminder(item, local)
            .then_some(Outcome::Completed),
        Action::Snooze(choice) => {
            let at = until(now, choice)?;
            tasks.snooze_until(item, at).then_some(Outcome::Snoozed(at))
        }
    }
}

impl Notifications {
    /// Cancel explicitly on dismissal or revocation. A normal exit must leave
    /// the opt-in protocol alert alive, so this is deliberately not Drop.
    fn cancel(&mut self) {
        if let Some(active) = self.delivery.take() {
            active.dismiss();
        }
        if let Some(store) = self.outstanding.take() {
            store.revoke();
        }
    }

    pub(crate) fn revoke(&mut self, layout: &std::path::Path) {
        self.cancel();
        self.after_exit = false;
        if let Some(store) = reopen::Store::live(layout) {
            store.revoke();
        }
    }

    pub(crate) fn activate(&mut self, d: &mut Desk, ctx: &Context, token: [u8; 32]) -> bool {
        if crate::testing() || !crate::links::registered() {
            return false;
        }
        let Some(store) = reopen::Store::live(&d.path) else {
            return false;
        };
        let now = Local::now();
        let Some(grant) = store.claim(token, now.timestamp()) else {
            return false;
        };
        let owner = grant.owner;
        if self.outstanding.take().is_some() {
            let active = self.delivery.take();
            let target = active.as_ref().map(|a| a.target);
            if let Some(active) = active {
                active.dismiss();
            }
            if !target.is_some_and(|target| {
                self.gate.consume(target)
                    && current(d, now.naive_local()).is_some_and(|o| o.target == target)
            }) {
                return false;
            }
        }
        let Some(result) = reopen::apply_saved(d, grant, &now) else {
            d.files
                .notice
                .set("Задача изменилась или недоступна. Действие отменено.");
            return false;
        };
        self.present_owner(d, ctx, owner, result);
        true
    }

    /// This control belongs only to the local UI. No import, saved preference,
    /// remote settings delta or restored profile can opt the user in.
    pub(crate) fn settings(&mut self, ui: &mut Ui) {
        let mut allow = self.gate.allowed();
        ui.weak("В уведомлении Windows будет видна первая строка задачи, в том числе на экране блокировки, если это разрешено в Windows.");
        if ui
            .checkbox(
                &mut allow,
                "Разрешить уведомления Windows о задачах до выхода из Glide Rust",
            )
            .changed()
        {
            self.gate.consent(allow);
            self.cancel();
            self.after_exit = false;
            self.status = None;
        }
        let linked = allow && !crate::testing() && crate::links::registered();
        if !linked && self.after_exit {
            self.after_exit = false;
            self.cancel();
        }
        if ui
            .add_enabled(
                linked,
                eframe::egui::Checkbox::new(
                    &mut self.after_exit,
                    "Разрешить открытие и действия с задачей после выхода",
                ),
            )
            .changed()
            && !self.after_exit
            && self.outstanding.is_some()
        {
            self.cancel();
        }
        if self.after_exit {
            ui.weak("Для новых уведомлений кнопки работают 10 минут с момента показа, даже после закрытия Glide Rust. Нажатие запустит приложение. В профиле сохраняется одноразовое разрешение, защищённое Windows.");
        } else if allow && !linked {
            ui.weak("Для действий после выхода сначала разрешите открытие ссылок glide-rust:// в системной интеграции.");
        } else {
            ui.weak("Обычные кнопки действуют, пока открыто напоминание в Glide Rust.");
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
            self.cancel();
            return;
        }
        let now = Local::now();
        let Some(offer) = current(d, now.naive_local()) else {
            self.gate.offer(None);
            self.cancel();
            return;
        };
        let target = offer.target;
        let stamp = Id::unique((offer.title, offer.summary));
        if self.gate.offer(Some(target)) {
            self.cancel();
            self.status = None;
            let mut xml = offer.foreground();
            if self.after_exit {
                if crate::links::registered()
                    && let Some(store) = reopen::Store::live(&d.path)
                    && let Some(keys) = reopen::random_keys()
                    && let Some((receipt, protocol)) = reopen::prepare(d, &now, keys)
                    && store.save(&receipt)
                {
                    xml = protocol;
                    self.outstanding = Some(store);
                } else {
                    self.status = Some(
                        "Для этой задачи кнопки доступны только в открытом приложении.".into(),
                    );
                }
            }
            self.delivery = native::start(ctx, target, stamp, xml, self.outstanding.is_some());
            if self.delivery.is_none() {
                self.cancel();
                self.gate.consume(target);
                self.unavailable(d);
            }
            return;
        }
        let Some(active) = &self.delivery else {
            return;
        };
        if active.target != target || active.stamp != stamp {
            self.cancel();
            self.gate.consume(target);
            self.status = Some("Задача изменилась. Используйте напоминание в Glide Rust.".into());
            return;
        }
        let Some(reply) = active.poll() else {
            return;
        };
        self.cancel();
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
        if !self.gate.consume(target)
            || current(d, local)?.target != target
            || (d.task_summary.is_some() && !matches!(action, Action::Open { .. }))
        {
            return None;
        }
        let result = apply_action(journal(d, target.owner)?, target.item, action, now)?;
        d.alert = None;
        d.alert_owner = None;
        d.task_summary = None;
        Some(result)
    }

    fn present(&mut self, d: &mut Desk, ctx: &Context, target: Target, result: Outcome) {
        self.present_owner(d, ctx, target.owner, result);
    }

    fn present_owner(&mut self, d: &mut Desk, ctx: &Context, owner: Option<u64>, result: Outcome) {
        let message = match result {
            Outcome::Opened => {
                if let Some(id) = owner {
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
mod reopen_tests;
#[cfg(test)]
#[path = "extras/tasks/reminders/activation_tests.rs"]
mod tests;
