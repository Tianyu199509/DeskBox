#![cfg_attr(not(test), windows_subsystem = "windows")]

#[cfg(not(windows))]
fn main() {
    std::process::exit(2);
}

#[cfg(windows)]
fn main() {
    std::process::exit(windows_app::run());
}

#[cfg(windows)]
mod windows_app {
    use std::{
        cell::RefCell,
        ffi::c_void,
        io::{self, BufRead, Read, Write},
        mem::{size_of, zeroed},
        os::windows::ffi::OsStrExt,
        sync::{
            Arc, Mutex,
            atomic::{AtomicBool, AtomicI32, AtomicIsize, AtomicU32, Ordering},
            mpsc::{self, Receiver, Sender, SyncSender},
        },
        thread,
        time::Duration,
    };

    use windows::{
        Win32::{
            Foundation::{
                CloseHandle, ERROR_ACCESS_DENIED, ERROR_IO_PENDING, GENERIC_READ, GENERIC_WRITE,
                GetLastError, HANDLE, HWND, INVALID_HANDLE_VALUE, LPARAM, LRESULT, WPARAM,
            },
            Storage::FileSystem::{
                CreateFileW, FILE_FLAG_OVERLAPPED, FILE_SHARE_NONE, OPEN_EXISTING, ReadFile,
                WriteFile,
            },
            System::{
                IO::{GetOverlappedResult, OVERLAPPED},
                LibraryLoader::GetModuleHandleW,
                Threading::{
                    CreateEventW, GetCurrentProcessId, GetCurrentThread, GetCurrentThreadId,
                    INFINITE, OpenProcess, PROCESS_QUERY_LIMITED_INFORMATION, PROCESS_SYNCHRONIZE,
                    ResetEvent, SetThreadPriority, THREAD_PRIORITY_ABOVE_NORMAL,
                    WaitForSingleObject,
                },
            },
            UI::{
                HiDpi::{
                    DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2, SetProcessDpiAwarenessContext,
                },
                Input::KeyboardAndMouse::{
                    GetAsyncKeyState, HOT_KEY_MODIFIERS, INPUT, INPUT_0, INPUT_KEYBOARD,
                    KEYBD_EVENT_FLAGS, KEYBDINPUT, KEYEVENTF_KEYUP, MOD_NOREPEAT, RegisterHotKey,
                    SendInput, UnregisterHotKey, VIRTUAL_KEY,
                },
                WindowsAndMessaging::{
                    AllowSetForegroundWindow, CallNextHookEx, CreateWindowExW, DefWindowProcW,
                    DestroyWindow, DispatchMessageW, GetClassNameW, GetForegroundWindow,
                    GetMessageW, GetWindowThreadProcessId, HHOOK, HWND_MESSAGE, IsWindow,
                    IsWindowVisible, KBDLLHOOKSTRUCT, LLKHF_ALTDOWN, LLKHF_INJECTED, MSG,
                    MSLLHOOKSTRUCT, PM_NOREMOVE, PeekMessageW, PostMessageW, PostThreadMessageW,
                    RegisterClassW, SetForegroundWindow, SetWindowsHookExW, TranslateMessage,
                    UnhookWindowsHookEx, WH_KEYBOARD_LL, WH_MOUSE_LL, WINDOW_EX_STYLE,
                    WINDOW_STYLE, WM_APP, WM_HOTKEY, WM_KEYDOWN, WM_KEYUP, WM_LBUTTONDOWN, WM_QUIT,
                    WM_SYSKEYDOWN, WM_SYSKEYUP, WNDCLASSW,
                },
            },
        },
        core::{PCWSTR, w},
    };

    use deskbox_uiaccess::{
        protocol::{
            self, HelperMessage, HostCommand, HotkeySlotSpec, HotkeySlotStatus,
            ReservedHotkeyWireMode, SESSION_TOKEN_LEN,
        },
        state_machine::{ReservedHotkeyDisposition, ReservedSlotEngine},
        trust,
    };

    const EXIT_INVALID_ARGS: i32 = 2;
    const EXIT_TRUST_DENIED: i32 = 10;
    const EXIT_NO_UIACCESS_TOKEN: i32 = 11;
    const EXIT_HANDSHAKE_FAILED: i32 = 12;

    const WM_APP_PROCESS_COMMANDS: u32 = WM_APP + 1;
    const WM_APP_SHUTDOWN: u32 = WM_APP + 2;

    const CMD_FORCE_REHOOK: u8 = 0x06;
    const CLIPBOARD_SLOT_ID: u8 = 3;

    const INTERNAL_MASK_VK: u16 = 0xE8;
    const INJECTED_EVENT_TAG: usize = 0x4442_5753;

    const VK_SHIFT_U16: u16 = 0x10;
    const VK_CONTROL_U16: u16 = 0x11;
    const VK_MENU_U16: u16 = 0x12;
    const VK_V_U16: u16 = 0x56;
    const VK_LWIN_U16: u16 = 0x5B;
    const VK_RWIN_U16: u16 = 0x5C;
    const VK_LSHIFT_U16: u16 = 0xA0;
    const VK_RSHIFT_U16: u16 = 0xA1;
    const VK_LMENU_U16: u16 = 0xA4;
    const VK_RMENU_U16: u16 = 0xA5;

    #[link(name = "kernel32")]
    unsafe extern "system" {
        fn GetNamedPipeServerProcessId(pipe: HANDLE, server_process_id: *mut u32) -> i32;
        fn GetTickCount64() -> u64;
        fn ProcessIdToSessionId(dw_process_id: u32, p_session_id: *mut u32) -> i32;
    }

    #[link(name = "user32")]
    unsafe extern "system" {
        fn IsIconic(hwnd: HWND) -> i32;
        fn IsWindowEnabled(hwnd: HWND) -> i32;
    }

    static SHUTTING_DOWN: AtomicBool = AtomicBool::new(false);
    static MAIN_HWND: AtomicIsize = AtomicIsize::new(0);
    static MAIN_THREAD_ID: AtomicU32 = AtomicU32::new(0);
    static PARENT_PID: AtomicU32 = AtomicU32::new(0);
    static KEYBOARD_HOOK_HANDLE: AtomicIsize = AtomicIsize::new(0);
    static MOUSE_HOOK_HANDLE: AtomicIsize = AtomicIsize::new(0);
    static MOUSE_HOOK_WANTED: AtomicBool = AtomicBool::new(false);

    // RegisterHotKey ids for the three slots, derived from the session token at startup
    // (see deskbox_uiaccess::hotkey_ids). The derivation lives in the library because the
    // binary target has tests disabled in Cargo.toml.
    static HOTKEY_IDS: [AtomicI32; 3] = [const { AtomicI32::new(0) }; 3];

    fn install_hotkey_ids(session_token: &[u8]) {
        for (slot, id) in deskbox_uiaccess::hotkey_ids::derive_hotkey_ids(session_token)
            .into_iter()
            .enumerate()
        {
            HOTKEY_IDS[slot].store(id, Ordering::SeqCst);
        }
    }

    fn hotkey_id(slot_index: usize) -> i32 {
        // Installed unconditionally before the message window exists; no fallback id.
        HOTKEY_IDS[slot_index].load(Ordering::Relaxed)
    }

    /// Slot number (1..=3) for a WM_HOTKEY id, or None when the id names no live slot.
    fn slot_for_hotkey_id(id: i32) -> Option<u8> {
        let ids = [
            hotkey_id(0),
            hotkey_id(1),
            hotkey_id(2),
        ];
        deskbox_uiaccess::hotkey_ids::slot_for_hotkey_id(&ids, id)
    }

    // Anti-EoP one-shot lease: recorded ONLY when slot 3 (Clipboard hotkey) physically
    // fires inside DeskBox.UIAccess.exe, and consumed via take() in execute_paste_chord.
    static LAST_CLIPBOARD_PASTE_LEASE: Mutex<Option<(isize, u64)>> = Mutex::new(None);

