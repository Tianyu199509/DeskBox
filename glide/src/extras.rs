//! Journal, opt-in clipboard and local media. Unofficial GPL-3.0-only port.
mod clips;
mod exchange;
mod export;
pub(crate) mod host;
mod music;
mod natural;
mod notes;
mod paste;
mod reorder;
pub(crate) use paste::smart_paste;
mod spectrum;
use music::Media;
#[path = "extras/tasks/reminders.rs"]
mod reminders;
mod schedule;
mod tasks;
use crate::style::{accent, bold, on_accent, quiet, ring, symbols, well};
use crate::testing as isolated;
use chrono::{Datelike, Local, Months, NaiveDate};
use clips::Clips;
use eframe::egui::{
    self, Align2, Button, ComboBox, FontId, Label, ProgressBar, RichText, ScrollArea, Sense,
    TextEdit, Ui, pos2, vec2,
};
use notes::{Note, NoteUi, attachments, save_markdown};
use schedule::{Repeat, Task};
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::{
    sync::mpsc::{self, Receiver, SyncSender},
    time::{Duration, Instant},
};
use tasks::TaskUi;
pub(crate) use tasks::marker as task_marker;
use windows::{
    Media::Control::{
        GlobalSystemMediaTransportControlsSessionManager as Sessions,
        GlobalSystemMediaTransportControlsSessionPlaybackStatus as Status,
    },
    Win32::System::WinRT::{RO_INIT_MULTITHREADED, RoInitialize, RoUninitialize},
};

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum Kind {
    Tasks,
    Notes,
    Calendar,
    Music,
    Clipboard,
}

impl Kind {
    pub fn title(self) -> &'static str {
        match self {
            Self::Tasks => "Задачи",
            Self::Notes => "Заметки",
            Self::Calendar => "Календарь",
            Self::Music => "Музыка",
            Self::Clipboard => "Буфер обмена",
        }
    }
}

#[derive(Default, Serialize, Deserialize)]
#[serde(default)]
struct Journal {
    #[serde(default, deserialize_with = "schedule::read_tasks")]
    tasks: Vec<Task>,
    #[serde(
        deserialize_with = "notes::read_notes",
        serialize_with = "notes::write_notes"
    )]
    notes: Vec<Note>,
    selected: usize,
    old_style: bool,
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    manual_task_order: bool,
    #[serde(default, skip_serializing_if = "reminders::AllDay::standard")]
    all_day: reminders::AllDay,
    #[serde(
        default,
        deserialize_with = "natural::Preferences::read",
        skip_serializing_if = "natural::Preferences::standard"
    )]
    natural_input: natural::Preferences,
    calendar: crate::glance::CalendarMode,
    festivals: bool,
    solar_terms: bool,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub(crate) struct DueBatch {
    pub(crate) count: usize,
    pub(crate) today: bool,
    pub(crate) date: NaiveDate,
    pub(crate) clock: Option<chrono::NaiveTime>,
}

#[derive(Default)]
pub struct Extras {
    journal: Journal,
    unreadable: Option<Value>,
    draft: String,
    hide_completed: bool,
    month: Option<NaiveDate>,
    selected_day: Option<NaiveDate>,
    clipboard: Clips,
    media: Option<Media>,
    note_epoch: u64,
    task_epoch: u64,
    task_ui: TaskUi,
    note_ui: NoteUi,
    profile: std::path::PathBuf,
    active_reminder: u64,
    widget_undo: Option<host::Undo>,
}

/// Apply the same reminder, recurrence and undo rules as a checkbox in the task view.
pub(crate) fn journal_completion(
    value: &mut Value,
    index: usize,
    done: bool,
) -> Result<(), String> {
    let mut journal: Journal =
        serde_json::from_value(value.clone()).map_err(|_| "Повреждённый журнал")?;
    if journal.tasks.get(index).is_some_and(|t| t.done != done) {
        journal.toggle(index, Local::now().naive_local());
    }
    value["tasks"] =
        serde_json::to_value(journal.tasks).map_err(|_| "Не удалось применить повтор")?;
    Ok(())
}
pub(crate) fn task_as_markdown(value: &Value) -> Result<String, String> {
    serde_json::from_value::<Task>(value.clone())
        .map(|t| t.markdown())
        .map_err(|_| "Проверьте задачу".into())
}
pub(crate) fn validate_snapshot(value: &Value) -> Result<(), String> {
    serde_json::from_value::<Journal>(value.clone())
        .map(|_| ())
        .map_err(|_| "Проверьте формат записей".into())
}
impl Extras {
    pub(crate) fn agenda(&self, out: &mut Vec<crate::glance::AgendaItem>, source: &str) {
        out.extend(
            self.journal
                .tasks
                .iter()
                .filter(|t| !t.done)
                .filter_map(|t| {
                    let text = t.text.trim();
                    if text.is_empty() {
                        return None;
                    }
                    Some(crate::glance::AgendaItem {
                        date: t.due()?,
                        time: t.clock(),
                        important: t.important,
                        marker: t.marker,
                        text: text.chars().take(300).collect(),
                        source: source.to_string(),
                    })
                }),
        );
    }

