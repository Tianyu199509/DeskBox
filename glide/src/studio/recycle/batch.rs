// SPDX-License-Identifier: GPL-3.0-only
//! An immutable review is consumed exactly once. Only successful moves get
//! receipts. Receipts stay in host memory and never become script arguments.
use super::{Adapter, Bin, Decision, Duration, Error, Failure, Instant, Subscription, Target};
use std::sync::{Arc, Weak};

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct Report {
    pub succeeded: usize,
    pub blocked: usize,
    pub failed: usize,
}

impl Report {
    fn skip(&mut self, err: Failure) {
        match err {
            Failure::Blocked => self.blocked += 1,
            Failure::Failed => self.failed += 1,
        }
    }
    fn summary(self) -> String {
        format!(
            "Заблокировано — {}. Ошибок — {}.",
            self.blocked, self.failed
        )
    }
}

/// Only expose paths to the trusted host's review dialog.
#[must_use]
pub struct Review<I> {
    owner: Weak<()>,
    created: Instant,
    entries: Vec<(String, I)>,
    skipped: Report,
}

impl<I> Review<I> {
    pub fn paths(&self) -> impl ExactSizeIterator<Item = &str> {
        self.entries.iter().map(|(path, _)| path.as_str())
    }
    pub fn skipped(&self) -> Report {
        self.skipped
    }

    pub fn question(&self) -> String {
        if self.entries.is_empty() {
            return format!(
                "Нет элементов для переноса в корзину. {}",
                self.skipped.summary()
            );
        }
        let mut question = format!(
            "Переместить в корзину выбранные элементы ({})?",
            self.entries.len()
        );
        for path in self.paths() {
            question.push('\n');
            question.push_str(path);
        }
        if self.skipped != Report::default() {
            question.push('\n');
            question.push_str(&self.skipped.summary());
        }
        question
    }
}

#[must_use]
pub struct Completed<R> {
    owner: Weak<()>,
    report: Report,
    message: String,
    receipts: Vec<(String, R)>,
}

impl<R> Completed<R> {
    /// Initial result, independent of any subsequent undo attempts.
    pub fn report(&self) -> Report {
        self.report
    }

    pub fn undo_paths(&self) -> impl ExactSizeIterator<Item = &str> {
        self.receipts.iter().map(|(path, _)| path.as_str())
    }

    /// Move notification independent of subsequent undo attempts.
    pub fn message(&self) -> &str {
        &self.message
    }

    fn notice(report: Report, receipts: &[(String, R)]) -> String {
        let mut message = match receipts {
            [] => "Ничего не перемещено.".into(),
            [(path, _)] => format!(
                "В корзину перемещён объект «{}».",
                path.rsplit('\\').next().unwrap_or(path)
            ),
            items => format!("Перемещено в корзину — {}.", items.len()),
        };
        if report.blocked != 0 || report.failed != 0 {
            message.push(' ');
            message.push_str(&report.summary());
        }
        message
    }
}

impl<A: Adapter> Bin<A> {
    /// For an intentional, physical drop on the verified bin only. Never call
    /// this for a generic copy, a virtual item or a script-supplied list.
    pub fn review(
        &mut self,
        sub: &Subscription<A::Watch>,
        target: Target<'_>,
        raw: &[impl AsRef<str>],
        now: Instant,
    ) -> Result<Review<A::Identity>, Error> {
        self.current(sub).ok_or(Error::Access)?;
        let shortcut = target.exclusion()?;
        let (candidates, blocked) = self.policy.candidates(raw, shortcut.as_deref())?;
        let mut review = Review {
            owner: Arc::downgrade(&sub.owner),
            created: now,
            entries: Vec::new(),
            skipped: Report {
                blocked,
                ..Report::default()
            },
        };
        for path in candidates {
            match self.adapter.inspect(&path) {
                Ok(identity) => review.entries.push((path, identity)),
                Err(err) => review.skipped.skip(err),
            }
        }
        Ok(review)
    }

    fn authorize(
        &self,
        sub: &Subscription<A::Watch>,
        owner: &Weak<()>,
        decision: Decision,
    ) -> Result<(), Error> {
        if decision == Decision::Cancel {
            return Err(Error::Cancelled);
        }
        if !owner.ptr_eq(&Arc::downgrade(&sub.owner)) || self.current(sub).is_none() {
            return Err(Error::Access);
        }
        Ok(())
    }

    pub fn decide(
        &mut self,
        sub: &Subscription<A::Watch>,
        review: Review<A::Identity>,
        decision: Decision,
        now: Instant,
    ) -> Result<Completed<A::Receipt>, Error> {
        self.authorize(sub, &review.owner, decision)?;
        if now
            .checked_duration_since(review.created)
            .is_none_or(|age| age >= Duration::from_secs(90))
        {
            return Err(Error::Expired);
        }
        if review.entries.is_empty() {
            return Err(Error::NothingToDo);
        }
        let mut report = review.skipped;
        let mut receipts = Vec::with_capacity(review.entries.len());
        for (path, identity) in review.entries {
            let result = self.adapter.inspect(&path).and_then(|current| {
                if current != identity {
                    return Err(Failure::Blocked);
                }
                self.adapter.move_to_bin(&path, &identity)
            });
            match result {
                Ok(receipt) => receipts.push((path, receipt)),
                Err(err) => report.skip(err),
            }
        }
        report.succeeded = receipts.len();
        if report.succeeded != 0 {
            self.state.count = self.state.count.saturating_add(report.succeeded as u64);
            self.refresh();
        }
        Ok(Completed {
            owner: review.owner,
            message: Completed::notice(report, &receipts),
            report,
            receipts,
        })
    }

    /// Restore in reverse order. A cancelled request consumes no receipts.
    /// On a partial failure only unresolved items are eligible for a retry.
    pub fn undo(
        &mut self,
        sub: &Subscription<A::Watch>,
        batch: &mut Completed<A::Receipt>,
        decision: Decision,
    ) -> Result<Report, Error> {
        self.authorize(sub, &batch.owner, decision)?;
        if batch.receipts.is_empty() {
            return Err(Error::NothingToDo);
        }
        let mut report = Report::default();
        batch.receipts.reverse();
        batch.receipts.retain(
            |(path, receipt)| match self.adapter.restore(path, receipt) {
                Ok(()) => {
                    report.succeeded += 1;
                    false
                }
                Err(err) => {
                    report.skip(err);
                    true
                }
            },
        );
        batch.receipts.reverse();
        if report.succeeded != 0 {
            self.state.count = self.state.count.saturating_sub(report.succeeded as u64);
            self.refresh();
        }
        Ok(report)
    }
}
