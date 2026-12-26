//! Page navigation and opaque, single-use task actions. No paths or remote content.
use crate::platform::Command;
use eframe::egui::{Context, ViewportId};
use std::{ptr, sync::mpsc::Sender};
use windows_sys::Win32::{
    Foundation::{CloseHandle, WAIT_OBJECT_0},
    System::Threading::*,
};
pub(crate) const APP_ID: &str = "Falmz.GlideRust.Desktop";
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
#[derive(Debug, PartialEq, Eq, Clone, Copy)]
enum Request {
    Page(usize),
    Reminder([u8; 32]),
}

fn request_from(
    mut args: impl Iterator<Item = std::ffi::OsString>,
    test_mode: bool,
) -> Option<Request> {
    if test_mode {
        return None;
    }
    let name = args.next()?;
    if name == "--settings" && args.next().is_none() {
        return parse("glide-rust://settings").map(Request::Page);
    }
    if name != "--open-link" {
        return None;
    }
    let value = args.next()?;
    if args.next().is_some() {
        return None;
    }
    let uri = value.to_str()?;
    parse(uri)
        .map(Request::Page)
        .or_else(|| crate::activation::reminder_token(uri).map(Request::Reminder))
}
fn request() -> Option<Request> {
    request_from(std::env::args_os().skip(1), crate::testing())
}
pub(crate) fn registered() -> bool {
    crate::desktop::registered_link()
}

use crate::local_pipe::Pipe;
use std::{
    path::{Path, PathBuf},
    time::{Duration, Instant},
};

const ROLE: &str = "task-activation-v1";

fn scope() -> Option<PathBuf> {
    let profile = PathBuf::from(std::env::var_os("LOCALAPPDATA")?).join("GlideRust");
    profile.is_absolute().then_some(profile)
}

// Only the secondary process waits. The pipe checks the calling user's SID
// and executable in both directions. No token is stored in the relay.
fn forward(scope: &Path, token: [u8; 32]) -> bool {
    let end = Instant::now() + Duration::from_secs(5);
    while Instant::now() < end {
        if let Ok(mut client) = Pipe::connect(scope, ROLE) {
            return client.send(&token).is_ok()
                && client
                    .receive_fixed::<2>(Duration::from_secs(5))
                    .is_ok_and(|v| v == *b"OK");
        }
        std::thread::sleep(Duration::from_millis(32));
    }
    false
}

pub(crate) struct Inbox {
    scope: PathBuf,
    first: Option<[u8; 32]>,
    server: Option<Pipe>,
    connected: Option<Instant>,
    retry: Option<Instant>,
}
fn startup_token(request: Option<Request>, registered: impl FnOnce() -> bool) -> Option<[u8; 32]> {
    match request {
        Some(Request::Reminder(token)) if registered() => Some(token),
        _ => None,
    }
}
impl Inbox {
    pub(crate) fn start() -> Option<Self> {
        if crate::testing() {
            return None;
        }
        // Never queue an unregistered startup URI for a later settings change.
        // The UI performs a second check immediately before consumption.
        let first = startup_token(request(), registered);
        Some(Self::scoped(scope()?, first))
    }
    fn scoped(scope: PathBuf, first: Option<[u8; 32]>) -> Self {
        Self {
            scope,
            first,
            server: None,
            connected: None,
            retry: None,
        }
    }
    pub(crate) fn poll(&mut self, now: Instant) -> Option<[u8; 32]> {
        if let Some(first) = self.first.take() {
            return Some(first);
        }
        if self.server.is_none() {
            if self.retry.is_some_and(|t| t > now) {
                return None;
            }
            self.server = Pipe::bind(&self.scope, ROLE).ok();
            self.retry = self.server.is_none().then(|| now + Duration::from_secs(1));
        }
        let pipe = self.server.as_mut()?;
        if self.connected.is_none() {
            match pipe.accepted() {
                Ok(false) => return None,
                Ok(true) => self.connected = Some(now),
                Err(_) => {
                    self.server = None;
                    return None;
                }
            }
        }
        let size = pipe.available();
        if let Ok(n) = size
            && n < 36
            && self
                .connected
                .is_some_and(|t| now.saturating_duration_since(t) < Duration::from_secs(2))
        {
            return None;
        }
        self.connected = None;
        let mut pipe = self.server.take()?;
        if size.ok()? != 36 {
            return None;
        }
        let token = pipe.receive_fixed::<32>(Duration::ZERO).ok()?;
        // Never allow a secondary process to retry an already submitted action.
        let _ = pipe.send(b"OK");
        Some(token)
    }
}

