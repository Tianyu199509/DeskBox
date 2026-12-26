use super::*;
use chrono::{Days, NaiveDateTime};
use egui::Color32;

#[derive(Default)]
pub(super) struct TaskUi {
    pub filter: String,
    pub editing: Option<usize>,
    day: String,
    clock: String,
    important: bool,
    step: String,
    undo: Option<(usize, Task)>,
    status: String,
    exchange: super::exchange::Exchange,
}

fn marker(index: u8) -> Color32 {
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
}

impl TaskUi {
    pub fn select(&mut self, index: usize, task: &Task) {
        self.editing = Some(index);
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
        let mut visible = 0;
        let needle = self.filter.trim().to_lowercase();
        ScrollArea::vertical().id_salt("tasks").show(ui, |ui| {
            for (index, task) in j.tasks.iter_mut().enumerate() {
                if (hide && task.done)
                    || (self.important && !task.important)
                    || (!needle.is_empty() && !task.markdown().to_lowercase().contains(&needle))
                {
                    continue;
                }
                visible += 1;
                ui.push_id((epoch, index), |ui| {
                    ui.horizontal(|ui| {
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
                });
            }
            if visible == 0 {
                ui.weak(if j.tasks.is_empty() {
                    "Например, «Купить молоко завтра в 18:30»"
                } else {
                    "Подходящих задач нет."
                });
            }
        });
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
                                        task.snooze = None;
                                    }
                                }
                            });
                        if task.reminder.is_some() && task.time.is_none() {
                            ui.weak("Срок в 09:00");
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
        let time = schedule::time(clock);
        if (!day.is_empty() && date.is_none())
            || (!clock.is_empty() && (time.is_none() || date.is_none()))
        {
            self.status = "Проверьте дату и время. Пример — 23.04.2028 15:30.".into();
            return;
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
    pub(super) fn add_task(&mut self, date: Option<NaiveDate>) {
        if self.draft.trim().is_empty() {
            return;
        }
        let task = Task::parse(&self.draft, date, Local::now().naive_local());
        self.journal.tasks.insert(0, task);
        self.task_ui.editing = None;
        self.task_ui.filter.clear();
        self.task_ui.important = false;
        self.draft.clear();
        self.task_epoch += 1;
    }

    pub(super) fn task_input(&mut self, ui: &mut Ui, date: Option<NaiveDate>) {
        ui.horizontal(|ui| {
            let hint = date.map_or_else(
                || "Новая задача, например «Звонок завтра в 10:00»".to_owned(),
                |day| format!("Задача на {}", day.format("%d.%m")),
            );
            let edit = ui.add(
                TextEdit::singleline(&mut self.draft)
                    .desired_width((ui.available_width() - 57.).max(50.))
                    .margin(6)
                    .hint_text(hint),
            );
            let enter = edit.lost_focus() && ui.input(|i| i.key_pressed(egui::Key::Enter));
            if ui
                .add_enabled(!self.draft.trim().is_empty(), primary(ui, "+"))
                .on_hover_text("Добавить задачу")
                .clicked()
                || enter
            {
                self.add_task(date);
                edit.request_focus();
            }
        });
    }

    pub(super) fn tasks(&mut self, ui: &mut Ui) {
        let wide = ui.available_width() >= 540.;
        if wide || self.task_ui.editing.is_none() {
            self.task_input(ui, None);
        }
        let now = Local::now().naive_local();
        let state = &mut self.task_ui;
        let j = &mut self.journal;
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
        if state.undo.is_some()
            && ui.small_button("Вернуть удалённую задачу").clicked()
            && let Some((i, task)) = state.undo.take()
        {
            j.tasks.insert(i.min(j.tasks.len()), task);
            self.task_epoch += 1;
            state.editing = None;
        }
        let total = j.tasks.len();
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
            let old = j.tasks.iter().filter(|t| t.overdue(now)).count();
            if old > 0 {
                ui.horizontal_wrapped(|ui| {
                    ui.colored_label(ui.visuals().error_fg_color, format!("Просрочено {old}"));
                    ui.menu_button("Перенести все", |ui| {
                        for (name, n) in [("Сегодня", 0), ("Завтра", 1), ("Через неделю", 7)]
                        {
                            if ui.button(name).clicked()
                                && let Some(day) = now.date().checked_add_days(Days::new(n))
                            {
                                for task in j.tasks.iter_mut().filter(|t| t.overdue(now)) {
                                    task.date = Some(day.to_string());
                                    task.notified = false;
                                    task.snooze = None;
                                    task.anchor = 0;
                                }
                                state.editing = None;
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
            Some(Action::Convert(i)) => {
                let task = &j.tasks[i];
                j.notes.push(Note {
                    body: task.markdown(),
                    files: task.files.clone(),
                    ..Default::default()
                });
                j.selected = j.notes.len() - 1;
                state.status = "Заметка создана. Задача сохранена.".into();
            }
            None => {}
        }
    }
}
