// SPDX-License-Identifier: GPL-3.0-only
//! The fixture has no paths on disk, OS hooks or Shell APIs.
use super::super::bin_session::{Request, Session};
use super::super::recycle::Decision;
use super::*;
use std::{cell::RefCell, rc::Rc, time::Instant};

const PATH: &str = r"Q:\Synthetic\Один.txt";
const ORIGINAL: Identity = Identity {
    volume: 3,
    parent: 9,
    file: 13,
    length: 22,
    created: 8,
    modified: 11,
};

#[derive(Default)]
struct State {
    current: Option<Identity>,
    held: Option<u32>,
    refuse: bool,
    manual_only: bool,
    omit_receipt: bool,
    source_replaced: bool,
    wrong_restore: bool,
    moves: usize,
    returns: usize,
    reveals: usize,
}
#[derive(Clone, Default)]
struct Fake(Rc<RefCell<State>>);
impl Fake {
    fn with_one() -> Self {
        let f = Self::default();
        f.0.borrow_mut().current = Some(ORIGINAL);
        f
    }
}
impl Provider for Fake {
    fn reveal_source(&mut self, path: &str, id: Identity) -> Result<(), Failure> {
        assert_eq!((path, id), (PATH, ORIGINAL));
        self.0.borrow_mut().reveals += 1;
        Ok(())
    }
    fn reveal_item(&mut self, path: &str, id: Identity, item: &u32) -> Result<(), Failure> {
        self.verify(path, id, item)?;
        self.0.borrow_mut().reveals += 1;
        Ok(())
    }
    type Lease = Identity;
    type Item = u32;
    fn can_recycle(&mut self, _: &str, _: Identity) -> bool {
        !self.0.borrow().manual_only
    }
    fn count(&mut self) -> Option<i64> {
        Some(i64::from(self.0.borrow().held.is_some()))
    }
    fn lock(&mut self, path: &str) -> Result<(Identity, Identity), Failure> {
        assert!(path == PATH || path == OTHER);
        self.0
            .borrow()
            .current
            .map(|i| (i, i))
            .ok_or(Failure::Blocked)
    }
    fn recycle(&mut self, path: &str, id: Identity, lease: Identity) -> Result<u32, Failure> {
        assert!(path == PATH || path == OTHER);
        assert_eq!(id, lease);
        let mut d = self.0.borrow_mut();
        assert_eq!(d.current, Some(id));
        d.moves += 1;
        if d.refuse {
            return Err(Failure::Failed);
        }
        d.held = Some(91);
        if !d.source_replaced {
            d.current = None
        }
        Ok(if d.omit_receipt { 99 } else { 91 })
    }
    fn verify(&mut self, path: &str, id: Identity, item: &u32) -> Result<(), Failure> {
        assert_eq!((path, id), (PATH, ORIGINAL));
        let d = self.0.borrow();
        if d.current.is_some() || d.held != Some(*item) {
            Err(Failure::Blocked)
        } else {
            Ok(())
        }
    }
    fn return_item(&mut self, path: &str, id: Identity, item: &u32) -> Result<(), Failure> {
        self.verify(path, id, item)?;
        let mut d = self.0.borrow_mut();
        d.returns += 1;
        d.current = Some(if d.wrong_restore {
            Identity { file: 99, ..id }
        } else {
            id
        });
        d.held = None;
        Ok(())
    }
}
#[test]
fn shell_moves_and_restores_only_after_two_separate_confirmations() {
    let fake = Fake::with_one();
    let mut session =
        Session::start(Shell(fake.clone()), &[r"Q:\Protected"], Decision::Confirm).unwrap();
    let now = Instant::now();
    for yes in [false, true] {
        let review = session.process(Request::Review(vec![PATH.into(), PATH.into()]), now);
        assert!(review.prompt.unwrap().contains(PATH));
        assert_eq!(fake.0.borrow().moves, 0);
        let v = session.process(Request::Decide(yes), now);
        assert_eq!(v.can_undo, yes);
        assert_eq!(v.state.count, u64::from(yes));
    }
    assert_eq!(fake.0.borrow().moves, 1);
    assert!(session.process(Request::ReviewUndo, now).restoring);
    assert!(session.process(Request::Decide(false), now).can_undo);
    assert_eq!(fake.0.borrow().returns, 0);
    session.process(Request::ReviewUndo, now);
    let v = session.process(Request::Decide(true), now);
    assert!(!v.can_undo);
    assert_eq!(v.state.count, 0);
    assert_eq!(fake.0.borrow().current, Some(ORIGINAL));
}
#[test]
fn stale_versions_and_different_parent_ids_are_not_transferred() {
    let fake = Fake::with_one();
    let mut shell = Shell(fake.clone());
    let id = shell.inspect(PATH).unwrap();
    for other in [
        Identity { file: 12, ..id },
        Identity { volume: 8, ..id },
        Identity { parent: 4, ..id },
        Identity { modified: 6, ..id },
        Identity { length: 13, ..id },
    ] {
        fake.0.borrow_mut().current = Some(other);
        assert!(shell.move_to_bin(PATH, &id).is_err());
    }
    assert_eq!(fake.0.borrow().moves, 0);
}
#[test]
fn refusal_or_unknown_result_never_dispatches_a_second_operation() {
    for mode in 0..3 {
        let fake = Fake::with_one();
        let mut shell = Shell(fake.clone());
        let id = shell.inspect(PATH).unwrap();
        fake.0.borrow_mut().refuse = mode == 0;
        fake.0.borrow_mut().omit_receipt = mode == 1;
        fake.0.borrow_mut().source_replaced = mode == 2;
        assert!(shell.move_to_bin(PATH, &id).is_err());
        assert_eq!(fake.0.borrow().moves, 1);
        assert_eq!(fake.0.borrow().returns, 0);
    }
}
#[test]
fn restore_checks_destination_and_exact_receipt_before_mutating() {
    let fake = Fake::with_one();
    let mut shell = Shell(fake.clone());
    let r = shell.move_to_bin(PATH, &ORIGINAL).unwrap();
    assert!(shell.restore(r"Q:\Synthetic\other.txt", &r).is_err());
    fake.0.borrow_mut().current = Some(ORIGINAL);
    assert!(shell.restore(PATH, &r).is_err());
    fake.0.borrow_mut().current = None;
    fake.0.borrow_mut().held = Some(101);
    assert!(shell.restore(PATH, &r).is_err());
    assert_eq!(fake.0.borrow().returns, 0);
    fake.0.borrow_mut().held = Some(91);
    fake.0.borrow_mut().wrong_restore = true;
    assert!(shell.restore(PATH, &r).is_err());
    assert_eq!(fake.0.borrow().returns, 1);
}
#[test]
fn normal_disk_and_plain_file_require_every_proof() {
    assert!(ordinary_volume(r"\Device\HarddiskVolume12", "NTFS", 3));
    for (device, fs, kind) in [
        (r"\??\C:\root", "NTFS", 3),
        (r"\Device\Mup\Share", "NTFS", 3),
        (r"\Device\HarddiskVolume1", "FAT32", 3),
        (r"\Device\HarddiskVolume1", "NTFS", 2),
        (r"\Device\HarddiskVolume1\Sub", "NTFS", 3),
    ] {
        assert!(!ordinary_volume(device, fs, kind));
    }
    assert!(valid_attributes(0x20, 1, false));
    assert!(valid_attributes(0x10, 3, true));
    for mask in [1, 4, 0x10, 0x400, 0x1000, 0x4000, 0x40000, 0x400000] {
        assert!(!valid_attributes(mask, 1, false));
    }
    assert!(!valid_attributes(0x20, 2, false));
    assert!(!valid_attributes(0x410, 2, true));
    assert!(!valid_attributes(0x20, 2, true));
}
#[test]
fn receipt_requires_an_exact_binding_and_the_original_parent() {
    let deleted = r"Q:\Synthetic\Holding\A";
    let reported = r"\\?\Q:\Synthetic\Holding\A";
    assert!(binding(
        PATH,
        deleted,
        reported,
        r"Q:\Synthetic",
        "Один.txt"
    ));
    assert!(!binding(PATH, deleted, PATH, r"Q:\Synthetic", "Один.txt"));
    assert!(!binding(PATH, PATH, PATH, r"Q:\Synthetic", "Один.txt"));
    assert!(!binding(PATH, deleted, reported, r"Q:\Other", "Один.txt"));
    assert!(!binding(PATH, deleted, reported, r"Q:\Synthetic", "Один"));
}
#[test]
fn explorer_handoff_is_explicit_has_an_expiry_and_never_acts_as_a_move() {
    let now = Instant::now();
    let fake = Fake::with_one();
    let mut session =
        Session::start(Shell(fake.clone()), &[r"Q:\Protected"], Decision::Confirm).unwrap();
    session.process(Request::Explorer, now);
    assert_eq!(fake.0.borrow().reveals, 0);
    session.process(Request::Review(vec![PATH.into()]), now);
    session.process(Request::Explorer, now + std::time::Duration::from_secs(90));
    assert_eq!(fake.0.borrow().reveals, 0);
    session.process(Request::Review(vec![PATH.into()]), now);
    let shown = session.process(Request::Explorer, now);
    assert!(!shown.can_undo && shown.prompt.is_none());
    assert_eq!(fake.0.borrow().reveals, 1);
    assert_eq!(fake.0.borrow().moves, 0);
    session.process(Request::Review(vec![PATH.into()]), now);
    session.process(Request::Decide(true), now);
    session.process(Request::ReviewUndo, now);
    let shown = session.process(Request::Explorer, now);
    assert!(shown.can_undo);
    assert_eq!(fake.0.borrow().reveals, 2);
    assert_eq!(fake.0.borrow().returns, 0);
}
const OTHER: &str = r"Q:\Synthetic\Второй.txt";
#[test]
fn missing_transfer_provider_allows_only_a_manual_handoff() {
    let now = Instant::now();
    let fake = Fake::with_one();
    fake.0.borrow_mut().manual_only = true;
    let mut session =
        Session::start(Shell(fake.clone()), &[r"Q:\Protected"], Decision::Confirm).unwrap();
    let view = session.process(Request::Review(vec![PATH.into()]), now);
    assert!(
        view.prompt
            .as_deref()
            .is_some_and(|s| s.contains("Проводник"))
    );
    assert!(view.can_reveal && view.manual_only);
    session.process(Request::Decide(true), now);
    assert_eq!(fake.0.borrow().moves, 0);
    session.process(Request::Review(vec![PATH.into()]), now);
    session.process(Request::Explorer, now);
    assert_eq!(fake.0.borrow().reveals, 1);
    assert_eq!(fake.0.borrow().moves, 0);
}
#[test]
fn ambiguous_dispatch_halts_the_batch_and_requeries_the_count() {
    let now = Instant::now();
    for refuse in [true, false] {
        let fake = Fake::with_one();
        fake.0.borrow_mut().refuse = refuse;
        fake.0.borrow_mut().omit_receipt = true;
        let mut session =
            Session::start(Shell(fake.clone()), &[r"Q:\Protected"], Decision::Confirm).unwrap();
        session.process(Request::Review(vec![PATH.into(), OTHER.into()]), now);
        let result = session.process(Request::Decide(true), now);
        assert!(!result.can_undo);
        assert_eq!(fake.0.borrow().moves, 1);
        assert_eq!(result.state.count, u64::from(!refuse));
        assert!(result.message.contains("не подтверждено"));
    }
}
#[test]
fn host_rejects_oversized_groups_before_opening_any_path() {
    let fake = Fake::with_one();
    let mut session = Session::start(Shell(fake), &[r"Q:\Protected"], Decision::Confirm).unwrap();
    let view = session.process(
        Request::Review(vec![r"X:\Never\Open.txt".into(); 33]),
        Instant::now(),
    );
    assert!(view.prompt.is_none());
    assert_eq!(
        view.message,
        super::super::recycle::Error::TooLarge.to_string()
    );
}
