//! Glide Rust Studio. Preview and live instances always use separate runtime data.
//! Schema adapted from DeskBox 1.6.5 © 2026 Tianyu Zhu, GPL-3.0-only.
mod api;
mod author;
pub(crate) use author::{exercise_options, specification, with_script};
mod compose;
mod graph;
mod handoff;
mod inspection;
pub(crate) use inspection::{capabilities, inspect, patch, schema};
mod package;
mod preview;
mod render;
mod runtime;
mod script;
mod sources;
mod table;
mod templates;
mod worker;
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
    #[serde(default, skip_serializing_if = "Option::is_none")]
    recipe: Option<Value>,
    manifest: Value,
    #[serde(default)]
    run: Runtime,
}

impl Draft {
    fn parse(json: &str) -> Result<Self> {
        let source = graph::parse(json)?;
        let (manifest, recipe) =
            if source.get("components").is_some() || source.get("events").is_some() {
                (compose::expand(&source)?, Some(source))
            } else {
                (source, None)
            };
        graph::check(&manifest)?;
        let run = Runtime::new(&manifest);
        if !run.within_quota() {
            return Err("Слишком большой объём начальных данных".into());
        }
        Ok(Self {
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
                    && let Ok(draft) = serde_json::from_value::<Draft>(item.clone())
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

    fn stage(&mut self, draft: Draft, replacing: Option<usize>) {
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
                recipe: draft.recipe.clone(),
                manifest: draft.manifest.clone(),
                run: Runtime::new(&draft.manifest),
            });
            self.library.len() - 1
        };
        self.active = index;
        self.cancel();
        self.gallery = false;
        self.filter.clear();
        self.message =
            "Виджет сохранён. Кнопка «На рабочий стол» закрепляет выбранный виджет.".into();
        Ok(())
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
            self.active = select;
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
                    .selectable_label(self.gallery, format!("Шаблоны · {}", templates::ALL.len()))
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
                    &format!("Локальные шаблоны   ·   {}", templates::ALL.len()),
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
                        for &(name, glyph, source) in templates::ALL {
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
