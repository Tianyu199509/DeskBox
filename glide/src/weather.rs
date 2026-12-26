//! Manual forecasts. Opening the panel, loading saved data and editing the
//! search field never trigger a network request.
mod msn;
mod view;
use chrono::{Datelike, Local, NaiveDate, NaiveDateTime};
use eframe::egui::{self, Button, Color32, Label, RichText, ScrollArea, TextEdit, Ui, vec2};
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::{sync::mpsc, time::Duration};
use windows::core::{PCWSTR, w};

const INVALID: &str = "В ответе сервиса не хватает данных.";
const OFFLINE: &str = "Сервис погоды недоступен. Повторите позже.";
const GEOCODING: PCWSTR = w!("geocoding-api.open-meteo.com");
const FORECAST: PCWSTR = w!("api.open-meteo.com");
const DISPLAY_DAYS: usize = 7;
const MAX_CITIES: usize = 8;
type Result<T> = std::result::Result<T, &'static str>;

#[derive(Clone, Serialize, Deserialize)]
struct City {
    name: String,
    #[serde(default)]
    admin1: String,
    #[serde(default)]
    country: String,
    latitude: f64,
    longitude: f64,
}

impl City {
    fn valid(&self) -> bool {
        !self.name.trim().is_empty()
            && (-90.0..=90.0).contains(&self.latitude)
            && (-180.0..=180.0).contains(&self.longitude)
    }

    fn label(&self) -> String {
        let mut parts = vec![self.name.as_str()];
        for value in [&self.admin1, &self.country] {
            if !value.is_empty() && !parts.contains(&value.as_str()) {
                parts.push(value);
            }
        }
        parts.join(", ")
    }

    fn same(&self, other: &Self) -> bool {
        (self.latitude - other.latitude).abs() < 0.00005
            && (self.longitude - other.longitude).abs() < 0.00005
    }
    fn forecast_path(&self) -> String {
        format!(
            "/v1/forecast?latitude={:.4}&longitude={:.4}&timezone=auto&forecast_days={DISPLAY_DAYS}\
             &wind_speed_unit=ms&current=temperature_2m,apparent_temperature,relative_humidity_2m,weather_code,wind_speed_10m,is_day&hourly=temperature_2m,weather_code,precipitation_probability,is_day\
             &daily=temperature_2m_min,temperature_2m_max,weather_code",
            self.latitude, self.longitude
        )
    }
}

#[derive(Deserialize)]
struct Locations {
    #[serde(default)]
    results: Vec<City>,
}

#[derive(Serialize, Deserialize)]
struct Snapshot {
    city: City,
    received: i64,
    data: Forecast,
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    from_msn: bool,
}

#[derive(Serialize, Deserialize)]
struct Forecast {
    current: Current,
    daily: Daily,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    hourly: Option<Hourly>,
}

#[derive(Serialize, Deserialize)]
struct Current {
    time: String,
    temperature_2m: f32,
    weather_code: u8,
    wind_speed_10m: f32,
    is_day: u8,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    apparent_temperature: Option<f32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    relative_humidity_2m: Option<u8>,
}

