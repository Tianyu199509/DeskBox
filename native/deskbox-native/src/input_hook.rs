use crate::{
    DESKBOX_INPUT_HOOK_MAX_SAMPLE_CAPACITY, DESKBOX_INPUT_HOOK_OPERATION_QUERY_AND_DRAIN_MOUSE_LL,
    DESKBOX_INPUT_HOOK_OPERATION_START_MOUSE_LL, DESKBOX_INPUT_HOOK_OPERATION_STOP_MOUSE_LL,
    DESKBOX_NATIVE_E_INVALIDARG, DESKBOX_NATIVE_S_OK, DESKBOX_NATIVE_STATUS_INVALID_ARGUMENT,
    DESKBOX_NATIVE_STATUS_OK, DESKBOX_NATIVE_STATUS_OPERATION_FAILED, DeskBoxInputHookRequestV1,
    DeskBoxInputHookResultV1, DeskBoxMouseDownSampleV1,
};

#[cfg(not(windows))]
pub(crate) unsafe fn execute(
    _request: &DeskBoxInputHookRequestV1,
    result: &mut DeskBoxInputHookResultV1,
) -> u32 {
    result.status = crate::DESKBOX_NATIVE_STATUS_NOT_IMPLEMENTED;
    result.operation_hresult = crate::DESKBOX_NATIVE_E_NOTIMPL;
    crate::DESKBOX_NATIVE_STATUS_NOT_IMPLEMENTED
}

#[cfg(windows)]
mod imp {
    use super::*;
    use std::{
        ffi::c_void,
        mem::size_of,
        sync::{
            Mutex,
            atomic::{AtomicBool, AtomicI32, AtomicIsize, AtomicU32, AtomicU64, Ordering},
            mpsc,
        },
        thread::JoinHandle,
        time::Duration,
    };
    use windows::{
        Win32::{
            Foundation::{
                CloseHandle, DUPLICATE_SAME_ACCESS, DuplicateHandle, GetLastError, HANDLE,
                HINSTANCE, HMODULE, LPARAM, LRESULT, WPARAM,
            },
            System::{
                LibraryLoader::{
                    GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS,
                    GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, GetModuleHandleExW,
                    GetModuleHandleW,
                },
                Memory::VirtualLock,
                SystemInformation::GetTickCount64,
                Threading::{
                    GetCurrentProcess, GetCurrentThread, GetCurrentThreadId, SetEvent,
                    SetThreadPriority, THREAD_PRIORITY_ABOVE_NORMAL,
                },
            },
            UI::WindowsAndMessaging::{
                CallNextHookEx, DispatchMessageW, GetMessageW, HHOOK, MSG, MSLLHOOKSTRUCT,
                PM_NOREMOVE, PeekMessageW, PostThreadMessageW, SetWindowsHookExW,
                TranslateMessage, UnhookWindowsHookEx, WH_MOUSE_LL, WM_LBUTTONDOWN, WM_QUIT,
            },
        },
        core::PCWSTR,
    };

    const RING_CAPACITY: usize = 32;
    const RING_MASK: usize = RING_CAPACITY - 1;
    const LLMHF_INJECTED_FLAG: u32 = 0x0000_0001;
    const STARTUP_TIMEOUT: Duration = Duration::from_millis(1500);

    struct AtomicSampleSlot {
        pt_x: AtomicI32,
        pt_y: AtomicI32,
        event_time: AtomicU32,
        flags: AtomicU32,
    }

    impl AtomicSampleSlot {
        const fn new() -> Self {
            Self {
                pt_x: AtomicI32::new(0),
                pt_y: AtomicI32::new(0),
                event_time: AtomicU32::new(0),
                flags: AtomicU32::new(0),
            }
        }
    }

    #[repr(C, align(64))]
    struct MouseHookShared {
        active_hook_handle: AtomicIsize,
        notify_event_handle: AtomicIsize,
        last_callback_ticks: AtomicU64,
        mouse_down_count: AtomicU64,
        injected_count: AtomicU64,
        dropped_count: AtomicU64,
        thread_id: AtomicU32,
        thread_alive: AtomicBool,
        stop_requested: AtomicBool,
        write_index: AtomicU32,
        read_index: AtomicU32,
        ring: [AtomicSampleSlot; RING_CAPACITY],
    }

