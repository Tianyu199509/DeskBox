//! Managed storage migration. Publish a verified new tree on the target
//! volume before switching references. The source is always kept as a backup.
use super::{FileView, journal::Journal, operations};
use crate::{library::Library, model::Layout, organize::Organizer, style};
use base64::{Engine, engine::general_purpose::STANDARD};
use eframe::egui::{self, Ui};
use serde_json::Value;
use std::{
    fs,
    path::{Path, PathBuf},
    sync::mpsc::{self, Receiver},
};

#[derive(Default)]
pub(super) struct Storage {
    pub(super) token: Option<String>,
    root: Option<PathBuf>,
    destination: Option<PathBuf>,
    transfer: Option<Receiver<Result<Transfer, String>>>,
    locked: bool,
}
struct Transfer {
    from: PathBuf,
    to: PathBuf,
    token: String,
}

impl Storage {
    pub(super) fn new(value: &Value) -> Self {
        Self {
            token: value["storage"].as_str().map(str::to_owned),
            ..Default::default()
        }
    }
    pub(super) fn busy(&self) -> bool {
        self.transfer.is_some()
    }
}

/// Never trust an imported path as a destination for future file creation.
/// Existing tabs from a portable layout still point at their original folders.
pub fn storage_root(layout: &Layout, profile: &Path) -> PathBuf {
    let read = || {
        let encoded = layout.extras["files"]["storage"].as_str()?;
        if encoded.len() > 256 * 1024 {
            return None;
        }
        let path: PathBuf = Journal::new(profile, "storage-root")
            .decode(&STANDARD.decode(encoded).ok()?)
            .ok()?;
        path.is_absolute().then_some(path)
    };
    read().unwrap_or_else(|| profile.with_file_name("Panels"))
}

fn migrate(from: PathBuf, to: PathBuf, profile: &Path) -> Result<Transfer, String> {
    if !from.is_absolute() || !to.is_absolute() || to.try_exists().map_err(|e| e.to_string())? {
        return Err("Выберите новое расположение без совпадения имён".into());
    }
    let token = STANDARD.encode(Journal::new(profile, "storage-root").encode(&to)?);
    if from.try_exists().map_err(|e| e.to_string())? {
        if !operations::local_meta(&from)?.is_dir() {
            return Err("Не удалось открыть хранилище".into());
        }
        operations::copy_tree_verified(&from, &to)?;
    } else if from == profile.with_file_name("Panels") {
        fs::create_dir(&to).map_err(|e| e.to_string())?;
    } else {
        return Err("Хранилище недоступно. Подключите диск".into());
    }
    Ok(Transfer { from, to, token })
}

fn rebase(layout: &mut Layout, from: &Path, to: &Path) -> Vec<u64> {
    let mut moved = Vec::new();
    for tab in layout.panels.iter_mut().flat_map(|p| &mut p.tabs) {
        if let Ok(relative) = tab.folder.strip_prefix(from) {
            if relative
                .components()
                .any(|part| part == std::path::Component::ParentDir)
            {
                continue;
            }
            let new = to.join(relative);
            if !new.is_dir() {
                continue;
            }
            tab.folder = new;
            moved.push(tab.id);
            for path in &mut tab.order {
                if let Ok(suffix) = path.strip_prefix(from) {
                    *path = to.join(suffix);
                }
            }
        }
    }
    moved
}

