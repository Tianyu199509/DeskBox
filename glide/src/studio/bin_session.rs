// SPDX-License-Identifier: GPL-3.0-only
//! The worker owns all receipts. Only the trusted host sees names during review.
use super::recycle::{
    Adapter, Bin, Completed, Decision, Error, Review, State, Subscription, Target,
};
use std::{
    sync::{
        Arc,
        atomic::{AtomicBool, Ordering},
    },
    time::{Duration, Instant},
};

pub(super) enum Request {
    Explorer,
    Refresh,
    Review(Vec<String>),
    ReviewUndo,
    Decide(bool),
}

// Each request has its own one-way stop signal. Closing the channel alone
// would leave the last confirmed request in the queue, ready to execute.
pub(super) struct Job {
    pub request: Request,
    pub cancelled: Arc<AtomicBool>,
}

pub(super) struct View {
    pub state: State,
    pub prompt: Option<String>,
    pub message: String,
    pub can_undo: bool,
    pub restoring: bool,
    pub can_reveal: bool,
    pub manual_only: bool,
}

enum Pending<I> {
    Move(Review<I>),
    Undo(Instant),
}

pub(super) struct Session<A: Adapter> {
    bin: Bin<A>,
    watch: Subscription<A::Watch>,
    pending: Option<Pending<A::Identity>>,
    batch: Option<Completed<A::Receipt>>,
    state: State,
    message: String,
}

impl<A: Adapter> Session<A> {
    pub fn start(adapter: A, protected: &[&str], decision: Decision) -> Result<Self, Error> {
        let mut bin = Bin::new(adapter, protected)?;
        let mut watch = bin.subscribe(decision)?;
        let state = bin.take_change(&mut watch).ok_or(Error::Unavailable)?;
        Ok(Self {
            bin,
            watch,
            pending: None,
            batch: None,
            state,
            message: String::new(),
        })
    }

    fn act(&mut self, job: Job, now: Instant) -> Result<(), Error> {
        let Job { request, cancelled } = job;
        if cancelled.load(Ordering::Acquire) {
            self.pending = None;
            return Err(Error::Cancelled);
        }
        match request {
            Request::Explorer => {
                match self.pending.take().ok_or(Error::NothingToDo)? {
                    Pending::Move(review) => {
                        self.bin.reveal_source(&self.watch, review, now)?;
                        self.message="Файл выделен в Проводнике. Для переноса перетащите его в корзину. Отмените любое предложение удалить безвозвратно. Вернуть файл можно из корзины Windows.".into();
                    }
                    Pending::Undo(start) => {
                        if now
                            .checked_duration_since(start)
                            .is_none_or(|age| age >= Duration::from_secs(90))
                        {
                            return Err(Error::Expired);
                        }
                        self.bin.reveal_receipt(
                            &self.watch,
                            self.batch.as_ref().ok_or(Error::NothingToDo)?,
                        )?;
                        self.message="Проверьте выделенный объект в корзине Windows и выберите «Восстановить».".into();
                    }
                }
            }
            Request::Refresh => {
                self.bin.changed(now);
                if let Some(when) = self.bin.deadline() {
                    self.bin.tick(when);
                }
            }
            Request::Review(_) | Request::ReviewUndo if self.pending.is_some() => {
                return Err(Error::Access);
            }
            Request::Review(paths) => {
                if paths.len() > 32 {
                    return Err(Error::TooLarge);
                }
                let review =
                    self.bin
                        .review_guarded(&self.watch, Target::Card, &paths, now, &cancelled)?;
                let skipped = review.skipped();
                if review.paths().len() == 0 {
                    self.message = review.question();
                } else {
                    self.message = if skipped.blocked + skipped.failed == 0 {
                        String::new()
                    } else {
                        format!("Пропущено объектов — {}", skipped.blocked + skipped.failed)
                    };
                    self.pending = Some(Pending::Move(review));
                }
            }
            Request::ReviewUndo => {
                self.batch
                    .as_ref()
                    .filter(|r| r.undo_paths().len() > 0)
                    .ok_or(Error::NothingToDo)?;
                self.pending = Some(Pending::Undo(now));
                self.message.clear();
            }
            Request::Decide(yes) => {
                let decision = if yes {
                    Decision::Confirm
                } else {
                    Decision::Cancel
                };
                match self.pending.take().ok_or(Error::NothingToDo)? {
                    Pending::Move(review) => {
                        let result = self.bin.decide_guarded(
                            &self.watch,
                            review,
                            decision,
                            now,
                            &cancelled,
                        )?;
                        self.message = result.message().to_string();
                        if result.report().succeeded > 0 {
                            self.batch = Some(result);
                        }
                    }
                    Pending::Undo(start) => {
                        if now
                            .checked_duration_since(start)
                            .is_none_or(|age| age >= Duration::from_secs(90))
                        {
                            return Err(Error::Expired);
                        }
                        let batch = self.batch.as_mut().ok_or(Error::NothingToDo)?;
                        let report =
                            self.bin
                                .undo_guarded(&self.watch, batch, decision, &cancelled)?;
                        self.message = format!(
                            "Восстановлено — {}. Пропущено — {}. Ошибок — {}.",
                            report.succeeded, report.blocked, report.failed
                        );
                        report.append_stop_notice(&mut self.message);
                        if batch.undo_paths().len() == 0 {
                            self.batch = None;
                        } else if report.failed != 0 {
                            self.message.push_str(
                                " Проверьте исходную папку и корзину Windows перед повтором.",
                            );
                        }
                    }
                }
            }
        }
        Ok(())
    }

