// SPDX-License-Identifier: GPL-3.0-only
//! A prompt belongs to the physical directory selected when the user
//! requested it. Never upgrade a previously verified prompt to a new ID.
use super::{Key, allowed, disk::Parent};
use crate::model::Tab;
use std::{
    fs::File,
    path::{Path, PathBuf},
    time::{Duration, Instant},
};

pub(in crate::files) struct ImportTarget {
    tab: Option<u64>,
    folder: PathBuf,
    expected: Option<(Key, Key)>,
    checked: Option<Instant>,
}

fn identity(path: &Path) -> Option<(Key, Key)> {
    if !allowed(path)
        || (crate::testing()
            && !path.starts_with(std::env::temp_dir())
            && !std::env::var_os("GLIDE_RUST_TEST_PROFILE").is_some_and(|p| path.starts_with(p)))
    {
        return None;
    }
    let parent = Parent::open(path.parent()?)?;
    let (_, folder, _) = parent.child(path).ok()??;
    Some((parent.key, folder))
}

pub(super) fn verified(path: &Path, parent: Key, folder: Key) -> Option<Vec<File>> {
    if !allowed(path) {
        return None;
    }
    let mut group = Parent::pinned(path.parent()?)?;
    if group.key != parent {
        return None;
    }
    let (leaf, key, _) = group.child(path).ok()??;
    if key != folder {
        return None;
    }
    group.locks.push(leaf);
    Some(group.locks)
}

impl ImportTarget {
    pub(in crate::files) fn new(tab: Option<u64>, folder: &Path) -> Self {
        Self {
            tab,
            folder: folder.into(),
            expected: identity(folder),
            checked: None,
        }
    }

    pub(in crate::files) fn folder(&self) -> &Path {
        &self.folder
    }

    pub(in crate::files) fn matches(&self, tab: &Tab) -> bool {
        self.tab
            .is_none_or(|id| id == tab.id && self.folder == tab.folder)
    }

    pub(in crate::files) fn current(&self) -> bool {
        self.expected.is_none() || identity(&self.folder) == self.expected
    }

    pub(in crate::files) fn waiting(&mut self, tab: &Tab) -> bool {
        if !self.matches(tab) {
            return false;
        }
        if self
            .checked
            .is_some_and(|t| t.elapsed() < Duration::from_millis(200))
        {
            return true;
        }
        self.checked = Some(Instant::now());
        self.current()
    }

    pub(in crate::files) fn hold(&self) -> Result<Vec<File>, String> {
        // Unsupported folders keep the existing logical tab and path check.
        let Some((parent, folder)) = self.expected else {
            return Ok(Vec::new());
        };
        verified(&self.folder, parent, folder)
            .ok_or_else(|| "Папка изменилась или недоступна. Выберите назначение ещё раз.".into())
    }
}
