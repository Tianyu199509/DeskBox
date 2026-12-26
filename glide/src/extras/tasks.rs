use super::*;
mod batch;
use chrono::{Days, NaiveDateTime};
use egui::Color32;

#[derive(Default)]
pub(super) struct TaskUi {
    schedule_draft: natural::Draft,
    pub filter: String,
    pub editing: Option<usize>,
    day: String,
    clock: String,
    custom_lead: String,
    marked: std::collections::BTreeSet<usize>,
    marked_epoch: u64,
    expanded_history: std::collections::BTreeSet<u64>,
    important: bool,
    step: String,
    undo: Option<(usize, Task)>,
    removed: Vec<(usize, Task)>,
    rescheduled: Vec<(usize, Task, Task)>,
    collapse_overdue: bool,
    status: String,
    pub exchange: super::exchange::Exchange,
    export: super::export::Export,
}

#[cfg(test)]
fn filtered_task(scope: &str, text: &str) -> Task {
    let mut e = Extras::new(&serde_json::json!({"tasks": [{"text": "Ранее"}]}));
    e.task_ui.filter = format!("срок:{scope} метка:5");
    e.draft = text.into();
    e.add_task(None);
    assert_eq!(e.journal.tasks.len(), 2, "{text}");
    let task = e.journal.tasks.remove(0);
    assert_eq!(task.marker, 5);
    task
}

#[cfg(test)]
#[test]
fn filter_day_applies_before_default_or_explicit_alarm() {
    for scope in ["сегодня", "завтра", "неделя", "месяц"] {
        let task = filtered_task(scope, "Отчёт");
        let created = task.created_at.as_deref().unwrap()[..10]
            .parse::<NaiveDate>()
            .unwrap();
        let due = if scope == "завтра" {
            created.succ_opt()
        } else {
            Some(created)
        };
        assert_eq!(task.due(), due);
        assert_eq!(task.reminder, Some(0), "{scope}");
        let muted = filtered_task(scope, "Отчёт без напоминания");
        assert!(muted.due().is_some());
        assert_eq!(muted.reminder, None);
        assert_eq!(muted.text, "Отчёт");
    }
    for scope in ["без", "готово", "активно", "просрочено"] {
        let t = filtered_task(scope, "Отчёт");
        assert_eq!((t.date, t.reminder), (None, None));
    }
}

#[cfg(test)]
#[test]
fn filter_day_respects_explicit_dates_and_alarm_offsets() {
    let t = filtered_task("завтра", "Отчёт за 15 минут");
    assert!(t.due().is_some());
    assert_eq!(t.reminder, Some(15));
    assert_eq!(t.text, "Отчёт");
    let explicit = filtered_task("завтра", "Отчёт 23.04.2035 без напоминания");
    assert_eq!(explicit.date.as_deref(), Some("2035-04-23"));
    assert_eq!(explicit.reminder, None);
}

#[cfg(test)]
#[test]
fn parity04_new_task_inherits_important_context() {
    let mut e = Extras::new(&Value::Null);
    e.task_ui.important = true;
    e.draft = "Проверка проекта".into();
    e.add_task(None);
    assert!(e.journal.tasks[0].important);
    assert!(e.task_ui.important);
}

