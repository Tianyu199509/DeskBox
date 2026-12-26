use eframe::egui::{Context, IconData, ViewportId};
use std::{
    ptr,
    sync::{
        Arc,
        mpsc::{self, Receiver, Sender},
    },
};
use tray_icon::{
    MouseButton, MouseButtonState, TrayIcon, TrayIconBuilder, TrayIconEvent,
    menu::{Menu, MenuEvent, MenuItem, PredefinedMenuItem},
};
use windows_sys::Win32::{
    Foundation::{CloseHandle, ERROR_ALREADY_EXISTS, GetLastError, HANDLE},
    System::Threading::CreateMutexW,
    UI::WindowsAndMessaging::*,
};

pub const TITLE: &str = "Glide Rust — рабочий стол";
pub fn logo() -> IconData {
    IconData {
        rgba: include_bytes!(concat!(env!("OUT_DIR"), "/logo.rgba")).to_vec(),
        width: 128,
        height: 128,
    }
}

pub struct Instance(HANDLE);
impl Instance {
    pub fn acquire() -> Option<Self> {
        let key: Vec<_> = "Local\\GlideRust.Only.Desktop.v2\0"
            .encode_utf16()
            .collect();
        // Owned for the lifetime of this process. No shared state with DeskBox.
        unsafe {
            let h = CreateMutexW(ptr::null(), 0, key.as_ptr());
            if !h.is_null() && GetLastError() == ERROR_ALREADY_EXISTS {
                CloseHandle(h);
                let title: Vec<_> = TITLE.encode_utf16().chain([0]).collect();
                let w = FindWindowW(ptr::null(), title.as_ptr());
                if !w.is_null() {
                    ShowWindowAsync(w, SW_RESTORE);
                    SetForegroundWindow(w);
                }
                None
            } else {
                Some(Self(h))
            }
        }
    }
}
impl Drop for Instance {
    fn drop(&mut self) {
        if !self.0.is_null() {
            unsafe {
                CloseHandle(self.0);
            }
        }
    }
}

#[derive(Clone, Copy)]
pub enum Command {
    Home,
    Preferences,
    Tasks,
    Notes,
    Studio,
    Reveal,
    Search,
    Clipboard,
    Capture,
    Quit,
    Toggle,
    Registered(crate::hotkeys::Report),
}
pub struct Controls {
    gestures: Arc<std::sync::atomic::AtomicU8>,
    pub rx: Receiver<Command>,
    pub tray: Option<TrayIcon>,
    pub keyboard: Option<crate::hotkeys::Manager>,
}
fn post(ctx: &Context, tx: &Sender<Command>, cmd: Command) {
    if tx.send(cmd).is_ok() {
        ctx.request_repaint_of(ViewportId::ROOT);
    }
}
impl Controls {
    pub fn gestures(&self, ctrl: bool, mouse: bool) {
        self.gestures.store(
            u8::from(ctrl) | (u8::from(mouse) << 1),
            std::sync::atomic::Ordering::Relaxed,
        );
    }
    pub fn new(ctx: &Context, testing: bool, keys: crate::hotkeys::Set) -> Self {
        let (tx, rx) = mpsc::channel();
        let gestures = Arc::new(std::sync::atomic::AtomicU8::new(0));
        if testing {
            return Self {
                gestures,
                rx,
                tray: None,
                keyboard: None,
            };
        }
        crate::gestures::observe(ctx.clone(), tx.clone(), gestures.clone());
        crate::links::listen(ctx.clone(), tx.clone());
        let tray = build_tray(keys).ok();
        let (c, t) = (ctx.clone(), tx.clone());
        MenuEvent::set_event_handler(Some(Arc::new(move |e| {
            let cmd = match e.id().as_ref() {
                "home" => Command::Home,
                "settings" => Command::Preferences,
                "search" => Command::Search,
                "clips" => Command::Clipboard,
                "capture" => Command::Capture,
                "toggle" => Command::Toggle,
                "reveal" => Command::Reveal,
                "quit" => Command::Quit,
                _ => return,
            };
            post(&c, &t, cmd);
        })));
        let (c, t) = (ctx.clone(), tx.clone());
        TrayIconEvent::set_event_handler(Some(move |event| {
            if matches!(
                event,
                TrayIconEvent::Click {
                    button: MouseButton::Left,
                    button_state: MouseButtonState::Up,
                    ..
                }
            ) {
                post(&c, &t, Command::Home);
            }
        }));
        let keyboard = Some(crate::hotkeys::Manager::new(ctx.clone(), tx, keys));
        Self {
            gestures,
            rx,
            tray,
            keyboard,
        }
    }
    pub fn registered(
        &mut self,
        desk: &mut crate::workspace::Desk,
        result: crate::hotkeys::Report,
    ) {
        if let Some(m) = &mut self.keyboard
            && m.report(&mut desk.options, &mut desk.key_editor, result)
            && let Some(tray) = &self.tray
            && let Ok(menu) = tray_menu(result.active)
        {
            tray.set_menu(Some(Box::new(menu)));
        }
    }
}
fn tray_menu(keys: crate::hotkeys::Set) -> Result<Menu, Box<dyn std::error::Error>> {
    let menu = Menu::new();
    for (id, title, n) in [
        ("home", "Открыть Glide Rust", Default::default()),
        ("settings", "Настройки…", Default::default()),
        ("search", "Найти", keys[1]),
        ("clips", "Буфер обмена", keys[2]),
        ("capture", "Быстрая запись", keys[3]),
        ("reveal", "Поверх окон", keys[0]),
        ("toggle", "Показать или скрыть панели", Default::default()),
    ] {
        let title = if n == Default::default() {
            title.into()
        } else {
            format!("{title}    {}", n.label())
        };
        menu.append(&MenuItem::with_id(id, title, true, None))?;
    }
    menu.append(&PredefinedMenuItem::separator())?;
    menu.append(&MenuItem::with_id("quit", "Выйти", true, None))?;
    Ok(menu)
}
fn build_tray(keys: crate::hotkeys::Set) -> Result<TrayIcon, Box<dyn std::error::Error>> {
    let menu = tray_menu(keys)?;
    let icon = tray_icon::Icon::from_rgba(logo().rgba, 128, 128)?;
    Ok(TrayIconBuilder::new()
        .with_tooltip("Glide Rust")
        .with_menu(Box::new(menu))
        .with_menu_on_left_click(false)
        .with_icon(icon)
        .build()?)
}

