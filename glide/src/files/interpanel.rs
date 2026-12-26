//! In-process file drags. No OS clipboard, no shell drag effect. Only the
//! source viewport can release its gesture, and only over an active binding.
use super::{
    transfer::{Origin, Request},
    *,
};

pub(super) struct Surface {
    owner: ViewportId,
    root: u64,
    relative: Option<String>,
    tab: u64,
    folder: PathBuf,
    scale: f32,
    body: Rect,
    stack: Option<navigation::Category>,
    zones: Vec<(Rect, navigation::Category)>,
}
impl Surface {
    pub fn new(ui: &Ui, tab: &Tab, trail: &Trail, stack: bool) -> Self {
        Self {
            owner: ui.ctx().viewport_id(),
            root: trail.route.as_ref().map_or(tab.id, |(root, _)| *root),
            relative: trail.route.as_ref().map(|(_, path)| path.clone()),
            tab: tab.id,
            folder: tab.folder.clone(),
            scale: ui.ctx().pixels_per_point(),
            body: ui.available_rect_before_wrap().intersect(ui.clip_rect()),
            stack: if stack { trail.filter } else { None },
            zones: Vec::new(),
        }
    }
    pub fn zone(&mut self, rect: Rect, key: navigation::Category) {
        self.zones.push((rect, key));
    }
    pub fn hit(&self, physical: Pos2) -> Option<Destination> {
        let pos = physical / self.scale;
        if !self.body.contains(pos) {
            return None;
        }
        let stack = self
            .zones
            .iter()
            .rev()
            .find_map(|(r, k)| r.contains(pos).then_some(*k))
            .or(self.stack);
        Some(Destination {
            owner: self.owner,
            root: self.root,
            relative: self.relative.clone(),
            tab: self.tab,
            folder: self.folder.clone(),
            stack,
        })
    }
}
pub(super) struct Destination {
    owner: ViewportId,
    root: u64,
    relative: Option<String>,
    tab: u64,
    pub folder: PathBuf,
    stack: Option<navigation::Category>,
}

impl FileView {
    pub(super) fn begin_carry(
        &mut self,
        ui: &Ui,
        tab: &Tab,
        selected: &std::collections::HashSet<PathBuf>,
        rows: &[Entry],
        entry: &Entry,
        stack: Option<navigation::Category>,
    ) {
        let files = if selected.contains(&entry.path) {
            rows.iter()
                .filter(|r| selected.contains(&r.path))
                .map(|r| r.path.clone())
                .collect()
        } else {
            vec![entry.path.clone()]
        };
        self.carry = Some((
            ui.ctx().viewport_id(),
            Origin {
                tab: tab.id,
                folder: tab.folder.clone(),
                stack,
                files,
            },
        ));
    }

    /// Evaluated once per source frame before its confirmation UI. An egui
    /// payload still handles ordinary reordering inside the same grid.
    pub(super) fn carry_event(&mut self, ui: &Ui) {
        let id = ui.ctx().viewport_id();
        if self.carry.as_ref().is_none_or(|(owner, _)| *owner != id) {
            return;
        }
        let (held, release, cancel) = ui.input(|i| {
            (
                i.pointer.primary_down(),
                i.pointer.primary_released(),
                i.key_pressed(Key::Escape),
            )
        });
        if cancel
            || self.prompt.is_some()
            || self.job.is_some()
            || self.storage.busy()
            || (!held && !release)
        {
            self.carry = None;
            return;
        }
        if !release {
            return;
        }
        let (_, origin) = self.carry.take().unwrap();
        let Some(dest) = drops::internal_destination(id) else {
            return;
        };
        let decision = origin.request(dest.tab, &dest.folder, dest.stack);
        if decision == Request::Ignore {
            return;
        }
        let detach = decision == Request::ConfirmDetach;
        let key = if detach { origin.stack } else { dest.stack };
        let options = if let Some(key) = &dest.relative {
            self.folders
                .get(&dest.root)
                .and_then(|m| m.get(key))
                .map(|s| &s.options)
        } else {
            self.stack_settings.get(&dest.root)
        };
        let target = options.and_then(|options| {
            options.snapshot(dest.root, dest.relative.as_deref(), &dest.folder, key)
        });
        let destination = super::reconnect::ImportTarget::new(Some(dest.tab), &dest.folder);
        let request = match decision {
            Request::Ignore => return,
            Request::ConfirmCopyOrShortcut => Prompt::Transfer(origin.files, dest.folder),
            Request::ConfirmAdd | Request::ConfirmDetach => {
                if target.is_none() {
                    return;
                }
                Prompt::Membership(origin.files, detach)
            }
        };
        // Claim this release before the old grid has a chance to reorder.
        let _ = egui::DragAndDrop::take_payload::<Dragged>(ui.ctx());
        self.import_target = Some(destination);
        self.prompt = Some((dest.owner, request));
        self.drop_target = target;
        ui.ctx().request_repaint_of(dest.owner);
    }
    pub(super) fn finish_membership(&mut self) {
        let Some((target, files, detach)) = self.membership.take() else {
            return;
        };
        let options = if let Some(key) = &target.relative {
            self.folders
                .get_mut(&target.root)
                .and_then(|m| m.get_mut(key))
                .map(|s| &mut s.options)
        } else {
            self.stack_settings.get_mut(&target.root)
        };
        let Some(options) = options.filter(|settings| settings.unchanged(&target)) else {
            self.notice.set("Стопка изменилась. Повторите перенос.");
            return;
        };
        if !options.membership(&target, &files, detach) {
            self.notice.set("Не удалось обновить состав стопки");
            return;
        }
        if let Some(trail) = self.trails.get_mut(&target.root) {
            if target.relative.is_none() {
                trail.options = options.clone();
            }
            trail.selected.clear();
            trail.filter = None;
            trail.viewed = Default::default();
        }
        self.selected = None;
        self.notice
            .set("Состав стопки обновлён. Файлы остались на месте.");
    }
}
