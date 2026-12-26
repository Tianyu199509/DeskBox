//! User-selected Markdown tree and optional journal mirror, for the current session only.
//! Never follow links, infer ownership of a foreign file, or remove remote content.
use super::*;
use crate::files::operations::{local_meta, valid_name};
use base64::{Engine, engine::general_purpose::STANDARD};
use sha2::{Digest, Sha256};

pub(super) fn paths(root: &Path, recursive: bool) -> Result<(Vec<PathBuf>, usize), String> {
    if !root.is_absolute() || !local_meta(root)?.is_dir() {
        return Err("Папка недоступна".into());
    }
    let mut out = vec![];
    let mut dirs = vec![(root.to_owned(), 0usize)];
    let mut scanned = 0;
    let mut skipped = 0;
    while let Some((dir, depth)) = dirs.pop() {
        let Ok(entries) = fs::read_dir(&dir) else {
            skipped += 1;
            continue;
        };
        for item in entries {
            scanned += 1;
            if scanned > 4000 {
                return Ok((out, skipped + 1));
            }
            let Ok(entry) = item else {
                skipped += 1;
                continue;
            };
            let p = entry.path();
            let name = entry.file_name().to_string_lossy().to_lowercase();
            if name.starts_with('.') || name.contains("__gr_") || name.starts_with("glide-notes-") {
                continue;
            }
            let Ok(meta) = local_meta(&p) else {
                skipped += 1;
                continue;
            };
            if meta.is_dir() {
                if recursive && depth < 12 {
                    dirs.push((p, depth + 1));
                }
            } else if name.ends_with(".md") || name.ends_with(".markdown") {
                out.push(p);
            }
        }
    }
    out.sort();
    Ok((out, skipped))
}
type ResultMap = BTreeMap<String, (PathBuf, String)>;
type Output = Result<(ResultMap, String), String>;
fn key(bytes: &[u8]) -> String {
    format!("{:x}", Sha256::digest(bytes))
}
fn create_file(path: &Path, data: &[u8]) -> Result<(), String> {
    let mut out = tempfile::NamedTempFile::new_in(path.parent().ok_or("Нет папки")?)
        .map_err(|e| e.to_string())?;
    out.write_all(data)
        .and_then(|_| out.as_file().sync_all())
        .map_err(|e| e.to_string())?;
    out.persist_noclobber(path).map_err(|e| e.to_string())?;
    Ok(())
}
fn asset(root: &Path, bytes: &[u8], extension: &str) -> Result<String, String> {
    let folder = root.join("assets");
    if !folder.exists() {
        fs::create_dir(&folder).map_err(|e| e.to_string())?;
    }
    if !local_meta(&folder)?.is_dir() {
        return Err("Папка вложений недоступна".into());
    }
    let ext = extension.to_ascii_lowercase();
    let ext = match ext.as_str() {
        "pdf" | "txt" | "md" | "jpg" | "jpeg" | "png" | "gif" | "webp" | "docx" | "pptx"
        | "xlsx" | "csv" | "zip" | "odt" | "json" | "xml" => ext.as_str(),
        _ => "bin",
    };
    let name = format!("{}.{ext}", key(bytes));
    let path = folder.join(&name);
    if path.exists() {
        if !local_meta(&path)?.is_file()
            || local_meta(&path)?.len() != bytes.len() as u64
            || fs::read(&path).map_err(|e| e.to_string())? != bytes
        {
            return Err("Вложение уже изменено другим приложением".into());
        }
    } else {
        create_file(&path, bytes)?;
    }
    Ok(format!("assets/{name}"))
}
fn attachments(note: &Note, root: &Path, profile: &Path) -> Result<String, String> {
    let mut out = String::new();
    let folder = profile.with_file_name("attachments");
    let mut add = |name: &str, bytes: &[u8]| -> Result<(), String> {
        let ext = name.rsplit_once('.').map_or("", |x| x.1);
        let target = asset(root, bytes, ext)?;
        let text: String = name
            .chars()
            .filter(|c| !c.is_control() && !matches!(c, '[' | ']' | '\\'))
            .collect();
        let tag = if matches!(
            ext.to_lowercase().as_str(),
            "png" | "jpg" | "jpeg" | "gif" | "webp"
        ) {
            "!"
        } else {
            ""
        };
        out.push_str(&format!("\n\n{tag}[{text}]({target})"));
        Ok(())
    };
    for p in note.files.iter().take(32) {
        // Only copies managed by this profile. Do not read linked files from a backup.
        let Some(parent) = p.parent() else {
            continue;
        };
        if !profile.is_absolute()
            || parent.parent() != Some(&folder)
            || !parent
                .file_name()
                .is_some_and(|v| v.to_string_lossy().starts_with("item-"))
            || !local_meta(&folder).is_ok_and(|m| m.is_dir())
            || !local_meta(parent).is_ok_and(|m| m.is_dir())
            || !local_meta(p).is_ok_and(|m| m.is_file() && m.len() <= 64 << 20)
        {
            continue;
        }
        let name = p.file_name().unwrap_or_default().to_string_lossy();
        let mut bytes = vec![];
        fs::File::open(p)
            .and_then(|f| f.take((64 << 20) + 1).read_to_end(&mut bytes))
            .map_err(|e| e.to_string())?;
        if bytes.len() <= 64 << 20 {
            add(&name, &bytes)?;
        }
    }
    if let Some(value) = note.mcp["imageBase64"]
        .as_str()
        .filter(|s| s.len() <= 3 << 20)
    {
        let bytes = STANDARD
            .decode(value)
            .map_err(|_| "Повреждено изображение")?;
        let name = if bytes.starts_with(&[0x89, b'P', b'N', b'G']) {
            "image.png"
        } else {
            "image.jpg"
        };
        add(name, &bytes)?;
    }
    for f in note.mcp["attachments"]
        .as_array()
        .into_iter()
        .flatten()
        .take(32)
    {
        let Some(data) = f["dataBase64"].as_str().filter(|d| d.len() <= 4 << 20) else {
            continue;
        };
        add(
            f["fileName"].as_str().unwrap_or("file"),
            &STANDARD.decode(data).map_err(|_| "Повреждено вложение")?,
        )?;
    }
    Ok(out)
}
fn title_of(note: &Note) -> String {
    let name = note.mcp["title"]
        .as_str()
        .unwrap_or_else(|| note.body.lines().next().unwrap_or_default());
    name.trim_start_matches(['#', ' '])
        .chars()
        .take(72)
        .collect()
}
fn publish(
    root: PathBuf,
    profile: PathBuf,
    notes: Vec<Note>,
    mut known: ResultMap,
    assets: bool,
) -> Output {
    if !local_meta(&root)?.is_dir() {
        return Err("Папка зеркала недоступна".into());
    }
    let mut updates = 0;
    let mut conflicts = 0;
    for note in notes {
        if note.body.trim().is_empty() || note.mirror_id.is_empty() {
            continue;
        }
        let id = key(note.mirror_id.as_bytes())[..24].to_owned();
        let title = title_of(&note);
        let mut stem: String = title
            .chars()
            .filter(|c| !c.is_control() && !r#"\/:*?"<>|"#.contains(*c))
            .collect();
        if !valid_name(&stem) || stem.starts_with('.') {
            stem = "Заметка".into();
        }
        let mut target = root.join(format!("{stem}__gr_{id}.md"));
        let mut md = format!(
            "---\nid: {id}\ntitle: {}\npinned: {}\narchived: {}\ntags: {}\n---\n\n{}",
            serde_json::json!(title),
            note.pinned,
            note.archived,
            note.mcp["tags"],
            note.body
        );
        if assets {
            md.push_str(&attachments(&note, &root, &profile)?);
        }
        if md.len() > 512 << 10 {
            return Err("Одна из заметок больше 512 КБ".into());
        }
        if let Some((path, old)) = known.get(&id) {
            if old == &md {
                continue;
            }
            if read_markdown(path).is_ok_and(|s| s == *old) {
                replace_markdown(path, old, &md)?;
                known.insert(id, (path.to_owned(), md));
                updates += 1;
                continue;
            }
            conflicts += 1;
        }
        if target.try_exists().map_err(|e| e.to_string())? {
            target = store_markdown(&root, &md, &format!("Вариант__gr_{id}_"))?;
        } else {
            create_file(&target, md.as_bytes())?;
        }
        known.insert(id, (target, md));
        updates += 1;
    }
    Ok((
        known,
        format!(
            "Markdown · обновлено {updates}, конфликтов {conflicts}. Папка {}",
            root.file_name().unwrap_or_default().to_string_lossy()
        ),
    ))
}

#[derive(Default)]
pub(in crate::extras) struct Mirror {
    folder: Option<PathBuf>,
    known: ResultMap,
    hash: Option<String>,
    assets: bool,
    single: bool,
    job: Option<Receiver<Output>>,
    status: String,
}
impl Mirror {
    pub(in crate::extras) fn tick(&mut self, notes: &mut [Note], profile: &Path) {
        if let Some(job) = self.job.as_ref() {
            match job.try_recv() {
                Err(mpsc::TryRecvError::Empty) => return,
                Ok(Ok((known, msg))) => {
                    self.known = known;
                    self.status = msg;
                }
                answer => {
                    self.folder = None;
                    self.status = answer
                        .unwrap_or_else(|_| Err("Экспорт не завершён".into()))
                        .unwrap_err();
                }
            }
            self.job = None;
            if self.single {
                self.folder = None;
            }
        }
        let Some(root) = self.folder.clone() else {
            return;
        };
        let mut ids = BTreeSet::new();
        for note in &mut *notes {
            if note.body.trim().is_empty() {
                continue;
            }
            if note.mirror_id.is_empty() || !ids.insert(note.mirror_id.clone()) {
                // SAFETY: uses a new random identifier, independent of any path or note text.
                let Ok(id) = (unsafe { windows::Win32::System::Com::CoCreateGuid() }) else {
                    return;
                };
                note.mirror_id = format!("{id:?}");
                ids.insert(note.mirror_id.clone());
            }
        }
        let Ok(raw) = serde_json::to_vec(&*notes) else {
            return;
        };
        let fingerprint = key(&raw);
        if self.hash.as_ref() == Some(&fingerprint) {
            return;
        }
        self.hash = Some(fingerprint);
        let (tx, rx) = mpsc::channel();
        self.job = Some(rx);
        let data = notes.to_vec();
        let profile = profile.to_owned();
        let known = std::mem::take(&mut self.known);
        let assets = self.assets;
        std::thread::spawn(move || {
            let _ = tx.send(publish(root, profile, data, known, assets));
        });
    }
    pub(super) fn menu(&mut self, ui: &mut Ui, notes: &mut [Note], profile: &Path) {
        ui.set_max_width(285.);
        if let Some(root) = &self.folder {
            ui.weak(root.display().to_string());
            if !isolated() && ui.button("Показать папку").clicked() {
                let _ = crate::shell::open(root);
            }
            if ui
                .add_enabled(self.job.is_none(), Button::new("Отключить зеркало"))
                .clicked()
            {
                self.folder = None;
                self.known.clear();
                self.status.clear();
            }
        } else {
            ui.weak("Экспортирует все заметки, включая архив, в новую папку. Файлы Markdown не зашифрованы. Оригиналы и предыдущие версии останутся на месте.");
            ui.checkbox(&mut self.assets, "Включить копии вложений");
            for (single, label) in [
                (true, "Экспортировать один раз…"),
                (false, "Обновлять до выхода…"),
            ] {
                if ui.button(label).clicked()
                    && !isolated()
                    && let Some(root) = rfd::FileDialog::new().pick_folder()
                {
                    match tempfile::Builder::new()
                        .prefix("Glide-Notes-")
                        .tempdir_in(&root)
                    {
                        Ok(dir) => {
                            self.folder = Some(dir.keep());
                            self.single = single;
                            self.known.clear();
                            self.hash = None;
                            self.tick(notes, profile);
                        }
                        Err(e) => self.status = e.to_string(),
                    }
                    ui.close();
                }
            }
        }
    }
    pub(super) fn status(&mut self, ui: &mut Ui) {
        if self.job.is_some() {
            ui.weak("Экспорт заметок в Markdown…");
        } else if !self.status.is_empty() {
            ui.horizontal_wrapped(|ui| {
                if ui.small_button("×").clicked() {
                    self.status.clear();
                }
                ui.weak(&self.status);
            });
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn recursive_scan_and_changes_keep_foreign_notes_and_history() {
        let tmp = tempfile::tempdir().unwrap();
        let root = tmp.path();
        let child = root.join("work");
        fs::create_dir(&child).unwrap();
        fs::create_dir(child.join(".glide-history")).unwrap();
        fs::write(child.join(".glide-history/old.md"), "чужое").unwrap();
        fs::write(child.join("Заметка.markdown"), "до").unwrap();
        let mut state = NoteUi {
            folder: Some(root.to_owned()),
            recursive: true,
            folder_write: true,
            ..Default::default()
        };
        let mut j = Journal::default();
        state.refresh(&mut j);
        assert_eq!(j.notes.len(), 1);
        j.notes[0].body = "после".into();
        state.checked = None;
        state.refresh(&mut j);
        assert_eq!(
            fs::read_to_string(child.join("Заметка.markdown")).unwrap(),
            "после"
        );
        assert_eq!(
            fs::read_to_string(child.join(".glide-history/old.md")).unwrap(),
            "чужое"
        );
        assert_eq!(paths(root, true).unwrap().0.len(), 1);
        assert!(paths(root, false).unwrap().0.is_empty());
    }
    #[test]
    fn export_keeps_unmanaged_links_private_and_both_edits() {
        let tmp = tempfile::tempdir().unwrap();
        let root = tmp.path().join("mirror");
        fs::create_dir(&root).unwrap();
        let profile = tmp.path().join("layout.json");
        let outside = tmp.path().join("private.txt");
        fs::write(&outside, "secret").unwrap();
        let mut n = Note::from("# Текст\n\nВторая строка");
        n.mirror_id = "one".into();
        n.files.push(outside);
        n.mcp = serde_json::json!({"tags":["проект"],"attachments":[{"fileName":"export.txt","dataBase64":"YXNzZXQ="}]});
        let (known, _) = publish(
            root.clone(),
            profile.clone(),
            vec![n.clone()],
            Default::default(),
            true,
        )
        .unwrap();
        let (first, text) = known.values().next().unwrap().clone();
        assert!(!text.contains("private") && !text.contains("secret") && text.contains("проект"));
        assert!(text.contains("[export.txt](assets/"));
        let asset = fs::read_dir(root.join("assets"))
            .unwrap()
            .next()
            .unwrap()
            .unwrap()
            .path();
        assert_eq!(fs::read(asset).unwrap(), b"asset");
        fs::write(&first, "внешнее").unwrap();
        n.body = "местное".into();
        let (known, _) = publish(root, profile, vec![n], known, true).unwrap();
        assert_eq!(fs::read_to_string(&first).unwrap(), "внешнее");
        assert_ne!(first, known.values().next().unwrap().0);
    }
}