    static SHARED: MouseHookShared = MouseHookShared {
        active_hook_handle: AtomicIsize::new(0),
        notify_event_handle: AtomicIsize::new(0),
        last_callback_ticks: AtomicU64::new(0),
        mouse_down_count: AtomicU64::new(0),
        injected_count: AtomicU64::new(0),
        dropped_count: AtomicU64::new(0),
        thread_id: AtomicU32::new(0),
        thread_alive: AtomicBool::new(false),
        stop_requested: AtomicBool::new(false),
        write_index: AtomicU32::new(0),
        read_index: AtomicU32::new(0),
        ring: [const { AtomicSampleSlot::new() }; RING_CAPACITY],
    };

    struct RunningSession {
        thread_id: u32,
        duplicated_event: isize,
        join_handle: Option<JoinHandle<()>>,
    }

    static LIFECYCLE_LOCK: Mutex<Option<RunningSession>> = Mutex::new(None);
    static DRAIN_LOCK: Mutex<()> = Mutex::new(());

    const fn hresult_from_win32(error: u32) -> i32 {
        if error == 0 {
            DESKBOX_NATIVE_S_OK
        } else if (error & 0x8000_0000) != 0 {
            error as i32
        } else {
            ((error & 0x0000_FFFF) | 0x8007_0000) as i32
        }
    }

    unsafe extern "system" fn low_level_mouse_proc(
        n_code: i32,
        w_param: WPARAM,
        l_param: LPARAM,
    ) -> LRESULT {
        // Pure machine-code fast path: no CLR entry, no heap allocation, no lock.
        let now_ticks = unsafe { GetTickCount64() };
        SHARED.last_callback_ticks.store(now_ticks, Ordering::Relaxed);

        let raw_hook = SHARED.active_hook_handle.load(Ordering::Relaxed);
        let hhk = if raw_hook == 0 {
            None
        } else {
            Some(HHOOK(raw_hook as *mut c_void))
        };

        if n_code >= 0
            && l_param.0 != 0
            && w_param.0 == WM_LBUTTONDOWN as usize
            && !SHARED.stop_requested.load(Ordering::Relaxed)
        {
            // SAFETY: Windows guarantees a valid MSLLHOOKSTRUCT for n_code >= 0.
            let data = unsafe { *(l_param.0 as *const MSLLHOOKSTRUCT) };
            SHARED.mouse_down_count.fetch_add(1, Ordering::Relaxed);
            if (data.flags & LLMHF_INJECTED_FLAG) != 0 {
                SHARED.injected_count.fetch_add(1, Ordering::Relaxed);
            }

            let write_idx = SHARED.write_index.load(Ordering::Relaxed);
            let read_idx = SHARED.read_index.load(Ordering::Acquire);
            if write_idx.wrapping_sub(read_idx) < RING_CAPACITY as u32 {
                let slot = &SHARED.ring[(write_idx as usize) & RING_MASK];
                slot.pt_x.store(data.pt.x, Ordering::Relaxed);
                slot.pt_y.store(data.pt.y, Ordering::Relaxed);
                slot.event_time.store(data.time, Ordering::Relaxed);
                slot.flags.store(data.flags, Ordering::Relaxed);
                SHARED
                    .write_index
                    .store(write_idx.wrapping_add(1), Ordering::Release);

                let evt = SHARED.notify_event_handle.load(Ordering::Acquire);
                if evt != 0 {
                    unsafe {
                        let _ = SetEvent(HANDLE(evt as *mut c_void));
                    }
                }
            } else {
                SHARED.dropped_count.fetch_add(1, Ordering::Relaxed);
            }
        }

        unsafe { CallNextHookEx(hhk, n_code, w_param, l_param) }
    }

    fn try_pin_hot_hook_pages() {
        unsafe {
            let _ = VirtualLock(
                (&SHARED as *const MouseHookShared).cast(),
                size_of::<MouseHookShared>(),
            );
            let fn_addr = low_level_mouse_proc as *const () as usize;
            let page_base = fn_addr & !0xFFFusize;
            let _ = VirtualLock(page_base as *const c_void, 4096);
        }
    }

    fn resolve_hook_module_instance() -> Option<HINSTANCE> {
        let mut module = HMODULE::default();
        let fn_ptr = low_level_mouse_proc as *const () as *const u16;
        if unsafe {
            GetModuleHandleExW(
                GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS
                    | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                PCWSTR(fn_ptr),
                &mut module,
            )
        }
        .is_ok()
            && !module.is_invalid()
        {
            return Some(module.into());
        }

        unsafe { GetModuleHandleW(None) }.ok().map(Into::into)
    }

