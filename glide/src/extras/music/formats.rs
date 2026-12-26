//! Plain, user-supplied timed text. See LocalLyricsFormatDecoder and LrcParser,
//! DeskBox 1.6.5, © 2026 Tianyu Zhu, GPL-3.0-only. No network or player APIs.
use super::{DAY, Lyrics, clean, stamp};
use base64::Engine;
use serde_json::Value;

pub(super) fn decode(bytes: &[u8]) -> Option<String> {
    if bytes.starts_with(b"krc1") {
        return None;
    }
    let text = if bytes.starts_with(&[255, 254]) || bytes.starts_with(&[254, 255]) {
        if !bytes.len().is_multiple_of(2) {
            return None;
        }
        let units = bytes[2..].as_chunks::<2>().0.iter().copied().map(|pair| {
            if bytes[0] == 255 {
                u16::from_le_bytes(pair)
            } else {
                u16::from_be_bytes(pair)
            }
        });
        char::decode_utf16(units)
            .collect::<Result<String, _>>()
            .ok()?
    } else if let Ok(text) = std::str::from_utf8(bytes) {
        text.trim_start_matches('\u{feff}').to_owned()
    } else {
        if bytes.starts_with(&[239, 187, 191]) || cfg!(test) {
            return None;
        }
        gb18030(bytes)?
    };
    (!text.chars().any(|c| c < ' ' && !c.is_whitespace())).then_some(text)
}

fn gb18030(bytes: &[u8]) -> Option<String> {
    use windows_sys::Win32::Globalization::{MB_ERR_INVALID_CHARS, MultiByteToWideChar};
    let length = i32::try_from(bytes.len()).ok()?;
    let mut output = vec![0u16; bytes.len()];
    // SAFETY: input and output have exactly length readable bytes / writable u16 units.
    let n = unsafe {
        MultiByteToWideChar(
            54936,
            MB_ERR_INVALID_CHARS,
            bytes.as_ptr(),
            length,
            output.as_mut_ptr(),
            length,
        )
    };
    if n <= 0 {
        return None;
    }
    String::from_utf16(&output[..n as usize]).ok()
}

pub(super) fn instrumental(line: &str) -> bool {
    let s = line.trim().trim_matches(['[', ']', '(', ')', '（', '）']);
    s.eq_ignore_ascii_case("instrumental")
        || matches!(
            s,
            "Без слов"
                | "Инструментальная композиция"
                | "纯音乐"
                | "純音樂"
                | "纯音乐，请欣赏"
                | "純音樂，請欣賞"
        )
}

fn with_translation(primary: &str, translation: Option<&str>) -> Lyrics {
    let mut doc = Lyrics::plain(primary);
    if !doc.error
        && let Some(extra) = translation
    {
        doc.merge(&Lyrics::plain(extra));
    }
    doc
}

fn nested<'a>(data: &'a Value, key: &str) -> Option<&'a str> {
    let entry = data.get(key)?;
    entry
        .get("lyric")
        .unwrap_or(entry)
        .as_str()
        .filter(|s| !s.trim().is_empty())
}
pub(super) fn json(text: &str) -> Lyrics {
    if let Ok(data) = serde_json::from_str::<Value>(text) {
        if let Some(words) = nested(&data, "yrc") {
            let doc = with_translation(
                words,
                nested(&data, "ytlrc").or_else(|| nested(&data, "tlyric")),
            );
            if !doc.error {
                return doc;
            }
        }
        if let Some(words) = nested(&data, "lrc")
            .or_else(|| nested(&data, "lyric"))
            .or_else(|| nested(&data, "syncedLyrics"))
        {
            return with_translation(
                words,
                nested(&data, "tlyric").or_else(|| nested(&data, "ytlrc")),
            );
        }
        if ["noLyric", "nolyric", "pureMusic", "instrumental"]
            .iter()
            .any(|key| data.get(*key).and_then(Value::as_bool) == Some(true))
        {
            return Lyrics {
                instrumental: true,
                ..Default::default()
            };
        }
    }
    // YRC metadata may be a sequence of separate JSON records and timed lines.
    Lyrics::plain(text)
}

pub(super) fn json_line(line: &str) -> Option<(i64, String)> {
    let obj = serde_json::from_str::<Value>(line).ok()?;
    let t = obj.get("t")?.as_i64()?;
    if !(0..=DAY).contains(&t) {
        return None;
    }
    let label: String = obj
        .get("c")?
        .as_array()?
        .iter()
        .filter_map(|v| v.get("tx")?.as_str())
        .flat_map(str::chars)
        .take(500)
        .collect();
    (!label.trim().is_empty()).then(|| (t, label.trim().to_owned()))
}

pub(super) fn language(doc: &mut Lyrics, block: &str) {
    let Ok(bytes) = base64::engine::general_purpose::STANDARD.decode(block) else {
        return;
    };
    let Ok(data) = serde_json::from_slice::<Value>(&bytes) else {
        return;
    };
    let Some(entries) = data.get("content").and_then(Value::as_array) else {
        return;
    };
    let Some(translated) = entries
        .iter()
        .find(|v| v.get("type").and_then(Value::as_i64) == Some(1))
        .and_then(|v| v.get("lyricContent"))
        .and_then(Value::as_array)
    else {
        return;
    };
    for ((_, line), extra) in doc.rows.iter_mut().zip(translated) {
        if let Some(parts) = extra.as_array() {
            let label: String = parts
                .iter()
                .filter_map(Value::as_str)
                .flat_map(str::chars)
                .take(500)
                .collect();
            Lyrics::append_translation(line, &label);
        }
    }
}

