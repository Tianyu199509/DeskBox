//! Offline vector weather icons, compact cards and the expanded forecast.
use super::*;
use crate::style::{accent, bold, ellipsis, quiet, symbols, well};
use chrono::Timelike;
use egui::{Align2, FontId, Pos2, Rect, Sense, Stroke, Vec2, pos2};

const DAYS: [&str; 7] = [
    "Понедельник",
    "Вторник",
    "Среда",
    "Четверг",
    "Пятница",
    "Суббота",
    "Воскресенье",
];

// Every shape uses the same 44-point local coordinate system.
fn icon(pack: u8, ui: &Ui, center: Pos2, size: f32, code: u16, day: bool) {
    if !known(code) {
        ui.painter().text(
            center,
            Align2::CENTER_CENTER,
            "?",
            bold(size * 0.55),
            quiet(ui),
        );
        return;
    }
    if let Some((name, pixels)) = artwork(pack, code, day) {
        let id = egui::Id::unique(("weather", pack, name));
        let tex = ui
            .data(|d| d.get_temp::<egui::TextureHandle>(id))
            .unwrap_or_else(|| {
                let t = ui.ctx().load_texture(
                    name,
                    egui::ColorImage::from_rgba_premultiplied([112, 112], pixels),
                    egui::TextureOptions::LINEAR,
                );
                ui.data_mut(|d| d.insert_temp(id, t.clone()));
                t
            });
        ui.painter().image(
            tex.id(),
            Rect::from_center_size(center, Vec2::splat(size * 1.18)),
            Rect::from_min_max(Pos2::ZERO, pos2(1., 1.)),
            Color32::WHITE,
        );
        return;
    }
    let p = ui.painter();
    let k = size / 44.;
    let at = |x: f32, y: f32| center + vec2(x * k, y * k);
    let cloud = if ui.visuals().dark_mode {
        Color32::from_rgb(197, 205, 245)
    } else {
        Color32::from_rgb(131, 158, 201)
    };
    let white = if ui.visuals().dark_mode {
        Color32::from_rgb(239, 241, 255)
    } else {
        Color32::from_rgb(191, 207, 230)
    };
    if code <= 2 {
        let sun = if code == 0 { center } else { at(-6., -6.) };
        if day {
            let orange = Color32::from_rgb(255, 156, 24);
            for i in 0..10 {
                let ray = Vec2::angled(i as f32 * std::f32::consts::TAU / 10.);
                p.line_segment(
                    [sun + ray * (11. * k), sun + ray * (14. * k)],
                    (3. * k, orange),
                );
            }
            p.circle_filled(sun, 12. * k, orange);
            p.circle_filled(
                sun + vec2(0., 1.5 * k),
                10.5 * k,
                Color32::from_rgb(255, 207, 66),
            );
            p.circle_filled(
                sun + vec2(1.5 * k, 4. * k),
                7.5 * k,
                Color32::from_rgb(255, 226, 99),
            );
        } else {
            let moon = Color32::from_rgb(162, 184, 247);
            for i in 0..16 {
                let v = i as f32 / 16.;
                let angle = 0.35 + v * 3.1;
                let pos = sun + Vec2::angled(angle) * (10. * k);
                p.circle_filled(
                    pos,
                    (1.5 + 3.5 * (v * std::f32::consts::PI).sin()) * k,
                    moon,
                );
            }
        }
    }
    if code == 0 {
        return;
    }
    let origin = if code < 3 {
        at(2., 6.)
    } else if code >= 45 {
        at(0., -3.)
    } else {
        center
    };
    for (x, y, r) in [(-10., 1., 8.), (-1., -4., 11.), (10., 0., 9.)] {
        p.circle_filled(origin + vec2(x * k, y * k), r * k, cloud);
    }
    p.rect_filled(
        Rect::from_center_size(origin + vec2(0., 3. * k), vec2(21. * k, 12. * k)),
        2,
        cloud,
    );
    for (x, y, r) in [(-10., 0., 6.8), (-1., -5., 9.), (10., -1., 7.)] {
        p.circle_filled(origin + vec2(x * k, y * k), r * k, white);
    }
    p.rect_filled(
        Rect::from_center_size(origin + vec2(0., 2. * k), vec2(20. * k, 9. * k)),
        1,
        white,
    );
    if code < 45 {
        return;
    }
    for x in [-9., 0., 9.] {
        match code {
            45 | 48 => {
                p.line_segment([at(x - 3., 13.), at(x + 3., 13.)], (2. * k, cloud));
            }
            71..=77 | 85 | 86 | 96 | 99 => {
                p.circle_filled(at(x, 13.), 2.5 * k, white);
            }
            95 | 97 if x == 0. => {
                let gold = Color32::from_rgb(255, 201, 32);
                p.line_segment([at(2., 7.), at(-2., 12.)], (3. * k, gold));
                p.line_segment([at(-2., 12.), at(2., 12.)], (3. * k, gold));
                p.line_segment([at(2., 12.), at(-3., 18.)], (3. * k, gold));
            }
            _ => {
                p.line_segment(
                    [at(x + 1., 10.), at(x - 2., 16.)],
                    (2.7 * k, Color32::from_rgb(81, 142, 254)),
                );
            }
        }
    }
}