// Legacy snapshots have three days and no hourly observations. Validate
// parallel arrays before indexing, both for remote and restored data.
#[derive(Serialize, Deserialize)]
struct Daily {
    time: Vec<String>,
    temperature_2m_min: Vec<f32>,
    temperature_2m_max: Vec<f32>,
    weather_code: Vec<u8>,
}
#[derive(Serialize, Deserialize)]
struct Hourly {
    time: Vec<String>,
    temperature_2m: Vec<f32>,
    weather_code: Vec<u8>,
    #[serde(default)]
    precipitation_probability: Vec<Option<u8>>,
    #[serde(default)]
    is_day: Vec<u8>,
}
fn stamp(s: &str) -> Option<NaiveDateTime> {
    NaiveDateTime::parse_from_str(s, "%Y-%m-%dT%H:%M").ok()
}
fn valid_temp(t: f32) -> bool {
    (-150.0..=100.).contains(&t)
}
impl Hourly {
    fn valid(&self) -> bool {
        let n = self.time.len();
        (1..=DISPLAY_DAYS * 25).contains(&n)
            && self.temperature_2m.len() == n
            && self.weather_code.len() == n
            && (self.is_day.is_empty()
                || (self.is_day.len() == n && self.is_day.iter().all(|&v| v <= 1)))
            && (self.precipitation_probability.is_empty()
                || (self.precipitation_probability.len() == n
                    && self
                        .precipitation_probability
                        .iter()
                        .flatten()
                        .all(|&p| p <= 100)))
            && self.temperature_2m.iter().all(|&v| valid_temp(v))
            && self.time.iter().all(|s| stamp(s).is_some())
            && self.time.windows(2).all(|w| w[0] <= w[1])
    }
}
impl Forecast {
    fn valid(&self) -> bool {
        let d = &self.daily;
        let n = d.time.len();
        (1..=DISPLAY_DAYS).contains(&n)
            && d.temperature_2m_min.len() == n
            && d.temperature_2m_max.len() == n
            && d.weather_code.len() == n
            && stamp(&self.current.time).is_some()
            && valid_temp(self.current.temperature_2m)
            && self.current.apparent_temperature.is_none_or(valid_temp)
            && self.current.relative_humidity_2m.is_none_or(|v| v <= 100)
            && self.current.is_day <= 1
            && (0.0..=200.).contains(&self.current.wind_speed_10m)
            && d.time.iter().all(|s| s.parse::<NaiveDate>().is_ok())
            && d.time.windows(2).all(|w| w[0] < w[1])
            && d.temperature_2m_min
                .iter()
                .zip(&d.temperature_2m_max)
                .all(|(&lo, &hi)| valid_temp(lo) && valid_temp(hi) && lo <= hi)
            && self.hourly.as_ref().is_none_or(Hourly::valid)
    }
}
impl Snapshot {
    fn valid(&self) -> bool {
        self.city.valid() && self.data.valid()
    }
}

#[derive(Clone, Copy, Default, Serialize, Deserialize, PartialEq, Eq)]
enum Wind {
    #[default]
    Ms,
    Kmh,
    Mph,
}
#[derive(Clone, Copy, Default, Serialize, Deserialize, PartialEq, Eq)]
#[serde(default)]
struct Units {
    pack: u8,
    fahrenheit: bool,
    wind: Wind,
}
impl Units {
    fn temp(self, c: f32) -> String {
        let n = if self.fahrenheit {
            c.mul_add(1.8, 32.)
        } else {
            c
        };
        format!("{}°", n.round() as i32)
    }
    fn suffix(self) -> &'static str {
        if self.fahrenheit { "F" } else { "C" }
    }
    fn speed(self, ms: f32) -> String {
        match self.wind {
            Wind::Ms => format!("{ms:.1} м/с"),
            Wind::Kmh => format!("{:.0} км/ч", ms * 3.6),
            Wind::Mph => format!("{:.0} миль/ч", ms * 2.2369363),
        }
    }
    fn menu(&mut self, ui: &mut Ui) {
        ui.menu_button(format!("°{}", self.suffix()), |ui| {
            ui.weak("Значки погоды");
            for (i, n) in ["Smooth", "Cirrus", "Плоские", "Fluent", "Контуры"]
                .into_iter()
                .enumerate()
            {
                ui.selectable_value(&mut self.pack, i as u8, n);
            }
            ui.separator();
            ui.weak("Температура");
            ui.selectable_value(&mut self.fahrenheit, false, "Цельсий (°C)");
            ui.selectable_value(&mut self.fahrenheit, true, "Фаренгейт (°F)");
            ui.separator();
            ui.weak("Скорость ветра");
            ui.selectable_value(&mut self.wind, Wind::Ms, "Метры в секунду");
            ui.selectable_value(&mut self.wind, Wind::Kmh, "Километры в час");
            ui.selectable_value(&mut self.wind, Wind::Mph, "Мили в час");
        });
    }
}

enum Reply {
    Cities(Vec<City>),
    Weather(Box<Snapshot>),
}

fn search_path(query: &str) -> String {
    let mut url = String::from("/v1/search?count=6&language=ru&name=");
    for byte in query.trim().bytes() {
        if byte.is_ascii_alphanumeric() || b"-._~".contains(&byte) {
            url.push(byte as char);
        } else {
            use std::fmt::Write;
            let _ = write!(url, "%{byte:02X}");
        }
    }
    url
}

