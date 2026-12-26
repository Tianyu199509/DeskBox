//! Local synchronized text files. Adapted from LrcParser and LrcDocument,
//! DeskBox 1.6.5 © 2026 Tianyu Zhu. GPL-3.0-only.
#[path = "formats.rs"]
mod formats;

pub(super) const LIMIT: usize = 2 * 1024 * 1024;
const DAY: i64 = 86_400_000;

#[derive(Clone, Default)]
pub(super) struct Lyrics {
    pub(super) rows: Vec<(i64, String)>,
    pub(super) adjust: i64,
    pub(super) duration: Option<i64>,
    pub(super) error: bool,
    pub(super) instrumental: bool,
    pub(super) hidden: bool,
    pub(super) expanded: bool,
}

pub(super) fn decode_text(bytes: &[u8]) -> Option<String> {
    formats::decode(bytes)
}
fn number(text: &str) -> Option<i64> {
    let n = text.trim().parse::<i64>().ok()?;
    (0..=DAY).contains(&n).then_some(n)
}

fn stamp(tag: &str) -> Option<i64> {
    let Some((head, rest)) = tag.split_once(':') else {
        let mut fields = tag.split(',');
        let start = number(fields.next()?)?;
        number(fields.next()?)?;
        return Some(start);
    };
    let mut minutes = number(head)?;
    let mut seconds = rest;
    if let Some((mid, last)) = rest.split_once(':')
        && last.contains(['.', ','])
    {
        let part = number(mid)?;
        if part >= 60 {
            return None;
        }
        minutes = minutes * 60 + part;
        seconds = last;
    }
    let (secs, ms) = if let Some((s, f)) = seconds.split_once(['.', ',', ':']) {
        if f.is_empty() || !f.bytes().all(|c| c.is_ascii_digit()) {
            return None;
        }
        let len = f.len().min(3);
        (number(s)?, number(&f[..len])? * 10_i64.pow(3 - len as u32))
    } else {
        (number(seconds)?, 0)
    };
    let result = minutes * 60_000 + secs * 1000 + ms;
    (secs < 60 && result <= DAY).then_some(result)
}

// Only remove actual timing tokens. Keep parenthetical prose and symbols.
fn clean(mut text: &str) -> String {
    let mut out = String::new();
    let mut count = 0;
    while let Some(c) = text.chars().next() {
        text = &text[c.len_utf8()..];
        if matches!(c, '<' | '(' | '[') {
            let end = match c {
                '<' => '>',
                '(' => ')',
                _ => ']',
            };
            if let Some(i) = text
                .as_bytes()
                .iter()
                .take(37)
                .position(|&b| b == end as u8)
                && (c != '(' || text[..i].contains(','))
                && stamp(&text[..i]).is_some()
            {
                text = &text[i + 1..];
                continue;
            }
        }
        out.push(c);
        count += 1;
        if count == 500 {
            break;
        }
    }
    out.trim().to_owned()
}

