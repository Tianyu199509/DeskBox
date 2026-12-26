// SPDX-License-Identifier: GPL-3.0-only
//! All names, volumes and identities below are synthetic. No file or shell access.
use super::*;
use std::collections::BTreeMap;
use std::sync::atomic::{AtomicUsize, Ordering};

const A: &str = r"Q:\Work\план дня.txt";
const B: &str = r"Q:\Work\B";
const C: &str = r"Q:\Work\C.lnk";
const TILE: &str = r"Q:\Grid\Корзина.lnk";
const TARGET: &str = "::{645ff040-5081-101b-9f08-00aa002f954e}";

#[derive(Default)]
struct Fake {
    active: Arc<AtomicUsize>,
    reads: usize,
    count: Option<i64>,
    paths: BTreeMap<String, u64>,
    probes: Vec<String>,
    moves: Vec<String>,
    restores: Vec<String>,
    denied: Option<String>,
    fail_move: Option<String>,
    offline: bool,
}

struct Watch(Arc<AtomicUsize>);
impl Drop for Watch {
    fn drop(&mut self) {
        self.0.fetch_sub(1, Ordering::Relaxed);
    }
}

impl Adapter for Fake {
    type Watch = Watch;
    type Identity = u64;
    type Receipt = u64;

    fn watch(&mut self) -> Option<Watch> {
        if self.offline {
            return None;
        }
        self.active.fetch_add(1, Ordering::Relaxed);
        Some(Watch(self.active.clone()))
    }
    fn count(&mut self) -> Option<i64> {
        self.reads += 1;
        self.count
    }
    fn inspect(&mut self, path: &str) -> Result<u64, Failure> {
        self.probes.push(path.to_owned());
        if path.starts_with("N:") || self.denied.as_deref() == Some(path) {
            return Err(Failure::Blocked);
        }
        self.paths.get(path).copied().ok_or(Failure::Failed)
    }
    fn move_to_bin(&mut self, path: &str, expected: &u64) -> Result<u64, Failure> {
        self.moves.push(path.to_owned());
        if self.fail_move.as_deref() == Some(path) || self.paths.get(path) != Some(expected) {
            return Err(Failure::Failed);
        }
        self.paths.remove(path);
        if let Some(n) = &mut self.count {
            *n += 1;
        }
        Ok(*expected)
    }
    fn restore(&mut self, path: &str, receipt: &u64) -> Result<(), Failure> {
        self.restores.push(path.to_owned());
        if self.paths.contains_key(path) {
            return Err(Failure::Blocked);
        }
        self.paths.insert(path.to_owned(), *receipt);
        if let Some(n) = &mut self.count {
            *n -= 1;
        }
        Ok(())
    }
}

fn service() -> Bin<Fake> {
    let fake = Fake {
        count: Some(0),
        paths: [A, B, C]
            .into_iter()
            .enumerate()
            .map(|(i, s)| (s.to_owned(), i as u64))
            .collect(),
        ..Fake::default()
    };
    Bin::new(fake, &[r"Q:\Apps\Glide", r"Q:\Private\Profile"]).unwrap()
}
fn tile() -> Target<'static> {
    Target::Shortcut {
        path: TILE,
        parsing_name: TARGET,
    }
}

#[test]
fn no_consent_no_adapter_calls_and_no_initial_count() {
    let mut bin = service();
    assert!(matches!(
        bin.subscribe(Decision::Cancel),
        Err(Error::Cancelled)
    ));
    bin.changed(Instant::now());
    bin.tick(Instant::now() + Duration::from_secs(1));
    assert_eq!(bin.adapter.reads, 0);
    assert_eq!(bin.adapter.active.load(Ordering::Relaxed), 0);
    assert_eq!(bin.deadline(), None);
}

