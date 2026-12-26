//! Desktop organization based on DeskBox 1.6.5 DesktopOrganizationRuleResolver,
//! DesktopOrganizationTransaction and the workbench. A fresh session starts
//! with shortcuts, no watcher and no permission to undo imported receipts.
mod positions;

use crate::{
    files::{
        journal::Journal,
        operations::{self, Receipt, Stamp},
    },
    model::{Entry, Layout, Tab},
    shell, style,
};
use eframe::egui::{self, *};
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::{
    collections::{HashMap, HashSet, VecDeque},
    path::{Path, PathBuf},
    sync::{
        Arc,
        mpsc::{self, Receiver, Sender},
    },
    time::{Duration, Instant, UNIX_EPOCH},
};

#[derive(Clone, Default, Serialize, Deserialize)]
struct Rule {
    extensions: String,
    folder: PathBuf,
}
impl Rule {
    fn rank(&self, path: &Path) -> u8 {
        let ext = path
            .extension()
            .unwrap_or_default()
            .to_string_lossy()
            .to_lowercase();
        let mut rank = 0;
        for token in self
            .extensions
            .split(|c: char| c.is_whitespace() || ",;".contains(c))
            .filter(|s| !s.is_empty())
        {
            let pattern = token
                .trim_start_matches('!')
                .trim_start_matches("*.")
                .trim_start_matches('.')
                .to_lowercase();
            let score = if pattern == "*" {
                1
            } else if !ext.is_empty() && pattern == ext {
                3
            } else {
                0
            };
            if score > 0 && token.starts_with('!') {
                return 0;
            }
            rank = rank.max(score);
        }
        rank
    }
    #[cfg(test)]
    fn accepts(&self, path: &Path) -> bool {
        self.rank(path) > 0
    }
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
enum Mode {
    #[default]
    Link,
    Copy,
    Archive,
    Move,
}
impl Mode {
    fn operation(self) -> &'static str {
        match self {
            Self::Link => "Ярлык",
            Self::Copy => "Копия",
            Self::Archive => "Архив",
            Self::Move => "Перемещение",
        }
    }
    fn title(self) -> &'static str {
        match self {
            Self::Link => "Создать ярлыки",
            Self::Copy => "Копировать",
            Self::Archive => "Архивы ZIP",
            Self::Move => "Переместить",
        }
    }
    fn description(self) -> &'static str {
        match self {
            Self::Link => "Ярлыки в выбранных папках. Оригиналы останутся на месте.",
            Self::Archive => "Отдельный архив ZIP для каждого файла. Исходники сохраняются.",
            Self::Copy => "Копии сверяются с оригиналами. Исходные файлы останутся на месте.",
            Self::Move => {
                "Исходные файлы переедут в выбранные папки на том же диске. Нужны предпросмотр и подтверждение."
            }
        }
    }
    fn output(self, path: &Path, folder: &Path) -> Option<PathBuf> {
        if self == Self::Link {
            target(path, folder)
        } else if self == Self::Archive {
            let mut name = path.file_name()?.to_owned();
            name.push(".zip");
            Some(folder.join(name))
        } else {
            Some(folder.join(path.file_name()?))
        }
    }
}

#[derive(Clone)]
struct Candidate {
    choices: Arc<Vec<PathBuf>>,
    review: Option<&'static str>,
    file: Entry,
    folder: PathBuf,
    selected: bool,
    taken: bool,
    mode: Mode,
    before: Option<Stamp>,
}

fn check_rules(source: &Path, rules: &[Rule]) -> Result<(), String> {
    let base = source
        .canonicalize()
        .map_err(|e| format!("Не удалось открыть исходную папку — {e}"))?;
    let mut active = false;
    for rule in rules.iter().filter(|r| !r.folder.as_os_str().is_empty()) {
        if !rule.folder.is_absolute() || !rule.folder.is_dir() {
            return Err(format!("Папка недоступна — {}", rule.folder.display()));
        }
        if rule.extensions.trim().is_empty() {
            return Err("Укажите расширения файлов".into());
        }
        if rule.folder.canonicalize().map_err(|e| e.to_string())? == base {
            return Err("Для назначения выберите папку, отличную от исходной".into());
        }
        active = true;
    }
    if !active {
        return Err("Выберите папку хотя бы для одного правила".into());
    }
    Ok(())
}

fn target(path: &Path, folder: &Path) -> Option<PathBuf> {
    let mut stem = path.file_stem()?.to_owned();
    let url = path
        .extension()
        .is_some_and(|s| s.eq_ignore_ascii_case("url"));
    stem.push(if url { ".url" } else { ".lnk" });
    Some(folder.join(stem))
}

fn snapshot(source: &Path, rules: &[Rule]) -> Result<Vec<Entry>, String> {
    check_rules(source, rules)?;
    let mut files = Tab::new(source.to_owned()).entries()?;
    files.retain(|f| {
        !f.is_dir
            && operations::local_meta(&f.path).is_ok_and(|meta| eligible_attributes(&meta))
            && !f.name.starts_with("~$")
            && !matches!(
                f.path
                    .extension()
                    .unwrap_or_default()
                    .to_string_lossy()
                    .to_lowercase()
                    .as_str(),
                "tmp"
                    | "temp"
                    | "part"
                    | "partial"
                    | "crdownload"
                    | "download"
                    | "opdownload"
                    | "aria2"
                    | "!ut"
                    | "bc!"
            )
    });
    Ok(files)
}

fn eligible_attributes(meta: &std::fs::Metadata) -> bool {
    use std::os::windows::fs::MetadataExt;
    use windows_sys::Win32::Storage::FileSystem::{
        FILE_ATTRIBUTE_HIDDEN, FILE_ATTRIBUTE_SYSTEM, FILE_ATTRIBUTE_TEMPORARY,
    };
    // Do not hydrate placeholders just to gather a preview.
    const RECALL: u32 = 0x40000 | 0x400000;
    meta.file_attributes()
        & (FILE_ATTRIBUTE_TEMPORARY | FILE_ATTRIBUTE_SYSTEM | FILE_ATTRIBUTE_HIDDEN | RECALL)
        == 0
}
const QUICK_BYTES: u64 = 100 << 20;
const QUICK_COUNT: usize = 200;
fn preview_for(files: Vec<Entry>, rules: &[Rule], mode: Mode) -> Vec<Candidate> {
    let mut claimed = HashSet::new();
    let mut distinct = HashSet::new();
    let choices = Arc::new(
        rules
            .iter()
            .map(|rule| &rule.folder)
            .filter(|folder| {
                folder.is_absolute() && distinct.insert(crate::model::path_key(folder))
            })
            .cloned()
            .collect::<Vec<_>>(),
    );
    let mut rows: Vec<_> = files
        .into_iter()
        .filter_map(|file| {
            // Exact extensions outrank the wildcard. Keep the earlier row for ties.
            let rule = rules
                .iter()
                .rev()
                .filter(|r| !r.folder.as_os_str().is_empty())
                .map(|rule| (rule, rule.rank(&file.path)))
                .filter(|(_, rank)| *rank > 0)
                .max_by_key(|(_, rank)| *rank)?
                .0;
            let out = mode.output(&file.path, &rule.folder)?;
            let before = operations::stamp(&file.path).ok();
            let taken = out.try_exists().unwrap_or(true)
                || !claimed.insert(out.to_string_lossy().to_lowercase())
                || before.is_none();
            Some(Candidate {
                choices: choices.clone(),
                review: None,
                file,
                folder: rule.folder.clone(),
                selected: !taken,
                taken,
                mode,
                before,
            })
        })
        .collect();
    // Determine eligibility by size, then name, without changing the display order.
    let mut indices: Vec<_> = (0..rows.len()).filter(|i| !rows[*i].taken).collect();
    indices.sort_by_cached_key(|&i| (rows[i].file.size, rows[i].file.name.to_lowercase()));
    let mut left = QUICK_BYTES;
    for (rank, index) in indices.into_iter().enumerate() {
        let row = &mut rows[index];
        if rank >= QUICK_COUNT || row.file.size > left {
            row.selected = false;
            row.review = Some(if row.file.size > QUICK_BYTES {
                "больше 100 МиБ"
            } else {
                "вне лимита"
            });
        } else {
            left -= row.file.size;
        }
    }
    rows
}

