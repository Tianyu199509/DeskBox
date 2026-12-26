//! Snapshots never copy managed files or include the clipboard in portable exports.
mod retention;
mod scope;
use crate::files::journal::Journal;
use crate::{
    model::{self, Layout},
    style::*,
    workspace::{Desk, Dialog},
};
use base64::{Engine, engine::general_purpose::STANDARD};
use chrono::Local;
use eframe::egui::*;
pub(crate) use scope::{Files, Restore, Scope};
use std::{
    fs,
    path::Path,
    sync::mpsc::{self, Receiver},
};
use url::{Position, Url};
use windows::core::{HSTRING, PCWSTR};
const RETENTION: &str = "snapshot_retention";
const RETENTION_PURPOSE: &str = "daily-snapshots-v1";
const MAX: usize = 24 * 1024 * 1024;
type Reply = Result<Option<Layout>, String>;
#[derive(Default)]
pub struct Backup {
    history: crate::transfer::history::History,
    pub archive: crate::archive::Archive,
    pub clock: crate::transfer::Schedule,
    last: String,
    status: String,
    url: String,
    login: String,
    pass: String,
    pending: Option<Receiver<Reply>>,
    received: Option<Box<Restore>>,
    confirm: bool,
    selected: Scope,
    retention: retention::Book,
    sealed: Option<String>,
    review: Option<retention::Plan>,
    retention_notice: String,
}
pub(crate) fn portable(l: &Layout) -> Layout {
    let mut clean = l.clone();
    if let Some(prefs) = clean
        .extras
        .pointer_mut("/options/discover")
        .and_then(|p| p.as_object_mut())
    {
        for key in LOCAL_SEARCH {
            prefs.remove(*key);
        }
    }
    if let Some(o) = clean.extras.as_object_mut() {
        if let Some(files) = o.get_mut("files").and_then(|v| v.as_object_mut()) {
            files.remove("folder_links");
        }
        for key in [
            RETENTION,
            "screens",
            "clipboard_pins",
            "clipboard",
            "clipboard_settings",
        ] {
            o.remove(key);
        }
        if let Some(items) = o.get_mut("instances").and_then(|v| v.as_array_mut()) {
            for entry in items {
                if let Some(data) = entry.get_mut("data").and_then(|v| v.as_object_mut()) {
                    for k in ["clipboard_pins", "clipboard", "clipboard_settings"] {
                        data.remove(k);
                    }
                }
            }
        }
        if let Some(r) = o.get_mut("organizer").and_then(|v| v.as_object_mut()) {
            r.remove("history");
        }
        o.insert("visible".into(), false.into());
    }
    clean
}

const LOCAL_SEARCH: &[&str] = &["history", "recent", "usage", "remember"];

