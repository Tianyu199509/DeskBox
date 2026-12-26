//! Per-tab stack behavior following FileStackOptionKinds and
//! WidgetStackGroupingService. Names refer to display groups, never folders.
use super::navigation::{Category, Groups, Stacks};
use crate::model::Entry;
use eframe::egui::{self, Ui};
use serde::{Deserialize, Serialize};
use std::{
    cmp::Reverse,
    collections::{HashMap, HashSet},
    path::{Path, PathBuf},
    sync::Arc,
};

#[derive(Clone, Serialize, Deserialize, PartialEq, Eq)]
struct Manual {
    name: String,
    // Only leaf names are saved. Resolve against the enumerated rows, never
    // by opening arbitrary paths from an imported layout.
    files: Vec<String>,
}
const MANUAL: &str = "Вручную";
const MAX_STACKS: usize = 128;
// Keep a snapshot until confirmation. A changed or removed stack must not
// receive a delayed copy just because a new stack reused its index.
pub(super) struct Target {
    pub root: u64,
    pub relative: Option<String>,
    folder: PathBuf,
    index: usize,
    snapshot: Manual,
}
impl Target {
    pub fn title(&self) -> &str {
        &self.snapshot.name
    }
}
fn leaf(path: &Path) -> Option<String> {
    path.file_name()?.to_str().map(str::to_owned)
}

#[derive(Default, Clone, Serialize, Deserialize, PartialEq, Eq)]
struct Rule {
    name: String,
    extensions: String,
}
#[derive(Default, Clone, Copy, Serialize, Deserialize, PartialEq, Eq)]
enum SortBy {
    #[default]
    Tab,
    Name,
    Created,
    Changed,
}
#[derive(Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(default)]
pub(super) struct Options {
    manual: Vec<Manual>,
    pub popup: bool,
    pub separate: bool,
    pub neutral: bool,
    pub columns: usize,
    threshold: usize,
    order: SortBy,
    rules: Vec<Rule>,
    other: bool,
}
impl Default for Options {
    fn default() -> Self {
        Self {
            manual: Vec::new(),
            popup: true,
            separate: true,
            neutral: false,
            columns: 0,
            threshold: 3,
            order: SortBy::Tab,
            rules: vec![],
            other: false,
        }
    }
}

