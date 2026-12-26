//! Fallback for text fields without WM_PASTE. Keep only the identity of the
//! focused element, never its contents. No relay across integrity levels.
use super::*;
use std::cell::RefCell;
use windows::Win32::{System::Com::*, UI::Accessibility::*};
use windows_sys::Win32::{
    System::DataExchange::GetClipboardSequenceNumber,
    UI::{Input::KeyboardAndMouse::*, WindowsAndMessaging::*},
};

struct Field {
    client: IUIAutomation2,
    element: IUIAutomationElement,
    process: u32,
    opened: Instant,
}
thread_local! {static PREVIOUS:RefCell<Option<Field>>=const{RefCell::new(None)};}

fn accepts(
    edit: bool,
    document: bool,
    password: bool,
    enabled: bool,
    focused: bool,
    readonly: Option<bool>,
) -> bool {
    (edit || document) && !password && enabled && focused && readonly != Some(true)
}

fn safe_control(element: &IUIAutomationElement) -> Option<u32> {
    // SAFETY: UIA references are accessed solely on their creating thread.
    unsafe {
        let kind = element.CurrentControlType().ok()?;
        let readonly = element
            .GetCurrentPatternAs::<IUIAutomationValuePattern>(UIA_ValuePatternId)
            .ok()
            .map(|p| p.CurrentIsReadOnly().map_or(true, |v| v.as_bool()));
        if !accepts(
            kind == UIA_EditControlTypeId,
            kind == UIA_DocumentControlTypeId,
            element.CurrentIsPassword().ok()?.as_bool(),
            element.CurrentIsEnabled().ok()?.as_bool(),
            element.CurrentHasKeyboardFocus().ok()?.as_bool(),
            readonly,
        ) {
            return None;
        }
        let process = u32::try_from(element.CurrentProcessId().ok()?).ok()?;
        (process != 0 && process != std::process::id()).then_some(process)
    }
}
fn capture() -> Option<Field> {
    if isolated() {
        return None;
    }
    unsafe {
        let client: IUIAutomation2 =
            CoCreateInstance(&CUIAutomation8, None, CLSCTX_INPROC_SERVER).ok()?;
        client.SetConnectionTimeout(250).ok()?;
        client.SetTransactionTimeout(250).ok()?;
        let element = client.GetFocusedElement().ok()?;
        let process = safe_control(&element)?;
        Some(Field {
            client,
            element,
            process,
            opened: Instant::now(),
        })
    }
}
pub(super) fn remember() {
    PREVIOUS.with(|field| field.replace(capture()));
}

fn unchanged(window: usize, field: usize, process: u32, thread: u32, sequence: u32) -> bool {
    if isolated()
        || window == 0
        || field == 0
        || process == 0
        || thread == 0
        || sequence == 0
        || process == std::process::id()
    {
        return false;
    }
    // SAFETY: user32 validates the handles. Never dereference an HWND.
    unsafe {
        let mut info = GUITHREADINFO {
            cbSize: size_of::<GUITHREADINFO>() as u32,
            ..Default::default()
        };
        let mut pid = 0;
        let mut child_pid = 0;
        GetForegroundWindow() as usize == window
            && GetWindowThreadProcessId(window as _, &mut pid) == thread
            && pid == process
            && GetWindowThreadProcessId(field as _, &mut child_pid) == thread
            && child_pid == process
            && (window == field || IsChild(window as _, field as _) != 0)
            && GetGUIThreadInfo(thread, &mut info) != 0
            && info.hwndFocus as usize == field
            && GetClipboardSequenceNumber() == sequence
    }
}
fn key(vk: u16, up: bool) -> INPUT {
    INPUT {
        r#type: INPUT_KEYBOARD,
        Anonymous: INPUT_0 {
            ki: KEYBDINPUT {
                wVk: vk,
                dwFlags: if up { KEYEVENTF_KEYUP } else { 0 },
                ..Default::default()
            },
        },
    }
}

/// Called only by PasteTarget after restoring the captured window. A failed
/// check leaves the text available for manual paste. Never queue a retry.
pub(crate) fn smart_paste(
    window: usize,
    field: usize,
    process: u32,
    thread: u32,
    sequence: u32,
) -> bool {
    if !unchanged(window, field, process, thread, sequence) {
        return false;
    }
    let Some(saved) = PREVIOUS.with(RefCell::take) else {
        return false;
    };
    if saved.process != process || saved.opened.elapsed() > Duration::from_secs(120) {
        return false;
    }
    // SAFETY: COM calls and keyboard events stay on the calling GUI thread.
    // Do not release any physical modifier still being held by the user.
    unsafe {
        let pressed = |v: u16| GetAsyncKeyState(i32::from(v)) < 0;
        let start = Instant::now();
        while pressed(VK_CONTROL) || pressed(VK_RETURN) || pressed(VK_LBUTTON) {
            if start.elapsed() > Duration::from_millis(160) {
                return false;
            }
            std::thread::sleep(Duration::from_millis(8));
        }
        let Ok(active) = saved.client.GetFocusedElement() else {
            return false;
        };
        if !saved
            .client
            .CompareElements(&saved.element, &active)
            .is_ok_and(|same| same.as_bool())
            || safe_control(&active) != Some(process)
        {
            return false;
        }
        let keys = [
            key(VK_CONTROL, false),
            key(VK_V, false),
            key(VK_V, true),
            key(VK_CONTROL, true),
        ];
        if [
            VK_SHIFT, VK_CONTROL, VK_MENU, VK_LWIN, VK_RWIN, VK_V, VK_RETURN,
        ]
        .into_iter()
        .any(pressed)
            || !unchanged(window, field, process, thread, sequence)
        {
            return false;
        }
        let sent = SendInput(keys.len() as u32, keys.as_ptr(), size_of::<INPUT>() as i32);
        if sent == keys.len() as u32 {
            return true;
        }
        // Release only keys that this call managed to press.
        let release = match sent {
            1 | 3 => &keys[3..],
            2 => &keys[2..],
            _ => return false,
        };
        SendInput(
            release.len() as u32,
            release.as_ptr(),
            size_of::<INPUT>() as i32,
        );
        false
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn restricted_targets_never_receive_a_chord() {
        assert!(accepts(true, false, false, true, true, Some(false)));
        assert!(accepts(false, true, false, true, true, None));
        for flags in [
            (true, true, true, Some(false)),
            (false, false, true, None),
            (false, true, false, None),
            (false, true, true, Some(true)),
        ] {
            assert!(!accepts(true, false, flags.0, flags.1, flags.2, flags.3));
        }
        assert!(!accepts(false, false, false, true, true, None));
        assert!(capture().is_none());
        assert!(!smart_paste(1, 1, 1, 1, 1));
    }
}
