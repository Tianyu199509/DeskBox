//! Local search sources, typed filters and manually curated suggestions.
pub(crate) mod results;
mod syntax;
use results::{Categories, Engine};
impl Serialize for Categories {
    fn serialize<S: serde::Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        serializer.serialize_str(&self.encode())
    }
}
impl<'de> Deserialize<'de> for Categories {
    fn deserialize<D: serde::Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        Ok(Self::parse(&String::deserialize(deserializer)?))
    }
}
use crate::{model::Entry, style::*, workspace::Desk};
use eframe::egui::*;
use serde::{Deserialize, Serialize};
use std::path::PathBuf;
pub(crate) use syntax::direct;
#[derive(Debug, Serialize, Deserialize)]
#[serde(default)]
pub struct Desktop {
    pub mode: String,
    pub mask: bool,
    pub history: bool,
    pub recent: bool,
}
impl Default for Desktop {
    fn default() -> Self {
        Self {
            mode: "inline".into(),
            mask: false,
            history: true,
            recent: true,
        }
    }
}
impl Desktop {
    pub(crate) fn ui(&mut self, ui: &mut Ui) {
        caption(ui, "ПОИСК НА РАБОЧЕМ СТОЛЕ");
        for (value, title) in [
            ("inline", "Показывать результаты в виджете"),
            ("enter", "Открывать палитру по Enter"),
            ("instant", "Открывать палитру при вводе"),
        ] {
            ui.radio_value(&mut self.mode, value.to_owned(), title);
        }
        ui.checkbox(&mut self.mask, "Скрывать запросы и результаты до наведения");
        ui.checkbox(&mut self.history, "Показывать историю запросов");
        ui.checkbox(&mut self.recent, "Показывать недавние файлы");
        ui.weak("История и недавние файлы появляются только при включённом сохранении запросов.");
    }
}
#[derive(Debug, Serialize, Deserialize)]
#[serde(default)]
pub struct Preferences {
    pub desktop: Desktop,
    pub categories: Categories,
    pub default_tab: String,
    pub store: bool,
    pub menu: bool,
    pub web: bool,
    pub personal: bool,
    pub pinned: Vec<PathBuf>,
    pub engine: u8,
    pub custom: String,
    pub remember: bool,
    pub history: Vec<String>,
    pub favorites: Vec<String>,
    pub recent: Vec<PathBuf>,
    pub usage: Vec<(PathBuf, u32, i64)>,
}
impl Default for Preferences {
    fn default() -> Self {
        Self {
            desktop: Desktop::default(),
            categories: Categories::default(),
            default_tab: "all".into(),
            store: true,
            menu: true,
            web: true,
            personal: true,
            pinned: vec![],
            engine: 0,
            custom: String::new(),
            remember: false,
            history: vec![],
            favorites: vec![],
            recent: vec![],
            usage: vec![],
        }
    }
}
impl Preferences {
    pub fn validate(&mut self) {
        if !matches!(self.desktop.mode.as_str(), "inline" | "enter" | "instant") {
            self.desktop.mode = "inline".into();
        }
        self.default_tab = self
            .categories
            .visible(&self.default_tab.to_ascii_lowercase())
            .into();
        self.pinned.retain(|p| p.is_absolute());
        self.pinned.truncate(32);
        self.engine = self.engine.min(4);
        self.favorites.retain(|q| savable(q));
        self.favorites.truncate(32);
        if !self.remember {
            self.clear_history();
        }
        self.history.retain(|q| savable(q));
        self.history.truncate(20);
        self.recent.retain(|p| p.is_absolute());
        self.recent.truncate(12);
        self.usage.retain(|(p, _, _)| p.is_absolute());
        self.usage.truncate(48);
    }
    pub fn active_tab(&self, tab: Option<&str>, empty: bool) -> &'static str {
        self.visible_tab(tab.unwrap_or(if empty {
            "all"
        } else {
            self.default_tab.as_str()
        }))
    }
    pub fn visible_tab(&self, id: &str) -> &'static str {
        match self.categories.visible(id) {
            "task" | "note" | "clip" if !self.personal => "all",
            "app" if !self.store && !self.menu => "all",
            other => other,
        }
    }
    pub fn explicit_url(&self, engine: Engine, q: &str) -> Option<(&'static str, String)> {
        if !self.web || q.is_empty() {
            return None;
        }
        let (name, base, param) = match engine {
            Engine::Default => return Some((self.provider().0, self.search_url(q)?)),
            Engine::Google => ("Google", "https://www.google.com/search", "q"),
            Engine::Yandex => ("Яндекс", "https://yandex.ru/search/", "text"),
            Engine::DuckDuckGo => ("DuckDuckGo", "https://duckduckgo.com/", "q"),
            Engine::Bing => ("Bing", "https://www.bing.com/search", "q"),
            Engine::GitHub => ("GitHub", "https://github.com/search", "q"),
            Engine::Baidu => ("Baidu", "https://www.baidu.com/s", "wd"),
            Engine::Bilibili => ("Bilibili", "https://search.bilibili.com/all", "keyword"),
        };
        let mut url = url::Url::parse(base).ok()?;
        url.query_pairs_mut().append_pair(param, q);
        Some((name, url.into()))
    }
    pub fn provider(&self) -> (&'static str, &'static str, &'static str) {
        match self.engine {
            3 => ("Bing", "https://www.bing.com/search", "q"),
            4 => ("Свой поиск", "", ""),
            1 => ("Яндекс", "https://yandex.ru/search/", "text"),
            2 => ("DuckDuckGo", "https://duckduckgo.com/", "q"),
            _ => ("Google", "https://www.google.com/search", "q"),
        }
    }
    pub fn search_url(&self, q: &str) -> Option<String> {
        if self.engine == 4 {
            if self.custom.matches("{query}").count() != 1 {
                return None;
            }
            let term = url::form_urlencoded::byte_serialize(q.as_bytes()).collect::<String>();
            let base = self.custom.split_once("{query}")?.0;
            if !base.starts_with("https://") || !base[8..].contains('/') {
                return None;
            }
            let url = url::Url::parse(&self.custom.replace("{query}", &term)).ok()?;
            if url.host_str().is_none()
                || url.password().is_some()
                || !url.username().is_empty()
                || url.scheme() != "https"
            {
                return None;
            }
            return Some(url.into());
        }
        let (_, base, param) = self.provider();
        let mut url = url::Url::parse(base).ok()?;
        url.query_pairs_mut().append_pair(param, q);
        Some(url.into())
    }
    fn clear_history(&mut self) {
        self.history.clear();
        self.usage.clear();
        self.recent.clear();
    }
    // Keep the existing path-only format. A final separator marks a directory,
    // including one selected on a share that we must not probe to draw the UI.
    fn pin_path(&mut self, mut path: PathBuf, folder: bool) {
        if folder {
            path.push("");
        }
        self.pinned.push(path);
    }
    pub(crate) fn record_opened(&mut self, q: &str, entry: &Entry) {
        if self.remember {
            self.record(q, Some(&entry.path));
            if entry.is_dir {
                self.recent[0].push("");
            }
        }
    }
    pub fn record(&mut self, q: &str, path: Option<&std::path::Path>) {
        if !self.remember {
            return;
        }
        if savable(q) {
            self.history
                .retain(|v| v.to_lowercase() != q.to_lowercase());
            self.history.insert(0, q.to_owned());
            self.history.truncate(20);
        }
        if let Some(p) = path {
            let key = crate::model::path_key(p);
            self.recent.retain(|v| {
                crate::model::path_key(v).trim_end_matches('\\') != key.trim_end_matches('\\')
            });
            self.recent.insert(0, p.into());
            self.recent.truncate(12);
            let mut count = 0;
            if let Some(i) = self
                .usage
                .iter()
                .position(|(v, ..)| crate::model::path_key(v) == key)
            {
                count = self.usage.remove(i).1;
            }
            self.usage.insert(
                0,
                (
                    p.into(),
                    count.saturating_add(1),
                    chrono::Utc::now().timestamp(),
                ),
            );
            self.usage.truncate(48);
        }
    }
    pub fn toggle_favorite(&mut self, q: &str) {
        if let Some(i) = self
            .favorites
            .iter()
            .position(|v| v.to_lowercase() == q.to_lowercase())
        {
            self.favorites.remove(i);
        } else if savable(q) && self.favorites.len() < 32 {
            self.favorites.insert(0, q.to_owned());
        }
    }
}
pub(crate) fn savable(q: &str) -> bool {
    !q.trim().is_empty()
        && q.chars().count() <= 160
        && !q.contains(['\r', '\n', '\\', '/', '?', '@', '='])
        && {
            let filter = Filter::from(q);
            !filter.bad
                && filter.create.is_none()
                && filter.explicit_web.is_none()
                && !matches!(filter.only, Some("task" | "note" | "clip"))
        }
        && direct(q).is_none()
}
pub struct App {
    pub name: String,
    pub id: String,
}
pub fn packaged() -> Vec<App> {
    if crate::testing() {
        return vec![];
    }
    use windows::{Management::Deployment::PackageManager, Win32::System::Com::*, core::HSTRING};
    let mut rows = Vec::new();
    let initialized = unsafe { CoInitializeEx(None, COINIT_MULTITHREADED) }.is_ok();
    if let Ok(packages) =
        PackageManager::new().and_then(|m| m.FindPackagesByUserSecurityId(&HSTRING::new()))
    {
        for package in packages.into_iter().take(2500) {
            if package.IsFramework().unwrap_or(false)
                || package.IsResourcePackage().unwrap_or(false)
            {
                continue;
            }
            if let Ok(entries) = package.GetAppListEntries() {
                for app in entries {
                    if let (Ok(name), Ok(id)) = (
                        app.DisplayInfo().and_then(|i| i.DisplayName()),
                        app.AppUserModelId(),
                    ) {
                        let id = id.to_string();
                        if !name.is_empty()
                            && id.contains('!')
                            && !id.contains(['\\', '/', ':', '"'])
                        {
                            rows.push(App {
                                name: name.to_string(),
                                id,
                            });
                        }
                    }
                }
            }
        }
    }
    if initialized {
        unsafe { CoUninitialize() }
    }
    rows.sort_by_cached_key(|a| a.name.to_lowercase());
    rows.dedup_by(|a, b| a.id == b.id);
    rows
}
pub fn launch(id: &str) -> Result<(), String> {
    if crate::testing() || id.contains(['\\', '/', ':', '"']) || !id.contains('!') {
        return Err("Недоступное приложение".into());
    }
    use windows::Win32::System::Com::*;
    use windows::Win32::UI::Shell::*;
    use windows::core::{HSTRING, PCWSTR};
    unsafe {
        let manager: IApplicationActivationManager =
            CoCreateInstance(&ApplicationActivationManager, None, CLSCTX_LOCAL_SERVER)
                .map_err(|e| e.to_string())?;
        manager
            .ActivateApplication(&HSTRING::from(id), PCWSTR::null(), AO_NONE)
            .map(|_| ())
            .map_err(|e| e.to_string())
    }
}
#[derive(Default)]
pub struct Filter {
    pub text: String,
    pub only: Option<&'static str>,
    pub typed_scope: bool,
    ext: Vec<String>,
    folder: String,
    after: Option<u64>,
    larger: Option<u64>,
    pub bad: bool,
    pub create: Option<crate::extras::Kind>,
    pub explicit_web: Option<Engine>,
}
impl Filter {
    pub fn from(raw: &str) -> Self {
        let mut f = Self::default();
        if let Some((engine, term)) = results::web(raw) {
            f.explicit_web = Some(engine);
            f.text = term.to_owned();
            return f;
        }
        if let Some((kind, body)) = syntax::quick(raw) {
            f.create = Some(kind);
            f.text = body.to_owned();
            return f;
        }
        let (scope, raw) = syntax::split(raw);
        f.only = scope;
        f.typed_scope = scope.is_some();
        let mut words = vec![];
        for tok in raw.split_whitespace() {
            let lower = tok.to_lowercase();
            let Some((k, v)) = lower.split_once(':') else {
                words.push(tok);
                continue;
            };
            match k {
                "тип" | "type" => {
                    let chosen = match v {
                        "файл" | "файлы" | "file" => Some("file"),
                        "папка" | "папки" | "dir" => Some("dir"),
                        "приложение" | "app" => Some("app"),
                        "задача" | "task" => Some("task"),
                        "заметка" | "note" => Some("note"),
                        "буфер" | "clip" => Some("clip"),
                        _ => None,
                    };
                    f.bad |= chosen.is_none() || f.only.is_some() && f.only != chosen;
                    f.only = chosen;
                }
                "расш" | "ext" => {
                    f.ext = v
                        .split(',')
                        .map(|s| s.trim_start_matches('.').to_string())
                        .filter(|x| !x.is_empty())
                        .collect();
                    f.bad |= f.ext.is_empty();
                }
                "в" | "in" => {
                    f.folder = v.to_string();
                    f.bad |= v.is_empty();
                }
                "после" | "after" => {
                    use chrono::TimeZone;
                    f.after = chrono::NaiveDate::parse_from_str(v, "%Y-%m-%d")
                        .ok()
                        .and_then(|date| date.and_hms_opt(0, 0, 0))
                        .and_then(|d| chrono::Local.from_local_datetime(&d).earliest())
                        .map(|d| d.timestamp().max(0) as u64);
                    f.bad |= f.after.is_none();
                }
                "больше" | "mb" => {
                    f.larger = v.parse::<u64>().ok().and_then(|n| n.checked_mul(1048576));
                    f.bad |= f.larger.is_none();
                }
                _ => words.push(tok),
            }
        }
        f.text = words.join(" ");
        f
    }
    pub fn file_rules(&self) -> bool {
        !self.ext.is_empty()
            || !self.folder.is_empty()
            || self.larger.is_some()
            || self.after.is_some()
    }
    pub fn plain(&self) -> bool {
        self.only.is_none()
            && self.create.is_none()
            && self.explicit_web.is_none()
            && !self.file_rules()
            && !self.text.starts_with(['=', '＝'])
            && direct(&self.text).is_none()
    }
    pub fn apply_tab(&mut self, pref: &Preferences, tab: Option<&str>) {
        if !self.plain() {
            return;
        }
        self.only = match pref.active_tab(tab, self.text.is_empty()) {
            "all" => None,
            // A tab respects the category layout. A typed prefix explicitly selects the category.
            "file" => Some("files"),
            "cmd" => Some("commands"),
            id => Some(id),
        };
    }
    pub fn includes_files(&self) -> bool {
        self.create.is_none()
            && self.explicit_web.is_none()
            && (self.typed_scope && self.only == Some("app")
                || matches!(
                    self.only,
                    None | Some(
                        "files" | "file" | "dir" | "doc" | "video" | "archive" | "audio" | "image"
                    )
                ))
    }
    pub fn search_files(&self, pref: &Preferences) -> bool {
        self.includes_files() && (self.typed_scope || pref.categories.files(self.only))
    }
    pub fn use_index(&self, pref: &Preferences, enabled: bool, answer: Option<f64>) -> bool {
        enabled
            && !self.bad
            && self.search_files(pref)
            && !self.text.trim().is_empty()
            && !self.text.starts_with(['=', '＝', '>', '＞'])
            && direct(&self.text).is_none()
            && crate::calculator::evaluate(&self.text, answer).is_none()
    }
    pub fn fits(&self, e: &Entry) -> bool {
        let ext = e
            .path
            .extension()
            .unwrap_or_default()
            .to_string_lossy()
            .to_lowercase();
        !self.bad
            && self.create.is_none()
            && self.only.is_none_or(|x| {
                if x == "files" || (self.typed_scope && x == "file") {
                    true
                } else if e.is_dir {
                    x == "dir"
                } else {
                    x == "file"
                        || (self.typed_scope
                            && x == "app"
                            && file_category(&e.path, false) == "app")
                        || syntax::category(&ext) == Some(x)
                }
            })
            && (self.ext.is_empty()
                || (!e.is_dir
                    && e.path
                        .extension()
                        .is_some_and(|x| self.ext.contains(&x.to_string_lossy().to_lowercase()))))
            && (self.folder.is_empty()
                || e.path
                    .parent()
                    .is_some_and(|p| p.to_string_lossy().to_lowercase().contains(&self.folder)))
            && self.larger.is_none_or(|m| e.size > m)
            && self.after.is_none_or(|t| e.modified >= t)
    }
}
pub(crate) fn file_category(path: &std::path::Path, is_dir: bool) -> &'static str {
    if is_dir {
        return "dir";
    }
    let ext = path
        .extension()
        .unwrap_or_default()
        .to_string_lossy()
        .to_lowercase();
    match ext.as_str() {
        "lnk" | "exe" | "appref-ms" | "url" => "app",
        _ => syntax::category(&ext).unwrap_or("file"),
    }
}