    fn clear_ring_buffer() {
        let _drain_guard = DRAIN_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        let write_idx = SHARED.write_index.load(Ordering::Acquire);
        SHARED.read_index.store(write_idx, Ordering::Release);
    }

    fn stop_session_locked(slot: &mut Option<RunningSession>) {
        SHARED.stop_requested.store(true, Ordering::Release);
        let Some(mut session) = slot.take() else {
            SHARED.active_hook_handle.store(0, Ordering::Release);
            SHARED.notify_event_handle.store(0, Ordering::Release);
            SHARED.thread_id.store(0, Ordering::Release);
            SHARED.thread_alive.store(false, Ordering::Release);
            clear_ring_buffer();
            return;
        };

        SHARED.notify_event_handle.store(0, Ordering::Release);

        if session.thread_id != 0 {
            unsafe {
                let _ = PostThreadMessageW(session.thread_id, WM_QUIT, WPARAM(0), LPARAM(0));
            }
        }

        // Wait briefly for cooperative GetMessageW exit; if the pump was stalled,
        // unhook from here and post WM_QUIT again before joining.
        let deadline = std::time::Instant::now() + Duration::from_millis(450);
        while SHARED.thread_alive.load(Ordering::Acquire) && std::time::Instant::now() < deadline {
            std::thread::sleep(Duration::from_millis(5));
        }

        if SHARED.thread_alive.load(Ordering::Acquire) {
            let leftover_hook = SHARED.active_hook_handle.swap(0, Ordering::AcqRel);
            if leftover_hook != 0 {
                unsafe {
                    let _ = UnhookWindowsHookEx(HHOOK(leftover_hook as *mut c_void));
                }
            }
            if session.thread_id != 0 {
                unsafe {
                    let _ = PostThreadMessageW(session.thread_id, WM_QUIT, WPARAM(0), LPARAM(0));
                }
            }
        }

        if let Some(handle) = session.join_handle.take() {
            let _ = handle.join();
        }

        if session.duplicated_event != 0 {
            unsafe {
                let _ = CloseHandle(HANDLE(session.duplicated_event as *mut c_void));
            }
        }

        SHARED.active_hook_handle.store(0, Ordering::Release);
        SHARED.thread_id.store(0, Ordering::Release);
        SHARED.thread_alive.store(false, Ordering::Release);
        clear_ring_buffer();
    }

    fn fill_snapshot(result: &mut DeskBoxInputHookResultV1) {
        let alive = SHARED.thread_alive.load(Ordering::Acquire)
            && SHARED.active_hook_handle.load(Ordering::Acquire) != 0;
        result.is_active = u32::from(alive);
        result.thread_id = if alive {
            SHARED.thread_id.load(Ordering::Acquire)
        } else {
            0
        };
        result.last_callback_ticks = SHARED.last_callback_ticks.load(Ordering::Relaxed);
        result.mouse_down_count = SHARED.mouse_down_count.load(Ordering::Relaxed);
        result.injected_count = SHARED.injected_count.load(Ordering::Relaxed);
        result.dropped_count = SHARED.dropped_count.load(Ordering::Relaxed);
    }

