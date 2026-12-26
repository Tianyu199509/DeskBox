//! Idempotent selective ZIP merge after explicit confirmation. The archive
//! supplies the candidate names and bytes, the active profile supplies the root.
use super::{Files, LIMIT, Layout, MAX_FILES, TOKEN};
use serde_json::Value;
use std::{
    collections::HashMap,
    fs::{self, File},
    io::{self, Read},
    os::windows::{fs::OpenOptionsExt, io::AsRawHandle},
    path::{Component, Path, PathBuf, Prefix},
};
use windows::Win32::{
    Foundation::HANDLE,
    Storage::FileSystem::{
        BY_HANDLE_FILE_INFORMATION, FILE_ATTRIBUTE_DIRECTORY, FILE_ATTRIBUTE_OFFLINE,
        FILE_ATTRIBUTE_REPARSE_POINT, FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT,
        FILE_SHARE_READ, FILE_SHARE_WRITE, GetFileInformationByHandle,
    },
};

#[derive(Clone, Copy, PartialEq)]
enum Kind {
    Profile,
    Directory,
    File,
}

fn checked(path: &Path, kind: Kind) -> Option<File> {
    let dir = kind != Kind::File;
    let mut options = File::options();
    // Attribute-only handles don't participate in Windows share checks.
    // Ask for read access to directories too, without enumerating them.
    options.read(true);
    let mut flags = FILE_FLAG_OPEN_REPARSE_POINT.0;
    if dir {
        flags |= FILE_FLAG_BACKUP_SEMANTICS.0;
    }
    // model::save calls create_dir_all on the profile and atomically renames
    // a file in it. Permit those writes but never share delete access.
    let share = if kind == Kind::Profile {
        FILE_SHARE_READ.0 | FILE_SHARE_WRITE.0
    } else {
        FILE_SHARE_READ.0
    };
    let file = options
        .share_mode(share)
        .custom_flags(flags)
        .open(path)
        .ok()?;
    let mut data = BY_HANDLE_FILE_INFORMATION::default();
    // SAFETY: the File owns the handle until after this synchronous call.
    unsafe { GetFileInformationByHandle(HANDLE(file.as_raw_handle()), &mut data) }.ok()?;
    let attr = data.dwFileAttributes;
    if attr & (FILE_ATTRIBUTE_REPARSE_POINT.0 | FILE_ATTRIBUTE_OFFLINE.0) != 0
        || (attr & FILE_ATTRIBUTE_DIRECTORY.0 != 0) != dir
        || (!dir && data.nNumberOfLinks != 1)
    {
        return None;
    }
    Some(file)
}

// Hold each parent open without delete sharing. A junction or a cloud
// placeholder must never be followed, even if the leaf has a valid name.
pub(super) fn guard_home(root: &Path) -> Option<Vec<File>> {
    let mut parts = root.components();
    let Component::Prefix(prefix) = parts.next()? else {
        return None;
    };
    let (Prefix::Disk(letter) | Prefix::VerbatimDisk(letter)) = prefix.kind() else {
        return None;
    };
    if parts.next()? != Component::RootDir {
        return None;
    }
    let drive = [u16::from(letter), 58, 92, 0];
    // SAFETY: drive is a NUL-terminated UTF-16 drive root.
    if !matches!(
        unsafe { windows_sys::Win32::Storage::FileSystem::GetDriveTypeW(drive.as_ptr()) },
        2 | 3
    ) {
        return None;
    }
    let mut path = PathBuf::new();
    let mut locks = Vec::new();
    for part in root.components() {
        path.push(part);
        match part {
            Component::Prefix(_) | Component::RootDir => {}
            Component::Normal(name)
                if name
                    .to_str()
                    .is_some_and(|s| !s.contains(':') && !s.ends_with([' ', '.'])) =>
            {
                locks.push(checked(&path, Kind::Profile)?)
            }
            _ => return None,
        }
    }
    let home = root.join("attachments");
    if let Err(e) = fs::create_dir(&home)
        && e.kind() != io::ErrorKind::AlreadyExists
    {
        return None;
    }
    locks.push(checked(&home, Kind::Directory)?);
    Some(locks)
}

fn restored_name<'a>(path: &'a Path, home: &Path) -> Option<(&'a str, &'a str)> {
    let mut parts = path.strip_prefix(home).ok()?.components();
    let (Some(Component::Normal(folder)), Some(Component::Normal(name)), None) =
        (parts.next(), parts.next(), parts.next())
    else {
        return None;
    };
    let (folder, name) = (folder.to_str()?, name.to_str()?);
    let id = folder.strip_prefix("restore-")?;
    if id.len() != 6
        || !id.bytes().all(|c| c.is_ascii_alphanumeric())
        || !super::safe(name)
        || home.join(folder).join(name).as_os_str() != path.as_os_str()
    {
        return None;
    }
    Some((folder, name))
}

