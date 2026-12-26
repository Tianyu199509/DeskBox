// SPDX-License-Identifier: GPL-3.0-only
//! Adapted from DeskBox 1.6.5 WidgetManager.ExternalFolderSync and
//! WidgetFolderIdentityService. © 2026 Tianyu Zhu.
//! Only rewrite verified tab bindings. No filesystem write operations here.
mod disk;
mod proof;
mod tracker;
pub(super) use proof::ImportTarget;
pub(super) use tracker::Tracker;
#[cfg(test)]
mod tests;

use crate::model::{Layout, path_key};
use serde::{Deserialize, Serialize};
use std::{
    collections::{BTreeMap, BTreeSet},
    path::{Path, PathBuf},
};

type Roots = BTreeMap<u64, PathBuf>;
type Saved = BTreeMap<u64, Binding>;
#[derive(Clone, Copy, Debug, Eq, PartialEq, Ord, PartialOrd, Serialize, Deserialize)]
struct Key {
    volume: u64,
    file: [u8; 16],
    created: u64,
}
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
struct Binding {
    path: PathBuf,
    parent: Key,
    folder: Key,
}

#[derive(Default, Clone, PartialEq, Eq, Debug)]
struct State {
    known: Saved,
    // Apply path-first only when the path is first encountered in a session.
    live: BTreeSet<u64>,
}
impl State {
    #[cfg(test)]
    fn startup(&self) -> Self {
        Self {
            known: self.known.clone(),
            ..Default::default()
        }
    }
}
struct Batch {
    before: Roots,
    after: State,
    moves: Roots,
    missing: BTreeSet<u64>,
}
fn roots(layout: &Layout) -> Roots {
    layout
        .panels
        .iter()
        .flat_map(|p| &p.tabs)
        .map(|t| (t.id, t.folder.clone()))
        .collect()
}
fn safe_component(name: &str) -> bool {
    if !super::operations::valid_name(name) || name.chars().any(|c|matches!(c,'\u{061c}'|'\u{200e}'|'\u{200f}'|'\u{2028}'..='\u{202e}'|'\u{2066}'..='\u{2069}')){return false}
    let s = name.to_lowercase();
    !matches!(
        s.as_str(),
        "$recycle.bin"
            | "recycler"
            | "system volume information"
            | "$winreagent"
            | "config.msi"
            | "recovery"
            | "perflogs"
            | "msocache"
            | "documents and settings"
            | ".trash"
            | ".trashes"
            | "virtualdrops"
            | "windows"
            | "program files"
            | "program files (x86)"
            | "glide rust — отменённые"
    ) && !s.starts_with(".deskbox-")
        && !s.starts_with(".glide-")
}
fn allowed(path: &Path) -> bool {
    let Some(s) = path.to_str() else { return false };
    if !path.is_absolute()
        || !s.as_bytes()[0].is_ascii_alphabetic()
        || !matches!(s.get(1..3), Some(":\\" | ":/"))
        || s.len() > 4096
    {
        return false;
    }
    let parts = s[3..].split(['\\', '/']);
    (2..=64).contains(&parts.clone().count()) && parts.into_iter().all(safe_component)
}

fn probe(before: Roots, previous: &State) -> Batch {
    let mut groups = BTreeMap::<PathBuf, Vec<u64>>::new();
    let mut after = State::default();
    for (&id, path) in &before {
        if !allowed(path) {
            continue;
        }
        let Some(parent) = path.parent() else {
            continue;
        };
        if let Some(old) = previous.known.get(&id).filter(|old| old.path == *path) {
            after.known.insert(id, old.clone());
            if previous.live.contains(&id) {
                after.live.insert(id);
            }
        }
        groups.entry(parent.to_owned()).or_default().push(id);
    }
    let mut batch = Batch {
        before,
        after,
        moves: Roots::new(),
        missing: BTreeSet::new(),
    };
    for (folder, ids) in groups {
        batch.group(&folder, ids);
    }
    batch.resolve();
    batch
}

