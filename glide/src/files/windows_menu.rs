//! Ask Explorer's shell namespace for the verb list. Dynamic submenus and
//! owner-drawn items need IContextMenu2/3 messages while tracking the popup.
use std::{cell::RefCell, path::PathBuf};
use windows::{
    Win32::{
        Foundation::{E_FAIL, HWND, LPARAM, LRESULT, POINT, WPARAM},
        UI::{
            Shell::{
                BHID_SFUIObject, CMF_EXTENDEDVERBS, CMF_NORMAL, CMINVOKECOMMANDINFO,
                DefSubclassProc, IContextMenu, IContextMenu2, IContextMenu3, IShellItemArray,
                RemoveWindowSubclass, SetWindowSubclass,
            },
            WindowsAndMessaging::{
                CreatePopupMenu, DestroyMenu, GetCursorPos, HMENU, SW_SHOWNORMAL, TPM_RETURNCMD,
                TPM_RIGHTBUTTON, TrackPopupMenu, WM_DRAWITEM, WM_INITMENUPOPUP, WM_MEASUREITEM,
                WM_MENUCHAR,
            },
        },
    },
    core::{Interface, PCSTR},
};

thread_local! {
    static MENU:RefCell<Option<IContextMenu>>=const {RefCell::new(None)};
}

unsafe extern "system" fn messages(
    hwnd: HWND,
    msg: u32,
    w: WPARAM,
    l: LPARAM,
    _id: usize,
    _data: usize,
) -> LRESULT {
    if (matches!(msg, WM_INITMENUPOPUP | WM_MENUCHAR)
        || (matches!(msg, WM_DRAWITEM | WM_MEASUREITEM) && w.0 == 0))
        && let Some(menu) = MENU.with(|slot| slot.borrow().clone())
    {
        let mut result = LRESULT(0);
        // SAFETY: Windows owns the message parameters for this synchronous
        // callback. The menu object is cloned on the same STA thread.
        unsafe {
            if let Ok(handler) = menu.cast::<IContextMenu3>() {
                if handler.HandleMenuMsg2(msg, w, l, Some(&mut result)).is_ok() {
                    return result;
                }
            } else if let Ok(handler) = menu.cast::<IContextMenu2>()
                && handler.HandleMenuMsg(msg, w, l).is_ok()
            {
                return LRESULT(0);
            }
        }
    }
    unsafe { DefSubclassProc(hwnd, msg, w, l) }
}

const SUBCLASS: usize = 0x474C4944;
struct Popup(HWND, HMENU);
impl Drop for Popup {
    fn drop(&mut self) {
        // No pointers to the stack escape into the event loop.
        unsafe {
            let _ = RemoveWindowSubclass(self.0, Some(messages), SUBCLASS);
            let _ = DestroyMenu(self.1);
        }
        let _ = MENU.take();
    }
}

fn ordinal(command: i32) -> Option<usize> {
    (1..=0x7fff)
        .contains(&command)
        .then(|| (command - 1) as usize)
}

pub(super) fn show(paths: &[PathBuf], extended: bool) -> Result<(), String> {
    if crate::testing() {
        return Err("Меню Проводника недоступно в тестовом профиле".into());
    }
    use windows_sys::Win32::UI::Input::KeyboardAndMouse::GetActiveWindow;
    crate::shell::with_items(paths, |items: &IShellItemArray| {
        // SAFETY: called on the foreground UI thread during a real click.
        // The owner and menu stay live throughout the synchronous modal loop.
        unsafe {
            let hwnd = HWND(GetActiveWindow());
            if hwnd.0.is_null() || MENU.with(|slot| slot.borrow().is_some()) {
                return Err(E_FAIL.into());
            }
            let menu: IContextMenu = items.BindToHandler(None, &BHID_SFUIObject)?;
            let popup = Popup(hwnd, CreatePopupMenu()?);
            let flags = if extended {
                CMF_EXTENDEDVERBS
            } else {
                CMF_NORMAL
            };
            menu.QueryContextMenu(popup.1, 0, 1, 0x7fff, flags).ok()?;
            let mut point = POINT::default();
            GetCursorPos(&mut point)?;
            MENU.set(Some(menu.clone()));
            SetWindowSubclass(hwnd, Some(messages), SUBCLASS, 0).ok()?;
            let command = TrackPopupMenu(
                popup.1,
                TPM_RETURNCMD | TPM_RIGHTBUTTON,
                point.x,
                point.y,
                None,
                hwnd,
                None,
            );
            drop(popup);
            if let Some(index) = ordinal(command.0) {
                // lpVerb is a MAKEINTRESOURCE-style zero-based menu offset.
                let info = CMINVOKECOMMANDINFO {
                    cbSize: std::mem::size_of::<CMINVOKECOMMANDINFO>() as u32,
                    hwnd,
                    lpVerb: PCSTR(index as *const u8),
                    nShow: SW_SHOWNORMAL.0,
                    ..Default::default()
                };
                menu.InvokeCommand(&info)?;
            }
            Ok(())
        }
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn dismissing_or_unknown_ids_never_invoke_a_shell_verb() {
        assert_eq!(ordinal(0), None);
        assert_eq!(ordinal(0x8000), None);
        assert_eq!(ordinal(1), Some(0));
        assert_eq!(ordinal(0x7fff), Some(0x7ffe));
        assert!(show(&[], false).is_err());
    }
}
