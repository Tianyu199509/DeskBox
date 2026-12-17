//! One process per visible flyout. Only a leaf token emitted by this exact
//! IContextMenu can be invoked. Numeric Shell IDs never cross the pipe.
use super::*;
use windows::Win32::UI::WindowsAndMessaging::{
    GetCursorPos, MFS_CHECKED, MFS_DISABLED, MFT_OWNERDRAW, MFT_SEPARATOR, MIIM_BITMAP,
    MIIM_CHECKMARKS, MIIM_STATE, MIIM_STRING, MIIM_SUBMENU,
};
use windows::core::PWSTR;

const LIMIT: usize = 128;

fn builtin(verb: &str) -> bool {
    matches!(
        verb,
        "open"
            | "openas"
            | "openwith"
            | "openasdropdown"
            | "runas"
            | "cut"
            | "copy"
            | "paste"
            | "pastelink"
            | "delete"
            | "rename"
            | "link"
            | "copyaspath"
            | "properties"
            | "explore"
            | "opencontaining"
            | "extract"
            | "modernshare"
            | "share"
            | "windows.modernshare"
            | "empty"
            | "compress"
    ) || is_unsupported_non_explorer_shell_verb(verb)
}

// Do not enumerate delayed legacy trees such as Send To. Their children
// include personal destinations. The separate classic menu remains intact.
fn skip_root(verb: &str) -> bool {
    verb.is_empty()
        || builtin(verb)
        || matches!(
            verb,
            "sendto"
                | "windows.share"
                | "previousversions"
                | "restore"
                | "openasuser"
                | "runasuser"
                | "compatibility"
                | "troubleshoot"
        )
}

fn field(s: &str) -> String {
    s.chars().take(180).filter(|c| !c.is_control()).collect()
}

fn icon_hex(bitmap: HBITMAP) -> String {
    use std::fmt::Write;
    let mut info = BITMAP::default();
    // SAFETY: GetObjectW validates this borrowed menu bitmap. Never free it.
    if (bitmap.0 as usize) < 16
        || unsafe {
            GetObjectW(
                HGDIOBJ(bitmap.0),
                size_of::<BITMAP>() as i32,
                Some((&mut info as *mut BITMAP).cast()),
            )
        } != size_of::<BITMAP>() as i32
        || !(1..=48).contains(&info.bmWidth)
        || !(1..=48).contains(&info.bmHeight.unsigned_abs())
    {
        return String::new();
    }
    let mut hex = String::new();
    if let Ok(bytes) = bitmap_to_bmp_bytes(bitmap) {
        for byte in bytes {
            let _ = write!(hex, "{byte:02x}");
        }
    }
    hex
}

struct Snapshot<'a> {
    shell: &'a IContextMenu,
    handler: Option<ContextMenuMessageHandler>,
    commands: Vec<Option<u32>>,
    rows: String,
    visited: usize,
}

impl Snapshot<'_> {
    fn collect(&mut self, menu: HMENU, parent: usize, depth: usize) {
        // SAFETY: the menu tree and handler live until invocation or EOF.
        let count = unsafe { GetMenuItemCount(Some(menu)) }.clamp(0, LIMIT as i32);
        for index in 0..count as u32 {
            if self.visited >= LIMIT || self.commands.len() >= LIMIT {
                break;
            }
            self.visited += 1;
            let mut text = [0u16; 512];
            let mut info = MENUITEMINFOW {
                cbSize: size_of::<MENUITEMINFOW>() as u32,
                fMask: MIIM_ID
                    | MIIM_FTYPE
                    | MIIM_STRING
                    | MIIM_STATE
                    | MIIM_BITMAP
                    | MIIM_CHECKMARKS
                    | MIIM_SUBMENU,
                dwTypeData: PWSTR(text.as_mut_ptr()),
                cch: text.len() as u32,
                ..Default::default()
            };
            // SAFETY: fixed buffer is valid until the function returns.
            if unsafe { GetMenuItemInfoW(menu, index, true, &mut info) }.is_err()
                || info.fType.contains(MFT_SEPARATOR)
                || info.fType.contains(MFT_OWNERDRAW)
                || (info.fState.0 & MFS_DISABLED.0) != 0
                || info.cch as usize >= text.len()
            {
                continue;
            }
            let title = String::from_utf16_lossy(&text[..info.cch as usize]);
            let label = field(title.split('\t').next().unwrap_or_default().trim());
            let verb = shell_menu_item_verb(self.shell, info.wID)
                .unwrap_or_default()
                .to_ascii_lowercase();
            if label.is_empty() || (parent == 0 && skip_root(&verb)) {
                continue;
            }
            let branch = !info.hSubMenu.is_invalid();
            if branch && depth >= 3
                || !branch
                    && !(CONTEXT_MENU_FIRST_COMMAND_ID..=CONTEXT_MENU_LAST_COMMAND_ID)
                        .contains(&info.wID)
            {
                continue;
            }
            let id = self.commands.len() + 1;
            let start = self.rows.len();
            self.commands.push((!branch).then_some(info.wID));
            // Shell extensions can supply distinct icons on every level,
            // sometimes via SetMenuItemBitmaps rather than hbmpItem.
            let mut icon = icon_hex(info.hbmpItem);
            if icon.is_empty() {
                icon = icon_hex(if info.fState.contains(MFS_CHECKED) {
                    info.hbmpChecked
                } else {
                    info.hbmpUnchecked
                });
            }
            self.rows.push_str(&format!(
                "{id}\t{parent}\t{}\t{label}\t{}\t{icon}\n",
                u8::from(branch),
                field(&verb)
            ));
            if branch {
                if let Some(handler) = &self.handler {
                    // SAFETY: WM_INITMENUPOPUP materializes delayed children on this STA.
                    unsafe {
                        handler.handle(
                            WM_INITMENUPOPUP,
                            WPARAM(info.hSubMenu.0 as usize),
                            LPARAM(index as isize),
                        );
                    }
                }
                self.collect(info.hSubMenu, id, depth + 1);
                if self.commands.len() == id {
                    self.commands.pop();
                    self.rows.truncate(start);
                }
            }
        }
    }
}

