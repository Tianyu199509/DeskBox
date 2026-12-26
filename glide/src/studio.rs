//! Glide Rust Studio. Preview and live instances always use separate runtime data.
//! Schema adapted from DeskBox 1.6.5 © 2026 Tianyu Zhu, GPL-3.0-only.
mod api;
mod author;
mod bin_session;
mod bin_ui;
mod native_bin;
mod recycle;
mod shell_bin;
pub(crate) use author::{exercise_options, specification, with_script};
mod compose;
mod countdown;
mod directory;
mod drives;
mod external;
mod gallery;
mod guide;
pub(crate) use directory::ids as capability_ids;
pub(crate) use guide::{MODES, describe};
mod graph;
mod handoff;
mod host;
pub(crate) use host::Frame as HostFrame;
mod inference;
mod inputs;
mod inspection;
pub(crate) use inspection::{capabilities, inspect, patch, schema};
mod package;
mod picker;
mod preferences;
mod preview;
mod render;
mod rhythm;
pub(crate) use rhythm::TimerNotice;
mod runtime;
mod script;
mod sources;
mod table;
mod templates;
mod worker;
mod zones;
pub(crate) use worker::selftest as worker_selftest;
pub(crate) use worker::worker_entry;
#[cfg(test)]
mod tests;

use crate::style::*;
use eframe::egui::*;
use graph::field;
use runtime::Runtime;
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};

type Result<T> = std::result::Result<T, String>;
const LIMIT: usize = 24;
pub(crate) const SCRIPT_EXAMPLE: &str = r#"{
    "schemaVersion":1,"id":"glide.script","name":"Сценарий","state":{"count":0},
    "script":{"entry":"logic.js","inline":"export function bump(ctx){ ctx.state.count += 1; ctx.computed.double = ctx.state.count * 2; }"},
    "root":"main","elements":{
       "main":{"type":"Stack","children":["label","run"]},
       "label":{"type":"Text","style":"title","text":"Нажатия   ·   ${state.count}"},
       "run":{"type":"Button","variant":"accent","text":"Добавить","onClick":{"type":"script.run","fn":"bump"}}
    }
}"#;

#[derive(Clone, Serialize, Deserialize)]
struct Draft {
    #[serde(default = "external::instance_id")]
    instance: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    recipe: Option<Value>,
    manifest: Value,
    #[serde(default)]
    run: Runtime,
}

impl Draft {
    fn parse(json: &str) -> Result<Self> {
        let source = graph::parse(json)?;
        let (mut manifest, mut recipe) =
            if source.get("components").is_some() || source.get("events").is_some() {
                (compose::expand(&source)?, Some(source))
            } else {
                (source, None)
            };
        if manifest.get("settings").is_some() {
            if recipe.is_none() {
                recipe = Some(manifest.clone());
            }
            preferences::normalize(&mut manifest)?;
        }
        graph::check(&manifest)?;
        let run = Runtime::new(&manifest);
        if !run.within_quota() {
            return Err("Слишком большой объём начальных данных".into());
        }
        Ok(Self {
            instance: external::instance_id(),
            manifest,
            run,
            recipe,
        })
    }
    fn source(&self) -> &Value {
        self.recipe.as_ref().unwrap_or(&self.manifest)
    }
    fn name(&self) -> &str {
        field(&self.manifest, "name")
    }
}
pub fn validate(json: &str) -> Result<()> {
    Draft::parse(json).map(|_| ())
}
pub fn load_source(path: &std::path::Path) -> Result<String> {
    package::load(path)
}

#[derive(Default)]
pub struct Studio {
    assistant: Option<handoff::Handoff>,
    active: usize,
    library: Vec<Draft>,
    retained: Vec<Value>,
    staged: Option<Draft>,
    replacing: Option<usize>,
    source: String,
    script_source: Option<String>,
    editing: bool,
    gallery: bool,
    filter: String,
    message: String,
    error: String,
    session: u64,
}

