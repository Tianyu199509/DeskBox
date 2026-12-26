//! Desktop organization based on DeskBox 1.6.5 DesktopOrganizationRuleResolver,
//! DesktopOrganizationTransaction and the workbench. A fresh session starts
//! with shortcuts, no watcher and no permission to undo imported receipts.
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
    sync::mpsc::{self, Receiver, Sender},
    time::{Duration, UNIX_EPOCH},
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

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
enum Mode {
    #[default]
    Link,
    Copy,
    Move,
}
impl Mode {
    fn title(self) -> &'static str {
        match self {
            Self::Link => "Создать ярлыки",
            Self::Copy => "Копировать",
            Self::Move => "Переместить",
        }
    }
    fn description(self) -> &'static str {
        match self {
            Self::Link => "Ярлыки в выбранных папках. Оригиналы останутся на месте.",
            Self::Copy => "Копии сверяются с оригиналами. Исходные файлы останутся на месте.",
            Self::Move => {
                "Исходные файлы переедут в выбранные папки на том же диске. Нужны предпросмотр и подтверждение."
            }
        }
    }
    fn output(self, path: &Path, folder: &Path) -> Option<PathBuf> {
        if self == Self::Link {
            target(path, folder)
        } else {
            Some(folder.join(path.file_name()?))
        }
    }
}

struct Candidate {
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
            && !f.name.starts_with("~$")
            && !matches!(
                f.path
                    .extension()
                    .unwrap_or_default()
                    .to_string_lossy()
                    .to_lowercase()
                    .as_str(),
                "tmp" | "part" | "partial" | "crdownload" | "download"
            )
    });
    Ok(files)
}

fn preview_for(files: Vec<Entry>, rules: &[Rule], mode: Mode) -> Vec<Candidate> {
    let mut claimed = HashSet::new();
    files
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
                file,
                folder: rule.folder.clone(),
                selected: !taken,
                taken,
                mode,
                before,
            })
        })
        .collect()
}
#[cfg(test)]
fn preview(files: Vec<Entry>, rules: &[Rule]) -> Vec<Candidate> {
    preview_for(files, rules, Mode::Link)
}

fn create(row: &Candidate) -> Result<Receipt, String> {
    let path = &row.file.path;
    let info = operations::local_meta(path)?;
    let modified = info
        .modified()
        .unwrap_or(UNIX_EPOCH)
        .duration_since(UNIX_EPOCH)
        .map_or(0, |t| t.as_secs());
    let before = row.before.ok_or("Не удалось подтвердить источник")?;
    if !info.is_file()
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
    match row.mode {
        Mode::Link => Ok(Receipt::created("Ярлык", shell::link(path, &row.folder)?)),
        Mode::Copy => {
            operations::copy_verified(path, &out)?;
            Ok(Receipt::created("Копия", out))
        }
        Mode::Move => {
            operations::move_checked(path, &out, before)?;
            Ok(Receipt::moved("Перемещение", path.clone(), out, before))
        }
    }
}

struct Batch {
    message: String,
    receipts: Vec<Receipt>,
}
impl From<String> for Batch {
    fn from(message: String) -> Self {
        Self {
            message,
            receipts: Vec::new(),
        }
    }
}

