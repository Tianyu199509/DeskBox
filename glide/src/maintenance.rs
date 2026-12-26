//! Per-user, opt-in installation. The stable entry point and every activated
//! build stay intact. The only item replaced on update is a DPAPI-protected
//! selection record. Both activation and launch recheck the selected image.
use crate::{
    backup::write_new,
    files::{journal::Journal, operations::local_meta},
};
use eframe::egui::Ui;
use serde::{Deserialize, Serialize};
use serde_json::Value;
use sha2::{Digest, Sha256};
use std::{
    fs,
    io::Read,
    path::{Path, PathBuf},
    sync::mpsc::{self, Receiver, TryRecvError},
    time::Duration,
};
const LIMIT: usize = 160 * 1024 * 1024;
const EXE: &str = "Glide Rust.exe";
const BOOK: &str = "release-selection.dpapi";
const BUILD: &str = env!("CARGO_PKG_VERSION");
const ARCH: &str = if cfg!(target_arch = "aarch64") {
    "arm64"
} else {
    "x64"
};
const MACHINE: u16 = if cfg!(target_arch = "aarch64") {
    0xaa64
} else {
    0x8664
};
const INVALID: &str = "Файл не соответствует выбранному выпуску Glide Rust.";
type Result<T> = std::result::Result<T, String>;
fn valid_version(s: &str) -> bool {
    let Some(v) = crate::desktop::version(s) else {
        return false;
    };
    s == format!("{}.{}.{}", v[0], v[1], v[2])
}
pub(crate) fn release_path(path: &str) -> bool {
    let Some((version, file)) = path
        .strip_prefix("/Falmz/Glide/releases/download/rust-v")
        .and_then(|s| s.split_once('/'))
    else {
        return false;
    };
    valid_version(version) && file == format!("Glide-Rust-{version}-Windows-{ARCH}.exe")
}
fn hash(b: &[u8]) -> String {
    format!("{:x}", Sha256::digest(b))
}
fn hex(s: &str) -> bool {
    s.len() == 64
        && s.bytes()
            .all(|c| c.is_ascii_digit() || matches!(c, b'a'..=b'f'))
}
fn pe(b: &[u8]) -> bool {
    let u16at = |i: usize| {
        b.get(i..i + 2)
            .and_then(|v| v.try_into().ok())
            .map(u16::from_le_bytes)
    };
    let u32at = |i: usize| {
        b.get(i..i + 4)
            .and_then(|v| v.try_into().ok())
            .map(u32::from_le_bytes)
    };
    let Some(at) = u32at(0x3c).map(|v| v as usize) else {
        return false;
    };
    let opt = at + 24;
    b.starts_with(b"MZ")
        && at >= 64
        && u32at(at) == Some(0x4550)
        && u16at(at + 4) == Some(MACHINE)
        && u16at(at + 20).is_some_and(|n| n >= 232)
        && u16at(at + 22).is_some_and(|flags| flags & 2 != 0 && flags & 0x2000 == 0)
        && u16at(opt) == Some(0x20b)
        && u16at(opt + 68).is_some_and(|sub| sub == 2 || sub == 3)
        && u32at(opt + 108).is_some_and(|count| count >= 15)
        && u32at(opt + 112 + 14 * 8) == Some(0)
        && u32at(opt + 116 + 14 * 8) == Some(0)
}
#[derive(Serialize, Deserialize, Clone, PartialEq, Eq, Debug)]
#[serde(deny_unknown_fields)]
struct Build {
    version: String,
    sha256: String,
    bytes: usize,
}
impl Build {
    fn valid(&self) -> bool {
        valid_version(&self.version) && hex(&self.sha256) && (512..=LIMIT).contains(&self.bytes)
    }
    fn from_bytes(version: &str, bytes: &[u8]) -> Result<Self> {
        let build = Self {
            version: version.into(),
            sha256: hash(bytes),
            bytes: bytes.len(),
        };
        if !build.valid() || !pe(bytes) {
            return Err(INVALID.into());
        }
        Ok(build)
    }
    fn check(&self, bytes: &[u8]) -> Result<()> {
        if !self.valid() || bytes.len() != self.bytes || !pe(bytes) || hash(bytes) != self.sha256 {
            return Err(INVALID.into());
        }
        Ok(())
    }
    fn file(&self) -> String {
        format!("Glide-Rust-{}-Windows-{ARCH}.exe", self.version)
    }
    fn url_path(&self) -> String {
        format!(
            "/Falmz/Glide/releases/download/rust-v{}/{}",
            self.version,
            self.file()
        )
    }
}
#[derive(Clone)]
pub(crate) struct Release {
    pub version: String,
    verified: Option<Build>,
}
pub(crate) fn parse(bytes: &[u8], current: &str) -> Result<Release> {
    let version = crate::desktop::latest(bytes, current)?;
    let releases: Vec<Value> = serde_json::from_slice(bytes).map_err(|_| INVALID)?;
    let tag = format!("rust-v{version}");
    let candidates: Vec<_> = releases
        .iter()
        .filter(|r| r["tag_name"] == tag && r["prerelease"] == false && r["draft"] == false)
        .flat_map(|r| r["assets"].as_array().into_iter().flatten())
        .filter_map(|asset| {
            let digest = asset["digest"].as_str()?.strip_prefix("sha256:")?;
            let build = Build {
                version: version.clone(),
                sha256: digest.to_owned(),
                bytes: asset["size"].as_u64()?.try_into().ok()?,
            };
            if !build.valid()
                || asset["state"] != "uploaded"
                || asset["name"] != build.file()
                || asset["browser_download_url"]
                    != format!("https://github.com{}", build.url_path())
            {
                return None;
            }
            Some(build)
        })
        .collect();
    Ok(Release {
        version,
        verified: (candidates.len() == 1).then(|| candidates[0].clone()),
    })
}
pub fn check() -> Result<Release> {
    let b = crate::http::request(
        windows::core::w!("api.github.com"),
        443,
        "/repos/Falmz/Glide/releases?per_page=50",
        "GET",
        "Accept: application/vnd.github+json\r\n",
        &[],
        2 << 20,
    )
    .map_err(str::to_string)?;
    parse(&b, BUILD)
}
fn bytes(path: &Path) -> Result<Vec<u8>> {
    let m = local_meta(path)?;
    if !m.is_file() || m.len() > LIMIT as u64 {
        return Err(INVALID.into());
    }
    let mut buf = Vec::with_capacity(m.len() as usize);
    fs::File::open(path)
        .map_err(|e| e.to_string())?
        .take(LIMIT as u64 + 1)
        .read_to_end(&mut buf)
        .map_err(|e| e.to_string())?;
    if buf.len() as u64 != m.len() {
        return Err(INVALID.into());
    }
    Ok(buf)
}
fn root() -> Result<PathBuf> {
    if crate::testing() {
        return Err("Изолированный режим".into());
    }
    let path = PathBuf::from(std::env::var_os("LOCALAPPDATA").ok_or("Нет папки приложений")?)
        .join("Programs")
        .join("GlideRust");
    if !path.is_absolute() || path.to_string_lossy().starts_with(['\\', '/']) {
        return Err("Нужна локальная папка приложений".into());
    }
    Ok(path)
}
fn folder(root: &Path) -> Result<()> {
    for p in root.ancestors().take(2) {
        if !local_meta(p)?.is_dir() {
            return Err("Папка установки недоступна".into());
        }
    }
    Ok(())
}
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Selection {
    first: Build,
    current: Build,
    previous: Option<Build>,
    automatic: bool,
}
impl Selection {
    fn journal(root: &Path) -> Journal {
        Journal::new(&root.join(EXE), BOOK)
    }
    fn read(root: &Path) -> Result<Self> {
        folder(root)?;
        let data: Self = Self::journal(root)
            .read()?
            .ok_or("Нет установки Glide Rust")?;
        if !data.first.valid()
            || !data.current.valid()
            || data.previous.as_ref().is_some_and(|p| !p.valid())
        {
            return Err(INVALID.into());
        }
        Ok(data)
    }
    fn path(&self, root: &Path, build: &Build) -> PathBuf {
        if build == &self.first {
            root.join(EXE)
        } else {
            root.join(format!("Glide-{}-{}.exe", build.version, build.sha256))
        }
    }
    fn verify(&self, root: &Path, build: &Build) -> Result<PathBuf> {
        if !build.valid() {
            return Err(INVALID.into());
        }
        let target = self.path(root, build);
        build.check(&bytes(&target)?)?;
        Ok(target)
    }
    fn save(&self, root: &Path) -> Result<()> {
        folder(root)?;
        Self::journal(root).save(self)
    }
    fn switch(&mut self, root: &Path, new: &Build) -> Result<()> {
        if Self::read(root)? != *self {
            return Err("Установка изменилась. Откройте её заново.".into());
        }
        self.verify(root, new)?;
        let mut selection = self.clone();
        selection.previous = Some(selection.current);
        selection.current = new.clone();
        selection.save(root)?;
        *self = selection;
        Ok(())
    }
    fn stage(&self, root: &Path, build: &Build, body: &[u8]) -> Result<()> {
        build.check(body)?;
        folder(root)?;
        let path = self.path(root, build);
        if !path.try_exists().map_err(|e| e.to_string())? {
            write_new(&path, body)?;
        }
        self.verify(root, build)?;
        Ok(())
    }
}

