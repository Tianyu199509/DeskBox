//! Read a manifest and optional sidecars without extracting files or running scripts.
use super::{Draft, Result};
use serde_json::Value;
use std::{
    fs::File,
    io::{Cursor, Read, Write},
    path::Path,
};
use zip::{ZipArchive, ZipWriter, write::SimpleFileOptions};

pub(super) const MAX: usize = 2 * 1024 * 1024;

fn read_bytes(reader: impl Read, limit: usize) -> Result<Vec<u8>> {
    let mut buf = Vec::new();
    reader
        .take((limit + 1) as u64)
        .read_to_end(&mut buf)
        .map_err(|e| e.to_string())?;
    if buf.len() > limit {
        return Err(format!("Размер превышает {} МБ", limit / 1024 / 1024));
    }
    Ok(buf)
}

fn is_archive(path: &Path) -> Result<bool> {
    match path
        .extension()
        .and_then(|s| s.to_str())
        .unwrap_or_default()
        .to_ascii_lowercase()
        .as_str()
    {
        "json" => Ok(false),
        "dbxwidget" => Ok(true),
        _ => Err("Выберите файл .dbxwidget или .json".into()),
    }
}

pub(super) fn load(path: &Path) -> Result<String> {
    let packed = is_archive(path)?;
    let file = File::open(path).map_err(|e| e.to_string())?;
    if !file.metadata().is_ok_and(|m| m.is_file()) {
        return Err("Нужен обычный файл".into());
    }
    let bytes = read_bytes(file, if packed { MAX * 2 } else { MAX })?;
    let data = if packed { unpack(bytes)? } else { bytes };
    Ok(std::str::from_utf8(&data)
        .map_err(|_| "Нужен JSON в кодировке UTF-8")?
        .trim_start_matches('\u{feff}')
        .to_owned())
}

fn unpack(bytes: Vec<u8>) -> Result<Vec<u8>> {
    let mut zip = ZipArchive::new(Cursor::new(bytes)).map_err(|_| "Не удалось открыть ZIP")?;
    if zip.len() > 128 {
        return Err("В пакете больше 128 файлов".into());
    }
    let mut data = None;
    let mut ru = None;
    let mut en = None;
    let mut logic = None;
    for i in 0..zip.len() {
        let file = zip
            .by_index(i)
            .map_err(|_| "Не удалось открыть файл в пакете")?;
        let name = file
            .name()
            .map_err(|_| "Некорректное имя в ZIP")?
            .replace('\\', "/")
            .to_ascii_lowercase();
        if name.starts_with('/') || name.contains(':') || name.split('/').any(|s| s == "..") {
            return Err("В пакете есть небезопасные пути".into());
        }
        if (name.ends_with(".js") || name.ends_with(".mjs")) && name != "logic.js" {
            return Err("В пакете разрешён только один файл logic.js".into());
        }
        let slot = match name.as_str() {
            "manifest.json" => &mut data,
            "logic.js" => &mut logic,
            "locales/ru-ru.json" => &mut ru,
            "locales/en-us.json" => &mut en,
            _ => continue,
        };
        if slot.is_some() || file.size() > MAX as u64 {
            return Err("Пакет содержит повторяющиеся или слишком большие файлы".into());
        }
        *slot = Some(read_bytes(file, MAX)?);
    }
    let data = data.ok_or("В корне пакета нет manifest.json")?;
    if ru.is_none() && en.is_none() && logic.is_none() {
        return Ok(data);
    }
    let parse = |data: &[u8]| {
        serde_json::from_slice::<Value>(data.strip_prefix(&[0xef, 0xbb, 0xbf]).unwrap_or(data))
            .map_err(|e| e.to_string())
    };
    let mut root = parse(&data)?;
    if let Some(locale) = ru.or(en) {
        let dict = parse(&locale)?;
        let mut remaining = MAX;
        let translations = dict.as_object().ok_or("В пакете нужен словарь переводов")?;
        if translations.len() > 1024 || translations.values().any(|v| !v.is_string()) {
            return Err("Проверьте плоский словарь переводов (до 1024 строк)".into());
        }
        if !root.is_object() {
            return Err("Нужен объект manifest.json".into());
        }
        localize(&mut root, &dict, &mut remaining)?;
        root["i18n"] = dict;
    }
    if let Some(code) = logic {
        if code.len() > 128 * 1024
            || root["script"]["entry"] != "logic.js"
            || root["script"].get("inline").is_some()
        {
            return Err("Проверьте размер logic.js и единственное объявление script.entry".into());
        }
        root["script"]["inline"] = Value::from(
            std::str::from_utf8(&code)
                .map_err(|_| "Нужна кодировка UTF-8 для logic.js")?
                .trim_start_matches('\u{feff}'),
        );
    }
    let out = serde_json::to_vec(&root).map_err(|e| e.to_string())?;
    if out.len() > MAX {
        return Err("После перевода файл больше 2 МБ".into());
    }
    Ok(out)
}

