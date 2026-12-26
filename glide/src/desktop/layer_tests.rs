//! In-memory Z order, highest first. No Windows calls or simulated keyboard input.
use super::order::*;

const DESKTOP: usize = 90;
const APP: usize = 91;
const OVERLAY: usize = 92;
const POPUP: usize = 93;

fn sample(order: &[usize], promoted: bool) -> Frame {
    let peers = order
        .iter()
        .copied()
        .filter(|h| *h < 10)
        .map(|h| {
            (
                h,
                Peer {
                    key: h as u64 + 100,
                    bounds: [0, 0, 300, 240],
                    top: false,
                    ready: true,
                },
            )
        })
        .collect();
    Frame {
        host: Some(Host {
            root: DESKTOP,
            view: 100,
            top: promoted,
        }),
        foreground: if promoted { DESKTOP } else { APP },
        order: order.to_vec(),
        peers,
    }
}

fn apply(session: &mut Session, frame: &mut Frame) -> Option<Batch> {
    let batch = session.next(frame)?;
    assert!(super::native::can_commit(frame, Some(frame), &batch));
    assert!(batch.windows.iter().all(|h| frame.peers[h].ready));
    assert!(!batch.windows.contains(&batch.after));
    let foreground = frame.foreground;
    let foreign = |f: &Frame| {
        f.order
            .iter()
            .copied()
            .filter(|h| !f.peers.contains_key(h))
            .collect::<Vec<_>>()
    };
    let before = foreign(frame);
    session.applied(frame, &batch);
    if batch.kind != Kind::Order {
        for h in &batch.windows {
            frame.peers.get_mut(h).unwrap().top = batch.kind == Kind::Lift;
        }
    }
    frame.order.retain(|h| !batch.windows.contains(h));
    let index = if batch.kind == Kind::Release {
        frame.order.iter().take_while(|h| **h == OVERLAY).count()
    } else if batch.after == 0 {
        0
    } else {
        frame.order.iter().position(|h| *h == batch.after).unwrap() + 1
    };
    frame
        .order
        .splice(index..index, batch.windows.iter().copied());
    assert_eq!(frame.foreground, foreground);
    assert_eq!(foreign(frame), before);
    Some(batch)
}

#[test]
fn popup_between_an_app_and_the_desktop_keeps_its_place_after_return() {
    let mut session = Session::default();
    let mut f = sample(&[APP, POPUP, 1, 2, DESKTOP], false);
    assert!(apply(&mut session, &mut f).is_none());
    f.host.as_mut().unwrap().top = true;
    f.order = vec![OVERLAY, DESKTOP, 2, 1, APP, POPUP];
    f.foreground = DESKTOP;
    apply(&mut session, &mut f);
    f.host.as_mut().unwrap().top = false;
    f.foreground = APP;
    f.order = vec![OVERLAY, 1, 2, APP, POPUP, DESKTOP];
    apply(&mut session, &mut f);
    apply(&mut session, &mut f);
    assert_eq!(f.order, [OVERLAY, APP, POPUP, 1, 2, DESKTOP]);
    assert!(apply(&mut session, &mut f).is_none());
}

#[test]
fn three_win_d_cycles_restore_both_bands_and_do_not_touch_an_overlay() {
    let mut s = Session::default();
    let mut f = sample(&[OVERLAY, APP, 2, 1, DESKTOP], false);
    assert_eq!(apply(&mut s, &mut f), None);
    for _ in 0..3 {
        f.host.as_mut().unwrap().top = true;
        f.foreground = DESKTOP;
        f.order = vec![OVERLAY, DESKTOP, 1, 2, APP];
        assert_eq!(apply(&mut s, &mut f).unwrap().kind, Kind::Lift);
        assert_eq!(f.order, [OVERLAY, 2, 1, DESKTOP, APP]);
        assert!(f.peers[&1].top && f.peers[&2].top);
        assert!(apply(&mut s, &mut f).is_none());
        f.host.as_mut().unwrap().top = false;
        f.foreground = APP;
        f.order = vec![OVERLAY, 2, 1, APP, DESKTOP];
        assert_eq!(apply(&mut s, &mut f).unwrap().kind, Kind::Release);
        assert_eq!(apply(&mut s, &mut f).unwrap().kind, Kind::Order);
        assert_eq!(f.order, [OVERLAY, APP, 2, 1, DESKTOP]);
        assert!(!f.peers[&1].top && !f.peers[&2].top);
        assert!(apply(&mut s, &mut f).is_none());
    }
}

