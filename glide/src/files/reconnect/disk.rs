// SPDX-License-Identifier: GPL-3.0-only
//! Inspect directory metadata only. Never open an arbitrary sibling and never
//! follow reparse points (including those in an ancestor of the mapped root).
use super::{Key, safe_component};
use std::{
    fs::File,
    io,
    mem::offset_of,
    os::windows::{
        fs::{MetadataExt, OpenOptionsExt},
        io::AsRawHandle,
    },
    path::{Component, Path, PathBuf},
};
use windows_sys::Win32::{
    Foundation::ERROR_NO_MORE_FILES,
    Storage::FileSystem::{
        FILE_ATTRIBUTE_DIRECTORY, FILE_ATTRIBUTE_OFFLINE, FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS,
        FILE_ATTRIBUTE_RECALL_ON_OPEN, FILE_ATTRIBUTE_REPARSE_POINT, FILE_ATTRIBUTE_SYSTEM,
        FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT, FILE_ID_EXTD_DIR_INFO,
        FILE_ID_INFO, FILE_LIST_DIRECTORY, FILE_READ_ATTRIBUTES, FILE_SHARE_DELETE,
        FILE_SHARE_READ, FILE_SHARE_WRITE, FILE_TRAVERSE, FileIdExtdDirectoryInfo,
        FileIdExtdDirectoryRestartInfo, FileIdInfo, GetDriveTypeW, GetFileInformationByHandleEx,
        GetFinalPathNameByHandleW, QueryDosDeviceW,
    },
};

pub(super) fn plain(attributes: u32) -> bool {
    const BLOCK: u32 = FILE_ATTRIBUTE_REPARSE_POINT
        | FILE_ATTRIBUTE_OFFLINE
        | FILE_ATTRIBUTE_RECALL_ON_OPEN
        | FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS
        | FILE_ATTRIBUTE_SYSTEM;
    attributes & FILE_ATTRIBUTE_DIRECTORY != 0 && attributes & BLOCK == 0
}
fn fixed(path: &Path) -> bool {
    let Some(s) = path.to_str() else { return false };
    let Some(disk) = s
        .get(..2)
        .filter(|s| s.as_bytes()[0].is_ascii_alphabetic() && s.ends_with(':'))
    else {
        return false;
    };
    let key = [disk.as_bytes()[0] as u16, b':' as u16, 0];
    let root = [key[0], key[1], b'\\' as u16, 0];
    let mut device = [0u16; 1024];
    // SAFETY: local drive strings are NUL-terminated. Discard SUBST and
    // redirected drives before opening anything on the supplied path.
    unsafe {
        if QueryDosDeviceW(key.as_ptr(), device.as_mut_ptr(), device.len() as u32) == 0 {
            return false;
        }
        let len = device.iter().position(|&n| n == 0).unwrap_or_default();
        let value = String::from_utf16_lossy(&device[..len]);
        value
            .strip_prefix(r"\Device\HarddiskVolume")
            .is_some_and(|s| !s.is_empty() && s.bytes().all(|n| n.is_ascii_digit()))
            && GetDriveTypeW(root.as_ptr()) == 3
    }
}

