//! Read-only Windows adapter. All discovery is started from the music menu.
//! Based on LocalLyricsCacheAutoDetector, DeskBox 1.6.5 © 2026 Tianyu Zhu.
//! GPL-3.0-only. Only fixed or removable local volumes, never UNC or placeholders.
use super::{
    local::{EXTENSIONS, Source, Stamp},
    lyrics::{LIMIT, decode_text},
};
use std::{
    fs::{self, Metadata, OpenOptions},
    io::Read,
    os::windows::fs::{MetadataExt, OpenOptionsExt},
    path::{Component, Path, PathBuf},
    sync::atomic::{AtomicBool, Ordering},
};
use windows_sys::Win32::Storage::FileSystem::{
    FILE_ATTRIBUTE_OFFLINE, FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS, FILE_ATTRIBUTE_RECALL_ON_OPEN,
    FILE_ATTRIBUTE_REPARSE_POINT, FILE_FLAG_OPEN_REPARSE_POINT, GetDriveTypeW, GetLogicalDrives,
};

pub(super) struct Disk;

pub(super) fn local_syntax(path: &Path) -> bool {
    let Some(raw) = path.to_str() else {
        return false;
    };
    let bytes = raw.as_bytes();
    if bytes.len() < 3
        || !bytes[0].is_ascii_alphabetic()
        || bytes[1] != b':'
        || !matches!(bytes[2], b'\\' | b'/')
    {
        return false;
    }
    raw[3..].split(['\\', '/']).all(|item| {
        let base = item
            .split('.')
            .next()
            .unwrap_or_default()
            .trim_end()
            .to_ascii_uppercase();
        let device = matches!(
            base.as_str(),
            "NUL" | "CON" | "PRN" | "AUX" | "CONIN$" | "CONOUT$"
        ) || ["COM", "LPT"].iter().any(|prefix| {
            base.strip_prefix(prefix).is_some_and(|s| {
                matches!(
                    s,
                    "0" | "1" | "2" | "3" | "4" | "5" | "6" | "7" | "8" | "9" | "¹" | "²" | "³"
                )
            })
        });
        !device
            && !item.ends_with(['.', ' '])
            && !item.contains([':', '*', '?', '"', '<', '>', '|'])
            && !item.chars().any(char::is_control)
    })
}

fn drive_kind(letter: u8) -> u32 {
    let root = [u16::from(letter), 58, 92, 0];
    // SAFETY: NUL-terminated drive root with static length.
    unsafe { GetDriveTypeW(root.as_ptr()) }
}

fn plain(meta: &Metadata) -> bool {
    meta.file_attributes()
        & (FILE_ATTRIBUTE_REPARSE_POINT
            | FILE_ATTRIBUTE_OFFLINE
            | FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS
            | FILE_ATTRIBUTE_RECALL_ON_OPEN)
        == 0
}

fn checked(path: &Path) -> Option<Metadata> {
    if crate::testing()
        || !local_syntax(path)
        || !matches!(drive_kind(path.as_os_str().as_encoded_bytes()[0]), 2 | 3)
    {
        return None;
    }
    let mut part = PathBuf::new();
    let mut last = None;
    for segment in path.components() {
        part.push(segment);
        if matches!(segment, Component::Normal(_)) {
            let info = part.symlink_metadata().ok()?;
            if !plain(&info) {
                return None;
            }
            last = Some(info);
        }
    }
    // No automatic searches at the volume root.
    last
}

fn read_bounded(path: &Path, limit: usize) -> Option<Vec<u8>> {
    let meta = checked(path)?;
    if !meta.is_file() || meta.len() > limit as u64 {
        return None;
    }
    let file = OpenOptions::new()
        .read(true)
        .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT)
        .open(path)
        .ok()?;
    let meta = file.metadata().ok()?;
    if !plain(&meta) || !meta.is_file() || meta.len() > limit as u64 {
        return None;
    }
    let mut bytes = Vec::new();
    file.take(limit as u64 + 1).read_to_end(&mut bytes).ok()?;
    (bytes.len() <= limit).then_some(bytes)
}
impl Source for Disk {
    fn read_player_cache(&mut self, path: &Path) -> Option<Vec<u8>> {
        read_bounded(path, LIMIT)
    }
    fn temp_name(&self, id: &str) -> Option<String> {
        use windows_sys::Win32::Security::Cryptography::{CALG_MD5, CryptHashCertificate};
        if crate::testing() || id.len() > 20 || !id.bytes().all(|b| b.is_ascii_digit()) {
            return None;
        }
        let mut result = [0u8; 16];
        let mut size = result.len() as u32;
        // SAFETY: the byte count is checked above and result is writable for size.
        // This is the player's legacy file naming convention, never a security check.
        let ok = unsafe {
            CryptHashCertificate(
                0,
                CALG_MD5,
                0,
                id.as_ptr(),
                id.len() as u32,
                result.as_mut_ptr(),
                &mut size,
            )
        };
        if ok == 0 || size != 16 {
            return None;
        }
        Some(format!("{:032x}", u128::from_be_bytes(result)))
    }

