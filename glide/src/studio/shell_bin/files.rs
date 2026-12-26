// SPDX-License-Identifier: GPL-3.0-only
//! Read-only checks on the selected source. Never open a path inside the bin.
use super::{Failure, Identity, access::private, dos_path, ordinary_volume, valid_attributes};
use std::{
    fs::{self, File},
    io,
    os::windows::{
        fs::OpenOptionsExt,
        io::{AsRawHandle, FromRawHandle},
    },
    path::{Component, Path, PathBuf},
    ptr,
};
use windows_sys::Win32::{
    Foundation::{
        ERROR_FILE_NOT_FOUND, ERROR_PATH_NOT_FOUND, ERROR_SUCCESS, INVALID_HANDLE_VALUE, S_OK,
    },
    Storage::FileSystem::{
        BY_HANDLE_FILE_INFORMATION, FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT,
        FILE_READ_ATTRIBUTES, FILE_SHARE_DELETE, FILE_SHARE_READ, FILE_SHARE_WRITE, GetDriveTypeW,
        GetFileInformationByHandle, GetFinalPathNameByHandleW, GetVolumeInformationW,
        GetVolumeNameForVolumeMountPointW, QueryDosDeviceW, ReOpenFile,
    },
    System::Registry::{HKEY_CURRENT_USER, RRF_RT_REG_DWORD, RegGetValueW},
    UI::Shell::{SHQUERYRBINFO, SHQueryRecycleBinW},
};

type Result<T> = std::result::Result<T, Failure>;
const BLOCK: Failure = Failure::Blocked;
fn wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain([0]).collect()
}
fn string(buf: &[u16]) -> Result<String> {
    let n = buf.iter().position(|&x| x == 0).ok_or(BLOCK)?;
    String::from_utf16(&buf[..n]).map_err(|_| BLOCK)
}
fn no_permanent_policy(key: &str) -> bool {
    let mut value = 0u32;
    let mut len = size_of::<u32>() as u32;
    // SAFETY: NUL terminated subkey and value. Only a single DWORD may be read.
    let status = unsafe {
        RegGetValueW(
            HKEY_CURRENT_USER,
            wide(key).as_ptr(),
            wide("NukeOnDelete").as_ptr(),
            RRF_RT_REG_DWORD,
            ptr::null_mut(),
            (&mut value as *mut u32).cast(),
            &mut len,
        )
    };
    match status {
        ERROR_FILE_NOT_FOUND | ERROR_PATH_NOT_FOUND => true,
        ERROR_SUCCESS => len == 4 && value == 0,
        _ => false,
    }
}

