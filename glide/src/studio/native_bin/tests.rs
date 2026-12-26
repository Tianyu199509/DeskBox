// SPDX-License-Identifier: GPL-3.0-only
//! Synthetic Shell responses only. No files, COM or Recycle Bin calls.
use super::super::recycle::{Adapter, Bin, Decision, Error, Failure, Target};
use super::WindowsBin;
use std::{convert::Infallible, time::Instant};
use windows_sys::Win32::{
    Foundation::{E_FAIL, S_FALSE, S_OK},
    UI::Shell::SHQUERYRBINFO,
};

fn synthetic(query: fn(&mut SHQUERYRBINFO) -> i32) -> WindowsBin {
    WindowsBin { query: Some(query) }
}

#[test]
fn worker_can_own_the_service_but_cannot_construct_an_undo_receipt() {
    fn worker<T: Send + 'static>() {}
    fn read_only<T: Adapter<Watch = (), Identity = Infallible, Receipt = Infallible>>() {}
    worker::<Bin<WindowsBin>>();
    read_only::<WindowsBin>();
    let mut adapter = WindowsBin::default();
    assert_eq!(adapter.watch(), Some(()));
    assert_eq!(adapter.count(), None);
}

#[test]
fn passes_native_size_and_keeps_the_full_item_count_instead_of_bytes() {
    let mut adapter = synthetic(|info| {
        let size = info.cbSize;
        assert_eq!(size as usize, size_of::<SHQUERYRBINFO>());
        info.i64Size = 45;
        info.i64NumItems = i64::from(u32::MAX) + 1;
        S_OK
    });
    assert_eq!(adapter.count(), Some(4_294_967_296));
    assert_eq!(
        synthetic(|info| {
            info.i64NumItems = 0;
            S_OK
        })
        .count(),
        Some(0)
    );
}

#[test]
fn errors_and_incomplete_results_never_report_an_empty_bin() {
    assert_eq!(
        synthetic(|info| {
            info.i64NumItems = 0;
            E_FAIL
        })
        .count(),
        None
    );
    assert_eq!(
        synthetic(|info| {
            info.i64NumItems = 0;
            S_FALSE
        })
        .count(),
        None
    );
    assert_eq!(synthetic(|_| S_OK).count(), None);
    assert_eq!(
        synthetic(|info| {
            info.i64NumItems = -9;
            S_OK
        })
        .count(),
        None
    );
    assert_eq!(
        synthetic(|info| {
            info.cbSize = 0;
            info.i64NumItems = 5;
            S_OK
        })
        .count(),
        None
    );
}

#[test]
fn cancelled_subscription_never_starts_a_query() {
    let adapter = synthetic(|_| panic!("unexpected query"));
    let mut bin = Bin::new(adapter, &[r"Q:\Synthetic\Glide"]).unwrap();
    assert!(matches!(
        bin.subscribe(Decision::Cancel),
        Err(Error::Cancelled)
    ));
}

#[test]
fn even_confirmed_local_drops_cannot_start_an_irreversible_operation() {
    let mut adapter = synthetic(|info| {
        info.i64NumItems = 7;
        S_OK
    });
    for path in [
        r"Q:\Synthetic\A",
        r"Q:\Synthetic\link.lnk",
        r"\\host\share\item",
    ] {
        assert_eq!(adapter.inspect(path), Err(Failure::Blocked));
    }
    let mut bin = Bin::new(adapter, &[r"Q:\Synthetic\Glide"]).unwrap();
    let sub = bin.subscribe(Decision::Confirm).unwrap();
    let now = Instant::now();
    let paths = [r"Q:\Synthetic\plan.txt", r"Q:\Synthetic\link.lnk"];
    let review = bin.review(&sub, Target::Card, &paths, now).unwrap();
    assert_eq!(review.skipped().blocked, paths.len());
    assert_eq!(review.skipped().failed, 0);
    assert_eq!(review.paths().len(), 0);
    assert!(matches!(
        bin.decide(&sub, review, Decision::Confirm, now),
        Err(Error::NothingToDo)
    ));
    assert_eq!(bin.current(&sub).unwrap().count, 7);
}

#[test]
fn manual_poll_keeps_the_last_good_count_and_stops_on_unsubscribe() {
    use std::sync::atomic::{AtomicUsize, Ordering};
    static CALLS: AtomicUsize = AtomicUsize::new(0);
    let adapter = synthetic(|info| {
        match CALLS.fetch_add(1, Ordering::Relaxed) {
            0 => info.i64NumItems = 19,
            1 => return E_FAIL,
            2 => info.i64NumItems = 0,
            _ => panic!("queried after unsubscribe"),
        }
        S_OK
    });
    let mut bin = Bin::new(adapter, &[r"Q:\Synthetic\Glide"]).unwrap();
    let mut sub = bin.subscribe(Decision::Confirm).unwrap();
    assert_eq!(bin.take_change(&mut sub).unwrap().count, 19);
    let now = Instant::now();
    bin.changed(now);
    let first = bin.deadline().unwrap();
    bin.tick(first);
    assert_eq!(bin.current(&sub).unwrap().count, 19);
    assert!(bin.take_change(&mut sub).is_none());
    bin.changed(first);
    let second = bin.deadline().unwrap();
    bin.tick(second);
    assert!(bin.take_change(&mut sub).unwrap().is_empty());
    bin.changed(second);
    let pending = bin.deadline().unwrap();
    drop(sub);
    bin.tick(pending);
    assert_eq!(CALLS.load(Ordering::Relaxed), 3);
}
