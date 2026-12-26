//! Portable project backup. Attachments are only read after the user selects them.
//! No destination names from the ZIP are ever used as filesystem paths.
mod replay;
use crate::{
    backup::{portable, write_new},
    model::{self, Layout},
    workspace::{Desk, Dialog},
};
use eframe::egui::*;
use std::{
    collections::{BTreeSet, HashMap},
    fs,
    io::{Cursor, Read, Write},
    path::{Path, PathBuf},
    sync::mpsc::{self, Receiver},
};
use zip::{ZipArchive, write::SimpleFileOptions};
const LIMIT: usize = 192 * 1024 * 1024;
const MAX_FILES: usize = 512;
const TOKEN: &str = "@glide-attachment/";
/// In-memory transfer metadata. ZIP members and layout JSON keep their
/// original format. None means a full restore, otherwise each selected
/// collection starts at the first imported row after the local prefix.
type Imported = Option<[Option<usize>; 2]>;
#[derive(Default)]
pub(crate) struct Files {
    entries: Vec<(String, Vec<u8>)>,
    imported: Imported,
}
impl From<Vec<(String, Vec<u8>)>> for Files {
    fn from(entries: Vec<(String, Vec<u8>)>) -> Self {
        Self {
            entries,
            imported: None,
        }
    }
}
impl std::ops::Deref for Files {
    type Target = [(String, Vec<u8>)];
    fn deref(&self) -> &Self::Target {
        &self.entries
    }
}
impl Files {
    /// All tokens in an accepted ZIP were matched to actual archive members
    /// during load. A local string that looks like a token supplies no proof
    /// that the attachment itself is the same.
    pub(crate) fn embeds(&self, row: &serde_json::Value) -> bool {
        !self.is_empty()
            && row["files"].as_array().is_some_and(|items| {
                items
                    .iter()
                    .any(|v| v.as_str().is_some_and(|s| s.starts_with(TOKEN)))
            })
    }
    fn referenced(&self, layout: &mut Layout) -> BTreeSet<String> {
        let mut names = BTreeSet::new();
        links_in(layout, self.imported, |v| {
            if let Some(name) = v.as_str().and_then(|s| s.strip_prefix(TOKEN)) {
                names.insert(name.to_owned());
            }
        });
        names
    }
    pub(crate) fn restrict(
        &mut self,
        layout: &mut Layout,
        starts: [Option<usize>; 2],
    ) -> Result<(), String> {
        if self.is_empty() {
            return Ok(());
        }
        self.imported = Some(starts);
        let names = self.referenced(layout);
        self.entries.retain(|(name, _)| names.contains(name));
        self.validate(&names)
    }
    fn validate(&self, required: &BTreeSet<String>) -> Result<(), String> {
        let mut unique = BTreeSet::new();
        if self.len() > MAX_FILES
            || required.len() != self.len()
            || self.entries.iter().any(|(name, _)| {
                !safe(name) || !required.contains(name) || !unique.insert(name.to_lowercase())
            })
        {
            return Err("Набор вложений не соответствует выбранным записям.".into());
        }
        Ok(())
    }
    pub(crate) fn resolve(&self, layout: &mut Layout, dir: &Path) {
        let included: BTreeSet<_> = self.entries.iter().map(|(name, _)| name.as_str()).collect();
        links_in(layout, self.imported, |v| {
            if let Some(name) = v.as_str().and_then(|s| s.strip_prefix(TOKEN))
                && included.contains(name)
            {
                *v = serde_json::json!(dir.join(name));
            }
        });
    }
}

fn links(layout: &mut Layout, visit: impl FnMut(&mut serde_json::Value)) {
    links_in(layout, None, visit);
}
fn links_in(
    layout: &mut Layout,
    imported: Imported,
    mut visit: impl FnMut(&mut serde_json::Value),
) {
    let mut entries = |data: &mut serde_json::Value| {
        for (field, start) in ["tasks", "notes"]
            .into_iter()
            .zip(imported.unwrap_or([Some(0); 2]))
        {
            let Some(start) = start else { continue };
            if let Some(items) = data.get_mut(field).and_then(|v| v.as_array_mut()) {
                for item in items.iter_mut().skip(start) {
                    if let Some(paths) = item.get_mut("files").and_then(|v| v.as_array_mut()) {
                        for file in paths {
                            visit(file);
                        }
                    }
                }
            }
        }
    };
    entries(&mut layout.extras);
    if imported.is_none()
        && let Some(instances) = layout
            .extras
            .get_mut("instances")
            .and_then(|v| v.as_array_mut())
    {
        for instance in instances {
            if let Some(data) = instance.get_mut("data") {
                entries(data)
            }
        }
    }
}

