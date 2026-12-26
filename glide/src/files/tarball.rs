//! ArchiveZipService writes plain TAR. Also support gzip, bounded inspection
//! and extraction without materializing archive links, permissions or devices.
use super::super::file_size;
use super::*;
use flate2::{Compression, read::GzDecoder, write::GzEncoder};
use std::{
    collections::HashSet,
    fs::{self, File},
    io::{self, Read, Write},
    path::{Path, PathBuf},
};

fn write_archive<W: Write>(writer: W, base: &Path, nodes: &[PathBuf]) -> Result<W> {
    let mut tar = tar::Builder::new(writer);
    for path in nodes {
        let relative = path.strip_prefix(base).map_err(err)?;
        let mut header = tar::Header::new_gnu();
        let mut file = locked(path, false)?;
        info(&file)?;
        let meta = file.metadata().map_err(err)?;
        header.set_metadata(&meta);
        if meta.is_dir() {
            header.set_size(0);
            header.set_entry_type(tar::EntryType::Directory);
            tar.append_data(&mut header, relative, io::empty())
                .map_err(err)?;
        } else {
            tar.append_data(&mut header, relative, &mut file)
                .map_err(err)?;
        }
    }
    tar.into_inner().map_err(err)
}

pub(super) fn write(file: File, base: &Path, nodes: &[PathBuf], gz: bool) -> Result<()> {
    let out = if gz {
        write_archive(GzEncoder::new(file, Compression::default()), base, nodes)?
            .finish()
            .map_err(err)?
    } else {
        write_archive(file, base, nodes)?
    };
    out.sync_all().map_err(err)
}

fn read(path: &Path, extract: Option<(&Path, Option<&[u8]>)>) -> Result<String> {
    let file = locked(path, false)?;
    info(&file)?;
    let gz = matches!(Format::detect(path), Some(Format::TarGz));
    let input: Box<dyn Read> = if gz {
        Box::new(GzDecoder::new(file))
    } else {
        Box::new(file)
    };
    let cap = if extract.is_some() {
        MAX_EXTRACTED + (128 << 20)
    } else {
        96 << 20
    };
    let mut tar = tar::Archive::new(input.take(cap));
    let mut names = HashSet::new();
    let mut total = 0u64;
    let mut long = None;
    let mut summary = String::new();
    // Use raw headers so large GNU/PAX fields are bounded *before* allocation.
    for (index, entry) in tar.entries().map_err(err)?.raw(true).enumerate() {
        let mut entry = entry.map_err(err)?;
        let kind = entry.header().entry_type();
        let size = entry.size();
        if index >= MAX_ITEMS * 2 || names.len() >= MAX_ITEMS {
            return Err("В архиве более 50 000 объектов".into());
        }
        if kind.is_gnu_longname() || kind.is_pax_local_extensions() {
            if size > 64 * 1024 || long.is_some() {
                return Err("Слишком длинное имя в TAR".into());
            }
            if kind.is_gnu_longname() {
                let mut bytes = Vec::new();
                entry.read_to_end(&mut bytes).map_err(err)?;
                if bytes.last() == Some(&0) {
                    bytes.pop();
                }
                long = Some(String::from_utf8(bytes).map_err(err)?);
            } else if let Some(fields) = entry.pax_extensions().map_err(err)? {
                for field in fields {
                    let field = field.map_err(err)?;
                    let key = field.key().map_err(err)?;
                    if key == "path" {
                        long = Some(field.value().map_err(err)?.to_owned());
                    }
                    if key.starts_with("GNU.sparse") || matches!(key, "size" | "linkpath") {
                        return Err("Сложная запись PAX не поддерживается".into());
                    }
                }
            }
            continue;
        }
        if !(kind.is_file() || kind.is_dir() && size == 0) {
            return Err("Пропущен архив со ссылками или специальными объектами".into());
        }
        let item = match long.take() {
            Some(name) => name,
            None => String::from_utf8(entry.path_bytes().into_owned()).map_err(err)?,
        };
        let name = item.trim_start_matches("./");
        if kind.is_dir() && name.is_empty() {
            continue;
        }
        let relative = zip_path(name)?;
        if !names.insert(relative.to_string_lossy().to_lowercase()) {
            return Err("В архиве есть повторяющиеся имена".into());
        }
        total = total.saturating_add(size);
        if total > MAX_EXTRACTED {
            return Err("После извлечения архив займёт более 4 ГиБ".into());
        }
        if let Some((root, zone)) = extract {
            let dest = root.join(relative);
            if kind.is_dir() {
                fs::create_dir_all(dest).map_err(err)?;
            } else {
                fs::create_dir_all(parent(&dest)?).map_err(err)?;
                let mut out = File::create_new(&dest).map_err(err)?;
                if io::copy(&mut entry, &mut out).map_err(err)? != size {
                    return Err("Обрыв данных в TAR".into());
                }
                out.sync_all().map_err(err)?;
                if let Some(zone) = zone {
                    File::create_new(zone_stream(&dest))
                        .and_then(|mut file| file.write_all(zone))
                        .map_err(err)?;
                }
            }
        } else {
            summary.push_str(&format!(
                "{}    {}\n",
                name.chars().take(240).collect::<String>(),
                file_size(size)
            ));
            if names.len() >= 150 || total >= 80 << 20 {
                summary.push_str("\n… Показана часть архива");
                return Ok(summary);
            }
        }
    }
    let mut stream = tar.into_inner();
    if long.is_some() || names.is_empty() {
        return Err("Нет полных записей в TAR".into());
    }
    // Read through gzip's trailer so truncation and CRC errors abort publication.
    if extract.is_some() && gz {
        io::copy(&mut stream, &mut io::sink()).map_err(err)?;
    }
    if stream.limit() == 0 {
        return Err("Слишком большой архив TAR".into());
    }
    Ok(summary)
}

