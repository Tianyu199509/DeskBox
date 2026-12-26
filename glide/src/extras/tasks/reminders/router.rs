//! Glide Rust. Local action policy adapted from DeskBox 1.6.5
//! TodoNotificationActivationRouter (© 2026 Tianyu Zhu, GPL-3.0-only).
//! Numeric IDs are transient and meaningful only to the live toast callback.

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Target {
    pub owner: Option<u64>,
    pub item: u64,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Delay {
    Ten,
    Thirty,
    Hour,
    Tomorrow,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Action {
    Open { today: bool },
    Complete,
    Snooze(Delay),
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Reject {
    Malformed,
    NotTodoReminder,
    MissingTarget,
    WrongTarget,
    UnsupportedAction,
    UnsupportedSnooze,
}

pub const INPUT: &str = "todoSnooze";

impl Target {
    pub fn new(owner: Option<u64>, item: u64) -> Option<Self> {
        (owner != Some(0) && item != 0).then_some(Self { owner, item })
    }
    fn widget(self) -> String {
        self.owner
            .map_or_else(|| "main".to_owned(), |id| id.to_string())
    }

    /// Only arguments generated for this specific notification are meaningful.
    /// No decoding of URLs or commands from other processes.
    pub fn route(self, raw: &str, selection: Option<&str>) -> Result<Action, Reject> {
        if raw.len() > 512 || !raw.is_ascii() || raw.bytes().any(|b| b.is_ascii_control()) {
            return Err(Reject::Malformed);
        }
        let (mut source, mut widget, mut item, mut action, mut view) =
            (None, None, None, None, None);
        for pair in raw.split(['&', ';']) {
            let (key, value) = pair.split_once('=').ok_or(Reject::Malformed)?;
            let slot = match key.trim().to_ascii_lowercase().as_str() {
                "source" => &mut source,
                "widgetid" => &mut widget,
                "itemid" => &mut item,
                "action" => &mut action,
                "view" => &mut view,
                _ => return Err(Reject::Malformed),
            };
            let value = value.trim();
            if value.is_empty() || slot.replace(value).is_some() {
                return Err(Reject::Malformed);
            }
        }
        if !source.is_some_and(|s| s.eq_ignore_ascii_case("todoReminder")) {
            return Err(Reject::NotTodoReminder);
        }
        if widget.ok_or(Reject::MissingTarget)? != self.widget()
            || item.ok_or(Reject::MissingTarget)? != self.item.to_string()
        {
            return Err(Reject::WrongTarget);
        }
        let Some(action) = action else {
            return match view.unwrap_or("all").to_ascii_lowercase().as_str() {
                "today" => Ok(Action::Open { today: true }),
                "all" => Ok(Action::Open { today: false }),
                _ => Err(Reject::Malformed),
            };
        };
        if view.is_some() {
            return Err(Reject::Malformed);
        }
        match action.to_ascii_lowercase().as_str() {
            "complete" => Ok(Action::Complete),
            "snooze10" => Ok(Action::Snooze(Delay::Ten)),
            "snooze" => {
                let selected = selection
                    .filter(|s| s.len() <= 32)
                    .ok_or(Reject::UnsupportedSnooze)?;
                let delay = match selected.trim().to_ascii_lowercase().as_str() {
                    "10m" => Delay::Ten,
                    "30m" => Delay::Thirty,
                    "1h" => Delay::Hour,
                    "tomorrow" => Delay::Tomorrow,
                    _ => return Err(Reject::UnsupportedSnooze),
                };
                Ok(Action::Snooze(delay))
            }
            _ => Err(Reject::UnsupportedAction),
        }
    }

    pub(super) fn open_arguments(self, today: bool) -> String {
        let view = if today { "today" } else { "all" };
        format!(
            "source=todoReminder&amp;widgetId={}&amp;itemId={}&amp;view={view}",
            self.widget(),
            self.item
        )
    }

    pub fn xml(self, title: &str, today: bool) -> String {
        let args = format!(
            "source=todoReminder&amp;widgetId={}&amp;itemId={}",
            self.widget(),
            self.item
        );
        let view = if today { "today" } else { "all" };
        let title = escape_title(title);
        format!(
            r#"<toast scenario="reminder" activationType="foreground" launch="{args}&amp;view={view}">
<visual><binding template="ToastGeneric"><text>Glide Rust · Задачи</text><text>{title}</text></binding></visual>
<actions>
<input id="{INPUT}" type="selection" title="Отложить" defaultInput="10m">
<selection id="10m" content="На 10 минут"/>
<selection id="30m" content="На 30 минут"/>
<selection id="1h" content="На час"/>
<selection id="tomorrow" content="До завтра, 09:00"/>
</input>
<action content="Отметить выполненной" activationType="foreground" arguments="{args}&amp;action=complete"/>
<action content="Отложить" activationType="foreground" hint-inputId="{INPUT}" arguments="{args}&amp;action=snooze"/>
</actions>
<audio silent="true"/>
</toast>"#
        )
    }
}

pub(super) fn escape_title(input: &str) -> String {
    let mut result = String::new();
    for c in input
        .chars()
        .take_while(|c| {
            !matches!(
                c,
                '\n' | '\r' | '\u{b}' | '\u{c}' | '\u{85}' | '\u{2028}' | '\u{2029}'
            )
        })
        .take(140)
    {
        match c {
            '&' => result.push_str("&amp;"),
            '<' => result.push_str("&lt;"),
            '>' => result.push_str("&gt;"),
            '"' => result.push_str("&quot;"),
            '\'' => result.push_str("&apos;"),
            '\u{fffe}' | '\u{ffff}' | '\u{202a}'..='\u{202e}' | '\u{2066}'..='\u{2069}' => {}
            c if !c.is_control() => result.push(c),
            _ => {}
        }
    }
    if result.trim().is_empty() {
        return "Пора выполнить задачу".into();
    }
    result
}

/// No persistence: the native channel stays off until a local UI gesture.
/// The same reminder must not reappear after dismissal, failure or consumption.
#[derive(Default)]
pub struct Gate {
    allowed: bool,
    offered: Option<Target>,
    pending: bool,
}
impl Gate {
    pub fn allowed(&self) -> bool {
        self.allowed
    }
    pub fn consent(&mut self, allow: bool) {
        self.allowed = allow;
        if !allow {
            self.offered = None;
            self.pending = false;
        }
    }
    pub fn offer(&mut self, now: Option<Target>) -> bool {
        if !self.allowed() || now == self.offered {
            return false;
        }
        self.offered = now;
        self.pending = now.is_some();
        self.pending
    }
    pub fn consume(&mut self, target: Target) -> bool {
        self.allowed() && self.offered == Some(target) && std::mem::take(&mut self.pending)
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    fn target() -> Target {
        Target::new(Some(15), 42).unwrap()
    }
    const BASE: &str = "source=todoReminder&widgetId=15&itemId=42";
    #[test]
    fn body_opens_exact_target_and_carries_view_without_mutation() {
        assert_eq!(
            target().route(BASE, None),
            Ok(Action::Open { today: false })
        );
        assert_eq!(
            target().route("SOURCE=ToDoReminder;widgetid=15;itemID=42;view=TODAY", None),
            Ok(Action::Open { today: true })
        );
        assert_eq!(
            target().route(&format!("{BASE}&view=all"), Some("30m")),
            Ok(Action::Open { today: false })
        );
        let primary = Target::new(None, 42).unwrap();
        assert_eq!(
            primary.route("source=todoReminder&widgetId=main&itemId=42", None),
            Ok(Action::Open { today: false })
        );
        assert!(Target::new(Some(0), 42).is_none());
        assert!(Target::new(None, 0).is_none());
    }
    #[test]
    fn complete_and_snooze_accept_only_the_original_presets() {
        assert_eq!(
            target().route(&format!("{BASE}&action=Complete"), Some("10m")),
            Ok(Action::Complete)
        );
        assert_eq!(
            target().route(&format!("{BASE}&action=snooze10"), None),
            Ok(Action::Snooze(Delay::Ten))
        );
        for (input, selection) in [
            ("10m", Delay::Ten),
            ("30m", Delay::Thirty),
            (" 1H ", Delay::Hour),
            ("TOMORROW", Delay::Tomorrow),
        ] {
            assert_eq!(
                target().route(&format!("{BASE}&action=snooze"), Some(input)),
                Ok(Action::Snooze(selection))
            );
        }
        for input in [
            None,
            Some(""),
            Some("5m"),
            Some("15m"),
            Some("tomorrow+1"),
            Some("1440"),
            Some("next-week"),
        ] {
            assert_eq!(
                target().route(&format!("{BASE}&action=snooze"), input),
                Err(Reject::UnsupportedSnooze)
            );
        }
    }
    #[test]
    fn no_missing_ambiguous_stale_or_foreign_targets() {
        for raw in [
            "source=timer&widgetId=15&itemId=42&action=complete",
            "source=todoReminder&widgetId=15&action=complete",
            "source=todoReminder&itemId=42&action=snooze10",
            "source=todoReminder&widgetId=15&itemId=0",
            "source=todoReminder&widgetId=15&itemId=43",
            "source=todoReminder&widgetId=main&itemId=42&action=complete",
            "source=todoReminder&widgetId=14&itemId=42&action=complete",
            "source=todoReminder&widgetId=15&itemId=42&itemID=42",
            "source=todoReminder&widgetId=15&itemId=42&action=snooze&Action=complete",
            "source=todoReminder&widgetId=15&itemId=42&action=delete",
            "source=todoReminder&widgetId=15&itemId=42&action=complete&path=d:/data",
            "source=todoReminder&widgetId=15&itemId=42&action=complete\0",
            "source=todoReminder&widgetId=15&itemId=42&action=complete%26id=1",
            "source=todoReminder&widgetId=15&itemId=42&action=",
        ] {
            assert!(target().route(raw, Some("10m")).is_err(), "{raw}");
        }
        assert!(target().route(&"q".repeat(513), None).is_err());
    }
    #[test]
    fn xml_contains_only_escaped_capped_text_and_local_action_arguments() {
        let text = "а <tag> & '\" \0 \u{202e}</text><action />\nЛичная заметка";
        let xml = target().xml(text, true);
        assert!(xml.contains("а &lt;tag&gt; &amp;"));
        for forbidden in [
            "Личная заметка",
            "<tag>",
            "\0",
            "\u{202e}",
            "protocol",
            "background",
            "http:",
            "file:",
        ] {
            assert!(!xml.contains(forbidden), "{xml}");
        }
        assert_eq!(xml.matches("<action ").count(), 2);
        assert_eq!(xml.matches("<selection ").count(), 4);
        assert!(xml.contains("id=\"todoSnooze\""));
        assert!(xml.contains("defaultInput=\"10m\""));
        assert_eq!(
            xml.matches("source=todoReminder&amp;widgetId=15&amp;itemId=42")
                .count(),
            3
        );
        for key in ["view=today", "action=complete", "action=snooze"] {
            assert!(xml.contains(key));
        }
        assert!(target().xml(&"Я".repeat(20_000), false).len() < 2500);
    }
    #[test]
    fn no_second_line_or_hidden_text_after_unicode_line_separators() {
        for separator in [
            '\n', '\r', '\u{b}', '\u{c}', '\u{85}', '\u{2028}', '\u{2029}',
        ] {
            let xml = target().xml(&format!("Первая{separator}Скрыто"), false);
            assert!(
                !xml.contains("Скрыто"),
                "separator U+{:04X}",
                separator as u32
            );
        }
    }
    #[test]
    fn windows_arguments_round_trip_for_primary_and_detached_journals() {
        for owner in [None, Some(12), Some(u64::MAX)] {
            let t = Target::new(owner, u64::MAX).unwrap();
            let xml = t.xml("Подготовить отчёт", false);
            let mut actions = vec![];
            for key in ["launch=\"", "arguments=\""] {
                for piece in xml.split(key).skip(1) {
                    let encoded = piece.split('"').next().unwrap();
                    actions.push(t.route(&encoded.replace("&amp;", "&"), Some("1h")).unwrap());
                }
            }
            assert_eq!(
                actions,
                [
                    Action::Open { today: false },
                    Action::Complete,
                    Action::Snooze(Delay::Hour)
                ]
            );
        }
    }
    #[test]
    fn consent_is_ephemeral_and_each_alert_may_be_delivered_and_used_once() {
        let mut gate = Gate::default();
        let t = target();
        assert!(!gate.offer(Some(t)));
        assert!(!gate.consume(t));
        gate.consent(true);
        assert!(!gate.offer(None));
        assert!(gate.offer(Some(t)));
        assert!(!gate.offer(Some(t)));
        assert!(!gate.consume(Target::new(None, t.item).unwrap()));
        assert!(gate.consume(t));
        assert!(!gate.consume(t));
        assert!(!gate.offer(Some(t)));
        let replacement = Target::new(t.owner, 43).unwrap();
        assert!(gate.offer(Some(replacement)));
        assert!(!gate.consume(t));
        gate.consent(false);
        assert!(!gate.consume(replacement));
        assert!(!gate.offer(Some(replacement)));
        gate.consent(true);
        assert!(gate.offer(Some(replacement)));
        assert!(!gate.offer(None));
        assert!(!gate.consume(replacement));
    }
}