fn name(i: usize) -> Vec<u16> {
    format!("Local\\GlideRust.Link.v3.{}\0", ROUTES[i].0)
        .encode_utf16()
        .collect()
}
pub fn signal() {
    let i = match request() {
        Some(Request::Page(i)) => i,
        Some(Request::Reminder(token)) => {
            if registered()
                && let Some(scope) = scope()
            {
                let _ = forward(&scope, token);
            }
            return;
        }
        None => return,
    };
    unsafe {
        let event = OpenEventW(EVENT_MODIFY_STATE, 0, name(i).as_ptr());
        if !event.is_null() {
            SetEvent(event);
            CloseHandle(event);
        }
    }
}
pub fn listen(ctx: Context, tx: Sender<Command>) {
    if let Some(Request::Page(i)) = request() {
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

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn launch_without_registration_drops_the_first_token_before_polling() {
        let token = Request::Reminder([7; 32]);
        assert_eq!(startup_token(Some(token), || false), None);
        assert_eq!(startup_token(Some(token), || true), Some([7; 32]));
        assert_eq!(
            startup_token(None, || panic!("no registry read on a plain launch")),
            None
        );
        assert_eq!(
            startup_token(Some(Request::Page(2)), || panic!(
                "a page cannot be a task command"
            )),
            None
        );
    }

    #[test]
    fn restart_action_requires_one_exact_uri() {
        let token = "12".repeat(32);
        let link = format!("glide-rust://reminder/{token}");
        let from =
            |args: &[&str], test| request_from(args.iter().map(std::ffi::OsString::from), test);
        assert_eq!(
            from(&["--open-link", &link], false),
            Some(Request::Reminder([0x12; 32]))
        );
        assert_eq!(from(&["--open-link", &link], true), None);
        assert_eq!(from(&["--open-link", &link, "--settings"], false), None);
        assert_eq!(from(&["--settings", &link], false), None);
        assert_eq!(from(&[&link], false), None);
        for suffix in ["/", "?action=complete", "#x", "%20", " --mcp", "a"] {
            assert_eq!(
                from(&["--open-link", &format!("{link}{suffix}")], false),
                None
            );
        }
        assert_eq!(from(&["--settings"], false), Some(Request::Page(4)));
        assert_eq!(
            from(&["--open-link", "glide-rust://tasks/"], false),
            Some(Request::Page(2))
        );
    }
}

#[cfg(test)]
mod ipc_tests {
    use super::*;
    use crate::local_pipe::Pipe;
    use std::time::{Duration, Instant};
    #[test]
    fn only_a_full_token_crosses_the_private_channel() {
        let home = tempfile::tempdir().unwrap();
        let other = tempfile::tempdir().unwrap();
        let mut inbox = Inbox::scoped(home.path().to_owned(), None);
        let now = Instant::now();
        assert_eq!(inbox.poll(now), None);
        assert!(Pipe::connect(other.path(), ROLE).is_err());
        let mut sender = Pipe::connect(home.path(), ROLE).unwrap();
        assert_eq!(inbox.poll(now), None);
        sender.send(&[17; 32]).unwrap();
        assert_eq!(inbox.poll(now), Some([17; 32]));
        assert_eq!(sender.receive(Duration::from_secs(2)).unwrap(), b"OK");
        assert_eq!(inbox.poll(now), None);
    }
    #[test]
    fn startup_token_once_and_incomplete_clients_cannot_block_reconnect() {
        let home = tempfile::tempdir().unwrap();
        let mut inbox = Inbox::scoped(home.path().to_owned(), Some([3; 32]));
        let now = Instant::now();
        assert_eq!(inbox.poll(now), Some([3; 32]));
        assert_eq!(inbox.poll(now), None);
        for size in [0, 31, 33, 66] {
            let mut bad = Pipe::connect(home.path(), ROLE).unwrap();
            bad.send(&vec![19; size]).unwrap();
            assert_eq!(inbox.poll(now), None);
            assert_eq!(inbox.poll(now + Duration::from_secs(3)), None);
            drop(bad);
            assert_eq!(inbox.poll(now + Duration::from_secs(4)), None);
        }
        let mut sender = Pipe::connect(home.path(), ROLE).unwrap();
        sender.send(&[25; 32]).unwrap();
        assert_eq!(inbox.poll(now + Duration::from_secs(5)), Some([25; 32]));
    }
    #[test]
    fn test_profile_cannot_receive_real_links() {
        assert!(!registered());
        assert!(Inbox::start().is_none());
    }
}

#[test]
fn second_process_only_submits_to_the_test_scope() {
    const VAR: &str = "GLIDE_TEST_RELAY_FIXTURE";
    if let Some(home) = std::env::var_os(VAR) {
        let dir = PathBuf::from(home);
        assert!(dir.starts_with(std::env::temp_dir()));
        assert!(forward(&dir, [0x45; 32]));
        return;
    }
    let dir = tempfile::tempdir().unwrap();
    let mut inbox = Inbox::scoped(dir.path().to_owned(), None);
    use std::os::windows::process::CommandExt;
    let mut client = std::process::Command::new(std::env::current_exe().unwrap())
        .creation_flags(0x0800_0000)
        .stdout(std::process::Stdio::null())
        .env(VAR, dir.path())
        .args([
            "--exact",
            "links::second_process_only_submits_to_the_test_scope",
        ])
        .spawn()
        .unwrap();
    let mut events = Vec::new();
    let end = Instant::now() + Duration::from_secs(14);
    while client.try_wait().unwrap().is_none() {
        if let Some(event) = inbox.poll(Instant::now()) {
            events.push(event)
        }
        assert!(Instant::now() < end);
        std::thread::sleep(Duration::from_millis(6));
    }
    assert!(client.wait().unwrap().success());
    assert_eq!(events, vec![[0x45; 32]]);
}
