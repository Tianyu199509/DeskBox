// SPDX-License-Identifier: GPL-3.0-only
//! Keep grants and Shell operations outside the manifest, script VM and snapshots.
use super::{
    bin_session::{Job, Request, Session, View},
    recycle::{Decision, Error, State, Target},
    shell_bin::{Native, Shell},
};
use eframe::egui::{Button, Id, Label, Modal, ScrollArea, Ui};
use serde_json::Value;
use std::{
    env,
    path::{Path, PathBuf},
    sync::{
        Arc,
        atomic::{AtomicBool, Ordering},
        mpsc::{self, Receiver, SyncSender, TryRecvError},
    },
    time::{Duration, Instant},
};

const POLL: Duration = Duration::from_secs(10);

fn target(on_card: bool) -> Target<'static> {
    if on_card {
        Target::Card
    } else {
        Target::Ordinary
    }
}

fn project(out: &mut Value, state: Option<State>) {
    for name in ["recycleBinCount", "recycleBinItems", "recycleBinStatus"] {
        if let Some(state) = state {
            out["device"][name] = if name == "recycleBinStatus" {
                Value::from(state.token(name))
            } else {
                Value::from(state.count)
            };
        } else if let Some(obj) = out.get_mut("device").and_then(Value::as_object_mut) {
            obj.remove(name);
        }
    }
}

struct Active {
    cancelled: Arc<AtomicBool>,
    batch: bool,
}

struct Worker {
    sender: SyncSender<Job>,
    receiver: Receiver<Result<View, Error>>,
    active: Option<Active>,
    last: Instant,
    view: Option<View>,
}

impl Drop for Worker {
    fn drop(&mut self) {
        self.stop();
    }
}