    enum UiThreadCommand {
        SyncHotkeys {
            request_id: u32,
            suspended: bool,
            entries: Vec<HotkeySlotSpec>,
        },
        SetDesktopDoubleClick {
            request_id: u32,
            enabled: bool,
        },
        ForceRehook {
            request_id: u32,
        },
    }

    #[derive(Debug, Clone, Copy, PartialEq, Eq)]
    enum ActiveSlotRegistration {
        Inactive,
        Chord {
            modifiers: u32,
            virtual_key: u32,
        },
        Reserved {
            mode: ReservedHotkeyWireMode,
        },
    }

    #[derive(Debug, Clone, Copy, PartialEq, Eq)]
    struct DesiredSlotOutcome {
        desired: ActiveSlotRegistration,
        invalid_error: u32,
    }

    #[derive(Debug, Clone, Copy, PartialEq, Eq)]
    struct SlotSyncPlan {
        desired_slots: [DesiredSlotOutcome; 3],
        unregister_chords: [bool; 3],
        clear_reserved: [bool; 3],
        need_keyboard_hook: bool,
    }

    struct PumpRuntimeState {
        active_slots: [ActiveSlotRegistration; 3],
        reserved_slots: [ReservedSlotEngine; 3],
        outbound_tx: SyncSender<HelperMessage>,
        cmd_rx: Receiver<UiThreadCommand>,
    }

    #[derive(Clone, Copy)]
    struct SlotEvalStep {
        disposition: ReservedHotkeyDisposition,
        needs_mask: bool,
    }

    thread_local! {
        static PUMP_STATE: RefCell<Option<PumpRuntimeState>> = const { RefCell::new(None) };
    }

    struct LaunchArgs {
        parent_pid: u32,
        pipe_name: String,
        token_pipe_name: Option<String>,
    }

    struct OwnedHandle(HANDLE);
    unsafe impl Send for OwnedHandle {}
    unsafe impl Sync for OwnedHandle {}

    impl Drop for OwnedHandle {
        fn drop(&mut self) {
            if !self.0.is_invalid() {
                unsafe {
                    let _ = CloseHandle(self.0);
                }
            }
        }
    }

    struct OverlappedPipeIo {
        pipe: Arc<OwnedHandle>,
        event: OwnedHandle,
    }

    impl OverlappedPipeIo {
        fn new(pipe: Arc<OwnedHandle>) -> io::Result<Self> {
            let event = unsafe { CreateEventW(None, true, false, None) }
                .map_err(|e| io::Error::from_raw_os_error(e.code().0))?;
            Ok(Self {
                pipe,
                event: OwnedHandle(event),
            })
        }
    }

    impl Read for OverlappedPipeIo {
        fn read(&mut self, buf: &mut [u8]) -> io::Result<usize> {
            if buf.is_empty() {
                return Ok(0);
            }
            unsafe {
                let _ = ResetEvent(self.event.0);
                let mut overlapped: OVERLAPPED = zeroed();
                overlapped.hEvent = self.event.0;
                let mut transferred: u32 = 0;
                let res = ReadFile(
                    self.pipe.0,
                    Some(buf),
                    Some(&mut transferred),
                    Some(&mut overlapped),
                );
                if let Err(err) = res {
                    if GetLastError() != ERROR_IO_PENDING {
                        return Err(io::Error::from_raw_os_error(err.code().0));
                    }
                    GetOverlappedResult(self.pipe.0, &overlapped, &mut transferred, true)
                        .map_err(|e| io::Error::from_raw_os_error(e.code().0))?;
                }
                Ok(transferred as usize)
            }
        }
    }

    impl Write for OverlappedPipeIo {
        fn write(&mut self, buf: &[u8]) -> io::Result<usize> {
            if buf.is_empty() {
                return Ok(0);
            }
            unsafe {
                let _ = ResetEvent(self.event.0);
                let mut overlapped: OVERLAPPED = zeroed();
                overlapped.hEvent = self.event.0;
                let mut transferred: u32 = 0;
                let res = WriteFile(
                    self.pipe.0,
                    Some(buf),
                    Some(&mut transferred),
                    Some(&mut overlapped),
                );
                if let Err(err) = res {
                    if GetLastError() != ERROR_IO_PENDING {
                        return Err(io::Error::from_raw_os_error(err.code().0));
                    }
                    GetOverlappedResult(self.pipe.0, &overlapped, &mut transferred, true)
                        .map_err(|e| io::Error::from_raw_os_error(e.code().0))?;
                }
                Ok(transferred as usize)
            }
        }

        fn flush(&mut self) -> io::Result<()> {
            Ok(())
        }
    }

    pub fn run() -> i32 {
        let Some(args) = parse_args() else {
            return EXIT_INVALID_ARGS;
        };

        // Anti-EoP Law 2 + Law 4: Open parent handle immediately and verify
        // both binaries sit in the same protected system directory and carry
        // valid official Authenticode signatures ("Tianyu Zhu").
        let parent_raw = unsafe {
            OpenProcess(
                PROCESS_SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION,
                false,
                args.parent_pid,
            )
        };
        let Ok(parent_raw) = parent_raw else {
            return EXIT_TRUST_DENIED;
        };
        let parent_handle = Arc::new(OwnedHandle(parent_raw));

        if !trust::verify_parent_and_self(parent_handle.0) {
            return EXIT_TRUST_DENIED;
        }

        if !trust::current_process_has_uiaccess() {
            return EXIT_NO_UIACCESS_TOKEN;
        }

        PARENT_PID.store(args.parent_pid, Ordering::SeqCst);

        // Anti-EoP Law 3: Read one-time 32-byte CSPRNG handshake token.
        let Some(mut session_token) =
            read_session_token(args.parent_pid, args.token_pipe_name.as_deref())
        else {
            return EXIT_HANDSHAKE_FAILED;
        };

        // The token is the only secret shared with the host; fold it into the hotkey ids
        // now, while it is still in cleartext, so no later code path needs to keep it.
        install_hotkey_ids(&session_token);

        let Ok(ipc_pipe) = connect_verified_pipe(&args.pipe_name, args.parent_pid, true) else {
            zeroize_bytes(&mut session_token);
            return EXIT_TRUST_DENIED;
        };
        let ipc_pipe = Arc::new(ipc_pipe);

        let Ok(mut pipe_reader) = OverlappedPipeIo::new(Arc::clone(&ipc_pipe)) else {
            zeroize_bytes(&mut session_token);
            return EXIT_HANDSHAKE_FAILED;
        };
        let Ok(mut pipe_writer) = OverlappedPipeIo::new(Arc::clone(&ipc_pipe)) else {
            zeroize_bytes(&mut session_token);
            return EXIT_HANDSHAKE_FAILED;
        };

        // Complete mutual handshake over the exclusive pipe.
        let hello = HelperMessage::HandshakeHello {
            session_token,
            helper_pid: unsafe { GetCurrentProcessId() },
            has_uiaccess: true,
        };
        zeroize_bytes(&mut session_token);

        let (hello_kind, hello_payload) = protocol::encode_helper_message(&hello);
        if protocol::write_raw_frame(&mut pipe_writer, hello_kind, &hello_payload).is_err() {
            return EXIT_HANDSHAKE_FAILED;
        }
        let Ok((ack_kind, ack_payload)) = protocol::read_raw_frame(&mut pipe_reader) else {
            return EXIT_HANDSHAKE_FAILED;
        };
        if !matches!(protocol::decode_handshake_ack(ack_kind, &ack_payload), Ok(true)) {
            return EXIT_HANDSHAKE_FAILED;
        }

        unsafe {
            let _ = SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
            let _ = SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_ABOVE_NORMAL);
        }

        let main_tid = unsafe { GetCurrentThreadId() };
        MAIN_THREAD_ID.store(main_tid, Ordering::SeqCst);
        unsafe {
            let mut msg: MSG = zeroed();
            let _ = PeekMessageW(&mut msg, None, 0, 0, PM_NOREMOVE);
        }

        let Ok(hwnd) = create_message_window() else {
            return 3;
        };
        MAIN_HWND.store(hwnd.0 as isize, Ordering::SeqCst);

