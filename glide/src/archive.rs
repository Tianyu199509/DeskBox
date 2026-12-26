//! Portable project backup. Attachments are only read after the user selects them.
//! No destination names from the ZIP are ever used as filesystem paths.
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
fn links(layout: &mut Layout, mut visit: impl FnMut(&mut serde_json::Value)) {
    let mut entries = |data: &mut serde_json::Value| {
        for field in ["tasks", "notes"] {
            if let Some(items) = data.get_mut(field).and_then(|v| v.as_array_mut()) {
                for item in items {
                    if let Some(paths) = item.get_mut("files").and_then(|v| v.as_array_mut()) {
                        for file in paths {
                            visit(file)
                        }
                    }
                }
            }
        }
    };
    entries(&mut layout.extras);
    if let Some(instances) = layout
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
struct Preview {
    layout: Layout,
    files: Vec<(String, Vec<u8>)>,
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
    Ok(Preview { layout, files })
}
impl Preview {
    fn restore(mut self, root: &Path) -> Result<Layout, String> {
        if !self.files.is_empty() {
            let home = root.join("attachments");
            fs::create_dir_all(&home).map_err(|e| e.to_string())?;
            let dir = tempfile::Builder::new()
                .prefix("restore-")
                .tempdir_in(home)
                .map_err(|e| e.to_string())?;
            for (name, data) in self.files {
                let output = dir.path().join(name);
                write_new(&output, &data)?;
                // A backup can originate outside the current machine. Preserve
                // Windows attachment checks before publishing restored files.
                let mut zone = output.into_os_string();
                zone.push(":Zone.Identifier");
                fs::File::create_new(zone)
                    .and_then(|mut f| f.write_all(b"[ZoneTransfer]\r\nZoneId=3\r\n"))
                    .map_err(|_| "Не удалось записать метку зоны безопасности для вложения")?;
            }
            let path = dir.keep();
            links(&mut self.layout, |v| {
                if let Some(file) = v.as_str().and_then(|s| s.strip_prefix(TOKEN)) {
                    *v = serde_json::json!(path.join(file));
                }
            });
        }
        Ok(self.layout)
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
      ui.label(format!("Панелей — {}, вложений — {}. Вложения будут распакованы в новую папку до подтверждения раскладки.",p.layout.panels.len(),p.files.len()));
      ScrollArea::vertical().id_salt("attachment-check").max_height(110.).show(ui,|ui|{for(n,b) in &p.files{ui.weak(format!("{n} · {} байт",b.len()));}});
      if ui.button("Распаковать и проверить раскладку").clicked(){
          match a.preview.take().unwrap().restore(self.path.parent().unwrap()){
             Ok(l)=>self.dialog=Some(Dialog::Restore(l)),Err(e)=>a.status=e
          }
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
            extras: serde_json::json!({"instances":[{"id":3,"data":{"tasks":[{"files":[p]}],"clipboard_pins":["private"]}}]}),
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