#[test]
fn one_watcher_independent_listeners_debounce_and_fresh_resubscribe() {
    let mut bin = service();
    bin.adapter.count = Some(-9);
    let mut first = bin.subscribe(Decision::Confirm).unwrap();
    let mut second = bin.subscribe(Decision::Confirm).unwrap();
    assert_eq!(bin.adapter.active.load(Ordering::Relaxed), 1);
    assert_eq!(bin.adapter.reads, 1);
    assert_eq!(bin.take_change(&mut first).unwrap().badge(), "");
    assert!(bin.take_change(&mut first).is_none());
    let empty = bin.take_change(&mut second).unwrap();
    assert!(empty.is_empty());
    assert_eq!(empty.token("recycleBinStatus").unwrap(), "Корзина пуста");
    bin.adapter.count = Some(999);
    let start = Instant::now();
    bin.changed(start);
    bin.changed(start + Duration::from_millis(300));
    bin.tick(start + Duration::from_millis(619));
    assert_eq!(bin.adapter.reads, 1);
    bin.tick(start + Duration::from_millis(620));
    assert_eq!(bin.take_change(&mut first).unwrap().badge(), "999");
    assert_eq!(bin.take_change(&mut second).unwrap().count, 999);
    drop(first);
    assert_eq!(bin.adapter.active.load(Ordering::Relaxed), 1);
    bin.changed(start);
    drop(second);
    assert_eq!(bin.adapter.active.load(Ordering::Relaxed), 0);
    assert_eq!(bin.deadline(), None);
    bin.tick(start + Duration::from_secs(3));
    assert_eq!(bin.adapter.reads, 2);
    bin.adapter.count = Some(1000);
    let third = bin.subscribe(Decision::Confirm).unwrap();
    let state = bin.current(&third).unwrap();
    assert_eq!(state.badge(), "999+");
    assert_eq!(state.token("recycleBinCount").unwrap(), "1000");
    assert_eq!(state.token("recycleBinItems").unwrap(), "1000");
    assert_eq!(
        state.token("recycleBinStatus").unwrap(),
        "В корзине 1000 элементов"
    );
    assert_eq!(state.token("other"), None);
}

#[test]
fn failed_query_never_claims_the_bin_is_empty_or_leaks_a_watcher() {
    let mut bin = service();
    bin.adapter.offline = true;
    assert!(matches!(
        bin.subscribe(Decision::Confirm),
        Err(Error::Unavailable)
    ));
    assert_eq!(bin.adapter.reads, 0);
    bin.adapter.offline = false;
    bin.adapter.count = None;
    assert!(matches!(
        bin.subscribe(Decision::Confirm),
        Err(Error::Unavailable)
    ));
    assert_eq!(bin.adapter.active.load(Ordering::Relaxed), 0);
    bin.adapter.count = Some(2);
    let mut sub = bin.subscribe(Decision::Confirm).unwrap();
    assert_eq!(bin.take_change(&mut sub).unwrap().count, 2);
    let now = Instant::now();
    for count in [Some(2), None] {
        bin.adapter.count = count;
        bin.changed(now);
        bin.tick(now + Duration::from_secs(1));
        assert!(bin.take_change(&mut sub).is_none());
        assert_eq!(bin.current(&sub).unwrap().count, 2);
    }
}

#[test]
fn only_card_or_verified_namespace_shortcut_intercepts_physical_drop() {
    let mut bin = service();
    let sub = bin.subscribe(Decision::Confirm).unwrap();
    assert!(Target::Card.accepts());
    assert!(tile().accepts());
    for target in [
        Target::Ordinary,
        Target::Shortcut {
            path: TILE,
            parsing_name: "",
        },
        Target::Shortcut {
            path: TILE,
            parsing_name: "::{645ff040-fake}",
        },
        Target::Shortcut {
            path: "Корзина.exe",
            parsing_name: TARGET,
        },
        Target::Shortcut {
            path: TILE,
            parsing_name: r"Q:\Work\B",
        },
    ] {
        assert!(!target.accepts());
        assert!(matches!(
            bin.review(&sub, target, &[A], Instant::now()),
            Err(Error::WrongTarget)
        ));
    }
    let review = bin
        .review(&sub, tile(), &[TILE, r"Q:\Grid", C], Instant::now())
        .unwrap();
    assert_eq!(review.paths().collect::<Vec<_>>(), [C]);
    assert_eq!(review.skipped().blocked, 2);
    assert_eq!(bin.adapter.probes, [C]);
    assert!(bin.adapter.moves.is_empty());
}