    pub(crate) fn journal_snapshot(&self) -> Result<Value, String> {
        if self.unreadable.is_some() {
            return Err("Сначала восстановите повреждённый журнал".into());
        }
        serde_json::to_value(&self.journal).map_err(|_| "Не удалось прочитать журнал".into())
    }

    pub(crate) fn apply_journal(&mut self, data: &Value) -> Result<(), String> {
        if self.unreadable.is_some() || !data["tasks"].is_array() || !data["notes"].is_array() {
            return Err("Нужен полный, исправный журнал".into());
        }
        let mut next: Journal =
            serde_json::from_value(data.clone()).map_err(|_| "Проверьте формат записей")?;
        next.selected = next.selected.min(next.notes.len().saturating_sub(1));
        // A journal edit (e.g. via MCP) grants no control over list preferences.
        next.natural_input = self.journal.natural_input;
        self.note_ui.remap(&self.journal.notes, &mut next.notes);
        self.restore_reminder_target(&mut next.tasks);
        self.journal = next;
        self.task_ui.editing = None;
        self.task_epoch += 1;
        self.note_epoch += 1;
        Ok(())
    }

    pub fn quick_add(&mut self, kind: Kind, text: &str) -> Result<(), String> {
        if self.unreadable.is_some() {
            return Err("Сначала восстановите повреждённый журнал".into());
        }
        let text = if kind == Kind::Notes {
            text.trim_start()
        } else {
            text.trim()
        };
        if text.is_empty() || text.contains('\0') {
            return Err("Введите текст записи".into());
        }
        match kind {
            Kind::Tasks if text.len() <= 65536 => {
                let parsed =
                    self.journal
                        .natural_input
                        .parse(text, None, Local::now().naive_local());
                if let Some(issue) = parsed.issue {
                    return Err(format!("{issue} Откройте «Задачи», чтобы выбрать срок."));
                }
                let task = parsed.task;
                if self.journal.tasks.iter().any(|t| {
                    !t.done
                        && t.text.trim().to_lowercase() == task.text.to_lowercase()
                        && t.date == task.date
                        && t.time == task.time
                        && t.repeat == task.repeat
                        && t.weekday_mask == task.weekday_mask
                }) {
                    return Err("Такая задача уже есть в списке".into());
                }
                self.journal.prepend_new(task);
                self.task_ui.reset_list();
                self.task_epoch += 1;
            }
            Kind::Notes if text.len() <= 512 * 1024 => {
                if let Some(i) = self
                    .journal
                    .notes
                    .iter()
                    .position(|n| !n.archived && n.body.trim() == text.trim())
                {
                    self.journal.selected = i;
                } else {
                    self.journal.selected = self.journal.notes.len();
                    self.journal.notes.push(text.into());
                }
                self.note_ui.reset();
            }
            Kind::Tasks | Kind::Notes => return Err("Текст слишком длинный".into()),
            _ => return Err("Выберите задачи или заметки".into()),
        }
        Ok(())
    }

    pub fn set_profile(&mut self, layout: &std::path::Path) {
        self.profile = layout.to_path_buf();
        self.clipboard.volume = Some(layout.with_file_name("clipboard.dpapi"));
    }

    pub(crate) fn open_reminder(&mut self) -> bool {
        let Some(index) = self.reminder_index(self.active_reminder) else {
            return false;
        };
        self.task_ui.reset_list();
        self.hide_completed = false;
        // A detached calendar owns its own task journal. Reveal the date
        // in that window as well as selecting the item in the task list.
        self.selected_day = self.journal.tasks[index].due();
        self.month = self.selected_day;
        self.task_ui.select(index, &self.journal.tasks[index]);
        true
    }

    pub fn snooze_ui(&mut self, ui: &mut Ui) -> bool {
        let token = self.active_reminder;
        if self.reminder_index(token).is_none() {
            ui.weak("Задача уже изменена или удалена.");
            return false;
        }
        let mut dismissed = false;
        ui.push_id(("task-reminder", token), |ui| {
            ui.horizontal_wrapped(|ui| {
                let complete = ui.button("Завершить");
                if complete.clicked() && !complete.double_clicked() && !complete.triple_clicked() {
                    dismissed = self.complete_reminder(token, Local::now().naive_local());
                }
                if ui
                    .button("Завтра в 09:00")
                    .on_hover_text("Отложить до 09:00 следующего дня по местному времени")
                    .clicked()
                {
                    dismissed = self.snooze_tomorrow(token, Local::now().naive_local());
                }
            });
            ui.horizontal_wrapped(|ui| {
                ui.label("Отложить");
                for (caption, minutes) in reminders::CHOICES {
                    if ui.small_button(caption).clicked() {
                        dismissed = self.snooze_at(Local::now().naive_local(), minutes);
                    }
                }
            });
        });
        dismissed
    }

    fn snooze_at(&mut self, now: chrono::NaiveDateTime, minutes: i64) -> bool {
        if !reminders::CHOICES.iter().any(|(_, m)| *m == minutes) {
            return false;
        }
        let Some(at) = now.checked_add_signed(chrono::TimeDelta::minutes(minutes)) else {
            return false;
        };
        self.snooze_until(self.active_reminder, at)
    }

