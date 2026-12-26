mod dates;
mod details;
mod layout;
mod paint;
use super::{
    Draft,
    graph::{field, list},
    runtime::{Env, Runtime, number, state_key, text, truth},
};
use crate::style::*;
use eframe::egui::*;
use serde_json::Value;
use std::time::Duration;

struct Scene<'a> {
    doc: &'a Value,
    run: &'a mut Runtime,
    remaining: usize,
    live: bool,
}

pub(super) fn display(ui: &mut Ui, draft: &mut Draft, live: bool) {
    let doc = &draft.manifest;
    draft
        .run
        .sources
        .refresh_with_settings(doc, &draft.run.settings);
    if let Err(e) = draft
        .run
        .bin
        .frame(ui, live, &draft.instance, &mut draft.run.sources.values)
    {
        draft.run.error = e.to_string();
    }
    draft.run.draw_timer(doc, live);
    draft.run.offer_host(ui, doc, live);
    let previous = draft.run.inputs.revision();
    let resolved = draft.run.bind_addresses(doc);
    draft
        .run
        .inputs
        .show(ui, resolved.as_ref().unwrap_or(doc), live);
    if previous != draft.run.inputs.revision() {
        draft.run.invalidate_dates();
    }
    let ready = draft.run.script_controls(ui, doc, live);
    draft.run.inference_ui(ui, doc, ready);
    draft.run.pick_ui(ui, doc, ready);
    ui.add_enabled_ui(ready, |ui| draft.run.preferences(ui, doc));
    if list(doc, "sources")
        .iter()
        .any(|s| s["type"] == "countdown")
    {
        ui.add_enabled_ui(ready, |ui| draft.run.countdown_ui(ui, doc));
    }
    if !list(doc, "sources").is_empty() {
        ui.ctx().request_repaint_after(Duration::from_secs(1));
    }
    let mut scene = Scene {
        doc,
        run: &mut draft.run,
        remaining: 512,
        live,
    };
    ui.spacing_mut().item_spacing = vec2(7., 7.);
    if !scene.run.error.is_empty() {
        ui.horizontal_wrapped(|ui| {
            ui.colored_label(ui.visuals().error_fg_color, &scene.run.error);
            if glyph(ui, CLOSED, "Скрыть сообщение").clicked() {
                scene.run.error.clear();
            }
        });
    }
    let popup = &doc["popovers"][&scene.run.popover];
    let root = if popup.is_object() {
        ui.horizontal(|ui| {
            if glyph(ui, "\u{e72b}", "Назад").clicked() {
                scene.run.popover.clear();
            }
            title(ui, field(popup, "title"));
        });
        field(popup, "root")
    } else {
        field(doc, "root")
    };
    ui.add_enabled_ui(ready, |ui| scene.node(ui, root, &Value::Null));
    if scene.run.js.enabled {
        ui.ctx().request_repaint_after(Duration::from_millis(150));
    }
    if scene.remaining == 0 {
        caption(ui, "Достигнут лимит элементов за кадр");
    }
}

