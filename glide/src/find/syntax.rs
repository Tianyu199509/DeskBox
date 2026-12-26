//! Based on DeskBox 1.6.5 SearchQuerySyntaxParser and SearchWebAndUrlEvaluator.
//! Extra Russian aliases share the same verbs. No queries are sent automatically.
use crate::{calculator, extras::Kind};
use url::Url;
pub(super) fn split(input: &str) -> (Option<&'static str>, &str) {
    let input = input.trim_start();
    if let Some(text) = input.strip_prefix(['>', '＞']) {
        return (Some("cmd"), text.trim_start());
    }
    let Some((key, text)) = input.split_once([':', '：']) else {
        return (None, input);
    };
    if key.len() > 38 {
        return (None, input);
    }
    let kind = match key.to_lowercase().as_str() {
        "app" | "apps" | "应用" | "приложения" | "приложение" => "app",
        "files" | "file" | "文件" | "файл" | "файлы" => "file",
        "folders" | "folder" | "dir" | "文件夹" | "目录" | "папка" | "папки" => {
            "dir"
        }
        "images" | "image" | "img" | "pic" | "图片" | "фото" | "картинки" | "изображения" => {
            "image"
        }
        "documents" | "document" | "docs" | "doc" | "文档" | "док" | "документы" => {
            "doc"
        }
        "video" | "videos" | "视频" | "видео" => "video",
        "music" | "audio" | "音乐" | "音频" | "музыка" | "аудио" => "audio",
        "archive" | "archives" | "zip" | "压缩包" | "архив" | "архивы" => "archive",
        "todo" | "todos" | "task" | "待办" | "задача" | "задачи" => "task",
        "notes" | "note" | "随记" | "заметка" | "заметки" => "note",
        "clipboard" | "clip" | "cb" | "剪贴板" | "буфер" => "clip",
        "widgets" | "widget" | "小组件" | "виджет" | "виджеты" => "widget",
        "settings" | "setting" | "set" | "设置" | "настройки" | "параметры" => {
            "settings"
        }
        "cmd" | "命令" | "команда" | "команды" => "cmd",
        _ => return (None, input),
    };
    (Some(kind), text.trim_start())
}
pub(super) fn quick(input: &str) -> Option<(Kind, &str)> {
    let input = input.trim_start();
    let (key, body) = input.split_once([' ', '\u{3000}', '\t'])?;
    if key.len() > 36 {
        return None;
    }
    let kind = match key.to_lowercase().as_str() {
        "+" | "＋" if calculator::evaluate(input, None).is_some() => return None,
        "todo" | "todos" | "td" | "task" | "t" | "待办" | "+" | "＋" | "задача" | "дело" => {
            Kind::Tasks
        }
        "note" | "notes" | "jot" | "n" | "随记" | "速记" | "记" | ";" | "；" | "~" | "～"
        | "заметка" | "запись" => Kind::Notes,
        _ => return None,
    };
    Some((kind, body.trim_start()))
}
pub(super) fn category(extension: &str) -> Option<&'static str> {
    match extension {
        "jpg" | "jpeg" | "jfif" | "png" | "gif" | "webp" | "avif" | "bmp" | "svg" | "ico"
        | "tif" | "tiff" | "heic" | "heif" | "psd" | "raw" | "dng" => Some("image"),
        "pdf" | "doc" | "docx" | "xls" | "xlsx" | "xlsm" | "ppt" | "pptx" | "docm" | "rtf"
        | "txt" | "md" | "markdown" | "csv" | "tsv" | "odt" | "ods" | "odp" | "epub" | "fb2"
        | "djvu" | "pages" => Some("doc"),
        "mp4" | "m4v" | "mov" | "mpg" | "mpeg" | "avi" | "mkv" | "webm" | "wmv" | "flv" | "3gp"
        | "rmvb" | "ts" | "m2ts" => Some("video"),
        "mp3" | "wav" | "flac" | "m4a" | "wma" | "ogg" | "aac" | "opus" | "aiff" | "ape"
        | "alac" | "mid" | "midi" => Some("audio"),
        "zip" | "rar" | "7z" | "tar" | "gz" | "bz2" | "xz" | "tgz" | "iso" | "cab" | "lz4"
        | "zst" => Some("archive"),
        _ => None,
    }
}
fn domain(host: &str) -> bool {
    const TLD: &str = "com cn net org io dev ai app me co cc tv xyz top tech site online store cloud info biz edu gov mil int uk jp kr de fr ru au ca br in hk tw sg gg sh so to ly gl fm im do design tools run page link wiki news blog chat pub live pro vip ltd work moe ink fun us eu nl ch se no fi dk it es pl cz nz mx ar za id my vn th ph su by kz ua xn--p1ai";
    host.len() <= 253
        && host
            .rsplit_once('.')
            .is_some_and(|(_, last)| TLD.split_whitespace().any(|s| s == last))
        && host.split('.').all(|p| {
            !p.is_empty()
                && p.len() <= 63
                && !p.starts_with('-')
                && !p.ends_with('-')
                && p.bytes().all(|c| c.is_ascii_alphanumeric() || c == b'-')
        })
}
pub(crate) fn direct(input: &str) -> Option<String> {
    let input = input.trim();
    if input.len() > 2048
        || input.len() < 4
        || input.contains('\\')
        || input.chars().any(|c| c.is_control() || c.is_whitespace())
    {
        return None;
    }
    let lower = input.to_lowercase();
    let explicit = lower.starts_with("https://") || lower.starts_with("http://");
    if !explicit
        && let Some((person, host)) = lower
            .strip_prefix("mailto:")
            .unwrap_or(&lower)
            .split_once('@')
    {
        if domain(host)
            && !person.is_empty()
            && person
                .bytes()
                .all(|b| b.is_ascii_alphanumeric() || b"._+-".contains(&b))
        {
            return Some(format!(
                "mailto:{}",
                input.get(if lower.starts_with("mailto:") { 7 } else { 0 }..)?
            ));
        }
        return None;
    }
    if !explicit && input.contains("://") {
        return None;
    }
    let url = if explicit {
        Url::parse(input).ok()?
    } else {
        Url::parse(&format!("https://{input}")).ok()?
    };
    if url.password().is_some() || !url.username().is_empty() {
        return None;
    }
    let host = url.host_str()?;
    let ip = host
        .trim_matches(['[', ']'])
        .parse::<std::net::IpAddr>()
        .is_ok();
    if !ip && host != "localhost" && !domain(host) && !(explicit && host.contains('.')) {
        return None;
    }
    if !explicit && host == "localhost" && url.port().is_none() {
        return None;
    }
    if !explicit
        && ip
        && input
            .split(['/', ':', '?', '#'])
            .next()
            .is_some_and(|p| p.parse::<u64>().is_ok())
    {
        return None;
    }
    Some(url.into())
}
#[test]
fn parses_all_scopes_and_keeps_windows_paths() {
    for (prefix, scope) in [
        ("app", "app"),
        ("文件", "file"),
        ("folder", "dir"),
        ("Фото", "image"),
        ("DOC", "doc"),
        ("video", "video"),
        ("audio", "audio"),
        ("zip", "archive"),
        ("задачи", "task"),
        ("note", "note"),
        ("cb", "clip"),
        ("widget", "widget"),
        ("设置", "settings"),
        ("cmd", "cmd"),
    ] {
        assert_eq!(split(&format!(" {prefix}：   x")), (Some(scope), "x"));
    }
    assert_eq!(split("> открыть"), (Some("cmd"), "открыть"));
    for s in [r"C:\Files", "D:/a", "https://example.com", "note one"] {
        assert_eq!(split(s), (None, s));
    }
    assert_eq!(
        quick("  n\t Первая\nВторая  "),
        Some((Kind::Notes, "Первая\nВторая  "))
    );
    assert_eq!(quick("＋　Ключи"), Some((Kind::Tasks, "Ключи")));
    assert_eq!(quick("+ 2+3"), None);
    assert_eq!(quick("note:текст"), None);
    assert_eq!(quick("n "), Some((Kind::Notes, "")));
}
#[test]
fn web_or_file() {
    for s in [
        r"D:\video.mp4",
        "clean.exe",
        "setup.zip",
        "file:///C:/bad",
        "https://a:pass@example.org",
        "g+g",
        "12:30",
    ] {
        assert!(direct(s).is_none(), "{s}");
    }
    assert_eq!(
        direct("example.org/x").as_deref(),
        Some("https://example.org/x")
    );
    assert_eq!(
        direct("a+b@example.org").as_deref(),
        Some("mailto:a+b@example.org")
    );
    assert!(direct("пример.рф").is_some());
}
