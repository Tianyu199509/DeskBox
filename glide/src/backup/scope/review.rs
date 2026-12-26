//! Freeze the viewed records until confirmation. Unselected data can keep
//! changing in a different window without losing the edits.
use super::{Layout, Scope, cloud};
use eframe::egui::Ui;
use serde_json::{Value, json};
use std::collections::HashMap;

pub(super) struct Review {
    scope: Scope,
    before: Value,
    differences: Vec<(String, usize, usize)>,
}
fn selected(scope: Scope) -> [(bool, &'static str); 5] {
    [
        (scope.tasks, "tasks"),
        (scope.tasks, "manual_task_order"),
        (scope.notes, "notes"),
        (scope.notes, "selected"),
        (scope.widgets, "studio"),
    ]
}
impl Review {
    pub(super) fn new(scope: Scope, local: &Layout, incoming: &Layout, cloud: bool) -> Self {
        let mut before = json!({});
        for (enabled, key) in selected(scope) {
            if enabled {
                before[key] = local.extras[key].clone();
            }
        }
        if scope.style {
            before["dark"] = json!(local.dark);
            before["icon_size"] = json!(local.icon_size);
        }
        let mut differences = vec![];
        for (enabled, key, label) in [
            (scope.tasks, "tasks", "Задачи"),
            (scope.notes, "notes", "Заметки"),
        ] {
            if !enabled {
                continue;
            }
            let original = local.extras[key].as_array().into_iter().flatten();
            let mut remaining = HashMap::<String, usize>::new();
            let mut kept = HashMap::<&str, usize>::new();
            let id = |row: &Value| {
                if cloud {
                    cloud::identity(row, key)
                } else {
                    row.to_string()
                }
            };
            for row in incoming.extras[key].as_array().into_iter().flatten() {
                *remaining.entry(id(row)).or_default() += 1;
                if !cloud {
                    for file in row["files"]
                        .as_array()
                        .into_iter()
                        .flatten()
                        .filter_map(Value::as_str)
                    {
                        *kept.entry(file).or_default() += 1;
                    }
                }
            }
            let (mut removed, mut lost) = (0, 0);
            for row in original {
                let count = remaining.entry(id(row)).or_default();
                if *count > 0 {
                    *count -= 1
                } else {
                    removed += 1
                }
                for file in row["files"]
                    .as_array()
                    .into_iter()
                    .flatten()
                    .filter_map(Value::as_str)
                {
                    let count = kept.entry(file).or_default();
                    if *count > 0 { *count -= 1 } else { lost += 1 }
                }
            }
            differences.push((label.to_owned(), removed, lost));
        }
        Self {
            scope,
            before,
            differences,
        }
    }
    pub(super) fn matches(&self, scope: Scope, local: &Layout) -> bool {
        scope == self.scope
            && selected(scope)
                .iter()
                .all(|(active, k)| !*active || self.before[*k] == local.extras[*k])
            && (!scope.style
                || (self.before["dark"] == local.dark
                    && self.before["icon_size"] == json!(local.icon_size)))
    }
    pub(super) fn ui(&self, ui: &mut Ui) {
        for (label, removed, lost) in &self.differences {
            if *removed > 0 || *lost > 0 {
                ui.colored_label(ui.visuals().warn_fg_color,format!("{label} · изменятся или исчезнут местные записи — {removed}. Исчезнут ссылки на файлы — {lost}."));
            }
        }
    }
}