#[test]
fn normal_desktop_moves_only_displaced_peers_in_one_batch() {
    let mut s = Session::default();
    let mut f = sample(&[APP, 1, POPUP, DESKTOP, 5, 6, 2, 3, 4, 7], false);
    f.foreground = DESKTOP;
    let batch = apply(&mut s, &mut f).unwrap();
    assert_eq!(batch.kind, Kind::Order);
    assert_eq!(batch.windows, [5, 6, 2, 3, 4, 7]);
    assert_eq!(f.order, [APP, 1, POPUP, 5, 6, 2, 3, 4, 7, DESKTOP]);
    assert!(apply(&mut s, &mut f).is_none());
}

#[test]
fn foreground_return_before_host_descent_and_coalesced_reorder() {
    let mut s = Session::default();
    let mut f = sample(&[DESKTOP, 1, APP], false);
    f.foreground = DESKTOP;
    apply(&mut s, &mut f);
    assert_eq!(f.order, [1, DESKTOP, APP]);
    f.foreground = APP;
    assert!(apply(&mut s, &mut f).is_none());
    f.order = vec![1, APP, DESKTOP];
    apply(&mut s, &mut f);
    assert_eq!(f.order, [APP, 1, DESKTOP]);
    let mut f = sample(&[2, 1, APP, DESKTOP], false);
    f.peers.get_mut(&2).unwrap().top = true;
    let batch = apply(&mut Session::default(), &mut f).unwrap();
    assert_eq!(batch.windows, [1]);
    assert_eq!(f.order, [2, APP, 1, DESKTOP]);
}

#[test]
fn missing_host_releases_only_our_lifts_even_if_a_window_is_reused() {
    let mut s = Session::default();
    let mut f = sample(&[3, DESKTOP, 1, 2], true);
    f.peers.get_mut(&3).unwrap().top = true;
    apply(&mut s, &mut f);
    f.host = None;
    f.peers.get_mut(&2).unwrap().key = 222;
    let batch = apply(&mut s, &mut f).unwrap();
    assert_eq!(batch.kind, Kind::Release);
    assert_eq!(batch.windows, [1]);
    assert!(f.peers[&2].top && f.peers[&3].top);
    assert!(apply(&mut s, &mut f).is_none());
}

#[test]
fn replacement_host_and_delayed_ready_window_are_resampled() {
    let mut s = Session::default();
    let mut f = sample(&[DESKTOP, 1, 2], true);
    f.peers.get_mut(&2).unwrap().ready = false;
    assert_eq!(apply(&mut s, &mut f).unwrap().windows, [1]);
    assert!(apply(&mut s, &mut f).is_none());
    f.host = Some(Host {
        root: 95,
        view: 105,
        top: false,
    });
    f.order = vec![1, APP, 95, 2];
    f.foreground = APP;
    assert_eq!(apply(&mut s, &mut f).unwrap().kind, Kind::Release);
    apply(&mut s, &mut f);
    assert_eq!(f.order, [APP, 1, 95, 2]);
    f.peers.get_mut(&2).unwrap().ready = true;
    assert_eq!(apply(&mut s, &mut f).unwrap().windows, [2]);
    assert_eq!(f.order, [APP, 1, 2, 95]);
}

#[test]
fn preferred_overlap_stops_at_foreign_popup_and_independent_topmost() {
    let mut s = Session::default();
    let mut f = sample(&[2, POPUP, 3, 1, DESKTOP], false);
    f.foreground = 1;
    assert_eq!(apply(&mut s, &mut f).unwrap().windows, [1]);
    assert_eq!(f.order, [2, POPUP, 1, 3, DESKTOP]);
    assert!(apply(&mut s, &mut f).is_none());
    f.order = vec![2, 3, 1, DESKTOP];
    f.peers.get_mut(&3).unwrap().top = true;
    assert!(apply(&mut s, &mut f).is_none());
    f.peers.get_mut(&3).unwrap().top = false;
    f.peers.get_mut(&1).unwrap().bounds = [300, 0, 600, 240];
    assert!(apply(&mut s, &mut f).is_none());
    f.peers.get_mut(&1).unwrap().ready = false;
    assert!(apply(&mut s, &mut f).is_none());
}