// Only substitute whole translation references. Never substitute into action names.
fn localize(root: &mut Value, dict: &Value, remaining: &mut usize) -> Result<()> {
    match root {
        Value::Array(a) => {
            for v in a {
                localize(v, dict, remaining)?;
            }
        }
        Value::Object(o) => {
            for (k, v) in o {
                if v.is_string()
                    && !matches!(
                        k.as_str(),
                        "name"
                            | "description"
                            | "title"
                            | "label"
                            | "text"
                            | "subtitle"
                            | "placeholder"
                            | "tooltip"
                            | "header"
                            | "hint"
                    )
                {
                    continue;
                }
                localize(v, dict, remaining)?;
            }
        }
        Value::String(s) => {
            if let Some(k) = s.strip_prefix("${$i18n.").and_then(|s| s.strip_suffix('}'))
                && let Some(t) = dict.get(k).and_then(Value::as_str)
            {
                *remaining = remaining
                    .checked_sub(t.len())
                    .ok_or("Слишком большой перевод")?;
                *s = t.to_owned();
            }
        }
        _ => {}
    }
    Ok(())
}

fn sensitive(s: &str) -> bool {
    let lower = s.to_ascii_lowercase().replace('\\', "/");
    [
        "users/",
        "/home/",
        ":/",
        "bearer ",
        "github_pat_",
        "ghp_",
        "sk-",
        "aiza",
        "akia",
        "xoxb-",
        "secret_",
        "password",
        "api_key",
        "apikey",
        "access_token",
        "authorization",
        "private key",
    ]
    .iter()
    .any(|s| lower.contains(s))
        || s.starts_with("\\\\")
}
fn contains_private(v: &Value) -> bool {
    match v {
        Value::Array(a) => a.iter().any(contains_private),
        Value::Object(o) => o.iter().any(|(k, v)| sensitive(k) || contains_private(v)),
        Value::String(s) => sensitive(s),
        _ => false,
    }
}

pub(super) fn save(path: &Path, draft: &Draft) -> Result<()> {
    let packed = is_archive(path)?;
    let data = encode(draft, packed)?;
    let mut file = File::create_new(path).map_err(|e| {
        if e.kind() == std::io::ErrorKind::AlreadyExists {
            "Файл уже существует. Выберите новое имя.".to_owned()
        } else {
            e.to_string()
        }
    })?;
    file.write_all(&data)
        .and_then(|_| file.sync_all())
        .map_err(|e| e.to_string())
}
pub(super) fn encode(draft: &Draft, packed: bool) -> Result<Vec<u8>> {
    // Export the declaration only. Runtime values, user records and settings never go into it.
    if contains_private(draft.source()) {
        return Err(
            "Проверьте JSON и уберите пути, адреса и возможные ключи доступа перед экспортом."
                .into(),
        );
    }
    let mut manifest = draft.source().clone();
    let logic = if packed {
        manifest
            .get_mut("script")
            .and_then(Value::as_object_mut)
            .and_then(|s| s.remove("inline"))
    } else {
        None
    };
    let mut data = serde_json::to_vec_pretty(&manifest).map_err(|e| e.to_string())?;
    if data.len() > MAX {
        return Err("Файл превышает 2 МБ".into());
    }
    if packed {
        let mut zip = ZipWriter::new(Cursor::new(Vec::new()));
        zip.start_file(
            "manifest.json",
            SimpleFileOptions::default().compression_method(zip::CompressionMethod::Deflated),
        )
        .map_err(|e| e.to_string())?;
        zip.write_all(&data).map_err(|e| e.to_string())?;
        if let Some(Value::String(code)) = logic {
            zip.start_file(
                "logic.js",
                SimpleFileOptions::default().compression_method(zip::CompressionMethod::Deflated),
            )
            .map_err(|e| e.to_string())?;
            zip.write_all(code.as_bytes()).map_err(|e| e.to_string())?;
        }
        data = zip.finish().map_err(|e| e.to_string())?.into_inner();
    }
    Ok(data)
}
