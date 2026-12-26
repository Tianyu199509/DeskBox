//! App links only switch pages. No script, filesystem path, parameter or remote content.
use crate::platform::Command;
use eframe::egui::{Context, ViewportId};
use std::{ptr, sync::mpsc::Sender};
use windows_sys::Win32::{
    Foundation::{CloseHandle, WAIT_OBJECT_0},
    System::Threading::*,
};
const ROUTES: [(&str, Command); 5] = [
    ("home", Command::Home),
    ("studio", Command::Studio),
    ("tasks", Command::Tasks),
    ("notes", Command::Notes),
    ("settings", Command::Preferences),
];
fn parse(url: &str) -> Option<usize> {
    let host = url.strip_prefix("glide-rust://")?;
    ROUTES
        .iter()
        .position(|(s, _)| host == *s || host.strip_suffix('/') == Some(*s))
}
pub fn request() -> Option<usize> {
    if crate::testing() {
        return None;
    }
    let mut args = std::env::args_os().skip(1);
    let name = args.next()?;
    if name == "--settings" && args.next().is_none() {
        return parse("glide-rust://settings");
    }
    if name != "--open-link" {
        return None;
    }
    let route = parse(args.next()?.to_str()?)?;
    args.next().is_none().then_some(route)
}
fn name(i: usize) -> Vec<u16> {
    format!("Local\\GlideRust.Link.v3.{}\0", ROUTES[i].0)
        .encode_utf16()
        .collect()
}
pub fn signal() {
    let Some(i) = request() else { return };
    unsafe {
        let event = OpenEventW(EVENT_MODIFY_STATE, 0, name(i).as_ptr());
        if !event.is_null() {
            SetEvent(event);
            CloseHandle(event);
        }
    }
}
pub fn listen(ctx: Context, tx: Sender<Command>) {
    if let Some(i) = request() {
        let _ = tx.send(ROUTES[i].1);
    }
    std::thread::spawn(move || unsafe {
        let events =
            std::array::from_fn::<_, 5, _>(|i| CreateEventW(ptr::null(), 0, 0, name(i).as_ptr()));
        if events.iter().all(|h| !h.is_null()) {
            loop {
                let index =
                    WaitForMultipleObjects(events.len() as u32, events.as_ptr(), 0, INFINITE)
                        .wrapping_sub(WAIT_OBJECT_0) as usize;
                let Some((_, cmd)) = ROUTES.get(index) else {
                    break;
                };
                if tx.send(*cmd).is_err() {
                    break;
                }
                ctx.request_repaint_of(ViewportId::ROOT);
            }
        }
        for h in events {
            if !h.is_null() {
                CloseHandle(h);
            }
        }
    });
}
#[test]
fn limited_navigation() {
    assert_eq!(parse("glide-rust://studio/"), Some(1));
    for s in [
        "deskbox://studio",
        "glide-rust://studio/a",
        "glide-rust://tasks?q=x",
        "glide-rust://home#",
        "glide-rust://studio%20--mcp",
        "file:///tasks",
    ] {
        assert!(parse(s).is_none());
    }
}