fn reconcile(previous: Vec<Candidate>, rows: &mut [Candidate]) -> String {
    let mut old: HashMap<_, _> = previous
        .into_iter()
        .map(|r| (r.file.path.clone(), r))
        .collect();
    let mut added = 0;
    let mut changed = 0;
    let mut reserved = HashSet::new();
    for row in rows {
        if let Some(prior) = old.remove(&row.file.path) {
            let stable = row.before.is_some()
                && row.before == prior.before
                && row.mode == prior.mode
                && !prior.taken
                && !row.taken;
            // An override is valid only for the same verified input and one
            // of the active destinations. Refresh runs on the worker thread.
            if stable && row.folder != prior.folder && row.choices.contains(&prior.folder) {
                row.folder = prior.folder.clone();
                row.taken = row
                    .mode
                    .output(&row.file.path, &row.folder)
                    .is_none_or(|path| path.try_exists().unwrap_or(true));
            }
            if !stable || row.folder != prior.folder || row.taken {
                row.selected = false;
                row.review = Some("изменён");
                changed += 1;
            } else {
                // A formerly automatic choice cannot silently become an opt-in.
                row.selected = prior.selected && (row.review.is_none() || prior.review.is_some());
                if !row.selected && row.review.is_none() {
                    row.review = prior.review;
                }
            }
        } else {
            added += 1;
            row.selected = false;
            row.review = Some("новый");
        }
        if !row.taken
            && let Some(path) = row.mode.output(&row.file.path, &row.folder)
            && !reserved.insert(crate::model::path_key(&path))
        {
            row.taken = true;
            row.selected = false;
        }
    }
    format!(
        "Новых — {added}, изменённых — {changed}, исчезло — {}. Проверьте выбор.",
        old.len()
    )
}
#[cfg(test)]
fn preview(files: Vec<Entry>, rules: &[Rule]) -> Vec<Candidate> {
    preview_for(files, rules, Mode::Link)
}

#[cfg(test)]
fn create(row: &Candidate) -> Result<Receipt, String> {
    create_recorded(row, |_| Ok(()))
}
fn create_recorded(
    row: &Candidate,
    checkpoint: impl FnOnce(Stamp) -> Result<(), String>,
) -> Result<Receipt, String> {
    let path = &row.file.path;
    let info = operations::local_meta(path)?;
    let modified = info
        .modified()
        .unwrap_or(UNIX_EPOCH)
        .duration_since(UNIX_EPOCH)
        .map_or(0, |t| t.as_secs());
    let before = row.before.ok_or("Не удалось подтвердить источник")?;
    if !info.is_file()
        || !eligible_attributes(&info)
        || info.len() != row.file.size
        || modified != row.file.modified
        || operations::stamp(path)? != before
    {
        return Err("Файл изменился. Обновите список".into());
    }
    let out = row
        .mode
        .output(path, &row.folder)
        .ok_or("Нет имени файла")?;
    if out.try_exists().map_err(|e| e.to_string())? {
        return Err("Это имя уже занято".into());
    }
    if row.mode == Mode::Move {
        operations::move_checked(path, &out, before)?;
        return Ok(Receipt::moved(
            row.mode.operation(),
            path.clone(),
            out,
            before,
        ));
    }
    let temp = operations::stage(&row.folder)?;
    let mut staged = temp.path().join("payload");
    match row.mode {
        Mode::Copy => operations::copy_verified(path, &staged)?,
        Mode::Archive => operations::archive_file(path, &staged, before)?,
        Mode::Link => staged = shell::link(path, temp.path())?,
        Mode::Move => unreachable!(),
    }
    if operations::stamp(path)? != before {
        return Err("Изменился исходный файл".into());
    }
    let id = operations::stamp(&staged)?;
    // Record the identity before publishing the result, never infer ownership by content.
    checkpoint(id)?;
    operations::move_checked(&staged, &out, id)?;
    Ok(Receipt::verified(row.mode.operation(), out, id))
}

struct Batch {
    message: String,
    receipts: Vec<Receipt>,
    // Keep the checked file plan if only the final icon write needs replay.
    retry_icons: bool,
}
impl From<String> for Batch {
    fn from(message: String) -> Self {
        Self {
            message,
            receipts: Vec::new(),
            retry_icons: false,
        }
    }
}

#[cfg(test)]
fn apply(rows: Vec<Candidate>, cancelled: impl Fn() -> bool) -> Batch {
    apply_recorded(rows, cancelled, None, None)
}
fn apply_recorded(
    rows: Vec<Candidate>,
    cancelled: impl Fn() -> bool,
    icons: Option<Journal>,
    mut journal: Option<(Journal, Vec<Planned>)>,
) -> Batch {
    // The local worker sees only selected items already recorded in the
    // pending plan. No coordinates belong in the plan or exported layout.
    let captured = icons
        .as_ref()
        .zip(journal.as_ref())
        .filter(|(_, (_, plan))| plan.iter().any(|item| item.mode == Mode::Move))
        .map(|(file, (_, plan))| {
            let saved = positions::capture(plan);
            // Persist hints before any rename. If the icon journal alone is
            // unavailable, retain the in-memory copy for the normal commit.
            let staged = !saved.is_empty() && positions::stage(file, &saved).is_ok();
            (file, saved, staged)
        });
    let mut receipts = Vec::new();
    let mut errors = 0;
    let mut reason = String::new();
    let mode = rows.first().map(|r| r.mode).unwrap_or_default();
    for row in rows.into_iter().filter(|r| r.selected && !r.taken) {
        if cancelled() {
            break;
        }
        match create_recorded(&row, |stamp| {
            if let Some((file, plan)) = &mut journal {
                let item = plan
                    .iter_mut()
                    .find(|p| {
                        p.source == row.file.path && p.folder == row.folder && p.mode == row.mode
                    })
                    .ok_or("Элемент отсутствует в плане")?;
                item.output = Some(stamp);
                file.save(plan)?;
            }
            Ok(())
        }) {
            Ok(receipt) => receipts.push(receipt),
            Err(e) => {
                errors += 1;
                if errors == 1 {
                    reason = format!("{} — {e}", row.file.name);
                }
            }
        }
    }
    let count = receipts.len();
    let mut message = if errors == 0 {
        let what = match mode {
            Mode::Link => "Создано ярлыков",
            Mode::Copy => "Создано копий",
            Mode::Archive => "Создано архивов",
            Mode::Move => "Перемещено файлов",
        };
        format!("{what} — {count}")
    } else {
        format!("Готово — {count}, ошибок — {errors}. {reason}")
    };
    let mut retry_icons = false;
    if let Some((file, saved, staged)) = captured
        && (staged || !receipts.is_empty())
        && positions::commit(file, saved, &receipts).is_err()
    {
        retry_icons = staged && !receipts.is_empty();
        if retry_icons {
            message.push_str(". Координаты сохранены предварительно. Повторите проверку истории.");
        } else {
            message.push_str(". Не удалось сохранить расположение значков.");
        }
    }
    Batch {
        message,
        receipts,
        retry_icons,
    }
}

// Ignore everything present at activation. Require two matching observations
// of a new file before linking so we usually avoid half-written downloads.
#[derive(Clone, Copy, PartialEq, Eq)]
struct Observation {
    size: u64,
    modified: u64,
    created: u64,
    identity: Option<Stamp>,
}
#[derive(Default)]
struct Settling {
    known: HashSet<PathBuf>,
    pending: HashMap<PathBuf, (Observation, Instant)>,
}

impl Settling {
    fn start(files: Vec<Entry>) -> Self {
        Self {
            known: files.into_iter().map(|f| f.path).collect(),
            ..Self::default()
        }
    }
    #[cfg(test)]
    fn changes(&mut self, files: Vec<Entry>) -> Vec<Entry> {
        self.changes_at(files, Instant::now(), Duration::ZERO)
    }
    fn changes_at(&mut self, files: Vec<Entry>, now: Instant, delay: Duration) -> Vec<Entry> {
        let live: HashSet<_> = files.iter().map(|f| &f.path).collect();
        self.known.retain(|path| live.contains(path));
        self.pending.retain(|path, _| live.contains(path));
        files
            .into_iter()
            .filter(|f| {
                if self.known.contains(&f.path) {
                    return false;
                }
                // Entry timestamps are displayed in seconds. Use the underlying
                // volume, file ID and 100 ns write time to catch a fast rewrite.
                let identity = if f.path.is_absolute() {
                    let Ok(identity) = operations::stamp(&f.path) else {
                        self.pending.remove(&f.path);
                        return false;
                    };
                    Some(identity)
                } else {
                    None
                };
                let stamp = Observation {
                    size: f.size,
                    modified: f.modified,
                    created: f.created,
                    identity,
                };
                let Some((old, since)) = self.pending.get(&f.path).copied() else {
                    self.pending.insert(f.path.clone(), (stamp, now));
                    return false;
                };
                if stamp != old {
                    self.pending.insert(f.path.clone(), (stamp, now));
                    return false;
                }
                if now.saturating_duration_since(since) < delay {
                    return false;
                }
                self.pending.remove(&f.path);
                self.known.insert(f.path.clone())
            })
            .collect()
    }
}

