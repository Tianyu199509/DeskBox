//! Shared predicates for date filters, colour filters and actions on the
//! visible selection. Recurrence always goes through Journal::toggle.
use super::*;
const SCOPES: [(&str, &str); 9] = [
    ("", "Все сроки"),
    ("сегодня", "Сегодня"),
    ("завтра", "Завтра"),
    ("неделя", "Эта неделя"),
    ("месяц", "Этот месяц"),
    ("просрочено", "Просрочено"),
    ("без", "Без срока"),
    ("активно", "В работе"),
    ("готово", "Выполненные"),
];
const COLORS: [&str; 9] = [
    "Без метки",
    "Красная",
    "Оранжевая",
    "Жёлтая",
    "Зелёная",
    "Синяя",
    "Фиолетовая",
    "Бирюзовая",
    "Розовая",
];
#[derive(Default)]
pub(super) struct Query {
    scope: String,
    color: Option<u8>,
    needle: String,
}
impl Query {
    pub(super) fn parse(input: &str) -> Self {
        let mut query = Self::default();
        let lower = input.to_lowercase();
        let mut words = Vec::new();
        for token in lower.split_whitespace() {
            if let Some(scope) = token.strip_prefix("срок:")
                && SCOPES.iter().any(|(key, _)| *key == scope)
            {
                query.scope = scope.into();
            } else if let Some(n) = token
                .strip_prefix("метка:")
                .and_then(|v| v.parse::<u8>().ok())
                .filter(|n| *n <= 8)
            {
                query.color = Some(n);
            } else {
                words.push(token);
            }
        }
        query.needle = words.join(" ");
        query
    }
    pub(super) fn visible(
        &self,
        t: &Task,
        now: NaiveDateTime,
        important: bool,
        hide: bool,
    ) -> bool {
        let today = t.schedule_date(now);
        let date = t.due();
        let finished = finished_today(t, now);
        if (t.generated
            && !t.done
            && date.is_some_and(|d| d > today)
            && !matches!(self.scope.as_str(), "неделя" | "месяц" | "завтра"))
            || (t.done && hide && self.scope != "готово" && !finished)
            || (important && !t.important)
            || self.color.is_some_and(|color| t.marker != color)
        {
            return false;
        }
        let match_scope = match self.scope.as_str() {
            "сегодня" => {
                date == Some(today) || ((!t.done || finished) && date.is_some_and(|d| d < today))
            }
            "активно" => !t.done,
            "завтра" => date.is_some() && date == today.succ_opt(),
            "неделя" => date.is_some_and(|d| d.iso_week() == today.iso_week()),
            "месяц" => {
                date.is_some_and(|d| (d.year(), d.month()) == (today.year(), today.month()))
            }
            "просрочено" => t.overdue(now),
            "без" => date.is_none(),
            "готово" => t.done,
            _ => true,
        };
        match_scope
            && (self.needle.is_empty() || t.markdown().to_lowercase().contains(&self.needle))
    }
    pub(super) fn today(&self) -> bool {
        self.scope == "сегодня"
    }
    pub(super) fn overdue(&self, t: &Task, now: NaiveDateTime, important: bool) -> bool {
        self.visible(t, now, important, false)
            && if matches!(self.scope.as_str(), "сегодня" | "просрочено") {
                previous(t, now)
            } else {
                t.overdue(now)
            }
    }
    pub(super) fn inherited_day(&self, today: NaiveDate) -> Option<NaiveDate> {
        match self.scope.as_str() {
            "сегодня" | "неделя" | "месяц" => Some(today),
            "завтра" => today.succ_opt(),
            _ => None,
        }
    }

