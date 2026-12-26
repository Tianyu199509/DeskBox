//! Scheduled snapshot retention. Registration is a receipt for a newly published
//! file, never a directory scan. Nothing moves until the reviewed plan is accepted.
use chrono::NaiveDate;
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::{
    collections::BTreeMap,
    fs::{self, File},
    io::{self, Read, Write},
    mem::{offset_of, size_of},
    os::windows::{ffi::OsStrExt, fs::OpenOptionsExt, io::AsRawHandle},
    path::{Component, Path, PathBuf, Prefix},
};
use windows::Win32::{
    Foundation::HANDLE,
    Storage::FileSystem::{
        BY_HANDLE_FILE_INFORMATION, DELETE, FILE_ATTRIBUTE_DIRECTORY, FILE_ATTRIBUTE_OFFLINE,
        FILE_ATTRIBUTE_REPARSE_POINT, FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT,
        FILE_GENERIC_READ, FILE_READ_ATTRIBUTES, FILE_RENAME_INFO, FILE_SHARE_READ, FileRenameInfo,
        GetFileInformationByHandle, SetFileInformationByHandle,
    },
};

type Result<T> = std::result::Result<T, String>;
pub(super) const LIMITS: [usize; 5] = [3, 5, 7, 14, 30];
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub(super) struct Entry {
    volume: u32,
    index: u64,
    created: u64,
    len: u64,
    digest: [u8; 32],
    pub pinned: bool,
    pub archived: bool,
}
#[derive(Serialize, Deserialize, Clone, PartialEq, Eq)]
pub(super) struct Book {
    #[serde(default = "daily")]
    pub interval: u32,
    pub enabled: bool,
    pub limit: usize,
    pub rows: BTreeMap<String, Entry>,
}
impl Default for Book {
    fn default() -> Self {
        Self {
            interval: daily(),
            enabled: false,
            limit: 7,
            rows: BTreeMap::new(),
        }
    }
}
#[derive(Clone, PartialEq, Eq)]
pub(super) enum Action {
    Archive,
    Return(String),
}
#[derive(PartialEq, Eq)]
pub(super) struct Plan {
    pub action: Action,
    pub days: Vec<String>,
    limit: usize,
    receipts: Vec<Entry>,
    keep: Vec<String>,
}

const DENIED: &str = "Снимок или папка недоступны, изменены либо связаны с другим путём.";
const STALE: &str = "Список изменился. Проверьте снимки ещё раз.";
const BATCH: usize = 32;

fn normalize(limit: usize) -> usize {
    if LIMITS.contains(&limit) { limit } else { 7 }
}

const INTERVALS: [(u32, &str); 6] = [
    (5, "5 мин"),
    (30, "30 мин"),
    (60, "Час"),
    (720, "12 часов"),
    (1440, "Сутки"),
    (7200, "5 суток"),
];
const fn daily() -> u32 {
    1440
}

fn day_ok(day: &str) -> bool {
    match day.len() {
        10 => NaiveDate::parse_from_str(day, "%Y-%m-%d").is_ok_and(|date| date.to_string() == day),
        16 => chrono::NaiveDateTime::parse_from_str(day, "%Y-%m-%dT%H%MZ")
            .is_ok_and(|d| d.format("%Y-%m-%dT%H%MZ").to_string() == day),
        _ => false,
    }
}

impl Book {
    pub(super) fn slot<T: chrono::TimeZone>(&self, now: chrono::DateTime<T>) -> String {
        // Keep the original local day name. All other windows use UTC so a
        // repeated autumn hour and a process restart never overwrite a file.
        if self.interval == daily() || !INTERVALS.iter().any(|&(n, _)| n == self.interval) {
            return now.date_naive().to_string();
        }
        let seconds = i64::from(self.interval) * 60;
        let start = now.timestamp().div_euclid(seconds) * seconds;
        chrono::DateTime::from_timestamp(start, 0)
            .unwrap_or(now.to_utc())
            .format("%Y-%m-%dT%H%MZ")
            .to_string()
    }
    pub(super) fn cadence_ui(&mut self, ui: &mut eframe::egui::Ui) -> bool {
        let mut changed = false;
        ui.horizontal_wrapped(|ui| {
            ui.label("Период");
            for (minutes, caption) in INTERVALS {
                changed |= ui
                    .selectable_value(&mut self.interval, minutes, caption)
                    .changed();
            }
        });
        if self.interval != daily() {
            ui.weak("В имени снимка указано начало периода по UTC. В каждый период создаётся не более одной копии.");
        }
        changed
    }
}