fn cities(query: &str) -> Result<Reply> {
    let bytes = get(GEOCODING, &search_path(query))?;
    let mut locations: Locations = serde_json::from_slice(&bytes).map_err(|_| INVALID)?;
    locations.results.retain(City::valid);
    if locations.results.is_empty() {
        return Err("Город не найден. Проверьте название.");
    }
    Ok(Reply::Cities(locations.results))
}

fn forecast(city: City) -> Result<Reply> {
    let bytes = get(FORECAST, &city.forecast_path())?;
    let data: Forecast = serde_json::from_slice(&bytes).map_err(|_| INVALID)?;
    if !data.valid() {
        return Err(INVALID);
    }
    Ok(Reply::Weather(Box::new(Snapshot {
        city,
        received: Local::now().timestamp(),
        data,
        from_msn: false,
    })))
}

fn get(host: PCWSTR, path: &str) -> Result<Vec<u8>> {
    crate::http::request(host, 443, path, "GET", "", &[], 256 * 1024)
}

#[derive(Default)]
pub struct Weather {
    msn: msn::Session,
    saved: Option<Box<Snapshot>>,
    others: Vec<Snapshot>,
    units: Units,
    first_hour: Option<usize>,
    pending: Option<mpsc::Receiver<Result<Reply>>>,
    choosing: bool,
    query: String,
    matches: Vec<City>,
    error: Option<&'static str>,
}

impl Weather {
    pub fn new(value: &Value) -> Self {
        let mut weather = Self {
            saved: serde_json::from_value::<Box<Snapshot>>(value.clone())
                .ok()
                .filter(|s| s.valid()),
            units: serde_json::from_value(value["units"].clone()).unwrap_or_default(),
            ..Self::default()
        };
        for item in value["cities"]
            .as_array()
            .into_iter()
            .flatten()
            .take(MAX_CITIES)
        {
            if let Ok(s) = serde_json::from_value::<Snapshot>(item.clone())
                && s.valid()
            {
                if weather.saved.is_none() {
                    weather.saved = Some(Box::new(s));
                } else if weather.others.len() < MAX_CITIES - 1 && !weather.contains(&s.city) {
                    weather.others.push(s);
                }
            }
        }
        weather
    }
    fn contains(&self, c: &City) -> bool {
        self.saved.as_ref().is_some_and(|s| s.city.same(c))
            || self.others.iter().any(|s| s.city.same(c))
    }
    pub fn value(&self) -> Value {
        // Keep top-level city/received/data compatible with older versions.
        let mut result = serde_json::to_value(&self.saved).unwrap_or_default();
        if !self.others.is_empty() {
            result["cities"] = serde_json::json!(self.others);
        }
        if self.units != Units::default() {
            result["units"] = serde_json::json!(self.units);
        }
        result
    }
    fn activate(&mut self, s: Box<Snapshot>) {
        self.others.retain(|old| !old.city.same(&s.city));
        if let Some(previous) = self.saved.take()
            && !previous.city.same(&s.city)
        {
            self.others.insert(0, *previous);
            self.others.truncate(MAX_CITIES - 1);
        }
        self.saved = Some(s);
        self.first_hour = None;
        self.close_picker();
    }
    fn close_picker(&mut self) {
        self.msn.target = None;
        self.choosing = false;
        self.query.clear();
        self.matches.clear();
        self.error = None;
    }

    fn request(&mut self, job: impl FnOnce() -> Result<Reply> + Send + 'static) {
        if self.pending.is_some() {
            return;
        }
        self.error = None;
        let (tx, rx) = mpsc::channel();
        self.pending = Some(rx);
        let _ = std::thread::Builder::new()
            .name("weather".into())
            .spawn(move || {
                let _ = tx.send(job());
            });
    }

    /// Called by the view and by the persistence loop when a panel is hidden.
    pub fn poll(&mut self) {
        let Some(rx) = &self.pending else {
            return;
        };
        let result = match rx.try_recv() {
            Ok(result) => result,
            Err(mpsc::TryRecvError::Empty) => return,
            Err(mpsc::TryRecvError::Disconnected) => Err(OFFLINE),
        };
        self.pending = None;
        match result {
            Ok(Reply::Weather(entry)) => self.activate(entry),
            Ok(Reply::Cities(cities)) => self.matches = cities,
            Err(error) => self.error = Some(error),
        }
    }

    pub fn ui(&mut self, ui: &mut Ui) {
        ui.push_id("weather-panel", |ui| self.panel(ui));
    }