pub(super) fn run(paths: &[PathBuf]) -> Result<i32, String> {
    apply_per_monitor_dpi_awareness();
    let _ole = initialize_ole()?;
    let owner = create_context_menu_window()?;
    let shell = create_selection_context_menu(owner.0, paths)?;
    // SAFETY: the owner, menu and selection stay alive on this STA.
    let menu = MenuGuard(unsafe { CreatePopupMenu() }.map_err(|e| e.to_string())?);
    unsafe {
        shell.QueryContextMenu(
            menu.0,
            0,
            CONTEXT_MENU_FIRST_COMMAND_ID,
            CONTEXT_MENU_LAST_COMMAND_ID,
            CMF_NORMAL | CMF_EXPLORE | CMF_ITEMMENU,
        )
    }
    .ok()
    .map_err(|e| e.to_string())?;
    let mut snapshot = Snapshot {
        shell: &shell,
        handler: shell
            .cast::<IContextMenu3>()
            .ok()
            .map(ContextMenuMessageHandler::ContextMenu3)
            .or_else(|| {
                shell
                    .cast::<IContextMenu2>()
                    .ok()
                    .map(ContextMenuMessageHandler::ContextMenu2)
            }),
        commands: Vec::new(),
        rows: String::new(),
        visited: 0,
    };
    snapshot.collect(menu.0, 0, 0);
    snapshot.rows.push_str("done\n");
    write_stdout(snapshot.rows.as_bytes())?;

    let (tx, rx) = mpsc::channel();
    std::thread::spawn(move || {
        let mut line = String::new();
        let _ = io::stdin().lock().take(32).read_line(&mut line);
        let _ = tx.send(normalize_command_line(&line).parse::<usize>().ok());
    });
    let start = Instant::now();
    while start.elapsed() < Duration::from_secs(120) {
        match rx.recv_timeout(Duration::from_millis(40)) {
            Ok(Some(token)) => {
                let Some(Some(command)) = snapshot.commands.get(token.wrapping_sub(1)) else {
                    return Err("unknown command".into());
                };
                let mut pt = POINT::default();
                // SAFETY: only a deliberate click may request activation.
                unsafe {
                    let _ = GetCursorPos(&mut pt);
                    let _ = SetForegroundWindow(owner.0);
                }
                return invoke_menu_command(owner.0, &paths[0], &shell, *command, pt.x, pt.y);
            }
            Ok(None) | Err(mpsc::RecvTimeoutError::Disconnected) => break,
            Err(mpsc::RecvTimeoutError::Timeout) => pump_messages_once(),
        }
    }
    Ok(CONTEXT_MENU_EXIT_CANCELLED)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn legacy_branches_are_skipped_only_at_the_root() {
        for verb in [
            "",
            "sendto",
            "previousversions",
            "windows.share",
            "runasuser",
        ] {
            assert!(skip_root(verb));
        }
        assert!(!skip_root("rotate90"));
        assert!(!skip_root("{abcd0000-1111-2222-3333-444455556666}"));
    }

    #[test]
    fn shell_never_duplicates_destructive_builtin_actions() {
        for verb in [
            "cut",
            "rename",
            "delete",
            "paste",
            "copy",
            "properties",
            "openwith",
        ] {
            assert!(builtin(verb));
        }
        assert!(!builtin("git_shell"));
        assert_eq!(field("app\tname\r\ndone"), "appnamedone");
    }
}
