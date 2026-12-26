//! Only data domains chosen in the WebDAV form cross this boundary.
//! Local JSON and ZIP data do not pass through this projection.
use serde_json::Value;

const TASK_FIELDS: &[&str] = &[
    "text",
    "done",
    "created_at",
    "completed_at",
    "important",
    "date",
    "time",
    "repeat",
    "every",
    "weekday_mask",
    "day_start_hour",
    "snooze",
    "anchor",
    "reminder",
    "notified",
    "marker",
    "notes",
    "steps",
    "series",
    "generated_date",
    "generated",
];
const NOTE_FIELDS: &[&str] = &["body", "appearance", "pinned", "pin_order", "archived"];

fn project(v: &mut Value, allowed: &[&str]) {
    if let Some(map) = v.as_object_mut() {
        map.retain(|key, _| allowed.contains(&key.as_str()));
    }
}

/// Schema validation of all retained values, including step pairs, is done
/// before encoding or committing. Do not let an unknown key become data.
fn journal_entry(item: &mut Value, notes: bool) {
    if notes {
        // Some legacy records used text before rich notes were introduced.
        if let Some(map) = item.as_object_mut()
            && !map.contains_key("body")
            && let Some(Value::String(s)) = map.remove("text")
        {
            map.insert("body".into(), Value::String(s));
        }
        project(item, NOTE_FIELDS);
        // write_notes serializes notes without metadata as strings. Use the
        // same representation when the only extra field was a local file.
        if let Some(body) = item.get("body").and_then(Value::as_str)
            && item.get("pinned").is_none_or(|v| v == false)
            && item.get("archived").is_none_or(|v| v == false)
            && item.get("appearance").is_none_or(|v| v == "")
            && item["pin_order"].is_null()
        {
            *item = Value::String(body.into());
        }
    } else {
        project(item, TASK_FIELDS);
    }
}

pub(super) fn scrub(value: &mut Value, domain: &str) -> Result<(), String> {
    if domain == "studio" {
        // Author-defined manifest, recipe, state and rows are intentionally
        // part of a selected Studio backup. Host grants and unknown envelope
        // fields are never part of it.
        project(value, &["active", "library"]);
        if value.get("active").is_some_and(|v| !v.is_u64()) {
            return Err("В копии указан неверный номер виджета.".into());
        }
        let library = value["library"]
            .as_array_mut()
            .ok_or("Проверьте библиотеку Студии.")?;
        for item in library {
            project(item, &["instance", "recipe", "manifest", "run"]);
            if !item["manifest"].is_object()
                || item.get("instance").is_some_and(|v| !v.is_string())
                || item
                    .get("recipe")
                    .is_some_and(|v| !(v.is_null() || v.is_object()))
            {
                return Err(
                    "В Студии есть неподдерживаемый виджет. Сохраните его локально.".into(),
                );
            }
            if let Some(run) = item.get_mut("run") {
                if !run.is_object() {
                    return Err("Виджет содержит неверный формат данных.".into());
                }
                project(run, &["state", "settings", "rows", "serial", "rhythm"]);
            }
        }
    } else {
        let notes = domain == "notes";
        let rows = value.as_array_mut().ok_or("Проверьте формат журнала.")?;
        for row in rows {
            journal_entry(row, notes);
            let text = if notes {
                row.as_str().or_else(|| row["body"].as_str())
            } else {
                row["text"].as_str()
            };
            if text.is_none() {
                return Err(
                    "В копии есть неполная запись. Проверьте текст задачи или заметки.".into(),
                );
            }
        }
    }
    Ok(())
}

pub(super) fn identity(item: &Value, domain: &str) -> String {
    let mut value = item.clone();
    journal_entry(&mut value, domain == "notes");
    value.to_string()
}

pub(super) fn has_entries(data: &Value, key: &str) -> bool {
    data.pointer(key)
        .and_then(Value::as_array)
        .is_some_and(|items| !items.is_empty())
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;
    #[test]
    fn widget_envelope_preserves_authored_content_without_unknown_host_fields() {
        let mut data = json!({"active":0,"path":"PRIVATE","library":[{"instance":"a","secret":"PRIVATE",
            "manifest":{"name":"Часы"},"run":{"state":{"title":"Пример"},"credentials":"PRIVATE"}}]});
        scrub(&mut data, "studio").unwrap();
        assert!(!data.to_string().contains("PRIVATE"));
        assert_eq!(data["library"][0]["manifest"]["name"], "Часы");
        assert_eq!(data["library"][0]["run"]["state"]["title"], "Пример");
    }
}