pub(super) fn current(
    ui: &mut Ui,
    snapshot: &Snapshot,
    units: Units,
    wide: bool,
    metrics: bool,
    utc: i64,
) {
    let now = &snapshot.data.current;
    let d = &snapshot.data.daily;
    let width = ui.available_width();
    let height = if wide { 76. } else { 45. };
    let (rect, response) = ui.allocate_exact_size(vec2(width, height), Sense::hover());
    response.on_hover_text(snapshot.city.label());
    let sz = if wide { 76. } else { 44. };
    let p = ui.painter();
    let color = ui.visuals().text_color();
    icon(
        units.pack,
        ui,
        rect.left_center() + vec2(sz * 0.5, 0.),
        sz,
        now.weather_code,
        now.is_day == 1,
    );
    let label = format!("{}{}", units.temp(now.temperature_2m), units.suffix());
    let font = if wide { bold(46.) } else { bold(27.) };
    let temp = p.text(
        rect.left_center() + vec2(sz + 6., 0.),
        Align2::LEFT_CENTER,
        label,
        font,
        if wide { color } else { accent(ui) },
    );
    let remaining = (rect.right() - temp.right() - 12.).max(25.);
    let name = if wide {
        snapshot.city.display()
    } else {
        description(now.weather_code, now.is_day == 1)
    };
    let lower = if wide {
        description(now.weather_code, now.is_day == 1).to_owned()
    } else {
        format!("Ветер {}", units.speed(now.wind_speed_10m))
    };
    for (s, y, font, tone) in [
        (name, -10., bold(if wide { 20. } else { 13. }), color),
        (
            lower.as_str(),
            12.,
            FontId::proportional(if wide { 14. } else { 12. }),
            quiet(ui),
        ),
    ] {
        p.text(
            rect.right_center() + vec2(0., y),
            Align2::RIGHT_CENTER,
            ellipsis(ui, s, font.clone(), remaining),
            font,
            tone,
        );
    }
    if wide && metrics {
        let today = observations::city_clock(snapshot, utc).and_then(|t| d.index(t.date()));
        let daily_temp =
            |values: &[f32]| today.map_or_else(|| "—".to_owned(), |i| units.temp(values[i]));
        let left = now.apparent_temperature.map_or_else(
            || ("Минимум", daily_temp(&d.temperature_2m_min)),
            |v| ("Ощущается", units.temp(v)),
        );
        let right = now.relative_humidity_2m.map_or_else(
            || ("Максимум", daily_temp(&d.temperature_2m_max)),
            |v| ("Влажность", format!("{v}%")),
        );
        let (r, _) = ui.allocate_exact_size(vec2(width, 28.), Sense::hover());
        for (i, (title, value)) in [left, ("Ветер", units.speed(now.wind_speed_10m)), right]
            .into_iter()
            .enumerate()
        {
            let font = FontId::proportional(13.);
            let x = r.left() + (width - 137.) * i as f32 / 2.;
            let text = ui.painter().text(
                pos2(x, r.center().y),
                Align2::LEFT_CENTER,
                title,
                font,
                quiet(ui),
            );
            ui.painter().text(
                text.right_center() + vec2(6., 0.),
                Align2::LEFT_CENTER,
                value,
                bold(13.),
                color,
            );
        }
    }
}

