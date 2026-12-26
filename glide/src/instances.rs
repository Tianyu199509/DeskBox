//! Independent desktop instances with their own serializable view state.
use crate::{
    extras::Extras,
    glance::Glance,
    studio::Studio,
    weather::Weather,
    widgets::{Key, Pin, Tool},
    workspace::Desk,
};
use eframe::egui::*;
use serde_json::{Value, json};
use std::path::Path;

const MAX: usize = 24;

fn descriptor(obj: &Value) -> Result<(u64, Pin), &'static str> {
    let id = obj["id"]
        .as_u64()
        .filter(|id| *id != 0)
        .ok_or("нужен положительный номер окна")?;
    let pin = serde_json::from_value::<Pin>(obj["pin"].clone())
        .map_err(|_| "неизвестный тип окна или неверное описание его положения")?;
    if !supported(pin.tool) {
        return Err("этот виджет не поддерживает отдельные окна");
    }
    if ![pin.x, pin.y, pin.w, pin.h].into_iter().all(f32::is_finite)
        || pin.x.abs() > 100000.
        || pin.y.abs() > 100000.
        || !(100.0..8192.).contains(&pin.w)
        || !(100.0..8192.).contains(&pin.h)
    {
        return Err("недопустимые координаты или размер окна");
    }
    if obj.get("shown").is_some_and(|v| !v.is_boolean()) {
        return Err("неверный признак видимости");
    }
    if obj
        .get("label")
        .is_some_and(|v| v.as_str().is_none_or(|s| s.chars().count() > 52))
    {
        return Err("название окна должно содержать не более 52 символов");
    }
    if obj.as_object().is_some_and(|fields| {
        fields
            .keys()
            .any(|k| !matches!(k.as_str(), "id" | "pin" | "label" | "shown" | "data"))
    }) || obj["pin"].as_object().is_some_and(|fields| {
        fields
            .keys()
            .any(|k| !matches!(k.as_str(), "tool" | "x" | "y" | "w" | "h" | "collapsed"))
    }) {
        return Err("описание окна содержит неподдерживаемые поля");
    }
    Ok((id, pin))
}

/// Validate the entire list before Desk constructs a single window. The
/// loaders below accept defaults for old profiles, but a partially readable
/// collection must never become the basis of an automatic save.
pub fn validate(v: &Value) -> Result<(), String> {
    let rows = v
        .as_array()
        .ok_or("Дополнительные окна должны быть списком")?;
    if rows.len() > MAX {
        return Err(format!(
            "В раскладке {} дополнительных окон. Допустимо не более {MAX}.",
            rows.len()
        ));
    }
    let mut seen = std::collections::HashSet::new();
    for (index, obj) in rows.iter().enumerate() {
        let problem = |reason: &str| format!("Дополнительное окно №{} — {reason}", index + 1);
        let (id, pin) = descriptor(obj).map_err(problem)?;
        if !seen.insert(id) {
            return Err(problem(&format!("повторяется номер {id}")));
        }
        let data = obj
            .get("data")
            .ok_or_else(|| problem("нет данных виджета"))?;
        // Weather serializes a new, empty instance as null until a city is chosen.
        if pin.tool == Tool::Weather && data.is_null() {
            continue;
        }
        if !data.is_object() {
            return Err(problem("неверный формат данных виджета"));
        }
        match pin.tool {
            Tool::Calendar | Tool::Tasks => {
                crate::extras::validate_snapshot(data).map_err(|e| problem(&e))?;
            }
            Tool::Studio => {
                if !data["library"].is_array()
                    || data.get("active").is_some_and(|active| !active.is_u64())
                {
                    return Err(problem("повреждена библиотека виджетов"));
                }
            }
            Tool::Glance => {
                serde_json::from_value::<Glance>(data.clone())
                    .map_err(|_| problem("повреждены параметры часов"))?;
            }
            Tool::Weather => {
                let restored = Weather::new(data).value();
                let count = |items: &Value| items.as_array().map_or(0, Vec::len);
                let cities = |v: &Value| usize::from(v.get("city").is_some()) + count(&v["cities"]);
                if ["cities", "alternates"]
                    .iter()
                    .any(|key| data.get(*key).is_some_and(|v| !v.is_array()))
                    || cities(data) != cities(&restored)
                    || count(&data["alternates"]) != count(&restored["alternates"])
                {
                    return Err(problem("не удалось прочитать все сохранённые города"));
                }
            }
            _ => return Err(problem("неподдерживаемый виджет")),
        }
    }
    Ok(())
}

