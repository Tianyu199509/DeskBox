//! Search category and result policies, adapted from DeskBox 1.6.5.
//! © 2026 Tianyu Zhu, GPL-3.0-only.
use std::cmp::Ordering;

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub struct Category {
    pub id: &'static str,
    pub label: &'static str,
    pub enabled: bool,
    pub shown: bool,
}
impl Category {
    pub fn search(&mut self, enabled: bool) {
        self.enabled = enabled;
        self.shown &= enabled;
    }
    pub fn tab(&mut self, shown: bool) {
        self.shown = shown;
        self.enabled |= shown;
    }
}

#[derive(Clone, Debug, Eq, PartialEq)]
pub struct Categories(pub Vec<Category>);
impl Default for Categories {
    fn default() -> Self {
        Self(
            [
                ("file", "Файлы"),
                ("image", "Изображения"),
                ("app", "Приложения"),
                ("settings", "Настройки"),
                ("doc", "Документы"),
                ("dir", "Папки"),
                ("task", "Задачи"),
                ("note", "Заметки"),
                ("clip", "Буфер обмена"),
                ("widget", "Виджеты"),
                ("cmd", "Команды"),
                ("video", "Видео"),
                ("audio", "Музыка"),
                ("archive", "Архивы"),
            ]
            .into_iter()
            .map(|(id, label)| Category {
                id,
                label,
                enabled: true,
                shown: matches!(id, "file" | "image"),
            })
            .collect(),
        )
    }
}
fn canonical(id: &str) -> &str {
    match id {
        "files" => "file",
        "images" | "img" => "image",
        "apps" => "app",
        "setting" | "set" => "settings",
        "document" | "documents" | "docs" => "doc",
        "folder" | "folders" => "dir",
        "todo" | "todos" => "task",
        "notes" | "quickcapture" => "note",
        "clipboard" => "clip",
        "widgets" | "customwidget" => "widget",
        "command" | "commands" | "action" | "actions" => "cmd",
        "videos" => "video",
        "music" => "audio",
        "archives" | "zip" => "archive",
        other => other,
    }
}
impl Categories {
    pub fn parse(raw: &str) -> Self {
        let mut rest = Self::default().0;
        let mut ordered = Vec::with_capacity(rest.len());
        for token in raw.split(',').map(str::trim).filter(|s| s.len() <= 64) {
            let token = token.to_ascii_lowercase();
            let (id, mode) = if let Some(pair) = token.split_once(':') {
                pair
            } else if let Some(id) = token.strip_prefix(['-', '!']) {
                (id, "off")
            } else if let Some(id) = token.strip_prefix('+') {
                (id, "tab")
            } else if let Some(id) = token.strip_prefix('~') {
                (id, "search")
            } else {
                (token.as_str(), "")
            };
            let id = canonical(id.trim());
            if let Some(i) = rest.iter().position(|c| c.id == id) {
                let mut c = rest.remove(i);
                match mode.trim() {
                    "off" => c.search(false),
                    "tab" => c.tab(true),
                    "search" => c.tab(false),
                    _ => {}
                }
                ordered.push(c);
                if rest.is_empty() {
                    break;
                }
            }
        }
        ordered.extend(rest);
        Self(ordered)
    }
    pub fn encode(&self) -> String {
        let mut result = String::new();
        for c in &self.0 {
            if !result.is_empty() {
                result.push(',');
            }
            result.push_str(c.id);
            result.push_str(if c.shown {
                ":tab"
            } else if c.enabled {
                ":search"
            } else {
                ":off"
            });
        }
        result
    }
    pub fn visible(&self, id: &str) -> &'static str {
        self.0
            .iter()
            .find(|c| c.id == canonical(id) && c.shown && c.enabled)
            .map_or("all", |c| c.id)
    }
    pub fn enabled(&self, id: &str) -> bool {
        self.0.iter().any(|c| c.id == id && c.enabled)
    }
    pub fn files(&self, scope: Option<&str>) -> bool {
        self.0.iter().any(|c| {
            c.enabled
                && matches!(
                    c.id,
                    "file" | "dir" | "doc" | "audio" | "image" | "video" | "archive" | "app"
                )
                && match scope {
                    None | Some("files") => true,
                    Some("file") => c.id != "dir",
                    Some("app") => false,
                    Some(id) => c.id == id,
                }
        })
    }
}

