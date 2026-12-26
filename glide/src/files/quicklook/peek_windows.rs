//! Click-only, standard-user activation of an already running PowerToys module.
//! SPDX-License-Identifier: GPL-3.0-only
use super::peek::{Adapter, Module, activation_command, local_path};
use std::{
    ffi::OsString,
    os::windows::{
        ffi::{OsStrExt, OsStringExt},
        fs::MetadataExt,
        io::{AsRawHandle, FromRawHandle, OwnedHandle},
    },
    path::{Component, Path, PathBuf},
    ptr::null_mut,
};
use windows_sys::Win32::{
    Foundation::{FILETIME, HANDLE, HWND, WAIT_TIMEOUT},
    Security::{
        GetTokenInformation, TOKEN_ELEVATION, TOKEN_QUERY, TOKEN_STATISTICS, TokenElevation,
        TokenStatistics,
    },
    Storage::FileSystem::{
        FILE_ATTRIBUTE_REPARSE_POINT, GetDriveTypeW, GetFileVersionInfoSizeW, GetFileVersionInfoW,
        VS_FIXEDFILEINFO, VerQueryValueW,
    },
    System::{
        Com::CoTaskMemFree,
        ProcessStatus::K32EnumProcesses,
        Threading::{
            GetCurrentProcess, GetProcessTimes, OpenProcess, OpenProcessToken,
            PROCESS_QUERY_LIMITED_INFORMATION, PROCESS_SYNCHRONIZE, QueryFullProcessImageNameW,
            WaitForSingleObject,
        },
    },
    UI::{
        Shell::{
            FOLDERID_LocalAppData, FOLDERID_ProgramFiles, KF_FLAG_DONT_VERIFY, SHGetKnownFolderPath,
        },
        WindowsAndMessaging::{EnumWindows, GetWindowThreadProcessId, IsWindowVisible},
    },
};

#[derive(Default)]
pub(super) struct WindowsPeek {
    running: Option<(OwnedHandle, PathBuf)>,
}

fn standard_logon(process: HANDLE) -> Option<(i32, u32)> {
    // SAFETY: both outputs have the layout and size required for their token
    // information classes. OwnedHandle releases the query token on every exit.
    unsafe {
        let mut token = null_mut();
        if OpenProcessToken(process, TOKEN_QUERY, &mut token) == 0 {
            return None;
        }
        let token = OwnedHandle::from_raw_handle(token);
        let mut elevated = TOKEN_ELEVATION::default();
        let mut stats = TOKEN_STATISTICS::default();
        let mut size = 0;
        if GetTokenInformation(
            token.as_raw_handle(),
            TokenElevation,
            (&raw mut elevated).cast(),
            size_of_val(&elevated) as u32,
            &mut size,
        ) == 0
            || elevated.TokenIsElevated != 0
            || GetTokenInformation(
                token.as_raw_handle(),
                TokenStatistics,
                (&raw mut stats).cast(),
                size_of_val(&stats) as u32,
                &mut size,
            ) == 0
        {
            return None;
        }
        Some((
            stats.AuthenticationId.HighPart,
            stats.AuthenticationId.LowPart,
        ))
    }
}

fn installed_image(path: &Path, root: &Path) -> bool {
    // The executable directory is also the single entry of the child's PATH.
    if !local_path(path) || path.as_os_str().as_encoded_bytes().contains(&b';') {
        return false;
    }
    path.as_os_str().eq_ignore_ascii_case(
        root.join(r"PowerToys\WinUI3Apps\PowerToys.Peek.UI.exe")
            .as_os_str(),
    )
}

fn install_roots() -> Vec<PathBuf> {
    [FOLDERID_ProgramFiles, FOLDERID_LocalAppData]
        .iter()
        .filter_map(|id| {
            // SAFETY: SHGetKnownFolderPath allocates a NUL-terminated path on success.
            unsafe {
                let mut raw = null_mut();
                if SHGetKnownFolderPath(id, KF_FLAG_DONT_VERIFY as u32, null_mut(), &mut raw) < 0
                    || raw.is_null()
                {
                    return None;
                }
                let mut len = 0;
                while *raw.add(len) != 0 {
                    len += 1;
                }
                let path = OsString::from_wide(std::slice::from_raw_parts(raw, len));
                CoTaskMemFree(raw.cast());
                Some(PathBuf::from(path))
            }
        })
        .collect()
}

