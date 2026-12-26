//! Manual JSON exchange. Match (source, external ID), reject duplicate keys,
//! never import attachment paths, reminders already sent, or generated rounds.
use super::*;
mod sync;
use std::{
    collections::BTreeSet,
    io::{Read, Write},
    path::Path,
};

#[derive(Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase", default)]
struct Record {
    #[serde(alias = "external_source")]
    external_source: String,
    #[serde(alias = "external_id")]
    external_id: String,
    text: String,
    #[serde(alias = "done")]
    is_completed: bool,
    #[serde(alias = "important")]
    is_important: bool,
    date: Option<String>,
    time: Option<String>,
    notes: String,
    steps: Vec<(bool, String)>,
    repeat: Repeat,
    every: u16,
    weekday_mask: u8,
    day_start_hour: u8,
    reminder: Option<u16>,
    marker: u8,
}
impl Default for Record {
    fn default() -> Self {
        Self::from(&Task::default())
    }
}
impl From<&Task> for Record {
    fn from(t: &Task) -> Self {
        Self {
            external_source: t.external_source.clone(),
            external_id: t.external_id.clone(),
            text: t.text.clone(),
            is_completed: t.done,
            is_important: t.important,
            date: t.date.clone(),
            time: t.time.clone(),
            notes: t.notes.clone(),
            steps: t.steps.clone(),
            repeat: t.repeat,
            every: t.every,
            weekday_mask: t.weekday_mask,
            day_start_hour: t.day_start_hour,
            reminder: t.reminder,
            marker: t.marker,
        }
    }
}
impl Record {
    fn validate(&self) -> Result<(), String> {
        if self.external_source.trim().is_empty()
            || self.external_id.trim().is_empty()
            || self.external_source.len() > 400
            || self.external_id.len() > 1024
        {
            return Err("Нужны непустые externalSource и externalId".into());
        }
        if self.text.trim().is_empty()
            || self.text.len() > 65536
            || self.notes.len() > 512 * 1024
            || self
                .date
                .as_ref()
                .is_some_and(|s| s.parse::<NaiveDate>().is_err())
            || self
                .time
                .as_ref()
                .is_some_and(|s| self.date.is_none() || schedule::time(s).is_none())
            || self.reminder.is_some_and(|v| v > 10080)
            || self.weekday_mask > 127
            || self.every > 365
            || self.day_start_hour > 23
            || self.marker > 8
        {
            return Err("Проверьте данные задачи и срок".into());
        }
        Ok(())
    }
    fn matches(&self, t: &Task) -> bool {
        t.external_source == self.external_source && t.external_id == self.external_id
    }
    fn write(self, task: &mut Task) {
        if self.date != task.date || self.time != task.time || self.reminder != task.reminder {
            task.notified = false;
            task.snooze = None;
            task.anchor = 0;
            task.reminder_id = 0;
        }
        task.external_source = self.external_source;
        task.external_id = self.external_id;
        task.text = self.text;
        task.important = self.is_important;
        task.done = self.is_completed;
        task.date = self.date;
        task.time = self.time;
        task.notes = self.notes;
        task.steps = self.steps;
        task.repeat = self.repeat;
        task.every = self.every;
        task.weekday_mask = self.weekday_mask;
        task.day_start_hour = self.day_start_hour;
        task.reminder = self.reminder;
        task.marker = self.marker;
    }
}
#[derive(Clone, Copy, PartialEq, Eq)]
enum Decision {
    Skip,
    Apply,
    Copy,
}
struct Change {
    data: Record,
    before: Option<Record>,
    pick: Decision,
}
#[derive(Default)]
pub(super) struct Exchange {
    pending: Option<Vec<Change>>,
    link: sync::Link,
}
const LIMIT: u64 = 4 * 1024 * 1024;
fn parse(content: &[u8], tasks: &[Task]) -> Result<Vec<Change>, String> {
    if content.len() as u64 > LIMIT {
        return Err("Размер файла больше 4 МБ".into());
    }
    let mut value: Value =
        serde_json::from_slice(content.strip_prefix(&[239, 187, 191]).unwrap_or(content))
            .map_err(|_| "Нужен JSON со списком задач")?;
    if value.is_object() {
        value = value["tasks"].take();
    }
    let records: Vec<Record> =
        serde_json::from_value(value).map_err(|_| "Неподдерживаемый формат списка задач")?;
    if records.len() > 3000 {
        return Err("За один раз можно принять до 3000 задач".into());
    }
    let mut keys = BTreeSet::new();
    let mut result = Vec::new();
    for data in records {
        data.validate()?;
        if !keys.insert((data.external_source.clone(), data.external_id.clone())) {
            return Err("В файле два одинаковых внешних идентификатора".into());
        }
        let mut found = tasks.iter().filter(|t| data.matches(t));
        let before = found.next().map(Record::from);
        if found.next().is_some() {
            return Err("В журнале повторяется внешний идентификатор".into());
        }
        if before.as_ref() == Some(&data) {
            continue;
        }
        let pick = if before.is_some() {
            Decision::Skip
        } else {
            Decision::Apply
        };
        result.push(Change { data, before, pick });
    }
    Ok(result)
}
fn import(path: &Path, tasks: &[Task]) -> Result<Vec<Change>, String> {
    let mut bytes = Vec::new();
    std::fs::File::open(path)
        .and_then(|f| f.take(LIMIT + 1).read_to_end(&mut bytes))
        .map_err(|e| e.to_string())?;
    parse(&bytes, tasks)
}
fn apply(pending: Vec<Change>, tasks: &mut Vec<Task>) -> Result<usize, String> {
    let mut next = tasks.clone();
    let mut changed = 0;
    for ch in pending {
        if ch.pick == Decision::Skip {
            continue;
        }
        let mut found = next.iter_mut().filter(|t| ch.data.matches(t));
        let candidate = found.next();
        if found.next().is_some() || candidate.as_deref().map(Record::from) != ch.before {
            return Err("Задачи изменились. Снова откройте файл для сверки.".into());
        }
        if ch.pick == Decision::Copy {
            let mut local = Task::default();
            ch.data.write(&mut local);
            local.external_id.clear();
            local.external_source.clear();
            next.push(local);
        } else if let Some(task) = candidate {
            ch.data.write(task);
        } else {
            let mut t = Task::default();
            ch.data.write(&mut t);
            next.push(t);
        }
        changed += 1;
    }
    *tasks = next;
    Ok(changed)
}
fn export(path: &Path, tasks: &mut [Task]) -> Result<(), String> {
    let mut records = Vec::new();
    let mut keys = BTreeSet::new();
    for t in tasks.iter() {
        let mut r = Record::from(t);
        if r.external_source.trim().is_empty() {
            r.external_source = "glide-rust".into();
        }
        if r.external_id.trim().is_empty() {
            // SAFETY: creates a random GUID without direct memory access.
            let guid = unsafe { windows::Win32::System::Com::CoCreateGuid() }
                .map_err(|_| "Не удалось назначить идентификатор")?;
            r.external_id = format!("{guid:?}");
        }
        r.validate()?;
        if !keys.insert((r.external_source.clone(), r.external_id.clone())) {
            return Err("В журнале повторяется внешний идентификатор".into());
        }
        records.push(r);
    }
    let bytes = serde_json::to_vec_pretty(&serde_json::json!({"version":1,"tasks":records}))
        .map_err(|e| e.to_string())?;
    if records.len() > 3000 || bytes.len() as u64 > LIMIT {
        return Err("Превышен предел обмена — 3000 задач или 4 МБ".into());
    }
    let mut f =
        std::fs::File::create_new(path).map_err(|_| "Выберите новое имя файла для экспорта")?;
    f.write_all(&bytes)
        .and_then(|_| f.sync_all())
        .map_err(|e| e.to_string())?;
    for (t, r) in tasks.iter_mut().zip(records) {
        t.external_source = r.external_source;
        t.external_id = r.external_id;
    }
    Ok(())
}
impl Exchange {
    pub fn tick(&mut self, tasks: &mut Vec<Task>) -> bool {
        if self.pending.is_some() {
            return false;
        }
        self.link.tick(tasks)
    }
    pub fn ui(&mut self, ui: &mut Ui, tasks: &mut Vec<Task>, status: &mut String) -> bool {
        ui.menu_button("Обмен задачами", |ui| {
            ui.set_width(240.);
            ui.weak("JSON по источнику и ID. Вложения остаются на этом компьютере.");
            if ui.button("Сравнить с файлом…").clicked()
                && let Some(path) = rfd::FileDialog::new()
                    .add_filter("JSON", &["json"])
                    .pick_file()
            {
                match import(&path, tasks) {
                    Ok(v) if v.is_empty() => *status = "Изменений нет".into(),
                    Ok(v) => self.pending = Some(v),
                    Err(e) => *status = e,
                }
                ui.close();
            }
            if ui.button("Экспортировать…").clicked()
                && let Some(path) = rfd::FileDialog::new()
                    .set_file_name("Задачи.json")
                    .add_filter("JSON", &["json"])
                    .save_file()
            {
                *status = match export(&path, tasks) {
                    Ok(()) => "Задачи экспортированы, ID сохранены".into(),
                    Err(e) => e,
                };
                ui.close();
            }
            self.link.menu(ui, tasks);
        });
        self.link.status(ui, tasks);
        let Some(rows) = self.pending.as_mut() else {
            return false;
        };
        let mut confirm = false;
        let mut cancel = false;
        ui.label(format!("Изменений для сверки — {}", rows.len()));
        ScrollArea::vertical()
            .id_salt("exchange")
            .max_height(135.)
            .show(ui, |ui| {
                for (i, row) in rows.iter_mut().enumerate() {
                    ui.push_id(i, |ui| {
                        if let Some(local) = &row.before {
                            ui.add(Label::new(format!("На ПК · {}", local.text)).truncate())
                                .on_hover_text(
                                    serde_json::to_string_pretty(local).unwrap_or_default(),
                                );
                        }
                        ui.add(Label::new(format!("В файле · {}", row.data.text)).truncate())
                            .on_hover_text(
                                serde_json::to_string_pretty(&row.data).unwrap_or_default(),
                            );
                        ui.horizontal_wrapped(|ui| {
                            ui.selectable_value(&mut row.pick, Decision::Skip, "Пропустить");
                            ui.selectable_value(
                                &mut row.pick,
                                Decision::Apply,
                                if row.before.is_some() {
                                    "Обновить"
                                } else {
                                    "Добавить"
                                },
                            );
                            if row.before.is_some() {
                                ui.selectable_value(&mut row.pick, Decision::Copy, "Оставить обе");
                            }
                        });
                    });
                }
            });
        ui.horizontal(|ui| {
            confirm = ui.button("Применить выбор").clicked();
            cancel = ui.button("Отмена").clicked();
        });
        if confirm {
            match apply(self.pending.take().unwrap_or_default(), tasks) {
                Ok(n) => {
                    *status = format!("Изменено задач — {n}");
                    return true;
                }
                Err(e) => *status = e,
            }
        } else if cancel {
            self.pending = None;
        }
        false
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn stale_preview_cannot_clobber_tasks() {
        let mut tasks = vec![Task {
            text: "Старая".into(),
            external_source: "План".into(),
            external_id: "1".into(),
            ..Default::default()
        }];
        let data = serde_json::json!([{"text":"Новая","externalSource":"План","externalId":"1"}])
            .to_string();
        let mut rows = parse(data.as_bytes(), &tasks).unwrap();
        assert!(rows[0].pick == Decision::Skip);
        rows[0].pick = Decision::Apply;
        tasks[0].text = "Позже".into();
        assert!(apply(rows, &mut tasks).is_err());
        assert_eq!(tasks[0].text, "Позже");
        let mut rows = parse(data.as_bytes(), &tasks).unwrap();
        rows[0].pick = Decision::Copy;
        apply(rows, &mut tasks).unwrap();
        assert_eq!(tasks.len(), 2);
        assert!(tasks[1].external_id.is_empty());
    }
    #[test]
    fn export_assigns_stable_ids_without_paths() {
        let temp = tempfile::tempdir().unwrap();
        let file = temp.path().join("tasks.json");
        let mut tasks = vec![Task {
            text: "Дело".into(),
            files: vec!["secret.txt".into()],
            ..Default::default()
        }];
        export(&file, &mut tasks).unwrap();
        assert!(!tasks[0].external_id.is_empty());
        assert!(
            !std::fs::read_to_string(&file)
                .unwrap()
                .contains("secret.txt")
        );
        assert!(import(&file, &tasks).unwrap().is_empty());
        assert!(export(&file, &mut tasks).is_err());
    }
}
