//! Read only the three stores defined by DeskBox. Never take a file name
//! or a directory from widget metadata, attachments or a script.
use super::*;
use crate::files::operations::valid_name;

pub(super) fn drive_path(path: &Path, verbatim: bool) -> bool {
    path.is_absolute()
        && matches!(path.components().next(), Some(Component::Prefix(p))
        if matches!(p.kind(), Prefix::Disk(_)) || (verbatim && matches!(p.kind(),Prefix::VerbatimDisk(_))))
        && path.components().skip(1).all(|c| match c {
            Component::RootDir => true,
            Component::Normal(s) => s.to_str().is_some_and(valid_name),
            _ => false,
        })
}

// Probe only a user-selected source or folders explicitly approved in the preview.
// Do not traverse mapped network drives, reparse points or cloud placeholders.
pub(super) fn check_local(path: &Path, directory: bool) -> Result<(), String> {
    if !drive_path(path, !directory) {
        return Err("Нужен абсолютный путь на локальном диске".into());
    }
    let Some(Component::Prefix(prefix)) = path.components().next() else {
        unreachable!()
    };
    let (Prefix::Disk(letter) | Prefix::VerbatimDisk(letter)) = prefix.kind() else {
        unreachable!()
    };
    let drive = [u16::from(letter), 58, 92, 0];
    // SAFETY: drive is a NUL-terminated drive root for the duration of the call.
    if !matches!(
        unsafe { windows_sys::Win32::Storage::FileSystem::GetDriveTypeW(drive.as_ptr()) },
        2 | 3
    ) {
        return Err("Нужен локальный диск".into());
    }
    let mut current = PathBuf::new();
    for c in path.components() {
        current.push(c);
        if matches!(c, Component::Normal(_)) && !local(&current, directory || current != path)? {
            return Err("Папка или файл недоступны на этом компьютере".into());
        }
    }
    Ok(())
}

pub(super) struct Source {
    root: PathBuf,
    remaining: u64,
    left: usize,
}
impl Source {
    pub fn open(path: &Path) -> Result<(Self, Value), String> {
        check_local(path, false)?;
        let path = path
            .canonicalize()
            .map_err(|_| "Не удалось проверить файл раскладки")?;
        if !drive_path(&path, true) {
            return Err("Нужен локальный JSON".into());
        }
        let mut remaining = PER_IMPORT;
        let root = read_json(&path, &mut remaining)?;
        Ok((
            Self {
                root: path.parent().ok_or("Нет папки раскладки")?.to_owned(),
                remaining,
                left: MAX_RECORDS,
            },
            root,
        ))
    }
    fn file(&self, parts: &[&str]) -> Result<Option<PathBuf>, String> {
        let mut path = self.root.clone();
        for (i, part) in parts.iter().enumerate() {
            if !valid_name(part) {
                return Err("Небезопасное имя хранилища".into());
            }
            path.push(part);
            if !local(&path, i + 1 < parts.len())? {
                return Ok(None);
            }
        }
        Ok(Some(path))
    }
    pub fn records(
        &mut self,
        id: &str,
        notes: bool,
        info: &mut Report,
    ) -> Result<Vec<Value>, String> {
        let path = if notes {
            self.file(&["quick-capture", "quick-capture.json"])?
        } else {
            self.file(&["widgets", id, "todo.json"])?
        };
        let Some(path) = path else {
            info.skip(if notes {
                "Нет quick-capture/quick-capture.json"
            } else {
                "Нет файла todo.json, список будет пустым"
            });
            return Ok(vec![]);
        };
        let mut store = load(&path, &mut self.remaining)?;
        self.left = self
            .left
            .checked_sub(store.items.len())
            .ok_or("Больше 100 000 записей")?;
        store
            .items
            .sort_by_key(|item| item["sortOrder"].as_i64().unwrap_or_default());
        let mut rows = Vec::new();
        let mut deleted = 0;
        let mut filtered = 0;
        let mut attachments = 0;
        let mut invalid = 0;
        let mut dates = 0;
        let mut reminders = 0;
        let mut fields = 0;
        let mut steps = 0;
        let mut repeats = 0;
        for mut row in store.items {
            if !row.is_object() {
                invalid += 1;
                continue;
            }
            if row.get("isDeleted").is_some_and(|v| *v != false) {
                deleted += 1;
                continue;
            }
            if notes
                && (row.get("isRecent").is_some_and(|v| *v != false)
                    || !matches!(
                        variant(
                            &row["sourceKind"],
                            &["Manual", "Clipboard", "Image", "DragDrop"]
                        ),
                        Some("Manual" | "Image" | "DragDrop")
                    ))
            {
                filtered += 1;
                continue;
            }
            attachments += row["attachments"].as_array().map_or(0, Vec::len)
                + usize::from(!row["imagePath"].is_null());
            if [
                "externalId",
                "externalSource",
                "linkedNoteIds",
                "tags",
                "recurrenceSeriesId",
                "generatedNextItemId",
                "popoutX",
            ]
            .iter()
            .any(|k| !row[*k].is_null() && !row[*k].as_array().is_some_and(Vec::is_empty))
            {
                fields += 1;
            }
            let entry = if notes {
                note(&row)
            } else {
                let mode = text(&row["recurrence"], "mode").trim().to_ascii_lowercase();
                if !matches!(mode.as_str(), "" | "none")
                    && (row["dueDate"].is_null()
                        || !matches!(mode.as_str(), "daily" | "weekdays" | "weekly" | "monthly"))
                {
                    repeats += 1;
                }
                steps += match &row["steps"] {
                    Value::Null => 0,
                    Value::Array(items) => items
                        .iter()
                        .filter(|item| text(item, "text").trim().is_empty())
                        .count(),
                    _ => 1,
                };
                if !row["reminderOffsetMinutes"].is_null() || !row["snoozedUntil"].is_null() {
                    reminders += 1;
                }
                // No implicit notifications or external actions from imported content.
                row["reminderOffsetMinutes"] = Value::Null;
                match task(&row, store.version.unwrap_or(1)) {
                    Ok(v) => v,
                    Err(_) => {
                        dates += 1;
                        row["dueDate"] = Value::Null;
                        task(&row, store.version.unwrap_or(1))?
                    }
                }
            };
            if let Some(item) = entry {
                rows.push(item);
            } else {
                invalid += 1;
            }
        }
        for (n, name) in [
            (deleted, "удалённые записи"),
            (filtered, "буфер обмена, недавние или неизвестные источники"),
            (invalid, "пустые или повреждённые записи"),
            (steps, "пустые или повреждённые шаги"),
            (repeats, "неизвестные повторы или повторы без даты"),
            (attachments, "вложения и изображения"),
            (dates, "неверные даты и связанные повторы, текст сохранён"),
            (reminders, "напоминания и откладывание"),
            (
                fields,
                "записи с внешними связями, тегами или историей серии, эти поля исключены",
            ),
        ] {
            if n > 0 {
                info.skip(format!("{name} — {n}"));
            }
        }
        Ok(rows)
    }