impl Lyrics {
    fn invalid() -> Self {
        Self {
            error: true,
            ..Self::default()
        }
    }
    pub(super) fn parse(text: &str) -> Self {
        if text.len() > LIMIT {
            return Self::invalid();
        }
        let text = text.trim_start_matches('\u{feff}').trim();
        if text.starts_with('<') {
            return formats::xml(text);
        }
        if text.starts_with('{') {
            return formats::json(text);
        }
        if text.contains("-->")
            && let Some(doc) = formats::subtitles(text)
        {
            return doc;
        }
        Self::plain(text)
    }
    fn plain(text: &str) -> Self {
        if formats::instrumental(text) {
            return Self {
                instrumental: true,
                ..Self::default()
            };
        }
        let mut language = None;
        let mut doc = Self::default();
        let mut raw = Vec::new();
        let mut offset = 0;
        for mut tail in text.trim_start_matches('\u{feff}').lines().map(str::trim) {
            if raw.len() >= 8000 {
                return Self::invalid();
            }
            if tail.starts_with('{') {
                if let Some((at, label)) = formats::json_line(tail) {
                    raw.push((at, false, label));
                }
                continue;
            }
            let mut times = Vec::new();
            let mut translation = false;
            while let Some((tag, rest)) = tail.strip_prefix('[').and_then(|v| v.split_once(']')) {
                let tag = tag.trim();
                if let Some(at) = stamp(tag) {
                    if times.len() == 32 {
                        return Self::invalid();
                    }
                    times.push(at);
                } else if let Some((key, value)) = tag.split_once(':') {
                    if key.eq_ignore_ascii_case("language") {
                        language = Some(value.trim());
                    } else if key.eq_ignore_ascii_case("offset") {
                        offset = value.trim().parse::<i32>().unwrap_or(0) as i64;
                    } else if key.eq_ignore_ascii_case("length") {
                        doc.duration = stamp(value.trim()).filter(|&n| n > 0);
                    } else if !times.is_empty() {
                        break;
                    }
                } else {
                    match tag.to_ascii_lowercase().as_str() {
                        "tt" | "tr" | "ts" | "trans" | "zh" | "chs" | "cht" | "cn" => {
                            translation = true
                        }
                        "romaji" | "roma" | "pron" | "kana" | "pinyin" | "jyutping" => {
                            times.clear();
                            break;
                        }
                        _ => break,
                    }
                }
                tail = rest.trim_start();
            }
            if times.is_empty() {
                continue;
            }
            let label = clean(tail);
            if label.trim_matches('/').is_empty() {
                continue;
            }
            for t in times {
                raw.push((t, translation, label.clone()));
            }
        }
        if raw.is_empty() || raw.len() > 8000 {
            return Self::invalid();
        }
        raw.sort_by_key(|r| (r.0, r.1));
        for (t, _, label) in raw {
            let time = t + offset;
            if let Some((last, primary)) = doc.rows.last_mut() {
                if time == *last && primary.is_empty() {
                    *primary = label;
                    continue;
                }
                if time - *last <= 20 && !primary.is_empty() && !label.is_empty() {
                    if !primary.contains('\n') && !primary.eq_ignore_ascii_case(&label) {
                        primary.push('\n');
                        primary.push_str(&label);
                    }
                    continue;
                }
            }
            doc.rows.push((time, label));
        }
        if doc.rows.len() <= 2 && doc.rows.iter().all(|(_, line)| formats::instrumental(line)) {
            doc.rows.clear();
            doc.instrumental = true;
        } else if let Some(block) = language {
            formats::language(&mut doc, block);
        }
        doc
    }
    pub(super) fn from_bytes(bytes: &[u8]) -> Self {
        if bytes.len() > LIMIT {
            return Self::invalid();
        }
        decode_text(bytes).map_or_else(Self::invalid, |s| Self::parse(&s))
    }
    fn append_translation(line: &mut String, extra: &str) {
        let extra = extra.trim();
        if !line.is_empty()
            && !line.contains('\n')
            && !extra.trim_matches('/').is_empty()
            && !line.eq_ignore_ascii_case(extra)
        {
            line.push('\n');
            line.extend(extra.chars().take(500));
        }
    }
    // Times already include each file's own offset. Keep track adjustment separate.
    pub(super) fn merge(&mut self, other: &Self) {
        let mut cursor = 0;
        for i in 0..self.rows.len() {
            let (time, label) = &self.rows[i];
            if label.is_empty() || label.contains('\n') {
                continue;
            }
            let next = self.rows.get(i + 1).map(|row| row.0);
            while cursor < other.rows.len() && other.rows[cursor].0 < time - 450 {
                cursor += 1;
            }
            let closest = other
                .rows
                .iter()
                .enumerate()
                .skip(cursor)
                .take_while(|(_, r)| r.0 <= time + 450)
                .filter(|(_, r)| {
                    !r.1.is_empty()
                        && !r.1.eq_ignore_ascii_case(label)
                        && next.is_none_or(|n| r.0.abs_diff(*time) <= r.0.abs_diff(n))
                })
                .min_by_key(|(_, r)| r.0.abs_diff(*time));
            if let Some((idx, (_, extra))) = closest {
                Self::append_translation(&mut self.rows[i].1, extra);
                cursor = idx + 1;
            }
        }
    }

    pub(super) fn start(&self, i: usize) -> i64 {
        self.rows[i].0.saturating_add(self.adjust)
    }
    pub(super) fn index(&self, ms: i64) -> Option<usize> {
        self.rows
            .partition_point(|(at, _)| *at <= ms.saturating_sub(self.adjust))
            .checked_sub(1)
    }
    pub(super) fn current(&self, ms: i64) -> Option<&str> {
        let row = self.rows.get(self.index(ms)?)?;
        (!row.1.is_empty()).then_some(row.1.as_str())
    }
}
#[cfg(test)]
#[path = "lyrics_tests.rs"]
mod tests;
