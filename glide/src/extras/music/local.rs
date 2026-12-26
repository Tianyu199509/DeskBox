//! Local-only selection and bounded caches, adapted from LocalFileLyricsProvider,
//! LyricTrackMatcher and LyricsCacheStore, DeskBox 1.6.5 © 2026 Tianyu Zhu.
//! GPL-3.0-only. The source is injected, so tests never consult user folders.
use super::lyrics::Lyrics;
use std::{
    collections::VecDeque,
    path::{Path, PathBuf},
    sync::atomic::{AtomicBool, Ordering},
    time::{Duration, SystemTime},
};

#[path = "queue.rs"]
mod queue;
pub(super) fn supports_queue(path: &Path) -> bool {
    queue::eligible(path)
}
pub(super) const EXTENSIONS: &[&str] = &[
    "qrc", "yrc", "krc", "lrcx", "lrc", "ttml", "srt", "vtt", "json", "txt",
];
const AUDIO: &[&str] = &[
    "flac", "mp3", "m4a", "wav", "ogg", "opus", "ape", "aac", "wma", "alac", "dsf",
];
const TRANSLATIONS: &[&str] = &[
    "_qmts", "_ts", ".ts", "_tr", ".tr", "_trans", ".trans", ".zh", "_zh", ".chs", "_chs", ".cht",
    "_cht", ".ru", "_ru",
];
const ROMANIZED: &[&str] = &["_qmroma", "_romaji", ".romaji", "_roma", ".roma"];
const SUBDIRS: &[&str] = &[
    "QQMusicLyricNew",
    "QQMusicLyric",
    "Lyric",
    "Lyrics",
    "Cache/Lyric",
    "Download/Lyric",
];
const MAX_SCANNED: usize = 10_000;
const MAX_BYTES: usize = 5 * 1024 * 1024;
const MAX_ENTRIES: usize = 20;
pub(super) const MAX_FOLDERS: usize = 8;
pub(super) type Stamp = (u64, SystemTime);
pub(super) trait Source {
    fn stamp(&self, path: &Path) -> Option<Stamp>;
    fn list(
        &mut self,
        path: &Path,
        remaining: usize,
        stop: &AtomicBool,
    ) -> Result<Vec<PathBuf>, ()>;
    fn read(&mut self, path: &Path) -> Option<Vec<u8>>;
    fn read_player_cache(&mut self, path: &Path) -> Option<Vec<u8>>;
    fn temp_name(&self, id: &str) -> Option<String>;
}

#[derive(Clone, Debug, Eq, PartialEq)]
pub(super) struct Song {
    title: String,
    artist: String,
    album: String,
    duration: u64,
}
impl Song {
    pub(super) fn new(title: &str, artist: &str, album: &str, duration: u64) -> Option<Self> {
        let title = title.trim();
        if title.is_empty()
            || title == "Медиаплеер"
            || title.len() > 1024
            || normalize(title).is_empty()
        {
            return None;
        }
        Some(Self {
            title: title.to_owned(),
            artist: artist.trim().chars().take(250).collect(),
            album: album.trim().chars().take(250).collect(),
            duration,
        })
    }
}

