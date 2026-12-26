//! Windows ZIP restore transaction. No path-based deletion, recursion, or
//! replacement. Only handles returned by successful create-new calls can
//! enter the rollback set. Keep both data streams locked until save.
use super::{Files, safe};
use sha2::{Digest, Sha256};
use std::{
    fs::File,
    io::{self, Seek, Write},
    os::windows::io::{AsRawHandle, FromRawHandle},
    path::{Path, PathBuf},
    ptr,
};
use windows_sys::{
    Wdk::{
        Foundation::OBJECT_ATTRIBUTES,
        Storage::FileSystem::{
            FILE_CREATE, FILE_DIRECTORY_FILE, FILE_NON_DIRECTORY_FILE, FILE_OPEN_REPARSE_POINT,
            FILE_SYNCHRONOUS_IO_NONALERT, NtCreateFile,
        },
    },
    Win32::{
        Foundation::{
            ERROR_HANDLE_EOF, OBJ_CASE_INSENSITIVE, OBJ_DONT_REPARSE, STATUS_OBJECT_NAME_COLLISION,
            STATUS_SUCCESS, UNICODE_STRING,
        },
        Security::Cryptography::{BCRYPT_USE_SYSTEM_PREFERRED_RNG, BCryptGenRandom},
        Storage::FileSystem::{
            BY_HANDLE_FILE_INFORMATION, DELETE, FILE_ATTRIBUTE_DIRECTORY, FILE_ATTRIBUTE_NORMAL,
            FILE_ATTRIBUTE_OFFLINE, FILE_ATTRIBUTE_REPARSE_POINT, FILE_DISPOSITION_INFO,
            FILE_GENERIC_READ, FILE_GENERIC_WRITE, FILE_SHARE_DELETE, FILE_SHARE_READ,
            FILE_STREAM_INFO, FILE_TRAVERSE, FileDispositionInfo, FileStreamInfo,
            GetFileInformationByHandle, GetFileInformationByHandleEx, SetFileInformationByHandle,
        },
        System::IO::IO_STATUS_BLOCK,
    },
};

const ZONE: &[u8] = b"[ZoneTransfer]\r\nZoneId=3\r\n";
const BLOCKED: &str = "Не удалось безопасно создать папку вложений.";
const REJECTED: &str =
    "Не удалось создать или проверить вложение. Проверьте права доступа и свободное место.";
const NO_ZONE: &str = "Не удалось сохранить метку зоны безопасности для вложения.";
const BASE62: &[u8] = b"0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";

#[derive(Clone, Copy)]
enum Kind {
    Directory,
    Data,
    Zone,
}
impl Kind {
    fn error(self) -> &'static str {
        match self {
            Self::Directory => BLOCKED,
            Self::Data => REJECTED,
            Self::Zone => NO_ZONE,
        }
    }
}

/// One component relative to an already open directory. In particular
/// CreateDirectory followed by a second, path-based open would let another
/// process substitute an existing directory before we captured its handle.
fn create(parent: &File, component: &str, kind: Kind) -> Result<Option<File>, String> {
    let (name, access, share, ty) = match kind {
        Kind::Directory
            if component
                .strip_prefix("restore-")
                .is_some_and(|s| s.len() == 6 && s.bytes().all(|c| c.is_ascii_alphanumeric())) =>
        {
            (
                component.to_owned(),
                FILE_GENERIC_READ | FILE_TRAVERSE | DELETE,
                FILE_SHARE_READ,
                FILE_DIRECTORY_FILE,
            )
        }
        Kind::Data if safe(component) => (
            component.to_owned(),
            FILE_GENERIC_READ | FILE_GENERIC_WRITE | DELETE,
            0,
            FILE_NON_DIRECTORY_FILE,
        ),
        Kind::Zone if safe(component) => (
            format!("{component}:Zone.Identifier"),
            FILE_GENERIC_READ | FILE_GENERIC_WRITE,
            FILE_SHARE_DELETE,
            FILE_NON_DIRECTORY_FILE,
        ),
        _ => return Err(kind.error().into()),
    };
    let mut wide: Vec<_> = name.encode_utf16().collect();
    let len = u16::try_from(size_of_val(wide.as_slice())).map_err(|_| kind.error())?;
    let object_name = UNICODE_STRING {
        Length: len,
        MaximumLength: len,
        Buffer: wide.as_mut_ptr(),
    };
    let attrs = OBJECT_ATTRIBUTES {
        Length: size_of::<OBJECT_ATTRIBUTES>() as u32,
        RootDirectory: parent.as_raw_handle(),
        ObjectName: &object_name,
        Attributes: OBJ_CASE_INSENSITIVE | OBJ_DONT_REPARSE,
        ..Default::default()
    };
    let mut handle = ptr::null_mut();
    let mut io = IO_STATUS_BLOCK::default();
    // SAFETY: all inputs and outputs, including the counted UTF-16 name, stay
    // live for this synchronous call. FILE_CREATE fails if a name exists.
    // No backup privilege, security override or inherited handle is used.
    let status = unsafe {
        NtCreateFile(
            &mut handle,
            access,
            &attrs,
            &mut io,
            ptr::null(),
            FILE_ATTRIBUTE_NORMAL,
            share,
            FILE_CREATE,
            ty | FILE_OPEN_REPARSE_POINT | FILE_SYNCHRONOUS_IO_NONALERT,
            ptr::null(),
            0,
        )
    };
    if status == STATUS_OBJECT_NAME_COLLISION {
        return Ok(None);
    }
    if status != STATUS_SUCCESS || handle.is_null() {
        return Err(format!("{} (0x{:08X})", kind.error(), status));
    }
    // SAFETY: NtCreateFile succeeded and returned a new, owned handle.
    Ok(Some(unsafe { File::from_raw_handle(handle) }))
}