fn fresh(dir: &Path, body: &[u8], version: &str) -> Result<Selection> {
    let first = Build::from_bytes(version, body)?;
    let parent = dir.parent().ok_or(INVALID)?;
    if !dir.is_absolute()
        || dir.file_name().is_none_or(|s| s != "GlideRust")
        || !local_meta(parent)?.is_dir()
    {
        return Err(INVALID.into());
    }
    if dir.try_exists().map_err(|e| e.to_string())? {
        return Err("Папка уже занята. Существующие файлы сохранены.".into());
    }
    let incoming = tempfile::Builder::new()
        .prefix("glide-install-")
        .tempdir_in(parent)
        .map_err(|e| e.to_string())?;
    let selection = Selection {
        first: first.clone(),
        current: first.clone(),
        previous: None,
        automatic: false,
    };
    let data = Selection::journal(dir).encode(&selection)?;
    let exe = incoming.path().join(EXE);
    write_new(&exe, body)?;
    first.check(&bytes(&exe)?)?;
    write_new(&incoming.path().join(BOOK), &data)?;
    write_new(
        &incoming.path().join("COPYING.txt"),
        include_bytes!("../../LICENSE"),
    )?;
    write_new(
        &incoming.path().join("THIRD-PARTY-NOTICES.txt"),
        include_bytes!("../THIRD-PARTY-NOTICES.txt"),
    )?;
    write_new(&incoming.path().join("SOURCES.txt"),format!("Glide Rust {version}\r\nGPL-3.0-only\r\nhttps://github.com/Falmz/Glide/tree/rust-v{version}\r\nhttps://github.com/Falmz/Glide/tree/rust-only\r\n").as_bytes())?;
    if incoming.path().parent() != Some(parent) || dir.try_exists().map_err(|e| e.to_string())? {
        return Err(INVALID.into());
    }
    fs::rename(incoming.path(), dir).map_err(|e| e.to_string())?;
    let _ = incoming.keep();
    Selection::read(dir)
}
fn install(menu: bool) -> Result<String> {
    let dir = root()?;
    let current = std::env::current_exe().map_err(|e| e.to_string())?;
    let programs = dir.parent().ok_or(INVALID)?;
    if !programs.exists() {
        fs::create_dir(programs).map_err(|e| e.to_string())?;
    }
    let data = bytes(&current)?;
    let state = fresh(&dir, &data, BUILD)?;
    if menu {
        let Ok(destination) = std::env::var("APPDATA")
            .map(|d| PathBuf::from(d).join(r"Microsoft\Windows\Start Menu\Programs"))
        else {
            return Ok("Установлено. Папка меню «Пуск» недоступна.".into());
        };
        if !destination.is_absolute()
            || destination.to_string_lossy().starts_with(['\\', '/'])
            || !local_meta(&destination).is_ok_and(|m| m.is_dir())
            || crate::shell::link(&state.path(&dir, &state.first), &destination).is_err()
        {
            return Ok("Установлено. Не удалось добавить ярлык в меню «Пуск».".into());
        }
    }
    Ok("Установлено. После выхода откройте Glide Rust из папки установки.".into())
}
pub fn entry_path() -> Result<PathBuf> {
    let exe = std::env::current_exe().map_err(|e| e.to_string())?;
    if let Ok(dir) = root()
        && exe.parent() == Some(dir.as_path())
        && let Ok(sel) = Selection::read(&dir)
        && (exe == sel.path(&dir, &sel.current)
            || sel
                .previous
                .as_ref()
                .is_some_and(|p| exe == sel.path(&dir, p)))
    {
        return Ok(dir.join(EXE));
    }
    Ok(exe)
}
/// Internal workers always run in the calling build, even between an
/// activation and a restart. A corrupt selection falls back to the first
/// binary. No command line can select a local executable or a URL.
pub fn forward() -> Option<i32> {
    if crate::testing() {
        return None;
    }
    let args: Vec<_> = std::env::args_os().skip(1).collect();
    if args
        .first()
        .is_some_and(|a| a.to_string_lossy().ends_with("-worker"))
    {
        return None;
    }
    let dir = root().ok()?;
    let exe = std::env::current_exe().ok()?;
    if exe != dir.join(EXE) {
        return None;
    }
    let s = Selection::read(&dir).ok()?;
    if s.first == s.current {
        return None;
    }
    let target = s.verify(&dir, &s.current).ok()?;
    let mut p = std::process::Command::new(target);
    p.args(&args);
    let mut child = p.spawn().ok()?;
    if args
        .first()
        .is_some_and(|a| a == "--mcp" || a == "--studio" || a == "widget" || a == "--widget-cli")
    {
        Some(
            child
                .wait()
                .ok()
                .and_then(|status| status.code())
                .unwrap_or(1),
        )
    } else {
        Some(0)
    }
}