    /// The backup planner has already merged the selected records. Preserve
    /// all unrelated sessions, including clipboard protection and media.
    pub(crate) fn restore_selected(
        &mut self,
        data: &Value,
        tasks: bool,
        notes: bool,
    ) -> Result<(), String> {
        if !tasks && !notes {
            return Ok(());
        }
        if self.unreadable.is_some() {
            return Err(
                "Нельзя частично заменить повреждённый журнал. Проверьте полную копию.".into(),
            );
        }
        if (tasks && !data["tasks"].is_array()) || (notes && !data["notes"].is_array()) {
            return Err("В копии нет выбранного раздела журнала.".into());
        }
        let restored: Journal = serde_json::from_value(data.clone())
            .map_err(|_| "Проверьте формат записей в копии.")?;
        if tasks {
            self.journal.tasks = restored.tasks;
            self.journal.manual_task_order = restored.manual_task_order;
            self.task_ui = TaskUi::default();
            self.active_reminder = 0;
            self.widget_undo = None;
            self.hide_completed = false;
            self.draft.clear();
            self.task_epoch = self.task_epoch.wrapping_add(1);
        }
        if notes {
            self.journal.notes = restored.notes;
            self.journal.selected = restored
                .selected
                .min(self.journal.notes.len().saturating_sub(1));
            self.note_ui = NoteUi::default();
            self.note_epoch = self.note_epoch.wrapping_add(1);
        }
        Ok(())
    }

    pub fn restore(&mut self, data: &Value) {
        let clipboard = std::mem::take(&mut self.clipboard);
        let profile = std::mem::take(&mut self.profile);
        *self = Self::new(data);
        self.profile = profile;
        self.clipboard = clipboard;
    }
    pub fn merge_journal(
        &mut self,
        staged: &Value,
        tasks: usize,
        notes: usize,
    ) -> Result<(), String> {
        if self.unreadable.is_some() {
            return Err("Сначала восстановите повреждённый журнал".into());
        }
        let mut other: Journal =
            serde_json::from_value(staged.clone()).map_err(|_| "Проверьте формат новых записей")?;
        if tasks > other.tasks.len() || notes > other.notes.len() {
            return Err("Число записей изменилось".into());
        }
        self.journal
            .tasks
            .extend(other.tasks.drain(other.tasks.len() - tasks..));
        self.journal
            .notes
            .extend(other.notes.drain(other.notes.len() - notes..));
        Ok(())
    }
    pub fn new(value: &Value) -> Self {
        let parsed = serde_json::from_value(value.clone());
        let unreadable = (value.is_object() && parsed.is_err()).then(|| {
            let mut raw = serde_json::Map::new();
            for field in [
                "notes",
                "tasks",
                "selected",
                "old_style",
                "manual_task_order",
                "all_day",
                "natural_input",
                "calendar",
                "festivals",
                "solar_terms",
            ] {
                if let Some(v) = value.get(field) {
                    raw.insert(field.to_string(), v.clone());
                }
            }
            Value::Object(raw)
        });
        Self {
            journal: parsed.unwrap_or_default(),
            unreadable,
            clipboard: Clips::new(&value["clipboard_pins"]),
            ..Self::default()
        }
    }

    pub fn value(&self) -> Value {
        let mut result = self
            .unreadable
            .clone()
            .unwrap_or_else(|| serde_json::to_value(&self.journal).unwrap_or_default());
        if let Some(pins) = self.clipboard.saved() {
            result["clipboard_pins"] = pins;
        }
        result
    }

    pub fn tick(&mut self) {
        if !isolated() {
            self.clipboard.poll();
            self.note_ui.refresh(&mut self.journal);
            self.note_ui
                .export
                .tick(&mut self.journal.notes, &self.profile);
            if self.task_ui.exchange.tick(&mut self.journal.tasks) {
                self.task_epoch += 1;
                self.task_ui.editing = None;
            }
        }
    }

    pub(crate) fn due_batch(
        &mut self,
        now: chrono::NaiveDateTime,
        utc: Option<chrono::NaiveDateTime>,
    ) -> Option<DueBatch> {
        if self.unreadable.is_some() {
            return None;
        }
        self.collect_due(now, utc);
        let mut count = 0;
        let mut today = false;
        let mut first = None;
        for task in self.journal.tasks.iter().filter(|t| t.queued.is_some()) {
            let date = task.due()?;
            count += 1;
            today |= date == now.date();
            let due = (date, task.clock());
            if first.is_none_or(|old| due < old) {
                first = Some(due);
            }
        }
        let (date, clock) = first?;
        Some(DueBatch {
            count,
            today,
            date,
            clock,
        })
    }

