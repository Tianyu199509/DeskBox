//! Event and period sources compatible with DeskBox's Countdown v3.
//! The displayed dates are calendar days, never a quotient of elapsed seconds.
use super::{
    Result,
    graph::field,
    runtime::{Runtime, number, text, truth},
};
use crate::glance::holiday;

use chrono::{
    Datelike, Days, Local, Months, NaiveDate as Day, NaiveDateTime, Timelike, Weekday::*,
};
use eframe::egui::{self, Ui};
use serde_json::{Map, Value, json};
use std::sync::Arc;

const LADDER: [i64; 14] = [
    100, 200, 300, 365, 500, 1000, 1500, 2000, 2500, 3000, 4000, 5000, 7500, 10000,
];
fn percent(x: f64) -> f64 {
    (x.clamp(0., 100.) * 10.).round() / 10.
}
fn days_in(y: i32, m: u32) -> Option<u32> {
    let first = Day::from_ymd_opt(y, m, 1)?;
    first
        .checked_add_months(Months::new(1))?
        .pred_opt()
        .map(|d| d.day())
}
fn ymd(y: i32, m: u32, d: u32) -> Option<Day> {
    if !(1..=9999).contains(&y) || !(1..=31).contains(&d) {
        return None;
    }
    Day::from_ymd_opt(y, m, d.min(days_in(y, m)?))
}
fn weekend(d: Day, rule: &str) -> Day {
    match (rule, d.weekday()) {
        ("friday", Sat) => d - Days::new(1),
        ("friday", Sun) => d - Days::new(2),
        ("monday", Sat) => d + Days::new(2),
        ("monday", Sun) => d + Days::new(1),
        _ => d,
    }
}
fn lunar(y: i32, m: u32, d: u32, leap: bool) -> Option<Day> {
    if !(1..=30).contains(&d) || !(1..=12).contains(&m) {
        return None;
    }
    let date = |n, b| crate::glance::lunar_date(y, m, n, b);
    date(d, leap)
        .or_else(|| date(d.min(29), leap))
        .or_else(|| date(d, false))
        .or_else(|| date(d.min(29), false))
}
fn parts(s: &str) -> Option<(i32, u32, u32)> {
    let mut parts = s.split('-');
    let y = parts.next()?.parse().ok()?;
    let m = parts.next()?.parse().ok()?;
    let d = parts.next()?.parse().ok()?;
    if parts.next().is_some() || !(1..=9999).contains(&y) {
        return None;
    }
    Some((y, m, d))
}
fn lunar_monthly(today: Day, day: u32) -> Option<(Day, Day)> {
    let mut prev = None;
    for offset in -33..=33 {
        let date = today.checked_add_signed(chrono::TimeDelta::days(offset))?;
        let Some((_, n, _)) = crate::glance::lunar_parts(date) else {
            continue;
        };
        if u32::from(n) == day
            || n == 29 && day == 30 && crate::glance::lunar_parts(date.succ_opt()?)?.1 == 1
        {
            if date >= today {
                return Some((date, prev?));
            }
            prev = Some(date);
        }
    }
    None
}
fn dates(rec: &Value, today: Day) -> Option<(Day, Day)> {
    let (y, m, d) = parts(field(rec, "date"))?;
    let moon = field(rec, "calendar") == "lunar";
    let leap = truth(&rec["lunarLeap"]);
    let make = |year| {
        if moon {
            lunar(year, m, d, leap)
        } else {
            ymd(year, m, d)
        }
    };
    let base = make(y)?;
    match field(rec, "repeat") {
        "weekly" => {
            let offset = (7 + base.weekday().num_days_from_monday()
                - today.weekday().num_days_from_monday())
                % 7;
            let next = today + Days::new(offset as u64);
            Some((next, next - Days::new(7)))
        }
        "monthly" if moon => lunar_monthly(today, d),
        "monthly" => {
            let first = today.with_day(1)?;
            let find = |date: Day| {
                Some(weekend(
                    ymd(date.year(), date.month(), d)?,
                    field(rec, "weekendRule"),
                ))
            };
            let current = find(today)?;
            if current < today {
                Some((find(first.checked_add_months(Months::new(1))?)?, current))
            } else {
                Some((current, find(first.checked_sub_months(Months::new(1))?)?))
            }
        }
        "yearly" => {
            let mut prev = None;
            for year in today.year() - 2..=today.year() + 1 {
                if let Some(date) = make(year) {
                    if date >= today {
                        return Some((date, prev.unwrap_or(base)));
                    }
                    prev = Some(date);
                }
            }
            None
        }
        _ => Some((base, base)),
    }
}
fn milestone(start: Day, today: Day) -> Option<(bool, i64, i64)> {
    if start > today {
        return None;
    }
    let elapsed = (today - start).num_days();
    let mark = LADDER
        .into_iter()
        .find(|d| *d > elapsed)
        .map(|d| (false, d, d - elapsed));
    let anniversary = (1..=100).find_map(|years| {
        let day = ymd(start.year() + years, start.month(), start.day())?;
        (day > today).then(|| (true, years as i64, (day - today).num_days()))
    });
    match (mark, anniversary) {
        (Some(m), Some(a)) => Some(if a.2 <= m.2 { a } else { m }),
        (m, a) => m.or(a),
    }
}
fn event_progress(rec: &Value, today: Day, target: Day, cycle: Day) -> f64 {
    let days = (target - today).num_days();
    if days == 0 {
        return 100.;
    }
    if days < 0 {
        let rem = (-days % 100) as f64;
        return if rem == 0. { 100. } else { rem.clamp(6., 98.) };
    }
    if target > cycle {
        return percent(
            (100. * (today - cycle).num_days() as f64 / (target - cycle).num_days() as f64)
                .clamp(4., 99.),
        );
    }
    if let Some((y, m, d)) = parts(field(rec, "createdDate"))
        && let Some(created) = ymd(y, m, d)
        && created <= today
        && created < target
    {
        return percent(
            (100. * (today - created).num_days() as f64 / (target - created).num_days() as f64)
                .clamp(6., 99.),
        );
    }
    (100. - days.min(95) as f64).clamp(8., 94.)
}
fn event(rec: &Value, today: Day, urgent: i64, archive: bool) -> Option<Value> {
    let (target, cycle) = dates(rec, today)?;
    let delta = (target - today).num_days();
    let days = delta.abs();
    let archived = delta < 0 && archive;
    let word = if delta == 0 {
        "Сегодня"
    } else if delta > 0 {
        "Осталось"
    } else if archived {
        "В архиве"
    } else {
        "Прошло"
    };
    let badge = if delta == 0 {
        "Сегодня".into()
    } else {
        format!("{word} {days} дн.")
    };
    let mile = if delta < 0 {
        milestone(target, today)
    } else {
        None
    };
    let marker = mile.map_or(String::new(), |(year, n, left)| {
        let label = if year {
            format!("годовщина №{n}")
        } else {
            format!("{n} дней")
        };
        format!("Через {left} дн. · {label}")
    });
    let mut subtitle = target.format("%d.%m.%Y").to_string();
    if !marker.is_empty() {
        subtitle.push_str("  ·  ");
        subtitle.push_str(&marker);
    }
    let tone = match delta {
        1..=3 => "danger",
        d if d > 3 && d <= urgent => "warning",
        d if d < 0 => "success",
        _ => "accent",
    };
    let mut view = rec.clone();
    if !view.is_object() {
        return None;
    }
    if field(&view, "title").trim().is_empty() {
        view["title"] = "Событие".into();
    }
    view.as_object_mut()?.extend(json!({
        "days":days,"daysDelta":delta,"isToday":delta==0,"isPinned":truth(&rec["pinned"]),
        "isLunar":field(rec,"calendar")=="lunar","isLunarLeap":truth(&rec["lunarLeap"]),
        "recurrence":field(rec,"repeat"),"resolvedDate":target.to_string(),"rawDate":field(rec,"date"),
        "progress":event_progress(rec,today,target,cycle),"statusWord":word,"tone":tone,"badge":badge,"deltaText":badge,
        "milestone":marker,"milestoneDaysRemaining":mile.map_or(0,|m|m.2),
        "milestoneImminent":mile.is_some_and(|m|m.2<=urgent),"archived":archived,
        "isUrgent":tone=="danger","isApproaching":tone=="warning","subtitle":subtitle
    }).as_object()?.clone());
    Some(view)
}

