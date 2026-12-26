//! Source grants are picked manually. Never follow a path in the recipe or a link.
use super::{
    Result, field, id, kind,
    mapping::{Data, max_items, project, structured},
    target,
};
use crate::files::operations::{local_meta, valid_name};
use chrono::{DateTime, Utc};
use serde_json::{Value, json};
use std::{
    fs::{self, File},
    io::{Read, Seek, SeekFrom},
    os::windows::fs::{MetadataExt, OpenOptionsExt},
    path::{Component, Path, Prefix},
    time::{Duration, SystemTime},
};
use windows::Win32::Storage::FileSystem::{
    FILE_ATTRIBUTE_OFFLINE, FILE_ATTRIBUTE_REPARSE_POINT, FILE_FLAG_OPEN_REPARSE_POINT,
};
const LIMIT: u64 = 512 * 1024;
const BAD: &str = "Выберите доступный локальный файл или папку без ссылок.";
const BIG: &str = "Максимальный размер снимка 512 КБ.";
const TEXT: &str = "Ожидается файл UTF-8 или UTF-16 с меткой порядка байтов.";

fn candidate(path: &Path, is_dir: bool) -> Result<()> {
    if !path.is_absolute() || path.file_name().is_none() {
        return Err(BAD.into());
    }
    for c in path.components() {
        match c {
            Component::Prefix(p) if matches!(p.kind(), Prefix::Disk(_)) => (),
            Component::RootDir => (),
            Component::Normal(name) if name.to_str().is_some_and(valid_name) => (),
            _ => return Err(BAD.into()),
        }
    }
    for p in path.ancestors() {
        let meta = local_meta(p).map_err(|_| BAD)?;
        if meta.is_dir() != (p != path || is_dir) {
            return Err(BAD.into());
        }
    }
    Ok(())
}
fn decode(bytes: &[u8], partial: bool, utf16: Option<bool>) -> Result<String> {
    if let Some(be) = utf16 {
        if !bytes.len().is_multiple_of(2) {
            return Err(TEXT.into());
        }
        let units: Vec<_> = bytes
            .as_chunks::<2>()
            .0
            .iter()
            .map(|b| {
                if be {
                    u16::from_be_bytes([b[0], b[1]])
                } else {
                    u16::from_le_bytes([b[0], b[1]])
                }
            })
            .skip_while(|c| partial && (0xdc00..=0xdfff).contains(c))
            .collect();
        String::from_utf16(&units).map_err(|_| TEXT.into())
    } else {
        let mut b = bytes;
        if partial {
            while b.first().is_some_and(|x| x & 0xc0 == 0x80) {
                b = &b[1..];
            }
        } else {
            b = b.strip_prefix(b"\xef\xbb\xbf").unwrap_or(b);
        }
        std::str::from_utf8(b)
            .map(str::to_owned)
            .map_err(|_| TEXT.into())
    }
}
fn read_text(file: &mut File, tail: usize) -> Result<String> {
    let before = file.metadata().map_err(|_| BAD)?;
    if !before.is_file()
        || before.file_attributes() & (FILE_ATTRIBUTE_REPARSE_POINT.0 | FILE_ATTRIBUTE_OFFLINE.0)
            != 0
    {
        return Err(BAD.into());
    }
    let partial = before.len() > LIMIT;
    if partial && tail == 0 {
        return Err(BIG.into());
    }
    let mut bom = [0u8; 2];
    let utf16 = if before.len() >= 2 {
        file.read_exact(&mut bom).map_err(|_| BAD)?;
        match &bom {
            b"\xff\xfe" => Some(false),
            b"\xfe\xff" => Some(true),
            _ => None,
        }
    } else {
        None
    };
    let start = if partial {
        before.len() - LIMIT
    } else if utf16.is_some() {
        2
    } else {
        0
    };
    file.seek(SeekFrom::Start(start)).map_err(|_| BAD)?;
    let mut buf = Vec::new();
    file.take(LIMIT + 1)
        .read_to_end(&mut buf)
        .map_err(|_| BAD)?;
    let after = file.metadata().map_err(|_| BAD)?;
    if buf.len() as u64 + start != before.len()
        || before.len() != after.len()
        || before.last_write_time() != after.last_write_time()
    {
        return Err("Файл меняется. Повторю чтение.".into());
    }
    let s = decode(&buf, partial, utf16)?;
    if s.contains('\0') {
        return Err(TEXT.into());
    }
    if tail == 0 {
        return Ok(s);
    }
    let text = if partial {
        s.split_once('\n').map(|(_, s)| s).ok_or(BIG)?
    } else {
        &s
    };
    let kept: Vec<_> = text.lines().rev().take(tail).collect();
    Ok(kept.into_iter().rev().collect::<Vec<_>>().join("\n"))
}
pub(super) fn load(spec: &Value, path: &Path) -> Result<Data> {
    let folder = kind(spec) == "localFolder";
    candidate(path, folder)?;
    if folder {
        return scan(spec, path);
    }
    let tail = if kind(spec) == "aiMonitor" {
        10000
    } else if structured(spec) {
        0
    } else {
        spec["tailLines"].as_u64().unwrap_or(0).min(10000) as usize
    };
    for round in 0..4 {
        match File::options()
            .read(true)
            .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT.0)
            .open(path)
        {
            Ok(mut file) if kind(spec) == "aiMonitor" => {
                return super::usage::project(&read_text(&mut file, tail)?);
            }
            Ok(mut file) => return project(spec, &read_text(&mut file, tail)?),
            Err(e) if round < 3 && matches!(e.raw_os_error(), Some(32 | 33)) => {
                std::thread::sleep(Duration::from_millis(50 * (1 << round)));
            }
            _ => return Err(BAD.into()),
        }
    }
    Err(BAD.into())
}
fn media(ext: &str) -> &'static str {
    match ext {
        "png" | "jpg" | "jpeg" | "gif" | "bmp" | "webp" | "ico" | "heic" | "avif" | "tiff"
        | "svg" => "image",
        "wav" | "ogg" | "flac" | "m4a" | "aac" | "mp3" | "opus" | "wma" => "audio",
        "mp4" | "avi" | "webm" | "mov" | "m4v" | "wmv" | "mkv" => "video",
        _ => "file",
    }
}

