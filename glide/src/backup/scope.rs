//! Selective restore and WebDAV data domains, adapted from CloudBackupDomains.cs
//! in DeskBox 1.6.5 (© 2026 Tianyu Zhu, GPL-3.0-only).
use super::Layout;
use eframe::egui::Ui;
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};

mod cloud;
mod review;
pub(crate) use crate::archive::Files;
#[derive(Copy, Clone, Debug, Default, Serialize, Deserialize, PartialEq, Eq)]
#[serde(default, deny_unknown_fields)]
pub(crate) struct Scope {
    pub tasks: bool,
    pub notes: bool,
    pub widgets: bool,
    pub style: bool,
}

fn merge_journal(
    local: &Value,
    incoming: &Value,
    cloud: bool,
    domain: &str,
    files: &Files,
) -> Value {
    // Equality ignores machine-local associations for a remote copy. Compare
    // multiplicity too: two intentionally identical records remain two.
    let normalize = |v: &Value| {
        if cloud {
            cloud::identity(v, domain)
        } else {
            v.to_string()
        }
    };
    let mut merged = local.as_array().cloned().unwrap_or_default();
    let mut counts = std::collections::HashMap::<String, usize>::new();
    for old in &merged {
        *counts.entry(normalize(old)).or_default() += 1;
    }
    for item in incoming.as_array().into_iter().flatten() {
        if files.embeds(item) {
            merged.push(item.clone());
            continue;
        }
        let count = counts.entry(normalize(item)).or_default();
        if *count == 0 {
            merged.push(item.clone())
        } else {
            *count -= 1;
        }
    }
    Value::Array(merged)
}
fn merge_widgets(local: &Value, incoming: &Value) -> Value {
    let mut items = local["library"].as_array().cloned().unwrap_or_default();
    let mut seen = std::collections::HashSet::new();
    let identity = |v: &Value| {
        v["instance"]
            .as_str()
            .filter(|s| !s.is_empty())
            .map(str::to_owned)
            .unwrap_or_else(|| v.to_string())
    };
    for item in &items {
        seen.insert(identity(item));
    }
    for item in incoming["library"].as_array().into_iter().flatten() {
        if seen.insert(identity(item)) {
            items.push(item.clone());
        }
    }
    let mut studio = local.as_object().cloned().unwrap_or_default();
    studio.insert(
        "active".into(),
        json!(local["active"].as_u64().unwrap_or(0)),
    );
    studio.insert("library".into(), Value::Array(items));
    Value::Object(studio)
}