pub(super) fn hourly(
    ui: &mut Ui,
    data: &Forecast,
    units: Units,
    first: &mut Option<usize>,
    wide: bool,
) {
    let Some(h) = &data.hourly else {
        if wide {
            let (rect, _) = ui.allocate_exact_size(vec2(ui.available_width(), 54.), Sense::hover());
            ui.painter().rect_filled(rect, 14, well(ui));
            ui.painter().text(
                rect.center(),
                Align2::CENTER_CENTER,
                "Обновите прогноз, чтобы увидеть погоду по часам.",
                FontId::proportional(13.),
                quiet(ui),
            );
        }
        return;
    };
    let n = h.time.len();
    let count = (((ui.available_width() - 54.) / 51.).floor() as usize)
        .clamp(3, 7)
        .min(n);
    let last = n - count;
    let default = h.time.partition_point(|t| t < &data.current.time).min(last);
    let mut start = first.unwrap_or(default).min(last);
    let (r, _) = ui.allocate_exact_size(
        vec2(ui.available_width(), if wide { 101. } else { 88. }),
        Sense::hover(),
    );
    ui.painter().rect_filled(r, 16, well(ui));
    for (id, x, icon, enabled) in [
        (0, r.left() + 14., "\u{e76b}", start > 0),
        (1, r.right() - 14., "\u{e76c}", start < last),
    ] {
        let hit = Rect::from_center_size(pos2(x, r.center().y), vec2(26., r.height()));
        let arrow = ui.interact(hit, ui.scope_id().with(("hour", id)), Sense::click());
        let color = if !enabled {
            quiet(ui).gamma_multiply(0.4)
        } else if arrow.hovered() {
            accent(ui)
        } else {
            quiet(ui)
        };
        ui.painter().text(
            hit.center(),
            Align2::CENTER_CENTER,
            icon,
            symbols(12.),
            color,
        );
        if enabled
            && arrow
                .on_hover_cursor(egui::CursorIcon::PointingHand)
                .clicked()
        {
            start = if id == 0 {
                start.saturating_sub(count)
            } else {
                (start + count).min(last)
            };
            *first = Some(start);
        }
    }
    let interval = (r.width() - 54.) / count as f32;
    for offset in 0..count {
        let i = start + offset;
        let Some(dt) = stamp(&h.time[i]) else {
            continue;
        };
        let x = r.left() + 27. + (offset as f32 + 0.5) * interval;
        let p = ui.painter();
        let code = h.weather_code[i];
        let day = h
            .is_day
            .get(i)
            .map_or_else(|| (6..18).contains(&dt.hour()), |&v| v == 1);
        icon(
            units.pack,
            ui,
            pos2(x, r.top() + r.height() * 0.39),
            if wide { 31. } else { 25. },
            code,
            day,
        );
        let time = dt.format("%H:%M").to_string();
        p.text(
            pos2(x, r.top() + 14.),
            Align2::CENTER_CENTER,
            time,
            FontId::proportional(11.5),
            quiet(ui),
        );
        p.text(
            pos2(x, r.bottom() - 32.),
            Align2::CENTER_CENTER,
            units.temp(h.temperature_2m[i]),
            bold(14.),
            ui.visuals().text_color(),
        );
        if let Some(Some(rain)) = h.precipitation_probability.get(i) {
            p.text(
                pos2(x, r.bottom() - 14.),
                Align2::CENTER_CENTER,
                format!("{rain}%"),
                FontId::proportional(12.),
                if *rain > 0 { accent(ui) } else { quiet(ui) },
            );
        } else {
            p.text(
                pos2(x, r.bottom() - 14.),
                Align2::CENTER_CENTER,
                "—",
                FontId::proportional(12.),
                quiet(ui),
            );
        }
        let hit = Rect::from_center_size(pos2(x, r.center().y), vec2(interval, r.height()));
        ui.interact(hit, ui.scope_id().with(("hourly", i)), Sense::hover())
            .on_hover_text(format!(
                "{}  ·  {}",
                dt.format("%d.%m %H:%M"),
                description(code, day)
            ));
    }
}

