//! Read-only, opt-in conversion of DeskBox 1.6.5 WidgetLayoutStore, TodoWidgetStore and
//! QuickCaptureStore v1–4 (Tianyu Zhu, GPL-3.0-only). Keep the source profile,
//! item IDs, account settings and live Glide journal entirely separate.
use crate::model::Layout;
use chrono::{DateTime, Datelike, Local, Timelike};
use serde::Deserialize;
use serde_json::{Value, json};
use std::{
    collections::HashSet,
    fs::{self, File, OpenOptions},
    io::{ErrorKind, Read},
    os::windows::{
        ffi::OsStringExt,
        fs::{MetadataExt, OpenOptionsExt},
        io::AsRawHandle,
    },
    path::{Component, Path, PathBuf, Prefix},
};
use windows::Win32::{
    Foundation::HANDLE,
    Storage::FileSystem::{
        FILE_ATTRIBUTE_OFFLINE, FILE_ATTRIBUTE_REPARSE_POINT, FILE_FLAG_OPEN_REPARSE_POINT,
        FILE_SHARE_READ, GetFinalPathNameByHandleW,
    },
};

pub(crate) mod mixed;

const PER_STORE: u64 = 16 << 20;
const PER_IMPORT: u64 = 64 << 20;
const MAX_RECORDS: usize = 100_000;
const EXCLUDE: u32 = FILE_ATTRIBUTE_REPARSE_POINT.0 | FILE_ATTRIBUTE_OFFLINE.0;

#[derive(Deserialize)]
struct Store {
    version: Option<u32>,
    // recentItems contains clipboard captures. Never deserialize this field.
    items: Vec<Value>,
}

#[derive(PartialEq, Eq, Clone, Copy)]
enum Kind {
    Task,
    Note,
}

fn local(path: &Path, directory: bool) -> Result<bool, String> {
    match path.symlink_metadata() {
        Ok(meta) if meta.file_attributes() & EXCLUDE != 0 => {
            Err("Для импорта нужна локальная папка без ссылок и облачных заполнителей".into())
        }
        Ok(meta) => Ok(if directory {
            meta.is_dir()
        } else {
            meta.is_file()
        }),
        Err(e) if e.kind() == ErrorKind::NotFound => Ok(false),
        Err(e) => Err(format!("Не удалось проверить источник. {e}")),
    }
}

fn sources(root: &Path) -> Result<Vec<(PathBuf, Kind)>, String> {
    let mut result = Vec::new();
    let mut add = |path: PathBuf, kind: Kind| -> Result<(), String> {
        if local(&path, false)? {
            result.push((path, kind));
        }
        Ok(())
    };
    // The user may select either the data directory or a single store.
    add(root.join("todo.json"), Kind::Task)?;
    add(root.join("quick-capture.json"), Kind::Note)?;
    let capture = root.join("quick-capture");
    if local(&capture, true)? {
        add(capture.join("quick-capture.json"), Kind::Note)?;
    }
    let widgets = root.join("widgets");
    if local(&widgets, true)? {
        let children = fs::read_dir(widgets).map_err(|e| e.to_string())?;
        for (index, child) in children.enumerate() {
            if index >= 4096 {
                return Err("Слишком много виджетов. Выберите папку одного списка".into());
            }
            let dir = child.map_err(|e| e.to_string())?.path();
            if local(&dir, true)? {
                add(dir.join("todo.json"), Kind::Task)?;
            }
        }
    }
    if result.is_empty() {
        return Err("Нужна папка данных с widgets или quick-capture, либо папка одного списка с todo.json или quick-capture.json".into());
    }
    result.sort_by(|a, b| a.0.cmp(&b.0));
    Ok(result)
}

fn resolved(file: &File) -> Result<PathBuf, String> {
    let mut name = vec![0u16; 32768];
    // SAFETY: the file and output storage are live throughout the call.
    let len = unsafe {
        GetFinalPathNameByHandleW(HANDLE(file.as_raw_handle()), &mut name, Default::default())
    } as usize;
    if len == 0 || len >= name.len() {
        return Err("Не удалось подтвердить путь к данным".into());
    }
    Ok(std::ffi::OsString::from_wide(&name[..len]).into())
}

