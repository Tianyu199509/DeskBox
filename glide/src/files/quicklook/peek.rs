//! PowerToys Peek session policy. Only explicit pointer actions enter this module.
//! SPDX-License-Identifier: GPL-3.0-only
use std::{
    path::{Path, PathBuf},
    process::Command,
    time::{Duration, Instant},
};

#[derive(Clone, Copy)]
pub(super) struct Module {
    pub pid: u32,
    pub started: u64,
    // First two components of VS_FIXEDFILEINFO.dwFileVersionMS.
    pub version: (u16, u16),
    pub visible: bool,
}

pub(super) trait Adapter {
    fn now(&self) -> Instant {
        Instant::now()
    }
    fn probe(&mut self, expected_pid: Option<u32>) -> Option<Module>;
    fn activate(&mut self, path: &Path) -> bool;
}

#[derive(Clone, Copy)]
pub(super) enum Click<'a> {
    Toggle(&'a Path),
    Switch(&'a Path),
    Close,
}

#[derive(Debug, PartialEq, Eq)]
pub(super) enum Outcome {
    Sent,
    Ignored,
    Builtin,
}

struct Active {
    pid: u32,
    started: u64,
    path: PathBuf,
    opened: Instant,
}

// DOS devices can be addressed even as an absolute path with an extension.
fn reserved_component(part: &str) -> bool {
    let stem = part
        .split('.')
        .next()
        .unwrap_or_default()
        .trim_end_matches(' ')
        .to_ascii_uppercase();
    matches!(
        stem.as_str(),
        "CON" | "PRN" | "AUX" | "NUL" | "CONIN$" | "CONOUT$"
    ) || matches!(
        stem.strip_prefix("COM")
            .or_else(|| stem.strip_prefix("LPT")),
        Some("1" | "2" | "3" | "4" | "5" | "6" | "7" | "8" | "9" | "¹" | "²" | "³")
    )
}

#[derive(Default)]
pub(super) struct Session {
    enabled: bool,
    active: Option<Active>,
}

pub(super) fn local_path(path: &Path) -> bool {
    let Some(s) = path.to_str() else {
        return false;
    };
    let bytes = s.as_bytes();
    bytes.len() >= 3
        && bytes[0].is_ascii_alphabetic()
        && bytes[1] == b':'
        && matches!(bytes[2], b'\\' | b'/')
        && !bytes[2..]
            .windows(2)
            .any(|pair| pair.iter().all(|b| matches!(*b, b'\\' | b'/')))
        && !s[2..].contains([':', '"', '|', '<', '>', '?', '*'])
        && !s.chars().any(char::is_control)
        && !s[3..]
            .split(['\\', '/'])
            .any(|part| part.ends_with([' ', '.']) || reserved_component(part))
}

pub(super) fn activation_command(exe: &Path, path: &Path) -> Command {
    let mut command = Command::new(exe);
    if let Some(dir) = exe.parent() {
        // Only affect this child. Neither Glide's working directory nor its
        // inherited PATH should supply a library to Peek.
        command.current_dir(dir).env("PATH", dir);
    }
    command.arg(path);
    command
}

impl Session {
    pub fn enabled(&self) -> bool {
        self.enabled
    }

    pub fn set_enabled(&mut self, enabled: bool) {
        self.enabled = enabled;
        if !enabled {
            self.active = None;
        }
    }

    pub fn forget(&mut self) {
        self.active = None;
    }

    pub fn current_path(&self) -> Option<&Path> {
        self.active.as_ref().map(|active| active.path.as_path())
    }

    pub fn is_current(&self, path: &Path) -> bool {
        self.current_path().is_some_and(|old| {
            old == path
                || matches!((old.to_str(), path.to_str()), (Some(a), Some(b))
                if Path::new(&a.to_lowercase()) == Path::new(&b.to_lowercase()))
        })
    }

    pub fn click(&mut self, click: Click<'_>, adapter: &mut impl Adapter) -> Outcome {
        // A failed follow/close must never open a new preview. Only an explicit
        // request to open a file may fall back to Glide's built-in viewer.
        let click = match click {
            Click::Toggle(path) if self.is_current(path) => Click::Close,
            Click::Switch(path) if self.is_current(path) => return Outcome::Ignored,
            other => other,
        };
        let previous = self.active.take();
        let (path, expected, fallback) = match (click, previous.as_ref()) {
            (Click::Close, Some(old)) => (old.path.as_path(), Some(old), Outcome::Ignored),
            (Click::Toggle(p), _) => (p, None, Outcome::Builtin),
            (Click::Switch(p), Some(old)) => (p, Some(old), Outcome::Ignored),
            _ => return Outcome::Ignored,
        };
        if !self.enabled || !local_path(path) {
            return fallback;
        }
        let Some(module) = adapter.probe(expected.map(|old| old.pid)) else {
            return fallback;
        };
        if module.version < (0, 96)
            || expected.is_some_and(|old| old.pid != module.pid || old.started != module.started)
        {
            return fallback;
        }
        let mut opened = None;
        match (click, previous.as_ref()) {
            (Click::Close, _) if !module.visible => return Outcome::Ignored,
            (Click::Switch(_), Some(old)) => {
                // The window may not be visible yet. Only the original activation
                // starts this timer: repeated selection must not extend it.
                if !module.visible
                    && adapter.now().saturating_duration_since(old.opened)
                        >= Duration::from_millis(300)
                {
                    return Outcome::Ignored;
                }
                opened = Some(old.opened);
            }
            _ => {}
        }
        if !adapter.activate(path) {
            return fallback;
        }
        if !matches!(click, Click::Close) {
            self.active = Some(Active {
                pid: module.pid,
                started: module.started,
                path: path.to_owned(),
                opened: opened.unwrap_or_else(|| adapter.now()),
            });
        }
        Outcome::Sent
    }
}

#[cfg(test)]
#[path = "peek_tests.rs"]
mod tests;
