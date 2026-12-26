//! Per-tab stack behavior following FileStackOptionKinds and
//! WidgetStackGroupingService. Names refer to display groups, never folders.
use super::navigation::{Category, Groups, Stacks};
use crate::model::Entry;
use eframe::egui::{self, Ui};
use serde::{Deserialize, Serialize};
use std::{cmp::Reverse, collections::HashMap, sync::Arc};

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
    pub popup: bool,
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
            popup: true,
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
    pub fn title(&self, key: Category) -> &str {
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
