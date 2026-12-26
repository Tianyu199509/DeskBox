//! Native, non-taskbar stack window, with the same selection and file actions as its panel.
use super::*;
use crate::workspace::Desk;
use std::sync::{Arc, Mutex};

#[derive(Clone, Copy)]
pub(super) struct StackWindow {
    pub owner: ViewportId,
    pub tab: u64,
    pub key: navigation::Category,
    pub origin: Pos2,
    pub size: Vec2,
    focused: bool,
    deactivated: Option<std::time::Instant>,
    anchor: Rect,
    spring: Option<popover::Spring>,
}
fn dimensions(count: usize, columns: usize, icon: f32) -> Vec2 {
    let cols = match columns {
        3 => 3,
        5 => 5,
        _ if count > 9 => 5,
        _ => 3,
    };
    let icon = icon.clamp(24., 60.);
    let rows = count.div_ceil(cols).clamp(1, cols);
    vec2(
        cols as f32 * (icon + 44.) + 40.,
        rows as f32 * (icon + 42.) + 72.,
    )
}
impl StackWindow {
    pub fn open(
        ui: &Ui,
        tab: u64,
        key: navigation::Category,
        row: Rect,
        count: usize,
        columns: usize,
        icon: f32,
    ) -> Self {
        let owner = ui.ctx().viewport_id();
        let rect = ui
            .input(|i| i.viewport().inner_rect)
            .unwrap_or_else(|| ui.ctx().content_rect());
        let size = dimensions(count, columns, icon);
        let mut origin = row.center_bottom() + rect.min.to_vec2() + vec2(-size.x / 2., 5.);
        if !crate::testing() {
            let [x, y, _, _] = crate::displays::on_screen([origin.x, origin.y, size.x, size.y]);
            origin = pos2(x, y);
        }
        ui.ctx().request_repaint_of(ViewportId::ROOT);
        Self {
            owner,
            tab,
            key,
            origin,
            size,
            focused: false,
            deactivated: None,
            anchor: row,
            spring: None,
        }
    }
    pub fn spring_loaded(mut self, enabled: bool) -> Self {
        self.spring = enabled.then(popover::Spring::default);
        self
    }
    fn viewport(self) -> ViewportId {
        ViewportId::from_hash_of(("GlideRust-stack", self.owner, self.tab, self.key))
    }
}
pub fn show_popovers(ctx: &Context, desk: Arc<Mutex<Desk>>) {
    let Some(window) = desk.lock().unwrap().files.popup else {
        return;
    };
    let id = window.viewport();
    let builder = ViewportBuilder::default()
        .with_title(format!("Glide Rust · Стопка · {}", window.tab))
        .with_drag_and_drop(false)
        .with_taskbar(false)
        .with_inner_size(window.size)
        .with_min_inner_size([230., 142.])
        .with_position(window.origin)
        .with_decorations(false)
        .with_transparent(true)
        .with_resizable(true)
        .with_active(!crate::testing() && window.spring.is_none())
        .with_window_level(WindowLevel::AlwaysOnTop);
    ctx.show_viewport_deferred(id, builder, move |ui, _| {
        drops::reset(ui.ctx());
        let mut d = desk.lock().unwrap();
        let Desk {
            layout, files, lib, ..
        } = &mut *d;
        let Some(mut current) = files.popup.filter(|p| p.viewport() == id) else {
            return;
        };
        let tab = layout
            .panels
            .iter_mut()
            .flat_map(|p| p.tabs.iter_mut())
            .find(|t| t.id == current.tab);
        let Some(tab) = tab else {
            files.popup = None;
            ui.ctx().request_repaint_of(ViewportId::ROOT);
            return;
        };
        let focused = ui.input(|i| i.focused);
        files.carry_event(ui);
        if focused {
            current.deactivated = None;
        }
        let mut close = ui.input(|i| i.viewport().close_requested());
        let locked = files.prompt.as_ref().is_some_and(|(v, _)| *v == id)
            || files.preview.as_ref().is_some_and(|(v, _)| *v == id);
        let menu = egui::Popup::is_any_open(ui.ctx());
        let held = || {
            use windows_sys::Win32::UI::Input::KeyboardAndMouse::{
                GetAsyncKeyState, VK_LBUTTON, VK_RBUTTON,
            };
            ui.input(|i| i.pointer.any_down())
                || (!crate::testing()
                    && unsafe {
                        GetAsyncKeyState(VK_LBUTTON.into()) < 0
                            || GetAsyncKeyState(VK_RBUTTON.into()) < 0
                    })
        };
        if let Some(timer) = current.spring.as_mut() {
            let (native, pending) = drops::activity(ui.ctx());
            let (anchor, owner_pending) = drops::viewport_activity(ui.ctx(), current.owner);
            let inside = native.is_some() || anchor.is_some_and(|p| current.anchor.contains(p));
            let busy = locked
                || menu
                || pending
                || owner_pending
                || files.prompt.is_some()
                || files.carry.is_some()
                || files.job.is_some()
                || files.storage.busy();
            close |= timer.close(
                inside,
                held(),
                native.is_some() || anchor.is_some(),
                busy,
                std::time::Instant::now(),
            );
            ui.ctx().request_repaint_after(Duration::from_millis(35));
        }
        if !locked && !menu {
            close |= ui.input(|i| i.key_pressed(Key::Escape));
            if current.spring.is_none() && current.focused && !focused {
                let elapsed = current
                    .deactivated
                    .get_or_insert_with(std::time::Instant::now)
                    .elapsed();
                let (native, pending) = drops::activity(ui.ctx());
                let drag = ui
                    .input(|i| !i.raw.hovered_files.is_empty() || !i.raw.dropped_files.is_empty())
                    || native.is_some()
                    || files.carry.is_some()
                    || ui.ctx().dragged_id().is_some();
                close |= popover::dismiss(current.focused, focused, held(), drag, pending, elapsed);
                if !close {
                    ui.ctx().request_repaint_after(Duration::from_millis(40));
                }
            }
        }
        current.focused |= focused;
        let mut trail = files.trails.remove(&tab.id).unwrap_or_default();
        if let Some(Ok(rows)) = lib.rows(tab.id) {
            trail.sync(&rows, true);
        }
        let group = trail.stacks.get(&current.key).cloned();
        close |= trail.filter != Some(current.key)
            || group.is_none()
            || !trail.options.popup
            || !trail.stack.is_empty();
        let mut next = Step::Stay;
        if !close && let Some(entries) = group {
            let color = if trail.options.neutral {
                ui.visuals().panel_fill
            } else {
                raised(ui)
            };
            let frame = Frame::new()
                .inner_margin(14)
                .fill(color)
                .corner_radius(18)
                .stroke(Stroke::new(
                    1.,
                    ui.visuals().widgets.noninteractive.bg_stroke.color,
                ));
            CentralPanel::default().frame(frame).show(ui, |ui| {
                ui.horizontal(|ui| {
                    crate::widgets::grip(ui, false, false);
                    let label = format!("{} · {}", trail.options.title(current.key), entries.len());
                    ui.add_sized(
                        [(ui.available_width() - 36.).max(80.), 24.],
                        Label::new(RichText::new(label).font(bold(14.))).truncate(),
                    );
                    close |= glyph(ui, CLOSED, "Закрыть стопку").clicked();
                });
                ui.separator();
                if files.job.is_some() || files.storage.busy() {
                    ui.spinner();
                    return;
                }
                if files.dialog(ui, tab) {
                    return;
                }
                if files.preview.as_ref().is_some_and(|(v, _)| *v == id) {
                    files.folder(ui, lib, tab, &mut trail, &mut next, true);
                } else {
                    files.grid(ui, lib, tab, &mut trail, &mut next, &entries);
                }
                crate::widgets::resize(ui);
            });
            files.notice.paint(ui);
        }
        if let Step::Enter(entry) = next {
            trail.enter(&entry);
            close = true;
        }
        if close {
            if files.carry.as_ref().is_some_and(|(owner, _)| *owner == id) {
                files.carry = None;
            }
            if trail.filter == Some(current.key) {
                trail.back();
            }
            if files.prompt.as_ref().is_some_and(|(v, _)| *v == id) {
                files.prompt = None;
                files.import_target = None;
                files.drop_target = None;
            }
            if files.preview.as_ref().is_some_and(|(v, _)| *v == id) {
                files.preview = None;
            }
            files.popup = None;
            ui.ctx().request_repaint_of(window.owner);
            ui.ctx().request_repaint_of(ViewportId::ROOT);
        } else {
            files.popup = Some(current);
            ui.ctx().request_repaint_after(Duration::from_secs(1));
        }
        if trail.options_changed {
            files.stack_settings.insert(tab.id, trail.options.clone());
            trail.options_changed = false;
        }
        files.trails.insert(tab.id, trail);
    });
}

#[test]
fn adaptive_stack_fits_columns_and_limits_height() {
    assert_eq!(dimensions(9, 0, 40.), dimensions(9, 3, 40.));
    assert_eq!(dimensions(10, 0, 40.), dimensions(10, 5, 40.));
    assert_eq!(dimensions(25, 5, 40.), dimensions(1000, 5, 40.));
    assert_eq!(dimensions(3, 3, 22.), vec2(244., 138.));
}
