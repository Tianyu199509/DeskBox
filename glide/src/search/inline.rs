//! Desktop search decisions. No storage, provider, operating system or UI access.
#[derive(Debug, PartialEq, Eq, Clone, Copy)]
pub(crate) enum Tier {
    Micro,
    Compact,
    Strip,
    Card,
    Hub,
}
#[derive(Debug, PartialEq, Eq, Clone, Copy)]
pub(crate) enum Flow {
    Masked,
    Empty,
    Local,
    Inline,
    Wait,
    Popup,
}
pub(crate) struct Request<'a> {
    pub query: &'a str,
    pub mode: &'a str,
    pub masked: bool,
    pub local: bool,
    pub room: bool,
    pub edited: bool,
    pub enter: bool,
}
pub(crate) fn tier(w: f32, h: f32) -> Tier {
    if w < 190. || (w < 230. && h >= 84.) {
        Tier::Micro
    } else if h < 84. {
        Tier::Compact
    } else if h < 150. {
        Tier::Strip
    } else if w >= 450. {
        Tier::Hub
    } else {
        Tier::Card
    }
}
pub(crate) fn flow(r: Request<'_>) -> Flow {
    if r.masked {
        return Flow::Masked;
    }
    let query = r.query.trim();
    if query.is_empty() {
        return Flow::Empty;
    }
    if r.local {
        return Flow::Local;
    }
    if !matches!(r.mode, "instant" | "enter") && r.room {
        return Flow::Inline;
    }
    if r.enter
        || (r.mode == "instant"
            && r.edited
            && !query.starts_with(['+', ';', '>', '=', '＋', '；', '＞', '＝']))
    {
        Flow::Popup
    } else {
        Flow::Wait
    }
}
pub(crate) fn limit(count: usize) -> usize {
    count.min(12)
}
pub(crate) fn move_selection(current: Option<usize>, delta: isize, count: usize) -> Option<usize> {
    let last = count.checked_sub(1)?;
    Some(current.map_or(0, |i| i.saturating_add_signed(delta).min(last)))
}
pub(crate) fn submit(
    current: Option<usize>,
    count: usize,
    fallback: bool,
) -> (Option<usize>, bool) {
    match current {
        _ if count == 0 => (None, false),
        Some(i) if i >= count => (None, false),
        Some(i) => (Some(i), true),
        None => (Some(0), !fallback),
    }
}

