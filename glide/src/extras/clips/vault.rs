//! A vault is separate from the layout and portable backups. Only ciphertext
//! is written. An unreadable vault never turns into an empty writable list.
use super::*;
use std::io::{Read, Write};
use std::thread::JoinHandle;
const LIMIT_BYTES: usize = 68 * 1024 * 1024;
#[derive(Serialize, Deserialize)]
enum Stored {
    Text(String, Option<String>),
    Secret(String),
    Files(Vec<PathBuf>),
    Pixels(usize, usize, String),
}
#[derive(Serialize, Deserialize)]
struct Item {
    #[serde(default, skip_serializing_if = "String::is_empty")]
    note: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    recognized: Option<String>,
    content: Stored,
    pinned: bool,
    rtf: Option<String>,
}
#[derive(Serialize, Deserialize)]
struct Store {
    version: u8,
    items: Vec<Item>,
    exceptions: String,
    auto_ocr: bool,
}
struct CopyItem {
    note: String,
    recognized: Option<String>,
    value: Content,
    pinned: bool,
    rtf: Option<Vec<u8>>,
}

fn write(path: &Path, items: Vec<CopyItem>, exceptions: String, auto_ocr: bool) -> Option<()> {
    let entries = items
        .into_iter()
        .map(|item| Item {
            note: item.note,
            recognized: item.recognized,
            content: match item.value {
                Content::Secret(bytes) => Stored::Secret(STANDARD.encode(bytes)),
                Content::Files(paths) => Stored::Files(paths),
                Content::Image(img) => {
                    Stored::Pixels(img.width, img.height, STANDARD.encode(img.bytes))
                }
                Content::Text(text, html) => Stored::Text(text, html),
            },
            pinned: item.pinned,
            rtf: item.rtf.map(|data| STANDARD.encode(data)),
        })
        .collect();
    let mut plain = serde_json::to_vec(&Store {
        version: 1,
        items: entries,
        exceptions,
        auto_ocr,
    })
    .ok()?;
    if plain.len() > LIMIT_BYTES - 65536 {
        return None;
    }
    let cipher = dpapi(&plain, true);
    plain.fill(0);
    let cipher = cipher?;
    let dir = path.parent()?;
    std::fs::create_dir_all(dir).ok()?;
    let mut file = tempfile::NamedTempFile::new_in(dir).ok()?;
    file.write_all(&cipher).ok()?;
    file.as_file().sync_all().ok()?;
    file.persist(path).ok()?;
    Some(())
}
fn read(path: &Path) -> Option<(Vec<Entry>, String, bool)> {
    let file = std::fs::File::open(path).ok()?;
    let mut cipher = Vec::new();
    file.take(LIMIT_BYTES as u64 + 1)
        .read_to_end(&mut cipher)
        .ok()?;
    if cipher.len() > LIMIT_BYTES {
        return None;
    }
    let mut plain = dpapi(&cipher, false)?;
    let result = serde_json::from_slice::<Store>(&plain);
    plain.fill(0);
    let store = result.ok()?;
    if store.version != 1 || store.items.len() > LIMIT || store.exceptions.len() > 8192 {
        return None;
    }
    let mut entries = vec![];
    let mut memory = 0usize;
    for item in store.items {
        let value = match item.content {
            Stored::Text(t, h)
                if t.len() <= MAX_TEXT && h.as_ref().is_none_or(|v| v.len() <= MAX_TEXT) =>
            {
                if sensitive(&t) {
                    Content::Secret(dpapi(t.as_bytes(), true)?)
                } else {
                    Content::Text(t, h)
                }
            }
            Stored::Secret(s) => {
                let data = STANDARD.decode(s).ok()?;
                if data.len() > MAX_TEXT + 8192 {
                    return None;
                }
                Content::Secret(data)
            }
            Stored::Files(paths) if paths.len() <= 128 => Content::Files(paths),
            Stored::Pixels(width, height, s) => {
                let bytes = STANDARD.decode(s).ok()?;
                memory = memory.checked_add(bytes.len())?;
                if bytes.is_empty()
                    || memory > 32 * 1024 * 1024
                    || width.checked_mul(height)?.checked_mul(4)? != bytes.len()
                    || bytes.len() > MAX_PIXELS * 4
                {
                    return None;
                }
                Content::Image(arboard::ImageData {
                    width,
                    height,
                    bytes: bytes.into(),
                })
            }
            _ => return None,
        };
        let rtf = if matches!(value, Content::Text(..)) {
            item.rtf
                .and_then(|s| STANDARD.decode(s).ok())
                .filter(|bytes| rich::valid(bytes))
        } else {
            None
        };
        entries.push(Entry {
            uid: next_transient_id(),
            recognized: item.recognized.filter(|s| {
                matches!(value, Content::Image(_)) && s.len() <= MAX_TEXT && !sensitive(s)
            }),
            note: if sensitive(&item.note) {
                String::new()
            } else {
                item.note.trim().chars().take(120).collect()
            },
            value,
            pinned: item.pinned,
            rtf,
            thumb: None,
        });
    }
    Some((entries, store.exceptions, store.auto_ocr))
}

