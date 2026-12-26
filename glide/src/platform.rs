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
    UI::{Input::KeyboardAndMouse::*, WindowsAndMessaging::*},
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
    Tasks,
    Notes,
    Studio,
    Reveal,
    Search,
    Clipboard,
    Capture,
    Quit,
    Toggle,
    HotkeyError,
}
pub struct Controls {
    gestures: Arc<std::sync::atomic::AtomicU8>,
    pub rx: Receiver<Command>,
    pub tray: Option<TrayIcon>,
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
    pub fn new(ctx: &Context, testing: bool, keys: [u8; 4]) -> Self {
        let (tx, rx) = mpsc::channel();
        let gestures = Arc::new(std::sync::atomic::AtomicU8::new(0));
        if testing {
            return Self {
                gestures,
                rx,
                tray: None,
            };
        }
        crate::gestures::observe(ctx.clone(), tx.clone(), gestures.clone());
        crate::links::listen(ctx.clone(), tx.clone());
        let tray = build_tray(keys).ok();
        let (c, t) = (ctx.clone(), tx.clone());
        MenuEvent::set_event_handler(Some(Arc::new(move |e| {
            let cmd = match e.id().as_ref() {
                "home" => Command::Home,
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
        let c = ctx.clone();
        // Register on this worker's own message queue to avoid subclassing Explorer or winit.
        std::thread::spawn(move || unsafe {
            let actions = [
                Command::Reveal,
                Command::Search,
                Command::Clipboard,
                Command::Capture,
            ];
            for (ix, number) in keys.into_iter().enumerate() {
                if number != 0
                    && (!(1..=12).contains(&number)
                        || RegisterHotKey(
                            ptr::null_mut(),
                            ix as i32 + 1,
                            MOD_CONTROL | MOD_ALT | MOD_NOREPEAT,
                            u32::from(VK_F1) + u32::from(number) - 1,
                        ) == 0)
                {
                    post(&c, &tx, Command::HotkeyError);
                }
            }
            let mut msg = MSG::default();
            while GetMessageW(&mut msg, ptr::null_mut(), 0, 0) > 0 {
                if msg.message == WM_HOTKEY
                    && let Some(action) = actions.get(msg.wParam.wrapping_sub(1))
                {
                    post(&c, &tx, *action);
                }
            }
        });
        Self { gestures, rx, tray }
    }
}
fn build_tray(keys: [u8; 4]) -> Result<TrayIcon, Box<dyn std::error::Error>> {
    let menu = Menu::new();
    for (id, title, n) in [
        ("home", "Открыть Glide Rust", 0),
        ("search", "Найти", keys[1]),
        ("clips", "Буфер обмена", keys[2]),
        ("capture", "Быстрая запись", keys[3]),
        ("reveal", "Поверх окон", keys[0]),
        ("toggle", "Показать или скрыть панели", 0),
    ] {
        let title = if n == 0 {
            title.into()
        } else {
            format!("{title}    Ctrl+Alt+F{n}")
        };
        menu.append(&MenuItem::with_id(id, title, true, None))?;
    }
    menu.append(&PredefinedMenuItem::separator())?;
    menu.append(&MenuItem::with_id("quit", "Выйти", true, None))?;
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
