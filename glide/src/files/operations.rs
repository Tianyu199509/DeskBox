//! File transfers, archives and receipts. Based on DeskBox 1.6.5
//! ArchiveZipService, ManagedStorageMigrationService and DesktopOrganizationTransaction.
//! All final commits are same-volume renames without replacement.
use crate::shell;
use serde::{Deserialize, Serialize};
use std::{
    collections::HashSet,
    fs::{self, File, OpenOptions},
    io::{self, Read, Write},
    mem::{offset_of, size_of},
    os::windows::{
        ffi::OsStrExt,
        fs::{MetadataExt, OpenOptionsExt},
        io::AsRawHandle,
    },
    path::{Path, PathBuf},
};
use windows::Win32::{
    Foundation::HANDLE,
    Storage::FileSystem::{
        BY_HANDLE_FILE_INFORMATION, DELETE, FILE_ATTRIBUTE_OFFLINE, FILE_ATTRIBUTE_REPARSE_POINT,
        FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT, FILE_RENAME_INFO,
        FILE_SHARE_READ, FileRenameInfo, GetFileInformationByHandle, MoveFileExW,
        SetFileInformationByHandle,
    },
};
use windows::core::HSTRING;
use zip::{ZipArchive, ZipWriter, write::SimpleFileOptions};

pub type Result<T> = std::result::Result<T, String>;
const MAX_EXTRACTED: u64 = 4 << 30;
const MAX_ITEMS: usize = 50_000;
const EXCLUDED: u32 = FILE_ATTRIBUTE_OFFLINE.0 | FILE_ATTRIBUTE_REPARSE_POINT.0;

fn err(e: impl std::fmt::Display) -> String {
    e.to_string()
}

