//! Optional Chat Completions via a user-entered HTTPS URL. No default endpoint,
//! credential store, background retries or automatic publication of responses.
use super::{
    Result,
    handoff::{clean_reply, prompt},
    package,
};
use crate::{backup, http, style::*};
use eframe::egui::*;
use serde_json::{Value, json};
use std::{
    sync::mpsc::{self, Receiver, TryRecvError},
    time::Duration,
};
use url::Url;
use windows::core::{HSTRING, PCWSTR};

#[derive(Default)]
pub(super) struct Api {
    endpoint: String,
    model: String,
    token: String,
    review: Option<Proposal>,
    pending: Option<Receiver<Result<String>>>,
    status: String,
}

struct Proposal {
    url: Url,
    model: String,
    content: String,
}

impl Proposal {
    fn prepare(api: &Api, description: &str) -> Result<Self> {
        let url = backup::checked_url(&api.endpoint).map_err(
            |_| "Нужен полный HTTPS-адрес Chat Completions без параметров и учётных данных",
        )?;
        if api.endpoint.len() > 2048
            || api.endpoint.chars().any(|c| c.is_control() || c == '\\')
            || url.port() == Some(0)
        {
            return Err("Проверьте адрес API".into());
        }
        let model = api.model.trim();
        if model.is_empty() || model.len() > 256 || model.chars().any(char::is_control) {
            return Err("Укажите идентификатор модели".into());
        }
        if description.trim().is_empty() || description.chars().count() > 4096 {
            return Err("Опишите виджет в пределах 4096 символов".into());
        }
        if api.token.is_empty()
            || api.token.len() > 4096
            || !api.token.bytes().all(|b| b.is_ascii_graphic())
        {
            return Err("Введите ключ API без пробелов и переносов строк".into());
        }
        if api.token.len() >= 8
            && [&api.endpoint, &api.model, description]
                .iter()
                .any(|s| s.contains(api.token.as_str()))
        {
            return Err("Уберите ключ из адреса, имени модели и текста задания".into());
        }
        Ok(Self {
            url,
            model: model.to_owned(),
            content: prompt(description),
        })
    }

    fn body(&self) -> Vec<u8> {
        json!({"model":self.model,"messages":[{"role":"user","content":self.content}]})
            .to_string()
            .into_bytes()
    }

    fn send(self, token: String) -> Result<String> {
        if crate::testing() {
            return Err("Сеть отключена в тестовом режиме".into());
        }
        let host = HSTRING::from(self.url.host_str().ok_or("Нет сервера API")?);
        let headers = format!(
            "Authorization: Bearer {token}\r\nContent-Type: application/json\r\nAccept: application/json\r\n"
        );
        let data = http::request(
            PCWSTR(host.as_ptr()),
            self.url.port_or_known_default().unwrap_or(443),
            self.url.path(),
            "POST",
            &headers,
            &self.body(),
            package::MAX,
        )?;
        response(&data, &token)
    }
}

fn response(data: &[u8], token: &str) -> Result<String> {
    if data.len() > package::MAX {
        return Err("Ответ модели больше 2 МБ".into());
    }
    let value: Value = serde_json::from_slice(data).map_err(|_| "Сервер не вернул JSON")?;
    let content = value
        .pointer("/choices/0/message/content")
        .and_then(Value::as_str)
        .filter(|s| !s.trim().is_empty())
        .ok_or("В ответе нет текста Chat Completions")?;
    let raw = clean_reply(content)?;
    if token.len() >= 8
        && (raw.contains(token)
            || serde_json::from_str::<Value>(raw).is_ok_and(|v| v.to_string().contains(token)))
    {
        return Err("Сервер вернул ключ в тексте ответа. Ответ отклонён.".into());
    }
    Ok(raw.to_owned())
}