const DELAYS: [(u64, &str); 6] = [
    (10, "10 секунд"),
    (60, "1 минута"),
    (300, "5 минут"),
    (1800, "30 минут"),
    (3600, "1 час"),
    (43200, "12 часов"),
];
fn delay_index(seconds: u64) -> usize {
    DELAYS
        .iter()
        .position(|entry| entry.0 == seconds)
        .unwrap_or(0)
}
struct Watch {
    // Dropping the sender ends the worker, even when the page is closed.
    _stop: Sender<()>,
    progress: Receiver<Result<Vec<Candidate>, String>>,
}

impl Watch {
    fn start(rules: Vec<Rule>, mode: Mode, source: Option<PathBuf>, delay: u64) -> Self {
        // Monitoring is read-only. Only the owner of the active watch may
        // commit its next batch, after persisting an undo plan for moves.
        let (tx, progress) = mpsc::sync_channel(2);
        let (stop, cancelled) = mpsc::channel();
        std::thread::spawn(move || {
            let source = source.unwrap_or_else(shell::desktop);
            let mut tracker = match snapshot(&source, &rules) {
                Ok(files) => Settling::start(files),
                Err(e) => {
                    let _ = tx.send(Err(e));
                    return;
                }
            };
            let _ = tx.send(Ok(Vec::new()));
            while let Err(mpsc::RecvTimeoutError::Timeout) =
                cancelled.recv_timeout(Duration::from_secs(3))
            {
                let files = match snapshot(&source, &rules) {
                    Ok(files) => files,
                    Err(e) => {
                        let _ = tx.send(Err(format!("Отслеживание остановлено. {e}")));
                        break;
                    }
                };
                let rows = preview_for(
                    tracker.changes_at(files, Instant::now(), Duration::from_secs(delay)),
                    &rules,
                    mode,
                );
                if rows.iter().any(|r| r.selected) && tx.send(Ok(rows)).is_err() {
                    break;
                }
            }
        });
        Self {
            _stop: stop,
            progress,
        }
    }
}

fn legacy_mode() -> Mode {
    Mode::Move
}
#[derive(Serialize, Deserialize, Clone)]
struct Planned {
    #[serde(default = "legacy_mode")]
    mode: Mode,
    #[serde(default)]
    output: Option<Stamp>,
    source: PathBuf,
    folder: PathBuf,
    before: Stamp,
    size: u64,
    modified: u64,
}

struct Recovery {
    ready: Vec<Candidate>,
    done: Vec<Receipt>,
    skipped: usize,
    icon_error: bool,
}

fn recover(plan: &[Planned], icons: Option<&Journal>) -> Recovery {
    let mut out = Recovery {
        ready: vec![],
        done: vec![],
        skipped: 0,
        icon_error: false,
    };
    for row in plan {
        let Some(to) = row.mode.output(&row.source, &row.folder) else {
            out.skipped += 1;
            continue;
        };
        if row.mode != Mode::Move
            && let Some(id) = row.output
            && operations::stamp(&to).ok() == Some(id)
        {
            out.done
                .push(Receipt::verified(row.mode.operation(), to, id));
        } else if row.mode == Mode::Move
            && matches!(row.source.try_exists(), Ok(false))
            && operations::stamp(&to).ok() == Some(row.before)
        {
            out.done.push(Receipt::moved(
                "Перемещение",
                row.source.clone(),
                to,
                row.before,
            ));
        } else if matches!(to.try_exists(), Ok(false))
            && operations::stamp(&row.source).ok() == Some(row.before)
        {
            out.ready.push(Candidate {
                choices: Default::default(),
                review: None,
                file: Entry {
                    created: 0,
                    name: short(&row.source),
                    path: row.source.clone(),
                    is_dir: false,
                    size: row.size,
                    modified: row.modified,
                },
                folder: row.folder.clone(),
                selected: true,
                taken: false,
                mode: row.mode,
                before: Some(row.before),
            });
        } else {
            out.skipped += 1;
        }
    }
    // Never touch live icons during recovery. Only verified receipts may
    // promote pending coordinates for a later, explicitly confirmed undo.
    out.icon_error =
        icons.is_some_and(|file| positions::recover_checked(file, plan, &out.done).is_err());
    out
}

enum Output {
    Recovered(Recovery),
    Preview(Vec<Candidate>),
    Reconciled(Vec<Candidate>, String),
    Message(String),
    Applied(Batch),
    Undone(usize, Receipt),
}

fn undo_confirmed(i: usize, mut receipt: Receipt, icons: Option<Journal>) -> Output {
    match receipt.undo() {
        Ok(_) => {
            if let Some(file) = &icons {
                // Icon placement is best-effort. The file is already back.
                positions::restore_after_undo(file, &receipt);
            }
            Output::Undone(i, receipt)
        }
        Err(e) => Output::Message(e),
    }
}

pub struct Organizer {
    delay: u64,
    journal: Option<Journal>,
    icons: Option<Journal>,
    pending: Option<Journal>,
    plan: Vec<Planned>,
    reviewing: bool,
    mode: Mode,
    source: Option<PathBuf>,
    history: VecDeque<Receipt>,
    show_history: bool,
    undo: Option<usize>,
    confirm_move: bool,
    auto_confirm: Option<PathBuf>,
    rules: Vec<Rule>,
    rows: Option<Vec<Candidate>>,
    job: Option<Receiver<Output>>,
    watch: Option<Watch>,
    message: String,
}

impl Default for Organizer {
    fn default() -> Self {
        let rules = [
            "pdf doc docx txt xlsx pptx",
            "jpg jpeg png webp",
            "zip rar 7z",
        ]
        .into_iter()
        .map(|s| Rule {
            extensions: s.into(),
            ..Rule::default()
        })
        .collect();
        Self {
            rules,
            delay: DELAYS[0].0,
            journal: None,
            icons: None,
            pending: None,
            plan: Vec::new(),
            reviewing: false,
            rows: None,
            job: None,
            watch: None,
            mode: Mode::default(),
            source: None,
            history: VecDeque::new(),
            show_history: false,
            undo: None,
            confirm_move: false,
            auto_confirm: None,
            message: String::new(),
        }
    }
}

impl Organizer {
    pub fn can_rebase(&self) -> bool {
        !self.busy()
            && self.rows.is_none()
            && self.plan.is_empty()
            && self.undo.is_none()
            && self.auto_confirm.is_none()
    }
    pub fn rebase(&mut self, from: &Path, to: &Path) {
        for path in self
            .rules
            .iter_mut()
            .map(|rule| &mut rule.folder)
            .chain(self.source.iter_mut())
        {
            if let Ok(relative) = path.strip_prefix(from) {
                let new = to.join(relative);
                if new.is_dir() {
                    *path = new;
                }
            }
        }
    }
    pub fn set_profile(&mut self, path: &Path) {
        let history = Journal::new(path, "organizer-history.dat");
        let pending = Journal::new(path, "organizer-pending.dat");
        if let Err(e) = history.load_history(&mut self.history) {
            self.message = e;
            return;
        }
        self.journal = Some(history);
        self.icons = Some(Journal::new(path, "organizer-icons.dat"));
        match pending.read::<Vec<Planned>>() {
            Ok(value) => {
                self.plan = value.unwrap_or_default();
                self.pending = Some(pending);
            }
            Err(e) => self.message = e,
        }
    }
    fn persist(&mut self) -> bool {
        if let Some(journal) = &self.journal
            && let Err(e) = journal.save_history(&self.history)
        {
            self.message = e;
            return false;
        }
        true
    }
    fn start_plan(&mut self) -> Result<(), String> {
        self.pending
            .as_ref()
            .ok_or("Журнал недоступен. Сортировка остановлена")?;
        let plan: Vec<_> = self
            .rows
            .iter()
            .flatten()
            .filter(|r| r.selected && !r.taken)
            .map(|r| {
                Ok::<_, String>(Planned {
                    mode: r.mode,
                    output: None,
                    source: r.file.path.clone(),
                    folder: r.folder.clone(),
                    before: r.before.ok_or("Не удалось подтвердить источник")?,
                    size: r.file.size,
                    modified: r.file.modified,
                })
            })
            .collect::<Result<_, _>>()?;
        if self.reviewing && !self.persist() {
            return Err(self.message.clone());
        }
        self.pending.as_ref().unwrap().save(&plan)?;
        self.plan = plan;
        self.reviewing = false;
        Ok(())
    }
    fn finish_plan(&mut self) {
        self.reviewing = false;
        if self.persist()
            && let Some(pending) = &self.pending
        {
            match pending.save(&Vec::<Planned>::new()) {
                Ok(()) => self.plan.clear(),
                Err(e) => self.message = e,
            }
        }
    }
    fn review(&mut self, recovery: Recovery) {
        let count = recovery.done.len();
        self.message = format!(
            "Выполнено — {count}, осталось — {}, конфликтов — {}",
            recovery.ready.len(),
            recovery.skipped
        );
        if recovery.icon_error {
            self.message.push_str(". Не удалось восстановить журнал значков. Можно повторить проверку при следующем запуске до завершения сортировки.");
        }
        for receipt in recovery.done {
            if !self.history.iter().any(|old| old.same_move(&receipt)) {
                self.history.push_front(receipt);
            }
        }
        self.history.truncate(200);
        if !self.persist() {
            return;
        }
        self.mode = recovery.ready.first().map_or_else(
            || self.plan.first().map_or(Mode::Move, |p| p.mode),
            |p| p.mode,
        );
        self.rows = Some(recovery.ready);
        self.reviewing = true;
    }