#[cfg(test)]
#[test]
fn parity04_task_batch_visible_for_selected() {
    let mut state = TaskUi::default();
    state.marked.extend([0, 1]);
    let mut j = Journal::default();
    j.tasks.extend(["Первая", "Вторая"].map(|text| Task {
        text: text.into(),
        ..Default::default()
    }));
    let labels = rendered_labels(|ui| {
        state.list(ui, &mut j, 0, Local::now().naive_local(), false);
    });
    assert!(labels.contains("Действия"), "{labels}");
}
#[cfg(test)]
#[test]
fn parity04_calendar_and_marker_filters_change_visible_rows() {
    let mut state = TaskUi {
        filter: "срок:неделя метка:3".into(),
        ..Default::default()
    };
    let now = NaiveDate::from_ymd_opt(2027, 11, 29)
        .unwrap()
        .and_hms_opt(11, 0, 0)
        .unwrap();
    let mut j = Journal::default();
    j.tasks.extend(
        [
            ("Входит", "2027-12-01", 3),
            ("Другой цвет", "2027-12-01", 2),
            ("Вне недели", "2027-12-09", 3),
        ]
        .map(|(text, day, marker)| Task {
            text: text.into(),
            date: Some(day.into()),
            marker,
            ..Default::default()
        }),
    );
    let labels = rendered_labels(|ui| {
        state.list(ui, &mut j, 0, now, false);
    });
    assert!(
        labels.contains("Входит")
            && !labels.contains("Вне недели")
            && !labels.contains("Другой цвет"),
        "{labels}"
    );
}

#[cfg(test)]
#[test]
fn parity05_task_history_collapses_and_due_dates_order_active() {
    let mut state = TaskUi::default();
    let now = NaiveDate::from_ymd_opt(2027, 11, 29)
        .unwrap()
        .and_hms_opt(11, 0, 0)
        .unwrap();
    let mut j = Journal::default();
    for (text, date, done) in [
        ("Позже", "2027-12-31", false),
        ("Прошлый", "2027-11-18", true),
        ("Раньше", "2027-11-30", false),
        ("Последний", "2027-11-28", true),
    ] {
        j.tasks.push(Task {
            text: text.into(),
            date: Some(date.into()),
            done,
            repeat: Repeat::Daily,
            series: 1,
            ..Default::default()
        });
    }
    let labels = rendered_labels(|ui| {
        state.list(ui, &mut j, 0, now, false);
    });
    assert!(
        labels.contains("Последний") && !labels.contains("Прошлый"),
        "{labels}"
    );
    assert!(labels.find("Раньше").unwrap() < labels.find("Позже").unwrap());
    assert_eq!(j.tasks[0].text, "Позже");
}

pub(crate) fn marker(index: u8) -> Color32 {
    let [r, g, b] = [
        [138, 143, 152],
        [227, 77, 77],
        [240, 138, 60],
        [242, 201, 76],
        [76, 175, 109],
        [77, 143, 227],
        [155, 107, 232],
        [45, 183, 163],
        [230, 106, 162],
    ][usize::from(index.min(8))];
    Color32::from_rgb(r, g, b)
}

enum Action {
    Toggle(usize),
    Edit(usize),
    Remove(usize),
    Convert(usize),
    Batch(batch::Op),
    Move(reorder::Move, Vec<usize>),
}

impl TaskUi {
    pub fn reset_list(&mut self) {
        self.editing = None;
        self.filter.clear();
        self.important = false;
    }
    pub fn select(&mut self, index: usize, task: &Task) {
        self.editing = Some(index);
        self.custom_lead = task.reminder.map(|m| m.to_string()).unwrap_or_default();
        self.day = task
            .due()
            .map_or_else(String::new, |d| d.format("%d.%m.%Y").to_string());
        self.clock = task.time.clone().unwrap_or_default();
        self.step.clear();
        self.status.clear();
    }

