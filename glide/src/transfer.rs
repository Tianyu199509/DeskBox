//! WebDAV scheduler. Session-only consent applies to one frozen destination.
pub(crate) mod verify;
use crate::{
    backup::{Scope, checked_url, webdav},
    model,
};
use eframe::egui::*;
use std::{
    path::Path,
    sync::mpsc::{self, Receiver},
    time::{Duration, Instant},
};
use url::Url;

#[derive(Default)]
pub struct Schedule {
    target: Option<Destination>,
    interval: usize,
    ask: bool,
    pending: Option<Receiver<Result<(), String>>>,
    status: String,
}
struct Destination {
    url: Url,
    login: String,
    pass: String,
    next: Instant,
    scope: Scope,
}
fn dated(url: &Url, stamp: &str) -> Result<Url, String> {
    let mut result = url.clone();
    let name = url.path().rsplit('/').next().unwrap_or_default();
    let base = name
        .strip_suffix(".json")
        .ok_or("Укажите имя файла с расширением .json")?;
    if base.is_empty() {
        return Err("Задайте имя файла".into());
    }
    result.set_path(&format!(
        "{}{}-{stamp}.json",
        &url.path()[..url.path().len() - name.len()],
        base
    ));
    Ok(result)
}
impl Schedule {
    fn delay(&self) -> Duration {
        Duration::from_secs([3600, 21600, 86400][self.interval.min(2)])
    }
    pub fn tick(&mut self, path: &Path) {
        if crate::testing() {
            return;
        }
        if let Some(rx) = &self.pending {
            match rx.try_recv() {
                Ok(Ok(())) => self.status = "Автокопия отправлена".into(),
                Ok(Err(e)) => self.status = e,
                Err(mpsc::TryRecvError::Empty) => return,
                Err(_) => self.status = "Связь прервалась".into(),
            }
            self.pending = None;
        }
        let now = Instant::now();
        let delay = self.delay();
        let Some(dst) = &mut self.target else { return };
        if now < dst.next {
            return;
        }
        dst.next = now + delay;
        let Ok(url) = dated(
            &dst.url,
            &chrono::Utc::now().format("%Y%m%d-%H%M%S").to_string(),
        ) else {
            return;
        };
        let (login, pass) = (dst.login.clone(), dst.pass.clone());
        let scope = dst.scope;
        let file = path.to_owned();
        let (tx, rx) = mpsc::channel();
        self.pending = Some(rx);
        self.status = "Отправка автокопии…".into();
        std::thread::spawn(move || {
            let result = model::load(&file)
                .and_then(|l| scope.encode(&l))
                .and_then(|bytes| webdav(url, login, pass, Some(bytes)).map(|_| ()));
            let _ = tx.send(result);
        });
    }
    pub fn ui(&mut self, ui: &mut Ui, url: &str, login: &str, pass: &mut String, scope: Scope) {
        if let Some(dst) = &self.target {
            ui.label(format!(
                "Копия по расписанию через {} мин.  ·  {}",
                dst.next
                    .saturating_duration_since(Instant::now())
                    .as_secs()
                    .div_ceil(60),
                dst.url
            ));
            ui.weak(format!("Разделы расписания — {}", dst.scope.label()));
            if ui.button("Выключить расписание").clicked() {
                self.target = None;
                self.status.clear();
            }
        } else {
            ui.horizontal_wrapped(|ui| {
                for (i, n) in ["Каждый час", "Каждые 6 часов", "Раз в сутки"]
                    .into_iter()
                    .enumerate()
                {
                    ui.selectable_value(&mut self.interval, i, n);
                }
                if ui
                    .add_enabled(
                        !crate::testing() && scope != Scope::default(),
                        Button::new("Настроить…"),
                    )
                    .clicked()
                {
                    self.ask = true;
                }
            });
            if self.ask && scope != Scope::default() {
                ui.label(format!("До выхода из Glide Rust отправлять копии на {url}? К имени добавится время. Сервер сможет прочитать разделы «{}». Пароль сохранится только в памяти.",scope.label()));
                if ui.button("Включить расписание").clicked() {
                    match checked_url(url).and_then(|u| dated(&u, "test").map(|_| u)) {
                        Ok(url) => {
                            self.target = Some(Destination {
                                scope,
                                url,
                                login: login.to_owned(),
                                pass: std::mem::take(pass),
                                next: Instant::now() + self.delay(),
                            });
                            self.ask = false;
                            self.status.clear();
                        }
                        Err(e) => self.status = e,
                    }
                }
                if ui.button("Отмена расписания").clicked() {
                    self.ask = false;
                }
            }
        }
        if !self.status.is_empty() {
            ui.weak(&self.status);
        }
    }
}
#[test]
fn dated_copies_keep_origin_and_directory() {
    let u = checked_url("https://example.org/test/мои%20копии/мой.json").unwrap();
    let v = dated(&u, "0112").unwrap();
    assert_eq!(v.origin(), u.origin());
    assert_eq!(v.path(), u.path().replace(".json", "-0112.json"));
    assert!(dated(&checked_url("https://example.org/.json").unwrap(), "test").is_err());
}