    pub(super) fn inherit_marker(&self, task: &mut Task) {
        if let Some(n) = self.color {
            task.marker = n;
        }
    }
    pub(super) fn choose(ui: &mut Ui, input: &mut String) {
        let mut q = Self::parse(input);
        let mut changed = false;
        ui.menu_button("Срок и состояние", |ui| {
            for (code, title) in SCOPES {
                if ui.selectable_label(q.scope == code, title).clicked() {
                    q.scope = code.into();
                    changed = true;
                    ui.close();
                }
            }
        });
        ui.menu_button("Цвет метки", |ui| {
            if ui
                .selectable_value(&mut q.color, None, "Все цвета")
                .clicked()
            {
                changed = true;
                ui.close();
            }
            for (n, title) in COLORS.iter().enumerate() {
                if ui
                    .selectable_value(
                        &mut q.color,
                        Some(n as u8),
                        RichText::new(*title).color(marker(n as u8)),
                    )
                    .clicked()
                {
                    changed = true;
                    ui.close();
                }
            }
        });
        if changed {
            let mut parts = Vec::new();
            if !q.scope.is_empty() {
                parts.push(format!("срок:{}", q.scope));
            }
            if let Some(n) = q.color {
                parts.push(format!("метка:{n}"));
            }
            if !q.needle.is_empty() {
                parts.push(q.needle);
            }
            *input = parts.join(" ");
        }
    }
}
pub(super) fn previous(t: &Task, now: NaiveDateTime) -> bool {
    !t.done && t.due().is_some_and(|day| day < t.schedule_date(now))
}
pub(super) fn finished_today(t: &Task, now: NaiveDateTime) -> bool {
    t.done
        && t.repeat != Repeat::None
        && t.generated_date.is_some()
        && t.completed_at
            .as_deref()
            .and_then(|s| {
                s.parse::<NaiveDateTime>()
                    .or_else(|_| NaiveDateTime::parse_from_str(s, "%Y-%m-%d %H:%M:%S%.f"))
                    .ok()
            })
            .is_some_and(|stamp| t.schedule_date(stamp) == t.schedule_date(now))
}
#[derive(Clone, Copy)]
pub(super) enum Op {
    Done(bool),
    Important(bool),
    Color(u8),
    Date(Option<NaiveDate>),
    Repeat(Repeat),
    Remove,
}
impl TaskUi {
    pub(super) fn reschedule(&mut self, j: &mut Journal, now: NaiveDateTime, days: u64) {
        let q = Query::parse(&self.filter);
        let mut moved = Vec::new();
        for (i, t) in j.tasks.iter_mut().enumerate() {
            if !q.overdue(t, now, self.important) {
                continue;
            }
            let Some(day) = t.schedule_date(now).checked_add_days(Days::new(days)) else {
                continue;
            };
            if t.due() == Some(day) {
                continue;
            }
            let old = t.clone();
            t.date = Some(day.to_string());
            t.anchor = 0;
            t.notified = false;
            t.reminder_id = 0;
            t.snooze = None;
            moved.push((i, old, t.clone()));
        }
        if !moved.is_empty() {
            self.editing = None;
            self.rescheduled = moved;
        }
    }
    pub(super) fn undo_reschedule(&mut self, j: &mut Journal) {
        let changes = std::mem::take(&mut self.rescheduled);
        if changes
            .iter()
            .any(|(i, _, expected)| j.tasks.get(*i) != Some(expected))
        {
            self.status =
                "Задачи изменились. Чтобы сохранить правки, отмена переноса недоступна.".into();
            return;
        }
        for (i, before, _) in changes {
            j.tasks[i] = before;
        }
        self.editing = None;
    }
    pub(super) fn batch_menu(&mut self, ui: &mut Ui, now: NaiveDateTime) -> Option<Action> {
        let mut choice = None;
        ui.horizontal_wrapped(|ui| {
            if ui
                .small_button(format!("Выбрано {}  ·  снять", self.marked.len()))
                .clicked()
            {
                self.marked.clear();
            }
            ui.menu_button("Действия", |ui| {
                let mut offer = |ui: &mut Ui, label: &str, op: Op| {
                    if ui.button(label).clicked() {
                        choice = Some(Action::Batch(op));
                        ui.close();
                    }
                };
                offer(ui, "Выполнить", Op::Done(true));
                offer(ui, "Вернуть в работу", Op::Done(false));
                offer(ui, "Отметить важными", Op::Important(true));
                offer(ui, "Убрать важность", Op::Important(false));
                ui.menu_button("Цвет метки", |ui| {
                    for (n, title) in COLORS.iter().enumerate() {
                        offer(ui, title, Op::Color(n as u8));
                    }
                });
                ui.menu_button("Срок", |ui| {
                    for (label, n) in [("Сегодня", 0), ("Завтра", 1), ("Через неделю", 7)]
                    {
                        if let Some(d) = now.date().checked_add_days(Days::new(n)) {
                            offer(ui, label, Op::Date(Some(d)));
                        }
                    }
                    offer(ui, "Снять срок, напоминание и повтор", Op::Date(None));
                });
                ui.menu_button("Повтор", |ui| {
                    ui.weak("Для задач без срока первый день — сегодня.");
                    for r in [
                        Repeat::None,
                        Repeat::Daily,
                        Repeat::Weekdays,
                        Repeat::Weekly,
                        Repeat::Monthly,
                    ] {
                        offer(ui, r.caption(), Op::Repeat(r));
                    }
                });
                ui.menu_button("Удалить выбранные…", |ui| {
                    offer(ui, "Подтвердить удаление", Op::Remove);
                });
            });
        });
        choice
    }
    pub(super) fn run_batch(&mut self, j: &mut Journal, op: Op, now: NaiveDateTime) {
        let indexes = std::mem::take(&mut self.marked);
        if matches!(op, Op::Remove) {
            self.removed.clear();
        }
        // Descending indexes keep later generated rounds from changing the
        // target of a following action.
        for i in indexes.into_iter().rev() {
            let Some(t) = j.tasks.get_mut(i) else {
                continue;
            };
            match op {
                Op::Done(done) => {
                    if t.done != done {
                        j.toggle(i, now);
                    }
                }
                Op::Important(value) => t.important = value,
                Op::Color(n) => t.marker = n,
                Op::Remove => self.removed.push((i, j.tasks.remove(i))),
                Op::Date(d) => {
                    t.date = d.map(|day| day.to_string());
                    t.anchor = 0;
                    t.notified = false;
                    t.snooze = None;
                    t.reminder_id = 0;
                    if d.is_none() {
                        t.time = None;
                        t.reminder = None;
                        t.repeat = Repeat::None;
                        t.weekday_mask = 0;
                        t.every = 0;
                        t.day_start_hour = 0;
                        t.series = 0;
                        t.generated_date = None;
                        t.generated = false;
                    }
                }
                Op::Repeat(r) => {
                    if r != Repeat::None && t.date.is_none() {
                        t.date = Some(now.date().to_string());
                    }
                    if t.repeat != r {
                        t.repeat = r;
                        t.anchor = 0;
                        t.weekday_mask = 0;
                        t.every = 1;
                        t.series = 0;
                        t.generated_date = None;
                        t.generated = false;
                    }
                }
            }
        }
        self.editing = None;
    }
    pub(super) fn restore_batch(&mut self, j: &mut Journal) {
        for (index, task) in self.removed.drain(..).rev() {
            if !task.external_id.is_empty()
                && j.tasks.iter().any(|t| {
                    t.external_source == task.external_source && t.external_id == task.external_id
                })
            {
                continue;
            }
            j.tasks.insert(index.min(j.tasks.len()), task);
        }
        self.editing = None;
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn parity06_reschedule_preserves_color_filter_time_and_undo_contract() {
        let now = NaiveDate::from_ymd_opt(2026, 11, 9)
            .unwrap()
            .and_hms_opt(14, 0, 0)
            .unwrap();
        let mut j = Journal::default();
        for (i, marker) in [1, 2, 1].into_iter().enumerate() {
            j.tasks.push(Task {
                text: format!("Цвет {i}"),
                marker,
                date: Some("2026-11-08".into()),
                time: (i == 2).then(|| "16:30".into()),
                snooze: Some("2026-11-09 15:00:00".into()),
                ..Default::default()
            });
        }
        let mut state = TaskUi {
            filter: "срок:сегодня метка:1".into(),
            ..Default::default()
        };
        let initial = j.tasks.clone();
        state.reschedule(&mut j, now, 0);
        assert_eq!(j.tasks[0].due(), Some(now.date()));
        assert_eq!(j.tasks[1], initial[1]);
        assert_eq!(j.tasks[2].time.as_deref(), Some("16:30"));
        assert!(j.tasks[2].snooze.is_none());
        state.undo_reschedule(&mut j);
        assert_eq!(j.tasks, initial);
        state.reschedule(&mut j, now, 1);
        j.tasks[2].text = "Более свежая правка".into();
        state.undo_reschedule(&mut j);
        assert_eq!(j.tasks[0].due(), now.date().succ_opt());
        assert_eq!(j.tasks[2].text, "Более свежая правка");
    }
    #[test]
    fn parity06_next_round_defers_until_schedule_day() {
        let now = NaiveDate::from_ymd_opt(2026, 11, 9)
            .unwrap()
            .and_hms_opt(14, 0, 0)
            .unwrap();
        let mut j = Journal::default();
        j.tasks.push(Task {
            text: "Один раз в день".into(),
            date: Some(now.date().to_string()),
            repeat: Repeat::Daily,
            day_start_hour: 4,
            steps: vec![(true, "Записать".into())],
            ..Default::default()
        });
        j.toggle(0, now);
        let today = Query::parse("срок:сегодня");
        let all = Query::default();
        let plan = Query::parse("срок:неделя");
        assert_eq!(j.tasks.len(), 2);
        assert!(today.visible(&j.tasks[0], now, false, true));
        assert!(!all.visible(&j.tasks[1], now, false, false));
        assert!(plan.visible(&j.tasks[1], now, false, false));
        assert!(!j.tasks[1].steps[0].0);
        let early = now
            .date()
            .succ_opt()
            .unwrap()
            .and_hms_opt(3, 59, 59)
            .unwrap();
        let new_day = early + chrono::Duration::seconds(1);
        assert!(today.visible(&j.tasks[0], early, false, true));
        assert!(!today.visible(&j.tasks[1], early, false, false));
        assert!(!today.visible(&j.tasks[0], new_day, false, true));
        assert!(today.visible(&j.tasks[1], new_day, false, false));
    }

    #[test]
    fn parity06_today_includes_prior_overdue_but_not_completed_history() {
        let now = NaiveDate::from_ymd_opt(2026, 11, 9)
            .unwrap()
            .and_hms_opt(14, 0, 0)
            .unwrap();
        let query = Query::parse("срок:сегодня метка:2");
        let mut t = Task {
            date: Some("2026-11-08".into()),
            marker: 2,
            ..Default::default()
        };
        assert!(query.visible(&t, now, false, false));
        t.done = true;
        assert!(!query.visible(&t, now, false, false));
        t.done = false;
        t.marker = 3;
        assert!(!query.visible(&t, now, false, false));
    }

    #[test]
    fn parity04_batch_keeps_untouched_rows_recurrence_and_order() {
        let now = NaiveDate::from_ymd_opt(2027, 1, 13)
            .unwrap()
            .and_hms_opt(11, 30, 0)
            .unwrap();
        let mut j = Journal {
            tasks: ["Первый", "Второй", "Третий"]
                .map(|s| Task {
                    text: s.into(),
                    ..Default::default()
                })
                .to_vec(),
            ..Default::default()
        };
        let mut state = TaskUi::default();
        for op in [
            Op::Important(true),
            Op::Date(Some(now.date())),
            Op::Color(4),
            Op::Repeat(Repeat::Daily),
        ] {
            state.marked.extend([0, 2]);
            state.run_batch(&mut j, op, now);
        }
        assert_eq!(j.tasks[1].marker, 0);
        assert!(j.tasks[0].important && j.tasks[2].important && !j.tasks[1].important);
        state.marked.extend([0, 2]);
        state.run_batch(&mut j, Op::Remove, now);
        assert_eq!(j.tasks.len(), 1);
        state.restore_batch(&mut j);
        assert_eq!(j.tasks[2].text, "Третий");
        state.marked.extend([0, 2]);
        state.run_batch(&mut j, Op::Done(true), now);
        assert_eq!(j.tasks.len(), 5);
        assert_eq!(j.tasks[2].text, "Второй");
        state.marked.extend([1, 4]);
        state.run_batch(&mut j, Op::Date(None), now);
        assert_eq!(j.tasks[4].repeat, Repeat::None);
        assert!(j.tasks[1].date.is_none());
    }
    #[test]
    fn parity04_month_scope_and_marker_draft() {
        let day = NaiveDate::from_ymd_opt(2027, 1, 31).unwrap();
        let mut t = Task::default();
        let query = Query::parse("срок:завтра метка:5");
        t.date = query.inherited_day(day).map(|d| d.to_string());
        query.inherit_marker(&mut t);
        assert_eq!(t.marker, 5);
        assert_eq!(t.due(), day.succ_opt());
        assert!(!Query::parse("срок:месяц").visible(
            &t,
            day.and_hms_opt(12, 0, 0).unwrap(),
            false,
            false
        ));
    }
}
