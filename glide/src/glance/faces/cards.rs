//! Layout and presentation adapted from DeskBox 1.6.5 GlanceStyleLayoutCalculator,
//! GlanceWidgetSettingsPolicy and GlanceWidgetContent.Faces.
//! © 2026 Tianyu Zhu, GPL-3.0-only.
use super::*;

impl Display {
    pub(super) fn sync_date(&mut self, changed_year: bool) {
        if changed_year && self.year {
            self.date = true;
        } else if !self.date {
            self.year = false;
        }
    }

    pub(super) fn presentation_menu(&mut self, ui: &mut Ui, seconds: &mut bool) {
        ui.menu_button("Дата и время", |ui| {
            ui.checkbox(&mut self.time, "Время");
            let changed = ui.checkbox(seconds, "Секунды").changed();
            calendar::sync_clock(&mut self.time, seconds, changed);
            if self.time {
                ui.menu_button("Формат времени", |ui| {
                    for (v, t) in [
                        (Clock::System, "Как в Windows"),
                        (Clock::Hour24, "24 часа"),
                        (Clock::Hour12, "12 часов"),
                    ] {
                        ui.selectable_value(&mut self.clock, v, t);
                    }
                });
            }
            ui.separator();
            ui.checkbox(&mut self.weekday, "День недели");
            ui.checkbox(&mut self.date, "Дата");
            let changed = ui.checkbox(&mut self.year, "Год").changed();
            self.sync_date(changed);
        });
        if self.time || self.face == Face::TodayCard {
            ui.menu_button("Оформление цифр", |ui| {
                for (value, label) in [
                    (TimeFont::Semibold, "Полужирный"),
                    (TimeFont::Regular, "Обычный"),
                    (TimeFont::Monospace, "Моноширинный"),
                ] {
                    ui.selectable_value(&mut self.time_font, value, label);
                }
                ui.separator();
                ui.label(if self.face == Face::TodayCard {
                    "Размер числа месяца"
                } else {
                    "Размер часов"
                });
                let mut percent = self.scale() * 100.;
                if ui
                    .add(
                        Slider::new(&mut percent, 75.0..=135.0)
                            .integer()
                            .suffix(" %"),
                    )
                    .changed()
                {
                    self.time_scale = percent / 100.;
                }
                if ui.small_button("Стандартный размер").clicked() {
                    self.time_scale = 1.;
                }
            });
        }
        if matches!(self.face, Face::MonthCalendar | Face::WeekStrip) {
            ui.menu_button("Фон сетки", |ui| {
                ui.selectable_value(
                    &mut self.calendar_material,
                    Material::FollowSystem,
                    "Цвет темы",
                );
                ui.selectable_value(
                    &mut self.calendar_material,
                    Material::FollowImage,
                    "Цвет фотографии",
                );
                if self.calendar_material == Material::FollowImage {
                    ui.separator();
                    ui.label("Прозрачность подложки");
                    let mut percent = self.image_transparency.clamp(0., 1.) * 100.;
                    if ui
                        .add(
                            Slider::new(&mut percent, 0.0..=100.0)
                                .integer()
                                .suffix(" %"),
                        )
                        .changed()
                    {
                        self.image_transparency = percent / 100.;
                    }
                }
            });
        }
    }

    fn scale(&self) -> f32 {
        if self.time_scale.is_finite() && self.time_scale > 0. {
            self.time_scale.clamp(0.75, 1.35)
        } else {
            1.
        }
    }
    pub(super) fn clock_size(&self, face: Face, r: Rect, seconds: bool) -> f32 {
        let (w, h, min, max) = match (face, seconds) {
            (Face::TodayCard, _) => (0.30, 0.36, 44., 112.),
            (Face::PhotoClock, false) => (0.18, 0.28, 38., 78.),
            (Face::PhotoClock, true) => (0.122, 0.28, 24., 62.),
            (Face::Editorial, false) => (0.13, 0.20, 30., 60.),
            (Face::Editorial, true) => (0.092, 0.20, 22., 46.),
            (Face::WeekStrip, false) => (0.12, 0.20, 24., 48.),
            (Face::WeekStrip, true) => (0.088, 0.20, 20., 38.),
            (Face::MonthCalendar, false) => (0.078, 0.095, 22., 28.),
            (Face::MonthCalendar, true) => (0.058, 0.095, 16., 22.),
        };
        let raw = (r.width() * w).min(r.height() * h).clamp(min, max);
        (raw * self.scale() * 2.).round_ties_even() / 2.
    }

