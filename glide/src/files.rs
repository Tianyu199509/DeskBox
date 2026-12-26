mod actions;
mod compound;
mod drops;
mod interpanel;
mod transfer;
pub fn reset_drop(ctx: &eframe::egui::Context) {
    drops::reset(ctx);
}
pub fn panel_title(id: u64, title: &str) -> String {
    let shown: String = title
        .chars()
        .filter(|c| !c.is_control())
        .take(128)
        .collect();
    format!("Glide Rust · {shown} · {id:016x}")
}
mod popover;
mod stack_window;
pub use stack_window::show_popovers;
mod attachments;
pub(crate) mod journal;
mod quicklook;
mod reconnect;
mod stacks;
mod storage;
mod windows_menu;
pub use storage::storage_root;
mod navigation;
pub(crate) mod operations;
mod preview;
use actions::{Prompt, Report, name};
use navigation::{Groups, Trail};
use std::{
    collections::{HashMap, VecDeque},
    sync::mpsc::Receiver,
};
enum Step {
    Stay,
    Back,
    Home,
    Enter(Entry),
}
use crate::{
    library::Library,
    model::{Entry, Panel, Sort, Tab},
    shell,
    style::*,
};
use eframe::egui::{self, *};
use std::{
    path::{Path, PathBuf},
    time::{Duration, Instant},
};

#[derive(Default)]
pub struct Notice(Option<(String, Instant)>);
impl Notice {
    pub fn set(&mut self, s: impl Into<String>) {
        self.0 = Some((s.into(), Instant::now()));
    }
    pub fn check<T>(&mut self, r: Result<T, String>) {
        if let Err(e) = r {
            self.set(e);
        }
    }
    pub fn paint(&self, ui: &Ui) {
        if let Some((text, t)) = &self.0
            && t.elapsed() < Duration::from_secs(5)
        {
            let rect = ui.ctx().content_rect();
            let p = ui
                .ctx()
                .layer_painter(LayerId::new(Order::Tooltip, Id::unique("notice")));
            let g = p.layout(
                text.clone(),
                bold(13.),
                on_accent(ui),
                (rect.width() - 64.).max(120.),
            );
            let r = Rect::from_center_size(
                rect.center_bottom() - vec2(0., 30. + g.size().y / 2.),
                g.size() + vec2(28., 16.),
            );
            p.rect_filled(r, 14, accent(ui));
            p.galley(r.min + vec2(14., 8.), g, on_accent(ui));
            ui.ctx()
                .request_repaint_after(Duration::from_secs(5).saturating_sub(t.elapsed()));
        }
    }
}
#[derive(Default)]
pub struct FileView {
    links: reconnect::Tracker,
    quicklook: quicklook::Client,
    popup: Option<stack_window::StackWindow>,
    pub selected: Option<PathBuf>,
    pub notice: Notice,
    pub single: bool,
    pub size: f32,
    preferences: HashMap<u64, (Groups, bool)>,
    stack_settings: HashMap<u64, stacks::Options>,
    folders: HashMap<u64, HashMap<String, navigation::FolderView>>,
    renamed: Vec<(PathBuf, PathBuf)>,
    drop_target: Option<stacks::Target>,
    carry: Option<(ViewportId, transfer::Origin)>,
    membership: Option<(stacks::Target, Vec<PathBuf>, bool)>,
    trails: HashMap<u64, Trail>,
    prompt: Option<(ViewportId, Prompt)>,
    import_target: Option<reconnect::ImportTarget>,
    preview: Option<(ViewportId, preview::Preview)>,
    history: VecDeque<operations::Receipt>,
    journal: Option<journal::Journal>,
    storage: storage::Storage,
    job: Option<Receiver<Report>>,
}
#[derive(Clone)]
struct Dragged(u64, PathBuf);

fn file_size(bytes: u64) -> String {
    if bytes < 1024 {
        return format!("{bytes} Б");
    }
    for (i, name) in ["КБ", "МБ", "ГБ", "ТБ"].iter().enumerate() {
        let size = bytes as f64 / 1024f64.powi(i as i32 + 1);
        if size < 1024. || i == 3 {
            return format!("{size:.1} {name}");
        }
    }
    String::new()
}

pub fn sorted_menu(ui: &mut Ui, tab: &mut Tab, lib: &mut Library) {
    let mut update = false;
    for (key, title) in [
        (Sort::Manual, "Вручную"),
        (Sort::Name, "По имени"),
        (Sort::Modified, "По дате изменения"),
        (Sort::Type, "По типу"),
        (Sort::Size, "По размеру"),
    ] {
        if ui.selectable_label(tab.sort == key, title).clicked() {
            tab.sort = key;
            tab.descending = key == Sort::Modified;
            update = true;
        }
    }
    if tab.sort != Sort::Manual {
        ui.separator();
        update |= ui.checkbox(&mut tab.descending, "По убыванию").changed();
    }
    if update {
        lib.update(tab);
        ui.close();
    }
}