    fn list(
        &mut self,
        ui: &mut Ui,
        j: &mut Journal,
        epoch: u64,
        now: NaiveDateTime,
        hide: bool,
    ) -> Option<Action> {
        let mut action = None;
        let mut visible = Vec::new();
        let mut requested = None;
        let list = ui.make_persistent_id(("task-order", epoch, j.tasks.len()));
        if self.marked_epoch != epoch {
            self.marked.clear();
            self.marked_epoch = epoch;
        }
        let query = batch::Query::parse(&self.filter);
        let mut groups = std::collections::BTreeMap::<u64, (usize, usize)>::new();
        let stamp = |index: usize| {
            j.tasks[index]
                .completed_at
                .as_deref()
                .or(j.tasks[index].date.as_deref())
        };
        for (i, t) in j.tasks.iter().enumerate() {
            if !query.visible(t, now, self.important, hide)
                || (query.today() && self.collapse_overdue && batch::previous(t, now))
            {
                continue;
            }
            visible.push(i);
            if t.series != 0 && t.done {
                let (lead, count) = groups.entry(t.series).or_insert((i, 0));
                *count += 1;
                if stamp(i) > stamp(*lead) {
                    *lead = i;
                }
            }
        }
        visible.retain(|&i| {
            let t = &j.tasks[i];
            !t.done
                || self.expanded_history.contains(&t.series)
                || groups.get(&t.series).is_none_or(|&(lead, _)| lead == i)
        });
        if !j.manual_task_order {
            visible.sort_by_key(|&i| {
                let t = &j.tasks[i];
                (
                    t.done,
                    query.today() && !batch::previous(t, now),
                    !t.important,
                    t.due().unwrap_or(NaiveDate::MAX),
                    t.clock().unwrap_or_default(),
                )
            });
        }
        self.marked.retain(|index| visible.contains(index));
        if !self.marked.is_empty() {
            action = self.batch_menu(ui, now);
        }
        ScrollArea::vertical().id_salt("tasks").show(ui, |ui| {
            for &index in &visible {
                let task = &mut j.tasks[index];
                ui.push_id((epoch, index), |ui| {
                    let row = ui.horizontal(|ui| {
                        reorder::grip(ui, list, index, &mut self.marked);
                        let mut done = task.done;
                        if ui.checkbox(&mut done, "").changed() {
                            action = Some(Action::Toggle(index));
                        }
                        let due = task.due().map_or_else(
                            || "···".to_owned(),
                            |day| day.format("%d.%m").to_string(),
                        );
                        let date = if let Some(clock) = task.clock() {
                            format!("{due} {}", clock.format("%H:%M"))
                        } else {
                            due
                        };
                        let mut label = RichText::new(date).size(12.);
                        if task.overdue(now) {
                            label = label.color(ui.visuals().error_fg_color);
                        }
                        if ui
                            .add(Button::new(label).selected(self.editing == Some(index)))
                            .on_hover_text("Срок, повтор и подробности")
                            .clicked()
                        {
                            action = Some(Action::Edit(index));
                        }
                        let (spot, resp) = ui.allocate_exact_size(vec2(18., 22.), Sense::click());
                        ui.painter().text(
                            spot.center(),
                            Align2::CENTER_CENTER,
                            if task.important {
                                "\u{e735}"
                            } else {
                                "\u{e734}"
                            },
                            symbols(14.),
                            if task.important && task.marker == 0 {
                                accent(ui)
                            } else {
                                marker(task.marker)
                            },
                        );
                        if resp.on_hover_text("Важная задача").clicked() {
                            task.important = !task.important;
                        }
                        let label = if task.text.trim().is_empty() {
                            "Без названия"
                        } else {
                            task.text.as_str()
                        };
                        let text = if task.done {
                            RichText::new(label).strikethrough().weak()
                        } else {
                            RichText::new(label)
                        };
                        let response = ui
                            .add(Label::new(text).truncate().sense(Sense::click()))
                            .on_hover_text(&task.text);
                        if response.clicked() {
                            action = Some(Action::Edit(index));
                        }
                        response.context_menu(|ui| {
                            if ui.button("Подробности").clicked() {
                                action = Some(Action::Edit(index));
                                ui.close();
                            }
                            if ui.button("Создать заметку").clicked() {
                                action = Some(Action::Convert(index));
                                ui.close();
                            }
                            if ui.button("Удалить задачу").clicked() {
                                action = Some(Action::Remove(index));
                                ui.close();
                            }
                        });
                    });
                    if batch::finished_today(task, now)
                        && let Some(day) = task
                            .generated_date
                            .as_deref()
                            .and_then(|d| d.parse::<NaiveDate>().ok())
                    {
                        ui.weak(format!(
                            "На сегодня готово · следующий повтор {}",
                            day.format("%d.%m")
                        ));
                    }
                    if task.done
                        && let Some(&(lead, count)) = groups.get(&task.series)
                        && index == lead
                        && count > 1
                    {
                        let open = self.expanded_history.contains(&task.series);
                        if ui
                            .small_button(if open {
                                "Свернуть повторы".into()
                            } else {
                                format!("Ещё выполнено в серии · {}", count - 1)
                            })
                            .clicked()
                            && !self.expanded_history.remove(&task.series)
                        {
                            self.expanded_history.insert(task.series);
                        }
                    }
                    if let Some(m) = reorder::target(ui, row.response, list, index) {
                        requested = Some(m);
                    }
                });
            }
            if visible.is_empty() {
                ui.weak(if j.tasks.is_empty() {
                    "Например, «Купить молоко завтра в 18:30»"
                } else {
                    "Подходящих задач нет."
                });
            }
        });
        if let Some(m) = requested {
            return Some(Action::Move(m, visible));
        }
        action
    }

