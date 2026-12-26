//! DeskBox 1.6.5 import. Only inert data crosses back into the manager.
//! No UI thread waits on filesystem reads, a channel or a worker join.
// SPDX-License-Identifier: GPL-3.0-only

mod queue {
    use std::{
        sync::{Arc, mpsc},
        time::{Duration, Instant},
    };
    const DEADLINE: Duration = Duration::from_secs(90);
    const VALID: Duration = Duration::from_secs(300);
    type Inbox<T> = mpsc::Receiver<Result<T, String>>;

    // Each worker owns exactly one sender. Dropping its receiver revokes a
    // result even if an OS read is still in progress. Permit only one retry
    // behind a delayed read, without accumulating detached threads.
    pub(super) struct Queue<T> {
        workers: Arc<()>,
        inbox: Option<(Instant, Inbox<T>)>,
        preview: Option<(Instant, T)>,
    }
    impl<T> Default for Queue<T> {
        fn default() -> Self {
            Self {
                workers: Arc::new(()),
                inbox: None,
                preview: None,
            }
        }
    }
    impl<T: Send + 'static> Queue<T> {
        pub fn busy(&self) -> bool {
            self.inbox.is_some()
        }
        pub fn ready(&self) -> bool {
            self.preview.is_some()
        }
        pub fn cancel(&mut self) {
            self.inbox = None;
            self.preview = None;
        }
        pub fn take(&mut self) -> Option<T> {
            self.preview.take().map(|(_, v)| v)
        }
        pub fn start(
            &mut self,
            read: impl FnOnce() -> Result<T, String> + Send + 'static,
        ) -> Result<(), String> {
            if self.busy() || self.ready() {
                return Err("Завершите предыдущий импорт.".into());
            }
            if Arc::strong_count(&self.workers) > 2 {
                return Err("Ожидается завершение предыдущего чтения. Попробуйте позже.".into());
            }
            let permit = self.workers.clone();
            let (tx, rx) = mpsc::channel();
            std::thread::Builder::new()
                .name("glide-import".into())
                .spawn(move || {
                    let result = read();
                    drop(permit);
                    let _ = tx.send(result);
                })
                .map_err(|_| "Не удалось запустить чтение.".to_string())?;
            self.inbox = Some((Instant::now(), rx));
            Ok(())
        }
        pub fn poll(&mut self, now: Instant) -> Result<(), String> {
            if self
                .preview
                .as_ref()
                .is_some_and(|(at, _)| now.duration_since(*at) >= VALID)
            {
                self.cancel();
                return Err("Срок предпросмотра истёк. Выберите данные ещё раз.".into());
            }
            let Some((started, rx)) = &self.inbox else {
                return Ok(());
            };
            if now.duration_since(*started) >= DEADLINE {
                self.cancel();
                return Err("Чтение заняло слишком много времени. Импорт отменён.".into());
            }
            let reply = match rx.try_recv() {
                Ok(result) => result,
                Err(mpsc::TryRecvError::Empty) => return Ok(()),
                Err(mpsc::TryRecvError::Disconnected) => Err("Не удалось завершить чтение.".into()),
            };
            self.inbox = None;
            self.preview = Some((now, reply?));
            Ok(())
        }
    }
    #[cfg(test)]
    mod tests {
        use super::*;
        fn tick_until<T: Send + 'static>(slot: &mut Queue<T>) {
            let deadline = Instant::now() + Duration::from_secs(3);
            while slot.busy() {
                slot.poll(Instant::now()).unwrap();
                assert!(Instant::now() < deadline);
                std::thread::yield_now();
            }
        }

        #[test]
        fn delayed_completion_is_discarded_even_when_no_new_preview_exists() {
            struct Late(mpsc::Sender<()>);
            impl Drop for Late {
                fn drop(&mut self) {
                    let _ = self.0.send(());
                }
            }
            let (release, gated) = mpsc::channel();
            let (dropped, discarded) = mpsc::channel();
            let mut q = Queue::default();
            q.start(move || {
                gated.recv_timeout(Duration::from_secs(5)).unwrap();
                Ok(Late(dropped))
            })
            .unwrap();
            q.poll(Instant::now() + Duration::from_secs(80)).unwrap();
            assert!(q.busy());
            q.cancel();
            release.send(()).unwrap();
            // Completion must be discarded before the UI even polls again.
            discarded.recv_timeout(Duration::from_secs(5)).unwrap();
            assert!(q.poll(Instant::now()).is_ok());
            assert!(!q.busy() && !q.ready() && q.take().is_none());
        }

        #[test]
        fn import_cancelled_during_read_cannot_reach_a_later_review() {
            let mut q = Queue::default();
            let (release, hold) = mpsc::channel();
            let (ending, ended) = mpsc::channel();
            q.start(move || {
                hold.recv_timeout(Duration::from_secs(3)).unwrap();
                ending.send(()).unwrap();
                Ok(1)
            })
            .unwrap();
            assert!(q.busy());
            assert!(q.start(|| Ok(3)).is_err());
            q.poll(Instant::now()).unwrap();
            assert!(q.take().is_none());
            q.cancel();
            q.start(|| Ok(2)).unwrap();
            tick_until(&mut q);
            release.send(()).unwrap();
            ended.recv_timeout(Duration::from_secs(3)).unwrap();
            assert_eq!(q.take(), Some(2));
            assert_eq!(q.take(), None);
        }

        #[test]
        fn import_wait_does_not_keep_the_ui_or_spawn_unbounded_workers() {
            let mut q = Queue::default();
            let mut releases: Vec<mpsc::Sender<()>> = vec![];
            for _ in 0..2 {
                let (release, hold) = mpsc::channel();
                q.start(move || {
                    let _ = hold.recv_timeout(Duration::from_secs(3));
                    Ok(100)
                })
                .unwrap();
                assert!(q.poll(Instant::now() + DEADLINE).is_err());
                releases.push(release);
            }
            assert!(q.start(|| Ok(200)).is_err());
            assert!(!q.busy());
            assert!(q.take().is_none());
            drop(releases);
        }

        #[test]
        fn import_requires_review_and_discards_a_cancelled_ready_result() {
            let mut q = Queue::default();
            q.start(|| Ok(7)).unwrap();
            tick_until(&mut q);
            assert!(q.ready());
            assert!(q.start(|| Ok(8)).is_err());
            q.cancel();
            assert_eq!(q.take(), None);
            q.start(|| Ok(9)).unwrap();
            tick_until(&mut q);
            assert!(q.poll(Instant::now() + VALID).is_err());
            assert!(!q.ready());
        }

        #[test]
        fn import_reports_broken_workers_and_keeps_no_old_preview() {
            let mut q = Queue::<usize>::default();
            let (tx, rx) = mpsc::channel();
            q.inbox = Some((Instant::now(), rx));
            drop(tx);
            assert!(q.poll(Instant::now()).is_err());
            assert!(!q.busy() && !q.ready());
            q.start(|| Err("Ошибка проверки".into())).unwrap();
            let until = Instant::now() + Duration::from_secs(3);
            while q.poll(Instant::now()).is_ok() {
                assert!(Instant::now() < until);
                std::thread::yield_now();
            }
            assert!(!q.busy() && !q.ready());
        }
    }
}