fn local_volume(path: &str, moving: bool) -> Result<u32> {
    if cfg!(test) || crate::testing() {
        return Err(BLOCK);
    }
    let prefix = path
        .get(..3)
        .filter(|s| s.as_bytes()[0].is_ascii_alphabetic() && s.ends_with(":\\"))
        .ok_or(BLOCK)?;
    let root = wide(prefix);
    let mut device = [0u16; 1024];
    let mut fs = [0u16; 32];
    let mut vol = [0u16; 64];
    let mut serial = 0u32;
    // SAFETY: all buffers and the serial out parameter are live through
    // these synchronous calls. Never probe a remote or substituted device.
    unsafe {
        if QueryDosDeviceW(
            wide(&prefix[..2]).as_ptr(),
            device.as_mut_ptr(),
            device.len() as u32,
        ) == 0
        {
            return Err(BLOCK);
        }
        let target = string(&device)?;
        if !super::local_device(&target) {
            return Err(BLOCK);
        }
        let kind = GetDriveTypeW(root.as_ptr());
        if kind != 3
            || GetVolumeInformationW(
                root.as_ptr(),
                ptr::null_mut(),
                0,
                &mut serial,
                ptr::null_mut(),
                ptr::null_mut(),
                fs.as_mut_ptr(),
                fs.len() as u32,
            ) == 0
            || serial == 0
            || !ordinary_volume(&target, &string(&fs)?, kind)
        {
            return Err(BLOCK);
        }
        if !moving {
            return Ok(serial);
        }
        if GetVolumeNameForVolumeMountPointW(root.as_ptr(), vol.as_mut_ptr(), vol.len() as u32) == 0
        {
            return Err(BLOCK);
        }
        let mut info = SHQUERYRBINFO {
            cbSize: size_of::<SHQUERYRBINFO>() as u32,
            i64Size: 0,
            i64NumItems: -1,
        };
        if SHQueryRecycleBinW(root.as_ptr(), &mut info) != S_OK || info.i64NumItems < 0 {
            return Err(BLOCK);
        }
    }
    let volume = string(&vol)?;
    let token = volume
        .strip_prefix(r"\\?\Volume")
        .and_then(|s| s.strip_suffix('\\'))
        .filter(|s| s.starts_with('{') && s.ends_with('}') && s.len() == 38)
        .ok_or(BLOCK)?;
    const KEY: &str = r"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket";
    if !no_permanent_policy(KEY) || !no_permanent_policy(&format!(r"{KEY}\Volume\{token}")) {
        return Err(BLOCK);
    }
    Ok(serial)
}

fn halves(high: u32, low: u32) -> u64 {
    (u64::from(high) << 32) | u64::from(low)
}
fn identity(file: &File, parent: Option<u64>) -> Result<Identity> {
    let mut info = BY_HANDLE_FILE_INFORMATION::default();
    // SAFETY: the File owns the live handle and info is an exclusive output.
    if unsafe { GetFileInformationByHandle(file.as_raw_handle(), &mut info) } == 0
        || !valid_attributes(info.dwFileAttributes, info.nNumberOfLinks, parent.is_none())
    {
        return Err(BLOCK);
    }
    let id = halves(info.nFileIndexHigh, info.nFileIndexLow);
    if id == 0 {
        return Err(BLOCK);
    }
    Ok(Identity {
        volume: info.dwVolumeSerialNumber,
        parent: parent.unwrap_or(0),
        file: id,
        created: halves(
            info.ftCreationTime.dwHighDateTime,
            info.ftCreationTime.dwLowDateTime,
        ),
        modified: halves(
            info.ftLastWriteTime.dwHighDateTime,
            info.ftLastWriteTime.dwLowDateTime,
        ),
        length: halves(info.nFileSizeHigh, info.nFileSizeLow),
    })
}
pub(super) fn final_name(file: &File) -> Result<String> {
    let mut name = vec![0u16; 32768];
    // SAFETY: name has space for the reported length including the NUL.
    let n = unsafe {
        GetFinalPathNameByHandleW(
            file.as_raw_handle(),
            name.as_mut_ptr(),
            name.len() as u32,
            0,
        )
    } as usize;
    if n == 0 || n >= name.len() {
        return Err(BLOCK);
    }
    let name = String::from_utf16(&name[..n]).map_err(|_| BLOCK)?;
    Ok(dos_path(&name).to_owned())
}
fn read_sharing(retained: bool) -> u32 {
    FILE_SHARE_READ | FILE_SHARE_DELETE | if retained { FILE_SHARE_WRITE } else { 0 }
}

#[test]
fn receipt_cannot_keep_a_manually_restored_file_write_locked() {
    assert_eq!(read_sharing(false), FILE_SHARE_READ | FILE_SHARE_DELETE);
    assert_eq!(
        read_sharing(true),
        FILE_SHARE_READ | FILE_SHARE_DELETE | FILE_SHARE_WRITE
    );
}
fn open(path: &Path, dir: bool) -> Result<File> {
    let (flags, share) = if dir {
        (
            FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_BACKUP_SEMANTICS,
            FILE_SHARE_READ | FILE_SHARE_WRITE,
        )
    } else {
        // Keep a read lease on the exact file; Explorer must be allowed to
        // rename it. A writer already present disqualifies the operation.
        (FILE_FLAG_OPEN_REPARSE_POINT, read_sharing(false))
    };
    File::options()
        .read(true)
        .share_mode(share)
        .custom_flags(flags)
        .open(path)
        .map_err(|_| BLOCK)
}