fn plain(file: &File, directory: bool) -> bool {
    let mut info = BY_HANDLE_FILE_INFORMATION::default();
    // SAFETY: borrowed handle, writable output with the API's exact type.
    let ok = unsafe { GetFileInformationByHandle(file.as_raw_handle(), &mut info) };
    ok != 0
        && (info.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY != 0) == directory
        && info.dwFileAttributes & (FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_OFFLINE) == 0
        && (directory || info.nNumberOfLinks == 1)
}

fn no_streams(directory: bool, code: Option<i32>) -> bool {
    directory && code == Some(ERROR_HANDLE_EOF as i32)
}

// NTFS sharing checks apply per data stream. Another process can still add
// an unrelated named stream while the main file and zone remain exclusive.
// Reject unknown streams, duplicate names and ambiguous or oversized lists.
fn streams(file: &File, directory: bool, own_zone: bool) -> bool {
    #[repr(align(8))]
    struct Buffer([u8; 1024]);
    let mut buffer = Buffer([0; 1024]);
    // SAFETY: aligned, initialized writable buffer, live handle. All lengths
    // and offsets in the variable sized OS records are checked below.
    let ok = unsafe {
        GetFileInformationByHandleEx(
            file.as_raw_handle(),
            FileStreamInfo,
            buffer.0.as_mut_ptr().cast(),
            buffer.0.len() as u32,
        )
    };
    if ok == 0 {
        return no_streams(directory, io::Error::last_os_error().raw_os_error());
    }
    let mut rest = buffer.0.as_slice();
    let prefix = std::mem::offset_of!(FILE_STREAM_INFO, StreamName);
    let mut data = false;
    let mut zone = false;
    while rest.len() >= prefix {
        let next = u32::from_ne_bytes(rest[0..4].try_into().unwrap()) as usize;
        let size = u32::from_ne_bytes(rest[4..8].try_into().unwrap()) as usize;
        if size > rest.len() - prefix || !size.is_multiple_of(2) {
            return false;
        }
        let name = &rest[prefix..prefix + size];
        let is = |text: &str| {
            name.as_chunks::<2>()
                .0
                .iter()
                .map(|p| u16::from_ne_bytes(*p))
                .eq(text.encode_utf16())
        };
        if directory {
            return size == 0 && next == 0;
        } else if !data && is("::$DATA") {
            data = true
        } else if own_zone && !zone && is(":Zone.Identifier:$DATA") {
            zone = true
        } else {
            return false;
        }
        if next == 0 {
            return data && zone == own_zone;
        }
        if next < prefix + size || next > rest.len() {
            return false;
        }
        rest = &rest[next..];
    }
    false
}

/// Mark only the object captured by create-new for removal on close.
/// Windows refuses this operation for nonempty directories.
fn discard(file: File, directory: bool, own_zone: bool) -> bool {
    if !plain(&file, directory) || !streams(&file, directory, own_zone) {
        return false;
    }
    let flags = FILE_DISPOSITION_INFO { DeleteFile: true };
    // SAFETY: the live, originally owned handle has DELETE access. No name
    // is looked up, and no POSIX or ignore-readonly flags are used.
    unsafe {
        SetFileInformationByHandle(
            file.as_raw_handle(),
            FileDispositionInfo,
            (&flags as *const FILE_DISPOSITION_INFO).cast(),
            size_of::<FILE_DISPOSITION_INFO>() as u32,
        ) != 0
    }
}

fn write_verified(mut file: &File, data: &[u8]) -> io::Result<()> {
    file.write_all(data)?;
    file.sync_all()?;
    file.rewind()?;
    let mut hash = Sha256::new();
    if io::copy(&mut file, &mut hash)? != data.len() as u64
        || hash.finalize() != Sha256::digest(data)
    {
        return Err(io::Error::other("Запись не прошла проверку"));
    }
    Ok(())
}