fn file_version(info: &VS_FIXEDFILEINFO, size: usize) -> Option<(u16, u16)> {
    if size < size_of_val(info) || info.dwSignature != 0xfeef04bd {
        return None;
    }
    Some((
        (info.dwFileVersionMS >> 16) as u16,
        info.dwFileVersionMS as u16,
    ))
}

fn version(exe: &Path) -> Option<(u16, u16)> {
    let name: Vec<_> = exe.as_os_str().encode_wide().chain([0]).collect();
    // SAFETY: the filename and root query are NUL-terminated. Check that the
    // complete record lies in the version resource before reading it.
    unsafe {
        let size = GetFileVersionInfoSizeW(name.as_ptr(), null_mut());
        if !(1..=4_194_304).contains(&size) {
            return None;
        }
        let mut bytes = vec![0u8; size as usize];
        if GetFileVersionInfoW(name.as_ptr(), 0, size, bytes.as_mut_ptr().cast()) == 0 {
            return None;
        }
        let mut ptr = null_mut();
        let mut len = 0;
        if VerQueryValueW(
            bytes.as_ptr().cast(),
            [92u16, 0].as_ptr(),
            &mut ptr,
            &mut len,
        ) == 0
        {
            return None;
        }
        let offset = (ptr as usize).checked_sub(bytes.as_ptr() as usize)?;
        let record = bytes.get(offset..offset.checked_add(size_of::<VS_FIXEDFILEINFO>())?)?;
        let info = record.as_ptr().cast::<VS_FIXEDFILEINFO>().read_unaligned();
        file_version(&info, len as usize)
    }
}

fn visible(pid: u32) -> bool {
    unsafe extern "system" fn visit(hwnd: HWND, data: isize) -> i32 {
        // SAFETY: EnumWindows calls synchronously with our unique stack pointer.
        unsafe {
            let (pid, found) = &mut *(data as *mut (u32, bool));
            let mut owner = 0;
            GetWindowThreadProcessId(hwnd, &mut owner);
            *found = owner == *pid && IsWindowVisible(hwnd) != 0;
            i32::from(!*found)
        }
    }
    let mut state = (pid, false);
    unsafe { EnumWindows(Some(visit), (&raw mut state) as isize) };
    state.1
}

fn candidates(expected: Option<u32>) -> Vec<u32> {
    if let Some(pid) = expected {
        return vec![pid];
    }
    let mut pids = vec![0u32; 4096];
    let mut bytes = 0;
    // SAFETY: the advertised capacity is in bytes, not process IDs.
    if unsafe {
        K32EnumProcesses(
            pids.as_mut_ptr(),
            size_of_val(pids.as_slice()) as u32,
            &mut bytes,
        )
    } == 0
    {
        return vec![];
    }
    pids.truncate(bytes as usize / size_of::<u32>());
    pids
}

fn process_start(process: &OwnedHandle) -> Option<u64> {
    let mut created = FILETIME::default();
    let [mut exit, mut kernel, mut user] = [FILETIME::default(); 3];
    // SAFETY: the query handle is live, with four disjoint output records.
    if unsafe {
        GetProcessTimes(
            process.as_raw_handle(),
            &mut created,
            &mut exit,
            &mut kernel,
            &mut user,
        )
    } == 0
    {
        return None;
    }
    Some((u64::from(created.dwHighDateTime) << 32) | u64::from(created.dwLowDateTime))
}

fn plain_components(path: &Path, mut check: impl FnMut(&Path) -> bool) -> bool {
    let mut current = PathBuf::new();
    path.components().all(|part| {
        current.push(part);
        match part {
            Component::Prefix(_) | Component::RootDir => true,
            Component::Normal(_) => check(&current),
            _ => false,
        }
    })
}

fn local_item(path: &Path) -> bool {
    if !local_path(path) {
        return false;
    }
    let b = path.as_os_str().as_encoded_bytes();
    // SAFETY: fixed NUL-terminated drive root. Skip remote and unknown drives.
    let drive = [u16::from(b[0]), 58, 92, 0];
    matches!(unsafe { GetDriveTypeW(drive.as_ptr()) }, 2 | 3)
        && plain_components(path, |item| {
            item.symlink_metadata().is_ok_and(|meta| {
                (meta.is_dir() || meta.is_file())
                    && meta.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT == 0
            })
        })
}