use crate::{
    migration,
    model::{self, Layout, Panel},
    workspace::{Desk, Dialog, Page},
};
use eframe::egui::{Context, Ui};
use serde_json::{Value, json};
use std::{
    path::{Path, PathBuf},
    time::{Duration, Instant},
};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Kind {
    Mixed,
    Journal,
    Panels,
}

impl Kind {
    fn label(self) -> &'static str {
        match self {
            Self::Mixed => "Импорт раскладки DeskBox…",
            Self::Journal => "Задачи и заметки…",
            Self::Panels => "Панели DeskBox…",
        }
    }
    // Keep the user's native selection explicit. Test profiles never open
    // a picker or probe the installed application's data folder.
    fn choose(self) -> Option<PathBuf> {
        if crate::testing() {
            return None;
        }
        let dialog = rfd::FileDialog::new();
        if self == Self::Journal {
            return dialog
                .set_title("Выберите папку данных DeskBox или отдельного виджета")
                .pick_folder();
        }
        dialog
            .add_filter("JSON", &["json"])
            .set_file_name("widget-layout.json")
            .set_title(if self == Self::Mixed {
                "Раскладка DeskBox с виджетами"
            } else {
                "Панели DeskBox"
            })
            .pick_file()
    }
}

enum Data {
    Mixed(Box<migration::mixed::Preview>),
    Journal(Value, usize, usize),
    Panels(Vec<Panel>),
}

