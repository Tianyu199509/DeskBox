//! Glide Rust Studio. Preview and live instances always use separate runtime data.
//! Schema adapted from DeskBox 1.6.5 © 2026 Tianyu Zhu, GPL-3.0-only.
mod api;
mod graph;
mod handoff;
mod package;
mod render;
mod runtime;
mod table;
mod templates;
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

#[derive(Clone, Serialize, Deserialize)]
struct Draft {
    manifest: Value,
    #[serde(default)]
    run: Runtime,
}

impl Draft {
    fn parse(json: &str) -> Result<Self> {
        let manifest = graph::parse(json)?;
        let run = Runtime::new(&manifest);
        if !run.within_quota() {
            return Err("Слишком большой объём начальных данных".into());
        }
        Ok(Self { manifest, run })
    }
    fn name(&self) -> &str {
        field(&self.manifest, "name")
    }
}
pub fn validate(json: &str) -> Result<()> {
    Draft::parse(json).map(|_| ())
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
        self.source = serde_json::to_string_pretty(&draft.manifest).unwrap_or_default();
        self.staged = Some(draft);
        self.replacing = replacing;
        self.editing = false;
        self.error.clear();
        self.message.clear();
        self.session = self.session.wrapping_add(1);
    }

    fn cancel(&mut self) {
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
                manifest: draft.manifest.clone(),
                run,
            };
            index
        } else {
            if self.library.len() >= LIMIT {
                return Err(format!("В библиотеке уже {LIMIT} виджета"));
            }
            self.library.push(Draft {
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
                "Поддерживаются локальные виджеты схемы 1. Сеть, команды и JavaScript отключены.",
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
        ui.horizontal_wrapped(|ui| {
            if primary(ui, "Проверить и просмотреть").clicked() {
                match Draft::parse(&self.source) {
                    Ok(draft) => self.stage(draft, self.replacing),
                    Err(e) => self.error = e,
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
