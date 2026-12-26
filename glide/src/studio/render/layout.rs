//! Small, bounded layout primitives. Rectangles never inherit an infinite
//! scroll height or an untrusted numeric track size.
use super::*;
use std::collections::{BTreeMap, HashSet};

#[derive(Clone, Copy, Debug)]
struct Track {
    fixed: f32,
    weight: f32,
}
fn tracks(raw: &str) -> Vec<Track> {
    let tokens = raw.split([',', ';']).map(str::trim).take(12);
    tokens
        .map(|s| {
            let n = |s: &str| {
                s.trim()
                    .parse::<f32>()
                    .ok()
                    .filter(|n| n.is_finite() && *n > 0.)
                    .map(|n| n.clamp(0.1, 4096.))
            };
            if let Some(w) = s.strip_suffix('*') {
                Track {
                    fixed: 0.,
                    weight: n(w).unwrap_or(1.),
                }
            } else if let Some(size) = n(s.trim_end_matches("px")) {
                Track {
                    fixed: size,
                    weight: 0.,
                }
            } else {
                Track {
                    fixed: 0.,
                    weight: 1.,
                }
            }
        })
        .collect()
}
fn widths(columns: &str, width: f32, gap: f32) -> Vec<f32> {
    let tracks = tracks(columns);
    let available = (width - gap * (tracks.len() - 1) as f32).max(1.);
    let minimum = (available / tracks.len() as f32).min(18.);
    let base = tracks.iter().map(|t| t.fixed.max(minimum)).sum::<f32>();
    let weight = tracks.iter().map(|t| t.weight).sum::<f32>();
    tracks
        .iter()
        .map(|t| {
            if available < base {
                minimum
                    + (t.fixed - minimum).max(0.)
                        * (available - tracks.len() as f32 * minimum).max(0.)
                        / (base - minimum * tracks.len() as f32).max(0.1)
            } else {
                t.fixed.max(minimum) + (available - base) * t.weight / weight.max(0.1)
            }
        })
        .collect()
}
#[derive(Debug)]
struct Entry<'a> {
    id: &'a str,
    col: usize,
    span: usize,
    rows: usize,
}
fn plan<'a>(doc: &'a Value, items: &'a [Value], cols: usize) -> BTreeMap<usize, Vec<Entry<'a>>> {
    let mut occupied = HashSet::new();
    let mut plan = BTreeMap::<usize, Vec<Entry<'a>>>::new();
    let mut cursor = 0;
    for name in items.iter().take(256).filter_map(Value::as_str) {
        let e = &doc["elements"][name];
        let pos = |key: &str| e[key].as_u64().map(|v| v.min(255) as usize);
        let span = pos("columnSpan")
            .or_else(|| pos("colSpan"))
            .unwrap_or(1)
            .clamp(1, cols);
        let rows = pos("rowSpan").unwrap_or(1).clamp(1, 16);
        let column = pos("column")
            .or_else(|| pos("col"))
            .map(|v| v.min(cols - span));
        let start = pos("row")
            .map(|n| n * cols)
            .unwrap_or_else(|| if column.is_some() { 0 } else { cursor });
        let Some(i) = (start..256 * cols).find(|i| {
            let x = i % cols;
            let y = i / cols;
            column.is_none_or(|c| x == c)
                && x + span <= cols
                && (y..y + rows).all(|r| (x..x + span).all(|c| !occupied.contains(&(r, c))))
        }) else {
            continue;
        };
        let (row, col) = (i / cols, i % cols);
        for r in row..row + rows {
            for c in col..col + span {
                occupied.insert((r, c));
            }
        }
        plan.entry(row).or_default().push(Entry {
            id: name,
            col,
            span,
            rows,
        });
        cursor = i + span;
    }
    plan
}
fn order<'a>(doc: &'a Value, n: &'a Value, spec: &str) -> Vec<&'a str> {
    let children = list(n, "children");
    let mut out = vec![];
    let mut seen = HashSet::new();
    for pair in spec.split(',').take(256) {
        let (name, flag) = pair.trim().split_once(':').unwrap_or((pair.trim(), "1"));
        if name.is_empty() {
            continue;
        }
        if let Some(id) = children
            .iter()
            .filter_map(Value::as_str)
            .find(|&k| name == k || field(&doc["elements"][k], "id") == name)
            && seen.insert(id)
            && !matches!(flag.trim(), "0" | "false" | "off")
        {
            out.push(id);
        }
    }
    out.extend(
        children
            .iter()
            .filter_map(Value::as_str)
            .filter(|id| !seen.contains(id)),
    );
    out
}
impl Scene<'_> {
    pub(super) fn modules(&mut self, ui: &mut Ui, n: &Value, item: &Value, selected: &Value) {
        let doc = self.doc;
        let order = order(doc, n, &text(selected));
        for id in order {
            ui.push_id(id, |ui| self.node(ui, id, item));
        }
    }
    pub(super) fn tabs(
        &mut self,
        ui: &mut Ui,
        n: &Value,
        item: &Value,
        current: &Value,
    ) -> Option<Value> {
        let doc = self.doc;
        let env = Env {
            doc,
            item,
            value: &Value::Null,
        };
        let ids = list(n, "children")
            .iter()
            .filter_map(Value::as_str)
            .filter(|k| self.run.allows(&env, &doc["elements"][k]["when"]))
            .collect::<Vec<_>>();
        let mut active = ids
            .iter()
            .position(|id| {
                *current == *id || doc["elements"][id]["id"] == *current && !current.is_null()
            })
            .unwrap_or(0);
        let mut change = None;
        ui.horizontal_wrapped(|ui| {
            for (idx, &id) in ids.iter().enumerate() {
                let child = &doc["elements"][id];
                let label = ["tabLabel", "title", "label"]
                    .iter()
                    .map(|k| text(&self.run.resolve(&env, &child[k])))
                    .find(|s| !s.is_empty())
                    .unwrap_or_else(|| id.into());
                if ui.selectable_label(idx == active, label).clicked() {
                    active = idx;
                    change = Some(Value::from(id));
                }
            }
        });
        if let Some(id) = ids.get(active) {
            ui.push_id(id, |ui| self.node(ui, id, item));
        }
        change
    }
    pub(super) fn overlay(&mut self, ui: &mut Ui, n: &Value, item: &Value) {
        let env = Env {
            doc: self.doc,
            item,
            value: &Value::Null,
        };
        let width = (bounded(
            &self.run.resolve(&env, &n["width"]),
            ui.available_width() as f64,
        )
        .clamp(12., 1400.) as f32)
            .min(ui.available_width().max(1.));
        let height = bounded(&self.run.resolve(&env, &n["height"]), 140.).clamp(12., 1000.) as f32;
        let (full, _) = ui.allocate_exact_size(
            vec2(ui.available_width().clamp(1., 2000.), height),
            Sense::hover(),
        );
        let rect = Rect::from_center_size(full.center(), vec2(width, height));
        for (i, id) in list(n, "children")
            .iter()
            .filter_map(Value::as_str)
            .enumerate()
        {
            let mut child = ui.new_child(
                UiBuilder::new()
                    .id_salt(("layer", i))
                    .max_rect(rect)
                    .layout(Layout::top_down(Align::Center)),
            );
            child.set_clip_rect(rect.intersect(ui.clip_rect()));
            self.node(&mut child, id, item);
        }
    }
    pub(super) fn grid(&mut self, ui: &mut Ui, n: &Value, item: &Value) {
        let doc = self.doc;
        let available = ui.available_width().clamp(1., 4096.);
        let gap = bounded(&n["columnSpacing"], bounded(&n["spacing"], 6.)).clamp(0., 24.) as f32;
        let vertical = bounded(&n["rowSpacing"], bounded(&n["spacing"], 6.)).clamp(0., 24.) as f32;
        let sizes = widths(field(n, "columns"), available, gap);
        let row_sizes = tracks(field(n, "rows"));
        let plan = plan(doc, list(n, "children"), sizes.len());
        let start = ui.cursor().min;
        let mut top = start.y;
        let mut bottom = top;
        let mut spans = Vec::<(usize, f32)>::new();
        for (row, entries) in plan {
            for (end, limit) in &spans {
                if *end <= row {
                    top = top.max(*limit + vertical);
                }
            }
            let mut next = top + row_sizes.get(row).map_or(0., |t| t.fixed.min(1024.));
            for e in entries {
                if self.remaining == 0 {
                    break;
                }
                let left = start.x + sizes[..e.col].iter().sum::<f32>() + gap * e.col as f32;
                let w =
                    sizes[e.col..e.col + e.span].iter().sum::<f32>() + gap * (e.span - 1) as f32;
                let r = Rect::from_min_size(pos2(left, top), vec2(w.max(1.), 4096.));
                let mut child = ui.new_child(
                    UiBuilder::new()
                        .id_salt((row, e.col))
                        .max_rect(r)
                        .layout(Layout::top_down(Align::Min)),
                );
                child.set_clip_rect(r.expand(1.).intersect(ui.clip_rect()));
                child.set_max_width(w.max(1.));
                self.node(&mut child, e.id, item);
                let end = child.min_rect().bottom().clamp(top, top + 4096.);
                if e.rows == 1 {
                    next = next.max(end)
                } else {
                    spans.push((row + e.rows, end));
                }
                bottom = bottom.max(end);
            }
            bottom = bottom.max(next);
            if next > top {
                top = next + vertical;
            }
        }
        ui.advance_cursor_after_rect(Rect::from_min_max(start, pos2(start.x + available, bottom)));
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;
    #[test]
    fn bounded_widths_and_span_placement() {
        for raw in ["0,auto,NaN,inf,1e90,2*", "50,*,2*", "*,auto,50", "*"] {
            let sizes = widths(raw, 312., 4.);
            assert!(sizes.iter().all(|x| x.is_finite() && *x > 0.));
            assert!(sizes.iter().sum::<f32>() + 4. * (sizes.len() - 1) as f32 <= 312.01);
        }
        let d = json!({"elements":{"a":{"columnSpan":2},"b":{"column":1},"c":{"column":0,"rowSpan":2},"d":{}}});
        let items = json!(["a", "b", "c", "d"]);
        let rows = plan(&d, items.as_array().unwrap(), 2);
        assert_eq!(rows[&0][0].span, 2);
        assert_eq!(rows[&1][0].id, "b");
        assert_eq!(rows[&2][0].col, 1);
    }
    #[test]
    fn modules_aliases_order_and_disable() {
        let d = json!({"elements":{"hero":{},"secondary":{"id":"list"},"work":{}}});
        assert_eq!(
            order(
                &d,
                &json!({"children":["hero","secondary","work"]}),
                "list:1,work:0,hero:1,list:1"
            ),
            vec!["secondary", "hero"]
        );
    }
}
