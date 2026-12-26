//! Mixed widget groups. Keep the original pin geometry so detaching is lossless.
use crate::{
    model::Layout,
    widgets::{Key, Pin, Tool},
    workspace::Desk,
};
use eframe::egui::{self, ScrollArea, Ui};
use serde::{Deserialize, Serialize};
use std::collections::HashSet;
#[derive(Default, Serialize, Deserialize)]
#[serde(transparent)]
pub struct Groups(Vec<Group>);
#[derive(Serialize, Deserialize)]
struct Group {
    host: Key,
    tabs: Vec<Tool>,
    current: Option<Tool>,
}
impl Groups {
    pub fn normalize(&mut self, l: &Layout, pins: &[Pin]) {
        let mut used = HashSet::new();
        self.0.retain_mut(|g| {
            let exists = match g.host {
                Key::Panel(id) => l.panels.iter().any(|p| p.id == id),
                Key::Tool(t) => pins.iter().any(|p| p.tool == t),
                _ => false,
            };
            if !exists || !used.insert(g.host) {
                return false;
            }
            g.tabs
                .retain(|&t| pins.iter().any(|p| p.tool == t) && used.insert(Key::Tool(t)));
            if g.current.is_some_and(|t| !g.tabs.contains(&t)) {
                g.current = None;
            }
            !g.tabs.is_empty()
        });
    }
    pub fn nested(&self, tool: Tool) -> bool {
        self.0.iter().any(|g| g.tabs.contains(&tool))
    }
    pub fn hosts(&self, k: Key) -> bool {
        self.0.iter().any(|g| g.host == k)
    }
    pub(crate) fn move_to(&mut self, t: Tool, to: Option<Key>) {
        if self.hosts(Key::Tool(t)) || to == Some(Key::Tool(t)) {
            return;
        }
        for g in &mut self.0 {
            g.tabs.retain(|&x| x != t);
            if g.current == Some(t) {
                g.current = None;
            }
        }
        self.0.retain(|g| !g.tabs.is_empty());
        if let Some(host) = to {
            if let Some(g) = self.0.iter_mut().find(|g| g.host == host) {
                g.tabs.push(t);
                g.current = Some(t);
            } else {
                self.0.push(Group {
                    host,
                    tabs: vec![t],
                    current: Some(t),
                });
            }
        }
    }
    pub fn tabs(&mut self, ui: &mut Ui, host: Key) -> Option<Tool> {
        let group = self.0.iter_mut().find(|g| g.host == host)?;
        let first = if let Key::Tool(t) = host {
            t.name()
        } else {
            "Файлы"
        };
        let res = ScrollArea::horizontal()
            .id_salt(("members", host))
            .scroll_bar_visibility(egui::scroll_area::ScrollBarVisibility::AlwaysHidden)
            .show(ui, |ui| {
                ui.horizontal(|ui| {
                    ui.selectable_value(&mut group.current, None, first);
                    for &t in &group.tabs {
                        let r = ui.selectable_value(&mut group.current, Some(t), t.name());
                        if r.clicked() {
                            r.scroll_to_me(None);
                        }
                    }
                })
            });
        let step = ui.input(|i| {
            if i.modifiers.ctrl
                && (i.key_pressed(egui::Key::PageDown)
                    || (matches!(host, Key::Tool(_)) && i.key_pressed(egui::Key::Tab)))
            {
                if i.modifiers.shift { -1 } else { 1 }
            } else if i.modifiers.ctrl && i.key_pressed(egui::Key::PageUp) {
                -1
            } else if i
                .pointer
                .hover_pos()
                .is_some_and(|p| res.inner_rect.contains(p))
            {
                i.raw
                    .events
                    .iter()
                    .find_map(|e| match e {
                        egui::Event::MouseWheel { delta, .. } if delta.y != 0. => {
                            Some((-delta.y).signum() as i32)
                        }
                        _ => None,
                    })
                    .unwrap_or(0)
            } else {
                0
            }
        });
        if step != 0 {
            let ix = group
                .tabs
                .iter()
                .position(|&t| Some(t) == group.current)
                .map_or(0, |i| i + 1) as i32;
            let ind = (ix + step).rem_euclid(group.tabs.len() as i32 + 1) as usize;
            group.current = ind.checked_sub(1).and_then(|i| group.tabs.get(i).copied());
        }
        group.current
    }
}
impl Desk {
    pub fn group_menu(&mut self, ui: &mut Ui, t: Tool) {
        if self.groups.hosts(Key::Tool(t)) {
            return;
        }
        let mut next = None;
        ui.menu_button("В группу", |ui| {
            if self.groups.nested(t) && ui.button("В отдельное окно").clicked() {
                next = Some(None);
                ui.close();
            }
            for p in &self.layout.panels {
                if ui.button(&p.tabs[0].name).clicked() {
                    next = Some(Some(Key::Panel(p.id)));
                    ui.close();
                }
            }
            for p in &self.pins {
                if p.tool != t && !self.groups.nested(p.tool) && ui.button(p.tool.name()).clicked()
                {
                    next = Some(Some(Key::Tool(p.tool)));
                    ui.close();
                }
            }
            ui.weak("Смена виджета по Ctrl + Page Up / Page Down");
        });
        if let Some(target) = next {
            if !self.pins.iter().any(|p| p.tool == t) {
                self.pins.push(Pin::new(t, self.pins.len()));
            }
            self.groups.move_to(t, target);
            self.visible = true;
            for p in &mut self.layout.panels {
                if target == Some(Key::Panel(p.id)) {
                    p.visible = true;
                    p.collapsed = false;
                    p.w = p.w.max(410.);
                    p.h = p.h.max(350.);
                }
            }
            for p in &mut self.pins {
                if target == Some(Key::Tool(p.tool)) || p.tool == t {
                    p.collapsed = false;
                }
            }
        }
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn group_and_detach() {
        let ctx = egui::Context::default();
        let mut d = Desk::new(&ctx, Layout::default(), "layout.json".into());
        d.visible = true;
        d.pins = vec![Pin::new(Tool::Notes, 0), Pin::new(Tool::Glance, 1)];
        d.groups.move_to(Tool::Glance, Some(Key::Tool(Tool::Notes)));
        assert_eq!(d.windows().len(), 1);
        d.persist_extras();
        let mut d = Desk::new(&ctx, d.layout, "layout.json".into());
        assert_eq!(d.windows().len(), 1);
        d.groups.move_to(Tool::Glance, None);
        assert_eq!(d.windows().len(), 2);
        d.options.unified = true;
        for p in &mut d.pins {
            p.collapsed = true;
        }
        assert_eq!(d.windows()[0].2, Key::Bar);
        d.quick = Some(false);
        d.visible = false;
        assert_eq!(d.windows()[0].2, Key::Quick(false));
    }
}

#[derive(Default)]
pub struct DropGroup {
    pub source: Option<Key>,
    pub target: Option<Key>,
}
impl Desk {
    fn allowed_join(&self, from: Key, to: Key) -> bool {
        if from == to || self.groups.hosts(from) {
            return false;
        }
        let available = |id: u64| {
            self.layout
                .panels
                .iter()
                .any(|p| p.id == id && p.visible && !p.locked && !p.collapsed)
        };
        let standalone = |t: Tool| {
            self.pins.iter().any(|p| p.tool == t && !p.collapsed) && !self.groups.nested(t)
        };
        match (from, to) {
            (Key::Tool(a), Key::Panel(b)) => standalone(a) && available(b),
            (Key::Tool(a), Key::Tool(b)) => standalone(a) && standalone(b),
            (Key::Panel(a), Key::Panel(b)) => available(a) && available(b),
            _ => false,
        }
    }
    fn join_windows(&mut self, from: Key, to: Key) {
        if !self.allowed_join(from, to) {
            return;
        }
        match (from, to) {
            (Key::Tool(t), _) => self.groups.move_to(t, Some(to)),
            (Key::Panel(a), Key::Panel(b)) => {
                let Some(i) = self.layout.panels.iter().position(|p| p.id == a) else {
                    return;
                };
                let source = self.layout.panels.remove(i);
                let dest = self.layout.panels.iter_mut().find(|p| p.id == b).unwrap();
                dest.active = dest.tabs.len() + source.active;
                dest.tabs.extend(source.tabs);
                if self.page == crate::workspace::Page::Group(a) {
                    self.page = crate::workspace::Page::Group(b);
                }
                if let Some(g) = self.groups.0.iter_mut().find(|g| g.host == to) {
                    g.current = None;
                }
            }
            _ => {}
        }
    }
    pub fn track_join(&mut self, ui: &mut Ui, key: Key) {
        use egui::*;
        let Some(source) = self.drop_group.source else {
            return;
        };
        let ctx = ui.ctx();
        if ctx.input(|i| i.key_pressed(egui::Key::Escape)) {
            self.drop_group = Default::default();
            ctx.request_repaint_of(source.id());
            return;
        }
        if key == source {
            let (pos, down) = ctx.input(|i| {
                let point = i
                    .pointer
                    .interact_pos()
                    .zip(i.viewport().inner_rect)
                    .map(|(pos, rect)| pos + rect.min.to_vec2());
                (point, i.pointer.primary_down())
            });
            let mut next = None;
            if let Some(pos) = pos {
                let keys = self
                    .layout
                    .panels
                    .iter()
                    .map(|p| super::widgets::Key::Panel(p.id))
                    .chain(self.pins.iter().map(|p| super::widgets::Key::Tool(p.tool)));
                for k in keys {
                    if self.allowed_join(source, k)
                        && ctx.input(|i| {
                            i.raw
                                .viewports
                                .get(&k.id())
                                .and_then(|v| v.inner_rect)
                                .is_some_and(|r| r.contains(pos))
                        })
                    {
                        next = Some(k);
                        break;
                    }
                }
            }
            if self.drop_group.target != next {
                for k in [self.drop_group.target, next].into_iter().flatten() {
                    ctx.request_repaint_of(k.id());
                }
                self.drop_group.target = next;
            }
            if !down {
                if let Some(t) = next {
                    self.join_windows(source, t);
                    ctx.request_repaint_of(t.id());
                }
                self.drop_group = Default::default();
                ctx.request_repaint_of(ViewportId::ROOT);
                return;
            }
            ctx.request_repaint_after(std::time::Duration::from_millis(16));
        }
        let target = self.drop_group.target == Some(key);
        if target || source == key {
            let p = ctx.layer_painter(LayerId::new(Order::Tooltip, Id::unique("join-preview")));
            let rect = ctx.content_rect().shrink(4.);
            let c = crate::style::accent(ui);
            p.rect_stroke(rect, 14, Stroke::new(3., c), StrokeKind::Inside);
            let text = if target {
                "Отпустите, чтобы объединить"
            } else {
                "Перенесите на другую панель  ·  Esc"
            };
            let label = Rect::from_center_size(rect.center(), vec2(rect.width().min(300.), 40.));
            p.rect_filled(label, 12, c);
            p.text(
                label.center(),
                Align2::CENTER_CENTER,
                text,
                crate::style::bold(14.),
                crate::style::on_accent(ui),
            );
        }
    }
}
#[test]
fn drag_group_preserves_tabs_and_lock() {
    use crate::{
        model::{Panel, Tab},
        workspace::Page,
    };
    let mut a = Panel::new(Tab::new("first".into()));
    let b = Panel::new(Tab::new("second".into()));
    let (ka, kb) = (Key::Panel(a.id), Key::Panel(b.id));
    let id = b.id;
    let name = a.tabs[0].name.clone();
    a.locked = true;
    let mut d = Desk::new(
        &egui::Context::default(),
        Layout {
            panels: vec![a, b],
            ..Default::default()
        },
        "layout.json".into(),
    );
    d.join_windows(ka, kb);
    assert_eq!(d.layout.panels.len(), 2);
    d.layout.panels[0].locked = false;
    d.join_windows(ka, kb);
    assert_eq!(d.layout.panels.len(), 1);
    assert!(d.page == Page::Group(id));
    assert_eq!(d.layout.panels[0].tabs[1].name, name);
    d.pins.push(Pin::new(Tool::Weather, 0));
    d.join_windows(Key::Tool(Tool::Weather), kb);
    assert!(d.groups.nested(Tool::Weather));
}