fn read_json<T: serde::de::DeserializeOwned>(
    path: &Path,
    remaining: &mut u64,
) -> Result<T, String> {
    // root was canonicalized before fixed components were appended. Recheck
    // the final opened handle, not a second lookup of the path.
    let file = OpenOptions::new()
        .read(true)
        .share_mode(FILE_SHARE_READ.0)
        .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT.0)
        .open(path)
        .map_err(|e| format!("Не удалось открыть хранилище. {e}"))?;
    let meta = file.metadata().map_err(|e| e.to_string())?;
    if !meta.is_file() || meta.file_attributes() & EXCLUDE != 0 || resolved(&file)? != path {
        return Err("Путь хранилища изменился. Выберите папку снова".into());
    }
    let max = (*remaining).min(PER_STORE);
    if meta.len() > max {
        return Err("Превышен размер импорта. До 16 МБ на файл и 64 МБ на папку".into());
    }
    let mut bytes = Vec::new();
    file.take(max + 1)
        .read_to_end(&mut bytes)
        .map_err(|e| e.to_string())?;
    if bytes.len() as u64 > max {
        return Err("Файл вырос во время импорта".into());
    }
    *remaining -= bytes.len() as u64;
    serde_json::from_slice(bytes.strip_prefix(&[0xef, 0xbb, 0xbf]).unwrap_or(&bytes)).map_err(|e| {
        format!(
            "Неверный JSON в {}. Строка {}, столбец {}",
            path.file_name().unwrap_or_default().to_string_lossy(),
            e.line(),
            e.column()
        )
    })
}

fn load(path: &Path, remaining: &mut u64) -> Result<Store, String> {
    let parsed: Store = read_json(path, remaining)?;
    if parsed.version.is_some_and(|v| v > 4) {
        return Err("Версия хранилища новее поддерживаемой".into());
    }
    Ok(parsed)
}

fn text<'a>(v: &'a Value, key: &str) -> &'a str {
    v[key].as_str().unwrap_or_default()
}

fn task(v: &Value, version: u32) -> Result<Option<Value>, String> {
    let name = text(v, "text").trim();
    if name.is_empty() {
        return Ok(None);
    }
    let marker = [
        "red", "orange", "yellow", "green", "blue", "purple", "teal", "pink",
    ]
    .iter()
    .position(|color| color.eq_ignore_ascii_case(text(v, "colorMarker").trim()))
    .map_or(0, |index| index + 1);
    let due = v
        .get("dueDate")
        .filter(|s| !s.is_null())
        .map(|value| {
            DateTime::parse_from_rfc3339(value.as_str().unwrap_or_default())
                .map(|d| d.with_timezone(&Local))
                .map_err(|_| "Неверная дата задачи. Импорт остановлен")
        })
        .transpose()?;
    let day = due.map(|d| d.date_naive().to_string());
    let time = due
        .filter(|d| {
            // Legacy documents used 23:59 to mean all-day. v4 has an explicit flag.
            v["hasDueTime"].as_bool().unwrap_or_else(|| {
                let clock = (d.hour(), d.minute(), d.second());
                clock != (23, 59, 0) && !(version >= 4 && clock == (0, 0, 0))
            })
        })
        .map(|d| d.format("%H:%M").to_string());
    let recur = &v["recurrence"];
    let mode = if due.is_none() {
        "None"
    } else {
        match text(recur, "mode").to_ascii_lowercase().as_str() {
            "daily" => "Daily",
            "weekdays" => "Weekdays",
            "weekly" if recur["weekdayMask"] == 62 => "Weekdays",
            "weekly" => "Weekly",
            "monthly" => "Monthly",
            _ => "None",
        }
    };
    let anchor = DateTime::parse_from_rfc3339(text(recur, "anchorDueDate"))
        .ok()
        .map(|d| d.with_timezone(&Local).day())
        .or_else(|| due.map(|d| d.day()))
        .unwrap_or_default();
    let every = recur["intervalDays"]
        .as_u64()
        .filter(|n| mode == "Daily" && (2..=365).contains(n))
        .unwrap_or_default();
    let weekday_mask = if mode == "Weekly" {
        recur["weekdayMask"].as_i64().unwrap_or(0) & 127
    } else {
        0
    };
    let day_start = recur["dayStartHour"]
        .as_u64()
        .filter(|n| mode == "Daily" && *n < 24)
        .unwrap_or(0);
    let timestamp = |field: &str| {
        v[field]
            .as_str()
            .filter(|s| DateTime::parse_from_rfc3339(s).is_ok())
    };
    let steps: Vec<_> = v["steps"]
        .as_array()
        .into_iter()
        .flatten()
        .filter_map(|s| {
            let body = text(s, "text").trim();
            (!body.is_empty()).then_some((s["isCompleted"] == true, body))
        })
        .collect();
    let reminder = v["reminderOffsetMinutes"]
        .as_u64()
        .filter(|n| due.is_some() && *n <= 10080);
    let notified = !v["reminderLastNotifiedAt"].is_null()
        || (!v["reminderDismissedForDueDate"].is_null()
            && v["reminderDismissedForDueDate"] == v["dueDate"]);
    Ok(Some(json!({
        "text":name,"done":v["isCompleted"]==true,"important":v["isImportant"]==true,
        "date":day,"time":time,"repeat":mode,"every":every,"anchor":anchor,
        "weekday_mask":weekday_mask,"day_start_hour":day_start,
        "created_at":timestamp("createdAt"),"completed_at":timestamp("completedAt"),
        "reminder":reminder,"notified":notified,"marker":marker,"notes":text(v,"notes"),
        "steps":steps,"files":[]
    })))
}