impl Preferences {
    pub fn categories_ui(&mut self, ui: &mut Ui) {
        ui.horizontal_wrapped(|ui| {
            ui.label("Начинать поиск во вкладке");
            let label = self
                .categories
                .0
                .iter()
                .find(|c| c.id == self.default_tab && self.visible_tab(c.id) == c.id)
                .map_or("Все", |c| c.label);
            ComboBox::from_id_salt("default-search-tab")
                .selected_text(label)
                .show_ui(ui, |ui| {
                    ui.selectable_value(&mut self.default_tab, "all".into(), "Все");
                    for c in &self.categories.0 {
                        if self.visible_tab(c.id) == c.id {
                            ui.selectable_value(&mut self.default_tab, c.id.into(), c.label);
                        }
                    }
                });
            if ui.button("Сбросить категории").clicked() {
                self.categories = Categories::default();
                self.default_tab = "all".into();
            }
        });
        ui.weak("«Искать» включает категорию в общую выдачу. Префикс вроде «фото:» выбирает её напрямую. Отключённые источники данных остаются недоступны.");
        let len = self.categories.0.len();
        let mut swap = None;
        Grid::new("search-category-grid")
            .striped(true)
            .spacing(vec2(12., 5.))
            .show(ui, |ui| {
                for text in ["Категория", "Искать", "Вкладка", "Порядок"]
                {
                    ui.strong(text);
                }
                ui.end_row();
                for (i, c) in self.categories.0.iter_mut().enumerate() {
                    ui.label(c.label);
                    let mut enabled = c.enabled;
                    if ui
                        .checkbox(&mut enabled, "")
                        .on_hover_text(format!("Искать · {}", c.label))
                        .changed()
                    {
                        c.search(enabled);
                    }
                    let mut shown = c.shown;
                    if ui
                        .checkbox(&mut shown, "")
                        .on_hover_text(format!("Показывать вкладку · {}", c.label))
                        .changed()
                    {
                        c.tab(shown);
                    }
                    ui.horizontal(|ui| {
                        if ui
                            .add_enabled(i > 0, Button::new("↑"))
                            .on_hover_text("Выше")
                            .clicked()
                        {
                            swap = Some((i, i - 1));
                        }
                        if ui
                            .add_enabled(i + 1 < len, Button::new("↓"))
                            .on_hover_text("Ниже")
                            .clicked()
                        {
                            swap = Some((i, i + 1));
                        }
                    });
                    ui.end_row();
                }
            });
        if let Some((a, b)) = swap {
            self.categories.0.swap(a, b);
        }
        if self.categories.visible(&self.default_tab) == "all" && self.default_tab != "all" {
            self.default_tab = "all".into();
        }
    }
}

