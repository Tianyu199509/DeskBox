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
        let mut seen = std::collections::HashSet::new();
        v.as_array()
            .into_iter()
            .flatten()
            .take(MAX)
            .filter_map(|obj| {
                let id = obj["id"].as_u64()?;
                let pin = serde_json::from_value::<Pin>(obj["pin"].clone()).ok()?;
                if id == 0
                    || !seen.insert(id)
                    || !supported(pin.tool)
                    || pin.x.abs() > 100000.
                    || pin.y.abs() > 100000.
                    || !(100.0..8192.).contains(&pin.w)
                    || !(100.0..8192.).contains(&pin.h)
                {
                    return None;
                }
                let mut r = Self::new(id, pin, &obj["data"], path);
                r.shown = obj["shown"].as_bool().unwrap_or(false);
                if let Some(name) = obj["label"].as_str() {
                    r.label = name.chars().take(52).collect();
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
    pub fn snooze_ui(&mut self, ui: &mut Ui) -> bool {
        if let Body::Journal(j) = &mut self.body {
            j.snooze_ui(ui)
        } else {
            false
        }
    }
    pub fn tick(&mut self, alert: &mut Option<String>, owner: &mut Option<u64>) {
        match &mut self.body {
            Body::Weather(w) => w.poll(),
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
    pub fn ui(&mut self, ui: &mut Ui) {
        let ctx = ui.ctx().clone();
        let p = &mut self.pin;
        if ui.input(|i| i.viewport().close_requested()) {
            self.shown = false;
        }
        crate::widgets::geometry(ui, &mut p.x, &mut p.y, &mut p.w, &mut p.h, p.collapsed);
        CentralPanel::default()
            .frame(Frame::new().inner_margin(9))
            .show(ui, |ui| {
                ui.horizontal(|ui| {
                    crate::widgets::grip(ui, false, false);
                    if ui
                        .button(if p.collapsed {
                            "Развернуть"
                        } else {
                            "Свернуть"
                        })
                        .clicked()
                    {
                        p.collapsed = !p.collapsed;
                    }
                    if matches!(self.body, Body::Studio(_))
                        && ui
                            .button(if self.editor {
                                "Виджет"
                            } else {
                                "Править"
                            })
                            .clicked()
                    {
                        self.editor = !self.editor;
                    }
                    if ui.button("Скрыть").clicked() {
                        self.shown = false;
                    }
                    ui.add(Label::new(&self.label).truncate());
                });
                if !p.collapsed {
                    ui.separator();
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
                        Body::Journal(e) => e.ui(ui, p.tool.kind().unwrap()),
                    }
                    crate::widgets::resize(ui);
                }
            });
        ctx.request_repaint_of(ViewportId::ROOT);
        ctx.request_repaint_after(std::time::Duration::from_secs(1));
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