fn rejected() -> io::Error {
    io::ErrorKind::InvalidData.into()
}
fn inspect(path: &Path, list: bool, pin: bool) -> io::Result<(File, Key, PathBuf)> {
    // A metadata-only handle does not enforce Windows sharing rules.
    let mode = FILE_READ_ATTRIBUTES
        | if list { FILE_LIST_DIRECTORY } else { 0 }
        | if pin { FILE_TRAVERSE } else { 0 };
    let file = File::options()
        .access_mode(mode)
        .share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE | if pin { 0 } else { FILE_SHARE_DELETE })
        .custom_flags(FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT)
        .open(path)?;
    let meta = file.metadata().map_err(|_| rejected())?;
    if !plain(meta.file_attributes()) {
        return Err(rejected());
    }
    let mut info = FILE_ID_INFO::default();
    let mut name = vec![0u16; 2048];
    // SAFETY: the File owns the live handle and both output buffers have
    // exactly the reported capacity. No directory contents are requested.
    let len = unsafe {
        if GetFileInformationByHandleEx(
            file.as_raw_handle(),
            FileIdInfo,
            (&mut info as *mut FILE_ID_INFO).cast(),
            size_of::<FILE_ID_INFO>() as u32,
        ) == 0
        {
            return Err(rejected());
        }
        GetFinalPathNameByHandleW(
            file.as_raw_handle(),
            name.as_mut_ptr(),
            name.len() as u32,
            0,
        ) as usize
    };
    if len == 0 || len >= name.len() {
        return Err(rejected());
    }
    let final_name = String::from_utf16(&name[..len]).map_err(|_| rejected())?;
    let actual = PathBuf::from(final_name.strip_prefix(r"\\?\").ok_or_else(rejected)?);
    let id = Key {
        volume: info.VolumeSerialNumber,
        file: info.FileId.Identifier,
        created: meta.creation_time(),
    };
    if id.volume == 0
        || id.file == [0; 16]
        || id.created == 0
        || crate::model::path_key(&actual) != crate::model::path_key(path)
    {
        return Err(rejected());
    }
    Ok((file, id, actual))
}

pub(super) struct Parent {
    pub key: Key,
    pub locks: Vec<File>,
    path: PathBuf,
    pin: bool,
}
impl Parent {
    pub fn open(path: &Path) -> Option<Self> {
        Self::open_mode(path, false)
    }
    pub fn pinned(path: &Path) -> Option<Self> {
        Self::open_mode(path, true)
    }
    fn open_mode(path: &Path, pin: bool) -> Option<Self> {
        if !fixed(path) {
            return None;
        }
        let mut prefix = PathBuf::new();
        let mut key = None;
        let mut locks = Vec::new();
        for part in path.components() {
            prefix.push(part);
            match part {
                Component::RootDir | Component::Prefix(_) => continue,
                Component::Normal(_) => {}
                _ => return None,
            }
            let (handle, id, _) = inspect(&prefix, false, pin).ok()?;
            if key.is_some_and(|k: Key| k.volume != id.volume) {
                return None;
            }
            key = Some(id);
            locks.push(handle);
        }
        Some(Self {
            pin,
            key: key?,
            locks,
            path: path.to_owned(),
        })
    }
    pub fn child(&self, path: &Path) -> Result<Option<(File, Key, PathBuf)>, ()> {
        if path.parent() != Some(&self.path) {
            return Err(());
        }
        match inspect(path, false, self.pin) {
            Ok((file, key, actual)) if key.volume == self.key.volume => {
                Ok(Some((file, key, actual)))
            }
            Err(e) if matches!(e.raw_os_error(), Some(2 | 3)) => Ok(None),
            _ => Err(()),
        }
    }

    /// The caller already proved this parent belongs to the saved identity.
    /// Enumerate just the directory records, without opening sibling files,
    /// recursing into other folders, or retaining unrelated names.
    pub fn matches(
        &self,
        wanted: &std::collections::BTreeSet<Key>,
    ) -> Option<std::collections::BTreeMap<Key, PathBuf>> {
        let (file, id, _) = inspect(&self.path, true, false).ok()?;
        if self.key != id {
            return None;
        }
        let mut out = std::collections::BTreeMap::new();
        let mut buf = vec![0u64; 8192];
        let bytes = size_of_val(buf.as_slice());
        let mut class = FileIdExtdDirectoryRestartInfo;
        let mut total = 0usize;
        loop {
            // SAFETY: a suitably aligned, initialized allocation. Each record
            // and its UTF-16 tail are checked against the buffer below.
            let ok = unsafe {
                GetFileInformationByHandleEx(
                    file.as_raw_handle(),
                    class,
                    buf.as_mut_ptr().cast(),
                    bytes as u32,
                )
            };
            if ok == 0 {
                return (io::Error::last_os_error().raw_os_error()
                    == Some(ERROR_NO_MORE_FILES as i32))
                .then_some(out);
            }
            class = FileIdExtdDirectoryInfo;
            let mut offset = 0usize;
            loop {
                total += 1;
                if total > 16384 || bytes - offset < size_of::<FILE_ID_EXTD_DIR_INFO>() {
                    return None;
                }
                // SAFETY: at least a full record fits. Read unaligned because
                // the OS determines byte offsets between successive records.
                let start = unsafe { buf.as_ptr().cast::<u8>().add(offset) };
                let record = unsafe { start.cast::<FILE_ID_EXTD_DIR_INFO>().read_unaligned() };
                let step = record.NextEntryOffset as usize;
                let extent = if step == 0 { bytes - offset } else { step };
                let base = offset_of!(FILE_ID_EXTD_DIR_INFO, FileName);
                let len = record.FileNameLength as usize;
                if extent > bytes - offset
                    || !extent.is_multiple_of(2)
                    || !len.is_multiple_of(2)
                    || len > 510
                    || extent < base + len
                {
                    return None;
                }
                let key = Key {
                    volume: id.volume,
                    file: record.FileId.Identifier,
                    created: record.CreationTime as u64,
                };
                if wanted.contains(&key) && plain(record.FileAttributes) {
                    // SAFETY: offset and base are even, and len fits the record.
                    let raw = unsafe {
                        std::slice::from_raw_parts(start.add(base).cast::<u16>(), len / 2)
                    };
                    let name = String::from_utf16(raw).ok()?;
                    if !safe_component(&name) || out.insert(key, self.path.join(name)).is_some() {
                        return None;
                    }
                }
                if step == 0 {
                    break;
                }
                offset += step;
            }
        }
    }
}