    /// Only the first item in the earliest list gets an open target. All
    /// other queued entries are acknowledged together, without changing done.
    pub(crate) fn acknowledge_batch(&mut self, first: bool) -> Option<String> {
        let label = if first {
            Some(self.dequeue_reminder()?)
        } else {
            None
        };
        for task in self.journal.tasks.iter_mut().filter(|t| t.queued.is_some()) {
            task.queued = None;
            task.notified = true;
            task.snooze = None;
            task.reminder_id = 0;
        }
        label
    }
    #[cfg(test)]
    fn reminder_at(&mut self, now: chrono::NaiveDateTime) -> Option<String> {
        self.collect_due(now, None);
        self.dequeue_reminder()
    }
    fn dequeue_reminder(&mut self) -> Option<String> {
        let index = self
            .journal
            .tasks
            .iter()
            .enumerate()
            .filter(|(_, t)| t.queued.is_some())
            .min_by_key(|(_, t)| (t.due(), t.clock()))?
            .0;
        if let Some(old) = self.reminder_index(self.active_reminder) {
            self.journal.tasks[old].reminder_id = 0;
        }
        let task = &mut self.journal.tasks[index];
        task.queued = None;
        task.notified = true;
        task.snooze = None;
        self.active_reminder = next_transient_id();
        task.reminder_id = self.active_reminder;
        let date = task.due()?.format("%d.%m").to_string();
        let clock = task
            .clock()
            .map(|t| t.format(" %H:%M").to_string())
            .unwrap_or_default();
        Some(format!("{date}{clock}  ·  {}", task.text))
    }

    pub fn search(&self, query: &str) -> Vec<(Kind, String)> {
        let query = query.trim().to_lowercase();
        let mut rows = Vec::new();
        for t in &self.journal.tasks {
            if !t.text.trim().is_empty() && t.markdown().to_lowercase().contains(&query) {
                rows.push((Kind::Tasks, t.text.clone()));
            }
        }
        for n in &self.journal.notes {
            if (!n.body.trim().is_empty() || n.heading().is_some()) && n.matches_query(&query) {
                rows.push((Kind::Notes, n.search_text()));
            }
        }
        if self.clipboard.enabled && !query.is_empty() {
            for s in self
                .clipboard
                .history
                .iter()
                .filter_map(|e| e.text())
                .filter(|s| s.to_lowercase().contains(&query))
            {
                rows.push((Kind::Clipboard, s.to_string()));
            }
        }
        rows
    }
    pub fn open_result(&mut self, kind: Kind, text: &str) {
        match kind {
            Kind::Tasks => {
                if let Some((i, t)) = self
                    .journal
                    .tasks
                    .iter()
                    .enumerate()
                    .find(|(_, t)| t.text == text)
                {
                    self.task_ui.filter.clear();
                    self.hide_completed = false;
                    self.task_ui.select(i, t);
                }
            }
            Kind::Notes => {
                if let Some(i) = self
                    .journal
                    .notes
                    .iter()
                    .position(|n| n.search_text() == text)
                {
                    self.journal.selected = i;
                    self.note_ui.reset();
                }
            }
            Kind::Clipboard => {
                self.clipboard.query = text.chars().take(100).collect();
                self.clipboard.focus = true;
            }
            _ => {}
        }
    }

    pub fn ui(&mut self, ui: &mut Ui, kind: Kind) {
        if self.unreadable.is_some() && matches!(kind, Kind::Tasks | Kind::Notes | Kind::Calendar) {
            ui.weak("Не удалось прочитать записи. Данные сохранены без изменения. Восстановите совместимую копию в настройках.");
            return;
        }
        ui.push_id(kind, |ui| {
            ui.spacing_mut().item_spacing = vec2(6., 6.);
            ui.spacing_mut().button_padding = vec2(8., 4.);
            match kind {
                Kind::Tasks => self.tasks(ui),
                Kind::Notes => self.notes(ui),
                Kind::Calendar => self.calendar(ui),
                Kind::Music if isolated() && self.media.is_none() => {
                    ui.weak("Медиаплеер недоступен в тестовом профиле.");
                }
                Kind::Music => self.media.get_or_insert_with(Media::start).ui(ui),
                Kind::Clipboard => self.clipboard.ui(ui),
            }
        });
    }