fn note(v: &Value) -> Option<Value> {
    if v["isRecent"] == true
        || v["sourceKind"] == 1
        || text(v, "sourceKind").eq_ignore_ascii_case("Clipboard")
    {
        return None;
    }
    let title = text(v, "title").trim();
    let mut body = text(v, "body").replace('\0', "");
    let address = text(v, "url").trim();
    if !address.is_empty()
        && !body.contains(address)
        && let Ok(url) = url::Url::parse(address)
        && matches!(url.scheme(), "https" | "http")
        && url.username().is_empty()
        && url.password().is_none()
    {
        if !body.is_empty() {
            body.push_str("\n\n");
        }
        body.push_str(address);
    }
    if !title.is_empty()
        && body
            .lines()
            .next()
            .is_none_or(|s| s.trim_start_matches('#').trim() != title)
    {
        body = if body.trim().is_empty() {
            title.into()
        } else {
            format!("# {title}\n\n{body}")
        };
    }
    if body.trim().is_empty() {
        return None;
    }
    let appearance = ["", "paper", "stickyYellow", "rose", "mistBlue", "mint"]
        .into_iter()
        .enumerate()
        .find(|(index, name)| {
            v["appearancePreset"].as_u64() == Some(*index as u64)
                || v["appearancePreset"]
                    .as_str()
                    .is_some_and(|s| name.eq_ignore_ascii_case(s))
        })
        .map_or("", |(_, name)| name);
    let pin_order = v["pinnedSortOrder"]
        .as_u64()
        .filter(|n| v["isPinned"] == true && *n <= i32::MAX as u64);
    Some(
        json!({"body":body,"pinned":v["isPinned"]==true,"archived":!v["archivedAt"].is_null(),
                "pin_order":pin_order,"appearance":appearance,"files":[]}),
    )
}

// Compare the content, not foreign IDs. Retain local completion, pinned and
// reminder state on repeated imports, including old string-only notes.
fn key(v: &Value, kind: Kind) -> String {
    if kind == Kind::Note {
        return v
            .as_str()
            .unwrap_or_else(|| text(v, "body"))
            .trim()
            .replace("\r\n", "\n");
    }
    json!([
        text(v, "text").trim(),
        text(v, "date"),
        text(v, "time"),
        text(v, "notes"),
        v["steps"]
            .as_array()
            .into_iter()
            .flatten()
            .filter_map(|step| step[1].as_str())
            .collect::<Vec<_>>()
    ])
    .to_string()
}