    fn detail(
        &mut self,
        ui: &mut Ui,
        j: &mut Journal,
        now: NaiveDateTime,
        profile: &std::path::Path,
    ) -> Option<Action> {
        let Some(index) = self.editing else {
            ui.weak("Выберите задачу, чтобы изменить срок, добавить шаги или вложения.");
            return None;
        };
        let task = j.tasks.get_mut(index)?;
        let mut action = None;
        ScrollArea::vertical()
            .id_salt(("task-detail", index))
            .show(ui, |ui| {
                ui.horizontal_wrapped(|ui| {
                    if ui.button("К списку").clicked() {
                        self.editing = None;
                    }
                    if ui
                        .button("В заметки")
                        .on_hover_text("Создать копию с шагами и вложениями")
                        .clicked()
                    {
                        action = Some(Action::Convert(index));
                    }
                    ui.menu_button("···", |ui| {
                        if ui.button("Удалить задачу").clicked() {
                            action = Some(Action::Remove(index));
                            ui.close();
                        }
                    });
                });
                ui.add(
                    TextEdit::singleline(&mut task.text)
                        .desired_width(f32::INFINITY)
                        .hint_text("Задача"),
                );
                ui.horizontal_wrapped(|ui| {
                    ui.checkbox(&mut task.important, "Важно");
                    ui.menu_button(
                        RichText::new("● Метка").color(marker(task.marker)),
                        |ui| {
                            for (n, label) in [
                                "Без метки",
                                "Красная",
                                "Оранжевая",
                                "Жёлтая",
                                "Зелёная",
                                "Синяя",
                                "Фиолетовая",
                                "Бирюзовая",
                                "Розовая",
                            ]
                            .iter()
                            .enumerate()
                            {
                                if ui
                                    .selectable_value(
                                        &mut task.marker,
                                        n as u8,
                                        RichText::new(*label).color(marker(n as u8)),
                                    )
                                    .clicked()
                                {
                                    ui.close();
                                }
                            }
                        },
                    );
                });
                ui.horizontal_wrapped(|ui| {
                    for (name, d) in [
                        ("Сегодня", Some(now.date())),
                        ("Завтра", now.date().succ_opt()),
                        ("Без срока", None),
                    ] {
                        if ui.small_button(name).clicked() {
                            self.day =
                                d.map_or_else(String::new, |d| d.format("%d.%m.%Y").to_string());
                            if d.is_none() {
                                self.clock.clear();
                            }
                            self.apply_date(task);
                        }
                    }
                });
                ui.horizontal_wrapped(|ui| {
                    ui.add(
                        TextEdit::singleline(&mut self.day)
                            .desired_width(91.)
                            .hint_text("ДД.ММ.ГГГГ"),
                    );
                    ui.add(
                        TextEdit::singleline(&mut self.clock)
                            .desired_width(48.)
                            .hint_text("ЧЧ:ММ"),
                    );
                    if ui.button("Задать").clicked() {
                        self.apply_date(task);
                    }
                });
                if task.due().is_some() {
                    ui.horizontal_wrapped(|ui| {
                        ComboBox::from_id_salt("repeat")
                            .selected_text(task.repeat.caption())
                            .show_ui(ui, |ui| {
                                for mode in [
                                    Repeat::None,
                                    Repeat::Daily,
                                    Repeat::Weekdays,
                                    Repeat::Weekly,
                                    Repeat::Monthly,
                                ] {
                                    ui.selectable_value(&mut task.repeat, mode, mode.caption());
                                }
                            });
                        if task.repeat == Repeat::Daily {
                            task.every = task.every.max(1);
                            ui.add(
                                egui::DragValue::new(&mut task.every)
                                    .range(1..=365)
                                    .prefix("Интервал ")
                                    .suffix(" дн."),
                            );
                            ui.add(
                                egui::DragValue::new(&mut task.day_start_hour)
                                    .range(0..=23)
                                    .prefix("Начало дня ")
                                    .suffix(":00"),
                            );
                        } else if task.repeat == Repeat::Weekly {
                            ui.horizontal_wrapped(|ui| {
                                for (idx, name) in ["Пн", "Вт", "Ср", "Чт", "Пт", "Сб", "Вс"]
                                    .iter()
                                    .enumerate()
                                {
                                    let bit = 1u8 << ((idx + 1) % 7);
                                    if ui
                                        .selectable_label(task.weekday_mask & bit != 0, *name)
                                        .clicked()
                                    {
                                        task.weekday_mask ^= bit;
                                    }
                                }
                            });
                            if task.weekday_mask == 0 {
                                ui.weak("День недели совпадает со сроком.");
                            }
                        }
                    });
                    ui.horizontal_wrapped(|ui| {
                        let caption = |m: Option<u16>| match m {
                            None => "Без напоминания".into(),
                            Some(0) => "В срок".into(),
                            Some(1440) => "За сутки".into(),
                            Some(n) => format!("За {n} мин"),
                        };
                        ComboBox::from_id_salt("reminder")
                            .selected_text(caption(task.reminder))
                            .show_ui(ui, |ui| {
                                for offset in [
                                    None,
                                    Some(0),
                                    Some(5),
                                    Some(10),
                                    Some(15),
                                    Some(30),
                                    Some(60),
                                    Some(1440),
                                ] {
                                    if ui
                                        .selectable_value(
                                            &mut task.reminder,
                                            offset,
                                            caption(offset),
                                        )
                                        .changed()
                                    {
                                        task.notified = false;
                                        self.custom_lead = task
                                            .reminder
                                            .map(|m| m.to_string())
                                            .unwrap_or_default();
                                        task.snooze = None;
                                    }
                                }
                            });
                        ui.menu_button("Свой интервал", |ui| {
                            ui.weak("За сколько минут напомнить");
                            ui.add(
                                TextEdit::singleline(&mut self.custom_lead)
                                    .char_limit(6)
                                    .desired_width(90.),
                            );
                            let minutes = natural::lead(&self.custom_lead);
                            if minutes.is_none() {
                                ui.colored_label(
                                    ui.visuals().warn_fg_color,
                                    "От 0 до 10 080 минут",
                                );
                            }
                            if ui
                                .add_enabled(minutes.is_some(), Button::new("Применить"))
                                .clicked()
                            {
                                task.reminder = minutes;
                                task.notified = false;
                                task.snooze = None;
                                ui.close();
                            }
                        });
                        if task.reminder.is_some() && task.time.is_none() {
                            ui.weak(j.all_day.label());
                        }
                        if let Some(until) = &task.snooze {
                            ui.weak(format!("Отложено до {}", until.replace('T', " ")));
                            if ui.small_button("Отменить отсрочку").clicked() {
                                task.snooze = None;
                            }
                        }
                    });
                }
                ui.collapsing("Внешний идентификатор", |ui| {
                    ui.add(
                        TextEdit::singleline(&mut task.external_source)
                            .hint_text("Источник")
                            .char_limit(100)
                            .desired_width(f32::INFINITY),
                    );
                    ui.add(
                        TextEdit::singleline(&mut task.external_id)
                            .hint_text("Идентификатор")
                            .char_limit(256)
                            .desired_width(f32::INFINITY),
                    );
                });
                ui.add(
                    TextEdit::multiline(&mut task.notes)
                        .desired_width(f32::INFINITY)
                        .desired_rows(2)
                        .hint_text("Подробности"),
                );
                let mut remove = None;
                for (i, (done, text)) in task.steps.iter_mut().enumerate() {
                    ui.horizontal(|ui| {
                        ui.checkbox(done, "");
                        if ui.small_button("×").on_hover_text("Убрать шаг").clicked() {
                            remove = Some(i);
                        }
                        ui.add(TextEdit::singleline(text).desired_width(f32::INFINITY));
                    });
                }
                if let Some(index) = remove {
                    task.steps.remove(index);
                }
                ui.horizontal(|ui| {
                    let add = ui.button("+").clicked();
                    let edit = ui.add(
                        TextEdit::singleline(&mut self.step)
                            .desired_width(f32::INFINITY)
                            .hint_text("Новый шаг"),
                    );
                    if (add || (edit.lost_focus() && ui.input(|i| i.key_pressed(egui::Key::Enter))))
                        && !self.step.trim().is_empty()
                    {
                        task.steps.push((false, std::mem::take(&mut self.step)));
                        edit.request_focus();
                    }
                });
                attachments(ui, &mut task.files, &mut self.status, profile);
            });
        action
    }