impl Studio {
    pub fn new(value: &Value) -> Self {
        let mut state = Self::default();
        if let Some(items) = value["library"].as_array() {
            for item in items {
                if state.library.len() < LIMIT
                    && let Ok(mut draft) = serde_json::from_value::<Draft>(item.clone())
                    && preferences::normalize(&mut draft.manifest).is_ok()
                    && graph::check(&draft.manifest).is_ok()
                    && draft.run.within_quota()
                {
                    state.library.push(draft);
                } else {
                    state.retained.push(item.clone());
                    state.error = "Часть виджетов не поддерживается или превышен лимит. Исходные записи сохранены.".into();
                }
            }
        }
        state.active = (value["active"].as_u64().unwrap_or_default() as usize)
            .min(state.library.len().saturating_sub(1));
        state
    }

    pub fn value(&self) -> Value {
        let mut value = json!({"active":self.active,"library":self.library});
        if let Some(items) = value["library"].as_array_mut() {
            items.extend(self.retained.iter().cloned());
        }
        value
    }

    // Entry point for external proposals. Never overwrite an in-progress edit.
    pub fn preview(&mut self, json: &str) -> Result<()> {
        if self.staged.is_some() || self.editing || self.assistant.is_some() {
            return Err("Завершите открытый предпросмотр в студии".into());
        }
        let draft = Draft::parse(json)?;
        self.stage(draft, None);
        Ok(())
    }

    fn stage(&mut self, mut draft: Draft, replacing: Option<usize>) {
        // Never let a preview inherit worker channels or private source grants.
        draft.run = draft.run.merged(&draft.manifest);
        self.source = serde_json::to_string_pretty(draft.source()).unwrap_or_default();
        self.staged = Some(draft);
        self.replacing = replacing;
        self.editing = false;
        self.error.clear();
        self.message.clear();
        self.session = self.session.wrapping_add(1);
    }

    fn cancel(&mut self) {
        self.script_source = None;
        self.staged = None;
        self.replacing = None;
        self.editing = false;
        self.source.clear();
        self.error.clear();
        self.message.clear();
    }

    fn confirm(&mut self) -> Result<()> {
        if self.editing {
            return Err("Сначала проверьте JSON в предпросмотре".into());
        }
        let draft = self.staged.as_ref().ok_or("Нет виджета для применения")?;
        // Keep live data on update. Never import sample values typed in the preview.
        let index = if let Some(index) = self.replacing {
            let old = self.library.get_mut(index).ok_or("Виджет не найден")?;
            let run = old.run.merged(&draft.manifest);
            if !run.within_quota() {
                return Err("Новые данные не помещаются в виджет".into());
            }
            *old = Draft {
                instance: old.instance.clone(),
                recipe: draft.recipe.clone(),
                manifest: draft.manifest.clone(),
                run,
            };
            index
        } else {
            if self.library.len() >= LIMIT {
                return Err(format!("В библиотеке уже {LIMIT} виджета"));
            }
            self.library.push(Draft {
                instance: external::instance_id(),
                recipe: draft.recipe.clone(),
                manifest: draft.manifest.clone(),
                run: Runtime::new(&draft.manifest),
            });
            self.library.len() - 1
        };
        self.select_widget(index);
        self.cancel();
        self.gallery = false;
        self.filter.clear();
        self.message =
            "Виджет сохранён. Кнопка «На рабочий стол» закрепляет выбранный виджет.".into();
        Ok(())
    }

    pub(crate) fn disconnect_bin(&mut self) {
        if let Some(draft) = self.library.get_mut(self.active) {
            draft.run.bin.disconnect(&mut draft.run.sources.values);
        }
    }

    fn select_widget(&mut self, index: usize) {
        if self.active != index {
            self.disconnect_bin();
            self.active = index;
        }
    }

    fn choose(&mut self, ui: &mut Ui) {
        let mut select = self.active;
        if self.library.len() > 1 {
            ComboBox::from_id_salt("local-widgets")
                .width(ui.available_width().clamp(110., 260.))
                .selected_text(ellipsis(
                    ui,
                    self.library[self.active].name(),
                    bold(13.),
                    190.,
                ))
                .show_ui(ui, |ui| {
                    for (i, draft) in self.library.iter().enumerate() {
                        ui.selectable_value(&mut select, i, format!("{}. {}", i + 1, draft.name()));
                    }
                });
            self.select_widget(select);
        } else if let Some(d) = self.library.first() {
            ui.label(RichText::new(d.name()).font(bold(16.)));
        }
    }