pub fn merge(dir: &Path, layout: &mut Layout) -> Result<(usize, usize), String> {
    if !dir.is_absolute()
        || !matches!(dir.components().next(),Some(Component::Prefix(p))
        if matches!(p.kind(),Prefix::Disk(_)|Prefix::VerbatimDisk(_)))
        || !local(dir, true)?
    {
        return Err("Выберите локальную папку данных".into());
    }
    let root = dir.canonicalize().map_err(|e| e.to_string())?;
    let stores = sources(&root)?;
    let existing = |field: &str, kind: Kind| -> Result<HashSet<String>, String> {
        if !layout.extras.is_object() && !layout.extras.is_null() {
            return Err("Неверный формат записей Glide Rust".into());
        }
        match layout.extras.get(field) {
            None => Ok(HashSet::new()),
            Some(Value::Array(rows)) => Ok(rows.iter().map(|r| key(r, kind)).collect()),
            _ => Err("Существующие записи не удалось прочитать".into()),
        }
    };
    let mut known_tasks = existing("tasks", Kind::Task)?;
    let mut known_notes = existing("notes", Kind::Note)?;
    let (mut tasks, mut notes) = (Vec::new(), Vec::new());
    let mut remaining = PER_IMPORT;
    let mut left = MAX_RECORDS;
    for (path, kind) in stores {
        let mut store = load(&path, &mut remaining)?;
        left = left
            .checked_sub(store.items.len())
            .ok_or("Слишком много записей для одного импорта")?;
        store
            .items
            .sort_by_key(|item| item["sortOrder"].as_i64().unwrap_or_default());
        for row in store.items {
            if !row.is_object() || row["isDeleted"] == true {
                continue;
            }
            match kind {
                Kind::Task => {
                    if let Some(entry) = task(&row, store.version.unwrap_or(1))?
                        && known_tasks.insert(key(&entry, kind))
                    {
                        tasks.push(entry);
                    }
                }
                Kind::Note => {
                    if let Some(entry) = note(&row)
                        && known_notes.insert(key(&entry, kind))
                    {
                        notes.push(entry);
                    }
                }
            }
        }
    }
    // Do not mutate even the staging layout until every input is validated.
    let added = (tasks.len(), notes.len());
    for (field, rows) in [("tasks", tasks), ("notes", notes)] {
        if rows.is_empty() {
            continue;
        }
        if let Some(entries) = layout.extras[field].as_array_mut() {
            entries.extend(rows);
        } else {
            layout.extras[field] = Value::Array(rows);
        }
    }
    Ok(added)
}

#[cfg(test)]
mod mixed_tests;