    fn apply_date(&mut self, task: &mut Task) {
        let day = self.day.trim();
        let clock = self.clock.trim();
        let date = NaiveDate::parse_from_str(day, "%d.%m.%Y")
            .or_else(|_| day.parse::<NaiveDate>())
            .ok();
        let time = natural::edit_time(clock);
        if (!day.is_empty() && date.is_none())
            || (!clock.is_empty() && (time.is_none() || date.is_none()))
        {
            self.status = "Проверьте дату и время. Пример — 23.04.2028 15:30.".into();
            return;
        }
        if task.date.is_none() && date.is_some() && time.is_none() {
            task.reminder.get_or_insert(0);
        }
        task.date = date.map(|d| d.to_string());
        task.time = time.map(|t| t.format("%H:%M").to_string());
        task.anchor = 0;
        task.notified = false;
        task.snooze = None;
        if date.is_none() {
            task.repeat = Repeat::None;
            task.reminder = None;
        }
        self.status = "Срок обновлён".into();
    }
}

impl Extras {
    // Use the same fallback date in the preview and on submission. Applying
    // it after parsing loses both the default alarm and an explicit offset.
    fn update_task_draft(&mut self, date: Option<NaiveDate>) -> Option<batch::Query> {
        let now = Local::now().naive_local();
        let query = (date.is_none() && !self.draft.trim().is_empty())
            .then(|| batch::Query::parse(&self.task_ui.filter));
        let day = date.or_else(|| query.as_ref()?.inherited_day(now.date()));
        self.task_ui
            .schedule_draft
            .update_with(&self.draft, day, now, self.journal.natural_input);
        query
    }

