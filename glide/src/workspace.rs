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
    Restore(Layout),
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
    pub hotkey_error: bool,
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
    pub alert: Option<String>,
    pub alert_owner: Option<u64>,
    pub settings_page: usize,
    pub stage: crate::bridge::Inbox,
    pub bar: [f32; 2],

    pub(crate) dialog: Option<Dialog>,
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
        let mut tools = Extras::new(data);
        tools.set_profile(&path);
        Self {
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
            backup: Default::default(),
            system: Default::default(),
            alert: None,
            alert_owner: None,
            settings_page: 0,
            stage: Default::default(),
            bar: serde_json::from_value(data["bar"].clone()).unwrap_or([120., 72.]),
            tools,
            glance: serde_json::from_value(data["glance"].clone()).unwrap_or_default(),
            weather: Weather::new(&data["weather"]),
            rules,
            pins: read_pins(data),
            drop_group: Default::default(),
            groups: serde_json::from_value(data["groups"].clone()).unwrap_or_default(),
            visible: data["visible"].as_bool().unwrap_or(false),
            raised: false,
            restored: false,
            start_search: false,
            has_tray: false,
            hotkey_error: false,
            query: String::new(),
            error: String::new(),
            dialog: None,
            layout,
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
        v["screens"] = self.display.value(&self.layout, &self.pins);
        self.layout.extras = v;
    }
    pub fn show_manager(&mut self, ctx: &Context) {
        for command in [V::Visible(true), V::Minimized(false), V::Focus] {
            ctx.send_viewport_cmd_to(ViewportId::ROOT, command);
        }
    }
    pub fn go(&mut self, page: Page) {
        self.query.clear();
        self.page = page;
        self.files.selected = None;
    }
    pub fn tick(&mut self, ctx: &Context, tick: bool) {
        self.groups.normalize(&self.layout, &self.pins);
        if tick {
            self.tools.tick();
            for r in &mut self.instances {
                r.tick(&mut self.alert, &mut self.alert_owner);
            }
            if self.alert.is_none() {
                self.alert_owner = None;
                self.alert = self.tools.take_reminder();
            }
            if self.options.screen_memory && !crate::testing() {
                self.display.poll(&mut self.layout, &mut self.pins);
            }
            self.stage.poll(self.path.parent().unwrap());
            if self.options.auto_backup {
                self.backup.schedule(&self.path);
            }
            self.backup.clock.tick(&self.path);
            self.weather.poll();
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
                    && ui.button("Открыть предложение виджета в студии").clicked()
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
            let tab = &p.tabs[p.active];
            ui.with_layout(egui::Layout::right_to_left(Align::Center), |ui| {
                ui.menu_button(RichText::new(MORE).font(symbols(16.)), |ui| {
                    if ui.button("Переименовать вкладку").clicked() {
                        self.dialog = Some(Dialog::Rename(tab.id, tab.name.clone()));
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
                        self.dialog = Some(Dialog::Remove(tab.id));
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

    fn modal(&mut self, ctx: &Context) {
        let Some(mut dialog) = self.dialog.take() else {
            return;
        };
        let (mut confirm, mut cancel) = (false, false);
        let response=Modal::new(Id::unique("confirm")).show(ctx,|ui|{
            ui.set_width(370.);
            match &mut dialog{
                Dialog::Rename(_,s)=>{ui.heading("Название вкладки");ui.add(TextEdit::singleline(s).desired_width(360.)).request_focus();ui.weak("Имя самой папки сохранится.");}
                Dialog::Migrate(_,tasks,notes)=>{
                    ui.heading("Добавить записи?");
                    ui.label(format!("Новых задач — {tasks}. Новых заметок — {notes}. Текущие записи сохранятся. Вложения и буфер обмена не переносятся."));
                }
                Dialog::Restore(l)=>{ui.heading("Загрузить раскладку?");ui.label(format!("Панелей в файле — {}. Glide Rust заменит раскладку, задачи, заметки и настройки. Предыдущая исправная версия останется в папке snapshots. Продолжайте только с доверенным файлом.",l.panels.len()));}
                Dialog::Remove(_)=>{ui.heading("Отключить вкладку?");ui.label("Папка и её файлы останутся на диске.");}
                Dialog::Detach(_)=>{ui.heading("Создать отдельную панель?");ui.label("Вкладка отделится от текущей группы.");}
            }
            ui.horizontal(|ui|{
                confirm=primary(ui,"Применить").clicked();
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
            Dialog::Migrate(value, tasks, notes) => {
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
            Dialog::Restore(mut l) => {
                if self.files.busy(&mut self.lib) || self.rules.busy() {
                    self.files.notice.set("Дождитесь завершения операций с файлами и отключите автосортировку перед восстановлением.");
                    return;
                }
                self.persist_extras();
                if self.error.is_empty()
                    && let Err(e) = crate::backup::save_previous(&self.path, &self.layout)
                {
                    self.files.notice.set(format!(
                        "Восстановление остановлено. Не удалось сохранить текущую версию. {e}"
                    ));
                    return;
                }
                // Only the current account's clipboard history belongs here.
                l.extras["clipboard_pins"] = self.tools.value()["clipboard_pins"].clone();
                l.extras["visible"] = false.into();
                if let Err(e) = crate::model::save(&self.path, &l) {
                    self.error = e;
                    return;
                }
                self.backup.clock = Default::default();
                self.restored = true;
                self.error.clear();
                self.files = FileView::new(&l.extras["files"]);
                self.files.set_profile(&self.path);
                self.studio = crate::studio::Studio::new(&l.extras["studio"]);
                self.options = crate::settings::Options::read(&l.extras, ctx, l.dark);
                self.display = crate::displays::Displays::new(&l.extras["screens"]);
                self.bar = serde_json::from_value(l.extras["bar"].clone()).unwrap_or([120., 72.]);
                self.alert = None;
                self.alert_owner = None;
                self.tools.restore(&l.extras);
                self.glance =
                    serde_json::from_value(l.extras["glance"].clone()).unwrap_or_default();
                self.weather = Weather::new(&l.extras["weather"]);
                self.rules = Organizer::new(&l.extras["organizer"]);
                self.rules.set_profile(&self.path);
                self.instances =
                    crate::instances::Instance::read(&l.extras["instances"], &self.path);
                self.pins = read_pins(&l.extras);
                self.groups =
                    serde_json::from_value(l.extras["groups"].clone()).unwrap_or_default();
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