struct Preview {
    profile: PathBuf,
    kind: Kind,
    baseline: Vec<u8>,
    data: Data,
}

fn stamp(snapshot: &Layout) -> Result<Vec<u8>, String> {
    let data = &snapshot.extras;
    let ids = data["instances"]
        .as_array()
        .into_iter()
        .flatten()
        .map(|v| &v["id"])
        .collect::<Vec<_>>();
    serde_json::to_vec(&(
        &snapshot.panels,
        &data["tasks"],
        &data["notes"],
        &data["pins"],
        &data["groups"],
        ids,
    ))
    .map_err(|_| "Не удалось проверить текущие данные.".into())
}

impl Preview {
    fn load(
        kind: Kind,
        path: &Path,
        profile: PathBuf,
        mut snapshot: Layout,
    ) -> Result<Self, String> {
        let baseline = stamp(&snapshot)?;
        let data = match kind {
            Kind::Mixed => Data::Mixed(Box::new(migration::mixed::preview(path, &snapshot)?)),
            Kind::Panels => Data::Panels(model::import(path)?.panels),
            Kind::Journal => {
                let (tasks, notes) = migration::merge(path, &mut snapshot)?;
                if tasks == 0 && notes == 0 {
                    return Err("Новых записей не найдено.".into());
                }
                Data::Journal(snapshot.extras, tasks, notes)
            }
        };
        Ok(Self {
            profile,
            kind,
            baseline,
            data,
        })
    }

    fn review(self, current: &Layout, profile: &Path) -> Result<Dialog, String> {
        if self.profile != profile || self.baseline != stamp(current)? {
            return Err("Данные изменились за время чтения. Повторите импорт.".into());
        }
        Ok(match self.data {
            Data::Mixed(plan) => Dialog::Mixed(plan),
            Data::Journal(entries, tasks, notes) => Dialog::Migrate(entries, tasks, notes),
            Data::Panels(panels) => Dialog::Panels(panels),
        })
    }
}

#[derive(Default)]
pub(crate) struct Job {
    queue: queue::Queue<Preview>,
    requested: bool,
    status: String,
}
impl Job {
    pub(crate) fn cancel(&mut self) {
        self.queue.cancel();
        self.requested = false;
        self.status.clear();
    }
    fn fail(&mut self, reason: String) {
        self.cancel();
        self.status = reason;
    }
    fn active(&self) -> bool {
        self.queue.busy() || self.queue.ready()
    }
}

impl Desk {
    // Copy just the input needed for the selected importer. Never give the
    // worker a Desk, its lock, a clipboard snapshot or an egui context.
    fn import_snapshot(&self, kind: Kind) -> Result<Layout, String> {
        let mut layout = Layout::default();
        if kind != Kind::Panels {
            layout.extras = self.tools.journal_snapshot()?;
        }
        if kind != Kind::Journal {
            layout.panels = self.layout.panels.clone();
            layout.extras["groups"] = json!(self.groups);
            layout.extras["pins"] = json!(self.pins);
        }
        if kind == Kind::Mixed {
            layout.extras["instances"] = self
                .instances
                .iter()
                .map(|item| item.save())
                .collect::<Vec<_>>()
                .into();
        }
        Ok(layout)
    }
    fn read_import(&mut self, kind: Kind, path: PathBuf) -> Result<(), String> {
        if !self.error.is_empty()
            || self.restored
            || self.dialog.is_some()
            || self.import_job.active()
        {
            return Err("Сначала завершите текущую операцию.".into());
        }
        let snapshot = self.import_snapshot(kind)?;
        let profile = self.path.clone();
        self.import_job
            .queue
            .start(move || Preview::load(kind, &path, profile, snapshot))?;
        self.import_job.status.clear();
        Ok(())
    }