#[test]
fn cancelling_expiring_and_revoking_cannot_move_anything() {
    let mut bin = service();
    let first = bin.subscribe(Decision::Confirm).unwrap();
    let second = bin.subscribe(Decision::Confirm).unwrap();
    let now = Instant::now();
    let review = bin.review(&first, Target::Card, &[A], now).unwrap();
    assert!(review.question().contains(A));
    assert!(matches!(
        bin.decide(&first, review, Decision::Cancel, now),
        Err(Error::Cancelled)
    ));
    let review = bin.review(&first, Target::Card, &[A], now).unwrap();
    assert!(matches!(
        bin.decide(
            &first,
            review,
            Decision::Confirm,
            now + Duration::from_secs(90)
        ),
        Err(Error::Expired)
    ));
    let review = bin.review(&first, Target::Card, &[A], now).unwrap();
    drop(first);
    assert!(matches!(
        bin.decide(&second, review, Decision::Confirm, now),
        Err(Error::Access)
    ));
    assert!(bin.adapter.moves.is_empty());
    assert!(bin.adapter.paths.contains_key(A));
}

#[test]
fn one_confirmed_batch_one_reverse_undo_and_no_replay() {
    let mut bin = service();
    let sub = bin.subscribe(Decision::Confirm).unwrap();
    let now = Instant::now();
    let review = bin
        .review(
            &sub,
            tile(),
            &[A, r"q:\work\ПЛАН ДНЯ.TXT", "file:///Q:/Work/B", C, " "],
            now,
        )
        .unwrap();
    assert_eq!(review.paths().collect::<Vec<_>>(), [A, B, C]);
    assert!(bin.adapter.moves.is_empty());
    let mut done = bin.decide(&sub, review, Decision::Confirm, now).unwrap();
    assert_eq!(done.report().succeeded, 3);
    assert_eq!(done.undo_paths().collect::<Vec<_>>(), [A, B, C]);
    assert_eq!(bin.adapter.moves, [A, B, C]);
    assert_eq!(bin.current(&sub).unwrap().count, 3);
    assert!(matches!(
        bin.undo(&sub, &mut done, Decision::Cancel),
        Err(Error::Cancelled)
    ));
    assert!(bin.adapter.restores.is_empty());
    let restored = bin.undo(&sub, &mut done, Decision::Confirm).unwrap();
    assert_eq!(restored.succeeded, 3);
    assert_eq!(bin.adapter.restores, [C, B, A]);
    assert!(bin.current(&sub).unwrap().is_empty());
    assert_eq!(done.undo_paths().count(), 0);
    assert!(matches!(
        bin.undo(&sub, &mut done, Decision::Confirm),
        Err(Error::NothingToDo)
    ));
    assert_eq!(bin.adapter.restores.len(), 3);
}
#[test]
fn protected_paths_and_bad_uris_are_blocked_before_even_probing() {
    let mut bin = service();
    let sub = bin.subscribe(Decision::Confirm).unwrap();
    let bad = [
        r"\\server\share\A",
        r"\\?\Q:\Work\A",
        r"\\.\NUL",
        "file://remote/Q:/A",
        "file:////server/share/A",
        "file:///Q:/Work/%2e%2e/A",
        "file:///Q:/Work/%5Cbad",
        "file:///Q:/Work/%GG",
        "file:///Q:/Work/A?B",
        "file:///Q:/Work/A#B",
        r"Q:\",
        r"Q:relative",
        r"Q:\Work\..\A",
        r"Q:\Work\A:stream",
        r"Q:\Work\A.",
        r"Q:\Work\A ",
        r"Q:\Work\A.\B",
        r"Q:\Work\COM1.txt",
        r"Q:\Work\con",
        r"Q:\Work\LPT²",
        "Q:\\Work\\a\u{202e}exe",
        "Q:\\Work\\a\nb",
        r"Q:\WINDOWS\system32\A",
        r"Q:\Program Files (x86)\A",
        r"Q:\Program Files\A",
        r"Q:\$Recycle.Bin\A",
        r"Q:\System Volume Information",
        r"Q:\Temp\VirtualDrops\A",
        r"Q:\Apps\GLIDE\config",
        r"Q:\Apps",
        r"Q:\Private\profile",
        r"Q:\Private\PROFILE\x",
    ];
    let now = Instant::now();
    let review = bin.review(&sub, Target::Card, &bad, now).unwrap();
    assert_eq!(review.skipped().blocked, bad.len());
    assert_eq!(review.paths().count(), 0);
    assert!(bin.adapter.probes.is_empty());
    assert!(matches!(
        bin.decide(&sub, review, Decision::Confirm, now),
        Err(Error::NothingToDo)
    ));
    assert!(bin.adapter.moves.is_empty());
    assert!(Bin::new(Fake::default(), &["relative"]).is_err());
}

