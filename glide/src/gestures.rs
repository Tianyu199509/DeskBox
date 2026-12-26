//! Optional shortcuts. No global hook, desktop subclassing, keystroke log or input injection.
use crate::platform::Command;
use eframe::egui::{Context, ViewportId};
use std::{
    sync::{
        Arc,
        atomic::{AtomicU8, Ordering},
        mpsc::Sender,
    },
    time::{Duration, Instant},
};
use windows_sys::Win32::{
    Foundation::{HWND, POINT},
    UI::{Input::KeyboardAndMouse::*, WindowsAndMessaging::*},
};
#[derive(Default)]
struct Pair(Option<(Instant, i32, i32)>);
impl Pair {
    fn press(&mut self, now: Instant, x: i32, y: i32, delay: Duration) -> bool {
        if let Some((t, a, b)) = self.0.take()
            && now.saturating_duration_since(t) <= delay
            && a.abs_diff(x) <= 4
            && b.abs_diff(y) <= 4
        {
            return true;
        }
        self.0 = Some((now, x, y));
        false
    }
}
fn class(h: HWND) -> String {
    let mut buf = [0; 64];
    let n = unsafe { GetClassNameW(h, buf.as_mut_ptr(), 64) };
    String::from_utf16_lossy(&buf[..n as usize])
}
fn empty_desktop(p: POINT) -> bool {
    use windows::Win32::{System::Com::*, UI::Accessibility::*};
    unsafe {
        let h = WindowFromPoint(p);
        if class(h) != "SysListView32"
            || class(GetParent(h)) != "SHELLDLL_DefView"
            || !matches!(
                class(GetAncestor(h, GA_ROOT)).as_str(),
                "Progman" | "WorkerW"
            )
        {
            return false;
        }
        let Ok(uia) =
            CoCreateInstance::<_, IUIAutomation>(&CUIAutomation, None, CLSCTX_INPROC_SERVER)
        else {
            return false;
        };
        uia.ElementFromPoint(windows::Win32::Foundation::POINT { x: p.x, y: p.y })
            .and_then(|e| e.CurrentControlType())
            .is_ok_and(|id| id == UIA_ListControlTypeId)
    }
}
pub fn observe(ctx: Context, tx: Sender<Command>, active: Arc<AtomicU8>) {
    std::thread::spawn(move || {
        use windows::Win32::System::Com::*;
        let com = unsafe { CoInitializeEx(None, COINIT_MULTITHREADED) }.is_ok();
        let (mut ctrl, mut mouse) = (Pair::default(), Pair::default());
        let mut down = [false; 2];
        let mut prev = 0;
        let send = |command| {
            let _ = tx.send(command);
            ctx.request_repaint_of(ViewportId::ROOT);
        };
        loop {
            let mode = active.load(Ordering::Relaxed);
            if mode != prev {
                ctrl.0 = None;
                mouse.0 = None;
                down = [false; 2];
                prev = mode;
            }
            if mode == 0 {
                std::thread::sleep(Duration::from_millis(500));
                continue;
            }
            let key = |v: u16| unsafe { GetAsyncKeyState(i32::from(v)) < 0 };
            let now = Instant::now();
            if mode & 1 != 0 {
                let pressed = key(VK_CONTROL);
                if pressed
                    && !down[0]
                    && !key(VK_MENU)
                    && !key(VK_SHIFT)
                    && ctrl.press(now, 0, 0, Duration::from_millis(385))
                {
                    send(Command::Search);
                }
                down[0] = pressed;
            }
            if mode & 2 != 0 && com {
                let pressed = key(if unsafe { GetSystemMetrics(SM_SWAPBUTTON) } == 0 {
                    VK_LBUTTON
                } else {
                    VK_RBUTTON
                });
                if pressed && !down[1] {
                    let mut p = POINT::default();
                    if unsafe { GetCursorPos(&mut p) } != 0 && empty_desktop(p) {
                        if mouse.press(
                            now,
                            p.x,
                            p.y,
                            Duration::from_millis(unsafe { GetDoubleClickTime() } as u64),
                        ) {
                            send(Command::Toggle);
                        }
                    } else {
                        mouse.0 = None;
                    }
                }
                down[1] = pressed;
            }
            std::thread::sleep(Duration::from_millis(16));
        }
    });
}
#[test]
fn timing_and_distance() {
    let mut p = Pair::default();
    let t = Instant::now();
    let d = Duration::from_millis(300);
    assert!(!p.press(t, 1, 1, d));
    assert!(!p.press(t + d + d, 1, 1, d));
    assert!(!p.press(t + d + d, 10, 2, d));
    assert!(p.press(t + d + d + d, 11, 2, d));
    assert!(p.0.is_none());
}