/// Consent and usage always come from this machine, including when loading a
/// legacy JSON snapshot created before these fields were excluded.
pub(crate) fn preserve_search(layout: &mut Layout, local: &serde_json::Value) {
    use serde_json::{Value, json};
    if layout.extras.is_null() {
        layout.extras = json!({});
    }
    let Some(root) = layout.extras.as_object_mut() else {
        return;
    };
    if let Some(files) = root.get_mut("files").and_then(|v| v.as_object_mut()) {
        files.remove("folder_links");
    }
    root.remove(RETENTION);
    if let Some(local_book) = local.get(RETENTION) {
        root.insert(RETENTION.into(), local_book.clone());
    }
    let Some(options) = root
        .entry("options")
        .or_insert_with(|| json!({}))
        .as_object_mut()
    else {
        return;
    };
    let Some(prefs) = options
        .entry("discover")
        .or_insert_with(|| json!({}))
        .as_object_mut()
    else {
        return;
    };
    let old = &local["options"]["discover"];
    for &key in LOCAL_SEARCH {
        prefs.remove(key);
        if (key == "remember" || old["remember"] == true)
            && let Some(v) = old.get(key).filter(|v| !v.is_null())
        {
            prefs.insert(key.into(), Value::clone(v));
        }
    }
}
pub fn save_previous(storage: &Path, layout: &Layout) -> Result<(), String> {
    let name = format!("before-{}.json", Local::now().format("%Y%m%d-%H%M%S-%f"));
    let bytes = serde_json::to_vec_pretty(&portable(layout)).map_err(|e| e.to_string())?;
    retention::safety_copy(storage, &name, &bytes)
}
pub fn write_new(path: &Path, bytes: &[u8]) -> Result<(), String> {
    retention::publish(path, bytes).map(drop)
}
pub fn checked_url(s: &str) -> Result<Url, String> {
    let url = Url::parse(s.trim()).map_err(|_| "Проверьте адрес файла")?;
    let host = url
        .host_str()
        .ok_or("Нет адреса сервера")?
        .trim_end_matches('.');
    if url.scheme() != "https"
        || host == "deskbox.fun"
        || host.ends_with(".deskbox.fun")
        || url.password().is_some()
        || !url.username().is_empty()
        || url.query().is_some()
        || url.fragment().is_some()
        || url.path().ends_with('/')
    {
        return Err(
            "Укажите HTTPS-адрес файла на собственном сервере без пароля и параметров в ссылке."
                .into(),
        );
    }
    Ok(url)
}
pub(crate) fn basic(login: &str, pass: &str) -> String {
    if login.is_empty() {
        String::new()
    } else {
        format!(
            "Authorization: Basic {}\r\n",
            STANDARD.encode(format!("{login}:{pass}"))
        )
    }
}

pub(crate) fn dav(url: &Url, method: &str, headers: &str, body: &[u8]) -> Result<Vec<u8>, String> {
    let host = HSTRING::from(url.host_str().ok_or("Нет сервера")?);
    crate::http::request(
        PCWSTR(host.as_ptr()),
        url.port().unwrap_or(443),
        &url[Position::BeforePath..],
        method,
        headers,
        body,
        if method == "PROPFIND" {
            4 * 1024 * 1024
        } else {
            MAX
        },
    )
    .map_err(str::to_owned)
}

pub(crate) fn webdav(url: Url, login: String, pass: String, payload: Option<Vec<u8>>) -> Reply {
    versioned(url, login, pass, payload, None)
}
fn versioned(
    url: Url,
    login: String,
    pass: String,
    payload: Option<Vec<u8>>,
    version: Option<String>,
) -> Reply {
    let mut headers = basic(&login, &pass);
    if let Some(tag) = version {
        if payload.is_some() || !crate::transfer::history::strong(&tag) {
            return Err("Проверьте версию файла на сервере".into());
        }
        headers.push_str(&format!("If-Match: {tag}\r\nCache-Control: no-cache\r\n"));
    }
    let request = |method: &str, headers: &str, body: &[u8]| dav(&url, method, headers, body);
    if let Some(body) = payload {
        if body.len() > MAX {
            return Err("Копия больше 24 МБ".into());
        }
        crate::transfer::verify::publish(&body, &headers, request)?;
        return Ok(None);
    }
    let response = request("GET", &headers, &[])?;
    let mut layout = portable(&model::decode(&response)?);
    // A remote copy cannot silently enable integrations, monitoring or restore
    // a local undo stack. Refuse UNC and device paths before polling the shell.
    if layout
        .panels
        .iter()
        .flat_map(|p| &p.tabs)
        .any(|t| !t.folder.is_absolute() || t.folder.to_string_lossy().starts_with(['\\', '/']))
    {
        return Err("В копии есть сетевой или некорректный путь. Проверьте копию вручную.".into());
    }
    if let Some(o) = layout.extras.as_object_mut() {
        o.remove("options");
        o.remove("organizer");
    }
    Ok(Some(layout))
}
impl Backup {
    // Only the local profile can attest ownership. Never seal on every frame:
    // DPAPI output changes on every call and would trigger endless saves.
    pub(crate) fn from_extras(data: &serde_json::Value, path: &Path) -> Self {
        let mut b = Self::default();
        let Some(value) = data.get(RETENTION) else {
            return b;
        };
        let load = || -> Result<retention::Book, String> {
            let raw = value
                .as_str()
                .filter(|s| s.len() <= MAX)
                .ok_or("Нет данных")?;
            let bytes = STANDARD.decode(raw).map_err(|_| "Ошибка формата")?;
            let mut book: retention::Book = Journal::new(path, RETENTION_PURPOSE).decode(&bytes)?;
            book.normalize()?;
            Ok(book)
        };
        match load() {
            Ok(book) => {
                b.retention = book;
                b.sealed = value.as_str().map(str::to_owned);
            }
            Err(_) => {
                b.retention_notice =
                    "Журнал не прошёл проверку. Учёт выключен. Прежние копии сохранены.".into();
            }
        }
        b
    }
    pub(crate) fn persist_retention(&self, extras: &mut serde_json::Value) {
        if let Some(sealed) = &self.sealed {
            extras[RETENTION] = sealed.clone().into();
        } else if let Some(root) = extras.as_object_mut() {
            root.remove(RETENTION);
        }
    }
    fn seal_retention(&mut self, path: &Path) -> Result<(), String> {
        self.review = None;
        match Journal::new(path, RETENTION_PURPOSE).encode(&self.retention) {
            Ok(data) if data.len() <= MAX / 4 * 3 => {
                self.sealed = Some(STANDARD.encode(data));
                Ok(())
            }
            _ => {
                self.sealed = None;
                self.retention.enabled = false;
                Err(
                    "Не удалось защитить журнал снимков. Учёт выключен. Сами файлы сохранены."
                        .into(),
                )
            }
        }
    }

