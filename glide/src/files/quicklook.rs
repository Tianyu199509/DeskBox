//! Passive QuickLook integration matching DeskBox QuickLookPreviewService.
//! Never start QuickLook or probe with an empty connection.
use eframe::egui::Context;
use std::{
    fs::OpenOptions,
    io::Write,
    os::windows::fs::OpenOptionsExt,
    path::{Path, PathBuf},
    sync::mpsc::{self, Receiver, SyncSender},
};
use windows_sys::Win32::{
    Foundation::{CloseHandle, LocalFree},
    Security::{
        Authorization::ConvertSidToStringSidW, GetTokenInformation, TOKEN_QUERY, TOKEN_USER,
        TokenUser,
    },
    Storage::FileSystem::SECURITY_IDENTIFICATION,
    System::Threading::{GetCurrentProcess, OpenProcessToken},
};

fn sid() -> Option<String> {
    // SAFETY: TOKEN_USER storage is pointer-aligned, the token is closed
    // after reading, and ConvertSidToStringSidW returns a LocalAlloc string.
    unsafe {
        let mut token = std::ptr::null_mut();
        if OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut token) == 0 {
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

#[derive(Clone, Copy)]
enum Message<'a> {
    Toggle(&'a Path),
    Switch(&'a Path),
    Close,
}
impl Message<'_> {
    fn line(self) -> Option<String> {
        let (kind, path) = match self {
            Self::Toggle(path) => ("Toggle", path),
            Self::Switch(path) => ("Switch", path),
            Self::Close => return Some("QuickLook.App.PipeMessages.Close||\r\n".into()),
        };
        let value = path.to_str()?;
        if !path.is_absolute() || value.contains('|') || value.chars().any(char::is_control) {
            return None;
        }
        Some(format!("QuickLook.App.PipeMessages.{kind}|{value}|\r\n"))
    }
}

fn send(line: &str) -> bool {
    if crate::testing() {
        return false;
    }
    let Some(user) = sid() else {
        return false;
    };
    let name = format!(r"\\.\pipe\QuickLook.App.Pipe.{user}");
    for _ in 0..10 {
        match OpenOptions::new()
            .write(true)
            .security_qos_flags(SECURITY_IDENTIFICATION)
            .open(&name)
        {
            Ok(mut pipe) => return pipe.write_all(line.as_bytes()).is_ok(),
            Err(e) if e.raw_os_error() == Some(231) => {
                std::thread::sleep(std::time::Duration::from_millis(60))
            }
            Err(_) => return false,
        }
    }
    false
}

struct Pipe {
    tx: SyncSender<String>,
    failure: Receiver<()>,
}
impl Pipe {
    fn start(ctx: Context) -> Self {
        let (tx, commands) = mpsc::sync_channel::<String>(8);
        let (report, failure) = mpsc::channel();
        std::thread::spawn(move || {
            for line in commands {
                if !send(&line) {
                    let _ = report.send(());
                    ctx.request_repaint_of(eframe::egui::ViewportId::ROOT);
                    break;
                }
            }
        });
        Self { tx, failure }
    }
}

#[derive(Default)]
pub(super) struct Client {
    pipe: Option<Pipe>,
    active: Option<PathBuf>,
    invalid: bool,
}
impl Client {
    fn request(&mut self, ctx: &Context, command: Message<'_>) {
        let Some(line) = command.line() else {
            self.invalid = true;
            return;
        };
        let pipe = self.pipe.get_or_insert_with(|| Pipe::start(ctx.clone()));
        if pipe.tx.try_send(line).is_err() {
            self.invalid = true;
        }
    }
    pub fn toggle(&mut self, ctx: &Context, path: &Path) {
        self.request(ctx, Message::Toggle(path));
        self.active = (self.active.as_deref() != Some(path)).then(|| path.to_owned());
    }
    pub fn switch(&mut self, ctx: &Context, path: &Path) {
        if self.active.as_deref().is_some_and(|old| old != path) {
            self.request(ctx, Message::Switch(path));
            self.active = Some(path.to_owned());
        }
    }
    pub fn close(&mut self, ctx: &Context) {
        if self.active.take().is_some() {
            self.request(ctx, Message::Close);
        }
    }
    pub fn poll(&mut self, notice: &mut super::Notice) {
        if self.invalid
            || self
                .pipe
                .as_ref()
                .is_some_and(|worker| worker.failure.try_recv().is_ok())
        {
            self.pipe = None;
            self.active = None;
            self.invalid = false;
            notice.set("QuickLook недоступен. Запустите его или используйте встроенный просмотр по пробелу.");
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn protocol_preserves_utf8_and_rejects_injected_commands() {
        let path = Path::new(r"C:\Тест\1.txt");
        assert_eq!(
            Message::Toggle(path).line().unwrap(),
            "QuickLook.App.PipeMessages.Toggle|C:\\Тест\\1.txt|\r\n"
        );
        assert_eq!(
            Message::Close.line().unwrap(),
            "QuickLook.App.PipeMessages.Close||\r\n"
        );
        for bad in ["D:\\test|", "D:\\test\r\nx", "relative"] {
            assert!(Message::Switch(Path::new(bad)).line().is_none());
        }
    }
}
