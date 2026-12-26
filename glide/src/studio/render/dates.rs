//! Переходы по месяцам не меняют выбранную дату до нажатия дня.
use super::*;
use chrono::{Datelike, Days, Local, Months, NaiveDate as Day};
use std::collections::BTreeMap;

fn read_date(s: &str) -> Option<Day> {
    let d = Day::parse_from_str(s.get(..10)?, "%Y-%m-%d").ok()?;
    (1..=9999).contains(&d.year()).then_some(d)
}
fn month(d: Day) -> Day {
    d.with_day(1).unwrap_or(d)
}
fn heading(d: Day) -> String {
    let names = [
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
    format!("{} {}", names[d.month0() as usize], d.year())
}
impl Scene<'_> {
    pub(super) fn date_control(
        &mut self,
        ui: &mut Ui,
        id: &str,
        n: &Value,
        current: &Value,
        fallback: &Value,
    ) -> Option<Value> {
        let today = Local::now().date_naive();
        let selected = read_date(&text(current))
            .or_else(|| read_date(&text(fallback)))
            .unwrap_or(today);
        let key = ui.make_persistent_id(("calendar", id));
        let picker = n["type"] == "DatePicker";
        let mut state = ui.data(|m| m.get_temp::<(Day, Day, bool)>(key)).unwrap_or((
            selected,
            month(selected),
            !picker,
        ));
        if state.0 != selected {
            state.0 = selected;
            state.1 = month(selected);
        }
        let mut result = None;
        if picker && ui.button(selected.format("%d.%m.%Y").to_string()).clicked() {
            state.2 = !state.2;
        }
        if state.2 {
            let dt = state.1;
            let mut marks = BTreeMap::<Day, usize>::new();
            let field_key = match field(n, "dateField") {
                "" => "date",
                k => k,
            };
            for entry in self.run.records(collection(n)).iter().take(1024) {
                if let Some(day) = read_date(field(entry, field_key)) {
                    *marks.entry(day).or_default() += 1;
                }
            }
            ui.horizontal_wrapped(|ui| {
                if ui
                    .small_button("‹")
                    .on_hover_text("Предыдущий месяц")
                    .clicked()
                    && let Some(prev) = dt
                        .checked_sub_months(Months::new(1))
                        .filter(|d| d.year() >= 1)
                {
                    state.1 = prev;
                }
                if n["variant"] == "collapsible" {
                    if ui.selectable_label(state.2, heading(dt)).clicked() {
                        state.2 = false;
                    }
                } else {
                    ui.strong(heading(dt));
                }
                if ui
                    .small_button("›")
                    .on_hover_text("Следующий месяц")
                    .clicked()
                    && let Some(next) = dt
                        .checked_add_months(Months::new(1))
                        .filter(|d| d.year() <= 9999)
                {
                    state.1 = next;
                }
                if ui.small_button("Сегодня").clicked() {
                    result = Some(today);
                }
            });
            let dt = state.1;
            let start = dt.weekday().num_days_from_monday() as usize;
            let days = (28..=31)
                .rev()
                .find(|d| dt.with_day(*d).is_some())
                .unwrap_or(28) as usize;
            let width = ui.available_width().clamp(1., 420.);
            let cell = width / 7.;
            let height = cell.clamp(21., 33.);
            let rows = (start + days).div_ceil(7);
            let (area, _) =
                ui.allocate_exact_size(vec2(width, height * (rows + 1) as f32), Sense::hover());
            for (i, day) in ["Пн", "Вт", "Ср", "Чт", "Пт", "Сб", "Вс"]
                .iter()
                .enumerate()
            {
                ui.painter().text(
                    area.min + vec2(cell * (i as f32 + 0.5), height * 0.5),
                    Align2::CENTER_CENTER,
                    day,
                    bold(11.),
                    quiet(ui),
                );
            }
            for index in 0..days {
                let date = dt + Days::new(index as u64);
                let slot = index + start;
                let rect = Rect::from_min_size(
                    area.min + vec2(cell * (slot % 7) as f32, height * (1 + slot / 7) as f32),
                    vec2(cell, height),
                )
                .shrink(1.);
                let r = ui.interact(rect, key.with(date), Sense::click());
                if date == selected || r.hovered() || date == today {
                    ui.painter().rect_filled(
                        rect,
                        7,
                        if date == selected {
                            accent(ui)
                        } else {
                            tint(ui)
                        },
                    );
                }
                let c = if date == selected {
                    if ui.visuals().dark_mode {
                        Color32::BLACK
                    } else {
                        Color32::WHITE
                    }
                } else if slot % 7 > 4 {
                    accent(ui)
                } else {
                    ui.visuals().text_color()
                };
                ui.painter().text(
                    rect.center(),
                    Align2::CENTER_CENTER,
                    date.day().to_string(),
                    bold(12.),
                    c,
                );
                if r.clicked() {
                    result = Some(date);
                }
                if let Some(count) = marks.get(&date) {
                    ui.painter()
                        .circle_filled(rect.center_bottom() - vec2(0., 3.), 1.8, c);
                    r.on_hover_text(format!("Записей на этот день · {count}"));
                }
            }
        } else if !picker && ui.button(heading(state.1)).clicked() {
            state.2 = true;
        }
        if let Some(day) = result {
            state = (day, month(day), !picker);
        }
        ui.data_mut(|m| m.insert_temp(key, state));
        result.map(|d| Value::from(d.to_string()))
    }
}
