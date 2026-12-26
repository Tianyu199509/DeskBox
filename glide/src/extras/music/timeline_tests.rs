use super::*;
#[test]
fn repeated_stale_snapshot_keeps_frozen_pause_point() {
    let initial = Timeline {
        start: 0,
        length: 600_000_000,
        current: 80_000_000,
        rate: 1.,
        measured: Instant::now() - Duration::from_secs(3),
        seek: true,
        snapshot: Some((80_000_000, 0)),
    };
    let mut pause = Timeline {
        rate: 0.,
        measured: Instant::now(),
        ..initial
    };
    let mut repeat = pause;
    pause.follow(initial);
    repeat.follow(pause);
    assert_eq!(repeat.position(), pause.position());
    assert!(repeat.position() >= 110_000_000);
}
#[test]
fn implausible_age_and_rate_do_not_jump_to_end() {
    assert_eq!(normalize_rate(f64::NAN), 1.);
    assert_eq!(normalize_rate(0.), 1.);
    assert_eq!(normalize_rate(4.), 4.);
    assert_eq!(normalize_rate(8.), 1.);
    assert_eq!(
        reported(10_000_000, 600_000_000, 1., 800_000_000),
        10_000_000
    );
    assert_eq!(
        reported(10_000_000, 600_000_000, 2., 20_000_000),
        50_000_000
    );
    assert_eq!(
        reported(10_000_000, 600_000_000, 2., -20_000_000),
        10_000_000
    );
}
#[test]
fn local_clock_advances_without_a_duration_but_never_seeks() {
    let a = Timeline::local(1.);
    let old = Timeline {
        measured: Instant::now() - Duration::from_secs(2),
        ..a
    };
    let mut new = Timeline::local(0.);
    new.follow(old);
    assert!(new.position() >= 20_000_000 && !new.seek);
    assert_eq!(new.length, 0);
}

#[test]
fn fresh_paused_seek_is_honored_even_with_small_change() {
    let a = Timeline {
        start: 0,
        length: 600_000_000,
        current: 80_000_000,
        rate: 0.,
        measured: Instant::now(),
        seek: true,
        snapshot: Some((80_000_000, 1)),
    };
    let mut updated = Timeline {
        current: 82_000_000,
        snapshot: Some((82_000_000, 2)),
        ..a
    };
    updated.follow(a);
    assert_eq!(updated.position(), 82_000_000);
    assert_eq!(Timeline::timestamp(3_661 * 10_000_000), "1:01:01");
}

#[test]
fn no_local_clock_without_identity() {
    assert!(Timeline::fallback("  ", 1.).is_none());
    assert!(Timeline::fallback("Тест", 1.).is_some_and(|p| p.rate == 1. && !p.seek));
}
