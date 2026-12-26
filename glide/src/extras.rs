//! Journal, opt-in clipboard and local media. Unofficial GPL-3.0-only port.
mod clips;
mod exchange;
mod music;
mod notes;
mod spectrum;
use music::Media;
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
    tasks: Vec<Task>,
    #[serde(
        deserialize_with = "notes::read_notes",
        serialize_with = "notes::write_notes"
    )]
    notes: Vec<Note>,
    selected: usize,
    old_style: bool,
    calendar: crate::glance::CalendarMode,
    festivals: bool,
    solar_terms: bool,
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
}

impl Extras {
    pub fn set_profile(&mut self, layout: &std::path::Path) {
        self.profile = layout.to_path_buf();
        self.clipboard.volume = Some(layout.with_file_name("clipboard.dpapi"));
    }

    pub fn snooze_ui(&mut self, ui: &mut Ui) -> bool {
        let mut dismissed = false;
        ui.horizontal_wrapped(|ui| {
            ui.label("Отложить");
            for (caption, minutes) in [("5 мин", 5), ("15 мин", 15), ("1 ч", 60), ("Сутки", 1440)]
            {
                if ui.small_button(caption).clicked() {
                    dismissed = self.snooze_at(Local::now().naive_local(), minutes);
                }
            }
        });
        dismissed
    }

    fn snooze_at(&mut self, now: chrono::NaiveDateTime, minutes: i64) -> bool {
        if self.active_reminder == 0 {
            return false;
        }
        let Some(task) = self
            .journal
            .tasks
            .iter_mut()
            .find(|t| t.reminder_id == self.active_reminder && t.notified && !t.done)
        else {
            return false;
        };
        let Some(at) = now.checked_add_signed(chrono::TimeDelta::minutes(minutes)) else {
            return false;
        };
        task.snooze = Some(at.format("%Y-%m-%dT%H:%M:%S").to_string());
        task.notified = false;
        self.active_reminder = 0;
        true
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
        }
    }

    pub fn take_reminder(&mut self) -> Option<String> {
        self.reminder_at(Local::now().naive_local())
    }
    fn reminder_at(&mut self, now: chrono::NaiveDateTime) -> Option<String> {
        let task = self
            .journal
            .tasks
            .iter_mut()
            .find(|t| t.due_reminder(now))?;
        task.notified = true;
        task.snooze = None;
        self.active_reminder = next_transient_id();
        task.reminder_id = self.active_reminder;
        Some(format!("{}  ·  {}", task.due()?.format("%d.%m"), task.text))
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
            if !n.body.trim().is_empty() && n.body.to_lowercase().contains(&query) {
                rows.push((Kind::Notes, n.body.clone()));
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
                if let Some(i) = self.journal.notes.iter().position(|n| n.body == text) {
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
mod tests {
    use super::*;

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