impl Adapter for WindowsPeek {
    fn probe(&mut self, expected: Option<u32>) -> Option<Module> {
        self.running = None;
        if crate::testing() {
            return None;
        }
        let logon = standard_logon(unsafe { GetCurrentProcess() })?;
        let roots = install_roots();
        let mut name = vec![0u16; 32768];
        for pid in candidates(expected) {
            // SAFETY: request query and wait rights only. The handle pins the
            // process identity until the final liveness check in activate().
            let process = unsafe {
                let handle = OpenProcess(
                    PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SYNCHRONIZE,
                    0,
                    pid,
                );
                if handle.is_null() {
                    continue;
                }
                OwnedHandle::from_raw_handle(handle)
            };
            let mut n = name.len() as u32;
            if unsafe {
                QueryFullProcessImageNameW(process.as_raw_handle(), 0, name.as_mut_ptr(), &mut n)
            } == 0
            {
                continue;
            }
            let exe = PathBuf::from(OsString::from_wide(&name[..n as usize]));
            if !roots.iter().any(|root| installed_image(&exe, root))
                || standard_logon(process.as_raw_handle()) != Some(logon)
                || !local_item(&exe)
            {
                continue;
            }
            let started = process_start(&process)?;
            let version = version(&exe)?;
            self.running = Some((process, exe));
            return Some(Module {
                pid,
                started,
                version,
                visible: visible(pid),
            });
        }
        None
    }

    fn activate(&mut self, path: &Path) -> bool {
        let Some((process, exe)) = self.running.take() else {
            return false;
        };
        if crate::testing() || !local_item(path) || !local_item(&exe) {
            return false;
        }
        let mut command = activation_command(&exe, path);
        // SAFETY: the still-owned process handle has SYNCHRONIZE access. A
        // signalled handle or a failed query must never cold-start the module.
        (unsafe { WaitForSingleObject(process.as_raw_handle(), 0) == WAIT_TIMEOUT })
            && command.spawn().is_ok()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn fixed_version_requires_a_valid_signature_and_full_record() {
        let mut info = VS_FIXEDFILEINFO {
            dwSignature: 0xfeef04bd,
            dwFileVersionMS: 96,
            ..Default::default()
        };
        assert_eq!(file_version(&info, size_of_val(&info)), Some((0, 96)));
        info.dwFileVersionMS = (1 << 16) | 2;
        assert_eq!(file_version(&info, size_of_val(&info)), Some((1, 2)));
        assert_eq!(file_version(&info, 4), None);
        info.dwSignature = 0;
        assert_eq!(file_version(&info, size_of_val(&info)), None);
    }

    #[test]
    fn only_the_installed_image_matches_without_searching_path() {
        let root = Path::new(r"C:\Program Files");
        for bad in [
            r"PowerToys.Peek.UI.exe",
            r"D:\PowerToys\WinUI3Apps\PowerToys.Peek.UI.exe",
            r"C:\Program Files\PowerToys\WinUI3Apps\PowerToys.Peek.UI.exe.bat",
            r"C:\Program Files\PowerToys\Other\PowerToys.Peek.UI.exe",
        ] {
            assert!(!installed_image(Path::new(bad), root));
        }
        assert!(installed_image(
            Path::new(r"C:\Program Files\PowerToys\WinUI3Apps\PowerToys.Peek.UI.exe"),
            root
        ));
    }

    #[test]
    fn test_profile_cannot_probe_or_launch_peek() {
        let mut adapter = WindowsPeek::default();
        assert!(adapter.probe(None).is_none());
        assert!(!adapter.activate(Path::new(r"C:\fake\file.txt")));
    }

    #[test]
    fn installed_image_rejects_untrusted_root_forms_even_if_the_suffix_matches() {
        for value in [
            r"C:\semi;colon",
            r"relative",
            r"\\server\share",
            r"C:\base\..\redirect",
            r"C:\folder:stream",
        ] {
            let root = Path::new(value);
            let exe = root.join(r"PowerToys\WinUI3Apps\PowerToys.Peek.UI.exe");
            assert!(!installed_image(&exe, root));
        }
    }

    #[test]
    fn stop_before_following_a_redirected_parent() {
        let file = Path::new(r"C:\work\link\remote\file.txt");
        let mut checked = Vec::new();
        assert!(!plain_components(file, |path| {
            checked.push(path.to_owned());
            path != Path::new(r"C:\work\link")
        }));
        assert_eq!(checked, [Path::new(r"C:\work"), Path::new(r"C:\work\link")]);
    }
}
