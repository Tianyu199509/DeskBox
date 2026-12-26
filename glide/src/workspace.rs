use crate::{
    extras::Extras,
    files::{self, FileView},
    library::Library,
    model::{Layout, Panel, Tab},
    organize::Organizer,
    shell,
    style::*,
    weather::Weather,
    widgets::{Key as WindowKey, Pin, Tool},
};
use eframe::egui::{self, ViewportCommand as V, *};
use std::path::PathBuf;
#[derive(Clone, Copy, PartialEq, Eq)]
pub enum Page {
    Group(u64),
    Tool(Tool),
    Settings,
    Rules,
}
pub(crate) enum Dialog {
    Rename(u64, String),
    Detach(u64),
    Restore(Box<crate::backup::Restore>),
    Panels(Vec<Panel>),
    PanelReview {
        rows: Vec<Panel>,
        previous: Vec<u8>,
        replace: bool,
    },
    Mixed(Box<crate::migration::mixed::Preview>),
    Migrate(serde_json::Value, usize, usize),
    Remove(u64),
}

pub struct Desk {
    pub layout: Layout,
    pub lib: Library,
    pub files: FileView,
    pub page: Page,
    pub instances: Vec<crate::instances::Instance>,
    pub pins: Vec<Pin>,
    pub drop_group: crate::groups::DropGroup,
    pub groups: crate::groups::Groups,
    pub visible: bool,
    pub raised: bool,
    pub restored: bool,
    pub start_search: bool,
    pub has_tray: bool,
    pub key_editor: crate::hotkeys::Editor,
    pub error: String,
    pub tools: Extras,
    pub weather: Weather,
    pub glance: crate::glance::Glance,
    rules: Organizer,
    pub path: PathBuf,
    logo: TextureHandle,
    pub query: String,
    pub quick: Option<bool>,
    pub paste_to: Option<crate::platform::PasteTarget>,
    pub quick_query: String,
    pub quick_focus: bool,
    pub search: crate::search::Search,
    pub studio: crate::studio::Studio,
    pub options: crate::settings::Options,
    pub display: crate::displays::Displays,
    pub system: crate::desktop::Desktop,
    pub backup: crate::backup::Backup,
    pub(crate) import_job: crate::import_job::Job,
    pub(crate) notifications: crate::activation::Notifications,
    pub health: crate::diagnostics::Diagnostics,
    pub alert: Option<String>,
    pub alert_owner: Option<u64>,
    pub(crate) task_summary: Option<crate::extras::DueBatch>,
    pub timer_notice: Option<crate::studio::TimerNotice>,
    pub settings_page: usize,
    pub open_preferences: bool,
    pub stage: crate::bridge::Inbox,
    pub bar: [f32; 2],

    pub(crate) dialog: Option<Dialog>,
}
fn journal_unchanged(
    current: &serde_json::Value,
    staged: &serde_json::Value,
    tasks: usize,
    notes: usize,
) -> bool {
    [("tasks", tasks), ("notes", notes)]
        .into_iter()
        .all(|(key, count)| {
            if count == 0 {
                return true;
            }
            let (Some(before), Some(after)) = (current[key].as_array(), staged[key].as_array())
            else {
                return false;
            };
            after.len().checked_sub(count) == Some(before.len()) && after.starts_with(before)
        })
}