fn apply(rows: Vec<Candidate>, cancelled: impl Fn() -> bool) -> Batch {
    let mut receipts = Vec::new();
    let mut errors = 0;
    let mut reason = String::new();
    let mode = rows.first().map(|r| r.mode).unwrap_or_default();
    for row in rows.into_iter().filter(|r| r.selected && !r.taken) {
        if cancelled() {
            break;
        }
        match create(&row) {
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
    let message = if errors == 0 {
        let what = match mode {
            Mode::Link => "Создано ярлыков",
            Mode::Copy => "Создано копий",
            Mode::Move => "Перемещено файлов",
        };
        format!("{what} — {count}")
    } else {
        format!("Готово — {count}, ошибок — {errors}. {reason}")
    };
    Batch { message, receipts }
}

// Ignore everything present at activation. Require two matching observations
// of a new file before linking so we usually avoid half-written downloads.
#[derive(Default)]
struct Settling {
    known: HashSet<PathBuf>,
    pending: HashMap<PathBuf, (u64, u64)>,
}

impl Settling {
    fn start(files: Vec<Entry>) -> Self {
        Self {
            known: files.into_iter().map(|f| f.path).collect(),
            ..Self::default()
        }
    }
    fn changes(&mut self, files: Vec<Entry>) -> Vec<Entry> {
        let live: HashSet<_> = files.iter().map(|f| &f.path).collect();
        self.known.retain(|path| live.contains(path));
        self.pending.retain(|path, _| live.contains(path));
        files
            .into_iter()
            .filter(|f| {
                if self.known.contains(&f.path) {
                    return false;
                }
                let stamp = (f.size, f.modified);
                if self.pending.insert(f.path.clone(), stamp) != Some(stamp) {
                    return false;
                }
                self.pending.remove(&f.path);
                self.known.insert(f.path.clone())
            })
            .collect()
    }
}

struct Watch {
    // Dropping the sender ends the worker, even when the page is closed.
    _stop: Sender<()>,
    progress: Receiver<Result<Vec<Candidate>, String>>,
}

impl Watch {
    fn start(rules: Vec<Rule>, mode: Mode, source: Option<PathBuf>) -> Self {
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
                let rows = preview_for(tracker.changes(files), &rules, mode);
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

#[derive(Serialize, Deserialize, Clone)]
struct Planned {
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
}

fn recover(plan: Vec<Planned>) -> Recovery {
    let mut out = Recovery {
        ready: vec![],
        done: vec![],
        skipped: 0,
    };
    for row in plan {
        let Some(to) = Mode::Move.output(&row.source, &row.folder) else {
            out.skipped += 1;
            continue;
        };
        if matches!(row.source.try_exists(), Ok(false))
            && operations::stamp(&to).ok() == Some(row.before)
        {
            out.done
                .push(Receipt::moved("Перемещение", row.source, to, row.before));
        } else if matches!(to.try_exists(), Ok(false))
            && operations::stamp(&row.source).ok() == Some(row.before)
        {
            out.ready.push(Candidate {
                file: Entry {
                    created: 0,
                    name: short(&row.source),
                    path: row.source,
                    is_dir: false,
                    size: row.size,
                    modified: row.modified,
                },
                folder: row.folder,
                selected: true,
                taken: false,
                mode: Mode::Move,
                before: Some(row.before),
            });
        } else {
            out.skipped += 1;
        }
    }
    out
}

enum Output {
    Recovered(Recovery),
    Preview(Vec<Candidate>),
    Message(String),
    Applied(Batch),
    Undone(usize, Receipt),
}

pub struct Organizer {
    journal: Option<Journal>,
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
            journal: None,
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
            .ok_or("Журнал недоступен. Перемещение остановлено")?;
        let plan: Vec<_> = self
            .rows
            .iter()
            .flatten()
            .filter(|r| r.selected && !r.taken)
            .map(|r| {
                Ok::<_, String>(Planned {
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
        for receipt in recovery.done {
            if !self.history.iter().any(|old| old.same_move(&receipt)) {
                self.history.push_front(receipt);
            }
        }
        self.history.truncate(200);
        if !self.persist() {
            return;
        }
        self.rows = Some(recovery.ready);
        self.mode = Mode::Move;
        self.reviewing = true;
    }

    pub fn busy(&self) -> bool {
        self.job.is_some() || self.watch.is_some()
    }
    pub fn new(v: &Value) -> Self {
        let mut organizer = Self::default();
        if let Ok(rules) = serde_json::from_value(v.get("rules").unwrap_or(v).clone()) {
            organizer.rules = rules;
        }
        organizer.history = serde_json::from_value(v["history"].clone()).unwrap_or_default();
        organizer.history.truncate(200);
        organizer
    }
    pub fn value(&self) -> Value {
        if self.journal.is_some() {
            serde_json::json!({"rules":&self.rules})
        } else {
            serde_json::json!({"rules":&self.rules,"history":&self.history})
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
                    if self.mode == Mode::Move
                        && let Err(e) = self.start_plan()
                    {
                        self.message = e;
                        self.rows = None;
                        self.watch = None;
                        return;
                    }
                    let rows = self.rows.take().unwrap();
                    let (tx, rx) = mpsc::channel();
                    self.job = Some(rx);
                    std::thread::spawn(move || {
                        let _ = tx.send(Output::Applied(apply(rows, || false)));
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
                Ok(Output::Preview(items)) => self.rows = Some(items),
                Ok(Output::Message(text)) => self.message = text,
                Ok(Output::Applied(batch)) => {
                    self.applied(batch);
                    if !self.plan.is_empty() {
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
                                Watch::start(self.rules.clone(), self.mode, self.source.clone())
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
            ui.weak("Новые файлы исчезнут из исходной папки после двух одинаковых проверок. Уже существующие файлы останутся на месте. Перенос только в пределах диска. Отмена доступна в истории.");
            ui.horizontal_wrapped(|ui| {
                if style::primary(ui, "Разрешить автоперенос").clicked() {
                    self.auto_confirm = None;
                    self.watch = Some(Watch::start(self.rules.clone(), Mode::Move, Some(source)));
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
            ui.label(format!("Прервано перемещение · {} файлов", self.plan.len()));
            ui.weak("Сверьте файлы с локальным журналом. Продолжение потребует отдельного подтверждения.");
            if style::primary(ui, "Проверить и восстановить историю").clicked()
            {
                let plan = self.plan.clone();
                self.run(ui.ctx().clone(), move || Output::Recovered(recover(plan)));
            }
            return;
        }
        ui.add_enabled_ui(self.rows.is_none() && self.watch.is_none(), |ui| {
            ui.horizontal(|ui| {
                ComboBox::from_id_salt("action")
                    .width(155.)
                    .selected_text(self.mode.title())
                    .show_ui(ui, |ui| {
                        for m in [Mode::Link, Mode::Copy, Mode::Move] {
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
            } else {
                ui.label("Перенести в соседнюю папку «Glide Rust — отменённые». Файл останется на диске.");
            }
            let mut receipt = item.clone();
            ui.horizontal(|ui| {
                if style::primary(ui, "Подтвердить").clicked() {
                    self.undo = None;
                    self.run(ui.ctx().clone(), move || match receipt.undo() {
                        Ok(_) => Output::Undone(i, receipt),
                        Err(e) => Output::Message(e),
                    });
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

    fn show_preview(&mut self, ui: &mut Ui) {
        let rows = self.rows.as_mut().unwrap();
        let count = rows.iter().filter(|r| r.selected).count();
        let mut back = false;
        let mut submit = false;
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
                let rows = self.rows.take().unwrap();
                self.run(ui.ctx().clone(), move || {
                    Output::Applied(apply(rows, || false))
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
                    }
                    ui.add(Label::new(RichText::new(note).weak()).truncate())
                        .on_hover_text(row.folder.display().to_string());
                });
            }
        });
        if back {
            self.rows = None;
            if self.reviewing {
                self.finish_plan();
            }
        } else if submit && self.mode == Mode::Move {
            self.confirm_move = true;
        } else if submit {
            let rows = self.rows.take().unwrap();
            self.run(ui.ctx().clone(), move || {
                Output::Applied(apply(rows, || false))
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
        let status = recover(app.plan.clone());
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