        let (outbound_tx, outbound_rx) = mpsc::sync_channel::<HelperMessage>(128);
        let (ui_cmd_tx, ui_cmd_rx) = mpsc::channel::<UiThreadCommand>();

        let outbound_tx_for_state = outbound_tx.clone();
        PUMP_STATE.with(|cell| {
            if let Ok(mut guard) = cell.try_borrow_mut() {
                *guard = Some(PumpRuntimeState {
                    active_slots: [ActiveSlotRegistration::Inactive; 3],
                    reserved_slots: [
                        ReservedSlotEngine::new(),
                        ReservedSlotEngine::new(),
                        ReservedSlotEngine::new(),
                    ],
                    outbound_tx: outbound_tx_for_state,
                    cmd_rx: ui_cmd_rx,
                });
            }
        });

        // Anti-EoP Law 4: Hard-bind helper lifetime to parent process handle.
        {
            let parent_watch = Arc::clone(&parent_handle);
            thread::Builder::new()
                .name("DeskBox.UIAccess.ParentWatch".into())
                .stack_size(256 * 1024)
                .spawn(move || {
                    unsafe {
                        let _ = WaitForSingleObject(parent_watch.0, INFINITE);
                    }
                    request_shutdown();
                })
                .ok();
        }

        // Dedicated pipe writer thread so hook callbacks never perform blocking I/O.
        let writer_join = thread::Builder::new()
            .name("DeskBox.UIAccess.PipeWriter".into())
            .stack_size(256 * 1024)
            .spawn(move || {
                while let Ok(message) = outbound_rx.recv() {
                    let (kind, payload) = protocol::encode_helper_message(&message);
                    if protocol::write_raw_frame(&mut pipe_writer, kind, &payload).is_err() {
                        request_shutdown();
                        break;
                    }
                }
            });

        // Dedicated pipe reader / action worker thread.
        {
            let outbound_for_reader = outbound_tx.clone();
            thread::Builder::new()
                .name("DeskBox.UIAccess.PipeReader".into())
                .stack_size(512 * 1024)
                .spawn(move || {
                    run_reader_loop(&mut pipe_reader, &ui_cmd_tx, &outbound_for_reader);
                    request_shutdown();
                })
                .ok();
        }

        unsafe {
            let mut msg: MSG = zeroed();
            while GetMessageW(&mut msg, None, 0, 0).as_bool() {
                let _ = TranslateMessage(&msg);
                DispatchMessageW(&msg);
            }
        }

        SHUTTING_DOWN.store(true, Ordering::SeqCst);
        clear_clipboard_paste_lease();
        cleanup_hooks_and_hotkeys(hwnd);
        PUMP_STATE.with(|cell| {
            if let Ok(mut guard) = cell.try_borrow_mut() {
                let _ = guard.take();
            }
        });
        drop(outbound_tx);
        if let Ok(handle) = writer_join {
            let _ = handle.join();
        }