enum Body {
    Journal(Box<Extras>),
    Weather(Box<Weather>),
    Glance(Box<Glance>),
    Studio(Box<Studio>),
}
pub struct Instance {
    pub id: u64,
    pub pin: Pin,
    pub shown: bool,
    pub label: String,
    editor: bool,
    body: Body,
}
impl Instance {
    fn new(id: u64, pin: Pin, value: &Value, path: &Path) -> Self {
        let body = match pin.tool {
            Tool::Studio => Body::Studio(Box::new(Studio::new(value))),
            Tool::Glance => Body::Glance(Box::new(
                serde_json::from_value(value.clone()).unwrap_or_default(),
            )),
            Tool::Weather => Body::Weather(Box::new(Weather::new(value))),
            _ => {
                let mut extras = Extras::new(value);
                extras.set_profile(path);
                Body::Journal(Box::new(extras))
            }
        };
        Self {
            id,
            shown: true,
            label: format!("{} · {id}", pin.tool.name()),
            pin,
            editor: false,
            body,
        }
    }
    pub fn read(v: &Value, path: &Path) -> Vec<Self> {
        // The model validates imported lists before they reach the workspace.
        // Keep the legacy in-memory reader tolerant of repeated pins.
        let mut seen = std::collections::HashSet::new();
        v.as_array()
            .into_iter()
            .flatten()
            .take(MAX)
            .filter_map(|obj| {
                let (id, pin) = descriptor(obj).ok()?;
                if !seen.insert(id) {
                    return None;
                }
                let mut r = Self::new(id, pin, &obj["data"], path);
                r.shown = obj["shown"].as_bool().unwrap_or(false);
                if let Some(name) = obj["label"].as_str() {
                    r.label = name.to_owned();
                }
                Some(r)
            })
            .collect()
    }
    pub fn save(&self) -> Value {
        let data = match &self.body {
            Body::Studio(t) => t.value(),
            Body::Glance(g) => json!(g),
            Body::Weather(w) => w.value(),
            Body::Journal(e) => e.value(),
        };
        json!({"id":self.id,"pin":self.pin,"label":self.label,"shown":self.shown,"data":data})
    }
    pub fn task_data(&mut self) -> Option<&mut Extras> {
        match &mut self.body {
            Body::Journal(e) if self.pin.tool == Tool::Tasks => Some(e),
            _ => None,
        }
    }

