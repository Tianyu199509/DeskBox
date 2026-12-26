//! Only the UI thread's unowned Glide desktop viewports may be repositioned.
//! Explorer provides a read-only boundary. No hooks, ownership or focus changes.
use super::order::{Batch, Frame, Host, Kind, Peer, Session};
use std::{collections::BTreeMap, ptr};
use windows_sys::Win32::{
    Foundation::{HWND, RECT},
    Graphics::Dwm::{DWMWA_CLOAKED, DwmGetWindowAttribute},
    System::Threading::{GetCurrentProcessId, GetCurrentThreadId},
    UI::{Input::KeyboardAndMouse::IsWindowEnabled, WindowsAndMessaging::*},
};

pub(super) const FLAGS: u32 = SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER;

#[derive(Default)]
pub(super) struct Catalog(BTreeMap<String, Option<u64>>);

impl Catalog {
    pub fn add(&mut self, title: String, key: Option<u64>) {
        self.0
            .entry(title)
            .and_modify(|slot| *slot = None)
            .or_insert(key);
    }

    pub fn lookup(&self, title: &str) -> Option<u64> {
        self.0.get(title).copied().flatten()
    }
}

#[derive(Clone, Copy)]
pub(super) struct Facts {
    pub identity: (u32, u32),
    pub root: bool,
    pub owned: bool,
    pub visible: bool,
    pub iconic: bool,
    pub enabled: bool,
    pub cloak: Option<u32>,
}

impl Facts {
    pub fn eligible(self, ui: (u32, u32)) -> bool {
        self.identity == ui
            && self.root
            && !self.owned
            && self.visible
            && !self.iconic
            && self.enabled
            && self.cloak == Some(0)
    }
}

fn identity(hwnd: HWND) -> (u32, u32) {
    let mut pid = 0;
    let thread = unsafe { GetWindowThreadProcessId(hwnd, &mut pid) };
    (pid, thread)
}

fn top(hwnd: HWND) -> bool {
    unsafe { GetWindowLongPtrW(hwnd, GWL_EXSTYLE) as u32 & WS_EX_TOPMOST != 0 }
}

fn host() -> Option<Host> {
    // Only accept the shell's existing icon view. Never create a WorkerW.
    let shell = unsafe { GetShellWindow() };
    if shell.is_null() {
        return None;
    }
    let pid = identity(shell).0;
    if pid == 0 {
        return None;
    }
    let view_class = super::wide("SHELLDLL_DefView");
    let worker_class = super::wide("WorkerW");
    let mut root = shell;
    for _ in 0..32 {
        if identity(root).0 == pid {
            let view =
                unsafe { FindWindowExW(root, ptr::null_mut(), view_class.as_ptr(), ptr::null()) };
            if !view.is_null()
                && identity(view).0 == pid
                && unsafe {
                    GetAncestor(view, GA_ROOT) == root
                        && IsWindowVisible(root) != 0
                        && IsIconic(root) == 0
                }
            {
                return Some(Host {
                    root: root as usize,
                    view: view as usize,
                    top: top(root),
                });
            }
        }
        let prev = if root == shell { ptr::null_mut() } else { root };
        root = unsafe { FindWindowExW(ptr::null_mut(), prev, worker_class.as_ptr(), ptr::null()) };
        if root.is_null() {
            break;
        }
    }
    None
}

// No title, class or process inspection for unrelated windows in the Z order.
unsafe extern "system" fn collect(hwnd: HWND, data: isize) -> i32 {
    // SAFETY: both enumerations are synchronous with exclusive access to the vector.
    let handles = unsafe { &mut *(data as *mut Vec<usize>) };
    handles.push(hwnd as usize);
    1
}