fn validate_path(dir: &Path) -> Result<()> {
    let mut parts = dir.components();
    if !matches!(parts.next(),Some(Component::Prefix(p))
        if matches!(p.kind(),Prefix::Disk(_)|Prefix::VerbatimDisk(_)))
        || !matches!(parts.next(), Some(Component::RootDir))
        || !parts.all(|part| {
            matches!(part,Component::Normal(x) if
            x.to_str().is_some_and(|s| !s.contains(':')&&!s.ends_with([' ','.'])))
        })
    {
        return Err(DENIED.into());
    }
    Ok(())
}

fn acceptable(attributes: u32, links: u32, dir: bool) -> bool {
    attributes & (FILE_ATTRIBUTE_REPARSE_POINT.0 | FILE_ATTRIBUTE_OFFLINE.0) == 0
        && (attributes & FILE_ATTRIBUTE_DIRECTORY.0 != 0) == dir
        && (dir || links == 1)
}

fn info(file: &File, dir: bool) -> Result<BY_HANDLE_FILE_INFORMATION> {
    let mut data = BY_HANDLE_FILE_INFORMATION::default();
    // SAFETY: file owns the borrowed handle for the whole synchronous call.
    unsafe { GetFileInformationByHandle(HANDLE(file.as_raw_handle()), &mut data) }
        .map_err(|_| DENIED)?;
    if !acceptable(data.dwFileAttributes, data.nNumberOfLinks, dir)
        || (!dir && data.nFileIndexLow == 0 && data.nFileIndexHigh == 0)
    {
        return Err(DENIED.into());
    }
    Ok(data)
}

// Keep directory handles alive without sharing delete access. Open each
// component itself, never resolve a junction and then check its target.
struct Folders {
    root: PathBuf,
    guards: Vec<File>,
}
impl Folders {
    fn open(layout: &Path, create: bool) -> Result<Self> {
        Self::lock(layout.with_file_name("snapshots"), create)
    }
    fn lock(root: PathBuf, create: bool) -> Result<Self> {
        validate_path(&root)?;
        let mut folders = Self {
            root: root.clone(),
            guards: vec![],
        };
        let mut current = PathBuf::new();
        for part in root.components() {
            current.push(part);
            if matches!(part, Component::Normal(_)) {
                folders.guard(&current, create && current == root)?;
            }
        }
        Ok(folders)
    }
    fn guard(&mut self, dir: &Path, create: bool) -> Result<()> {
        if create
            && let Err(e) = fs::create_dir(dir)
            && e.kind() != io::ErrorKind::AlreadyExists
        {
            return Err(DENIED.into());
        }
        let file = File::options()
            .access_mode(FILE_READ_ATTRIBUTES.0)
            .share_mode(FILE_SHARE_READ.0)
            .custom_flags(FILE_FLAG_BACKUP_SEMANTICS.0 | FILE_FLAG_OPEN_REPARSE_POINT.0)
            .open(dir)
            .map_err(|_| DENIED)?;
        info(&file, true)?;
        self.guards.push(file);
        Ok(())
    }
    fn archive(&mut self, create: bool) -> Result<()> {
        self.guard(&self.root.join("Архив"), create)
    }
    fn path(&self, day: &str, archived: bool) -> Result<PathBuf> {
        if !day_ok(day) {
            return Err(DENIED.into());
        }
        let mut dir = self.root.clone();
        if archived {
            dir.push("Архив");
        }
        Ok(dir.join(format!("{day}.json")))
    }
}

// Automatic reads use the same per-component and file-handle checks as
// transfers. In particular, never follow a substituted layout.json.bak.
pub(super) fn read_source(path: &Path) -> Result<Vec<u8>> {
    validate_path(path)?;
    let _guards = Folders::lock(path.parent().ok_or(DENIED)?.to_owned(), false)?;
    let mut file = File::options()
        .read(true)
        .share_mode(FILE_SHARE_READ.0)
        .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT.0)
        .open(path)
        .map_err(|_| DENIED)?;
    info(&file, false)?;
    let mut bytes = Vec::new();
    file.read_to_end(&mut bytes).map_err(|_| DENIED)?;
    Ok(bytes)
}