    pub(super) fn add_task(&mut self, date: Option<NaiveDate>) {
        if self.draft.trim().is_empty() {
            return;
        }
        let query = self.update_task_draft(date);
        let Some(mut task) = self.task_ui.schedule_draft.selected() else {
            return;
        };
        self.task_ui.schedule_draft = natural::Draft::default();
        task.important |= self.task_ui.important;
        if let Some(query) = query {
            query.inherit_marker(&mut task);
        }
        self.journal.prepend_new(task);
        self.task_ui.editing = None;
        self.task_ui.filter.clear();
        self.draft.clear();
        self.task_epoch += 1;
    }

    pub(super) fn task_input(&mut self, ui: &mut Ui, date: Option<NaiveDate>) {
        ui.horizontal(|ui| {
            let hint = date.map_or_else(
                || {
                    if !self.journal.natural_input.enabled {
                        "Новая задача".to_owned()
                    } else {
                        "Новая задача, например «Звонок завтра в 10:00»".to_owned()
                    }
                },
                |day| format!("Задача на {}", day.format("%d.%m")),
            );
            let edit = ui.add(
                TextEdit::singleline(&mut self.draft)
                    .desired_width((ui.available_width() - 57.).max(50.))
                    .margin(6)
                    .hint_text(hint),
            );
            self.update_task_draft(date);
            let enter = edit.lost_focus() && ui.input(|i| i.key_pressed(egui::Key::Enter));
            if ui
                .add_enabled(
                    self.task_ui.schedule_draft.selected().is_some(),
                    primary(ui, "+"),
                )
                .on_hover_text("Добавить задачу")
                .clicked()
                || enter
            {
                self.add_task(date);
                edit.request_focus();
            }
        });
        self.task_ui.schedule_draft.ui(ui);
    }