    pub fn busy(&self) -> bool {
        self.job.is_some() || self.watch.is_some()
    }
    pub fn new(v: &Value) -> Self {
        let mut organizer = Self {
            delay: DELAYS[delay_index(v["delay"].as_u64().unwrap_or(0))].0,
            ..Self::default()
        };
        if let Ok(rules) = serde_json::from_value(v.get("rules").unwrap_or(v).clone()) {
            organizer.rules = rules;
        }
        organizer.history = serde_json::from_value(v["history"].clone()).unwrap_or_default();
        organizer.history.truncate(200);
        organizer
    }
    pub fn value(&self) -> Value {
        if self.journal.is_some() {
            serde_json::json!({"rules":&self.rules,"delay":self.delay})
        } else {
            serde_json::json!({"rules":&self.rules,"history":&self.history,"delay":self.delay})
        }
    }
    fn applied(&mut self, batch: Batch) {
        self.message = batch.message;
        for item in batch.receipts {
            self.history.push_front(item);
        }
        self.history.truncate(200);
        self.persist();
    }
    pub fn tick(&mut self) {
        if self.job.is_none()
            && self.plan.is_empty()
            && let Some(watch) = &self.watch
        {
            match watch.progress.try_recv() {
                Ok(Ok(rows)) if rows.is_empty() => {
                    self.message = "Отслеживаю новые файлы до выхода".into()
                }
                Ok(Ok(rows)) => {
                    self.rows = Some(rows);
                    if let Err(e) = self.start_plan() {
                        self.message = e;
                        self.rows = None;
                        self.watch = None;
                        return;
                    }
                    let icons = self.icons.clone();
                    let journal = self.pending.clone().map(|p| (p, self.plan.clone()));
                    let rows = self.rows.take().unwrap();
                    let (tx, rx) = mpsc::channel();
                    self.job = Some(rx);
                    std::thread::spawn(move || {
                        let _ = tx.send(Output::Applied(apply_recorded(
                            rows,
                            || false,
                            icons,
                            journal,
                        )));
                    });
                }
                Ok(Err(e)) => {
                    self.message = e;
                    self.watch = None;
                }
                Err(mpsc::TryRecvError::Empty) => (),
                Err(mpsc::TryRecvError::Disconnected) => self.watch = None,
            }
        }
        if let Some(job) = &self.job {
            match job.try_recv() {
                Err(mpsc::TryRecvError::Empty) => return,
                Err(_) => self.message = "Не удалось завершить сортировку".into(),
                Ok(Output::Preview(mut items)) => {
                    if let Some(previous) = self.rows.take() {
                        self.message = reconcile(previous, &mut items);
                    }
                    self.rows = Some(items);
                }
                Ok(Output::Reconciled(items, message)) => {
                    self.rows = Some(items);
                    self.message = message;
                }
                Ok(Output::Message(text)) => self.message = text,
                Ok(Output::Applied(batch)) => {
                    let retry_icons = batch.retry_icons;
                    self.applied(batch);
                    if !retry_icons && !self.plan.is_empty() {
                        self.finish_plan();
                    }
                }
                Ok(Output::Recovered(recovery)) => self.review(recovery),
                Ok(Output::Undone(i, receipt)) => {
                    if let Some(item) = self.history.get_mut(i) {
                        *item = receipt;
                    }
                    self.message = "Операция отменена".into();
                    self.persist();
                }
            }
            self.job = None;
            if !self.plan.is_empty() {
                self.watch = None;
            }
        }
    }

    fn run(&mut self, ctx: Context, task: impl FnOnce() -> Output + Send + 'static) {
        let (tx, rx) = mpsc::channel();
        self.message.clear();
        self.job = Some(rx);
        std::thread::spawn(move || {
            let _ = tx.send(task());
            ctx.request_repaint();
        });
    }

