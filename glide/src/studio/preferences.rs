//! Per-recipe preferences. Choices can be expressed as an array or as named
//! definitions. A preference is a scalar, never an implicit host permission.
use super::{
    Result,
    graph::{field, key, list},
    runtime::{Runtime, number, text, truth},
};
use eframe::egui::{self, Ui};
use serde_json::{Value, json};
use std::collections::HashSet;

fn entry(key: &str, raw: &Value) -> Value {
    let mut d = if raw.is_object() {
        raw.clone()
    } else {
        json!({"default":raw})
    };
    d["key"] = key.into();
    if field(&d, "label").is_empty() {
        let label = field(&d, "title");
        d["label"] = Value::from(if label.is_empty() { key } else { label });
    }
    if let Some(options) = d["options"].as_object() {
        d["options"] = Value::Array(
            options
                .iter()
                .map(|(k, v)| json!({"value":k,"label":v}))
                .collect(),
        );
    }
    if field(&d, "type").is_empty() {
        d["type"] = Value::from(if !list(&d, "options").is_empty() {
            "choice"
        } else if d["default"].is_boolean() {
            "toggle"
        } else if d["default"].is_number() {
            "number"
        } else {
            "text"
        });
    }
    if d["default"].is_null() {
        d["default"] = d
            .get("defaultValue")
            .cloned()
            .unwrap_or_else(|| match field(&d, "type") {
                "toggle" | "boolean" => Value::Bool(false),
                "slider" | "number" => d.get("minimum").cloned().unwrap_or(Value::from(0)),
                _ => Value::String(String::new()),
            });
    }
    d
}
pub(super) fn normalize(doc: &mut Value) -> Result<()> {
    let Some(raw) = doc.get("settings") else {
        return Ok(());
    };
    let defs: Vec<_> = if let Some(map) = raw.as_object() {
        map.iter().map(|(k, v)| entry(k, v)).collect()
    } else if let Some(items) = raw.as_array() {
        items.iter().map(|d| entry(field(d, "key"), d)).collect()
    } else {
        return Err("Ожидается список параметров или объект settings".into());
    };
    let mut keys = HashSet::new();
    if defs.len() > 128 {
        return Err("Разрешено до 128 параметров".into());
    }
    for d in &defs {
        let k = field(d, "key");
        if !key(k) || !keys.insert(k) || d["default"].is_object() || d["default"].is_array() {
            return Err("Нужны уникальные ключи и простые значения параметров".into());
        }
        if matches!(
            field(d, "type").to_ascii_lowercase().as_str(),
            "password" | "secret" | "apikey" | "token"
        ) {
            return Err("Секреты нельзя хранить в открытых параметрах".into());
        }
        if let Some(v) = d.get("options")
            && !v.is_null()
            && v.as_array().is_none_or(|o| {
                o.len() > 512
                    || o.iter().any(|x| {
                        x.is_array()
                            || x.is_object()
                                && (!x["value"].is_string()
                                    && !x["value"].is_boolean()
                                    && !x["value"].is_number())
                    })
            })
        {
            return Err("Укажите значения для каждого варианта выбора".into());
        }
    }
    doc["settings"] = Value::Array(defs);
    Ok(())
}
fn bounds(d: &Value) -> (f64, f64, f64) {
    let low = number(&d["minimum"])
        .or_else(|| number(&d["min"]))
        .unwrap_or(-1e9)
        .clamp(-1e12, 1e12);
    let high = number(&d["maximum"])
        .or_else(|| number(&d["max"]))
        .unwrap_or(1e9)
        .clamp(low, 1e12);
    let step = number(&d["step"]).unwrap_or(1.).clamp(1e-6, 1e9);
    (low, high, step)
}
fn select(ui: &mut Ui, def: &Value, prev: &Value) -> Option<Value> {
    let mut next = None;
    let mut label = text(prev);
    for choice in list(def, "options") {
        if choice.get("value").unwrap_or(choice) == prev && choice["label"].is_string() {
            label = text(&choice["label"]);
        }
    }
    egui::ComboBox::from_id_salt("choice")
        .width(ui.available_width().clamp(70., 240.))
        .selected_text(label)
        .show_ui(ui, |ui| {
            for choice in list(def, "options") {
                let value = choice.get("value").unwrap_or(choice);
                let label = choice.get("label").unwrap_or(value);
                if ui.selectable_label(value == prev, text(label)).clicked() {
                    next = Some(value.clone());
                    ui.close();
                }
            }
        });
    next
}

fn module_control(ui: &mut Ui, def: &Value, current: &Value) -> Option<Value> {
    let options = list(def, "options");
    let mut ordered: Vec<(&str, bool)> = Vec::new();
    for token in current.as_str().unwrap_or_default().split(',').take(512) {
        let (id, flag) = token.split_once(':').unwrap_or((token, "1"));
        if options.iter().any(|x| field(x, "value") == id) && !ordered.iter().any(|(k, _)| *k == id)
        {
            ordered.push((id, !matches!(flag, "0" | "false" | "off")));
        }
    }
    for opt in options {
        let id = field(opt, "value");
        if !id.is_empty() && !ordered.iter().any(|(k, _)| *k == id) {
            ordered.push((id, true))
        }
    }
    let mut swap = None;
    let mut changed = false;
    ui.strong(field(def, "label"));
    let count = ordered.len();
    for (i, (key, on)) in ordered.iter_mut().enumerate() {
        let label = options
            .iter()
            .find(|x| field(x, "value") == *key)
            .map(|x| field(x, "label"))
            .unwrap_or(key);
        ui.push_id(*key, |ui| {
            ui.horizontal_wrapped(|ui| {
                if ui
                    .add_enabled(i > 0, egui::Button::new("↑").small())
                    .on_hover_text("Выше")
                    .clicked()
                {
                    swap = Some((i, i - 1));
                }
                if ui
                    .add_enabled(i + 1 < count, egui::Button::new("↓").small())
                    .on_hover_text("Ниже")
                    .clicked()
                {
                    swap = Some((i, i + 1));
                }
                changed |= ui.checkbox(on, label).changed();
            })
        });
    }
    if let Some((a, b)) = swap {
        ordered.swap(a, b);
        changed = true;
    }
    changed.then(|| {
        Value::from(
            ordered
                .iter()
                .map(|(id, on)| format!("{id}:{}", u8::from(*on)))
                .collect::<Vec<_>>()
                .join(","),
        )
    })
}