pub fn switch_tabs(ui: &mut Ui, p: &mut Panel, width: f32) {
    let ctrl = ui.input(|i| {
        if i.modifiers.ctrl && i.key_pressed(Key::Tab) {
            if i.modifiers.shift { -1 } else { 1 }
        } else {
            0
        }
    });
    let current = p.active;
    let n = p.tabs.len();
    if n == 0 {
        return;
    }
    let gap = 3.;
    let inner = (width - 6.).max(1.);
    let tab_width = ((inner - gap * (n - 1) as f32) / n as f32).clamp(74., 154.);
    let content = (tab_width * n as f32 + gap * (n - 1) as f32).min(inner);
    let area = ui.allocate_ui_with_layout(
        vec2(width.max(0.), 32.),
        egui::Layout::left_to_right(Align::Center),
        |ui| {
            ui.spacing_mut().item_spacing.x = gap;
            Frame::new()
                .fill(well(ui))
                .corner_radius(12)
                .inner_margin(3)
                .show(ui, |ui| {
                    ScrollArea::horizontal()
                        .id_salt(("tabs", p.id))
                        .max_width(content)
                        .auto_shrink([false, false])
                        .scroll_bar_visibility(scroll_area::ScrollBarVisibility::AlwaysHidden)
                        .show(ui, |ui| {
                            ui.horizontal(|ui| {
                                for (index, tab) in p.tabs.iter().enumerate() {
                                    let (rect, r) = ui
                                        .allocate_exact_size(vec2(tab_width, 26.), Sense::click());
                                    let active = current == index;
                                    if active || r.hovered() {
                                        ui.painter().rect_filled(
                                            rect,
                                            10,
                                            if active { raised(ui) } else { well(ui) },
                                        );
                                    }
                                    let font = if active {
                                        bold(12.5)
                                    } else {
                                        FontId::proportional(12.5)
                                    };
                                    let text =
                                        ellipsis(ui, &tab.name, font.clone(), tab_width - 12.);
                                    ui.painter().text(
                                        rect.center(),
                                        Align2::CENTER_CENTER,
                                        text,
                                        font,
                                        if active {
                                            ui.visuals().text_color()
                                        } else {
                                            quiet(ui)
                                        },
                                    );
                                    if r.clicked() {
                                        p.active = index;
                                    }
                                    if active && !ui.clip_rect().contains(rect.center()) {
                                        r.scroll_to_me(Some(Align::Center));
                                    }
                                    r.on_hover_cursor(CursorIcon::PointingHand)
                                        .on_hover_text(&tab.name);
                                }
                            });
                        });
                });
        },
    );
    let wheel = if area.response.contains_pointer() {
        ui.input(|i| {
            i.raw
                .events
                .iter()
                .find_map(|e| match e {
                    Event::MouseWheel { delta, .. } if delta.y != 0. => {
                        Some((-delta.y).signum() as i32)
                    }
                    _ => None,
                })
                .unwrap_or(0)
        })
    } else {
        0
    };
    if wheel != 0 || ctrl != 0 {
        p.active = (current as i32 + wheel + ctrl).rem_euclid(n as i32) as usize;
    }
}
fn paint_icon(ui: &Ui, lib: &mut Library, entry: &Entry, rect: Rect) {
    if let Some(id) = lib.icon(&entry.path) {
        ui.painter().image(
            id,
            rect,
            Rect::from_min_max(Pos2::ZERO, pos2(1., 1.)),
            Color32::WHITE,
        );
    } else {
        ui.painter().text(
            rect.center(),
            Align2::CENTER_CENTER,
            if entry.is_dir { FOLDER } else { "\u{e8a5}" },
            symbols(rect.width() * 0.72),
            quiet(ui),
        );
    }
}
fn move_to(tab: &mut Tab, rows: &[Entry], from: &Path, to: &Path) -> bool {
    if from == to {
        return false;
    }
    let (Some(start), Some(end)) = (
        rows.iter().position(|e| e.path == from),
        rows.iter().position(|e| e.path == to),
    ) else {
        return false;
    };
    let mut reordered: Vec<_> = rows.iter().map(|e| e.path.clone()).collect();
    let item = reordered.remove(start);
    reordered.insert(end, item);
    if tab.sort == Sort::Manual && !tab.order.is_empty() {
        // A popover only shows a subset of the folder. Splice its new order
        // into the same slots without losing unrelated files on dissolve.
        let members: std::collections::HashSet<_> = rows.iter().map(|e| &e.path).collect();
        let mut reordered = reordered.into_iter();
        for path in &mut tab.order {
            if members.contains(path)
                && let Some(next) = reordered.next()
            {
                *path = next;
            }
        }
        tab.order.extend(reordered);
    } else {
        tab.order = reordered;
    }
    tab.sort = Sort::Manual;
    tab.descending = false;
    true
}
impl FileView {
    pub fn busy(&mut self, lib: &mut Library) -> bool {
        self.complete(lib);
        self.job.is_some() || self.storage.busy()
    }

    pub fn new(value: &serde_json::Value) -> Self {
        Self {
            links: reconnect::Tracker::new(value),
            preferences: serde_json::from_value(value.get("preferences").unwrap_or(value).clone())
                .unwrap_or_default(),
            storage: storage::Storage::new(value),
            stack_settings: serde_json::from_value(value["stacks"].clone()).unwrap_or_default(),
            folders: serde_json::from_value(value["folders"].clone()).unwrap_or_default(),
            ..Default::default()
        }
    }
    pub fn value(&self) -> serde_json::Value {
        let mut data = serde_json::json!({"preferences":&self.preferences,"storage": &self.storage.token, "stacks": &self.stack_settings,"folders":&self.folders});
        if let Some(token) = &self.links.sealed {
            data["folder_links"] = token.clone().into();
        }
        data
    }
    pub fn set_profile(&mut self, path: &Path) {
        self.links.attach(path);
        let journal = journal::Journal::new(path, "file-history.dat");
        match journal.load_history(&mut self.history) {
            Ok(()) => self.journal = Some(journal),
            Err(e) => self.notice.set(e),
        }
    }
    fn actions(&mut self, ui: &mut Ui, item: &Entry) {
        let path = &item.path;
        if ui.button("Открыть").clicked() {
            self.notice.check(shell::open(path));
            ui.close();
        }
        if !item.is_dir && ui.button("Открыть с помощью…").clicked() {
            self.notice.check(shell::open_with(path));
            ui.close();
        }
        if ui.button("Показать в Проводнике").clicked() {
            self.notice.check(shell::reveal(path));
            ui.close();
        }
        if ui.button("Скопировать путь").clicked() {
            ui.ctx().copy_text(path.display().to_string());
            ui.close();
        }
        if ui.button("Свойства").clicked() {
            self.notice.check(shell::properties(path));
            ui.close();
        }
    }

    pub fn display(&mut self, ui: &mut Ui, lib: &mut Library, root: &mut Tab) {
        self.complete(lib);
        self.carry_event(ui);
        if self.job.is_some() || self.storage.busy() {
            ui.horizontal(|ui| {
                ui.spinner();
                ui.label("Обрабатываю файлы…");
            });
            return;
        }
        if self.dialog(ui, root) {
            return;
        }
        let mut trail = self.trails.remove(&root.id).unwrap_or_else(|| {
            let (group, explore) = self.preferences.get(&root.id).copied().unwrap_or_default();
            Trail {
                group,
                explore,
                options: self
                    .stack_settings
                    .get(&root.id)
                    .cloned()
                    .unwrap_or_default(),
                ..Default::default()
            }
        });
        let entering = trail.last_sort.is_none();
        trail.update(root);
        let mut nested = trail.stack.pop();
        let saved = nested.as_mut().and_then(|tab| {
            let key = tab
                .folder
                .strip_prefix(&root.folder)
                .ok()?
                .to_str()?
                .to_lowercase();
            let prior = self
                .folders
                .get_mut(&root.id)
                .and_then(|map| map.remove(&key));
            Some((
                key,
                navigation::FolderView::read(tab, &mut trail, prior, entering),
            ))
        });
        lib.nested(root.id, nested.as_ref());
        let at_root = nested.is_none();
        trail.route = saved.as_ref().map(|(key, _)| (root.id, key.clone()));
        let current = nested.as_mut().unwrap_or(root);
        let mut next = Step::Stay;
        self.folder(ui, lib, current, &mut trail, &mut next, at_root);
        trail.route = None;
        if let Some(tab) = nested {
            if let Some((key, previous)) = saved {
                self.folders
                    .entry(root.id)
                    .or_default()
                    .insert(key, previous.capture(&tab, &mut trail));
            }
            trail.stack.push(tab);
        }
        match next {
            Step::Back => trail.back(),
            Step::Home => {
                trail.stack.clear();
                trail.filter = None;
                trail.selected.clear();
            }
            Step::Enter(entry) => trail.enter(&entry),
            Step::Stay => {}
        }
        self.preferences
            .insert(root.id, (trail.group, trail.explore));
        if trail.options_changed {
            self.stack_settings.insert(root.id, trail.options.clone());
            trail.options_changed = false;
        }
        self.trails.insert(root.id, trail);
    }

