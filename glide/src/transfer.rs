//! WebDAV scheduler. Session-only consent applies to one frozen destination.
pub(crate) mod history;
pub(crate) mod verify;
use crate::{
    backup::{Scope, checked_url, webdav},
    model,
};
use eframe::egui::*;
use std::{
    path::Path,
    sync::{
        Arc,
        atomic::{AtomicBool, Ordering},
        mpsc::{self, Receiver},
    },
    time::{Duration, Instant},
};
use url::Url;

pub struct Schedule {
    target: Option<Destination>,
    interval: usize,
    ask: bool,
    pending: Option<PendingUpload>,
    status: String,
}

struct PendingUpload {
    rx: Receiver<Result<(), String>>,
    active: Arc<AtomicBool>,
}

impl Drop for PendingUpload {
    fn drop(&mut self) {
        self.active.store(false, Ordering::Release);
    }
}

impl Default for Schedule {
    fn default() -> Self {
        Self {
            target: None,
            interval: 2, // BackupOptionKinds.DefaultCloudIntervalMinutes: 24 hours.
            ask: false,
            pending: None,
            status: String::new(),
        }
    }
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
fn scheduled_data(file: &Path, scope: Scope) -> Result<Vec<u8>, String> {
    // Interactive recovery can load the previous .bak. A scheduled upload
    // must not resurrect items already removed from the current profile.
    let bytes = std::fs::read(file)
        .map_err(|_| "Не удалось прочитать текущую раскладку. Автокопия не отправлена.")?;
    let layout = model::decode(&bytes)
        .map_err(|_| "Текущая раскладка не прошла проверку. Автокопия не отправлена.")?;
    scope.encode(&layout)
}

impl Schedule {
    fn delay(&self) -> Duration {
        Duration::from_secs(
            [1, 6, 24, 12, 168]
                .get(self.interval)
                .copied()
                .unwrap_or(24)
                * 3600,
        )
    }
    pub fn tick(&mut self, path: &Path) {
        if crate::testing() {
            return;
        }
        if let Some(job) = &self.pending {
            match job.rx.try_recv() {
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
        self.enqueue(
            move || scheduled_data(&file, scope),
            move |bytes| webdav(url, login, pass, Some(bytes)).map(|_| ()),
        );
    }

    fn enqueue(
        &mut self,
        prepare: impl FnOnce() -> Result<Vec<u8>, String> + Send + 'static,
        upload: impl FnOnce(Vec<u8>) -> Result<(), String> + Send + 'static,
    ) {
        let (tx, rx) = mpsc::channel();
        let active = Arc::new(AtomicBool::new(true));
        self.pending = Some(PendingUpload {
            rx,
            active: active.clone(),
        });
        self.status = "Отправка автокопии…".into();
        std::thread::spawn(move || {
            if !active.load(Ordering::Acquire) {
                return;
            }
            let prepared = prepare();
            // Stopping the schedule or restoring a local copy drops the old
            // receiver. Check again after disk access, before starting HTTP.
            if !active.load(Ordering::Acquire) {
                return;
            }
            let result = prepared.and_then(upload);
            let _ = tx.send(result);
        });
    }

    fn stop(&mut self) {
        self.target = None;
        self.pending = None;
        self.status.clear();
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
                self.stop();
            }
        } else {
            ui.horizontal_wrapped(|ui| {
                for (i, n) in [
                    (0, "Каждый час"),
                    (1, "Каждые 6 часов"),
                    (3, "Каждые 12 часов"),
                    (2, "Раз в сутки"),
                    (4, "Раз в неделю"),
                ] {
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
fn scheduled_upload_never_falls_back_to_old_or_missing_local_data() {
    let temp = tempfile::tempdir().unwrap();
    let file = temp.path().join("layout.json");
    let previous = file.with_added_extension("bak");
    let scope = Scope {
        tasks: true,
        ..Scope::default()
    };
    let data = |text: &str| {
        serde_json::to_vec(&model::Layout {
            extras: serde_json::json!({"tasks":[{"text":text}],"notes":["Не отправлять"]}),
            ..Default::default()
        })
        .unwrap()
    };
    let old = data("Удалённая задача");
    std::fs::write(&previous, &old).unwrap();
    for bad in [None, Some(b"{bad".as_slice()), Some(b"{}".as_slice())] {
        if let Some(bytes) = bad {
            std::fs::write(&file, bytes).unwrap();
        }
        let mut schedule = Schedule::default();
        let current = file.clone();
        let (sent, received) = mpsc::channel();
        schedule.enqueue(
            move || scheduled_data(&current, scope),
            move |bytes| {
                sent.send(bytes).unwrap();
                Ok(())
            },
        );
        let timeout = Duration::from_secs(5);
        let result = schedule
            .pending
            .as_ref()
            .unwrap()
            .rx
            .recv_timeout(timeout)
            .unwrap();
        assert!(
            result.is_err()
                && matches!(
                    received.recv_timeout(timeout),
                    Err(mpsc::RecvTimeoutError::Disconnected)
                ),
            "Старая копия не должна попадать в отправку при {bad:?}"
        );
    }
    let current = data("Текущая задача");
    std::fs::write(&file, &current).unwrap();
    let received = model::decode(&scheduled_data(&file, scope).unwrap()).unwrap();
    assert_eq!(
        received.extras["tasks"],
        serde_json::json!([{"text":"Текущая задача"}])
    );
    assert!(received.extras.get("notes").is_none());
    assert_eq!(std::fs::read(&previous).unwrap(), old);
    assert_eq!(std::fs::read(&file).unwrap(), current);
}

#[test]
fn stopping_or_resetting_during_preparation_cancels_the_unsent_request() {
    for reset in [false, true] {
        let mut schedule = Schedule::default();
        let (ready, started) = mpsc::channel();
        let (release, gate) = mpsc::channel();
        let (sent, received) = mpsc::channel();
        let timeout = Duration::from_secs(5);
        schedule.enqueue(
            move || {
                ready.send(()).unwrap();
                gate.recv_timeout(timeout).unwrap();
                Ok(vec![42])
            },
            move |bytes| {
                sent.send(bytes).unwrap();
                Ok(())
            },
        );
        started.recv_timeout(timeout).unwrap();
        if reset {
            schedule = Schedule::default();
        } else {
            schedule.stop();
        }
        release.send(()).unwrap();
        assert_eq!(
            received.recv_timeout(timeout),
            Err(mpsc::RecvTimeoutError::Disconnected)
        );
        assert!(schedule.pending.is_none() && schedule.status.is_empty());
    }
}

#[test]
fn a_current_prepared_copy_goes_to_the_transport_exactly_once() {
    let mut schedule = Schedule::default();
    let (sent, received) = mpsc::channel();
    schedule.enqueue(
        || Ok(vec![1, 2]),
        move |bytes| {
            sent.send(bytes).unwrap();
            Ok(())
        },
    );
    assert_eq!(
        received.recv_timeout(Duration::from_secs(5)),
        Ok(vec![1, 2])
    );
    assert_eq!(
        received.recv_timeout(Duration::from_secs(5)),
        Err(mpsc::RecvTimeoutError::Disconnected)
    );
}

#[test]
fn dated_copies_keep_origin_and_directory() {
    let u = checked_url("https://example.org/test/мои%20копии/мой.json").unwrap();
    let v = dated(&u, "0112").unwrap();
    assert_eq!(v.origin(), u.origin());
    assert_eq!(v.path(), u.path().replace(".json", "-0112.json"));
    assert!(dated(&checked_url("https://example.org/.json").unwrap(), "test").is_err());
}

#[test]
fn new_schedule_starts_disabled_with_the_original_daily_interval() {
    let schedule = Schedule::default();
    assert!(schedule.target.is_none() && schedule.pending.is_none() && !schedule.ask);
    assert_eq!(schedule.delay(), Duration::from_secs(24 * 3600));
}

#[test]
fn supports_all_original_webdav_intervals() {
    // Existing three interval indices retain their meaning.
    let mut schedule = Schedule::default();
    for (index, hours) in [1, 6, 24, 12, 168].into_iter().enumerate() {
        schedule.interval = index;
        assert_eq!(schedule.delay(), Duration::from_secs(hours * 3600));
    }
}