    pub fn glance(&mut self, id: &str, info: &mut Report) -> Result<Value, String> {
        // When a sanitized id could alias another widget, do not guess its file.
        if id.len() > 96
            || id.starts_with('.')
            || !id
                .bytes()
                .all(|b| b.is_ascii_alphanumeric() || b"._-".contains(&b))
        {
            return Err("Имя файла часов неоднозначно".into());
        }
        let file = match self.file(&["glance", "widgets", &format!("{id}.json")])? {
            Some(path) => Some(path),
            None => self.file(&["glance", "glance.json"])?,
        };
        let Some(file) = file else {
            info.skip("Нет файла настроек часов, будут использованы стандартные");
            return Ok(json!({}));
        };
        let v: Value = read_json(&file, &mut self.remaining)?;
        if !v.is_object() {
            return Err("Неверные параметры часов".into());
        }
        let version = v
            .get("version")
            .map_or(Some(11), Value::as_u64)
            .filter(|v| (1..=11).contains(v))
            .ok_or("Версия настроек часов не поддерживается")?;
        let old = variant(
            &v["layout"],
            &["Immersive", "Centered", "Editorial", "Calendar"],
        );
        let face = if version < 11 {
            if (version < 10 && v["showCalendar"] == true) || old == Some("Calendar") {
                "MonthCalendar"
            } else if old == Some("Editorial") {
                "Editorial"
            } else {
                "PhotoClock"
            }
        } else {
            variant(
                &v["style"],
                &[
                    "PhotoClock",
                    "Editorial",
                    "TodayCard",
                    "WeekStrip",
                    "MonthCalendar",
                ],
            )
            .ok_or("Неизвестный вид часов")?
        };
        let clock = match variant(&v["timeFormat"], &["FollowSystem", "Hour24", "Hour12"]) {
            Some("FollowSystem") => "System",
            Some(other) => other,
            None => return Err("Неизвестный формат времени".into()),
        };
        let mode = match variant(
            &v["traditionalCalendarMode"],
            &[
                "None",
                "Auto",
                "ChineseLunar",
                "UmAlQura",
                "Hijri",
                "IndianSaka",
                "JapaneseEra",
                "Bangla",
                "Julian",
                "Hebrew",
                "Persian",
                "ThaiBuddhist",
            ],
        ) {
            Some("None") => "Gregorian",
            Some("ChineseLunar") => "Chinese",
            Some("IndianSaka") => "Indian",
            Some("JapaneseEra") => "Japanese",
            Some("ThaiBuddhist") => "Thai",
            Some(other) => other,
            None => return Err("Неизвестный тип календаря".into()),
        };
        let left = if version < 11 {
            old == Some("Immersive") && v.get("layout").is_some()
        } else {
            variant(&v["photoClockAlignment"], &["Center", "BottomLeft"]) == Some("BottomLeft")
        };
        let time = v["showTime"] != false;
        Ok(
            json!({"calendar":mode,"seconds":time && v["showSeconds"]==true,
            "festivals":v["showChineseFestivals"]!=false,
            "prefs":{"face":face,"clock":clock,"left":left,"time":time,
                "date":v["showDate"]!=false,"year":v["showYear"]==true,"weekday":v["showWeekday"]!=false,
                "holidays":v["showStatutoryHolidays"]==true,"tasks":v["showTodoAgenda"]!=false}}),
        )
    }
}
