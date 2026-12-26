//! Local search sources, typed filters and manually curated suggestions.
use crate::{model::Entry, style::*, workspace::Desk};
use eframe::egui::*;
use serde::{Deserialize, Serialize};
use std::path::PathBuf;
#[derive(Debug, Serialize, Deserialize)]
#[serde(default)]
pub struct Preferences {
    pub store: bool,
    pub menu: bool,
    pub web: bool,
    pub personal: bool,
    pub pinned: Vec<PathBuf>,
    pub engine: u8,
}
impl Default for Preferences {
    fn default() -> Self {
        Self {
            store: true,
            menu: true,
            web: true,
            personal: true,
            pinned: vec![],
            engine: 0,
        }
    }
}
impl Preferences {
    pub fn validate(&mut self) {
        self.pinned.retain(|p| p.is_absolute());
        self.pinned.truncate(32);
        self.engine = self.engine.min(2);
    }
    pub fn provider(&self) -> (&'static str, &'static str, &'static str) {
        match self.engine {
            1 => ("Яндекс", "https://yandex.ru/search/", "text"),
            2 => ("DuckDuckGo", "https://duckduckgo.com/", "q"),
            _ => ("Google", "https://www.google.com/search", "q"),
        }
    }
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
    ext: Vec<String>,
    folder: String,
    after: Option<u64>,
    larger: Option<u64>,
    pub bad: bool,
}
impl Filter {
    pub fn from(raw: &str) -> Self {
        let mut f = Self::default();
        let mut words = vec![];
        for tok in raw.split_whitespace() {
            let lower = tok.to_lowercase();
            let Some((k, v)) = lower.split_once(':') else {
                words.push(tok);
                continue;
            };
            match k {
                "тип" | "type" => {
                    f.only = match v {
                        "файл" | "файлы" | "file" => Some("file"),
                        "папка" | "папки" | "dir" => Some("dir"),
                        "приложение" | "app" => Some("app"),
                        "задача" | "task" => Some("task"),
                        "заметка" | "note" => Some("note"),
                        "буфер" | "clip" => Some("clip"),
                        _ => None,
                    };
                    f.bad |= f.only.is_none();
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
    pub fn fits(&self, e: &Entry) -> bool {
        !self.bad
            && self
                .only
                .is_none_or(|x| x == if e.is_dir { "dir" } else { "file" })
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
            for (i, n) in ["Google", "Яндекс", "DuckDuckGo"].into_iter().enumerate() {
                ui.selectable_value(&mut pref.engine, i as u8, n);
            }
        });
        if ui.button("Обновить список приложений").clicked() {
            self.search = Default::default();
        }
        ui.add_space(10.);
        caption(ui, "РЕКОМЕНДАЦИИ");
        ui.weak("Закреплённые файлы и папки видны в пустом окне поиска. История запросов не сохраняется.");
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
                        pref.pinned.push(p)
                    }
                }
            }
        });
        ui.add_space(12.);
        caption(ui, "ФИЛЬТРЫ");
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