#[cfg(test)]
#[test]
fn reject_ambiguous_names_without_opening_them() {
    let home = Path::new(r"D:\Учебный\attachments");
    for candidate in [
        r"restore-Xy001Z\..\000-Пример.txt",
        r"restore-Xy001Z\.\000-Пример.txt",
        r"restore-Xy001Z\000-Пример.txt:поток",
        r"restore-Xy001Z\000-Пример.txt.",
        r"restore-Xy001Z\подпапка\000-Пример.txt",
        r"restore-Xy001Z\Пример.txt",
        r"restore-abcdefg\000-Пример.txt",
        r"любая-XXXXXX\000-Пример.txt",
        r"\\сервер\папка\restore-Xy001Z\000-Пример.txt",
        r"\\?\D:\Учебный\attachments\restore-Xy001Z\000-Пример.txt",
    ] {
        assert!(restored_name(&home.join(candidate), home).is_none());
    }
    let file = home.join(r"restore-Xy001Z\000-Пример.txt");
    assert_eq!(
        restored_name(&file, home),
        Some(("restore-Xy001Z", "000-Пример.txt"))
    );
}

struct Proofs<'a> {
    home: &'a Path,
    members: HashMap<&'a str, &'a [u8]>,
    checked: HashMap<PathBuf, Option<(File, File)>>,
    budget: usize,
}
impl Proofs<'_> {
    fn matches(&mut self, folder: &str, name: &str) -> bool {
        let Some(&expected) = self.members.get(name) else {
            return false;
        };
        let dir = self.home.join(folder);
        let path = dir.join(name);
        if let Some(result) = self.checked.get(&path) {
            return result.is_some();
        }
        if self.checked.len() >= 2 * MAX_FILES || expected.len() > self.budget {
            return false;
        }
        self.budget -= expected.len();
        let verify = || -> Option<(File, File)> {
            let lock = checked(&dir, Kind::Directory)?;
            let mut file = checked(&path, Kind::File)?;
            if file.metadata().ok()?.len() != expected.len() as u64 {
                return None;
            }
            let mut scratch = [0u8; 16384];
            for chunk in expected.chunks(scratch.len()) {
                let read = &mut scratch[..chunk.len()];
                file.read_exact(read).ok()?;
                if read != chunk {
                    return None;
                }
            }
            Some((lock, file))
        };
        let result = verify();
        let ok = result.is_some();
        self.checked.insert(path, result);
        ok
    }

    fn filter(&mut self, rows: &mut Vec<Value>, start: usize) {
        if start == 0 || start >= rows.len() {
            return;
        }
        let (local, incoming) = rows.split_at(start);
        let mut counts = HashMap::<String, (usize, usize)>::new();
        for row in incoming {
            if row["files"].as_array().is_some_and(|v| {
                v.iter()
                    .any(|f| f.as_str().is_some_and(|s| s.starts_with(TOKEN)))
            }) {
                counts.entry(row.to_string()).or_default().0 += 1;
            }
        }
        if counts.is_empty() {
            return;
        }
        'row: for old in local {
            let Some(paths) = old["files"].as_array() else {
                continue;
            };
            let mut key = old.clone();
            let mut candidates = Vec::new();
            for (index, v) in paths.iter().enumerate() {
                let Some(raw) = v.as_str() else { continue 'row };
                if raw.starts_with(TOKEN) {
                    continue 'row;
                }
                if let Some((folder, name)) = restored_name(Path::new(raw), self.home)
                    && self.members.contains_key(name)
                {
                    key["files"][index] = Value::String(format!("{TOKEN}{name}"));
                    candidates.push((folder, name));
                }
            }
            if !candidates.is_empty()
                && let Some((wanted, found)) = counts.get_mut(&key.to_string())
                && *found < *wanted
                && candidates
                    .into_iter()
                    .all(|(dir, name)| self.matches(dir, name))
            {
                *found += 1;
            }
        }
        let mut index = 0;
        rows.retain(|row| {
            index += 1;
            if index > start
                && let Some((_, n)) = counts.get_mut(&row.to_string())
                && *n > 0
            {
                *n -= 1;
                return false;
            }
            true
        });
    }
}

impl Files {
    pub(super) fn skip_replays(
        &mut self,
        layout: &mut Layout,
        home: &Path,
        locks: &mut Vec<File>,
    ) -> Result<(), String> {
        let Some(starts) = self.imported else {
            return Ok(());
        };
        let mut proofs = Proofs {
            home,
            members: self
                .iter()
                .map(|(name, data)| (name.as_str(), data.as_slice()))
                .collect(),
            checked: HashMap::new(),
            budget: LIMIT * 2,
        };
        for (domain, start) in ["tasks", "notes"].into_iter().zip(starts) {
            if let Some(start) = start
                && let Some(rows) = layout.extras.get_mut(domain).and_then(Value::as_array_mut)
            {
                proofs.filter(rows, start);
            }
        }
        // Keep verified files and their parent directories protected even
        // when every record matched and there is nothing left to extract.
        for (dir, file) in proofs.checked.into_values().flatten() {
            locks.extend([dir, file]);
        }
        self.restrict(layout, starts)
    }
}