fn vacant(path: &Path) -> Result<bool> {
    match path.symlink_metadata() {
        Ok(_) => Ok(false),
        Err(e) if e.kind() == io::ErrorKind::NotFound => Ok(true),
        Err(_) => Err(DENIED.into()),
    }
}

// Keep the original handle after publication. A pre-existing name or a
// subsequent file substituted at that path must never gain ownership.
pub(super) fn publish(path: &Path, bytes: &[u8]) -> Result<File> {
    let mut tmp = tempfile::NamedTempFile::new_in(path.parent().ok_or("Нет папки")?)
        .map_err(|e| e.to_string())?;
    tmp.write_all(bytes)
        .and_then(|_| tmp.as_file().sync_all())
        .map_err(|e| e.to_string())?;
    tmp.persist_noclobber(path)
        .map_err(|e| format!("Не удалось создать файл. Выберите новое имя. {e}"))
}

pub(super) fn safety_copy(storage: &Path, name: &str, bytes: &[u8]) -> Result<()> {
    let folders = Folders::open(storage, true)?;
    if !name.starts_with("before-") || !name.ends_with(".json") || name.contains(['\\', '/', ':']) {
        return Err(DENIED.into());
    }
    publish(&folders.root.join(name), bytes).map(drop)
}

impl Entry {
    fn from_file(file: &File, digest: [u8; 32]) -> Result<Self> {
        let data = info(file, false)?;
        let join = |hi: u32, lo: u32| u64::from(hi) << 32 | u64::from(lo);
        Ok(Self {
            volume: data.dwVolumeSerialNumber,
            index: join(data.nFileIndexHigh, data.nFileIndexLow),
            created: join(
                data.ftCreationTime.dwHighDateTime,
                data.ftCreationTime.dwLowDateTime,
            ),
            len: join(data.nFileSizeHigh, data.nFileSizeLow),
            digest,
            pinned: false,
            archived: false,
        })
    }
    fn checked(&self, path: &Path, rename: bool) -> Result<File> {
        let mut file = File::options()
            .access_mode(FILE_GENERIC_READ.0 | if rename { DELETE.0 } else { 0 })
            .share_mode(FILE_SHARE_READ.0)
            .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT.0)
            .open(path)
            .map_err(|_| DENIED)?;
        let mut current = Self::from_file(&file, self.digest)?;
        current.archived = self.archived;
        current.pinned = self.pinned;
        if current != *self {
            return Err(DENIED.into());
        }
        let mut hash = Sha256::new();
        io::copy(&mut file, &mut hash).map_err(|_| DENIED)?;
        if <[u8; 32]>::from(hash.finalize()) != self.digest {
            return Err(DENIED.into());
        }
        Ok(file)
    }
}

// Rename the verified handle, never a second lookup of the source path.
// A zeroed FILE_RENAME_INFO leaves ReplaceIfExists=false.
fn move_locked(file: &File, to: &Path) -> Result<()> {
    let wide: Vec<_> = to.as_os_str().encode_wide().collect();
    if wide.len() > 32767 || wide.contains(&0) {
        return Err(DENIED.into());
    }
    let len = wide.len() * size_of::<u16>();
    let bytes = size_of::<FILE_RENAME_INFO>() + len;
    let mut buffer = vec![0usize; bytes.div_ceil(size_of::<usize>())];
    let ptr = buffer.as_mut_ptr().cast::<FILE_RENAME_INFO>();
    info(file, false)?;
    // SAFETY: the aligned buffer holds the entire header and UTF-16 tail.
    // Both the directory guards and source handle outlive the Win32 call.
    unsafe {
        (*ptr).FileNameLength = len as u32;
        std::ptr::copy_nonoverlapping(
            wide.as_ptr(),
            ptr.cast::<u8>()
                .add(offset_of!(FILE_RENAME_INFO, FileName))
                .cast::<u16>(),
            wide.len(),
        );
        SetFileInformationByHandle(
            HANDLE(file.as_raw_handle()),
            FileRenameInfo,
            ptr.cast(),
            bytes as u32,
        )
    }
    .map_err(|_| "Не удалось переместить снимок без замены файла.".into())
}

impl Book {
    pub(super) fn normalize(&mut self) -> Result<()> {
        self.limit = normalize(self.limit);
        if !INTERVALS.iter().any(|&(n, _)| n == self.interval) {
            self.interval = daily();
        }
        if self.rows.keys().any(|day| !day_ok(day)) {
            return Err(DENIED.into());
        }
        Ok(())
    }

