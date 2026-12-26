//! Independent borderless Win32 windows. No injection into Explorer.
use crate::{
    extras::Kind,
    files, shell,
    style::*,
    workspace::{Desk, Page},
};
use eframe::egui::{self, ViewportCommand as V, *};
use serde::{Deserialize, Serialize};
use std::time::Duration;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
pub enum Tool {
    Tasks,
    Notes,
    Calendar,
    Weather,
    Music,
    Clipboard,
    Studio,
    Glance,
    Search,
}
impl Tool {
    pub const ALL: [Tool; 9] = [
        Tool::Tasks,
        Tool::Notes,
        Tool::Calendar,
        Tool::Glance,
        Tool::Weather,
        Tool::Music,
        Tool::Clipboard,
        Tool::Studio,
        Tool::Search,
    ];
    pub(crate) fn kind(self) -> Option<Kind> {
        Some(match self {
            Self::Tasks => Kind::Tasks,
            Self::Notes => Kind::Notes,
            Self::Calendar => Kind::Calendar,
            Self::Music => Kind::Music,
            Self::Clipboard => Kind::Clipboard,
            Self::Glance | Self::Weather | Self::Studio | Self::Search => return None,
        })
    }
    pub fn name(self) -> &'static str {
        if self == Self::Search {
            "Поиск"
        } else if self == Self::Glance {
            "Сегодня"
        } else if self == Self::Studio {
            "Студия"
        } else {
            self.kind().map_or("Погода", Kind::title)
        }
    }
    pub fn icon(self) -> &'static str {
        match self {
            Self::Glance => "\u{e823}",
            Self::Studio => "\u{e943}",
            Self::Search => "\u{e721}",
            Self::Tasks => "\u{e73a}",
            Self::Notes => "\u{e70f}",
            Self::Calendar => "\u{e787}",
            Self::Weather => "\u{e753}",
            Self::Music => "\u{e8d6}",
            Self::Clipboard => "\u{e8c8}",
        }
    }
}
#[derive(Serialize, Deserialize)]
pub struct Pin {
    pub tool: Tool,
    pub x: f32,
    pub y: f32,
    pub w: f32,
    pub h: f32,
    pub collapsed: bool,
}
impl Pin {
    pub fn new(tool: Tool, offset: usize) -> Self {
        Self {
            tool,
            x: 120. + (offset as f32) * 35.,
            y: 115. + (offset as f32) * 35.,
            w: 400.,
            h: 340.,
            collapsed: false,
        }
    }
}
#[derive(Debug, Clone, Copy, Hash, PartialEq, Eq, Serialize, Deserialize)]
pub enum Key {
    Instance(u64),
    Folder(u64),
    Note(u64),
    Panel(u64),
    Tool(Tool),
    Quick(bool),
    Bar,
    Alert,
}
impl Key {
    pub fn id(self) -> ViewportId {
        ViewportId::from_hash_of(("GlideRust", self))
    }
}
const BAR: f32 = 50.;
pub(crate) fn geometry(
    ui: &Ui,
    x: &mut f32,
    y: &mut f32,
    w: &mut f32,
    h: &mut f32,
    collapsed: bool,
) {
    // winit expects the outer origin and the inner size. On Windows even
    // an undecorated resizable viewport may have a one-pixel nonclient edge.
    if let Some((outer, r)) = ui.input(|i| {
        let v = i.viewport();
        v.outer_rect.zip(v.inner_rect).filter(|(outer, inner)| {
            v.minimized != Some(true) && outer.left() > -30000. && inner.width() > 150.
        })
    }) {
        *x = outer.left();
        *y = outer.top();
        *w = r.width();
        if !collapsed && r.height() > 100. {
            *h = r.height();
        }
    }
}
pub(crate) fn grip(ui: &mut Ui, locked: bool, join: bool) -> bool {
    let (rect, res) = ui.allocate_exact_size(vec2(22., 32.), Sense::click_and_drag());
    ui.painter().text(
        rect.center(),
        Align2::CENTER_CENTER,
        if locked { "\u{e72e}" } else { GRIP },
        symbols(14.),
        quiet(ui),
    );
    if !locked {
        if res.drag_started_by(PointerButton::Primary) {
            if join && ui.input(|i| i.modifiers.shift) {
                return true;
            }
            ui.ctx().send_viewport_cmd(V::StartDrag);
        }
        res.on_hover_cursor(CursorIcon::Grab)
            .on_hover_text(if join {
                "Переместить панель. Удерживайте Shift для объединения."
            } else {
                "Переместить"
            });
    } else {
        res.on_hover_text("Положение закреплено");
    }
    false
}
pub(crate) fn resize(ui: &Ui) {
    let r = ui.ctx().content_rect().right_bottom();
    for d in [5., 9., 13.] {
        ui.painter().line_segment(
            [r - vec2(d, 3.), r - vec2(3., d)],
            Stroke::new(1., quiet(ui)),
        );
    }
    let rect = Rect::from_min_max(r - Vec2::splat(16.), r);
    let res = ui
        .interact(rect, ui.scope_id().with("resize"), Sense::drag())
        .on_hover_cursor(CursorIcon::ResizeNwSe);
    if res.drag_started() {
        ui.ctx()
            .send_viewport_cmd(V::BeginResize(ResizeDirection::SouthEast));
    }
}
impl Desk {
    fn disconnect_member_bin(&mut self, key: Key) {
        match key {
            Key::Tool(Tool::Studio) => self.studio.disconnect_bin(),
            Key::Instance(id) => {
                if let Some(studio) = self
                    .instances
                    .iter_mut()
                    .find(|r| r.id == id)
                    .and_then(|r| r.studio_mut())
                {
                    studio.disconnect_bin();
                }
            }
            _ => {}
        }
    }