impl FileView {
    pub fn poll(&mut self, layout: &mut Layout, lib: &mut Library, rules: &mut Organizer) {
        self.complete(lib);
        self.finish_membership();
        for (from, to) in std::mem::take(&mut self.renamed) {
            self.apply_rename(layout, lib, &from, &to);
        }
        self.storage.locked = !rules.can_rebase();
        self.sync_roots(
            layout,
            lib,
            self.storage.locked || self.storage.destination.is_some(),
        );
        let Some(task) = self.storage.transfer.as_ref() else {
            return;
        };
        let result = match task.try_recv() {
            Ok(result) => result,
            Err(mpsc::TryRecvError::Empty) => return,
            Err(_) => Err("Копирование прервано, хранилище не переключено".into()),
        };
        self.storage.transfer = None;
        match result {
            Ok(transfer) => {
                if self.storage.locked || self.job.is_some() {
                    self.notice.set(format!(
                        "Копия сохранена в «{}». Из-за активных операций хранилище не переключено.",
                        transfer.to.display()
                    ));
                    return;
                }
                let moved = rebase(layout, &transfer.from, &transfer.to);
                for id in &moved {
                    self.trails.remove(id);
                    lib.nested(*id, None);
                }
                rules.rebase(&transfer.from, &transfer.to);
                self.storage.token = Some(transfer.token);
                self.storage.root = Some(transfer.to);
                layout.extras["files"] = self.value();
                self.selected = None;
                self.preview = None;
                self.prompt = None;
                lib.refresh();
                self.notice.set(format!(
                    "Переключено вкладок — {}. Исходная папка сохранена.",
                    moved.len()
                ));
            }
            Err(e) => self.notice.set(e),
        }
    }
    pub fn storage_ui(
        &mut self,
        ui: &mut Ui,
        layout: &mut Layout,
        _lib: &mut Library,
        path: &Path,
    ) {
        style::caption(ui, "Хранилище панелей");
        let root = self
            .storage
            .root
            .get_or_insert_with(|| storage_root(layout, path))
            .clone();
        ui.add(egui::Label::new(root.display().to_string()).truncate())
            .on_hover_text(root.display().to_string());
        if self.storage.busy() {
            ui.horizontal(|ui| {
                ui.spinner();
                ui.label("Копирую и сверяю файлы…");
            });
            return;
        }
        if self.storage.locked || self.job.is_some() {
            ui.weak("Перед переносом завершите операции с файлами и отключите автосортировку.");
            return;
        }
        if let Some(dest) = self.storage.destination.clone() {
            let count = layout
                .panels
                .iter()
                .flat_map(|p| &p.tabs)
                .filter(|t| t.folder.starts_with(&root))
                .count();
            ui.label(format!("Перенести хранилище и переключить вкладки ({count}) на новую копию? Исходная папка и внешние вкладки сохранятся. До завершения не меняйте файлы."));
            ui.label(dest.display().to_string());
            ui.horizontal_wrapped(|ui| {
                if style::primary(ui, "Скопировать и переключить").clicked()
                {
                    let (tx, rx) = mpsc::channel();
                    let path = path.to_owned();
                    let ctx = ui.ctx().clone();
                    self.storage.transfer = Some(rx);
                    self.storage.destination = None;
                    std::thread::spawn(move || {
                        let _ = tx.send(migrate(root, dest, &path));
                        ctx.request_repaint();
                    });
                }
                if ui.button("Отмена").clicked() {
                    self.storage.destination = None;
                }
            });
        } else if ui.button("Перенести хранилище…").clicked()
            && let Some(folder) = rfd::FileDialog::new()
                .set_title("Новая папка для хранилища")
                .pick_folder()
        {
            match operations::available(&folder.join("Glide Rust — Панели"), true) {
                Ok(target) => self.storage.destination = Some(target),
                Err(e) => self.notice.set(e),
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::model::{Panel, Tab};
    #[test]
    fn switch_only_managed_tabs_after_verified_copy_and_preserve_manual_order() {
        let dir = tempfile::tempdir().unwrap();
        let profile = dir.path().join("layout.json");
        let from = profile.with_file_name("Panels");
        let managed = from.join("Проект");
        fs::create_dir_all(&managed).unwrap();
        fs::write(managed.join("файл"), b"ok").unwrap();
        let outside = dir.path().join("Panels-other");
        let to = dir.path().join("Новый диск");
        let mut layout = Layout::default();
        let mut tab = Tab::new(managed.clone());
        tab.order.push(managed.join("файл"));
        layout.panels.push(Panel::new(tab));
        layout.panels.push(Panel::new(Tab::new(outside.clone())));
        let copied = migrate(from.clone(), to.clone(), &profile).unwrap();
        assert_eq!(rebase(&mut layout, &from, &to).len(), 1);
        layout.extras["files"] = serde_json::json!({"storage":copied.token});
        assert_eq!(storage_root(&layout, &profile), to);
        assert_eq!(
            storage_root(&layout, &dir.path().join("another/layout.json")),
            dir.path().join("another/Panels")
        );
        assert!(managed.join("файл").exists());
        assert_eq!(layout.panels[1].tabs[0].folder, outside);
        assert_eq!(layout.panels[0].tabs[0].order[0], to.join("Проект/файл"));
        assert_eq!(fs::read(to.join("Проект/файл")).unwrap(), b"ok");
        assert!(migrate(from, to, &profile).is_err());
    }
}