fn tone(ui: &Ui, name: &str) -> Color32 {
    let dark = ui.visuals().dark_mode;
    match name {
        "accent" | "blue" | "cyan" => accent(ui),
        "muted" | "secondary" | "subtle" => quiet(ui),
        "warning" => {
            if dark {
                Color32::from_rgb(255, 191, 121)
            } else {
                Color32::from_rgb(147, 80, 13)
            }
        }
        "success" | "emerald" => {
            if dark {
                Color32::from_rgb(110, 213, 171)
            } else {
                Color32::from_rgb(17, 114, 81)
            }
        }
        "danger" => ui.visuals().error_fg_color,
        _ => ui.visuals().text_color(),
    }
}
fn icon(name: &str) -> &str {
    match name {
        "add" | "plus" => ADD,
        "minus" | "remove" => "\u{e738}",
        "delete" => "\u{e74d}",
        "settings" => PREFS,
        "edit" => "\u{e70f}",
        "refresh" | "reset" => "\u{e72c}",
        "play" => "\u{e768}",
        "pause" => "\u{e769}",
        "check" | "done" => "\u{e73e}",
        "clock" => "\u{e823}",
        _ => name,
    }
}
fn collection(n: &Value) -> &str {
    let name = ["collection", "items"]
        .into_iter()
        .map(|k| field(n, k))
        .find(|s| !s.is_empty())
        .unwrap_or_default();
    name.strip_prefix("${")
        .and_then(|s| s.strip_suffix('}'))
        .unwrap_or(name)
}
fn bounded(v: &Value, default: f64) -> f64 {
    number(v).unwrap_or(default).clamp(-1e12, 1e12)
}
fn gauge(ui: &mut Ui, fraction: f32, color: Color32) {
    let (rect, _) = ui.allocate_exact_size(Vec2::splat(94.), Sense::hover());
    let center = rect.center();
    ui.painter()
        .circle_stroke(center, 40., Stroke::new(7., well(ui)));
    if fraction > 0. {
        let arc = (0..=80)
            .map(|i| {
                let angle = std::f32::consts::TAU * (i as f32 / 80. * fraction - 0.25);
                center + Vec2::angled(angle) * 40.
            })
            .collect::<Vec<_>>();
        ui.painter().add(Shape::line(arc, Stroke::new(7., color)));
    }
    ui.painter().text(
        center,
        Align2::CENTER_CENTER,
        format!("{:.0}%", fraction * 100.),
        bold(18.),
        color,
    );
}
impl Scene<'_> {
    fn children(&mut self, ui: &mut Ui, n: &Value, item: &Value) {
        for (i, id) in list(n, "children")
            .iter()
            .chain(list(n, "hoverActions"))
            .enumerate()
        {
            if self.remaining == 0 {
                break;
            }
            ui.push_id(i, |ui| self.node(ui, id.as_str().unwrap_or_default(), item));
        }
    }

    fn fire(&mut self, env: &Env<'_>, actions: &Value) {
        if let Err(e) = self.run.dispatch(env, actions) {
            self.run.error = e;
        } else {
            self.run.error.clear();
        }
    }

    fn node(&mut self, ui: &mut Ui, id: &str, item: &Value) {
        if self.remaining == 0 {
            return;
        }
        self.remaining -= 1;
        let doc = self.doc;
        let n = &doc["elements"][id];
        let env = Env {
            doc,
            item,
            value: &Value::Null,
        };
        if !self.run.allows(&env, &n["when"]) {
            return;
        }
        let get = |k: &str| self.run.resolve(&env, &n[k]);
        let s = |k: &str| text(&get(k));
        let ty = field(n, "type");
        let label = ["text", "title", "label", "placeholder"]
            .into_iter()
            .map(s)
            .find(|s| !s.is_empty())
            .unwrap_or_default();
        let bind = state_key(field(n, "bind"));
        let pref = bind
            .strip_prefix("$settings.")
            .or_else(|| bind.strip_prefix("settings."));
        let current = match pref {
            Some(k) => self.run.settings.get(k),
            None => self.run.visible_state(bind),
        }
        .cloned()
        .unwrap_or_else(|| get("value"));
        let color = tone(ui, &s("color"));
        let mut clicked = false;
        let mut changed = None;
        let mut submitted = false;
        match ty {
            "InfoBar" => details::info(ui, id, n, &s("title"), &s("text")),
            "InfoBadge" => {
                let value = s("value");
                Frame::new()
                    .inner_margin(Margin::symmetric(7, 3))
                    .corner_radius(12)
                    .fill(tint(ui))
                    .show(ui, |ui| {
                        ui.label(RichText::new(value).font(bold(12.)));
                    });
            }
            "DropDownButton" => self.menu(ui, &env, id, n, &label),
            "RichText" => self.rich(ui, &env, n, &label),
            "CalendarGrid" | "DatePicker" => {
                let fallback = get("value");
                changed = self.date_control(ui, id, n, &current, &fallback);
            }
            "Canvas" => self.canvas(ui, id, n, &env),
            "Chart" | "HeatmapGrid" => self.chart(ui, n, &env),
            "RecycleBin" => {
                if let Err(e) = self
                    .run
                    .bin
                    .show(ui, self.live, &mut self.run.sources.values)
                {
                    self.run.error = e;
                }
            }
            "Grid" => self.grid(ui, n, item),
            "Tabs" => changed = self.tabs(ui, n, item, &current),
            "ModuleStack" => self.modules(ui, n, item, &current),
            "ZStack" => self.overlay(ui, n, item),
            "Wrap" | "Stack" | "Scroll" | "AdaptiveRow" | "Card" | "Expander" => {
                let horizontal =
                    matches!(ty, "Wrap" | "AdaptiveRow") || field(n, "orientation") == "horizontal";
                let gap = bounded(&get("spacing"), 7.).clamp(0., 28.) as f32;
                ui.spacing_mut().item_spacing = Vec2::splat(gap);
                if ty == "Card" {
                    let response = Frame::new()
                        .corner_radius(14)
                        .inner_margin(12)
                        .fill(if s("tone") == "accent" {
                            tint(ui)
                        } else {
                            well(ui)
                        })
                        .show(ui, |ui| {
                            ui.set_min_width(ui.available_width().max(0.));
                            self.children(ui, n, item);
                        })
                        .response;
                    if !n["onClick"].is_null() {
                        clicked = response.interact(Sense::click()).clicked();
                    }
                } else if ty == "Expander" {
                    ui.collapsing(label, |ui| self.children(ui, n, item));
                } else if horizontal {
                    ui.horizontal_wrapped(|ui| self.children(ui, n, item));
                } else {
                    ui.vertical(|ui| self.children(ui, n, item));
                }
            }
            "Text" | "Caption" | "CodeBlock" | "EmptyState" => {
                let style = field(n, "style");
                let font = match style {
                    "hero" => bold(32.),
                    "title" => bold(20.),
                    "subtitle" => bold(16.),
                    "bodyStrong" => bold(14.),
                    "mono" => FontId::monospace(14.),
                    "caption" => FontId::proportional(12.),
                    _ if ty == "CodeBlock" => FontId::monospace(13.),
                    _ => FontId::proportional(14.),
                };
                let mut r = RichText::new(label).font(font);
                if let Some(size) = number(&get("fontSize")) {
                    r = r.size(size.clamp(10., 48.) as f32);
                }
                if ty == "Caption" || style == "caption" {
                    r = r.color(quiet(ui));
                } else {
                    r = r.color(color);
                }
                let interactive = n.get("onClick").is_some();
                clicked = ui
                    .add(Label::new(r).wrap().sense(if interactive {
                        Sense::click()
                    } else {
                        Sense::hover()
                    }))
                    .clicked();
                if ty == "EmptyState" {
                    caption(ui, &s("subtitle"));
                }
            }
            "Badge" => {
                let c = tone(ui, &s("tone"));
                Frame::new()
                    .inner_margin(Margin::symmetric(9, 4))
                    .corner_radius(9)
                    .fill(c.gamma_multiply(0.12))
                    .show(ui, |ui| {
                        ui.label(RichText::new(label).font(bold(12.)).color(c));
                    });
            }
            "Icon" => {
                ui.label(
                    RichText::new(icon(&s("icon")))
                        .font(symbols(18.))
                        .color(color),
                );
            }
            "Button" | "IconButton" => {
                let label = if ty == "IconButton" || label.is_empty() {
                    RichText::new(icon(&s("icon"))).font(symbols(15.))
                } else {
                    RichText::new(label).font(bold(13.))
                };
                let button = if matches!(field(n, "variant"), "accent" | "primary")
                    || s("tone") == "accent"
                {
                    Button::new(label.color(on_accent(ui))).fill(accent(ui))
                } else {
                    Button::new(label)
                };
                let mut res = ui.add_enabled(self.run.allows(&env, &n["enabled"]), button.wrap());
                let tip = s("tooltip");
                if !tip.is_empty() {
                    res = res.on_hover_text(tip);
                }
                clicked = res.clicked();
            }
            "Input" | "TextArea" => {
                let mut value = text(&current);
                let edit = if ty == "Input" {
                    TextEdit::singleline(&mut value)
                } else {
                    TextEdit::multiline(&mut value).desired_rows(3)
                };
                let response = ui.add(
                    edit.hint_text(label)
                        .char_limit(if ty == "TextArea" { 16384 } else { 4096 })
                        .desired_width(ui.available_width().max(48.)),
                );
                if response.changed() {
                    changed = Some(Value::from(value));
                }
                submitted = ty == "Input"
                    && response.lost_focus()
                    && ui.input(|i| i.key_pressed(Key::Enter));
            }
            "Slider" | "NumberBox" => {
                let min = bounded(&get("min"), if ty == "Slider" { 0. } else { -1e9 });
                let max = bounded(&get("max"), if ty == "Slider" { 100. } else { 1e9 }).max(min);
                let step = bounded(&get("step"), 1.).clamp(0.000001, 1e9);
                let mut value = bounded(&current, min).clamp(min, max);
                ui.spacing_mut().slider_width = (ui.available_width() - 128.).clamp(36., 280.);
                let res = if ty == "Slider" {
                    ui.add(Slider::new(&mut value, min..=max).text(label).step_by(step))
                } else {
                    ui.horizontal_wrapped(|ui| {
                        if !label.is_empty() {
                            ui.label(label);
                        }
                        ui.add(DragValue::new(&mut value).range(min..=max).speed(step))
                    })
                    .inner
                };
                if res.changed() {
                    changed = Some(Value::from(value));
                }
            }
            "Toggle" | "CheckBox" | "ControlTile" => {
                let mut checked = truth(&current);
                let res = ui.checkbox(&mut checked, label);
                changed = res.changed().then_some(Value::Bool(checked));
                clicked = res.clicked();
            }
            "Segmented" | "RadioGroup" | "Select" => {
                let mut options = |ui: &mut Ui| {
                    for option in list(n, "options") {
                        let value = self
                            .run
                            .resolve(&env, option.get("value").unwrap_or(option));
                        let display = text(
                            &self
                                .run
                                .resolve(&env, option.get("label").unwrap_or(&value)),
                        );
                        if ui.selectable_label(current == value, display).clicked() {
                            changed = Some(value);
                            if ty == "Select" {
                                ui.close();
                            }
                        }
                    }
                };
                if ty == "Select" {
                    ComboBox::from_id_salt(id)
                        .selected_text(text(&current))
                        .show_ui(ui, options);
                } else {
                    ui.horizontal_wrapped(|ui| options(ui));
                }
            }
            "ProgressBar" | "ProgressRow" | "RingGauge" | "ProgressRing" | "StatCard"
            | "KeyValueRow" => {
                let value = get("value");
                let progress = get("progress");
                let amount = bounded(
                    if progress.is_null() {
                        &value
                    } else {
                        &progress
                    },
                    0.,
                );
                let max = bounded(&get("max"), 100.).max(0.000001);
                let frac = (amount / max).clamp(0., 1.) as f32;
                let c = if field(n, "color").is_empty() {
                    accent(ui)
                } else {
                    color
                };
                if ty == "KeyValueRow" {
                    ui.horizontal_wrapped(|ui| {
                        caption(ui, &label);
                        ui.label(RichText::new(text(&value)).font(bold(14.)));
                    });
                } else {
                    if !label.is_empty() {
                        caption(ui, &label);
                    }
                    if ty == "StatCard" {
                        ui.label(RichText::new(text(&value)).font(bold(25.)).color(c));
                    }
                    if matches!(ty, "RingGauge" | "ProgressRing") {
                        gauge(ui, frac, c);
                    } else if ty != "StatCard" || !progress.is_null() {
                        ui.add(
                            ProgressBar::new(frac)
                                .fill(c)
                                .desired_height(12.)
                                .corner_radius(6),
                        );
                    }
                    if !s("subtitle").is_empty() {
                        caption(ui, &s("subtitle"));
                    }
                }
            }
            "Divider" => {
                ui.separator();
            }
            "Spacer" => ui.add_space(bounded(&get("height"), 8.).clamp(0., 80.) as f32),
            "Table" => super::table::Table {
                doc,
                node: n,
                id,
                key: collection(n),
                live: self.live,
            }
            .show(ui, self.run, &mut self.remaining),
            "List" | "ItemsWrap" | "ItemsGrid" | "BarList" | "Sparkline" => {
                let mut rows = self.values(&env, n, "items");
                rows.truncate(bounded(&get("maxItems"), 500.).clamp(1., 500.) as usize);
                if ty == "Sparkline" || ty == "BarList" {
                    let mut samples = rows
                        .iter()
                        .filter_map(|r| number(&r[field(n, "valueField")]))
                        .collect::<Vec<_>>();
                    if samples.is_empty() {
                        let raw = field(n, "sparkline");
                        samples = self
                            .run
                            .sources
                            .get(raw)
                            .map(text)
                            .unwrap_or_else(|| s("sparkline"))
                            .split(',')
                            .filter_map(|s| s.trim().parse::<f64>().ok())
                            .filter(|x| x.is_finite())
                            .take(500)
                            .collect();
                    }
                    let high = samples.iter().copied().fold(1., f64::max);
                    if ty == "BarList" {
                        for (r, v) in rows.iter().zip(samples).take(30) {
                            ui.add(
                                ProgressBar::new((v / high).clamp(0., 1.) as f32)
                                    .text(text(&r[field(n, "titleField")])),
                            );
                        }
                    } else if samples.len() >= 2 {
                        let (r, _) = ui.allocate_exact_size(
                            vec2(ui.available_width().max(20.), 50.),
                            Sense::hover(),
                        );
                        let lines = samples
                            .iter()
                            .enumerate()
                            .map(|(i, v)| {
                                pos2(
                                    r.left() + r.width() * i as f32 / (samples.len() - 1) as f32,
                                    r.bottom() - r.height() * (v / high).clamp(0., 1.) as f32,
                                )
                            })
                            .collect::<Vec<_>>();
                        ui.painter()
                            .add(Shape::line(lines, Stroke::new(2., accent(ui))));
                    }
                } else {
                    if rows.is_empty() {
                        caption(ui, &s("emptyText"));
                    }
                    let mut draw = |ui: &mut Ui| {
                        for (idx, row) in rows.iter().enumerate() {
                            if self.remaining == 0 {
                                break;
                            }
                            ui.push_id((id, idx), |ui| {
                                if field(n, "itemTemplate").is_empty() {
                                    ui.label(field(row, "title"));
                                } else {
                                    self.node(ui, field(n, "itemTemplate"), row);
                                }
                            });
                        }
                    };
                    if ty == "List" {
                        draw(ui);
                    } else {
                        ui.horizontal_wrapped(draw);
                    }
                }
            }
            _ => {}
        }
        if clicked {
            if !field(n, "popover").is_empty() {
                self.run.popover = field(n, "popover").to_owned();
            }
            self.run.js.event(id, "click", None);
            self.fire(&env, &n["onClick"]);
        }
        if let Some(value) = changed {
            if let Some(key) = pref {
                if let Err(e) = self.run.set_preference(key, value.clone()) {
                    self.run.error = e;
                    return;
                }
            } else if !bind.is_empty() {
                if self.run.inputs.state(bind).is_some() {
                    self.run.error = "Поле источника доступно только для чтения".into();
                    return;
                }
                let old = self.run.state.insert(bind.to_owned(), value.clone());
                if !self.run.within_quota() {
                    if let Some(prev) = old {
                        self.run.state.insert(bind.to_owned(), prev);
                    } else {
                        self.run.state.remove(bind);
                    }
                    self.run.error = "Данные виджета занимают больше 512 КБ".into();
                    return;
                }
            }
            self.run.js.event(id, "change", None);
            self.fire(
                &Env {
                    doc,
                    item,
                    value: &value,
                },
                &n["onChange"],
            );
        }
        if submitted {
            self.run.js.event(id, "submit", None);
            self.fire(&env, &n["onSubmit"]);
        }
    }
}