    pub(crate) fn disconnect_window_bins(&mut self, host: Key) {
        let selected = self.groups.selected_member(host);
        self.disconnect_member_bin(host);
        if selected != host {
            self.disconnect_member_bin(selected);
        }
    }

    pub fn tool_ui(&mut self, ui: &mut Ui, t: Tool) {
        if let Some(k) = t.kind() {
            self.tools.ui(ui, k);
        } else {
            if t == Tool::Search {
                self.pinned_search(ui)
            } else if t == Tool::Glance {
                self.glance.ui(ui)
            } else if t == Tool::Studio {
                self.studio.widget(ui)
            } else {
                self.weather.ui(ui);
            }
        }
    }
    pub fn toggle(&mut self, ctx: &Context) {
        self.raised = false;
        self.visible = !self.visible;
        if self.visible && self.layout.panels.iter().all(|p| !p.visible) && self.pins.is_empty() {
            for p in &mut self.layout.panels {
                p.visible = true;
            }
        }
        ctx.send_viewport_cmd_to(ViewportId::ROOT, V::RequestPaintWhileHidden);
    }
    pub fn reveal(&mut self, ctx: &Context) {
        self.visible = true;
        self.raised = !self.raised;
        ctx.send_viewport_cmd_to(ViewportId::ROOT, V::RequestPaintWhileHidden);
        for (id, _, _) in self.windows() {
            ctx.send_viewport_cmd_to(id, V::Minimized(false));
        }
    }
    pub fn windows(&self) -> Vec<(ViewportId, ViewportBuilder, Key)> {
        let mut out = vec![];
        if let Some(clips) = self.quick {
            let key = Key::Quick(clips);
            let size = if clips { [480., 480.] } else { [800., 496.] };
            let builder = ViewportBuilder::default()
                .with_title(if clips {
                    "Glide Rust · Буфер"
                } else {
                    "Glide Rust · Поиск"
                })
                .with_inner_size(size)
                .with_min_inner_size([410., 300.])
                .with_transparent(true)
                .with_decorations(false)
                .with_taskbar(false)
                .with_active(!crate::testing())
                .with_window_level(WindowLevel::AlwaysOnTop);
            out.push((key.id(), builder, key));
        }
        for (id, builder) in self.tools.note_windows() {
            let key = Key::Note(id);
            out.push((key.id(), builder, key));
        }
        if self.alert.is_some() {
            out.push((
                Key::Alert.id(),
                ViewportBuilder::default()
                    .with_title("Glide Rust · Напоминание")
                    .with_inner_size([420., 212.])
                    .with_taskbar(false)
                    .with_active(false)
                    .with_window_level(WindowLevel::AlwaysOnTop),
                Key::Alert,
            ));
        }
        if !self.visible {
            return out;
        }
        let mut add = |key: Key, title: &str, rect: Rect, fold: bool, lock: bool| {
            let min = if matches!(key, Key::Panel(_)) && !self.groups.hosts(key) {
                [296., 148.]
            } else {
                [374., 254.]
            };
            let size = [
                rect.width().max(min[0]),
                if fold { BAR } else { rect.height().max(min[1]) },
            ];
            let builder = ViewportBuilder::default()
                .with_title(if let Key::Panel(id) = key {
                    crate::files::panel_title(id, title)
                } else {
                    format!("Glide Rust · {title}")
                })
                .with_min_inner_size([min[0], if fold { BAR } else { min[1] }])
                .with_position(rect.min)
                .with_inner_size(size)
                .with_taskbar(false)
                .with_transparent(true)
                .with_decorations(false)
                .with_resizable(!lock && !fold)
                .with_drag_and_drop(crate::testing() || !matches!(key, Key::Panel(_)))
                .with_active(false)
                .with_window_level(if self.raised {
                    WindowLevel::AlwaysOnTop
                } else {
                    WindowLevel::AlwaysOnBottom
                });
            out.push((key.id(), builder, key));
        };
        for p in self.layout.panels.iter().filter(|p| p.visible) {
            if self.options.unified && p.collapsed {
                continue;
            }
            add(
                Key::Panel(p.id),
                if self.options.mask && p.collapsed {
                    "Папка"
                } else {
                    &p.tabs[0].name
                },
                Rect::from_min_size(pos2(p.x, p.y), vec2(p.w, p.h)),
                p.collapsed,
                p.locked,
            );
        }
        for p in &self.pins {
            if self.groups.nested(p.tool) || (self.options.unified && p.collapsed) {
                continue;
            }
            add(
                Key::Tool(p.tool),
                p.tool.name(),
                Rect::from_min_size(pos2(p.x, p.y), vec2(p.w, p.h)),
                p.collapsed,
                false,
            );
        }
        for r in self.instances.iter().filter(|r| {
            r.shown
                && !self.groups.contains(Key::Instance(r.id))
                && !(self.options.unified && r.pin.collapsed)
        }) {
            let p = &r.pin;
            add(
                Key::Instance(r.id),
                &r.label,
                Rect::from_min_size(pos2(p.x, p.y), vec2(p.w, p.h)),
                p.collapsed,
                false,
            );
        }
        let n = self
            .layout
            .panels
            .iter()
            .filter(|p| p.visible && p.collapsed)
            .count()
            + self
                .pins
                .iter()
                .filter(|p| p.collapsed && !self.groups.nested(p.tool))
                .count()
            + self
                .instances
                .iter()
                .filter(|r| {
                    r.shown && r.pin.collapsed && !self.groups.contains(Key::Instance(r.id))
                })
                .count();
        if self.options.unified && n > 0 {
            let builder = ViewportBuilder::default()
                .with_title("Glide Rust · Капсулы")
                .with_inner_size(bar_size(n, self.options.vertical, self.options.compact))
                .with_position(pos2(self.bar[0], self.bar[1]))
                .with_taskbar(false)
                .with_transparent(true)
                .with_decorations(false)
                .with_resizable(false)
                .with_active(false)
                .with_window_level(if self.raised {
                    WindowLevel::AlwaysOnTop
                } else {
                    WindowLevel::AlwaysOnBottom
                });
            out.push((Key::Bar.id(), builder, Key::Bar));
        }
        out
    }
    pub fn widget(&mut self, ui: &mut Ui, key: Key) {
        crate::files::reset_drop(ui.ctx());
        if let Key::Note(id) = key {
            return self.tools.note_popup(ui, id);
        }
        if let Key::Quick(clips) = key {
            return self.launcher(ui, clips);
        }
        self.background(ui);
        let ctx = ui.ctx().clone();
        if self.raised && ui.input(|i| i.key_pressed(egui::Key::Escape)) {
            self.reveal(&ctx);
        }
        let mut closed = ui.input(|i| i.viewport().close_requested());
        let previous = self.groups.selected_member(key);
        let mut manager = None;
        let mut changed = false;
        let border = if self.raised {
            accent(ui)
        } else {
            ui.visuals().widgets.noninteractive.bg_stroke.color
        };
        let frame = Frame::new()
            .inner_margin(8)
            .fill(Color32::TRANSPARENT)
            .stroke(Stroke::new(1., border));
        CentralPanel::default().frame(frame).show(ui, |ui| {
            ui.spacing_mut().item_spacing = vec2(3., 5.);
            match key {
                Key::Folder(_) | Key::Quick(_) | Key::Note(_) => {}
                Key::Instance(id) => {
                    let Some(r) = self.instances.iter_mut().find(|r| r.id == id) else {
                        return;
                    };
                    let p = &mut r.pin;
                    geometry(ui, &mut p.x, &mut p.y, &mut p.w, &mut p.h, p.collapsed);
                    ui.horizontal(|ui| {
                        if grip(ui, false, !p.collapsed) {
                            self.drop_group.source = Some(key);
                        }
                        ui.add_sized(
                            [(ui.available_width() - 68.).max(36.), 26.],
                            Label::new(RichText::new(&r.label).font(bold(16.))).truncate(),
                        );
                        if glyph(
                            ui,
                            if p.collapsed { "\u{e70d}" } else { "\u{e70e}" },
                            "Свернуть или развернуть",
                        )
                        .clicked()
                        {
                            p.collapsed = !p.collapsed;
                            changed = true;
                        }
                        if glyph(ui, CLOSED, "Скрыть окно").clicked() {
                            closed = true;
                        }
                    });
                    if closed {
                        r.shown = false;
                    }
                    if p.collapsed && self.options.hover && hover(ui, key) {
                        p.collapsed = false;
                        changed = true;
                    }
                    if !p.collapsed && !closed {
                        ui.separator();
                        let active = self
                            .groups
                            .tabs(ui, key, &self.instances, None)
                            .unwrap_or(key);
                        self.member_ui(ui, active);
                        resize(ui);
                    }
                    ctx.request_repaint_after(Duration::from_secs(1));
                }
                Key::Alert => {
                    if let Some(notice) = self.timer_notice.clone() {
                        ui.heading(if notice.movement {
                            "Пора размяться"
                        } else {
                            "Таймер"
                        });
                        ui.add(Label::new(&notice.message).wrap());
                        let mut action = None;
                        ui.horizontal_wrapped(|ui| {
                            if notice.movement {
                                if ui.button("Я встал").clicked() {
                                    action = Some("pomodoro.sedentaryConfirm")
                                }
                                if ui.button("Через 15 минут").clicked() {
                                    action = Some("pomodoro.sedentarySnooze")
                                }
                            }
                            if ui.button("К таймеру").clicked() {
                                action = Some("open")
                            }
                            if ui.button("Закрыть").clicked() {
                                closed = true;
                            }
                        });
                        if let Some(action) = action {
                            if let Some(id) = self.alert_owner {
                                if let Some(r) = self.instances.iter_mut().find(|r| r.id == id)
                                    && r.studio_mut()
                                        .is_some_and(|s| s.timer_action(&notice.id, action))
                                    && action == "open"
                                {
                                    r.shown = true;
                                    r.pin.collapsed = false;
                                    self.visible = true;
                                    self.raised = true;
                                    let window = self.groups.focus(Key::Instance(id));
                                    self.expose(window);
                                    ctx.send_viewport_cmd_to(window.id(), V::Focus);
                                }
                            } else if self.studio.timer_action(&notice.id, action)
                                && action == "open"
                            {
                                manager = Some(Page::Tool(Tool::Studio));
                            }
                            closed = true;
                        }
                    } else if let Some(text) = &self.alert {
                        if let Some(batch) = self.task_summary {
                            ui.heading(batch.heading());
                            ui.weak("Задача с ближайшим сроком");
                            ui.add(Label::new(text).truncate()).on_hover_text(text);
                            ui.weak("Для выполнения или переноса откройте нужную задачу.");
                        } else {
                            ui.heading("Пора выполнить задачу");
                            ui.add(Label::new(text).truncate()).on_hover_text(text);
                        }
                        let owner = self.alert_owner;
                        let acted = if self.task_summary.is_some() {
                            false
                        } else if let Some(id) = owner {
                            if let Some(r) = self.instances.iter_mut().find(|r| r.id == id) {
                                r.snooze_ui(ui)
                            } else {
                                ui.weak("Виджет больше недоступен.");
                                false
                            }
                        } else {
                            self.tools.snooze_ui(ui)
                        };
                        if acted {
                            closed = true;
                        }
                        ui.horizontal_wrapped(|ui| {
                            let open = if self.task_summary.is_some() {
                                "Показать"
                            } else {
                                "К задаче"
                            };
                            if ui.button(open).clicked() {
                                if let Some(id) = owner {
                                    if let Some(r) = self.instances.iter_mut().find(|r| r.id == id)
                                        && r.task_data().is_some_and(|j| j.open_reminder())
                                    {
                                        r.shown = true;
                                        r.pin.collapsed = false;
                                        self.visible = true;
                                        self.raised = true;
                                        let window = self.groups.focus(Key::Instance(id));
                                        self.expose(window);
                                        ctx.send_viewport_cmd_to(window.id(), V::Focus);
                                        closed = true;
                                    }
                                } else if self.tools.open_reminder() {
                                    manager = Some(Page::Tool(Tool::Tasks));
                                    closed = true;
                                }
                            }
                            if ui.button("Закрыть").clicked() {
                                closed = true;
                            }
                        });
                    }
                    if closed {
                        self.alert = None;
                        self.timer_notice = None;
                        self.alert_owner = None;
                        self.task_summary = None;
                    }
                }
                Key::Bar => {
                    if closed {
                        self.options.unified = false;
                    }
                    if let Some(r) = ui.input(|i| i.viewport().outer_rect)
                        && r.left() > -30000.
                    {
                        self.bar = [r.left(), r.top()];
                    }
                    let mut items: Vec<_> = self
                        .layout
                        .panels
                        .iter()
                        .filter(|p| p.visible && p.collapsed)
                        .map(|p| {
                            (
                                Key::Panel(p.id),
                                p.tabs[p.active].name.clone(),
                                FOLDER,
                                self.options.mask,
                            )
                        })
                        .chain(
                            self.pins
                                .iter()
                                .filter(|p| p.collapsed && !self.groups.nested(p.tool))
                                .map(|p| {
                                    (
                                        Key::Tool(p.tool),
                                        p.tool.name().to_owned(),
                                        p.tool.icon(),
                                        false,
                                    )
                                }),
                        )
                        .chain(
                            self.instances
                                .iter()
                                .filter(|r| {
                                    r.shown
                                        && r.pin.collapsed
                                        && !self.groups.contains(Key::Instance(r.id))
                                })
                                .map(|r| {
                                    (
                                        Key::Instance(r.id),
                                        r.label.clone(),
                                        r.pin.tool.icon(),
                                        false,
                                    )
                                }),
                        )
                        .collect();
                    if self.options.reverse {
                        items.reverse();
                    }
                    let vert = self.options.vertical;
                    let layout = if vert {
                        egui::Layout::top_down(Align::Center)
                    } else {
                        egui::Layout::left_to_right(Align::Center)
                    };
                    ui.with_layout(layout, |ui| {
                        grip(ui, false, false);
                        ScrollArea::new([!vert, vert]).show(ui, |ui| {
                            ui.with_layout(layout, |ui| {
                                for (key, name, icon, mask) in items {
                                    if capsule(
                                        ui,
                                        &name,
                                        icon,
                                        mask,
                                        self.options.hover,
                                        self.options.compact,
                                    ) {
                                        match key {
                                            Key::Panel(id) => {
                                                if let Some(p) = self
                                                    .layout
                                                    .panels
                                                    .iter_mut()
                                                    .find(|p| p.id == id)
                                                {
                                                    p.collapsed = false
                                                }
                                            }
                                            Key::Tool(t) => {
                                                if let Some(p) =
                                                    self.pins.iter_mut().find(|p| p.tool == t)
                                                {
                                                    p.collapsed = false
                                                }
                                            }
                                            Key::Instance(id) => {
                                                if let Some(r) =
                                                    self.instances.iter_mut().find(|r| r.id == id)
                                                {
                                                    r.pin.collapsed = false;
                                                }
                                            }
                                            _ => {}
                                        }
                                        changed = true;
                                    }
                                }
                            })
                        });
                    });
                }
                Key::Panel(id) => {
                    let Some(p) = self.layout.panels.iter_mut().find(|p| p.id == id) else {
                        return;
                    };
                    if !p.locked {
                        geometry(ui, &mut p.x, &mut p.y, &mut p.w, &mut p.h, p.collapsed);
                    }
                    let old = (
                        p.active,
                        p.collapsed,
                        p.locked,
                        p.visible,
                        p.tabs[p.active].list,
                    );
                    let mut feature = None;
                    ui.horizontal(|ui| {
                        if grip(ui, p.locked, !p.collapsed) {
                            self.drop_group.source = Some(key);
                        }
                        if p.collapsed && self.options.mask {
                            ui.label("••••••");
                        } else {
                            if !p.collapsed && self.groups.hosts(key) {
                                ui.allocate_ui_with_layout(
                                    vec2((ui.available_width() - 76.).max(1.), 32.),
                                    egui::Layout::left_to_right(Align::Center),
                                    |ui| {
                                        feature =
                                            self.groups.tabs(ui, key, &self.instances, Some(p));
                                    },
                                );
                            } else {
                                files::switch_tabs(ui, p, ui.available_width() - 72.);
                            }
                        }
                        ui.with_layout(egui::Layout::right_to_left(Align::Center), |ui| {
                            ui.menu_button(RichText::new(MORE).font(symbols(14.)), |ui| {
                                ui.set_min_width(142.);
                                let tab = &mut p.tabs[p.active];
                                if ui.button("Открыть Glide Rust").clicked() {
                                    manager = Some(Page::Group(id));
                                    ui.close();
                                }
                                if ui.button("Открыть папку").clicked() {
                                    self.files.notice.check(shell::open(&tab.folder));
                                    ui.close();
                                }
                                ui.separator();
                                ui.checkbox(&mut tab.list, "Список");
                                ui.checkbox(&mut p.locked, "Закрепить");
                                ui.menu_button("Сортировка", |ui| {
                                    files::sorted_menu(ui, tab, &mut self.lib)
                                });
                                if ui.button("Скрыть панель").clicked() {
                                    closed = true;
                                    ui.close();
                                }
                            });
                            if glyph(
                                ui,
                                if p.collapsed { "\u{e70d}" } else { "\u{e70e}" },
                                "Свернуть или развернуть",
                            )
                            .clicked()
                            {
                                p.collapsed = !p.collapsed;
                                ui.data_mut(|d| d.remove::<f64>(Id::unique(("hover", key))));
                            }
                        });
                    });
                    if p.collapsed && self.options.hover && hover(ui, key) {
                        p.collapsed = false;
                        changed = true;
                    }
                    if !p.collapsed {
                        ui.separator();
                        if feature.is_none() {
                            ui.scope(|ui| {
                                self.files.display(ui, &mut self.lib, &mut p.tabs[p.active])
                            });
                        }
                        if !p.locked {
                            resize(ui);
                        }
                    }
                    if closed {
                        p.visible = false;
                    }
                    changed |= old
                        != (
                            p.active,
                            p.collapsed,
                            p.locked,
                            p.visible,
                            p.tabs[p.active].list,
                        );
                    if let Some(tool) = feature
                        && !closed
                    {
                        self.member_ui(ui, tool);
                        ctx.request_repaint_after(Duration::from_secs(1));
                    }
                }
                Key::Tool(t) => {
                    let Some(index) = self.pins.iter().position(|p| p.tool == t) else {
                        return;
                    };
                    let p = &mut self.pins[index];
                    geometry(ui, &mut p.x, &mut p.y, &mut p.w, &mut p.h, p.collapsed);
                    ui.horizontal(|ui| {
                        if grip(ui, false, !p.collapsed) {
                            self.drop_group.source = Some(key);
                        }
                        if ui
                            .add(
                                Button::new(RichText::new(t.name()).font(bold(16.)))
                                    .frame_when_inactive(false),
                            )
                            .clicked()
                        {
                            manager = Some(Page::Tool(t));
                        }
                        ui.with_layout(egui::Layout::right_to_left(Align::Center), |ui| {
                            if glyph(ui, CLOSED, "Снять с рабочего стола").clicked()
                            {
                                closed = true;
                            }
                            if glyph(
                                ui,
                                if p.collapsed { "\u{e70d}" } else { "\u{e70e}" },
                                "Свернуть или развернуть",
                            )
                            .clicked()
                            {
                                p.collapsed = !p.collapsed;
                                ui.data_mut(|d| d.remove::<f64>(Id::unique(("hover", key))));
                                changed = true;
                            }
                        });
                    });
                    if p.collapsed && self.options.hover && hover(ui, key) {
                        p.collapsed = false;
                        changed = true;
                    }
                    if !p.collapsed && !closed {
                        ui.separator();
                        let tool = self
                            .groups
                            .tabs(ui, key, &self.instances, None)
                            .unwrap_or(key);
                        self.member_ui(ui, tool);
                        resize(ui);
                    }
                    if closed {
                        self.pins.remove(index);
                        changed = true;
                    }
                    ctx.request_repaint_after(Duration::from_secs(1));
                }
            }
        });
        if previous != self.groups.selected_member(key) {
            self.disconnect_member_bin(previous);
        }
        if closed {
            self.disconnect_window_bins(key);
        }
        self.track_join(ui, key);
        self.files.notice.paint(ui);
        if let Some(page) = manager {
            self.raised = false;
            self.go(page);
            self.show_manager(&ctx);
        }
        if changed || closed {
            ctx.request_repaint_of(ViewportId::ROOT);
        }
    }
}

