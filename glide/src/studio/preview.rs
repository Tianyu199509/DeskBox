//! Render the real egui widget in memory, independent of the desktop, monitor and GPU.
use super::{Draft, Result, render};
use crate::style;
use eframe::egui::{
    epaint::{Primitive, Vertex},
    *,
};
use image::ImageEncoder;
use serde_json::{Value, json};
use std::collections::HashMap;

pub(super) struct FrameData {
    pub width: u32,
    pub height: u32,
    pub content: Vec2,
    pub labels: Vec<String>,
    output: FullOutput,
    ctx: Context,
}
pub(super) fn measure(input: &Draft, options: &Value) -> Result<FrameData> {
    let size =
        |k: &str, default: u64| options[k].as_u64().unwrap_or(default).clamp(180, 1024) as u32;
    let (width, height) = (size("width", 360), size("height", 340));
    let ctx = Context::default();
    style::fonts(&ctx);
    style::theme(&ctx, options["theme"] != "light");
    let mut draft = input.clone();
    // Never collect or expose machine metrics through a non-interactive preview.
    draft.manifest["sources"] = json!([]);
    draft.run.sources = Default::default();
    draft.run.js = Default::default();
    let mut content = Vec2::ZERO;
    let mut render_frame = || {
        let im = RawInput {
            screen_rect: Some(Rect::from_min_size(
                Pos2::ZERO,
                vec2(width as f32, height as f32),
            )),
            ..Default::default()
        };
        ctx.run_ui(im, |ui| {
            style::backdrop(ui);
            Frame::new().inner_margin(12).show(ui, |ui| {
                ui.label(RichText::new(draft.name()).font(style::bold(16.)));
                ui.separator();
                render::display(ui, &mut draft, false);
                content = ui.min_rect().size() + Vec2::splat(24.);
            });
        })
    };
    let mut output = render_frame();
    output.append(render_frame());
    let labels = output
        .shapes
        .iter()
        .filter_map(|shape| {
            if let Shape::Text(t) = &shape.shape
                && t.visual_bounding_rect().intersects(shape.clip_rect)
            {
                Some(t.galley.text().chars().take(256).collect())
            } else {
                None
            }
        })
        .take(512)
        .collect();
    if output.shapes.len() > 20000 {
        output.drop_without_applying_deltas();
        return Err("Предпросмотр содержит слишком много элементов".into());
    }
    Ok(FrameData {
        width,
        height,
        content,
        labels,
        output,
        ctx,
    })
}
impl Drop for FrameData {
    fn drop(&mut self) {
        self.output.textures_delta.clear();
    }
}
impl FrameData {
    pub fn metrics(&self) -> Value {
        json!({"width":self.width,"height":self.height,"contentWidth":self.content.x.ceil() as u32,
            "contentHeight":self.content.y.ceil() as u32,"horizontalOverflow":self.content.x>self.width as f32+1.,
            "verticalScroll":self.content.y>self.height as f32+1.,"visibleLabels":self.labels.len(),
            "renderer":"egui","scriptsExecuted":false,"deviceSources":false})
    }
    pub fn png(mut self) -> Result<Vec<u8>> {
        let mut textures = HashMap::<TextureId, ColorImage>::new();
        for (id, deltas) in self.output.textures_delta.set.drain() {
            for delta in deltas {
                let ImageData::Color(img) = delta.image;
                if let Some([x, y]) = delta.pos {
                    let atlas = textures.get_mut(&id).ok_or("Нет исходной текстуры")?;
                    let [w, h] = img.resolution();
                    let [aw, ah] = atlas.resolution();
                    if x + w > aw || y + h > ah {
                        return Err("Ошибка размера текстуры".into());
                    }
                    for row in 0..h {
                        let start = (y + row) * aw + x;
                        atlas.pixels_mut()[start..start + w]
                            .copy_from_slice(&img.pixels()[row * w..(row + 1) * w]);
                    }
                } else {
                    textures.insert(id, (*img).clone());
                }
            }
        }
        let primitives = self.ctx.tessellate(
            std::mem::take(&mut self.output.shapes),
            self.output.pixels_per_point,
        );
        let mut canvas = Canvas {
            width: self.width as usize,
            height: self.height as usize,
            pixels: vec![0; (self.width * self.height * 4) as usize],
            budget: 24_000_000,
        };
        for p in primitives {
            if let Primitive::Mesh(mesh) = p.primitive {
                let texture = textures
                    .get(&mesh.texture_id)
                    .ok_or("Не найдена текстура")?;
                if !mesh.is_valid() {
                    return Err("Неверная геометрия".into());
                }
                for tri in mesh.indices.as_chunks::<3>().0 {
                    canvas.paint(
                        tri.map(|ix| mesh.vertices[ix as usize]),
                        p.clip_rect,
                        texture,
                    )?;
                }
            }
        }
        let mut png = Vec::new();
        image::codecs::png::PngEncoder::new(&mut png)
            .write_image(
                &canvas.pixels,
                self.width,
                self.height,
                image::ExtendedColorType::Rgba8,
            )
            .map_err(|e| e.to_string())?;
        Ok(png)
    }
}
struct Canvas {
    width: usize,
    height: usize,
    pixels: Vec<u8>,
    budget: usize,
}
fn cross(a: Vec2, b: Vec2) -> f32 {
    a.x * b.y - a.y * b.x
}
impl Canvas {
    fn paint(&mut self, [a, b, c]: [Vertex; 3], clip: Rect, tex: &ColorImage) -> Result<()> {
        let ab = b.pos - a.pos;
        let ac = c.pos - a.pos;
        let area = cross(ab, ac);
        if !area.is_finite() || area.abs() < 0.0001 {
            return Ok(());
        }
        let min = a.pos.min(b.pos).min(c.pos).max(clip.min);
        let max = a.pos.max(b.pos).max(c.pos).min(clip.max);
        let (x0, y0) = (min.x.floor() as usize, min.y.floor() as usize);
        let (x1, y1) = (
            (max.x.ceil() as usize).min(self.width),
            (max.y.ceil() as usize).min(self.height),
        );
        self.budget = self
            .budget
            .checked_sub(x1.saturating_sub(x0) * y1.saturating_sub(y0))
            .ok_or("Предпросмотр слишком сложный")?;
        let [tw, th] = tex.resolution();
        if tw == 0 || th == 0 {
            return Ok(());
        }
        let (ca, cb, cc) = (a.color.to_array(), b.color.to_array(), c.color.to_array());
        for y in y0..y1 {
            for x in x0..x1 {
                let ap = pos2(x as f32 + 0.5, y as f32 + 0.5) - a.pos;
                let u = cross(ap, ac) / area;
                let v = cross(ab, ap) / area;
                let w = 1. - u - v;
                if u < 0. || v < 0. || w < 0. {
                    continue;
                }
                let uv = a.uv + (b.uv - a.uv) * u + (c.uv - a.uv) * v;
                let tx = ((uv.x * tw as f32) as usize).min(tw - 1);
                let ty = ((uv.y * th as f32) as usize).min(th - 1);
                let sample = tex.pixels()[ty * tw + tx].to_array();
                let color = |i: usize| {
                    (ca[i] as f32 * w + cb[i] as f32 * u + cc[i] as f32 * v) * sample[i] as f32
                        / 255.
                };
                let opacity = 1. - color(3) / 255.;
                let offset = (self.width * y + x) * 4;
                for i in 0..4 {
                    let slot = &mut self.pixels[offset + i];
                    *slot = (color(i) + *slot as f32 * opacity).round() as u8;
                }
            }
        }
        Ok(())
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn in_memory_preview_shows_actual_label_and_distinct_themes() {
        let draft = Draft::parse(crate::studio::templates::ALL[0].2).unwrap();
        let mut renders = vec![];
        for theme in ["dark", "light"] {
            let data = measure(&draft, &json!({"width":320,"height":280,"theme":theme})).unwrap();
            assert!(data.labels.iter().any(|s| s.contains("0 из 10")));
            let bytes = data.png().unwrap();
            let image = image::load_from_memory(&bytes).unwrap();
            assert_eq!((image.width(), image.height()), (320, 280));
            renders.push(bytes);
        }
        assert_ne!(renders[0], renders[1]);
    }
}