    fn stamp(&self, path: &Path) -> Option<Stamp> {
        let meta = checked(path)?;
        Some((meta.len(), meta.modified().ok()?))
    }
    fn list(
        &mut self,
        path: &Path,
        remaining: usize,
        stop: &AtomicBool,
    ) -> Result<Vec<PathBuf>, ()> {
        if !checked(path).is_some_and(|m| m.is_dir()) {
            return Err(());
        }
        let mut files = Vec::new();
        for entry in fs::read_dir(path).map_err(|_| ())?.take(remaining) {
            if stop.load(Ordering::Relaxed) {
                return Err(());
            }
            let Ok(entry) = entry else { continue };
            files.push(entry.path());
        }
        Ok(files)
    }
    fn read(&mut self, path: &Path) -> Option<Vec<u8>> {
        let ext = path.extension()?.to_str()?;
        if !EXTENSIONS.iter().any(|s| s.eq_ignore_ascii_case(ext)) {
            return None;
        }
        read_bounded(path, LIMIT)
    }
}

fn qq(base: &Path, out: &mut Vec<PathBuf>) {
    out.push(base.join("QQMusicLyricNew"));
    out.push(base.join("QQMusicLyric"));
}

fn hints(home: &Path, local: &Path, drives: &[PathBuf]) -> Vec<PathBuf> {
    let mut out = Vec::new();
    qq(&home.join("Music/VipSongsDownload"), &mut out);
    out.push(local.join("NetEase/CloudMusic"));
    out.push(local.join("NetEase/CloudMusic/Cache"));
    for drive in drives {
        qq(&drive.join("QQMusicCache"), &mut out);
        for name in [
            "KuGou/Lyric",
            "KuGouTemp/Lyric",
            "Program Files (x86)/KuGou/KGMusic/Lyrics",
            "Program Files/KuGou/KGMusic/Lyrics",
        ] {
            out.push(drive.join(name));
        }
    }
    out
}

fn ini_hints(text: &str, is_qq: bool) -> Vec<PathBuf> {
    let mut out = Vec::new();
    for line in text.lines() {
        if out.len() >= 32 {
            break;
        }
        let Some((key, value)) = line.split_once('=') else {
            continue;
        };
        let base = Path::new(value.trim().trim_matches('"'));
        if !local_syntax(base) {
            continue;
        }
        let key = key.trim().to_ascii_lowercase();
        if is_qq {
            if key == "path" {
                qq(base, &mut out);
                if let Some(parent) = base.parent() {
                    qq(parent, &mut out);
                }
            }
        } else if key == "lyricpath" {
            out.push(base.to_owned());
        } else if key == "downloadpath" || key == "temppath" {
            for root in [Some(base), base.parent().filter(|_| key == "temppath")]
                .into_iter()
                .flatten()
            {
                out.push(root.join("Lyric"));
                out.push(root.join("Lyrics"));
            }
        }
    }
    out
}

pub(super) fn detect(stop: &AtomicBool) -> Vec<PathBuf> {
    if crate::testing() || stop.load(Ordering::Relaxed) {
        return Vec::new();
    }
    let folder = |key| std::env::var_os(key).map(PathBuf::from).unwrap_or_default();
    // SAFETY: no pointers or handles. Query only the fixed-drive bitmask.
    let mask = unsafe { GetLogicalDrives() };
    let drives: Vec<_> = (b'A'..=b'Z')
        .filter(|&letter| mask & (1 << (letter - b'A')) != 0 && drive_kind(letter) == 3)
        .map(|letter| PathBuf::from(format!("{}:\\", char::from(letter))))
        .collect();
    let mut candidates = hints(&folder("USERPROFILE"), &folder("LOCALAPPDATA"), &drives);
    let roaming = folder("APPDATA");
    for (name, is_qq) in [
        ("Tencent/QQMusic/WebkitCachePath.ini", true),
        ("KuGou8/KuGou.ini", false),
        ("KuGou/KuGou.ini", false),
    ] {
        if stop.load(Ordering::Relaxed) {
            return Vec::new();
        }
        if let Some(data) = read_bounded(&roaming.join(name), 256 * 1024)
            && let Some(text) = decode_text(&data)
        {
            candidates.extend(ini_hints(&text, is_qq));
        }
    }
    let mut found = Vec::new();
    for path in candidates {
        if stop.load(Ordering::Relaxed) || found.len() >= 24 {
            break;
        }
        if checked(&path).is_some_and(|meta| meta.is_dir()) && !found.contains(&path) {
            found.push(path);
        }
    }
    found
}

#[cfg(test)]
#[path = "local_files_tests.rs"]
mod tests;
