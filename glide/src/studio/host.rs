//! Session-only bridges to existing Glide tools. Each subscribed instance
//! receives only the requested snapshots. Every write is a reviewed proposal.
mod desktop;
use super::{
    Result, Studio, drives,
    graph::{field, list},
    runtime::{Env, Runtime, text},
};
use crate::{
    extras::{
        Extras,
        host::{Request, View},
    },
    weather::Weather,
};
use eframe::egui::{self, Ui};
use serde_json::{Value, json};
use std::{
    collections::BTreeSet,
    sync::Arc,
    time::{Duration, Instant},
};
pub(super) const TYPES: &[&str] = &["todo", "weather", "music", "clipboard", "storageDrives"];
pub(super) const TODO: &[&str] = &[
    "todo.add",
    "todo.update",
    "todo.toggle",
    "todo.remove",
    "todo.clearCompleted",
    "todo.cyclePriority",
    "todo.rolloverOverdue",
];
fn source<'a>(doc: &'a Value, name: &str) -> Option<&'a Value> {
    list(doc, "sources")
        .iter()
        .find(|s| field(s, "type") == name)
}
pub(super) fn supports(doc: &Value, action: &str) -> bool {
    TODO.contains(&action) && source(doc, "todo").is_some()
        || action == "clipboard.copy"
        || desktop::supported(action)
}
fn label(name: &str) -> &'static str {
    match name {
        "todo" => "Заголовки, сроки и отметки задач из основного списка",
        "music" => "Название, исполнитель и позиция проигрывания",
        "weather" => "Город и сохранённый прогноз погоды",
        "storageDrives" => "Буквы и свободное место локальных дисков",
        "clipboard" => "Одна текстовая запись из буфера Windows",
        _ => "Источник",
    }
}
fn target<'a>(doc: &'a Value, name: &str, default: &'a str) -> &'a str {
    source(doc, name)
        .map(|s| field(s, "targetCollection"))
        .filter(|s| !s.is_empty())
        .unwrap_or(default)
}
#[derive(Clone)]
enum Mutation {
    Todo(Request),
    Copy(String),
    Desktop(desktop::Desktop),
}
#[derive(Clone)]
struct Review {
    change: Mutation,
    approved: bool,
    created: Instant,
}
#[derive(Clone, Default)]
pub(super) struct Access {
    enabled: BTreeSet<String>,
    todo: Option<View>,
    tasks_key: String,
    disks: Option<Arc<Vec<Value>>>,
    drives_key: String,
    forecast_key: String,
    forecast: Option<Arc<Vec<Value>>>,
    review: Option<Review>,
    clipboard: Option<u32>,
    notice: String,
    wake: Option<desktop::Wake>,
}
impl Access {
    pub fn rows(&self, k: &str) -> Option<&[Value]> {
        if self.tasks_key == k {
            return self.todo.as_ref().map(|s| s.tasks.as_slice());
        }
        if self.forecast_key == k {
            return self.forecast.as_deref().map(Vec::as_slice);
        }
        if self.drives_key == k {
            return self.disks.as_deref().map(Vec::as_slice);
        }
        None
    }
    pub(super) fn granted(&self, k: &str) -> bool {
        self.enabled.contains(k)
    }
    fn revoke(&mut self, k: &str, out: &mut Value) {
        self.enabled.remove(k);
        if k == "weather" {
            self.forecast = None;
            self.forecast_key.clear();
        }
        if k == "todo" {
            self.todo = None;
            self.review = None;
        }
        if k == "storageDrives" {
            self.disks = None;
            if let Some(map) = out.get_mut("sys").and_then(Value::as_object_mut) {
                map.remove("disk");
            }
        }
        if k == "clipboard" {
            self.clipboard = None;
        }
        if let Some(map) = out.as_object_mut() {
            map.remove(if k == "storageDrives" { "drives" } else { k });
        }
    }
    fn prompt(&mut self, ui: &mut Ui, doc: &Value, out: &mut Value) {
        let requested: Vec<_> = TYPES
            .iter()
            .copied()
            .filter(|s| source(doc, s).is_some())
            .collect();
        if !requested.is_empty() {
            egui::CollapsingHeader::new("Доступ к данным").default_open(self.enabled.is_empty()).id_salt("host-grants")
                .show(ui,|ui|{
                    ui.weak("Доступ до выхода. Значения видны самому виджету и его разрешённому сценарию. Запись в задачи требует отдельного подтверждения.");
                    for k in requested{
                        ui.push_id(k,|ui|{
                            ui.label(label(k));
                            ui.horizontal_wrapped(|ui|{
                                if k=="clipboard"&&ui.add_enabled(!crate::testing(),egui::Button::new("Прочитать один раз")).clicked(){
                                    self.enabled.insert(k.into());
                                    // SAFETY: only the current sequence number, no clipboard payload.
                                    self.clipboard=Some(unsafe{windows::Win32::System::DataExchange::GetClipboardSequenceNumber()});
                                }
                                if self.granted(k){
                                    if ui.small_button("Отключить").clicked(){self.revoke(k,out);}
                                }else if k!="clipboard"&&ui.small_button("Разрешить чтение").clicked(){self.enabled.insert(k.into());}
                            });
                        });
                    }
                });
        }
        if self
            .review
            .as_ref()
            .is_some_and(|v| v.created.elapsed() >= Duration::from_secs(90))
        {
            self.review = None;
            self.notice = "Время подтверждения истекло".into();
        }
        if self.wake.as_ref().is_some_and(|w| !w.valid()) {
            self.wake = None;
        }
        if self.wake.is_some() && ui.button("Вернуть обычный режим сна").clicked()
        {
            self.wake = None;
        }
        let mut cancel = false;
        if let Some(p) = &mut self.review {
            ui.group(|ui| {
                match &p.change {
                    Mutation::Todo(r) => {
                        ui.strong(&r.label);
                        if let Some(fields) = r.args.as_object() {
                            for (k, label) in [
                                ("title", "Текст"),
                                ("dueDate", "Дата"),
                                ("time", "Время"),
                                ("priority", "Приоритет"),
                            ] {
                                if let Some(s) = fields.get(k).and_then(Value::as_str) {
                                    ui.add(egui::Label::new(format!("{label} · {s}")).wrap());
                                }
                            }
                        }
                    }
                    Mutation::Desktop(req) => {
                        ui.add(egui::Label::new(req.question(self.wake.is_some())).wrap());
                    }
                    Mutation::Copy(s) => {
                        ui.strong("Заменить текст в буфере Windows?");
                        ui.add(egui::Label::new(s).wrap());
                    }
                }
                ui.horizontal_wrapped(|ui| {
                    if ui
                        .add_enabled(!p.approved, egui::Button::new("Подтвердить"))
                        .clicked()
                    {
                        p.approved = true;
                    }
                    cancel = ui.button("Отмена").clicked();
                });
            });
        }
        if cancel {
            self.review = None;
        }
        if !self.notice.is_empty() {
            ui.horizontal_wrapped(|ui| {
                ui.weak(&self.notice);
                if ui.small_button("×").clicked() {
                    self.notice.clear();
                }
            });
        }
    }
}
fn request(view: &View, op: &str, args: Value) -> Result<Request> {
    let label = match op {
        "todo.add" => "Добавить задачу".to_owned(),
        "todo.clearCompleted" => format!(
            "Убрать все выполненные задачи из основного списка ({})?",
            view.summary["completedCount"]
        ),
        "todo.rolloverOverdue" => format!(
            "Перенести просроченные задачи на сегодня ({})?",
            view.summary["overdueCount"]
        ),
        _ => {
            let item = view
                .tasks
                .iter()
                .find(|v| v["id"] == args["id"])
                .ok_or("Сначала выберите актуальную задачу")?;
            let title = field(item, "title");
            let verb = match op {
                "todo.toggle" if item["done"] == true => "Вернуть в работу",
                "todo.toggle" => "Отметить выполненной",
                "todo.cyclePriority" => "Изменить приоритет",
                "todo.remove" => "Убрать из основного списка",
                "todo.update" => "Изменить задачу",
                _ => return Err("Неизвестная операция".into()),
            };
            format!("{verb} «{title}»?")
        }
    };
    if op == "todo.add" && field(&args, "title").trim().is_empty() {
        return Err("Укажите название задачи".into());
    }
    Ok(Request {
        proof: view.proof,
        args,
        op: op.to_string(),
        label,
    })
}
impl Runtime {
    pub(super) fn request_action(&mut self, env: &Env<'_>, action: &Value) -> Result<()> {
        let op = field(action, "type");
        if !self.host_live {
            return Err("В предпросмотре нельзя менять задачи и буфер".into());
        }
        if self.host.review.is_some() {
            return Err("Сначала подтвердите или отмените предыдущий запрос".into());
        }
        let resolve = |v: &Value| text(&self.resolve(env, v));
        let primary = |keys: &[&str]| {
            keys.iter()
                .find_map(|k| action.get(k).map(&resolve))
                .unwrap_or_default()
        };
        let change = if desktop::supported(op) {
            Mutation::Desktop(desktop::Desktop::parse(self, env, action)?)
        } else if op == "clipboard.copy" {
            let data = primary(&["text", "value"]);
            if data.is_empty() || data.len() > 4096 || data.contains('\0') {
                return Err("Для копирования нужен текст до 4 КБ".into());
            }
            Mutation::Copy(data)
        } else {
            let view = self
                .host
                .todo
                .as_ref()
                .ok_or("Разрешите чтение задач и дождитесь обновления")?;
            let mut target = primary(&["targetId", "id"]);
            if target.is_empty() {
                target = field(env.item, "id").into()
            }
            let mut args = json!({"id":target});
            if matches!(op, "todo.add" | "todo.update") {
                let title = primary(&["title", "text", "value"]);
                if !title.is_empty() {
                    args["title"] = title.into();
                }
                for k in ["title", "dueDate", "priority", "time"] {
                    if let Some(v) = action["itemFields"]
                        .get(k)
                        .or_else(|| action["fields"].get(k))
                        .or_else(|| action.get(k))
                    {
                        args[k] = resolve(v).into();
                    }
                }
            }
            Mutation::Todo(request(view, op, args)?)
        };
        self.host.review = Some(Review {
            change,
            approved: false,
            created: Instant::now(),
        });
        Ok(())
    }
    pub(super) fn offer_host(&mut self, ui: &mut Ui, doc: &Value, live: bool) {
        self.host_live = live;
        if live {
            self.host.prompt(ui, doc, &mut self.sources.values);
        }
    }
}