const LOOSE: Category = (255, "");
const OTHER: Category = (254, "Другое");
impl Options {
    pub fn rename(&mut self, old: &str, new: &str) {
        let old = old.to_lowercase();
        for item in self.manual.iter_mut().flat_map(|group| &mut group.files) {
            if item.to_lowercase() == old {
                *item = new.to_owned();
            }
        }
    }
    pub fn target(
        &self,
        tab: &crate::model::Tab,
        trail: &super::Trail,
        key: Option<Category>,
    ) -> Option<Target> {
        self.snapshot(
            trail.route.as_ref().map_or(tab.id, |(root, _)| *root),
            trail.route.as_ref().map(|(_, key)| key.as_str()),
            &tab.folder,
            key,
        )
    }
    pub fn snapshot(
        &self,
        root: u64,
        relative: Option<&str>,
        folder: &Path,
        key: Option<Category>,
    ) -> Option<Target> {
        let key = key.filter(|&k| self.is_manual(k))?;
        let index = key.0 as usize;
        Some(Target {
            root,
            relative: relative.map(str::to_owned),
            folder: folder.to_owned(),
            index,
            snapshot: self.manual[index].clone(),
        })
    }
    pub fn unchanged(&self, target: &Target) -> bool {
        self.manual.get(target.index) == Some(&target.snapshot)
    }
    pub fn membership(&mut self, target: &Target, paths: &[PathBuf], detach: bool) -> bool {
        if !self.unchanged(target)
            || paths.is_empty()
            || paths
                .iter()
                .any(|path| path.parent() != Some(&target.folder))
        {
            return false;
        }
        if detach {
            let keys: HashSet<_> = paths
                .iter()
                .filter_map(|path| leaf(path).map(|s| s.to_lowercase()))
                .collect();
            if keys.len() != paths.len()
                || !keys.iter().all(|item| {
                    target
                        .snapshot
                        .files
                        .iter()
                        .any(|s| s.to_lowercase() == *item)
                })
            {
                return false;
            }
            self.unassign(&keys);
            true
        } else {
            self.group(paths, Some(target.index), "")
        }
    }
    pub fn append_confirmed(
        &mut self,
        target: &Target,
        receipts: &[super::operations::Receipt],
    ) -> bool {
        if self.manual.get(target.index) != Some(&target.snapshot) {
            return false;
        }
        let files: Vec<_> = receipts
            .iter()
            .filter(|item| {
                item.source.is_none() && item.output.parent() == Some(target.folder.as_path())
            })
            .map(|item| item.output.clone())
            .collect();
        self.group(&files, Some(target.index), "")
    }
    pub fn manual(&self) -> bool {
        !self.manual.is_empty()
    }
    pub fn is_manual(&self, key: Category) -> bool {
        key.1 == MANUAL && (key.0 as usize) < self.manual.len()
    }
    fn unassign(&mut self, names: &HashSet<String>) {
        for group in &mut self.manual {
            group
                .files
                .retain(|name| !names.contains(&name.to_lowercase()));
        }
        self.manual.retain(|group| group.files.len() >= 2);
    }
    fn group(&mut self, paths: &[PathBuf], existing: Option<usize>, name: &str) -> bool {
        let Some(files) = paths
            .iter()
            .map(|path| leaf(path))
            .collect::<Option<Vec<_>>>()
        else {
            return false;
        };
        let keys: HashSet<_> = files.iter().map(|name| name.to_lowercase()).collect();
        if files.len() != keys.len() || files.is_empty() || files.len() > 4096 {
            return false;
        }
        let mut stack = if let Some(index) = existing {
            if index >= self.manual.len() || self.manual[index].files.len() + files.len() > 4096 {
                return false;
            }
            self.manual.remove(index)
        } else {
            if files.len() < 2 || self.manual.len() >= MAX_STACKS || name.trim().is_empty() {
                return false;
            }
            Manual {
                name: name.trim().to_owned(),
                files: Vec::new(),
            }
        };
        self.unassign(&keys);
        stack
            .files
            .retain(|file| !keys.contains(&file.to_lowercase()));
        stack.files.extend(files);
        let index = existing.unwrap_or(self.manual.len()).min(self.manual.len());
        self.manual.insert(index, stack);
        true
    }
    pub fn menu(
        &mut self,
        ui: &mut Ui,
        paths: &[PathBuf],
        key: Option<Category>,
        draft: &mut String,
    ) -> bool {
        if paths.is_empty() {
            return false;
        }
        let mut changed = false;
        if paths.len() >= 2 && self.manual.len() < MAX_STACKS {
            ui.menu_button("Собрать в стопку", |ui| {
                ui.add(
                    egui::TextEdit::singleline(draft)
                        .char_limit(80)
                        .hint_text("Название стопки"),
                );
                if ui
                    .add_enabled(!draft.trim().is_empty(), egui::Button::new("Создать"))
                    .clicked()
                {
                    changed = self.group(paths, None, draft);
                    if changed {
                        draft.clear();
                        ui.close();
                    }
                }
            });
        }
        if !self.manual.is_empty() {
            if key.is_some_and(|k| self.is_manual(k)) && ui.button("Вынуть из стопки").clicked()
            {
                self.unassign(
                    &paths
                        .iter()
                        .filter_map(|path| leaf(path).map(|name| name.to_lowercase()))
                        .collect(),
                );
                changed = true;
                ui.close();
            }
            ui.menu_button("Добавить в стопку", |ui| {
                let mut target = None;
                for (index, stack) in self.manual.iter().enumerate().take(MAX_STACKS) {
                    if key != Some((index as u8, MANUAL)) && ui.button(&stack.name).clicked() {
                        target = Some(index);
                    }
                }
                if let Some(index) = target {
                    changed = self.group(paths, Some(index), "");
                    ui.close();
                }
            });
        }
        changed
    }
    pub fn manage(&mut self, ui: &mut Ui, key: Category) -> bool {
        if !self.is_manual(key) {
            return false;
        }
        let index = key.0 as usize;
        let edited = ui
            .add(
                egui::TextEdit::singleline(&mut self.manual[index].name)
                    .char_limit(80)
                    .hint_text("Название стопки"),
            )
            .changed();
        if ui
            .button("Расформировать стопку")
            .on_hover_text("Файлы останутся в этой папке")
            .clicked()
        {
            self.manual.remove(index);
            ui.close();
            return true;
        }
        edited
    }
    pub fn reorder(&mut self, key: Category, from: &Path, to: &Path) -> bool {
        if !self.is_manual(key) || from == to {
            return false;
        }
        let members = &mut self.manual[key.0 as usize].files;
        let find = |path: &Path| {
            let name = leaf(path)?.to_lowercase();
            members.iter().position(|file| file.to_lowercase() == name)
        };
        let (Some(source), Some(target)) = (find(from), find(to)) else {
            return false;
        };
        let file = members.remove(source);
        members.insert(target, file);
        true
    }
    pub fn title(&self, key: Category) -> &str {
        if self.is_manual(key) {
            let label = self.manual[key.0 as usize].name.trim();
            return if label.is_empty() {
                "Стопка"
            } else {
                label
            };
        }
        if key.1.is_empty()
            && let Some(rule) = self.rules.get(key.0 as usize)
        {
            if rule.name.trim().is_empty() {
                return rule.extensions.trim();
            }
            return rule.name.trim();
        }
        key.1
    }
    fn custom(&self, entries: &[Entry]) -> Stacks {
        let mut lookup = HashMap::new();
        for (index, rule) in self.rules.iter().take(32).enumerate() {
            for ext in rule
                .extensions
                .split(|c: char| c.is_whitespace() || ",;".contains(c))
                .map(|t| t.trim_start_matches(['*', '.']))
                .filter(|s| !s.is_empty())
                .take(64)
            {
                lookup
                    .entry(ext.to_lowercase())
                    .or_insert((index as u8, ""));
            }
        }
        let fallback = if self.other { OTHER } else { LOOSE };
        let mut stacks = Stacks::new();
        for item in entries {
            let key = (!item.is_dir)
                .then(|| item.path.extension()?.to_str())
                .flatten()
                .and_then(|ext| lookup.get(&ext.to_lowercase()))
                .copied()
                .unwrap_or(fallback);
            Arc::make_mut(stacks.entry(key).or_default()).push(item.clone());
        }
        stacks
    }
    pub fn build(&self, kind: Groups, rows: &[Entry]) -> (Stacks, Arc<Vec<Entry>>) {
        let mut manual = Stacks::new();
        let mut claimed = HashSet::new();
        let mut unused = vec![];
        let rows = if self.manual.is_empty() {
            rows
        } else {
            let lookup: HashMap<_, _> = rows
                .iter()
                .filter_map(|item| Some((leaf(&item.path)?.to_lowercase(), item)))
                .collect();
            for (i, stack) in self.manual.iter().take(MAX_STACKS).enumerate() {
                let mut members = Vec::new();
                let mut seen = HashSet::new();
                for item in stack
                    .files
                    .iter()
                    .take(4096)
                    .filter_map(|name| lookup.get(&name.to_lowercase()).copied())
                {
                    if !claimed.contains(&item.path) && seen.insert(&item.path) {
                        members.push(item.clone());
                    }
                }
                if members.len() >= 2 {
                    claimed.extend(seen);
                    manual.insert((i as u8, MANUAL), Arc::new(members));
                }
            }
            unused.extend(
                rows.iter()
                    .filter(|item| !claimed.contains(&item.path))
                    .cloned(),
            );
            &unused[..]
        };
        if kind == Groups::None {
            return (manual, Arc::new(rows.to_vec()));
        }
        let mut grouped = if kind == Groups::Custom {
            self.custom(rows)
        } else {
            kind.stacks(rows)
        };
        let mut loose = Vec::new();
        let threshold = self.threshold.clamp(1, 5);
        grouped.retain(|key, entries| {
            if *key == LOOSE || entries.len() < threshold {
                loose.append(Arc::make_mut(entries));
                return false;
            }
            let items = Arc::make_mut(entries);
            match self.order {
                SortBy::Tab => (),
                SortBy::Name => items.sort_by_cached_key(|item| item.name.to_lowercase()),
                SortBy::Created => items.sort_by_key(|item| Reverse(item.created)),
                SortBy::Changed => items.sort_by_key(|item| Reverse(item.modified)),
            }
            true
        });
        if !loose.is_empty() {
            let positions: HashMap<_, _> = rows
                .iter()
                .enumerate()
                .map(|(i, item)| (&item.path, i))
                .collect();
            loose.sort_by_key(|item| positions[&item.path]);
        }
        grouped.extend(manual);
        (grouped, Arc::new(loose))
    }
    pub fn edit(&mut self, ui: &mut Ui, kind: &mut Groups) -> bool {
        let old = self.clone();
        let before = *kind;
        self.rules.truncate(32);
        ui.set_width(282.);
        ui.horizontal(|ui| {
            ui.label("Минимум");
            for count in [1, 2, 3, 5] {
                ui.selectable_value(&mut self.threshold, count, count.to_string());
            }
        });
        ui.horizontal(|ui| {
            ui.label("Открывать");
            ui.selectable_value(&mut self.popup, true, "В окне");
            ui.selectable_value(&mut self.popup, false, "В панели");
        });
        if self.popup {
            ui.checkbox(&mut self.separate, "Отдельное окно у стопки");
            ui.horizontal(|ui| {
                for (count, title) in [(0, "Авто"), (3, "3 × 3"), (5, "5 × 5")] {
                    ui.selectable_value(&mut self.columns, count, title);
                }
                ui.checkbox(&mut self.neutral, "Нейтрально");
            });
        }
        ui.weak("Порядок внутри стопки");
        ui.horizontal_wrapped(|ui| {
            for (key, title) in [
                (SortBy::Tab, "Как во вкладке"),
                (SortBy::Name, "Имя"),
                (SortBy::Created, "Создание"),
                (SortBy::Changed, "Изменение"),
            ] {
                ui.selectable_value(&mut self.order, key, title);
            }
        });
        ui.separator();
        ui.selectable_value(kind, Groups::Custom, "Свои стопки по расширениям");
        if *kind == Groups::Custom {
            ui.weak("Сначала применяется верхнее правило.");
            let mut remove = None;
            let mut up = None;
            egui::ScrollArea::vertical()
                .max_height(150.)
                .show(ui, |ui| {
                    for (i, rule) in self.rules.iter_mut().enumerate() {
                        ui.push_id(i, |ui| {
                            ui.horizontal(|ui| {
                                ui.add(
                                    egui::TextEdit::singleline(&mut rule.name)
                                        .desired_width(78.)
                                        .char_limit(80)
                                        .hint_text("Название"),
                                );
                                ui.add(
                                    egui::TextEdit::singleline(&mut rule.extensions)
                                        .desired_width(100.)
                                        .char_limit(512)
                                        .hint_text("pdf docx"),
                                );
                                if ui.add_enabled(i > 0, egui::Button::new("↑")).clicked() {
                                    up = Some(i);
                                }
                                if ui.button("×").on_hover_text("Убрать правило").clicked()
                                {
                                    remove = Some(i);
                                }
                            });
                        });
                    }
                });
            if let Some(i) = remove {
                self.rules.remove(i);
            } else if let Some(i) = up {
                self.rules.swap(i, i - 1);
            }
            if self.rules.len() < 32 && ui.button("+ Правило").clicked() {
                self.rules.push(Rule::default());
            }
            ui.checkbox(&mut self.other, "Остальные в стопку «Другое»");
        }
        *kind != before || *self != old
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn interpanel_membership_changes_only_the_confirmed_group_and_never_the_disk() {
        let dir = tempfile::tempdir().unwrap();
        let folder = dir.path();
        let path = folder.join("a");
        std::fs::write(&path, b"original").unwrap();
        let mut options: Options = serde_json::from_value(serde_json::json!({
            "manual": [
                {"name":"Слева","files":["a","b","c"]},
                {"name":"Справа","files":["d","e"]}
            ]
        }))
        .unwrap();
        let key = Some((1, MANUAL));
        let target = options.snapshot(11, Some("путь"), folder, key).unwrap();
        assert!(!options.membership(&target, &[folder.join("посторонняя/a")], false));
        assert!(!options.membership(&target, std::slice::from_ref(&path), true));
        assert!(options.membership(&target, std::slice::from_ref(&path), false));
        assert_eq!(options.manual[0].files, ["b", "c"]);
        assert_eq!(options.manual[1].files, ["d", "e", "a"]);
        assert!(!options.membership(&target, &[folder.join("d")], true));
        let current = options.snapshot(11, Some("путь"), folder, key).unwrap();
        assert!(options.membership(&current, std::slice::from_ref(&path), true));
        assert_eq!(options.manual[1].files, ["d", "e"]);
        assert_eq!(std::fs::read(path).unwrap(), b"original");
        assert_eq!(std::fs::read_dir(folder).unwrap().count(), 1);
    }

    #[test]
    fn parity_manual_stack_preserves_member_order_and_is_independent_of_auto_sort() {
        let value = serde_json::json!({"manual":[{"name":"Проект","files":["с.pdf","а.txt"]}]});
        let options: Options = serde_json::from_value(value).unwrap();
        let rows = |names: &[&str]| {
            names
                .iter()
                .map(|name| Entry {
                    path: std::path::Path::new("пример").join(name),
                    name: (*name).into(),
                    size: 5,
                    created: 1,
                    modified: 1,
                    is_dir: false,
                })
                .collect::<Vec<_>>()
        };
        for (names, expected) in [
            (vec!["а.txt", "б.txt", "с.pdf"], vec!["б.txt"]),
            (
                vec!["д.md", "а.txt", "с.pdf", "б.txt"],
                vec!["д.md", "б.txt"],
            ),
        ] {
            let items = rows(&names);
            let (groups, loose) = options.build(Groups::None, &items);
            assert_eq!(groups.len(), 1);
            let (&key, entries) = groups.first_key_value().unwrap();
            assert_eq!(options.title(key), "Проект");
            assert_eq!(
                entries.iter().map(|e| &*e.name).collect::<Vec<_>>(),
                ["с.pdf", "а.txt"]
            );
            assert_eq!(loose.iter().map(|e| &*e.name).collect::<Vec<_>>(), expected);
        }
        let (groups, loose) = options.build(Groups::None, &rows(&["б.txt", "с.pdf"]));
        assert!(groups.is_empty());
        assert_eq!(loose.len(), 2);
    }

    #[test]
    fn parity_manual_members_do_not_appear_in_automatic_stacks_or_twice() {
        let options: Options = serde_json::from_value(serde_json::json!({
            "threshold":2,
            "manual":[{"name":"Выбор","files":["a.txt","b.txt","a.txt"]},
                {"name":"Ещё","files":["a.txt","c.txt","../d.txt"]}]
        }))
        .unwrap();
        let rows: Vec<_> = ["a.txt", "b.txt", "c.txt", "d.txt", "e.txt"]
            .into_iter()
            .map(|name| Entry {
                path: name.into(),
                name: name.to_string(),
                size: 1,
                created: 0,
                modified: 0,
                is_dir: false,
            })
            .collect();
        let (groups, loose) = options.build(Groups::Type, &rows);
        assert_eq!(groups.len(), 2);
        assert_eq!(groups[&(2, "Документы")].len(), 3);
        assert!(loose.is_empty());
        let mut names: Vec<_> = groups
            .values()
            .flat_map(|members| members.iter().map(|entry| &*entry.name))
            .collect();
        names.sort();
        assert_eq!(names, ["a.txt", "b.txt", "c.txt", "d.txt", "e.txt"]);
    }

    #[test]
    fn custom_groups_apply_first_match_and_keep_unmatched_visible() {
        let rows: Vec<_> = ["x.JPG", "a.png", "z.jpg", "file.txt", "other.mp4"]
            .into_iter()
            .map(|name| Entry {
                path: name.into(),
                name: name.into(),
                size: 2,
                created: 0,
                modified: 0,
                is_dir: false,
            })
            .collect();
        let mut opts = Options {
            rules: vec![
                Rule {
                    name: "Фото".into(),
                    extensions: "*.jpg, .PNG".into(),
                },
                Rule {
                    name: "Конфликт".into(),
                    extensions: "jpg txt".into(),
                },
            ],
            order: SortBy::Name,
            ..Default::default()
        };
        let (groups, loose) = opts.build(Groups::Custom, &rows);
        assert_eq!(groups.len(), 1);
        assert_eq!(groups[&(0, "")][0].name, "a.png");
        assert_eq!(loose.len(), 2);
        assert_eq!(loose[0].name, "file.txt");
        opts.other = true;
        opts.threshold = 1;
        let (groups, loose) = opts.build(Groups::Custom, &rows);
        assert!(loose.is_empty());
        assert_eq!(groups[&OTHER][0].name, "other.mp4");
    }
}