        unsafe {
            let _ = DestroyWindow(hwnd);
        }
        MAIN_HWND.store(0, Ordering::SeqCst);
        0
    }

    fn parse_args() -> Option<LaunchArgs> {
        let raw: Vec<String> = std::env::args().skip(1).collect();
        let mut parent_pid: Option<u32> = None;
        let mut pipe_name: Option<String> = None;
        let mut token_pipe_name: Option<String> = None;

        let mut i = 0;
        while i < raw.len() {
            match raw[i].as_str() {
                "--parent-pid" => {
                    i += 1;
                    parent_pid = raw.get(i)?.parse::<u32>().ok().filter(|&p| p > 0);
                }
                "--pipe" => {
                    i += 1;
                    let candidate = normalize_pipe_leaf(raw.get(i)?, "DeskBox_UIAccess_Ipc_")?;
                    pipe_name = Some(candidate);
                }
                "--token-pipe" => {
                    i += 1;
                    let candidate = normalize_pipe_leaf(raw.get(i)?, "DeskBox_UIAccess_Tok_")?;
                    token_pipe_name = Some(candidate);
                }
                _ => return None,
            }
            i += 1;
        }

        Some(LaunchArgs {
            parent_pid: parent_pid?,
            pipe_name: pipe_name?,
            token_pipe_name,
        })
    }

    fn normalize_pipe_leaf(raw: &str, required_prefix: &str) -> Option<String> {
        let leaf = raw.strip_prefix(r"\\.\pipe\").unwrap_or(raw);
        if !leaf.starts_with(required_prefix) || leaf.len() > 160 {
            return None;
        }
        if !leaf
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || b == b'_' || b == b'-')
        {
            return None;
        }
        Some(leaf.to_string())
    }

    fn read_session_token(
        parent_pid: u32,
        token_pipe_name: Option<&str>,
    ) -> Option<[u8; SESSION_TOKEN_LEN]> {
        let mut line = String::with_capacity(96);
        if let Some(tok_pipe) = token_pipe_name {
            let handle = connect_verified_pipe(tok_pipe, parent_pid, false).ok()?;
            let mut file = unsafe {
                use std::os::windows::io::FromRawHandle;
                std::mem::ManuallyDrop::new(std::fs::File::from_raw_handle(handle.0.0))
            };
            let mut buf = [0u8; 96];
            let mut total = 0usize;
            while total < buf.len() {
                match file.read(&mut buf[total..]) {
                    Ok(0) => break,
                    Ok(n) => {
                        total += n;
                        if buf[..total].contains(&b'\n') {
                            break;
                        }
                    }
                    Err(_) => break,
                }
            }
            let decoded = std::str::from_utf8(&buf[..total])
                .ok()
                .and_then(protocol::decode_hex_token);
            zeroize_bytes(&mut buf);
            decoded
        } else {
            let stdin = io::stdin();
            let mut locked = stdin.lock().take(96);
            if locked.read_line(&mut line).is_err() {
                zeroize_bytes(unsafe { line.as_bytes_mut() });
                return None;
            }
            let decoded = protocol::decode_hex_token(&line);
            zeroize_bytes(unsafe { line.as_bytes_mut() });
            decoded
        }
    }

    fn connect_verified_pipe(
        pipe_leaf: &str,
        expected_parent_pid: u32,
        overlapped: bool,
    ) -> io::Result<OwnedHandle> {
        let full_path = format!(r"\\.\pipe\{pipe_leaf}");
        let mut wide: Vec<u16> = std::ffi::OsStr::new(&full_path).encode_wide().collect();
        wide.push(0);

        let flags = if overlapped {
            FILE_FLAG_OVERLAPPED
        } else {
            windows::Win32::Storage::FileSystem::FILE_FLAGS_AND_ATTRIBUTES(0)
        };
        let access = if overlapped {
            GENERIC_READ.0 | GENERIC_WRITE.0
        } else {
            GENERIC_READ.0
        };

        let raw = unsafe {
            CreateFileW(
                PCWSTR(wide.as_ptr()),
                access,
                FILE_SHARE_NONE,
                None,
                OPEN_EXISTING,
                flags,
                None,
            )
        }
        .map_err(|e| io::Error::from_raw_os_error(e.code().0))?;

        if raw == INVALID_HANDLE_VALUE {
            return Err(io::Error::last_os_error());
        }

        let handle = OwnedHandle(raw);
        let mut server_pid: u32 = 0;
        let pid_ok = unsafe { GetNamedPipeServerProcessId(handle.0, &mut server_pid) != 0 };
        if !pid_ok || server_pid != expected_parent_pid {
            return Err(io::Error::new(
                io::ErrorKind::PermissionDenied,
                "pipe server PID does not match verified parent process",
            ));
        }

        Ok(handle)
    }

    fn zeroize_bytes(buf: &mut [u8]) {
        for byte in buf {
            unsafe {
                std::ptr::write_volatile(byte, 0);
            }
        }
        std::sync::atomic::compiler_fence(Ordering::SeqCst);
    }

    fn record_clipboard_paste_lease(fg_hwnd: isize, captured_ms: u64) {
        let mut guard = LAST_CLIPBOARD_PASTE_LEASE
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        *guard = if fg_hwnd != 0 {
            Some((fg_hwnd, captured_ms))
        } else {
            None
        };
    }

    fn clear_clipboard_paste_lease() {
        let mut guard = LAST_CLIPBOARD_PASTE_LEASE
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        *guard = None;
    }

    fn validate_and_consume_paste_lease(
        lease_slot: &mut Option<(isize, u64)>,
        target_hwnd: isize,
        now_ms: u64,
    ) -> bool {
        trust::validate_and_consume_paste_lease(lease_slot, target_hwnd, now_ms)
    }

    fn consume_global_paste_lease(target_hwnd: isize, now_ms: u64) -> bool {
        let mut guard = LAST_CLIPBOARD_PASTE_LEASE
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        validate_and_consume_paste_lease(&mut guard, target_hwnd, now_ms)
    }

    fn try_decode_force_rehook_command(kind: u8, payload: &[u8]) -> Option<Result<u32, ()>> {
        if kind != CMD_FORCE_REHOOK {
            return None;
        }
        let Ok(bytes) = <[u8; 4]>::try_from(payload) else {
            return Some(Err(()));
        };
        Some(Ok(u32::from_le_bytes(bytes)))
    }

    fn request_shutdown() {
        if SHUTTING_DOWN.swap(true, Ordering::SeqCst) {
            return;
        }
        let hwnd_val = MAIN_HWND.load(Ordering::SeqCst);
        if hwnd_val != 0 {
            unsafe {
                let _ = PostMessageW(
                    Some(HWND(hwnd_val as *mut c_void)),
                    WM_APP_SHUTDOWN,
                    WPARAM(0),
                    LPARAM(0),
                );
            }
        }
        let tid = MAIN_THREAD_ID.load(Ordering::SeqCst);
        if tid != 0 {
            unsafe {
                let _ = PostThreadMessageW(tid, WM_QUIT, WPARAM(0), LPARAM(0));
            }
        }
    }

    fn run_reader_loop<R: Read>(
        reader: &mut R,
        ui_cmd_tx: &Sender<UiThreadCommand>,
        outbound_tx: &SyncSender<HelperMessage>,
    ) {
        let parent_pid = PARENT_PID.load(Ordering::SeqCst);
        while !SHUTTING_DOWN.load(Ordering::Relaxed) {
            let Ok((kind, payload)) = protocol::read_raw_frame(reader) else {
                break;
            };

            if let Some(rehook_req) = try_decode_force_rehook_command(kind, &payload) {
                let Ok(request_id) = rehook_req else {
                    break;
                };
                if ui_cmd_tx
                    .send(UiThreadCommand::ForceRehook { request_id })
                    .is_err()
                {
                    break;
                }
                post_process_commands();
                continue;
            }

            let Ok(command) = protocol::decode_host_command(kind, &payload) else {
                break;
            };

            match command {
                HostCommand::SyncHotkeys {
                    request_id,
                    suspended_for_recording,
                    entries,
                } => {
                    if ui_cmd_tx
                        .send(UiThreadCommand::SyncHotkeys {
                            request_id,
                            suspended: suspended_for_recording,
                            entries,
                        })
                        .is_err()
                    {
                        break;
                    }
                    post_process_commands();
                }
                HostCommand::SetDesktopDoubleClickEnabled {
                    request_id,
                    enabled,
                } => {
                    if ui_cmd_tx
                        .send(UiThreadCommand::SetDesktopDoubleClick {
                            request_id,
                            enabled,
                        })
                        .is_err()
                    {
                        break;
                    }
                    post_process_commands();
                }
                HostCommand::TransferForeground {
                    request_id,
                    deskbox_hwnd,
                } => {
                    let (ok, err) = execute_transfer_foreground(parent_pid, deskbox_hwnd);
                    let _ = outbound_tx.send(HelperMessage::BoolAck {
                        request_id,
                        ok,
                        win32_error: err,
                    });
                }
                HostCommand::ExecutePasteChord {
                    request_id,
                    target_hwnd,
                } => {
                    let (ok, err) = execute_paste_chord(parent_pid, target_hwnd);
                    let _ = outbound_tx.send(HelperMessage::BoolAck {
                        request_id,
                        ok,
                        win32_error: err,
                    });
                }
                HostCommand::Shutdown { request_id } => {
                    let _ = outbound_tx.send(HelperMessage::BoolAck {
                        request_id,
                        ok: true,
                        win32_error: 0,
                    });
                    break;
                }
            }
        }
    }

    fn post_process_commands() {
        let hwnd_val = MAIN_HWND.load(Ordering::SeqCst);
        if hwnd_val != 0 {
            unsafe {
                let _ = PostMessageW(
                    Some(HWND(hwnd_val as *mut c_void)),
                    WM_APP_PROCESS_COMMANDS,
                    WPARAM(0),
                    LPARAM(0),
                );
            }
        }
    }

    // Anti-EoP Law 1: TransferForeground ONLY transfers focus to an HWND owned
    // by the verified DeskBox.exe parent PID.
    fn execute_transfer_foreground(parent_pid: u32, deskbox_hwnd: i64) -> (bool, u32) {
        if deskbox_hwnd == 0 {
            return (false, ERROR_ACCESS_DENIED.0);
        }
        let hwnd = HWND(deskbox_hwnd as *mut c_void);
        unsafe {
            if !IsWindow(Some(hwnd)).as_bool() {
                return (false, 1400);
            }
            let mut owner_pid: u32 = 0;
            let _ = GetWindowThreadProcessId(hwnd, Some(&mut owner_pid));
            if owner_pid != parent_pid {
                return (false, ERROR_ACCESS_DENIED.0);
            }
            let _ = AllowSetForegroundWindow(parent_pid);
            if SetForegroundWindow(hwnd).as_bool() || GetForegroundWindow() == hwnd {
                (true, 0)
            } else {
                (false, GetLastError().0)
            }
        }
    }

    // Anti-EoP Law 1 + [P0-4]: Hardcoded Ctrl+V paste chord gated by a mandatory
    // one-shot 30s lease recorded ONLY when Slot 3 (Clipboard hotkey) physically fires.
    fn execute_paste_chord(parent_pid: u32, target_hwnd_val: i64) -> (bool, u32) {
        let now_ms = unsafe { GetTickCount64() };
        let target_raw = target_hwnd_val as isize;
        if target_hwnd_val == 0
            || (target_raw as i64) != target_hwnd_val
            || !consume_global_paste_lease(target_raw, now_ms)
        {
            return (false, ERROR_ACCESS_DENIED.0);
        }

        let target_hwnd = HWND(target_raw as *mut c_void);
        let self_pid = unsafe { GetCurrentProcessId() };

        if !is_eligible_paste_target(target_hwnd, parent_pid, self_pid) {
            return (false, ERROR_ACCESS_DENIED.0);
        }

        unsafe {
            let mut current_fg = GetForegroundWindow();
            if current_fg != target_hwnd {
                if SetForegroundWindow(target_hwnd).as_bool() {
                    thread::sleep(Duration::from_millis(24));
                    current_fg = GetForegroundWindow();
                }
            }

            if current_fg != target_hwnd
                || !is_eligible_paste_target(current_fg, parent_pid, self_pid)
            {
                if !SetForegroundWindow(target_hwnd).as_bool() {
                    return (false, GetLastError().0);
                }
                thread::sleep(Duration::from_millis(30));
                current_fg = GetForegroundWindow();
                if current_fg != target_hwnd
                    || !is_eligible_paste_target(current_fg, parent_pid, self_pid)
                {
                    return (false, ERROR_ACCESS_DENIED.0);
                }
            }

            let modifiers_to_clear: [u16; 8] = [
                VK_LSHIFT_U16,
                VK_RSHIFT_U16,
                VK_SHIFT_U16,
                VK_LMENU_U16,
                VK_RMENU_U16,
                VK_MENU_U16,
                VK_LWIN_U16,
                VK_RWIN_U16,
            ];

            let mut inputs: [INPUT; 16] = zeroed();
            let mut count = 0usize;
            for vk in modifiers_to_clear {
                if (GetAsyncKeyState(vk as i32) as u16 & 0x8000) != 0 {
                    inputs[count] = make_key_input(vk, KEYEVENTF_KEYUP, 0);
                    count += 1;
                }
            }

            inputs[count] = make_key_input(VK_CONTROL_U16, KEYBD_EVENT_FLAGS(0), 0);
            count += 1;
            inputs[count] = make_key_input(VK_V_U16, KEYBD_EVENT_FLAGS(0), 0);
            count += 1;
            inputs[count] = make_key_input(VK_V_U16, KEYEVENTF_KEYUP, 0);
            count += 1;
            inputs[count] = make_key_input(VK_CONTROL_U16, KEYEVENTF_KEYUP, 0);
            count += 1;

            let sent = SendInput(&inputs[..count], size_of::<INPUT>() as i32) as usize;
            if sent == count {
                return (true, 0);
            }

            let err = GetLastError().0;
            let release = [
                make_key_input(VK_V_U16, KEYEVENTF_KEYUP, 0),
                make_key_input(VK_CONTROL_U16, KEYEVENTF_KEYUP, 0),
            ];
            let _ = SendInput(&release, size_of::<INPUT>() as i32);
            (false, err)
        }
    }

    fn is_eligible_paste_target(hwnd: HWND, parent_pid: u32, self_pid: u32) -> bool {
        if hwnd.0.is_null() {
            return false;
        }
        unsafe {
            if !IsWindow(Some(hwnd)).as_bool()
                || !IsWindowVisible(hwnd).as_bool()
                || IsIconic(hwnd) != 0
                || IsWindowEnabled(hwnd) == 0
            {
                return false;
            }

            let mut target_pid: u32 = 0;
            if GetWindowThreadProcessId(hwnd, Some(&mut target_pid)) == 0
                || target_pid == 0
                || target_pid == parent_pid
                || target_pid == self_pid
            {
                return false;
            }

            let mut current_session_id: u32 = 0;
            let mut target_session_id: u32 = 0;
            if ProcessIdToSessionId(self_pid, &mut current_session_id) == 0
                || ProcessIdToSessionId(target_pid, &mut target_session_id) == 0
                || target_session_id != current_session_id
            {
                return false;
            }

            let mut class_buf = [0u16; 96];
            let len = GetClassNameW(hwnd, &mut class_buf) as usize;
            if len == 0 {
                return false;
            }
            let class_name = String::from_utf16_lossy(&class_buf[..len]);
            !matches!(
                class_name.as_str(),
                "Progman"
                    | "WorkerW"
                    | "Shell_TrayWnd"
                    | "Shell_SecondaryTrayWnd"
                    | "NotifyIconOverflowWindow"
                    | "TopLevelWindowForOverflowXamlIsland"
            )
        }
    }

    fn make_key_input(vk: u16, flags: KEYBD_EVENT_FLAGS, extra_info: usize) -> INPUT {
        INPUT {
            r#type: INPUT_KEYBOARD,
            Anonymous: INPUT_0 {
                ki: KEYBDINPUT {
                    wVk: VIRTUAL_KEY(vk),
                    wScan: 0,
                    dwFlags: flags,
                    time: 0,
                    dwExtraInfo: extra_info,
                },
            },
        }
    }

    fn send_internal_mask_key_press() -> bool {
        let inputs = [
            make_key_input(INTERNAL_MASK_VK, KEYBD_EVENT_FLAGS(0), INJECTED_EVENT_TAG),
            make_key_input(INTERNAL_MASK_VK, KEYEVENTF_KEYUP, INJECTED_EVENT_TAG),
        ];
        let sent = unsafe { SendInput(&inputs, size_of::<INPUT>() as i32) };
        sent == 2
    }

    fn create_message_window() -> windows::core::Result<HWND> {
        unsafe {
            let hinstance = GetModuleHandleW(None)?;
            let class_name = w!("DeskBoxUIAccessMessageWindow");
            let wc = WNDCLASSW {
                lpfnWndProc: Some(message_wnd_proc),
                hInstance: hinstance.into(),
                lpszClassName: class_name,
                ..zeroed()
            };
            let _ = RegisterClassW(&wc);
            CreateWindowExW(
                WINDOW_EX_STYLE(0),
                class_name,
                w!("DeskBox.UIAccess"),
                WINDOW_STYLE(0),
                0,
                0,
                0,
                0,
                Some(HWND_MESSAGE),
                None,
                Some(hinstance.into()),
                None,
            )
        }
    }

    unsafe extern "system" fn message_wnd_proc(
        hwnd: HWND,
        msg: u32,
        wparam: WPARAM,
        lparam: LPARAM,
    ) -> LRESULT {
        match msg {
            WM_HOTKEY => {
                // Only an id derived from this session's token names a real slot; a forged
                // message that guesses 1/2/3 is dropped here.
                let Some(slot) = slot_for_hotkey_id(wparam.0 as u32 as i32) else {
                    return LRESULT(0);
                };

                let parent_pid = PARENT_PID.load(Ordering::Relaxed);
                let fg_raw = unsafe { GetForegroundWindow().0 as isize };
                unsafe {
                    let _ = AllowSetForegroundWindow(parent_pid);
                }
                let tick = unsafe { GetTickCount64() };

                // Snapshot channel sender in a tight try_borrow block with zero Win32 calls.
                let outbound_tx = PUMP_STATE.with(|cell| {
                    let Ok(guard) = cell.try_borrow() else {
                        return None;
                    };
                    guard.as_ref().map(|state| state.outbound_tx.clone())
                });

                if let Some(tx) = outbound_tx {
                    let sent = tx
                        .try_send(HelperMessage::HotkeyFired {
                            slot,
                            is_reserved_hook: false,
                            external_foreground_hwnd: fg_raw as i64,
                            tick,
                        })
                        .is_ok();
                    if slot == CLIPBOARD_SLOT_ID {
                        if sent {
                            record_clipboard_paste_lease(fg_raw, tick);
                        } else {
                            clear_clipboard_paste_lease();
                        }
                    }
                }
                LRESULT(0)
            }
            WM_APP_PROCESS_COMMANDS => {
                drain_ui_commands(hwnd);
                LRESULT(0)
            }
            WM_APP_SHUTDOWN => {
                unsafe {
                    let _ = PostThreadMessageW(
                        MAIN_THREAD_ID.load(Ordering::SeqCst),
                        WM_QUIT,
                        WPARAM(0),
                        LPARAM(0),
                    );
                }
                LRESULT(0)
            }
            _ => unsafe { DefWindowProcW(hwnd, msg, wparam, lparam) },
        }
    }

    fn drain_ui_commands(hwnd: HWND) {
        loop {
            // Dequeue one command and snapshot state in a tight try_borrow block
            // so no RefCell borrow is EVER held across Win32 calls.
            let next_cmd = PUMP_STATE.with(|cell| {
                let Ok(guard) = cell.try_borrow() else {
                    return None;
                };
                let state = guard.as_ref()?;
                let cmd = state.cmd_rx.try_recv().ok()?;
                Some((cmd, state.outbound_tx.clone(), state.active_slots))
            });

            let Some((cmd, outbound_tx, current_slots)) = next_cmd else {
                break;
            };

            match cmd {
                UiThreadCommand::SyncHotkeys {
                    request_id,
                    suspended,
                    entries,
                } => {
                    let statuses = apply_sync_hotkeys(hwnd, current_slots, suspended, &entries);
                    let _ = outbound_tx.try_send(HelperMessage::SyncHotkeysAck {
                        request_id,
                        statuses,
                    });
                }
                UiThreadCommand::SetDesktopDoubleClick {
                    request_id,
                    enabled,
                } => {
                    let (active, err) = apply_mouse_hook(enabled, false);
                    let _ = outbound_tx.try_send(HelperMessage::SetDesktopDoubleClickAck {
                        request_id,
                        active,
                        win32_error: err,
                    });
                }
                UiThreadCommand::ForceRehook { request_id } => {
                    let (ok, err) = apply_force_rehook(current_slots);
                    let _ = outbound_tx.try_send(HelperMessage::BoolAck {
                        request_id,
                        ok,
                        win32_error: err,
                    });
                }
            }
        }
    }

    fn plan_slot_sync(
        current_slots: [ActiveSlotRegistration; 3],
        suspended: bool,
        entries: &[HotkeySlotSpec],
    ) -> SlotSyncPlan {
        let mut desired_slots = [DesiredSlotOutcome {
            desired: ActiveSlotRegistration::Inactive,
            invalid_error: 0,
        }; 3];

        if !suspended {
            for entry in entries {
                let idx = (entry.slot as usize).saturating_sub(1);
                if entry.slot == 0 || idx >= 3 {
                    continue;
                }
                if !entry.enabled {
                    desired_slots[idx] = DesiredSlotOutcome {
                        desired: ActiveSlotRegistration::Inactive,
                        invalid_error: 0,
                    };
                } else if entry.is_reserved {
                    if entry.reserved_mode != ReservedHotkeyWireMode::None {
                        desired_slots[idx] = DesiredSlotOutcome {
                            desired: ActiveSlotRegistration::Reserved {
                                mode: entry.reserved_mode,
                            },
                            invalid_error: 0,
                        };
                    } else {
                        desired_slots[idx] = DesiredSlotOutcome {
                            desired: ActiveSlotRegistration::Inactive,
                            invalid_error: 1400,
                        };
                    }
                } else {
                    desired_slots[idx] = DesiredSlotOutcome {
                        desired: ActiveSlotRegistration::Chord {
                            modifiers: entry.modifiers,
                            virtual_key: entry.virtual_key,
                        },
                        invalid_error: 0,
                    };
                }
            }
        }

        let mut unregister_chords = [false; 3];
        let mut clear_reserved = [false; 3];
        for idx in 0..3 {
            if current_slots[idx] != desired_slots[idx].desired {
                match current_slots[idx] {
                    ActiveSlotRegistration::Inactive => {}
                    ActiveSlotRegistration::Chord { .. } => {
                        unregister_chords[idx] = true;
                    }
                    ActiveSlotRegistration::Reserved { .. } => {
                        if !matches!(
                            desired_slots[idx].desired,
                            ActiveSlotRegistration::Reserved { .. }
                        ) {
                            clear_reserved[idx] = true;
                        }
                    }
                }
            }
        }

        let need_keyboard_hook = desired_slots
            .iter()
            .any(|s| matches!(s.desired, ActiveSlotRegistration::Reserved { .. }));

        SlotSyncPlan {
            desired_slots,
            unregister_chords,
            clear_reserved,
            need_keyboard_hook,
        }
    }

    fn apply_sync_hotkeys(
        hwnd: HWND,
        current_slots: [ActiveSlotRegistration; 3],
        suspended: bool,
        entries: &[HotkeySlotSpec],
    ) -> Vec<HotkeySlotStatus> {
        let plan = plan_slot_sync(current_slots, suspended, entries);

        // 1. Unregister ONLY chords whose slot specification actually changed,
        // BEFORE registering new chords so slot swaps cannot collide.
        for idx in 0..3 {
            if plan.unregister_chords[idx] {
                unsafe {
                    let _ = UnregisterHotKey(Some(hwnd), hotkey_id(idx));
                }
            }
        }

        // 2. Ensure WH_KEYBOARD_LL is active if any desired slot uses reserved mode.
        let (kb_hook_ok, kb_hook_err) = if plan.need_keyboard_hook {
            reconcile_keyboard_hook(true, false)
        } else {
            (false, 0)
        };

        // 3. Apply per-slot registrations without touching unchanged slots.
        let mut final_slots = current_slots;
        let mut per_slot_registered = [false; 3];
        let mut per_slot_error = [0u32; 3];

        for idx in 0..3 {
            let outcome = plan.desired_slots[idx];
            match outcome.desired {
                ActiveSlotRegistration::Inactive => {
                    final_slots[idx] = ActiveSlotRegistration::Inactive;
                    per_slot_registered[idx] = false;
                    per_slot_error[idx] = outcome.invalid_error;
                }
                ActiveSlotRegistration::Chord {
                    modifiers,
                    virtual_key,
                } => {
                    if current_slots[idx] == outcome.desired {
                        // Unchanged chord: keep live Win32 registration untouched!
                        final_slots[idx] = outcome.desired;
                        per_slot_registered[idx] = true;
                        per_slot_error[idx] = 0;
                    } else {
                        let mods = HOT_KEY_MODIFIERS(modifiers) | MOD_NOREPEAT;
                        let ok = unsafe {
                            RegisterHotKey(Some(hwnd), hotkey_id(idx), mods, virtual_key).is_ok()
                        };
                        if ok {
                            final_slots[idx] = outcome.desired;
                            per_slot_registered[idx] = true;
                            per_slot_error[idx] = 0;
                        } else {
                            let err = unsafe { GetLastError().0 };
                            final_slots[idx] = ActiveSlotRegistration::Inactive;
                            per_slot_registered[idx] = false;
                            per_slot_error[idx] = if err != 0 { err } else { 1409 };
                        }
                    }
                }
                ActiveSlotRegistration::Reserved { mode } => {
                    if kb_hook_ok {
                        final_slots[idx] = ActiveSlotRegistration::Reserved { mode };
                        per_slot_registered[idx] = true;
                        per_slot_error[idx] = 0;
                    } else {
                        final_slots[idx] = ActiveSlotRegistration::Inactive;
                        per_slot_registered[idx] = false;
                        per_slot_error[idx] = if kb_hook_err != 0 { kb_hook_err } else { 1400 };
                    }
                }
            }
        }

        // 4. Commit updated slot states in a tight try_borrow_mut block with ZERO Win32 calls,
        // configuring ReservedSlotEngine ONLY for slots whose reserved mode actually changed
        // so in-progress Alt+Space / Win+Space chords on unchanged slots are preserved.
        PUMP_STATE.with(|cell| {
            if let Ok(mut guard) = cell.try_borrow_mut()
                && let Some(state) = guard.as_mut()
            {
                for idx in 0..3 {
                    if state.active_slots[idx] != final_slots[idx] || plan.clear_reserved[idx] {
                        match final_slots[idx] {
                            ActiveSlotRegistration::Reserved { mode } => {
                                state.reserved_slots[idx].configure(mode);
                            }
                            ActiveSlotRegistration::Inactive
                            | ActiveSlotRegistration::Chord { .. } => {
                                if matches!(
                                    state.active_slots[idx],
                                    ActiveSlotRegistration::Reserved { .. }
                                ) || plan.clear_reserved[idx]
                                {
                                    state.reserved_slots[idx]
                                        .configure(ReservedHotkeyWireMode::None);
                                }
                            }
                        }
                    }
                    state.active_slots[idx] = final_slots[idx];
                }
            }
        });

        // 5. Unhook WH_KEYBOARD_LL if no reserved slot remains active.
        if !final_slots
            .iter()
            .any(|s| matches!(s, ActiveSlotRegistration::Reserved { .. }))
        {
            let _ = reconcile_keyboard_hook(false, false);
        }

        // 6. Return accurate per-slot status for all 3 slots (preserving entry order if provided).
        let mut statuses = Vec::with_capacity(entries.len().max(3));
        let mut emitted_mask = 0u8;
        for entry in entries {
            let idx = (entry.slot as usize).saturating_sub(1);
            if (1..=3).contains(&entry.slot) && idx < 3 {
                emitted_mask |= 1u8 << idx;
                statuses.push(HotkeySlotStatus {
                    slot: entry.slot,
                    registered: per_slot_registered[idx],
                    win32_error: per_slot_error[idx],
                });
            } else {
                statuses.push(HotkeySlotStatus {
                    slot: entry.slot,
                    registered: false,
                    win32_error: 1400,
                });
            }
        }

        for idx in 0..3 {
            if (emitted_mask & (1u8 << idx)) == 0 {
                statuses.push(HotkeySlotStatus {
                    slot: (idx + 1) as u8,
                    registered: per_slot_registered[idx],
                    win32_error: per_slot_error[idx],
                });
            }
        }

        statuses
    }

    fn apply_force_rehook(current_slots: [ActiveSlotRegistration; 3]) -> (bool, u32) {
        let need_kb = current_slots
            .iter()
            .any(|s| matches!(s, ActiveSlotRegistration::Reserved { .. }));
        let need_mouse = MOUSE_HOOK_WANTED.load(Ordering::SeqCst);

        let mut overall_ok = true;
        let mut first_err = 0u32;

        if need_kb {
            let (kb_ok, kb_err) = reconcile_keyboard_hook(true, true);
            if !kb_ok {
                overall_ok = false;
                first_err = kb_err;
                PUMP_STATE.with(|cell| {
                    if let Ok(mut guard) = cell.try_borrow_mut()
                        && let Some(state) = guard.as_mut()
                    {
                        for idx in 0..3 {
                            if matches!(
                                state.active_slots[idx],
                                ActiveSlotRegistration::Reserved { .. }
                            ) {
                                state.active_slots[idx] = ActiveSlotRegistration::Inactive;
                                state.reserved_slots[idx].configure(ReservedHotkeyWireMode::None);
                            }
                        }
                    }
                });
            }
        } else if KEYBOARD_HOOK_HANDLE.load(Ordering::SeqCst) != 0 {
            let _ = reconcile_keyboard_hook(false, false);
        }

        if need_mouse {
            let (mouse_ok, mouse_err) = apply_mouse_hook(true, true);
            if !mouse_ok {
                overall_ok = false;
                if first_err == 0 {
                    first_err = mouse_err;
                }
            }
        } else if MOUSE_HOOK_HANDLE.load(Ordering::SeqCst) != 0 {
            let _ = apply_mouse_hook(false, false);
        }

        (overall_ok, first_err)
    }

    fn reconcile_keyboard_hook(wanted: bool, force_reinstall: bool) -> (bool, u32) {
        let current = KEYBOARD_HOOK_HANDLE.load(Ordering::SeqCst);
        if !wanted {
            if current != 0 {
                KEYBOARD_HOOK_HANDLE.store(0, Ordering::SeqCst);
                unsafe {
                    let _ = UnhookWindowsHookEx(HHOOK(current as *mut c_void));
                }
            }
            return (false, 0);
        }

        if current != 0 && !force_reinstall {
            return (true, 0);
        }

        if current != 0 {
            KEYBOARD_HOOK_HANDLE.store(0, Ordering::SeqCst);
            unsafe {
                let _ = UnhookWindowsHookEx(HHOOK(current as *mut c_void));
            }
        }

        unsafe {
            let hmod = GetModuleHandleW(None).unwrap_or_default();
            match SetWindowsHookExW(WH_KEYBOARD_LL, Some(keyboard_ll_proc), Some(hmod.into()), 0) {
                Ok(hook) if !hook.is_invalid() => {
                    KEYBOARD_HOOK_HANDLE.store(hook.0 as isize, Ordering::SeqCst);
                    (true, 0)
                }
                _ => {
                    let err = GetLastError().0;
                    (false, if err != 0 { err } else { 1400 })
                }
            }
        }
    }

    fn apply_mouse_hook(wanted: bool, force_reinstall: bool) -> (bool, u32) {
        MOUSE_HOOK_WANTED.store(wanted, Ordering::SeqCst);
        let current = MOUSE_HOOK_HANDLE.load(Ordering::SeqCst);
        if !wanted {
            if current != 0 {
                MOUSE_HOOK_HANDLE.store(0, Ordering::SeqCst);
                unsafe {
                    let _ = UnhookWindowsHookEx(HHOOK(current as *mut c_void));
                }
            }
            return (false, 0);
        }

        if current != 0 && !force_reinstall {
            return (true, 0);
        }

        if current != 0 {
            MOUSE_HOOK_HANDLE.store(0, Ordering::SeqCst);
            unsafe {
                let _ = UnhookWindowsHookEx(HHOOK(current as *mut c_void));
            }
        }

        unsafe {
            let hmod = GetModuleHandleW(None).unwrap_or_default();
            match SetWindowsHookExW(WH_MOUSE_LL, Some(mouse_ll_proc), Some(hmod.into()), 0) {
                Ok(hook) if !hook.is_invalid() => {
                    MOUSE_HOOK_HANDLE.store(hook.0 as isize, Ordering::SeqCst);
                    (true, 0)
                }
                _ => {
                    let err = GetLastError().0;
                    (false, if err != 0 { err } else { 1400 })
                }
            }
        }
    }

    fn cleanup_hooks_and_hotkeys(hwnd: HWND) {
        let _ = reconcile_keyboard_hook(false, false);
        let _ = apply_mouse_hook(false, false);
        for idx in 0..3 {
            unsafe {
                let _ = UnregisterHotKey(Some(hwnd), hotkey_id(idx));
            }
        }
    }

    unsafe extern "system" fn keyboard_ll_proc(
        n_code: i32,
        w_param: WPARAM,
        l_param: LPARAM,
    ) -> LRESULT {
        let hook = HHOOK(KEYBOARD_HOOK_HANDLE.load(Ordering::Relaxed) as *mut c_void);
        let msg = w_param.0 as u32;
        let is_key_down = msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN;
        let is_key_up = msg == WM_KEYUP || msg == WM_SYSKEYUP;

        if n_code < 0 || l_param.0 == 0 || (!is_key_down && !is_key_up) {
            return unsafe { CallNextHookEx(Some(hook), n_code, w_param, l_param) };
        }

        let kb = unsafe { &*(l_param.0 as *const KBDLLHOOKSTRUCT) };
        if kb.flags.contains(LLKHF_INJECTED) || kb.dwExtraInfo == INJECTED_EVENT_TAG {
            return unsafe { CallNextHookEx(Some(hook), n_code, w_param, l_param) };
        }

        let vk_code = kb.vkCode;
        let event_time = kb.time;

        // Phase 1: Advance pure-Rust slot engines inside a tight try_borrow_mut
        // block and drop the RefCell borrow BEFORE any Win32 API call.
        let evaluated = PUMP_STATE.with(|cell| {
            let Ok(mut guard) = cell.try_borrow_mut() else {
                return None;
            };
            let state = guard.as_mut()?;
            let mut steps = [SlotEvalStep {
                disposition: ReservedHotkeyDisposition::PassThrough,
                needs_mask: false,
            }; 3];

            for idx in 0..3 {
                if !state.reserved_slots[idx].is_active() {
                    continue;
                }

                let disposition = state.reserved_slots[idx].process_hook(
                    vk_code,
                    is_key_down,
                    event_time,
                    kb.flags.contains(LLKHF_ALTDOWN),
                );
                let needs_mask = matches!(
                    disposition,
                    ReservedHotkeyDisposition::TriggerAndSuppress
                        | ReservedHotkeyDisposition::TriggerAndPassThrough
                ) && state.reserved_slots[idx].requires_system_mask();

                steps[idx] = SlotEvalStep {
                    disposition,
                    needs_mask,
                };
            }

            Some((steps, state.outbound_tx.clone()))
        });

        let Some((steps, outbound_tx)) = evaluated else {
            return unsafe { CallNextHookEx(Some(hook), n_code, w_param, l_param) };
        };

        // Phase 2: Perform Win32 calls (SendInput, GetForegroundWindow,
        // AllowSetForegroundWindow) with ZERO RefCell borrows held.
        let mut should_suppress = false;
        let mut mask_sent = false;
        let mut mask_failed = false;
        let mut cancel_suppression_slots = [false; 3];

        for idx in 0..3 {
            let step = steps[idx];
            match step.disposition {
                ReservedHotkeyDisposition::PassThrough => {}
                ReservedHotkeyDisposition::PrepareMaskAndPassThrough => {
                    if !mask_sent {
                        let _ = send_internal_mask_key_press();
                        mask_sent = true;
                    }
                }
                ReservedHotkeyDisposition::Suppress => {
                    should_suppress = true;
                }
                ReservedHotkeyDisposition::TriggerAndSuppress
                | ReservedHotkeyDisposition::TriggerAndPassThrough => {
                    if step.needs_mask {
                        if mask_failed {
                            cancel_suppression_slots[idx] = true;
                            continue;
                        }
                        if !mask_sent {
                            if send_internal_mask_key_press() {
                                mask_sent = true;
                            } else {
                                mask_failed = true;
                                cancel_suppression_slots[idx] = true;
                                continue;
                            }
                        }
                    }

                    let parent_pid = PARENT_PID.load(Ordering::Relaxed);
                    let fg_raw = unsafe { GetForegroundWindow().0 as isize };
                    unsafe {
                        let _ = AllowSetForegroundWindow(parent_pid);
                    }
                    let tick = unsafe { GetTickCount64() };
                    let slot = (idx + 1) as u8;

                    if outbound_tx
                        .try_send(HelperMessage::HotkeyFired {
                            slot,
                            is_reserved_hook: true,
                            external_foreground_hwnd: fg_raw as i64,
                            tick,
                        })
                        .is_err()
                    {
                        if slot == CLIPBOARD_SLOT_ID {
                            clear_clipboard_paste_lease();
                        }
                        cancel_suppression_slots[idx] = true;
                        continue;
                    }

                    if slot == CLIPBOARD_SLOT_ID {
                        record_clipboard_paste_lease(fg_raw, tick);
                    }

                    if step.disposition == ReservedHotkeyDisposition::TriggerAndSuppress {
                        should_suppress = true;
                    }
                }
            }
        }

        // Phase 3: If any slot needed suppression rollback, re-open a tight
        // try_borrow_mut block with zero Win32 calls.
        if cancel_suppression_slots.iter().any(|&c| c) {
            PUMP_STATE.with(|cell| {
                if let Ok(mut guard) = cell.try_borrow_mut()
                    && let Some(state) = guard.as_mut()
                {
                    for (idx, &cancel) in cancel_suppression_slots.iter().enumerate() {
                        if cancel {
                            state.reserved_slots[idx].cancel_suppression();
                        }
                    }
                }
            });
        }

        if should_suppress {
            LRESULT(1)
        } else {
            unsafe { CallNextHookEx(Some(hook), n_code, w_param, l_param) }
        }
    }

    unsafe extern "system" fn mouse_ll_proc(
        n_code: i32,
        w_param: WPARAM,
        l_param: LPARAM,
    ) -> LRESULT {
        let hook = HHOOK(MOUSE_HOOK_HANDLE.load(Ordering::Relaxed) as *mut c_void);
        if n_code < 0 || l_param.0 == 0 || w_param.0 as u32 != WM_LBUTTONDOWN {
            return unsafe { CallNextHookEx(Some(hook), n_code, w_param, l_param) };
        }

        let data = unsafe { &*(l_param.0 as *const MSLLHOOKSTRUCT) };
        let x = data.pt.x;
        let y = data.pt.y;
        let time = data.time;
        let flags = data.flags;

        let outbound_tx = PUMP_STATE.with(|cell| {
            let Ok(guard) = cell.try_borrow() else {
                return None;
            };
            guard.as_ref().map(|state| state.outbound_tx.clone())
        });

        if let Some(tx) = outbound_tx {
            let _ = tx.try_send(HelperMessage::DesktopMouseDown { x, y, time, flags });
        }

        unsafe { CallNextHookEx(Some(hook), n_code, w_param, l_param) }
    }

    #[cfg(test)]
    mod tests {
        use super::*;

        #[test]
        fn one_shot_paste_lease_enforces_hwnd_match_ttl_and_single_consumption() {
            let mut lease: Option<(isize, u64)> = None;
            // Missing lease must reject.
            assert!(!validate_and_consume_paste_lease(&mut lease, 0x1234, 1_000));

            // Valid lease matches target within 30s and is consumed on first use.
            lease = Some((0x1234, 5_000));
            assert!(validate_and_consume_paste_lease(&mut lease, 0x1234, 35_000));
            assert!(lease.is_none());
            assert!(!validate_and_consume_paste_lease(&mut lease, 0x1234, 35_000));

            // Expired lease (> 30_000ms) is rejected and cleared.
            lease = Some((0x1234, 5_000));
            assert!(!validate_and_consume_paste_lease(&mut lease, 0x1234, 35_001));
            assert!(lease.is_none());

            // Mismatched target HWND is rejected and immediately destroys the lease
            // so a compromised caller cannot brute-force leased window handles.
            lease = Some((0x1234, 5_000));
            assert!(!validate_and_consume_paste_lease(&mut lease, 0x9999, 6_000));
            assert!(lease.is_none());
            assert!(!validate_and_consume_paste_lease(&mut lease, 0x1234, 6_000));
        }

        #[test]
        fn slot_sync_diff_preserves_unchanged_chords_and_in_progress_reserved_chord() {
            let mut engine = ReservedSlotEngine::new();
            engine.configure(ReservedHotkeyWireMode::AltSpace);

            // Simulate user pressing Left Alt down to begin an Alt+Space chord on Slot 1.
            let _ = engine.process(VK_LMENU_U16 as u32, true, 100);

            let current = [
                ActiveSlotRegistration::Reserved {
                    mode: ReservedHotkeyWireMode::AltSpace,
                },
                ActiveSlotRegistration::Chord {
                    modifiers: 0x0001,
                    virtual_key: 0x46, // Alt+F
                },
                ActiveSlotRegistration::Chord {
                    modifiers: 0x0001,
                    virtual_key: 0x56, // Alt+V
                },
            ];

            // Slot 2 updates to Alt+G while Slot 1 (Alt+Space) and Slot 3 (Alt+V) stay unchanged.
            let incoming = vec![
                HotkeySlotSpec {
                    slot: 1,
                    enabled: true,
                    is_reserved: true,
                    reserved_mode: ReservedHotkeyWireMode::AltSpace,
                    modifiers: 0,
                    virtual_key: 0,
                },
                HotkeySlotSpec {
                    slot: 2,
                    enabled: true,
                    is_reserved: false,
                    reserved_mode: ReservedHotkeyWireMode::None,
                    modifiers: 0x0001,
                    virtual_key: 0x47,
                },
                HotkeySlotSpec {
                    slot: 3,
                    enabled: true,
                    is_reserved: false,
                    reserved_mode: ReservedHotkeyWireMode::None,
                    modifiers: 0x0001,
                    virtual_key: 0x56,
                },
            ];

            let plan = plan_slot_sync(current, false, &incoming);
            assert_eq!(plan.unregister_chords, [false, true, false]);
            assert_eq!(plan.clear_reserved, [false, false, false]);
            assert!(plan.need_keyboard_hook);
            assert_eq!(current[0], plan.desired_slots[0].desired);
            assert_eq!(current[2], plan.desired_slots[2].desired);

            // Because current[0] == plan.desired_slots[0].desired, engine.configure() is NOT
            // re-run on Slot 1, so pressing Space completes the in-progress Alt+Space chord!
            let disp = engine.process(0x20, true, 140);
            assert!(matches!(
                disp,
                ReservedHotkeyDisposition::TriggerAndSuppress
                    | ReservedHotkeyDisposition::TriggerAndPassThrough
            ));
        }

        #[test]
        fn force_rehook_command_decodes_request_id_and_ignores_other_opcodes() {
            assert!(try_decode_force_rehook_command(0x01, &[1, 2, 3, 4]).is_none());
            assert_eq!(
                try_decode_force_rehook_command(CMD_FORCE_REHOOK, &0xAABB_CCDDu32.to_le_bytes()),
                Some(Ok(0xAABB_CCDD))
            );
            assert_eq!(
                try_decode_force_rehook_command(CMD_FORCE_REHOOK, &[1, 2]),
                Some(Err(()))
            );
        }

        #[test]
        fn reentrant_try_borrow_does_not_panic() {
            PUMP_STATE.with(|cell| {
                let outer = cell.try_borrow_mut();
                assert!(outer.is_ok());
                // Simulating unexpected Win32 callback re-entrancy while a mutable borrow is live:
                assert!(cell.try_borrow().is_err());
                assert!(cell.try_borrow_mut().is_err());
            });
        }
    }
}