    fn live(&mut self, ui: &mut Ui) {
        self.choose(ui);
        if let Some(draft) = self.library.get_mut(self.active) {
            ui.add_space(6.);
            ui.push_id(
                ("live", self.active, field(&draft.manifest, "id").to_owned()),
                |ui| {
                    render::display(ui, draft, true);
                },
            );
        } else {
            caption(ui, "Откройте студию и добавьте свой первый виджет.");
        }
    }

    pub fn widget(&mut self, ui: &mut Ui) {
        ScrollArea::vertical()
            .id_salt("pinned-studio")
            .auto_shrink([false, false])
            .show(ui, |ui| self.live(ui));
    }

    fn import(&mut self) {
        if let Some(path) = rfd::FileDialog::new()
            .set_title("Открыть виджет")
            .add_filter("Виджет", &["dbxwidget", "json"])
            .pick_file()
            && let Err(error) = package::load(&path).and_then(|s| self.preview(&s))
        {
            self.error = error;
        }
    }

    fn export(&mut self, ext: &str) {
        let Some(draft) = self.library.get(self.active) else {
            return;
        };
        let Some(path) = rfd::FileDialog::new()
            .set_title("Экспортировать только описание виджета")
            .add_filter("Виджет", &[ext])
            .set_file_name(format!("widget.{ext}"))
            .save_file()
        else {
            return;
        };
        let path = if path.extension().is_none() {
            path.with_extension(ext)
        } else {
            path
        };
        match package::save(&path, draft) {
            Ok(_) => self.message = "Сохранён только шаблон. Ваши записи в него не входят.".into(),
            Err(e) => self.error = e,
        }
    }