/// Shared projections are computed at most once per tick, even with multiple
/// subscribed copies. A write invalidates the task projection immediately.
pub(crate) struct Frame<'a> {
    extras: &'a mut Extras,
    weather: &'a Weather,
    ctx: &'a egui::Context,
    tasks: Option<View>,
    music: Option<Value>,
    pub open_search: bool,
}
impl<'a> Frame<'a> {
    pub fn new(extras: &'a mut Extras, weather: &'a Weather, ctx: &'a egui::Context) -> Self {
        Self {
            extras,
            weather,
            ctx,
            tasks: None,
            music: None,
            open_search: false,
        }
    }
    pub fn update(&mut self, studio: &mut Studio) {
        for draft in &mut studio.library {
            let doc = &draft.manifest;
            let run = &mut draft.run;
            run.bind_weather(doc, |city| self.weather.widget_weather(city));
            let h = &mut run.host;
            if h.review.as_ref().is_some_and(|r| r.approved)
                && let Some(r) = h.review.take()
            {
                let outcome = if r.created.elapsed() >= Duration::from_secs(90) {
                    Err("Время подтверждения истекло.".into())
                } else {
                    match r.change {
                        Mutation::Todo(req) if h.granted("todo") => {
                            self.tasks = None;
                            self.extras
                                .commit_widget(&req)
                                .map(|()| "Список задач обновлён.")
                        }
                        Mutation::Desktop(req) if !crate::testing() => {
                            req.accept(&mut self.open_search, &mut h.wake, self.ctx)
                        }
                        Mutation::Copy(s) if !crate::testing() => arboard::Clipboard::new()
                            .and_then(|mut c| c.set_text(s))
                            .map(|()| "Текст скопирован.")
                            .map_err(|_| "Буфер недоступен.".to_string()),
                        _ => Err("Доступ отключён.".into()),
                    }
                };
                match outcome {
                    Ok(message) => h.notice = message.into(),
                    Err(e) => run.error = e,
                }
            }
            if h.enabled.is_empty() {
                continue;
            }
            let out = &mut run.sources.values;
            if h.granted("todo") {
                if self.tasks.is_none() {
                    self.tasks = self.extras.widget_tasks().ok();
                }
                h.todo = self.tasks.clone();
                h.tasks_key = target(doc, "todo", "todos").to_owned();
                out["todo"] = h
                    .todo
                    .as_ref()
                    .map(|v| v.summary.clone())
                    .unwrap_or(Value::Null);
            }
            if h.granted("music") {
                out["music"] = self
                    .music
                    .get_or_insert_with(|| self.extras.widget_media(self.ctx))
                    .clone();
            }
            if h.granted("storageDrives") {
                let snap = drives::snapshot();
                out["drives"] = snap.summary.clone();
                out["sys"]["disk"] =
                    super::sources::selected_disk(&snap.summary, &snap.items, &run.settings);
                h.drives_key = target(doc, "storageDrives", "drives").into();
                h.disks = Some(snap.items);
            }
            if let Some(expected) = h.clipboard.take() {
                match self.extras.widget_clip(expected) {
                    Ok(value) => out["clipboard"] = value,
                    Err(message) => {
                        h.revoke("clipboard", out);
                        run.error = message;
                    }
                }
            }
        }
    }
}

