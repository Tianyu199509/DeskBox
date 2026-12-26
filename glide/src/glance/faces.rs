//! The five independent Glance faces. Calendar navigation, highlights and
//! the projection of outstanding tasks are shared by week and month views.
use super::*;
use chrono::{DateTime, Days};
use holiday::Mark;
#[derive(Default, Serialize, Deserialize, Copy, Clone, Eq, PartialEq, Debug)]
enum Face {
    #[default]
    PhotoClock,
    Editorial,
    TodayCard,
    WeekStrip,
    MonthCalendar,
}
impl Face {
    fn name(self) -> &'static str {
        match self {
            Self::PhotoClock => "Фоточасы",
            Self::Editorial => "Журнал",
            Self::TodayCard => "Сегодня",
            Self::WeekStrip => "Неделя",
            Self::MonthCalendar => "Месяц",
        }
    }
}
#[derive(Serialize, Deserialize, Copy, Clone, Eq, PartialEq)]
enum Clock {
    System,
    Hour12,
    Hour24,
}
#[derive(Serialize, Deserialize)]
#[serde(default)]
pub(super) struct Display {
    face: Face,
    clock: Clock,
    left: bool,
    time: bool,
    date: bool,
    year: bool,
    weekday: bool,
    week_sunday: bool,
    holidays: bool,
    tasks: bool,
}
impl Default for Display {
    fn default() -> Self {
        Self {
            face: Face::PhotoClock,
            clock: Clock::System,
            left: false,
            time: true,
            date: true,
            year: false,
            weekday: true,
            week_sunday: false,
            holidays: false,
            tasks: true,
        }
    }
}
const MONTH: [&str; 12] = [
    "января",
    "февраля",
    "марта",
    "апреля",
    "мая",
    "июня",
    "июля",
    "августа",
    "сентября",
    "октября",
    "ноября",
    "декабря",
];
const TITLES: [&str; 12] = [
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
const WEEK: [&str; 7] = [
    "Понедельник",
    "Вторник",
    "Среда",
    "Четверг",
    "Пятница",
    "Суббота",
    "Воскресенье",
];
const SHORT: [&str; 7] = ["Пн", "Вт", "Ср", "Чт", "Пт", "Сб", "Вс"];
fn system12() -> bool {
    use std::sync::OnceLock;
    static TWELVE: OnceLock<bool> = OnceLock::new();
    *TWELVE.get_or_init(|| {
        windows::Globalization::Calendar::new()
            .and_then(|c| c.GetClock())
            .is_ok_and(|id| id == "12HourClock")
    })
}
impl Display {
    fn clock(&self, now: DateTime<Local>, seconds: bool) -> String {
        let half = match self.clock {
            Clock::System => system12(),
            Clock::Hour12 => true,
            Clock::Hour24 => false,
        };
        let f = match (half, seconds) {
            (false, false) => "%H:%M",
            (false, true) => "%H:%M:%S",
            (true, false) => "%-I:%M %p",
            (true, true) => "%-I:%M:%S %p",
        };
        now.format(f).to_string()
    }
    fn date(&self, d: NaiveDate) -> String {
        let mut a = vec![];
        if self.weekday {
            a.push(WEEK[d.weekday().num_days_from_monday() as usize].to_owned());
        }
        if self.date {
            let mut day = format!("{} {}", d.day(), MONTH[d.month0() as usize]);
            if self.year {
                day.push_str(&format!(" {}", d.year()));
            }
            a.push(day);
        } else if self.year {
            a.push(d.year().to_string());
        }
        a.join(", ")
    }
}
fn paint_label(ui: &Ui, r: Rect, label: &str, font: FontId, fg: Color32, left: bool) {
    if r.width() < 4. || r.height() < 6. {
        return;
    }
    let (p, align) = if left {
        (r.left_center(), Align2::LEFT_CENTER)
    } else {
        (r.center(), Align2::CENTER_CENTER)
    };
    ui.painter()
        .with_clip_rect(r.intersect(ui.clip_rect()))
        .text(
            p,
            align,
            ellipsis(ui, label, font.clone(), r.width() - 3.),
            font,
            fg,
        );
}
fn row(r: Rect, y: f32, h: f32) -> Rect {
    Rect::from_min_size(pos2(r.left(), r.top() + y), vec2(r.width(), h))
}
fn interactive(
    ui: &Ui,
    r: Rect,
    id: impl std::hash::Hash + std::fmt::Debug,
    txt: &str,
    fg: Color32,
    sz: f32,
) -> Response {
    let response = ui.interact(r, ui.make_persistent_id(id), Sense::click());
    if response.hovered() {
        ui.painter()
            .rect_filled(r.shrink(1.), 7, fg.gamma_multiply(0.12));
    }
    paint_label(ui, r, txt, bold(sz), fg, false);
    response.on_hover_cursor(CursorIcon::PointingHand)
}
impl Glance {
    pub(crate) fn fixture(&mut self, name: &str) {
        if !crate::testing() {
            return;
        }
        self.prefs.face = match name {
            "glance-week" => Face::WeekStrip,
            "glance-month" => Face::MonthCalendar,
            "glance-today" => Face::TodayCard,
            "glance-editorial" => Face::Editorial,
            _ => Face::PhotoClock,
        };
    }
    pub fn ui(&mut self, ui: &mut Ui) {
        let now = Local::now();
        let today = now.date_naive();
        calendar::sync_clock(&mut self.prefs.time, &mut self.seconds, false);
        if self.lunar && self.calendar == CalendarMode::Gregorian {
            self.calendar = CalendarMode::Chinese;
        }
        let selected = self.browse.day(today);
        let height = (ui.available_height()
            - if ui.available_width() < 330. {
                65.
            } else {
                40.
            })
        .clamp(124., 650.);
        let (r, _) =
            ui.allocate_exact_size(vec2(ui.available_width().max(1.), height), Sense::hover());
        let fg = self.album.paint(ui, r, &self.photos);
        if r.width() > 52. {
            let inner = r.shrink2(vec2((r.width() * 0.04).clamp(5., 25.), 10.));
            match self.prefs.face {
                Face::PhotoClock | Face::Editorial => self.clock_face(ui, inner, now, fg),
                Face::TodayCard => self.today_face(ui, inner, now, fg),
                Face::WeekStrip | Face::MonthCalendar => {
                    self.calendar_face(ui, inner, now, selected, fg)
                }
            }
        }
        ui.horizontal_wrapped(|ui| {
            ui.menu_button(self.prefs.face.name(), |ui| {
                for view in [
                    Face::PhotoClock,
                    Face::Editorial,
                    Face::TodayCard,
                    Face::WeekStrip,
                    Face::MonthCalendar,
                ] {
                    ui.selectable_value(&mut self.prefs.face, view, view.name());
                }
                ui.separator();
                if self.prefs.face == Face::PhotoClock {
                    ui.checkbox(&mut self.prefs.left, "Внизу слева");
                }
                ui.checkbox(&mut self.prefs.time, "Время");
                let seconds_changed = ui.checkbox(&mut self.seconds, "Секунды").changed();
                calendar::sync_clock(&mut self.prefs.time, &mut self.seconds, seconds_changed);
                if self.prefs.time {
                    ui.menu_button("Формат времени", |ui| {
                        for (v, t) in [
                            (Clock::System, "Как в Windows"),
                            (Clock::Hour24, "24 часа"),
                            (Clock::Hour12, "12 часов"),
                        ] {
                            ui.selectable_value(&mut self.prefs.clock, v, t);
                        }
                    });
                }
                ui.checkbox(&mut self.prefs.weekday, "День недели");
                ui.checkbox(&mut self.prefs.date, "Дата");
                ui.checkbox(&mut self.prefs.year, "Год");
                if matches!(self.prefs.face, Face::MonthCalendar | Face::WeekStrip) {
                    ui.checkbox(&mut self.prefs.week_sunday, "Неделя с воскресенья");
                }
                if !matches!(self.prefs.face, Face::PhotoClock | Face::Editorial) {
                    ui.checkbox(&mut self.prefs.tasks, "Повестка из списков задач");
                }
                ui.checkbox(&mut self.prefs.holidays, "Выходные и переносы в Китае")
                    .on_hover_text(
                        "За 2025–2027 годы показан график выходных, далее прогноз без переносов.",
                    );
            });
            self.calendar
                .picker(ui, &mut self.festivals, &mut self.solar_terms);
            self.lunar = self.calendar == CalendarMode::Chinese;
            self.album.menu(ui, &mut self.photos);
            self.album.controls(ui, &self.photos);
        });
        ui.ctx().request_repaint_after(Duration::from_secs(1));
    }
    fn footer(&self, day: NaiveDate) -> String {
        self.calendar
            .label(day)
            .unwrap_or_else(|| format!("Неделя {}  ·  {} год", day.iso_week().week(), day.year()))
    }
    fn event_caption(&self, d: NaiveDate) -> Option<String> {
        calendar::caption(
            self.calendar,
            d,
            self.festivals,
            self.solar_terms,
            self.prefs.holidays,
        )
    }

    fn clock_face(&self, ui: &Ui, r: Rect, now: DateTime<Local>, fg: Color32) {
        let d = now.date_naive();
        let editorial = self.prefs.face == Face::Editorial;
        let left = editorial || self.prefs.left;
        let greeting = match now.hour() {
            5..=11 => "Доброе утро",
            12..=17 => "Добрый день",
            18..=22 => "Добрый вечер",
            _ => "Доброй ночи",
        };
        let date = self.prefs.date(d);
        let mut rows = Vec::new();
        if !editorial {
            rows.push((greeting.to_string(), 19.));
        }
        if editorial && !date.is_empty() {
            rows.push((date.to_uppercase(), 19.));
        }
        if self.prefs.time {
            let clock = self.prefs.clock(now, self.seconds);
            let size = if clock.len() > 9 {
                40.
            } else if clock.len() > 5 {
                52.
            } else {
                68.
            };
            rows.push((clock, size));
        }
        if !editorial && !date.is_empty() {
            rows.push((date, 20.));
        }
        if self.prefs.date || self.prefs.year || self.calendar != CalendarMode::Gregorian {
            rows.push((self.footer(d), 15.));
        }
        if let Some(s) = self.event_caption(d) {
            rows.push((s, 14.));
        }
        let total: f32 = rows.iter().map(|(_, s)| s * 1.42 + 6.).sum();
        let scale = (r.height() / total).min(r.width() / 295.).clamp(0.25, 1.65);
        let mut y = (r.height() - total * scale).max(0.) * if left { 0.95 } else { 0.5 };
        if editorial {
            ui.painter().rect_filled(
                Rect::from_min_size(r.min, vec2((r.width() * 0.18).min(62.), 4.)),
                2,
                fg,
            );
        }
        for (label, size) in rows {
            let h = (size * 1.42 + 6.) * scale;
            let font = if size >= 18. {
                bold(size * scale)
            } else {
                FontId::proportional(size * scale)
            };
            paint_label(ui, row(r, y, h), &label, font, fg, left);
            y += h;
        }
    }
    fn today_face(&self, ui: &Ui, r: Rect, now: DateTime<Local>, fg: Color32) {
        let d = now.date_naive();
        let mut y = 0.;
        if self.prefs.time {
            let size = (r.height() * 0.14).min(r.width() / 7.5).clamp(14., 48.);
            paint_label(
                ui,
                row(r, 0., size * 1.4),
                &self.prefs.clock(now, self.seconds),
                bold(size),
                fg,
                true,
            );
            y += size * 1.4;
        }
        for (label, s) in [
            (self.prefs.date(d), 18.),
            (self.footer(d), 13.),
            (self.event_caption(d).unwrap_or_default(), 13.),
        ] {
            if !label.is_empty() && y + s + 7. < r.height() {
                paint_label(ui, row(r, y, s + 7.), &label, bold(s), fg, true);
                y += s + 7.;
            }
        }
        if self.prefs.tasks {
            let capacity = calendar::agenda_capacity(r.width(), r.height());
            let available = (r.height() - y).min((capacity + 1) as f32 * 22.);
            self.agenda_ui(ui, row(r, y, available), d, d, fg);
        }
    }
    fn agenda_ui(&self, ui: &Ui, r: Rect, selected: NaiveDate, today: NaiveDate, fg: Color32) {
        if r.height() < 22. {
            return;
        }
        let items = agenda::on(&self.agenda, selected);
        let overdue = if selected == today {
            self.agenda.partition_point(|i| i.date < today)
        } else {
            0
        };
        let n = items.len();
        let noun = match (n % 100, n % 10) {
            (11..=14, _) => "задач",
            (_, 1) => "задача",
            (_, 2..=4) => "задачи",
            _ => "задач",
        };
        let caption = if r.height() < 44.
            && let Some(s) = agenda::summary(&self.agenda, selected, today)
        {
            s
        } else if overdue > 0 {
            format!("{n} {noun}  ·  просрочено {overdue}")
        } else if n == 0 {
            format!("{}  ·  свободно", selected.format("%d.%m"))
        } else {
            format!("{}  ·  {n} {noun}", selected.format("%d.%m"))
        };
        let title = row(r, 0., 22.);
        ui.painter().hline(
            title.x_range(),
            title.top(),
            Stroke::new(1., fg.gamma_multiply(0.23)),
        );
        paint_label(ui, title, &caption, bold(13.), fg, true);
        let detail = |item: &AgendaItem| {
            let t = if item.date < selected {
                format!("Просрочено · {}", item.date.format("%d.%m"))
            } else {
                item.time
                    .map(|t| t.format("%H:%M").to_string())
                    .unwrap_or_else(|| "Весь день".into())
            };
            format!(
                "{t}    {}{}",
                if item.important { "●  " } else { "" },
                item.text
            )
        };
        if !items.is_empty() || overdue > 0 {
            ui.interact(
                title,
                ui.make_persistent_id("agenda-summary"),
                Sense::hover(),
            )
            .on_hover_ui(|ui| {
                ui.set_max_width(380.);
                for task in self.agenda[..overdue].iter().chain(items).take(16) {
                    ui.label(format!("{}   ·   {}", detail(task), task.source));
                }
            });
        }
        let max = ((r.height() - 22.) / 22.) as usize;
        let before = &self.agenda[..overdue];
        for (i, item) in before.iter().chain(items).take(max).enumerate() {
            let line = row(r, (i + 1) as f32 * 22., 22.);
            ui.painter()
                .circle_filled(line.left_center() + vec2(4., 0.), 3., item.color(ui));
            let mut text = line;
            text.min.x += 13.;
            paint_label(
                ui,
                text,
                &detail(item),
                if item.important {
                    bold(14.)
                } else {
                    FontId::proportional(14.)
                },
                fg,
                true,
            );
            ui.interact(line, ui.make_persistent_id(("agenda", i)), Sense::hover())
                .on_hover_text(format!(
                    "{}   ·   {}\n{}",
                    item.source,
                    item.date.format("%d.%m.%Y"),
                    item.text
                ));
        }
    }

    // DeskBox 1.6.5 GlanceWidgetContent.Faces.ShowDayDetail and
    // CreateAgendaRow (© 2026 Tianyu Zhu, GPL-3.0-only). Re-evaluate the
    // day on every paint rather than storing task text in popup state.
    fn day_card(
        ui: &mut Ui,
        day: NaiveDate,
        today: NaiveDate,
        tasks: &[AgendaItem],
        prefs: &Display,
        secondary: Option<String>,
        caption: Option<String>,
    ) {
        let viewport = ui.ctx().content_rect();
        ui.set_width((viewport.width() - 38.).clamp(52., 280.));
        let month = MONTH[day.month0() as usize];
        let weekday = WEEK[day.weekday().num_days_from_monday() as usize];
        ui.horizontal(|ui| {
            if ui.small_button("×").on_hover_text("Закрыть").clicked() {
                ui.close();
            }
            ui.add(
                Label::new(
                    RichText::new(format!("{} {month}, {}", day.day(), weekday.to_lowercase()))
                        .strong(),
                )
                .wrap(),
            );
        });
        let limit = (viewport.height() - 72.).clamp(36., 320.);
        ScrollArea::vertical()
            .id_salt(("glance-day-details", day))
            .max_height(limit)
            .show(ui, |ui| {
                if let Some(text) = secondary {
                    ui.weak(text);
                }
                if let Some(text) = caption {
                    ui.weak(text);
                }
                if !prefs.tasks {
                    return;
                }
                if tasks.is_empty() {
                    ui.weak("Нет открытых задач");
                    return;
                }
                for task in tasks.iter().take(8) {
                    let tone = task.color(ui);
                    ui.horizontal_top(|ui| {
                        let (spot, _) = ui.allocate_exact_size(vec2(8., 16.), Sense::hover());
                        ui.painter().circle_filled(spot.center(), 3., tone);
                        ui.vertical(|ui| {
                            let label = RichText::new(&task.text);
                            ui.add(
                                Label::new(if task.important {
                                    label.strong()
                                } else {
                                    label
                                })
                                .wrap(),
                            );
                            let when = if task.date < today {
                                "Просрочено".to_string()
                            } else if let Some(t) = task.time {
                                let half = match prefs.clock {
                                    Clock::Hour24 => false,
                                    Clock::Hour12 => true,
                                    Clock::System => system12(),
                                };
                                t.format(if half { "%-I:%M %p" } else { "%H:%M" })
                                    .to_string()
                            } else {
                                "Весь день".to_string()
                            };
                            ui.add(
                                Label::new(
                                    RichText::new(format!("{when}  ·  {}", task.source))
                                        .small()
                                        .weak(),
                                )
                                .wrap(),
                            );
                        });
                    });
                }
                if tasks.len() > 8 {
                    ui.weak(format!("Ещё {}", tasks.len() - 8));
                }
            });
    }

    fn calendar_clock(&self, ui: &Ui, r: Rect, now: DateTime<Local>, fg: Color32) {
        let today = now.date_naive();
        let clock = self.prefs.clock(now, self.seconds);
        let date = self.prefs.date(today);
        let show_date = !date.is_empty() && r.width() >= 230.;
        let width = if show_date {
            r.width() * 0.53
        } else {
            r.width()
        };
        let size = (r.height() * 0.62)
            .min(width / (0.66 * clock.len() as f32))
            .clamp(10., 44.);
        let time_box = Rect::from_min_size(r.min, vec2(width, r.height()));
        paint_label(
            ui,
            time_box,
            &clock,
            bold(size),
            fg,
            !show_date && self.prefs.left,
        );
        if show_date {
            let info = Rect::from_min_max(pos2(time_box.right(), r.top()), r.max);
            let label = if r.height() < 50. && self.prefs.date {
                let weekday = SHORT[today.weekday().num_days_from_monday() as usize];
                if self.prefs.weekday {
                    format!("{weekday}, {}", today.day())
                } else {
                    today.day().to_string()
                }
            } else {
                date
            };
            paint_label(ui, info, &label, bold(14.), fg, false);
        }
    }

    fn calendar_face(
        &mut self,
        ui: &Ui,
        r: Rect,
        now: DateTime<Local>,
        day: NaiveDate,
        fg: Color32,
    ) {
        let today = now.date_naive();
        let monthly =
            self.prefs.face == Face::MonthCalendar && calendar::month_fits(r.width(), r.height());
        let (start, rows) = agenda::grid(day, monthly, self.prefs.week_sunday);
        let layout = calendar::Layout::new(
            r.width(),
            r.height(),
            rows,
            self.prefs.time,
            self.prefs.tasks,
        );
        if layout.clock > 0. {
            self.calendar_clock(ui, row(r, 0., layout.clock), now, fg);
        }
        let title = format!("{} {}", TITLES[day.month0() as usize], day.year());
        let head = row(r, layout.clock, layout.head);
        let arrow = head.height().min(r.width() * 0.17);
        for forward in [false, true] {
            let x = if forward {
                head.right() - arrow
            } else {
                head.left()
            };
            let rect = Rect::from_min_size(pos2(x, head.top()), vec2(arrow, head.height()));
            let glyph = if forward { "›" } else { "‹" };
            if agenda::Browser::target(day, monthly, forward).is_none() {
                paint_label(ui, rect, glyph, bold(18.), fg.gamma_multiply(0.3), false);
                continue;
            }
            if interactive(ui, rect, ("page", forward), glyph, fg, 18.)
                .on_hover_text(match (monthly, forward) {
                    (true, false) => "Предыдущий месяц",
                    (true, true) => "Следующий месяц",
                    (false, false) => "Предыдущая неделя",
                    (false, true) => "Следующая неделя",
                })
                .clicked()
            {
                self.browse.change(day, monthly, forward);
            }
        }
        if interactive(
            ui,
            head.shrink2(vec2(arrow, 0.)),
            "go-today",
            &title,
            fg,
            (r.width() / 12.).clamp(10., 17.),
        )
        .on_hover_text(if monthly {
            "Вернуться к сегодняшней дате. Колесо мыши листает месяцы."
        } else if self.prefs.face == Face::MonthCalendar {
            "Для месяца нужно больше места. Нажмите, чтобы вернуться к сегодняшней дате."
        } else {
            "Вернуться к сегодняшней дате"
        })
        .clicked()
        {
            self.browse.choose(today);
        }
        let top = layout.clock + layout.head;
        let dow = layout.weekdays;
        let y = top + dow;
        let h = layout.cell;
        let w = r.width() / 7.;
        if h < 7. || w < 7. {
            return;
        }
        let grid = row(r, layout.clock, layout.head + dow + rows as f32 * h);
        if monthly && ui.rect_contains_pointer(grid) {
            ui.input_mut(|input| {
                let wheel = input.raw.events.iter().find_map(|event| match event {
                    Event::MouseWheel {
                        delta, modifiers, ..
                    } if delta.y != 0. && modifiers.is_none() => Some(delta.y),
                    _ => None,
                });
                if let Some(delta) = wheel {
                    self.browse.wheel(day, delta, input.time);
                    input.smooth_scroll_delta.y = 0.;
                }
            });
        }
        for i in 0..7 {
            let weekday = (i + if self.prefs.week_sunday { 6 } else { 0 }) % 7;
            let rect =
                Rect::from_min_size(pos2(r.left() + i as f32 * w, r.top() + top), vec2(w, dow));
            paint_label(
                ui,
                rect,
                SHORT[weekday],
                bold((w * 0.5).min(dow * 0.7).clamp(6., 13.)),
                fg.gamma_multiply(0.77),
                false,
            );
        }
        let details = layout.details.then(|| {
            self.details.days(
                start,
                rows * 7,
                self.calendar,
                self.festivals,
                self.solar_terms,
            )
        });
        for i in 0..rows * 7 {
            let d = start + Days::new(i as u64);
            let cell = Rect::from_min_size(
                pos2(
                    r.left() + (i % 7) as f32 * w,
                    r.top() + y + (i / 7) as f32 * h,
                ),
                vec2(w, h),
            )
            .shrink(0.5);
            let id = ui.make_persistent_id(("glance-day", d));
            let response = if agenda::Browser::supported(d) {
                ui.interact(cell, id, Sense::click())
                    .on_hover_cursor(CursorIcon::PointingHand)
            } else {
                ui.interact(cell, id, Sense::hover())
            };
            if response.clicked() {
                self.browse.choose(d);
            }
            let mark = self.prefs.holidays.then(|| holiday::mark(d)).flatten();
            let tasks = if self.prefs.tasks {
                agenda::on(&self.agenda, d)
            } else {
                &[]
            };
            let detail = details.map(|days| &days[i]);
            let (primary, secondary) = calendar::opacity(
                !monthly || d.month() == day.month(),
                detail.is_some_and(|v| v.festival),
            );
            let color = if d == today {
                ui.painter().rect_filled(cell, 7, accent(ui));
                on_accent(ui)
            } else {
                if d == day || response.hovered() {
                    ui.painter().rect_filled(cell, 7, fg.gamma_multiply(0.15));
                }
                fg.gamma_multiply(primary)
            };
            if d == day && day != today {
                ui.painter().rect_stroke(
                    cell,
                    7,
                    Stroke::new(1., fg.gamma_multiply(0.72)),
                    StrokeKind::Inside,
                );
            }
            let foot = detail.and_then(|v| v.text.as_deref());
            let foot_height = if foot.is_some() {
                (h * 0.42).min(14.)
            } else {
                0.
            };
            let height = h
                - foot_height
                - if !tasks.is_empty() && h >= 24. {
                    4.
                } else {
                    0.
                };
            paint_label(
                ui,
                row(cell, 0., height - 1.),
                &d.day().to_string(),
                bold((height * 0.61).min(w * 0.45).clamp(6., 17.)),
                color,
                false,
            );
            if let Some(f) = foot {
                paint_label(
                    ui,
                    row(cell, height - 1., foot_height),
                    f,
                    FontId::proportional((foot_height * 0.77).min(10.)),
                    if d == today {
                        color
                    } else {
                        fg.gamma_multiply(secondary)
                    },
                    false,
                );
            }
            if let Some(m) = mark
                && w >= 23.
                && h >= 20.
            {
                let s = if m == Mark::Off { "В" } else { "Р" };
                ui.painter().text(
                    cell.right_top() - vec2(1., 0.),
                    Align2::RIGHT_TOP,
                    s,
                    bold(8.),
                    color,
                );
            }
            if !tasks.is_empty() {
                ui.painter()
                    .circle_filled(cell.center_bottom() - vec2(0., 2.), 1.8, color);
            }
            if agenda::Browser::supported(d)
                && Popup::menu(&response)
                    .show(|ui| {
                        Self::day_card(
                            ui,
                            d,
                            today,
                            tasks,
                            &self.prefs,
                            self.calendar.label(d),
                            calendar::caption(
                                self.calendar,
                                d,
                                self.festivals,
                                self.solar_terms,
                                self.prefs.holidays,
                            ),
                        )
                    })
                    .is_some()
            {
                continue;
            }
            response.on_hover_ui(|ui| {
                ui.set_max_width(340.);
                ui.strong(d.format("%d.%m.%Y").to_string());
                if let Some(t) = self.calendar.label(d) {
                    ui.label(t);
                }
                if let Some(t) = self.calendar.event(d, self.festivals, self.solar_terms) {
                    ui.label(t);
                }
                if let Some(mark) = mark {
                    if mark == Mark::Shift {
                        ui.label("Рабочий день по переносу в Китае");
                    } else if let Some(s) = holiday::countdown(d) {
                        ui.label(s);
                    }
                }
                for t in tasks.iter().take(10) {
                    let when = if d < today {
                        "Просрочено".to_owned()
                    } else {
                        t.time
                            .map(|v| v.format("%H:%M").to_string())
                            .unwrap_or_else(|| "Весь день".to_owned())
                    };
                    ui.label(format!("{when}  ·  {}  ·  {}", t.source, t.text));
                }
                if tasks.len() > 10 {
                    ui.weak(format!("Ещё {}", tasks.len() - 10));
                }
            });
        }
        let mut y = y + rows as f32 * h;
        if r.height() - y >= if self.prefs.tasks { 68. } else { 22. }
            && let Some(s) = self.event_caption(day).or_else(|| self.calendar.label(day))
        {
            paint_label(ui, row(r, y, 22.), &s, FontId::proportional(13.), fg, true);
            y += 22.;
        }
        if self.prefs.tasks && (monthly || r.height() >= 190.) {
            self.agenda_ui(ui, row(r, y, r.height() - y), day, today, fg);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn migrate_old_photos_and_keep_agenda_ephemeral() {
        let mut g: Glance = serde_json::from_value(
            serde_json::json!({"photos":["a.jpg"],"lunar":true,"seconds":true}),
        )
        .unwrap();
        g.agenda = sorted(vec![AgendaItem {
            date: Local::now().date_naive(),
            time: None,
            important: true,
            marker: 0,
            text: "Личное".into(),
            source: "Список".into(),
        }]);
        assert_eq!(g.prefs.face, Face::PhotoClock);
        g.prefs.face = Face::MonthCalendar;
        let json = serde_json::to_string(&g).unwrap();
        assert!(!json.contains("Личное"));
        let next: Glance = serde_json::from_str(&json).unwrap();
        assert_eq!(next.photos, [PathBuf::from("a.jpg")]);
        assert_eq!(next.prefs.face, Face::MonthCalendar);
        assert!(next.seconds && next.agenda.is_empty() && next.lunar);
    }
    #[test]
    fn twelve_and_twenty_four_hour_clocks() {
        let mut p = Display {
            clock: Clock::Hour12,
            ..Default::default()
        };
        let d = Local::now()
            .with_hour(17)
            .unwrap()
            .with_minute(1)
            .unwrap()
            .with_second(2)
            .unwrap();
        assert_eq!(p.clock(d, true), "5:01:02 PM");
        p.clock = Clock::Hour24;
        assert_eq!(p.clock(d, false), "17:01");
    }
    #[test]
    fn compact_day_click_keeps_only_unfinished_tasks_and_their_marker_without_hover() {
        let ctx = Context::default();
        let mut defs = FontDefinitions::default();
        let fonts = defs.families[&FontFamily::Proportional].clone();
        defs.families.insert(FontFamily::Name("semi".into()), fonts);
        ctx.set_fonts(defs);
        let mut g = Glance::default();
        g.prefs.face = Face::WeekStrip;
        g.prefs.clock = Clock::Hour24;
        g.prefs.tasks = true;
        let selected: NaiveDate = "2030-03-13".parse().unwrap();
        let now = Local::now();
        g.browse.choose(selected - Days::new(1));
        let mut data = serde_json::json!({"tasks":[
            {"date":"2030-03-13","text":"Готово","marker":1},
            {"date":"2030-03-13","text":"Проверить","marker":4,"time":"14:15"}
        ],"notes":[]});
        let project = |v: &serde_json::Value| {
            let mut items = Vec::new();
            crate::extras::Extras::new(v).agenda(&mut items, "Планы");
            sorted(items)
        };
        assert_eq!(project(&data).len(), 2);
        data["tasks"][0]["done"] = true.into();
        g.agenda = project(&data);
        assert_eq!(g.agenda.len(), 1);
        let rect = Rect::from_min_size(Pos2::ZERO, vec2(224., 144.));
        let mut time = 1.;
        let mut draw = |events: Vec<Event>, g: &mut Glance| {
            time += 0.3;
            let mut output = ctx.run_ui(
                RawInput {
                    events,
                    focused: true,
                    time: Some(time),
                    screen_rect: Some(rect),
                    ..Default::default()
                },
                |ui| {
                    let day = g.browse.day(now.date_naive());
                    g.calendar_face(ui, rect, now, day, Color32::WHITE);
                },
            );
            output.textures_delta.clear();
            output.shapes
        };
        let cells = draw(vec![], &mut g);
        let pos = cells
            .iter()
            .find_map(|c| match &c.shape {
                epaint::Shape::Text(t) if t.galley.text() == "13" => {
                    Some(t.visual_bounding_rect().center())
                }
                _ => None,
            })
            .expect("Ячейка выбранного дня");
        for pressed in [true, false] {
            draw(
                vec![
                    Event::PointerMoved(pos),
                    Event::PointerButton {
                        pos,
                        button: PointerButton::Primary,
                        pressed,
                        modifiers: Modifiers::NONE,
                    },
                ],
                &mut g,
            );
        }
        draw(vec![Event::PointerGone], &mut g);
        let open = draw(vec![], &mut g);
        assert_eq!(g.browse.day(now.date_naive()), selected);
        let text = open
            .iter()
            .filter_map(|c| match &c.shape {
                epaint::Shape::Text(t) => Some(t.galley.text()),
                _ => None,
            })
            .collect::<Vec<_>>()
            .join(" ");
        assert!(
            text.contains("Проверить") && !text.contains("Готово"),
            "{text}"
        );
        assert!(open.iter().any(|c|matches!(&c.shape,epaint::Shape::Circle(s) if s.radius>=3. && s.fill==Color32::from_rgb(76,175,109))));
        assert!(!open.iter().any(
            |c| matches!(&c.shape,epaint::Shape::Circle(s) if s.fill==Color32::from_rgb(227,77,77))
        ));
    }
}