    fn assign_drop(&mut self, target: stacks::Target, receipts: &[operations::Receipt]) {
        if let Some(key) = &target.relative {
            if let Some(folder) = self
                .folders
                .get_mut(&target.root)
                .and_then(|map| map.get_mut(key))
            {
                folder.options.append_confirmed(&target, receipts);
            }
        } else if let Some(settings) = self.stack_settings.get_mut(&target.root)
            && settings.append_confirmed(&target, receipts)
            && let Some(trail) = self.trails.get_mut(&target.root)
        {
            trail.options = settings.clone();
            trail.viewed = Default::default();
        }
    }

    fn accept_drop(&mut self, ui: &mut Ui, tab: &Tab, trail: &mut Trail, stack: bool) -> bool {
        if self.prompt.is_some() || self.job.is_some() {
            return false;
        }
        let (offer, dragging, captured) = drops::poll(ui.ctx(), tab);
        let offer = offer.or_else(|| {
            let files: Vec<_> = ui
                .input_mut(|i| std::mem::take(&mut i.raw.dropped_files))
                .into_iter()
                .map(|f| f.path().to_owned())
                .collect();
            (!files.is_empty()).then(|| Ok(Prompt::Transfer(files, tab.folder.clone())))
        });
        if let Some(item) = offer {
            match item {
                Ok(prompt) => {
                    if let Some(target) = captured {
                        self.prompt_target(ui, prompt, Some(target));
                    } else {
                        self.prompt_import(ui, tab, prompt);
                    }
                    let key = if stack {
                        trail.filter
                    } else {
                        trail.drop_stack.take()
                    };
                    self.drop_target = trail.options.target(tab, trail, key);
                }
                Err(e) => self.notice.set(e),
            }
            return true;
        }
        if dragging || ui.input(|i| !i.raw.hovered_files.is_empty()) {
            if !stack
                && trail.options.popup
                && !trail.stacks.is_empty()
                && drops::activity(ui.ctx()).0.is_some()
            {
                return false;
            }
            let r = ui.available_rect_before_wrap();
            ui.painter().rect_filled(r, 14, tint(ui));
            ring(ui, r, 14);
            ui.painter().text(
                r.center(),
                Align2::CENTER_CENTER,
                "Добавить файлы или вложения",
                bold(17.),
                accent(ui),
            );
            return true;
        }
        trail.drop_stack = None;
        false
    }

