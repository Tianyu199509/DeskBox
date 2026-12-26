// SPDX-License-Identifier: GPL-3.0-only
//! Glide Rust. Adapted from DeskBox 1.6.5 © 2026 Tianyu Zhu.
//! Session-only bin coordinator. No paths, receipts or permissions are persisted.
//! No shell, filesystem, polling thread, empty-bin or permanent-delete operation.
#![forbid(unsafe_code)]

mod batch;
mod paths;
#[cfg(test)]
mod tests;

#[cfg(test)]
use batch::Report;
pub use batch::{Completed, Review};
pub use paths::Target;
use std::{
    sync::{Arc, Weak},
    time::{Duration, Instant},
};

/// Only the trusted host can supply an adapter. Tests use an in-memory model.
/// Implementations must fail closed, including on reparse points, remote volumes,
/// virtualized or protected locations, ambiguous identities and unsupported undo.
pub trait Adapter {
    /// Dropping the last watch must detach the change source.
    type Watch;
    type Identity: Eq;
    type Receipt;

    fn watch(&mut self) -> Option<Self::Watch>;
    fn count(&mut self) -> Option<i64>;
    /// Authorize a local recyclable item and identify this version of the item.
    /// Never open a shortcut's destination when the shortcut is the source.
    fn inspect(&mut self, path: &str) -> Result<Self::Identity, Failure>;
    /// False leaves only the explicit, non-mutating Explorer handoff.
    fn can_recycle(&mut self, _path: &str, _id: &Self::Identity) -> bool {
        true
    }
    /// Must atomically recheck identity and policy, and return a unique undo
    /// receipt only after a reversible move. Never fall back to deletion.
    fn move_to_bin(
        &mut self,
        path: &str,
        expected: &Self::Identity,
    ) -> Result<Self::Receipt, Failure>;
    /// Verify the original location and receipt. Never overwrite a collision.
    fn restore(&mut self, path: &str, receipt: &Self::Receipt) -> Result<(), Failure>;
    fn reveal_source(&mut self, _path: &str, _id: &Self::Identity) -> Result<(), Failure> {
        Err(Failure::Blocked)
    }
    fn reveal_receipt(&mut self, _path: &str, _receipt: &Self::Receipt) -> Result<(), Failure> {
        Err(Failure::Blocked)
    }
}

#[derive(Debug, PartialEq, Eq)]
pub enum Failure {
    Blocked,
    #[cfg_attr(not(test), allow(dead_code))]
    Failed,
    /// A mutation may have happened. Do not retry or continue the batch.
    Unverified,
}

/// Explicit, separate user decisions for access, a specific batch and its undo.
#[derive(Clone, Copy, PartialEq, Eq)]
pub enum Decision {
    Confirm,
    Cancel,
}

#[derive(Debug, PartialEq, Eq)]
pub enum Error {
    Access,
    Cancelled,
    Expired,
    InvalidRoots,
    NothingToDo,
    NestedPaths,
    TooLarge,
    Unavailable,
    WrongTarget,
    Explorer,
}

impl std::fmt::Display for Error {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str(match self {
            Self::Access => "Нет разрешения для этой карточки корзины.",
            Self::Cancelled => "Действие отменено.",
            Self::Expired => "Время подтверждения истекло. Проверьте список заново.",
            Self::InvalidRoots => "Не заданы защищённые папки Glide Rust или указан неверный путь.",
            Self::NestedPaths => "Выберите папку или её содержимое по отдельности.",
            Self::NothingToDo => "Нет доступных элементов для этой операции.",
            Self::TooLarge => "Слишком большой список. Перетащите меньше элементов.",
            Self::Unavailable => "Не удалось получить состояние корзины.",
            Self::WrongTarget => "Перетащите элементы на карточку корзины или её системный ярлык.",
            Self::Explorer => {
                "Не удалось безопасно выделить объект. Проверьте его расположение в Проводнике."
            }
        })
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct State {
    pub count: u64,
}

impl State {
    pub fn is_empty(self) -> bool {
        self.count == 0
    }