    pub(super) fn tasks(&mut self, ui: &mut Ui) {
        self.undo_widget_changes(ui);
        let wide = ui.available_width() >= 540.;
        if wide || self.task_ui.editing.is_none() {
            self.task_input(ui, None);
        }
        let now = Local::now().naive_local();
        let state = &mut self.task_ui;
        let j = &mut self.journal;
        if state.export.open {
            state.export.ui(ui, &j.tasks, now, &mut state.status);
            return;
        }
        if (state.editing.is_none() || wide)
            && state.exchange.ui(ui, &mut j.tasks, &mut state.status)
        {
            self.task_epoch += 1;
            state.editing = None;
        }
        if !state.status.is_empty() {
            ui.horizontal_wrapped(|ui| {
                if ui.small_button("×").clicked() {
                    state.status.clear();
                }
                ui.weak(&state.status);
            });
        }
        if !state.rescheduled.is_empty()
            && ui
                .small_button(format!("Отменить перенос ({})", state.rescheduled.len()))
                .clicked()
        {
            state.undo_reschedule(j);
            self.task_epoch += 1;
        }
        if !state.removed.is_empty()
            && ui
                .small_button(format!(
                    "Вернуть удалённые задачи ({})",
                    state.removed.len()
                ))
                .clicked()
        {
            state.restore_batch(j);
            self.task_epoch += 1;
        }
        if state.undo.is_some()
            && ui.small_button("Вернуть удалённую задачу").clicked()
            && let Some((i, task)) = state.undo.take()
        {
            j.tasks.insert(i.min(j.tasks.len()), task);
            self.task_epoch += 1;
            state.editing = None;
        }
        let total = j.tasks.len();
        if total == 0 {
            ui.menu_button("Распознавание сроков", |ui| {
                j.natural_input.controls(ui)
            });
        }
        if total > 0 && (wide || state.editing.is_none()) {
            let done = j.tasks.iter().filter(|t| t.done).count();
            ui.horizontal_wrapped(|ui| {
                ui.add(
                    TextEdit::singleline(&mut state.filter)
                        .desired_width((ui.available_width() - 176.).max(54.))
                        .hint_text("Поиск"),
                );
                ui.weak(format!("{done} из {total}"));
                ui.menu_button("Фильтр", |ui| {
                    ui.checkbox(&mut self.hide_completed, "Скрыть готовые");
                    ui.checkbox(&mut state.important, "Только важные");
                    ui.checkbox(&mut j.manual_task_order,"Ручной порядок").on_hover_text("Перетаскивание включает этот режим. Снимите флажок для сортировки по важности и сроку.");
                    j.all_day.ui(ui);
                    ui.menu_button("Распознавание сроков", |ui| j.natural_input.controls(ui));
                    batch::Query::choose(ui, &mut state.filter);
                    if ui.button("Выбрать все видимые").clicked() {
                        let query = batch::Query::parse(&state.filter);
                        state.marked_epoch = self.task_epoch;
                        state.marked = j
                            .tasks
                            .iter()
                            .enumerate()
                            .filter_map(|(i, t)| {
                                query
                                    .visible(t, now, state.important, self.hide_completed)
                                    .then_some(i)
                            })
                            .collect();
                        ui.close();
                    }
                    ui.weak("Щёлкните по ручкам слева, чтобы выбрать несколько задач.");
                    if ui.button("Экспорт в Excel и CSV…").clicked() {
                        state.export.open = true;
                        ui.close();
                    }
                    if ui.button("Экспорт в Markdown…").clicked() {
                        let content = j
                            .tasks
                            .iter()
                            .map(Task::markdown)
                            .collect::<Vec<_>>()
                            .join("\n\n");
                        save_markdown(&content, &mut state.status);
                        ui.close();
                    }
                });
            });
            ui.add(
                ProgressBar::new(done as f32 / total as f32)
                    .desired_height(4.)
                    .fill(accent(ui)),
            );
            let query = batch::Query::parse(&state.filter);
            let old = j
                .tasks
                .iter()
                .filter(|t| query.overdue(t, now, state.important))
                .count();
            if old > 0 {
                ui.horizontal_wrapped(|ui| {
                    ui.colored_label(ui.visuals().error_fg_color, format!("Просрочено {old}"));
                    if query.today()
                        && ui
                            .small_button(if state.collapse_overdue {
                                "Развернуть"
                            } else {
                                "Свернуть"
                            })
                            .clicked()
                    {
                        state.collapse_overdue = !state.collapse_overdue;
                    }
                    ui.menu_button(format!("Перенести ({old})"), |ui| {
                        for (name, n) in [("Сегодня", 0), ("Завтра", 1), ("Через неделю", 7)]
                        {
                            if ui.button(name).clicked() {
                                state.reschedule(j, now, n);
                                self.task_epoch += 1;
                                ui.close();
                            }
                        }
                    });
                });
            }
        }
        let action = if wide {
            ui.columns(2, |cols| {
                let a = state.list(&mut cols[0], j, self.task_epoch, now, self.hide_completed);
                state.detail(&mut cols[1], j, now, &self.profile).or(a)
            })
        } else if state.editing.is_some() {
            state.detail(ui, j, now, &self.profile)
        } else {
            state.list(ui, j, self.task_epoch, now, self.hide_completed)
        };
        match action {
            Some(Action::Batch(op)) => {
                state.run_batch(j, op, now);
                self.task_epoch += 1;
            }
            Some(Action::Move(m, ids)) => {
                if let Some(map) =
                    reorder::reorder_slots(&mut j.tasks, &ids, &state.marked, m, true)
                {
                    j.manual_task_order = true;
                    state.editing = state.editing.and_then(|i| map.get(i).copied());
                    self.task_epoch += 1;
                    state.marked_epoch = self.task_epoch;
                    state.marked = state
                        .marked
                        .iter()
                        .filter_map(|&i| map.get(i).copied())
                        .collect();
                }
            }
            Some(Action::Toggle(i)) => {
                j.toggle(i, now);
                self.task_epoch += 1;
                state.editing = None;
            }
            Some(Action::Edit(i)) => state.select(i, &j.tasks[i]),
            Some(Action::Remove(i)) => {
                state.undo = Some((i, j.tasks.remove(i)));
                self.task_epoch += 1;
                state.editing = None;
            }
            Some(Action::Convert(i)) => match j.convert_task(i) {
                Ok(()) => {
                    self.note_ui.reset();
                    self.note_epoch += 1;
                    state.status = "Заметка создана. Задача сохранена.".into();
                }
                Err(e) => state.status = e.into(),
            },
            None => {}
        }
    }
}