#[derive(Default)]
pub(super) struct Vault {
    pub active: bool,
    last: u64,
    worker: Option<JoinHandle<Option<()>>>,
}
impl Drop for Clips {
    fn drop(&mut self) {
        self.flush(true);
    }
}
impl Clips {
    /// A backup may contribute items only. It cannot opt in to auto-OCR,
    /// remove local exclusions, or replace an existing encrypted store.
    fn import_backup(&mut self, path: &Path) -> Option<()> {
        if !self.history.is_empty() || self.vault.active {
            return None;
        }
        let (entries, _, _) = read(path)?;
        self.history = entries;
        self.enabled = true;
        self.query.clear();
        self.ocr = None;
        self.cursor = 0;
        self.generation = self.generation.wrapping_add(1);
        Some(())
    }
    fn open_vault(&mut self) -> Option<()> {
        let path = self.volume.as_ref()?;
        if path.try_exists().ok()? {
            let (history, exceptions, ocr) = read(path)?;
            self.history = history;
            self.exceptions = exceptions;
            self.auto_ocr = ocr;
        }
        self.vault.active = true;
        self.generation = self.generation.wrapping_add(1);
        self.enabled = true;
        self.query.clear();
        self.cursor = 0;
        Some(())
    }
    pub(super) fn flush(&mut self, wait: bool) {
        if !self.vault.active {
            return;
        }
        if let Some(handle) = &self.vault.worker
            && !wait
            && !handle.is_finished()
        {
            return;
        }
        if let Some(handle) = self.vault.worker.take()
            && handle.join().ok().flatten().is_none()
        {
            self.message = Some("Не удалось сохранить историю. Предыдущая версия не изменена.");
            self.vault.active = false;
            return;
        }
        if self.generation == self.vault.last {
            return;
        }
        let Some(path) = self.volume.clone() else {
            return;
        };
        let items = self
            .history
            .iter()
            .map(|entry| CopyItem {
                note: entry.note.clone(),
                recognized: entry.recognized.clone(),
                value: entry.value.clone(),
                pinned: entry.pinned,
                rtf: entry.rtf.clone(),
            })
            .collect();
        let exceptions = self.exceptions.clone();
        let ocr = self.auto_ocr;
        if let Ok(worker) = std::thread::Builder::new()
            .name("clip-store".into())
            .spawn(move || write(&path, items, exceptions, ocr))
        {
            self.vault.worker = Some(worker);
            self.vault.last = self.generation;
            if wait {
                self.flush(true);
            }
        } else {
            self.message = Some("Не удалось открыть поток сохранения.");
        }
    }
    pub(super) fn storage_options(&mut self, ui: &mut Ui) {
        if self.vault.active {
            ui.weak("Локальная история защищена DPAPI Windows.");
            if ui.button("Остановить сохранение").clicked() {
                self.flush(true);
                self.vault.active = false;
                if self.message.is_none() {
                    self.message = Some("Сохранение выключено. Защищённая копия осталась на ПК.");
                }
                ui.close();
            }
        } else {
            ui.weak("Восстановить до 30 записей и сохранять новые на этом ПК. Только для вашей учётной записи Windows.");
            if ui
                .add_enabled(
                    !isolated() && self.history.is_empty() && self.volume.is_some(),
                    Button::new("Открыть историю с DPAPI"),
                )
                .on_disabled_hover_text("Сначала завершите сеанс истории")
                .clicked()
            {
                if self.open_vault().is_some() {
                    self.sequence = unsafe { GetClipboardSequenceNumber() };
                    self.message = Some("Локальная история включена");
                    self.flush(false);
                } else {
                    self.message =
                        Some("Не удалось открыть историю. Проверьте учётную запись Windows.");
                }
                ui.close();
            }
            if ui
                .add_enabled(
                    !isolated() && self.history.is_empty(),
                    Button::new("Загрузить копию на сеанс…"),
                )
                .on_hover_text("Включит историю на сеанс. Файл профиля и исключения сохранятся.")
                .on_disabled_hover_text("Сначала завершите сеанс истории")
                .clicked()
                && let Some(path) = rfd::FileDialog::new()
                    .add_filter("Копия DPAPI", &["dpapi"])
                    .pick_file()
            {
                if self.import_backup(&path).is_some() {
                    self.sequence = unsafe { GetClipboardSequenceNumber() };
                    self.message = Some("Загружено на сеанс. Копия на диске не изменена.");
                } else {
                    self.message =
                        Some("Файл повреждён или создан другой учётной записью Windows.");
                }
                ui.close();
            }
        }
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    fn with_volume(path: &Path) -> Clips {
        let mut c = Clips::new(&Value::Null);
        c.volume = Some(path.to_owned());
        c
    }
    #[test]
    fn shutdown_flushes_pending_items_and_backup_cannot_override_preferences() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("archive.dpapi");
        {
            let mut old = with_volume(&path);
            old.open_vault().unwrap();
            old.auto_ocr = true;
            old.exceptions.clear();
            old.remember("один".into());
            old.flush(false);
            old.remember("два".into());
        }
        let local = dir.path().join("clipboard.dpapi");
        let mut state = with_volume(&local);
        state.import_backup(&path).unwrap();
        assert!(!state.vault.active && !state.auto_ocr && !state.exceptions.is_empty());
        assert_eq!(state.history.len(), 2);
        assert!(state.import_backup(&path).is_none());
        drop(state);
        assert!(!local.exists());
    }
    #[test]
    fn parity05_searchable_notes_survive_protected_history() {
        let root = tempfile::tempdir().unwrap();
        let path = root.path().join("synthetic-clipboard.dpapi");
        let value = serde_json::json!({"version":1,"auto_ocr":false,"exceptions":"test.exe","items":[{"content":{"Text":["Короткий текст",null]},"pinned":false,"rtf":null,"note":"Памятка встречи"}]});
        let ciphertext = dpapi(&serde_json::to_vec(&value).unwrap(), true).unwrap();
        std::fs::write(&path, ciphertext).unwrap();
        let mut c = with_volume(&path);
        c.open_vault().unwrap();
        c.query = "памятка".into();
        assert_eq!(c.ids(), vec![0]);
        c.flush(true);
        drop(c);
        let encrypted = std::fs::read(&path).unwrap();
        assert!(!String::from_utf8_lossy(&encrypted).contains("Памятка"));
        let mut c = with_volume(&path);
        c.open_vault().unwrap();
        c.query = "встречи".into();
        assert_eq!(c.ids(), vec![0]);
    }

    #[test]
    fn vault_roundtrip_is_opt_in_and_rejects_damage() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("clipboard.dpapi");
        let mut clips = with_volume(&path);
        clips.flush(true);
        assert!(!path.exists());
        clips.open_vault().unwrap();
        clips.remember("пример истории".into());
        clips.history[0].rtf = Some(br"{\rtf1 Hello}".to_vec());
        clips.insert(Content::Image(arboard::ImageData {
            width: 2,
            height: 1,
            bytes: vec![66u8; 8].into(),
        }));
        clips.insert(Content::Files(vec!["data.txt".into()]));
        clips.flush(true);
        let bytes = std::fs::read(&path).unwrap();
        assert!(!String::from_utf8_lossy(&bytes).contains("пример истории"));
        let mut second = with_volume(&path);
        second.open_vault().unwrap();
        assert_eq!(second.history.len(), 3);
        assert_eq!(second.history[2].text(), Some("пример истории"));
        assert_eq!(second.history[2].rtf, clips.history[2].rtf);
        std::fs::write(&path, b"broken").unwrap();
        let mut third = with_volume(&path);
        assert!(third.open_vault().is_none());
        third.flush(true);
        assert_eq!(std::fs::read(path).unwrap(), b"broken");
    }
}