fn candidates(l: &Layout) -> BTreeSet<PathBuf> {
    let mut paths = BTreeSet::new();
    links(&mut l.clone(), |v| {
        if let Some(p) = v.as_str()
            && Path::new(p).is_absolute()
            && !p.starts_with(['\\', '/'])
        {
            paths.insert(PathBuf::from(p));
        }
    });
    paths
}
fn bounded(src: impl Read, max: usize) -> Result<Vec<u8>, String> {
    let mut b = Vec::new();
    src.take((max + 1) as u64)
        .read_to_end(&mut b)
        .map_err(|e| e.to_string())?;
    if b.len() > max {
        return Err("Превышен лимит размера резервной копии".into());
    }
    Ok(b)
}
fn pack(out: &Path, mut layout: Layout, selected: BTreeSet<PathBuf>) -> Result<(), String> {
    if selected.len() > MAX_FILES || !selected.is_subset(&candidates(&layout)) {
        return Err("Проверьте выбранные вложения".into());
    }
    let mut buf = zip::ZipWriter::new(Cursor::new(Vec::new()));
    let opt = SimpleFileOptions::default().compression_method(zip::CompressionMethod::Stored);
    let mut left = LIMIT;
    let mut map = HashMap::new();
    for (i, p) in selected.iter().enumerate() {
        if !p.symlink_metadata().is_ok_and(|m| m.is_file()) {
            return Err(format!("Недоступно вложение {}", p.display()));
        }
        let bytes = bounded(fs::File::open(p).map_err(|e| e.to_string())?, left)?;
        left -= bytes.len();
        let name = format!(
            "{i:03}-{}",
            p.file_name()
                .and_then(|s| s.to_str())
                .ok_or("Ошибка имени")?
        );
        if !safe(&name) {
            return Err("Имя вложения слишком длинное или содержит служебный символ".into());
        }
        buf.start_file(format!("files/{name}"), opt)
            .map_err(|e| e.to_string())?;
        buf.write_all(&bytes).map_err(|e| e.to_string())?;
        map.insert(p.clone(), format!("{TOKEN}{name}"));
    }
    links(&mut layout, |v| {
        if let Some(p) = v.as_str()
            && let Some(key) = map.get(Path::new(p))
        {
            *v = key.clone().into()
        }
    });
    let data = serde_json::to_vec(&layout).map_err(|e| e.to_string())?;
    if data.len() > 24 * 1024 * 1024 {
        return Err("Раскладка больше 24 МБ".into());
    }
    buf.start_file("GlideRust.json", opt)
        .map_err(|e| e.to_string())?;
    buf.write_all(&data).map_err(|e| e.to_string())?;
    let bytes = buf.finish().map_err(|e| e.to_string())?.into_inner();
    write_new(out, &bytes)
}
fn safe(name: &str) -> bool {
    name.len() > 4
        && name.len() < 200
        && name.as_bytes()[..3].iter().all(u8::is_ascii_digit)
        && name.as_bytes()[3] == b'-'
        && !name.contains(['\\', '/', ':', '*', '?', '"', '<', '>', '|'])
        && !name.ends_with([' ', '.'])
        && !name.chars().any(char::is_control)
}
pub(crate) struct Preview {
    pub(crate) layout: Layout,
    pub(crate) files: crate::backup::Files,
}

/// One transaction owns both staged output and the evidence for skipping
/// duplicate entries. Release it only after the new layout is on disk.
#[derive(Default)]
pub(crate) struct StageGuard {
    folder: Option<tempfile::TempDir>,
    locks: Vec<fs::File>,
}