    pub fn ui(&mut self, ui: &mut egui::Ui, layout: &Layout) {
        self.tick();
        ui.spacing_mut().item_spacing = vec2(6., 6.);
        ui.spacing_mut().button_padding = vec2(8., 5.);
        ui.horizontal(|ui| {
            style::title(ui, "Сортировка");
            ui.with_layout(egui::Layout::right_to_left(Align::Center), |ui| {
                if ui
                    .add_enabled(
                        self.rows.is_none() && self.job.is_none() && self.auto_confirm.is_none(),
                        Button::new(if self.show_history {
                            "К правилам".into()
                        } else {
                            format!("История · {}", self.history.len())
                        }),
                    )
                    .clicked()
                {
                    self.show_history = !self.show_history;
                    self.undo = None;
                }
                if !self.show_history && self.plan.is_empty() && self.auto_confirm.is_none() {
                    let mut enabled = self.watch.is_some();
                    let active = self.rules.iter().any(|r| !r.folder.as_os_str().is_empty());
                    if ui
                        .add_enabled(
                            self.job.is_none() && self.rows.is_none() && active,
                            Checkbox::new(&mut enabled, "Авто до выхода"),
                        )
                        .on_hover_text(
                            "Применять правила только к новым файлам. При перезапуске выключено.",
                        )
                        .changed()
                    {
                        if enabled && self.mode == Mode::Move {
                            self.auto_confirm =
                                Some(self.source.clone().unwrap_or_else(shell::desktop));
                            self.message.clear();
                        } else {
                            self.watch = enabled.then(|| {
                                Watch::start(
                                    self.rules.clone(),
                                    self.mode,
                                    self.source.clone(),
                                    self.delay,
                                )
                            });
                            self.message = if enabled {
                                "Подключаю папку…".into()
                            } else {
                                "Отслеживание выключено".into()
                            };
                        }
                    }
                }
            });
        });
        if !self.message.is_empty() {
            ui.add(Label::new(RichText::new(&self.message).color(style::accent(ui))).truncate())
                .on_hover_text(&self.message);
        }
        if self.job.is_some() {
            ui.horizontal(|ui| {
                ui.spinner();
                ui.label("Обрабатываю файлы…");
            });
            return;
        }
        if self.show_history {
            self.history_ui(ui);
            return;
        }
        if let Some(source) = self.auto_confirm.clone() {
            ui.label("Автоматически перемещать новые файлы до выхода?");
            ui.label(format!("Из папки «{}»", source.display()));
            ui.weak(format!("Новые файлы исчезнут из исходной папки после проверки и ожидания ({}). Уже существующие файлы останутся на месте. Перенос только в пределах диска. Отмена доступна в истории.",DELAYS[delay_index(self.delay)].1));
            ui.horizontal_wrapped(|ui| {
                if style::primary(ui, "Разрешить автоперенос").clicked() {
                    self.auto_confirm = None;
                    self.watch = Some(Watch::start(
                        self.rules.clone(),
                        Mode::Move,
                        Some(source),
                        self.delay,
                    ));
                    self.message = "Подключаю папку…".into();
                }
                if ui.button("Отмена").clicked() {
                    self.auto_confirm = None;
                }
            });
            ScrollArea::vertical().id_salt("auto-rules").show(ui, |ui| {
                for rule in self
                    .rules
                    .iter()
                    .filter(|rule| !rule.folder.as_os_str().is_empty())
                {
                    ui.label(format!("{} → {}", rule.extensions, rule.folder.display()));
                }
            });
            return;
        }
        if !self.plan.is_empty() && !self.reviewing {
            ui.label(format!("Прервана сортировка · {} файлов", self.plan.len()));
            ui.weak("Сверьте файлы с локальным журналом. Продолжение потребует отдельного подтверждения.");
            if style::primary(ui, "Проверить и восстановить историю").clicked()
            {
                let plan = self.plan.clone();
                let icons = self.icons.clone();
                self.run(ui.ctx().clone(), move || {
                    Output::Recovered(recover(&plan, icons.as_ref()))
                });
            }
            return;
        }
        ui.add_enabled_ui(self.rows.is_none() && self.watch.is_none(), |ui| {
            ui.horizontal(|ui| {
                ComboBox::from_id_salt("action")
                    .width(155.)
                    .selected_text(self.mode.title())
                    .show_ui(ui, |ui| {
                        for m in [Mode::Link, Mode::Copy, Mode::Archive, Mode::Move] {
                            ui.selectable_value(&mut self.mode, m, m.title());
                        }
                    });
                ui.weak("Из");
                if style::glyph(ui, style::FOLDER, "Выбрать исходную папку").clicked()
                    && let Some(folder) = rfd::FileDialog::new()
                        .set_title("Исходная папка")
                        .pick_folder()
                {
                    self.source = Some(folder);
                }
                if let Some(path) = &self.source {
                    if style::glyph(ui, style::CLOSED, "Вернуть рабочий стол").clicked()
                    {
                        self.source = None;
                    } else {
                        ui.add(Label::new(short(path)).truncate())
                            .on_hover_text(path.display().to_string());
                    }
                } else {
                    ui.label("Рабочий стол");
                }
            });
        });
        ui.weak(if self.watch.is_some() && self.mode == Mode::Move {
            "Новые файлы автоматически перемещаются по правилам до выхода."
        } else {
            self.mode.description()
        });
        if self.rows.is_some() {
            self.show_preview(ui);
        } else {
            self.show_rules(ui, layout);
        }
    }
    fn history_ui(&mut self, ui: &mut Ui) {
        if self.watch.is_some() {
            ui.weak("Остановите автосортировку, чтобы отменять операции.");
        } else {
            ui.weak("Последние 200 операций. Отмена доступна для неизменённых файлов из локального журнала.");
        }
        if let Some(i) = self.undo
            && let Some(item) = self.history.get(i)
        {
            style::caption(ui, "Отменить операцию?");
            ui.label(item.output.display().to_string());
            if let Some(path) = &item.source {
                ui.label(format!("Вернуть в «{}» без замены.", path.display()));
                if self.icons.is_some() {
                    ui.weak("Если файл был на рабочем столе, попробуем вернуть значок на прежнее место. Автоупорядочение Windows останется без изменений.");
                }
            } else {
                ui.label("Перенести в соседнюю папку «Glide Rust — отменённые». Файл останется на диске.");
            }
            let receipt = item.clone();
            ui.horizontal(|ui| {
                if style::primary(ui, "Подтвердить").clicked() {
                    self.undo = None;
                    let icons = self.icons.clone();
                    self.run(ui.ctx().clone(), move || undo_confirmed(i, receipt, icons));
                }
                if ui.button("Назад").clicked() {
                    self.undo = None;
                }
            });
            return;
        }
        if self.history.is_empty() {
            ui.weak("Операций ещё не было.");
        }
        ScrollArea::vertical()
            .id_salt("organizer-history")
            .show(ui, |ui| {
                for (i, entry) in self.history.iter().enumerate() {
                    ui.push_id(i, |ui| {
                        ui.horizontal(|ui| {
                            let path = entry.undone.as_ref().unwrap_or(&entry.output);
                            if style::glyph(ui, style::FOLDER, "Показать в Проводнике").clicked()
                                && let Err(e) = shell::reveal(path)
                            {
                                self.message = e;
                            }
                            if ui
                                .add_enabled(
                                    self.watch.is_none() && entry.can_undo(),
                                    Button::new("Отменить…"),
                                )
                                .clicked()
                            {
                                self.undo = Some(i);
                            }
                            ui.add(
                                Label::new(format!(
                                    "{}    {}    {}",
                                    entry.time,
                                    if entry.undone.is_some() {
                                        "Отменено"
                                    } else {
                                        &entry.operation
                                    },
                                    short(path)
                                ))
                                .truncate(),
                            )
                            .on_hover_text(path.display().to_string());
                        });
                    });
                }
            });
    }
    fn show_rules(&mut self, ui: &mut Ui, layout: &Layout) {
        let tabs: Vec<_> = layout.panels.iter().flat_map(|p| &p.tabs).collect();
        let locked = self.watch.is_some();
        ui.add_enabled_ui(!locked, |ui| {
            ui.horizontal_wrapped(|ui| {
                ui.weak("После последнего изменения");
                ComboBox::from_id_salt("organization-delay")
                    .selected_text(DELAYS[delay_index(self.delay)].1)
                    .show_ui(ui, |ui| {
                        for (seconds, label) in DELAYS {
                            ui.selectable_value(&mut self.delay, seconds, label);
                        }
                    });
            })
        });
        ui.add_enabled_ui(!locked, |ui| {
            ui.horizontal(|ui| {
                if ui.button("+ Правило").clicked() {
                    self.rules.push(Rule::default());
                }
                if style::primary(ui, "Предпросмотр").clicked() {
                    let rules = self.rules.clone();
                    let mode = self.mode;
                    let source = self.source.clone();
                    self.run(ui.ctx().clone(), move || {
                        match snapshot(&source.unwrap_or_else(shell::desktop), &rules) {
                            Ok(files) => Output::Preview(preview_for(files, &rules, mode)),
                            Err(e) => Output::Message(e),
                        }
                    });
                }
            });
            ui.weak(if locked {
                "Для изменения правил выключите отслеживание."
            } else {
                "Точное расширение важнее *. При равенстве действует верхнее правило. Пример исключения — * !tmp."
            });
            let mut remove = None;
            let mut move_up = None;
            ScrollArea::vertical().id_salt("rules").show(ui, |ui| {
                for (i, rule) in self.rules.iter_mut().enumerate() {
                    ui.push_id(i, |ui| {
                        ui.horizontal(|ui| {
                            let width = ((ui.available_width() - 128.) * 0.5).max(75.);
                            ui.add(
                                TextEdit::singleline(&mut rule.extensions)
                                    .desired_width(width - 12.)
                                    .margin(5)
                                    .hint_text("pdf txt docx"),
                            );
                            let current = tabs
                                .iter()
                                .find(|t| t.folder == rule.folder)
                                .map(|t| t.name.clone())
                                .unwrap_or_else(|| {
                                    if rule.folder.as_os_str().is_empty() {
                                        "Выбрать вкладку".into()
                                    } else {
                                        short(&rule.folder)
                                    }
                                });
                            ComboBox::from_id_salt("folder")
                                .width(width)
                                .selected_text(current)
                                .truncate()
                                .show_ui(ui, |ui| {
                                    ui.selectable_value(
                                        &mut rule.folder,
                                        PathBuf::new(),
                                        "Пропустить",
                                    );
                                    for tab in &tabs {
                                        ui.selectable_value(
                                            &mut rule.folder,
                                            tab.folder.clone(),
                                            &tab.name,
                                        )
                                        .on_hover_text(tab.folder.display().to_string());
                                    }
                                })
                                .response
                                .on_hover_text(rule.folder.display().to_string());
                            if style::glyph(ui, style::FOLDER, "Выбрать другую папку").clicked()
                                && let Some(folder) = rfd::FileDialog::new()
                                    .set_title("Папка для файлов")
                                    .pick_folder()
                            {
                                rule.folder = folder;
                            }
                            if ui
                                .add_enabled(
                                    i > 0,
                                    Button::new(
                                        RichText::new("\u{e70e}").font(style::symbols(14.)),
                                    )
                                    .min_size(vec2(30., 30.))
                                    .frame_when_inactive(false),
                                )
                                .on_hover_text("Поднять правило выше")
                                .clicked()
                            {
                                move_up = Some(i);
                            }
                            if style::glyph(ui, style::CLOSED, "Убрать правило").clicked()
                            {
                                remove = Some(i);
                            }
                        });
                    });
                }
            });
            if let Some(i) = remove {
                self.rules.remove(i);
            } else if let Some(i) = move_up {
                self.rules.swap(i, i - 1);
            }
        });
    }

    fn refresh_preview(&mut self, ui: &Ui) {
        let Some(prior) = self.rows.clone() else {
            return;
        };
        let rules = self.rules.clone();
        let source = self.source.clone();
        let mode = self.mode;
        self.run(ui.ctx().clone(), move || {
            match snapshot(&source.unwrap_or_else(shell::desktop), &rules) {
                Ok(files) => {
                    let mut rows = preview_for(files, &rules, mode);
                    let message = reconcile(prior, &mut rows);
                    Output::Reconciled(rows, message)
                }
                Err(e) => Output::Message(e),
            }
        });
    }