pub(crate) fn preview(path: &Path) -> Result<String> {
    read(path, None)
}

pub(super) fn extract(path: &Path) -> Result<PathBuf> {
    let folder = parent(path)?;
    let mut stem = path.file_stem().ok_or("Нет имени")?;
    if stem
        .to_string_lossy()
        .to_ascii_lowercase()
        .ends_with(".tar")
    {
        stem = Path::new(stem).file_stem().ok_or("Нет имени")?;
    }
    let out = available(&folder.join(stem), true)?;
    let temp = stage(folder)?;
    let staged = temp.path().join("payload");
    fs::create_dir(&staged).map_err(err)?;
    let zone = zone_bytes(path)?;
    read(path, Some((&staged, zone.as_deref())))?;
    commit(&staged, &out)?;
    Ok(out)
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn tar_gzip_and_long_cyrillic_names_roundtrip() {
        let root = tempfile::tempdir().unwrap();
        let project = root.path().join("Проект");
        fs::create_dir_all(project.join("пусто")).unwrap();
        let file = "Длинное имя ".repeat(7) + "запись.txt";
        fs::write(project.join(&file), b"abc").unwrap();
        for format in [Format::Tar, Format::TarGz] {
            let path = pack_as(std::slice::from_ref(&project), format).unwrap();
            assert!(preview(&path).unwrap().contains(&file));
            let out = unpack(&path).unwrap();
            assert_eq!(fs::read(out.join("Проект").join(&file)).unwrap(), b"abc");
            assert!(out.join("Проект/пусто").is_dir());
        }
    }
    #[test]
    fn unsafe_tar_entries_are_rejected_without_partial_publication() {
        for kind in [
            tar::EntryType::Symlink,
            tar::EntryType::Link,
            tar::EntryType::Fifo,
            tar::EntryType::Regular,
        ] {
            let dir = tempfile::tempdir().unwrap();
            let path = dir.path().join("danger.tar");
            let mut writer = tar::Builder::new(File::create(&path).unwrap());
            let mut header = tar::Header::new_gnu();
            header.set_size(0);
            header.set_entry_type(kind);
            header.as_mut_bytes()[..4].copy_from_slice(if kind.is_file() {
                b"../x"
            } else {
                b"link"
            });
            header.set_cksum();
            writer.append(&header, io::empty()).unwrap();
            drop(writer.into_inner().unwrap());
            assert!(unpack(&path).is_err());
            assert_eq!(fs::read_dir(dir.path()).unwrap().count(), 1);
        }
    }
}