fn option<'a>(settings: &'a Map<String, Value>, key: &str) -> &'a Value {
    settings.get(key).unwrap_or(&Value::Null)
}
fn work(now: NaiveDateTime, spec: &str, cn: bool) -> Value {
    let all_day = spec == "day24h";
    let (a, b) = if all_day {
        (0, 1440)
    } else {
        super::zones::schedule(spec)
    };
    let range = format!("{:02}:{:02}-{:02}:{:02}", a / 60, a % 60, b / 60, b % 60);
    let today = now.date();
    let off = match cn.then(|| holiday::mark(today)).flatten() {
        Some(holiday::Mark::Off) => true,
        Some(holiday::Mark::Shift) => false,
        None => matches!(today.weekday(), Sat | Sun),
    };
    let mins = now.num_seconds_from_midnight() as f64 / 60.;
    let (phase, pct, summary) = if off && !all_day {
        ("AfterWork", 100., "Выходной".into())
    } else if mins < a as f64 {
        (
            "BeforeWork",
            0.,
            format!("До начала {} мин.", (a as f64 - mins).ceil()),
        )
    } else if mins >= b as f64 {
        ("AfterWork", 100., "Рабочий день окончен".into())
    } else {
        let remaining = (b as f64 - mins).ceil() as u32;
        (
            "Working",
            percent(100. * (mins - a as f64) / (b - a) as f64),
            format!("Осталось {} ч {:02} мин.", remaining / 60, remaining % 60),
        )
    };
    json!({"title":if all_day{"День"}else{"Рабочий день"},"phase":phase,"summary":summary,"percent":pct,"range":range,"allDay":all_day})
}
fn period(label: &str, index: u32, days: u32) -> Value {
    let left = days.saturating_sub(index);
    json!({"title":label,"dayIndex":index,"summary":format!("Прошло {index} из {days} дней"),
        "percent":percent(100.*index as f64/days as f64),"remainingDays":left})
}
fn build(
    settings: &Map<String, Value>,
    records: &[Value],
    now: NaiveDateTime,
) -> (Value, Vec<Value>, Vec<Value>) {
    let today = now.date();
    let get = |k: &str| option(settings, k);
    let urgent = number(get("urgentDays"))
        .filter(|n| (1.0..=60.0).contains(n))
        .unwrap_or(7.) as i64;
    let cn = truth(get("chinaHolidays"));
    let mut events = records
        .iter()
        .take(500)
        .filter_map(|rec| event(rec, today, urgent, get("expiredMode") == "archive"))
        .collect::<Vec<_>>();
    if get("sortMode") != "custom" {
        events.sort_by_key(|v| {
            let n = v["daysDelta"].as_i64().unwrap_or(0);
            (
                if n == 0 {
                    0
                } else if n > 0 {
                    1
                } else if v["archived"] == true {
                    3
                } else {
                    2
                },
                n,
            )
        });
    }
    let pinned = events
        .iter()
        .position(|e| e["isPinned"] == true)
        .unwrap_or(0);
    let mut secondary = events.clone();
    let hero = if secondary.is_empty() {
        Value::Null
    } else {
        secondary.remove(pinned)
    };
    let work = work(now, &text(get("workHours")), cn);
    let year = period(
        &today.year().to_string(),
        today.ordinal(),
        if today.leap_year() { 366 } else { 365 },
    );
    let month = period(
        "Месяц",
        today.day(),
        days_in(today.year(), today.month()).unwrap_or(31),
    );
    let week = period("Неделя", today.weekday().number_from_monday(), 7);
    let holiday = if cn && (get("showNextHoliday").is_null() || truth(get("showNextHoliday"))) {
        holiday::next(today).map(|h|{
            let left=(h.start-today).num_days().max(0);
            let note=if h.estimated{" · прогноз"}else{""};
            json!({"title":h.name,"days":left,"inProgress":h.start<=today,"subtitle":format!("{} — {}{note}",h.start.format("%d.%m"),h.end.format("%d.%m")),
                "provisional":h.estimated,"swapWorkdayCount":h.shifts.len()})
        })
    } else {
        None
    };
    let values = json!({"yearPercent":year["percent"],"monthPercent":month["percent"],"month":month,"week":week,"year":year,"work":work,
        "holiday":holiday,"hasHoliday":holiday.is_some(),"count":events.len(),"days":hero["days"],"daysLeft":hero["days"],
        "title":hero["title"],"subtitle":hero["subtitle"],"deltaText":hero["deltaText"],
        "capsuleTitle":hero["title"],"capsuleSummary":hero["subtitle"],"capsuleBadge":hero["badge"],
        "capsuleProgress":hero["progress"],"capsuleIsWarning":hero["isUrgent"],"capsuleGlyph":hero["emoji"],"hero":hero,"hasEvents":!events.is_empty()});
    (values, events, secondary)
}