    fn show_preview(&mut self, ui: &mut Ui) {
        let rows = self.rows.as_mut().unwrap();
        let count = rows.iter().filter(|r| r.selected).count();
        let mut back = false;
        let mut submit = false;
        let mut rescan = false;
        if self.confirm_move {
            ui.label(format!("Переместить выбранные файлы ({count})? Они исчезнут из исходной папки. Вернуть неизменённые файлы можно через историю."));
            ui.horizontal(|ui| {
                submit = style::primary(ui, "Да, переместить").clicked();
                if ui.button("Назад").clicked() {
                    self.confirm_move = false;
                }
            });
            if submit {
                self.confirm_move = false;
                if let Err(e) = self.start_plan() {
                    self.message = e;
                    return;
                }
                let icons = self.icons.clone();
                let journal = self.pending.clone().map(|p| (p, self.plan.clone()));
                let rows = self.rows.take().unwrap();
                self.run(ui.ctx().clone(), move || {
                    Output::Applied(apply_recorded(rows, || false, icons, journal))
                });
            }
            return;
        }
        ui.horizontal(|ui| {
            back = ui
                .button(if self.reviewing {
                    "Завершить без продолжения"
                } else {
                    "К правилам"
                })
                .clicked();
            if !self.reviewing {
                rescan = ui
                    .button("Обновить")
                    .on_hover_text("Сохранить выбор. Новые и изменённые файлы потребуют проверки.")
                    .clicked();
            }
            if !rows.is_empty() {
                if ui
                    .button(if count == 0 {
                        "Выбрать все"
                    } else {
                        "Снять выбор"
                    })
                    .clicked()
                {
                    for row in &mut *rows {
                        row.selected = count == 0 && !row.taken;
                    }
                }
                submit = ui
                    .add_enabled_ui(count > 0, |ui| {
                        style::primary(ui, &format!("{} · {count}", self.mode.title()))
                    })
                    .inner
                    .clicked();
            }
        });
        if rows.is_empty() {
            ui.weak("Нет файлов, подходящих под правила.");
        }
        if rows.iter().any(|r| r.review.is_some()) {
            ui.weak("Быстрый выбор — до 200 файлов и 100 МиБ. Остальные можно отметить вручную.");
        }
        if rows.iter().any(|r| r.taken) {
            ui.weak("Пропускаем занятые имена, ссылки и недоступные файлы.");
        }
        ScrollArea::vertical().id_salt("preview").show(ui, |ui| {
            for row in rows {
                ui.horizontal(|ui| {
                    let width = ui.available_width();
                    ui.add_enabled(!row.taken, Checkbox::without_text(&mut row.selected));
                    let file = short(&row.file.path);
                    ui.add_sized([width * 0.46, 26.], Label::new(file).truncate())
                        .on_hover_text(row.file.path.display().to_string());
                    let mut note = format!("→  {}", short(&row.folder));
                    if row.taken {
                        note.push_str(" · занято");
                    } else if let Some(reason) = row.review {
                        note = format!("{} · {note}", reason);
                    }
                    if row.choices.len() > 1 && !self.reviewing && !row.taken {
                        egui::ComboBox::from_id_salt(("destination", &row.file.path))
                            .width(ui.available_width().max(56.))
                            .selected_text(note)
                            .show_ui(ui, |ui| {
                                for folder in row.choices.iter() {
                                    if ui
                                        .selectable_value(
                                            &mut row.folder,
                                            folder.clone(),
                                            short(folder),
                                        )
                                        .on_hover_text(folder.display().to_string())
                                        .changed()
                                    {
                                        rescan = true;
                                    }
                                }
                            })
                            .response
                            .on_hover_text(format!(
                                "Сменить папку назначения для этого файла\n{}",
                                row.folder.display()
                            ));
                    } else {
                        ui.add(Label::new(RichText::new(note).weak()).truncate())
                            .on_hover_text(row.folder.display().to_string());
                    }
                });
            }
        });
        if rescan {
            self.refresh_preview(ui);
        } else if back {
            self.rows = None;
            if self.reviewing {
                self.finish_plan();
            }
        } else if submit && self.mode == Mode::Move {
            self.confirm_move = true;
        } else if submit {
            if let Err(e) = self.start_plan() {
                self.message = e;
                return;
            }
            let icons = self.icons.clone();
            let journal = self.pending.clone().map(|p| (p, self.plan.clone()));
            let rows = self.rows.take().unwrap();
            self.run(ui.ctx().clone(), move || {
                Output::Applied(apply_recorded(rows, || false, icons, journal))
            });
        }
    }
}