    fn home(&mut self, ui: &mut Ui) {
        ui.horizontal_wrapped(|ui| {
            if primary(ui, "Импорт")
                .on_hover_text("Открыть .dbxwidget или .json")
                .clicked()
            {
                self.import();
            }
            if ui.button("Новый JSON").clicked() {
                self.source = r#"{
  "schemaVersion": 1,
  "id": "glide.custom",
  "name": "Мой виджет",
  "root": "main",
  "elements": {
    "main": {"type": "Text", "text": "Привет!", "style": "title"}
  }
}"#
                .into();
                self.editing = true;
                self.session = self.session.wrapping_add(1);
            }
            if ui
                .button("JavaScript")
                .on_hover_text("Открыть пример с logic.js в редакторе")
                .clicked()
            {
                self.source = SCRIPT_EXAMPLE.to_owned();
                self.editing = true;
                self.session = self.session.wrapping_add(1);
            }
            if ui.button("Создать с ИИ").clicked() {
                self.assistant = Some(handoff::Handoff::default());
                self.message.clear();
                self.error.clear();
                self.session = self.session.wrapping_add(1);
            }
            if !self.library.is_empty() {
                if ui
                    .selectable_label(
                        self.gallery,
                        format!("Шаблоны · {}", (templates::ALL.len() + gallery::ALL.len())),
                    )
                    .clicked()
                {
                    self.gallery = !self.gallery;
                    self.session = self.session.wrapping_add(1);
                }
                if ui.button("Изменить").clicked() {
                    self.stage(self.library[self.active].clone(), Some(self.active));
                    self.editing = true;
                }
                ui.menu_button("Экспорт", |ui| {
                    caption(ui, "Только шаблон, без записей");
                    for ext in ["dbxwidget", "json"] {
                        if ui.button(format!("Сохранить .{ext}")).clicked() {
                            ui.close();
                            self.export(ext);
                        }
                    }
                });
            }
        });
        ui.add_space(8.);
        if self.library.is_empty() || self.gallery {
            ui.horizontal_wrapped(|ui| {
                caption(
                    ui,
                    &format!(
                        "Локальные шаблоны   ·   {}",
                        (templates::ALL.len() + gallery::ALL.len())
                    ),
                );
                ui.add(
                    TextEdit::singleline(&mut self.filter)
                        .desired_width(176.)
                        .char_limit(64)
                        .hint_text("Найти шаблон"),
                );
                if !self.filter.is_empty() && glyph(ui, CLOSED, "Сбросить поиск").clicked()
                {
                    self.filter.clear();
                }
            });
            let search = self.filter.trim().to_lowercase().replace('ё', "е");
            let mut found = false;
            ScrollArea::vertical()
                .id_salt(("gallery", &search))
                .max_height(if ui.available_height() >= 360. {
                    236.
                } else {
                    186.
                })
                .auto_shrink([false, true])
                .show(ui, |ui| {
                    let width = ui.available_width();
                    let columns = (width / 158.).floor().clamp(1., 3.) as usize;
                    let tile = ((width + ui.spacing().item_spacing.x) / columns as f32
                        - ui.spacing().item_spacing.x)
                        .floor()
                        .max(1.);
                    ui.horizontal_wrapped(|ui| {
                        for &(name, glyph, source) in templates::ALL.iter().chain(gallery::ALL) {
                            if !name.to_lowercase().replace('ё', "е").contains(&search) {
                                continue;
                            }
                            found = true;
                            let (rect, res) =
                                ui.allocate_exact_size(vec2(tile, 42.), Sense::click());
                            let res = res
                                .on_hover_cursor(CursorIcon::PointingHand)
                                .on_hover_text(name);
                            ui.painter().rect_filled(rect, 11, well(ui));
                            ui.painter().text(
                                rect.left_center() + vec2(19., 0.),
                                Align2::CENTER_CENTER,
                                glyph,
                                symbols(15.),
                                accent(ui),
                            );
                            ui.painter().text(
                                rect.left_center() + vec2(36., 0.),
                                Align2::LEFT_CENTER,
                                ellipsis(ui, name, bold(13.), tile - 44.),
                                bold(13.),
                                ui.visuals().text_color(),
                            );
                            if res.hovered() || res.has_focus() {
                                ring(ui, res.rect, 11);
                            }
                            if res.clicked()
                                && let Err(e) = self.preview(source)
                            {
                                self.error = e;
                            }
                        }
                    });
                    if !found {
                        caption(ui, "Нет подходящих шаблонов");
                    }
                });
            ui.add_space(8.);
        }
        if self.library.is_empty() {
            ui.separator();
            title(ui, "Соберите свой виджет");
            ui.label("Выберите шаблон и попробуйте его в предпросмотре. В JSON можно поменять надписи, цвета, поля и действия.");
            caption(
                ui,
                "Локальные виджеты схемы 1. Сценариям нужно отдельное разрешение. Сеть и команды для них отключены.",
            );
        } else {
            Frame::new()
                .inner_margin(14)
                .corner_radius(16)
                .fill(layer(ui))
                .show(ui, |ui| {
                    ui.set_min_width(ui.available_width().max(0.));
                    self.live(ui);
                });
        }
    }

    fn editor(&mut self, ui: &mut Ui) {
        if let Some(code) = &mut self.script_source {
            let mut save = false;
            let mut discard = false;
            ui.horizontal_wrapped(|ui| {
                save = primary(ui, "Вернуть код в JSON").clicked();
                discard = ui.button("Отменить правки кода").clicked();
            });
            caption(ui, "logic.js   ·   до 128 КБ   ·   код пока не выполняется");
            ui.label("Для запуска задайте в манифесте действие script.run с полем fn. Доступны функции onInit(ctx), onTick(ctx) и обработчики кнопок.");
            ui.add(
                TextEdit::multiline(code)
                    .code_editor()
                    .id_salt(("studio-js", self.session))
                    .desired_width(ui.available_width())
                    .desired_rows(15)
                    .char_limit(128 * 1024),
            );
            if save {
                match graph::parse(&self.source) {
                    Ok(mut doc)
                        if doc.is_object()
                            && (doc["script"].is_null() || doc["script"].is_object())
                            && !code.trim().is_empty()
                            && code.len() <= 128 * 1024 =>
                    {
                        doc["script"]["entry"] = Value::from("logic.js");
                        doc["script"]["inline"] = Value::from(code.as_str());
                        if let Ok(json) = serde_json::to_string_pretty(&doc) {
                            self.source = json;
                            self.error.clear();
                            discard = true;
                        }
                    }
                    _ => {
                        self.error =
                            "Проверьте манифест и длину сценария. Нужен непустой файл до 128 КБ."
                                .into()
                    }
                }
            }
            if discard {
                self.script_source = None;
                self.session = self.session.wrapping_add(1);
            }
            return;
        }
        ui.horizontal_wrapped(|ui| {
            if primary(ui, "Проверить и просмотреть").clicked() {
                match Draft::parse(&self.source) {
                    Ok(draft) => self.stage(draft, self.replacing),
                    Err(e) => self.error = e,
                }
            }
            if ui.button("Править logic.js").clicked(){
                match graph::parse(&self.source){
                    Ok(doc) if doc.is_object()=> {
                        self.script_source=Some(doc["script"]["inline"].as_str().unwrap_or("export function onInit(ctx) {\n  ctx.computed.ready = true;\n}").to_owned());
                        self.session=self.session.wrapping_add(1);
                    }
                    _=>self.error="Сначала исправьте JSON манифеста".into()
                }
            }
            if ui.button("Отменить").clicked() {
                self.cancel();
            }
        });
        if !self.editing {
            return;
        }
        caption(ui, "Манифест JSON   ·   схема 1   ·   до 2 МБ");
        ui.collapsing("Локальные источники данных", |ui| {
            ui.label(
                "Добавьте массив sources в манифест. В поле text используйте выражения из списка.",
            );
            for (name, sample) in [
                ("clock", "${$clock.fullTime}"),
                ("calendar", "${$calendar.weekday}"),
                (
                    "systemMetrics",
                    "${$sys.cpu.percent}%  ·  ${$sys.memory.summaryText}",
                ),
                ("deviceState", "${$device.battery.statusText}"),
            ] {
                ui.label(format!("{name}    {sample}"));
            }
            ui.code(r#""sources": [{"type":"systemMetrics"}]"#);
        });
        ui.add(
            TextEdit::multiline(&mut self.source)
                .code_editor()
                .id_salt(("edit", self.session))
                .desired_rows(14)
                .desired_width(ui.available_width())
                .char_limit(package::MAX),
        );
    }

    fn show_preview(&mut self, ui: &mut Ui) {
        ui.horizontal_wrapped(|ui| {
            let apply = if self.replacing.is_some() {
                "Применить изменения"
            } else {
                "Добавить виджет"
            };
            if primary(ui, apply).clicked()
                && let Err(e) = self.confirm()
            {
                self.error = e;
            }
            if ui.button("Изменить JSON").clicked() {
                self.editing = true;
            }
            if ui.button("Отменить").clicked() {
                self.cancel();
            }
        });
        let Some(draft) = self.staged.as_mut() else {
            return;
        };
        ui.add_space(6.);
        caption(ui, "Предпросмотр   ·   пробные записи не сохраняются");
        ui.label(RichText::new(draft.name()).font(bold(18.)));
        if !field(&draft.manifest, "description").is_empty() {
            ui.label(field(&draft.manifest, "description"));
        }
        Frame::new()
            .inner_margin(14)
            .corner_radius(16)
            .fill(layer(ui))
            .show(ui, |ui| {
                ui.set_width(ui.available_width().clamp(100., 420.));
                ui.push_id(("preview", self.session), |ui| {
                    render::display(ui, draft, false)
                });
            });
        ui.collapsing("Посмотреть JSON", |ui| {
            ui.add(Label::new(RichText::new(&self.source).monospace()).wrap());
        });
    }

    pub fn ui(&mut self, ui: &mut Ui) {
        ScrollArea::vertical()
            .id_salt(("studio", self.session, self.editing, self.staged.is_some()))
            .auto_shrink([false, false])
            .show(ui, |ui| {
                let error = !self.error.is_empty();
                if error || !self.message.is_empty() {
                    ui.horizontal_wrapped(|ui| {
                        if error {
                            ui.colored_label(ui.visuals().error_fg_color, &self.error);
                        } else {
                            ui.label(&self.message);
                        }
                        if glyph(ui, CLOSED, "Закрыть").clicked() {
                            self.error.clear();
                            self.message.clear();
                        }
                    });
                }
                if self.assistant.is_some() {
                    self.handoff(ui);
                } else if self.editing {
                    self.editor(ui);
                } else if self.staged.is_some() {
                    self.show_preview(ui);
                } else {
                    self.home(ui);
                }
            });
    }
}

