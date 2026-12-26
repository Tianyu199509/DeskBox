//! Timing decisions for a stack popover. No filesystem or Win32 dependencies.
use std::time::{Duration, Instant};

pub(crate) fn dismiss(
    was_focused: bool,
    focused: bool,
    pressed: bool,
    dragging: bool,
    pending: bool,
    elapsed: Duration,
) -> bool {
    was_focused
        && !focused
        && !dragging
        && !pending
        && (!pressed || elapsed >= Duration::from_millis(450))
}

type Key = (u8, &'static str);
#[derive(Default)]
pub(crate) struct Hover(Option<(Key, Instant)>);

impl Hover {
    pub(crate) fn open(
        &mut self,
        clicked: bool,
        target: Option<Key>,
        open: Option<Key>,
        source: Option<Key>,
        now: Instant,
    ) -> bool {
        if clicked || target.is_none() || target == open || target == source {
            self.0 = None;
            return clicked;
        }
        let key = target.unwrap();
        if let Some((prior, since)) = self.0
            && key == prior
        {
            if now.saturating_duration_since(since) >= Duration::from_millis(500) {
                self.0 = None;
                return true;
            }
        } else {
            self.0 = Some((key, now));
        }
        false
    }
}

/// A drop can arrive on the UI thread after the mouse button was released.
/// Keep both timers independent and never dismiss an outstanding confirmation.
#[derive(Clone, Copy, Default)]
pub(crate) struct Spring {
    outside: Option<Instant>,
    released: Option<Instant>,
}
impl Spring {
    pub(crate) fn close(
        &mut self,
        inside: bool,
        pressed: bool,
        native: bool,
        busy: bool,
        now: Instant,
    ) -> bool {
        if busy {
            *self = Self::default();
            return false;
        }
        if pressed || native {
            self.released = None;
            if inside {
                self.outside = None;
                return false;
            }
            return now.saturating_duration_since(*self.outside.get_or_insert(now))
                >= Duration::from_millis(270);
        }
        now.saturating_duration_since(*self.released.get_or_insert(now))
            >= Duration::from_millis(220)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn spring_close_waits_for_import_and_cancellation() {
        let now = Instant::now();
        let at = |ms| now + Duration::from_millis(ms);
        let mut state = Spring::default();
        assert!(!state.close(true, true, false, false, at(1000)));
        assert!(!state.close(true, false, false, false, at(1090)));
        assert!(!state.close(true, false, false, true, at(1500)));
        assert!(!state.close(true, false, false, false, at(2000)));
        assert!(!state.close(true, false, false, false, at(2219)));
        assert!(state.close(true, false, false, false, at(2220)));
    }
    #[test]
    fn spring_close_resets_outside_after_reentry() {
        let now = Instant::now();
        let at = |ms| now + Duration::from_millis(ms);
        let mut state = Spring::default();
        assert!(!state.close(false, true, false, false, at(0)));
        assert!(!state.close(false, true, false, false, at(180)));
        assert!(!state.close(true, true, false, false, at(190)));
        assert!(!state.close(false, true, false, false, at(280)));
        assert!(!state.close(false, false, true, false, at(549)));
        assert!(state.close(false, false, true, false, at(550)));
    }
    #[test]
    fn parity_popover_survives_drag_and_holds_for_450ms_only_while_pressed() {
        let close = |held, drag, pending, ms| {
            dismiss(true, false, held, drag, pending, Duration::from_millis(ms))
        };
        assert!(!close(true, false, false, 0));
        assert!(!close(true, false, false, 449));
        assert!(close(true, false, false, 450));
        assert!(close(false, false, false, 60));
        assert!(!close(true, true, false, 2500));
        assert!(!close(false, false, true, 2500));
        assert!(!dismiss(
            false,
            false,
            false,
            false,
            false,
            Duration::from_secs(1)
        ));
        assert!(!dismiss(
            true,
            true,
            false,
            false,
            false,
            Duration::from_secs(1)
        ));
    }

    #[test]
    fn parity_hover_opens_only_after_500ms_on_same_valid_stack() {
        let mut hover = Hover::default();
        let a = Some((0, "Вручную"));
        let b = Some((1, "Вручную"));
        let now = Instant::now();
        let at = |ms| now + Duration::from_millis(ms);
        assert!(!hover.open(false, a, None, None, at(0)));
        assert!(!hover.open(false, a, None, None, at(499)));
        assert!(!hover.open(false, b, None, None, at(500)));
        assert!(!hover.open(false, b, None, None, at(999)));
        assert!(hover.open(false, b, None, None, at(1000)));
        assert!(!hover.open(false, a, None, a, at(2000)));
        assert!(!hover.open(false, a, None, a, at(3000)));
        assert!(!hover.open(false, b, b, None, at(4000)));
        assert!(!hover.open(false, b, b, None, at(5000)));
        assert!(!hover.open(false, b, None, None, at(5010)));
        assert!(!hover.open(false, None, None, None, at(5020)));
        assert!(!hover.open(false, b, None, None, at(6000)));
        assert!(hover.open(true, None, None, None, at(6001)));
    }
}
