//! Responsive weather views keep a separate preference for the forecast
//! when the user temporarily visits the detailed observations.
use super::*;
#[derive(Clone, Copy, Default, PartialEq, Eq, Serialize, Deserialize)]
enum Page {
    #[default]
    Overview,
    Hours,
    Days,
}
#[derive(Clone, Copy, Default, PartialEq, Eq, Serialize, Deserialize)]
enum Layout {
    #[default]
    Auto,
    Compact,
    Wide,
    Full,
}
#[derive(Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default)]
pub(super) struct Prefs {
    pub minutes: u32,
    forecast: Page,
    layout: Layout,
    visible: [bool; 10],
    #[serde(skip)]
    details: bool,
    #[serde(skip)]
    last_wide: bool,
}
impl Default for Prefs {
    fn default() -> Self {
        Self {
            minutes: 0,
            forecast: Page::Overview,
            layout: Layout::Auto,
            visible: [true; 10],
            details: false,
            last_wide: false,
        }
    }
}
const LABELS: [&str; 10] = [
    "Ощущается",
    "Ветер",
    "Влажность",
    "Давление",
    "Облачность",
    "Видимость",
    "Осадки",
    "УФ-индекс",
    "Восход",
    "Закат",
];
fn rows(s: &Snapshot, units: Units, utc: i64) -> [Option<String>; 10] {
    let c = &s.data.current;
    let d = &s.data.details;
    let today = observations::city_clock(s, utc)
        .map(|t| s.data.day_details(t.date()))
        .unwrap_or_default();
    [
        c.apparent_temperature.map(|t| units.temp(t)),
        Some(units.speed(c.wind_speed_10m)),
        c.relative_humidity_2m.map(|n| format!("{n}%")),
        d.pressure.map(|n| format!("{n:.0} гПа")),
        d.clouds.map(|n| format!("{n}%")),
        d.visibility_m.map(|n| format!("{:.1} км", n / 1000.)),
        match (today.precip, d.precipitation_mm) {
            (Some(p), Some(n)) => Some(format!("До {p}% за день · {n:.1} мм сейчас")),
            (Some(p), None) => Some(format!("До {p}% за день")),
            (None, n) => n.map(|v| format!("{v:.1} мм")),
        },
        today
            .uv
            .or_else(|| {
                let time = observations::city_clock(s, utc)?;
                (time.date() == stamp(&c.time)?.date())
                    .then_some(d.uv)
                    .flatten()
            })
            .map(|n| format!("{n:.1}")),
        today.sunrise,
        today.sunset,
    ]
}
fn details(ui: &mut Ui, values: &[(usize, &String)]) {
    let cols = if ui.available_width() >= 440. { 2 } else { 1 };
    for part in values.chunks(cols) {
        ui.columns(cols, |columns| {
            for (col, &(key, value)) in columns.iter_mut().zip(part) {
                egui::Frame::new()
                    .fill(crate::style::well(col))
                    .corner_radius(10)
                    .inner_margin(9)
                    .show(col, |ui| {
                        ui.set_width(ui.available_width());
                        ui.label(RichText::new(LABELS[key]).weak().small());
                        ui.strong(value.as_str());
                    });
            }
        });
    }
}
impl Prefs {
    fn wide(&mut self, width: f32) -> bool {
        self.last_wide = match self.layout {
            Layout::Auto => width >= if self.last_wide { 444. } else { 460. },
            Layout::Compact => false,
            Layout::Wide | Layout::Full => width >= 425.,
        };
        self.last_wide
    }
}
pub(super) fn display(
    ui: &mut Ui,
    s: &Snapshot,
    units: Units,
    prefs: &mut Prefs,
    first: &mut Option<usize>,
    alt: bool,
    busy: bool,
) -> bool {
    let utc = Local::now().timestamp();
    let wide = prefs.wide(ui.available_width());
    let values = rows(s, units, utc);
    let fields: Vec<_> = values
        .iter()
        .enumerate()
        .filter_map(|(i, x)| prefs.visible[i].then_some((i, x.as_ref()?)))
        .collect();
    if fields.is_empty() {
        prefs.details = false;
    }
    let mut swap = false;
    ui.horizontal_wrapped(|ui|{
        for (p,n) in [(Page::Overview,"Обзор"),(Page::Hours,"Часы"),(Page::Days,"Дни")]{
            if ui.selectable_label(!prefs.details&&prefs.forecast==p,n).clicked(){prefs.forecast=p;prefs.details=false;}
        }
        if !fields.is_empty() && ui.selectable_label(prefs.details,"Детали").clicked(){prefs.details = !prefs.details;}
        ui.menu_button("•••",|ui|{
            ui.menu_button("Вид",|ui|{
                for (mode,n) in [(Layout::Auto,"Автоматически"),(Layout::Compact,"Компактный"),(Layout::Wide,"Широкий"),(Layout::Full,"Полный")]{ui.selectable_value(&mut prefs.layout,mode,n);}
            });
            ui.menu_button("Показатели",|ui|{
                for (flag,label) in prefs.visible.iter_mut().zip(LABELS){ui.checkbox(flag,label);}
            });
            ui.menu_button("Обновление",|ui|{
                ui.set_max_width(250.);
                ui.weak("Фоновые запросы только для выбранного города Open-Meteo, в том числе после перезапуска.");
                for (t,n) in [(0,"Только вручную"),(15,"15 минут"),(30,"30 минут"),(60,"1 час"),(120,"2 часа"),(180,"3 часа")]{
                    ui.selectable_value(&mut prefs.minutes,t,n);
                }
            });
            if alt && ui.add_enabled(!busy,Button::new(if s.from_msn{"Открыть сохранённый Open-Meteo"}else{"Открыть сохранённый MSN"})).clicked(){swap=true;ui.close();}
        });
    });
    view::current(ui, s, units, wide, !prefs.details, utc);
    if let Some(note) = observations::outlook(s, utc, units, prefs.visible[6], prefs.visible[7]) {
        ui.add(Label::new(RichText::new(note).small()).truncate());
    }
    if prefs.details {
        details(ui, &fields)
    } else {
        let mut offset = first.or_else(|| observations::first_hour(s, utc));
        let initial = offset;
        match prefs.forecast {
            Page::Overview if wide || prefs.layout == Layout::Full => {
                view::hourly(ui, &s.data, units, &mut offset, wide);
                if prefs.layout != Layout::Wide {
                    view::daily(
                        ui,
                        &s.data,
                        units,
                        &mut offset,
                        wide,
                        prefs.layout == Layout::Auto,
                    );
                }
            }
            Page::Overview => view::compact_days(ui, &s.data, units),
            Page::Hours => {
                if s.data.hourly.is_some() {
                    view::hourly(ui, &s.data, units, &mut offset, wide);
                } else {
                    ui.weak("Обновите прогноз для просмотра по часам.");
                }
            }
            Page::Days => view::daily(ui, &s.data, units, &mut offset, wide, false),
        }
        if offset != initial {
            *first = offset;
            if prefs.forecast == Page::Days {
                prefs.forecast = Page::Hours;
            }
        }
    }
    let d = &s.data.details;
    if d.fallback {
        ui.small("Показан резервный прогноз Open-Meteo");
    }
    if d.mixed() {
        ui.small(format!(
            "Дополнено из Open-Meteo  ·  часов {}  ·  дней {}",
            d.backup_hours.len(),
            d.backup_days.len()
        ))
        .on_hover_text(
            d.backup_days
                .iter()
                .chain(&d.backup_hours)
                .cloned()
                .collect::<Vec<_>>()
                .join(", "),
        );
    }
    ui.horizontal_wrapped(|ui| {
        if let Some(dt) = stamp(&s.data.current.time) {
            let text = if observations::city_time(s, utc).is_none() {
                "Сохранено"
            } else {
                "Прогноз"
            };
            ui.small(RichText::new(format!("{text} · {}", dt.format("%d.%m %H:%M"))).weak())
                .on_hover_text("Местное время в выбранном городе");
        }
        credit(ui);
    });
    swap
}

impl Weather {
    pub(crate) fn fixture_view(&mut self, name: &str) {
        if crate::testing() {
            self.prefs.details = name == "weather-details";
        }
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn temporary_details_do_not_overwrite_forecast_and_size_changes_do_not_oscillate() {
        let mut p = Prefs {
            forecast: Page::Days,
            details: true,
            minutes: 30,
            ..Default::default()
        };
        assert!(p.wide(468.) && p.wide(450.));
        assert!(!p.wide(433.) && !p.wide(450.));
        let saved: Prefs = serde_json::from_value(serde_json::json!(p)).unwrap();
        assert!(!saved.details && saved.forecast == Page::Days && saved.minutes == 30);
    }
}