/// Validate *one* Win32 component, including DOS device names, ADS and
/// trailing-dot aliases. ZIP path separators are split before this check.
pub fn valid_name(name: &str) -> bool {
    let base = name
        .split('.')
        .next()
        .unwrap_or_default()
        .trim_end()
        .to_uppercase();
    let serial = base
        .strip_prefix("COM")
        .or_else(|| base.strip_prefix("LPT"));
    !name.is_empty()
        && name.encode_utf16().count() <= 255
        && !name.ends_with([' ', '.'])
        && !name
            .chars()
            .any(|c| c.is_control() || r#"<>:"/\|?*"#.contains(c))
        && !matches!(
            base.as_str(),
            "CON" | "PRN" | "AUX" | "NUL" | "CONIN$" | "CONOUT$" | "CLOCK$"
        )
        && !serial.is_some_and(|s| s.chars().count() == 1 && "0123456789¹²³".contains(s))
}

fn part(path: &Path) -> Result<&str> {
    path.file_name()
        .and_then(|s| s.to_str())
        .filter(|s| valid_name(s))
        .ok_or_else(|| format!("Недопустимое имя «{}»", path.display()))
}
fn parent(path: &Path) -> Result<&Path> {
    path.parent()
        .ok_or_else(|| "Не удалось определить родительскую папку".into())
}
pub fn available(path: &Path, dir: bool) -> Result<PathBuf> {
    let name = part(path)?;
    let (base, extension) = if !dir && let Some(ext) = path.extension().and_then(|s| s.to_str()) {
        (&name[..name.len() - ext.len() - 1], format!(".{ext}"))
    } else {
        (name, String::new())
    };
    let mut candidate = path.to_owned();
    for n in 2..=10_000 {
        if !candidate.try_exists().map_err(err)? {
            return Ok(candidate);
        }
        candidate = path.with_file_name(format!("{base} ({n}){extension}"));
    }
    Err("Не удалось подобрать свободное имя".into())
}

pub fn local_meta(path: &Path) -> Result<fs::Metadata> {
    let meta = path.symlink_metadata().map_err(err)?;
    if meta.file_attributes() & EXCLUDED != 0 || !(meta.is_file() || meta.is_dir()) {
        return Err(format!(
            "Ссылка или недоступный локально объект «{}»",
            path.display()
        ));
    }
    Ok(meta)
}

#[derive(Debug, Copy, Clone, Eq, PartialEq, Serialize, Deserialize)]
pub struct Stamp {
    volume: u32,
    index: u64,
    created: u64,
    modified: u64,
    size: u64,
}
fn info(file: &File) -> Result<Stamp> {
    let mut data = BY_HANDLE_FILE_INFORMATION::default();
    // SAFETY: The borrowed file keeps the handle open until the call returns.
    unsafe { GetFileInformationByHandle(HANDLE(file.as_raw_handle()), &mut data) }.map_err(err)?;
    if data.dwFileAttributes & EXCLUDED != 0 {
        return Err("Ссылка или файл вне локального хранилища".into());
    }
    let join = |high: u32, low: u32| (u64::from(high) << 32) | u64::from(low);
    Ok(Stamp {
        volume: data.dwVolumeSerialNumber,
        index: join(data.nFileIndexHigh, data.nFileIndexLow),
        created: join(
            data.ftCreationTime.dwHighDateTime,
            data.ftCreationTime.dwLowDateTime,
        ),
        modified: join(
            data.ftLastWriteTime.dwHighDateTime,
            data.ftLastWriteTime.dwLowDateTime,
        ),
        size: join(data.nFileSizeHigh, data.nFileSizeLow),
    })
}
fn locked(path: &Path, rename: bool) -> Result<File> {
    let mut options = OpenOptions::new();
    options
        .read(true)
        .share_mode(FILE_SHARE_READ.0)
        .custom_flags(FILE_FLAG_BACKUP_SEMANTICS.0 | FILE_FLAG_OPEN_REPARSE_POINT.0);
    if rename {
        use windows::Win32::Storage::FileSystem::FILE_READ_ATTRIBUTES;
        options.access_mode(DELETE.0 | FILE_READ_ATTRIBUTES.0);
    }
    options.open(path).map_err(err)
}

pub fn stamp(path: &Path) -> Result<Stamp> {
    info(&locked(path, false)?)
}

/// Move exactly the previously inspected object. A replaced name, a concurrent
/// writer, a different volume, or any existing destination stops the move.
pub fn move_checked(from: &Path, to: &Path, before: Stamp) -> Result<()> {
    part(to)?;
    if !to.is_absolute() || to.try_exists().map_err(err)? {
        return Err("Для перемещения нужен свободный путь на том же диске".into());
    }
    let file = locked(from, true)?;
    if info(&file)? != before || before.index == 0 {
        return Err("Объект изменился или был заменён".into());
    }
    let wide: Vec<_> = to.as_os_str().encode_wide().collect();
    if wide.len() > 32767 || wide.contains(&0) {
        return Err("Недопустимый путь".into());
    }
    let len = wide.len() * size_of::<u16>();
    let bytes = size_of::<FILE_RENAME_INFO>() + len;
    // Zero initialization leaves ReplaceIfExists=false and RootDirectory=NULL.
    let mut buffer = vec![0usize; bytes.div_ceil(size_of::<usize>())];
    let ptr = buffer.as_mut_ptr().cast::<FILE_RENAME_INFO>();
    // SAFETY: storage is aligned for the Win32 header and includes the full
    // variable-length UTF-16 tail. The buffer outlives the synchronous call.
    unsafe {
        (*ptr).FileNameLength = len as u32;
        std::ptr::copy_nonoverlapping(
            wide.as_ptr(),
            ptr.cast::<u8>()
                .add(offset_of!(FILE_RENAME_INFO, FileName))
                .cast::<u16>(),
            wide.len(),
        );
        SetFileInformationByHandle(
            HANDLE(file.as_raw_handle()),
            FileRenameInfo,
            ptr.cast(),
            bytes as u32,
        )
    }
    .map_err(|e| format!("Перемещение на этом диске не удалось. {e}"))
}

#[derive(Clone, Debug, Serialize, Deserialize)]
pub struct Receipt {
    pub operation: String,
    pub source: Option<PathBuf>,
    pub output: PathBuf,
    pub time: String,
    pub undone: Option<PathBuf>,
    // A restored/imported journal must never authorize operations on the PC.
    #[serde(skip)]
    pub(super) stamp: Option<Stamp>,
}
impl Receipt {
    pub fn same_move(&self, other: &Self) -> bool {
        self.source == other.source
            && self.output == other.output
            && self.undone.is_none()
            && self.stamp == other.stamp
    }
    pub fn created(operation: &str, output: PathBuf) -> Self {
        let id = if output.is_file() {
            stamp(&output).ok()
        } else {
            None
        };
        Self {
            operation: operation.into(),
            source: None,
            output,
            time: chrono::Local::now().format("%d.%m.%Y  %H:%M").to_string(),
            undone: None,
            stamp: id,
        }
    }
    pub fn verified(operation: &str, output: PathBuf, id: Stamp) -> Self {
        Self {
            stamp: Some(id),
            ..Self::created(operation, output)
        }
    }
    pub fn moved(operation: &str, src: PathBuf, output: PathBuf, id: Stamp) -> Self {
        Self {
            source: Some(src),
            stamp: Some(id),
            ..Self::created(operation, output)
        }
    }
    pub fn can_undo(&self) -> bool {
        self.stamp.is_some() && self.undone.is_none()
    }
    pub fn undo(&mut self) -> Result<PathBuf> {
        let Some(id) = self.stamp.filter(|_| self.can_undo()) else {
            return Err("Нет подтверждённой локальной записи для отмены".into());
        };
        if stamp(&self.output)? != id {
            return Err("Объект изменился или был заменён".into());
        }
        let dest = if let Some(source) = &self.source {
            source.clone()
        } else {
            let recovered = parent(&self.output)?.join("Glide Rust — отменённые");
            if !recovered.try_exists().map_err(err)? {
                fs::create_dir(&recovered).map_err(err)?;
            }
            if !local_meta(&recovered)?.is_dir() {
                return Err("Папка отмены недоступна".into());
            }
            available(&recovered.join(part(&self.output)?), false)?
        };
        move_checked(&self.output, &dest, id)?;
        self.undone = Some(dest.clone());
        Ok(dest)
    }
}

pub(crate) fn stage(dir: &Path) -> Result<tempfile::TempDir> {
    tempfile::Builder::new()
        .prefix(".glide-rust-")
        .tempdir_in(dir)
        .map_err(err)
}
pub(super) fn commit(staged: &Path, target: &Path) -> Result<()> {
    // No COPY_ALLOWED or REPLACE_EXISTING. A concurrent name collision fails.
    unsafe {
        MoveFileExW(
            &HSTRING::from(staged),
            &HSTRING::from(target),
            Default::default(),
        )
    }
    .map_err(err)
}

fn walk(path: &Path, nodes: &mut Vec<PathBuf>, depth: usize) -> Result<()> {
    if depth > 96 || nodes.len() >= MAX_ITEMS {
        return Err("Слишком много файлов или уровней вложенности".into());
    }
    part(path)?;
    nodes.push(path.into());
    if local_meta(path)?.is_dir() {
        for child in fs::read_dir(path).map_err(err)? {
            walk(&child.map_err(err)?.path(), nodes, depth + 1)?;
        }
    }
    Ok(())
}
fn verify(source: &mut File, dest: &Path) -> Result<()> {
    let mut dest = locked(dest, false)?;
    let length = source.metadata().map_err(err)?.len();
    if length != dest.metadata().map_err(err)?.len() {
        return Err("Не совпадают размеры файлов".into());
    }
    let (mut a, mut b) = (vec![0; 128 * 1024], vec![0; 128 * 1024]);
    let mut left = length;
    while left > 0 {
        let n = left.min(a.len() as u64) as usize;
        source.read_exact(&mut a[..n]).map_err(err)?;
        dest.read_exact(&mut b[..n]).map_err(err)?;
        if a[..n] != b[..n] {
            return Err("Содержимое копии не совпало с исходным файлом".into());
        }
        left -= n as u64;
    }
    Ok(())
}

pub fn copy_verified(from: &Path, to: &Path) -> Result<()> {
    copy_checked(from, to, false)
}

pub(super) fn copy_tree_verified(from: &Path, to: &Path) -> Result<()> {
    copy_checked(from, to, true)
}

fn inventory(paths: &[PathBuf]) -> Result<std::collections::BTreeMap<PathBuf, Stamp>> {
    paths
        .iter()
        .map(|path| Ok((path.clone(), stamp(path)?)))
        .collect()
}

fn copy_checked(from: &Path, to: &Path, check_tree: bool) -> Result<()> {
    let folder = parent(to)?;
    part(to)?;
    if to.try_exists().map_err(err)? {
        return Err("Имя назначения уже занято".into());
    }
    if local_meta(from)?.is_dir()
        && folder
            .canonicalize()
            .map_err(err)?
            .starts_with(from.canonicalize().map_err(err)?)
    {
        return Err("Папку нельзя копировать внутрь неё самой".into());
    }
    let mut paths = Vec::new();
    walk(from, &mut paths, 0)?;
    let original = check_tree.then(|| inventory(&paths)).transpose()?;
    let temp = stage(folder)?;
    let staged = temp.path().join("payload");
    for path in paths {
        let dest = if from == path {
            staged.clone()
        } else {
            staged.join(path.strip_prefix(from).map_err(err)?)
        };
        if local_meta(&path)?.is_dir() {
            fs::create_dir(dest).map_err(err)?;
        } else {
            let mut file = locked(&path, false)?;
            info(&file)?;
            shell::copy_new(&path, &dest)?;
            verify(&mut file, &dest)?;
        }
    }
    if let Some(before) = original {
        let mut current = Vec::new();
        walk(from, &mut current, 0)?;
        if before != inventory(&current)? {
            return Err(
                "Содержимое хранилища изменилось при копировании. Повторите перенос.".into(),
            );
        }
    }
    commit(&staged, to)
}

#[path = "tarball.rs"]
pub(super) mod tarball;
#[derive(Copy, Clone, PartialEq, Eq)]
pub(super) enum Format {
    Zip,
    Tar,
    TarGz,
}
impl Format {
    pub(super) fn detect(path: &Path) -> Option<Self> {
        let name = path.file_name()?.to_str()?.to_ascii_lowercase();
        if name.ends_with(".tar.gz") || name.ends_with(".tgz") {
            Some(Self::TarGz)
        } else if name.ends_with(".tar") {
            Some(Self::Tar)
        } else if name.ends_with(".zip") {
            Some(Self::Zip)
        } else {
            None
        }
    }
    pub(super) fn title(self) -> &'static str {
        match self {
            Self::Zip => "ZIP",
            Self::Tar => "TAR",
            Self::TarGz => "TAR.GZ",
        }
    }
}

