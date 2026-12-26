//! Manual chat handoff is the default. HTTPS mode requires a separate review.
use super::{Result, Studio, package, templates};
use crate::style::*;
use eframe::egui::*;

#[derive(Default)]
pub(super) struct Handoff {
    description: String,
    reply: String,
    pub direct: bool,
    pub api: super::api::Api,
}

pub(super) fn prompt(request: &str) -> String {
    format!(
        r#"Создай виджет Glide Rust по описанию пользователя в конце задания. Верни один JSON-объект на русском языке, без разметки и пояснений.
Схема 1. Обязательны schemaVersion, id, name, root, elements. id и имена элементов состоят из букв, цифр, точек, дефисов и подчёркиваний. root указывает на ключ в elements. children содержит только ключи элементов. Используй максимум 256 элементов и 16 уровней, ширину до 320 точек. Не используй script, view, сеть, URL, команды, файлы, разрешения, ключи, реальные имена и данные.
Контейнеры Stack, Wrap, Card, Expander. Для горизонтального Stack задай orientation «horizontal». Отображение Text со style «caption», «bodyStrong», «title», «hero» или «mono», Badge, Divider, Spacer, ProgressBar и RingGauge с числовыми value и max, KeyValueRow, StatCard. Для кнопок Button используй text, variant «accent» и onClick. Input, TextArea, Slider, NumberBox, CheckBox, Toggle, Segmented и Select привязывай полем bind к state.key с объявленным начальным значением в state. Для выбора options используй пары value и label. Цвета accent, secondary, success, warning, danger.
Для выражений подходят ${{state.key}}, ${{$item.key}}, ${{$value}}, +, -, *, /, сравнения ==, !=, >, <, >=, <=, &&, ||, !. Видимость через when. Действия onClick и onChange — один объект или массив. Возможны state.set, state.toggle, state.increment с key и value. Экран должен работать без сценариев.
Для записей объяви "collections":{{"records":{{"maxItems":100}}}}. Для List задай collection «records» и itemTemplate с ключом элемента строки. Для Table задай collection, searchable и columns из объектов key, header, type (text, number или checkbox), editable, aggregate (sum, avg, min, max, count). Используй collection.prepend, collection.append, collection.update, collection.remove с collection, item и targetId «${{$item.id}}» для изменений. Для часов доступны только sources [{{"type":"clock","intervalMs":1000}}] и ${{$clock.fullTime}}, ${{$clock.date}}, ${{$clock.utcTime}}.
Пример корректного манифеста
{}
Описание пользователя
{}"#,
        templates::ALL[0].2,
        request.trim()
    )
}

pub(super) fn clean_reply(reply: &str) -> Result<&str> {
    let reply = reply.trim();
    let Some(body) = reply
        .strip_prefix("~~~")
        .or_else(|| reply.strip_prefix("\x60\x60\x60"))
    else {
        return Ok(reply);
    };
    let (lang, json) = body.split_once('\n').ok_or("В ответе нет JSON")?;
    if !lang.trim().is_empty() && !lang.trim().eq_ignore_ascii_case("json") {
        return Err("Ожидался ответ в формате JSON".into());
    }
    let json = json
        .trim()
        .strip_suffix(&reply[..3])
        .ok_or("Незаконченный блок JSON")?;
    Ok(json.trim())
}

impl Studio {
    pub(super) fn handoff(&mut self, ui: &mut Ui) {
        let Some(form) = &mut self.assistant else {
            return;
        };
        title(ui, "Виджет с помощью ИИ");
        ui.add_enabled_ui(!form.api.active(), |ui| {
            ui.horizontal_wrapped(|ui| {
                if ui
                    .selectable_value(&mut form.direct, false, "Вручную через чат")
                    .changed()
                {
                    form.api = super::api::Api::default();
                }
                ui.selectable_value(&mut form.direct, true, "Свой API");
            })
        });
        if !form.direct {
            ui.label("Опишите виджет. Скопируйте запрос в выбранный чат и верните сюда ответ.");
        }
        caption(
            ui,
            "В запрос входят ваше описание и пример счётчика. Записи и настройки виджетов остаются на компьютере.",
        );
        ui.add_enabled(
            !form.api.active(),
            TextEdit::multiline(&mut form.description)
                .desired_width(ui.available_width())
                .desired_rows(3)
                .char_limit(4096)
                .hint_text("Например, список книг с отметками о прочтении и счётчиком"),
        );
        if form.direct {
            form.api.show(ui, &form.description, &mut form.reply);
        } else if ui
            .add_enabled_ui(!form.description.trim().is_empty(), |ui| {
                primary(ui, "Скопировать запрос")
            })
            .inner
            .clicked()
        {
            ui.ctx().copy_text(prompt(&form.description));
            self.message = "Запрос скопирован. Вставьте его в чат с ИИ.".into();
            self.error.clear();
        }
        ui.add_space(10.);
        if !form.api.active() {
            ui.horizontal_wrapped(|ui| {
                caption(ui, "Ответ в формате JSON");
                if ui.button("Вставить из буфера").clicked() {
                    match arboard::Clipboard::new().and_then(|mut clip| clip.get_text()) {
                        Ok(raw) if raw.len() <= package::MAX => {
                            form.reply = raw;
                            self.error.clear();
                        }
                        Ok(_) => self.error = "Текст в буфере больше 2 МБ".into(),
                        Err(_) => self.error = "Нет доступного текста в буфере обмена".into(),
                    }
                }
            });
            ui.add(
                TextEdit::multiline(&mut form.reply)
                    .code_editor()
                    .desired_width(ui.available_width())
                    .desired_rows(6)
                    .char_limit(package::MAX)
                    .hint_text("Вставьте JSON из ответа"),
            );
            if primary(ui, "Проверить и просмотреть").clicked() {
                let proposed = clean_reply(&form.reply).map(str::to_owned);
                match proposed.and_then(|s| super::Draft::parse(&s)) {
                    Ok(draft) => {
                        self.assistant = None;
                        self.stage(draft, None);
                    }
                    Err(e) => self.error = e,
                }
            }
        }
        if ui.button("Вернуться в студию").clicked() {
            self.assistant = None;
            self.cancel();
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn external_ai_handoff_is_local_and_requires_valid_json() {
        let request = prompt("Моя задача");
        assert!(request.contains("Моя задача"));
        assert!(request.contains(templates::ALL[0].2));
        let fenced = format!("\x60\x60\x60json\n{}\n\x60\x60\x60", templates::ALL[0].2);
        crate::studio::validate(clean_reply(&fenced).unwrap()).unwrap();
        assert!(clean_reply("~~~js\nbad\n~~~").is_err());
        assert!(clean_reply("~~~json\n{}").is_err());
    }
}