#[test]
fn local_uri_and_literal_percent_are_distinct_and_protection_respects_boundaries() {
    let mut bin = service();
    let sub = bin.subscribe(Decision::Confirm).unwrap();
    let near = r"Q:\Apps\Glider\bin";
    let literal = r"Q:\Work\%20";
    bin.adapter.paths.insert(near.into(), 10);
    bin.adapter.paths.insert(literal.into(), 11);
    let review = bin
        .review(
            &sub,
            Target::Card,
            &[
                "FiLe:///Q:/Work/%D0%BF%D0%BB%D0%B0%D0%BD%20%D0%B4%D0%BD%D1%8F.txt",
                A,
                near,
                literal,
            ],
            Instant::now(),
        )
        .unwrap();
    assert_eq!(review.paths().collect::<Vec<_>>(), [A, near, literal]);
    assert_eq!(bin.adapter.probes, [A, near, literal]);
}

#[test]
fn blocked_volume_missing_file_failed_move_and_safe_retry_are_separate() {
    let mut bin = service();
    let sub = bin.subscribe(Decision::Confirm).unwrap();
    let now = Instant::now();
    bin.adapter.fail_move = Some(B.into());
    let review = bin
        .review(&sub, Target::Card, &[r"N:\Net\a", r"Q:\gone", A, B, C], now)
        .unwrap();
    assert_eq!(
        review.skipped(),
        Report {
            succeeded: 0,
            blocked: 1,
            cancelled: 0,
            failed: 1
        }
    );
    let mut done = bin.decide(&sub, review, Decision::Confirm, now).unwrap();
    assert_eq!(
        done.report(),
        Report {
            succeeded: 2,
            blocked: 1,
            cancelled: 0,
            failed: 2
        }
    );
    assert_eq!(bin.adapter.moves, [A, B, C]);
    assert_eq!(done.undo_paths().collect::<Vec<_>>(), [A, C]);
    bin.adapter.paths.insert(C.into(), 99);
    let restored = bin.undo(&sub, &mut done, Decision::Confirm).unwrap();
    assert_eq!(
        restored,
        Report {
            succeeded: 1,
            blocked: 1,
            cancelled: 0,
            failed: 0
        }
    );
    assert_eq!(bin.adapter.paths[C], 99);
    assert_eq!(done.undo_paths().collect::<Vec<_>>(), [C]);
    bin.adapter.paths.remove(C);
    assert_eq!(
        bin.undo(&sub, &mut done, Decision::Confirm)
            .unwrap()
            .succeeded,
        1
    );
    assert_eq!(bin.adapter.restores, [C, A, C]);
    assert_eq!(bin.adapter.paths[C], 2);
}

#[test]
fn changed_identity_or_lost_recycle_support_does_not_fall_back_to_deletion() {
    let mut bin = service();
    let sub = bin.subscribe(Decision::Confirm).unwrap();
    let now = Instant::now();
    let review = bin.review(&sub, Target::Card, &[A, B], now).unwrap();
    bin.adapter.paths.insert(A.into(), 42);
    bin.adapter.denied = Some(B.into());
    let outcome = bin.decide(&sub, review, Decision::Confirm, now).unwrap();
    assert_eq!(
        outcome.report(),
        Report {
            succeeded: 0,
            blocked: 2,
            cancelled: 0,
            failed: 0
        }
    );
    assert!(bin.adapter.moves.is_empty());
    assert_eq!(bin.adapter.paths[A], 42);
    assert_eq!(bin.adapter.paths[B], 1);
    assert_eq!(bin.adapter.reads, 1);
}