    pub fn agenda(&self, out: &mut Vec<crate::glance::AgendaItem>) {
        if self.shown
            && self.pin.tool == Tool::Tasks
            && let Body::Journal(e) = &self.body
        {
            e.agenda(out, &self.label)
        }
    }
    pub fn apply_agenda(&mut self, agenda: &crate::glance::Agenda) {
        if let Body::Glance(g) = &mut self.body {
            g.agenda = agenda.clone();
        }
    }
    pub fn snooze_ui(&mut self, ui: &mut Ui) -> bool {
        if let Body::Journal(j) = &mut self.body {
            j.snooze_ui(ui)
        } else {
            false
        }
    }
    pub(crate) fn studio_mut(&mut self) -> Option<&mut Studio> {
        if let Body::Studio(s) = &mut self.body {
            Some(s)
        } else {
            None
        }
    }
    pub fn tick(&mut self, alert: &mut Option<String>, owner: &mut Option<u64>) {
        match &mut self.body {
            Body::Weather(w) => w.poll(),
            Body::Studio(s) => s.advance_timers(),
            Body::Journal(e) => {
                e.tick();
                if alert.is_none()
                    && let Some(msg) = e.take_reminder()
                {
                    *owner = Some(self.id);
                    *alert = Some(format!("{} · {msg}", self.label));
                }
            }
            _ => {}
        }
    }
    pub fn body_ui(&mut self, ui: &mut Ui) {
        if matches!(self.body, Body::Studio(_))
            && ui
                .small_button(if self.editor {
                    "Виджет"
                } else {
                    "Править"
                })
                .clicked()
        {
            self.editor = !self.editor;
        }
        match &mut self.body {
            Body::Weather(w) => w.ui(ui),
            Body::Glance(g) => g.ui(ui),
            Body::Studio(t) => {
                if self.editor {
                    t.ui(ui)
                } else {
                    t.widget(ui)
                }
            }
            Body::Journal(e) => e.ui(ui, self.pin.tool.kind().unwrap()),
        }
    }
}
fn supported(t: Tool) -> bool {
    matches!(
        t,
        Tool::Tasks | Tool::Calendar | Tool::Weather | Tool::Studio | Tool::Glance
    )
}
impl Desk {
    pub fn instance_menu(&mut self, ui: &mut Ui, t: Tool) {
        if !supported(t) {
            return;
        }
        ui.menu_button("Окна", |ui| {
            ui.set_min_width(260.);
            ui.weak("Каждое окно хранит собственные данные.");
            for r in self.instances.iter_mut().filter(|r| r.pin.tool == t) {
                ui.horizontal(|ui| {
                    ui.add(
                        TextEdit::singleline(&mut r.label)
                            .char_limit(52)
                            .desired_width(148.),
                    );
                    if ui
                        .button(if r.shown && self.visible {
                            "Скрыть"
                        } else {
                            "Показать"
                        })
                        .clicked()
                    {
                        r.shown = !(r.shown && self.visible);
                        if r.shown {
                            self.visible = true;
                            ui.ctx().send_viewport_cmd_to(
                                Key::Instance(r.id).id(),
                                ViewportCommand::Minimized(false),
                            );
                        }
                    }
                });
            }
            let copies: Vec<_> = self
                .instances
                .iter()
                .filter(|r| r.pin.tool == t)
                .map(|r| (r.id, r.label.clone()))
                .collect();
            for (id, label) in copies {
                ui.menu_button(format!("Вкладка · {label}"), |ui| {
                    self.member_menu(ui, Key::Instance(id))
                });
            }
            let current = matches!(t, Tool::Studio | Tool::Weather | Tool::Glance);
            let label = if current {
                "Создать копию на рабочем столе"
            } else {
                "Новое пустое окно"
            };
            if ui
                .add_enabled(self.instances.len() < MAX, Button::new(label))
                .clicked()
            {
                let id = (1..=MAX as u64)
                    .find(|n| self.instances.iter().all(|r| r.id != *n))
                    .unwrap();
                let value = match t {
                    Tool::Studio => self.studio.value(),
                    Tool::Glance => json!(self.glance),
                    Tool::Weather => self.weather.value(),
                    _ => json!({}),
                };
                let mut pin = Pin::new(t, (id as usize) % 9);
                pin.w = pin.w.max(470.);
                pin.h = pin.h.max(360.);
                self.instances
                    .push(Instance::new(id, pin, &value, &self.path));
                self.visible = true;
                ui.close();
            }
        });
    }
}
#[test]
fn separate_instances_survive_restore() {
    let d = tempfile::tempdir().unwrap();
    let path = d.path().join("layout.json");
    let a = Instance::new(
        1,
        Pin::new(Tool::Tasks, 0),
        &json!({"tasks":[{"text":"первый"}]}),
        &path,
    );
    let b = Instance::new(
        2,
        Pin::new(Tool::Tasks, 1),
        &json!({"tasks":[{"text":"другой"}]}),
        &path,
    );
    let v = Instance::read(&json!([a.save(), b.save(), a.save()]), &path);
    assert_eq!(v.len(), 2);
    assert_eq!(v[0].save()["data"]["tasks"][0]["text"], "первый");
    assert_eq!(v[1].save()["data"]["tasks"][0]["text"], "другой");
}
