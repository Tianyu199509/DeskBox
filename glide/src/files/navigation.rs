//! Session-only folder trails and persistent stack choices. A trail never
//! changes the configured panel root, the organizer destination or search.
use crate::model::{Entry, Sort, Tab};
use chrono::{DateTime, Local, NaiveDate};
use serde::{Deserialize, Serialize};
use std::{
    collections::{BTreeMap, HashSet},
    path::PathBuf,
    sync::{Arc, Weak},
};

#[derive(Default, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub(super) enum Groups {
    #[default]
    None,
    Type,
    Date,
    Created,
    Custom,
}

pub(super) type Category = (u8, &'static str);
pub(super) type Stacks = BTreeMap<Category, Arc<Vec<Entry>>>;
impl Groups {
    // Categories follow WidgetStackGroupingService in DeskBox 1.6.5.
    fn category(self, entry: &Entry, today: NaiveDate) -> Category {
        if matches!(self, Self::Date | Self::Created) {
            let seconds = if self == Self::Date {
                entry.modified
            } else {
                entry.created
            };
            let date = DateTime::from_timestamp(seconds as i64, 0)
                .map(|d| d.with_timezone(&Local).date_naive())
                .unwrap_or(NaiveDate::MIN);
            return match (today - date).num_days() {
                ..=0 => (0, "Сегодня"),
                1 => (1, "Вчера"),
                2..=7 => (2, "За неделю"),
                8..=30 => (3, "За месяц"),
                _ => (4, "Раньше"),
            };
        }
        if entry.is_dir {
            return (0, "Папки");
        }
        let ext = entry
            .path
            .extension()
            .unwrap_or_default()
            .to_string_lossy()
            .to_lowercase();
        match ext.as_str() {
            "lnk" | "url" | "exe" | "msi" | "msix" | "appx" | "appref-ms" | "bat" | "cmd"
            | "ps1" => (1, "Приложения и ярлыки"),
            "txt" | "md" | "rtf" | "pdf" | "doc" | "docx" | "xls" | "xlsx" | "ppt" | "pptx"
            | "csv" | "odt" | "ods" | "odp" | "json" | "xml" | "html" | "htm" => (2, "Документы"),
            "png" | "jpg" | "jpeg" | "gif" | "bmp" | "webp" | "tif" | "tiff" | "heic" | "heif"
            | "svg" => (3, "Изображения"),
            "mp4" | "mkv" | "mov" | "avi" | "wmv" | "webm" | "m4v" | "flv" => (4, "Видео"),
            "mp3" | "wav" | "flac" | "aac" | "m4a" | "ogg" | "wma" => (5, "Аудио"),
            "zip" | "7z" | "rar" | "tar" | "gz" | "bz2" | "xz" | "cab" | "iso" => (6, "Архивы"),
            _ => (7, "Другое"),
        }
    }
    pub fn stacks(self, entries: &[Entry]) -> Stacks {
        let mut out = BTreeMap::new();
        let today = Local::now().date_naive();
        for entry in entries {
            out.entry(self.category(entry, today))
                .or_insert_with(Vec::new)
                .push(entry.clone());
        }
        out.into_iter()
            .map(|(key, rows)| (key, Arc::new(rows)))
            .collect()
    }
}

#[derive(Default)]
pub(super) struct Trail {
    pub options: super::stacks::Options,
    pub options_changed: bool,
    pub loose: Arc<Vec<Entry>>,
    pub stack: Vec<Tab>,
    pub filter: Option<Category>,
    pub selected: HashSet<PathBuf>,
    pub group: Groups,
    pub explore: bool,
    pub last_sort: Option<(Sort, bool)>,
    pub viewed: Weak<Vec<Entry>>,
    pub stacks: Stacks,
    pub stack_kind: Groups,
    pub stack_day: Option<NaiveDate>,
}
impl Trail {
    /// Recompute derived groups only when the folder, grouping or local date changes.
    pub fn sync(&mut self, rows: &Arc<Vec<Entry>>, root: bool) {
        let group = if root { self.group } else { Groups::None };
        let day =
            matches!(group, Groups::Date | Groups::Created).then(|| Local::now().date_naive());
        if self.stack_kind == group
            && self.stack_day == day
            && self
                .viewed
                .upgrade()
                .is_some_and(|old| Arc::ptr_eq(&old, rows))
        {
            return;
        }
        self.viewed = Arc::downgrade(rows);
        self.stack_kind = group;
        self.stack_day = day;
        (self.stacks, self.loose) = if group == Groups::None {
            Default::default()
        } else {
            self.options.build(group, rows)
        };
        if !self.selected.is_empty() {
            let visible = self
                .filter
                .and_then(|key| self.stacks.get(&key))
                .unwrap_or(rows);
            let available: HashSet<_> = visible.iter().map(|e| &e.path).collect();
            self.selected.retain(|p| available.contains(p));
        }
    }
    pub fn enter(&mut self, entry: &Entry) {
        self.stack.push(Tab::new(entry.path.clone()));
        self.last_sort = None;
        self.selected.clear();
        self.filter = None;
    }
    pub fn back(&mut self) {
        if self.filter.take().is_none() {
            self.stack.pop();
        }
        self.selected.clear();
    }
    pub fn select(&mut self, entry: &Entry, range: Option<&[Entry]>, ctrl: bool) {
        if !ctrl {
            self.selected.clear();
        }
        if let Some(range) = range {
            self.selected.extend(range.iter().map(|e| e.path.clone()));
        } else if !self.selected.insert(entry.path.clone()) {
            self.selected.remove(&entry.path);
        }
    }
    pub fn update(&mut self, root: &Tab) {
        if let Some(tab) = self.stack.last_mut() {
            tab.list = root.list;
            if self.last_sort != Some((root.sort, root.descending)) {
                tab.sort = if root.sort == Sort::Manual {
                    Sort::Name
                } else {
                    root.sort
                };
                tab.descending = root.descending;
                self.last_sort = Some((root.sort, root.descending));
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn stacked_folders_keep_the_original_root_and_sort() {
        let root = tempfile::tempdir().unwrap();
        std::fs::create_dir(root.path().join("nested")).unwrap();
        for name in ["note.md", "test.txt", "pic.jpg"] {
            std::fs::write(root.path().join(name), "file").unwrap();
        }
        let tab = Tab::new(root.path().into());
        let rows = tab.entries().unwrap();
        let groups = Groups::Type.stacks(&rows);
        assert_eq!(groups[&(2, "Документы")].len(), 2);
        assert_eq!(groups[&(3, "Изображения")].len(), 1);
        let mut nav = Trail::default();
        nav.select(&rows[0], None, false);
        nav.select(&rows[1], None, true);
        assert_eq!(nav.selected.len(), 2);
        nav.enter(&rows[0]);
        assert!(nav.selected.is_empty());
        assert_eq!(nav.stack[0].folder, root.path().join("nested"));
        assert_eq!(tab.folder, root.path());
        nav.back();
        assert!(nav.stack.is_empty());
        assert_eq!(Groups::Date.stacks(&rows).len(), 1);
    }
}
