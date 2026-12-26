// SPDX-License-Identifier: GPL-3.0-only
//! Keep grants and Shell operations outside the manifest, script VM and snapshots.
use super::{
    bin_session::{Request, Session, View},
    native_bin::WindowsBin,
    recycle::{Decision, Error, State, Target},
};
use eframe::egui::{Button, Id, Label, Modal, ScrollArea, Ui};
use serde_json::Value;
use std::{
    env,
    path::{Path, PathBuf},
    sync::mpsc::{self, Receiver, SyncSender, TryRecvError},
    time::{Duration, Instant},
};

const POLL: Duration = Duration::from_secs(10);
// Never offer a drop unless the current Shell adapter can give us an undo receipt.
const HAS_UNDO: bool = false;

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

struct Worker {
    sender: SyncSender<Request>,
    receiver: Receiver<Result<View, Error>>,
    waiting: bool,
    last: Instant,
    view: Option<View>,
}

fn authorized_session() -> Result<Session<WindowsBin>, Error> {
    if crate::testing() {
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
    Session::start(WindowsBin::default(), &paths, Decision::Confirm)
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
    fn send(&mut self, request: Request) {
        if !self.waiting && self.sender.try_send(request).is_ok() {
            self.waiting = true;
        }
    }

    fn update(&mut self, ui: &mut Ui) -> Result<(), Error> {
        match self.receiver.try_recv() {
            Ok(v) => {
                self.view = Some(v?);
                self.waiting = false;
                self.last = Instant::now();
            }
            Err(TryRecvError::Disconnected) => return Err(Error::Unavailable),
            Err(TryRecvError::Empty) => {}
        }
        if !self.waiting
            && self.last.elapsed() >= POLL
            && self.view.as_ref().is_none_or(|v| v.prompt.is_none())
        {
            self.send(Request::Refresh);
        }
        ui.ctx().request_repaint_after(if self.waiting {
            Duration::from_millis(80)
        } else {
            POLL
        });
        Ok(())
    }

    fn confirm(&mut self, ui: &mut Ui, id: Id) {
        if self.waiting {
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
            if !v.restoring && v.can_undo {
                ui.weak("После переноса отменить можно будет только последнюю группу.");
            }
            ui.horizontal_wrapped(|ui| {
                if ui.button("Отмена").clicked() {
                    choice = Some(false);
                }
                if ui
                    .button(if v.restoring {
                        "Восстановить"
                    } else {
                        "Переместить в корзину"
                    })
                    .clicked()
                {
                    choice = Some(true);
                }
            });
        });
        if response.should_close() {
            choice = Some(false);
        }
        if let Some(yes) = choice {
            self.send(Request::Decide(yes));
        }
    }
}
impl Card {
    fn connect(&mut self) -> Result<(), Error> {
        if crate::testing() || self.worker.is_some() {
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
                    let v = session.process(action, Instant::now());
                    if reply.send(Ok(v)).is_err() {
                        break;
                    }
                }
            })
            .map_err(|_| Error::Unavailable)?;
        self.worker = Some(Worker {
            sender,
            receiver,
            waiting: true,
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
        if !live || crate::testing() {
            self.worker = None;
        }
        if let Some(worker) = &mut self.worker {
            if let Err(e) = worker.update(ui) {
                self.worker = None;
                project(out, None);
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
        let enabled = live && !crate::testing();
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
            ui.weak("После разрешения карточка будет видеть число объектов в корзине до выхода из Glide Rust.");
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
            if HAS_UNDO && !worker.waiting && view.prompt.is_none() {
                let hit = ui.button("Перетащите файлы сюда или выберите их…");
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
            if worker.waiting {
                ui.spinner();
            }
            if ui
                .add_enabled(!worker.waiting, Button::new("Обновить"))
                .clicked()
            {
                action = Some(Request::Refresh);
            }
            revoke = ui.button("Отключить счётчик").clicked();
        });
        if revoke {
            self.worker = None;
            project(out, None);
        } else if let Some(action) = action {
            worker.send(action);
        }
        Ok(())
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    use crate::studio::runtime::Runtime;
    use serde_json::json;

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
        let mut card = Card::default();
        assert!(card.connect().is_err());
        assert!(card.worker.is_none());
        assert!(!target(false).accepts());
        assert!(target(true).accepts());
    }
}