    fn calendar(&mut self, ui: &mut Ui) {
        const MONTHS: [&str; 12] = [
            "Январь",
            "Февраль",
            "Март",
            "Апрель",
            "Май",
            "Июнь",
            "Июль",
            "Август",
            "Сентябрь",
            "Октябрь",
            "Ноябрь",
            "Декабрь",
        ];
        ui.ctx().request_repaint_after(Duration::from_secs(1));
        let now = Local::now();
        let today = now.date_naive();
        let first = self.month.unwrap_or(today).with_day(1).unwrap();
        ScrollArea::vertical().show(ui, |ui| {
            ui.horizontal_wrapped(|ui| {
                ui.label(RichText::new(now.format("%H:%M").to_string()).font(bold(24.)));
                if ui
                    .add(symbol_button(ui, "\u{e76b}"))
                    .on_hover_text("Предыдущий месяц")
                    .clicked()
                {
                    self.month = first.checked_sub_months(Months::new(1));
                    self.selected_day = None;
                }
                ui.label(
                    RichText::new(format!(
                        "{} {}",
                        MONTHS[first.month0() as usize],
                        first.year()
                    ))
                    .font(bold(14.)),
                );
                if ui
                    .add(symbol_button(ui, "\u{e76c}"))
                    .on_hover_text("Следующий месяц")
                    .clicked()
                {
                    self.month = first.checked_add_months(Months::new(1));
                    self.selected_day = None;
                }
                if ui.small_button("Сегодня").clicked() {
                    self.month = None;
                    self.selected_day = Some(today);
                }
            });
            let focus =
                self.selected_day
                    .unwrap_or(if self.month.is_some() { first } else { today });
            ui.horizontal_wrapped(|ui| {
                let weekday = [
                    "Понедельник",
                    "Вторник",
                    "Среда",
                    "Четверг",
                    "Пятница",
                    "Суббота",
                    "Воскресенье",
                ][focus.weekday().num_days_from_monday() as usize];
                ui.weak(format!(
                    "{weekday}, {}   ·   Неделя {}",
                    focus.format("%d.%m"),
                    focus.iso_week().week()
                ));
                let j = &mut self.journal;
                if j.old_style && j.calendar == crate::glance::CalendarMode::Gregorian {
                    j.calendar = crate::glance::CalendarMode::Julian;
                }
                j.calendar.picker(ui, &mut j.festivals, &mut j.solar_terms);
                j.old_style = j.calendar == crate::glance::CalendarMode::Julian;
                if let Some(label) = j.calendar.label(focus) {
                    ui.weak(label);
                }
                if let Some(event) = j.calendar.event(focus, j.festivals, j.solar_terms) {
                    ui.colored_label(accent(ui), event);
                }
            });
            let column = ui.available_width() / 7.;
            let start = first.weekday().num_days_from_monday() as usize;
            let dates: Vec<_> = first
                .iter_days()
                .take_while(|d| d.month() == first.month())
                .collect();
            let rows = (start + dates.len()).div_ceil(7) + 1;
            let row = (ui.available_height() / rows as f32).clamp(20., 31.);
            let (rect, _) = ui.allocate_exact_size(
                vec2(ui.available_width(), row * rows as f32),
                Sense::hover(),
            );
            let center = |i: usize| {
                rect.min
                    + vec2(
                        column * ((i % 7) as f32 + 0.5),
                        row * ((i / 7) as f32 + 0.5),
                    )
            };
            for (i, day) in ["пн", "вт", "ср", "чт", "пт", "сб", "вс"]
                .iter()
                .enumerate()
            {
                ui.painter().text(
                    center(i),
                    Align2::CENTER_CENTER,
                    day,
                    FontId::proportional(12.),
                    ui.visuals().weak_text_color(),
                );
            }
            for date in dates {
                let p = center(7 + start + date.day0() as usize);
                let bounds = egui::Rect::from_center_size(p, vec2(column, row));
                let response = ui.interact(bounds, ui.scope_id().with(date), Sense::click());
                let event = self.journal.calendar.event(
                    date,
                    self.journal.festivals,
                    self.journal.solar_terms,
                );
                if response.hovered() {
                    response.clone().on_hover_ui(|ui| {
                        ui.label(date.format("%d.%m.%Y").to_string());
                        if let Some(label) = self.journal.calendar.label(date) {
                            ui.weak(label);
                        }
                        if let Some(event) = &event {
                            ui.colored_label(accent(ui), event);
                        }
                        for t in self
                            .journal
                            .tasks
                            .iter()
                            .filter(|t| !t.done && t.date.as_deref() == Some(&date.to_string()))
                            .take(5)
                        {
                            ui.label(&t.text);
                        }
                    });
                }
                if response.clicked() {
                    self.selected_day = if self.selected_day == Some(date) {
                        None
                    } else {
                        Some(date)
                    };
                }
                let selected = Some(date) == self.selected_day;
                let mut color = if event.is_some() {
                    accent(ui)
                } else {
                    ui.visuals().text_color()
                };
                let tile =
                    egui::Rect::from_center_size(p, vec2(column.min(row + 4.), row)).shrink(1.);
                if date == today {
                    ui.painter().rect_filled(tile, 10, accent(ui));
                    color = on_accent(ui);
                } else if selected {
                    ring(ui, tile, 10);
                } else if response.hovered() {
                    ui.painter().rect_filled(tile, 10, well(ui));
                }
                ui.painter()
                    .text(p, Align2::CENTER_CENTER, date.day(), bold(13.), color);
                let day = date.to_string();
                if self
                    .journal
                    .tasks
                    .iter()
                    .any(|t| !t.done && t.date.as_ref() == Some(&day))
                {
                    ui.painter().circle_filled(
                        pos2(p.x, p.y + row * 0.34),
                        1.5,
                        if date == today {
                            on_accent(ui)
                        } else {
                            accent(ui)
                        },
                    );
                }
                if selected && response.clicked() {
                    ui.scroll_to_cursor(Some(egui::Align::TOP));
                }
            }
            if let Some(day) = self.selected_day {
                self.task_input(ui, Some(day));
                let day = day.to_string();
                let mut toggle = None;
                for (i, task) in self
                    .journal
                    .tasks
                    .iter()
                    .enumerate()
                    .filter(|(_, t)| t.date.as_ref() == Some(&day))
                {
                    let mut done = task.done;
                    let caption = if let Some(clock) = task.clock() {
                        format!("{}  ·  {}", clock.format("%H:%M"), task.text)
                    } else {
                        task.text.clone()
                    };
                    if ui.checkbox(&mut done, caption).changed() {
                        toggle = Some(i);
                    }
                }
                if let Some(i) = toggle {
                    self.journal.toggle(i, now.naive_local());
                    self.task_ui.editing = None;
                    self.task_epoch += 1;
                }
            }
        });
    }
}