pub(crate) fn handoff(q: &str, calculation: bool) -> String {
    let q = q.trim();
    if !calculation {
        if let Some(text) = q.strip_prefix(['+', '＋']) {
            return format!("+ {}", text.trim_start());
        }
        if let Some(text) = q.strip_prefix([';', '；']) {
            return format!("; {}", text.trim_start());
        }
    }
    q.to_owned()
}
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum Mode {
    Task,
    Note,
    Command,
}
pub(crate) fn latch(mode: &mut Option<Mode>, text: &mut String, backspace: bool) {
    if text.is_empty() && backspace {
        *mode = None;
    } else if mode.is_none() {
        *mode = Some(match text.as_str() {
            "+ " | "＋ " => Mode::Task,
            "; " | "； " => Mode::Note,
            "> " | "＞ " => Mode::Command,
            _ => return,
        });
        text.clear();
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn desktop_prefix_latches_and_empty_backspace_clears_it() {
        let mut mode = None;
        for (input, want) in [
            ("+ ", Mode::Task),
            ("； ", Mode::Note),
            ("> ", Mode::Command),
        ] {
            let mut text = input.to_owned();
            latch(&mut mode, &mut text, false);
            assert_eq!(mode, Some(want));
            assert_eq!(text, "");
            text = "содержимое".to_owned();
            latch(&mut mode, &mut text, true);
            assert_eq!(mode, Some(want));
            text.clear();
            latch(&mut mode, &mut text, true);
            assert_eq!(mode, None);
        }
        let mut value = "+2+3".to_string();
        latch(&mut mode, &mut value, false);
        assert_eq!(mode, None);
        assert_eq!(value, "+2+3");
    }
    #[test]
    fn desktop_handoff_keeps_latched_drafts_private_in_the_palette() {
        for (raw, expected) in [
            ("+дата", "+ дата"),
            ("；список", "; список"),
            (";  заметка  ", "; заметка"),
            ("+", "+ "),
            (" поиск ", "поиск"),
        ] {
            assert_eq!(handoff(raw, false), expected);
        }
        assert_eq!(handoff("+2+3", true), "+2+3");
    }
    #[test]
    fn desktop_tiers_match_boundaries() {
        for (w, h, expected) in [
            (189., 70., Tier::Micro),
            (190., 83., Tier::Compact),
            (229., 84., Tier::Micro),
            (230., 84., Tier::Strip),
            (600., 149., Tier::Strip),
            (449., 150., Tier::Card),
            (450., 150., Tier::Hub),
        ] {
            assert_eq!(tier(w, h), expected);
        }
    }
    fn query(mode: &str) -> Request<'_> {
        Request {
            mode,
            query: "документ",
            masked: false,
            local: false,
            room: true,
            edited: true,
            enter: false,
        }
    }
    #[test]
    fn desktop_mask_precedes_input_and_instant_handoff() {
        for mode in ["inline", "instant", "enter"] {
            assert_eq!(
                flow(Request {
                    masked: true,
                    enter: true,
                    ..query(mode)
                }),
                Flow::Masked
            );
            assert_eq!(
                flow(Request {
                    query: "  ",
                    ..query(mode)
                }),
                Flow::Empty
            );
            assert_eq!(
                flow(Request {
                    local: true,
                    ..query(mode)
                }),
                Flow::Local
            );
        }
        for draft in [
            "+ дело",
            "; заметка",
            "> команда",
            "= 2 + 2",
            "＋ текст",
            "； текст",
        ] {
            assert_ne!(
                flow(Request {
                    query: draft,
                    ..query("instant")
                }),
                Flow::Popup
            );
        }
    }
    #[test]
    fn desktop_handoff_requires_the_right_gesture_and_space() {
        assert_eq!(flow(query("inline")), Flow::Inline);
        assert_eq!(flow(query("future-mode")), Flow::Inline);
        assert_eq!(flow(query("enter")), Flow::Wait);
        assert_eq!(
            flow(Request {
                enter: true,
                ..query("enter")
            }),
            Flow::Popup
        );
        assert_eq!(flow(query("instant")), Flow::Popup);
        assert_eq!(
            flow(Request {
                edited: false,
                ..query("instant")
            }),
            Flow::Wait
        );
        assert_eq!(
            flow(Request {
                room: false,
                ..query("inline")
            }),
            Flow::Wait
        );
        assert_eq!(
            flow(Request {
                room: false,
                enter: true,
                ..query("inline")
            }),
            Flow::Popup
        );
    }
    #[test]
    fn desktop_keyboard_clamps_to_twelve_and_requires_explicit_fallback() {
        let n = limit(25);
        assert_eq!(n, 12);
        assert_eq!(limit(4), 4);
        assert_eq!(move_selection(None, 1, n), Some(0));
        assert_eq!(move_selection(Some(0), -1, n), Some(0));
        assert_eq!(move_selection(Some(11), 1, n), Some(11));
        assert_eq!(move_selection(None, 1, 0), None);
        assert_eq!(submit(None, 0, false), (None, false));
        assert_eq!(submit(None, n, true), (Some(0), false));
        assert_eq!(submit(Some(0), n, true), (Some(0), true));
        assert_eq!(submit(None, n, false), (Some(0), true));
        assert_eq!(submit(Some(4), n, false), (Some(4), true));
        assert_eq!(submit(Some(12), n, false), (None, false));
    }
}