    fn folder(
        &mut self,
        ui: &mut Ui,
        lib: &mut Library,
        tab: &mut Tab,
        trail: &mut Trail,
        next: &mut Step,
        root: bool,
    ) {
        let id = ui.ctx().viewport_id();
        let preview = self.preview.as_ref().is_some_and(|(owner, view)| {
            *owner == id && view.path.parent() == Some(tab.folder.as_path())
        });
        if preview && let Some((_, view)) = &mut self.preview {
            let mut step = ui.input(|i| {
                i32::from(i.key_pressed(Key::ArrowRight)) - i32::from(i.key_pressed(Key::ArrowLeft))
            });
            let mut close = ui.input(|i| {
                i.key_pressed(Key::Space)
                    || i.key_pressed(Key::Escape)
                    || i.key_pressed(Key::Backspace)
            });
            ui.horizontal(|ui| {
                close |= glyph(ui, "\u{e72b}", "К файлам").clicked();
                if glyph(ui, "\u{e76b}", "Предыдущий файл    ←").clicked() {
                    step = -1;
                }
                if glyph(ui, "\u{e76c}", "Следующий файл    →").clicked() {
                    step = 1;
                }
                if glyph(ui, FOLDER, "Показать в Проводнике").clicked() {
                    self.notice.check(shell::reveal(&view.path));
                }
                ui.add(Label::new(RichText::new(name(&view.path)).font(bold(13.))).truncate())
                    .on_hover_text(view.path.display().to_string());
            });
            if close {
                self.preview = None;
            } else {
                if step != 0
                    && let Some(Ok(rows)) = lib.rows(tab.id)
                {
                    let visible = trail
                        .filter
                        .and_then(|key| trail.stacks.get(&key))
                        .unwrap_or(&rows);
                    if visible.len() > 1
                        && let Some(index) = visible.iter().position(|row| row.path == view.path)
                    {
                        let index = (index as i64 + i64::from(step))
                            .rem_euclid(visible.len() as i64)
                            as usize;
                        let entry = visible[index].clone();
                        trail.select(&entry, None, false);
                        self.selected = Some(entry.path.clone());
                        *view = preview::Preview::start(ui.ctx(), entry.path.clone());
                    }
                }
                view.render(ui);
            }
            return;
        }
        let keyboard = ui.input(|i| i.focused) && !ui.ctx().egui_wants_keyboard_input();
        if keyboard && ui.input(|i| i.key_pressed(Key::Escape)) {
            self.quicklook.close(ui.ctx());
        }
        let back = !root || trail.filter.is_some();
        if back && keyboard && ui.input(|i| i.key_pressed(Key::Backspace)) {
            *next = Step::Back;
            return;
        }
        let inline = trail.filter.is_some() && self.popup.is_none_or(|p| p.tab != tab.id);
        if self.accept_drop(ui, tab, trail, inline) {
            return;
        }
        let items = lib.rows(tab.id);
        if let Some(Ok(rows)) = &items {
            trail.sync(rows, root);
        }
        let open_menu =
            |this: &mut Self, ui: &mut Ui, lib: &mut Library, tab: &mut Tab, trail: &mut Trail| {
                ui.spacing_mut().item_spacing = vec2(6., 3.);
                this.new_menu(ui, tab);
                ui.separator();
                ui.menu_button("Вид", |ui| {
                    ui.selectable_value(&mut tab.list, false, "Значки");
                    ui.selectable_value(&mut tab.list, true, "Список");
                    ui.separator();
                    for (group, title) in [
                        (Groups::None, "Без автоматических стопок"),
                        (Groups::Type, "Стопки по типу"),
                        (Groups::Date, "Стопки по дате"),
                        (Groups::Created, "По дате создания"),
                        (Groups::Custom, "Свои стопки"),
                    ] {
                        if ui
                            .selectable_value(&mut trail.group, group, title)
                            .changed()
                        {
                            trail.filter = None;
                            trail.selected.clear();
                            ui.close();
                        }
                    }
                    ui.checkbox(&mut trail.explore, "Папки в Проводнике");
                });
                ui.menu_button("Параметры стопок", |ui| {
                    if trail.options.edit(ui, &mut trail.group) {
                        trail.options_changed = true;
                        trail.viewed = Default::default();
                        trail.filter = None;
                        trail.selected.clear();
                    }
                });
                ui.menu_button("Сортировка", |ui| sorted_menu(ui, tab, lib));
                if ui.button("Открыть папку").clicked() {
                    this.notice.check(shell::open(&tab.folder));
                    ui.close();
                }
                if ui.button("Обновить    F5").clicked() {
                    lib.update(tab);
                    ui.close();
                }
            };
        ui.horizontal(|ui| {
            ui.spacing_mut().item_spacing.x = 2.;
            if back && glyph(ui, "\u{e72b}", "Назад    Backspace").clicked() {
                *next = Step::Back;
            }
            if !root && glyph(ui, "\u{e80f}", "В начало вкладки").clicked() {
                *next = Step::Home;
            }
            ui.menu_button(RichText::new(ADD).font(symbols(14.)), |ui| {
                open_menu(self, ui, lib, tab, trail)
            })
            .response
            .on_hover_text("Создать, добавить, настроить вид и стопки");
            if !trail.selected.is_empty()
                && let Some(Ok(rows)) = &items
            {
                let label = if ui.available_width() > 310. {
                    "В Проводник"
                } else {
                    "↗"
                };
                let target = ui
                    .add(
                        Label::new(RichText::new(label).font(bold(12.5)).color(accent(ui)))
                            .sense(Sense::drag()),
                    )
                    .on_hover_cursor(CursorIcon::Grab)
                    .on_hover_text(
                        "Потяните отсюда в Проводник, чтобы скопировать выбранные файлы",
                    );
                if target.drag_started_by(PointerButton::Primary) {
                    let files = rows
                        .iter()
                        .filter(|item| trail.selected.contains(&item.path))
                        .map(|item| item.path.clone())
                        .collect::<Vec<_>>();
                    ui.ctx().stop_dragging();
                    self.notice.check(shell::drag_copy(&files));
                    lib.refresh();
                }
            }
            if trail.selected.len() > 1 {
                ui.menu_button(format!("Выбрано · {}", trail.selected.len()), |ui| {
                    if let Some(Ok(rows)) = &items {
                        let selected: Vec<_> = rows
                            .iter()
                            .filter(|e| trail.selected.contains(&e.path))
                            .map(|e| e.path.clone())
                            .collect();
                        if trail
                            .options
                            .menu(ui, &selected, trail.filter, &mut trail.stack_name)
                        {
                            trail.options_changed = true;
                            trail.viewed = Default::default();
                            trail.selected.clear();
                            trail.filter = None;
                        }
                        self.tools(ui, selected, &tab.folder);
                    }
                    if ui.button("Снять выбор").clicked() {
                        trail.selected.clear();
                        self.selected = None;
                        ui.close();
                    }
                });
            } else {
                let text = trail.filter.map_or_else(
                    || {
                        if !root {
                            tab.name.clone()
                        } else {
                            match trail.group {
                                Groups::None => "Файлы",
                                Groups::Type => "Стопки по типу",
                                Groups::Date => "Стопки по дате",
                                Groups::Created => "По дате создания",
                                Groups::Custom => "Свои стопки",
                            }
                            .to_owned()
                        }
                    },
                    |key| trail.options.title(key).to_owned(),
                );
                ui.add(
                    Label::new(RichText::new(text).font(bold(12.5)).color(quiet(ui))).truncate(),
                )
                .on_hover_text(tab.folder.display().to_string());
            }
        });
        let Some(items) = items else {
            ui.spinner();
            return;
        };
        let mut entries = match items {
            Ok(e) => e,
            Err(e) => {
                ui.label(e);
                if ui.button("Повторить").clicked() {
                    lib.update(tab);
                }
                return;
            }
        };
        drops::register_surface(
            ui,
            tab,
            trail,
            trail.filter.is_some() && !trail.options.popup,
        );
        let blank = ui.interact(
            ui.available_rect_before_wrap(),
            ui.scope_id().with(("blank", tab.id)),
            Sense::click(),
        );
        if blank.clicked() {
            trail.selected.clear();
            self.selected = None;
        }
        blank.context_menu(|ui| open_menu(self, ui, lib, tab, trail));
        if (trail.group != Groups::None || trail.options.manual()) && !entries.is_empty() {
            trail.sync(&entries, root);
            if trail.stacks.is_empty() {
                trail.filter = None;
                self.grid(ui, lib, tab, trail, next, &entries);
                return;
            }
            let stacks = &trail.stacks;
            if let Some(filter) = trail.filter
                && !trail.options.popup
            {
                if let Some(filtered) = stacks.get(&filter) {
                    entries = filtered.clone();
                } else {
                    trail.filter = None;
                    return;
                }
            } else {
                let popup = trail.filter.is_some();
                let native_hover = drops::activity(ui.ctx()).0;
                let now = std::time::Instant::now();
                let mut armed = false;
                ScrollArea::vertical()
                    .id_salt(("stacks", tab.id))
                    .show(ui, |ui| {
                        for (&key, rows) in stacks {
                            let (r, response) = ui.allocate_exact_size(
                                vec2(ui.available_width(), 43.),
                                Sense::click(),
                            );
                            drops::stack_zone(ui.ctx(), r.intersect(ui.clip_rect()), key);
                            if response.hovered() || (self.carry.is_some() && response.contains_pointer()) {
                                ui.painter().rect_filled(r, 12, well(ui));
                            }
                            for (idx, row) in rows.iter().take(3).enumerate().rev() {
                                paint_icon(
                                    ui,
                                    lib,
                                    row,
                                    Rect::from_center_size(
                                        r.left_center() + vec2(20. + idx as f32 * 7., 0.),
                                        Vec2::splat(24.),
                                    ),
                                );
                            }
                            let label =
                                ellipsis(ui, trail.options.title(key), bold(13.), r.width() - 114.);
                            ui.painter().text(
                                r.left_center() + vec2(55., 0.),
                                Align2::LEFT_CENTER,
                                label,
                                bold(13.),
                                ui.visuals().text_color(),
                            );
                            ui.painter().text(
                                r.right_center() - vec2(12., 0.),
                                Align2::RIGHT_CENTER,
                                rows.len().to_string(),
                                bold(13.),
                                accent(ui),
                            );
                            let over = trail.options.popup
                                && native_hover
                                    .is_some_and(|p| r.contains(p) && ui.clip_rect().contains(p));
                            if over {
                                ring(ui, r, 12);
                                armed = true;
                                trail.drop_stack = Some(key);
                                ui.ctx().request_repaint_after(Duration::from_millis(50));
                            }
                            if (over || response.clicked())
                                && trail.hover.open(
                                    response.clicked(),
                                    over.then_some(key),
                                    trail.filter,
                                    None,
                                    now,
                                )
                            {
                                trail.filter = Some(key);
                                trail.selected.clear();
                                if root
                                    && trail.options.popup
                                    && trail.options.separate
                                    && !ui.ctx().embed_viewports()
                                {
                                    self.popup = Some(
                                        stack_window::StackWindow::open(
                                            ui,
                                            tab.id,
                                            key,
                                            r,
                                            rows.len(),
                                            trail.options.columns,
                                            self.size,
                                        )
                                        .spring_loaded(!response.clicked()),
                                    );
                                }
                            }
                            if trail.options.is_manual(key) {
                                response.context_menu(|ui| {
                                    if trail.options.manage(ui, key) {
                                        trail.options_changed = true;
                                        trail.viewed = Default::default();
                                        trail.filter = None;
                                    }
                                });
                            }
                            response
                                .on_hover_cursor(CursorIcon::PointingHand)
                                .on_hover_text("Открыть стопку");
                        }
                        if !trail.loose.is_empty() {
                            if !stacks.is_empty() {
                                ui.separator();
                            }
                            let loose = trail.loose.clone();
                            let top = ui.cursor().min.y;
                            let h = 38.;
                            let start = ((ui.clip_rect().top() - top).max(0.) / h) as usize;
                            let end = (((ui.clip_rect().bottom() - top).max(0.) / h).ceil()
                                as usize)
                                .min(loose.len());
                            ui.add_space(start.min(loose.len()) as f32 * h);
                            ui.spacing_mut().item_spacing.y = 0.;
                            for entry in loose.iter().take(end).skip(start) {
                                let (r, response) = ui.allocate_exact_size(
                                    vec2(ui.available_width(), h),
                                    Sense::click_and_drag(),
                                );
                                if response.drag_started_by(PointerButton::Primary) {
                                    self.begin_carry(ui, tab, &trail.selected, &loose, entry, None);
                                }
                                if response.hovered() {
                                    ui.painter().rect_filled(r, 10, well(ui));
                                }
                                if trail.selected.contains(&entry.path) {
                                    ring(ui, r, 10);
                                }
                                paint_icon(
                                    ui,
                                    lib,
                                    entry,
                                    Rect::from_center_size(
                                        r.left_center() + vec2(21., 0.),
                                        Vec2::splat(24.),
                                    ),
                                );
                                ui.painter().text(
                                    r.left_center() + vec2(48., 0.),
                                    Align2::LEFT_CENTER,
                                    ellipsis(ui, &entry.name, bold(13.), r.width() - 56.),
                                    bold(13.),
                                    ui.visuals().text_color(),
                                );
                                if response.clicked() {
                                    if !ui.input(|i| i.modifiers.ctrl) {
                                        trail.selected.clear();
                                    }
                                    if !trail.selected.insert(entry.path.clone()) {
                                        trail.selected.remove(&entry.path);
                                    }
                                    self.selected = trail
                                        .selected
                                        .contains(&entry.path)
                                        .then(|| entry.path.clone());
                                }
                                if !ui.input(|i| i.modifiers.ctrl || i.modifiers.shift)
                                    && (response.double_clicked()
                                        || (self.single && response.clicked()))
                                {
                                    if entry.is_dir && !trail.explore {
                                        *next = Step::Enter(entry.clone());
                                    } else {
                                        self.notice.check(shell::open(&entry.path));
                                    }
                                }
                                response.context_menu(|ui| {
                                    self.actions(ui, entry);
                                    if trail.options.menu(
                                        ui,
                                        std::slice::from_ref(&entry.path),
                                        None,
                                        &mut trail.stack_name,
                                    ) {
                                        trail.options_changed = true;
                                        trail.viewed = Default::default();
                                        trail.selected.clear();
                                    }
                                    self.tools(ui, vec![entry.path.clone()], &tab.folder);
                                });
                                response.on_hover_text("Перетащите в стопку или другую панель. Действие потребует подтверждения.");
                            }
                            ui.add_space((loose.len() - end) as f32 * h);
                        }
                    });
                if !armed {
                    trail.hover = Default::default();
                    if native_hover.is_some() {
                        trail.drop_stack = None;
                    }
                }
                if self
                    .popup
                    .is_some_and(|p| p.tab == tab.id && Some(p.key) == trail.filter)
                {
                    return;
                }
                if popup && let Some(key) = trail.filter {
                    let Some(group) = trail.stacks.get(&key).cloned() else {
                        trail.filter = None;
                        return;
                    };
                    let viewport = ui.ctx().content_rect();
                    let cols = match trail.options.columns {
                        3 => 3,
                        5 => 5,
                        _ if group.len() > 9 => 5,
                        _ => 3,
                    };
                    let size = self.size.clamp(24., 60.);
                    let rows = group.len().div_ceil(cols).min(cols);
                    let area = vec2(
                        (cols as f32 * (size + 44.) + 12.).min((viewport.width() - 42.).max(122.)),
                        (rows as f32 * (size + 42.) + 8.).min((viewport.height() - 84.).max(85.)),
                    );
                    let mut open = true;
                    let mut frame = Frame::window(ui.style()).corner_radius(16).inner_margin(10);
                    if !trail.options.neutral {
                        frame = frame.fill(raised(ui));
                    }
                    let title = format!("{} · {}", trail.options.title(key), group.len());
                    let response = egui::Window::new(title)
                        .id(Id::unique(("file-stack", tab.id, key)))
                        .open(&mut open)
                        .collapsible(false)
                        .frame(frame)
                        .anchor(Align2::CENTER_CENTER, Vec2::ZERO)
                        .fixed_size(area)
                        .show(ui.ctx(), |ui| self.grid(ui, lib, tab, trail, next, &group));
                    if !open
                        || ui.input(|i| i.key_pressed(Key::Escape))
                        || response.is_some_and(|r| r.response.clicked_elsewhere())
                            && !egui::Popup::is_any_open(ui.ctx())
                    {
                        trail.back();
                    }
                }
                return;
            }
        }
        self.grid(ui, lib, tab, trail, next, &entries);
    }