    fn start_mouse_hook(
        request: &DeskBoxInputHookRequestV1,
        result: &mut DeskBoxInputHookResultV1,
    ) -> u32 {
        let mut session_guard = LIFECYCLE_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        stop_session_locked(&mut session_guard);

        let mut duplicated_event_raw: isize = 0;
        if request.notify_event_handle != 0 {
            let source = HANDLE(request.notify_event_handle as usize as *mut c_void);
            if source.is_invalid() || source.0.is_null() {
                result.status = DESKBOX_NATIVE_STATUS_INVALID_ARGUMENT;
                result.operation_hresult = DESKBOX_NATIVE_E_INVALIDARG;
                return DESKBOX_NATIVE_STATUS_INVALID_ARGUMENT;
            }
            let current_process = unsafe { GetCurrentProcess() };
            let mut duplicated = HANDLE::default();
            if unsafe {
                DuplicateHandle(
                    current_process,
                    source,
                    current_process,
                    &mut duplicated,
                    0,
                    false,
                    DUPLICATE_SAME_ACCESS,
                )
            }
            .is_err()
                || duplicated.is_invalid()
                || duplicated.0.is_null()
            {
                let err = unsafe { GetLastError() }.0;
                let code = if err == 0 { 6 } else { err };
                result.status = DESKBOX_NATIVE_STATUS_OPERATION_FAILED;
                result.win32_error = code;
                result.operation_hresult = hresult_from_win32(code);
                return DESKBOX_NATIVE_STATUS_OPERATION_FAILED;
            }
            duplicated_event_raw = duplicated.0 as isize;
        }

        SHARED.stop_requested.store(false, Ordering::Release);
        SHARED.write_index.store(0, Ordering::Release);
        SHARED.read_index.store(0, Ordering::Release);
        SHARED
            .notify_event_handle
            .store(duplicated_event_raw, Ordering::Release);

        let (startup_tx, startup_rx) = mpsc::sync_channel::<Result<u32, u32>>(1);
        let spawned = std::thread::Builder::new()
            .name("deskbox-native-mouse-ll".to_string())
            .stack_size(256 * 1024)
            .spawn(move || {
                unsafe {
                    let _ = SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_ABOVE_NORMAL);
                }
                try_pin_hot_hook_pages();

                let tid = unsafe { GetCurrentThreadId() };
                unsafe {
                    let mut msg = MSG::default();
                    let _ = PeekMessageW(&mut msg, None, 0, 0, PM_NOREMOVE);
                }

                let hinstance = resolve_hook_module_instance();
                let hook_res =
                    unsafe { SetWindowsHookExW(WH_MOUSE_LL, Some(low_level_mouse_proc), hinstance, 0) };
                let hook = match hook_res {
                    Ok(h) if !h.is_invalid() && !h.0.is_null() => h,
                    Ok(_) => {
                        let err = unsafe { GetLastError() }.0;
                        let _ = startup_tx.send(Err(if err == 0 { 1400 } else { err }));
                        return;
                    }
                    Err(error) => {
                        let raw_hr = error.code().0 as u32;
                        let win32 = if (raw_hr & 0xFFFF_0000) == 0x8007_0000 {
                            raw_hr & 0xFFFF
                        } else if raw_hr == 0 {
                            1400
                        } else {
                            raw_hr
                        };
                        let _ = startup_tx.send(Err(win32));
                        return;
                    }
                };

                SHARED.thread_id.store(tid, Ordering::Release);
                SHARED
                    .active_hook_handle
                    .store(hook.0 as isize, Ordering::Release);
                SHARED.thread_alive.store(true, Ordering::Release);

                if startup_tx.send(Ok(tid)).is_err() || SHARED.stop_requested.load(Ordering::Acquire) {
                    let raw = SHARED.active_hook_handle.swap(0, Ordering::AcqRel);
                    if raw != 0 {
                        unsafe {
                            let _ = UnhookWindowsHookEx(HHOOK(raw as *mut c_void));
                        }
                    }
                    SHARED.thread_alive.store(false, Ordering::Release);
                    SHARED.thread_id.store(0, Ordering::Release);
                    return;
                }

                unsafe {
                    let mut message = MSG::default();
                    while GetMessageW(&mut message, None, 0, 0).0 > 0 {
                        let _ = TranslateMessage(&message);
                        DispatchMessageW(&message);
                    }
                }

                let raw = SHARED.active_hook_handle.swap(0, Ordering::AcqRel);
                if raw != 0 {
                    unsafe {
                        let _ = UnhookWindowsHookEx(HHOOK(raw as *mut c_void));
                    }
                }
                SHARED.thread_alive.store(false, Ordering::Release);
                SHARED.thread_id.store(0, Ordering::Release);
            });

        let join_handle = match spawned {
            Ok(h) => h,
            Err(_) => {
                SHARED.notify_event_handle.store(0, Ordering::Release);
                if duplicated_event_raw != 0 {
                    unsafe {
                        let _ = CloseHandle(HANDLE(duplicated_event_raw as *mut c_void));
                    }
                }
                result.status = DESKBOX_NATIVE_STATUS_OPERATION_FAILED;
                result.win32_error = 8; // ERROR_NOT_ENOUGH_MEMORY
                result.operation_hresult = hresult_from_win32(8);
                return DESKBOX_NATIVE_STATUS_OPERATION_FAILED;
            }
        };