fn read_pins(data: &serde_json::Value) -> Vec<Pin> {
    let mut seen = std::collections::HashSet::new();
    data["pins"]
        .as_array()
        .into_iter()
        .flatten()
        .filter_map(|item| serde_json::from_value::<Pin>(item.clone()).ok())
        .filter(|p| {
            p.x.abs() <= 100000.
                && p.y.abs() <= 100000.
                && (1.0..=8192.).contains(&p.w)
                && (1.0..=8192.).contains(&p.h)
                && seen.insert(p.tool)
        })
        .collect()
}
fn first(layout: &Layout) -> Page {
    layout
        .panels
        .first()
        .map_or(Page::Settings, |p| Page::Group(p.id))
}
impl Desk {
    pub fn new(ctx: &Context, layout: Layout, path: PathBuf) -> Self {
        let logo = ctx.load_texture(
            "Glide",
            ColorImage::from_rgba_unmultiplied([128, 128], &crate::platform::logo().rgba),
            TextureOptions::LINEAR,
        );
        let data = &layout.extras;
        let mut files = FileView::new(&data["files"]);
        files.set_profile(&path);
        let mut rules = Organizer::new(&data["organizer"]);
        rules.set_profile(&path);
        let backup = crate::backup::Backup::from_extras(data, &path);
        let mut tools = Extras::new(data);
        tools.set_profile(&path);
        let mut desk = Self {
            page: first(&layout),
            logo,
            instances: crate::instances::Instance::read(&data["instances"], &path),
            path,
            lib: Library::new(ctx),
            files,
            paste_to: None,
            quick: None,
            quick_query: String::new(),
            quick_focus: false,
            search: Default::default(),
            studio: crate::studio::Studio::new(&data["studio"]),
            options: crate::settings::Options::read(data, ctx, layout.dark),
            display: crate::displays::Displays::new(&data["screens"]),
            backup,
            import_job: Default::default(),
            notifications: Default::default(),
            health: Default::default(),
            system: Default::default(),
            alert: None,
            alert_owner: None,
            task_summary: None,
            timer_notice: None,
            settings_page: 0,
            open_preferences: false,
            stage: Default::default(),
            bar: serde_json::from_value(data["bar"].clone()).unwrap_or([120., 72.]),
            tools,
            glance: serde_json::from_value(data["glance"].clone()).unwrap_or_default(),
            weather: Weather::new(&data["weather"]),
            rules,
            pins: read_pins(data),
            drop_group: Default::default(),
            groups: crate::groups::Groups::read(&data["groups"]),
            visible: data["visible"].as_bool().unwrap_or(false),
            raised: false,
            restored: false,
            start_search: false,
            has_tray: false,
            key_editor: Default::default(),
            query: String::new(),
            error: String::new(),
            dialog: None,
            layout,
        };
        // The first timer tick can be nearly a second after opening a profile.
        // Never paint a spurious free day while the task list is already populated.
        desk.refresh_agenda();
        desk
    }
    fn refresh_agenda(&mut self) {
        let mut agenda = Vec::new();
        self.tools.agenda(&mut agenda, "Задачи");
        for instance in &self.instances {
            instance.agenda(&mut agenda);
        }
        self.glance.agenda = crate::glance::sorted(agenda);
        for instance in &mut self.instances {
            instance.apply_agenda(&self.glance.agenda);
        }
    }
    pub fn persist_extras(&mut self) {
        let mut v = self.tools.value();
        v["instances"] = self
            .instances
            .iter()
            .map(|r| r.save())
            .collect::<Vec<_>>()
            .into();
        v["pins"] = serde_json::json!(self.pins);
        v["groups"] = serde_json::json!(self.groups);
        v["visible"] = self.visible.into();
        v["organizer"] = self.rules.value();
        v["weather"] = self.weather.value();
        v["glance"] = serde_json::json!(self.glance);
        v["bar"] = serde_json::json!(self.bar);
        v["files"] = self.files.value();
        v["studio"] = self.studio.value();
        v["options"] = serde_json::json!(self.options);
        v["screens"] = self
            .display
            .value(&self.layout, &self.pins, &self.instances, self.bar);
        self.backup.persist_retention(&mut v);
        self.layout.extras = v;
    }
    pub fn show_manager(&mut self, ctx: &Context) {
        for command in [V::Visible(true), V::Minimized(false), V::Focus] {
            ctx.send_viewport_cmd_to(ViewportId::ROOT, command);
        }
    }
    pub fn go(&mut self, page: Page) {
        if self.page == Page::Tool(Tool::Studio)
            && page != self.page
            && !self.pins.iter().any(|p| p.tool == Tool::Studio)
        {
            self.studio.disconnect_bin();
        }
        self.query.clear();
        self.page = page;
        self.files.selected = None;
    }
    pub fn tick(&mut self, ctx: &Context, tick: bool) {
        self.poll_import(ctx);
        self.groups
            .normalize(&self.layout, &self.pins, &self.instances);
        if tick {
            self.system.maintenance.tick();
            self.observe_desktop_layer();
            self.tools.tick();
            self.studio.advance_timers();
            for r in &mut self.instances {
                r.tick();
            }
            self.refresh_agenda();
            let now = chrono::Local::now();
            self.poll_task_alert(now.naive_local(), Some(now.naive_utc()));
            if self.alert.is_none() {
                let notice = self.studio.timer_notice().map(|n| (None, n)).or_else(|| {
                    self.instances.iter_mut().find_map(|r| {
                        let id = r.id;
                        r.studio_mut()?.timer_notice().map(|n| (Some(id), n))
                    })
                });
                if let Some((owner, notice)) = notice {
                    notice.play();
                    self.alert = Some(notice.message.clone());
                    self.alert_owner = owner;
                    self.timer_notice = Some(notice);
                }
            }
            if self.options.screen_memory && !crate::testing() {
                self.display.poll(
                    &mut self.layout,
                    &mut self.pins,
                    &mut self.instances,
                    &mut self.bar,
                );
            }
            self.stage.poll(self.path.parent().unwrap());
            if self.options.auto_backup {
                self.backup.schedule(&self.path);
            }
            self.backup.clock.tick(&self.path);
            self.weather.poll();
            let mut frame = crate::studio::HostFrame::new(&mut self.tools, &self.weather, ctx);
            frame.update(&mut self.studio);
            for r in &mut self.instances {
                if let Some(studio) = r.studio_mut() {
                    frame.update(studio);
                }
            }
            if frame.open_search {
                self.quick = Some(false);
                self.quick_query.clear();
                self.quick_focus = true;
            }
            self.rules.tick();
        }
        self.lib.previews(self.options.previews);
        self.files.size = self.layout.icon_size;
        self.files.single = self.layout.single_click;
        self.files
            .poll(&mut self.layout, &mut self.lib, &mut self.rules);
        if self.lib.sync(&self.layout, ctx) && self.visible {
            for panel in &self.layout.panels {
                if panel.visible {
                    ctx.request_repaint_of(WindowKey::Panel(panel.id).id());
                }
            }
        }
    }
    pub fn pick(&mut self, group: Option<u64>) {
        let Some(folder) = rfd::FileDialog::new()
            .set_title("Подключить папку")
            .pick_folder()
        else {
            return;
        };
        self.add(folder, group);
    }
    pub fn add(&mut self, folder: PathBuf, group: Option<u64>) {
        let t = Tab::new(folder);
        self.lib.update(&t);
        let id = if let Some(panel) = self.layout.panels.iter_mut().find(|p| Some(p.id) == group) {
            panel.tabs.push(t);
            panel.active = panel.tabs.len() - 1;
            panel.id
        } else {
            let mut panel = Panel::new(t);
            let offset = 26. * (self.layout.panels.len() % 10) as f32;
            panel.x += offset;
            panel.y += offset;
            let id = panel.id;
            self.layout.panels.push(panel);
            id
        };
        self.go(Page::Group(id));
    }
    fn sidebar(&mut self, ui: &mut Ui) {
        egui::Panel::left("sidebar")
            .exact_size(216.)
            .resizable(false)
            .frame(Frame::new().inner_margin(Margin::symmetric(14, 15)))
            .show(ui, |ui| {
                ui.horizontal(|ui| {
                    ui.add_space(1.);
                    ui.image((self.logo.id(), vec2(32., 32.)));
                    ui.add_space(2.);
                    ui.label(RichText::new("Glide Rust").font(bold(17.)));
                });
                ui.add_space(11.);
                let bottom = ui.max_rect().bottom();
                let height = (bottom - ui.cursor().top() - 94.).max(80.);
                ScrollArea::vertical()
                    .id_salt("navigation")
                    .max_height(height)
                    .auto_shrink([false, false])
                    .show(ui, |ui| {
                        ui.spacing_mut().item_spacing.y = 3.;
                        ui.horizontal(|ui| {
                            ui.add_space(8.);
                            caption(ui, "ПАНЕЛИ");
                            ui.with_layout(egui::Layout::right_to_left(Align::Center), |ui| {
                                if glyph(ui, ADD, "Подключить папку в новой панели").clicked()
                                {
                                    self.pick(None);
                                }
                            });
                        });
                        let mut next = None;
                        for panel in &self.layout.panels {
                            let page = Page::Group(panel.id);
                            let name = &panel.tabs[0].name;
                            let badge = if !panel.visible {
                                "—".into()
                            } else if panel.tabs.len() > 1 {
                                panel.tabs.len().to_string()
                            } else {
                                String::new()
                            };
                            if nav(
                                ui,
                                name,
                                FOLDER,
                                &badge,
                                self.page == page && self.query.is_empty(),
                            )
                            .on_hover_text(
                                panel
                                    .tabs
                                    .iter()
                                    .map(|t| t.name.as_str())
                                    .collect::<Vec<_>>()
                                    .join("  ·  "),
                            )
                            .clicked()
                            {
                                next = Some(page);
                            }
                        }
                        if let Some(p) = next {
                            self.go(p);
                        }
                        ui.add_space(12.);
                        ui.horizontal(|ui| {
                            ui.add_space(8.);
                            caption(ui, "ВИДЖЕТЫ");
                        });
                        ui.add_space(5.);
                        for tool in Tool::ALL {
                            let page = Page::Tool(tool);
                            if nav(
                                ui,
                                tool.name(),
                                tool.icon(),
                                if self.pins.iter().any(|w| w.tool == tool) {
                                    "•"
                                } else {
                                    ""
                                },
                                self.page == page && self.query.is_empty(),
                            )
                            .clicked()
                            {
                                self.go(page);
                            }
                        }
                    });
                ui.add_space((bottom - ui.cursor().top() - 85.).max(0.));
                ui.separator();
                ui.spacing_mut().item_spacing.y = 3.;
                for (name, icon, page) in [
                    ("Сортировка", "\u{e8b5}", Page::Rules),
                    ("Настройки", PREFS, Page::Settings),
                ] {
                    if nav(
                        ui,
                        name,
                        icon,
                        "",
                        self.page == page && self.query.is_empty(),
                    )
                    .clicked()
                    {
                        self.go(page);
                    }
                }
            });
    }
    fn toolbar(&mut self, ui: &mut Ui) {
        ui.horizontal(|ui| {
            let rest = if self.has_tray { 242. } else { 200. };
            let width = (ui.available_width() - rest).max(185.);
            Frame::new()
                .fill(layer(ui))
                .corner_radius(10)
                .inner_margin(Margin::symmetric(11, 4))
                .show(ui, |ui| {
                    ui.set_width(width - 22.);
                    ui.label(RichText::new(SEARCH).font(symbols(16.)).color(quiet(ui)));
                    let input = ui.add(
                        TextEdit::singleline(&mut self.query)
                            .hint_text("Поиск по вкладкам и записям      Ctrl + F")
                            .font(FontId::proportional(15.))
                            .desired_width((width - 93.).max(80.))
                            .frame(Frame::NONE)
                            .align(Align2::LEFT_CENTER),
                    );
                    if self.start_search || ui.input_mut(|i| i.consume_key(Modifiers::CTRL, Key::F))
                    {
                        input.request_focus();
                        self.start_search = false;
                    }
                    if !self.query.is_empty() && glyph(ui, CLOSED, "Очистить поиск").clicked()
                    {
                        self.query.clear();
                    }
                });
            ui.with_layout(egui::Layout::right_to_left(Align::Center), |ui| {
                if self.has_tray && glyph(ui, "\u{e921}", "Скрыть главное окно в трей").clicked()
                {
                    ui.ctx().send_viewport_cmd(V::Visible(false));
                }
                if glyph(ui, "\u{e74a}", "Поверх окон").clicked() {
                    self.reveal(ui.ctx());
                }
                if primary(
                    ui,
                    if self.visible {
                        "Скрыть панели"
                    } else {
                        "Показать панели"
                    },
                )
                .clicked()
                {
                    self.toggle(ui.ctx());
                }
            });
        });
        if !self.error.is_empty() {
            ui.colored_label(accent(ui), &self.error);
        }
        if self.raised {
            ui.horizontal(|ui| {
                ui.label("Панели поверх окон");
                if ui.button("Вернуть на рабочий стол").clicked() {
                    self.reveal(ui.ctx());
                }
            });
        }
        ui.add_space(10.);
    }
    pub fn manager(&mut self, ui: &mut Ui) {
        self.background(ui);
        if ui.input_mut(|i| i.consume_key(Modifiers::NONE, Key::F5)) {
            self.lib.refresh();
        }
        if self.dialog.is_none() && ui.input(|i| i.key_pressed(Key::Escape)) {
            if !self.query.is_empty() {
                self.query.clear();
            } else if self.raised {
                self.reveal(ui.ctx());
            }
        }
        self.sidebar(ui);
        CentralPanel::default()
            .frame(
                Frame::new()
                    .fill(ui.visuals().panel_fill)
                    .inner_margin(Margin::symmetric(24, 20)),
            )
            .show(ui, |ui| {
                self.toolbar(ui);
                if self.page != Page::Tool(Tool::Studio)
                    && self.stage.pending()
                    && ui.button("Проверить запрос в студии").clicked()
                {
                    self.go(Page::Tool(Tool::Studio));
                }
                if !self.query.trim().is_empty() {
                    self.results(ui, false);
                    return;
                }
                match self.page {
                    Page::Group(id) => self.group(ui, id),
                    Page::Rules => {
                        ScrollArea::vertical()
                            .id_salt("organize")
                            .show(ui, |ui| self.rules.ui(ui, &self.layout))
                            .inner
                    }
                    Page::Tool(t) => self.feature(ui, t),
                    Page::Settings => self.settings(ui),
                }
            });
        self.modal(ui.ctx());
        self.files.notice.paint(ui);
    }
    fn feature(&mut self, ui: &mut Ui, t: Tool) {
        let index = self.pins.iter().position(|p| p.tool == t);
        ui.horizontal(|ui| {
            title(ui, t.name());
            ui.with_layout(egui::Layout::right_to_left(Align::Center), |ui| {
                if ui
                    .button(if index.is_some() {
                        "Снять с рабочего стола"
                    } else {
                        "На рабочий стол"
                    })
                    .clicked()
                {
                    if let Some(i) = index {
                        self.disconnect_window_bins(WindowKey::Tool(t));
                        self.pins.remove(i);
                    } else {
                        self.pins.push(Pin::new(t, self.pins.len()));
                        self.visible = true;
                    }
                }
                self.group_menu(ui, t);
                self.instance_menu(ui, t);
            });
        });
        ui.add_space(8.);
        Frame::new()
            .fill(layer(ui))
            .corner_radius(14)
            .inner_margin(18)
            .show(ui, |ui| {
                ui.set_min_size(ui.available_size());
                if t == Tool::Studio {
                    self.stage.requests_ui(
                        ui,
                        &mut self.tools,
                        &mut self.studio,
                        &mut self.instances,
                    );
                    if let Some(draft) = self.stage.ui(ui) {
                        match self.studio.preview(&draft) {
                            Ok(()) => self.files.notice.set("Проверьте виджет перед применением"),
                            Err(e) => self.files.notice.set(e),
                        }
                    }
                    self.studio.ui(ui);
                } else {
                    self.tool_ui(ui, t);
                }
            });
    }
    fn group(&mut self, ui: &mut Ui, id: u64) {
        let groups: Vec<_> = self
            .layout
            .panels
            .iter()
            .filter(|p| p.id != id)
            .map(|p| (p.id, p.tabs[0].name.clone()))
            .collect();
        let mut destination = None;
        let Some(p) = self.layout.panels.iter_mut().find(|p| p.id == id) else {
            self.page = first(&self.layout);
            return;
        };
        let mut add = false;
        let old = (
            p.active,
            p.tabs[p.active].list,
            p.collapsed,
            p.locked,
            p.visible,
        );
        let tab = &mut p.tabs[p.active];
        let count = self
            .lib
            .rows(tab.id)
            .and_then(Result::ok)
            .map_or_else(|| "…".into(), |rows| rows.len().to_string());
        ui.horizontal(|ui| {
            let label = ellipsis(ui, &tab.name, bold(24.), ui.available_width() - 265.);
            title(ui, &label);
            Frame::new()
                .fill(tint(ui))
                .corner_radius(7)
                .inner_margin(Margin::symmetric(8, 3))
                .show(ui, |ui| {
                    ui.label(RichText::new(count).font(bold(14.)).color(accent(ui)));
                });
            ui.with_layout(egui::Layout::right_to_left(Align::Center), |ui| {
                if glyph(ui, ADD, "Добавить вкладку с папкой").clicked() {
                    add = true;
                }
                if glyph(
                    ui,
                    if p.visible { EYE } else { "\u{ed1a}" },
                    "Видимость на рабочем столе",
                )
                .clicked()
                {
                    p.visible = !p.visible;
                }
                if glyph(
                    ui,
                    if tab.list { GRID } else { LIST },
                    if tab.list {
                        "Значки"
                    } else {
                        "Список"
                    },
                )
                .clicked()
                {
                    tab.list = !tab.list;
                }
                ui.menu_button(RichText::new(SORT).font(symbols(15.)), |ui| {
                    files::sorted_menu(ui, tab, &mut self.lib)
                })
                .response
                .on_hover_text("Порядок файлов");
                if glyph(ui, FOLDER, "Открыть папку в Проводнике").clicked()
                {
                    self.files.notice.check(shell::open(&tab.folder));
                }
            });
        });
        let path = tab.folder.display().to_string();
        ui.add(Label::new(RichText::new(&path).color(quiet(ui)).size(14.)).truncate())
            .on_hover_text(path);
        ui.add_space(9.);
        ui.horizontal(|ui| {
            let width = ui.available_width() - 49.;
            files::switch_tabs(ui, p, width);
            let tab_id = p.tabs[p.active].id;
            ui.with_layout(egui::Layout::right_to_left(Align::Center), |ui| {
                ui.menu_button(RichText::new(MORE).font(symbols(16.)), |ui| {
                    if ui.button("Переименовать вкладку").clicked() {
                        self.dialog = Some(Dialog::Rename(tab_id, p.tabs[p.active].name.clone()));
                        ui.close();
                    }
                    if p.tabs.len() > 1 && ui.button("В отдельную панель").clicked()
                    {
                        self.dialog = Some(Dialog::Detach(id));
                        ui.close();
                    }
                    if !groups.is_empty() {
                        ui.menu_button("Перенести вкладку в…", |ui| {
                            for (group, title) in &groups {
                                if ui.button(title).clicked() {
                                    destination = Some(*group);
                                    ui.close();
                                }
                            }
                        });
                    }
                    if self.options.screen_memory {
                        ui.menu_button("Дисплей панели", |ui| {
                            for (binding, label, selected) in self.display.panel_choices(p.id) {
                                if ui.selectable_label(selected, label).clicked() {
                                    if self.display.bind_panel(p, binding) {
                                        ui.ctx().request_repaint_of(WindowKey::Panel(p.id).id());
                                    }
                                    ui.close();
                                }
                            }
                        });
                    }
                    ui.checkbox(&mut p.locked, "Закрепить положение");
                    ui.checkbox(&mut p.collapsed, "Свернуть до заголовка");
                    if ui.button("Вернуть панель в центр").clicked() {
                        let s =
                            ui.input(|i| i.viewport().monitor_size.unwrap_or(vec2(1280., 720.)));
                        p.w = p.w.clamp(290., s.x.max(290.));
                        p.h = p.h.clamp(150., s.y.max(150.));
                        p.x = (s.x - p.w) * 0.5;
                        p.y = (s.y - p.h) * 0.5;
                        ui.close();
                    }
                    ui.separator();
                    if ui.button("Отключить вкладку…").clicked() {
                        self.dialog = Some(Dialog::Remove(tab_id));
                        ui.close();
                    }
                })
                .response
                .on_hover_text("Параметры вкладки и панели");
            });
        });
        ui.add_space(5.);
        let height = (ui.available_height() - 35.).max(60.);
        Frame::new()
            .fill(layer(ui))
            .corner_radius(14)
            .inner_margin(12)
            .show(ui, |ui| {
                ui.set_height((height - 24.).max(40.));
                ui.set_width(ui.available_width());
                self.files.display(ui, &mut self.lib, &mut p.tabs[p.active]);
            });
        ui.horizontal(|ui| {
            ui.label(
                RichText::new("Перетащите файлы сюда · Пробел для просмотра")
                    .size(13.)
                    .color(quiet(ui)),
            );
            ui.with_layout(egui::Layout::right_to_left(Align::Center), |ui| {
                if glyph(ui, "\u{e72c}", "Обновить    F5").clicked() {
                    self.lib.refresh();
                }
                ui.label(
                    RichText::new(if p.visible && self.visible {
                        "На рабочем столе"
                    } else if p.visible {
                        "Предпросмотр"
                    } else {
                        "Скрыта"
                    })
                    .size(13.)
                    .color(quiet(ui)),
                );
            });
        });
        if old
            != (
                p.active,
                p.tabs[p.active].list,
                p.collapsed,
                p.locked,
                p.visible,
            )
            && self.visible
        {
            ui.ctx().request_repaint_of(WindowKey::Panel(id).id());
        }
        if let Some(group) = destination {
            let tab = p.tabs.remove(p.active);
            p.active = p.active.min(p.tabs.len().saturating_sub(1));
            self.layout.panels.retain(|p| !p.tabs.is_empty());
            let to = self
                .layout
                .panels
                .iter_mut()
                .find(|p| p.id == group)
                .unwrap();
            to.tabs.push(tab);
            to.active = to.tabs.len() - 1;
            self.go(Page::Group(group));
            ui.ctx().request_repaint();
        } else if add {
            self.pick(Some(id));
        }
    }

