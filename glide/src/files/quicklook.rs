//! Passive QuickLook integration matching DeskBox QuickLookPreviewService.
//! Never start QuickLook or probe with an empty connection.
//! PowerToys Peek is separately opt-in and only responds to explicit clicks.
mod peek;
mod peek_windows;

use crate::local_pipe::sid;
use eframe::egui::{Context, PointerButton, Ui};
use peek::{Click, Outcome};
use peek_windows::WindowsPeek;
use std::{
    fs::OpenOptions,
    io::Write,
    os::windows::fs::OpenOptionsExt,
    path::{Path, PathBuf},
    sync::mpsc::{self, Receiver, SyncSender},
};
use windows_sys::Win32::Storage::FileSystem::SECURITY_IDENTIFICATION;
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
    peek: peek::Session,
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
        self.peek.forget();
        self.request(ctx, Message::Toggle(path));
        self.active = (self.active.as_deref() != Some(path)).then(|| path.to_owned());
    }
    pub fn switch(&mut self, ctx: &Context, path: &Path) {
        if self.active.as_deref().is_some_and(|old| old != path) {
            self.request(ctx, Message::Switch(path));
            self.active = Some(path.to_owned());
        }
    }
    /// A plain selection click only. Keyboard navigation still uses switch().
    pub fn switch_clicked(&mut self, ctx: &Context, path: &Path) {
        if self.active.is_some() {
            self.switch(ctx, path);
        } else {
            self.peek
                .click(Click::Switch(path), &mut WindowsPeek::default());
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

impl super::FileView {
    /// Rendering and changing the setting never probe or start any application.
    pub(super) fn peek_menu(&mut self, ui: &mut Ui, path: &Path) {
        ui.menu_button("PowerToys Peek", |ui| {
            let session = &mut self.quicklook.peek;
            let mut enabled = session.enabled();
            if ui.checkbox(&mut enabled, "Разрешить Peek в этом сеансе")
                .on_hover_text("Требуется работающий PowerToys Peek версии 0.96 или новее. Пока просмотр открыт, щелчок по другому файлу передаёт его путь в Peek.")
                .changed()
            {
                session.set_enabled(enabled);
            }
            if !enabled {
                return;
            }
            let click = if !session.is_current(path)
                && ui.button("Показать в Peek").clicked_by(PointerButton::Primary) {
                Click::Toggle(path)
            } else if session.current_path().is_some()
                && ui.button("Закрыть просмотр Peek").clicked_by(PointerButton::Primary) {
                Click::Close
            } else {
                return;
            };
            match session.click(click, &mut WindowsPeek::default()) {
                Outcome::Sent => self.quicklook.active = None,
                Outcome::Builtin => {
                    self.notice.set("Peek недоступен. Открыт встроенный просмотр.");
                    self.show_preview(ui.ctx(), path.to_owned());
                }
                Outcome::Ignored => {}
            }
            ui.close();
        });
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