#[derive(Debug, Default, Clone, Copy, PartialEq, Eq)]
pub enum Column {
    #[default]
    Relevance,
    Name,
    Type,
    Date,
    Size,
}
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct OrderBy {
    pub column: Column,
    pub ascending: bool,
}
impl Default for OrderBy {
    fn default() -> Self {
        Self {
            column: Column::Relevance,
            ascending: true,
        }
    }
}
impl OrderBy {
    pub fn toggle(&mut self, column: Column) {
        let first = matches!(column, Column::Name | Column::Type);
        if column == Column::Relevance || (column == self.column && self.ascending != first) {
            *self = Self::default();
        } else if column == self.column {
            self.ascending = !self.ascending;
        } else {
            *self = Self {
                column,
                ascending: first,
            };
        }
    }
    // A missing value is always behind known ones, even for descending sorts.
    pub fn compare<T: Ord>(&self, a: Option<T>, b: Option<T>) -> Ordering {
        match (a, b) {
            (Some(a), Some(b)) if self.ascending => a.cmp(&b),
            (Some(a), Some(b)) => b.cmp(&a),
            (Some(_), None) => Ordering::Less,
            (None, Some(_)) => Ordering::Greater,
            (None, None) => Ordering::Equal,
        }
    }
}

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum Engine {
    Default,
    Google,
    Yandex,
    Bing,
    DuckDuckGo,
    Baidu,
    GitHub,
    Bilibili,
}
pub fn web(input: &str) -> Option<(Engine, &str)> {
    let input = input.trim();
    if let Some(term) = input.strip_prefix(['?', '？']) {
        return Some((Engine::Default, term.trim_start()));
    }
    let (key, term) = input.split_once([':', '：'])?;
    if key.len() > 32 || (key.len() == 1 && term.starts_with(['/', '\\'])) {
        return None;
    }
    let engine = match key.trim().to_lowercase().as_str() {
        "web" | "веб" => Engine::Default,
        "g" | "google" => Engine::Google,
        "я" | "яндекс" | "ya" | "yandex" => Engine::Yandex,
        "bing" => Engine::Bing,
        "ddg" | "duckduckgo" => Engine::DuckDuckGo,
        "bd" | "baidu" => Engine::Baidu,
        "gh" | "github" => Engine::GitHub,
        "bili" | "bilibili" => Engine::Bilibili,
        _ => return None,
    };
    Some((engine, term.trim()))
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn default_categories_and_partial_layout_upgrade() {
        let c = Categories::default();
        assert_eq!(c.0.len(), 14);
        assert!(c.0.iter().all(|item| item.enabled));
        assert_eq!(
            c.0.iter()
                .filter(|item| item.shown)
                .map(|item| item.id)
                .collect::<Vec<_>>(),
            ["file", "image"]
        );
        let c = Categories::parse(
            " SET:tab, +todo, -img, image:tab, bogus, ~clip, docs:tab, music:tab",
        );
        assert_eq!(c.0.len(), 14);
        assert_eq!(
            c.0[..6].iter().map(|e| e.id).collect::<Vec<_>>(),
            ["settings", "task", "image", "clip", "doc", "audio"]
        );
        assert_eq!(c.visible("settings"), "settings");
        assert_eq!(c.visible("clip"), "all");
        assert_eq!(c.visible("old-default"), "all");
        assert!(!c.enabled("image"));
        assert!(c.enabled("clip"));
        assert_eq!(Categories::parse(&c.encode()), c);
    }
    #[test]
    fn toggles_link_visibility_to_search_and_order_survives_reload() {
        let mut c = Categories::default();
        c.0[1].search(false);
        assert_eq!(c.visible("image"), "all");
        c.0[1].search(true);
        assert_eq!(c.visible("image"), "all");
        c.0[1].search(false);
        c.0[1].tab(true);
        assert!(c.enabled("image"));
        assert_eq!(c.visible("image"), "image");
        c.0[1].tab(false);
        assert!(c.enabled("image"));
        c.0.swap(0, 1);
        assert_eq!(Categories::parse(&c.encode()).0[0].id, "image");
    }
    #[test]
    fn disabled_file_sources_stop_index_queries_until_one_type_is_enabled() {
        let mut c = Categories::default();
        for entry in &mut c.0 {
            if matches!(
                entry.id,
                "file" | "dir" | "doc" | "audio" | "image" | "video" | "archive" | "app"
            ) {
                entry.search(false);
            }
        }
        assert!(!c.files(None));
        assert!(!c.files(Some("image")));
        c.0[1].tab(true);
        assert!(c.files(None));
        assert!(c.files(Some("image")));
        assert!(c.files(Some("files")));
        assert!(!c.files(Some("dir")));
        assert!(!c.files(Some("note")));
    }
    #[test]
    fn sorting_cycles_and_unknowns_stay_last_in_both_directions() {
        use Column::*;
        for (col, ascending) in [(Name, true), (Type, true), (Size, false), (Date, false)] {
            let mut s = OrderBy::default();
            for expected in [ascending, !ascending] {
                s.toggle(col);
                assert_eq!((s.column, s.ascending), (col, expected));
                let mut values = [None, Some(12), Some(4), None, Some(0)];
                values.sort_by(|a, b| s.compare(*a, *b));
                assert_eq!(
                    values,
                    if expected {
                        [Some(0), Some(4), Some(12), None, None]
                    } else {
                        [Some(12), Some(4), Some(0), None, None]
                    }
                );
            }
            s.toggle(col);
            assert_eq!(s, OrderBy::default());
        }
        let mut s = OrderBy::default();
        s.toggle(Date);
        s.toggle(Name);
        assert!(s.ascending);
    }
    #[test]
    fn explicit_web_preserves_literal_query_and_respects_drive_letters() {
        for (prefix, engine) in [
            ("?", Engine::Default),
            ("？", Engine::Default),
            ("web:", Engine::Default),
            ("веб:", Engine::Default),
            ("G:", Engine::Google),
            ("bing:", Engine::Bing),
            ("bd:", Engine::Baidu),
            ("gh：", Engine::GitHub),
            ("bili:", Engine::Bilibili),
            ("ddg:", Engine::DuckDuckGo),
            ("я:", Engine::Yandex),
        ] {
            let input = format!("  {prefix}  + Пример/1 & 2 тип:файл  ");
            assert_eq!(web(&input), Some((engine, "+ Пример/1 & 2 тип:файл")));
        }
        assert_eq!(web("? "), Some((Engine::Default, "")));
        for input in [
            r"G:\Games\Demo",
            "g:/tmp",
            "https://example.org",
            "буфер: текст",
            "; gh: заметка",
            "расписание?",
        ] {
            assert!(web(input).is_none(), "{input}");
        }
    }
}
