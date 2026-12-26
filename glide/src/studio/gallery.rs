//! Localized, self-contained Glide Rust editions of the 1.6.5 widget templates.
//! Original templates © 2026 Tianyu Zhu (朱天雨), GPL-3.0-only.
//! Modified 2026-12-26. See assets/widgets/NOTICE.md.
// SPDX-License-Identifier: GPL-3.0-only

// A package has a separate logic.js. Studio's static list needs the JSON that
// package::load would return. Insert the escaped source at compile time so the
// package and the gallery share one copy of each editable script.
const INLINE: &[u8] = b"\"inline\":\"";
const END: &[u8] = b"\",";

const fn bundled_len(doc: &[u8], code: &[u8]) -> usize {
    let mut size = doc.len() + INLINE.len() + code.len() + END.len();
    let mut i = 0;
    while i < code.len() {
        if matches!(code[i], b'"' | b'\\' | b'\r' | b'\n' | b'\t') {
            size += 1;
        }
        i += 1;
    }
    size
}

const fn bundle<const N: usize>(doc: &[u8], code: &[u8]) -> [u8; N] {
    // Scripted resources start with { "script": { ... }. Ignore whitespace
    // (including CRLF checkouts) and reject a different header at build time.
    let prefix = b"{\"script\":{";
    let (mut at, mut matched) = (0, 0);
    while matched < prefix.len() {
        let byte = doc[at];
        if !byte.is_ascii_whitespace() {
            assert!(
                byte == prefix[matched],
                "expected script as the first field"
            );
            matched += 1;
        }
        at += 1;
    }
    let mut result = [0; N];
    let (start, rest) = result.split_at_mut(at);
    start.copy_from_slice(doc.split_at(at).0);
    let (key, rest) = rest.split_at_mut(INLINE.len());
    key.copy_from_slice(INLINE);
    let (mut i, mut j) = (0, 0);
    while i < code.len() {
        let escape = match code[i] {
            b'"' | b'\\' => code[i],
            b'\n' => b'n',
            b'\r' => b'r',
            b'\t' => b't',
            0..=31 => panic!("control character in logic.js"),
            byte => {
                rest[j] = byte;
                j += 1;
                i += 1;
                continue;
            }
        };
        rest[j] = b'\\';
        rest[j + 1] = escape;
        j += 2;
        i += 1;
    }
    let (end, tail) = rest.split_at_mut(j).1.split_at_mut(END.len());
    end.copy_from_slice(END);
    tail.copy_from_slice(doc.split_at(at).1);
    result
}

macro_rules! scripted {
    ($dir:literal) => {{
        const DOC: &[u8] = include_bytes!(concat!("../../assets/widgets/", $dir, "/manifest.json"));
        const CODE: &[u8] = include_bytes!(concat!("../../assets/widgets/", $dir, "/logic.js"));
        const LEN: usize = bundled_len(DOC, CODE);
        const JSON: &[u8] = &bundle::<LEN>(DOC, CODE);
        const SOURCE: &str = match std::str::from_utf8(JSON) {
            Ok(text) => text,
            Err(_) => panic!("expected UTF-8 widget"),
        };
        SOURCE
    }};
}

pub(super) const ALL: &[(&str, &str, &str)] = &[
    ("Ход работы · Glide", "\u{e9d9}", scripted!("agent-hud")),
    ("Тексты и ИИ · Glide", "\u{e8bd}", scripted!("ai-inbox")),
    (
        "Расходы ИИ · Glide",
        "\u{e9d2}",
        include_str!("../../assets/widgets/ai-pulse/manifest.json"),
    ),
    (
        "Важные даты · Glide",
        "\u{e787}",
        include_str!("../../assets/widgets/countdown/manifest.json"),
    ),
    ("Инструменты · Glide", "\u{e90f}", scripted!("dev-toolbox")),
    ("Тихий час · Glide", "\u{e995}", scripted!("focus-dial")),
    ("Водный баланс · Glide", "\u{e81e}", scripted!("hydration")),
    ("Лента RSS · Glide", "\u{e428}", scripted!("news-rss")),
    ("Ритм работы · Glide", "\u{e916}", scripted!("pomodoro")),
    (
        "Быстрые действия · Glide",
        "\u{e80a}",
        scripted!("snippet-grid"),
    ),
    (
        "Нагрузка ПК · Glide",
        "\u{e9d9}",
        include_str!("../../assets/widgets/sys-pulse/manifest.json"),
    ),
    ("План на день · Glide", "\u{e8fd}", scripted!("todo-agenda")),
    (
        "Прогноз погоды · Glide",
        "\u{e753}",
        scripted!("weather-desk"),
    ),
    (
        "Время в городах · Glide",
        "\u{e909}",
        scripted!("world-clock"),
    ),
];

#[cfg(test)]
mod tests {
    use super::super::{Draft, graph, inputs, package, templates};
    use super::ALL;
    use std::collections::HashSet;

    #[test]
    fn distinct_localized_gallery() {
        assert_eq!(ALL.len(), 14);
        let mut names = HashSet::new();
        let mut ids = HashSet::new();
        for &(name, _, source) in templates::ALL.iter().chain(ALL) {
            let doc = graph::parse(source).unwrap();
            assert!(names.insert(name), "{name}");
            assert!(ids.insert(graph::field(&doc, "id").to_owned()), "{name}");
        }
        for &(name, glyph, source) in ALL {
            let doc = graph::parse(source).unwrap();
            assert!(graph::field(&doc, "id").starts_with("glide.gallery."));
            assert_eq!(glyph.chars().count(), 1);
            assert_eq!(doc["name"], name);
            assert_eq!(doc["i18n"]["widgetName"], name);
            assert_eq!(doc["description"], doc["i18n"]["widgetDescription"]);
            assert_eq!(doc["license"], "GPL-3.0-only");
            assert_ne!(doc["origin"], "official");
            assert!(!source.to_ascii_lowercase().contains("deskbox.fun"));
        }
    }

    #[test]
    fn gallery_is_portable_without_granting_access() {
        let mut scripts = 0;
        for &(name, _, source) in ALL {
            let mut draft = Draft::parse(source).unwrap_or_else(|e| panic!("{name}: {e}"));
            assert!(!draft.run.js.enabled && !draft.run.host_live, "{name}");
            let doc = draft.source();
            assert!(doc.get("permissions").is_none(), "{name}");
            if doc.get("script").is_some() {
                assert_eq!(doc["script"]["entry"], "logic.js");
                assert!(!graph::field(&doc["script"], "inline").is_empty());
                scripts += 1;
            }
            for spec in graph::list(&draft.manifest, "sources") {
                assert!(
                    draft.run.inputs.request_refresh(inputs::id(spec)).is_err(),
                    "{name}"
                );
            }
            for packed in [false, true] {
                package::encode(&draft, packed).unwrap_or_else(|e| panic!("{name}: {e}"));
            }
        }
        assert_eq!(scripts, 11);
    }
}
