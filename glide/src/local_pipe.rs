//! Single-user Win32 message channel between instances of this executable.
use windows_sys::Win32::{
    Foundation::{CloseHandle, HANDLE, LocalFree},
    Security::{
        Authorization::ConvertSidToStringSidW, GetTokenInformation, TOKEN_QUERY, TOKEN_USER,
        TokenUser,
    },
    System::Threading::{GetCurrentProcess, OpenProcessToken},
};

pub(crate) fn sid() -> Option<String> {
    // SAFETY: this pseudo-handle is valid for the current process.
    process_sid(unsafe { GetCurrentProcess() })
}

fn same_account(local: Option<&str>, peer: Option<&str>) -> bool {
    local.is_some_and(|id| !id.is_empty() && peer == Some(id))
}

fn process_sid(process: HANDLE) -> Option<String> {
    // SAFETY: TOKEN_USER storage is pointer-aligned, the token is closed
    // after reading, and ConvertSidToStringSidW returns a LocalAlloc string.
    unsafe {
        let mut token = std::ptr::null_mut();
        if OpenProcessToken(process, TOKEN_QUERY, &mut token) == 0 {
            return None;
        }
        let mut size = 0;
        let mut buffer = [0usize; 128];
        let ok = GetTokenInformation(
            token,
            TokenUser,
            buffer.as_mut_ptr().cast(),
            std::mem::size_of_val(&buffer) as u32,
            &mut size,
        );
        CloseHandle(token);
        if ok == 0 {
            return None;
        }
        let sid = (*buffer.as_ptr().cast::<TOKEN_USER>()).User.Sid;
        let mut output = std::ptr::null_mut();
        if ConvertSidToStringSidW(sid, &mut output) == 0 || output.is_null() {
            return None;
        }
        let id = windows::core::PCWSTR(output).to_string().ok();
        LocalFree(output.cast());
        id
    }
}