fn normalize(s: &str) -> String {
    s.chars()
        .filter(|c| c.is_alphanumeric())
        .flat_map(char::to_lowercase)
        .collect()
}
fn lead(s: &str) -> &str {
    let mut value = s;
    for sep in [" / ", " & ", "、", " feat. ", " ft. ", ", ", "; "] {
        if let Some((first, _)) = value.split_once(sep) {
            value = first;
        }
    }
    value.trim()
}
fn title_key(s: &str) -> String {
    let lower = s.trim().to_lowercase();
    let mut title = lower.as_str();
    for sep in [" (", "（", " [", " - ", " feat. ", " ft. "] {
        if let Some((first, last)) = title.rsplit_once(sep)
            && (matches!(sep, " feat. " | " ft. ")
                || [
                    "live",
                    "remaster",
                    "feat.",
                    "ft.",
                    "концерт",
                    "ремастер",
                    "现场版",
                ]
                .iter()
                .any(|k| {
                    last.split(|c: char| !c.is_alphanumeric())
                        .any(|part| part == k.trim_end_matches('.'))
                }))
        {
            title = first;
        }
    }
    normalize(title)
}
fn segment(name: &str) -> bool {
    !name.is_empty()
        && name.len() <= 240
        && !name.ends_with(['.', ' '])
        && !name.contains(['/', '\\', ':', '<', '>', '"', '|', '?', '*'])
        && !name.chars().any(char::is_control)
}
fn directories(roots: &[PathBuf], song: &Song) -> Vec<PathBuf> {
    let mut dirs = Vec::new();
    let artist = lead(&song.artist);
    for root in roots.iter().take(MAX_FOLDERS) {
        dirs.push(root.clone());
        dirs.extend(SUBDIRS.iter().map(|name| root.join(name)));
        if segment(artist) {
            dirs.push(root.join(artist));
            if segment(&song.album) {
                dirs.push(root.join(artist).join(&song.album));
            }
        }
    }
    dirs
}

fn stem_of(path: &Path) -> Option<(String, usize)> {
    let ext = path.extension()?.to_str()?;
    let rank = EXTENSIONS
        .iter()
        .position(|e| ext.eq_ignore_ascii_case(e))?;
    Some((path.file_stem()?.to_str()?.trim().to_lowercase(), rank))
}
fn strip_audio(s: &str) -> &str {
    if let Some((base, extension)) = s.rsplit_once('.')
        && AUDIO.contains(&extension)
    {
        base
    } else {
        s
    }
}
fn strip_track(s: &str) -> &str {
    let rest = s.trim_start_matches(|c: char| c.is_ascii_digit());
    if rest.len() < s.len()
        && s.len() - rest.len() <= 3
        && rest.starts_with(['.', ')', '-', ' ', '_'])
    {
        rest.trim_start_matches(['.', ')', '-', ' ', '_'])
    } else {
        s
    }
}
struct Matcher {
    title: String,
    cleaned: String,
    artist: String,
    lead: String,
    duration: u64,
}
impl Matcher {
    fn new(song: &Song) -> Self {
        Self {
            title: normalize(&song.title),
            cleaned: title_key(&song.title),
            artist: normalize(&song.artist),
            lead: normalize(lead(&song.artist)),
            duration: song.duration,
        }
    }
    fn score(&self, stem: &str) -> Option<(i32, Option<u64>)> {
        let mut name = strip_audio(stem);
        if TRANSLATIONS
            .iter()
            .chain(ROMANIZED)
            .any(|suffix| name.ends_with(suffix))
        {
            return None;
        }
        name = name.strip_suffix("_qm").unwrap_or(name);
        if let Some((base, id)) = name.rsplit_once('-')
            && id.len() == 32
            && id.bytes().all(|b| b.is_ascii_hexdigit())
        {
            name = base.trim_end();
        }
        if normalize(name) == self.title {
            return Some((91, None));
        }
        if let Some((title, artist)) = name.rsplit_once(" - ")
            && let Some(score) = self.pair(artist, title)
        {
            return Some((score, None));
        }
        name = strip_track(name);
        if title_key(name) == self.cleaned {
            return Some((88, None));
        }
        let mut duration = None;
        if let Some((artist, title)) = name.split_once(" - ") {
            let mut title = title;
            for (idx, _) in title.match_indices(" - ") {
                let part = &title[idx + 3..];
                if let Ok(n) = part.split(" - ").next()?.trim().parse::<u64>()
                    && (5..=36_000).contains(&n)
                    && (part.contains(" - ") || stem.ends_with("_qm"))
                {
                    duration = Some(n);
                    title = &title[..idx];
                    break;
                }
            }
            if let Some(mut score) = self.pair(artist, title) {
                if let Some(d) = duration
                    && self.duration > 5
                {
                    score += match d.abs_diff(self.duration) {
                        0..=3 => 6,
                        4..=8 => 3,
                        26.. => -15,
                        _ => 0,
                    };
                }
                return Some((score, duration));
            }
        }
        let (title, artist) = name.rsplit_once(" - ")?;
        self.pair(artist, title).map(|score| (score, None))
    }
    fn pair(&self, artist: &str, title: &str) -> Option<i32> {
        if title_key(title) != self.cleaned {
            return None;
        }
        let score = if normalize(artist) == self.artist {
            100
        } else if self.artist.is_empty() {
            90
        } else if normalize(lead(artist)) == self.lead {
            97
        } else {
            return None;
        };
        Some(score - if normalize(title) == self.title { 0 } else { 2 })
    }
}

