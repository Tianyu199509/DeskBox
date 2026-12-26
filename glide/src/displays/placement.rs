//! Panel placement adapted from DeskBox 1.6.5 (Tianyu Zhu, GPL-3.0-only).
//! Coordinates here use the same logical work areas as the rest of Glide Rust.
use super::{Displays, Place};
use crate::model::{Layout, Panel};
use serde::{Deserialize, Serialize};
use std::collections::BTreeMap;

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub(crate) enum Binding {
    FollowPrimary,
    Pinned(u64),
    #[default]
    #[serde(other)]
    Free,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
pub(super) struct Screen {
    pub(super) id: Option<u64>,
    alias: String,
    pub(super) area: Place,
    primary: bool,
}

pub(super) fn usable_identity(path: &str) -> bool {
    let path = path.trim().to_ascii_lowercase();
    !matches!(
        path.as_str(),
        "" | "windisc" | "unknown-display" | "default_monitor"
    ) && !path.starts_with(r"\\.\display")
        && !path.contains("#default_monitor#")
}

impl Screen {
    pub(super) fn new(identity: &str, alias: String, area: Place, primary: bool) -> Self {
        // A Windows DISPLAYn alias is a label, never a physical binding. Hash
        // only the PnP path, independent of DPI, resolution, role and origin.
        let id = usable_identity(identity).then(|| {
            // FNV-1a has a fixed representation across Rust versions. Do not
            // persist the raw device interface path in exported layouts.
            identity
                .trim()
                .bytes()
                .fold(0xcbf29ce484222325u64, |hash, byte| {
                    (hash ^ u64::from(byte.to_ascii_lowercase())).wrapping_mul(0x100000001b3)
                })
        });
        Self {
            id,
            alias,
            area,
            primary,
        }
    }

    fn direction(&self, primary: &Screen) -> i8 {
        let [x, y, w, h] = self.area;
        let [px, py, pw, ph] = primary.area;
        let dx = x - px + (w - pw) / 2.;
        let dy = y - py + (h - ph) / 2.;
        if dx.abs() >= dy.abs() {
            if dx < 0. { -1 } else { 1 }
        } else if dy < 0. {
            -2
        } else {
            2
        }
    }

    fn resolve<'a>(&self, screens: &'a [Screen]) -> &'a Screen {
        let existing = match self.id {
            Some(id) => unique(screens, id),
            // Legacy and transient displays have no usable hardware identity.
            None => screens
                .iter()
                .find(|s| !self.alias.is_empty() && s.alias.eq_ignore_ascii_case(&self.alias))
                .or_else(|| screens.iter().find(|s| s.area == self.area)),
        };
        if let Some(found) = existing {
            return found;
        }
        let main = primary(screens);
        if self.primary {
            return main;
        }
        // A renumbered alias only breaks ties after direction and size.
        let direction = self.direction(main);
        screens
            .iter()
            .filter(|s| !s.primary)
            .min_by_key(|s| {
                let distance = (s.area[2] - self.area[2]).abs() + (s.area[3] - self.area[3]).abs();
                (
                    s.direction(main) != direction,
                    distance.to_bits(),
                    !s.alias.eq_ignore_ascii_case(&self.alias),
                )
            })
            .unwrap_or(main)
    }
}

fn unique(screens: &[Screen], id: u64) -> Option<&Screen> {
    let mut matches = screens.iter().filter(|s| s.id == Some(id));
    let found = matches.next()?;
    matches.next().is_none().then_some(found)
}

// Callers only accept nonempty, confirmed monitor sets.
fn primary(screens: &[Screen]) -> &Screen {
    screens.iter().find(|s| s.primary).unwrap_or(&screens[0])
}

fn actual([x, y, w, h]: Place, screens: &[Screen]) -> &Screen {
    let mut best = primary(screens);
    let mut largest = 0.;
    for screen in screens {
        let [sx, sy, sw, sh] = screen.area;
        let overlap =
            ((x + w).min(sx + sw) - x.max(sx)).max(0.) * ((y + h).min(sy + sh) - y.max(sy)).max(0.);
        if overlap > largest {
            best = screen;
            largest = overlap;
        }
    }
    best
}

fn fit([x, y, w, h]: Place, [sx, sy, sw, sh]: Place) -> Place {
    let w = w.clamp(220., sw.max(220.));
    let h = h.clamp(130., sh.max(130.));
    [
        x.clamp(sx, (sx + sw - w).max(sx)),
        y.clamp(sy, (sy + sh - h).max(sy)),
        w,
        h,
    ]
}

pub(super) fn visible(place: Place, screens: &[Screen]) -> Place {
    if screens.is_empty() {
        place
    } else {
        fit(place, actual(place, screens).area)
    }
}

fn move_to(mut place: Place, from: &Screen, to: &Screen) -> Place {
    // Keep the margin to the nearer edge, including at negative origins.
    for axis in 0..2 {
        let start = place[axis] - from.area[axis];
        let end = from.area[axis + 2] - start - place[axis + 2];
        place[axis] = to.area[axis]
            + if start <= end {
                start
            } else {
                to.area[axis + 2] - place[axis + 2] - end
            };
    }
    fit(place, to.area)
}