// An older cue must never clear a newer one. Missing end times stop at
// the following cue. Explicit end times also preserve silent gaps.
type Cue = (i64, Option<i64>, String);
fn timed(mut cues: Vec<Cue>) -> Lyrics {
    cues.sort_by_key(|c| c.0);
    let mut cues = cues.into_iter().peekable();
    let mut doc = Lyrics::default();
    while let Some((at, end, mut text)) = cues.next() {
        while let Some((_, _, extra)) = cues.next_if(|c| c.0 == at) {
            Lyrics::append_translation(&mut text, &extra);
        }
        doc.rows.push((at, text));
        if let Some(end) = end
            && end > at
            && end <= DAY
            && cues.peek().is_none_or(|c| end < c.0)
        {
            doc.rows.push((end, String::new()));
        }
        if doc.rows.len() > 8000 {
            return Lyrics::invalid();
        }
    }
    doc.error = doc.rows.is_empty();
    doc
}

pub(super) fn subtitles(text: &str) -> Option<Lyrics> {
    let mut cues = Vec::new();
    let mut lines = text.lines().map(str::trim);
    while let Some(line) = lines.next() {
        let Some((a, b)) = line.split_once("-->") else {
            continue;
        };
        let (Some(start), Some(end)) = (
            cue_stamp(a),
            b.split_whitespace().next().and_then(cue_stamp),
        ) else {
            continue;
        };
        if end <= start {
            continue;
        }
        let mut label = String::new();
        for line in lines.by_ref().take_while(|line| !line.is_empty()) {
            if label.len() >= 2000 {
                continue;
            }
            let part = subtitle(line);
            if part.is_empty() {
                continue;
            }
            if !label.is_empty() {
                label.push('\n');
            }
            label.push_str(&part);
        }
        if !label.is_empty() {
            cues.push((start, Some(end), label));
        }
        if cues.len() > 8000 {
            return Some(Lyrics::invalid());
        }
    }
    (!cues.is_empty()).then(|| timed(cues))
}

fn subtitle(input: &str) -> String {
    let mut rest = input;
    let mut plain = String::new();
    while let Some((prefix, tail)) = rest.split_once('<') {
        plain.push_str(prefix);
        let Some((_, after)) = tail.split_once('>') else {
            plain.push('<');
            rest = tail;
            break;
        };
        rest = after;
    }
    plain.push_str(rest);
    let mut rest = plain.as_str();
    let mut visible = String::new();
    while let Some((prefix, tail)) = rest.split_once("{\\") {
        visible.push_str(prefix);
        let Some((_, after)) = tail.split_once('}') else {
            visible.push_str("{\\");
            rest = tail;
            break;
        };
        rest = after;
    }
    visible.push_str(rest);
    clean(
        &visible
            .replace("&lt;", "<")
            .replace("&gt;", ">")
            .replace("&nbsp;", " ")
            .replace("&quot;", "\"")
            .replace("&#39;", "'")
            .replace("&amp;", "&"),
    )
}

pub(super) fn cue_stamp(t: &str) -> Option<i64> {
    let t = t.trim();
    if t.contains(':') {
        if t.matches(':').count() == 2 && !t.contains(['.', ',']) {
            return stamp(&format!("{t}.0"));
        }
        return stamp(t);
    }
    let (value, scale) = if let Some(v) = t.strip_suffix("ms") {
        (v, 1.)
    } else {
        (t.trim_end_matches('s'), 1000.)
    };
    let ms = (value.parse::<f64>().ok()? * scale).round();
    (0.0..=DAY as f64).contains(&ms).then_some(ms as i64)
}

fn ttml(doc: &roxmltree::Document<'_>) -> Lyrics {
    let mut rows = Vec::new();
    for p in doc.descendants().filter(|n| n.has_tag_name("p")) {
        let Some(begin) = p.attribute("begin").and_then(cue_stamp) else {
            continue;
        };
        let end = p
            .attribute("end")
            .and_then(cue_stamp)
            .or_else(|| p.attribute("dur").and_then(cue_stamp).map(|d| d + begin));
        let mut primary = String::new();
        let mut trans = String::new();
        for text in p.descendants().filter(|node| node.is_text()) {
            let role = text
                .ancestors()
                .take_while(|node| *node != p)
                .flat_map(|n| n.attributes())
                .find(|a| a.name() == "role")
                .map(|a| a.value());
            let dest = match role {
                Some("x-roman" | "x-romanization" | "x-transliteration") => continue,
                Some("x-translation") => &mut trans,
                _ => &mut primary,
            };
            if dest.len() < 2000 {
                dest.push_str(text.text().unwrap_or(""));
            }
        }
        let compact = |s: &str| clean(&s.split_whitespace().collect::<Vec<_>>().join(" "));
        let mut label = compact(&primary);
        if label.is_empty() {
            continue;
        }
        Lyrics::append_translation(&mut label, &compact(&trans));
        rows.push((begin, end, label));
        if rows.len() > 8000 {
            return Lyrics::invalid();
        }
    }
    timed(rows)
}

pub(super) fn xml(text: &str) -> Lyrics {
    let options = roxmltree::ParsingOptions {
        allow_dtd: false,
        nodes_limit: 50_000,
        ..Default::default()
    };
    let Ok(doc) = roxmltree::Document::parse_with_options(text, options) else {
        return Lyrics::invalid();
    };
    if doc.root_element().has_tag_name("tt") {
        return ttml(&doc);
    }
    if doc.root_element().has_tag_name("QrcInfos") {
        let mut sources = doc
            .descendants()
            .filter_map(|e| e.attribute("LyricContent"));
        if let Some(primary) = sources.next() {
            return with_translation(primary, sources.next());
        }
    }
    Lyrics::invalid()
}