    pub fn badge(self) -> String {
        match self.count {
            0 => String::new(),
            1..=999 => self.count.to_string(),
            _ => "999+".into(),
        }
    }

    /// Only this projection may be exposed as deviceState to a granted widget.
    pub fn token(self, name: &str) -> Option<String> {
        match name {
            "recycleBinCount" | "recycleBinItems" => Some(self.count.to_string()),
            "recycleBinStatus" if self.is_empty() => Some("Корзина пуста".into()),
            "recycleBinStatus" => {
                let noun = match (self.count % 100, self.count % 10) {
                    (11..=14, _) => "элементов",
                    (_, 1) => "элемент",
                    (_, 2..=4) => "элемента",
                    _ => "элементов",
                };
                Some(format!("В корзине {} {noun}", self.count))
            }
            _ => None,
        }
    }
}

/// Dropping this non-cloneable handle revokes the card's own authority. Each
/// reader consumes changes independently, without executing subscriber code.
#[must_use]
pub struct Subscription<W> {
    watch: Arc<W>,
    owner: Arc<()>,
    seen: Option<State>,
}

pub struct Bin<A: Adapter> {
    adapter: A,
    policy: paths::Policy,
    watcher: Weak<A::Watch>,
    state: State,
    due: Option<Instant>,
}

impl<A: Adapter> Bin<A> {
    /// Include the host binary, data, staging and any additional system roots.
    /// This constructor never touches the adapter.
    pub fn new(adapter: A, protected: &[&str]) -> Result<Self, Error> {
        Ok(Self {
            adapter,
            policy: paths::Policy::new(protected)?,
            watcher: Weak::new(),
            state: State { count: 0 },
            due: None,
        })
    }

    /// Grant count updates and eligibility checks on deliberate bin drops.
    /// This does not grant permission to move or restore anything.
    pub fn subscribe(&mut self, decision: Decision) -> Result<Subscription<A::Watch>, Error> {
        if decision != Decision::Confirm {
            return Err(Error::Cancelled);
        }
        let watch = if let Some(watch) = self.watcher.upgrade() {
            watch
        } else {
            let watch = Arc::new(self.adapter.watch().ok_or(Error::Unavailable)?);
            let count = self.adapter.count().ok_or(Error::Unavailable)?;
            self.state.count = count.max(0) as u64;
            self.watcher = Arc::downgrade(&watch);
            self.due = None;
            watch
        };
        Ok(Subscription {
            watch,
            owner: Arc::new(()),
            seen: None,
        })
    }

    pub fn current(&self, sub: &Subscription<A::Watch>) -> Option<State> {
        self.watcher
            .ptr_eq(&Arc::downgrade(&sub.watch))
            .then_some(self.state)
    }

    pub fn take_change(&self, sub: &mut Subscription<A::Watch>) -> Option<State> {
        let current = self.current(sub)?;
        if sub.seen.replace(current) == Some(current) {
            None
        } else {
            Some(current)
        }
    }

    /// Host event input. Coalesce bursts and ask the host for just one wakeup.
    pub fn changed(&mut self, now: Instant) {
        if self.watcher.strong_count() != 0 {
            self.due = now.checked_add(Duration::from_millis(320));
        }
    }

    pub fn deadline(&self) -> Option<Instant> {
        self.due.filter(|_| self.watcher.strong_count() != 0)
    }

    pub fn tick(&mut self, now: Instant) {
        if self.deadline().is_some_and(|due| now >= due) {
            self.due = None;
            self.refresh();
        }
    }

    // Preserve the last known (or optimistically updated) count on failure.
    fn refresh(&mut self) {
        if let Some(count) = self.adapter.count() {
            self.state.count = count.max(0) as u64;
        }
    }
}
