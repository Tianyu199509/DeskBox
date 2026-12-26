// SPDX-License-Identifier: GPL-3.0-only
//! Only the UI thread can apply a snapshot. All directory enumeration,
//! sibling identity lookups and DPAPI work are done off the UI thread.
use super::{Batch, Layout, Saved, State, commit, probe, roots};
use crate::{
    files::{FileView, journal::Journal},
    library::Library,
};
use base64::{Engine, engine::general_purpose::STANDARD};
use std::{
    path::{Path, PathBuf},
    sync::mpsc::{self, Receiver},
    time::{Duration, Instant},
};

const MAX_TABS: usize = 512;
const MAX_TOKEN: usize = 2 * 1024 * 1024;
const INTERVAL: Duration = Duration::from_secs(2);
const FAILED: &str = "Не удалось обновить привязки вкладок. Пути оставлены без изменений.";

struct Publication {
    batch: Batch,
    sealed: Option<String>,
}

#[derive(Default)]
pub(in crate::files) struct Tracker {
    profile: Option<PathBuf>,
    pub(in crate::files) sealed: Option<String>,
    previous: Option<State>,
    pending: Option<Receiver<Result<Publication, String>>>,
    wake: Option<Instant>,
    count: usize,
}

fn restored(profile: &Journal, token: Option<&str>) -> Saved {
    let read = || {
        let token = token.filter(|s| s.len() <= MAX_TOKEN)?;
        let bytes = STANDARD.decode(token).ok()?;
        let known = profile.decode::<Saved>(&bytes).ok()?;
        (known.len() <= MAX_TABS).then_some(known)
    };
    read().unwrap_or_default()
}

fn run(
    profile: &Path,
    before: super::Roots,
    previous: Option<State>,
    sealed: Option<String>,
) -> Result<Publication, String> {
    let journal = Journal::new(profile, "folder-links-v1");
    let previous = previous.unwrap_or_else(|| State {
        known: restored(&journal, sealed.as_deref()),
        ..State::default()
    });
    let batch = probe(before, &previous);
    let sealed = if batch.after.known.is_empty() {
        None
    } else if batch.after.known == previous.known {
        sealed
    } else {
        let data = STANDARD.encode(journal.encode(&batch.after.known)?);
        if data.len() > MAX_TOKEN {
            return Err(FAILED.into());
        }
        Some(data)
    };
    Ok(Publication { batch, sealed })
}

impl Tracker {
    pub(in crate::files) fn new(data: &serde_json::Value) -> Self {
        Self {
            sealed: data["folder_links"]
                .as_str()
                .filter(|s| s.len() <= MAX_TOKEN)
                .map(str::to_owned),
            ..Self::default()
        }
    }
    pub(in crate::files) fn attach(&mut self, profile: &Path) {
        self.profile = Some(profile.to_owned());
        self.previous = None;
        self.pending = None;
        self.wake = None;
    }

    fn poll(&mut self, layout: &mut Layout, busy: bool) -> Result<Vec<u64>, String> {
        if let Some(task) = &self.pending {
            let reply = match task.try_recv() {
                Ok(reply) => reply,
                Err(mpsc::TryRecvError::Empty) => return Ok(Vec::new()),
                Err(mpsc::TryRecvError::Disconnected) => Err(FAILED.into()),
            };
            self.pending = None;
            self.wake = Some(Instant::now() + INTERVAL);
            let result = reply?;
            if !busy && let Some(moved) = commit(layout, &result.batch) {
                self.previous = Some(result.batch.after);
                self.sealed = result.sealed;
                return Ok(moved);
            }
            // An operation started or the user edited a tab during the
            // probe. Discard its result, never reinterpret it at a new path.
            self.wake = None;
            return Ok(Vec::new());
        }
        let Some(profile) = self.profile.as_deref().filter(|p| p.is_absolute()) else {
            return Ok(Vec::new());
        };
        let count = layout.panels.iter().map(|p| p.tabs.len()).sum::<usize>();
        if busy
            || count > MAX_TABS
            || (self.count == count && self.wake.is_some_and(|t| t > Instant::now()))
        {
            return Ok(Vec::new());
        }
        self.count = count;
        self.wake = Some(Instant::now() + INTERVAL);
        if count == 0 {
            self.previous = None;
            self.sealed = None;
            return Ok(Vec::new());
        }
        let before = roots(layout);
        if count != before.len()
            || (crate::testing()
                && profile
                    .parent()
                    .is_none_or(|root| before.values().any(|p| !p.starts_with(root))))
        {
            return Ok(Vec::new());
        }
        let profile = profile.to_owned();
        let previous = self.previous.clone();
        let sealed = self.sealed.clone();
        let (tx, rx) = mpsc::channel();
        std::thread::Builder::new()
            .name("glide-folder-links".into())
            .spawn(move || {
                let _ = tx.send(run(&profile, before, previous, sealed));
            })
            .map_err(|_| FAILED)?;
        self.pending = Some(rx);
        Ok(Vec::new())
    }
}

impl FileView {
    pub(in crate::files) fn sync_roots(
        &mut self,
        layout: &mut Layout,
        lib: &mut Library,
        blocked: bool,
    ) {
        let busy = blocked
            || self.job.is_some()
            || self.storage.busy()
            || self.prompt.is_some()
            || self.carry.is_some()
            || self.membership.is_some()
            || self.drop_target.is_some();
        let moved = match self.links.poll(layout, busy) {
            Ok(moved) => moved,
            Err(e) => {
                self.notice.set(e);
                return;
            }
        };
        if moved.is_empty() {
            return;
        }
        for tab in layout
            .panels
            .iter()
            .flat_map(|p| &p.tabs)
            .filter(|tab| moved.contains(&tab.id))
        {
            self.trails.remove(&tab.id);
            lib.rebind(tab);
        }
        self.selected = None;
        self.preview = None;
        self.popup = None;
        self.notice.set(format!(
            "Обновлены пути переименованных папок — {}",
            moved.len()
        ));
    }
}