impl Binding {
    fn target(self, screens: &[Screen]) -> Option<&Screen> {
        match self {
            Self::Free => None,
            Self::FollowPrimary => Some(primary(screens)),
            Self::Pinned(id) => unique(screens, id),
        }
    }
}

#[derive(Clone, Serialize, Deserialize)]
struct Anchor {
    screen: Screen,
    place: Place,
}

/// The temporary screen can continue to be available across profile changes.
/// Keep its position separate so it cannot replace the original home anchor.
#[derive(Clone, Serialize, Deserialize)]
pub(super) struct Placement {
    binding: Binding,
    home: Anchor,
    #[serde(skip_serializing_if = "Option::is_none")]
    fallback: Option<Anchor>,
}

impl Placement {
    pub(super) fn valid(&self) -> bool {
        std::iter::once(&self.home)
            .chain(&self.fallback)
            .all(|a| super::valid_rect(&a.place) && super::valid_rect(&a.screen.area))
    }

    pub(super) fn restore(&self, exact: Option<Place>, screens: &[Screen]) -> Place {
        let target = self.binding.target(screens);
        if let Some(place) = exact {
            let saved = actual(place, screens);
            if target.is_none_or(|t| std::ptr::eq(t, saved)) {
                return fit(place, saved.area);
            }
        }
        let anchor = if target.is_none() {
            self.fallback.as_ref().unwrap_or(&self.home)
        } else {
            &self.home
        };
        let screen = target.unwrap_or_else(|| anchor.screen.resolve(screens));
        move_to(anchor.place, &anchor.screen, screen)
    }
}

pub(super) type Placements = BTreeMap<u64, Placement>;

pub(super) fn capture(panels: &mut Placements, layout: &Layout, screens: &[Screen]) {
    for p in &layout.panels {
        let place = [p.x, p.y, p.w, p.h];
        let screen = actual(place, screens);
        let entry = Anchor {
            screen: screen.clone(),
            place,
        };
        if let Some(state) = panels.get_mut(&p.id) {
            match state.binding.target(screens) {
                None if matches!(state.binding, Binding::Pinned(_)) => {
                    state.fallback = Some(entry);
                }
                // A frame from the old viewport can arrive after a menu choice.
                Some(target) if !std::ptr::eq(target, screen) => {}
                _ => {
                    state.home = entry;
                    state.fallback = None;
                }
            }
        } else {
            panels.insert(
                p.id,
                Placement {
                    binding: Binding::Free,
                    home: entry,
                    fallback: None,
                },
            );
        }
    }
}

impl Displays {
    pub(crate) fn panel_choices(&self, id: u64) -> Vec<(Binding, String, bool)> {
        let selected = self.panels.get(&id).map_or(Binding::Free, |p| p.binding);
        let mut choices = vec![
            (
                Binding::Free,
                "Без привязки".into(),
                selected == Binding::Free,
            ),
            (
                Binding::FollowPrimary,
                "Следовать за главным".into(),
                selected == Binding::FollowPrimary,
            ),
        ];
        for (index, screen) in self.screens.iter().enumerate() {
            let Some(id) = screen.id.filter(|id| unique(&self.screens, *id).is_some()) else {
                continue;
            };
            let number = screen
                .alias
                .strip_prefix(r"\\.\DISPLAY")
                .and_then(|n| n.parse::<usize>().ok())
                .unwrap_or(index + 1);
            let role = if screen.primary {
                " (главный)"
            } else {
                ""
            };
            let binding = Binding::Pinned(id);
            choices.push((
                binding,
                format!("Дисплей {number}{role}"),
                selected == binding,
            ));
        }
        if !choices.iter().any(|(_, _, active)| *active) {
            choices.push((selected, "Выбранный дисплей недоступен".into(), true));
        }
        choices
    }

    pub(crate) fn bind_panel(&mut self, panel: &mut Panel, binding: Binding) -> bool {
        if self.screens.is_empty() || self.pending.is_some() {
            return false;
        }
        let before = [panel.x, panel.y, panel.w, panel.h];
        let source = actual(before, &self.screens);
        let target = match binding {
            Binding::Free => source,
            _ => {
                let Some(target) = binding.target(&self.screens) else {
                    return false;
                };
                target
            }
        };
        let place = if binding == Binding::Free {
            before
        } else {
            move_to(before, source, target)
        };
        let old = self.panels.insert(
            panel.id,
            Placement {
                binding,
                home: Anchor {
                    screen: target.clone(),
                    place,
                },
                fallback: None,
            },
        );
        [panel.x, panel.y, panel.w, panel.h] = place;
        self.previous.insert(panel.id.to_string(), place);
        old.map_or(Binding::Free, |p| p.binding) != binding || place != before
    }

    pub(super) fn enforce(&self, panel: &mut Panel, screens: &[Screen]) {
        let Some(target) = self
            .panels
            .get(&panel.id)
            .and_then(|p| p.binding.target(screens))
        else {
            return;
        };
        let place = [panel.x, panel.y, panel.w, panel.h];
        let source = actual(place, screens);
        if !std::ptr::eq(source, target) {
            [panel.x, panel.y, panel.w, panel.h] = move_to(place, source, target);
        }
    }
}