fn bar(ui: &Ui, left: Pos2, right: Pos2, min: f32, max: f32) {
    let p = ui.painter();
    let w = right.x - left.x;
    p.line_segment(
        [left, right],
        Stroke::new(
            5.,
            if ui.visuals().dark_mode {
                Color32::from_white_alpha(31)
            } else {
                Color32::from_black_alpha(30)
            },
        ),
    );
    let start = left + vec2(min * w, 0.);
    let span = (max - min) * w;
    for i in 0..40 {
        let t = i as f32 / 40.;
        let tone = Color32::from_rgb(
            (115. + 139. * t) as u8,
            (160. + 38. * t) as u8,
            (248. - 213. * t) as u8,
        );
        p.line_segment(
            [
                start + vec2(t * span, 0.),
                start + vec2((t + 0.025) * span, 0.),
            ],
            Stroke::new(5., tone),
        );
    }
}

pub(super) fn daily(
    ui: &mut Ui,
    data: &Forecast,
    units: Units,
    first: &mut Option<usize>,
    wide: bool,
    overview: bool,
) {
    let d = &data.daily;
    let min = d
        .temperature_2m_min
        .iter()
        .copied()
        .fold(f32::INFINITY, f32::min);
    let max = d
        .temperature_2m_max
        .iter()
        .copied()
        .fold(f32::NEG_INFINITY, f32::max);
    let normal = |v: f32| {
        if min == max {
            0.5
        } else {
            (v - min) / (max - min)
        }
    };
    let width = ui.available_width();
    let height = if wide && d.time.len() <= 3 { 51. } else { 27. };
    let room = ui.clip_rect().bottom() - ui.cursor().top() - 26.;
    let count = if overview {
        (room / (height + ui.spacing().item_spacing.y))
            .floor()
            .max(0.) as usize
    } else {
        d.time.len()
    };
    let skip = usize::from(
        count < d.time.len() && d.time.len() > 1 && data.current.time.starts_with(&d.time[0]),
    );
    if count == 0 {
        return;
    }
    // Capacity sets the viewport. The enclosing scroll area keeps the remaining days reachable.
    for (i, day) in d.time.iter().enumerate().skip(skip) {
        let Ok(date) = day.parse::<NaiveDate>() else {
            continue;
        };
        let name = DAYS[date.weekday().num_days_from_monday() as usize];
        let code = d.weather_code[i];
        let start = data
            .hourly
            .as_ref()
            .and_then(|h| h.time.iter().position(|s| s.starts_with(day)));
        let (r, response) = ui.allocate_exact_size(
            vec2(width, height),
            if start.is_some() {
                Sense::click()
            } else {
                Sense::hover()
            },
        );
        if response.hovered() && start.is_some() {
            ui.painter().rect_filled(r, 9, well(ui));
        }
        if let Some(start) = start
            && response.clicked()
        {
            *first = Some(start);
        }
        let mut description = format!("{}  ·  {}", date.format("%d.%m"), condition(code));
        if let Some(chance) = d.precip(i) {
            description.push_str(&format!("  ·  Осадки до {chance}%"));
        }
        if start.is_some() {
            response
                .on_hover_cursor(egui::CursorIcon::PointingHand)
                .on_hover_text(format!("{description}\nПоказать по часам"));
        } else {
            response.on_hover_text(&description);
        }
        let y = r.center().y;
        let x = r.left();
        let text = ui.visuals().text_color();
        let low = d.temperature_2m_min[i];
        let high = d.temperature_2m_max[i];
        let full = wide && width >= 560.;
        let icon_x = x + if full {
            width * 0.28
        } else if wide {
            width * 0.32
        } else {
            width * 0.27
        };
        let low_x = x + if full {
            width * 0.59
        } else if wide {
            width * 0.47
        } else {
            width * 0.46
        };
        let p = ui.painter();
        let label = if wide {
            name.to_owned()
        } else {
            format!(
                "{} {}",
                name.chars().take(2).collect::<String>(),
                date.format("%d.%m")
            )
        };
        p.text(
            pos2(x + 2., y),
            Align2::LEFT_CENTER,
            label,
            if wide {
                bold(14.)
            } else {
                FontId::proportional(12.)
            },
            text,
        );
        if full {
            p.text(
                pos2(x + width * 0.2, y),
                Align2::CENTER_CENTER,
                date.format("%d.%m"),
                FontId::proportional(12.),
                quiet(ui),
            );
            p.text(
                pos2(x + width * 0.325, y),
                Align2::LEFT_CENTER,
                condition(code),
                FontId::proportional(13.),
                quiet(ui),
            );
        }
        icon(
            units.pack,
            ui,
            pos2(icon_x, y),
            if height > 30. { 39. } else { 27. },
            code,
            true,
        );
        p.text(
            pos2(low_x, y),
            Align2::RIGHT_CENTER,
            units.temp(low),
            bold(13.),
            quiet(ui),
        );
        p.text(
            pos2(r.right() - 3., y),
            Align2::RIGHT_CENTER,
            units.temp(high),
            bold(14.),
            text,
        );
        bar(
            ui,
            pos2(low_x + 14., y),
            pos2(r.right() - 48., y),
            normal(low),
            normal(high),
        );
    }
}