#[derive(Clone, Default)]
struct Edit {
    id: String,
    title: String,
    date: String,
    repeat: String,
    weekend: String,
    lunar: bool,
    leap: bool,
    pinned: bool,
}
impl Edit {
    fn from(v: &Value) -> Self {
        Self {
            id: field(v, "id").into(),
            title: field(v, "title").into(),
            date: field(v, "date").into(),
            repeat: match field(v, "repeat") {
                "monthly" | "weekly" | "yearly" => field(v, "repeat").to_string(),
                _ => "none".into(),
            },
            weekend: match field(v, "weekendRule") {
                "friday" | "monday" => field(v, "weekendRule").to_string(),
                _ => "none".into(),
            },
            pinned: truth(&v["pinned"]),
            lunar: v["calendar"] == "lunar",
            leap: truth(&v["lunarLeap"]),
        }
    }
    fn save(&self, records: &mut Vec<Value>, today: Day) -> Result<()> {
        if self.title.trim().is_empty() {
            return Err("Введите название события.".into());
        }
        let (y, m, d) = parts(self.date.trim()).ok_or("Укажите дату в формате ГГГГ-ММ-ДД")?;
        if !self.lunar && Day::from_ymd_opt(y, m, d).is_none()
            || self.lunar && crate::glance::lunar_date(y, m, d, self.leap).is_none()
        {
            return Err("В выбранном календаре нет такой даты".into());
        }
        let index = if self.id.is_empty() {
            if records.len() >= 500 {
                return Err("В списке уже 500 событий".into());
            }
            records
                .push(json!({"id":super::external::instance_id(),"createdDate":today.to_string()}));
            records.len() - 1
        } else {
            records
                .iter()
                .position(|v| v["id"] == self.id)
                .ok_or("Событие уже изменено")?
        };
        if self.pinned {
            for v in records.iter_mut().filter(|v| v.is_object()) {
                v["pinned"] = false.into();
            }
        }
        let row = records[index].as_object_mut().ok_or("Запись повреждена")?;
        row.extend(json!({"title":self.title.trim(),"date":format!("{y:04}-{m:02}-{d:02}"),
            "calendar":if self.lunar{"lunar"}else{"solar"},"lunarLeap":self.lunar&&self.leap,"repeat":self.repeat,
            "weekendRule":self.weekend,"pinned":self.pinned}).as_object().unwrap().clone());
        Ok(())
    }
    fn form(&mut self, ui: &mut Ui) {
        ui.add(
            egui::TextEdit::singleline(&mut self.title)
                .hint_text("Название события")
                .char_limit(160),
        );
        ui.add(
            egui::TextEdit::singleline(&mut self.date)
                .hint_text("ГГГГ-ММ-ДД")
                .char_limit(10),
        );
        let choices = |ui: &mut Ui, name: &str, key: &mut String, options: &[(&str, &str)]| {
            ui.label(name);
            ui.horizontal_wrapped(|ui| {
                for (id, title) in options {
                    ui.selectable_value(key, id.to_string(), *title);
                }
            });
        };
        choices(
            ui,
            "Повтор",
            &mut self.repeat,
            &[
                ("none", "Нет"),
                ("weekly", "Неделя"),
                ("monthly", "Месяц"),
                ("yearly", "Год"),
            ],
        );
        ui.checkbox(&mut self.pinned, "Главное событие");
        ui.checkbox(&mut self.lunar, "Китайский лунный календарь");
        if self.lunar {
            ui.checkbox(&mut self.leap, "Вставной месяц");
        } else if self.repeat == "monthly" {
            choices(
                ui,
                "Если выпало на выходной",
                &mut self.weekend,
                &[
                    ("none", "Оставить"),
                    ("friday", "В пятницу"),
                    ("monday", "В понедельник"),
                ],
            );
        }
    }
}