    fn font(&self, size: f32) -> FontId {
        match self.time_font {
            TimeFont::Semibold => bold(size),
            TimeFont::Regular => FontId::proportional(size),
            TimeFont::Monospace => FontId::monospace(size),
        }
    }
    pub(super) fn fitted(&self, ui: &Ui, text: &str, size: f32, width: f32) -> FontId {
        let font = self.font(size);
        let measured = measure(ui, text, font.clone());
        if measured <= width - 4. {
            return font;
        }
        self.font((size * (width - 5.) / measured.max(1.)).max(5.))
    }
}

fn measure(ui: &Ui, label: &str, font: FontId) -> f32 {
    ui.painter()
        .layout_no_wrap(label.to_owned(), font, Color32::WHITE)
        .size()
        .x
}

// Split a single line without allowing the two labels to overlap on a small card.
fn right(r: &mut Rect, width: f32) -> Rect {
    let next = Rect::from_min_max(pos2((r.right() - width).max(r.left()), r.top()), r.max);
    r.max.x = (next.left() - 6.).max(r.left());
    next
}

impl Glance {
    pub(super) fn agenda_line(&self, today: NaiveDate) -> Option<String> {
        if self.prefs.tasks
            && let Some(s) = agenda::summary(&self.agenda, today, today)
        {
            return Some(s);
        }
        self.prefs
            .holidays
            .then(|| holiday::countdown(today))
            .flatten()
    }

    pub(super) fn day_info(&self, d: NaiveDate) -> Option<String> {
        let mut parts = Vec::new();
        if let Some(secondary) = self.calendar.label(d) {
            parts.push(secondary);
        }
        if let Some(event) = self.calendar.event(d, self.festivals, self.solar_terms) {
            parts.push(event);
        }
        if self.prefs.holidays
            && let Some(mark) = holiday::mark(d)
        {
            let text = if mark == Mark::Shift {
                "Рабочий день по переносу в Китае".to_owned()
            } else {
                holiday::next(d)
                    .map(|h| h.name.to_owned())
                    .unwrap_or_default()
            };
            if !text.is_empty() && !parts.contains(&text) {
                parts.push(text);
            }
        }
        (!parts.is_empty()).then(|| parts.join(" · "))
    }

    pub(super) fn editorial(&self, ui: &Ui, r: Rect, now: DateTime<Local>, fg: Color32) {
        let d = now.date_naive();
        let agenda = self.agenda_line(d);
        let mut bottom = row(r, r.height(), 0.);
        let time = self.prefs.time.then(|| self.prefs.clock(now, self.seconds));
        if let Some(time) = time {
            let size = self
                .prefs
                .clock_size(Face::Editorial, r, self.seconds)
                .min(r.height() * 0.38);
            let max_w = if agenda.is_some() {
                r.width() * 0.58
            } else {
                r.width()
            };
            let font = self.prefs.fitted(ui, &time, size, max_w);
            let height = (font.size * 1.35).max(22.);
            bottom = row(r, r.height() - height, height);
            let clock = right(&mut bottom, measure(ui, &time, font.clone()) + 5.);
            paint_label(ui, clock, &time, font, fg, false);
        } else if agenda.is_some() {
            bottom = row(r, r.height() - 36., 36.);
        }
        if let Some(s) = agenda {
            let font = FontId::proportional(13.);
            let mut job =
                epaint::text::LayoutJob::simple(s.clone(), font, fg, (bottom.width() - 2.).max(1.));
            job.wrap.max_rows = if bottom.height() >= 34. { 2 } else { 1 };
            let galley = ui.painter().layout_job(job);
            let p = pos2(bottom.left(), bottom.bottom() - galley.size().y - 3.);
            ui.painter()
                .with_clip_rect(ui.clip_rect().intersect(bottom))
                .galley(p, galley, fg);
            ui.interact(
                bottom,
                ui.make_persistent_id("editorial-agenda"),
                Sense::hover(),
            )
            .on_hover_text(s);
        }
        ui.painter().rect_filled(
            Rect::from_min_size(r.min, vec2((r.width() * 0.18).min(62.), 4.)),
            2,
            fg,
        );
        let mut y = 9.;
        let mut day = format!("{} {}", d.day(), MONTH[d.month0() as usize]);
        if self.prefs.year {
            day.push_str(&format!(" {}", d.year()));
        }
        for (text, font) in [
            (self.prefs.date.then_some(day), bold(16.)),
            (
                self.prefs
                    .weekday
                    .then(|| WEEK[d.weekday().num_days_from_monday() as usize].to_owned()),
                FontId::proportional(13.),
            ),
            (self.day_info(d), FontId::proportional(12.5)),
        ] {
            let Some(text) = text else { continue };
            let height = font.size + 6.;
            if r.top() + y + height - 2. > bottom.top() {
                break;
            }
            paint_label(ui, row(r, y, height), &text, font, fg, true);
            y += height;
        }
    }