    fn panel(&mut self, ui: &mut Ui) {
        self.poll();
        let busy = self.pending.is_some();
        ui.spacing_mut().item_spacing = vec2(6., 5.);
        ui.spacing_mut().button_padding = vec2(7., 4.);
        ScrollArea::vertical().id_salt("weather").show(ui, |ui| {
            if self.msn.target.is_some() {
                self.msn_form(ui, busy);
            } else if self.saved.is_none() || self.choosing {
                self.picker(ui, busy);
            } else if let Some(saved) = &self.saved {
                let wide = ui.available_width() >= 460.;
                let mut update = false;
                ui.horizontal(|ui| {
                    if wide {
                        if ui
                            .add_enabled(
                                !busy,
                                Button::new(format!("Мои города ({})", 1 + self.others.len())),
                            )
                            .clicked()
                        {
                            self.choosing = true;
                            self.error = None;
                        }
                    } else {
                        let width = (ui.available_width() - 253.).max(32.);
                        ui.allocate_ui(vec2(width, 25.), |ui| {
                            ui.add(Label::new(RichText::new(&saved.city.name).strong()).truncate())
                                .on_hover_text(saved.city.label());
                        });
                        if ui.add_enabled(!busy, Button::new("Города")).clicked() {
                            self.choosing = true;
                            self.error = None;
                        }
                    }
                    self.units.menu(ui);
                    if self.msn.selector(ui, busy, !wide) {
                        self.error = None;
                        if self.msn.enabled {
                            self.msn.target = Some(saved.city.clone());
                        }
                    }
                    ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                        update = ui
                            .add_enabled(
                                !busy,
                                Button::new(if self.msn.enabled {
                                    "Прогноз…"
                                } else {
                                    "Обновить"
                                }),
                            )
                            .on_hover_text(if self.msn.enabled {
                                "Подготовить запрос MSN"
                            } else {
                                "Получить свежие данные Open-Meteo"
                            })
                            .clicked();
                    });
                });
                if saved.from_msn {
                    ui.small("Сохранённый прогноз MSN Weather");
                }
                view::summary(ui, saved, self.units, &mut self.first_hour, wide);
                if update {
                    let city = saved.city.clone();
                    if self.msn.enabled {
                        self.msn.target = Some(city);
                        self.error = None;
                    } else {
                        self.request(move || forecast(city));
                    }
                }
            }
            if self.msn.target.is_none()
                && let Some(error) = self.error
            {
                ui.colored_label(ui.visuals().error_fg_color, error);
            }
            if self.pending.is_some() {
                ui.horizontal(|ui| {
                    ui.spinner();
                    ui.weak("Загрузка…");
                });
                ui.ctx().request_repaint_after(Duration::from_millis(150));
            }
        });
    }

    fn picker(&mut self, ui: &mut Ui, busy: bool) {
        if self.saved.is_some() {
            let mut select = None;
            let mut forget = None;
            ui.weak("Сохранённые прогнозы");
            let saved = self
                .saved
                .iter()
                .map(|s| s.as_ref())
                .chain(self.others.iter());
            for (i, s) in saved.enumerate() {
                ui.push_id(i, |ui| {
                    ui.horizontal(|ui| {
                        let label = s.city.label();
                        let caption = format!(
                            "{}   {}",
                            label,
                            self.units.temp(s.data.current.temperature_2m)
                        );
                        let width = (ui.available_width() - 56.).max(72.);
                        if ui
                            .add_enabled(
                                !busy,
                                Button::new(caption)
                                    .selected(i == 0)
                                    .truncate()
                                    .min_size(vec2(width, 30.)),
                            )
                            .on_hover_text(&label)
                            .clicked()
                        {
                            select = Some(i);
                        }
                        if i > 0
                            && ui
                                .add_enabled(!busy, Button::new("×"))
                                .on_hover_text("Убрать из сохранённых городов")
                                .clicked()
                        {
                            forget = Some(i - 1);
                        }
                    })
                });
            }
            if let Some(i) = select {
                if i == 0 {
                    self.close_picker();
                } else {
                    let snapshot = self.others.remove(i - 1);
                    self.activate(Box::new(snapshot));
                }
                return;
            }
            if let Some(i) = forget {
                self.others.remove(i);
            }
            ui.add_space(8.);
        }
        ui.horizontal_wrapped(|ui| {
            ui.label("Добавить город");
            if self.msn.selector(ui, busy, false) {
                self.error = None;
            }
        });
        if self.others.len() == MAX_CITIES - 1 {
            ui.weak("Сохраняются последние 8 городов. При добавлении нового самый давний прогноз уйдёт из списка.");
        }
        let mut submit = false;
        ui.horizontal(|ui| {
            let width = (ui.available_width() - 89.).max(65.);
            let field = ui.add_enabled(
                !busy,
                TextEdit::singleline(&mut self.query)
                    .hint_text("Название города")
                    .char_limit(100)
                    .desired_width(width),
            );
            if field.changed() {
                self.matches.clear();
                self.error = None;
            }
            let ready = !busy && self.query.trim().chars().count() >= 2;
            let enter = field.lost_focus() && ui.ctx().input(|i| i.key_pressed(egui::Key::Enter));
            submit = ui.add_enabled(ready, Button::new("Найти")).clicked() || (ready && enter);
        });
        if submit {
            self.matches.clear();
            if self.msn.safe_query(&self.query) {
                let query = self.query.clone();
                self.request(move || cities(&query));
            } else {
                self.error = Some("Введите только название города.");
            }
        }
        ui.horizontal_wrapped(|ui| {
            if self.saved.is_some() && ui.add_enabled(!busy, Button::new("Назад")).clicked() {
                self.close_picker();
            }
            credit(ui);
        });
        if !self.msn.enabled
            && self.matches.is_empty()
            && self.pending.is_none()
            && self.error.is_none()
        {
            ui.weak("Нажмите «Найти», чтобы отправить название в Open-Meteo. Выберите город из списка для загрузки прогноза.");
        }
        if self.msn.enabled {
            ui.weak(
                "Поиск города через Open-Meteo. После выбора города подтвердите отправку в MSN.",
            );
        }
        for city in &self.matches {
            let label = city.label();
            let button = Button::new(label.as_str())
                .truncate()
                .min_size(vec2(ui.available_width(), 26.));
            if ui
                .add_enabled(!busy, button)
                .on_hover_text(label.as_str())
                .clicked()
            {
                let city = city.clone();
                if self.msn.enabled {
                    self.msn.target = Some(city);
                    self.error = None;
                } else {
                    self.request(move || forecast(city));
                }
                break;
            }
        }
    }
}