fn hover(ui: &mut Ui, key: Key) -> bool {
    let id = Id::unique(("hover", key));
    let (inside, now) = ui.input(|i| {
        (
            i.pointer
                .hover_pos()
                .is_some_and(|p| i.content_rect().contains(p)),
            i.time,
        )
    });
    if !inside {
        ui.data_mut(|d| d.remove::<f64>(id));
        return false;
    }
    ui.ctx().request_repaint_after(Duration::from_millis(80));
    let first = ui.data_mut(|d| *d.get_temp_mut_or_insert_with::<f64>(id, || now));
    now - first > 0.5
}
fn bar_size(n: usize, vertical: bool, compact: bool) -> [f32; 2] {
    let w = if compact { 36. } else { 124. };
    if vertical {
        [w + 27., (66. + n as f32 * 40.).min(570.)]
    } else {
        [(62. + n as f32 * (w + 6.)).min(760.), 60.]
    }
}
fn capsule(ui: &mut Ui, name: &str, icon: &str, mask: bool, expand: bool, compact: bool) -> bool {
    let (r, res) =
        ui.allocate_exact_size(vec2(if compact { 36. } else { 124. }, 34.), Sense::click());
    ui.painter()
        .rect_filled(r, 17, if res.hovered() { tint(ui) } else { well(ui) });
    ui.painter().text(
        r.left_center() + vec2(18., 0.),
        Align2::CENTER_CENTER,
        icon,
        symbols(15.),
        accent(ui),
    );
    if compact && !mask {
        res.clone().on_hover_text(name);
    }
    let label = if compact {
        String::new()
    } else if mask {
        "••••••".to_owned()
    } else {
        ellipsis(ui, name, bold(13.), 82.)
    };
    ui.painter().text(
        r.left_center() + vec2(33., 0.),
        Align2::LEFT_CENTER,
        label,
        bold(13.),
        ui.visuals().text_color(),
    );
    if expand && res.hovered() {
        ui.ctx().request_repaint_after(Duration::from_millis(100));
    }
    res.clicked()
        || (expand && res.hovered() && ui.input(|i| i.pointer.time_since_last_movement() > 0.5))
}

#[test]
fn search_has_a_persistent_pin_independent_of_the_quick_palette() {
    let tool: Tool = serde_json::from_str(r#""Search""#).unwrap();
    assert_eq!(tool.name(), "Поиск");
    assert!(Tool::ALL.contains(&tool));
    let pin = Pin::new(tool, 0);
    let encoded = serde_json::to_string(&pin).unwrap();
    let saved: Pin = serde_json::from_str(&encoded).unwrap();
    assert_eq!(saved.tool, tool);
    assert_ne!(Key::Quick(false).id(), Key::Tool(tool).id());
    assert_ne!(Key::Quick(true).id(), Key::Tool(tool).id());
}