fn sample(catalog: &Catalog) -> Option<Frame> {
    let ui = unsafe { (GetCurrentProcessId(), GetCurrentThreadId()) };
    let mut gui = GUITHREADINFO {
        cbSize: size_of::<GUITHREADINFO>() as u32,
        ..Default::default()
    };
    if unsafe { GetGUIThreadInfo(ui.1, &mut gui) } == 0
        || !gui.hwndCapture.is_null()
        || !gui.hwndMoveSize.is_null()
        || !gui.hwndMenuOwner.is_null()
    {
        return None;
    }
    let mut own = Vec::<usize>::new();
    let mut order = Vec::<usize>::new();
    // SAFETY: collect only copies opaque handles into the supplied local vector.
    unsafe {
        EnumThreadWindows(ui.1, Some(collect), ptr::from_mut(&mut own) as isize);
        if EnumWindows(Some(collect), ptr::from_mut(&mut order) as isize) == 0 {
            return None;
        }
    }
    let mut peers = BTreeMap::new();
    let mut counts = BTreeMap::new();
    for h in own {
        let hwnd = h as HWND;
        if identity(hwnd) != ui {
            continue;
        }
        let mut text = [0u16; 512];
        let len = unsafe { GetWindowTextW(hwnd, text.as_mut_ptr(), text.len() as i32) };
        if len <= 0 || len as usize >= text.len() - 1 {
            continue;
        }
        let Some(key) = catalog.lookup(&String::from_utf16_lossy(&text[..len as usize])) else {
            continue;
        };
        *counts.entry(key).or_insert(0usize) += 1;
        let mut rect = RECT::default();
        let mut cloak = 0u32;
        // SAFETY: both out-parameters point to writable stack storage of the requested type.
        let facts = unsafe {
            Facts {
                identity: identity(hwnd),
                root: GetAncestor(hwnd, GA_ROOT) == hwnd,
                owned: !GetWindow(hwnd, GW_OWNER).is_null(),
                visible: IsWindowVisible(hwnd) != 0,
                iconic: IsIconic(hwnd) != 0,
                enabled: IsWindowEnabled(hwnd) != 0,
                cloak: (DwmGetWindowAttribute(
                    hwnd,
                    DWMWA_CLOAKED as u32,
                    ptr::from_mut(&mut cloak).cast(),
                    size_of::<u32>() as u32,
                ) >= 0)
                    .then_some(cloak),
            }
        };
        let ready = facts.eligible(ui)
            && unsafe { GetWindowRect(hwnd, &mut rect) != 0 }
            && rect.left < rect.right
            && rect.top < rect.bottom;
        peers.insert(
            h,
            Peer {
                key,
                bounds: [rect.left, rect.top, rect.right, rect.bottom],
                top: top(hwnd),
                ready,
            },
        );
    }
    // A viewport may be recreated while its old HWND is still alive.
    peers.retain(|_, p| counts[&p.key] == 1);
    let host = host();
    let mut foreground = unsafe { GetForegroundWindow() } as usize;
    if let Some(h) = host
        && foreground == h.view
    {
        foreground = h.root;
    }
    Some(Frame {
        host,
        foreground,
        order,
        peers,
    })
}

pub(super) fn anchor(kind: Kind, after: usize, above_is_top: bool) -> HWND {
    match kind {
        Kind::Release => HWND_NOTOPMOST,
        Kind::Lift if after == 0 => HWND_TOPMOST,
        Kind::Order if after == 0 || above_is_top => HWND_TOP,
        _ => after as HWND,
    }
}

pub(super) fn can_commit(frame: &Frame, fresh: Option<&Frame>, batch: &Batch) -> bool {
    fresh == Some(frame)
        && !batch.windows.is_empty()
        && (batch.after == 0 || frame.order.contains(&batch.after))
        && batch.windows.iter().all(|h| {
            *h != batch.after
                && frame.order.contains(h)
                && frame.peers.get(h).is_some_and(|p| {
                    p.ready
                        && match batch.kind {
                            Kind::Lift => !p.top && frame.host.is_some_and(|host| host.top),
                            Kind::Order => !p.top && frame.host.is_some_and(|host| !host.top),
                            Kind::Release => p.top,
                        }
                })
        })
}

fn apply(catalog: &Catalog, frame: &Frame, batch: &Batch) -> bool {
    // Discard stale observations, including changes in foreground, shell
    // handle, geometry, visibility or the identities of our viewports.
    if !can_commit(frame, sample(catalog).as_ref(), batch) {
        return false;
    }
    let ui = unsafe { (GetCurrentProcessId(), GetCurrentThreadId()) };
    if !batch.windows.iter().all(|h| identity(*h as HWND) == ui) {
        return false;
    }
    let above_is_top = batch.after != 0 && top(batch.after as HWND);
    if batch.kind == Kind::Lift && batch.after != 0 && !above_is_top {
        return false;
    }
    let mut after = anchor(batch.kind, batch.after, above_is_top);
    // SAFETY: only verified current-thread HWNDs are targets. A foreign HWND
    // may serve as an insertion boundary, never as a window being changed.
    unsafe {
        let mut txn = BeginDeferWindowPos(batch.windows.len() as i32);
        if txn.is_null() {
            return false;
        }
        for &h in &batch.windows {
            txn = DeferWindowPos(txn, h as HWND, after, 0, 0, 0, 0, FLAGS);
            if txn.is_null() {
                return false;
            }
            if batch.kind != Kind::Release {
                after = h as HWND;
            }
        }
        EndDeferWindowPos(txn) != 0
    }
}

pub(super) fn repair(session: &mut Session, catalog: &Catalog) {
    if !catalog.0.values().any(Option::is_some) {
        return;
    }
    // Release temporary lifts, restore the desktop band, then resolve overlap.
    // Each pass needs fresh ranks; another frame can retry a shell transition.
    for _ in 0..3 {
        let Some(f) = sample(catalog) else {
            break;
        };
        let Some(batch) = session.next(&f) else {
            break;
        };
        if !apply(catalog, &f, &batch) {
            break;
        }
        session.applied(&f, &batch);
        if batch.kind == Kind::Release && f.host.is_some_and(|host| host.top) {
            break;
        }
    }
}