impl Batch {
    fn group(&mut self, folder: &Path, ids: Vec<u64>) {
        let Some(parent) = disk::Parent::open(folder) else {
            return;
        };
        let mut needed = Vec::new();

        for id in ids {
            let path = &self.before[&id];
            let old = self.after.known.get(&id);
            let Ok(found) = parent.child(path) else {
                continue;
            };
            if let Some((_file, key, actual)) = found {
                if !self.after.live.contains(&id) {
                    self.after.known.insert(
                        id,
                        Binding {
                            path: path.clone(),
                            parent: parent.key,
                            folder: key,
                        },
                    );
                    self.after.live.insert(id);
                    continue;
                }
                let Some(old) = old.filter(|p| p.parent == parent.key) else {
                    continue;
                };
                if old.folder == key {
                    // A change of case still names the same directory on NTFS.
                    if let Some(name) = actual
                        .file_name()
                        .and_then(|n| n.to_str())
                        .filter(|n| safe_component(n))
                        && path.file_name() != actual.file_name()
                    {
                        self.moves.insert(id, folder.join(name));
                    }
                    continue;
                }
                needed.push((id, old.folder));
            } else if let Some(old) = old.filter(|p| p.parent == parent.key) {
                needed.push((id, old.folder));
                self.missing.insert(id);
            }
        }
        if !needed.is_empty() {
            let wanted = needed.iter().map(|(_, key)| *key).collect();
            if let Some(matches) = parent.matches(&wanted) {
                for (id, key) in needed {
                    let Some(path) = matches.get(&key) else {
                        continue;
                    };
                    if !allowed(path) || path == &self.before[&id] {
                        continue;
                    }
                    let Ok(Some((_file, actual, _))) = parent.child(path) else {
                        continue;
                    };
                    if actual != key {
                        continue;
                    }
                    self.moves.insert(id, path.clone());
                }
            }
        }
    }

    /// Reject duplicate claims and chains terminating at an occupied path,
    /// while preserving complete A↔B swaps and longer cycles.
    fn resolve(&mut self) {
        let mut counts = BTreeMap::<String, usize>::new();
        for to in self.moves.values() {
            *counts.entry(path_key(to)).or_default() += 1;
        }
        self.moves.retain(|_, to| counts[&path_key(to)] == 1);
        loop {
            let occupied: BTreeSet<_> = self
                .before
                .iter()
                .filter(|(id, _)| !self.moves.contains_key(id))
                .map(|(_, p)| path_key(p))
                .collect();
            let before = self.moves.len();
            self.moves.retain(|_, to| !occupied.contains(&path_key(to)));
            if before == self.moves.len() {
                break;
            }
        }
        for (&id, path) in &self.moves {
            if let Some(binding) = self.after.known.get_mut(&id) {
                binding.path = path.clone();
                self.after.live.insert(id);
            }
        }
    }
}
fn commit(layout: &mut Layout, batch: &Batch) -> Option<Vec<u64>> {
    if roots(layout) != batch.before {
        return None;
    }
    // Do not trust a successful probe after handing off to another thread.
    // Validate the entire batch before making any change. Never leave a
    // pending result holding rename locks while a UI window sleeps.
    let mut pins = Vec::new();
    for id in batch.moves.keys() {
        let binding = batch.after.known.get(id)?;
        pins.extend(proof::verified(
            &binding.path,
            binding.parent,
            binding.folder,
        )?);
    }
    // An originally missing name can reappear while the background check
    // completes. The parent and every verified destination remain held.
    for id in batch.moves.keys().filter(|id| batch.missing.contains(id)) {
        if !matches!(std::fs::symlink_metadata(&batch.before[id]), Err(e) if matches!(e.raw_os_error(),Some(2|3)))
        {
            return None;
        }
    }
    for tab in layout.panels.iter_mut().flat_map(|p| &mut p.tabs) {
        let Some(to) = batch.moves.get(&tab.id) else {
            continue;
        };
        if let (Some(a), Some(b)) = (
            tab.folder.file_name().and_then(|s| s.to_str()),
            to.file_name().and_then(|s| s.to_str()),
        ) && tab.name.to_lowercase() == a.to_lowercase()
        {
            tab.name = b.to_owned();
        }
        for item in &mut tab.order {
            if let Ok(relative) = item.strip_prefix(&tab.folder)
                && relative
                    .components()
                    .all(|c| matches!(c, std::path::Component::Normal(_)))
            {
                *item = to.join(relative);
            }
        }
        tab.folder = to.clone();
    }
    Some(batch.moves.keys().copied().collect())
}
