//! Snapshots never copy managed files or include the clipboard in portable exports.
use crate::{
    model::{self, Layout},
    style::*,
    workspace::{Desk, Dialog},
};
use base64::{Engine, engine::general_purpose::STANDARD};
use chrono::Local;
use eframe::egui::*;
use std::{
    fs,
    io::Write,
    path::Path,
    sync::mpsc::{self, Receiver},
};
use url::{Position, Url};
use windows::core::{HSTRING, PCWSTR};
const MAX: usize = 24 * 1024 * 1024;
type Reply = Result<Option<Layout>, String>;
#[derive(Default)]
pub struct Backup {
    pub archive: crate::archive::Archive,
    pub clock: crate::transfer::Schedule,
    last: String,
    status: String,
    url: String,
    login: String,
    pass: String,
    pending: Option<Receiver<Reply>>,
    confirm: bool,
}
pub(crate) fn portable(l: &Layout) -> Layout {
    let mut clean = l.clone();
    if let Some(o) = clean.extras.as_object_mut() {
        for key in [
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
pub fn save_previous(storage: &Path, layout: &Layout) -> Result<(), String> {
    let dir = storage.with_file_name("snapshots");
    fs::create_dir_all(&dir).map_err(|e| e.to_string())?;
    let name = format!("before-{}.json", Local::now().format("%Y%m%d-%H%M%S-%f"));
    let bytes = serde_json::to_vec_pretty(&portable(layout)).map_err(|e| e.to_string())?;
    write_new(&dir.join(name), &bytes)
}
pub fn write_new(path: &Path, bytes: &[u8]) -> Result<(), String> {
    let mut tmp = tempfile::NamedTempFile::new_in(path.parent().ok_or("Нет папки")?)
        .map_err(|e| e.to_string())?;
    tmp.write_all(bytes)
        .and_then(|_| tmp.as_file().sync_all())
        .map_err(|e| e.to_string())?;
    tmp.persist_noclobber(path)
        .map_err(|e| format!("Не удалось создать файл. Выберите новое имя. {e}"))?;
    Ok(())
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
pub(crate) fn webdav(url: Url, login: String, pass: String, payload: Option<Vec<u8>>) -> Reply {
    let host = HSTRING::from(url.host_str().ok_or("Нет сервера")?);
    let mut headers = String::new();
    if !login.is_empty() {
        headers = format!(
            "Authorization: Basic {}\r\n",
            STANDARD.encode(format!("{login}:{pass}"))
        )
    }
    let method = if payload.is_some() {
        headers.push_str("If-None-Match: *\r\nContent-Type: application/json\r\n");
        "PUT"
    } else {
        "GET"
    };
    let body = payload.as_deref().unwrap_or_default();
    if body.len() > MAX {
        return Err("Копия больше 24 МБ".into());
    }
    let response = crate::http::request(
        PCWSTR(host.as_ptr()),
        url.port().unwrap_or(443),
        &url[Position::BeforePath..],
        method,
        &headers,
        body,
        MAX,
    )?;
    if payload.is_some() {
        return Ok(None);
    }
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
    pub fn schedule(&mut self, path: &Path) {
        let date = Local::now().format("%Y-%m-%d").to_string();
        if self.last == date || !path.is_file() {
            return;
        }
        self.last = date.clone();
        let dir = path.with_file_name("snapshots");
        let dest = dir.join(format!("{date}.json"));
        if dest.exists() {
            return;
        }
        let result = model::load(path).and_then(|layout| {
            fs::create_dir_all(&dir).map_err(|e| e.to_string())?;
            let bytes = serde_json::to_vec(&portable(&layout)).map_err(|e| e.to_string())?;
            write_new(&dest, &bytes)
        });
        self.status = match result {
            Ok(()) => format!("Снимок за {date} сохранён"),
            Err(e) => e,
        };
    }
    fn start(&mut self, payload: Option<Vec<u8>>) {
        self.confirm = false;
        let url = match checked_url(&self.url) {
            Ok(url) => url,
            Err(e) => {
                self.status = e;
                return;
            }
        };
        let (login, pass) = (self.login.clone(), std::mem::take(&mut self.pass));
        let (tx, rx) = mpsc::channel();
        self.pending = Some(rx);
        self.status.clear();
        std::thread::spawn(move || {
            let _ = tx.send(webdav(url, login, pass, payload));
        });
    }
}
impl Desk {
    pub fn copies(&mut self, ui: &mut Ui) {
        caption(ui, "ЛОКАЛЬНЫЕ КОПИИ");
        ui.checkbox(
            &mut self.options.auto_backup,
            "Один снимок в день в папке snapshots",
        );
        ui.weak("Копия содержит пути, задачи, заметки и содержимое виджетов. Файлы из папок и буфер обмена в неё не входят.");
        ui.horizontal_wrapped(|ui|{
            if ui.button("Сохранить копию…").clicked() && let Some(path)=rfd::FileDialog::new().set_file_name("GlideRust.json").add_filter("JSON",&["json"]).save_file(){
                self.persist_extras();
                self.backup.status=match serde_json::to_vec_pretty(&portable(&self.layout)).map_err(|e|e.to_string()).and_then(|d|write_new(&path,&d)){
                    Ok(())=>"Копия сохранена".into(),Err(e)=>e
                };
            }
            if ui.button("Восстановить…").clicked() && let Some(p)=rfd::FileDialog::new().set_directory(self.path.with_file_name("snapshots")).add_filter("Glide Rust",&["json","bak"]).pick_file(){
                match model::load(&p){Ok(v)=>self.dialog=Some(Dialog::Restore(v)),Err(e)=>self.backup.status=e}
            }
            if ui.button("Отчёт…").on_hover_text("Версия, архитектура и количество панелей. Без имён, путей и записей.").clicked() && let Some(p)=rfd::FileDialog::new().set_file_name("GlideRust-diagnostics.json").save_file(){
                let report=serde_json::json!({"app":"Glide Rust","version":env!("CARGO_PKG_VERSION"),"arch":std::env::consts::ARCH,"panels":self.layout.panels.len(),"widgets":self.pins.len(),"windows":self.windows().len(),"tabs":self.layout.panels.iter().map(|p|p.tabs.len()).sum::<usize>(),"scale":ui.ctx().pixels_per_point(),"display":ui.input(|i|i.viewport().monitor_size.map(|m|[m.x,m.y])),"recoverable":self.path.with_added_extension("bak").is_file(),"snapshots":self.path.with_file_name("snapshots").read_dir().map_or(0,|it|it.take(10000).count()),"graphics":self.options.surface,"hotkey_error":self.hotkey_error,"tray":self.has_tray});
                self.backup.status=match write_new(&p,report.to_string().as_bytes()){Ok(())=>"Отчёт сохранён".into(),Err(e)=>e};
            }
        });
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
        if let Some(rx) = &b.pending {
            match rx.try_recv() {
                Ok(resp) => {
                    b.pending = None;
                    match resp {
                        Ok(Some(l)) => self.dialog = Some(Dialog::Restore(l)),
                        Ok(None) => b.status = "Сервер принял копию".into(),
                        Err(e) => b.status = e,
                    }
                }
                Err(mpsc::TryRecvError::Empty) => {
                    ui.spinner();
                }
                Err(_) => {
                    b.pending = None;
                    b.status = "Передача прервана".into();
                }
            }
        }
        if ui
            .add(
                TextEdit::singleline(&mut b.url)
                    .hint_text("https://…/GlideRust.json")
                    .desired_width(f32::INFINITY),
            )
            .changed()
        {
            b.confirm = false;
            b.pass.clear();
        }
        ui.horizontal_wrapped(|ui| {
            ui.add(
                TextEdit::singleline(&mut b.login)
                    .hint_text("Логин")
                    .desired_width(155.),
            );
            ui.add(
                TextEdit::singleline(&mut b.pass)
                    .password(true)
                    .hint_text("Пароль приложения")
                    .desired_width(180.),
            );
        });
        b.clock.ui(ui, &b.url, &b.login, &mut b.pass);
        let mut upload = false;
        ui.add_enabled_ui(b.pending.is_none() && !crate::testing(), |ui| {
            ui.horizontal_wrapped(|ui| {
                if b.confirm {
                    if ui.button("Подтвердить отправку копии").clicked() {
                        upload = true;
                    }
                    if ui.button("Отмена").clicked() {
                        b.confirm = false;
                    }
                } else {
                    if ui.button("Отправить…").clicked() {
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
            match serde_json::to_vec(&portable(&self.layout)) {
                Ok(d) => self.backup.start(Some(d)),
                Err(e) => self.backup.status = e.to_string(),
            }
        }
    }
}
#[cfg(test)]
mod tests {
    use super::*;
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