    fn grid(
        &mut self,
        ui: &mut Ui,
        lib: &mut Library,
        tab: &mut Tab,
        trail: &mut Trail,
        next: &mut Step,
        entries: &[Entry],
    ) {
        if let Some(key) = trail.filter {
            if self.accept_drop(ui, tab, trail, true) {
                return;
            }
            if self
                .popup
                .is_some_and(|p| p.tab == tab.id && p.owner != ui.ctx().viewport_id())
            {
                drops::register_surface(ui, tab, trail, true);
            } else if trail.options.popup {
                // A window embedded in this panel overlays stack rows. Its
                // content takes priority without hiding the remaining rows.
                drops::stack_zone(
                    ui.ctx(),
                    ui.available_rect_before_wrap().intersect(ui.clip_rect()),
                    key,
                );
            }
        }
        if entries.is_empty() {
            ui.centered_and_justified(|ui| {
                ui.weak("Пусто. Добавьте файлы через «+» или перетащите их сюда.")
            });
            return;
        }
        let keyboard = ui.input(|i| i.focused) && !ui.ctx().egui_wants_keyboard_input();
        if keyboard && ui.input(|i| i.modifiers.ctrl && i.key_pressed(Key::A)) {
            trail.selected = entries.iter().map(|e| e.path.clone()).collect();
            self.selected = Some(entries[0].path.clone());
        }
        let popup = trail.filter.is_some() && trail.options.popup;
        let size = self.size.clamp(24., if popup { 60. } else { 72. });
        let list = tab.list && !popup;
        let w = (ui.available_width() - 9.).max(70.);
        let spacing = if w > 580. && !popup { 64. } else { 44. };
        let cols = if list {
            1
        } else if popup && matches!(trail.options.columns, 3 | 5) {
            trail
                .options
                .columns
                .min((w / 55.).floor().max(1.) as usize)
        } else {
            (w / (size + spacing)).floor().max(1.) as usize
        };
        let step = w / cols as f32;
        let h = if list { 38. } else { size + 42. };
        let idx = self
            .selected
            .as_ref()
            .and_then(|sel| entries.iter().position(|e| e.path == *sel));
        let mut scroll = None;
        if keyboard {
            let key = ui.input(|i| {
                [
                    Key::ArrowLeft,
                    Key::ArrowRight,
                    Key::ArrowDown,
                    Key::ArrowUp,
                    Key::Enter,
                    Key::Space,
                    Key::F2,
                ]
                .into_iter()
                .find(|k| i.key_pressed(*k))
            });
            if let Some(key) = key {
                if matches!(key, Key::Enter | Key::Space | Key::F2) {
                    if let Some(i) = idx {
                        let item = &entries[i];
                        match key {
                            Key::Space if ui.input(|i| i.modifiers.shift) => {
                                self.quicklook.toggle(ui.ctx(), &item.path)
                            }
                            Key::Space => self.show_preview(ui.ctx(), item.path.clone()),
                            Key::F2 => {
                                self.prompt(ui, Prompt::Rename(item.path.clone(), name(&item.path)))
                            }
                            _ if item.is_dir && !trail.explore => *next = Step::Enter(item.clone()),
                            _ => self.notice.check(shell::open(&item.path)),
                        }
                    }
                } else {
                    let delta = match key {
                        Key::ArrowLeft => -1,
                        Key::ArrowRight => 1,
                        Key::ArrowDown => cols as isize,
                        _ => -(cols as isize),
                    };
                    let i =
                        idx.map_or(0, |i| i.saturating_add_signed(delta).min(entries.len() - 1));
                    trail.select(&entries[i], None, false);
                    self.selected = Some(entries[i].path.clone());
                    self.quicklook.switch(ui.ctx(), &entries[i].path);
                    scroll = Some(i);
                }
            }
        }
        ui.spacing_mut().item_spacing = Vec2::ZERO;
        let mut area = ScrollArea::vertical()
            .id_salt(("grid", tab.id))
            .auto_shrink([false, false]);
        if let Some(i) = scroll {
            area = area.vertical_scroll_offset(
                ((i / cols) as f32 * h - ui.available_height() * 0.5).max(0.),
            );
        }
        area.show_rows(ui, h, entries.len().div_ceil(cols), |ui, range| {
            for row in range {
                let (line, _) = ui.allocate_exact_size(vec2(w, h), Sense::hover());
                for col in 0..cols {
                    let index = row * cols + col;
                    let Some(item) = entries.get(index) else {
                        break;
                    };
                    let rect =
                        Rect::from_min_size(line.min + vec2(step * col as f32, 0.), vec2(step, h))
                            .shrink(2.);
                    let r = ui.interact(
                        rect,
                        ui.scope_id().with((tab.id, index)),
                        Sense::click_and_drag(),
                    );
                    let selected = trail.selected.contains(&item.path);
                    if r.hovered() {
                        ui.painter().rect_filled(rect, 12, well(ui));
                    }
                    if selected || r.has_focus() {
                        ring(ui, rect, 12);
                    }
                    if list {
                        paint_icon(
                            ui,
                            lib,
                            item,
                            Rect::from_center_size(
                                rect.left_center() + vec2(20., 0.),
                                Vec2::splat(24.),
                            ),
                        );
                        let mut end = rect.right() - 9.;
                        if rect.width() > 350. {
                            ui.painter().text(
                                pos2(end, rect.center().y),
                                Align2::RIGHT_CENTER,
                                if item.is_dir {
                                    "Папка".into()
                                } else {
                                    file_size(item.size)
                                },
                                FontId::proportional(12.),
                                quiet(ui),
                            );
                            end -= 86.;
                        }
                        if rect.width() > 534.
                            && let Some(d) =
                                chrono::DateTime::from_timestamp(item.modified as i64, 0)
                        {
                            ui.painter().text(
                                pos2(end, rect.center().y),
                                Align2::RIGHT_CENTER,
                                d.with_timezone(&chrono::Local)
                                    .format("%d.%m.%Y   %H:%M")
                                    .to_string(),
                                FontId::proportional(12.),
                                quiet(ui),
                            );
                            end -= 140.;
                        }
                        let font = if selected {
                            bold(13.5)
                        } else {
                            FontId::proportional(13.5)
                        };
                        ui.painter().text(
                            rect.left_center() + vec2(41., 0.),
                            Align2::LEFT_CENTER,
                            ellipsis(ui, &item.name, font.clone(), end - rect.left() - 46.),
                            font,
                            ui.visuals().text_color(),
                        );
                    } else {
                        paint_icon(
                            ui,
                            lib,
                            item,
                            Rect::from_center_size(
                                rect.center_top() + vec2(0., 6. + size / 2.),
                                Vec2::splat(size),
                            ),
                        );
                        let font = if selected {
                            bold(12.5)
                        } else {
                            FontId::proportional(12.5)
                        };
                        let mut label = ellipsis(ui, &item.name, font.clone(), rect.width() - 8.);
                        if label != item.name
                            && let Some((first, last)) = item.name.rsplit_once(' ')
                            && first == ellipsis(ui, first, font.clone(), rect.width() - 8.)
                        {
                            label = format!(
                                "{}\n{}",
                                first,
                                ellipsis(ui, last, font.clone(), rect.width() - 8.)
                            );
                        }
                        ui.painter().text(
                            rect.center_top() + vec2(0., size + 7.),
                            Align2::CENTER_TOP,
                            label,
                            font,
                            ui.visuals().text_color(),
                        );
                    }
                    let mods = ui.input(|i| i.modifiers);
                    if r.clicked() || r.secondary_clicked() {
                        if !r.secondary_clicked() || !selected {
                            let range = if mods.shift {
                                idx.map(|start| &entries[start.min(index)..=start.max(index)])
                            } else {
                                None
                            };
                            trail.select(item, range, mods.ctrl);
                        }
                        self.selected = trail
                            .selected
                            .contains(&item.path)
                            .then(|| item.path.clone());
                        if r.clicked() && self.selected.is_some() {
                            if r.clicked_by(egui::PointerButton::Primary)&&!mods.ctrl&&!mods.shift&&!self.single{
                                self.quicklook.switch_clicked(ui.ctx(), &item.path);
                            }else{
                                self.quicklook.switch(ui.ctx(), &item.path);
                            }
                        }
                        r.surrender_focus();
                    }
                    if !mods.ctrl
                        && !mods.shift
                        && if self.single {
                            r.clicked()
                        } else {
                            r.double_clicked()
                        }
                    {
                        if item.is_dir && !trail.explore {
                            *next = Step::Enter(item.clone());
                        } else {
                            self.notice.check(shell::open(&item.path));
                        }
                    }
                    r.context_menu(|ui| {
                        ui.spacing_mut().item_spacing = vec2(6., 3.);
                        if trail.selected.len() <= 1 {
                            if item.is_dir && ui.button("Войти в папку").clicked() {
                                *next = Step::Enter(item.clone());
                                ui.close();
                            }
                            self.actions(ui, item);
                            ui.separator();
                        }
                        let paths = if trail.selected.len() > 1 {
                            entries
                                .iter()
                                .filter(|e| trail.selected.contains(&e.path))
                                .map(|e| e.path.clone())
                                .collect()
                        } else {
                            vec![item.path.clone()]
                        };
                        if trail
                            .options
                            .menu(ui, &paths, trail.filter, &mut trail.stack_name)
                        {
                            trail.options_changed = true;
                            trail.viewed = Default::default();
                            trail.selected.clear();
                            trail.filter = None;
                        }
                        self.tools(ui, paths, &tab.folder);
                    });
                    if r.drag_started_by(PointerButton::Primary) {
                        self.begin_carry(ui, tab, &trail.selected, entries, item, trail.filter);
                    }
                    r.dnd_set_drag_payload(Dragged(tab.id, item.path.clone()));
                    if let Some(payload) = r.dnd_hover_payload::<Dragged>()
                        && payload.0 == tab.id
                        && payload.1 != item.path
                    {
                        ring(ui, rect, 12);
                    }
                    if let Some(from) = r.dnd_release_payload::<Dragged>()
                        && from.0 == tab.id
                    {
                        if let Some(key) = trail.filter {
                            if trail.options.reorder(key, &from.1, &item.path) {
                                if tab.sort == Sort::Manual {
                                    if let Some(Ok(all)) = lib.rows(tab.id) {
                                        tab.order = all.iter().map(|e| e.path.clone()).collect();
                                    }
                                    if move_to(tab, entries, &from.1, &item.path) {
                                        lib.update(tab);
                                    }
                                }
                                trail.options_changed = true;
                                trail.viewed = Default::default();
                            }
                        } else {
                            if tab.sort == Sort::Manual {
                                tab.order = entries.iter().map(|e| e.path.clone()).collect();
                            }
                            if move_to(tab, entries, &from.1, &item.path) {
                                lib.update(tab);
                            }
                        }
                    }
                    r.on_hover_cursor(CursorIcon::PointingHand)
                        .on_hover_text(format!("{}\nПеретащите в другую стопку или панель. Действие потребует подтверждения.",item.path.display()));
                }
            }
        });
    }
    pub fn search_row(
        &mut self,
        ui: &mut Ui,
        lib: &mut Library,
        entry: &Entry,
        group: &str,
    ) -> Response {
        let (rect, res) = ui.allocate_exact_size(vec2(ui.available_width(), 44.), Sense::click());
        if res.hovered() {
            ui.painter().rect_filled(rect, 12, well(ui));
        }
        if res.has_focus() {
            ring(ui, rect, 12);
        }
        paint_icon(
            ui,
            lib,
            entry,
            Rect::from_center_size(rect.left_center() + vec2(22., 0.), Vec2::splat(28.)),
        );
        let font = bold(13.5);
        ui.painter().text(
            rect.left_center() + vec2(48., 0.),
            Align2::LEFT_CENTER,
            ellipsis(ui, &entry.name, font.clone(), rect.width() - 203.),
            font,
            ui.visuals().text_color(),
        );
        let f = FontId::proportional(12.);
        ui.painter().text(
            rect.right_center() - vec2(12., 0.),
            Align2::RIGHT_CENTER,
            ellipsis(ui, group, f.clone(), 134.),
            f,
            quiet(ui),
        );
        res.context_menu(|ui| self.actions(ui, entry));
        res.on_hover_cursor(CursorIcon::PointingHand)
            .on_hover_text(entry.path.display().to_string())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn keyboard_opens_subfolder_and_previews_without_changing_root() {
        use crate::model::{Layout as ModelLayout, Panel};
        let temp = tempfile::tempdir().unwrap();
        let child = temp.path().join("папка");
        std::fs::create_dir(&child).unwrap();
        for i in 0..4 {
            std::fs::write(temp.path().join(format!("тест{i}.txt")), "данные").unwrap();
        }
        std::fs::write(child.join("заметка.txt"), "образец").unwrap();
        std::fs::write(child.join("заметка2.txt"), "другой образец").unwrap();
        let mut root = Tab::new(temp.path().into());
        let layout = ModelLayout {
            panels: vec![Panel::new(root.clone())],
            ..Default::default()
        };
        let ctx = Context::default();
        crate::style::fonts(&ctx);
        crate::style::theme(&ctx, true);
        let mut lib = Library::new(&ctx);
        let mut view = FileView::default();
        let frame = |view: &mut FileView, lib: &mut Library, root: &mut Tab, key: Option<Key>| {
            let mut input = RawInput {
                screen_rect: Some(Rect::from_min_size(Pos2::ZERO, vec2(330., 230.))),
                focused: true,
                ..Default::default()
            };
            if let Some(key) = key {
                for pressed in [true, false] {
                    input.events.push(Event::Key {
                        key,
                        physical_key: None,
                        pressed,
                        repeat: false,
                        modifiers: Modifiers::NONE,
                    });
                }
            }
            lib.sync(&layout, &ctx);
            ctx.run_ui(input, |ui| view.display(ui, lib, root))
                .drop_without_applying_deltas();
        };
        let wait = |lib: &mut Library, view: &mut FileView, root: &mut Tab, id: u64| {
            for _ in 0..125 {
                frame(view, lib, root, None);
                if lib.rows(id).is_some() {
                    return;
                }
                std::thread::sleep(Duration::from_millis(8));
            }
            panic!("Не дождались содержимого папки");
        };
        let root_id = root.id;
        wait(&mut lib, &mut view, &mut root, root_id);
        frame(&mut view, &mut lib, &mut root, Some(Key::ArrowDown));
        assert_eq!(view.selected.as_ref(), Some(&child));
        frame(&mut view, &mut lib, &mut root, Some(Key::Enter));
        let nested = view.trails[&root_id].stack[0].id;
        wait(&mut lib, &mut view, &mut root, nested);
        assert_eq!(lib.rows(root_id).unwrap().unwrap()[0].path, child);
        frame(&mut view, &mut lib, &mut root, Some(Key::ArrowDown));
        frame(&mut view, &mut lib, &mut root, Some(Key::Space));
        assert_eq!(
            view.preview.as_ref().unwrap().1.path,
            child.join("заметка.txt")
        );
        frame(&mut view, &mut lib, &mut root, Some(Key::ArrowRight));
        assert_eq!(
            view.preview.as_ref().unwrap().1.path,
            child.join("заметка2.txt")
        );
        frame(&mut view, &mut lib, &mut root, Some(Key::ArrowLeft));
        assert_eq!(
            view.preview.as_ref().unwrap().1.path,
            child.join("заметка.txt")
        );
        frame(&mut view, &mut lib, &mut root, Some(Key::Escape));
        assert!(view.preview.is_none());
        let original_list = root.list;
        let nested_tab = view
            .trails
            .get_mut(&root_id)
            .unwrap()
            .stack
            .last_mut()
            .unwrap();
        nested_tab.list = !original_list;
        nested_tab.sort = Sort::Size;
        nested_tab.descending = true;
        frame(&mut view, &mut lib, &mut root, None);
        assert_eq!(
            root.list, original_list,
            "Подпапка не должна менять вид корневой вкладки"
        );
        frame(&mut view, &mut lib, &mut root, Some(Key::Backspace));
        assert!(view.trails[&root_id].stack.is_empty());
        let mut reopened = FileView::new(&view.value());
        frame(&mut reopened, &mut lib, &mut root, Some(Key::ArrowDown));
        frame(&mut reopened, &mut lib, &mut root, Some(Key::Enter));
        frame(&mut reopened, &mut lib, &mut root, None);
        let nested = &reopened.trails[&root_id].stack[0];
        assert_eq!(
            (nested.list, nested.sort, nested.descending),
            (!original_list, Sort::Size, true)
        );
        assert_eq!(root.folder, temp.path());
        let trail = view.trails.get_mut(&root_id).unwrap();
        trail.group = Groups::Type;
        trail.filter = Some((2, "Документы"));
        trail.options.columns = 3;
        trail.options_changed = true;
        frame(&mut view, &mut lib, &mut root, None);
        frame(&mut view, &mut lib, &mut root, Some(Key::ArrowDown));
        assert_eq!(view.selected, Some(temp.path().join("тест0.txt")));
        frame(&mut view, &mut lib, &mut root, Some(Key::Escape));
        assert_eq!(view.trails[&root_id].filter, None);
        assert_eq!(view.trails[&root_id].loose.len(), 1);
        let loaded = FileView::new(&view.value());
        assert_eq!(loaded.value(), view.value());
        assert!(loaded.trails.is_empty());
    }

    #[test]
    fn parity_manual_order_after_reordering_stack_members_and_dissolving() {
        let temp = tempfile::tempdir().unwrap();
        let mut tab = Tab::new(temp.path().into());
        tab.sort = Sort::Manual;
        for file in ["5.txt", "1.txt", "2.txt", "3.txt", "4.txt"] {
            let path = tab.folder.join(file);
            std::fs::write(&path, "1").unwrap();
            tab.order.push(path);
        }
        let mut options: stacks::Options = serde_json::from_value(serde_json::json!({
            "manual":[{"name":"Выбор","files":["2.txt","3.txt","4.txt"]}]
        }))
        .unwrap();
        let (stacks, _) = options.build(Groups::None, &tab.entries().unwrap());
        let (&key, rows) = stacks.first_key_value().unwrap();
        let (from, to) = (&rows[2].path, &rows[0].path);
        assert!(options.reorder(key, from, to));
        assert!(move_to(&mut tab, rows, from, to));
        let reloaded: Tab = serde_json::from_value(serde_json::to_value(tab).unwrap()).unwrap();
        let expected = ["5.txt", "1.txt", "4.txt", "2.txt", "3.txt"].map(|s| temp.path().join(s));
        assert_eq!(reloaded.order, expected);
        assert_eq!(
            reloaded
                .entries()
                .unwrap()
                .into_iter()
                .map(|e| e.path)
                .collect::<Vec<_>>(),
            expected
        );
    }

    #[test]
    fn order_is_local() {
        let rows: Vec<_> = ["a", "b", "c"]
            .iter()
            .map(|s| Entry {
                path: PathBuf::from(s),
                name: s.to_string(),
                created: 0,
                modified: 0,
                is_dir: false,
                size: 0,
            })
            .collect();
        let mut tab = Tab::new(PathBuf::new());
        assert!(move_to(&mut tab, &rows, &rows[0].path, &rows[2].path));
        assert_eq!(tab.order, ["b", "c", "a"].map(PathBuf::from));
        assert_eq!(tab.sort, Sort::Manual);
        assert!(!move_to(
            &mut tab,
            &rows,
            Path::new("absent"),
            Path::new("a")
        ));
    }
}
