//! Date and time card. Photos are loaded from explicit local selections only.
use crate::style::*;
use chinese_lunisolar_calendar::LunisolarDate;
use chrono::{Datelike, Local, NaiveDate, Timelike};
use eframe::egui::*;
use serde::{Deserialize, Serialize};
use std::{
    path::{Path, PathBuf},
    time::Duration,
};
#[derive(Default, Serialize, Deserialize)]
#[serde(default)]
pub struct Glance {
    photos: Vec<PathBuf>,
    seconds: bool,
    lunar: bool,
    #[serde(skip)]
    loaded: Option<(usize, Option<TextureHandle>)>,
}
fn lunar_label(date: NaiveDate) -> Option<String> {
    let lunar = LunisolarDate::from_date(date).ok()?;
    let m = lunar.to_lunar_month();
    let day = lunar.to_lunar_day().to_u8();
    let suffix = if m.is_leap_month() {
        "  ·  дополнительный месяц"
    } else {
        ""
    };
    Some(format!(
        "Лунный календарь   ·   день {day}, месяц {}{suffix}",
        m.to_u8()
    ))
}
fn photo(ctx: &Context, path: &Path) -> Option<TextureHandle> {
    if !path.is_absolute()
        || path.to_string_lossy().starts_with(['\\', '/'])
        || path.metadata().ok()?.len() > 32 << 20
    {
        return None;
    }
    let mut limits = image::Limits::default();
    limits.max_alloc = Some(96 << 20);
    limits.max_image_height = Some(7500);
    limits.max_image_width = Some(7500);
    let mut reader = image::ImageReader::open(path).ok()?;
    reader.limits(limits);
    let p = reader.decode().ok()?.thumbnail(1200, 850).into_rgba8();
    Some(ctx.load_texture(
        "glance",
        ColorImage::from_rgba_unmultiplied([p.width() as usize, p.height() as usize], &p),
        TextureOptions::LINEAR,
    ))
}
impl Glance {
    pub fn ui(&mut self, ui: &mut Ui) {
        const MONTHS: [&str; 12] = [
            "января",
            "февраля",
            "марта",
            "апреля",
            "мая",
            "июня",
            "июля",
            "августа",
            "сентября",
            "октября",
            "ноября",
            "декабря",
        ];
        let now = Local::now();
        let weekday = [
            "Понедельник",
            "Вторник",
            "Среда",
            "Четверг",
            "Пятница",
            "Суббота",
            "Воскресенье",
        ][now.weekday().num_days_from_monday() as usize];
        let label = format!("{weekday}, {} {}", now.day(), MONTHS[now.month0() as usize]);
        let clock = now
            .format(if self.seconds { "%H:%M:%S" } else { "%H:%M" })
            .to_string();
        let hour = now.hour();
        let greeting = match hour {
            5..=11 => "Доброе утро",
            12..=17 => "Добрый день",
            18..=22 => "Добрый вечер",
            _ => "Доброй ночи",
        };
        let h = (ui.available_height() - 44.).clamp(130., 420.);
        let (r, _) = ui.allocate_exact_size(vec2(ui.available_width(), h), Sense::hover());
        let paint = ui.painter();
        paint.rect_filled(r, 21, well(ui));
        let idx = (now.timestamp().unsigned_abs() / 300) as usize % self.photos.len().max(1);
        if !crate::testing() && self.loaded.as_ref().map(|x| x.0) != Some(idx) {
            self.loaded = Some((idx, self.photos.get(idx).and_then(|p| photo(ui.ctx(), p))));
        }
        let mut fg = ui.visuals().text_color();
        if let Some((_, Some(tex))) = &self.loaded {
            let sz = tex.resolution_vec2();
            let ratio = (r.width() / sz.x).max(r.height() / sz.y);
            let uv = Rect::from_center_size(pos2(0.5, 0.5), r.size() / sz / ratio);
            paint.image(tex.id(), r, uv, Color32::WHITE);
            paint.rect_filled(r, 0, Color32::from_black_alpha(126));
            fg = Color32::WHITE;
        }
        let t = r.center();
        let scale = (h / 235.).clamp(0.58, 1.3).min(r.width() / 350.);
        paint.text(
            t - vec2(0., 72. * scale),
            Align2::CENTER_CENTER,
            greeting,
            bold(20. * scale),
            fg,
        );
        paint.text(
            t - vec2(0., 18. * scale),
            Align2::CENTER_CENTER,
            clock,
            bold(60. * scale),
            fg,
        );
        paint.text(
            t + vec2(0., 36. * scale),
            Align2::CENTER_CENTER,
            label,
            bold(20. * scale),
            fg,
        );
        let foot = if self.lunar {
            lunar_label(now.date_naive()).unwrap_or_default()
        } else {
            format!("Неделя {}   ·   {} год", now.iso_week().week(), now.year())
        };
        paint.text(
            t + vec2(0., 70. * scale),
            Align2::CENTER_CENTER,
            foot,
            FontId::proportional(14. * scale),
            fg,
        );
        ui.horizontal_wrapped(|ui| {
            ui.checkbox(&mut self.seconds, "Секунды");
            ui.checkbox(&mut self.lunar, "Лунная дата");
            ui.menu_button("Фон", |ui| {
                ui.weak("Выбранные фотографии сменяют друг друга каждые 5 минут.");
                if ui.button("Выбрать фото…").clicked()
                    && let Some(paths) = rfd::FileDialog::new()
                        .add_filter("Фото", &["png", "jpg", "jpeg", "webp"])
                        .pick_files()
                {
                    self.photos = paths.into_iter().take(64).collect();
                    self.loaded = None;
                    ui.close();
                }
                if ui.button("Однотонный фон").clicked() {
                    self.photos.clear();
                    self.loaded = None;
                    ui.close();
                }
            });
        });
        ui.ctx().request_repaint_after(Duration::from_secs(1));
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn new_moon() {
        assert_eq!(
            lunar_label(NaiveDate::from_ymd_opt(2024, 2, 10).unwrap()).as_deref(),
            Some("Лунный календарь   ·   день 1, месяц 1")
        );
    }
}