impl Scope {
    fn available(l: &Layout, style: bool) -> Self {
        Self {
            tasks: l.extras["tasks"].is_array(),
            notes: l.extras["notes"].is_array(),
            widgets: l.extras["studio"]["library"].is_array(),
            style,
        }
    }
    fn with_content(mut self, extras: &Value) -> Self {
        self.tasks &= cloud::has_entries(extras, "/tasks");
        self.notes &= cloud::has_entries(extras, "/notes");
        self.widgets &= cloud::has_entries(extras, "/studio/library");
        self
    }
    fn valid_for(self, mask: Self) -> bool {
        self != Self::default()
            && (!self.tasks || mask.tasks)
            && (!self.notes || mask.notes)
            && (!self.widgets || mask.widgets)
            && (!self.style || mask.style)
    }
    pub fn label(self) -> String {
        [
            (self.tasks, "задачи"),
            (self.notes, "заметки"),
            (self.widgets, "виджеты"),
            (self.style, "оформление"),
        ]
        .into_iter()
        .filter_map(|(yes, name)| yes.then_some(name))
        .collect::<Vec<_>>()
        .join(", ")
    }
    pub fn select(&mut self, ui: &mut Ui, allowed: Option<Self>) -> bool {
        let old = *self;
        let all = allowed.unwrap_or(Self {
            tasks: true,
            notes: true,
            widgets: true,
            style: true,
        });
        ui.horizontal_wrapped(|ui| {
            if all.tasks {
                ui.checkbox(&mut self.tasks, "Задачи");
            }
            if all.notes {
                ui.checkbox(&mut self.notes, "Заметки");
            }
            if all.widgets {
                ui.checkbox(&mut self.widgets, "Студия");
            }
            if all.style {
                ui.checkbox(&mut self.style, "Оформление");
            }
        });
        *self != old
    }
    fn project(self, src: &Layout, to: &mut Layout, cloud: bool) -> Result<(), String> {
        if !self.valid_for(Self::available(src, true)) {
            return Err("Проверьте выбранные разделы. В файле нет части данных.".into());
        }
        let incoming = &src.extras;
        let out = &mut to.extras;
        for (enabled, k) in [
            (self.tasks, "tasks"),
            (self.notes, "notes"),
            (self.widgets, "studio"),
        ] {
            if !enabled {
                continue;
            }
            let mut value = incoming[k].clone();
            if cloud {
                cloud::scrub(&mut value, k)?;
            }
            out[k] = value;
        }
        if self.notes {
            out["selected"] = json!(0);
        }
        if self.tasks {
            out["manual_task_order"] = json!(incoming["manual_task_order"] == true);
        }
        if self.style {
            to.dark = src.dark;
            to.icon_size = src.icon_size;
        }
        Ok(())
    }
    pub fn encode(self, src: &Layout) -> Result<Vec<u8>, String> {
        let mut clean = Layout::default();
        self.project(src, &mut clean, true)?;
        if self.tasks || self.notes {
            crate::extras::validate_snapshot(&clean.extras)?;
        }
        let included = self.with_content(&clean.extras);
        if included == Self::default() {
            return Err("В выбранных разделах нет данных для отправки.".into());
        }
        clean.extras["glideCloud"] = json!(included);
        serde_json::to_vec(&clean).map_err(|e| e.to_string())
    }
}
#[cfg(test)]
use crate::transfer::verify::verify;
pub(crate) struct Restore {
    data: Layout,
    files: Files,
    full: bool,
    remote: bool,
    merge: bool,
    choice: Scope,
    available: Scope,
    review: Option<review::Review>,
}
impl Restore {
    pub fn file(data: Layout) -> Result<Self, String> {
        if data.extras.get("glideCloud").is_some() {
            return Self::remote(data);
        }
        Ok(Self::local(data))
    }
    pub fn selective(&self) -> Option<Scope> {
        (!self.full).then_some(self.choice)
    }
    pub fn local(data: Layout) -> Self {
        let available = Scope::available(&data, true);
        Self {
            data,
            files: Files::default(),
            review: None,
            full: true,
            remote: false,
            merge: true,
            choice: available,
            available,
        }
    }
    pub fn archive(data: Layout, files: Files) -> Self {
        Self {
            files,
            ..Self::local(data)
        }
    }
    pub fn remote(data: Layout) -> Result<Self, String> {
        let mut available = Scope::available(&data, true);
        if let Some(declared) = data.extras.get("glideCloud") {
            let s: Scope = serde_json::from_value(declared.clone())
                .map_err(|_| "Не удалось проверить список разделов копии")?;
            if !s.valid_for(available) {
                return Err("В удалённой копии отсутствуют заявленные разделы".into());
            }
            available = s;
        } else {
            // A legacy layout has no explicit permission to apply its style.
            available.style = false;
        }
        available = available.with_content(&data.extras);
        if available == Scope::default() {
            return Err("В удалённой копии нет непустых выбранных разделов.".into());
        }
        Ok(Self {
            data,
            files: Files::default(),
            review: None,
            full: false,
            remote: true,
            merge: true,
            choice: available,
            available,
        })
    }
    pub fn ui(&mut self, ui: &mut Ui, local: &Layout) -> bool {
        ui.heading("Что восстановить?");
        if !self.remote {
            ui.checkbox(&mut self.full, "Вся раскладка и параметры");
        }
        let mut current = true;
        if self.full {
            self.review = None;
            ui.label(format!(
                "Панели   {} → {}    •    Отдельные окна   {} → {}",
                local.panels.len(),
                self.data.panels.len(),
                local.extras["instances"].as_array().map_or(0, Vec::len),
                self.data.extras["instances"].as_array().map_or(0, Vec::len)
            ));
        } else {
            let changed = self.choice.select(ui, Some(self.available));
            if changed || self.review.is_none() {
                self.review = Some(review::Review::new(
                    self.choice,
                    local,
                    &self.data,
                    self.remote,
                ));
            }
            if self
                .review
                .as_ref()
                .is_some_and(|v| !v.matches(self.choice, local))
            {
                current = false;
                ui.colored_label(
                    ui.visuals().warn_fg_color,
                    "Записи на ПК изменились. Проверьте состав ещё раз.",
                );
                if ui.button("Обновить сравнение").clicked() {
                    self.review = Some(review::Review::new(
                        self.choice,
                        local,
                        &self.data,
                        self.remote,
                    ));
                }
            }
            ui.weak("Остальные разделы и расположение окон сохранятся.");
            if self.choice.tasks || self.choice.notes || self.choice.widgets {
                ui.checkbox(&mut self.merge, "Объединить и сохранить местные записи");
                if self.merge {
                    ui.weak("Разные версии записей сохранятся обе. У виджетов с одинаковым идентификатором останется местная версия.");
                }
            }
        }
        let show = if self.full {
            self.available
        } else {
            self.choice
        };
        for (enabled, key, label) in [
            (show.tasks, "/tasks", "Задачи"),
            (show.notes, "/notes", "Заметки"),
            (show.widgets, "/studio/library", "Виджеты в Студии"),
        ] {
            if enabled {
                let count = |l: &Layout| {
                    l.extras
                        .pointer(key)
                        .and_then(Value::as_array)
                        .map_or(0, Vec::len)
                };
                ui.label(format!(
                    "{label}   на ПК {}  ·  в копии {}",
                    count(local),
                    count(&self.data)
                ));
            }
        }
        if self.remote {
            ui.label("Из серверной копии задачи и заметки загружаются без файлов. Пустые списки пропущены.");
            if self.choice.widgets {
                ui.weak("Студия может содержать тексты, адреса и сценарии виджетов.");
            }
        }
        if !self.full
            && !self.merge
            && let Some(review) = &self.review
        {
            review.ui(ui);
        }
        if !self.files.is_empty() {
            ui.label("Распакуются только вложения выбранных разделов.");
            if !self.full && self.merge && (self.choice.tasks || self.choice.notes) {
                ui.weak("После подтверждения Glide сравнит записи и содержимое ранее распакованных вложений в этом профиле. Совпадающие копии будут пропущены. При различиях или сомнении сохранятся обе версии.");
            }
        }
        if self.full || !self.merge {
            ui.colored_label(
                ui.visuals().warn_fg_color,
                "Замена удалит из текущего профиля записи, которых нет в копии.",
            );
        }
        ui.weak("Перед применением Glide сохранит снимок. Открывайте только доверенные копии.");
        self.full || (current && self.choice.valid_for(self.available))
    }
    pub fn prepare(mut self, local: &Layout) -> Result<(Layout, Files), String> {
        if self.full && !self.remote {
            return Ok((self.data, self.files));
        }
        if !self.choice.valid_for(self.available) {
            return Err("Выберите раздел для восстановления".into());
        }
        if self
            .review
            .as_ref()
            .is_some_and(|v| !v.matches(self.choice, local))
        {
            return Err("Данные на ПК изменились после просмотра. Откройте копию ещё раз.".into());
        }
        let mut result = local.clone();
        self.choice.project(&self.data, &mut result, self.remote)?;
        if self.merge {
            for (apply, key) in [(self.choice.tasks, "tasks"), (self.choice.notes, "notes")] {
                if apply {
                    result.extras[key] = merge_journal(
                        &local.extras[key],
                        &result.extras[key],
                        self.remote,
                        key,
                        &self.files,
                    );
                }
            }
            if self.choice.widgets {
                result.extras["studio"] =
                    merge_widgets(&local.extras["studio"], &result.extras["studio"]);
            }
            for k in ["manual_task_order", "selected"] {
                if let Some(v) = local.extras.get(k) {
                    result.extras[k] = v.clone();
                }
            }
        }
        if self.choice.tasks || self.choice.notes {
            crate::extras::validate_snapshot(&result.extras)?;
        }
        let start = |pick: bool, key: &str| {
            pick.then(|| {
                if self.merge {
                    local.extras[key].as_array().map_or(0, Vec::len)
                } else {
                    0
                }
            })
        };
        self.files.restrict(
            &mut result,
            [
                start(self.choice.tasks, "tasks"),
                start(self.choice.notes, "notes"),
            ],
        )?;
        Ok((result, self.files))
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;
    fn sample() -> Layout {
        Layout {
            extras: json!({"tasks":[{"text":"Задача","files":["PRIVATE/path"]}],"manual_task_order":true,
            "notes":[{"text":"PRIVATE NOTE"}],"studio":{"library":[]},
            "options":{"discover":{"remember":true,"history":["PRIVATE"],"recent":["PRIVATE"],"usage":["PRIVATE"],"pinned":["PRIVATE"],"favorites":["PRIVATE"]}},
            "instances":[{"data":{"tasks":[{"text":"PRIVATE instance"}]}}],
            "bar":["PRIVATE bar"],"screens":{"machine":"PRIVATE"},"clipboard":["PRIVATE"]}),
            ..Layout::default()
        }
    }
    #[test]
    fn cloud_upload_uses_only_the_domains_selected_before_sending() {
        let mut src = sample();
        src.panels
            .push(crate::model::Panel::new(crate::model::Tab::new(
                std::path::PathBuf::from("C:\\PRIVATE"),
            )));
        let scope = Scope {
            tasks: true,
            ..Scope::default()
        };
        let bytes = scope.encode(&src).unwrap();
        let text = std::str::from_utf8(&bytes).unwrap();
        assert!(text.contains("Задача"));
        assert!(!text.contains("PRIVATE"));
        assert!(Scope::default().encode(&src).is_err());
        let loaded = crate::model::decode(&bytes).unwrap();
        assert!(loaded.panels.is_empty());
        let mut local = Layout::default();
        local.extras["notes"] = json!(["Оставить"]);
        local.extras["options"] = json!({"screen_memory":true});
        let plan = Restore::remote(loaded).unwrap();
        let merged = plan.prepare(&local).unwrap().0;
        assert_eq!(merged.extras["notes"][0], "Оставить");
        assert_eq!(merged.extras["tasks"][0]["text"], "Задача");
        assert_eq!(merged.extras["options"]["screen_memory"], true);
        assert_eq!(merged.extras.get("glideCloud"), None);
    }
    #[test]
    fn legacy_cloud_cannot_replace_settings_or_inject_paths() {
        let mut source = sample();
        source.extras["organizer"] = json!({"enabled":true});
        let plan = Restore::remote(source).unwrap();
        let merged = plan.prepare(&Layout::default()).unwrap().0;
        assert!(merged.extras.get("organizer").is_none());
        assert!(merged.extras.get("options").is_none());
        assert!(merged.extras["tasks"][0].get("files").is_none());
        assert!(merged.extras.get("instances").is_none());
    }
    #[test]
    fn no_selection_means_no_overwrite_and_verification_is_exact() {
        let mut plan = Restore::local(sample());
        plan.full = false;
        plan.choice = Scope::default();
        assert!(plan.prepare(&Layout::default()).is_err());
        assert!(verify(b"complete", b"complete").is_ok());
        assert!(verify(b"complete", b"complet").is_err());
    }

    #[test]
    fn opening_a_cloud_json_file_locally_cannot_offer_full_restore() {
        let bytes = Scope {
            tasks: true,
            ..Scope::default()
        }
        .encode(&sample())
        .unwrap();
        let plan = Restore::file(crate::model::decode(&bytes).unwrap()).unwrap();
        assert!(!plan.full);
        assert!(plan.remote);
        let local = Layout {
            extras: json!({"tasks":[{"text":"Задача","files":["keep.txt"]},{"text":"Своё"}],"notes":["Личное"]}),
            ..Layout::default()
        };
        let result = plan.prepare(&local).unwrap().0;
        assert_eq!(result.extras["tasks"], local.extras["tasks"]);
        assert_eq!(result.extras["notes"], local.extras["notes"]);
    }
    #[test]
    fn merging_diverged_entries_preserves_local_and_is_idempotent() {
        let local = Layout {
            extras: json!({"tasks":[{"text":"Тут","done":true,"files":["file"]}],"notes":["А"]}),
            ..Layout::default()
        };
        let incoming = Layout {
            extras: json!({"tasks":[{"text":"Там","done":false}],"notes":["А","Б"]}),
            ..Layout::default()
        };
        let merged = Restore::remote(incoming.clone())
            .unwrap()
            .prepare(&local)
            .unwrap()
            .0;
        assert_eq!(merged.extras["tasks"].as_array().unwrap().len(), 2);
        assert_eq!(merged.extras["tasks"][0]["files"][0], "file");
        assert_eq!(merged.extras["notes"], json!(["А", "Б"]));
        let repeat = Restore::remote(incoming)
            .unwrap()
            .prepare(&merged)
            .unwrap()
            .0;
        assert_eq!(repeat.extras, merged.extras);
    }
}

#[cfg(test)]
mod regression;