#[derive(Default)]
pub(crate) struct Manager {
    current: Option<Selection>,
    release: Option<Release>,
    pending: Option<Receiver<Result<Done>>>,
    staged: Option<Build>,
    confirm_install: bool,
    menu: bool,
    status: String,
    initialized: bool,
}
enum Done {
    Installed(String),
    Checked(Release),
    Staged(Build),
    Saved(String),
    Activated(String),
}
impl Manager {
    fn job(&mut self, title: &str, f: impl FnOnce() -> Result<Done> + Send + 'static) {
        if self.pending.is_some() || crate::testing() {
            return;
        }
        let (tx, rx) = mpsc::channel();
        self.pending = Some(rx);
        self.status = title.into();
        let _ = std::thread::Builder::new()
            .name("glide-release".into())
            .spawn(move || {
                let _ = tx.send(f());
            });
    }
    fn lookup(&mut self) {
        self.release = None;
        self.job("Проверяю версии на GitHub…", || {
            check().map(Done::Checked)
        });
    }
    fn activate(&mut self, target: Build) {
        self.job(
            "Проверяю файл и сохраняю выбор…",
            move || {
                let dir = root()?;
                let mut s = Selection::read(&dir)?;
                s.switch(&dir, &target)?;
                Ok(Done::Activated(format!(
                    "При следующем запуске из папки установки откроется версия {}.",
                    target.version
                )))
            },
        );
    }
    fn poll(&mut self) {
        if !self.initialized {
            self.initialized = true;
            self.current = root().and_then(|r| Selection::read(&r)).ok();
            if self.current.as_ref().is_some_and(|s| s.automatic) {
                self.lookup();
            }
        }
        let Some(rx) = &self.pending else { return };
        let result = match rx.try_recv() {
            Ok(s) => s,
            Err(TryRecvError::Empty) => return,
            Err(TryRecvError::Disconnected) => Err("Проверка была прервана.".into()),
        };
        self.pending = None;
        match result {
            Ok(Done::Checked(r)) => {
                self.status = format!("Доступна версия {}.", r.version);
                self.release = Some(r);
            }
            Ok(Done::Staged(b)) => {
                self.status = format!(
                    "Версия {} загружена. SHA-256 совпадает с данными GitHub.",
                    b.version
                );
                self.staged = Some(b);
            }
            Ok(Done::Installed(message) | Done::Activated(message) | Done::Saved(message)) => {
                self.status = message;
                self.current = root().and_then(|r| Selection::read(&r)).ok();
                self.staged = None;
            }
            Err(message) => self.status = message,
        }
    }
    pub fn tick(&mut self) {
        self.poll();
    }
    pub fn ui(&mut self, ui: &mut Ui) {
        self.poll();
        ui.separator();
        ui.strong("Установка и обновление");
        ui.weak("Переносимый EXE работает без установки. Для сохранения нескольких версий доступна установка для текущего пользователя.");
        let enabled = !crate::testing() && self.pending.is_none();
        ui.add_enabled_ui(enabled,|ui|{
            if let Some(current)=self.current.clone(){
                ui.label(format!("Следующий запуск из меню «Пуск» или папки установки  ·  {}",current.current.version));
                ui.horizontal_wrapped(|ui|{
                    if ui.button("Папка установки").clicked() && let Ok(r)=root(){let _=crate::shell::open(&r);}
                    if let Some(prev)=current.previous.clone() && ui.button(format!("Вернуть {}",prev.version)).clicked(){self.activate(prev);}
                });
                let mut auto=current.automatic;
                if ui.checkbox(&mut auto,"Проверять версии при запуске без автоматической загрузки").changed(){
                    self.job("Сохраняю выбор…",move||{
                        let dir=root()?;let mut s=Selection::read(&dir)?;
                        s.automatic=auto;s.save(&dir)?;
                        Ok(Done::Saved("Параметр сохранён.".into()))
                    });
                }
            }else if !self.confirm_install{
                if ui.button("Установить для меня…").clicked(){self.confirm_install=true;self.menu=true;}
            }else{
                ui.weak(r"Будет создана папка %LOCALAPPDATA%\Programs\GlideRust. Автозапуск и рабочий стол останутся без изменений.");
                ui.checkbox(&mut self.menu,"Добавить ярлык в меню «Пуск»");
                ui.horizontal_wrapped(|ui|{
                    if ui.button("Установить").clicked(){
                        self.confirm_install=false;
                        let menu=self.menu;
                        self.job("Копирую проверенный EXE…",move||install(menu).map(Done::Installed));
                    }
                    if ui.button("Отмена").clicked(){self.confirm_install=false;}
                });
            }
            ui.horizontal_wrapped(|ui|{
                if ui.button("Проверить обновления на GitHub").clicked(){self.lookup();}
                if let Some(r)=self.release.clone(){
                    ui.hyperlink_to("Страница выпуска",format!("https://github.com/Falmz/Glide/releases/tag/rust-v{}",r.version));
                    if let Some(b)=r.verified{
                        if self.current.is_some()&&self.staged.is_none()&&ui.button(format!("Скачать {}  ·  {:.1} МБ",r.version,b.bytes as f64/1048576.)).clicked(){
                            self.job("Загружаю и проверяю EXE…",move||{
                                let dir=root()?;let s=Selection::read(&dir)?;
                                let data=crate::http::github_release(&b.url_path(),b.bytes).map_err(str::to_string)?;
                                s.stage(&dir,&b,&data)?;Ok(Done::Staged(b))
                            });
                        }
                    }else{ui.weak("Нет проверяемого EXE для этой архитектуры.");}
                }
            });
            if let Some(build)=self.staged.clone() && ui.button(format!("Выбрать {} для следующего запуска",build.version)).clicked(){self.activate(build);}
        });
        if self.pending.is_some() {
            ui.spinner();
            ui.ctx().request_repaint_after(Duration::from_millis(150));
        }
        if !self.status.is_empty() {
            ui.label(&self.status);
        }
    }
}

