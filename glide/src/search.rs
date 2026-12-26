//! Search palette and independent launcher. Local history is opt-in.
mod inline;
mod pinned;
use crate::{
    calculator, everything,
    extras::Kind,
    find::{
        file_category,
        results::{Column, OrderBy},
    },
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

type Lookup = Result<Vec<Entry>, &'static str>;
#[derive(Clone, Copy, PartialEq, Eq)]
enum Source {
    Manager,
    Popup,
    Desktop,
}
#[derive(Default)]
pub struct Search {
    views: [ResultView; 3],
    desktop: pinned::Desktop,
    answer: Option<f64>,
    apps: Option<Vec<PathBuf>>,
    apps_rx: Option<Receiver<Vec<PathBuf>>>,
    store: Option<Vec<crate::find::App>>,
    store_rx: Option<Receiver<Vec<crate::find::App>>>,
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
    pub(crate) fn refresh_apps(&mut self) {
        self.apps = None;
        self.store = None;
        self.apps_rx = None;
        self.store_rx = None;
    }
    fn update(
        &mut self,
        ctx: &Context,
        q: &str,
        use_everything: bool,
        slot: usize,
        pref: &crate::find::Preferences,
    ) {
        let view = &mut self.views[slot];
        let q = if use_everything { q } else { "" };
        if view.last != q {
            view.last = q.into();
            view.changed = Some(Instant::now());
            view.results = None;
        }
        let apps = pref.categories.enabled("app");
        if crate::testing() {
            return;
        }
        if apps && pref.store && self.store.is_none() && self.store_rx.is_none() {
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
        if apps && pref.menu && self.apps.is_none() && self.apps_rx.is_none() {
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
        match view.pending.as_ref().map(|rx| rx.try_recv()) {
            Some(Ok((old, rows))) => {
                if old == q {
                    view.results = Some(rows)
                }
                view.pending = None;
            }
            Some(Err(mpsc::TryRecvError::Disconnected)) => {
                view.results = Some(Err("Поиск прервался. Повторите запрос."));
                view.pending = None;
            }
            _ => {}
        }
        if use_everything
            && q.chars().count() >= 2
            && !q.starts_with(['>', '='])
            && view.results.is_none()
            && view.pending.is_none()
        {
            let delay = Duration::from_millis(if slot == pinned::SLOT { 160 } else { 240 });
            if view.changed.is_some_and(|i| i.elapsed() < delay) {
                ctx.request_repaint_after(delay);
                return;
            }
            let (tx, rx) = mpsc::channel();
            view.pending = Some(rx);
            let ctx = ctx.clone();
            let id = ctx.viewport_id();
            let query = q.to_string();
            std::thread::spawn(move || {
                let result = everything::query(&query).map(|paths| {
                    paths
                        .into_iter()
                        .filter(|p| !p.to_string_lossy().starts_with(r"\\"))
                        .map(load_entry)
                        .collect()
                });
                let _ = tx.send((query, result));
                ctx.request_repaint_of(id);
            });
        }
    }
}
enum Target {
    Url(String),
    Instance(u64),
    Create(Kind, String),
    Query(String),
    File(Entry),
    Tool(Page, usize),
    Journal(Kind, String),
    Calculator(f64),
    Store(String),
    Web(String),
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

#[derive(Default)]
struct ResultView {
    refocus: bool,
    tab: Option<&'static str>,
    editing: bool,
    order: OrderBy,
    query: Option<Id>,
    selected: Option<Id>,
    last: String,
    changed: Option<Instant>,
    pending: Option<Receiver<(String, Lookup)>>,
    results: Option<Lookup>,
}
impl ResultView {
    fn select(&mut self, rows: &[Row], i: usize) {
        self.selected = Some(rows[i].identity());
    }
    fn locate(&self, rows: &[Row]) -> Option<usize> {
        let id = self.selected?;
        rows.iter().position(|row| row.identity() == id)
    }
    fn tabs(&mut self, ui: &mut Ui, pref: &crate::find::Preferences, empty: bool) -> bool {
        let active = pref.active_tab(self.tab, empty);
        let mut clicked = false;
        ui.horizontal_wrapped(|ui| {
            if ui.selectable_label(active == "all", "Все").clicked() {
                self.tab = Some("all");
                clicked = true;
            }
            for c in &pref.categories.0 {
                if c.shown
                    && pref.visible_tab(c.id) == c.id
                    && ui.selectable_label(c.id == active, c.label).clicked()
                {
                    self.tab = Some(c.id);
                    clicked = true;
                }
            }
            if ui.small_button("Категории…").clicked() {
                self.editing = true;
            }
        });
        clicked
    }
    fn sorting(&mut self, ui: &mut Ui, n: usize) -> bool {
        let mut changed = false;
        ui.horizontal_wrapped(|ui| {
            ui.weak(format!("Найдено {n}"));
            for (key, label) in [
                (Column::Relevance, "По совпадению"),
                (Column::Name, "Имя"),
                (Column::Type, "Тип"),
                (Column::Date, "Изменено"),
                (Column::Size, "Размер"),
            ] {
                let active = self.order.column == key;
                let suffix = if !active || key == Column::Relevance {
                    ""
                } else if self.order.ascending {
                    " ↑"
                } else {
                    " ↓"
                };
                if ui
                    .selectable_label(active, format!("{label}{suffix}"))
                    .clicked()
                {
                    self.order.toggle(key);
                    changed = true;
                }
            }
        });
        changed
    }
}

impl Row {
    fn identity(&self) -> Id {
        let key = Id::unique(std::mem::discriminant(&self.target));
        match &self.target {
            Target::File(e) => key.with(crate::model::path_key(&e.path)),
            Target::Store(id) | Target::Web(id) | Target::Url(id) | Target::Query(id) => {
                key.with(id)
            }
            Target::Instance(id) => key.with(id),
            Target::Tool(Page::Group(id), i) => key.with((id, i, &self.name)),
            Target::Tool(_, i) => key.with((&self.source, &self.name, i)),
            Target::Journal(kind, s) | Target::Create(kind, s) => key.with((kind, s)),
            _ => key.with(&self.name),
        }
    }
    fn metadata(&self) -> Option<&Entry> {
        if let Target::File(e) = &self.target
            && (e.is_dir || e.modified > 0 || e.created > 0 || e.size > 0)
        {
            Some(e)
        } else {
            None
        }
    }
    fn modified(&self) -> Option<u64> {
        self.metadata()
            .map(|e| {
                if e.modified == 0 {
                    e.created
                } else {
                    e.modified
                }
            })
            .filter(|&t| t != 0)
    }
    fn size(&self) -> Option<u64> {
        self.metadata().filter(|e| !e.is_dir).map(|e| e.size)
    }
    fn kind(&self) -> String {
        match &self.target {
            Target::File(e) if e.is_dir => "Папка".into(),
            Target::File(e) => e
                .path
                .extension()
                .map_or_else(|| "Файл".into(), |s| s.to_string_lossy().to_uppercase()),
            _ => self.source.clone(),
        }
    }
    fn detail(&self, key: Column) -> String {
        match key {
            Column::Date => self
                .modified()
                .and_then(|t| chrono::DateTime::from_timestamp(i64::try_from(t).ok()?, 0))
                .map(|d| {
                    d.with_timezone(&chrono::Local)
                        .format("%d.%m.%Y %H:%M")
                        .to_string()
                }),
            Column::Size => self.size().map(|n| {
                if n >= 1048576 {
                    format!("{:.1} МБ", n as f64 / 1048576.)
                } else if n >= 1024 {
                    format!("{:.1} КБ", n as f64 / 1024.)
                } else {
                    format!("{n} Б")
                }
            }),
            Column::Type => Some(self.kind()),
            _ => None,
        }
        .unwrap_or_else(|| self.source.clone())
    }
}
fn sort_results(rows: &mut [Row], order: OrderBy) {
    if order.column == Column::Relevance {
        return;
    }
    // Keep direct actions above regular hits and the web fallback below them.
    let priority = |r: &Row| match r.target {
        Target::Calculator(_) | Target::Url(_) | Target::Create(..) => 0,
        Target::Web(_) => 2,
        _ => 1,
    };
    rows.sort_by(|a, b| {
        priority(a)
            .cmp(&priority(b))
            .then_with(|| match order.column {
                Column::Name => {
                    order.compare(Some(a.name.to_lowercase()), Some(b.name.to_lowercase()))
                }
                Column::Type => order.compare(Some(a.kind()), Some(b.kind())),
                Column::Date => order.compare(a.modified(), b.modified()),
                Column::Size => order.compare(a.size(), b.size()),
                Column::Relevance => std::cmp::Ordering::Equal,
            })
    });
}

const PAGES: [(&str, &str); 6] = [
    (
        "Оформление",
        "стекло материалы эффекты mica acrylic цвет анимация тема светлая тёмная обои значки фон вид appearance theme",
    ),
    (
        "Панели",
        "активация скрыть виджеты размеры капсулы группировка мониторы папки раскладка импорт panels widgets",
    ),
    (
        "Управление",
        "горячие клавиши сочетания автозапуск жесты режим игры everything двойной щелчок ctrl hotkey startup",
    ),
    (
        "Данные",
        "резервные копии восстановление перенос архив облако синхронизация webdav backup",
    ),
    (
        "Поиск",
        "история запросов источники ярлыки приложения движок google яндекс интернет избранное search",
    ),
    (
        "О программе",
        "версия обновления выпуск лицензия диагностика github update about",
    ),
];
fn load_entry(path: PathBuf) -> Entry {
    // Filesystem probes for index hits run on the worker, never the UI thread.
    let attrs = path.symlink_metadata().ok();
    let stamp = |value: Option<std::time::SystemTime>| {
        value
            .and_then(|s| s.duration_since(std::time::UNIX_EPOCH).ok())
            .map_or(0, |s| s.as_secs())
    };
    Entry {
        name: path
            .file_name()
            .unwrap_or_default()
            .to_string_lossy()
            .into_owned(),
        path,
        is_dir: attrs.as_ref().is_some_and(std::fs::Metadata::is_dir),
        size: attrs.as_ref().map_or(0, std::fs::Metadata::len),
        modified: stamp(attrs.as_ref().and_then(|m| m.modified().ok())),
        created: stamp(attrs.as_ref().and_then(|m| m.created().ok())),
    }
}
fn rank(rows: &mut Vec<Row>, q: &str, pref: &crate::find::Preferences) {
    use crate::model::path_key;
    let usage: std::collections::HashMap<_, _> = pref
        .usage
        .iter()
        .map(|(path, n, last)| (path_key(path), (*n, *last)))
        .collect();
    let now = chrono::Utc::now().timestamp();
    let query = q.to_lowercase().replace('ё', "е");
    rows.sort_by_cached_key(|r| {
        let name = r.name.to_lowercase().replace('ё', "е");
        let mut score: i32 = if name == query {
            130
        } else if name.starts_with(&query) {
            90
        } else if name.split_whitespace().any(|w| w.starts_with(&query)) {
            68
        } else {
            42
        };
        match &r.target {
            Target::Create(_, _) | Target::Calculator(_) => score = 2000,
            Target::Url(_) => score = 1900,
            Target::Web(_) => score = -2000,
            Target::Store(_) => score += 20,
            Target::File(e) => {
                let p = path_key(&e.path);
                if let Some((n, t)) = usage.get(&p) {
                    let days = now.saturating_sub(*t).max(0) / 86400;
                    score += (*n).min(8) as i32 * 2 + (12 - days).max(0) as i32;
                }
                if r.source == "Закреплено" {
                    score += 30;
                }
                if r.source == "Приложение" {
                    score += 20;
                }
                if [
                    "\\.git\\",
                    "\\node_modules\\",
                    "\\appdata\\local\\temp\\",
                    "\\bin\\debug\\",
                    "\\obj\\release\\",
                    "\\$recycle.bin\\",
                    "\\cache\\",
                    "\\caches\\",
                ]
                .iter()
                .any(|s| p.contains(s))
                {
                    score -= 50;
                }
                if [".part", ".partial", ".crdownload", ".download", ".tmp"]
                    .iter()
                    .any(|s| p.ends_with(s))
                {
                    score -= 60;
                }
            }
            _ => {}
        }
        std::cmp::Reverse(score)
    });
    let mut seen = HashSet::new();
    rows.retain(|r| !matches!(&r.target,Target::File(e) if !seen.insert(path_key(&e.path))));
}
impl Desk {
    fn rows(&self, filter: &crate::find::Filter, indexed: &[Entry]) -> Vec<Row> {
        self.rows_with_answer(filter, indexed, self.search.answer)
    }
    fn rows_with_answer(
        &self,
        filter: &crate::find::Filter,
        indexed: &[Entry],
        answer: Option<f64>,
    ) -> Vec<Row> {
        let q = filter.text.as_str();
        let pref = &self.options.discover;
        if let Some(engine) = filter.explicit_web {
            return pref
                .explicit_url(engine, q)
                .map(|(name, url)| Row::new(q, "\u{e774}", name, Target::Web(url)))
                .into_iter()
                .collect();
        }
        let permitted = |e: &Entry| pref.categories.enabled(file_category(&e.path, e.is_dir));
        let allowed_path = |p: &Path| pref.categories.enabled(file_category(p, false));
        if let Some(kind) = filter.create {
            return if q.trim().is_empty() {
                vec![]
            } else {
                vec![Row::new(
                    q.lines().next().unwrap_or_default(),
                    journal_tool(kind).icon(),
                    if kind == Kind::Tasks {
                        "Новая задача"
                    } else {
                        "Новая заметка"
                    },
                    Target::Create(kind, q.to_owned()),
                )]
            };
        }
        let all = filter.only.is_none() && !filter.file_rules();
        let allow = |kind| {
            pref.categories.enabled(kind)
                && (all
                    || (!filter.file_rules()
                        && (filter.only == Some(kind)
                            || (kind == "cmd" && filter.only == Some("commands")))))
        };
        let mut rows = vec![];
        if all && q.is_empty() {
            let mut seen = HashSet::new();
            for (list, title) in [(&pref.favorites, "Избранное"), (&pref.history, "История")]
            {
                for text in list
                    .iter()
                    .filter(|s| seen.insert(s.to_lowercase()))
                    .take(10)
                {
                    rows.push(Row::new(text, SEARCH, title, Target::Query(text.clone())));
                }
            }
            let mut seen = HashSet::new();
            for (list, title) in [(&pref.pinned, "Закреплено"), (&pref.recent, "Недавние")]
            {
                for path in list
                    .iter()
                    .filter(|p| allowed_path(p) && seen.insert(crate::model::path_key(p)))
                {
                    rows.push(Row::path(path, title));
                }
            }
        }
        if all && !q.is_empty() {
            for path in &pref.pinned {
                if allowed_path(path)
                    && matches(&path.file_name().unwrap_or_default().to_string_lossy(), q)
                {
                    rows.push(Row::path(path, "Закреплено"));
                }
            }
            if let Some((num, s)) = calculator::evaluate(q, answer) {
                rows.push(Row::new(
                    s,
                    "\u{e8ef}",
                    "Калькулятор",
                    Target::Calculator(num),
                ));
            }
            if pref.web
                && let Some(url) = crate::find::direct(q)
            {
                rows.push(Row::new(q, "\u{e774}", "Открыть адрес", Target::Url(url)));
            }
        }
        if allow("cmd") {
            for (s, icon, action) in [
                (
                    "Сортировка файлов",
                    "\u{e8b5}",
                    Target::Tool(Page::Rules, 0),
                ),
                ("Показать или скрыть панели", EYE, Target::Toggle),
                ("Поверх остальных окон", "\u{e74a}", Target::Raise),
            ] {
                if matches(s, q) {
                    rows.push(Row::new(s, icon, "Команда", action));
                }
            }
        }
        if pref.categories.enabled("settings")
            && (all || filter.only == Some("cmd"))
            && matches("Настройки", q)
        {
            rows.push(Row::new(
                "Настройки",
                PREFS,
                "Команда",
                Target::Tool(Page::Settings, 0),
            ));
        }
        if allow("settings") && !(q.is_empty() && all) {
            for (i, (name, terms)) in PAGES.iter().enumerate() {
                if matches(&format!("{name} {terms}"), q) {
                    rows.push(Row::new(
                        *name,
                        PREFS,
                        "Настройки",
                        Target::Tool(Page::Settings, i),
                    ));
                }
            }
        }
        if allow("widget") || (filter.only == Some("cmd") && pref.categories.enabled("widget")) {
            for t in Tool::ALL {
                if matches(&format!("{} {t:?}", t.name()), q) {
                    rows.push(Row::new(
                        t.name(),
                        t.icon(),
                        "Виджет",
                        Target::Tool(Page::Tool(t), 0),
                    ));
                }
            }
            for r in &self.instances {
                if matches(&r.label, q) {
                    rows.push(Row::new(
                        &r.label,
                        r.pin.tool.icon(),
                        "Окно виджета",
                        Target::Instance(r.id),
                    ));
                }
            }
            for p in &self.layout.panels {
                for (i, tab) in p.tabs.iter().enumerate() {
                    if matches(&tab.name, q) {
                        rows.push(Row::new(
                            &tab.name,
                            FOLDER,
                            "Вкладка",
                            Target::Tool(Page::Group(p.id), i),
                        ));
                    }
                }
            }
        }
        if q.is_empty() && all {
            return rows;
        }
        let mut seen = HashSet::new();
        if pref.personal && (allow("task") || allow("note") || allow("clip")) {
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
        if filter.includes_files() && pref.categories.files(filter.only) {
            for tab in self.layout.panels.iter().flat_map(|p| &p.tabs) {
                if let Some(Ok(entries)) = self.lib.rows(tab.id) {
                    for e in entries.iter() {
                        if rows.len() >= 200 {
                            break;
                        }
                        if matches(&e.name, q)
                            && filter.fits(e)
                            && permitted(e)
                            && seen.insert(e.path.clone())
                        {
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
            if self.options.everything {
                for e in indexed {
                    if filter.fits(e) && permitted(e) {
                        rows.push(Row::new(
                            &e.name,
                            FOLDER,
                            "Everything",
                            Target::File(e.clone()),
                        ));
                    }
                }
            }
        }
        rank(&mut rows, q, pref);
        rows.truncate(200);
        if all
            && pref.web
            && !q.starts_with(['=', '＝'])
            && !rows
                .iter()
                .any(|r| matches!(r.target, Target::Url(_) | Target::Calculator(_)))
            && let Some(url) = pref.search_url(q)
        {
            rows.push(Row::new(q, "\u{e774}", pref.provider().0, Target::Web(url)));
        }
        rows
    }
    pub fn results(&mut self, ui: &mut Ui, popup: bool) {
        let q = if popup {
            self.quick_query.trim_start()
        } else {
            self.query.trim_start()
        }
        .to_owned();
        let mut filter = crate::find::Filter::from(&q);
        let slot = usize::from(popup);
        let view = &mut self.search.views[slot];
        let pref = &mut self.options.discover;
        if view.editing {
            ui.horizontal(|ui| {
                caption(ui, "КАТЕГОРИИ ПОИСКА");
                if ui.button("Готово").clicked() {
                    view.editing = false;
                    view.tab = None;
                    if popup {
                        view.refocus = true;
                    } else {
                        self.start_search = true;
                    }
                    ui.ctx().request_repaint();
                }
            });
            ScrollArea::vertical()
                .id_salt("search-category-editor")
                .show(ui, |ui| pref.categories_ui(ui));
            return;
        }
        if filter.bad {
            ui.weak(
                "Проверьте тип, расширение, размер или дату. Примеры есть в настройках поиска.",
            );
            return;
        }
        if filter.plain() && calculator::evaluate(&filter.text, self.search.answer).is_none() {
            if view.tabs(ui, pref, q.is_empty()) {
                if popup {
                    view.refocus = true;
                } else {
                    self.start_search = true;
                }
            }
            if view.editing {
                ui.ctx().request_repaint();
                return;
            }
            filter.apply_tab(pref, view.tab);
        }
        let query_id = Id::unique((&q, filter.only));
        let query_changed = view.query != Some(query_id);
        if query_changed {
            view.selected = None;
            view.query = Some(query_id);
        }
        let use_index = self.options.everything
            && filter.includes_files()
            && pref.categories.files(filter.only)
            && !filter.text.starts_with(['=', '＝'])
            && crate::find::direct(&filter.text).is_none()
            && calculator::evaluate(&filter.text, self.search.answer).is_none();
        self.search
            .update(ui.ctx(), &filter.text, use_index, slot, pref);
        if let Some(kind) = filter.create
            && filter.text.is_empty()
        {
            ui.weak(if kind == Kind::Tasks {
                "Введите новую задачу"
            } else {
                "Введите заметку"
            });
            return;
        }
        let view = &self.search.views[slot];
        if let Some(Err(msg)) = &view.results {
            ui.weak(*msg);
        }
        let indexed = match &view.results {
            Some(Ok(entries)) => entries.as_slice(),
            _ => &[],
        };
        let mut rows = self.rows(&filter, indexed);
        let n = rows.len();
        if n == 0 {
            ui.weak(if filter.explicit_web.is_some() {
                if !self.options.discover.web {
                    "Поиск в интернете отключён в настройках."
                } else if filter.text.is_empty() {
                    "Введите запрос после команды."
                } else {
                    "Проверьте адрес поисковой системы в настройках."
                }
            } else if use_index && filter.text.chars().count() >= 2 && view.results.is_none() {
                "Ищу в Everything…"
            } else if filter.only == Some("clip") && filter.text.is_empty() {
                "Введите фрагмент текста из буфера обмена."
            } else {
                "Нет совпадений"
            });
            return;
        }
        let view = &mut self.search.views[slot];
        let can_sort = filter.includes_files()
            && (!q.is_empty() || filter.only.is_some())
            && rows.iter().any(|r| matches!(r.target, Target::File(_)));
        let sorted = can_sort && view.sorting(ui, n);
        let order = if can_sort {
            view.order
        } else {
            OrderBy::default()
        };
        if sorted {
            if popup {
                view.refocus = true;
            } else {
                self.start_search = true;
            }
        }
        sort_results(&mut rows, order);
        let previous = view.locate(&rows);
        let lost = view.selected.is_some() && previous.is_none();
        if lost {
            view.selected = None;
        }
        let pos = &mut previous.unwrap_or_default();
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
        if up || down {
            view.select(&rows, *pos);
        }
        let mut chosen = if !enter || lost {
            None
        } else if web {
            rows.iter().position(|r| matches!(r.target, Target::Web(_)))
        } else if matches!(rows[*pos].target, Target::Web(_))
            && filter.explicit_web.is_none()
            && view.selected.is_none()
        {
            ui.weak("Для поиска в интернете нажмите Shift + Enter.");
            None
        } else {
            Some(*pos)
        };
        let height = (ui.available_height() - 32.).max(60.);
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
                                let res = self.files.search_row(
                                    ui,
                                    &mut self.lib,
                                    e,
                                    &r.detail(order.column),
                                );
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
                            if response.double_clicked() && view.selected == Some(r.identity()) {
                                chosen = Some(idx);
                            } else if response.clicked() || response.secondary_clicked() {
                                view.select(&rows, idx);
                                *pos = idx;
                                ui.ctx().request_repaint();
                            }
                            if *pos == idx && (up || down || sorted || query_changed) {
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
                        ScrollArea::vertical()
                            .id_salt(("search-details", row.identity()))
                            .max_height((height - 30.).max(32.))
                            .show(ui, |ui| {
                                ui.vertical_centered(|ui| {
                                    ui.add_space(14.);
                                    if let Target::File(e) = &row.target
                                        && let Some(id) = self.lib.icon(&e.path)
                                    {
                                        ui.image((id, Vec2::splat(38.)));
                                    } else {
                                        ui.label(
                                            RichText::new(row.icon)
                                                .font(symbols(34.))
                                                .color(accent(ui)),
                                        );
                                    }
                                    ui.add_space(8.);
                                    ui.add(
                                        Label::new(RichText::new(&row.name).font(bold(15.)))
                                            .truncate(),
                                    );
                                    ui.weak(&row.source);
                                    ui.add_space(10.);
                                    if primary(
                                        ui,
                                        match row.target {
                                            Target::Calculator(_) => "Скопировать",
                                            Target::Web(_) => "Искать в интернете",
                                            Target::Create(Kind::Tasks, _) => "Создать задачу",
                                            Target::Create(_, _) => "Добавить заметку",
                                            Target::Query(_) => "Повторить поиск",
                                            _ => "Открыть",
                                        },
                                    )
                                    .clicked()
                                    {
                                        chosen = Some(*pos);
                                    }
                                    if let Target::Query(text) = &row.target {
                                        let pref = &mut self.options.discover;
                                        if ui
                                            .button(if pref.favorites.contains(text) {
                                                "Убрать из избранного"
                                            } else {
                                                "В избранное"
                                            })
                                            .clicked()
                                        {
                                            pref.toggle_favorite(text);
                                        }
                                    } else if crate::find::savable(&q)
                                        && !matches!(row.target, Target::Journal(..))
                                    {
                                        let pref = &mut self.options.discover;
                                        if ui
                                            .button(if pref.favorites.contains(&q) {
                                                "Открепить запрос"
                                            } else {
                                                "Закрепить запрос"
                                            })
                                            .clicked()
                                        {
                                            pref.toggle_favorite(&q);
                                        }
                                    }
                                    if let Target::Create(_, text) | Target::Journal(_, text) =
                                        &row.target
                                    {
                                        ui.add(
                                            Label::new(text.chars().take(180).collect::<String>())
                                                .wrap(),
                                        );
                                    }
                                    if let Target::File(e) = &row.target {
                                        if ui.button("Показать в папке").clicked() {
                                            self.files.notice.check(shell::reveal(&e.path));
                                        }
                                        if ui.button("Копировать путь").clicked() {
                                            ui.ctx().copy_text(e.path.display().to_string());
                                        }
                                        if let Some(size) = row.size() {
                                            ui.weak(format!("{size} байт"));
                                        }
                                        if row.modified().is_some() {
                                            ui.weak(format!(
                                                "Изменено {}",
                                                row.detail(Column::Date)
                                            ));
                                        }
                                        ui.add(
                                            Label::new(
                                                RichText::new(e.path.display().to_string())
                                                    .small()
                                                    .weak(),
                                            )
                                            .wrap(),
                                        );
                                    }
                                });
                            });
                    });
            }
        });
        caption(
            ui,
            if rows.iter().any(|r| matches!(r.target, Target::Web(_))) {
                "↑ ↓  Выбор      Enter или двойной щелчок  Открыть      Shift + Enter  Веб"
            } else {
                "↑ ↓  Выбор      Enter или двойной щелчок  Открыть      Esc  Закрыть"
            },
        );
        if let Some(idx) = chosen {
            self.activate_search(
                ui,
                &rows[idx],
                &q,
                if popup {
                    Source::Popup
                } else {
                    Source::Manager
                },
            );
        }
    }
    fn activate_search(&mut self, ui: &mut Ui, r: &Row, q: &str, source: Source) {
        let popup = source == Source::Popup;
        let desktop = source == Source::Desktop;
        let mut show = false;
        match &r.target {
            Target::Create(k, text) => {
                if let Err(msg) = self.tools.quick_add(*k, text) {
                    self.files.notice.set(msg);
                    return;
                }
                if desktop {
                    self.search.desktop.query.clear();
                    self.search.desktop.mode = None;
                    self.search.desktop.focus = true;
                    self.files.notice.set(if *k == Kind::Tasks {
                        "Задача добавлена"
                    } else {
                        "Заметка добавлена"
                    });
                    ui.ctx().request_repaint();
                } else {
                    self.go(Page::Tool(journal_tool(*k)));
                    if popup {
                        self.quick_query.clear();
                    }
                    show = true;
                }
            }
            Target::Query(text) => {
                if desktop {
                    self.search.desktop.query = text.trim().to_owned();
                    self.search.desktop.mode = None;
                    self.search.desktop.focus = true;
                } else if popup {
                    self.quick_query = text.clone();
                    self.quick_focus = true;
                } else {
                    self.query = text.clone();
                    self.start_search = true;
                }
                ui.ctx().request_repaint();
                return;
            }
            Target::Url(url) => ui.ctx().open_url(OpenUrl::new_tab(url)),
            Target::Instance(id) => {
                let key = crate::widgets::Key::Instance(*id);
                self.expose(key);
                let host = self.groups.focus(key);
                self.expose(host);
                ui.ctx()
                    .send_viewport_cmd_to(host.id(), ViewportCommand::Focus);
            }
            Target::Tool(page, i) => {
                if *page == Page::Settings {
                    self.settings_page = *i;
                }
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
            Target::File(e) => match shell::open(&e.path) {
                Ok(_) => self.options.discover.record(q.trim(), Some(&e.path)),
                Err(e) => {
                    self.files.notice.set(e);
                    return;
                }
            },
            Target::Calculator(number) => {
                if desktop {
                    self.search.desktop.answer = Some(*number);
                } else {
                    self.search.answer = Some(*number);
                }
                ui.ctx().copy_text(r.name.clone());
                self.files
                    .notice
                    .set("Результат скопирован. Введите ans для следующего расчёта.");
            }
            Target::Store(id) => self.files.notice.check(crate::find::launch(id)),
            Target::Web(url) => ui.ctx().open_url(OpenUrl::new_tab(url)),
        }
        if matches!(
            r.target,
            Target::Web(_) | Target::Tool(..) | Target::Store(_) | Target::Instance(_)
        ) {
            self.options.discover.record(q.trim(), None);
        }
        if popup {
            self.quick = None;
            ui.ctx().request_repaint_of(ViewportId::ROOT);
        }
        if show && (popup || desktop) {
            self.show_manager(ui.ctx());
        }
    }
    pub fn launcher(&mut self, ui: &mut Ui, clips: bool) {
        backdrop(ui);
        let ctx = ui.ctx().clone();
        if !clips && self.quick_focus && self.quick_query.is_empty() {
            self.search.views[1] = ResultView::default();
        }
        if !clips
            && self.search.views[1].editing
            && ui.input(|i| i.key_pressed(Key::Escape) && !i.viewport().close_requested())
        {
            self.search.views[1].editing = false;
            self.search.views[1].refocus = true;
            ctx.request_repaint();
            return;
        }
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
                        if self.quick_focus || self.search.views[1].refocus {
                            self.search.views[1].refocus = false;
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

#[cfg(test)]
mod tests {
    use super::*;
    use crate::find::{Filter, Preferences, results::Categories};
    #[test]
    fn search_popup_fresh_open_forgets_personal_tab_and_navigation_stays_local() {
        let ctx = Context::default();
        crate::style::fonts(&ctx);
        crate::style::theme(&ctx, true);
        let mut desk = Desk::new(&ctx, crate::model::Layout::default(), "layout.json".into());
        desk.options.discover.categories = Categories::parse("+note,+settings");
        desk.search.views[1].tab = Some("note");
        desk.search.views[1].editing = true;
        desk.quick_focus = true;
        let frame = |desk: &mut Desk, key: Option<Key>| {
            let mut input = RawInput {
                screen_rect: Some(Rect::from_min_size(Pos2::ZERO, vec2(740., 420.))),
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
            ctx.run_ui(input, |ui| desk.launcher(ui, false))
                .drop_without_applying_deltas();
        };
        frame(&mut desk, None);
        assert_eq!(desk.search.views[1].tab, None);
        assert!(!desk.search.views[1].editing);
        desk.quick_query = "настройки:".into();
        frame(&mut desk, None);
        frame(&mut desk, Some(Key::ArrowDown));
        let rows = desk.rows(&Filter::from("настройки:"), &[]);
        assert_eq!(desk.search.views[1].locate(&rows), Some(1));
        assert!(desk.search.views[0].selected.is_none());
        desk.search.views[1].editing = true;
        frame(&mut desk, None);
        assert!(desk.search.views[1].editing);
    }
    #[test]
    fn search_layout_legacy_settings_tab_scope_and_disabled_categories() {
        let mut desk = Desk::new(
            &Context::default(),
            crate::model::Layout::default(),
            "layout.json".into(),
        );
        let mut pref: Preferences = serde_json::from_str(r#"{"personal":true}"#).unwrap();
        assert_eq!(pref.categories, Categories::default());
        pref.categories = Categories::parse("note:tab,settings:tab,todo:off,image:off");
        pref.default_tab = "note".into();
        let data = serde_json::to_string(&pref).unwrap();
        desk.options.discover = serde_json::from_str(&data).unwrap();
        desk.tools.quick_add(Kind::Notes, "Обновления").unwrap();
        desk.tools.quick_add(Kind::Tasks, "Обновления").unwrap();
        let pref = &mut desk.options.discover;
        pref.validate();
        let mut f = Filter::from("Обновления");
        f.apply_tab(pref, None);
        assert_eq!(f.only, Some("note"));
        assert!(!f.includes_files());
        let mut explicit = Filter::from("settings:обновления");
        explicit.apply_tab(pref, Some("note"));
        assert_eq!(explicit.only, Some("settings"));
        assert!(matches!(
            desk.rows(&f, &[])[0].target,
            Target::Journal(Kind::Notes, _)
        ));
        assert!(desk.rows(&Filter::from("todo:Обновления"), &[]).is_empty());
        assert_eq!(desk.rows(&explicit, &[]).len(), 1);
        let mut file = sample_file("D:/Пример.png", 8, 99);
        desk.options.everything = true;
        assert_eq!(
            desk.rows(&Filter::from("Пример"), std::slice::from_ref(&file))
                .iter()
                .filter(|r| matches!(r.target, Target::File(_)))
                .count(),
            0
        );
        assert!(
            desk.rows(&Filter::from("фото:Пример"), std::slice::from_ref(&file))
                .is_empty()
        );
        file.is_dir = true;
        assert_eq!(
            desk.rows(&Filter::from("папки:Пример"), std::slice::from_ref(&file))
                .len(),
            1
        );
        let mut files = Filter::from("Пример");
        files.apply_tab(&desk.options.discover, Some("file"));
        assert!(files.fits(&file));
        assert!(!Filter::from("файл:Пример").fits(&file));
        let pref = &mut desk.options.discover;
        pref.personal = false;
        assert_eq!(pref.visible_tab("note"), "all");
        pref.personal = true;
        assert_eq!(pref.visible_tab("note"), "note");
        pref.categories = Categories::default();
        pref.validate();
        assert_eq!(pref.default_tab, "all");
    }
    fn sample_file(path: &str, size: u64, modified: u64) -> Entry {
        let path = PathBuf::from(path);
        Entry {
            name: path.file_name().unwrap().to_string_lossy().into_owned(),
            path,
            is_dir: false,
            size,
            modified,
            created: 7,
        }
    }
    #[test]
    fn search_web_shortcuts_are_local_until_acceptance_and_never_leak_into_history() {
        let mut desk = Desk::new(
            &Context::default(),
            crate::model::Layout::default(),
            "layout.json".into(),
        );
        for q in [
            "? текст",
            "gh: a/b + c & тип:заметка",
            "я: поиск",
            "тип:буфер личное",
            "тип:заметка личное",
        ] {
            assert!(!crate::find::savable(q), "{q}");
        }
        let f = Filter::from("gh: a/b + c & тип:заметка");
        assert!(!f.includes_files());
        assert_eq!(f.text, "a/b + c & тип:заметка");
        let rows = desk.rows(&f, &[]);
        assert_eq!(rows.len(), 1);
        let Target::Web(url) = &rows[0].target else {
            panic!("ожидался явный поиск")
        };
        let parsed = url::Url::parse(url).unwrap();
        assert_eq!(parsed.host_str(), Some("github.com"));
        assert_eq!(parsed.query_pairs().next().unwrap().1, f.text);
        assert_eq!(desk.rows(&Filter::from("example.org"), &[]).len(), 1);
        desk.options.discover.web = false;
        assert!(desk.rows(&f, &[]).is_empty());
    }
    #[test]
    fn search_sorting_preserves_manual_selection_and_keeps_fallback_last() {
        let mut desk = Desk::new(
            &Context::default(),
            crate::model::Layout::default(),
            "layout.json".into(),
        );
        desk.options.everything = true;
        let files = [
            sample_file("D:/поиск-a.txt", 2, 4),
            sample_file("D:/поиск-b.jpg", 9, 1),
        ];
        let mut rows = desk.rows(&Filter::from("поиск-"), &files);
        let mut view = ResultView::default();
        view.select(&rows, 0);
        view.order.toggle(Column::Size);
        sort_results(&mut rows, view.order);
        assert_eq!(rows[0].name, "поиск-b.jpg");
        assert_eq!(view.locate(&rows), Some(1));
        assert!(matches!(rows.last().unwrap().target, Target::Web(_)));
        view.order.toggle(Column::Date);
        sort_results(&mut rows, view.order);
        assert_eq!(rows[0].name, "поиск-a.txt");
        rows.remove(0);
        assert_eq!(view.locate(&rows), None);
    }
    #[test]
    fn prefixed_actions_do_not_send_personal_text_to_search() {
        let mut desk = Desk::new(
            &Context::default(),
            crate::model::Layout::default(),
            "layout.json".into(),
        );
        desk.tools.quick_add(Kind::Notes, "Небо").unwrap();
        desk.tools.quick_add(Kind::Tasks, "Небо").unwrap();
        for (query, k) in [("note: Небо", Kind::Notes), ("todo:Небо", Kind::Tasks)] {
            let f = Filter::from(query);
            assert!(!f.includes_files());
            let rows = desk.rows(&f, &[]);
            assert_eq!(rows.len(), 1);
            assert!(matches!(rows[0].target,Target::Journal(t,_) if t==k));
        }
        let rows = desk.rows(&Filter::from("задача описание : личное  "), &[]);
        assert!(
            matches!(&rows[0].target,Target::Create(Kind::Tasks,s) if s=="описание : личное  ")
        );
        assert_eq!(rows.len(), 1);
        assert!(matches!(
            desk.rows(&Filter::from("set:обновления"), &[])[0].target,
            Target::Tool(Page::Settings, 5)
        ));
        let mut target = Row::path(Path::new(r"D:\a\b.webp"), "Everything");
        let Target::File(file) = &mut target.target else {
            unreachable!()
        };
        assert!(Filter::from("img: b").fits(file));
        assert!(!Filter::from("doc: b").fits(file));
        file.is_dir = true;
        assert!(Filter::from("папка:").fits(file));
        assert!(!Filter::from("img:").fits(file));
    }
    #[test]
    fn history_limits_custom_provider_and_ranking() {
        let mut pref = Preferences::default();
        pref.record("поиск", None);
        assert!(pref.history.is_empty());
        pref.remember = true;
        for n in 0..60 {
            pref.record(
                &format!("поиск {n}"),
                Some(Path::new(&format!("D:\\test{n}.txt"))),
            );
        }
        assert_eq!(
            (pref.history.len(), pref.recent.len(), pref.usage.len()),
            (20, 12, 48)
        );
        for q in [
            "clip:123",
            "; секрет",
            "+ купить",
            "note:личное",
            "user@site.ru",
            "https://example.org/x",
        ] {
            assert!(!crate::find::savable(q));
        }
        pref.engine = 4;
        pref.custom = "https://example.org/search?q={query}".into();
        let url = pref.search_url("а & +").unwrap();
        assert_eq!(
            url::Url::parse(&url)
                .unwrap()
                .query_pairs()
                .next()
                .unwrap()
                .1,
            "а & +"
        );
        pref.custom = "https://{query}.example.org/".into();
        assert!(pref.search_url("host").is_none());
        let mut rows: Vec<_> = [
            r"C:\.git\report.tmp",
            r"d:\a\report.pdf",
            "D:/a/REPORT.pdf",
            r"D:\report",
        ]
        .into_iter()
        .map(|p| Row::path(Path::new(p), "Everything"))
        .collect();
        rank(&mut rows, "report", &pref);
        assert_eq!(rows.len(), 3);
        assert_eq!(rows[0].name, "report");
        assert_eq!(rows[2].name, "report.tmp");
    }
}