    pub(super) fn today_face(&self, ui: &Ui, r: Rect, now: DateTime<Local>, fg: Color32) {
        let d = now.date_naive();
        let capacity = if self.prefs.tasks {
            calendar::agenda_capacity(r.width(), r.height())
        } else {
            0
        };
        let tasks = if capacity > 0 {
            &self.agenda[..self.agenda.partition_point(|i| i.date <= d)]
        } else {
            &[]
        };
        let more = tasks.len().saturating_sub(capacity);
        let note = if more > 0 {
            Some(format!("Ещё {more}"))
        } else if capacity > 0 && tasks.is_empty() && self.prefs.holidays {
            holiday::countdown(d)
        } else {
            None
        };
        let rows = tasks.len().min(capacity) + usize::from(note.is_some());
        let agenda_top = r.height() - rows as f32 * 22.;
        let mut header = row(r, 0., 22.);
        let mark = self.prefs.holidays.then(|| holiday::mark(d)).flatten();
        if let Some(mark) = mark {
            let (word, color) = if mark == Mark::Shift {
                ("Рабочий", Color32::from_rgb(160, 77, 32))
            } else {
                ("Выходной", Color32::from_rgb(30, 119, 78))
            };
            let font = bold(11.);
            let label = if r.width() >= 265. {
                word
            } else if mark == Mark::Shift {
                "Р"
            } else {
                "В"
            };
            let badge = right(&mut header, measure(ui, label, font.clone()) + 12.);
            ui.painter()
                .rect_filled(badge.shrink2(vec2(0., 2.)), 4, color);
            paint_label(ui, badge, label, font, Color32::WHITE, false);
        }
        if self.prefs.time {
            let clock = self.prefs.clock(now, self.seconds);
            let font = self.prefs.fitted(ui, &clock, 13., header.width());
            let time = right(&mut header, measure(ui, &clock, font.clone()) + 5.);
            paint_label(ui, time, &clock, font, fg, false);
        }
        let mut heading = Vec::new();
        if self.prefs.date {
            let month = TITLES[d.month0() as usize];
            heading.push(if self.prefs.year {
                format!("{month} {}", d.year())
            } else {
                month.to_owned()
            });
        }
        if self.prefs.weekday {
            let i = d.weekday().num_days_from_monday() as usize;
            heading.push(
                if header.width() >= 170. {
                    WEEK[i]
                } else {
                    SHORT[i]
                }
                .to_owned(),
            );
        }
        let y = if heading.is_empty() && !self.prefs.time && mark.is_none() {
            0.
        } else {
            22.
        };
        if !heading.is_empty() {
            paint_label(ui, header, &heading.join(" · "), bold(13.), fg, true);
        }
        let info = self.day_info(d);
        let available = agenda_top - y - if info.is_some() { 22. } else { 0. };
        let size = self
            .prefs
            .clock_size(Face::TodayCard, r, false)
            .min((available / 1.22).max(10.));
        let number = d.day().to_string();
        let font = self.prefs.fitted(ui, &number, size, r.width());
        let h = font.size * 1.22;
        paint_label(ui, row(r, y, h), &number, font, fg, true);
        if let Some(s) = info {
            paint_label(
                ui,
                row(r, y + h, 22.),
                &s,
                FontId::proportional(13.),
                fg,
                true,
            );
        }
        for (i, item) in tasks.iter().take(capacity).enumerate() {
            let line = row(r, agenda_top + i as f32 * 22., 22.);
            self.task_row(ui, line, item, d, fg);
        }
        if let Some(s) = note {
            paint_label(
                ui,
                row(r, r.height() - 22., 22.),
                &s,
                FontId::proportional(12.5),
                fg,
                true,
            );
        }
    }

    fn task_row(&self, ui: &Ui, line: Rect, item: &AgendaItem, today: NaiveDate, fg: Color32) {
        ui.painter()
            .circle_filled(line.left_center() + vec2(4., 0.), 3., item.color(ui));
        let mut title = line;
        title.min.x += 13.;
        let overdue = item.date < today;
        let clock = self.prefs.agenda_time(item, today);
        if let Some(clock) = clock {
            let font = FontId::proportional(12.);
            let time = right(&mut title, measure(ui, &clock, font.clone()) + 5.);
            let color = if overdue {
                ui.visuals().warn_fg_color
            } else {
                fg.gamma_multiply(0.84)
            };
            paint_label(ui, time, &clock, font, color, true);
        }
        let font = if item.important {
            bold(13.)
        } else {
            FontId::proportional(13.)
        };
        paint_label(ui, title, &item.text, font, fg, true);
        ui.interact(
            line,
            ui.make_persistent_id(("today-task", line.top().to_bits())),
            Sense::hover(),
        )
        .on_hover_text(format!(
            "{} · {}\n{}",
            item.source,
            item.date.format("%d.%m.%Y"),
            item.text
        ));
    }
}