/// Package a single verified item inside a temporary directory on the target volume.
pub(crate) fn archive_file(source: &Path, target: &Path, before: Stamp) -> Result<()> {
    let mut input = locked(source, false)?;
    if info(&input)? != before || !local_meta(source)?.is_file() {
        return Err("Источник изменился".into());
    }
    let mut archive = ZipWriter::new(File::create_new(target).map_err(err)?);
    let opts = SimpleFileOptions::default().large_file(before.size >= u32::MAX as u64);
    archive.start_file(part(source)?, opts).map_err(err)?;
    let copied = io::copy(&mut input, &mut archive).map_err(err)?;
    if copied != before.size {
        return Err("Неполный архив".into());
    }
    archive.finish().map_err(err)?.sync_all().map_err(err)?;
    if let Some(bytes) = zone_bytes(source)? {
        fs::write(zone_stream(target), bytes).map_err(err)?;
    }
    let mut check = zip::ZipArchive::new(File::open(target).map_err(err)?).map_err(err)?;
    let mut item = check.by_index(0).map_err(err)?;
    if io::copy(&mut item, &mut io::sink()).map_err(err)? != before.size {
        return Err("Архив повреждён".into());
    }
    Ok(())
}

pub(super) fn pack_as(paths: &[PathBuf], format: Format) -> Result<PathBuf> {
    let first = paths.first().ok_or("Выберите файл")?;
    let folder = parent(first)?;
    let base = if first.is_dir() {
        part(first)?
    } else {
        first
            .file_stem()
            .and_then(|s| s.to_str())
            .ok_or("Некорректное имя")?
    };
    let out = available(
        &folder.join(format!("{base}.{}", format.title().to_ascii_lowercase())),
        false,
    )?;
    let mut nodes = Vec::new();
    for path in paths {
        if parent(path)? != folder {
            return Err("Выберите объекты в одной папке".into());
        }
        walk(path, &mut nodes, 0)?;
    }
    let temp = stage(folder)?;
    let staged = temp.path().join("payload");
    let payload = File::create_new(&staged).map_err(err)?;
    if format != Format::Zip {
        tarball::write(payload, folder, &nodes, format == Format::TarGz)?;
        commit(&staged, &out)?;
        return Ok(out);
    }
    let mut zip = ZipWriter::new(payload);
    for path in nodes {
        let relative = path.strip_prefix(folder).map_err(err)?;
        let meta = local_meta(&path)?;
        let opts = SimpleFileOptions::default().large_file(meta.len() >= u32::MAX as u64);
        if meta.is_dir() {
            zip.add_directory_from_path(relative, opts).map_err(err)?;
        } else {
            let mut file = locked(&path, false)?;
            info(&file)?;
            zip.start_file_from_path(relative, opts).map_err(err)?;
            io::copy(&mut file, &mut zip).map_err(err)?;
        }
    }
    zip.finish().map_err(err)?.sync_all().map_err(err)?;
    commit(&staged, &out)?;
    Ok(out)
}