impl Api {
    pub fn active(&self) -> bool {
        self.pending.is_some() || self.review.is_some()
    }
    fn reset_host(&mut self) {
        self.token = String::new();
        self.review = None;
        self.status.clear();
    }
    fn start(&mut self, ctx: &Context) {
        let Some(proposal) = self.review.take() else {
            return;
        };
        let (tx, rx) = mpsc::channel();
        let secret = std::mem::take(&mut self.token);
        let ctx = ctx.clone();
        if std::thread::Builder::new()
            .name("widget-proposal".into())
            .spawn(move || {
                let _ = tx.send(proposal.send(secret));
                ctx.request_repaint();
            })
            .is_err()
        {
            self.status = "Не удалось начать запрос".into();
            return;
        }
        self.pending = Some(rx);
        self.status.clear();
    }
    pub fn show(&mut self, ui: &mut Ui, description: &str, reply: &mut String) {
        if let Some(rx) = &self.pending {
            match rx.try_recv() {
                Ok(Ok(raw)) => {
                    *reply = raw;
                    self.status = "Получен ответ. Просмотрите JSON перед проверкой.".into();
                }
                Ok(Err(e)) => self.status = e,
                Err(TryRecvError::Empty) => {
                    ui.horizontal(|ui| {
                        ui.spinner();
                        ui.label("Ожидаем ответ модели…");
                    });
                    ui.ctx().request_repaint_after(Duration::from_millis(250));
                    return;
                }
                Err(TryRecvError::Disconnected) => self.status = "Запрос прерван".into(),
            }
            self.pending = None;
        }
        if let Some(proposal) = &self.review {
            caption(ui, "Проверьте адрес, модель и полный текст перед отправкой");
            ui.label(proposal.url.as_str());
            ui.label(format!("Модель  ·  {}", proposal.model));
            Frame::new()
                .fill(well(ui))
                .inner_margin(10)
                .corner_radius(12)
                .show(ui, |ui| {
                    ScrollArea::vertical()
                        .max_height(196.)
                        .id_salt("review-prompt")
                        .show(ui, |ui| {
                            ui.add(Label::new(&proposal.content).wrap());
                        });
                });
            ui.label("Ключ будет передан в заголовке авторизации этому серверу. Провайдер может списать плату за запрос.");
            ui.horizontal_wrapped(|ui| {
                if primary(ui, "Подтвердить и отправить").clicked() {
                    self.start(ui.ctx());
                }
                if ui.button("Назад к настройкам").clicked() {
                    self.review = None;
                }
            });
            return;
        }
        caption(ui, "Полный HTTPS-адрес Chat Completions");
        if ui
            .add(
                TextEdit::singleline(&mut self.endpoint)
                    .desired_width(ui.available_width())
                    .char_limit(2048)
                    .hint_text("Адрес поставщика с путём /v1/chat/completions"),
            )
            .changed()
        {
            self.reset_host();
        }
        ui.add(
            TextEdit::singleline(&mut self.model)
                .desired_width(ui.available_width())
                .char_limit(256)
                .hint_text("Идентификатор модели"),
        );
        let mut field = TextEdit::singleline(&mut self.token)
            .id_salt("byok-secret")
            .password(true)
            .desired_width(ui.available_width())
            .char_limit(4096)
            .hint_text("Ключ API для одного запроса")
            .show(ui);
        // Password mode masks rendering; clear the independent undo buffer as well.
        field.state.clear_undoer();
        caption(
            ui,
            "Ключ хранится в памяти до отправки, смены адреса или закрытия формы.",
        );
        if primary(ui, "Показать запрос").clicked() {
            match Proposal::prepare(self, description) {
                Ok(proposal) => {
                    self.review = Some(proposal);
                    self.status.clear();
                }
                Err(e) => self.status = e,
            }
        }
        if !self.status.is_empty() {
            ui.label(&self.status);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn setup() -> Api {
        Api {
            endpoint: "https://api.example.org:8443/v1/chat/completions".into(),
            model: "demo".into(),
            token: "mock-passphrase".into(),
            ..Default::default()
        }
    }
    #[test]
    fn preview_body_matches_the_review_and_does_not_contain_secrets() {
        let mut api = setup();
        let plan = Proposal::prepare(&api, "Трекер").unwrap();
        let data: Value = serde_json::from_slice(&plan.body()).unwrap();
        assert_eq!(
            data,
            json!({"model":"demo","messages":[{"role":"user","content":plan.content}]})
        );
        assert!(!data.to_string().contains(&api.token));
        assert_eq!(plan.url.port(), Some(8443));
        assert!(crate::testing());
        assert!(plan.send(api.token.clone()).is_err()); // tests never use the network
        api.review = Some(Proposal::prepare(&api, "Трекер").unwrap());
        api.reset_host();
        assert!(api.token.is_empty() && !api.active());
    }

    #[test]
    fn review_is_ephemeral_and_does_not_start_a_request() {
        let ctx = Context::default();
        crate::style::fonts(&ctx);
        crate::style::theme(&ctx, true);
        let mut form = crate::studio::handoff::Handoff::default();
        form.direct = true;
        form.api = setup();
        form.api.review = Some(Proposal::prepare(&form.api, "Пример").unwrap());
        let mut studio = crate::studio::Studio {
            assistant: Some(form),
            ..Default::default()
        };
        let input = RawInput {
            screen_rect: Some(Rect::from_min_size(Pos2::ZERO, vec2(510., 355.))),
            ..Default::default()
        };
        let output = ctx.run_ui(input, |ui| {
            studio.ui(ui);
            assert!(ui.min_rect().width() <= 512.);
        });
        assert!(!output.shapes.iter().any(
            |s| matches!(&s.shape,Shape::Text(t) if t.galley.text().contains("mock-passphrase"))
        ));
        output.drop_without_applying_deltas();
        let api = &studio.assistant.as_ref().unwrap().api;
        assert!(api.review.is_some() && api.pending.is_none());
        assert_eq!(studio.value(), json!({"active":0,"library":[]}));
    }

    #[test]
    fn reject_untrusted_urls_headers_and_missing_content() {
        let mut api = setup();
        for bad in [
            "http://api.example.org/v1/chat/completions",
            "https://u:p@api.example.org/ai",
            "https://api.example.org/ai?key=a",
        ] {
            api.endpoint = bad.to_owned();
            assert!(Proposal::prepare(&api, "Трекер").is_err());
        }
        let mut api = setup();
        api.token.push_str("\r\nHost: other");
        assert!(Proposal::prepare(&api, "Трекер").is_err());
        let api = setup();
        assert!(Proposal::prepare(&api, &api.token).is_err());
        assert!(response(b"{}", &api.token).is_err());
        let encode = |s: &str| {
            json!({"choices":[{"message":{"content":s}}]})
                .to_string()
                .into_bytes()
        };
        assert!(response(&encode(&api.token), &api.token).is_err());
        let raw = response(&encode(crate::studio::templates::ALL[0].2), &api.token).unwrap();
        let mut studio = crate::studio::Studio::default();
        studio.preview(&raw).unwrap();
        assert_eq!(studio.value()["library"], json!([]));
    }
}