        match startup_rx.recv_timeout(STARTUP_TIMEOUT) {
            Ok(Ok(tid)) => {
                *session_guard = Some(RunningSession {
                    thread_id: tid,
                    duplicated_event: duplicated_event_raw,
                    join_handle: Some(join_handle),
                });
                fill_snapshot(result);
                DESKBOX_NATIVE_STATUS_OK
            }
            Ok(Err(win32_err)) => {
                let _ = join_handle.join();
                SHARED.notify_event_handle.store(0, Ordering::Release);
                if duplicated_event_raw != 0 {
                    unsafe {
                        let _ = CloseHandle(HANDLE(duplicated_event_raw as *mut c_void));
                    }
                }
                let code = if win32_err == 0 { 1400 } else { win32_err };
                result.status = DESKBOX_NATIVE_STATUS_OPERATION_FAILED;
                result.win32_error = code;
                result.operation_hresult = hresult_from_win32(code);
                DESKBOX_NATIVE_STATUS_OPERATION_FAILED
            }
            Err(_) => {
                let mut temp = Some(RunningSession {
                    thread_id: SHARED.thread_id.load(Ordering::Acquire),
                    duplicated_event: duplicated_event_raw,
                    join_handle: Some(join_handle),
                });
                stop_session_locked(&mut temp);
                result.status = DESKBOX_NATIVE_STATUS_OPERATION_FAILED;
                result.win32_error = 1460; // ERROR_TIMEOUT
                result.operation_hresult = hresult_from_win32(1460);
                DESKBOX_NATIVE_STATUS_OPERATION_FAILED
            }
        }
    }

    fn stop_mouse_hook(result: &mut DeskBoxInputHookResultV1) -> u32 {
        let mut session_guard = LIFECYCLE_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        stop_session_locked(&mut session_guard);
        fill_snapshot(result);
        DESKBOX_NATIVE_STATUS_OK
    }

    unsafe fn query_and_drain_mouse_hook(
        request: &DeskBoxInputHookRequestV1,
        result: &mut DeskBoxInputHookResultV1,
    ) -> u32 {
        let mut drained = 0u32;
        if request.sample_capacity > 0 && !request.samples_buffer.is_null() {
            let _drain_guard = DRAIN_LOCK.lock().unwrap_or_else(|e| e.into_inner());
            let max_items = request
                .sample_capacity
                .min(DESKBOX_INPUT_HOOK_MAX_SAMPLE_CAPACITY);
            let mut read_idx = SHARED.read_index.load(Ordering::Relaxed);
            let write_idx = SHARED.write_index.load(Ordering::Acquire);
            while drained < max_items && read_idx != write_idx {
                let slot = &SHARED.ring[(read_idx as usize) & RING_MASK];
                let sample = DeskBoxMouseDownSampleV1 {
                    pt_x: slot.pt_x.load(Ordering::Relaxed),
                    pt_y: slot.pt_y.load(Ordering::Relaxed),
                    event_time: slot.event_time.load(Ordering::Relaxed),
                    flags: slot.flags.load(Ordering::Relaxed),
                };
                // SAFETY: Caller guarantees writable capacity for sample_capacity elements.
                unsafe {
                    request.samples_buffer.add(drained as usize).write(sample);
                }
                read_idx = read_idx.wrapping_add(1);
                drained += 1;
            }
            if drained > 0 {
                SHARED.read_index.store(read_idx, Ordering::Release);
            }
        }

        result.drained_sample_count = drained;
        fill_snapshot(result);
        DESKBOX_NATIVE_STATUS_OK
    }

    pub(crate) unsafe fn execute(
        request: &DeskBoxInputHookRequestV1,
        result: &mut DeskBoxInputHookResultV1,
    ) -> u32 {
        match request.operation {
            DESKBOX_INPUT_HOOK_OPERATION_START_MOUSE_LL => start_mouse_hook(request, result),
            DESKBOX_INPUT_HOOK_OPERATION_STOP_MOUSE_LL => stop_mouse_hook(result),
            DESKBOX_INPUT_HOOK_OPERATION_QUERY_AND_DRAIN_MOUSE_LL => unsafe {
                query_and_drain_mouse_hook(request, result)
            },
            _ => {
                result.status = DESKBOX_NATIVE_STATUS_INVALID_ARGUMENT;
                result.operation_hresult = DESKBOX_NATIVE_E_INVALIDARG;
                DESKBOX_NATIVE_STATUS_INVALID_ARGUMENT
            }
        }
    }
}

#[cfg(windows)]
pub(crate) use imp::execute;