fn zip_path(name: &str) -> Result<PathBuf> {
    let raw = name.strip_suffix(['/', '\\']).unwrap_or(name);
    let parts = raw.split(['/', '\\']);
    let mut path = PathBuf::new();
    for (i, name) in parts.enumerate() {
        if !valid_name(name) || i > 96 {
            return Err("Недопустимый путь внутри архива".into());
        }
        path.push(name);
    }
    Ok(path)
}
pub(super) fn zone_stream(path: &Path) -> PathBuf {
    let mut name = path.as_os_str().to_owned();
    name.push(":Zone.Identifier");
    name.into()
}
fn zone_bytes(path: &Path) -> Result<Option<Vec<u8>>> {
    match File::open(zone_stream(path)) {
        Ok(file) => {
            let mut buf = Vec::new();
            file.take(65537).read_to_end(&mut buf).map_err(err)?;
            if buf.len() > 65536 {
                return Err("Метка зоны безопасности слишком велика".into());
            }
            Ok(Some(buf))
        }
        Err(e) if e.kind() == io::ErrorKind::NotFound => Ok(None),
        Err(e) => Err(err(e)),
    }
}
pub fn unpack(path: &Path) -> Result<PathBuf> {
    if matches!(Format::detect(path), Some(Format::Tar | Format::TarGz)) {
        return tarball::extract(path);
    }
    let file = locked(path, false)?;
    info(&file)?;
    let mut zip = ZipArchive::new(file).map_err(err)?;
    if zip.len() > MAX_ITEMS {
        return Err("В архиве более 50 000 объектов".into());
    }
    let mut names = HashSet::new();
    let mut bytes = 0u64;
    for i in 0..zip.len() {
        let entry = zip.by_index_raw(i).map_err(err)?;
        let item = zip_path(&entry.name().map_err(err)?)?;
        if entry.enclosed_name().is_none()
            || entry.is_symlink()
            || !names.insert(item.to_string_lossy().to_lowercase())
        {
            return Err("Архив содержит ссылку, повтор или небезопасный путь".into());
        }
        bytes = bytes.saturating_add(entry.size());
        if bytes > MAX_EXTRACTED {
            return Err("После извлечения архив займёт более 4 ГиБ".into());
        }
    }
    let zone = zone_bytes(path)?;
    let folder = parent(path)?;
    let root = available(&folder.join(path.file_stem().ok_or("Нет имени")?), true)?;
    let temp = stage(folder)?;
    let staged = temp.path().join("payload");
    fs::create_dir(&staged).map_err(err)?;
    for i in 0..zip.len() {
        let entry = zip.by_index(i).map_err(err)?;
        let dest = staged.join(zip_path(&entry.name().map_err(err)?)?);
        if entry.is_dir() {
            fs::create_dir_all(&dest).map_err(err)?;
        } else {
            fs::create_dir_all(parent(&dest)?).map_err(err)?;
            let mut out = File::create_new(&dest).map_err(err)?;
            let limit = entry.size();
            if io::copy(&mut entry.take(limit + 1), &mut out).map_err(err)? != limit {
                return Err("Размер извлечённого файла не совпадает с описанием".into());
            }
            out.sync_all().map_err(err)?;
            if let Some(zone) = &zone {
                File::create_new(zone_stream(&dest))
                    .and_then(|mut f| f.write_all(zone))
                    .map_err(err)?;
            }
        }
    }
    commit(&staged, &root)?;
    Ok(root)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn zip_and_win32_names_are_fenced() {
        for bad in [
            "..",
            "../a",
            "a/./b",
            "/root",
            r"c:\x",
            "a:stream",
            "a/aux.txt",
            "dir/NUL",
            "dir/a.",
            "LPT².txt",
            "COM1 .ini",
            "a//b",
            "a/\0bad",
            r"\\server\share",
        ] {
            assert!(zip_path(bad).is_err(), "{bad:?}");
        }
        assert_eq!(
            zip_path("Проект 1/файл.txt").unwrap(),
            Path::new("Проект 1").join("файл.txt")
        );
    }

    #[test]
    fn copy_and_zip_never_overwrite_nested_items() {
        let root = tempfile::tempdir().unwrap();
        let source = root.path().join("Проект");
        fs::create_dir_all(source.join("пусто")).unwrap();
        let data = source.join("запись.txt");
        fs::write(&data, "содержимое").unwrap();
        let dest = root.path().join("Копия");
        copy_verified(&source, &dest).unwrap();
        assert_eq!(
            fs::read(dest.join("запись.txt")).unwrap(),
            fs::read(&data).unwrap()
        );
        assert!(copy_verified(&source, &dest).is_err());
        assert!(copy_verified(&source, &source.join("ошибка")).is_err());
        fs::write(source.with_extension("zip"), b"pre-existing").unwrap();
        let packed = pack_as(std::slice::from_ref(&source), Format::Zip).unwrap();
        assert_eq!(packed, root.path().join("Проект (2).zip"));
        assert_eq!(
            fs::read(source.with_extension("zip")).unwrap(),
            b"pre-existing"
        );
        let extracted = unpack(&packed).unwrap();
        assert!(extracted.join("Проект/пусто").is_dir());
        assert_eq!(
            fs::read_to_string(extracted.join("Проект/запись.txt")).unwrap(),
            "содержимое"
        );
    }

    #[test]
    fn no_archive_escape_or_partial_commit() {
        let root = tempfile::tempdir().unwrap();
        let archive = root.path().join("foo.zip");
        let mut zip = ZipWriter::new(File::create_new(&archive).unwrap());
        for name in ["ok", "../escaped"] {
            zip.start_file(name, SimpleFileOptions::default()).unwrap();
            zip.write_all(b"no").unwrap();
        }
        zip.finish().unwrap();
        assert!(unpack(&archive).is_err());
        assert_eq!(fs::read_dir(root.path()).unwrap().count(), 1);
    }

    #[test]
    fn undo_checks_identity_modifications_and_free_names() {
        let root = tempfile::tempdir().unwrap();
        let src = root.path().join("original.txt");
        let dst = root.path().join("target.txt");
        fs::write(&src, "original").unwrap();
        let id = stamp(&src).unwrap();
        move_checked(&src, &dst, id).unwrap();
        let mut receipt = Receipt::moved("Перенос", src.clone(), dst.clone(), id);
        fs::write(&src, "other").unwrap();
        assert!(receipt.undo().is_err());
        assert_eq!(fs::read_to_string(&src).unwrap(), "other");
        let other = root.path().join("other.txt");
        move_checked(&src, &other, stamp(&src).unwrap()).unwrap();
        assert_eq!(receipt.undo().unwrap(), src);
        assert!(!receipt.can_undo());
        assert_eq!(fs::read_to_string(&src).unwrap(), "original");
        copy_verified(&src, &dst).unwrap();
        let mut copy = Receipt::created("Копия", dst.clone());
        let restored: Receipt =
            serde_json::from_value(serde_json::to_value(&copy).unwrap()).unwrap();
        assert!(!restored.can_undo());
        fs::write(&dst, "edited since the copy").unwrap();
        assert!(copy.undo().is_err());
        let mut fresh = Receipt::created("Тест", dst.clone());
        let returned = fresh.undo().unwrap();
        assert!(!dst.exists());
        assert_eq!(
            fs::read_to_string(returned).unwrap(),
            "edited since the copy"
        );
    }
}
