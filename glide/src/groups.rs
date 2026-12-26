//! Ordered mixed tabs. Folder contents and widget state stay with their original owners.
use crate::{
    instances::Instance,
    model::{Layout, Panel},
    widgets::{Key, Pin, Tool},
    workspace::Desk,
};
use eframe::egui::{self, ScrollArea, Ui};
use serde::{Deserialize, Serialize};
use std::collections::HashSet;
#[derive(Default, Serialize)]
#[serde(transparent)]
pub struct Groups(Vec<Group>);
#[derive(Serialize, Deserialize, Debug)]
struct Group {
    host: Key,
    order: Vec<Key>,
    current: Option<Key>,
}
#[derive(Clone, Copy)]
struct DragTab(Key, Key);

fn children(host: Key, panel: Option<&Panel>) -> Vec<Key> {
    if let Some(p) = panel {
        p.tabs.iter().map(|t| Key::Folder(t.id)).collect()
    } else {
        vec![host]
    }
}
impl Group {
    fn reorder(&mut self, from: Key, to: Key) {
        if let (Some(i), Some(j)) = (
            self.order.iter().position(|k| *k == from),
            self.order.iter().position(|k| *k == to),
        ) && i != j
        {
            let k = self.order.remove(i);
            self.order.insert(j, k);
        }
    }
    fn select(&mut self, key: Key, panel: Option<&mut Panel>) {
        if let Key::Folder(id) = key {
            if let Some(p) = panel
                && let Some(i) = p.tabs.iter().position(|t| t.id == id)
            {
                p.active = i;
            }
            self.current = None;
        } else if key == self.host {
            self.current = None;
        } else if self.order.contains(&key) {
            self.current = Some(key);
        }
    }
    fn active(&self, panel: Option<&Panel>) -> Key {
        self.current
            .or_else(|| {
                panel
                    .and_then(|p| p.tabs.get(p.active))
                    .map(|t| Key::Folder(t.id))
            })
            .unwrap_or(self.host)
    }
    fn reconcile(&mut self, panel: Option<&Panel>) {
        let owner = children(self.host, panel);
        let mut have = HashSet::new();
        self.order.retain(|&k| {
            have.insert(k)
                && (owner.contains(&k)
                    || (matches!(k, Key::Tool(_) | Key::Instance(_)) && k != self.host))
        });
        for key in owner.into_iter().rev() {
            if !have.contains(&key) {
                self.order.insert(0, key);
            }
        }
        if self.current.is_some_and(|k| {
            !self.order.contains(&k) || k == self.host || matches!(k, Key::Folder(_))
        }) {
            self.current = None;
        }
    }
    fn mixed(&self) -> bool {
        self.order
            .iter()
            .any(|&k| k != self.host && matches!(k, Key::Tool(_) | Key::Instance(_)))
    }
}
impl Groups {
    pub fn read(value: &serde_json::Value) -> Self {
        Self(
            value
                .as_array()
                .into_iter()
                .flatten()
                .filter_map(|g| {
                    if g.get("order").is_some() {
                        return serde_json::from_value(g.clone()).ok();
                    }
                    // 0.3 saved only secondary tools and used null to select the owner.
                    let host = serde_json::from_value(g["host"].clone()).ok()?;
                    let order = g["tabs"]
                        .as_array()?
                        .iter()
                        .filter_map(|t| serde_json::from_value(t.clone()).ok().map(Key::Tool))
                        .collect();
                    let current = serde_json::from_value(g["current"].clone())
                        .ok()
                        .map(Key::Tool);
                    Some(Group {
                        host,
                        order,
                        current,
                    })
                })
                .collect(),
        )
    }
    pub fn normalize(&mut self, l: &Layout, pins: &[Pin], copies: &[Instance]) {
        if self.0.is_empty() {
            return;
        }
        let valid = |key| match key {
            Key::Panel(id) => l.panels.iter().any(|p| p.id == id),
            Key::Tool(t) => pins.iter().any(|p| p.tool == t),
            Key::Instance(id) => copies.iter().any(|r| r.id == id && r.shown),
            _ => false,
        };
        let mut used = HashSet::new();
        self.0.retain_mut(|g| {
            if !valid(g.host) || used.contains(&g.host) {
                return false;
            }
            let panel = l.panels.iter().find(|p| Key::Panel(p.id) == g.host);
            g.order
                .retain(|&k| matches!(k, Key::Folder(_)) || (valid(k) && !used.contains(&k)));
            g.reconcile(panel);
            if !g.mixed() {
                return false;
            }
            used.insert(g.host);
            used.extend(g.order.iter().copied());
            true
        });
    }
    pub fn contains(&self, k: Key) -> bool {
        self.0.iter().any(|g| g.host != k && g.order.contains(&k))
    }
    pub fn nested(&self, t: Tool) -> bool {
        self.contains(Key::Tool(t))
    }
    pub fn hosts(&self, k: Key) -> bool {
        self.0.iter().any(|g| g.host == k)
    }
    pub(crate) fn selected_member(&self, host: Key) -> Key {
        self.0
            .iter()
            .find(|g| g.host == host)
            .and_then(|g| g.current)
            .unwrap_or(host)
    }
    pub fn focus(&mut self, k: Key) -> Key {
        if let Some(g) = self
            .0
            .iter_mut()
            .find(|g| g.host != k && g.order.contains(&k))
        {
            g.current = Some(k);
            return g.host;
        }
        k
    }
    fn take(&mut self, host: Key) -> Option<Group> {
        let i = self.0.iter().position(|g| g.host == host)?;
        Some(self.0.remove(i))
    }
    fn detach(&mut self, key: Key) {
        for g in &mut self.0 {
            if key == g.host {
                continue;
            }
            g.order.retain(|&k| k != key);
            if g.current == Some(key) {
                g.current = None;
            }
        }
        self.0.retain(Group::mixed);
    }
    fn move_to(&mut self, key: Key, to: Option<Key>) {
        if to == Some(key) || to.is_some_and(|k| self.contains(k)) {
            return;
        }
        self.detach(key);
        let Some(host) = to else { return };
        let source = self.take(key);
        let selected = source.as_ref().and_then(|g| g.current).unwrap_or(key);
        let incoming = source.map_or_else(|| vec![key], |g| g.order);
        self.append(host, incoming, Some(selected));
    }
    fn append(&mut self, host: Key, incoming: Vec<Key>, current: Option<Key>) {
        let mut g = self.take(host).unwrap_or_else(|| Group {
            host,
            order: if matches!(host, Key::Panel(_)) {
                vec![]
            } else {
                vec![host]
            },
            current: None,
        });
        g.order.extend(incoming);
        g.current = current;
        if g.mixed() {
            self.0.push(g);
        }
    }
    pub fn tabs(
        &mut self,
        ui: &mut Ui,
        host: Key,
        copies: &[Instance],
        panel: Option<&mut Panel>,
    ) -> Option<Key> {
        let group = self.0.iter_mut().find(|g| g.host == host)?;
        group.reconcile(panel.as_deref());
        let active = group.active(panel.as_deref());
        let mut choose = None;
        let mut relocate = None;
        let mut detach = None;
        let res = ScrollArea::horizontal()
            .id_salt(("members", host))
            .scroll_bar_visibility(egui::scroll_area::ScrollBarVisibility::AlwaysHidden)
            .show(ui, |ui| {
                ui.horizontal(|ui| {
                    for (index, &key) in group.order.iter().enumerate() {
                        let name = match key {
                            Key::Folder(id) => panel
                                .as_deref()
                                .and_then(|p| p.tabs.iter().find(|t| t.id == id))
                                .map(|t| t.name.as_str())
                                .unwrap_or("Папка"),
                            Key::Tool(t) => t.name(),
                            Key::Instance(id) => copies
                                .iter()
                                .find(|r| r.id == id)
                                .map(|r| r.label.as_str())
                                .unwrap_or("Окно"),
                            _ => continue,
                        };
                        let label =
                            crate::style::ellipsis(ui, name, egui::FontId::proportional(13.), 140.);
                        let r = ui
                            .add(
                                egui::Button::selectable(key == active, label)
                                    .sense(egui::Sense::click_and_drag()),
                            )
                            .on_hover_text(name);
                        r.dnd_set_drag_payload(DragTab(host, key));
                        if let Some(d) = r.dnd_release_payload::<DragTab>()
                            && d.0 == host
                        {
                            relocate = Some((d.1, key));
                        }
                        if r.clicked() {
                            choose = Some(key);
                        }
                        if key == active && !ui.clip_rect().contains(r.rect.center()) {
                            r.scroll_to_me(Some(egui::Align::Center));
                        }
                        r.context_menu(|ui| {
                            for (target, title) in [
                                (index.checked_sub(1), "Сдвинуть влево"),
                                (Some(index + 1), "Сдвинуть вправо"),
                            ] {
                                let other = target.and_then(|i| group.order.get(i));
                                if ui
                                    .add_enabled(other.is_some(), egui::Button::new(title))
                                    .clicked()
                                {
                                    relocate = other.map(|&k| (key, k));
                                    ui.close();
                                }
                            }
                            if key != host
                                && !matches!(key, Key::Folder(_))
                                && ui.button("В отдельное окно").clicked()
                            {
                                detach = Some(key);
                                ui.close();
                            }
                        });
                    }
                })
            });
        let step = ui.input(|i| {
            if i.modifiers.ctrl
                && (i.key_pressed(egui::Key::PageDown) || i.key_pressed(egui::Key::Tab))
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
        if step != 0
            && let Some(i) = group.order.iter().position(|&k| k == active)
        {
            choose =
                Some(group.order[(i as i32 + step).rem_euclid(group.order.len() as i32) as usize]);
        }
        if let Some((a, b)) = relocate {
            group.reorder(a, b);
        }
        if let Some(k) = choose {
            group.select(k, panel);
        }
        if detach.is_some() || relocate.is_some() || choose.is_some() {
            ui.ctx().request_repaint_of(egui::ViewportId::ROOT);
            ui.ctx().request_repaint();
        }
        let current = group.current;
        if let Some(k) = detach {
            self.detach(k);
        }
        current.filter(|c| Some(*c) != detach)
    }
}
impl Desk {
    pub fn member_ui(&mut self, ui: &mut Ui, key: Key) {
        ui.push_id(("group-content", key), |ui| match key {
            Key::Tool(t) => self.tool_ui(ui, t),
            Key::Instance(id) => {
                if let Some(r) = self.instances.iter_mut().find(|r| r.id == id) {
                    r.body_ui(ui);
                }
            }
            _ => {}
        });
    }
    pub fn group_menu(&mut self, ui: &mut Ui, t: Tool) {
        ui.menu_button("В группу", |ui| self.member_menu(ui, Key::Tool(t)));
    }
    pub fn member_menu(&mut self, ui: &mut Ui, key: Key) {
        let mut next = None;
        if self.groups.contains(key) && ui.button("В отдельное окно").clicked() {
            next = Some(None);
            ui.close();
        }
        for p in &self.layout.panels {
            if !p.locked && ui.button(&p.tabs[p.active].name).clicked() {
                next = Some(Some(Key::Panel(p.id)));
                ui.close();
            }
        }
        for (dest, title) in self
            .pins
            .iter()
            .map(|p| (Key::Tool(p.tool), p.tool.name()))
            .chain(
                self.instances
                    .iter()
                    .filter(|r| r.shown)
                    .map(|r| (Key::Instance(r.id), r.label.as_str())),
            )
        {
            if dest != key && !self.groups.contains(dest) && ui.button(title).clicked() {
                next = Some(Some(dest));
                ui.close();
            }
        }
        ui.weak("Переключение вкладок по Ctrl + Tab. Перетащите вкладку, чтобы изменить порядок.");
        if let Some(target) = next {
            if let Key::Tool(t) = key
                && !self.pins.iter().any(|p| p.tool == t)
            {
                self.pins.push(Pin::new(t, self.pins.len()));
            }
            self.groups.move_to(key, target);
            self.expose(key);
            if let Some(k) = target {
                self.expose(k);
            }
            ui.ctx().request_repaint_of(egui::ViewportId::ROOT);
        }
    }
    pub fn expose(&mut self, k: Key) {
        self.visible = true;
        match k {
            Key::Panel(id) => {
                if let Some(p) = self.layout.panels.iter_mut().find(|p| p.id == id) {
                    p.visible = true;
                    p.collapsed = false;
                    p.w = p.w.max(410.);
                    p.h = p.h.max(350.);
                }
            }
            Key::Tool(t) => {
                if let Some(p) = self.pins.iter_mut().find(|p| p.tool == t) {
                    p.collapsed = false;
                }
            }
            Key::Instance(id) => {
                if let Some(r) = self.instances.iter_mut().find(|r| r.id == id) {
                    r.shown = true;
                    r.pin.collapsed = false;
                }
            }
            _ => {}
        }
    }
}
#[derive(Default)]
pub struct DropGroup {
    pub source: Option<Key>,
    pub target: Option<Key>,
}
impl Desk {
    fn allowed_join(&self, from: Key, to: Key) -> bool {
        let available = |key| {
            !self.groups.contains(key)
                && match key {
                    Key::Panel(id) => self
                        .layout
                        .panels
                        .iter()
                        .any(|p| p.id == id && p.visible && !p.locked && !p.collapsed),
                    Key::Tool(t) => self.pins.iter().any(|p| p.tool == t && !p.collapsed),
                    Key::Instance(id) => self
                        .instances
                        .iter()
                        .any(|r| r.id == id && r.shown && !r.pin.collapsed),
                    _ => false,
                }
        };
        from != to && available(from) && available(to)
    }
    fn join_windows(&mut self, from: Key, to: Key) {
        if !self.allowed_join(from, to) {
            return;
        }
        match (from, to) {
            (Key::Tool(_) | Key::Instance(_), _) => self.groups.move_to(from, Some(to)),
            (Key::Panel(a), Key::Panel(b)) => {
                let Some(i) = self.layout.panels.iter().position(|p| p.id == a) else {
                    return;
                };
                let source = self.layout.panels.remove(i);
                let dest = self.layout.panels.iter_mut().find(|p| p.id == b).unwrap();
                let mut joined = self.groups.take(from).unwrap_or_else(|| Group {
                    host: from,
                    order: vec![],
                    current: None,
                });
                joined.reconcile(Some(&source));
                if let Some(group) = self.groups.0.iter_mut().find(|g| g.host == to) {
                    group.reconcile(Some(dest));
                } else if joined.mixed() {
                    self.groups.0.push(Group {
                        host: to,
                        order: children(to, Some(dest)),
                        current: None,
                    });
                }
                self.groups.append(to, joined.order, joined.current);
                dest.active = dest.tabs.len() + source.active;
                dest.tabs.extend(source.tabs);
                if self.page == crate::workspace::Page::Group(a) {
                    self.page = crate::workspace::Page::Group(b);
                }
            }
            (Key::Panel(a), _) => {
                // Keep folders owned by a real panel even when dragging onto a widget.
                let pin = match to {
                    Key::Tool(t) => self.pins.iter().find(|p| p.tool == t),
                    Key::Instance(id) => self.instances.iter().find(|r| r.id == id).map(|r| &r.pin),
                    _ => None,
                };
                if let Some(p) = pin
                    && let Some(panel) = self.layout.panels.iter_mut().find(|p| p.id == a)
                {
                    panel.x = p.x;
                    panel.y = p.y;
                    panel.w = p.w.max(410.);
                    panel.h = p.h.max(350.);
                    let mut tabs = self.groups.take(to).map_or_else(|| vec![to], |g| g.order);
                    let mut source = self.groups.take(from).unwrap_or_else(|| Group {
                        host: from,
                        order: vec![],
                        current: None,
                    });
                    source.reconcile(Some(panel));
                    tabs.extend(source.order);
                    self.groups.append(from, tabs, source.current);
                }
            }
            _ => {}
        }
        self.groups
            .normalize(&self.layout, &self.pins, &self.instances);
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
                    .chain(self.pins.iter().map(|p| super::widgets::Key::Tool(p.tool)))
                    .chain(
                        self.instances
                            .iter()
                            .map(|r| super::widgets::Key::Instance(r.id)),
                    );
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

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn group_and_detach() {
        let ctx = egui::Context::default();
        let mut d = Desk::new(&ctx, Layout::default(), "layout.json".into());
        d.visible = true;
        d.pins = vec![Pin::new(Tool::Notes, 0), Pin::new(Tool::Glance, 1)];
        d.groups
            .move_to(Key::Tool(Tool::Glance), Some(Key::Tool(Tool::Notes)));
        assert_eq!(d.windows().len(), 1);
        d.persist_extras();
        let mut d = Desk::new(&ctx, d.layout, "layout.json".into());
        assert_eq!(d.windows().len(), 1);
        d.groups.move_to(Key::Tool(Tool::Glance), None);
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

#[test]
fn legacy_groups_and_mixed_order_survive_relaunch() {
    use crate::model::{Panel, Tab};
    let mut p = Panel::new(Tab::new("one".into()));
    p.tabs.push(Tab::new("two".into()));
    let folders = [Key::Folder(p.tabs[0].id), Key::Folder(p.tabs[1].id)];
    let host = Key::Panel(p.id);
    let weather = Key::Tool(Tool::Weather);
    let copy = Key::Instance(17);
    let mut pin = Pin::new(Tool::Tasks, 1);
    pin.x = 510.;
    let value = serde_json::json!({
        "visible":true,
        "pins":[Pin::new(Tool::Weather,0)],
        "groups":[{"host":host,"tabs":["Weather"],"current":"Weather"}],
        "instances":[{"id":17,"shown":true,"pin":pin,"data":{"tasks":[{"text":"Моя задача"}]}}]
    });
    let ctx = egui::Context::default();
    let dir = tempfile::tempdir().unwrap();
    let path = dir.path().join("profile.json");
    let mut desk = Desk::new(
        &ctx,
        Layout {
            panels: vec![p],
            extras: value,
            ..Default::default()
        },
        path.clone(),
    );
    desk.groups
        .normalize(&desk.layout, &desk.pins, &desk.instances);
    assert_eq!(desk.groups.0[0].current, Some(weather));
    assert_eq!(desk.windows().len(), 2);
    desk.join_windows(copy, host);
    assert_eq!(desk.windows().len(), 1);
    let g = &mut desk.groups.0[0];
    g.reorder(copy, folders[1]);
    assert_eq!(g.order, [folders[0], copy, folders[1], weather]);
    g.select(folders[1], Some(&mut desk.layout.panels[0]));
    assert_eq!(desk.layout.panels[0].active, 1);
    assert_eq!(desk.groups.focus(copy), host);
    desk.persist_extras();
    let mut restored = Desk::new(&ctx, desk.layout, path);
    restored
        .groups
        .normalize(&restored.layout, &restored.pins, &restored.instances);
    assert_eq!(
        restored.groups.0[0].order,
        [folders[0], copy, folders[1], weather]
    );
    assert_eq!(restored.groups.0[0].current, Some(copy));
    restored.groups.move_to(copy, None);
    assert_eq!(restored.windows().len(), 2);
    assert_eq!(restored.instances[0].pin.x, 510.);
    assert_eq!(
        restored.instances[0].save()["data"]["tasks"][0]["text"],
        "Моя задача"
    );
    restored.instances[0].pin.collapsed = true;
    restored.options.unified = true;
    assert!(restored.windows().iter().any(|r| r.2 == Key::Bar));
}
#[test]
fn merging_two_mixed_groups_preserves_active_member_and_order() {
    use crate::model::{Panel, Tab};
    let a = Panel::new(Tab::new("one".into()));
    let b = Panel::new(Tab::new("two".into()));
    let (ha, hb) = (Key::Panel(a.id), Key::Panel(b.id));
    let (fa, fb) = (Key::Folder(a.tabs[0].id), Key::Folder(b.tabs[0].id));
    let mut desk = Desk::new(
        &egui::Context::default(),
        Layout {
            panels: vec![a, b],
            ..Default::default()
        },
        "layout.json".into(),
    );
    desk.pins = vec![Pin::new(Tool::Glance, 0), Pin::new(Tool::Notes, 1)];
    let (ta, tb) = (Key::Tool(Tool::Glance), Key::Tool(Tool::Notes));
    desk.join_windows(ta, ha);
    desk.join_windows(tb, hb);
    desk.join_windows(ha, hb);
    let g = &desk.groups.0[0];
    assert_eq!(g.order, [fb, tb, fa, ta]);
    assert_eq!(g.current, Some(ta));
    assert!(!desk.allowed_join(ta, hb));
    desk.pins.clear();
    desk.groups
        .normalize(&desk.layout, &desk.pins, &desk.instances);
    assert!(desk.groups.0.is_empty());
    assert_eq!(desk.layout.panels[0].tabs.len(), 2);
}