fn control(ui: &mut Ui, def: &Value, current: &Value) -> Option<Value> {
    let ty = field(def, "type").to_ascii_lowercase();
    let label = field(def, "label");
    match ty.as_str() {
        "modulelist" => module_control(ui, def, current),
        "toggle" | "bool" | "boolean" | "checkbox" | "switch" => {
            let mut checked = truth(current);
            ui.checkbox(&mut checked, label)
                .changed()
                .then_some(Value::Bool(checked))
        }
        "number" | "integer" | "slider" | "numberbox" | "range" => {
            let (min, max, step) = bounds(def);
            let mut v = number(current).unwrap_or_default().clamp(min, max);
            ui.label(label);
            let changed = if matches!(ty.as_str(), "slider" | "range") {
                ui.add(egui::Slider::new(&mut v, min..=max).step_by(step))
                    .changed()
            } else {
                ui.add(egui::DragValue::new(&mut v).speed(step).range(min..=max))
                    .changed()
            };
            changed.then(|| {
                if v.fract() == 0. {
                    Value::from(v as i64)
                } else {
                    Value::from(v)
                }
            })
        }
        _ if !list(def, "options").is_empty() => {
            ui.label(label);
            select(ui, def, current)
        }
        _ => {
            ui.label(label);
            let mut value = text(current);
            let edit = if ty == "textarea" {
                egui::TextEdit::multiline(&mut value).desired_rows(3)
            } else {
                egui::TextEdit::singleline(&mut value)
            };
            let response = ui.add(
                edit.char_limit(2048)
                    .desired_width(ui.available_width())
                    .hint_text(field(def, "placeholder")),
            );
            response.changed().then_some(Value::from(value))
        }
    }
}

impl Runtime {
    pub(super) fn set_preference(&mut self, key: &str, val: Value) -> Result<()> {
        if !super::graph::key(key)
            || val.is_array()
            || val.is_object()
            || val.as_str().is_some_and(|s| s.len() > 16384)
        {
            return Err("Проверьте значение параметра".into());
        }
        if self.settings.get(key) == Some(&val) {
            return Ok(());
        }
        let before = self.settings.insert(key.to_owned(), val);
        if !self.within_quota() {
            if let Some(value) = before {
                self.settings.insert(key.to_owned(), value);
            } else {
                self.settings.remove(key);
            }
            return Err("Настройки не помещаются в данные виджета".into());
        }
        self.invalidate_dates();
        self.edited_setting = Some(key.into());
        Ok(())
    }
    pub(super) fn preferences(&mut self, ui: &mut Ui, doc: &Value) {
        let defs = list(doc, "settings");
        if defs.is_empty() {
            return;
        }
        egui::CollapsingHeader::new("Настройки виджета")
            .id_salt("recipe-preferences")
            .show(ui, |ui| {
                for def in defs {
                    let k = field(def, "key");
                    let prev = self.settings.get(k).unwrap_or(&def["default"]);
                    let change = ui
                        .push_id(k, |ui| {
                            let mut change = control(ui, def, prev);
                            if let Some(s) = def["description"].as_str().filter(|v| !v.is_empty()) {
                                ui.weak(s);
                            }
                            if prev != &def["default"]
                                && ui.small_button("Вернуть исходное значение").clicked()
                            {
                                change = Some(def["default"].clone())
                            }
                            change
                        })
                        .inner;
                    if let Some(next) = change
                        && let Err(e) = self.set_preference(k, next)
                    {
                        self.error = e;
                    }
                }
            });
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn both_setting_shapes_and_choice_ranges() {
        let mut doc = json!({"settings":{"city":{"title":"Город","options":{"Asia/Tokyo":"Токио"},"default":"Asia/Tokyo"},"a":32,"b":false}});
        normalize(&mut doc).unwrap();
        let city = list(&doc, "settings")
            .iter()
            .find(|s| s["key"] == "city")
            .unwrap();
        assert_eq!(city["options"][0]["label"], "Токио");
        assert_eq!(city["label"], "Город");
        let mut run = Runtime::new(&doc);
        assert_eq!(run.settings["a"], 32);
        run.set_preference("a", json!(123)).unwrap();
        assert_eq!(run.edited_setting.as_deref(), Some("a"));
        assert_eq!(run.merged(&doc).settings["a"], 123);
        assert!(run.set_preference("a", json!({})).is_err());
        assert_eq!(bounds(&json!({"min":4,"max":1,"step":-1})), (4., 4., 1e-6));
        for mut invalid in [
            json!({"settings":[{"key":"a"},{"key":"a"}]}),
            json!({"settings":{"test":{"type":"secret"}}}),
            json!({"settings":{"test":{"options":[{}]}}}),
        ] {
            assert!(normalize(&mut invalid).is_err());
        }
    }
}