fn scan(spec: &Value, root: &Path) -> Result<Data> {
    let mut queue = vec![(root.to_owned(), 0u8)];
    let filters = super::list(spec, "extensions")
        .iter()
        .filter_map(Value::as_str)
        .map(|s| s.trim().trim_start_matches(['*', '.']).to_lowercase())
        .collect::<Vec<_>>();
    let mut files = Vec::new();
    let mut visited = 0;
    while let Some((dir, depth)) = queue.pop() {
        if !local_meta(&dir).is_ok_and(|m| m.is_dir()) {
            continue;
        }
        let items = match fs::read_dir(&dir) {
            Ok(it) => it,
            Err(_) if depth != 0 => continue,
            Err(_) => return Err(BAD.into()),
        };
        for entry in items.flatten() {
            visited += 1;
            if visited > 10_000 {
                return Err("Больше 10 000 записей. Выберите папку поменьше.".into());
            }
            let path = entry.path();
            let Ok(meta) = local_meta(&path) else {
                continue;
            };
            if meta.is_dir() {
                if depth < 16 && spec["recursive"] == true {
                    queue.push((path, depth + 1));
                }
                continue;
            }
            let ext = path
                .extension()
                .and_then(|s| s.to_str())
                .unwrap_or("")
                .to_lowercase();
            if !filters.is_empty()
                && !filters
                    .iter()
                    .any(|e| e.is_empty() || e == "*" || e == &ext)
            {
                continue;
            }
            files.push((
                entry.file_name().to_string_lossy().to_lowercase(),
                meta.len(),
                meta.modified().unwrap_or(SystemTime::UNIX_EPOCH),
                path,
                ext,
            ));
        }
    }
    let sort = field(spec, "sort").to_ascii_lowercase();
    files.sort_by(|a, b| {
        match sort.as_str() {
            "modifieddesc" | "datedesc" | "timedesc" | "mtimedesc" | "newest" | "recent" => {
                b.2.cmp(&a.2)
            }
            "modifiedasc" | "dateasc" | "timeasc" | "mtimeasc" | "oldest" => a.2.cmp(&b.2),
            "sizedesc" | "largest" => b.1.cmp(&a.1),
            "sizeasc" | "smallest" => a.1.cmp(&b.1),
            "namedesc" => b.0.cmp(&a.0),
            _ => a.0.cmp(&b.0),
        }
        .then_with(|| a.0.cmp(&b.0))
        .then_with(|| a.3.cmp(&b.3))
    });
    let mut rows = Vec::new();
    for (i, (_, bytes, time, path, ext)) in files.into_iter().take(max_items(spec)).enumerate() {
        let name = path.file_name().and_then(|v| v.to_str()).unwrap_or("");
        let title = path.file_stem().and_then(|v| v.to_str()).unwrap_or(name);
        let size = if bytes < 1024 {
            format!("{bytes} Б")
        } else if bytes < 1048576 {
            format!("{:.1} КБ", bytes as f64 / 1024.)
        } else {
            format!("{:.1} МБ", bytes as f64 / 1048576.)
        };
        let file = path.to_string_lossy();
        let kind = media(&ext);
        let ext = if ext.is_empty() {
            ext
        } else {
            format!(".{ext}")
        };
        rows.push(
            json!({"id":format!("folder-{}",i+1),"name":name,"title":title,"path":file,
            "filePath":file,"src":file,"url":file,"ext":ext,"kind":kind,"sizeText":size,
            "sizeBytes":bytes,"modifiedIso":DateTime::<Utc>::from(time).to_rfc3339()}),
        );
    }
    let mut data = Data::default();
    for k in [
        "folderItemCount".to_owned(),
        format!("folderItemCount.{}", id(spec)),
    ] {
        data.state.insert(k, Value::from(rows.len()));
    }
    data.collection = Some((target(spec).unwrap_or("items").into(), rows));
    data.bounded()
}

pub(in crate::studio) fn chosen_text(
    path: &Path,
    folder: bool,
    read_contents: bool,
) -> Result<(String, u64)> {
    candidate(path, folder)?;
    if folder || !read_contents {
        return Ok((String::new(), 0));
    }
    let mut file = File::options()
        .read(true)
        .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT.0)
        .open(path)
        .map_err(|_| BAD)?;
    let size = file.metadata().map_err(|_| BAD)?.len();
    let text = read_text(&mut file, 0)?;
    if text.contains('\0') {
        return Err(TEXT.into());
    }
    Ok((text, size))
}