#[derive(Clone)]
pub(super) struct Found {
    pub(super) doc: Lyrics,
    pub(super) name: String,
}
struct Cached {
    song: Song,
    folders: Vec<PathBuf>,
    created: Duration,
    stamps: Vec<(PathBuf, Option<Stamp>)>,
    result: Option<Found>,
    bytes: usize,
}
struct Index {
    dir: PathBuf,
    stamp: Stamp,
    names: Vec<PathBuf>,
    last: Duration,
    count: usize,
    complete: bool,
}
#[derive(Default)]
pub(super) struct Cache {
    queue: bool,
    records: VecDeque<Cached>,
    indexes: VecDeque<Index>,
}
fn check(stop: &AtomicBool) -> Result<(), ()> {
    if stop.load(Ordering::Relaxed) {
        Err(())
    } else {
        Ok(())
    }
}
impl Cache {
    pub(super) fn set_queue(&mut self, allowed: bool) {
        if self.queue != allowed {
            self.clear();
            self.queue = allowed;
        }
    }
    pub(super) fn len(&self) -> usize {
        self.records.len()
    }
    pub(super) fn is_empty(&self) -> bool {
        self.records.is_empty() && self.indexes.is_empty()
    }
    pub(super) fn clear(&mut self) {
        *self = Self::default();
    }
    fn index(
        &mut self,
        fs: &mut impl Source,
        dir: &Path,
        stamp: Stamp,
        now: Duration,
        remaining: &mut usize,
        stop: &AtomicBool,
    ) -> Result<&[PathBuf], ()> {
        self.indexes.retain(|entry| {
            entry.complete
                && now.saturating_sub(entry.last) < Duration::from_secs(600)
                && (entry.dir != dir || entry.stamp == stamp)
        });
        if let Some(i) = self.indexes.iter().position(|index| index.dir == dir) {
            let mut entry = self.indexes.remove(i).unwrap();
            entry.last = now;
            self.indexes.push_front(entry);
        } else {
            let mut names = fs.list(dir, *remaining, stop)?;
            let count = names.len();
            names.retain(|p| p.parent() == Some(dir) && stem_of(p).is_some());
            self.indexes.push_front(Index {
                dir: dir.to_owned(),
                stamp,
                names,
                last: now,
                count,
                complete: count < *remaining,
            });
            self.indexes.truncate(6);
        }
        let entry = &self.indexes[0];
        let take = (*remaining).min(entry.names.len());
        *remaining = remaining.saturating_sub(entry.count);
        Ok(&entry.names[..take])
    }