#[test]
fn confirmed_single_item_updates_badge_even_if_the_followup_query_fails() {
    let mut bin = service();
    let sub = bin.subscribe(Decision::Confirm).unwrap();
    let now = Instant::now();
    let review = bin.review(&sub, Target::Card, &[A], now).unwrap();
    bin.adapter.count = None;
    let mut done = bin.decide(&sub, review, Decision::Confirm, now).unwrap();
    assert!(done.message().contains("план дня.txt"));
    assert_eq!(bin.current(&sub).unwrap().count, 1);
    let other = bin.subscribe(Decision::Confirm).unwrap();
    assert!(matches!(
        bin.undo(&other, &mut done, Decision::Confirm),
        Err(Error::Access)
    ));
    assert!(bin.adapter.restores.is_empty());
    assert_eq!(
        bin.undo(&sub, &mut done, Decision::Confirm)
            .unwrap()
            .succeeded,
        1
    );
    assert!(bin.current(&sub).unwrap().is_empty());
}

#[test]
fn cross_service_and_oversized_drops_are_rejected_in_full() {
    let mut bin = service();
    let mut other = service();
    let sub = bin.subscribe(Decision::Confirm).unwrap();
    let _own = other.subscribe(Decision::Confirm).unwrap();
    assert!(other.current(&sub).is_none());
    let now = Instant::now();
    assert!(matches!(
        other.review(&sub, Target::Card, &[A], now),
        Err(Error::Access)
    ));
    assert!(matches!(
        bin.review(&sub, Target::Card, &vec![A; 4097], now),
        Err(Error::TooLarge)
    ));
    assert!(matches!(
        bin.review(&sub, Target::Card, &["x".repeat(32768)], now),
        Err(Error::TooLarge)
    ));
    assert!(bin.adapter.probes.is_empty());
    assert!(other.adapter.probes.is_empty());
}
#[test]
fn overlapping_sources_must_be_separated_before_any_operation() {
    let mut bin = service();
    let sub = bin.subscribe(Decision::Confirm).unwrap();
    let now = Instant::now();
    for paths in [
        [A, r"Q:\Work", C],
        [r"Q:\Work", r"Q:\Work-a", "file:///Q:/work/B"],
        [r"Q:\Temp", r"q:\Temp\VirtualDrops\item.txt", A],
    ] {
        assert!(matches!(
            bin.review(&sub, Target::Card, &paths, now),
            Err(Error::NestedPaths)
        ));
    }
    assert!(bin.adapter.probes.is_empty());
    assert!(bin.adapter.moves.is_empty());
}

#[test]
fn immutable_result_message_survives_undo_and_matches_the_reviewed_item() {
    let mut bin = service();
    let sub = bin.subscribe(Decision::Confirm).unwrap();
    let now = Instant::now();
    let review: Review<u64> = bin.review(&sub, Target::Card, &[A], now).unwrap();
    let mut batch: Completed<u64> = bin.decide(&sub, review, Decision::Confirm, now).unwrap();
    let before = batch.message().to_owned();
    assert!(before.contains("план дня.txt"));
    let restored = bin.undo(&sub, &mut batch, Decision::Confirm).unwrap();
    assert_eq!(restored.succeeded, 1);
    assert_eq!(batch.message(), before);
}

#[test]
fn misleading_line_breaks_in_dialog_names_are_blocked() {
    let mut bin = service();
    let sub = bin.subscribe(Decision::Confirm).unwrap();
    let paths = [
        "Q:\\Work\\a\u{2028}b",
        "Q:\\Work\\a\u{2029}b",
        "file:///Q:/Work/a%0Ab",
    ];
    let review = bin
        .review(&sub, Target::Card, &paths, Instant::now())
        .unwrap();
    assert_eq!(review.skipped().blocked, paths.len());
    assert!(bin.adapter.probes.is_empty());
}

#[test]
fn russian_device_tokens_use_the_full_count_and_correct_ending() {
    for (count, ending) in [
        (1, "элемент"),
        (2, "элемента"),
        (11, "элементов"),
        (14, "элементов"),
        (21, "элемент"),
        (1012, "элементов"),
        (1032, "элемента"),
    ] {
        assert_eq!(
            State { count }.token("recycleBinStatus"),
            Some(format!("В корзине {count} {ending}"))
        );
    }
}