impl StageGuard {
    pub(crate) fn commit(self) -> bool {
        if let Some(dir) = self.folder {
            let _ = dir.keep();
            true
        } else {
            false
        }
    }
}
fn load(file: &Path) -> Result<Preview, String> {
    let f = fs::File::open(file).map_err(|e| e.to_string())?;
    if f.metadata().map_err(|e| e.to_string())?.len() > (LIMIT + 26 * 1024 * 1024) as u64 {
        return Err("Слишком большой архив".into());
    }
    let mut zip = ZipArchive::new(f).map_err(|e| e.to_string())?;
    if zip.len() > MAX_FILES + 1 {
        return Err("Слишком много вложений".into());
    }
    let mut files = vec![];
    let mut data = None;
    let mut left = LIMIT;
    let mut seen = BTreeSet::new();
    for i in 0..zip.len() {
        let entry = zip.by_index(i).map_err(|e| e.to_string())?;
        let name = entry.name().map_err(|e| e.to_string())?.into_owned();
        if !entry.is_file() || !seen.insert(name.to_lowercase()) {
            return Err("Некорректная запись".into());
        }
        if name == "GlideRust.json" {
            data = Some(bounded(entry, 24 * 1024 * 1024)?);
            continue;
        }
        let name = name
            .strip_prefix("files/")
            .filter(|s| safe(s))
            .ok_or("Неизвестная запись в архиве")?;
        let content = bounded(entry, left)?;
        left -= content.len();
        files.push((name.to_owned(), content));
    }
    let mut layout = portable(&model::decode(&data.ok_or("Нет раскладки Glide Rust")?)?);
    if layout.extras.get("glideCloud").is_some() {
        return Err("Откройте облачную копию как отдельный файл JSON".into());
    }
    if layout
        .panels
        .iter()
        .flat_map(|p| &p.tabs)
        .any(|t| !t.folder.is_absolute() || t.folder.to_string_lossy().starts_with(['\\', '/']))
    {
        return Err("Проверьте сетевые пути копии вручную".into());
    }
    let mut refs = BTreeSet::new();
    links(&mut layout, |v| {
        if let Some(name) = v.as_str().and_then(|s| s.strip_prefix(TOKEN)) {
            refs.insert(name.to_string());
        }
    });
    if refs != files.iter().map(|(n, _)| n.clone()).collect() {
        return Err("Набор вложений не соответствует раскладке".into());
    }
    Ok(Preview {
        layout,
        files: files.into(),
    })
}
impl Preview {
    fn plan(self) -> crate::backup::Restore {
        crate::backup::Restore::archive(self.layout, self.files)
    }
    #[cfg(test)]
    fn restore(self, root: &Path) -> Result<Layout, String> {
        let (l, guard) = self.stage(root)?;
        guard.commit();
        Ok(l)
    }
    // Nothing is unpacked while previewing. Until the profile has been
    // committed the new folder is held exclusively by this transaction.
    pub(crate) fn stage(mut self, root: &Path) -> Result<(Layout, StageGuard), String> {
        let mut guard = StageGuard::default();
        if !self.files.is_empty() {
            self.files
                .validate(&self.files.referenced(&mut self.layout))?;
            let home = root.join("attachments");
            guard.locks =
                replay::guard_home(root).ok_or("Не удалось проверить локальную папку вложений.")?;
            self.files
                .skip_replays(&mut self.layout, &home, &mut guard.locks)?;
            if self.files.is_empty() {
                return Ok((self.layout, guard));
            }
            let dir = tempfile::Builder::new()
                .prefix("restore-")
                .tempdir_in(home)
                .map_err(|e| e.to_string())?;
            for (name, data) in self.files.iter() {
                let output = dir.path().join(name);
                write_new(&output, data)?;
                // A backup can originate outside the current machine. Preserve
                // Windows attachment checks before publishing restored files.
                let mut zone = output.into_os_string();
                zone.push(":Zone.Identifier");
                fs::File::create_new(zone)
                    .and_then(|mut f| f.write_all(b"[ZoneTransfer]\r\nZoneId=3\r\n"))
                    .map_err(|_| "Не удалось записать метку зоны безопасности для вложения")?;
            }
            self.files.resolve(&mut self.layout, dir.path());
            guard.folder = Some(dir);
        }
        Ok((self.layout, guard))
    }
}
#[derive(Default)]
pub struct Archive {
    selected: BTreeSet<PathBuf>,
    pending: Option<Receiver<Result<Option<Preview>, String>>>,
    preview: Option<Preview>,
    status: String,
}
impl Desk {
    pub fn archive_ui(&mut self, ui: &mut Ui) {
        ui.collapsing("ZIP с вложениями задач и заметок",|ui|{
    self.persist_extras();
    let files=candidates(&self.layout);
    let a=&mut self.backup.archive;
    if let Some(rx)=&a.pending{
      match rx.try_recv(){
        Ok(r)=>{a.pending=None;match r{
          Ok(None)=>a.status="Архив сохранён".into(),Ok(Some(p))=>a.preview=Some(p),Err(e)=>a.status=e}},
        Err(mpsc::TryRecvError::Empty)=>{ui.spinner();return;}
        Err(_)=>{a.pending=None;a.status="Операция прервана".into();}
      }
    }
    if let Some(p)=&a.preview{
      ui.label(format!("Панелей — {}, вложений — {}. Файлы останутся в архиве до подтверждения.",p.layout.panels.len(),p.files.len()));
      ScrollArea::vertical().id_salt("attachment-check").max_height(110.).show(ui,|ui|{for(n,b) in p.files.iter(){ui.weak(format!("{n} · {} байт",b.len()));}});
      if ui.button("Выбрать разделы…").clicked(){
          if let Some(preview)=a.preview.take(){self.dialog=Some(Dialog::Restore(Box::new(preview.plan())));}
      }else if ui.button("Отмена").clicked(){a.preview=None;}
      return
    }
    ui.weak("В архив попадают выбранные вложения без шифрования, до 192 МБ. Остальные сохраняются как ссылки.");
    a.selected.retain(|p|files.contains(p));
    ScrollArea::vertical().id_salt("attachment-pick").max_height(150.).show(ui,|ui|{
      for p in files{
       let mut on=a.selected.contains(&p);
       if ui.checkbox(&mut on,p.display().to_string()).changed(){if on{a.selected.insert(p);}else{a.selected.remove(&p);}}
      }
    });
    ui.horizontal_wrapped(|ui|{
     if ui.button("Создать ZIP…").clicked()&&let Some(p)=rfd::FileDialog::new().set_file_name("GlideRust.zip").save_file(){
         let l=portable(&self.layout);let chosen=a.selected.clone();
         let(tx,rx)=mpsc::channel();a.pending=Some(rx);a.status.clear();
         std::thread::spawn(move||{let _=tx.send(pack(&p,l,chosen).map(|_|None));});
     }else if ui.button("Открыть ZIP…").clicked()&&let Some(p)=rfd::FileDialog::new().add_filter("ZIP",&["zip"]).pick_file(){
         let(tx,rx)=mpsc::channel();a.pending=Some(rx);a.status.clear();
         std::thread::spawn(move||{let _=tx.send(load(&p).map(Some));});
     }
    });ui.label(&a.status);
   });
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn roundtrip_selective_files() {
        let t = tempfile::tempdir().unwrap();
        let p = t.path().join("Текст.txt");
        let q = t.path().join("нет.txt");
        fs::write(&p, "Привет").unwrap();
        let l = Layout {
            extras: serde_json::json!({"tasks":[{"files":[p,q]}],"notes":[{"files":[p]}],"clipboard_pins":["private"]}),
            ..Default::default()
        };
        let out = t.path().join("copy.zip");
        pack(&out, portable(&l), [p.clone()].into_iter().collect()).unwrap();
        assert!(pack(&out, l.clone(), BTreeSet::new()).is_err());
        let copy = load(&out).unwrap().restore(t.path()).unwrap();
        let j = copy.extras;
        assert_eq!(j["tasks"][0]["files"][1], q.to_string_lossy().as_ref());
        assert!(j["clipboard_pins"].is_null());
        assert_eq!(j["tasks"][0]["files"][0], j["notes"][0]["files"][0]);
        let restored = PathBuf::from(j["tasks"][0]["files"][0].as_str().unwrap());
        assert_ne!(restored, p);
        assert_eq!(fs::read_to_string(restored).unwrap(), "Привет");
    }
    #[test]
    fn extra_window_attachment_roundtrip() {
        let temp = tempfile::tempdir().unwrap();
        let p = temp.path().join("Отдельно.txt");
        fs::write(&p, "Запись").unwrap();
        let l = Layout {
            extras: serde_json::json!({"instances":[{"id":3,"pin":crate::widgets::Pin::new(crate::widgets::Tool::Tasks,0),"data":{"tasks":[{"files":[p]}],"clipboard_pins":["private"]}}]}),
            ..Default::default()
        };
        let out = temp.path().join("backup.zip");
        let selection = candidates(&l);
        assert!(selection.contains(&p));
        pack(&out, portable(&l), selection).unwrap();
        let copy = load(&out).unwrap().restore(temp.path()).unwrap();
        let data = &copy.extras["instances"][0]["data"];
        assert!(data["clipboard_pins"].is_null());
        let path = data["tasks"][0]["files"][0].as_str().unwrap();
        assert_ne!(Path::new(path), p);
        assert_eq!(fs::read_to_string(path).unwrap(), "Запись");
        assert!(
            fs::read_to_string(format!("{path}:Zone.Identifier"))
                .unwrap()
                .contains("ZoneId=3")
        );
    }

    #[test]
    fn unpack_waits_for_final_confirmation_and_survives_failed_saves_without_orphans() {
        let tmp = tempfile::tempdir().unwrap();
        let make = || Preview {
            layout: Layout {
                extras: serde_json::json!({"notes":[{"files":["@glide-attachment/000-report.txt"]}]}),
                ..Layout::default()
            },
            files: vec![("000-report.txt".to_string(), vec![42])].into(),
        };
        let canceled = make().plan();
        drop(canceled);
        assert!(!tmp.path().join("attachments").exists());
        let (l, files) = make().plan().prepare(&Layout::default()).unwrap();
        let (rewritten, guard) = Preview { layout: l, files }.stage(tmp.path()).unwrap();
        let path = PathBuf::from(rewritten.extras["notes"][0]["files"][0].as_str().unwrap());
        assert!(path.exists());
        drop(guard);
        assert!(!path.exists());
    }
    #[test]
    fn reject_escapes() {
        for s in [
            "..",
            "000-../bad",
            "123-..\\bad",
            "007-ok:extra",
            "ЛЛЛ-X",
            "001-foo.",
            "123-CON ",
        ] {
            assert!(!safe(s))
        }
        assert!(bounded(Cursor::new(b"abc"), 2).is_err());
    }
}