// Native renderer regression scenes. This entry point is only called from
// --check-ui and never loads external files, a user's tools or a live player.
impl Studio {
    pub(crate) fn fixture(&mut self, screen: &str) {
        if !crate::testing() || !screen.starts_with("studio-") {
            return;
        }
        let name = screen
            .strip_prefix("studio-")
            .unwrap_or("")
            .trim_end_matches("-light");
        let ident = match name {
            "world" => "glide.clock.world",
            "countdown" => "glide.countdown",
            "focus" => "glide.pomodoro",
            "system" => "glide.pulse",
            "agenda" => "glide.agenda",
            "feed" => "glide.news",
            "bin" => "glide.bin",
            "forecast" => "glide.forecast",
            _ => return,
        };
        let Some(mut draft) = templates::ALL
            .iter()
            .filter_map(|(_, _, s)| Draft::parse(s).ok())
            .find(|d| field(&d.manifest, "id") == ident)
        else {
            return;
        };
        match name {
            "system" => {
                draft.run.sources.values["sys"] = json!({
                    "cpu":{"percent":24,"history":"17,32,20,31,24,23,42,61,27,32,36,44,24"},
                    "memory":{"percent":48,"usedGb":7.7,"totalGb":16,"history":"45,45,46,47,47,46,46,46,48,48,48,48"},
                    "uptime":{"text":"5 ч 48 мин"}
                });
            }
            "agenda" => {
                draft.run.rows.insert("events".into(),vec![
                    json!({"id":"planning","time":"09:30","event":"План на неделю","day":"Пн"}),
                    json!({"id":"meeting","time":"11:00","event":"Встреча с командой","day":"Пн"}),
                    json!({"id":"walk","time":"18:30","event":"Прогулка в парке","day":"Пн"}),
                ]);
            }
            "feed" => {
                draft.run.rows.insert("articles".into(),vec![
                    json!({"id":"1","title":"В парке снова открыли летнюю читальню","author":"Городские события"}),
                    json!({"id":"2","title":"Фестиваль науки пройдёт в выходные","author":"Афиша города"}),
                    json!({"id":"3","title":"Обновили расписание электричек","author":"Транспорт"}),
                ]);
            }
            "forecast" => {
                draft.run.rows.insert("forecast".into(),vec![
                    json!({"id":"1","weekday":"Сегодня","condition":"Небольшой снег","range":"−6…−4°"}),
                    json!({"id":"2","weekday":"Завтра","condition":"Ясно","range":"−8…−5°"}),
                    json!({"id":"3","weekday":"Пятница","condition":"Облачно","range":"−7…−3°"}),
                ]);
            }
            "countdown" => {
                let now = chrono::Local::now().date_naive();
                let rows = vec![
                    json!({"id":"day","title":"Поездка к морю","date":(now+chrono::Days::new(12)).to_string(),"createdDate":(now-chrono::Days::new(15)).to_string(),"pinned":true}),
                    json!({"id":"friend","title":"Встреча с друзьями","date":(now+chrono::Days::new(3)).to_string()}),
                    json!({"id":"start","title":"Первый день проекта","date":(now-chrono::Days::new(72)).to_string()}),
                ];
                draft.run.rows.insert("events".into(), rows);
            }
            "focus" => {
                draft
                    .run
                    .state
                    .insert("currentTask".into(), Value::from("Подготовить проект"));
                draft.run.timer("pomodoro.toggle", &Value::Null).ok();
            }
            _ => (),
        }
        *self = Self {
            library: vec![draft],
            ..Default::default()
        };
    }
}