    // The parser stages an additive delta. Existing instances keep their live
    // timers, drafts, workers and grants. Only newly imported windows start cold.
    fn apply_mixed(&mut self, preview: crate::migration::mixed::Preview) -> Result<(), String> {
        if !self.error.is_empty() || self.tools.journal_snapshot().is_err() {
            return Err("Сначала восстановите текущий профиль Glide Rust.".into());
        }
        if self.files.busy(&mut self.lib) || self.rules.busy() {
            return Err(
                "Завершите файловые операции и отключите автосортировку перед импортом.".into(),
            );
        }
        self.persist_extras();
        let previous = &self.layout;
        let merged = preview.confirm(previous)?;
        let count = |data: &Layout, k: &str| data.extras[k].as_array().map_or(0, Vec::len);
        let added_notes = count(&merged, "notes").saturating_sub(count(previous, "notes"));
        let rows = merged.extras["instances"]
            .as_array()
            .ok_or("Нет списка окон")?;
        let new = rows
            .get(self.instances.len()..)
            .ok_or("Список окон изменился")?;
        let extra =
            crate::instances::Instance::read(&serde_json::Value::Array(new.to_vec()), &self.path);
        let pins = read_pins(&merged.extras);
        if extra.len() != new.len() || pins.len() != count(&merged, "pins") {
            return Err("Не удалось перенести все выбранные окна.".into());
        }
        let groups = crate::groups::Groups::read(&merged.extras["groups"]);
        let first_added = merged.panels.get(previous.panels.len()).map(|p| p.id);
        crate::backup::save_previous(&self.path, previous)?;
        crate::model::save(&self.path, &merged)?;
        if added_notes > 0 {
            // Preview::confirm validated the journal and the append count above.
            self.tools.merge_journal(&merged.extras, 0, added_notes)?;
        }
        self.instances.extend(extra);
        self.refresh_agenda();
        self.groups = groups;
        self.pins = pins;
        self.layout = merged;
        if let Some(id) = first_added {
            self.go(Page::Group(id));
        }
        self.files
            .notice
            .set("Импорт завершён. Предыдущая раскладка сохранена в снимках.");
        Ok(())
    }