impl Desk {
    pub fn discovery_settings(&mut self, ui: &mut Ui) {
        caption(ui, "ИСТОЧНИКИ");
        let pref = &mut self.options.discover;
        ui.checkbox(&mut pref.menu, "Ярлыки меню «Пуск»");
        ui.checkbox(&mut pref.store, "Приложения Microsoft Store");
        ui.checkbox(
            &mut pref.personal,
            "Заметки, задачи и доступный буфер обмена",
        );
        ui.horizontal_wrapped(|ui| {
            ui.checkbox(&mut pref.web, "Поиск в интернете");
            for (i, n) in ["Google", "Яндекс", "DuckDuckGo", "Bing", "Свой"]
                .into_iter()
                .enumerate()
            {
                ui.selectable_value(&mut pref.engine, i as u8, n);
            }
        });
        if pref.engine == 4 {
            ui.add(
                TextEdit::singleline(&mut pref.custom)
                    .hint_text("https://example.org/search?q={query}")
                    .char_limit(2048)
                    .desired_width(ui.available_width()),
            );
            if pref.search_url("test").is_none() {
                ui.weak("Укажите HTTPS-адрес с одним полем {query} после имени сайта.");
            }
        }
        if ui.button("Обновить список приложений").clicked() {
            self.search.refresh_apps();
        }
        ui.add_space(10.);
        pref.desktop.ui(ui);
        ui.add_space(10.);
        ui.collapsing("Категории и вкладки поиска", |ui| {
            pref.categories_ui(ui)
        });
        ui.add_space(10.);
        caption(ui, "РЕКОМЕНДАЦИИ");
        ui.weak("Закреплённые файлы и папки видны в пустом окне поиска.");
        if ui
            .checkbox(
                &mut pref.remember,
                "Помнить запросы и часто открываемые файлы на этом ПК",
            )
            .changed()
            && !pref.remember
        {
            pref.clear_history();
        }
        if pref.remember {
            ui.weak("Сохраняются выбранные запросы и пути. При отключении история очищается. Избранное сохраняется отдельно.");
            if ui.button("Очистить историю").clicked() {
                pref.clear_history();
            }
        }
        let mut remove = None;
        for (i, q) in pref.favorites.iter().enumerate() {
            ui.horizontal(|ui| {
                if ui.small_button("Убрать").clicked() {
                    remove = Some(i);
                }
                ui.add(Label::new(q).truncate());
            });
        }
        if let Some(i) = remove {
            pref.favorites.remove(i);
        }
        let mut change = None;
        for (i, p) in pref.pinned.iter().enumerate() {
            ui.horizontal(|ui| {
                if ui.add_enabled(i > 0, Button::new("↑")).clicked() {
                    change = Some((i, i - 1));
                }
                if ui
                    .add_enabled(i + 1 < pref.pinned.len(), Button::new("↓"))
                    .clicked()
                {
                    change = Some((i, i + 1));
                }
                if ui.button("Убрать").clicked() {
                    change = Some((i, i));
                }
                ui.add(Label::new(p.display().to_string()).truncate());
            });
        }
        if let Some((a, b)) = change {
            if a == b {
                pref.pinned.remove(a);
            } else {
                pref.pinned.swap(a, b)
            }
        }
        ui.horizontal(|ui| {
            for (folder, label) in [(false, "Добавить файл…"), (true, "Добавить папку…")]
            {
                if ui
                    .add_enabled(pref.pinned.len() < 32, Button::new(label))
                    .clicked()
                {
                    let d = rfd::FileDialog::new();
                    if let Some(p) = if folder {
                        d.pick_folder()
                    } else {
                        d.pick_file()
                    } && !pref.pinned.contains(&p)
                    {
                        pref.pin_path(p, folder)
                    }
                }
            }
        });
        ui.add_space(12.);
        caption(ui, "ФИЛЬТРЫ");
        ui.label("фото:  док:  архив:  видео:  музыка:  виджеты:  настройки:  > команды");
        ui.label("«+ Купить хлеб завтра» создаёт задачу, «; Идея» — заметку.");
        ui.weak("«? погода» использует выбранный сайт. Другие команды — я:, g:, bing:, ddg:, gh:, bd:, bili:. Браузер откроется только после подтверждения.");
        ui.label("тип:задача   тип:заметка   тип:буфер   тип:приложение   тип:папка   тип:файл");
        ui.weak("Например, «расш:jpg,png в:снимки после:2026-01-01 больше:2» ищет изображения в указанной папке размером более 2 МБ.");
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn typed() {
        let e = Entry {
            path: PathBuf::from(r"D:\Снимки\Лес.JPG"),
            name: "Лес".into(),
            is_dir: false,
            created: 0,
            modified: 1800000000,
            size: 3000000,
        };
        let f = Filter::from("тип:файл лес в:снимки расш:png,.JPG больше:2 после:2024-02-29");
        assert_eq!(f.text, "лес");
        assert!(f.fits(&e));
        for bad in [
            "тип:папка",
            "тип:фото",
            "расш:",
            "больше:3",
            "после:2023-02-29",
            "больше:18446744073709551615",
        ] {
            assert!(!Filter::from(bad).fits(&e));
        }
        assert_eq!(Filter::from(r"C:\Photo").text, r"C:\Photo");
    }
}

#[test]
fn folder_scope_separates_same_stem_files_and_drive_paths() {
    let folder = Entry {
        path: r"C:\Temp\Specs".into(),
        is_dir: true,
        name: "Specs".into(),
        modified: 0,
        created: 0,
        size: 0,
    };
    let file = Entry {
        path: r"C:\Temp\Specs.txt".into(),
        is_dir: false,
        name: "Specs.txt".into(),
        ..folder.clone()
    };
    for raw in ["folder:Specs", "папка:Specs", "dir： Specs", "文件夹:Specs"] {
        let filter = Filter::from(raw);
        assert_eq!(filter.text, "Specs");
        assert!(filter.fits(&folder) && !filter.fits(&file));
    }
    for raw in [r"C:\Windows", "D:/Specs"] {
        let filter = Filter::from(raw);
        assert_eq!(filter.text, raw);
        assert!(filter.only.is_none());
    }
}

#[test]
fn short_index_query_requires_text_and_respects_disabled_sources() {
    let pref = Preferences::default();
    for q in ["я", "doc:я", "img:ф", "dir:д", "file:я", "папка:Я", "app:а"] {
        assert!(Filter::from(q).use_index(&pref, true, None), "{q}");
        assert!(!Filter::from(q).use_index(&pref, false, None));
    }
    for q in [
        "",
        "  ",
        "doc:",
        "папка:",
        "todo:я",
        ">я",
        "=7+1",
        "note:я",
        "example.org",
    ] {
        assert!(!Filter::from(q).use_index(&pref, true, None), "{q}");
    }
}