fn condition(code: u8) -> &'static str {
    match code {
        0 => "Ясно",
        1 => "Малооблачно",
        2 => "Облачно",
        3 => "Пасмурно",
        45 | 48 => "Туман",
        51..=55 => "Морось",
        56 | 57 | 66 | 67 => "Ледяной дождь",
        61..=65 => "Дождь",
        71..=77 | 85 | 86 => "Снег",
        80..=82 => "Ливень",
        95 => "Гроза",
        96 | 99 => "Град",
        _ => "Нет данных",
    }
}

fn credit(ui: &mut Ui) {
    ui.small("Поиск городов");
    ui.hyperlink_to(
        RichText::new("Open-Meteo").small(),
        "https://open-meteo.com/",
    );
    ui.hyperlink_to(
        RichText::new("GeoNames").small(),
        "https://www.geonames.org/",
    );
}

#[cfg(test)]
mod tests {
    use super::*;

    pub(super) fn fixture() -> Value {
        serde_json::json!({
            "city": {"name": "Очень длинное название города", "latitude": 52., "longitude": 13.},
            "received": 3000,
            "data": {
                "current": {"time":"2026-09-07T12:30","temperature_2m":12.2,"weather_code":2,"wind_speed_10m":3.1,"is_day":1},
                "daily": {"time":["2026-09-07","2026-09-08","2026-09-09"],"temperature_2m_max":[17,18,16],"temperature_2m_min":[6,8,7],"weather_code":[0,3,61]}
            }
        })
    }