    pub(super) fn find(
        &mut self,
        fs: &mut impl Source,
        song: &Song,
        folders: &[PathBuf],
        now: Duration,
        stop: &AtomicBool,
    ) -> Result<Option<Found>, ()> {
        check(stop)?;
        if folders.is_empty() {
            return Ok(None);
        }
        let folders = &folders[..folders.len().min(MAX_FOLDERS)];
        if !folders
            .iter()
            .any(|root| !stop.load(Ordering::Relaxed) && fs.stamp(root).is_some())
        {
            return Err(());
        }
        if let Some(i) = self
            .records
            .iter()
            .position(|item| item.song == *song && item.folders == folders)
        {
            let entry = self.records.remove(i).unwrap();
            let days = if entry.result.is_some() { 30 } else { 1 };
            if now.saturating_sub(entry.created) < Duration::from_secs(days * 86400)
                && entry
                    .stamps
                    .iter()
                    .all(|(p, stamp)| !stop.load(Ordering::Relaxed) && fs.stamp(p) == *stamp)
            {
                let result = entry.result.clone();
                self.records.push_front(entry);
                return Ok(result);
            }
        }
        let matcher = Matcher::new(song);
        let mut remaining = MAX_SCANNED;
        let mut stamps = Vec::new();
        let mut matches = Vec::new();
        let mut companions = Vec::new();
        let mut incomplete = false;
        for (order, dir) in directories(folders, song).into_iter().enumerate() {
            check(stop)?;
            if remaining == 0 {
                incomplete = true;
                break;
            }
            let stamp = fs.stamp(&dir);
            stamps.push((dir.clone(), stamp));
            let Some(stamp) = stamp else {
                continue;
            };
            let Ok(names) = self.index(fs, &dir, stamp, now, &mut remaining, stop) else {
                incomplete = true;
                continue;
            };
            for path in names {
                check(stop)?;
                let Some((stem, rank)) = stem_of(path) else {
                    continue;
                };
                if let Some((idx, suffix)) = TRANSLATIONS
                    .iter()
                    .enumerate()
                    .find(|(_, s)| stem.ends_with(**s))
                {
                    companions.push((
                        idx,
                        rank,
                        path.clone(),
                        stem[..stem.len() - suffix.len()].to_string(),
                    ));
                } else if let Some((score, duration)) = matcher.score(&stem) {
                    matches.push((-score, order, rank, path.clone(), duration));
                }
            }
        }
        matches.sort_unstable();
        companions.sort_unstable();
        let mut result = None;
        for (_, _, _, path, duration) in matches.into_iter().take(4) {
            check(stop)?;
            stamps.push((path.clone(), fs.stamp(&path)));
            let Some(data) = fs.read(&path) else {
                incomplete = true;
                continue;
            };
            let mut doc = Lyrics::from_bytes(&data);
            if doc.error {
                continue;
            }
            if doc.duration.is_none() {
                doc.duration = duration.map(|n| n as i64 * 1000);
            }
            if !doc.instrumental
                && let Some((stem, _)) = stem_of(&path)
            {
                let base = stem.strip_suffix("_qm").unwrap_or(&stem);
                for (_, _, p, _) in companions
                    .iter()
                    .filter(|(_, _, p, s)| p.parent() == path.parent() && (s == base || s == &stem))
                    .take(4)
                {
                    check(stop)?;
                    stamps.push((p.clone(), fs.stamp(p)));
                    if let Some(data) = fs.read(p) {
                        let extra = Lyrics::from_bytes(&data);
                        if !extra.rows.is_empty() {
                            doc.merge(&extra);
                            break;
                        }
                    }
                }
            }
            result = Some(Found {
                doc,
                name: path
                    .file_name()
                    .unwrap_or_default()
                    .to_string_lossy()
                    .into_owned(),
            });
            break;
        }
        check(stop)?;
        if self.queue && result.is_none() {
            result = queue::find(fs, folders, &matcher, stop, &mut stamps)?;
        }
        check(stop)?;
        if incomplete && result.is_none() {
            return Err(());
        }
        let bytes = result.as_ref().map_or(0, |hit| {
            hit.doc.rows.iter().map(|(_, s)| s.len() + 32).sum()
        });
        if !incomplete && bytes <= MAX_BYTES {
            self.records.push_front(Cached {
                song: song.clone(),
                folders: folders.to_vec(),
                created: now,
                stamps,
                result: result.clone(),
                bytes,
            });
            while self.records.len() > MAX_ENTRIES
                || self.records.iter().map(|v| v.bytes).sum::<usize>() > MAX_BYTES
            {
                self.records.pop_back();
            }
        }
        Ok(result)
    }
}

#[cfg(test)]
#[path = "local_tests.rs"]
mod tests;
