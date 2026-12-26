//! Session-only folder trails and persistent stack choices. A trail never
//! changes the configured panel root, the organizer destination or search.
use crate::{
    library::Library,
    model::{Entry, Layout, Sort, Tab},
};
use std::path::Path;

fn replace_prefix(path: &mut PathBuf, old: &Path, new: &Path) {
    if let Ok(relative) = path.strip_prefix(old) {
        *path = if relative.as_os_str().is_empty() {
            new.to_owned()
        } else {
            new.join(relative)
        };
    }
}

impl super::FileView {
    /// Only confirmed, same-folder operations can retarget presentation data.
    /// Saved folder names can never drive a filesystem operation.
    pub(super) fn apply_rename(
        &mut self,
        layout: &mut Layout,
        lib: &mut Library,
        from: &Path,
        to: &Path,
    ) {
        if from.parent() != to.parent() {
            return;
        }
        let (Some(old), Some(new)) = (
            from.file_name().and_then(|n| n.to_str()),
            to.file_name().and_then(|n| n.to_str()),
        ) else {
            return;
        };
        for root in layout.panels.iter_mut().flat_map(|panel| &mut panel.tabs) {
            let Ok(relative) = from.strip_prefix(&root.folder) else {
                continue;
            };
            let Some(parent) = relative.parent() else {
                continue;
            };
            let in_root = parent.as_os_str().is_empty();
            if in_root {
                for path in &mut root.order {
                    replace_prefix(path, from, to);
                }
                if let Some(settings) = self.stack_settings.get_mut(&root.id) {
                    settings.rename(old, new);
                }
            }
            if let Some(trail) = self.trails.get_mut(&root.id) {
                if in_root {
                    trail.options.rename(old, new);
                }
                for tab in &mut trail.stack {
                    replace_prefix(&mut tab.folder, from, to);
                    for path in &mut tab.order {
                        replace_prefix(path, from, to);
                    }
                }
                trail.viewed = Default::default();
                lib.nested(root.id, None);
            }
            let Some(folders) = self.folders.get_mut(&root.id) else {
                continue;
            };
            let parent = parent.to_string_lossy().to_lowercase();
            if let Some(settings) = folders.get_mut(&parent) {
                for item in &mut settings.order {
                    if item.to_lowercase() == old.to_lowercase() {
                        *item = new.to_owned();
                    }
                }
                settings.options.rename(old, new);
            }
            let old_key = relative.to_string_lossy().to_lowercase();
            let new_key = Path::new(&parent).join(new.to_lowercase());
            let changed: Vec<_> = folders
                .keys()
                .filter(|key| Path::new(key).starts_with(&old_key))
                .cloned()
                .collect();
            for key in changed {
                if let Some(value) = folders.remove(&key) {
                    let mut path = PathBuf::from(&key);
                    replace_prefix(&mut path, Path::new(&old_key), &new_key);
                    folders.insert(path.to_string_lossy().into_owned(), value);
                }
            }
        }
    }
}

/// Store relative names rather than another absolute path. A restored layout
/// can change presentation but cannot redirect navigation outside the root.
#[derive(Serialize, Deserialize)]
pub(super) struct FolderView {
    sort: Sort,
    descending: bool,
    list: bool,
    order: Vec<String>,
    group: Groups,
    pub(super) options: super::stacks::Options,
}
impl FolderView {
    pub fn read(tab: &mut Tab, trail: &mut Trail, prior: Option<Self>, entering: bool) -> Self {
        let mut settings = prior.unwrap_or_else(|| Self {
            sort: tab.sort,
            descending: tab.descending,
            list: tab.list,
            order: Vec::new(),
            group: Groups::None,
            options: Default::default(),
        });
        if entering {
            tab.sort = settings.sort;
            tab.descending = settings.descending;
            tab.list = settings.list;
            tab.order = settings
                .order
                .iter()
                .filter(|s| super::operations::valid_name(s))
                .map(|s| tab.folder.join(s))
                .collect();
        }
        std::mem::swap(&mut trail.options, &mut settings.options);
        std::mem::swap(&mut trail.group, &mut settings.group);
        settings
    }
    pub fn capture(mut self, tab: &Tab, trail: &mut Trail) -> Self {
        self.sort = tab.sort;
        self.list = tab.list;
        self.descending = tab.descending;
        if self.order.len() != tab.order.len()
            || !self
                .order
                .iter()
                .zip(&tab.order)
                .all(|(name, path)| path.file_name() == Some(name.as_ref()))
        {
            self.order = tab
                .order
                .iter()
                .filter_map(|path| Some(path.file_name()?.to_str()?.to_owned()))
                .collect();
        }
        std::mem::swap(&mut trail.options, &mut self.options);
        std::mem::swap(&mut trail.group, &mut self.group);
        trail.options_changed = false;
        self
    }
}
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
    pub hover: super::popover::Hover,
    pub drop_stack: Option<Category>,
    pub route: Option<(u64, String)>,
    pub options: super::stacks::Options,
    pub options_changed: bool,
    pub stack_name: String,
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
    pub fn sync(&mut self, rows: &Arc<Vec<Entry>>, _root: bool) {
        let group = self.group;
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
        (self.stacks, self.loose) = if group == Groups::None && !self.options.manual() {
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
        if let Some(tab) = self.stack.last_mut()
            && self.last_sort.is_none()
        {
            tab.list = root.list;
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