    fn apply_panels(&mut self, panels: Vec<Panel>, replace: Option<&[u8]>) -> Result<(), String> {
        if panels.is_empty() || !self.error.is_empty() {
            return Err("Для импорта нужны доступные панели и исправный профиль.".into());
        }
        if self.files.busy(&mut self.lib) || self.rules.busy() {
            return Err("Сначала завершите операции с файлами и отключите автосортировку.".into());
        }
        if let Some(initial) = replace
            && serde_json::to_vec(&self.layout.panels).as_deref().ok() != Some(initial)
        {
            return Err("Панели изменились во время просмотра. Повторите импорт.".into());
        }
        // A directory may have changed or become a junction after review.
        for tab in panels.iter().flat_map(|panel| &panel.tabs) {
            crate::migration::mixed::verify_panel_folder(&tab.folder)?;
        }
        self.persist_extras();
        let mut updated = self.layout.clone();
        if replace.is_some() {
            updated.panels.clear();
        }
        let target = panels[0].id;
        updated.panels.extend(panels);
        let mut groups = crate::groups::Groups::read(&updated.extras["groups"]);
        groups.normalize(&updated, &self.pins, &self.instances);
        updated.extras["groups"] = serde_json::json!(groups);
        crate::backup::save_previous(&self.path, &self.layout)?;
        crate::model::save(&self.path, &updated)?;
        self.layout = updated;
        self.groups = groups;
        self.go(Page::Group(target));
        self.files
            .notice
            .set("Панели импортированы. Предыдущая раскладка сохранена в снимках.");
        Ok(())
    }