#[cfg(test)]
mod tests {
    use super::*;
    use crate::extras::Extras;
    use chrono::TimeZone;
    #[test]
    fn reads_only_intended_stores_and_maps_journal_fields() {
        let tmp = tempfile::tempdir().unwrap();
        let root = tmp.path();
        let first = root.join("widgets/один");
        let other = root.join("widgets/два");
        let capture = root.join("quick-capture");
        for dir in [&first, &other, &capture] {
            fs::create_dir_all(dir).unwrap();
        }
        let local = Local
            .with_ymd_and_hms(2028, 3, 21, 14, 15, 0)
            .single()
            .unwrap()
            .to_rfc3339();
        let todos = json!({"version":4,"items":[
            {"text":"Скрыто","isDeleted":true},
            {"text":"Работа","isImportant":true,"colorMarker":"PURPLE","dueDate":local,"hasDueTime":true,
             "reminderOffsetMinutes":30,"steps":[{"text":"Один","isCompleted":true},{"text":"Два"}],
             "recurrence":{"mode":"daily","intervalDays":3},"notes":"Детали","attachments":[{"filePath":"Исключено"}],
             "externalId":"Исключено","password":"Исключено"}
        ]});
        fs::write(first.join("todo.json"), format!("\u{feff}{todos}")).unwrap();
        fs::write(other.join("todo.json"),json!({"version":4,"items":[{"text":"Готово","isCompleted":true,"dueDate":local,"hasDueTime":false,"reminderOffsetMinutes":-1}]}).to_string()).unwrap();
        fs::write(capture.join("quick-capture.json"),json!({
            "version":4, "mirrorFolderPath":"Исключено",
            "items":[{"title":"План","body":"- пункт","isPinned":true,"archivedAt":"2025-01-01T00:00:00Z"},
                {"body":"Исключено","sourceKind":"Clipboard"},{"body":"Исключено","sourceKind":1},
                {"body":"Исключено","isRecent":true},{"body":"Исключено","isDeleted":true},
                {"body":"Своё"},{"url":"https://example.org/"}],
            "recentItems":[{"body":"Исключено"}],
        }).to_string()).unwrap();
        fs::write(root.join("settings.json"), "not even JSON").unwrap();
        fs::write(root.join("clipboard.json"), "not even JSON").unwrap();
        let arbitrary = other.join("attachments");
        fs::create_dir(&arbitrary).unwrap();
        fs::write(arbitrary.join("todo.json"), "not a store").unwrap();
        let mut layout = Layout {
            extras: json!({"notes":["Своё"],"other":"остальное"}),
            ..Default::default()
        };
        let original = fs::read(first.join("todo.json")).unwrap();
        assert_eq!(merge(root, &mut layout).unwrap(), (2, 2));
        let loaded = Extras::new(&layout.extras).value();
        assert_eq!(loaded["notes"][0], "Своё");
        assert_eq!(loaded["notes"][1]["body"], "# План\n\n- пункт");
        assert_eq!(loaded["notes"][1]["pinned"], true);
        assert_eq!(loaded["notes"][1]["archived"], true);
        assert_eq!(loaded["notes"][2], "https://example.org/");
        let entries = loaded["tasks"].as_array().unwrap();
        let work = entries.iter().find(|row| row["text"] == "Работа").unwrap();
        assert_eq!(work["date"], "2028-03-21");
        assert_eq!(work["time"], "14:15");
        assert_eq!(work["reminder"], 30);
        assert_eq!(work["marker"], 6);
        assert_eq!(work["repeat"], "Daily");
        assert_eq!(work["every"], 3);
        assert_eq!(work["steps"], json!([[true, "Один"], [false, "Два"]]));
        let done = entries.iter().find(|row| row["text"] == "Готово").unwrap();
        assert!(done["time"].is_null() && done["reminder"].is_null() && done["done"] == true);
        assert_eq!(layout.extras["other"], "остальное");
        assert!(!layout.extras.to_string().contains("Исключено"));
        assert_eq!(merge(root, &mut layout).unwrap(), (0, 0));
        layout.extras = loaded;
        assert_eq!(merge(root, &mut layout).unwrap(), (0, 0));
        assert_eq!(original, fs::read(first.join("todo.json")).unwrap());
        assert_eq!(fs::read_dir(&first).unwrap().count(), 1);
    }
    #[test]
    fn malformed_future_or_unrelated_stores_never_partially_merge() {
        let root = tempfile::tempdir().unwrap();
        let mut layout = Layout::default();
        assert!(merge(root.path(), &mut layout).is_err());
        fs::write(
            root.path().join("quick-capture.json"),
            r#"{"items":[{"body":"Запись"}]}"#,
        )
        .unwrap();
        let todo = root.path().join("todo.json");
        for invalid in [
            r#"{"version":5,"items":[]}"#,
            "{",
            r#"{"items":[{"text":"срок","dueDate":"invalid"}]}"#,
        ] {
            fs::write(&todo, invalid).unwrap();
            assert!(merge(root.path(), &mut layout).is_err());
            assert_eq!(layout.extras, json!({}));
        }
        fs::write(&todo, r#"{"version":4,"items":[]}"#).unwrap();
        layout.extras = Value::Null;
        assert_eq!(merge(root.path(), &mut layout).unwrap(), (0, 1));
        assert_eq!(layout.extras["notes"][0]["body"], "Запись");
    }
}