    pub(crate) fn poll_import(&mut self, ctx: &Context) {
        if !self.import_job.active() {
            return;
        }
        if self.restored || !self.error.is_empty() {
            self.import_job
                .fail("Изменилось состояние профиля. Импорт отменён.".into());
            return;
        }
        if let Err(e) = self.import_job.queue.poll(Instant::now()) {
            self.import_job.fail(e);
            return;
        }
        if self.import_job.queue.busy() {
            ctx.request_repaint_after(Duration::from_millis(120));
            return;
        }
        // A completed read is not a request to interrupt another dialog.
        // Navigation also revokes a queued click, leaving the preview available.
        if !std::mem::take(&mut self.import_job.requested)
            || self.dialog.is_some()
            || self.page != Page::Settings
            || self.settings_page != 1
            || !self.query.trim().is_empty()
        {
            return;
        }
        let Some(plan) = self.import_job.queue.take() else {
            return;
        };
        match self
            .import_snapshot(plan.kind)
            .and_then(|current| plan.review(&current, &self.path))
        {
            Ok(dialog) => self.dialog = Some(dialog),
            Err(e) => self.import_job.fail(e),
        }
    }

    pub(crate) fn import_controls(&mut self, ui: &mut Ui) {
        if self.import_job.active() {
            if self.import_job.queue.busy() {
                ui.spinner();
                ui.label("Читаем данные DeskBox…");
            } else {
                ui.label("Готово к просмотру");
                if ui.button("Просмотреть").clicked() {
                    self.import_job.requested = true;
                    ui.ctx().request_repaint();
                }
            }
            if ui.button("Отменить импорт").clicked() {
                self.import_job.cancel();
            }
            return;
        }
        let enabled =
            self.error.is_empty() && !self.restored && self.dialog.is_none() && !crate::testing();
        for kind in [Kind::Mixed, Kind::Journal, Kind::Panels] {
            let response = ui.add_enabled(enabled, eframe::egui::Button::new(kind.label()));
            if !self.error.is_empty() {
                response.on_hover_text("Сначала восстановите текущий профиль.");
            } else if response.clicked()
                && let Some(path) = kind.choose()
            {
                if let Err(e) = self.read_import(kind, path) {
                    self.import_job.fail(e);
                }
                ui.ctx().request_repaint();
                break;
            }
        }
        if !self.import_job.status.is_empty() {
            ui.add(eframe::egui::Label::new(&self.import_job.status).wrap());
        }
    }
}
#[cfg(test)]
mod review_tests {
    use super::*;
    use std::fs;
    use tempfile::{TempDir, tempdir};

    fn fixture() -> (TempDir, Context, Desk) {
        let dir = tempdir().unwrap();
        let panel = dir.path().join("Материалы");
        fs::create_dir(&panel).unwrap();
        let todo = dir.path().join("widgets/A");
        fs::create_dir_all(&todo).unwrap();
        let layout = json!({"schemaVersion":3,"layout":{"widgets":[
            {"id":"F","name":"Материалы","widgetKind":"File","mappedFolderPath":panel},
            {"id":"A","name":"Сегодня","widgetKind":"Todo"}
        ],"widgetGroups":[{"memberIds":["F","A"],"activeMemberId":"A"}]}});
        fs::write(dir.path().join("widget-layout.json"), layout.to_string()).unwrap();
        fs::write(
            todo.join("todo.json"),
            json!({"version":4,"items":[{"text":"Новая задача"}]}).to_string(),
        )
        .unwrap();
        let ctx = Context::default();
        let mut desk = Desk::new(&ctx, Layout::default(), dir.path().join("layout.json"));
        desk.page = Page::Settings;
        desk.settings_page = 1;
        (dir, ctx, desk)
    }

    fn start(dir: &TempDir, ctx: &Context, desk: &mut Desk, kind: Kind) {
        let path = if kind == Kind::Journal {
            dir.path().to_owned()
        } else {
            dir.path().join("widget-layout.json")
        };
        desk.read_import(kind, path).unwrap();
        let until = Instant::now() + Duration::from_secs(10);
        while desk.import_job.queue.busy() {
            desk.poll_import(ctx);
            assert!(Instant::now() < until);
            std::thread::sleep(Duration::from_millis(1));
        }
        assert!(desk.import_job.queue.ready(), "{}", desk.import_job.status);
        assert!(desk.dialog.is_none());
    }