    /// false means today's name is already taken. Never adopt it.
    pub(super) fn publish_daily(&mut self, path: &Path, day: &str, bytes: &[u8]) -> Result<bool> {
        if !day_ok(day) {
            return Err(DENIED.into());
        }
        let folders = Folders::open(path, true)?;
        let dest = folders.path(day, false)?;
        if !vacant(&dest)? {
            return Ok(false);
        }
        let file = publish(&dest, bytes)?;
        if self.enabled && !self.rows.contains_key(day) {
            let entry = Entry::from_file(&file, Sha256::digest(bytes).into())?;
            self.rows.insert(day.into(), entry);
        }
        Ok(true)
    }

    pub(super) fn preview(&self, path: &Path, action: Action) -> Result<Plan> {
        let mut folders = Folders::open(path, false)?;
        let mut plan = Plan {
            action,
            limit: normalize(self.limit),
            days: vec![],
            receipts: vec![],
            keep: vec![],
        };
        if let Action::Return(day) = &plan.action {
            folders.archive(false)?;
            let entry = self.rows.get(day).filter(|e| e.archived).ok_or(STALE)?;
            entry.checked(&folders.path(day, true)?, false)?;
            plan.days.push(day.clone());
            plan.receipts.push(entry.clone());
            return Ok(plan);
        }
        if !self.enabled {
            return Err("Учёт новых снимков выключен.".into());
        }
        // Select the newest verified unpinned dates first. Missing or
        // replaced records never fill a slot and cannot evict a good copy.
        let mut eligible = self.rows.iter().filter(|(_, e)| !e.archived && !e.pinned);
        for (day, entry) in eligible.by_ref().rev() {
            if entry.checked(&folders.path(day, false)?, false).is_ok() {
                plan.keep.push(day.clone());
                if plan.keep.len() == plan.limit {
                    break;
                }
            }
        }
        for (day, entry) in eligible {
            if entry.checked(&folders.path(day, false)?, false).is_ok() {
                plan.days.push(day.clone());
                plan.receipts.push(entry.clone());
                if plan.days.len() == BATCH {
                    break;
                }
            }
        }
        Ok(plan)
    }

    /// Called only from the foreground confirmation button. No scheduled
    /// task, profile load or settings change can approve a plan.
    pub(super) fn apply(&mut self, path: &Path, plan: &Plan) -> Result<usize> {
        if plan.days.is_empty() || self.preview(path, plan.action.clone())? != *plan {
            return Err(STALE.into());
        }
        let archive = matches!(plan.action, Action::Archive);
        let mut folders = Folders::open(path, false)?;
        folders.archive(archive)?;
        let mut keep = Vec::new();
        for day in &plan.keep {
            keep.push(self.rows[day].checked(&folders.path(day, false)?, false)?);
        }
        let mut pending = Vec::new();
        for (day, entry) in plan.days.iter().zip(&plan.receipts) {
            let to = folders.path(day, archive)?;
            if !vacant(&to)? {
                return Err(format!("Файл за {day} уже существует. Замена запрещена."));
            }
            let file = entry.checked(&folders.path(day, !archive)?, true)?;
            pending.push((day, file, to));
        }
        for (i, (day, file, to)) in pending.into_iter().enumerate() {
            if let Err(e) = move_locked(&file, &to) {
                return Err(format!("Перемещено {i} из {}. {e}", plan.days.len()));
            }
            let row = self.rows.get_mut(day).expect("verified snapshot");
            row.archived = archive;
            row.pinned = !archive;
        }
        Ok(plan.days.len())
    }
}