    fn week() -> Value {
        let mut value = fixture();
        let data = &mut value["data"];
        data["current"]["relative_humidity_2m"] = 62.into();
        data["current"]["apparent_temperature"] = 10.into();
        let days = (7..14)
            .map(|n| format!("2026-09-{n:02}"))
            .collect::<Vec<_>>();
        let times = days
            .iter()
            .flat_map(|day| (0..24).map(move |h| format!("{day}T{h:02}:00")))
            .collect::<Vec<_>>();
        data["daily"] = serde_json::json!({"time":days,"temperature_2m_max":[17,18,16,16,15,14,12],"temperature_2m_min":[6,8,7,5,4,3,3],"weather_code":[0,3,61,95,77,1,45]});
        data["hourly"] = serde_json::json!({"time":times,"temperature_2m":vec![14;168],"weather_code":vec![1;168],"precipitation_probability":vec![35;168],"is_day":vec![1;168]});
        value
    }

    #[test]
    fn saved_cities_and_units_switch_offline() {
        let mut weather = Weather::new(&fixture());
        let mut v = week();
        v["city"]["latitude"] = 43.into();
        v["city"]["name"] = "Пример".into();
        weather.activate(serde_json::from_value(v.clone()).unwrap());
        weather.activate(serde_json::from_value(v).unwrap());
        weather.units = Units {
            pack: 3,
            fahrenheit: true,
            wind: Wind::Kmh,
        };
        let mut restored = Weather::new(&weather.value());
        assert_eq!(restored.others.len(), 1);
        assert_eq!(restored.units.temp(0.), "32°");
        assert_eq!(restored.units.speed(10.), "36 км/ч");
        let snapshot = restored.others.remove(0);
        restored.activate(Box::new(snapshot));
        assert!(restored.saved.as_ref().unwrap().data.hourly.is_none());
        assert_eq!(
            restored.others[0].data.hourly.as_ref().unwrap().time.len(),
            168
        );
        assert!(restored.pending.is_none());
        let path = restored.others[0].city.forecast_path();
        assert!(path.contains("forecast_days=7") && path.contains("hourly=temperature_2m"));
    }

    #[test]
    fn invalid_parallel_arrays_cannot_reach_the_view() {
        let mut v = week();
        v["data"]["hourly"]["weather_code"] = serde_json::json!([3]);
        assert!(Weather::new(&v).saved.is_none());
        let mut v = week();
        v["data"]["hourly"]["precipitation_probability"][99] = 135.into();
        assert!(Weather::new(&v).saved.is_none());
        let mut v = week();
        v["data"]["daily"]["temperature_2m_max"][4] = (-20).into();
        assert!(Weather::new(&v).saved.is_none());
    }

    #[test]
    fn city_name_is_one_utf8_query_parameter() {
        assert_eq!(
            search_path(" А Б&x=?% "),
            "/v1/search?count=6&language=ru&name=%D0%90%20%D0%91%26x%3D%3F%25"
        );
    }

    #[test]
    fn forecast_survives_offline_restart_and_failed_update() {
        fn assert_send<T: Send>() {}
        assert_send::<Weather>();
        let mut valid = Weather::new(&fixture());
        let before = valid.value();
        assert!(!before.is_null());
        assert_eq!(before, Weather::new(&before).value());
        assert!(valid.pending.is_none());
        let (tx, rx) = mpsc::channel();
        valid.pending = Some(rx);
        tx.send(Err(OFFLINE)).ok();
        valid.poll();
        assert_eq!(valid.error, Some(OFFLINE));
        assert_eq!(before, valid.value());
    }

    #[test]
    fn invalid_forecast_is_rejected_locally() {
        let mut broken = fixture();
        broken["city"]["latitude"] = 91.into();
        assert!(Weather::new(&broken).saved.is_none());
        let mut broken = fixture();
        broken["data"]["daily"]["time"] = serde_json::json!([]);
        assert!(Weather::new(&broken).saved.is_none());
    }

    #[test]
    fn panel_fits_and_does_not_request_on_open() {
        for size in [vec2(350., 190.), vec2(680., 514.)] {
            for mut weather in [
                Weather::default(),
                Weather::new(&fixture()),
                Weather::new(&week()),
            ] {
                let ctx = egui::Context::default();
                crate::style::fonts(&ctx);
                let output = ctx.run_ui(
                    egui::RawInput {
                        screen_rect: Some(egui::Rect::from_min_size(egui::Pos2::ZERO, size)),
                        ..Default::default()
                    },
                    |ui| {
                        weather.ui(ui);
                        assert!(ui.min_rect().width() <= size.x + 1.);
                    },
                );
                output.drop_without_applying_deltas();
                assert!(weather.pending.is_none());
            }
        }
    }
}