fn short(path: &Path) -> String {
    path.file_name()
        .unwrap_or(path.as_os_str())
        .to_string_lossy()
        .into_owned()
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::fs;

    #[test]
    fn parity08_icon_journal_is_private_and_never_accepted_from_import() {
        let mut organizer = Organizer::new(&serde_json::json!({"icons": [{"point": [10, 20]}]}));
        assert!(organizer.icons.is_none());
        let before = organizer.value();
        organizer.icons = Some(Journal::new(
            Path::new("fixture.json"),
            "organizer-icons.dat",
        ));
        assert_eq!(organizer.value(), before);
        assert!(before.get("icons").is_none());
        assert!(!before.to_string().contains("organizer-icons.dat"));
    }

    fn file(name: &str) -> Entry {
        Entry {
            created: 0,
            path: PathBuf::from(name),
            name: name.into(),
            is_dir: false,
            modified: 1,
            size: 1,
        }
    }

    #[test]
    fn parity_scanner_keeps_all_download_controls_out_of_the_plan() {
        let root = tempfile::tempdir().unwrap();
        let dst = root.path().join("Итог");
        fs::create_dir(&dst).unwrap();
        let rules = vec![Rule {
            extensions: "*".into(),
            folder: dst,
        }];
        for name in [
            "готово.txt",
            "x.temp",
            "a.OPDOWNLOAD",
            "b.aria2",
            "c.!ut",
            "d.bc!",
            "e.crdownload",
            "~$отчёт.docx",
        ] {
            fs::write(root.path().join(name), "образец").unwrap();
        }
        let entries = snapshot(root.path(), &rules).unwrap();
        assert_eq!(
            entries.iter().map(|item| &*item.name).collect::<Vec<_>>(),
            ["готово.txt"]
        );
    }

    #[test]
    fn parity_quick_selection_stops_at_200_files_even_with_more_matches() {
        let root = tempfile::tempdir().unwrap();
        let dst = root.path().join("Итог");
        fs::create_dir(&dst).unwrap();
        let rules = vec![Rule {
            extensions: "*".into(),
            folder: dst,
        }];
        for n in 0..203 {
            fs::write(root.path().join(format!("{n:03}.txt")), "x").unwrap();
        }
        let candidates = preview_for(snapshot(root.path(), &rules).unwrap(), &rules, Mode::Move);
        assert_eq!(candidates.iter().filter(|item| item.selected).count(), 200);
    }

    #[test]
    fn parity_quick_selection_limit_includes_exactly_100_mib() {
        let root = tempfile::tempdir().unwrap();
        let dst = root.path().join("Итог");
        fs::create_dir(&dst).unwrap();
        let rules = vec![Rule {
            extensions: "*".into(),
            folder: dst,
        }];
        for name in ["1.bin", "2.bin", "3.bin"] {
            fs::write(root.path().join(name), "x").unwrap();
        }
        let mut entries = snapshot(root.path(), &rules).unwrap();
        // ApplyQuickBatchLimit sorts small files first even when a boundary
        // file appears earlier in the original enumeration.
        for (entry, length) in entries.iter_mut().zip([100 << 20, 1, (100 << 20) + 1]) {
            entry.size = length;
        }
        let by_size: Vec<_> = preview_for(entries.clone(), &rules, Mode::Copy)
            .into_iter()
            .filter(|item| item.selected)
            .map(|item| item.file.size)
            .collect();
        assert_eq!(by_size, vec![1]);
        entries[1].size = (100 << 20) + 2;
        let selected: Vec<_> = preview_for(entries, &rules, Mode::Copy)
            .into_iter()
            .filter(|item| item.selected)
            .map(|item| item.file.size)
            .collect();
        assert_eq!(selected, vec![100 << 20]);
    }

    #[test]
    fn parity_watcher_persists_only_a_supported_delay_never_permission() {
        for (delay, expected) in [
            (10, 10),
            (60, 60),
            (300, 300),
            (1800, 1800),
            (3600, 3600),
            (43200, 43200),
            (0, 10),
            (45, 10),
            (-60, 10),
        ] {
            let view = Organizer::new(&serde_json::json!({"delay":delay,"auto":true}));
            assert!(view.watch.is_none());
            assert_eq!(view.value()["delay"], expected);
        }
    }

    #[test]
    fn parity_rescan_preserves_reviewed_selection_and_marks_new_items_for_review() {
        let root = tempfile::tempdir().unwrap();
        let dst = root.path().join("Итог");
        fs::create_dir(&dst).unwrap();
        let rules = vec![Rule {
            extensions: "txt".into(),
            folder: dst,
        }];
        for name in ["a.txt", "b.txt", "c.txt"] {
            fs::write(root.path().join(name), "один").unwrap();
        }
        let candidates = || preview_for(snapshot(root.path(), &rules).unwrap(), &rules, Mode::Move);
        let mut old = candidates();
        old.iter_mut()
            .find(|r| r.file.name == "b.txt")
            .unwrap()
            .selected = false;
        fs::write(root.path().join("d.txt"), "новый").unwrap();
        fs::write(root.path().join("c.txt"), "изменённый").unwrap();
        let (tx, rx) = mpsc::channel();
        tx.send(Output::Preview(candidates())).ok().unwrap();
        let mut app = Organizer {
            rows: Some(old),
            job: Some(rx),
            ..Default::default()
        };
        app.tick();
        let scanned = app.rows.unwrap();
        assert_eq!(scanned.len(), 4);
        let selected: Vec<_> = scanned
            .iter()
            .filter(|r| r.selected)
            .map(|r| &*r.file.name)
            .collect();
        assert_eq!(selected, ["a.txt"]);
    }

    #[test]
    fn parity_rescan_keeps_only_valid_manual_buckets_and_rechecks_conflicts() {
        let root = tempfile::tempdir().unwrap();
        let docs = root.path().join("Документы");
        let other = root.path().join("Прочее");
        let foreign = root.path().join("Не из правил");
        for folder in [&docs, &other, &foreign] {
            fs::create_dir(folder).unwrap();
        }
        let rules = vec![
            Rule {
                extensions: "txt".into(),
                folder: docs.clone(),
            },
            Rule {
                extensions: "*".into(),
                folder: other.clone(),
            },
        ];
        let a = root.path().join("a.txt");
        fs::write(&a, "тест").unwrap();
        let scan = || preview_for(snapshot(root.path(), &rules).unwrap(), &rules, Mode::Copy);
        let mut old = scan();
        old[0].folder = other.clone();
        let mut next = scan();
        reconcile(old, &mut next);
        assert_eq!(next[0].folder, other);
        assert!(next[0].selected && !next[0].taken);
        let mut stale = scan();
        stale[0].folder = foreign;
        let mut checked = scan();
        reconcile(stale, &mut checked);
        assert_eq!(checked[0].folder, docs);
        assert!(!checked[0].selected);
        fs::write(other.join("a.txt"), "занято").unwrap();
        let mut locked = scan();
        reconcile(next, &mut locked);
        assert!(!locked[0].selected && locked[0].taken);
        assert!(apply(locked, || false).receipts.is_empty());
        assert_eq!(fs::read_to_string(other.join("a.txt")).unwrap(), "занято");
        assert_eq!(fs::read_to_string(a).unwrap(), "тест");
        assert!(!docs.join("a.txt").exists());
    }

    #[test]
    fn parity_rescan_loses_automatic_selection_when_quick_limit_is_exceeded() {
        let root = tempfile::tempdir().unwrap();
        let dst = root.path().join("Итог");
        fs::create_dir(&dst).unwrap();
        let rules = [Rule {
            extensions: "txt".into(),
            folder: dst,
        }];
        fs::write(root.path().join("b.txt"), "первый").unwrap();
        let scan = || {
            let mut rows = snapshot(root.path(), &rules).unwrap();
            rows.iter_mut()
                .find(|row| row.name == "b.txt")
                .unwrap()
                .size = QUICK_BYTES;
            preview_for(rows, &rules, Mode::Move)
        };
        let old = scan();
        assert!(old[0].selected);
        fs::write(root.path().join("a.txt"), "a").unwrap();
        let mut fresh = scan();
        assert!(fresh.iter().any(|r| r.file.name == "b.txt" && !r.selected));
        reconcile(old, &mut fresh);
        assert!(fresh.iter().all(|r| !r.selected));
    }

    #[test]
    fn parity_watcher_restarts_delay_for_same_size_change_within_a_second() {
        use std::fs::{FileTimes, OpenOptions};
        let dir = tempfile::tempdir().unwrap();
        let file = dir.path().join("a.txt");
        let write = |text: &str, millis: u64| {
            fs::write(&file, text).unwrap();
            let timestamp = UNIX_EPOCH + Duration::from_millis(1_700_000_000_000 + millis);
            OpenOptions::new()
                .write(true)
                .open(&file)
                .unwrap()
                .set_times(FileTimes::new().set_modified(timestamp))
                .unwrap();
        };
        let files = || Tab::new(dir.path().to_owned()).entries().unwrap();
        let start = Instant::now();
        let mut tracker = Settling::start(Vec::new());
        let mut advance = |seconds| {
            tracker.changes_at(
                files(),
                start + Duration::from_secs(seconds),
                Duration::from_secs(10),
            )
        };
        write("aa", 100);
        assert!(advance(0).is_empty());
        write("bb", 500);
        assert!(advance(7).is_empty());
        assert!(advance(11).is_empty());
        assert_eq!(advance(17).len(), 1);
        assert!(advance(30).is_empty());
    }

    #[test]
    fn resume_copy_link_and_zip_after_partial_publication() {
        for mode in [Mode::Copy, Mode::Archive, Mode::Link] {
            let dir = tempfile::tempdir().unwrap();
            let (src, dest) = (dir.path().join("Source"), dir.path().join("Result"));
            fs::create_dir(&src).unwrap();
            fs::create_dir(&dest).unwrap();
            for name in ["a.txt", "b.txt", "c.txt"] {
                fs::write(src.join(name), b"test").unwrap();
            }
            let rules = [Rule {
                extensions: "txt".into(),
                folder: dest.clone(),
            }];
            let profile = dir.path().join("layout.json");
            let mut app = Organizer::default();
            app.set_profile(&profile);
            app.rows = Some(preview_for(snapshot(&src, &rules).unwrap(), &rules, mode));
            app.start_plan().unwrap();
            let mut rows = app.rows.take().unwrap();
            rows.retain(|r| r.file.name == "a.txt");
            let journal = app.pending.clone().map(|p| (p, app.plan.clone()));
            let batch = apply_recorded(rows, || false, None, journal);
            assert_eq!(batch.receipts.len(), 1, "{}", batch.message);
            let created = batch.receipts[0].output.clone();
            if mode == Mode::Archive {
                let mut zip = zip::ZipArchive::new(fs::File::open(&created).unwrap()).unwrap();
                assert_eq!(zip.by_index(0).unwrap().name().unwrap(), "a.txt");
            }
            let foreign = mode.output(&src.join("c.txt"), &dest).unwrap();
            fs::write(&foreign, b"test").unwrap();
            drop(app);
            let mut restart = Organizer::default();
            restart.set_profile(&profile);
            let result = recover(&restart.plan, restart.icons.as_ref());
            assert_eq!(
                (result.ready.len(), result.done.len(), result.skipped),
                (1, 1, 1)
            );
            assert_eq!(result.done[0].output, created);
            assert_eq!(result.ready[0].mode, mode);
            assert_eq!(result.ready[0].file.name, "b.txt");
            fs::write(&created, b"modified").unwrap();
            let changed = recover(&restart.plan, restart.icons.as_ref());
            assert!(changed.done.is_empty());
            assert_eq!(changed.skipped, 2);
            assert_eq!(fs::read(foreign).unwrap(), b"test");
            assert_eq!(fs::read(src.join("a.txt")).unwrap(), b"test");
        }
    }
    #[test]
    fn resumed_transfer_checks_identity_and_recovers_only_verified_movements() {
        let root = tempfile::tempdir().unwrap();
        let profile = root.path().join("layout.json");
        let source = root.path().join("Исходные");
        let folder = root.path().join("Готово");
        fs::create_dir_all(&source).unwrap();
        fs::create_dir_all(&folder).unwrap();
        for name in ["1.txt", "2.txt", "3.txt", "4.txt"] {
            fs::write(source.join(name), b"original").unwrap();
        }
        let rules = vec![Rule {
            extensions: "txt".into(),
            folder: folder.clone(),
        }];
        let mut app = Organizer::default();
        app.set_profile(&profile);
        app.rows = Some(preview_for(
            snapshot(&source, &rules).unwrap(),
            &rules,
            Mode::Move,
        ));
        app.start_plan().unwrap();
        create(
            app.rows
                .as_ref()
                .unwrap()
                .iter()
                .find(|row| row.file.name == "1.txt")
                .unwrap(),
        )
        .unwrap();
        drop(app);
        fs::write(source.join("3.txt"), b"changed").unwrap();
        fs::write(folder.join("4.txt"), b"conflict").unwrap();
        let mut app = Organizer::default();
        app.set_profile(&profile);
        assert_eq!(app.plan.len(), 4);
        assert!(source.join("2.txt").exists());
        let status = recover(&app.plan, app.icons.as_ref());
        assert_eq!(status.skipped, 2);
        assert_eq!(status.ready.len(), 1);
        assert_eq!(status.done.len(), 1);
        app.review(status);
        app.start_plan().unwrap();
        let rows = app.rows.take().unwrap();
        app.applied(apply(rows, || false));
        app.finish_plan();
        drop(app);
        let mut app = Organizer::default();
        app.set_profile(&profile);
        assert!(app.plan.is_empty());
        assert_eq!(app.history.len(), 2);
        assert!(app.value().get("history").is_none());
        for item in &mut app.history {
            item.undo().unwrap();
        }
        assert_eq!(fs::read(source.join("1.txt")).unwrap(), b"original");
        assert_eq!(fs::read(source.join("2.txt")).unwrap(), b"original");
        assert_eq!(fs::read(source.join("3.txt")).unwrap(), b"changed");
        assert_eq!(fs::read(folder.join("4.txt")).unwrap(), b"conflict");
    }
    #[test]
    fn automatic_move_waits_for_local_journal_and_never_restarts() {
        let root = tempfile::tempdir().unwrap();
        let profile = root.path().join("layout.json");
        let from = root.path().join("from");
        let to = root.path().join("to");
        for folder in [&from, &to] {
            fs::create_dir(folder).unwrap();
        }
        fs::write(from.join("existing.txt"), "old").unwrap();
        let rules = vec![Rule {
            extensions: "txt".into(),
            folder: to.clone(),
        }];
        let mut changes = Settling::start(snapshot(&from, &rules).unwrap());
        fs::write(from.join("new.txt"), "new").unwrap();
        assert!(changes.changes(snapshot(&from, &rules).unwrap()).is_empty());
        let make_rows = || {
            preview_for(
                snapshot(&from, &rules)
                    .unwrap()
                    .into_iter()
                    .filter(|file| file.name == "new.txt")
                    .collect(),
                &rules,
                Mode::Move,
            )
        };
        let watch = |rows: Vec<Candidate>| {
            let (tx, progress) = mpsc::channel();
            let (_stop, _) = mpsc::channel();
            tx.send(Ok(rows)).unwrap();
            Watch { _stop, progress }
        };
        let mut app = Organizer {
            mode: Mode::Move,
            watch: Some(watch(make_rows())),
            ..Default::default()
        };
        app.tick();
        assert!(from.join("new.txt").exists());
        assert!(app.job.is_none() && app.watch.is_none());
        app.set_profile(&profile);
        app.watch = Some(watch(preview_for(
            changes.changes(snapshot(&from, &rules).unwrap()),
            &rules,
            Mode::Move,
        )));
        for _ in 0..500 {
            app.tick();
            if !app.history.is_empty() {
                break;
            }
            std::thread::sleep(Duration::from_millis(4));
        }
        assert!(from.join("existing.txt").exists() && to.join("new.txt").exists());
        let mut loaded = Organizer::new(&app.value());
        loaded.set_profile(&profile);
        assert!(loaded.watch.is_none() && loaded.auto_confirm.is_none() && loaded.plan.is_empty());
        assert_eq!(loaded.mode, Mode::Link);
        loaded.history[0].undo().unwrap();
        assert!(from.join("new.txt").exists() && !to.join("new.txt").exists());
    }
    #[test]
    fn rule_formats_and_first_match() {
        let rule = Rule {
            extensions: "*.PNG, .jpg; webp jpeg".into(),
            folder: "Images".into(),
        };
        for name in ["image.png", "IMAGE.JPG", "file.WebP", "picture.jpeg"] {
            assert!(rule.accepts(Path::new(name)));
        }
        assert!(!rule.accepts(Path::new("picture.jpeg.txt")));
        let fallback = Rule {
            extensions: "*".into(),
            folder: "Other".into(),
        };
        let rows = preview(vec![file("picture.jpg"), file("README")], &[rule, fallback]);
        assert_eq!(rows[0].folder, Path::new("Images"));
        assert_eq!(rows[1].folder, Path::new("Other"));
        assert_eq!(
            target(Path::new("file.a.URL"), &rows[1].folder).unwrap(),
            Path::new("Other").join("file.a.url")
        );
    }

    #[test]
    fn auto_only_handles_new_stable_files_once() {
        let old = file("old.txt");
        let mut fresh = file("new.png");
        let mut tracker = Settling::start(vec![old.clone()]);
        assert!(tracker.changes(vec![old.clone(), fresh.clone()]).is_empty());
        fresh.size = 12;
        assert!(tracker.changes(vec![old.clone(), fresh.clone()]).is_empty());
        let ready = tracker.changes(vec![old.clone(), fresh.clone()]);
        assert_eq!(ready.len(), 1);
        assert_eq!(ready[0].path, fresh.path);
        assert!(tracker.changes(vec![old, fresh]).is_empty());
    }

    #[test]
    fn preview_and_apply_in_isolated_folders() {
        let root = tempfile::tempdir().unwrap();
        let desktop = root.path().join("mock-source");
        let folder = root.path().join("mock-destination");
        fs::create_dir(&desktop).unwrap();
        fs::create_dir(&folder).unwrap();
        for name in ["one.txt", "two.txt", "pending.crdownload", "one.pdf"] {
            fs::write(desktop.join(name), b"source").unwrap();
        }
        fs::write(folder.join("two.lnk"), b"existing").unwrap();
        let mut rule = Rule {
            extensions: "*".into(),
            folder: desktop.clone(),
        };
        assert!(check_rules(&desktop, &[rule.clone()]).is_err());
        rule.folder = folder.clone();
        let rules = [rule];
        let scan = || preview(snapshot(&desktop, &rules).unwrap(), &rules);
        let rows = scan();
        assert_eq!(rows.len(), 3);
        assert_eq!(rows.iter().filter(|r| r.selected).count(), 1);
        assert_eq!(fs::read_dir(&folder).unwrap().count(), 1);
        assert_eq!(apply(rows, || false).message, "Создано ярлыков — 1");
        assert!(scan().iter().all(|r| r.taken));
        assert!(folder.join("one.lnk").is_file());
        assert_eq!(fs::read(folder.join("two.lnk")).unwrap(), b"existing");
        assert_eq!(fs::read(desktop.join("one.txt")).unwrap(), b"source");
        assert_eq!(fs::read(desktop.join("one.pdf")).unwrap(), b"source");
        assert_eq!(fs::read_dir(&folder).unwrap().count(), 2);
    }

    #[test]
    fn options_roundtrip_does_not_start_background_jobs() {
        fn is_send<T: Send>() {}
        is_send::<Organizer>();
        let value = Organizer::default().value();
        let restored = Organizer::new(&value);
        assert_eq!(restored.value(), value);
        assert!(restored.watch.is_none() && restored.job.is_none() && restored.rows.is_none());
    }

    #[test]
    fn accurate_rules_win_and_imported_receipts_have_no_authority() {
        let root = tempfile::tempdir().unwrap();
        let src = root.path().join("source");
        let dst = root.path().join("destination");
        let other = root.path().join("other");
        for dir in [&src, &dst, &other] {
            fs::create_dir(dir).unwrap();
        }
        let file = src.join("Пример.txt");
        fs::write(&file, "текст").unwrap();
        fs::write(src.join("ignored.md"), "example").unwrap();
        let rules = vec![
            Rule {
                extensions: "* !md".into(),
                folder: other,
            },
            Rule {
                extensions: "txt".into(),
                folder: dst.clone(),
            },
        ];
        let scan = |mode| preview_for(snapshot(&src, &rules).unwrap(), &rules, mode);
        let mut organizer = Organizer::default();
        organizer.applied(apply(scan(Mode::Copy), || false));
        let copy = dst.join("Пример.txt");
        assert_eq!(fs::read_to_string(&copy).unwrap(), "текст");
        assert!(file.is_file());
        assert_eq!(organizer.history.len(), 1);
        let loaded = Organizer::new(&organizer.value());
        assert_eq!(loaded.history.len(), 1);
        assert!(!loaded.history[0].can_undo());
        organizer.history[0].undo().unwrap();
        assert!(!copy.exists());
        let stale = scan(Mode::Move);
        fs::write(&file, "изменено после просмотра").unwrap();
        assert!(apply(stale, || false).receipts.is_empty());
        organizer.applied(apply(scan(Mode::Move), || false));
        assert!(copy.is_file() && !file.exists());
        organizer.history[0].undo().unwrap();
        assert_eq!(
            fs::read_to_string(&file).unwrap(),
            "изменено после просмотра"
        );
        assert!(Organizer::new(&serde_json::json!(rules)).rules.len() == 2);
    }
}