/// Remember the actual recipient at invocation. Never type into a newly focused application.
#[derive(Clone, Copy, PartialEq, Eq)]
pub struct PasteTarget {
    window: usize,
    field: usize,
    process: u32,
    thread: u32,
}
impl PasteTarget {
    pub fn current() -> Option<Self> {
        if crate::testing() {
            return None;
        }
        unsafe {
            let window = GetForegroundWindow();
            let mut process = 0;
            let thread = GetWindowThreadProcessId(window, &mut process);
            if thread == 0 || process == 0 || process == std::process::id() {
                return None;
            }
            let mut info = GUITHREADINFO {
                cbSize: size_of::<GUITHREADINFO>() as u32,
                ..Default::default()
            };
            if GetGUIThreadInfo(thread, &mut info) == 0 || info.hwndFocus.is_null() {
                return None;
            }
            Some(Self {
                window: window as usize,
                field: info.hwndFocus as usize,
                process,
                thread,
            })
        }
    }
    pub fn paste(self, sequence: u32) -> bool {
        if crate::testing() || sequence == 0 {
            return false;
        }
        // Only paste in response to the explicit Paste command, into the same
        // process, thread and control, when the clipboard is still unchanged.
        unsafe {
            let mut process = 0;
            if GetWindowThreadProcessId(self.window as _, &mut process) != self.thread
                || process != self.process
            {
                return false;
            }
            if SetForegroundWindow(self.window as _) == 0 || Self::current() != Some(self) {
                return false;
            }
            if windows_sys::Win32::System::DataExchange::GetClipboardSequenceNumber() != sequence {
                return false;
            }
            let mut class = [0u16; 96];
            let n = GetClassNameW(self.field as _, class.as_mut_ptr(), class.len() as i32);
            let name = String::from_utf16_lossy(&class[..n.max(0) as usize]).to_ascii_lowercase();
            if name != "edit" && !name.starts_with("richedit") {
                return crate::extras::smart_paste(
                    self.window,
                    self.field,
                    self.process,
                    self.thread,
                    sequence,
                );
            }
            // ES_PASSWORD and ES_READONLY must never receive clipboard data.
            if GetWindowLongW(self.field as _, GWL_STYLE) & (0x20 | 0x800) != 0 {
                return false;
            }
            let mut result = 0;
            SendMessageTimeoutW(
                self.field as _,
                WM_PASTE,
                0,
                0,
                SMTO_ABORTIFHUNG,
                300,
                &mut result,
            ) != 0
        }
    }
}