pub fn install_fixture(path: &Path) -> Result<()> {
    if !crate::testing() {
        return Err("Только тестовый профиль".into());
    }
    fs::create_dir(path).map_err(|e| e.to_string())?;
    let dir = path.join("GlideRust");
    let exe = std::env::current_exe().map_err(|e| e.to_string())?;
    let data = bytes(&exe)?;
    let initial = fresh(&dir, &data, BUILD)?;
    initial.verify(&dir, &initial.current)?;
    if Selection::read(&dir)? != initial {
        return Err(INVALID.into());
    }
    Ok(())
}
#[cfg(test)]
mod tests {
    use super::*;
    fn fixture(n: u8) -> Vec<u8> {
        let mut b = vec![0; 1024];
        b[..2].copy_from_slice(b"MZ");
        b[60] = 80;
        b[80..84].copy_from_slice(b"PE\0\0");
        b[84..86].copy_from_slice(&MACHINE.to_le_bytes());
        b[100] = 240;
        b[102] = 2;
        b[104..106].copy_from_slice(&0x20bu16.to_le_bytes());
        b[172] = 2;
        b[212] = 16;
        b[703] = n;
        b
    }
    #[test]
    fn github_channel_requires_release_file_platform_and_digest() {
        let b = Build::from_bytes("0.8.0", &fixture(1)).unwrap();
        let asset = serde_json::json!({"name":b.file(),"digest":format!("sha256:{}",b.sha256),"size":b.bytes,
              "state":"uploaded","browser_download_url":format!("https://github.com{}",b.url_path())});
        let mut list = serde_json::json!([{"tag_name":"v1.6.5","prerelease":false,"draft":false},
            {"tag_name":"rust-v9.0.0","prerelease":true,"draft":false},
            {"tag_name":"rust-v0.8.0","prerelease":false,"draft":false,"assets":[asset]}]);
        let get = |s: &Value| {
            parse(&serde_json::to_vec(s).unwrap(), "0.4.0")
                .unwrap()
                .verified
        };
        assert_eq!(get(&list), Some(b));
        for (k, bad) in [
            ("state", "new"),
            ("digest", "sha256:wrong"),
            ("name", "Glide-1.6.5.exe"),
            ("browser_download_url", "https://example.org/run.exe"),
        ] {
            let saved = list[2]["assets"][0][k].take();
            list[2]["assets"][0][k] = bad.into();
            assert!(get(&list).is_none());
            list[2]["assets"][0][k] = saved;
        }
        list[2]["assets"] = serde_json::json!([asset, asset]);
        assert!(get(&list).is_none());
    }
    #[test]
    fn fixed_entry_activation_rollback_and_tamper_detection() {
        let temp = tempfile::tempdir().unwrap();
        let dir = temp.path().join("GlideRust");
        let first = fixture(5);
        let mut s = fresh(&dir, &first, "0.4.0").unwrap();
        assert!(fresh(&dir, &first, "0.4.0").is_err());
        let second = fixture(6);
        let next = Build::from_bytes("0.5.0", &second).unwrap();
        let mut old = s.clone();
        assert!(s.stage(&dir, &next, &first).is_err());
        s.stage(&dir, &next, &second).unwrap();
        s.switch(&dir, &next).unwrap();
        assert_eq!(Selection::read(&dir).unwrap().current, next);
        assert!(old.switch(&dir, &next).is_err());
        assert_eq!(bytes(&dir.join(EXE)).unwrap(), first);
        let prev = s.previous.clone().unwrap();
        s.switch(&dir, &prev).unwrap();
        assert_eq!(s.current, s.first);
        assert_eq!(bytes(&s.path(&dir, &next)).unwrap(), second);
        fs::write(s.path(&dir, &next), fixture(7)).unwrap();
        assert!(s.switch(&dir, &next).is_err());
        assert_eq!(s, Selection::read(&dir).unwrap());
        fs::write(dir.join(BOOK), b"other").unwrap();
        assert!(Selection::read(&dir).is_err());
    }
    #[test]
    fn fixed_release_asset_route() {
        assert!(release_path(&format!(
            "/Falmz/Glide/releases/download/rust-v1.0.0/Glide-Rust-1.0.0-Windows-{ARCH}.exe"
        )));
        for path in [
            "other.exe",
            "Glide-Rust-2.0.0-Windows-x64.exe",
            "../Glide-Rust-1.0.0-Windows-x64.exe",
            "Glide-Rust-1.0.0-Windows-x64.exe?redirect",
            "Glide-Rust-1.0.0-Windows-x86.exe",
        ] {
            assert!(!release_path(&format!(
                "/Falmz/Glide/releases/download/rust-v1.0.0/{path}"
            )));
        }
    }
    #[test]
    fn architecture_clr_and_non_pe_are_rejected() {
        let mut image = fixture(1);
        assert!(pe(&image));
        image[84] ^= 1;
        assert!(!pe(&image));
        let mut image = fixture(1);
        image[104 + 112 + 14 * 8] = 1;
        assert!(!pe(&image));
        assert!(!pe(&[]));
        assert!(!valid_version("01.0.0"));
        assert!(!valid_version("1.0.0/../other"));
    }
}
