//! Two-way folder exchange. The first pass is a union, later passes use the
//! last successful snapshot as the common ancestor. Never propagate a
//! deletion or a double edit until the user has reviewed both versions.
use super::*;
use std::{collections::BTreeMap, fs, path::PathBuf};

type Key = (String, String);
type Rows = BTreeMap<Key, Record>;
const FILENAME: &str = "glide-tasks-v1.json";
const FORMAT: &str = "glide-rust/tasks/1";
const CHANGED: &str = "Данные изменились во время сверки. Обновите сравнение.";
const INVALID: &str = "Нужен исправный файл glide-tasks-v1.json. Запись приостановлена.";
const LARGE: &str = "Для обмена доступно до 3000 задач и 4 МБ.";
const LIMIT_ROWS: usize = 3000;
#[derive(Clone, Copy, PartialEq, Eq)]
enum Side {
    Local,
    Remote,
    Both,
}
struct Review {
    local: Rows,
    remote: Rows,
    conflicts: BTreeMap<Key, Option<Side>>,
}
enum Step {
    Review(Review),
    Done { local: Rows, merged: Rows },
}
#[derive(Default)]
pub(super) struct Link {
    directory: Option<PathBuf>,
    checked: Option<Instant>,
    base: Option<Rows>,
    incoming: Option<Receiver<Result<Step, String>>>,
    review: Option<Review>,
    message: String,
    pause: bool,
}
fn key(t: &Record) -> Key {
    (t.external_source.clone(), t.external_id.clone())
}
fn fresh() -> Result<String, String> {
    let guid = unsafe { windows::Win32::System::Com::CoCreateGuid() }
        .map_err(|_| "Не удалось создать ID")?;
    Ok(format!("{guid:?}"))
}
fn add(row: Record, rows: &mut Rows) -> Result<(), String> {
    row.validate()?;
    if rows.insert(key(&row), row).is_some() {
        return Err("Задачи имеют одинаковые внешние ID".into());
    }
    Ok(())
}
fn local_rows(tasks: &mut [Task]) -> Result<Rows, String> {
    if tasks.len() > LIMIT_ROWS {
        return Err(LARGE.into());
    }
    let mut rows = Rows::new();
    let mut ids = Vec::new();
    for task in tasks.iter() {
        let mut r = Record::from(task);
        if r.external_source.trim().is_empty() {
            r.external_source = "glide-rust".into();
        }
        if r.external_id.trim().is_empty() {
            r.external_id = fresh()?;
        }
        ids.push(key(&r));
        add(r, &mut rows)?;
    }
    for (task, (source, id)) in tasks.iter_mut().zip(ids) {
        task.external_source = source;
        task.external_id = id;
    }
    Ok(rows)
}
fn read(path: &Path) -> Result<Option<Vec<u8>>, String> {
    match path.symlink_metadata() {
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(None),
        Ok(m) if m.is_file() && m.len() <= LIMIT => {}
        _ => return Err(INVALID.into()),
    }
    let mut bytes = Vec::new();
    fs::File::open(path)
        .and_then(|f| f.take(LIMIT + 1).read_to_end(&mut bytes))
        .map_err(|_| INVALID)?;
    if bytes.len() as u64 > LIMIT {
        return Err(LARGE.into());
    }
    Ok(Some(bytes))
}
fn decode(raw: Option<&[u8]>) -> Result<Rows, String> {
    let mut rows = Rows::new();
    if let Some(bytes) = raw {
        let mut value: Value = serde_json::from_slice(bytes).map_err(|_| INVALID)?;
        if value["format"] != FORMAT || value.as_object().is_none_or(|o| o.len() != 2) {
            return Err(INVALID.into());
        }
        let items = value["tasks"].as_array_mut().ok_or(INVALID)?;
        if items.len() > LIMIT_ROWS {
            return Err(LARGE.into());
        }
        for v in items {
            let r: Record = serde_json::from_value(v.clone()).map_err(|_| INVALID)?;
            // Do not destroy unsupported fields owned by another tool.
            let known = serde_json::to_value(&r).map_err(|_| INVALID)?;
            if v.as_object()
                .is_none_or(|o| o.keys().any(|k| known.get(k).is_none()))
            {
                return Err(INVALID.into());
            }
            add(r, &mut rows)?;
        }
    }
    Ok(rows)
}
fn encode(rows: &Rows) -> Result<Vec<u8>, String> {
    let tasks: Vec<_> = rows.values().collect();
    let data = serde_json::to_vec_pretty(&serde_json::json!({"format":FORMAT,"tasks":tasks}))
        .map_err(|_| INVALID)?;
    if data.len() as u64 > LIMIT || tasks.len() > LIMIT_ROWS {
        return Err(LARGE.into());
    }
    Ok(data)
}
fn merge(base: &Rows, local: Rows, remote: Rows, review: Option<Review>) -> Result<Step, String> {
    if review
        .as_ref()
        .is_some_and(|r| r.local != local || r.remote != remote)
    {
        return Err(CHANGED.into());
    }
    let mut conflicts = BTreeMap::new();
    let mut merged = Rows::new();
    let keys = local.keys().chain(remote.keys()).collect::<BTreeSet<_>>();
    for id in keys {
        let here = local.get(id);
        let there = remote.get(id);
        let old = base.get(id);
        let selected = if here == there {
            here
        } else if here.is_some() && there.is_some() && here == old {
            there
        } else if here.is_some() && there.is_some() && there == old {
            here
        } else if old.is_none() && (here.is_none() || there.is_none()) {
            here.or(there)
        } else {
            match review
                .as_ref()
                .and_then(|r| r.conflicts.get(id))
                .copied()
                .flatten()
            {
                Some(Side::Local) => here,
                Some(Side::Remote) => there,
                Some(Side::Both) if here.is_some() && there.is_some() => {
                    let mut copy = there.cloned().ok_or(CHANGED)?;
                    copy.external_source = "glide-rust".into();
                    copy.external_id = fresh()?;
                    add(copy, &mut merged)?;
                    here
                }
                _ => {
                    conflicts.insert(id.clone(), None);
                    continue;
                }
            }
        };
        if let Some(r) = selected {
            add(r.clone(), &mut merged)?;
        }
    }
    if !conflicts.is_empty() {
        return Ok(Step::Review(Review {
            local,
            remote,
            conflicts,
        }));
    }
    Ok(Step::Done { local, merged })
}
fn round(
    root: &Path,
    base: Option<Rows>,
    local: Rows,
    review: Option<Review>,
) -> Result<Step, String> {
    if !root.is_absolute() || !root.symlink_metadata().is_ok_and(|m| m.is_dir()) {
        return Err("Нет доступа к папке обмена".into());
    }
    let path = root.join(FILENAME);
    let bytes = read(&path)?;
    if bytes.is_none() && base.is_some() {
        return Err("Файл исчез. Подключите папку заново после восстановления.".into());
    }
    let remote = decode(bytes.as_deref())?;
    let same = remote.clone();
    let step = merge(&base.unwrap_or_default(), local, remote, review)?;
    if let Step::Done { merged, .. } = &step
        && (bytes.is_none() || *merged != same)
    {
        let mut output = tempfile::NamedTempFile::new_in(root).map_err(|e| e.to_string())?;
        output
            .write_all(&encode(merged)?)
            .and_then(|_| output.as_file().sync_all())
            .map_err(|e| e.to_string())?;
        if bytes.is_none() {
            output.persist_noclobber(&path).map_err(|_| CHANGED)?;
        } else {
            // Keep a verified prior revision. Never write over a changed,
            // locked, redirected, or damaged document.
            let history = root.join(".glide-task-history");
            fs::create_dir_all(&history).map_err(|e| e.to_string())?;
            if !history.symlink_metadata().is_ok_and(|m| m.is_dir()) {
                return Err(CHANGED.into());
            }
            let mut previous = tempfile::Builder::new()
                .prefix("before-")
                .suffix(".json")
                .tempfile_in(history)
                .map_err(|e| e.to_string())?;
            previous
                .write_all(bytes.as_deref().ok_or(CHANGED)?)
                .and_then(|_| previous.as_file().sync_all())
                .map_err(|e| e.to_string())?;
            if read(&path)? != bytes {
                return Err(CHANGED.into());
            }
            let _ = previous.keep().map_err(|e| e.to_string())?;
            output.persist(path).map_err(|e| e.to_string())?;
        }
    }
    Ok(step)
}
fn commit(tasks: &mut Vec<Task>, start: &Rows, merged: &Rows) -> Result<bool, String> {
    if tasks.len() != start.len()
        || tasks.iter().any(|t| {
            let r = Record::from(t);
            start.get(&key(&r)) != Some(&r)
        })
    {
        return Err(CHANGED.into());
    }
    if start == merged {
        return Ok(false);
    }
    let mut assigned = BTreeSet::new();
    tasks.retain_mut(|task| {
        let id = (task.external_source.clone(), task.external_id.clone());
        if let Some(r) = merged.get(&id) {
            assigned.insert(id);
            if Record::from(&*task) != *r {
                r.clone().write(task);
            }
            true
        } else {
            false
        }
    });
    for (id, r) in merged {
        if !assigned.contains(id) {
            let mut task = Task::default();
            r.clone().write(&mut task);
            tasks.push(task);
        }
    }
    Ok(true)
}
impl Link {
    pub(super) fn tick(&mut self, tasks: &mut Vec<Task>) -> bool {
        if self.directory.is_none() {
            return false;
        }
        if let Some(rx) = &self.incoming {
            let reply = match rx.try_recv() {
                Err(mpsc::TryRecvError::Empty) => return false,
                Err(mpsc::TryRecvError::Disconnected) => Err("Фоновый обмен прерван".into()),
                Ok(v) => v,
            };
            self.incoming = None;
            self.checked = Some(Instant::now());
            match reply {
                Ok(Step::Review(review)) => {
                    self.message = format!(
                        "Обмен приостановлен · конфликтов {}",
                        review.conflicts.len()
                    );
                    self.review = Some(review);
                }
                Ok(Step::Done { local, merged }) => match commit(tasks, &local, &merged) {
                    Ok(changed) => {
                        self.base = Some(merged);
                        self.message = format!("Сверено в {}", Local::now().format("%H:%M:%S"));
                        return changed;
                    }
                    Err(e) => {
                        self.message = e;
                        self.checked = None;
                    }
                },
                Err(e) => {
                    self.message = e;
                    self.pause = true;
                }
            }
            return false;
        }
        if !self.pause
            && self.review.is_none()
            && self
                .checked
                .is_none_or(|t| t.elapsed() >= Duration::from_secs(10))
        {
            self.start(tasks, None);
        }
        false
    }
    fn start(&mut self, tasks: &mut [Task], review: Option<Review>) {
        if self.incoming.is_some() {
            return;
        }
        let Some(directory) = self.directory.clone() else {
            return;
        };
        let rows = match local_rows(tasks) {
            Ok(v) => v,
            Err(e) => {
                self.message = e;
                self.pause = true;
                return;
            }
        };
        let (tx, rx) = mpsc::channel();
        self.incoming = Some(rx);
        self.pause = false;
        let base = self.base.clone();
        let _ = std::thread::Builder::new()
            .name("tasks-sync".into())
            .spawn(move || {
                let _ = tx.send(round(&directory, base, rows, review));
            });
    }
    pub(super) fn menu(&mut self, ui: &mut Ui, tasks: &mut [Task]) {
        ui.separator();
        if let Some(path) = self.directory.as_ref() {
            ui.weak(path.display().to_string());
            ui.weak("Общий файл glide-tasks-v1.json и предыдущие версии в .glide-task-history.");
            if ui
                .add_enabled(self.incoming.is_none(), Button::new("Сверить сейчас"))
                .clicked()
            {
                self.review = None;
                self.start(tasks, None);
            }
            if ui
                .add_enabled(self.incoming.is_none(), Button::new("Отключить обмен"))
                .clicked()
            {
                *self = Self::default();
                ui.close();
            }
        } else {
            ui.weak("Фоновый обмен запишет все задачи и их описания без шифрования в выбранную папку. Сверка каждые 10 секунд до выхода. Удаления требуют подтверждения.");
            if ui.button("Подключить папку обмена…").clicked()
                && !isolated()
                && let Some(folder) = rfd::FileDialog::new().pick_folder()
            {
                self.directory = Some(folder);
                self.start(tasks, None);
                ui.close();
            }
        }
    }
    pub(super) fn status(&mut self, ui: &mut Ui, tasks: &mut [Task]) {
        if self.directory.is_none() {
            return;
        }
        let mut resolve = false;
        ui.horizontal_wrapped(|ui| {
            if self.incoming.is_some() {
                ui.spinner();
            }
            ui.weak(&self.message);
        });
        if let Some(r) = &mut self.review {
            ScrollArea::vertical()
                .id_salt("background-conflicts")
                .max_height(160.)
                .show(ui, |ui| {
                    for (id, pick) in &mut r.conflicts {
                        ui.push_id(id, |ui| {
                            let here = r.local.get(id);
                            let there = r.remote.get(id);
                            for (label, row) in [("На ПК", here), ("В папке", there)] {
                                ui.add(
                                    Label::new(format!(
                                        "{label} · {}",
                                        row.map_or("Удалено", |t| t.text.as_str())
                                    ))
                                    .truncate(),
                                )
                                .on_hover_text(
                                    row.and_then(|r| serde_json::to_string_pretty(r).ok())
                                        .unwrap_or_default(),
                                );
                            }
                            ui.horizontal_wrapped(|ui| {
                                for (side, label) in [
                                    (
                                        Side::Local,
                                        if here.is_some() {
                                            "Взять с ПК"
                                        } else {
                                            "Удалить в папке"
                                        },
                                    ),
                                    (
                                        Side::Remote,
                                        if there.is_some() {
                                            "Взять из папки"
                                        } else {
                                            "Удалить на ПК"
                                        },
                                    ),
                                    (Side::Both, "Обе версии"),
                                ] {
                                    if side != Side::Both || (here.is_some() && there.is_some()) {
                                        ui.selectable_value(pick, Some(side), label);
                                    }
                                }
                            });
                            ui.separator();
                        });
                    }
                });
            resolve = ui
                .add_enabled(
                    r.conflicts.values().all(Option::is_some),
                    Button::new("Подтвердить все решения"),
                )
                .clicked();
        }
        if resolve {
            let review = self.review.take();
            self.start(tasks, review);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn rows(name: &str) -> Rows {
        local_rows(&mut [Task {
            text: name.into(),
            external_source: "source".into(),
            external_id: "one".into(),
            ..Default::default()
        }])
        .unwrap()
    }
    #[test]
    fn three_way_propagates_single_edits_and_preserves_private_fields() {
        let root = tempfile::tempdir().unwrap();
        let initial = rows("Один");
        round(root.path(), None, initial.clone(), None).unwrap();
        fs::write(
            root.path().join(FILENAME),
            encode(&rows("Обновлено")).unwrap(),
        )
        .unwrap();
        let Step::Done { local, merged } =
            round(root.path(), Some(initial.clone()), initial.clone(), None).unwrap()
        else {
            panic!()
        };
        let mut tasks = vec![Task::default()];
        local.values().next().unwrap().clone().write(&mut tasks[0]);
        tasks[0].files.push("private.txt".into());
        tasks[0].mcp = serde_json::json!({"id":"one"});
        assert!(commit(&mut tasks, &local, &merged).unwrap());
        assert_eq!(tasks[0].files.len(), 1);
        assert_eq!(tasks[0].mcp["id"], "one");
        assert_eq!(tasks[0].text, "Обновлено");
        assert!(
            !String::from_utf8(encode(&merged).unwrap())
                .unwrap()
                .contains("private.txt")
        );
        assert!(commit(&mut tasks, &initial, &merged).is_err());
    }
    #[test]
    fn disagreement_and_deletion_are_never_silently_accepted() {
        let base = rows("начало");
        let a = rows("локальная");
        let b = rows("в папке");
        let Step::Review(mut review) = merge(&base, a.clone(), b.clone(), None).unwrap() else {
            panic!()
        };
        *review.conflicts.values_mut().next().unwrap() = Some(Side::Both);
        let Step::Done { merged, .. } = merge(&base, a.clone(), b, Some(review)).unwrap() else {
            panic!()
        };
        assert_eq!(merged.len(), 2);
        assert!(matches!(
            merge(&base, a, Rows::new(), None).unwrap(),
            Step::Review(_)
        ));
    }
    #[test]
    fn malformed_folder_input_cannot_be_replaced() {
        let root = tempfile::tempdir().unwrap();
        let file = root.path().join(FILENAME);
        fs::write(&file, b"not json").unwrap();
        assert!(round(root.path(), None, rows("test"), None).is_err());
        assert_eq!(fs::read(&file).unwrap(), b"not json");
    }
}