pub(super) struct Pending {
    path: PathBuf,
    dir: Option<File>,
    payloads: Vec<File>,
    zones: Vec<File>,
}
impl Pending {
    pub fn new(parent: &File, home: &Path) -> Result<Self, String> {
        for _ in 0..16 {
            let mut random = [0u8; 6];
            // SAFETY: exactly six writable bytes. The nonce keeps names
            // distinct. Ownership derives only from FILE_CREATE success.
            if unsafe {
                BCryptGenRandom(
                    ptr::null_mut(),
                    random.as_mut_ptr(),
                    random.len() as u32,
                    BCRYPT_USE_SYSTEM_PREFERRED_RNG,
                )
            } != 0
            {
                return Err(BLOCKED.into());
            }
            let suffix: String = random
                .iter()
                .map(|&b| char::from(BASE62[b as usize % BASE62.len()]))
                .collect();
            let component = format!("restore-{suffix}");
            if let Some(dir) = create(parent, &component, Kind::Directory)? {
                return Ok(Self {
                    path: home.join(component),
                    dir: Some(dir),
                    payloads: vec![],
                    zones: vec![],
                });
            }
        }
        Err(BLOCKED.into())
    }

    pub fn write(&mut self, files: &Files) -> Result<&Path, String> {
        self.write_with_zone(files, |zone| write_verified(zone, ZONE))
    }

    fn write_with_zone(
        &mut self,
        files: &Files,
        mut write_zone: impl FnMut(&File) -> io::Result<()>,
    ) -> Result<&Path, String> {
        let dir = self
            .dir
            .as_ref()
            .filter(|d| plain(d, true))
            .ok_or(BLOCKED)?;
        for (name, data) in files.iter() {
            let file = create(dir, name, Kind::Data)?.ok_or(REJECTED)?;
            self.payloads.push(file);
            let f = self.payloads.last().ok_or(REJECTED)?;
            if !plain(f, false) {
                return Err(REJECTED.into());
            }
            let zone = create(dir, name, Kind::Zone)?.ok_or(NO_ZONE)?;
            // A partial write already belongs to this transaction.
            self.zones.push(zone);
            write_zone(self.zones.last().ok_or(NO_ZONE)?).map_err(|_| NO_ZONE)?;
            write_verified(f, data).map_err(|_| REJECTED)?;
        }
        Ok(&self.path)
    }
    pub fn keep(mut self) {
        self.dir.take();
    }
    pub fn abort(mut self, mut cause: String) -> String {
        if !self.rollback() {
            cause.push_str(&format!(
                " Не удалось полностью очистить папку «{}». Проверьте оставшиеся в ней файлы.",
                self.path.display()
            ));
        }
        cause
    }
    fn rollback(&mut self) -> bool {
        let Some(dir) = self.dir.take() else {
            return true;
        };
        let mut complete = true;
        for (index, owned) in self.payloads.drain(..).enumerate() {
            complete &= discard(owned, false, index < self.zones.len());
        }
        self.zones.clear();
        discard(dir, true, false) && complete
    }
}
impl Drop for Pending {
    fn drop(&mut self) {
        let _ = self.rollback();
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn failed_zone_write_still_discards_the_just_created_stream() {
        let root = tempfile::tempdir().unwrap();
        let home = root.path().join("attachments");
        let locks = super::super::replay::guard_home(root.path()).unwrap();
        let mut pending = Pending::new(locks.last().unwrap(), &home).unwrap();
        let dir = pending.path.clone();
        let files: Files = vec![("000-данные.txt".into(), b"content".to_vec())].into();
        let mut called = false;
        let msg = pending
            .write_with_zone(&files, |mut f| {
                f.write_all(b"partial zone").unwrap();
                called = true;
                Err(io::Error::other("synthetic write failure"))
            })
            .unwrap_err();
        assert!(called);
        assert_eq!(msg, NO_ZONE);
        let reason = pending.abort(msg);
        assert!(!dir.exists(), "{reason}");
    }

    #[test]
    fn errors_enumerating_named_streams_never_authorize_cleanup() {
        use windows_sys::Win32::Foundation::{
            ERROR_ACCESS_DENIED, ERROR_INVALID_PARAMETER, ERROR_MORE_DATA, ERROR_NOT_SUPPORTED,
        };
        for code in [
            ERROR_MORE_DATA,
            ERROR_NOT_SUPPORTED,
            ERROR_INVALID_PARAMETER,
            ERROR_ACCESS_DENIED,
        ] {
            assert!(!no_streams(true, Some(code as i32)));
            assert!(!no_streams(false, Some(code as i32)));
        }
        assert!(!no_streams(false, Some(ERROR_HANDLE_EOF as i32)));
        assert!(!no_streams(true, None));
    }
}
