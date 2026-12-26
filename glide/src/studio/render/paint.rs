//! Native bounded vector drawing and charts for the desktop renderer.
use super::{details::ink, *};
use chrono::{Days, Local};

fn params(raw: &str, w: f32, h: f32) -> [f32; 4] {
    let v = raw
        .split([',', ' '])
        .filter(|s| !s.is_empty())
        .take(5)
        .map(str::parse::<f32>)
        .collect::<Result<Vec<_>, _>>();
    if let Ok(v) = v
        && v.len() == 4
        && v.iter().all(|x| x.is_finite() && x.abs() <= 10000.)
        && v[2] >= 1.
        && v[3] >= 1.
    {
        return [v[0], v[1], v[2], v[3]];
    }
    [0., 0., w.max(1.), h.max(1.)]
}
fn number_at(s: &Value, k: &str, def: f32) -> f32 {
    bounded(&s[k], def as f64).clamp(-10000., 10000.) as f32
}
fn paint(ui: &Ui, r: Rect, view: [f32; 4], shapes: &[Value]) {
    let [left, top, w, h] = view;
    let (sx, sy) = (r.width() / w, r.height() / h);
    let scale = sx.min(sy);
    let p = ui.painter_at(r);
    for shape in shapes.iter().take(384) {
        let v = |k: &str, def: f32| number_at(shape, k, def);
        let point = |x: f32, y: f32| r.min + vec2((x - left) * sx, (y - top) * sy);
        let xy = point(v("x", 0.), v("y", 0.));
        let center = point(v("cx", v("x", 0.)), v("cy", v("y", 0.)));
        let a = v("opacity", 1.).clamp(0., 1.);
        let col = |key: &str, default: &str| {
            ink(ui, shape[key].as_str().unwrap_or(default)).gamma_multiply(a)
        };
        let sw = (v("strokeWidth", 1.) * scale).clamp(0., 32.);
        let tag = field(shape, "type");
        let line = Stroke::new(
            sw,
            col(
                "stroke",
                if matches!(tag, "line" | "arc") {
                    "default"
                } else {
                    "transparent"
                },
            ),
        );
        let fill = col(
            "fill",
            if tag == "text" {
                "default"
            } else {
                "transparent"
            },
        );
        let radius = (v("r", v("radius", 0.)) * scale).clamp(0., 4096.);
        match tag {
            "line" => {
                p.line_segment(
                    [
                        point(v("x1", 0.), v("y1", 0.)),
                        point(v("x2", 0.), v("y2", 0.)),
                    ],
                    line,
                );
            }
            "rect" => {
                let size = vec2(
                    (v("width", 0.) * sx).clamp(0., 4096.),
                    (v("height", 0.) * sy).clamp(0., 4096.),
                );
                p.rect(
                    Rect::from_min_size(xy, size),
                    (v("rx", v("cornerRadius", 0.)) * scale).clamp(0., 128.),
                    fill,
                    line,
                    StrokeKind::Inside,
                );
            }
            "circle" => {
                p.circle(center, radius, fill, line);
            }
            "arc" => {
                let start = v("startAngle", 0.).to_radians();
                let sweep = v("sweepAngle", 360.).clamp(-360., 360.).to_radians();
                let steps = ((radius * sweep.abs() / 3.) as usize).clamp(3, 180);
                if sweep != 0. && radius > 0. {
                    let points = (0..=steps)
                        .map(|i| {
                            center + Vec2::angled(start + sweep * i as f32 / steps as f32) * radius
                        })
                        .collect();
                    p.add(Shape::line(points, line));
                }
            }
            "text" => {
                let size = (v("fontSize", 13.) * scale).clamp(6., 60.);
                let font = if matches!(field(shape, "fontWeight"), "bold" | "semiBold" | "semibold")
                {
                    bold(size)
                } else {
                    FontId::proportional(size)
                };
                let align = match field(shape, "align") {
                    "start" | "left" => Align2::LEFT_CENTER,
                    "end" | "right" => Align2::RIGHT_CENTER,
                    _ => Align2::CENTER_CENTER,
                };
                let label = field(shape, "text").chars().take(250).collect::<String>();
                p.text(xy, align, label, font, fill);
            }
            _ => {}
        }
    }
}
impl Scene<'_> {
    pub(super) fn canvas(&mut self, ui: &mut Ui, id: &str, n: &Value, env: &Env<'_>) {
        let available = ui.available_width().clamp(1., 1600.);
        let width =
            bounded(&self.run.resolve(env, &n["width"]), available as f64).clamp(1., 1600.) as f32;
        let height = bounded(&self.run.resolve(env, &n["height"]), 140.).clamp(1., 1200.) as f32;
        let view = params(field(n, "viewBox"), width, height);
        let size = vec2(width, height) * (available / width).min(1.);
        let interactive = ["onPointerDown", "onPointerMove", "onPointerUp", "onClick"]
            .iter()
            .any(|k| !n[k].is_null());
        let (area, response) = ui.allocate_exact_size(
            size,
            if interactive {
                Sense::click_and_drag()
            } else {
                Sense::hover()
            },
        );
        let scale = (area.width() / view[2]).min(area.height() / view[3]);
        let rect = if n["stretch"] == "fill" {
            area
        } else {
            Rect::from_center_size(area.center(), vec2(view[2], view[3]) * scale)
        };
        if ui.is_rect_visible(area) {
            let mut shapes = self.values(env, n, "elementsSource");
            if shapes.is_empty() {
                shapes = self.values(env, n, "elements");
            }
            paint(ui, rect, view, &shapes);
        }
        if !interactive || !response.enabled() {
            return;
        }
        let key = response.id.with("press");
        let prev = ui.data(|d| d.get_temp::<Pos2>(key));
        let held = response.is_pointer_button_down_on();
        let cursor = response
            .interact_pointer_pos()
            .or_else(|| ui.input(|i| i.pointer.latest_pos()))
            .or(prev);
        let Some(pos) = cursor else { return };
        let local = (pos - rect.min) / rect.size().max(Vec2::splat(0.001));
        let (nx, ny) = (local.x.clamp(0., 1.), local.y.clamp(0., 1.));
        let coords = [view[0] + nx * view[2], view[1] + ny * view[3], nx, ny];
        let event = if held && prev.is_none() {
            Some(("onPointerDown", "pointerDown"))
        } else if held && prev != Some(pos) {
            Some(("onPointerMove", "pointerMove"))
        } else if !held && prev.is_some() {
            Some(("onPointerUp", "pointerUp"))
        } else if response.clicked() {
            Some(("onClick", "click"))
        } else {
            None
        };
        ui.data_mut(|d| {
            if held {
                d.insert_temp(key, pos);
            } else {
                d.remove::<Pos2>(key);
            }
        });
        if let Some((k, kind)) = event {
            let action = if k == "onPointerUp" && n[k].is_null() && response.clicked() {
                &n["onClick"]
            } else {
                &n[k]
            };
            if !action.is_null() {
                self.run.js.event(id, kind, Some(coords));
                self.fire(env, action);
            }
        }
    }
    pub(super) fn chart(&self, ui: &mut Ui, n: &Value, env: &Env<'_>) {
        let items = self.values(env, n, "items");
        let value_key = n["valueField"].as_str().unwrap_or("value");
        let label_key = n["xField"].as_str().unwrap_or("label");
        let color = ink(ui, n["color"].as_str().unwrap_or("accent"));
        if n["type"] == "HeatmapGrid" {
            let days = bounded(&n["days"], 28.).clamp(1., 366.) as usize;
            let mut series = vec![0f32; days];
            let today = Local::now().date_naive();
            let day_key = n["dateField"].as_str().unwrap_or("date");
            for row in items.iter().take(1024) {
                if let Some(d) = field(row, day_key)
                    .get(..10)
                    .and_then(|s| s.parse::<chrono::NaiveDate>().ok())
                {
                    let i = (today - d).num_days();
                    if i >= 0 && (i as usize) < days {
                        series[i as usize] += number_at(row, value_key, 1.).max(0.);
                    }
                }
            }
            let cap = series.iter().copied().fold(1., f32::max);
            let width = ui.available_width().max(1.);
            let size = (bounded(&n["size"], 13.).clamp(6., 36.) as f32).min(width);
            let cols = ((width + 3.) / (size + 3.)).floor().max(1.) as usize;
            let (rect, _) = ui.allocate_exact_size(
                vec2(width, days.div_ceil(cols) as f32 * (size + 3.)),
                Sense::hover(),
            );
            for (i, y) in series.iter().rev().enumerate() {
                let cell = Rect::from_min_size(
                    rect.min + vec2((i % cols) as f32, (i / cols) as f32) * (size + 3.),
                    Vec2::splat(size),
                );
                ui.painter()
                    .rect_filled(cell, 3, color.gamma_multiply(0.1 + 0.9 * y / cap));
                if ui.rect_contains_pointer(cell) {
                    let day = today - Days::new((days - 1 - i) as u64);
                    ui.interact(cell, ui.scope_id().with(("cell", i)), Sense::hover())
                        .on_hover_text(format!("{} · {y}", day.format("%d.%m.%Y")));
                }
            }
            return;
        }
        for k in ["title", "subtitle"] {
            let s = text(&self.run.resolve(env, &n[k]));
            if !s.is_empty() {
                if k == "title" {
                    ui.strong(s);
                } else {
                    ui.weak(s);
                }
            }
        }
        let samples = items
            .iter()
            .filter_map(|row| {
                number(&row[value_key])
                    .or_else(|| number(row))
                    .map(|y| (text(&row[label_key]), y.clamp(-1e10, 1e10) as f32))
            })
            .take(256)
            .collect::<Vec<_>>();
        if samples.is_empty() {
            ui.weak("Пока нет данных");
            return;
        }
        let max = samples.iter().map(|v| v.1).fold(0., f32::max);
        let min = samples.iter().map(|v| v.1).fold(0., f32::min);
        let size = vec2(
            ui.available_width().max(1.),
            bounded(&n["height"], 110.).clamp(50., 420.) as f32,
        );
        let (r, _) = ui.allocate_exact_size(size, Sense::hover());
        let w = r.width() / samples.len() as f32;
        let base = r.bottom() - 18.;
        let y = |v: f32| base - (v - min) / (max - min).max(f32::EPSILON) * (r.height() - 22.);
        let p = ui.painter_at(r);
        let mut line = vec![];
        if n["showGrid"] == true {
            for i in 0..=3 {
                p.hline(
                    r.x_range(),
                    y(min + (max - min) * i as f32 / 3.),
                    Stroke::new(1., quiet(ui).gamma_multiply(0.17)),
                );
            }
        }
        p.hline(
            r.x_range(),
            y(0.),
            Stroke::new(1., quiet(ui).gamma_multiply(0.45)),
        );
        for (i, (label, v)) in samples.iter().enumerate() {
            let x = r.left() + (i as f32 + 0.5) * w;
            let pt = pos2(x, y(*v));
            if n["chartKind"] == "line" {
                line.push(pt);
                p.circle_filled(pt, 2., color);
            } else {
                p.rect_filled(
                    Rect::from_two_pos(pos2(x - w * 0.32, y(0.)), pos2(x + w * 0.32, y(*v))),
                    3,
                    color,
                );
            }
            if i % ((32. / w).ceil() as usize).max(1) == 0 {
                p.text(
                    pos2(x, base + 3.),
                    Align2::CENTER_TOP,
                    label.chars().take(6).collect::<String>(),
                    FontId::proportional(10.),
                    quiet(ui),
                );
            }
            let cell = Rect::from_center_size(pos2(x, r.center().y), vec2(w, r.height()));
            if ui.rect_contains_pointer(cell) {
                ui.interact(cell, ui.scope_id().with(("point", i)), Sense::hover())
                    .on_hover_text(format!("{label} · {v}{}", field(n, "unit")));
            }
        }
        if line.len() >= 2 {
            p.add(Shape::line(line, Stroke::new(2., color)));
        }
    }
}
