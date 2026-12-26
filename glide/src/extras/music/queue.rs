//! Optional compatibility with the local CloudMusic queue index. No parent
//! traversal, playlist updates, media access or remote lookups. Based on
//! LocalFileLyricsProvider (DeskBox 1.6.5 © 2026 Tianyu Zhu, GPL-3.0-only).
use super::*;
use serde_json::Value;

pub(super) fn eligible(root: &Path) -> bool {
    root.file_name()
        .and_then(|v| v.to_str())
        .is_some_and(|n| n.eq_ignore_ascii_case("CloudMusic"))
}

fn parse(item: &Value, matcher: &Matcher) -> Option<(i32, String, Option<u64>)> {
    let data = item.get("track").unwrap_or(item);
    let value = data.get("id").or_else(|| item.get("id"))?;
    let id = if let Some(text) = value.as_str() {
        text.trim().to_owned()
    } else {
        value.as_u64()?.to_string()
    };
    if id.is_empty() || id.len() > 20 || !id.bytes().all(|v| v.is_ascii_digit()) {
        return None;
    }
    let title = data.get("name")?.as_str()?;
    let artist = data
        .get("artists")
        .or_else(|| data.get("ar"))?
        .as_array()?
        .iter()
        .take(12)
        .filter_map(|a| a.get("name")?.as_str())
        .collect::<Vec<_>>()
        .join(" / ");
    let mut score = matcher.pair(&artist, title)?;
    let seconds = data
        .get("duration")
        .or_else(|| data.get("dt"))
        .and_then(Value::as_u64)
        .filter(|n| (5000..=36_000_000).contains(n))
        .map(|n| (n + 500) / 1000);
    if let Some(n) = seconds
        && matcher.duration > 5
    {
        score += match n.abs_diff(matcher.duration) {
            0..=3 => 6,
            4..=8 => 3,
            26.. => -15,
            _ => 0,
        };
    }
    Some((score, id, seconds))
}

// Called exclusively after local name matching missed and both grants are on.
pub(super) fn find(
    fs: &mut impl Source,
    folders: &[PathBuf],
    matcher: &Matcher,
    stop: &AtomicBool,
    stamps: &mut Vec<(PathBuf, Option<Stamp>)>,
) -> Result<Option<Found>, ()> {
    for root in folders.iter().filter(|path| eligible(path)) {
        let mut matches = Vec::new();
        for (name, field) in [("playingList", "list"), ("fmPlay", "queue")] {
            check(stop)?;
            let path = root.join("webdata/file").join(name);
            let stamp = fs.stamp(&path);
            stamps.push((path.clone(), stamp));
            let Some((size, _)) = stamp else {
                continue;
            };
            if size > super::super::lyrics::LIMIT as u64 {
                continue;
            }
            let Some(bytes) = fs.read_player_cache(&path) else {
                continue;
            };
            let Ok(index) = serde_json::from_slice::<Value>(
                bytes.strip_prefix(&[239, 187, 191]).unwrap_or(&bytes),
            ) else {
                continue;
            };
            let Some(items) = index.get(field).unwrap_or(&index).as_array() else {
                continue;
            };
            for item in items.iter().take(10_000) {
                check(stop)?;
                if let Some((score, id, seconds)) = parse(item, matcher) {
                    matches.push((-score, id, seconds));
                }
            }
        }
        matches.sort_unstable();
        matches.dedup_by(|a, b| a.1 == b.1);
        for (_, id, seconds) in matches.into_iter().take(4) {
            let temp = fs
                .temp_name(&id)
                .filter(|key| key.len() == 32 && key.bytes().all(|v| v.is_ascii_hexdigit()))
                .map(|key| root.join("Temp").join(key));
            for path in temp.into_iter().chain([
                root.join("webdata/lyric").join(&id),
                root.join("Cache/Lyric").join(&id),
            ]) {
                check(stop)?;
                let stamp = fs.stamp(&path);
                stamps.push((path.clone(), stamp));
                let Some((size, _)) = stamp else {
                    continue;
                };
                if size > super::super::lyrics::LIMIT as u64 {
                    continue;
                }
                let Some(bytes) = fs.read_player_cache(&path) else {
                    continue;
                };
                let mut doc = Lyrics::from_bytes(&bytes);
                if !doc.error {
                    if doc.duration.is_none() {
                        doc.duration = seconds.map(|d| d as i64 * 1000);
                    }
                    return Ok(Some(Found {
                        name: "Локальный текст из кэша NetEase".into(),
                        doc,
                    }));
                }
            }
        }
    }
    Ok(None)
}