pub(super) fn compact_days(ui: &mut Ui, data: &Forecast, units: Units) {
    let d = &data.daily;
    ui.separator();
    ui.columns(d.time.len().min(3), |cols| {
        for (i, col) in cols.iter_mut().enumerate() {
            let Ok(day) = d.time[i].parse::<NaiveDate>() else {
                continue;
            };
            let name = DAYS[day.weekday().num_days_from_monday() as usize]
                .chars()
                .take(2)
                .collect::<String>();
            col.spacing_mut().item_spacing.y = 1.;
            col.weak(format!("{name}  {}", day.format("%d.%m")));
            col.label(format!(
                "{} / {}",
                units.temp(d.temperature_2m_max[i]),
                units.temp(d.temperature_2m_min[i])
            ));
            col.add(
                Label::new(RichText::new(condition(d.weather_code[i])).small().weak()).truncate(),
            );
        }
    });
}

include!(concat!(env!("OUT_DIR"), "/weather.rs"));
fn artwork(pack: u8, code: u16, day: bool) -> Option<(&'static str, &'static [u8])> {
    let name = match code {
        0 => {
            if day {
                "clear-day"
            } else {
                "clear-night"
            }
        }
        1 | 2 => {
            if day {
                "partly-cloudy-day"
            } else {
                "partly-cloudy-night"
            }
        }
        3 => "overcast",
        45 | 48 => {
            if pack == 3 {
                "fog"
            } else if day {
                "fog-day"
            } else {
                "fog-night"
            }
        }
        51..=55 => "drizzle",
        56 | 57 | 66 | 67 | RAIN_SNOW | RAIN_SNOW_SHOWERS => "sleet",
        65 if pack == 1 => "heavy-rain",
        80..=82 if pack == 3 => "rain-showers",
        80..=82 => {
            if day {
                "partly-cloudy-day-rain"
            } else {
                "partly-cloudy-night-rain"
            }
        }
        61..=65 => "rain",
        85 | 86 if pack != 3 => {
            if day {
                "partly-cloudy-day-snow"
            } else {
                "partly-cloudy-night-snow"
            }
        }
        71..=77 | 85 | 86 => "snow",
        95 | 97 => "thunderstorms",
        96 | 99 => "thunderstorms-hail",
        _ => return None,
    };
    Some((name, asset(pack, name)?))
}
#[test]
fn four_complete_weather_packs() {
    for pack in 1..=4 {
        for day in [true, false] {
            for code in [
                0,
                1,
                2,
                3,
                45,
                48,
                51,
                53,
                55,
                56,
                57,
                61,
                63,
                65,
                66,
                67,
                71,
                73,
                75,
                77,
                80,
                81,
                82,
                85,
                86,
                95,
                96,
                97,
                99,
                RAIN_SNOW,
                RAIN_SNOW_SHOWERS,
            ] {
                assert_eq!(artwork(pack, code, day).unwrap().1.len(), 112 * 112 * 4);
            }
        }
    }
}
