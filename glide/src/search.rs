//! Search palette and independent launcher. No history of queries is persisted.
use crate::{
    calculator, everything,
    extras::Kind,
    model::{Entry, matches},
    shell,
    style::*,
    widgets::Tool,
    workspace::{Desk, Page},
};
use eframe::egui::*;
use std::{
    collections::HashSet,
    path::{Path, PathBuf},
    sync::mpsc::{self, Receiver},
    time::{Duration, Instant},
};

type Lookup = Result<Vec<PathBuf>, &'static str>;
#[derive(Default)]
pub struct Search {
    last: String,
    selection: usize,
    changed: Option<Instant>,
    answer: Option<f64>,
    apps: Option<Vec<PathBuf>>,
    apps_rx: Option<Receiver<Vec<PathBuf>>>,
    store: Option<Vec<crate::find::App>>,
    store_rx: Option<Receiver<Vec<crate::find::App>>>,
    pending: Option<Receiver<(String, Lookup)>>,
    results: Option<Lookup>,
}
fn shortcuts(root: &Path, depth: u8, out: &mut Vec<PathBuf>) {
    if depth == 0 || out.len() >= 5000 {
        return;
    }
    let Ok(entries) = root.read_dir() else { return };
    for file in entries.flatten().take(5000) {
        let path = file.path();
        let Ok(kind) = file.file_type() else { continue };
        if kind.is_dir() {
            shortcuts(&path, depth - 1, out)
        } else if kind.is_file()
            && path
                .extension()
                .is_some_and(|e| e.eq_ignore_ascii_case("lnk"))
        {
            out.push(path);
        }
    }
}
fn applications() -> Vec<PathBuf> {
    let mut rows = vec![];
    for var in ["APPDATA", "PROGRAMDATA"] {
        if let Some(root) = std::env::var_os(var) {
            shortcuts(
                &PathBuf::from(root).join("Microsoft/Windows/Start Menu/Programs"),
                7,
                &mut rows,
            );
        }
    }
    rows.sort_by_cached_key(|p| {
        p.file_stem()
            .unwrap_or_default()
            .to_string_lossy()
            .to_lowercase()
    });
    rows
}
impl Search {
    fn update(
        &mut self,
        ctx: &Context,
        q: &str,
        use_everything: bool,
        pref: &crate::find::Preferences,
    ) {
        if self.last != q {
            self.last = q.into();
            self.changed = Some(Instant::now());
            self.selection = 0;
            self.results = None;
        }
        if crate::testing() {
            return;
        }
        if pref.store && self.store.is_none() && self.store_rx.is_none() {
            let (tx, rx) = mpsc::channel();
            self.store_rx = Some(rx);
            let ctx = ctx.clone();
            let id = ctx.viewport_id();
            std::thread::spawn(move || {
                let _ = tx.send(crate::find::packaged());
                ctx.request_repaint_of(id);
            });
        }
        if let Some(Ok(apps)) = self.store_rx.as_ref().map(|r| r.try_recv()) {
            self.store = Some(apps);
            self.store_rx = None;
        }
        if pref.menu && self.apps.is_none() && self.apps_rx.is_none() {
            let (tx, rx) = mpsc::channel();
            self.apps_rx = Some(rx);
            let ctx = ctx.clone();
            let id = ctx.viewport_id();
            std::thread::spawn(move || {
                let _ = tx.send(applications());
                ctx.request_repaint_of(id);
            });
        }
        if let Some(Ok(apps)) = self.apps_rx.as_ref().map(|rx| rx.try_recv()) {
            self.apps = Some(apps);
            self.apps_rx = None;
        }
        if let Some(Ok((old, rows))) = self.pending.as_ref().map(|rx| rx.try_recv()) {
            if old == q {
                self.results = Some(rows)
            }
            self.pending = None;
        }
        if use_everything
            && q.chars().count() >= 2
            && !q.starts_with(['>', '='])
            && self.results.is_none()
            && self.pending.is_none()
        {
            if self
                .changed
                .is_some_and(|i| i.elapsed() < Duration::from_millis(240))
            {
                ctx.request_repaint_after(Duration::from_millis(250));
                return;
            }
            let (tx, rx) = mpsc::channel();
            self.pending = Some(rx);
            let ctx = ctx.clone();
            let id = ctx.viewport_id();
            let query = q.to_string();
            std::thread::spawn(move || {
                let result = everything::query(&query);
                let _ = tx.send((query, result));
                ctx.request_repaint_of(id);
            });
        }
    }
}
enum Target {
    File(Entry),
    Tool(Page, usize),
    Journal(Kind, String),
    Calculator(f64),
    Store(String),
    Web,
    Toggle,
    Raise,
}
struct Row {
    name: String,
    icon: &'static str,
    source: String,
    target: Target,
}
impl Row {
    fn new(name: impl Into<String>, icon: &'static str, source: &str, target: Target) -> Self {
        Self {
            name: name.into(),
            icon,
            source: source.into(),
            target,
        }
    }
    fn path(p: &Path, source: &str) -> Self {
        let name = if source == "Приложение" {
            p.file_stem()
        } else {
            p.file_name()
        }
        .unwrap_or_default()
        .to_string_lossy()
        .into_owned();
        let e = Entry {
            path: p.into(),
            name: name.clone(),
            is_dir: false,
            modified: 0,
            created: 0,
            size: 0,
        };
        Self::new(name, FOLDER, source, Target::File(e))
    }
}
impl Desk {
    fn rows(&self, filter: &crate::find::Filter) -> Vec<Row> {
        let q = filter.text.as_str();
        let pref = &self.options.discover;
        let all = filter.only.is_none() && !filter.file_rules();
        let allow = |kind| all || (!filter.file_rules() && filter.only == Some(kind));
        let mut rows = vec![];
        for path in &pref.pinned {
            if all
                && crate::model::matches(&path.file_name().unwrap_or_default().to_string_lossy(), q)
            {
                rows.push(Row::path(path, "Закреплено"));
            }
        }
        if all {
            if let Some((num, s)) = calculator::evaluate(q, self.search.answer) {
                rows.push(Row::new(
                    s,
                    "\u{e8ef}",
                    "Калькулятор",
                    Target::Calculator(num),
                ));
            }
            let needle = q.trim_start_matches('>').trim();
            for (s, icon, action) in [
                ("Настройки", PREFS, Target::Tool(Page::Settings, 0)),
                (
                    "Сортировка файлов",
                    "\u{e8b5}",
                    Target::Tool(Page::Rules, 0),
                ),
                ("Показать или скрыть панели", EYE, Target::Toggle),
                ("Поверх остальных окон", "\u{e74a}", Target::Raise),
            ] {
                if matches(s, needle) {
                    rows.push(Row::new(s, icon, "Команда", action));
                }
            }
            for t in Tool::ALL {
                if matches(t.name(), needle) {
                    rows.push(Row::new(
                        t.name(),
                        t.icon(),
                        "Виджет",
                        Target::Tool(Page::Tool(t), 0),
                    ))
                }
            }
            if q.starts_with('>') {
                return rows;
            }
        }
        let mut seen = HashSet::new();
        for p in &self.layout.panels {
            for (i, tab) in p.tabs.iter().enumerate() {
                if all && matches(&tab.name, q) {
                    rows.push(Row::new(
                        &tab.name,
                        FOLDER,
                        "Вкладка",
                        Target::Tool(Page::Group(p.id), i),
                    ))
                }
            }
        }
        if q.is_empty() && all {
            return rows;
        }
        if pref.personal && !filter.file_rules() {
            for (k, text) in self
                .tools
                .search(q)
                .into_iter()
                .filter(|(k, _)| {
                    allow(match k {
                        Kind::Tasks => "task",
                        Kind::Notes => "note",
                        _ => "clip",
                    })
                })
                .take(32)
            {
                let t = journal_tool(k);
                rows.push(Row::new(
                    text.lines().next().unwrap_or_default().to_owned(),
                    t.icon(),
                    t.name(),
                    Target::Journal(k, text),
                ));
            }
        }
        if pref.store && allow("app") {
            for app in self
                .search
                .store
                .iter()
                .flatten()
                .filter(|a| matches(&a.name, q))
                .take(48)
            {
                rows.push(Row::new(
                    &app.name,
                    GRID,
                    "Windows",
                    Target::Store(app.id.clone()),
                ));
            }
        }
        if pref.menu && allow("app") {
            for p in self
                .search
                .apps
                .iter()
                .flatten()
                .filter(|a| matches(&a.file_stem().unwrap_or_default().to_string_lossy(), q))
                .take(24)
            {
                if seen.insert(p.clone()) {
                    rows.push(Row::path(p, "Приложение"));
                }
            }
        }
        for tab in self.layout.panels.iter().flat_map(|p| &p.tabs) {
            if let Some(Ok(entries)) = self.lib.rows(tab.id) {
                for e in entries.iter() {
                    if rows.len() >= 200 {
                        break;
                    }
                    if filter.fits(e) && matches(&e.name, q) && seen.insert(e.path.clone()) {
                        rows.push(Row::new(
                            &e.name,
                            FOLDER,
                            &tab.name,
                            Target::File(e.clone()),
                        ))
                    }
                }
            }
        }
        if all
            && self.options.everything
            && let Some(Ok(paths)) = &self.search.results
        {
            for p in paths {
                if seen.insert(p.clone()) {
                    rows.push(Row::path(p, "Everything"));
                }
            }
        }
        if all && pref.web && !q.starts_with('=') {
            rows.push(Row::new(q, "\u{e774}", pref.provider().0, Target::Web));
        }
        rows
    }
    pub fn results(&mut self, ui: &mut Ui, popup: bool) {
        let q = if popup {
            self.quick_query.trim()
        } else {
            self.query.trim()
        }
        .to_owned();
        let filter = crate::find::Filter::from(&q);
        if filter.bad {
            ui.weak(
                "Проверьте тип, расширение, размер или дату. Примеры есть в настройках поиска.",
            );
            return;
        }
        self.search.update(
            ui.ctx(),
            &q,
            self.options.everything && filter.only.is_none() && !filter.file_rules(),
            &self.options.discover,
        );
        let rows = self.rows(&filter);
        let n = rows.len();
        if n == 0 {
            ui.weak("Нет совпадений");
            return;
        }
        let pos = &mut self.search.selection;
        *pos = (*pos).min(n - 1);
        let (down, up, enter, web) = ui.input(|i| {
            (
                i.key_pressed(Key::ArrowDown),
                i.key_pressed(Key::ArrowUp),
                i.key_pressed(Key::Enter),
                i.modifiers.shift,
            )
        });
        if down {
            *pos = (*pos + 1) % n;
        }
        if up {
            *pos = (*pos + n - 1) % n;
        }
        let mut chosen = enter.then_some(*pos);
        if enter && web {
            chosen = rows.iter().position(|r| matches!(r.target, Target::Web));
        }
        if self.options.everything
            && let Some(Err(msg)) = &self.search.results
        {
            ui.weak(*msg);
        }
        let height = (ui.available_height() - 26.).max(70.);
        ui.horizontal_top(|ui| {
            let available = ui.available_width();
            let width = (available * 0.62).max(320.).min(available);
            ui.allocate_ui_with_layout(vec2(width, height), Layout::top_down(Align::Min), |ui| {
                ui.set_width(width);
                ScrollArea::vertical()
                    .max_height(height)
                    .id_salt("results")
                    .show(ui, |ui| {
                        ui.set_width(ui.available_width());
                        for (idx, r) in rows.iter().enumerate() {
                            let response = if let Target::File(e) = &r.target {
                                let res = self.files.search_row(ui, &mut self.lib, e, &r.source);
                                if *pos == idx {
                                    ring(ui, res.rect, 12);
                                }
                                res
                            } else {
                                let res = nav(ui, &r.name, r.icon, "", *pos == idx);
                                let f = FontId::proportional(12.);
                                let label = ui.painter().layout_no_wrap(
                                    r.name.clone(),
                                    f.clone(),
                                    Color32::WHITE,
                                );
                                if label.size().x < res.rect.width() - 172. {
                                    ui.painter().text(
                                        res.rect.right_center() - vec2(12., 0.),
                                        Align2::RIGHT_CENTER,
                                        &r.source,
                                        f,
                                        quiet(ui),
                                    );
                                }
                                res
                            };
                            if response.clicked() {
                                chosen = Some(idx);
                            }
                            if *pos == idx && (up || down) {
                                response.scroll_to_me(Some(Align::Center));
                            }
                        }
                    });
            });
            if ui.available_width() > 150. {
                let row = &rows[*pos];
                Frame::new()
                    .fill(layer(ui))
                    .corner_radius(18)
                    .inner_margin(15)
                    .show(ui, |ui| {
                        ui.set_min_height(height - 30.);
                        ui.set_width(ui.available_width());
                        ui.vertical_centered(|ui| {
                            ui.add_space(14.);
                            if let Target::File(e) = &row.target
                                && let Some(id) = self.lib.icon(&e.path)
                            {
                                ui.image((id, Vec2::splat(38.)));
                            } else {
                                ui.label(
                                    RichText::new(row.icon).font(symbols(34.)).color(accent(ui)),
                                );
                            }
                            ui.add_space(8.);
                            ui.add(Label::new(RichText::new(&row.name).font(bold(15.))).truncate());
                            ui.weak(&row.source);
                            ui.add_space(10.);
                            if primary(
                                ui,
                                match row.target {
                                    Target::Calculator(_) => "Скопировать",
                                    Target::Web => "Искать в интернете",
                                    _ => "Открыть",
                                },
                            )
                            .clicked()
                            {
                                chosen = Some(*pos);
                            }
                            if let Target::File(e) = &row.target {
                                if ui.button("Показать в папке").clicked() {
                                    self.files.notice.check(shell::reveal(&e.path));
                                }
                                ui.add(
                                    Label::new(
                                        RichText::new(e.path.display().to_string()).small().weak(),
                                    )
                                    .wrap(),
                                );
                            }
                        });
                    });
            }
        });
        caption(
            ui,
            "Enter   Открыть      ↑ ↓   Выбрать      Shift + Enter   Веб      >   Команды      Esc   Закрыть",
        );
        if let Some(idx) = chosen {
            let r = &rows[idx];
            let mut show = false;
            match &r.target {
                Target::Tool(page, i) => {
                    if let Page::Group(id) = page
                        && let Some(panel) = self.layout.panels.iter_mut().find(|p| p.id == *id)
                    {
                        panel.active = *i;
                    }
                    self.go(*page);
                    show = true;
                }
                Target::Toggle => self.toggle(ui.ctx()),
                Target::Raise => self.reveal(ui.ctx()),
                Target::Journal(k, s) => {
                    self.tools.open_result(*k, s);
                    self.go(Page::Tool(journal_tool(*k)));
                    show = true;
                }
                Target::File(e) => self.files.notice.check(shell::open(&e.path)),
                Target::Calculator(number) => {
                    self.search.answer = Some(*number);
                    ui.ctx().copy_text(r.name.clone());
                    self.files
                        .notice
                        .set("Результат скопирован. Введите ans для следующего расчёта.");
                }
                Target::Store(id) => self.files.notice.check(crate::find::launch(id)),
                Target::Web => {
                    let (_, base, param) = self.options.discover.provider();
                    let mut url = url::Url::parse(base).unwrap();
                    url.query_pairs_mut().append_pair(param, &q);
                    ui.ctx().open_url(OpenUrl::new_tab(url.as_str()));
                }
            }
            if popup {
                self.quick = None;
                ui.ctx().request_repaint_of(ViewportId::ROOT);
                if show {
                    self.show_manager(ui.ctx());
                }
            }
        }
    }
    pub fn launcher(&mut self, ui: &mut Ui, clips: bool) {
        backdrop(ui);
        let ctx = ui.ctx().clone();
        if ui.input(|i| i.viewport().close_requested() || i.key_pressed(Key::Escape)) {
            self.quick = None;
            ctx.request_repaint_of(ViewportId::ROOT);
            return;
        }
        CentralPanel::default()
            .frame(Frame::new().inner_margin(18))
            .show(ui, |ui| {
                ui.horizontal(|ui| {
                    if clips {
                        title(ui, "Буфер обмена");
                    } else {
                        ui.label(RichText::new(SEARCH).font(symbols(16.)).color(quiet(ui)));
                        let edit = ui.add(
                            TextEdit::singleline(&mut self.quick_query)
                                .hint_text("Приложения, файлы, записи или пример")
                                .desired_width(ui.available_width() - 56.),
                        );
                        if self.quick_focus {
                            edit.request_focus();
                            self.quick_focus = false;
                        }
                    }
                    ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
                        if glyph(ui, CLOSED, "Закрыть").clicked() {
                            self.quick = None;
                            ctx.request_repaint_of(ViewportId::ROOT);
                        }
                    });
                });
                ui.add_space(8.);
                if clips {
                    self.tools.ui(ui, Kind::Clipboard);
                    if self.tools.take_paste() {
                        let seq = self.tools.paste_sequence();
                        if self.paste_to.is_some_and(|target| target.paste(seq)) {
                            self.quick = None;
                            ctx.request_repaint_of(ViewportId::ROOT);
                        } else {
                            self.files.notice.set(
                                "Текст скопирован. Вернитесь в нужное поле и нажмите Ctrl + V.",
                            );
                        }
                    }
                } else {
                    self.results(ui, true)
                }
            });
        self.files.notice.paint(ui);
    }
}
fn journal_tool(k: Kind) -> Tool {
    match k {
        Kind::Tasks => Tool::Tasks,
        Kind::Clipboard => Tool::Clipboard,
        _ => Tool::Notes,
    }
}