impl Book {
    pub(super) fn ui(
        &mut self,
        ui: &mut eframe::egui::Ui,
        path: &Path,
        review: &mut Option<Plan>,
        notice: &mut String,
    ) -> bool {
        use eframe::egui::{Button, ScrollArea};
        let mut changed = false;
        let active = self
            .rows
            .values()
            .filter(|e| !e.archived && !e.pinned)
            .count();
        if self.enabled && active > self.limit {
            ui.strong(format!(
                "Снимков сверх лимита по журналу — {}",
                active - self.limit
            ));
            ui.weak("Раскройте список и проверьте, что можно перенести в архив.");
        }
        ui.collapsing("Лимит и закрепление снимков", |ui| {
            ui.weak(
                "Учёт начинается с новых автоматических снимков. Прежние файлы и страховочные \
                     копии before-* остаются на месте. Закреплённые снимки не входят в лимит.",
            );
            ui.horizontal_wrapped(|ui| {
                ui.label("Сколько последних снимков оставлять");
                for n in LIMITS {
                    changed |= ui
                        .selectable_value(&mut self.limit, n, n.to_string())
                        .changed();
                }
            });
            ui.weak("Перенос в snapshots\\Архив требует подтверждения. Файлы не удаляются.");
            let toggle = if self.enabled {
                "Остановить учёт"
            } else {
                "Начать учёт новых снимков"
            };
            if ui.button(toggle).clicked() {
                self.enabled = !self.enabled;
                changed = true;
            }
            let mut request = None;
            if !self.rows.is_empty() {
                ui.label(format!("В журнале без закрепления — {active}"));
                ScrollArea::vertical()
                    .id_salt("daily-history")
                    .max_height(156.)
                    .show(ui, |ui| {
                        for (day, entry) in self.rows.iter_mut().rev() {
                            ui.horizontal_wrapped(|ui| {
                                ui.label(day);
                                if entry.archived {
                                    ui.weak("В архиве");
                                    if ui.small_button("Вернуть и закрепить…").clicked()
                                    {
                                        request = Some(Action::Return(day.clone()));
                                    }
                                } else {
                                    changed |=
                                        ui.checkbox(&mut entry.pinned, "Закрепить").changed();
                                }
                            });
                        }
                    });
            }
            if changed {
                *review = None;
                notice.clear();
            }
            if self.enabled
                && ui
                    .add_enabled(
                        active > self.limit,
                        Button::new("Проверить перед переносом…"),
                    )
                    .clicked()
            {
                request = Some(Action::Archive);
            }
            if let Some(action) = request {
                *review = None;
                match self.preview(path, action) {
                    Ok(plan) if plan.days.is_empty() => {
                        *notice = "Нет лишних снимков. Изменённые или недоступные файлы пропущены."
                            .into();
                    }
                    Ok(plan) => {
                        notice.clear();
                        *review = Some(plan);
                    }
                    Err(e) => *notice = e,
                }
            }
            if let Some(plan) = review.as_ref() {
                let archive = matches!(plan.action, Action::Archive);
                ui.separator();
                let (question, confirm) = if archive {
                    ("Перенести эти снимки в «Архив»?", "Подтвердить перенос")
                } else {
                    (
                        "Вернуть снимок из архива и закрепить его?",
                        "Подтвердить возврат",
                    )
                };
                ui.label(question);
                ui.label(plan.days.join(", "));
                if archive && plan.days.len() == BATCH {
                    ui.weak(format!("За один раз можно перенести до {BATCH} снимков."));
                }
                if ui.button(confirm).clicked() {
                    *notice = match self.apply(path, plan) {
                        Ok(n) if archive => format!(
                            "В архив перенесено снимков — {n}. \
                                                     Их можно вернуть из списка."
                        ),
                        Ok(_) => "Снимок возвращён и закреплён.".into(),
                        Err(e) => e,
                    };
                    *review = None;
                    // Even a late sharing error may follow a successful rename.
                    changed = true;
                } else if ui.button("Отменить").clicked() {
                    *review = None;
                }
            }
        });
        if !notice.is_empty() {
            ui.label(notice.as_str());
        }
        changed
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    use std::fs;
    use tempfile::TempDir;

    struct Sample {
        _tmp: TempDir,
        path: PathBuf,
        book: Book,
    }
    impl Sample {
        fn new() -> Self {
            let tmp = tempfile::tempdir().unwrap();
            let path = tmp.path().join("layout.json");
            Self {
                _tmp: tmp,
                path,
                book: Book::default(),
            }
        }
        fn daily(&mut self, n: usize) {
            let day = format!("2032-02-{n:02}");
            self.book
                .publish_daily(&self.path, &day, day.as_bytes())
                .unwrap();
        }
        fn fill(&mut self, n: usize) {
            self.book.enabled = true;
            self.book.limit = 3;
            for i in 1..=n {
                self.daily(i);
            }
        }
        fn file(&self, n: usize, archived: bool) -> PathBuf {
            let mut dir = self.path.with_file_name("snapshots");
            if archived {
                dir.push("Архив");
            }
            dir.join(format!("2032-02-{n:02}.json"))
        }
        fn preview(&self) -> Result<Plan> {
            self.book.preview(&self.path, Action::Archive)
        }
    }

    #[test]
    fn synthetic_directory_and_file_attributes_reject_reparse_offline_and_multiple_links() {
        for dir in [false, true] {
            let base = if dir { FILE_ATTRIBUTE_DIRECTORY.0 } else { 0 };
            assert!(acceptable(base, 1, dir));
            assert!(!acceptable(base | FILE_ATTRIBUTE_REPARSE_POINT.0, 1, dir));
            assert!(!acceptable(base | FILE_ATTRIBUTE_OFFLINE.0, 1, dir));
            assert!(!acceptable(base, 1, !dir));
        }
        assert!(!acceptable(0, 2, false));
    }

    #[test]
    fn safety_copies_and_occupied_archive_folder_are_untouchable() {
        let mut s = Sample::new();
        let name = "before-20320101-010203-000000000.json";
        safety_copy(&s.path, name, b"original").unwrap();
        assert!(safety_copy(&s.path, name, b"replacement").is_err());
        s.fill(5);
        let dir = s.path.with_file_name("snapshots");
        fs::write(dir.join("Архив"), b"reserved").unwrap();
        let plan = s.preview().unwrap();
        assert!(s.book.apply(&s.path, &plan).is_err());
        assert_eq!(fs::read(dir.join("Архив")).unwrap(), b"reserved");
        assert_eq!(fs::read(dir.join(name)).unwrap(), b"original");
        assert!(s.file(1, false).exists() && s.file(2, false).exists());
    }
    #[test]
    fn deskbox_presets_and_invalid_defaults() {
        assert_eq!(Book::default().limit, 7);
        assert!(!Book::default().enabled);
        for limit in [3, 5, 7, 14, 30] {
            assert_eq!(normalize(limit), limit);
        }
        for limit in [0, 1, 2, 4, 8, 100, usize::MAX] {
            assert_eq!(normalize(limit), 7);
        }
    }

    #[test]
    fn tracking_starts_after_opt_in_and_never_adopts_existing_files() {
        let mut s = Sample::new();
        s.daily(1);
        let before = s
            .file(1, false)
            .with_file_name("before-20320201-010203-456.json");
        fs::write(&before, b"guard").unwrap();
        fs::write(s.file(2, false), b"2032-02-02").unwrap();
        s.fill(6);
        assert_eq!(s.book.rows.len(), 4);
        let plan = s.preview().unwrap();
        assert_eq!(plan.days, ["2032-02-03"]);
        assert!(!s.file(3, true).parent().unwrap().exists());
        assert!(s.file(3, false).exists());
        s.book.enabled = false;
        assert!(s.book.apply(&s.path, &plan).is_err());
        s.book.enabled = true;
        let approved = s.preview().unwrap();
        s.book.apply(&s.path, &approved).unwrap();
        assert!(s.file(1, false).exists() && s.file(2, false).exists());
        assert_eq!(fs::read(before).unwrap(), b"guard");
        assert_eq!(fs::read(s.file(3, true)).unwrap(), b"2032-02-03");
        assert!(!s.file(3, false).exists());
        assert!(s.preview().unwrap().days.is_empty());
    }

    #[test]
    fn pinned_dates_never_consume_quota_and_archive_is_reversible_after_restart() {
        let mut s = Sample::new();
        s.fill(6);
        s.book.rows.get_mut("2032-02-01").unwrap().pinned = true;
        s.book.rows.get_mut("2032-02-06").unwrap().pinned = true;
        let plan = s.preview().unwrap();
        assert_eq!(plan.days, ["2032-02-02"]);
        s.book.apply(&s.path, &plan).unwrap();
        assert!(s.file(1, false).exists() && s.file(6, false).exists());
        s.book = serde_json::from_slice(&serde_json::to_vec(&s.book).unwrap()).unwrap();
        let back = s
            .book
            .preview(&s.path, Action::Return("2032-02-02".into()))
            .unwrap();
        s.book.apply(&s.path, &back).unwrap();
        assert!(s.file(2, false).is_file() && !s.file(2, true).exists());
        assert!(s.book.rows["2032-02-02"].pinned);
        assert!(s.preview().unwrap().days.is_empty());
    }

    #[test]
    fn stale_plan_new_pin_or_missing_newer_copy_never_authorizes_a_move() {
        let mut s = Sample::new();
        s.fill(4);
        let plan = s.preview().unwrap();
        s.book.rows.get_mut("2032-02-01").unwrap().pinned = true;
        assert!(s.book.apply(&s.path, &plan).is_err());
        s.book.rows.get_mut("2032-02-01").unwrap().pinned = false;
        s.book.limit = 5;
        assert!(s.book.apply(&s.path, &plan).is_err());
        s.book.limit = 3;
        fs::rename(s.file(4, false), s.file(4, false).with_extension("outside")).unwrap();
        assert!(s.book.apply(&s.path, &plan).is_err());
        assert!(s.file(1, false).exists() && !s.file(1, true).exists());
    }

    #[test]
    fn changed_bytes_replacement_and_hard_link_are_protected() {
        for scenario in 0..3 {
            let mut s = Sample::new();
            s.fill(4);
            let plan = s.preview().unwrap();
            let file = s.file(1, false);
            let other = file.with_extension("other");
            match scenario {
                0 => fs::write(&file, b"2032-02-09").unwrap(),
                1 => {
                    fs::rename(&file, &other).unwrap();
                    fs::write(&file, b"2032-02-01").unwrap();
                }
                _ => fs::hard_link(&file, &other).unwrap(),
            }
            assert!(s.book.apply(&s.path, &plan).is_err());
            assert!(file.is_file() && !s.file(1, true).exists());
        }
    }

    #[test]
    fn no_clobber_in_either_direction_and_no_partial_batch_on_known_collision() {
        let mut s = Sample::new();
        s.fill(5);
        let plan = s.preview().unwrap();
        assert_eq!(plan.days, ["2032-02-01", "2032-02-02"]);
        fs::create_dir(s.file(2, true).parent().unwrap()).unwrap();
        fs::write(s.file(2, true), b"other").unwrap();
        assert!(s.book.apply(&s.path, &plan).is_err());
        assert_eq!(fs::read(s.file(2, true)).unwrap(), b"other");
        assert!(s.file(1, false).is_file() && s.file(2, false).is_file());
        fs::rename(s.file(2, true), s.file(2, true).with_extension("reserved")).unwrap();
        s.book.apply(&s.path, &s.preview().unwrap()).unwrap();
        let back = s
            .book
            .preview(&s.path, Action::Return("2032-02-01".into()))
            .unwrap();
        fs::write(s.file(1, false), b"manual").unwrap();
        assert!(s.book.apply(&s.path, &back).is_err());
        assert_eq!(fs::read(s.file(1, false)).unwrap(), b"manual");
        assert!(s.file(1, true).is_file());
    }

    #[test]
    fn only_real_calendar_days_and_local_normal_components_are_accepted() {
        let mut s = Sample::new();
        for name in [
            "2030-02-29",
            "2032-2-01",
            "before-2032-02-01",
            "../2032-02-01",
            "2032-02-01:alt",
        ] {
            assert!(s.book.publish_daily(&s.path, name, b"ignored").is_err());
        }
        assert!(validate_path(Path::new(r"\\server\share\snapshots")).is_err());
        assert!(validate_path(Path::new(r"C:\profile\..\unowned")).is_err());
        assert!(validate_path(Path::new(r"\\?\GLOBALROOT\Device\Volume")).is_err());
        assert!(validate_path(Path::new(r"C:\profile\snapshots")).is_ok());
        assert!(!s.file(1, false).parent().unwrap().exists());
    }

    #[test]
    fn russian_review_cancel_confirm_and_return_in_memory() {
        use eframe::egui::*;
        let mut s = Sample::new();
        s.fill(4);
        let ctx = Context::default();
        let mut plan = None;
        let mut notice = String::new();
        let mut seconds = 0.0;
        let mut frame = |s: &mut Sample, events: Vec<Event>| {
            seconds += 0.3;
            let out = ctx.run_ui(
                RawInput {
                    screen_rect: Some(Rect::from_min_size(Pos2::ZERO, vec2(445., 900.))),
                    time: Some(seconds),
                    events,
                    ..Default::default()
                },
                |ui| {
                    s.book.ui(ui, &s.path, &mut plan, &mut notice);
                    assert!(ui.min_rect().width() <= 447.);
                },
            );
            let labels = out
                .shapes
                .iter()
                .filter_map(|item| {
                    if let Shape::Text(t) = &item.shape {
                        Some((
                            t.galley.text().to_owned(),
                            t.visual_bounding_rect().center(),
                        ))
                    } else {
                        None
                    }
                })
                .collect::<Vec<_>>();
            out.drop_without_applying_deltas();
            labels
        };
        let initial = frame(&mut s, vec![]);
        assert!(
            initial
                .iter()
                .any(|(text, _)| text.contains("Снимков сверх лимита"))
        );
        let mut click = |s: &mut Sample, label: &str| {
            frame(s, vec![]);
            let labels = frame(s, vec![]);
            let pos = labels
                .iter()
                .find(|(name, _)| name == label)
                .unwrap_or_else(|| panic!("Нет кнопки «{label}» в {labels:?}"))
                .1;
            frame(s, vec![Event::PointerMoved(pos)]);
            for pressed in [true, false] {
                frame(
                    s,
                    vec![Event::PointerButton {
                        pos,
                        pressed,
                        button: PointerButton::Primary,
                        modifiers: Modifiers::NONE,
                    }],
                );
            }
        };
        click(&mut s, "Лимит и закрепление снимков");
        click(&mut s, "Проверить перед переносом…");
        click(&mut s, "Отменить");
        assert!(s.file(1, false).exists() && !s.file(1, true).exists());
        click(&mut s, "Проверить перед переносом…");
        click(&mut s, "Подтвердить перенос");
        assert!(!s.file(1, false).exists() && s.file(1, true).exists());
        click(&mut s, "Вернуть и закрепить…");
        click(&mut s, "Подтвердить возврат");
        assert!(s.file(1, false).exists() && !s.file(1, true).exists());
        assert!(s.book.rows["2032-02-01"].pinned);
    }
}

#[test]
fn interval_keys_survive_archive_and_return_without_accepting_arbitrary_names() {
    for good in ["2026-12-27", "2026-12-27T0130Z", "2028-02-29T0000Z"] {
        assert!(day_ok(good), "{good}");
    }
    for bad in [
        "2026-12-27T2500Z",
        "2026-12-27T1260Z",
        "2026-02-29T1230Z",
        "2026-12-27T0130Z:stream",
        "../2026-12-27",
        "2026-12-27T1230",
        "2026-12-27T1230z",
    ] {
        assert!(!day_ok(bad), "{bad}");
    }
    let dir = tempfile::tempdir().unwrap();
    let path = dir.path().join("layout.json");
    let mut b = Book {
        enabled: true,
        limit: 3,
        ..Book::default()
    };
    for key in [
        "2026-12-27T0155Z",
        "2026-12-27T0200Z",
        "2026-12-27T0205Z",
        "2026-12-27T0210Z",
    ] {
        assert!(b.publish_daily(&path, key, b"example").unwrap());
    }
    let plan = b.preview(&path, Action::Archive).unwrap();
    assert_eq!(plan.days, vec![String::from("2026-12-27T0155Z")]);
    assert_eq!(b.apply(&path, &plan).unwrap(), 1);
    let restore = b
        .preview(&path, Action::Return(plan.days[0].clone()))
        .unwrap();
    assert_eq!(b.apply(&path, &restore).unwrap(), 1);
    assert_eq!(
        fs::read(dir.path().join("snapshots/2026-12-27T0155Z.json")).unwrap(),
        b"example"
    );
}

#[test]
fn legacy_books_default_to_daily_and_subday_slots_survive_clock_folds() {
    let mut b: Book = serde_json::from_str(r#"{"enabled":true,"limit":5,"rows":{}}"#).unwrap();
    let a = chrono::DateTime::parse_from_rfc3339("2026-10-25T02:38:00+02:00").unwrap();
    let b2 = chrono::DateTime::parse_from_rfc3339("2026-10-25T02:38:00+01:00").unwrap();
    assert_eq!(b.slot(a), "2026-10-25");
    for (m, expected) in [
        (5, "2026-10-25T0035Z"),
        (30, "2026-10-25T0030Z"),
        (60, "2026-10-25T0000Z"),
        (720, "2026-10-25T0000Z"),
    ] {
        b.interval = m;
        assert_eq!(b.slot(a), expected);
        if m <= 60 {
            assert_ne!(b.slot(a), b.slot(b2));
        }
    }
    b.interval = 7200;
    assert_ne!(b.slot(a), b.slot(a + chrono::Duration::days(5)));
    b.interval = 0;
    b.normalize().unwrap();
    assert_eq!(b.interval, 1440);
}