pub(super) struct Parents {
    locks: Vec<File>,
    id: u64,
    volume: u32,
}
impl Parents {
    fn private(&self) -> bool {
        self.locks.last().is_some_and(private)
    }
    fn lock(path: &str, moving: bool) -> Result<Self> {
        let volume = local_volume(path, moving)?;
        let parent = Path::new(path).parent().ok_or(BLOCK)?;
        let mut base = PathBuf::new();
        let mut locks = Vec::new();
        let mut id = 0;
        for part in parent.components() {
            base.push(part);
            match part {
                Component::RootDir | Component::Prefix(_) => continue,
                Component::Normal(_) => {}
                _ => return Err(BLOCK),
            }
            let handle = open(&base, true)?;
            let info = identity(&handle, None)?;
            if info.volume != volume || base.to_str().ok_or(BLOCK)? != final_name(&handle)? {
                return Err(BLOCK);
            }
            id = info.file;
            locks.push(handle);
        }
        // Never act on entries at a volume root.
        if id == 0 || base != parent {
            return Err(BLOCK);
        }
        Ok(Self { locks, id, volume })
    }
    pub(super) fn vacant(path: &str, id: Identity) -> Result<Self> {
        let parents = Self::lock(path, false)?;
        if parents.id != id.parent || parents.volume != id.volume || !parents.private() {
            return Err(BLOCK);
        }
        match fs::symlink_metadata(path) {
            Err(e) if e.kind() == io::ErrorKind::NotFound => Ok(parents),
            _ => Err(BLOCK),
        }
    }
}

pub(in crate::studio) struct Lease {
    parents: Parents,
    file: File,
}
impl Lease {
    pub(super) fn private(&self) -> bool {
        self.parents.private() && private(&self.file)
    }
    pub(super) fn witness(&self, path: &str, id: Identity) -> Result<File> {
        // Keep only an attributes-only, share-all handle after the operation.
        // Acquire it from the *original handle*, before any Shell mutation.
        // A subsequent manual restore must not leave the user's file locked.
        // SAFETY: ReOpenFile borrows our live handle and transfers ownership
        // of a distinct handle on success.
        let handle = unsafe {
            ReOpenFile(
                self.file.as_raw_handle(),
                FILE_READ_ATTRIBUTES,
                read_sharing(true),
                FILE_FLAG_OPEN_REPARSE_POINT,
            )
        };
        if handle == INVALID_HANDLE_VALUE || handle.is_null() {
            return Err(BLOCK);
        }
        let witness = unsafe { File::from_raw_handle(handle) };
        if still_same(&witness, id)? != path {
            return Err(BLOCK);
        }
        Ok(witness)
    }
    pub(super) fn lock(path: &str, moving: bool) -> Result<(Identity, Self)> {
        let parents = Parents::lock(path, moving)?;
        let file = open(Path::new(path), false)?;
        let id = identity(&file, Some(parents.id))?;
        if id.volume != parents.volume || final_name(&file)? != path {
            return Err(BLOCK);
        }
        Ok((id, Self { parents, file }))
    }
    pub(super) fn current(&self, path: &str, id: Identity) -> Result<()> {
        if identity(&self.file, Some(id.parent))? != id || final_name(&self.file)? != path {
            return Err(BLOCK);
        }
        Ok(())
    }
}
pub(super) fn still_same(file: &File, id: Identity) -> Result<String> {
    if identity(file, Some(id.parent))? != id {
        return Err(BLOCK);
    }
    final_name(file)
}