    pub fn schedule(&mut self, path: &Path) {
        let date = self.retention.slot(Local::now());
        if self.last == date || path.symlink_metadata().is_err() {
            return;
        }
        self.last = date.clone();
        let result = retention::read_source(path).and_then(|raw| {
            let layout = model::decode_with_backup(&raw, || {
                retention::read_source(&path.with_added_extension("bak"))
            })?;
            drop(raw);
            let bytes = serde_json::to_vec(&portable(&layout)).map_err(|e| e.to_string())?;
            self.retention.publish_daily(path, &date, &bytes)
        });
        match result {
            Ok(false) => {}
            Ok(true) => {
                self.status = format!("Снимок за {date} сохранён");
                if self.retention.enabled
                    && let Err(e) = self.seal_retention(path)
                {
                    self.retention_notice = e;
                }
            }
            Err(e) => self.status = e,
        }
    }

    fn server_editable(&self) -> bool {
        self.pending.is_none() && self.received.is_none() && !self.history.busy()
    }
    // Receiving data never opens a modal or changes an existing confirmation.
    fn poll_reply(&mut self) {
        let Some(rx) = &self.pending else { return };
        let result = match rx.try_recv() {
            Ok(reply) => reply,
            Err(mpsc::TryRecvError::Empty) => return,
            Err(mpsc::TryRecvError::Disconnected) => Err("Передача прервана".into()),
        };
        self.pending = None;
        match result.and_then(|value| value.map(Restore::remote).transpose()) {
            Ok(Some(plan)) => self.received = Some(Box::new(plan)),
            Ok(None) => self.status = "Копия сохранена и проверена".into(),
            Err(e) => self.status = e,
        }
    }
    fn review_received(&mut self, dialog: &mut Option<Dialog>) {
        if dialog.is_none()
            && let Some(plan) = self.received.take()
        {
            *dialog = Some(Dialog::Restore(plan));
        }
    }
    fn dismiss_received(&mut self) {
        self.received = None;
        self.status = "Полученная копия не применена".into();
    }
    pub(crate) fn cancel_pending(&mut self) {
        // Drop the reply channel. A request already sent cannot be recalled.
        self.pending = None;
        self.received = None;
        self.confirm = false;
        self.status.clear();
        self.pass.clear();
        self.clock = Default::default();
        self.history = Default::default();
        self.archive = Default::default();
        self.review = None;
    }
    pub(crate) fn fixture_history(&mut self, active: bool) {
        if !crate::testing() {
            return;
        }
        self.history = Default::default();
        if active {
            self.url = "https://example.test/backups/GlideRust.json".into();
            self.history.fixture(&checked_url(&self.url).unwrap());
        } else if self.url == "https://example.test/backups/GlideRust.json" {
            self.url.clear();
        }
    }
    fn server_form(&mut self, ui: &mut Ui) {
        let editable = self.server_editable() && !self.history.confirming();
        ui.add_enabled_ui(editable, |ui| {
            if ui
                .add(
                    TextEdit::singleline(&mut self.url)
                        .id(Id::unique(("glide-webdav", "url")))
                        .interactive(editable)
                        .hint_text("https://…/GlideRust.json")
                        .desired_width(f32::INFINITY),
                )
                .changed()
            {
                self.confirm = false;
                self.pass.clear();
                self.history = Default::default();
            }
            ui.horizontal_wrapped(|ui| {
                if ui
                    .add(
                        TextEdit::singleline(&mut self.login)
                            .id(Id::unique(("glide-webdav", "login")))
                            .interactive(editable)
                            .hint_text("Логин")
                            .desired_width(155.),
                    )
                    .changed()
                {
                    self.confirm = false;
                    self.history = Default::default();
                    self.pass.clear();
                }
                if ui
                    .add(
                        TextEdit::singleline(&mut self.pass)
                            .id(Id::unique(("glide-webdav", "password")))
                            .interactive(editable)
                            .password(true)
                            .hint_text("Пароль приложения")
                            .desired_width(180.),
                    )
                    .changed()
                {
                    self.confirm = false;
                    self.history = Default::default();
                }
            });
        });
    }
    fn start(&mut self, payload: Option<Vec<u8>>) {
        if !self.server_editable() {
            return;
        }
        self.confirm = false;
        let url = match checked_url(&self.url) {
            Ok(url) => url,
            Err(e) => {
                self.status = e;
                return;
            }
        };
        self.start_at(url, payload, None);
    }
    fn start_at(&mut self, url: Url, payload: Option<Vec<u8>>, tag: Option<String>) {
        if !self.server_editable() || self.history.confirming() || crate::testing() {
            return;
        }
        self.history = Default::default();
        let (login, pass) = (self.login.clone(), std::mem::take(&mut self.pass));
        let (tx, rx) = mpsc::channel();
        self.pending = Some(rx);
        self.status.clear();
        std::thread::spawn(move || {
            let _ = tx.send(versioned(url, login, pass, payload, tag));
        });
    }
}
impl Desk {
    pub fn copies(&mut self, ui: &mut Ui) {
        caption(ui, "ЛОКАЛЬНЫЕ КОПИИ");
        ui.checkbox(
            &mut self.options.auto_backup,
            "Автоматические снимки в папке snapshots",
        );
        let b = &mut self.backup;
        let cadence_changed = self.options.auto_backup && b.retention.cadence_ui(ui);
        let book_changed = b
            .retention
            .ui(ui, &self.path, &mut b.review, &mut b.retention_notice);
        if (cadence_changed || book_changed)
            && let Err(e) = b.seal_retention(&self.path)
        {
            b.retention_notice = e;
        }
        ui.weak("Копия содержит пути, задачи, заметки и содержимое виджетов. Файлы из папок и буфер обмена в неё не входят.");
        ui.horizontal_wrapped(|ui| {
            if ui.button("Сохранить копию…").clicked()
                && let Some(path) = rfd::FileDialog::new()
                    .set_file_name("GlideRust.json")
                    .add_filter("JSON", &["json"])
                    .save_file()
            {
                self.persist_extras();
                self.backup.status = match serde_json::to_vec_pretty(&portable(&self.layout))
                    .map_err(|e| e.to_string())
                    .and_then(|d| write_new(&path, &d))
                {
                    Ok(()) => "Копия сохранена".into(),
                    Err(e) => e,
                };
            }
            if ui.button("Восстановить…").clicked()
                && let Some(p) = rfd::FileDialog::new()
                    .set_directory(self.path.with_file_name("snapshots"))
                    .add_filter("Glide Rust", &["json", "bak"])
                    .pick_file()
            {
                match model::load(&p) {
                    Ok(v) => match Restore::file(v) {
                        Ok(plan) => self.dialog = Some(Dialog::Restore(Box::new(plan))),
                        Err(e) => self.backup.status = e,
                    },
                    Err(e) => self.backup.status = e,
                }
            }
        });
        ui.add_space(12.);
        if let Some(report) = self.diagnostics(ui) {
            self.backup.status = report;
        }
        ui.add_space(12.);
        self.archive_ui(ui);
        if self.path.with_file_name("clipboard.dpapi").is_file() && ui.button("Сохранить зашифрованную историю буфера…").on_hover_text("Только для восстановления в этой учётной записи Windows. Обычная резервная копия не содержит буфер.").clicked()
            && let Some(file)=rfd::FileDialog::new().set_file_name("clipboard.dpapi").save_file(){
                self.backup.status=match fs::read(self.path.with_file_name("clipboard.dpapi")).map_err(|e|e.to_string()).and_then(|data|write_new(&file,&data)){Ok(())=>"Сохранена отдельная копия DPAPI. Для восстановления откройте её в исходной учётной записи.".into(),Err(e)=>e};
        }
        ui.add_space(10.);
        caption(ui, "ЛИЧНЫЙ СЕРВЕР WEBDAV");
        ui.weak("Для новой копии задайте новое имя файла. Адрес и пароль не сохраняются. Сервер сможет прочитать копию.");
        let b = &mut self.backup;
        b.history.poll();
        b.poll_reply();
        if b.pending.is_some() {
            ui.spinner();
        }
        if b.received.is_some() {
            ui.label("Копия с сервера получена. Данные на компьютере пока не изменены.");
            ui.add_enabled_ui(self.dialog.is_none(), |ui| {
                ui.horizontal_wrapped(|ui| {
                    if ui.button("Проверить полученную копию").clicked() {
                        b.review_received(&mut self.dialog);
                    } else if ui.button("Отменить загрузку").clicked() {
                        b.dismiss_received();
                    }
                });
            });
        }
        let editable = b.server_editable();
        b.server_form(ui);
        if crate::testing()
            && ui.ctx().data(|d| {
                d.get_temp::<bool>(Id::unique("check-dav-history"))
                    .unwrap_or_default()
            })
        {
            ui.scroll_to_cursor_animation(
                Some(Align::TOP),
                eframe::egui::style::ScrollAnimation::none(),
            );
        }
        if let Some((url, tag)) =
            b.history
                .ui(ui, &b.url, &b.login, &b.pass, editable && !b.confirm)
        {
            b.start_at(url, None, tag);
        }
        let editable = b.server_editable() && !b.history.confirming();
        ui.add_enabled_ui(editable, |ui| {
            if b.selected.select(ui, None) {
                b.confirm = false;
            }
            ui.weak(
                "Только выбранные разделы основного окна. История поиска, панели, отдельные \
                     окна, параметры и вложения задач и заметок остаются на ПК.",
            );
            if b.selected.widgets {
                ui.label("В Студии могут храниться текст, адреса и сценарии виджетов.");
            }
            b.clock.ui(ui, &b.url, &b.login, &mut b.pass, b.selected);
        });
        if b.confirm {
            ui.label(format!("Отправить на {} — {}?", b.url, b.selected.label()));
        }
        let mut upload = false;
        ui.add_enabled_ui(editable && !crate::testing(), |ui| {
            ui.horizontal_wrapped(|ui| {
                if b.confirm {
                    if ui.button("Подтвердить отправку копии").clicked() {
                        upload = true;
                    }
                    if ui.button("Отмена").clicked() {
                        b.confirm = false;
                    }
                } else {
                    if ui
                        .add_enabled(b.selected != Scope::default(), Button::new("Отправить…"))
                        .clicked()
                    {
                        b.confirm = true;
                    }
                    if ui.button("Загрузить…").clicked() {
                        b.start(None);
                    }
                }
            })
        });
        if !b.status.is_empty() {
            ui.label(&b.status);
        }
        if upload {
            self.persist_extras();
            match self.backup.selected.encode(&self.layout) {
                Ok(d) => self.backup.start(Some(d)),
                Err(e) => self.backup.status = e,
            }
        }
    }
}
#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn panel_identity_is_never_transferred_between_profiles() {
        let mut layout = Layout {
            extras: serde_json::json!({"files":{"folder_links":"local","view":"list"}}),
            ..Default::default()
        };
        assert!(
            portable(&layout).extras["files"]
                .get("folder_links")
                .is_none()
        );
        Backup::default().persist_retention(&mut layout.extras);
        assert_eq!(layout.extras["files"]["folder_links"], "local");
        preserve_search(&mut layout, &serde_json::json!({}));
        assert!(layout.extras["files"].get("folder_links").is_none());
        assert_eq!(layout.extras["files"]["view"], "list");
    }
    #[test]
    fn transfer_never_contains_local_search_activity() {
        let layout = Layout {
            extras: serde_json::json!({"options":{"discover":{
                "remember":true,"history":["SECRET_QUERY"],"recent":["SECRET_PATH"],
                "usage":[["SECRET_USAGE",2,7]],"categories":{"web":"off"},"favorites":["рецепт"]
            }}}),
            ..Default::default()
        };
        let exported = portable(&layout);
        let prefs = &exported.extras["options"]["discover"];
        for key in ["history", "recent", "usage", "remember"] {
            assert!(prefs.get(key).is_none(), "{key}");
        }
        assert_eq!(prefs["categories"]["web"], "off");
        assert_eq!(prefs["favorites"][0], "рецепт");
        assert_eq!(
            layout.extras["options"]["discover"]["history"][0],
            "SECRET_QUERY"
        );
    }

    #[test]
    fn restore_retains_only_this_computers_history_and_consent() {
        let mut layout = Layout {
            extras: serde_json::json!({"options":{"discover":{
                "remember":true,"history":["remote"],"recent":["foreign"],"usage":[["foreign",2,7]],"engine":3
            }}}),
            ..Default::default()
        };
        let current = serde_json::json!({"options":{"discover":{"remember":true,"history":["локально"],"recent":[],"usage":[]}}});
        preserve_search(&mut layout, &current);
        assert_eq!(
            layout.extras["options"]["discover"]["history"][0],
            "локально"
        );
        assert_eq!(layout.extras["options"]["discover"]["engine"], 3);
        assert!(!layout.extras.to_string().contains("foreign"));
        preserve_search(&mut layout, &serde_json::json!({}));
        assert!(
            layout.extras["options"]["discover"]
                .get("remember")
                .is_none()
        );
        assert!(
            layout.extras["options"]["discover"]
                .get("history")
                .is_none()
        );
    }
    #[test]
    fn retention_authority_stays_local_and_does_not_restore_from_a_copy() {
        let mut l = Layout {
            extras: serde_json::json!({"snapshot_retention":"foreign"}),
            ..Default::default()
        };
        assert!(portable(&l).extras.get("snapshot_retention").is_none());
        preserve_search(&mut l, &serde_json::json!({"snapshot_retention":"local"}));
        assert_eq!(l.extras["snapshot_retention"], "local");
        preserve_search(&mut l, &serde_json::json!({}));
        assert!(l.extras.get("snapshot_retention").is_none());
    }

    #[test]
    fn retention_roundtrip_is_profile_bound_and_confirmation_is_ephemeral() {
        let tmp = tempfile::tempdir().unwrap();
        let path = tmp.path().join("layout.json");
        let mut b = Backup::default();
        b.retention.enabled = true;
        b.retention.limit = 3;
        b.retention
            .publish_daily(&path, "2031-01-01", b"synthetic")
            .unwrap();
        b.retention.rows.get_mut("2031-01-01").unwrap().pinned = true;
        b.seal_retention(&path).unwrap();
        let mut data = serde_json::json!({});
        b.persist_retention(&mut data);
        let other = Backup::from_extras(&data, &tmp.path().join("other/layout.json"));
        assert!(!other.retention.enabled && other.retention.rows.is_empty());
        let loaded = Backup::from_extras(&data, &path);
        assert_eq!(loaded.retention.limit, 3);
        assert!(loaded.retention.rows["2031-01-01"].pinned);
        assert!(loaded.review.is_none());
        data["snapshot_retention"] = "corrupt".into();
        assert!(!Backup::from_extras(&data, &path).retention.enabled);
    }

    #[test]
    fn webdav_reply_waits_for_review_and_never_replaces_an_open_dialog() {
        let (tx, rx) = mpsc::channel();
        let mut b = Backup {
            pending: Some(rx),
            ..Default::default()
        };
        let mut dialog = Some(Dialog::Panels(vec![]));
        let data = Layout {
            extras: serde_json::json!({"notes":["Учебный пример"]}),
            ..Default::default()
        };
        tx.send(Ok(Some(data))).unwrap();
        b.poll_reply();
        assert!(b.pending.is_none());
        assert!(!b.server_editable());
        b.review_received(&mut dialog);
        assert!(matches!(dialog, Some(Dialog::Panels(_))));
        assert!(!b.server_editable());
        dialog = None;
        b.poll_reply();
        assert!(dialog.is_none());
        assert!(!b.server_editable());
        b.review_received(&mut dialog);
        assert!(matches!(dialog, Some(Dialog::Restore(_))));
        assert!(b.server_editable());
    }

    #[test]
    fn restoring_locally_or_dismissing_discards_queued_webdav_data() {
        for restore in [false, true] {
            let (tx, rx) = mpsc::channel();
            let mut b = Backup {
                pending: Some(rx),
                ..Default::default()
            };
            let data = Layout {
                extras: serde_json::json!({"notes":["Учебный пример"]}),
                ..Default::default()
            };
            tx.send(Ok(Some(data))).unwrap();
            b.poll_reply();
            assert!(!b.server_editable());
            if restore {
                b.cancel_pending();
            } else {
                b.dismiss_received();
            }
            let mut dialog = None;
            b.review_received(&mut dialog);
            assert!(dialog.is_none());
            assert!(b.server_editable());
        }
        let (tx, rx) = mpsc::channel();
        let mut b = Backup {
            pending: Some(rx),
            ..Default::default()
        };
        b.cancel_pending();
        assert!(tx.send(Ok(Some(Layout::default()))).is_err());
        assert!(b.server_editable());
    }

    #[test]
    fn pending_transfer_locks_server_fields_and_cannot_be_restarted() {
        let mut b = Backup::default();
        assert!(b.server_editable());
        let (tx, rx) = mpsc::channel();
        b.pending = Some(rx);
        b.pass = "test".into();
        b.status = "wait".into();
        assert!(!b.server_editable());
        b.start(None);
        assert_eq!(b.status, "wait");
        assert_eq!(b.pass, "test");
        tx.send(Ok(None)).unwrap();
        assert!(
            b.pending
                .take()
                .unwrap()
                .try_recv()
                .unwrap()
                .unwrap()
                .is_none()
        );
        assert!(b.server_editable());
    }
    #[test]
    fn pending_server_form_ignores_typed_and_pasted_text_even_with_focus() {
        for field in ["url", "login", "password"] {
            let ctx = Context::default();
            let mut b = Backup::default();
            let frame = |b: &mut Backup, text: &str| {
                let input = RawInput {
                    screen_rect: Some(Rect::from_min_size(Pos2::ZERO, vec2(640., 300.))),
                    events: vec![Event::Text(text.into()), Event::Paste(text.into())],
                    ..Default::default()
                };
                ctx.run_ui(input, |ui| {
                    ui.memory_mut(|m| m.request_focus(Id::unique(("glide-webdav", field))));
                    b.server_form(ui);
                })
                .drop_without_applying_deltas();
            };
            frame(&mut b, "до");
            let state = |b: &Backup| [b.url.clone(), b.login.clone(), b.pass.clone()];
            let saved = state(&b);
            assert!(saved.iter().any(|s| s.contains("до")), "{field}");
            let (_tx, rx) = mpsc::channel();
            b.pending = Some(rx);
            frame(&mut b, "в процессе");
            assert_eq!(state(&b), saved, "{field}");
            b.pending = None;
            frame(&mut b, "после");
            assert_ne!(state(&b), saved, "{field}");
        }
    }
    #[test]
    fn daily_source_refuses_linked_layout_and_backup_and_accepts_plain_fallback() {
        for linked in ["layout", "backup", "neither"] {
            let tmp = tempfile::tempdir().unwrap();
            let path = tmp.path().join("layout.json");
            let backup = path.with_added_extension("bak");
            let good = tmp.path().join("original.json");
            model::save(&good, &Layout::default()).unwrap();
            if linked == "layout" {
                fs::hard_link(&good, &path).unwrap();
            } else {
                fs::write(&path, b"damaged").unwrap();
                if linked == "backup" {
                    fs::hard_link(&good, &backup).unwrap();
                } else {
                    fs::copy(&good, &backup).unwrap();
                }
            }
            let mut b = Backup::default();
            b.schedule(&path);
            let count = tmp
                .path()
                .join("snapshots")
                .read_dir()
                .map_or(0, |entries| entries.count());
            assert_eq!(count, usize::from(linked == "neither"), "{linked}");
        }
    }

    #[test]
    fn legacy_null_extras_cannot_clear_this_profiles_pins() {
        let mut old = Layout {
            extras: serde_json::Value::Null,
            ..Default::default()
        };
        preserve_search(&mut old, &serde_json::json!({"snapshot_retention":"local"}));
        assert_eq!(old.extras["snapshot_retention"], "local");
    }
    #[test]
    fn snapshots_and_filter() {
        let tmp = tempfile::tempdir().unwrap();
        let p = tmp.path().join("layout.json");
        let l = Layout {
            extras: serde_json::json!({"notes":["видно"],"clipboard_pins":"secret","organizer":{"history":[1]}}),
            ..Default::default()
        };
        model::save(&p, &l).unwrap();
        let mut b = Backup::default();
        b.schedule(&p);
        b.schedule(&p);
        let files = tmp
            .path()
            .join("snapshots")
            .read_dir()
            .unwrap()
            .collect::<Vec<_>>();
        assert_eq!(files.len(), 1);
        let copy = model::load(&files[0].as_ref().unwrap().path()).unwrap();
        assert_eq!(copy.extras["notes"][0], "видно");
        assert!(copy.extras["clipboard_pins"].is_null());
        assert!(copy.extras["organizer"]["history"].is_null());
        assert!(write_new(&p, b"X").is_err());
        assert_eq!(model::load(&p).unwrap().extras["clipboard_pins"], "secret");
    }
    #[test]
    fn reject_unsafe_hosts() {
        for s in [
            "http://example.org/x",
            "https://user:pw@example.org/x",
            "https://deskbox.fun./x",
            "https://EXAMPLE.DeskBox.FUN/x",
            "https://example.org/x?token=1",
        ] {
            assert!(checked_url(s).is_err());
        }
        assert!(checked_url("https://example.org:8443/Glide.json").is_ok());
    }
}
