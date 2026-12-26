// SPDX-License-Identifier: GPL-3.0-only
//! Lexical checks only. The adapter must independently reject aliases, links,
//! remote or non-recyclable volumes and protected destinations.

use super::Error;
use std::collections::BTreeMap;

const BIN: &str = "::{645FF040-5081-101B-9F08-00AA002F954E}";

/// The host supplies a trusted hit-test and cached namespace metadata, never a
/// label or a path from a widget. Use the same check on hover and on drop.
#[derive(Clone, Copy)]
pub enum Target<'a> {
    Ordinary,
    Card,
    // Reserved for a verified namespace target, never a label supplied by a manifest.
    #[cfg_attr(not(test), allow(dead_code))]
    Shortcut {
        path: &'a str,
        parsing_name: &'a str,
    },
}

impl Target<'_> {
    pub fn accepts(self) -> bool {
        self.exclusion().is_ok()
    }

    pub(super) fn exclusion(self) -> Result<Option<String>, Error> {
        match self {
            Self::Card => Ok(None),
            Self::Shortcut { path, parsing_name }
                if parsing_name.trim().eq_ignore_ascii_case(BIN)
                    && path
                        .rsplit_once('.')
                        .is_some_and(|(_, ext)| ext.eq_ignore_ascii_case("lnk")) =>
            {
                local_path(path)
                    .map(|s| Some(s.to_lowercase()))
                    .ok_or(Error::WrongTarget)
            }
            _ => Err(Error::WrongTarget),
        }
    }
}

// Align with files/drops.rs. Reject the whole payload before inspecting any item.
fn check_size(paths: &[impl AsRef<str>]) -> Result<(), Error> {
    if paths.len() > 4096 {
        return Err(Error::TooLarge);
    }
    let mut units = 0;
    for raw in paths {
        let n = raw.as_ref().encode_utf16().take(32768).count();
        units += n;
        if n > 32767 || units > 4 << 20 {
            return Err(Error::TooLarge);
        }
    }
    Ok(())
}

// Only file:///X:/... with an empty authority. Never decode raw filesystem
// names, fold dot segments, silently trim file names, or accept encoded slashes.
fn decode_uri(raw: &str) -> Option<String> {
    let path = raw.get("file:///".len()..)?;
    if path.contains(['?', '#', '\\']) || path.get(1..3) != Some(":/") {
        return None;
    }
    let mut bytes = path.bytes();
    let mut decoded = Vec::with_capacity(path.len());
    while let Some(b) = bytes.next() {
        if b == b'%' {
            let hi = (bytes.next()? as char).to_digit(16)?;
            let lo = (bytes.next()? as char).to_digit(16)?;
            let byte = (hi * 16 + lo) as u8;
            if matches!(byte, b'/' | b'\\' | b':') {
                return None;
            }
            decoded.push(byte);
        } else {
            decoded.push(b);
        }
    }
    String::from_utf8(decoded).ok()
}

fn misleading(c: char) -> bool {
    c.is_control()
        || matches!(c, '\u{061c}' | '\u{200e}' | '\u{200f}' | '\u{2028}'..='\u{202e}' | '\u{2066}'..='\u{2069}')
}

fn valid_name(name: &str) -> bool {
    if name.is_empty()
        || name.ends_with([' ', '.'])
        || name.encode_utf16().count() > 255
        || name.contains(['<', '>', ':', '"', '|', '?', '*'])
        || name.chars().any(misleading)
    {
        return false;
    }
    let stem = name
        .split('.')
        .next()
        .unwrap_or_default()
        .trim_end()
        .to_ascii_uppercase();
    if matches!(
        stem.as_str(),
        "CON" | "PRN" | "AUX" | "NUL" | "CONIN$" | "CONOUT$" | "CLOCK$"
    ) {
        return false;
    }
    !stem
        .strip_prefix("COM")
        .or_else(|| stem.strip_prefix("LPT"))
        .is_some_and(|n| {
            matches!(
                n,
                "1" | "2" | "3" | "4" | "5" | "6" | "7" | "8" | "9" | "¹" | "²" | "³"
            )
        })
}

fn local_path(raw: &str) -> Option<String> {
    let mut path = if raw
        .get(..8)
        .is_some_and(|s| s.eq_ignore_ascii_case("file:///"))
    {
        decode_uri(raw)?
    } else {
        raw.to_owned()
    }
    .replace('/', "\\");
    if path.ends_with('\\') {
        path.pop();
    }
    if !path.as_bytes().first()?.is_ascii_alphabetic()
        || path.get(1..3) != Some(":\\")
        || !path[3..].split('\\').all(valid_name)
    {
        return None;
    }
    Some(path)
}

fn inside(path: &str, root: &str) -> bool {
    path.strip_prefix(root)
        .is_some_and(|rest| rest.is_empty() || rest.starts_with('\\'))
}

pub(super) struct Policy(Vec<String>);

impl Policy {
    pub(super) fn new(protected: &[&str]) -> Result<Self, Error> {
        if protected.is_empty() {
            return Err(Error::InvalidRoots);
        }
        protected
            .iter()
            .map(|root| {
                local_path(root)
                    .map(|r| r.to_lowercase())
                    .ok_or(Error::InvalidRoots)
            })
            .collect::<Result<Vec<_>, _>>()
            .map(Self)
    }

    fn protected(&self, key: &str, shortcut: Option<&str>) -> bool {
        let mut parts = key[3..].split('\\');
        let top = parts.next().unwrap_or_default();
        matches!(
            top,
            "windows"
                | "program files"
                | "program files (x86)"
                | "system volume information"
                | "$recycle.bin"
        ) || top == "virtualdrops"
            || parts.any(|part| part == "virtualdrops")
            || self
                .0
                .iter()
                .map(String::as_str)
                .chain(shortcut)
                .any(|root| inside(key, root) || inside(root, key))
    }

    pub(super) fn candidates(
        &self,
        raw: &[impl AsRef<str>],
        shortcut: Option<&str>,
    ) -> Result<(Vec<String>, usize), Error> {
        check_size(raw)?;
        let mut seen = BTreeMap::new();
        let mut candidates = Vec::new();
        let mut blocked = 0;
        for source in raw {
            let raw = source.as_ref();
            if raw.trim().is_empty() {
                continue;
            }
            let Some(path) = local_path(raw) else {
                blocked += 1;
                continue;
            };
            let mut key = path.to_lowercase();
            let protected = self.protected(&key, shortcut);
            // The separator makes an ancestor the immediate predecessor of
            // its first child even if a sibling has a similar name.
            key.push('\\');
            if seen.insert(key, protected).is_some() {
                continue;
            }
            if protected {
                blocked += 1;
            } else {
                candidates.push(path);
            }
        }
        if seen
            .iter()
            .zip(seen.iter().skip(1))
            .any(|((a, blocked), (b, _))| !*blocked && b.starts_with(a))
        {
            return Err(Error::NestedPaths);
        }
        Ok((candidates, blocked))
    }
}