fn authorized_session() -> Result<Session<Shell<Native>>, Error> {
    if cfg!(test) || crate::testing() {
        return Err(Error::Access);
    }
    let mut roots = vec![env::current_exe().map_err(|_| Error::InvalidRoots)?];
    for key in ["LOCALAPPDATA", "APPDATA", "ProgramData", "SystemRoot"] {
        roots.push(PathBuf::from(env::var_os(key).ok_or(Error::InvalidRoots)?));
    }
    roots.push(env::temp_dir());
    let paths = roots
        .iter()
        .map(|path| {
            path.to_str()
                .ok_or(Error::InvalidRoots)
                .map(|s| s.strip_prefix(r"\\?\").unwrap_or(s))
        })
        .collect::<Result<Vec<_>, _>>()?;
    Session::start(Shell(Native::new()?), &paths, Decision::Confirm)
}

#[derive(Default)]
pub(super) struct Card {
    worker: Option<Worker>,
}
// Applying an edited draft or opening a preview must never inherit a grant.
impl Clone for Card {
    fn clone(&self) -> Self {
        Self::default()
    }
}

impl Worker {
    fn waiting(&self) -> bool {
        self.view.is_none() || self.active.is_some()
    }

    fn stop(&self) {
        if let Some(active) = &self.active {
            active.cancelled.store(true, Ordering::Release);
        }
    }

    fn send(&mut self, request: Request) {
        if self.waiting() {
            return;
        }
        let active = Active {
            cancelled: Arc::default(),
            batch: matches!(request, Request::Decide(true)),
        };
        let job = Job {
            request,
            cancelled: active.cancelled.clone(),
        };
        if self.sender.try_send(job).is_ok() {
            self.active = Some(active);
        }
    }

    fn update(&mut self, ui: &mut Ui) -> Result<(), Error> {
        match self.receiver.try_recv() {
            Ok(v) => {
                self.view = Some(v?);
                self.active = None;
                self.last = Instant::now();
            }
            Err(TryRecvError::Disconnected) => return Err(Error::Unavailable),
            Err(TryRecvError::Empty) => {}
        }
        if !self.waiting()
            && self.last.elapsed() >= POLL
            && self.view.as_ref().is_none_or(|v| v.prompt.is_none())
        {
            self.send(Request::Refresh);
        }
        ui.ctx().request_repaint_after(if self.waiting() {
            Duration::from_millis(80)
        } else {
            POLL
        });
        Ok(())
    }

    fn confirm(&mut self, ui: &mut Ui, id: Id) {
        if self.waiting() {
            return;
        }
        let Some(v) = self.view.as_ref() else {
            return;
        };
        let Some(prompt) = v.prompt.as_deref() else {
            return;
        };
        let mut choice = None;
        let response = Modal::new(id).show(ui.ctx(), |ui| {
            let area = ui.ctx().content_rect();
            ui.set_max_width((area.width() - 56.).clamp(140., 600.));
            ui.heading("Glide Rust · Корзина Windows");
            ScrollArea::vertical()
                .max_height(area.height() * 0.50)
                .show(ui, |ui| {
                    ui.add(Label::new(prompt).wrap());
                });
            if !v.manual_only && !v.restoring && v.can_undo {
                ui.weak("После переноса отменить можно будет только последнюю группу.");
            }
            if v.manual_only{
                ui.weak("Не соглашайтесь на безвозвратное удаление. Восстановление при ручном переносе выполняется из корзины Windows.");
            } else if !v.restoring {
                ui.weak("Возврат в Glide Rust доступен до отключения карточки, если Windows подтвердит перенос. Отмените любое предложение удалить безвозвратно.");
            }
            ui.horizontal_wrapped(|ui| {
                if ui.button("Отмена").clicked() {
                    choice = Some(Request::Decide(false));
                }
                if v.can_reveal && ui.button("Показать в Проводнике").on_hover_text("Только выделить файл. Дальнейшие действия выполняются вручную.").clicked(){
                    choice = Some(Request::Explorer);
                }
                if !v.manual_only && ui
                    .button(if v.restoring {
                        "Восстановить"
                    } else {
                        "Переместить в корзину"
                    })
                    .clicked()
                {
                    choice = Some(Request::Decide(true));
                }
            });
        });
        if response.should_close() {
            choice = Some(Request::Decide(false));
        }
        if let Some(action) = choice {
            self.send(action);
        }
    }
}
impl Card {
    pub(super) fn disconnect(&mut self, out: &mut Value) {
        self.worker = None;
        project(out, None);
    }

    fn connect(&mut self) -> Result<(), Error> {
        if cfg!(test) || crate::testing() || self.worker.is_some() {
            return Err(Error::Access);
        }
        let (sender, request) = mpsc::sync_channel(1);
        let (reply, receiver) = mpsc::sync_channel(1);
        std::thread::Builder::new()
            .name("glide-bin".into())
            .spawn(move || {
                let mut session = match authorized_session() {
                    Ok(s) => s,
                    Err(err) => {
                        let _ = reply.send(Err(err));
                        return;
                    }
                };
                if reply.send(Ok(session.view())).is_err() {
                    return;
                }
                while let Ok(action) = request.recv() {
                    let v = session.dispatch(action, Instant::now());
                    if reply.send(Ok(v)).is_err() {
                        break;
                    }
                }
            })
            .map_err(|_| Error::Unavailable)?;
        self.worker = Some(Worker {
            sender,
            receiver,
            active: None,
            last: Instant::now(),
            view: None,
        });
        Ok(())
    }

    pub(super) fn frame(
        &mut self,
        ui: &mut Ui,
        live: bool,
        instance: &str,
        out: &mut Value,
    ) -> Result<(), Error> {
        if !live || cfg!(test) || crate::testing() {
            self.disconnect(out);
            return Ok(());
        }
        if let Some(worker) = &mut self.worker {
            if let Err(e) = worker.update(ui) {
                self.disconnect(out);
                return Err(e);
            }
            worker.confirm(ui, Id::unique(("bin-review", instance)));
            project(out, worker.view.as_ref().map(|view| view.state));
        } else {
            project(out, None);
        }
        Ok(())
    }

    pub(super) fn show(&mut self, ui: &mut Ui, live: bool, out: &mut Value) -> Result<(), String> {
        let enabled = live && !cfg!(test) && !crate::testing();
        let badge = self
            .worker
            .as_ref()
            .and_then(|w| w.view.as_ref())
            .map(|v| v.state.badge())
            .unwrap_or_default();
        let label = if badge.is_empty() {
            "Открыть корзину".into()
        } else {
            format!("Открыть корзину   ·   {badge}")
        };
        let open = ui
            .add_enabled(enabled, Button::new(label))
            .on_hover_text("Корзина Windows");
        if open.clicked() {
            crate::shell::open(Path::new("shell:RecycleBinFolder"))?;
        }
        let Some(worker) = &mut self.worker else {
            ui.weak("Карточка увидит число объектов в корзине. Перемещение и возврат файлов потребуют отдельного подтверждения.");
            if ui
                .add_enabled(enabled, Button::new("Разрешить счётчик"))
                .clicked()
            {
                self.connect().map_err(|e| e.to_string())?;
                ui.ctx().request_repaint();
            }
            return Ok(());
        };
        let mut revoke = false;
        let mut action = None;
        if let Some(view) = &worker.view {
            if let Some(status) = view.state.token("recycleBinStatus") {
                ui.label(status);
            }
            if !view.message.is_empty() {
                ui.add(Label::new(&view.message).wrap());
            }
            if enabled && !worker.waiting() && view.prompt.is_none() {
                let hit = ui.button("Перетащите файлы сюда или выберите их…").on_hover_text("До 32 обычных файлов на локальном диске NTFS. Папки и защищённые объекты пропускаются.");
                let paths = if hit.clicked() {
                    rfd::FileDialog::new()
                        .set_title("Проверить перед перемещением")
                        .pick_files()
                        .unwrap_or_default()
                } else if target(hit.contains_pointer() && hit.enabled()).accepts() {
                    ui.input_mut(|i| std::mem::take(&mut i.raw.dropped_files))
                        .into_iter()
                        .map(|f| f.path().to_owned())
                        .collect()
                } else {
                    Vec::new()
                };
                if !paths.is_empty() {
                    let paths = paths
                        .into_iter()
                        .map(|p| {
                            p.into_os_string()
                                .into_string()
                                .map_err(|_| "Некорректное имя файла")
                        })
                        .collect::<Result<Vec<_>, _>>()?;
                    action = Some(Request::Review(paths));
                } else if view.can_undo && ui.button("Вернуть последнюю группу…").clicked()
                {
                    action = Some(Request::ReviewUndo);
                }
            }
        }
        ui.horizontal_wrapped(|ui| {
            if worker.waiting() {
                ui.spinner();
                if let Some(active) = &worker.active && active.batch {
                    if active.cancelled.load(Ordering::Acquire) {
                        ui.weak("Останавливаем. Ждём ответа Windows…");
                    } else if ui.button("Остановить").on_hover_text("Уже начатая операция завершится. Остальные файлы не будут затронуты.").clicked() {
                        worker.stop();
                    }
                }
            }
            if ui
                .add_enabled(!worker.waiting(), Button::new("Обновить"))
                .clicked()
            {
                action = Some(Request::Refresh);
            }
            revoke = ui.add_enabled(!worker.waiting(),Button::new("Отключить")).on_hover_text("Отключить счётчик и завершить сеанс возврата. Дальнейшее восстановление доступно через корзину Windows.").clicked();
        });
        if revoke {
            self.disconnect(out);
        } else if let Some(action) = action {
            worker.send(action);
        }
        Ok(())
    }
}
#[cfg(test)]
mod lifecycle;
#[cfg(test)]
mod tests {
    use super::super::recycle::{Adapter, Failure};
    use super::*;
    use crate::studio::runtime::Runtime;
    use serde_json::json;
    use std::{cell::RefCell, rc::Rc};

    const FIRST: &str = r"Q:\Synthetic\Один.txt";
    const SECOND: &str = r"Q:\Synthetic\Два.txt";
    #[derive(PartialEq, Eq, Clone, Copy)]
    enum StopAt {
        Queued,
        Inspect,
        Move,
        Restore,
    }

    // Interrupt at a precise boundary. No sleeps, actual files or Windows calls.
    #[derive(Default)]
    struct Probe {
        worker: Option<Worker>,
        keep_open: bool,
        stop_at: Option<StopAt>,
        moved: Vec<String>,
        restored: Vec<String>,
    }
    impl Probe {
        fn step(&mut self, step: StopAt) {
            if self.stop_at == Some(step) {
                if self.keep_open {
                    self.worker.as_ref().unwrap().stop();
                } else {
                    self.worker = None;
                }
            }
        }
    }
    struct Fake(Rc<RefCell<Probe>>);
    impl Adapter for Fake {
        type Identity = ();
        type Receipt = ();
        type Watch = ();
        fn watch(&mut self) -> Option<()> {
            Some(())
        }
        fn count(&mut self) -> Option<i64> {
            let p = self.0.borrow();
            Some(p.moved.len() as i64 - p.restored.len() as i64)
        }
        fn inspect(&mut self, _: &str) -> Result<(), Failure> {
            self.0.borrow_mut().step(StopAt::Inspect);
            Ok(())
        }
        fn move_to_bin(&mut self, path: &str, _: &()) -> Result<(), Failure> {
            let mut p = self.0.borrow_mut();
            p.moved.push(path.into());
            p.step(StopAt::Move);
            Ok(())
        }
        fn restore(&mut self, path: &str, _: &()) -> Result<(), Failure> {
            let mut p = self.0.borrow_mut();
            p.restored.push(path.into());
            p.step(StopAt::Restore);
            Ok(())
        }
    }

    fn interrupted(at: StopAt, keep_open: bool) -> (Session<Fake>, Rc<RefCell<Probe>>, View) {
        let probe = Rc::new(RefCell::new(Probe::default()));
        let mut session =
            Session::start(Fake(probe.clone()), &[r"Q:\Glide"], Decision::Confirm).unwrap();
        let now = Instant::now();
        let mut v = session.process(Request::Review(vec![FIRST.into(), SECOND.into()]), now);
        if at == StopAt::Restore {
            assert!(session.process(Request::Decide(true), now).can_undo);
            v = session.process(Request::ReviewUndo, now);
        }
        let (sender, request) = mpsc::sync_channel(1);
        let (_reply, receiver) = mpsc::sync_channel(1);
        let mut worker = Worker {
            sender,
            receiver,
            active: None,
            last: now,
            view: Some(v),
        };
        worker.send(Request::Decide(true));
        probe.borrow_mut().worker = Some(worker);
        probe.borrow_mut().keep_open = keep_open;
        probe.borrow_mut().stop_at = Some(at);
        probe.borrow_mut().step(StopAt::Queued);
        let v = session.dispatch(request.try_recv().unwrap(), now);
        assert_eq!(probe.borrow().worker.is_some(), keep_open);
        probe.borrow_mut().stop_at = None;
        assert!(v.prompt.is_none());
        (session, probe, v)
    }

    #[test]
    fn closing_card_revokes_queued_confirmation() {
        let (_, probe, v) = interrupted(StopAt::Queued, false);
        assert!(probe.borrow().moved.is_empty());
        assert!(!v.can_undo);
    }

    #[test]
    fn closing_card_during_identity_check_prevents_dispatch() {
        let (_, probe, _) = interrupted(StopAt::Inspect, false);
        assert!(probe.borrow().moved.is_empty());
    }

    #[test]
    fn closing_card_during_move_finishes_only_current_receipt() {
        let (_, probe, v) = interrupted(StopAt::Move, false);
        assert_eq!(probe.borrow().moved, [FIRST]);
        assert_eq!(v.state.count, 1);
        assert!(v.can_undo);
    }

    #[test]
    fn closing_card_during_undo_keeps_unprocessed_receipt() {
        let (_, probe, v) = interrupted(StopAt::Restore, false);
        assert_eq!(probe.borrow().restored, [SECOND]);
        assert_eq!(v.state.count, 1);
        assert!(v.can_undo);
    }

    #[test]
    fn stopping_keeps_only_outstanding_receipts_for_a_fresh_confirmation() {
        for at in [StopAt::Move, StopAt::Restore] {
            let (mut session, probe, v) = interrupted(at, true);
            assert!(v.message.contains("Операция остановлена"));
            assert_eq!(v.state.count, 1);
            let now = Instant::now();
            assert_eq!(session.process(Request::Decide(true), now).state.count, 1);
            let prompt = session.process(Request::ReviewUndo, now).prompt.unwrap();
            assert!(prompt.contains(FIRST) && !prompt.contains(SECOND));
            let done = session.process(Request::Decide(true), now);
            assert_eq!(done.state.count, 0);
            assert!(!done.can_undo);
            let p = probe.borrow();
            assert_eq!(p.restored.last().unwrap(), FIRST);
            assert_eq!(p.restored.len(), p.moved.len());
        }
    }

    #[test]
    fn device_count_has_no_paths_and_disappears_on_revoke() {
        let mut run = Runtime::default();
        run.sources.values = json!({"device":{"battery":{"charging":true}}});
        project(&mut run.sources.values, Some(State { count: 1021 }));
        assert_eq!(run.sources.get("$device.recycleBinCount").unwrap(), 1021);
        assert_eq!(run.sources.get("$device.recycleBinItems").unwrap(), 1021);
        assert_eq!(
            run.sources.get("$device.recycleBinStatus").unwrap(),
            "В корзине 1021 элемент"
        );
        assert!(!serde_json::to_string(&run).unwrap().contains("recycleBin"));
        assert!(
            run.merged(&json!({}))
                .sources
                .get("$device.recycleBinCount")
                .is_none()
        );
        project(&mut run.sources.values, None);
        assert_eq!(
            run.sources.values,
            json!({"device":{"battery":{"charging":true}}})
        );
    }
    #[test]
    fn test_profiles_never_create_workers_and_ordinary_targets_reject_files() {
        assert!(matches!(
            super::super::shell_bin::Native::new(),
            Err(Error::Access)
        ));
        assert!(matches!(authorized_session(), Err(Error::Access)));
        let mut card = Card::default();
        assert!(card.connect().is_err());
        assert!(card.worker.is_none());
        assert!(!target(false).accepts());
        assert!(target(true).accepts());
    }
}