    fn review(desk: &mut Desk, ctx: &Context) {
        desk.import_job.requested = true;
        desk.poll_import(ctx);
    }

    #[test]
    fn all_three_imports_only_propose_changes_and_never_open_a_picker_in_test_profiles() {
        let (dir, ctx, mut desk) = fixture();
        let file = dir.path().join("widget-layout.json");
        let bytes = fs::read(&file).unwrap();
        let original = desk.tools.journal_snapshot().unwrap();
        for kind in [Kind::Journal, Kind::Mixed, Kind::Panels] {
            assert!(kind.choose().is_none());
            start(&dir, &ctx, &mut desk, kind);
            review(&mut desk, &ctx);
            match (kind, desk.dialog.take()) {
                (Kind::Journal, Some(Dialog::Migrate(data, 1, 0))) => {
                    assert_eq!(data["tasks"][0]["text"], "Новая задача")
                }
                (Kind::Mixed, Some(Dialog::Mixed(plan))) => {
                    assert!(plan.can_apply, "{}", plan.report)
                }
                (Kind::Panels, Some(Dialog::Panels(rows))) => {
                    assert_eq!(rows[0].tabs[0].folder, dir.path().join("Материалы"))
                }
                _ => panic!(
                    "Не удалось просмотреть {kind:?}. {}",
                    desk.import_job.status
                ),
            }
            assert_eq!(fs::read(&file).unwrap(), bytes);
            assert_eq!(desk.tools.journal_snapshot().unwrap(), original);
            assert!(
                desk.instances.is_empty() && desk.layout.panels.is_empty() && !desk.path.exists()
            );
            assert!(!desk.import_job.active());
        }
    }

    #[test]
    fn another_modal_navigation_and_search_require_a_new_review_click() {
        let (dir, ctx, mut desk) = fixture();
        start(&dir, &ctx, &mut desk, Kind::Panels);
        desk.dialog = Some(Dialog::Remove(7));
        review(&mut desk, &ctx);
        assert!(matches!(desk.dialog.take(), Some(Dialog::Remove(7))));
        desk.settings_page = 3;
        review(&mut desk, &ctx);
        assert!(desk.dialog.is_none());
        desk.settings_page = 1;
        desk.page = Page::Rules;
        review(&mut desk, &ctx);
        assert!(desk.dialog.is_none());
        desk.page = Page::Settings;
        desk.query = "поиск".into();
        review(&mut desk, &ctx);
        desk.query.clear();
        desk.poll_import(&ctx);
        assert!(desk.dialog.is_none() && desk.import_job.queue.ready());
        review(&mut desk, &ctx);
        assert!(matches!(desk.dialog, Some(Dialog::Panels(_))));
    }

    #[test]
    fn journal_edits_profile_changes_and_restores_revoke_a_preview() {
        let (dir, ctx, mut desk) = fixture();
        start(&dir, &ctx, &mut desk, Kind::Journal);
        desk.tools
            .quick_add(crate::extras::Kind::Notes, "Новая местная заметка")
            .unwrap();
        review(&mut desk, &ctx);
        assert!(desk.dialog.is_none() && !desk.import_job.active());
        assert!(desk.import_job.status.contains("изменились"));
        start(&dir, &ctx, &mut desk, Kind::Mixed);
        desk.path = dir.path().join("другой.json");
        review(&mut desk, &ctx);
        assert!(desk.dialog.is_none() && !desk.import_job.active());
        start(&dir, &ctx, &mut desk, Kind::Panels);
        desk.restored = true;
        review(&mut desk, &ctx);
        assert!(desk.dialog.is_none() && !desk.import_job.active());
        assert!(
            desk.read_import(Kind::Journal, dir.path().to_owned())
                .is_err()
        );
        desk.restored = false;
        desk.error = "Профиль недоступен".into();
        assert!(
            desk.read_import(Kind::Journal, dir.path().to_owned())
                .is_err()
        );
        assert!(!desk.path.exists());
    }
}