impl Runtime {
    fn bind_weather(&mut self, doc: &Value, read: impl FnOnce(&str) -> Value) {
        if !self.host.granted("weather") {
            return;
        }
        let Some(source) = source(doc, "weather") else {
            self.host.revoke("weather", &mut self.sources.values);
            return;
        };
        let env = Env {
            doc,
            item: &Value::Null,
            value: &Value::Null,
        };
        let city = text(&self.resolve(&env, &source["city"]));
        let weather = read(city.trim());
        let forecast = weather
            .get("forecast")
            .and_then(Value::as_array)
            .map(|rows| rows.iter().take(7).cloned().collect())
            .unwrap_or_default();
        self.host.forecast = Some(Arc::new(forecast));
        self.host.forecast_key = target(doc, "weather", "forecast").into();
        self.sources.values["weather"] = weather;
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::studio::Draft;
    #[test]
    fn only_subscribed_widget_receives_tasks_and_every_write_is_reviewed() {
        let doc = json!({"name":"Записи","schemaVersion":1,"id":"glide.tests.host","sources":[{"type":"todo"}],
            "root":"title","elements":{"title":{"type":"Text","text":"Список"}}});
        let d = Draft::parse(&doc.to_string()).unwrap();
        let mut st = Studio {
            library: vec![d.clone(), d],
            ..Default::default()
        };
        let ctx = egui::Context::default();
        let weather = Weather::new(&Value::Null);
        let mut e = Extras::new(&Value::Null);
        e.quick_add(crate::extras::Kind::Tasks, "Тестовое дело")
            .unwrap();
        st.library[0].run.host.enabled.insert("todo".into());
        Frame::new(&mut e, &weather, &ctx).update(&mut st);
        assert_eq!(st.library[0].run.records("todos").len(), 1);
        assert!(st.library[1].run.records("todos").is_empty());
        let item = st.library[0].run.records("todos")[0].clone();
        let env = Env {
            doc: &doc,
            item: &item,
            value: &Value::Null,
        };
        let action = json!({"type":"todo.toggle"});
        assert!(st.library[0].run.request_action(&env, &action).is_err());
        st.library[0].run.host_live = true;
        st.library[0].run.request_action(&env, &action).unwrap();
        Frame::new(&mut e, &weather, &ctx).update(&mut st);
        assert_eq!(e.widget_tasks().unwrap().summary["pendingCount"], 1);
        st.library[0].run.host.review.as_mut().unwrap().approved = true;
        Frame::new(&mut e, &weather, &ctx).update(&mut st);
        assert_eq!(e.widget_tasks().unwrap().summary["completedCount"], 1);
        assert!(!st.value().to_string().contains("Тестовое дело"));
        let copy = st.library[0].clone();
        st.stage(copy, Some(0));
        assert!(st.staged.as_ref().unwrap().run.records("todos").is_empty());
        assert!(!st.staged.as_ref().unwrap().run.host_live);
    }

    #[test]
    fn weather_forecast_binding_needs_consent_and_is_cleared_on_revoke() {
        let doc = json!({"sources":[{"type":"weather","city":"${$settings.place}","targetCollection":"days"}]});
        let mut r = Runtime::new(&doc);
        r.settings.insert("place".into(), json!("Казань"));
        let fixture = |city: &str| {
            assert_eq!(city, "Казань");
            json!({"city":city,"forecast":[{"date":"2026-12-23","high":"-4°"}]})
        };
        r.bind_weather(&doc, |_| panic!("no consent"));
        assert!(r.records("days").is_empty());
        r.host.enabled.insert("weather".into());
        r.bind_weather(&doc, fixture);
        assert_eq!(r.records("days")[0]["high"], "-4°");
        assert_eq!(r.sources.get("$weather.city"), Some(&json!("Казань")));
        assert!(!serde_json::to_string(&r).unwrap().contains("2026-12-23"));
        r.host.revoke("weather", &mut r.sources.values);
        assert!(r.records("days").is_empty());
        assert!(r.sources.get("$weather.city").is_none());
        r.bind_weather(&doc, |_| panic!("revoked"));
    }
}
