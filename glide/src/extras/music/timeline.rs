//! Position estimates for local Windows media sessions. Based on
//! MusicTimelineExtrapolator, DeskBox 1.6.5 © 2026 Tianyu Zhu. GPL-3.0-only.
#[cfg(test)]
use std::time::Duration;
use std::time::Instant;

#[derive(Clone, Copy)]
pub(super) struct Timeline {
    pub(super) start: i64,
    pub(super) length: i64,
    pub(super) current: i64,
    pub(super) rate: f64,
    pub(super) measured: Instant,
    pub(super) seek: bool,
    pub(super) snapshot: Option<(i64, i64)>,
}
pub(super) fn normalize_rate(rate: f64) -> f64 {
    if (0.05..=4.).contains(&rate) {
        rate
    } else {
        1.
    }
}
pub(super) fn reported(raw: i64, length: i64, rate: f64, age: i64) -> i64 {
    let pos = raw.max(0);
    if !(0..=864_000_000_000).contains(&age) {
        return pos;
    }
    let estimate = pos.saturating_add((age as f64 * rate) as i64);
    if length > 0 && estimate > length.saturating_add(50_000_000) {
        pos
    } else {
        estimate
    }
}
impl Timeline {
    pub(super) fn fallback(title: &str, rate: f64) -> Option<Self> {
        (!title.trim().is_empty()).then(|| Self::local(rate))
    }
    pub(super) fn local(rate: f64) -> Self {
        Self {
            start: 0,
            length: 0,
            current: 0,
            rate,
            measured: Instant::now(),
            seek: false,
            snapshot: None,
        }
    }
    pub(super) fn position(&self) -> i64 {
        let delta = (self.measured.elapsed().as_secs_f64() * self.rate * 10_000_000.) as i64;
        self.current.saturating_add(delta).clamp(
            0,
            if self.length > 0 {
                self.length
            } else {
                i64::MAX
            },
        )
    }
    pub(super) fn follow(&mut self, old: Self) {
        if self.length != old.length || self.start != old.start {
            return;
        }
        let old_pos = old.position();
        let same = match (self.snapshot, old.snapshot) {
            (Some(now), Some(prev)) => now == prev,
            (None, None) => self.length == 0 || self.current == old.current,
            _ => false,
        };
        if same || (self.rate > 0. && self.current.abs_diff(old_pos) <= 15_000_000) {
            self.current = old_pos;
            self.measured = Instant::now();
        }
    }
    pub(super) fn timestamp(ticks: i64) -> String {
        let secs = ticks.max(0) / 10_000_000;
        if secs >= 3600 {
            format!("{}:{:02}:{:02}", secs / 3600, secs / 60 % 60, secs % 60)
        } else {
            format!("{}:{:02}", secs / 60, secs % 60)
        }
    }
}
#[cfg(test)]
#[path = "timeline_tests.rs"]
mod tests;