    fn restore_allowed(&self, plan: &crate::backup::Restore) -> Result<(), &'static str> {
        if let Some(scope) = plan.selective() {
            if !self.error.is_empty() {
                return Err(
                    "Текущий профиль не удалось прочитать или сохранить. Выберите полную локальную копию.",
                );
            }
            if (scope.tasks || scope.notes) && self.tools.journal_snapshot().is_err() {
                return Err(
                    "Нельзя частично заменить повреждённый журнал. Проверьте полную копию.",
                );
            }
        }
        Ok(())
    }

    #[cfg(test)]
    pub(crate) fn restore_test_modal(&mut self, ctx: &Context) {
        self.modal(ctx);
    }

    fn modal(&mut self, ctx: &Context) {
        let Some(mut dialog) = self.dialog.take() else {
            return;
        };
        if let Dialog::Panels(rows) = dialog {
            let Ok(previous) = serde_json::to_vec(&self.layout.panels) else {
                self.files
                    .notice
                    .set("Не удалось проверить состояние панелей");
                return;
            };
            dialog = Dialog::PanelReview {
                rows,
                previous,
                replace: false,
            };
        }
        if matches!(dialog, Dialog::Restore(_)) {
            self.persist_extras();
        }
        let mut can_apply = true;
        let (mut confirm, mut cancel) = (false, false);
        let response=Modal::new(Id::unique("confirm")).show(ctx,|ui|{
            ui.set_width((ctx.content_rect().width()-54.).clamp(200.,410.));
            match &mut dialog{
                Dialog::Rename(_,s)=>{ui.heading("Название вкладки");ui.add(TextEdit::singleline(s).desired_width(360.)).request_focus();ui.weak("Имя самой папки сохранится.");}
                Dialog::Panels(_)=>unreachable!(),
                Dialog::PanelReview{rows,replace,..}=>{
                    ui.heading("Файловые панели DeskBox");
                    ui.label(format!("Текущих панелей — {}. Из файла — {}.",self.layout.panels.len(),rows.len()));
                    ScrollArea::vertical().max_height(ctx.content_rect().height()*0.42).show(ui,|ui|{
                        for row in rows{
                            for t in &row.tabs{ui.add(Label::new(t.folder.display().to_string()).wrap());}
                            ui.separator();
                        }
                    });
                    ui.checkbox(replace,"Заменить текущие файловые панели");
                    ui.weak(if *replace{"Исчезнут прежние связи с файловыми панелями. Исходные файлы сохранятся."}else{"Новые панели будут добавлены к текущим."});
                    ui.weak("Перед импортом сохранится снимок. Записи, настройки и виджеты останутся на месте.");
                }
                Dialog::Mixed(plan)=>{
                    ui.heading("Импорт из DeskBox");
                    ScrollArea::vertical().max_height((ctx.content_rect().height()*0.52).max(100.)).show(ui,|ui|{
                        for line in plan.report.lines(){ui.add(Label::new(line).wrap());}
                    });
                    ui.weak("На ПК останутся текущие данные и снимок перед импортом. Права доступа приложений не переносятся.");
                    can_apply=plan.can_apply;
                }
                Dialog::Migrate(_,tasks,notes)=>{
                    ui.heading("Добавить записи?");
                    ui.label(format!("Новых задач — {tasks}. Новых заметок — {notes}. Текущие записи сохранятся. Вложения и буфер обмена не переносятся."));
                }
                Dialog::Restore(plan)=>{
                    ScrollArea::vertical().max_height((ctx.content_rect().height()-145.).max(95.)).show(ui,|ui|{
                        can_apply=plan.ui(ui,&self.layout);
                        if let Err(why)=self.restore_allowed(plan){
                            can_apply=false;
                            ui.colored_label(ui.visuals().error_fg_color,why);
                        }
                    });
                }
                Dialog::Remove(_)=>{ui.heading("Отключить вкладку?");ui.label("Папка и её файлы останутся на диске.");}
                Dialog::Detach(_)=>{ui.heading("Создать отдельную панель?");ui.label("Вкладка отделится от текущей группы.");}
            }
            ui.horizontal(|ui|{
                confirm=ui.add_enabled_ui(can_apply,|ui|primary(ui,"Применить").clicked()).inner;
                cancel=ui.button("Отмена").clicked();
            });
        });
        if cancel || response.should_close() {
            return;
        }
        if !confirm
            && !(matches!(dialog, Dialog::Rename(..)) && ctx.input(|i| i.key_pressed(Key::Enter)))
        {
            self.dialog = Some(dialog);
            return;
        }
        match dialog {
            Dialog::Rename(id, s) => {
                if let Some(t) = self
                    .layout
                    .panels
                    .iter_mut()
                    .flat_map(|p| &mut p.tabs)
                    .find(|t| t.id == id)
                    && !s.trim().is_empty()
                {
                    t.name = s.trim().to_owned();
                }
            }
            Dialog::Remove(id) => {
                for p in &mut self.layout.panels {
                    p.tabs.retain(|t| t.id != id);
                    p.active = p.active.min(p.tabs.len().saturating_sub(1));
                }
                self.layout.panels.retain(|p| !p.tabs.is_empty());
            }
            Dialog::Panels(_) => unreachable!(),
            Dialog::PanelReview {
                rows,
                previous,
                replace,
            } => {
                if let Err(e) = self.apply_panels(rows, replace.then_some(previous.as_slice())) {
                    self.files.notice.set(e);
                }
            }
            Dialog::Mixed(plan) => {
                if let Err(e) = self.apply_mixed(*plan) {
                    self.files.notice.set(e);
                }
            }
            Dialog::Migrate(value, tasks, notes) => {
                if !self
                    .tools
                    .journal_snapshot()
                    .is_ok_and(|now| journal_unchanged(&now, &value, tasks, notes))
                {
                    self.files
                        .notice
                        .set("Записи изменились за время просмотра. Проверьте импорт заново.");
                    return;
                }
                match self.tools.merge_journal(&value, tasks, notes) {
                    Ok(()) => {
                        self.files
                            .notice
                            .set(format!("Добавлено задач — {tasks}, заметок — {notes}"));
                        self.go(Page::Tool(if tasks > 0 {
                            Tool::Tasks
                        } else {
                            Tool::Notes
                        }));
                    }
                    Err(e) => self.files.notice.set(e),
                }
            }
            Dialog::Restore(plan) => {
                if self.files.busy(&mut self.lib) || self.rules.busy() {
                    self.files.notice.set("Дождитесь завершения операций с файлами и отключите автосортировку перед восстановлением.");
                    return;
                }
                self.persist_extras();
                self.import_job.cancel();
                let selective = plan.selective();
                if let Err(why) = self.restore_allowed(&plan) {
                    self.files.notice.set(why);
                    return;
                }
                let (l, files) = match plan.prepare(&self.layout) {
                    Ok(v) => v,
                    Err(e) => {
                        self.files.notice.set(e);
                        return;
                    }
                };
                if let Err(e) = crate::backup::save_previous(&self.path, &self.layout) {
                    self.files.notice.set(format!(
                        "Восстановление остановлено. Не удалось сохранить текущую версию. {e}"
                    ));
                    return;
                }
                let Some(root) = self.path.parent() else {
                    self.files.notice.set("Нет папки профиля");
                    return;
                };
                let pending = crate::archive::Preview { layout: l, files };
                let (mut l, guard) = match pending.stage(root) {
                    Ok(pair) => pair,
                    Err(e) => {
                        self.files.notice.set(e);
                        return;
                    }
                };
                crate::backup::preserve_search(&mut l, &self.layout.extras);
                // Only the current account's clipboard history belongs here.
                l.extras["clipboard_pins"] = self.tools.value()["clipboard_pins"].clone();
                if selective.is_none() {
                    l.extras["visible"] = false.into();
                }
                if let Err(e) = crate::model::save(&self.path, &l) {
                    self.error = guard.abort(e);
                    return;
                }
                guard.commit();
                if selective.as_ref().is_none_or(|choice| choice.tasks) {
                    self.notifications.revoke(&self.path);
                }
                if let Some(choice) = selective {
                    if (choice.tasks || choice.notes)
                        && let Err(e) =
                            self.tools
                                .restore_selected(&l.extras, choice.tasks, choice.notes)
                    {
                        self.error = e;
                        return;
                    }
                    if choice.tasks {
                        self.refresh_agenda();
                    }
                    if choice.widgets {
                        self.studio = crate::studio::Studio::new(&l.extras["studio"]);
                    }
                    if (choice.tasks
                        && self.timer_notice.is_none()
                        && (self.alert_owner.is_none() || self.task_summary.is_some()))
                        || (choice.widgets
                            && self.timer_notice.is_some()
                            && self.alert_owner.is_none())
                    {
                        self.alert = None;
                        self.alert_owner = None;
                        self.task_summary = None;
                        self.timer_notice = None;
                    }
                    if choice.style {
                        crate::style::theme(ctx, l.dark);
                    }
                    self.layout = l;
                    self.error.clear();
                    self.restored = true;
                    self.files.notice.set("Выбранные разделы восстановлены");
                    return;
                }
                self.backup.cancel_pending();
                self.notifications = Default::default();
                self.restored = true;
                self.error.clear();
                self.files = FileView::new(&l.extras["files"]);
                self.files.set_profile(&self.path);
                self.studio = crate::studio::Studio::new(&l.extras["studio"]);
                self.options = crate::settings::Options::read(&l.extras, ctx, l.dark);
                self.display = crate::displays::Displays::new(&l.extras["screens"]);
                self.bar = serde_json::from_value(l.extras["bar"].clone()).unwrap_or([120., 72.]);
                self.alert = None;
                self.timer_notice = None;
                self.alert_owner = None;
                self.task_summary = None;
                self.tools.restore(&l.extras);
                self.glance =
                    serde_json::from_value(l.extras["glance"].clone()).unwrap_or_default();
                self.weather = Weather::new(&l.extras["weather"]);
                self.rules = Organizer::new(&l.extras["organizer"]);
                self.rules.set_profile(&self.path);
                self.instances =
                    crate::instances::Instance::read(&l.extras["instances"], &self.path);
                self.refresh_agenda();
                self.pins = read_pins(&l.extras);
                self.groups = crate::groups::Groups::read(&l.extras["groups"]);
                self.visible = false;
                self.raised = false;

                self.go(first(&l));
                self.layout = l;
                self.lib = Library::new(ctx);
            }
            Dialog::Detach(id) => {
                if let Some(p) = self.layout.panels.iter_mut().find(|p| p.id == id)
                    && p.tabs.len() > 1
                {
                    let t = p.tabs.remove(p.active);
                    p.active = p.active.min(p.tabs.len() - 1);
                    let mut next = Panel::new(t);
                    next.x = p.x + 34.;
                    next.y = p.y + 34.;
                    self.page = Page::Group(next.id);
                    self.layout.panels.push(next);
                }
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::model;
    fn run(ctx: &Context, desk: &mut Desk, events: Vec<Event>) {
        let input = RawInput {
            screen_rect: Some(Rect::from_min_size(Pos2::ZERO, vec2(985., 682.))),
            events,
            ..Default::default()
        };
        ctx.run_ui(input, |ui| desk.manager(ui))
            .drop_without_applying_deltas();
    }
    fn click(ctx: &Context, desk: &mut Desk, x: f32, y: f32) {
        let pos = pos2(x, y);
        run(ctx, desk, vec![Event::PointerMoved(pos)]);
        for pressed in [true, false] {
            run(
                ctx,
                desk,
                vec![Event::PointerButton {
                    pos,
                    button: PointerButton::Primary,
                    pressed,
                    modifiers: Modifiers::NONE,
                }],
            );
        }
        run(ctx, desk, vec![]);
    }

    #[test]
    fn late_journal_changes_abort_only_the_affected_import() {
        let current = serde_json::json!({"tasks":[{"text":"Первое"}],"notes":[{"body":"Моя"}]});
        let staged = serde_json::json!({"tasks":[{"text":"Первое"},{"text":"Второе"}],"notes":[{"body":"Моя"}]});
        assert!(journal_unchanged(&current, &staged, 1, 0));
        let mut changed = current.clone();
        changed["notes"][0]["body"] = "Изменено".into();
        assert!(journal_unchanged(&changed, &staged, 1, 0));
        changed["tasks"][0]["text"] = "Новая задача".into();
        assert!(!journal_unchanged(&changed, &staged, 1, 0));
        assert!(!journal_unchanged(&current, &staged, 3, 0));
    }
    #[test]
    fn agenda_is_ready_before_the_first_timer_tick() {
        let home = tempfile::tempdir().unwrap();
        let layout = Layout {
            extras: serde_json::json!({"tasks":[
               {"text":"Встреча","date":"2026-12-27","time":"17:00","marker":4},
               {"text":"Архив","date":"2026-12-27","done":true},
               {"text":"Утро","date":"2026-12-27","time":"08:00"}
            ]}),
            ..Default::default()
        };
        let desk = Desk::new(&Context::default(), layout, home.path().join("layout.json"));
        assert_eq!(desk.glance.agenda.len(), 2);
        assert_eq!(desk.glance.agenda[0].text, "Утро");
        assert_eq!(desk.glance.agenda[1].marker, 4);
        assert!(desk.alert.is_none());
        assert!(!desk.path.exists());
    }
    #[test]
    fn partial_copy_cannot_replace_an_unreadable_profile_with_a_placeholder() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("layout.json");
        std::fs::write(&path, b"damaged journal").unwrap();
        std::fs::write(path.with_added_extension("bak"), b"damaged copy").unwrap();
        let (layout, msg, writable) = crate::initial(&path, true);
        assert!(!writable);
        let mut desk = Desk::new(&Context::default(), layout, path.clone());
        desk.error = msg;
        let snapshot = Layout {
            extras: serde_json::json!({"tasks":[{"text":"тест"}]}),
            ..Default::default()
        };
        let partial = crate::backup::Restore::remote(snapshot.clone()).unwrap();
        assert!(desk.restore_allowed(&partial).is_err());
        let full = crate::backup::Restore::local(snapshot);
        assert!(desk.restore_allowed(&full).is_ok());
        assert_eq!(std::fs::read(&path).unwrap(), b"damaged journal");
        assert!(!dir.path().join("snapshots").exists());
        desk.error.clear();
        assert!(desk.restore_allowed(&partial).is_ok());
    }

    #[test]
    fn folder_vanished_after_preview_is_never_saved() {
        let dir = tempfile::tempdir().unwrap();
        let mut desk = Desk::new(
            &Context::default(),
            Layout::default(),
            dir.path().join("layout.json"),
        );
        let absent = Panel::new(Tab::new(dir.path().join("Исчезнувшая")));
        let valid = Panel::new(Tab::new(dir.path().to_owned()));
        assert!(desk.apply_panels(vec![valid, absent], None).is_err());
        assert!(desk.layout.panels.is_empty());
        assert!(!desk.path.exists() && !dir.path().join("snapshots").exists());
    }

    #[test]
    fn file_only_import_appends_and_refuses_replacing_a_changed_panel() {
        let tmp = tempfile::tempdir().unwrap();
        let ctx = Context::default();
        let mut desk = Desk::new(&ctx, Layout::default(), tmp.path().join("layout.json"));
        let old = Panel::new(Tab::new(tmp.path().to_owned()));
        let old_id = old.id;
        desk.layout.panels.push(old);
        let baseline = serde_json::to_vec(&desk.layout.panels).unwrap();
        let new = Panel::new(Tab::new(tmp.path().to_owned()));
        desk.layout.panels[0].w += 20.;
        assert!(
            desk.apply_panels(vec![new.clone()], Some(&baseline))
                .is_err()
        );
        assert_eq!(desk.layout.panels.len(), 1);
        assert!(!desk.path.exists());
        desk.quick_query = "Не менять".into();
        desk.apply_panels(vec![new], None).unwrap();
        assert_eq!(desk.layout.panels.len(), 2);
        assert_eq!(desk.layout.panels[0].id, old_id);
        assert_eq!(desk.quick_query, "Не менять");
        let latest = serde_json::to_vec(&desk.layout.panels).unwrap();
        let one = Panel::new(Tab::new(tmp.path().to_owned()));
        desk.apply_panels(vec![one.clone()], Some(&latest)).unwrap();
        assert_eq!(desk.layout.panels.len(), 1);
        assert_eq!(model::load(&desk.path).unwrap().panels[0].id, one.id);
    }
    #[test]
    fn mixed_confirmation_preserves_current_work_and_writes_a_safety_snapshot() {
        let dir = tempfile::tempdir().unwrap();
        let source = dir.path().join("widget-layout.json");
        let dest = dir.path().join("layout.json");
        let folder = dir.path().join("Чтение");
        std::fs::create_dir(&folder).unwrap();
        let data = serde_json::json!({"schemaVersion":3,"layout":{"widgets":[
            {"widgetKind":"File","id":"F","name":"Чтение","mappedFolderPath":folder},
            {"widgetKind":"Todo","id":"A","name":"Сегодня"}
        ],"widgetGroups":[{"memberIds":["F","A"],"activeMemberId":"F"}]}});
        let root = dir.path().join("widgets/A");
        std::fs::create_dir_all(&root).unwrap();
        std::fs::write(
            root.join("todo.json"),
            serde_json::json!({"version":4,"items":[{"text":"Позвонить"}]}).to_string(),
        )
        .unwrap();
        std::fs::write(&source, data.to_string()).unwrap();
        let ctx = Context::default();
        let mut desk = Desk::new(&ctx, Layout::default(), dest.clone());
        desk.persist_extras();
        let plan = crate::migration::mixed::preview(&source, &desk.layout).unwrap();
        assert!(plan.can_apply);
        drop(plan);
        assert!(desk.instances.is_empty() && desk.layout.panels.is_empty() && !dest.exists());
        let plan = crate::migration::mixed::preview(&source, &desk.layout).unwrap();
        desk.quick_query = "мой черновик".into();
        desk.layout.dark = false;
        desk.apply_mixed(plan).unwrap();
        desk.persist_extras();
        assert_eq!(desk.quick_query, "мой черновик");
        assert!(!desk.layout.dark);
        assert_eq!(desk.layout.panels[0].tabs[0].folder, folder);
        assert_eq!(desk.instances.len(), 1);
        let stored = model::load(&dest).unwrap();
        assert_eq!(
            stored.extras["instances"][0]["data"]["tasks"][0]["text"],
            "Позвонить"
        );
        assert_eq!(
            desk.layout.extras["instances"][0]["data"]["tasks"][0]["text"],
            "Позвонить"
        );
        assert_eq!(desk.layout.extras["groups"].as_array().unwrap().len(), 1);
        assert_eq!(std::fs::read_to_string(&source).unwrap(), data.to_string());
        let backup = dir
            .path()
            .join("snapshots")
            .read_dir()
            .unwrap()
            .next()
            .unwrap()
            .unwrap()
            .path();
        assert!(model::load(&backup).unwrap().panels.is_empty());
    }

    #[test]
    fn manager_controls_and_widgets() {
        let dir = tempfile::tempdir().unwrap();
        let ctx = Context::default();
        crate::style::fonts(&ctx);
        crate::style::theme(&ctx, true);
        let mut d = Desk::new(&ctx, Layout::default(), dir.path().join("layout.json"));
        d.add(dir.path().into(), None);
        let id = d.layout.panels[0].id;
        d.add(dir.path().into(), Some(id));
        d.layout.panels[0].tabs[0].name = "Работа".into();
        d.layout.panels[0].tabs[1].name = "Вторая".into();
        d.tick(&ctx, false);
        run(&ctx, &mut d, vec![]);
        click(&ctx, &mut d, 315., 161.);
        assert_eq!(d.layout.panels[0].active, 0);
        click(&ctx, &mut d, 462., 161.);
        assert_eq!(d.layout.panels[0].active, 1);
        click(&ctx, &mut d, 852., 34.);
        assert!(d.visible);
        assert_eq!(d.windows().len(), 1);
        click(&ctx, &mut d, 939., 37.);
        assert!(d.raised);
        d.reveal(&ctx);
        assert!(!d.raised);
        click(&ctx, &mut d, 859., 85.);
        assert!(d.layout.panels[0].tabs[1].list);
        click(&ctx, &mut d, 313., 35.);
        run(&ctx, &mut d, vec![Event::Text("работа".into())]);
        assert_eq!(d.query, "работа");
        d.go(Page::Tool(Tool::Calendar));
        run(&ctx, &mut d, vec![]);
        click(&ctx, &mut d, 907., 89.);
        assert_eq!(d.windows().len(), 2);
        d.persist_extras();
        model::save(&d.path, &d.layout).unwrap();
        let again = Desk::new(&ctx, model::load(&d.path).unwrap(), d.path.clone());
        assert_eq!(again.windows().len(), 2);
        assert!(again.layout.panels[0].tabs[1].list);
    }
}