#[test]
fn failed_commit_does_not_claim_an_independent_lift() {
    let mut s = Session::default();
    let mut f = sample(&[DESKTOP, 1], true);
    let proposal = s.next(&f).unwrap();
    assert_eq!(proposal.kind, Kind::Lift);
    // Native commit rejected a stale frame. No applied() callback.
    f.host = None;
    f.peers.get_mut(&1).unwrap().top = true;
    assert!(s.next(&f).is_none());
}

#[test]
fn invalid_rank_or_unknown_handle_does_not_trigger_placement() {
    let mut s = Session::default();
    let mut f = sample(&[APP, 1, DESKTOP], false);
    f.order = vec![APP, 1];
    assert!(s.next(&f).is_none());
    f.order = vec![APP, DESKTOP, POPUP];
    assert!(s.next(&f).is_none());
    f.order = vec![APP, DESKTOP, 1, 1];
    assert!(s.next(&f).is_none());
}

#[test]
fn ambiguous_or_non_desktop_titles_are_not_targets() {
    use super::native::Catalog;
    let mut c = Catalog::default();
    c.add("Glide Rust · Поиск".into(), Some(10));
    c.add("Glide Rust · Поиск".into(), None);
    c.add("Glide Rust · Виджет".into(), Some(11));
    c.add("Glide Rust · Виджет".into(), Some(12));
    c.add("Glide Rust · Папка · 0000000000000001".into(), Some(13));
    c.add("Glide Rust · Напоминание".into(), None);
    assert_eq!(c.lookup("Glide Rust · Поиск"), None);
    assert_eq!(c.lookup("Glide Rust · Виджет"), None);
    assert_eq!(c.lookup("Glide Rust · Напоминание"), None);
    assert_eq!(c.lookup("Glide Rust — рабочий стол"), None);
    assert_eq!(c.lookup("Glide Rust · Папка · 0000000000000001"), Some(13));
    assert_eq!(
        c.lookup("Glide Rust · Папка · 0000000000000001 копия"),
        None
    );
}

#[test]
fn flags_preserve_activation_owner_visibility_size_and_coordinates() {
    use super::native::{FLAGS, anchor};
    use windows_sys::Win32::UI::WindowsAndMessaging::*;
    assert_eq!(
        FLAGS,
        SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE | SWP_NOOWNERZORDER
    );
    assert_eq!(anchor(Kind::Order, 0, false), HWND_TOP);
    assert_eq!(anchor(Kind::Order, OVERLAY, true), HWND_TOP);
    assert_eq!(anchor(Kind::Order, APP, false) as usize, APP);
    assert_eq!(anchor(Kind::Lift, 0, false), HWND_TOPMOST);
    assert_eq!(anchor(Kind::Lift, OVERLAY, true) as usize, OVERLAY);
    assert_eq!(anchor(Kind::Release, OVERLAY, true), HWND_NOTOPMOST);
}

#[test]
fn native_guard_rejects_unavailable_or_foreign_targets() {
    use super::native::Facts;
    let good = Facts {
        identity: (3, 5),
        root: true,
        owned: false,
        visible: true,
        iconic: false,
        enabled: true,
        cloak: Some(0),
    };
    assert!(good.eligible((3, 5)));
    for bad in [
        Facts {
            identity: (3, 6),
            ..good
        },
        Facts {
            identity: (4, 5),
            ..good
        },
        Facts {
            root: false,
            ..good
        },
        Facts {
            owned: true,
            ..good
        },
        Facts {
            visible: false,
            ..good
        },
        Facts {
            enabled: false,
            ..good
        },
        Facts {
            iconic: true,
            ..good
        },
        Facts {
            cloak: Some(2),
            ..good
        },
        Facts {
            cloak: None,
            ..good
        },
    ] {
        assert!(!bad.eligible((3, 5)));
    }
}