    pub fn view(&self) -> View {
        let prompt = match &self.pending {
            None => None,
            Some(Pending::Move(review)) => Some(review.question()),
            Some(Pending::Undo(_)) => self.batch.as_ref().map(|b| {
                format!(
                    "Восстановить по исходным адресам без замены файлов?\n{}",
                    b.undo_paths().collect::<Vec<_>>().join("\n")
                )
            }),
        };
        View {
            manual_only: matches!(&self.pending,Some(Pending::Move(review)) if review.manual_only()),
            can_reveal: match &self.pending {
                Some(Pending::Move(review)) => review.paths().len() == 1,
                Some(Pending::Undo(_)) => self
                    .batch
                    .as_ref()
                    .is_some_and(|r| r.undo_paths().len() == 1),
                None => false,
            },
            state: self.state,
            prompt,
            can_undo: self.batch.is_some(),
            message: self.message.clone(),
            restoring: matches!(self.pending, Some(Pending::Undo(_))),
        }
    }

    #[cfg(test)]
    pub fn process(&mut self, request: Request, now: Instant) -> View {
        self.dispatch(
            Job {
                request,
                cancelled: Arc::default(),
            },
            now,
        )
    }

    pub fn dispatch(&mut self, job: Job, now: Instant) -> View {
        if let Err(err) = self.act(job, now) {
            self.message = err.to_string();
        }
        if let Some(state) = self.bin.take_change(&mut self.watch) {
            self.state = state;
        }
        self.view()
    }
}

#[cfg(test)]
mod tests {
    use super::super::recycle::Failure;
    use super::*;
    use std::sync::{
        Arc,
        atomic::{AtomicUsize, Ordering},
    };
    const FILE: &str = r"Q:\Board\заметка.txt";

    #[derive(Default)]
    struct Synthetic(Arc<AtomicUsize>);
    impl Adapter for Synthetic {
        type Identity = ();
        type Watch = ();
        type Receipt = ();
        fn watch(&mut self) -> Option<()> {
            Some(())
        }
        fn count(&mut self) -> Option<i64> {
            Some(self.0.load(Ordering::Relaxed) as i64)
        }
        fn inspect(&mut self, _: &str) -> Result<(), Failure> {
            Ok(())
        }
        fn move_to_bin(&mut self, _: &str, _: &()) -> Result<(), Failure> {
            self.0.fetch_add(1, Ordering::Relaxed);
            Ok(())
        }
        fn restore(&mut self, _: &str, _: &()) -> Result<(), Failure> {
            self.0.fetch_sub(1, Ordering::Relaxed);
            Ok(())
        }
    }
    #[test]
    fn grant_is_explicit_and_confirmation_is_bound_to_one_operation() {
        let mut session =
            Session::start(Synthetic::default(), &[r"Q:\Glide"], Decision::Confirm).unwrap();
        let now = Instant::now();
        let v = session.process(Request::Review(vec![FILE.to_owned()]), now);
        assert!(v.prompt.unwrap().contains(FILE));
        assert_eq!(v.state.count, 0);
        assert_eq!(session.process(Request::Decide(false), now).state.count, 0);
        assert_eq!(session.process(Request::Decide(true), now).state.count, 0);
        session.process(Request::Review(vec![FILE.to_owned()]), now);
        let v = session.process(Request::Decide(true), now);
        assert!(v.can_undo && v.prompt.is_none());
        assert_eq!(v.state.count, 1);
        assert!(
            session
                .process(Request::ReviewUndo, now)
                .prompt
                .unwrap()
                .contains(FILE)
        );
        assert!(session.process(Request::Decide(false), now).can_undo);
        assert_eq!(session.process(Request::Decide(true), now).state.count, 1);
        session.process(Request::ReviewUndo, now);
        let v = session.process(Request::Decide(true), now);
        assert_eq!(v.state.count, 0);
        assert!(!v.can_undo);
    }
    #[test]
    fn refuse_subscription_and_expired_undo() {
        assert!(Session::start(Synthetic::default(), &[r"Q:\Glide"], Decision::Cancel).is_err());
        let mut session =
            Session::start(Synthetic::default(), &[r"Q:\Glide"], Decision::Confirm).unwrap();
        let now = Instant::now();
        session.process(Request::Review(vec![FILE.to_owned()]), now);
        session.process(Request::Decide(true), now);
        session.process(Request::ReviewUndo, now);
        let v = session.process(Request::Decide(true), now + Duration::from_secs(91));
        assert_eq!(v.state.count, 1);
        assert!(v.prompt.is_none() && v.can_undo);
    }
    #[test]
    fn polling_cannot_replace_a_review() {
        let mut session =
            Session::start(Synthetic::default(), &[r"Q:\Glide"], Decision::Confirm).unwrap();
        let now = Instant::now();
        let before = session.process(Request::Review(vec![FILE.to_owned()]), now);
        assert_eq!(before.prompt, session.process(Request::Refresh, now).prompt);
        assert_eq!(
            before.prompt,
            session
                .process(Request::Review(vec![r"Q:\other".into()]), now)
                .prompt
        );
        assert!(
            session
                .process(Request::Decide(true), now)
                .message
                .contains("заметка.txt")
        );
    }
}