// Gregorian date -> Julian day number -> Julian calendar date. Unlike a
// constant offset, this also handles Julian leap days at century boundaries.
pub(crate) fn julian(date: NaiveDate) -> Option<(i32, i32, i32)> {
    if date.year() < 1 {
        return None;
    }
    let j = date.num_days_from_ce() + 1_721_425;
    let c = j + 32_082;
    let d = (4 * c + 3) / 1461;
    let e = c - (1461 * d) / 4;
    let m = (5 * e + 2) / 153;
    Some((
        e - (153 * m + 2) / 5 + 1,
        m + 3 - 12 * (m / 10),
        d - 4800 + m / 10,
    ))
}

fn next_transient_id() -> u64 {
    use std::sync::atomic::{AtomicU64, Ordering};
    static NEXT: AtomicU64 = AtomicU64::new(1);
    NEXT.fetch_add(1, Ordering::Relaxed)
}

fn title(text: &str) -> String {
    let line = text.trim().lines().next().unwrap_or("Новая заметка");
    line.chars().take(45).collect()
}

fn dropdown(ui: &Ui, name: &str) -> egui::text::LayoutJob {
    use egui::text::{LayoutJob, TextFormat};
    let mut job = LayoutJob::default();
    job.append(
        name,
        0.,
        TextFormat {
            font_id: bold(13.),
            color: ui.visuals().text_color(),
            ..Default::default()
        },
    );
    job.append(
        "\u{e70d}",
        7.,
        TextFormat {
            font_id: symbols(10.),
            color: quiet(ui),
            ..Default::default()
        },
    );
    job
}