#[test]
fn a_delayed_lift_must_not_transfer_to_a_new_host() {
    let mut s = Session::default();
    let mut f = sample(&[DESKTOP, 1], true);
    apply(&mut s, &mut f);
    f.peers.get_mut(&1).unwrap().ready = false;
    f.host = Some(Host {
        root: 95,
        view: 42,
        top: true,
    });
    f.order = vec![1, 95];
    f.foreground = 95;
    assert!(s.next(&f).is_none());
    f.peers.get_mut(&1).unwrap().ready = true;
    assert_eq!(s.next(&f).unwrap().kind, Kind::Release);
}

#[test]
fn only_glide_desktop_viewports_participate() {
    use super::layer::participates;
    use crate::widgets::{Key, Tool};
    for key in [
        Key::Panel(1),
        Key::Instance(2),
        Key::Tool(Tool::Glance),
        Key::Bar,
    ] {
        assert!(participates(key));
    }
    for key in [
        Key::Quick(true),
        Key::Quick(false),
        Key::Alert,
        Key::Note(2),
        Key::Folder(4),
    ] {
        assert!(!participates(key));
    }
}

#[test]
fn manual_raise_hidden_and_test_mode_never_start_an_observation() {
    use super::layer::enabled;
    assert!(!enabled(true, true, false));
    assert!(!enabled(false, false, false));
    assert!(!enabled(false, true, true));
    assert!(enabled(false, true, false));
}

#[test]
fn ambiguous_title_during_lift_defers_release_until_identity_is_confirmed() {
    let mut s = Session::default();
    let mut f = sample(&[DESKTOP, 1], true);
    apply(&mut s, &mut f);
    let peer = f.peers.remove(&1).unwrap();
    f.host.as_mut().unwrap().top = false;
    assert!(s.next(&f).is_none());
    f.peers.insert(1, peer);
    assert_eq!(s.next(&f).unwrap().kind, Kind::Release);
}

#[test]
fn automatically_demoted_peer_returns_above_shell_even_without_foreground() {
    let mut s = Session::default();
    let mut f = sample(&[DESKTOP, 1], true);
    apply(&mut s, &mut f);
    f.foreground = 0;
    f.host.as_mut().unwrap().top = false;
    f.peers.get_mut(&1).unwrap().top = false;
    f.order = vec![1, APP, DESKTOP];
    assert_eq!(apply(&mut s, &mut f).unwrap().kind, Kind::Order);
    assert_eq!(f.order, [APP, 1, DESKTOP]);
    assert!(s.next(&f).is_none());
}

#[test]
fn unsuccessful_topmost_placement_is_rolled_back_before_retry() {
    let mut s = Session::default();
    let mut f = sample(&[OVERLAY, DESKTOP, 1], true);
    apply(&mut s, &mut f);
    f.order = vec![OVERLAY, DESKTOP, 1];
    let release = apply(&mut s, &mut f).unwrap();
    assert_eq!(release.kind, Kind::Release);
    assert!(!f.peers[&1].top);
}

#[test]
fn commit_requires_a_fresh_snapshot_and_a_verified_target() {
    use super::native::can_commit;
    let f = sample(&[APP, DESKTOP, 1], false);
    let mut now = sample(&[APP, DESKTOP, 1], false);
    let mut b = Session::default().next(&f).unwrap();
    assert!(can_commit(&f, Some(&now), &b));
    assert!(!can_commit(&f, None, &b));
    now.foreground = 1;
    assert!(!can_commit(&f, Some(&now), &b));
    now.foreground = APP;
    now.host.as_mut().unwrap().top = true;
    assert!(!can_commit(&f, Some(&now), &b));
    now.host = f.host;
    now.peers.get_mut(&1).unwrap().ready = false;
    assert!(!can_commit(&f, Some(&now), &b));
    b.windows = vec![APP];
    assert!(!can_commit(&f, Some(&f), &b));
    b.windows = vec![DESKTOP];
    assert!(!can_commit(&f, Some(&f), &b));
    b.windows = vec![1];
    b.after = 1;
    assert!(!can_commit(&f, Some(&f), &b));
}