#[derive(Clone, Default)]
pub(super) struct Calendar {
    events: Arc<Vec<Value>>,
    other: Arc<Vec<Value>>,
    edit: Option<Edit>,
    delete: Option<String>,
    minute: Option<i64>,
}
impl Calendar {
    pub fn rows(&self, k: &str) -> Option<&[Value]> {
        match k {
            "$countdown.events" | "countdown.events" => Some(&self.events),
            "$countdown.secondary" | "countdown.secondary" => Some(&self.other),
            _ => None,
        }
    }
}
impl Runtime {
    pub(super) fn edit_countdown(
        &mut self,
        env: &super::runtime::Env<'_>,
        action: &Value,
    ) -> Result<()> {
        if !super::graph::list(env.doc, "sources")
            .iter()
            .any(|x| x["type"] == "countdown")
            || self.inputs.rows("events").is_some()
        {
            return Err("Редактирование событий недоступно".into());
        }
        let id = text(&self.resolve(env, &action["targetId"]));
        let mut rows = self.rows.get("events").cloned().unwrap_or_default();
        let index = rows.iter().position(|v| v["id"] == id && !id.is_empty());
        match field(action, "type") {
            "countdown.upsert" => {
                let mut v = if let Some(i) = index {
                    rows[i].clone()
                } else {
                    json!({"id":id})
                };
                for name in [
                    "title",
                    "date",
                    "emoji",
                    "kind",
                    "category",
                    "calendar",
                    "repeat",
                    "weekendRule",
                    "pinned",
                    "lunarLeap",
                ] {
                    if let Some(x) = action["item"].get(name) {
                        v[name] = self.resolve(env, x);
                    }
                }
                let e = Edit::from(&v);
                if e.title.chars().count() > 160 {
                    return Err("Сократите название события".into());
                }
                e.save(&mut rows, Local::now().date_naive())?;
                let at = index.unwrap_or(rows.len() - 1);
                for name in ["emoji", "kind", "category"] {
                    if let Some(x) = v.get(name).and_then(Value::as_str) {
                        rows[at][name] = Value::from(x.chars().take(80).collect::<String>());
                    }
                }
            }
            "countdown.delete" => {
                rows.remove(index.ok_or("Событие не найдено")?);
            }
            "countdown.pin" => {
                let at = index.ok_or("Событие не найдено")?;
                let pin = !truth(&rows[at]["pinned"]);
                for (i, row) in rows.iter_mut().enumerate() {
                    if row.is_object() {
                        row["pinned"] = Value::Bool(i == at && pin)
                    }
                }
            }
            _ => return Err("Неизвестная команда события".into()),
        }
        let cap = env.doc["collections"]["events"]["maxItems"]
            .as_u64()
            .unwrap_or(500)
            .clamp(1, 500) as usize;
        if rows.len() > cap {
            return Err("Достигнут предел событий".into());
        }
        self.rows.insert("events".into(), rows);
        self.invalidate_dates();
        Ok(())
    }
    pub(super) fn countdown_ui(&mut self, ui: &mut Ui, doc: &Value) {
        let now = Local::now().naive_local();
        let today = now.date();
        let mut next: Option<Vec<Value>> = None;
        if self.inputs.rows("events").is_none() {
            let events = self.rows.get("events").map_or(&[][..], Vec::as_slice);
            egui::CollapsingHeader::new("Редактор событий")
                .id_salt("countdown-event-editor")
                .show(ui, |ui| {
                    if let Some(edit) = &mut self.calendar.edit {
                        edit.form(ui);
                        let mut close = false;
                        ui.horizontal_wrapped(|ui| {
                            if ui.button("Сохранить").clicked() {
                                let mut rows = events.to_vec();
                                match edit.save(&mut rows, today) {
                                    Ok(()) => {
                                        next = Some(rows);
                                        close = true
                                    }
                                    Err(e) => self.error = e,
                                }
                            }
                            close |= ui.button("Отмена").clicked();
                        });
                        if close {
                            self.calendar.edit = None;
                        }
                    } else {
                        if ui.button("Новое событие").clicked() {
                            self.calendar.edit =
                                Some(Edit::from(&json!({"date":today.to_string()})));
                        }
                        egui::ScrollArea::vertical()
                            .max_height(260.)
                            .id_salt("scheduled-dates")
                            .show(ui, |ui| {
                                for (n, rec) in events.iter().take(500).enumerate() {
                                    let id = field(rec, "id");
                                    ui.push_id(n, |ui| {
                                        ui.horizontal_wrapped(|ui| {
                                            if ui
                                                .selectable_label(
                                                    truth(&rec["pinned"]),
                                                    field(rec, "title"),
                                                )
                                                .clicked()
                                            {
                                                self.calendar.edit = Some(Edit::from(rec));
                                                self.calendar.delete = None;
                                            }
                                            ui.weak(field(rec, "date"));
                                            if self.calendar.delete.as_deref() == Some(id) {
                                                if ui.small_button("Удалить событие").clicked()
                                                {
                                                    let mut rows = events.to_vec();
                                                    rows.remove(n);
                                                    next = Some(rows);
                                                    self.calendar.delete = None;
                                                }
                                                if ui.small_button("Отмена").clicked() {
                                                    self.calendar.delete = None;
                                                }
                                            } else if ui.small_button("Убрать…").clicked() {
                                                self.calendar.delete = Some(id.into());
                                            }
                                        });
                                    });
                                }
                            });
                    }
                });
        }
        if let Some(rows) = next {
            let cap = doc["collections"]["events"]["maxItems"]
                .as_u64()
                .unwrap_or(500)
                .clamp(1, 500) as usize;
            let mut draft = self.clone();
            draft.rows.insert("events".into(), rows);
            if draft.rows["events"].len() > cap || !draft.within_quota() {
                self.error = "Достигнут предел событий или размера данных.".into()
            } else {
                self.rows = draft.rows;
                self.calendar.minute = None;
            }
        }
        let minute = now.and_utc().timestamp().div_euclid(60);
        if self.calendar.minute != Some(minute) {
            let (values, events, other) = build(&self.settings, self.records("events"), now);
            self.sources.values["countdown"] = values;
            self.calendar.events = Arc::new(events);
            self.calendar.other = Arc::new(other);
            self.calendar.minute = Some(minute);
        }
    }
    pub(super) fn invalidate_dates(&mut self) {
        self.calendar.minute = None;
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    fn day(s: &str) -> Day {
        s.parse().unwrap()
    }
    #[test]
    fn paydays_month_end_weekdays_and_legacy_defaults() {
        let mut r = json!({"date":"2025-01-10","repeat":"monthly","weekendRule":"friday"});
        let d = day("2026-01-06");
        assert_eq!(dates(&r, d).unwrap().0, day("2026-01-09"));
        assert_eq!(dates(&r, day("2026-01-09")).unwrap().0, day("2026-01-09"));
        assert_eq!(dates(&r, day("2026-01-10")).unwrap().0, day("2026-02-10"));
        r["weekendRule"] = "monday".into();
        assert_eq!(dates(&r, d).unwrap().0, day("2026-01-12"));
        r["weekendRule"] = Value::Null;
        assert_eq!(dates(&r, d).unwrap().0, day("2026-01-10"));
        r["date"] = "2025-01-31".into();
        assert_eq!(dates(&r, day("2026-02-01")).unwrap().0, day("2026-02-28"));
        // 31 January 2025 was a Friday. Weekly recurrences keep that weekday.
        r["repeat"] = "weekly".into();
        assert_eq!(dates(&r, d).unwrap().0, day("2026-01-09"));
        assert_eq!(dates(&r, day("2026-01-10")).unwrap().0, day("2026-01-16"));
    }
    #[test]
    fn leap_anniversary_lunar_dates_and_milestones() {
        assert_eq!(
            milestone(day("2026-01-01"), day("2026-04-05")),
            Some((false, 100, 6))
        );
        assert_eq!(
            milestone(day("2024-02-29"), day("2025-02-27")),
            Some((true, 1, 1))
        );
        let r = json!({"date":"2024-01-01","calendar":"lunar","repeat":"yearly"});
        assert_eq!(dates(&r, day("2026-01-10")).unwrap().0, day("2026-02-17"));
        let m = json!({"date":"2024-01-01","calendar":"lunar","repeat":"monthly"});
        assert_eq!(dates(&m, day("2026-02-01")).unwrap().0, day("2026-02-17"));
        let rec = json!({"date":"2026-01-01","title":"Тест"});
        let event = event(&rec, day("2026-04-05"), 7, false).unwrap();
        assert_eq!(event["milestoneImminent"], true);
        assert_eq!(event["days"], 94);
    }
    #[test]
    fn pin_override_urgency_hours_holidays_and_rollover() {
        let now = day("2026-11-04").and_hms_opt(12, 0, 0).unwrap();
        let settings = json!({"chinaHolidays":true,"workHours":"09:00-15:00","urgentDays":9});
        let mut rows = vec![
            json!({"title":"А","date":"2026-11-05"}),
            json!({"title":"Б","date":"2026-11-12","pinned":true}),
        ];
        let (data, _, other) = build(settings.as_object().unwrap(), &rows, now);
        assert_eq!(data["year"]["percent"], 84.4);
        assert_eq!(data["work"]["phase"], "Working");
        assert_eq!(data["work"]["percent"], 50.);
        assert_eq!(data["holiday"]["days"], 58);
        assert_eq!(data["hero"]["title"], "Б");
        assert_eq!(data["hero"]["tone"], "warning");
        assert_eq!(other[0]["tone"], "danger");
        let edit = Edit::from(&json!({"title":"В","date":"2026-11-04","pinned":true}));
        edit.save(&mut rows, now.date()).unwrap();
        assert_eq!(rows.len(), 3);
        assert_eq!(rows[1]["pinned"], false);
        let (data, _, _) = build(settings.as_object().unwrap(), &rows, now);
        assert_eq!(data["hero"]["days"], 0);
        assert_eq!(data["hero"]["progress"], 100.);
        assert_eq!(
            work(day("2026-11-07").and_hms_opt(12, 0, 0).unwrap(), "", false)["phase"],
            "AfterWork"
        );
        assert_eq!(work(now, "day24h", false)["percent"], 50.);
    }

    #[test]
    fn corrected_lunar_boundaries_apply_to_monthly_and_yearly_countdowns() {
        for (year, month, first, festival_day, festival) in [
            (2089, 8, "2089-09-04", 15, "2089-09-18"),
            (2097, 7, "2097-08-07", 7, "2097-08-13"),
        ] {
            let first = day(first);
            assert_eq!(lunar(year, month, 1, false), Some(first));
            assert_eq!(lunar(year, month, festival_day, false), Some(day(festival)));
            assert_eq!(lunar(year, month, 30, false), Some(first + Days::new(29)));
            assert_eq!(
                lunar(year, month - 1, 30, false),
                Some(first - Days::new(1))
            );
            assert_eq!(
                lunar_monthly(first, 30),
                Some((first + Days::new(29), first - Days::new(1)))
            );
            assert_eq!(lunar_monthly(first, 1).unwrap().0, first);
            let date = format!("{year}-{month:02}-{festival_day:02}");
            for repeat in ["monthly", "yearly"] {
                let row = json!({"date":date,"calendar":"lunar","repeat":repeat});
                let hit = day(festival);
                let (next, previous) = dates(&row, first).unwrap();
                assert_eq!(next, hit);
                assert!(previous < first);
                assert_eq!(dates(&row, hit), Some((hit, previous)));
                assert_eq!(dates(&row, hit + Days::new(1)).unwrap().1, hit);
            }
            let mut rows = vec![
                json!({"id":"new","title":"Граница","calendar":"lunar","date":format!("{year}-{month:02}-30")}),
            ];
            let edit = Edit::from(&rows[0]);
            edit.save(&mut rows, first).unwrap();
            assert_eq!(dates(&rows[0], first).unwrap().0, first + Days::new(29));
        }
    }
}