fn primary(ui: &Ui, label: &'static str) -> Button<'static> {
    Button::new(RichText::new(label).font(bold(14.)).color(on_accent(ui)))
        .min_size(vec2(32., 24.))
        .fill(accent(ui))
        .corner_radius(11)
}

fn symbol_button(ui: &Ui, glyph: &'static str) -> Button<'static> {
    Button::new(RichText::new(glyph).font(symbols(13.)).color(quiet(ui)))
        .frame_when_inactive(false)
        .min_size(vec2(24., 24.))
}

#[cfg(test)]
fn rendered_labels(mut draw: impl FnMut(&mut Ui)) -> String {
    fn collect(shape: &egui::Shape, labels: &mut String) {
        match shape {
            egui::Shape::Text(text) => {
                labels.push_str(text.galley.text());
                labels.push('\n');
            }
            egui::Shape::Vec(items) => {
                for child in items {
                    collect(child, labels);
                }
            }
            _ => {}
        }
    }
    let ctx = egui::Context::default();
    crate::style::fonts(&ctx);
    let output = ctx.run_ui(
        egui::RawInput {
            screen_rect: Some(egui::Rect::from_min_size(
                egui::Pos2::ZERO,
                vec2(780., 820.),
            )),
            ..Default::default()
        },
        |ui| draw(ui),
    );
    let mut labels = String::new();
    for shape in &output.shapes {
        collect(&shape.shape, &mut labels);
    }
    output.drop_without_applying_deltas();
    labels
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn scoped_restore_changes_only_selected_sections_and_their_editor_state() {
        for (tasks, notes) in [(true, false), (false, true), (true, true), (false, false)] {
            let mut e = Extras::default();
            e.journal.tasks.push(Task {
                text: "Местная задача".into(),
                ..Default::default()
            });
            e.journal.notes.push("Местная запись".into());
            e.journal.festivals = true;
            e.journal.old_style = true;
            e.task_ui.editing = Some(0);
            e.task_ui.filter = "Метка".into();
            e.draft = "Черновик".into();
            e.active_reminder = 77;
            e.task_epoch = 101;
            e.note_epoch = 202;
            e.profile = "тест".into();
            e.clipboard.enabled = false;
            let incoming = serde_json::json!({
                "tasks":[{"text":"Из копии"}],"manual_task_order":true,
                "notes":["Первая",{"body":"Вторая","pinned":true}],"selected":100,
                "old_style":false,"festivals":false,"clipboard_pins":["пример"]
            });
            e.restore_selected(&incoming, tasks, notes).unwrap();
            assert_eq!(
                e.journal.tasks[0].text,
                if tasks {
                    "Из копии"
                } else {
                    "Местная задача"
                }
            );
            assert_eq!(e.journal.manual_task_order, tasks);
            assert_eq!(e.journal.selected, usize::from(notes));
            assert_eq!(
                e.journal.notes[e.journal.selected].body,
                if notes {
                    "Вторая"
                } else {
                    "Местная запись"
                }
            );
            assert_eq!(e.journal.notes[e.journal.selected].pinned, notes);
            assert_eq!(e.task_epoch, 101 + u64::from(tasks));
            assert_eq!(e.note_epoch, 202 + u64::from(notes));
            assert_eq!(e.active_reminder, if tasks { 0 } else { 77 });
            assert_eq!(e.task_ui.editing, (!tasks).then_some(0));
            assert_eq!(e.draft.is_empty(), tasks);
            assert_eq!(e.task_ui.filter.is_empty(), tasks);
            assert!(e.journal.festivals && e.journal.old_style);
            assert!(!e.clipboard.enabled);
            assert_eq!(e.profile, std::path::PathBuf::from("тест"));
        }
    }

    #[test]
    fn scoped_restore_rejects_missing_or_broken_sections_before_mutating() {
        let mut e = Extras::default();
        e.journal.tasks.push(Task {
            text: "Нужная задача".into(),
            ..Default::default()
        });
        e.journal.notes.push("Нужная запись".into());
        let before = serde_json::to_value(&e.journal).unwrap();
        for bad in [
            serde_json::json!({"tasks":[]}),
            serde_json::json!({"notes":[]}),
            serde_json::json!({"tasks":[{"repeat":"unknown"}],"notes":[]}),
            serde_json::json!({"tasks":[],"notes":[123]}),
        ] {
            assert!(e.restore_selected(&bad, true, true).is_err());
            assert_eq!(serde_json::to_value(&e.journal).unwrap(), before);
            assert_eq!((e.task_epoch, e.note_epoch), (0, 0));
        }
        e.restore_selected(&serde_json::json!({"notes":[]}), false, true)
            .unwrap();
        assert!(e.journal.notes.is_empty());
        assert_eq!(e.journal.selected, 0);
        assert_eq!(e.journal.tasks[0].text, "Нужная задача");
    }

    #[test]
    fn parity09_visible_reminder_offers_actions_and_stale_target_has_no_controls() {
        let mut app = Extras::default();
        app.journal.tasks.push(Task {
            text: "Тестовый обзор".into(),
            date: Some("2028-02-28".into()),
            time: Some("23:50".into()),
            reminder: Some(0),
            ..Default::default()
        });
        let now = NaiveDate::from_ymd_opt(2028, 2, 28)
            .unwrap()
            .and_hms_opt(23, 50, 30)
            .unwrap();
        assert!(app.reminder_at(now).is_some());
        let labels = rendered_labels(|ui| {
            assert!(!app.snooze_ui(ui));
        });
        for expected in ["Завершить", "10 мин", "30 мин", "1 ч", "Завтра в 09:00"]
        {
            assert!(labels.contains(expected), "{expected} · {labels}");
        }
        app.journal.tasks[0].done = true;
        let stale = rendered_labels(|ui| {
            assert!(!app.snooze_ui(ui));
        });
        assert!(stale.contains("Задача уже изменена"));
        assert!(!stale.contains("Завершить"));
        assert!(!stale.contains("Отложить"));
    }
    #[test]
    fn parity09_open_reminder_selects_exact_task_instead_of_first_text_match() {
        let mut app = Extras::default();
        app.journal.tasks.push(Task {
            text: "Тестовый обзор".into(),
            date: Some("2028-02-28".into()),
            time: Some("23:50".into()),
            reminder: Some(0),
            ..Default::default()
        });
        let now = NaiveDate::from_ymd_opt(2028, 2, 28)
            .unwrap()
            .and_hms_opt(23, 50, 30)
            .unwrap();
        assert!(app.reminder_at(now).is_some());
        app.journal.tasks.insert(
            0,
            Task {
                text: "Тестовый обзор".into(),
                ..Default::default()
            },
        );
        app.task_ui.filter = "чужая отметка".into();
        assert!(app.open_reminder());
        assert!(app.task_ui.filter.is_empty());
        assert_eq!(app.task_ui.editing, Some(1));
        assert!(!app.journal.tasks[1].done);
        app.journal.tasks.remove(1);
        assert!(!app.open_reminder());
    }

    #[test]
    fn quick_entry_and_scoped_journal_are_atomic() {
        let mut e = Extras::new(&serde_json::json!({"clipboard_pins":["fixture"]}));
        e.quick_add(Kind::Tasks, "Созвон 18.10.2031 в 09:30")
            .unwrap();
        assert_eq!(e.journal.tasks[0].date.as_deref(), Some("2031-10-18"));
        assert!(
            e.quick_add(Kind::Tasks, "созвон 18.10.2031 в 09:30")
                .is_err()
        );
        for _ in 0..2 {
            e.quick_add(Kind::Notes, "Пример").unwrap();
        }
        assert_eq!(e.journal.notes.len(), 1);
        e.open_journal_note(0, true).unwrap();
        let mut data = e.journal_snapshot().unwrap();
        assert!(data.get("clipboard_pins").is_none());
        data["notes"][0] = serde_json::json!({"body":"Пример","mcp":{"id":"x"}});
        e.apply_journal(&data).unwrap();
        assert_eq!(e.note_windows().len(), 1);
        data["notes"][0]["body"] = "Изменено".into();
        e.apply_journal(&data).unwrap();
        assert_eq!(e.note_windows().len(), 1);
        assert_eq!(e.value()["clipboard_pins"][0], "fixture");
        assert!(e.apply_journal(&serde_json::json!({"tasks":[]})).is_err());
        assert_eq!(e.journal.notes[0].body, "Изменено");
    }

    #[test]
    fn compact_widgets_fit_without_a_desktop_session() {
        let mut extras = Extras::new(&serde_json::json!({
            "notes": ["Один".repeat(150)],
            "selected": 42,
            "tasks": [{"text":"Встреча", "done":false,"date":"2028-02-29"}]
        }));
        extras.media = Some(Media::fixture());
        for kind in [
            Kind::Tasks,
            Kind::Notes,
            Kind::Calendar,
            Kind::Music,
            Kind::Clipboard,
        ] {
            let ctx = egui::Context::default();
            crate::style::fonts(&ctx);
            crate::style::theme(&ctx, true);
            let size = vec2(350., 190.);
            let output = ctx.run_ui(
                egui::RawInput {
                    screen_rect: Some(egui::Rect::from_min_size(egui::Pos2::ZERO, size)),
                    ..Default::default()
                },
                |ui| {
                    extras.ui(ui, kind);
                    let used = ui.min_rect().size();
                    assert!(used.x <= size.x + 1., "{kind:?}: {used:?}");
                },
            );
            output.drop_without_applying_deltas();
        }
        assert_eq!(extras.journal.selected, 0);
    }

    #[test]
    fn personal_data_roundtrip_excludes_clipboard() {
        fn assert_send<T: Send>() {}
        assert_send::<Extras>();
        let mut extras = Extras::new(&Value::Null);
        extras.journal.notes.push("Проект\nПлан".into());
        extras.draft = "  Встреча  ".into();
        extras.add_task(NaiveDate::from_ymd_opt(2028, 2, 29));
        extras.clipboard.enabled = true;
        extras.clipboard.remember("private".into());
        let data = extras.value();
        assert!(!data.to_string().contains("private"));
        let restored = Extras::new(&data);
        assert!(!restored.clipboard.enabled);
        assert!(restored.clipboard.history.is_empty());
        assert_eq!(
            restored.search("ВСТРЕЧА"),
            vec![(Kind::Tasks, "Встреча".into())]
        );
        assert_eq!(restored.search("план")[0].0, Kind::Notes);
        assert_eq!(
            restored.journal.tasks[0].date.as_deref(),
            Some("2028-02-29")
        );
    }

    #[test]
    fn snooze_survives_restart_and_moving_tasks() {
        let date = NaiveDate::from_ymd_opt(2030, 1, 1).unwrap();
        let mut app = Extras::new(
            &serde_json::json!({"tasks":[{"text":"Звонок","date":"2030-01-01","time":"11:00","reminder":0}]}),
        );
        let now = date.and_hms_opt(11, 0, 30).unwrap();
        assert!(app.reminder_at(now).is_some());
        app.journal.tasks.insert(0, Task::default());
        assert!(app.snooze_at(now, 5));
        let mut restored = Extras::new(&app.value());
        assert!(
            restored
                .reminder_at(date.and_hms_opt(11, 5, 29).unwrap())
                .is_none()
        );
        assert!(
            restored
                .reminder_at(date.and_hms_opt(11, 5, 30).unwrap())
                .is_some()
        );
    }

    #[test]
    fn invalid_journal_survives_unrelated_layout_saves() {
        let input = serde_json::json!({"notes":["Оставить"],"tasks":[{"text":"Проверка","repeat":"Unknown"}]});
        let extras = Extras::new(&input);
        assert!(extras.unreadable.is_some());
        assert_eq!(input, extras.value());
    }

    #[test]
    fn reminders_and_local_calendar() {
        let date = NaiveDate::from_ymd_opt(2028, 3, 1).unwrap();
        assert_eq!(julian(date), Some((17, 2, 2028)));
        assert_eq!(
            julian(NaiveDate::from_ymd_opt(2100, 3, 14).unwrap()),
            Some((29, 2, 2100))
        );
        let mut e = Extras::new(
            &serde_json::json!({"tasks":[{"text":"Тест","date":"2028-03-01","time":"12:00","reminder":15}]}),
        );
        assert!(
            e.reminder_at(date.and_hms_opt(11, 44, 59).unwrap())
                .is_none()
        );
        assert!(
            e.reminder_at(date.and_hms_opt(11, 45, 0).unwrap())
                .is_some()
        );
        let mut restored = Extras::new(&e.value());
        assert!(
            restored
                .reminder_at(date.and_hms_opt(11, 45, 1).unwrap())
                .is_none()
        );
    }
    #[test]
    fn clipboard_is_bounded_and_deduplicated() {
        let mut clips = Clips::default();
        for i in 0..40 {
            clips.remember(i.to_string());
        }
        clips.remember("20".into());
        clips.remember(" ".into());
        clips.remember("x".repeat(65537));
        assert_eq!(clips.history.len(), 30);
        assert_eq!(clips.history[0].text(), Some("20"));
        assert_eq!(clips.history[29].text(), Some("10"));
        assert_eq!(
            clips
                .history
                .iter()
                .filter(|s| s.text() == Some("20"))
                .count(),
            1
        );
    }
}
