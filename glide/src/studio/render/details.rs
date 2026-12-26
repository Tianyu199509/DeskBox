use super::*;

pub(super) fn ink(ui: &Ui, name: &str) -> Color32 {
    if name == "transparent" {
        return Color32::TRANSPARENT;
    }
    if let Some(hex) = name.strip_prefix('#')
        && hex.is_ascii()
        && let Ok(n) = u32::from_str_radix(hex, 16)
    {
        match hex.len() {
            6 | 8 => {
                return Color32::from_rgba_unmultiplied(
                    (n >> 16) as u8,
                    (n >> 8) as u8,
                    n as u8,
                    if hex.len() == 8 { (n >> 24) as u8 } else { 255 },
                );
            }
            3 => {
                return Color32::from_rgb(
                    ((n >> 8) & 15) as u8 * 17,
                    ((n >> 4) & 15) as u8 * 17,
                    (n & 15) as u8 * 17,
                );
            }
            _ => {}
        }
    }
    tone(ui, name)
}

impl Scene<'_> {
    pub(super) fn values(&self, env: &Env<'_>, n: &Value, k: &str) -> Vec<Value> {
        let raw = &n[k];
        let value = if raw.is_array() {
            raw.clone()
        } else {
            self.run.resolve(env, raw)
        };
        match value {
            Value::Array(v) => v,
            Value::String(s) if s.len() <= 131072 && s.trim_start().starts_with('[') => {
                serde_json::from_str(&s).unwrap_or_default()
            }
            _ if k == "items" && !collection(n).is_empty() => {
                self.run.records(collection(n)).to_vec()
            }
            _ => vec![],
        }
    }
    pub(super) fn rich(&self, ui: &mut Ui, env: &Env<'_>, n: &Value, fallback: &str) {
        let mut runs = self.values(env, n, "items");
        if runs.is_empty() {
            runs = self.values(env, n, "spans");
        }
        let mut job = eframe::egui::text::LayoutJob::default();
        for row in runs.iter().take(256) {
            let s = if row.is_string() {
                text(row)
            } else {
                text(&row["text"])
            };
            if s.is_empty() || job.text.len() + s.len() > 32768 {
                continue;
            }
            let size = bounded(&row["fontSize"], 14.).clamp(9., 48.) as f32;
            let font_id =
                if truth(&row["bold"]) || matches!(field(row, "fontWeight"), "bold" | "semibold") {
                    bold(size)
                } else {
                    FontId::proportional(size)
                };
            let color = ink(ui, field(row, "color"));
            let bg = field(row, "background");
            job.append(
                &s,
                0.,
                TextFormat {
                    font_id,
                    color,
                    background: if bg.is_empty() {
                        Color32::TRANSPARENT
                    } else {
                        ink(ui, bg)
                    },
                    italics: truth(&row["italic"]),
                    strikethrough: if truth(&row["strikethrough"]) || truth(&row["strike"]) {
                        Stroke::new(1., color)
                    } else {
                        Stroke::NONE
                    },
                    ..Default::default()
                },
            );
        }
        if job.text.is_empty() {
            ui.add(Label::new(fallback).wrap());
        } else {
            ui.add(Label::new(job).wrap());
        }
    }
    pub(super) fn menu(&mut self, ui: &mut Ui, env: &Env<'_>, id: &str, n: &Value, label: &str) {
        let mut chosen = None;
        ui.menu_button(label, |ui| {
            ui.set_max_width(260.);
            ScrollArea::vertical().max_height(340.).show(ui, |ui| {
                for option in list(n, "menuItems") {
                    if option["separator"] == true {
                        ui.separator();
                        continue;
                    }
                    if !self.run.allows(env, &option["when"]) {
                        continue;
                    }
                    let text = text(&self.run.resolve(env, &option["label"]));
                    if ui
                        .add_enabled(
                            self.run.allows(env, &option["enabled"]),
                            Button::new(text).wrap(),
                        )
                        .clicked()
                    {
                        chosen = Some(&option["onClick"]);
                        ui.close();
                    }
                }
            });
        });
        if let Some(action) = chosen {
            self.run.js.event(id, "click", None);
            self.fire(env, action);
        }
    }
}
pub(super) fn info(ui: &mut Ui, id: &str, n: &Value, title: &str, body: &str) {
    let key = ui.make_persistent_id(("notice", id, title, body));
    if ui.data(|m| m.get_temp::<bool>(key).unwrap_or(false)) {
        return;
    }
    let color = match field(n, "severity") {
        "error" => tone(ui, "danger"),
        "warning" => tone(ui, "warning"),
        "success" => tone(ui, "success"),
        _ => accent(ui),
    };
    Frame::new()
        .inner_margin(9)
        .corner_radius(10)
        .fill(color.gamma_multiply(0.09))
        .show(ui, |ui| {
            ui.horizontal_wrapped(|ui| {
                if !title.is_empty() {
                    ui.label(RichText::new(title).font(bold(14.)).color(color));
                }
                if n["isClosable"] == true && glyph(ui, CLOSED, "Закрыть").clicked() {
                    ui.data_mut(|m| m.insert_temp(key, true));
                }
            });
            if !body.is_empty() {
                ui.add(Label::new(body).wrap());
            }
        });
}