use std::{
    collections::hash_map::DefaultHasher,
    fs::{File, OpenOptions},
    hash::{Hash, Hasher},
    io::{self, Read, Write},
    os::windows::{
        fs::OpenOptionsExt,
        io::{AsRawHandle, FromRawHandle},
    },
    path::Path,
    ptr::{null, null_mut},
    time::{Duration, Instant},
};
use windows_sys::Win32::{
    Foundation::{ERROR_PIPE_CONNECTED, ERROR_PIPE_LISTENING, GetLastError, INVALID_HANDLE_VALUE},
    Security::{
        Authorization::{ConvertStringSecurityDescriptorToSecurityDescriptorW, SDDL_REVISION_1},
        SECURITY_ATTRIBUTES,
    },
    Storage::FileSystem::{
        FILE_FLAG_FIRST_PIPE_INSTANCE, PIPE_ACCESS_DUPLEX, SECURITY_IDENTIFICATION,
        SECURITY_SQOS_PRESENT,
    },
    System::{
        Pipes::*,
        Threading::{OpenProcess, PROCESS_QUERY_LIMITED_INFORMATION, QueryFullProcessImageNameW},
    },
};
const LIMIT: usize = 6 << 20;
pub struct Pipe(File);
fn name(scope: &Path, role: &str) -> String {
    let mut h = DefaultHasher::new();
    (scope, role).hash(&mut h);
    format!(r"\\.\pipe\GlideRust-local-v1-{:016x}", h.finish())
}
fn wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain([0]).collect()
}
impl Pipe {
    pub fn bind(scope: &Path, role: &str) -> io::Result<Self> {
        let path = wide(&name(scope, role));
        let id = sid().ok_or(io::ErrorKind::PermissionDenied)?;
        let descriptor = wide(&format!("D:P(A;;GA;;;{id})"));
        // SAFETY: both strings are null-terminated. The security descriptor remains
        // allocated through CreateNamedPipeW and is released before returning.
        unsafe {
            let mut sd = null_mut();
            if ConvertStringSecurityDescriptorToSecurityDescriptorW(
                descriptor.as_ptr(),
                SDDL_REVISION_1,
                &mut sd,
                null_mut(),
            ) == 0
            {
                return Err(io::Error::last_os_error());
            }
            let acl = SECURITY_ATTRIBUTES {
                nLength: size_of::<SECURITY_ATTRIBUTES>() as u32,
                lpSecurityDescriptor: sd,
                bInheritHandle: 0,
            };
            let handle = CreateNamedPipeW(
                path.as_ptr(),
                PIPE_ACCESS_DUPLEX | FILE_FLAG_FIRST_PIPE_INSTANCE,
                PIPE_NOWAIT | PIPE_REJECT_REMOTE_CLIENTS,
                1,
                65536,
                65536,
                1000,
                &acl,
            );
            let err = io::Error::last_os_error();
            LocalFree(sd);
            if handle == INVALID_HANDLE_VALUE {
                return Err(err);
            }
            Ok(Self(File::from_raw_handle(handle)))
        }
    }
    pub fn connect(scope: &Path, role: &str) -> io::Result<Self> {
        let file = OpenOptions::new()
            .read(true)
            .write(true)
            .custom_flags(SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION)
            .open(name(scope, role))?;
        let this = Self(file);
        this.verify_peer(false)?;
        // SAFETY: the handle is a live duplex pipe, only its wait mode is changed.
        if unsafe { SetNamedPipeHandleState(this.0.as_raw_handle(), &PIPE_NOWAIT, null(), null()) }
            == 0
        {
            return Err(io::Error::last_os_error());
        }
        Ok(this)
    }
    pub fn accepted(&self) -> io::Result<bool> {
        // SAFETY: no pending overlapped IO. PIPE_NOWAIT returns instead of blocking.
        unsafe {
            if ConnectNamedPipe(self.0.as_raw_handle(), null_mut()) == 0 {
                match GetLastError() {
                    ERROR_PIPE_LISTENING => return Ok(false),
                    ERROR_PIPE_CONNECTED => {}
                    _ => return Err(io::Error::last_os_error()),
                }
            }
        }
        self.verify_peer(true)?;
        Ok(true)
    }
    fn verify_peer(&self, server: bool) -> io::Result<()> {
        use std::os::windows::ffi::OsStringExt;
        let mut pid = 0;
        let mut path = vec![0; 32768];
        let mut n = path.len() as u32;
        // SAFETY: kernel supplies the peer PID. Query the image name and
        // account on the same limited process handle, then close it once.
        unsafe {
            let h = self.0.as_raw_handle();
            let ok = if server {
                GetNamedPipeClientProcessId(h, &mut pid)
            } else {
                GetNamedPipeServerProcessId(h, &mut pid)
            };
            if ok == 0 || pid == 0 {
                return Err(io::ErrorKind::PermissionDenied.into());
            }
            let process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid);
            if process.is_null() {
                return Err(io::Error::last_os_error());
            }
            let ok = QueryFullProcessImageNameW(process, 0, path.as_mut_ptr(), &mut n);
            let account = process_sid(process);
            CloseHandle(process);
            if ok == 0 || !same_account(sid().as_deref(), account.as_deref()) {
                return Err(io::ErrorKind::PermissionDenied.into());
            }
        }
        let peer = std::ffi::OsString::from_wide(&path[..n as usize]);
        if Path::new(&peer).canonicalize()? != std::env::current_exe()?.canonicalize()? {
            return Err(io::ErrorKind::PermissionDenied.into());
        }
        Ok(())
    }
    pub fn available(&self) -> io::Result<usize> {
        let mut n = 0;
        // SAFETY: the returned byte count is initialized by the kernel, no data is copied.
        if unsafe {
            PeekNamedPipe(
                self.0.as_raw_handle(),
                null_mut(),
                0,
                null_mut(),
                &mut n,
                null_mut(),
            )
        } == 0
        {
            return Err(io::Error::last_os_error());
        }
        Ok(n as usize)
    }
    fn pause(end: Instant) -> io::Result<()> {
        if Instant::now() >= end {
            return Err(io::ErrorKind::TimedOut.into());
        }
        std::thread::sleep(Duration::from_millis(8));
        Ok(())
    }
    fn read(&mut self, mut buffer: &mut [u8], end: Instant) -> io::Result<()> {
        while !buffer.is_empty() {
            let n = self.available()?.min(buffer.len());
            if n == 0 {
                Self::pause(end)?;
                continue;
            }
            let got = self.0.read(&mut buffer[..n])?;
            if got == 0 {
                return Err(io::ErrorKind::UnexpectedEof.into());
            }
            buffer = &mut buffer[got..];
        }
        Ok(())
    }
    pub fn receive_fixed<const N: usize>(&mut self, timeout: Duration) -> io::Result<[u8; N]> {
        let end = Instant::now() + timeout;
        let mut size = [0; 4];
        self.read(&mut size, end)?;
        if u32::from_le_bytes(size) as usize != N {
            return Err(io::ErrorKind::InvalidData.into());
        }
        let mut data = [0; N];
        self.read(&mut data, end)?;
        Ok(data)
    }

    pub fn receive(&mut self, timeout: Duration) -> io::Result<Vec<u8>> {
        let end = Instant::now() + timeout;
        let mut size = [0; 4];
        self.read(&mut size, end)?;
        let size = u32::from_le_bytes(size) as usize;
        if size > LIMIT {
            return Err(io::ErrorKind::InvalidData.into());
        }
        let mut data = vec![0u8; size];
        self.read(&mut data, end)?;
        Ok(data)
    }
    pub fn send(&mut self, bytes: &[u8]) -> io::Result<()> {
        if bytes.len() > LIMIT {
            return Err(io::ErrorKind::InvalidInput.into());
        }
        let end = Instant::now() + Duration::from_secs(12);
        for mut chunk in [&(bytes.len() as u32).to_le_bytes()[..], bytes] {
            while !chunk.is_empty() {
                match self.0.write(&chunk[..chunk.len().min(32768)])? {
                    0 => Self::pause(end)?,
                    n => chunk = &chunk[n..],
                }
            }
        }
        Ok(())
    }
}
#[test]
fn peer_requires_an_exact_nonempty_account_on_both_ends() {
    let a = Some("test-profile-1");
    let b = Some("test-profile-2");
    assert!(same_account(a, a));
    for (local, peer) in [
        (a, b),
        (b, a),
        (None, None),
        (None, a),
        (a, None),
        (Some(""), Some("")),
    ] {
        assert!(!same_account(local, peer));
    }
}

#[test]
fn private_channel_is_scoped_and_handles_large_messages() {
    let dir = tempfile::tempdir().unwrap();
    let mut server = Pipe::bind(dir.path(), "test").unwrap();
    assert!(Pipe::bind(dir.path(), "test").is_err());
    assert!(!server.accepted().unwrap());
    assert!(Pipe::connect(dir.path(), "other").is_err());
    let mut client = Pipe::connect(dir.path(), "test").unwrap();
    assert!(server.accepted().unwrap());
    let end = Duration::from_secs(4);
    let t = std::thread::spawn(move || {
        let v = server.receive(end).unwrap();
        assert_eq!(v, vec![87; 240000]);
        server.send(b"ok").unwrap();
        assert!(server.receive(end).unwrap().is_empty());
    });
    client.send(&vec![87; 240000]).unwrap();
    assert_eq!(client.receive(end).unwrap(), b"ok");
    client.send(b"").unwrap();
    t.join().unwrap();
}
