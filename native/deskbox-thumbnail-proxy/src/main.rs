#[cfg(not(windows))]
fn main() {
    std::process::exit(2);
}

#[cfg(windows)]
mod media_session;

#[cfg(windows)]
mod windows_proxy {
    mod extension_menu;
    mod shell_launch;
    mod webp;
    use std::{
        cell::RefCell,
        ffi::{OsStr, OsString, c_void},
        io::{self, BufRead, Read, Write},
        mem::size_of,
        os::windows::{
            ffi::{OsStrExt, OsStringExt},
            io::{FromRawHandle, IntoRawHandle, RawHandle},
        },
        path::{Path, PathBuf},
        sync::{
            Arc, Mutex, OnceLock,
            atomic::{AtomicBool, AtomicI8, AtomicIsize, AtomicU32, Ordering},
            mpsc,
        },
        time::{Duration, Instant},
    };

    use windows::{
        Win32::{
            Foundation::{
                COLORREF, CloseHandle, DUPLICATE_SAME_ACCESS, DuplicateHandle,
                GetHandleInformation, HANDLE, HWND, LPARAM, LRESULT, POINT, SIZE, WPARAM,
            },
            Graphics::Gdi::{
                AC_SRC_ALPHA, AC_SRC_OVER, AlphaBlend, BI_RGB, BITMAP, BITMAPINFO, BLENDFUNCTION,
                CreateCompatibleDC, DIB_RGB_COLORS, DeleteDC, DeleteObject, GetDC, GetDIBits,
                GetObjectW, HBITMAP, HGDIOBJ, ReleaseDC, SelectObject,
            },
            Storage::FileSystem::{
                FILE_ATTRIBUTE_DIRECTORY, FILE_ATTRIBUTE_OFFLINE,
                FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS, FILE_ATTRIBUTE_RECALL_ON_OPEN,
                FILE_FLAGS_AND_ATTRIBUTES, GetFileAttributesExW, GetFileExInfoStandard,
                WIN32_FILE_ATTRIBUTE_DATA,
            },
            System::{
                Com::{
                    CLSCTX_INPROC_SERVER, COINIT_APARTMENTTHREADED, CoCreateInstance,
                    CoInitializeEx, CoTaskMemFree, CoUninitialize,
                },
                Console::{GetStdHandle, STD_OUTPUT_HANDLE, SetStdHandle},
                DataExchange::GetClipboardOwner,
                LibraryLoader::{
                    GetModuleHandleW, GetProcAddress, LOAD_LIBRARY_SEARCH_SYSTEM32, LoadLibraryExW,
                },
                Ole::{OleFlushClipboard, OleInitialize, OleUninitialize},
                Threading::{
                    CreateEventW, GetCurrentProcess, GetCurrentProcessId, GetCurrentThreadId,
                    SetEvent,
                },
            },
            UI::{
                Controls::{IImageList, ILD_TRANSPARENT, SetWindowTheme},
                HiDpi::{
                    DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2, SetProcessDpiAwarenessContext,
                },
                Input::KeyboardAndMouse::{GetKeyState, VK_CONTROL, VK_ESCAPE, VK_SHIFT},
                Shell::{
                    CMF_EXPLORE, CMF_ITEMMENU, CMF_NORMAL, CMIC_MASK_CONTROL_DOWN,
                    CMIC_MASK_PTINVOKE, CMIC_MASK_SHIFT_DOWN, CMINVOKECOMMANDINFOEX,
                    Common::{COMDLG_FILTERSPEC, ITEMIDLIST},
                    FILEOPENDIALOGOPTIONS, FOS_ALLOWMULTISELECT, FOS_FILEMUSTEXIST,
                    FOS_FORCEFILESYSTEM, FOS_NODEREFERENCELINKS, FOS_NOREADONLYRETURN,
                    FOS_OVERWRITEPROMPT, FOS_PATHMUSTEXIST, FOS_PICKFOLDERS, FileOpenDialog,
                    FileSaveDialog, GCS_VERBA, GCS_VERBW, IContextMenu, IContextMenu2,
                    IContextMenu3, IFileOpenDialog, IFileSaveDialog, IShellFolder, IShellItem,
                    IShellItemArray, IShellItemImageFactory, SHBindToParent,
                    SHCreateItemFromParsingName, SHFILEINFOW, SHGFI_ADDOVERLAYS, SHGFI_ICON,
                    SHGFI_LARGEICON, SHGFI_OVERLAYINDEX, SHGFI_SYSICONINDEX, SHGetFileInfoW,
                    SHGetImageList, SHIL_EXTRALARGE, SHIL_JUMBO, SHParseDisplayName,
                    SIGDN_FILESYSPATH, SIIGBF_BIGGERSIZEOK, SIIGBF_ICONONLY, SIIGBF_SCALEUP,
                    SIIGBF_THUMBNAILONLY,
                },
                WindowsAndMessaging::{
                    ASFW_ANY, AllowSetForegroundWindow, AppendMenuW, CallNextHookEx,
                    CreatePopupMenu, CreateWindowExW, DefWindowProcW, DeleteMenu, DestroyIcon,
                    DestroyMenu, DestroyWindow, DispatchMessageW, EnumWindows, GetClassNameW,
                    GetIconInfo, GetMenuItemCount, GetMenuItemInfoW, GetMessageW,
                    GetWindowThreadProcessId, HICON, HMENU, HWND_NOTOPMOST, HWND_TOPMOST, ICONINFO,
                    InsertMenuItemW, LWA_ALPHA, MENUITEMINFOW, MF_BYPOSITION, MF_SEPARATOR,
                    MFT_SEPARATOR, MFT_STRING, MIIM_FTYPE, MIIM_ID, MIIM_STRING, MSG,
                    MSLLHOOKSTRUCT, MWMO_INPUTAVAILABLE, MsgWaitForMultipleObjectsEx, PM_REMOVE,
                    PeekMessageW, PostMessageW, PostThreadMessageW, QS_ALLINPUT, RegisterClassW,
                    SW_SHOWNORMAL, SWP_NOACTIVATE, SWP_NOMOVE, SWP_NOSIZE, SetForegroundWindow,
                    SetLayeredWindowAttributes, SetWindowPos, SetWindowsHookExW, ShowWindow,
                    TPM_RETURNCMD, TrackPopupMenuEx, TranslateMessage, UnhookWindowsHookEx,
                    WH_MOUSE_LL, WINDOW_STYLE, WM_CLOSE, WM_DRAWITEM, WM_INITMENUPOPUP, WM_KEYDOWN,
                    WM_KEYUP, WM_LBUTTONDOWN, WM_MBUTTONDOWN, WM_MEASUREITEM, WM_MENUCHAR, WM_NULL,
                    WM_QUIT, WM_RBUTTONDOWN, WM_XBUTTONDOWN, WNDCLASSW, WS_EX_LAYERED,
                    WS_EX_TOOLWINDOW, WS_EX_TOPMOST, WS_EX_TRANSPARENT, WS_POPUP, WindowFromPoint,
                },
            },
        },
        core::{BOOL, Interface, PCSTR, PCWSTR, PSTR, PWSTR},
    };

    const MIN_THUMBNAIL_SIZE: i32 = 24;
    const MAX_THUMBNAIL_SIZE: i32 = 512;
    const BITMAP_FILE_HEADER_SIZE: usize = 14;
    const BITMAP_V5_HEADER_SIZE: usize = 124;
    const BITMAP_PIXEL_OFFSET: usize = BITMAP_FILE_HEADER_SIZE + BITMAP_V5_HEADER_SIZE;
    const BI_BITFIELDS: u32 = 3;
    const LCS_SRGB: u32 = 0x7352_4742;
    const LCS_GM_IMAGES: u32 = 4;
    const CONTEXT_MENU_EXIT_INVOKED: i32 = 0;
    const CONTEXT_MENU_EXIT_CANCELLED: i32 = 2;
    const CONTEXT_MENU_EXIT_FAILED: i32 = 3;
    // Exit code 4 is reserved for proxy-level failures from main(); menu
    // protocol codes start above it.
    const CONTEXT_MENU_FIRST_COMMAND_ID: u32 = 1;
    const CONTEXT_MENU_LAST_COMMAND_ID: u32 = 0x7000;
    // Host custom menu items live in a reserved id range ABOVE the range the
    // Shell handlers are offered, so a handler can never collide with them
    // (Raymond Chen, "How to host an IContextMenu, part 9 - Adding custom
    // commands"). 0x7001 is "rename", which is a view-host verb no pure
    // IContextMenu surfaces; the host labels and executes it itself.
    const CONTEXT_MENU_CUSTOM_COMMAND_FIRST: u32 = 0x7001;
    const CONTEXT_MENU_CUSTOM_RENAME_COMMAND_ID: u32 = CONTEXT_MENU_CUSTOM_COMMAND_FIRST;
    const CONTEXT_MENU_CUSTOM_LABEL_MAX_LEN: usize = 256;
    const CONTEXT_MENU_EXIT_CUSTOM_COMMAND: i32 = 5;
    // Classified InvokeCommand failures so the host can say more than "the
    // operation did not complete". E_FAIL from InvokeCommand is the documented
    // "this handler does not own that command" signal, not a transport error.
    const CONTEXT_MENU_EXIT_FAILED_UNSUPPORTED: i32 = 6;
    const CONTEXT_MENU_EXIT_FAILED_CANCELLED: i32 = 7;
    const CONTEXT_MENU_EXIT_FAILED_ACCESS_DENIED: i32 = 8;
    const CONTEXT_MENU_INVOKE_GRACE: Duration = Duration::from_millis(2000);
    // windows-rs does not generate this mask; the value is from shobjidl_core.
    const CMIC_MASK_UNICODE: u32 = 0x0004_0000;
    const CONTEXT_MENU_SERVER_MAX_MENUS: u32 = 50;
    const CONTEXT_MENU_SERVER_MAX_CONSECUTIVE_FAILURES: u32 = 3;
    const CONTEXT_MENU_SERVER_POLL: Duration = Duration::from_millis(100);
    const CONTEXT_MENU_WARMUP_PATH: &str = r"C:\";
    // Batch extraction protocol: the client writes a count-prefixed manifest
    // to stdin and the proxy streams one length-prefixed result frame per
    // request to stdout in manifest order.
    const EXTRACT_BATCH_MAGIC: u32 = 0x4458_4231; // "1BXD" as bytes, "DXB1" logical
    const EXTRACT_BATCH_VERSION: u32 = 1;
    const EXTRACT_BATCH_MAX_REQUESTS: u32 = 64;
    const EXTRACT_BATCH_MAX_PATH_BYTES: usize = 64 * 1024;
    const TPM_LEFTALIGN: u32 = 0x0000;
    const TPM_RIGHTBUTTON: u32 = 0x0002;
    const TPM_VERTICAL: u32 = 0x0040;

    thread_local! {
        static ACTIVE_CONTEXT_MENU: RefCell<Option<ContextMenuMessageHandler>> =
            const { RefCell::new(None) };
        static LAST_INVOKE_FAILURE_VERB: RefCell<Option<String>> =
            const { RefCell::new(None) };
    }

    /// Owner window of the menu that is currently on screen (0 when none).
    /// The low-level mouse hook reads it to know where to post the cancel key.
    static ACTIVE_MENU_OWNER: AtomicIsize = AtomicIsize::new(0);
    /// Set by the mouse hook when it, rather than the user, ended the menu.
    static MENU_CANCELLED_BY_OUTSIDE_CLICK: AtomicBool = AtomicBool::new(false);
    /// Whether the last menu reached the foreground and got an input hook.
    static MENU_FOREGROUND_OK: AtomicBool = AtomicBool::new(false);
    static MENU_HOOK_INSTALLED: AtomicBool = AtomicBool::new(false);
    /// HRESULT of the last failed InvokeCommand (0 when none), surfaced in the
    /// server "result" line for diagnostics.
    static LAST_INVOKE_FAILURE_HR: AtomicU32 = AtomicU32::new(0);

    /// Window class of every Win32 menu, including the Shell menu we host.
    const MENU_WINDOW_CLASS: &str = "#32768";

    // Classic Win32 menus can only be themed through uxtheme's undocumented
    // ordinal exports; Microsoft ships no supported API for this and uses the
    // same private entry points for File Explorer's own dark menus. DeskBox
    // targets Windows 10 22621 and later, where these ordinals are stable.
    const UXTHEME_PREFERRED_APP_MODE_ORDINAL: usize = 135;
    const UXTHEME_ALLOW_DARK_MODE_FOR_WINDOW_ORDINAL: usize = 133;
    const UXTHEME_FLUSH_MENU_THEMES_ORDINAL: usize = 136;
    const UXTHEME_REFRESH_COLOR_POLICY_ORDINAL: usize = 104;
    const PREFERRED_APP_MODE_FORCE_DARK: i32 = 2;
    const PREFERRED_APP_MODE_FORCE_LIGHT: i32 = 3;
    const MENU_THEME_DARK: &str = "DarkMode_Explorer";
    const MENU_THEME_LIGHT: &str = "Explorer";

    type SetPreferredAppModeFn = unsafe extern "system" fn(i32) -> i32;
    type AllowDarkModeForWindowFn = unsafe extern "system" fn(HWND, BOOL) -> BOOL;
    type FlushMenuThemesFn = unsafe extern "system" fn();
    type RefreshColorPolicyFn = unsafe extern "system" fn();

    struct MenuThemeApi {
        set_preferred_app_mode: SetPreferredAppModeFn,
        allow_dark_mode_for_window: Option<AllowDarkModeForWindowFn>,
        flush_menu_themes: Option<FlushMenuThemesFn>,
        refresh_color_policy: Option<RefreshColorPolicyFn>,
    }

    static MENU_THEME_API: OnceLock<Option<MenuThemeApi>> = OnceLock::new();
    /// Last process-wide menu theme applied: -1 unknown, 0 light, 1 dark.
    static APPLIED_MENU_THEME: AtomicI8 = AtomicI8::new(-1);
    static MENU_THEME_UNAVAILABLE_LOGGED: AtomicBool = AtomicBool::new(false);

    #[derive(Clone, Copy, Debug)]
    enum ExtractionMode {
        Thumbnail,
        Icon,
        IconWithOverlays,
    }

    #[derive(Debug)]
    enum ProxyRequest {
        SelfTest,
        Webp {
            path: PathBuf,
            size: i32,
        },
        ShellLaunch {
            receipt: bool,
        },
        Extract {
            path: PathBuf,
            size: i32,
            mode: ExtractionMode,
        },
        ExtractBatch,
        ExtractStream,
        ContextMenu {
            background: bool,
            path: PathBuf,
            screen_x: i32,
            screen_y: i32,
            dark: bool,
            rename_label: Option<String>,
        },
        ContextMenuItems(Vec<PathBuf>),
        ContextMenuServer {
            dark: bool,
        },
        MediaSessionServer,
        PickFolder {
            anchor_x: i32,
            anchor_y: i32,
            dark: bool,
            watch_stdin: bool,
            top_most: bool,
        },
        PickFiles {
            anchor_x: i32,
            anchor_y: i32,
            default_folder: Option<PathBuf>,
            filter_spec: Option<String>,
            allow_multi_select: bool,
            no_dereference_links: bool,
            dark: bool,
            watch_stdin: bool,
            top_most: bool,
        },
        PickSaveFile {
            anchor_x: i32,
            anchor_y: i32,
            default_folder: Option<PathBuf>,
            default_name: Option<String>,
            default_extension: Option<String>,
            filter_entries: Vec<(String, String)>,
            dark: bool,
            watch_stdin: bool,
            top_most: bool,
        },
    }

    #[derive(Clone)]
    enum ContextMenuMessageHandler {
        ContextMenu2(IContextMenu2),
        ContextMenu3(IContextMenu3),
    }

    impl ContextMenuMessageHandler {
        unsafe fn handle(&self, message: u32, w_param: WPARAM, l_param: LPARAM) -> Option<LRESULT> {
            match self {
                Self::ContextMenu3(context_menu) => {
                    if message != WM_MENUCHAR && !is_context_menu2_message(message, w_param) {
                        return None;
                    }

                    let mut result = LRESULT(0);
                    // SAFETY: The interface and all menu messages stay on the
                    // same STA thread that created the Shell context menu.
                    unsafe {
                        context_menu
                            .HandleMenuMsg2(message, w_param, l_param, Some(&mut result))
                            .ok()?;
                    }
                    Some(result)
                }
                Self::ContextMenu2(context_menu) => {
                    if !is_context_menu2_message(message, w_param) {
                        return None;
                    }

                    // SAFETY: See the IContextMenu3 branch above.
                    unsafe { context_menu.HandleMenuMsg(message, w_param, l_param).ok()? };
                    Some(LRESULT(0))
                }
            }
        }
    }

    struct MenuGuard(windows::Win32::UI::WindowsAndMessaging::HMENU);

    impl Drop for MenuGuard {
        fn drop(&mut self) {
            // SAFETY: CreatePopupMenu returned this handle to the proxy.
            unsafe {
                let _ = DestroyMenu(self.0);
            }
        }
    }

    /// Owns the menu mouse hook from a dedicated thread. Low-level hook
    /// callbacks are serviced by the installing thread's message pump, so that
    /// thread must never block: while it does, the system stops delivering
    /// mouse input to the hook and the whole desktop input pipeline stutters
    /// (measured: injected events stop reaching the callback and the first
    /// pending call waits for the entire blocked span).
    struct MouseHookGuard {
        thread_id: u32,
        done: mpsc::Receiver<()>,
    }

    impl Drop for MouseHookGuard {
        fn drop(&mut self) {
            // SAFETY: Posting WM_QUIT to the hook thread ends its pump; the
            // thread unhooks itself before acknowledging.
            unsafe {
                let _ = PostThreadMessageW(self.thread_id, WM_QUIT, WPARAM(0), LPARAM(0));
            }
            let _ = self.done.recv_timeout(Duration::from_secs(2));
        }
    }

    /// Ends the hosted menu on any mouse press outside it. The Shell menu only
    /// dismisses itself through the activation and capture machinery, which
    /// DesktopBox's deliberately topmost, non-activating widget windows do not
    /// trigger, so the proxy watches input directly while a menu is up.
    unsafe extern "system" fn menu_mouse_hook_proc(
        code: i32,
        w_param: WPARAM,
        l_param: LPARAM,
    ) -> LRESULT {
        if code >= 0 {
            let message = w_param.0 as u32;
            let is_button_down = matches!(
                message,
                WM_LBUTTONDOWN | WM_RBUTTONDOWN | WM_MBUTTONDOWN | WM_XBUTTONDOWN
            );
            let owner = ACTIVE_MENU_OWNER.load(Ordering::Relaxed);
            if is_button_down && owner != 0 {
                // SAFETY: The hook delivers a fully populated MSLLHOOKSTRUCT.
                let info = unsafe { &*(l_param.0 as *const MSLLHOOKSTRUCT) };
                if !is_point_inside_hosted_menu(info.pt) {
                    MENU_CANCELLED_BY_OUTSIDE_CLICK.store(true, Ordering::Relaxed);
                    dismiss_open_menu(owner);
                }
            }
        }

        // SAFETY: Unhandled input must always continue down the hook chain.
        unsafe { CallNextHookEx(None, code, w_param, l_param) }
    }

    fn is_point_inside_hosted_menu(point: POINT) -> bool {
        let mut class_name = [0u16; 32];
        // SAFETY: WindowFromPoint returns the window under the point, or null.
        let window = unsafe { WindowFromPoint(point) };
        if window.0.is_null() {
            return false;
        }

        // SAFETY: The buffer is sized for the class name of a Win32 menu.
        let length = unsafe { GetClassNameW(window, &mut class_name) };
        if length <= 0 {
            return false;
        }

        let name = String::from_utf16_lossy(&class_name[..length as usize]);
        name == MENU_WINDOW_CLASS
    }

    fn install_menu_mouse_hook() -> Option<MouseHookGuard> {
        let (ready_sender, ready_receiver) = mpsc::channel::<Option<u32>>();
        let (done_sender, done_receiver) = mpsc::channel::<()>();
        std::thread::Builder::new()
            .name("menu-mouse-hook".to_string())
            .spawn(move || {
                let thread_id = unsafe { GetCurrentThreadId() };
                let hook = (|| {
                    // SAFETY: The module handle stays valid for the process
                    // lifetime and the hook procedure lives in it.
                    let module = unsafe { GetModuleHandleW(None) }.ok()?;
                    unsafe {
                        SetWindowsHookExW(
                            WH_MOUSE_LL,
                            Some(menu_mouse_hook_proc),
                            Some(module.into()),
                            0,
                        )
                        .ok()
                    }
                })();
                let _ = ready_sender.send(hook.map(|_| thread_id));

                if let Some(hook) = hook {
                    let mut message = MSG::default();
                    // SAFETY: A blocking GetMessage wait is what services
                    // low-level hook callbacks on this thread; it returns
                    // false only for WM_QUIT, after which the hook is removed.
                    while unsafe { GetMessageW(&mut message, None, 0, 0) }.as_bool() {
                        unsafe { DispatchMessageW(&message) };
                    }
                    // SAFETY: The hook was installed by this thread.
                    unsafe {
                        let _ = UnhookWindowsHookEx(hook);
                    }
                }

                let _ = done_sender.send(());
            })
            .ok()?;

        match ready_receiver.recv_timeout(Duration::from_secs(2)) {
            Ok(Some(thread_id)) => Some(MouseHookGuard {
                thread_id,
                done: done_receiver,
            }),
            _ => None,
        }
    }

    fn menu_theme_api() -> Option<&'static MenuThemeApi> {
        MENU_THEME_API.get_or_init(resolve_menu_theme_api).as_ref()
    }

    fn resolve_menu_theme_api() -> Option<MenuThemeApi> {
        let library: Vec<u16> = "uxtheme.dll"
            .encode_utf16()
            .chain(std::iter::once(0))
            .collect();
        // SAFETY: The library name is a valid wide string that lives for the
        // call; the returned module stays loaded for the process lifetime.
        let module =
            unsafe { LoadLibraryExW(PCWSTR(library.as_ptr()), None, LOAD_LIBRARY_SEARCH_SYSTEM32) }
                .ok()?;

        // SAFETY: Each ordinal is resolved to the documented-by-community
        // signature; a missing ordinal simply disables that step.
        unsafe {
            let set_preferred_app_mode = GetProcAddress(
                module,
                PCSTR(UXTHEME_PREFERRED_APP_MODE_ORDINAL as *const u8),
            )?;
            Some(MenuThemeApi {
                set_preferred_app_mode: std::mem::transmute::<
                    unsafe extern "system" fn() -> isize,
                    SetPreferredAppModeFn,
                >(set_preferred_app_mode),
                allow_dark_mode_for_window: GetProcAddress(
                    module,
                    PCSTR(UXTHEME_ALLOW_DARK_MODE_FOR_WINDOW_ORDINAL as *const u8),
                )
                .map(|function| {
                    std::mem::transmute::<
                        unsafe extern "system" fn() -> isize,
                        AllowDarkModeForWindowFn,
                    >(function)
                }),
                flush_menu_themes: GetProcAddress(
                    module,
                    PCSTR(UXTHEME_FLUSH_MENU_THEMES_ORDINAL as *const u8),
                )
                .map(|function| {
                    std::mem::transmute::<unsafe extern "system" fn() -> isize, FlushMenuThemesFn>(
                        function,
                    )
                }),
                refresh_color_policy:
                    GetProcAddress(
                        module,
                        PCSTR(UXTHEME_REFRESH_COLOR_POLICY_ORDINAL as *const u8),
                    )
                    .map(|function| {
                        std::mem::transmute::<
                            unsafe extern "system" fn() -> isize,
                            RefreshColorPolicyFn,
                        >(function)
                    }),
            })
        }
    }

    /// Switches the whole process into (or out of) dark menus.
    fn set_process_menu_theme(dark: bool) {
        let Some(api) = menu_theme_api() else {
            if !MENU_THEME_UNAVAILABLE_LOGGED.swap(true, Ordering::Relaxed) {
                eprintln!("menu theme unsupported: uxtheme ordinals unavailable");
            }
            return;
        };
        let desired: i8 = if dark { 1 } else { 0 };
        if APPLIED_MENU_THEME.load(Ordering::Relaxed) == desired {
            return;
        }

        // SAFETY: The ordinals were resolved from uxtheme and are called with
        // the argument shapes they are documented to take by their use in
        // Windows itself. A live change needs the color policy refresh before
        // the flush, otherwise the cached menu theme survives.
        let desired_mode = if dark {
            PREFERRED_APP_MODE_FORCE_DARK
        } else {
            PREFERRED_APP_MODE_FORCE_LIGHT
        };
        let previous = unsafe {
            if let Some(refresh) = api.refresh_color_policy {
                refresh();
            }
            let previous = (api.set_preferred_app_mode)(desired_mode);
            if let Some(flush) = api.flush_menu_themes {
                flush();
            }
            previous
        };
        // `previous` is the mode that was in force; logging it proves the
        // ordinal still resolves to the real SetPreferredAppMode.
        eprintln!(
            "menu theme applied dark={dark} mode={desired_mode} previous={previous} \
             extras={}{}{}",
            if api.refresh_color_policy.is_some() {
                "R"
            } else {
                "-"
            },
            if api.flush_menu_themes.is_some() {
                "F"
            } else {
                "-"
            },
            if api.allow_dark_mode_for_window.is_some() {
                "W"
            } else {
                "-"
            },
        );

        APPLIED_MENU_THEME.store(desired, Ordering::Relaxed);
    }

    /// Applies the requested theme to the menu owner window and, indirectly, to
    /// the menu popup that window owns.
    fn apply_menu_theme(owner: HWND, dark: bool) {
        set_process_menu_theme(dark);
        let Some(api) = menu_theme_api() else {
            return;
        };

        // SAFETY: The owner window belongs to this process and outlives the
        // menu; both calls accept any window handle.
        unsafe {
            if let Some(allow) = api.allow_dark_mode_for_window {
                let _ = allow(owner, BOOL::from(dark));
            }
            let theme: Vec<u16> = (if dark {
                MENU_THEME_DARK
            } else {
                MENU_THEME_LIGHT
            })
            .encode_utf16()
            .chain(std::iter::once(0))
            .collect();
            let _ = SetWindowTheme(owner, PCWSTR(theme.as_ptr()), PCWSTR::null());
        }
    }

    fn menu_dark_from_token(token: &str) -> bool {
        matches!(token, "dark" | "1" | "true")
    }

    struct WindowGuard(HWND);
    impl Drop for WindowGuard {
        fn drop(&mut self) {
            // SAFETY: CreateWindowExW returned this private, thread-affine
            // hidden window to the proxy.
            unsafe {
                let _ = DestroyWindow(self.0);
            }
        }
    }

    struct ItemIdListGuard(*mut ITEMIDLIST);

    impl Drop for ItemIdListGuard {
        fn drop(&mut self) {
            // SAFETY: SHParseDisplayName allocates the absolute PIDL with the
            // Shell allocator. The child PIDL returned by SHBindToParent points
            // inside this allocation and is deliberately not freed separately.
            unsafe { windows::Win32::UI::Shell::ILFree(Some(self.0)) };
        }
    }

    struct ComGuard;

    impl Drop for ComGuard {
        fn drop(&mut self) {
            // SAFETY: The guard is created only after a successful CoInitializeEx.
            unsafe { CoUninitialize() };
        }
    }

    struct OleGuard;

    impl Drop for OleGuard {
        fn drop(&mut self) {
            // SAFETY: The guard is created only after a successful OleInitialize.
            unsafe { OleUninitialize() };
        }
    }

    struct HandleGuard(HANDLE);

    impl Drop for HandleGuard {
        fn drop(&mut self) {
            if !self.0.is_invalid() && !self.0.0.is_null() {
                unsafe {
                    let _ = CloseHandle(self.0);
                }
            }
        }
    }

    struct BitmapGuard(HBITMAP);

    impl Drop for BitmapGuard {
        fn drop(&mut self) {
            // SAFETY: IShellItemImageFactory transfers ownership of the HBITMAP.
            unsafe {
                let _ = DeleteObject(HGDIOBJ(self.0.0));
            }
        }
    }

    struct IconGuard(HICON);

    impl Drop for IconGuard {
        fn drop(&mut self) {
            // SAFETY: SHGetFileInfoW returns an owned HICON when SHGFI_ICON is
            // requested. The handle is released after its bitmap was copied.
            unsafe {
                let _ = DestroyIcon(self.0);
            }
        }
    }

    struct IconInfoBitmapGuard(ICONINFO);

    impl Drop for IconInfoBitmapGuard {
        fn drop(&mut self) {
            // SAFETY: GetIconInfo creates both bitmap handles for the caller.
            unsafe {
                if !self.0.hbmColor.is_invalid() {
                    let _ = DeleteObject(HGDIOBJ(self.0.hbmColor.0));
                }
                if !self.0.hbmMask.is_invalid() {
                    let _ = DeleteObject(HGDIOBJ(self.0.hbmMask.0));
                }
            }
        }
    }

    pub fn run() -> Result<i32, String> {
        if std::env::args_os().nth(1).as_deref() == Some(OsStr::new("--shell-launch-v2")) {
            shell_launch::keep_receipt_private()?;
        }
        let _ = isolate_protocol_stdout();
        match parse_request()? {
            ProxyRequest::ShellLaunch { receipt } => {
                let _com = initialize_com()?;
                if receipt {
                    shell_launch::run_with_receipt()
                } else {
                    shell_launch::run()
                }
            }
            ProxyRequest::SelfTest => {
                let pixels = vec![
                    0x00, 0x00, 0xFF, 0xFF, 0x00, 0xFF, 0x00, 0xFF, 0xFF, 0x00, 0x00, 0xFF, 0xFF,
                    0xFF, 0xFF, 0xFF,
                ];
                write_stdout(&encode_bgra_as_bitmap_v5(2, 2, pixels)?)?;
                self_test_batch_manifest()?;
                Ok(0)
            }
            ProxyRequest::Webp { path, size } => {
                // A dedicated process: no Shell, COM or installed image codecs.
                // Never hold up an unrelated Explorer icon batch.
                match webp::thumbnail(&path, size) {
                    Ok(image) => {
                        write_stdout(&image)?;
                        Ok(0)
                    }
                    Err(webp::Failure::Invalid) => Ok(5),
                    Err(webp::Failure::Transient) => Ok(6),
                    Err(webp::Failure::Restricted) => Ok(7),
                }
            }
            ProxyRequest::Extract { path, size, mode } => {
                let _com = initialize_com()?;
                match extract_shell_image_payload(&path, size, mode) {
                    Ok(bytes) => {
                        write_stdout(&bytes)?;
                        Ok(0)
                    }
                    Err(ImageExtractionError::NoThumbnail) => Ok(5),
                    Err(ImageExtractionError::OnlineOnly) => Ok(7),
                    Err(ImageExtractionError::Failed(message)) => Err(message),
                }
            }
            ProxyRequest::ExtractBatch => run_extract_batch(false),
            ProxyRequest::ExtractStream => run_extract_batch(true),
            ProxyRequest::ContextMenu {
                background,
                path,
                screen_x,
                screen_y,
                dark,
                rename_label,
            } => {
                let target = if background {
                    MenuTarget::Background
                } else {
                    MenuTarget::Item(rename_label.as_deref())
                };
                match show_context_menu(&path, screen_x, screen_y, dark, target) {
                    Ok(exit_code) => Ok(exit_code),
                    Err(error) => {
                        eprintln!("{error}");
                        Ok(CONTEXT_MENU_EXIT_FAILED)
                    }
                }
            }
            ProxyRequest::ContextMenuItems(paths) => extension_menu::run(&paths),
            ProxyRequest::ContextMenuServer { dark } => run_context_menu_server(dark),
            ProxyRequest::MediaSessionServer => crate::media_session::run_media_session_server(),
            ProxyRequest::PickFolder {
                anchor_x,
                anchor_y,
                dark,
                watch_stdin,
                top_most,
            } => run_pick_folder(anchor_x, anchor_y, dark, watch_stdin, top_most),
            ProxyRequest::PickFiles {
                anchor_x,
                anchor_y,
                default_folder,
                filter_spec,
                allow_multi_select,
                no_dereference_links,
                dark,
                watch_stdin,
                top_most,
            } => run_pick_files(
                anchor_x,
                anchor_y,
                default_folder.as_deref(),
                filter_spec.as_deref(),
                allow_multi_select,
                no_dereference_links,
                dark,
                watch_stdin,
                top_most,
            ),
            ProxyRequest::PickSaveFile {
                anchor_x,
                anchor_y,
                default_folder,
                default_name,
                default_extension,
                filter_entries,
                dark,
                watch_stdin,
                top_most,
            } => run_pick_save_file(
                anchor_x,
                anchor_y,
                default_folder.as_deref(),
                default_name.as_deref(),
                default_extension.as_deref(),
                &filter_entries,
                dark,
                watch_stdin,
                top_most,
            ),
        }
    }

    fn parse_request() -> Result<ProxyRequest, String> {
        parse_request_from(std::env::args_os().skip(1))
    }

    fn parse_request_from(
        mut arguments: impl Iterator<Item = OsString>,
    ) -> Result<ProxyRequest, String> {
        let mut first = arguments
            .next()
            .ok_or_else(|| "missing path argument".to_string())?;
        if first == "--shell-launch-v1" || first == "--shell-launch-v2" {
            if arguments.next().is_some() {
                return Err("unexpected extra arguments".to_owned());
            }
            return Ok(ProxyRequest::ShellLaunch {
                receipt: first == "--shell-launch-v2",
            });
        }
        if first == "--webp" {
            let path = PathBuf::from(arguments.next().ok_or("missing WebP path")?);
            let size = arguments
                .next()
                .and_then(|value| value.to_str()?.parse::<i32>().ok())
                .ok_or("missing WebP size")?;
            if !path.is_absolute() || arguments.next().is_some() {
                return Err("expected an absolute WebP path and size".to_owned());
            }
            return Ok(ProxyRequest::Webp {
                path,
                size: size.clamp(MIN_THUMBNAIL_SIZE, MAX_THUMBNAIL_SIZE),
            });
        }
        if first == "--self-test" {
            if arguments.next().is_some() {
                return Err("unexpected extra arguments".to_string());
            }
            return Ok(ProxyRequest::SelfTest);
        }
        if first == "--context-menu-items" {
            let paths: Vec<_> = arguments.take(33).map(PathBuf::from).collect();
            if paths.is_empty()
                || paths.len() > 32
                || paths
                    .iter()
                    .any(|p| !p.is_absolute() || p.parent() != paths[0].parent())
            {
                return Err("expected 1-32 absolute paths in one directory".to_string());
            }
            return Ok(ProxyRequest::ContextMenuItems(paths));
        }
        if first == "--context-menu-server" {
            // The optional theme token selects the menu theme before any
            // window exists; later rounds may switch it.
            let dark = arguments
                .next()
                .map(|value| menu_dark_from_token(&value.to_string_lossy()))
                .unwrap_or(false);
            if arguments.next().is_some() {
                return Err("unexpected extra arguments".to_string());
            }
            return Ok(ProxyRequest::ContextMenuServer { dark });
        }
        if first == "--media-session-server" {
            if arguments.next().is_some() {
                return Err("unexpected extra arguments".to_string());
            }
            return Ok(ProxyRequest::MediaSessionServer);
        }
        if first == "--pick-folder" {
            let anchor_x = parse_coordinate(arguments.next(), "x")?;
            let anchor_y = parse_coordinate(arguments.next(), "y")?;
            let mut dark = false;
            let mut watch_stdin = false;
            let mut top_most = false;
            while let Some(arg) = arguments.next() {
                let text = arg.to_string_lossy();
                match text.as_ref() {
                    "--watch-stdin" => watch_stdin = true,
                    "--topmost" => top_most = true,
                    "--theme" => {
                        let token = arguments
                            .next()
                            .ok_or_else(|| "missing --theme value".to_string())?;
                        dark = menu_dark_from_token(&token.to_string_lossy());
                    }
                    "dark" | "light" | "1" | "0" | "true" | "false" => {
                        dark = menu_dark_from_token(&text);
                    }
                    _ => return Err("unexpected extra arguments".to_string()),
                }
            }
            return Ok(ProxyRequest::PickFolder {
                anchor_x,
                anchor_y,
                dark,
                watch_stdin,
                top_most,
            });
        }
        if first == "--pick-files" {
            let anchor_x = parse_coordinate(arguments.next(), "x")?;
            let anchor_y = parse_coordinate(arguments.next(), "y")?;
            let mut default_folder: Option<PathBuf> = None;
            let mut filter_spec: Option<String> = None;
            let mut allow_multi_select = true;
            let mut no_dereference_links = true;
            let mut dark = false;
            let mut watch_stdin = false;
            let mut top_most = false;
            while let Some(arg) = arguments.next() {
                let text = arg.to_string_lossy();
                match text.as_ref() {
                    "--watch-stdin" => watch_stdin = true,
                    "--topmost" => top_most = true,
                    "--single" => allow_multi_select = false,
                    "--dereference-links" => no_dereference_links = false,
                    "--theme" => {
                        let token = arguments
                            .next()
                            .ok_or_else(|| "missing --theme value".to_string())?;
                        dark = menu_dark_from_token(&token.to_string_lossy());
                    }
                    "--default-folder" => {
                        let folder = arguments
                            .next()
                            .ok_or_else(|| "missing --default-folder value".to_string())?
                            .to_string_lossy()
                            .into_owned();
                        if !folder.trim().is_empty() {
                            default_folder = Some(PathBuf::from(folder));
                        }
                    }
                    "--filter" => {
                        let raw_filter = arguments
                            .next()
                            .ok_or_else(|| "missing --filter value".to_string())?
                            .to_string_lossy()
                            .into_owned();
                        if !raw_filter.trim().is_empty() {
                            filter_spec = Some(raw_filter);
                        }
                    }
                    _ if default_folder.is_none() && !text.starts_with("--") => {
                        if !text.trim().is_empty() {
                            default_folder = Some(PathBuf::from(text.into_owned()));
                        }
                    }
                    _ => return Err("unexpected extra arguments".to_string()),
                }
            }
            return Ok(ProxyRequest::PickFiles {
                anchor_x,
                anchor_y,
                default_folder,
                filter_spec,
                allow_multi_select,
                no_dereference_links,
                dark,
                watch_stdin,
                top_most,
            });
        }
        if first == "--pick-save" {
            let anchor_x = parse_coordinate(arguments.next(), "x")?;
            let anchor_y = parse_coordinate(arguments.next(), "y")?;
            let mut default_folder: Option<PathBuf> = None;
            let mut default_name: Option<String> = None;
            let mut default_extension: Option<String> = None;
            let mut filter_entries: Vec<(String, String)> = Vec::new();
            let mut dark = false;
            let mut watch_stdin = false;
            let mut top_most = false;
            while let Some(arg) = arguments.next() {
                let text = arg.to_string_lossy();
                match text.as_ref() {
                    "--watch-stdin" => watch_stdin = true,
                    "--topmost" => top_most = true,
                    "--theme" => {
                        let token = arguments
                            .next()
                            .ok_or_else(|| "missing --theme value".to_string())?;
                        dark = menu_dark_from_token(&token.to_string_lossy());
                    }
                    "--default-folder" => {
                        let folder = arguments
                            .next()
                            .ok_or_else(|| "missing --default-folder value".to_string())?
                            .to_string_lossy()
                            .into_owned();
                        if !folder.trim().is_empty() {
                            default_folder = Some(PathBuf::from(folder));
                        }
                    }
                    "--default-name" => {
                        let name = arguments
                            .next()
                            .ok_or_else(|| "missing --default-name value".to_string())?
                            .to_string_lossy()
                            .into_owned();
                        if !name.trim().is_empty() {
                            default_name = Some(name);
                        }
                    }
                    "--default-ext" => {
                        let ext = arguments
                            .next()
                            .ok_or_else(|| "missing --default-ext value".to_string())?
                            .to_string_lossy()
                            .trim()
                            .trim_start_matches('.')
                            .to_string();
                        if !ext.is_empty() {
                            default_extension = Some(ext);
                        }
                    }
                    "--filter-choice" => {
                        let label = arguments
                            .next()
                            .ok_or_else(|| "missing --filter-choice label".to_string())?
                            .to_string_lossy()
                            .into_owned();
                        let spec = arguments
                            .next()
                            .ok_or_else(|| "missing --filter-choice spec".to_string())?
                            .to_string_lossy()
                            .into_owned();
                        if !spec.trim().is_empty() {
                            let resolved_label = if label.trim().is_empty() {
                                spec.clone()
                            } else {
                                label
                            };
                            filter_entries.push((resolved_label, spec));
                        }
                    }
                    "--filter" => {
                        let raw_filter = arguments
                            .next()
                            .ok_or_else(|| "missing --filter value".to_string())?
                            .to_string_lossy()
                            .into_owned();
                        filter_entries.extend(parse_file_filter_entries(Some(&raw_filter)));
                    }
                    _ => return Err("unexpected extra arguments".to_string()),
                }
            }
            return Ok(ProxyRequest::PickSaveFile {
                anchor_x,
                anchor_y,
                default_folder,
                default_name,
                default_extension,
                filter_entries,
                dark,
                watch_stdin,
                top_most,
            });
        }
        if first == "--extract-batch" || first == "--extract-stream" {
            if arguments.next().is_some() {
                return Err("unexpected extra arguments".to_string());
            }
            return Ok(if first == "--extract-stream" {
                ProxyRequest::ExtractStream
            } else {
                ProxyRequest::ExtractBatch
            });
        }
        if first == "--context-menu" || first == "--folder-background-menu" {
            let path = arguments
                .next()
                .ok_or_else(|| "missing context menu path argument".to_string())?;
            let screen_x = parse_coordinate(arguments.next(), "x")?;
            let screen_y = parse_coordinate(arguments.next(), "y")?;
            let dark = arguments
                .next()
                .map(|value| menu_dark_from_token(&value.to_string_lossy()))
                .unwrap_or(false);
            // Optional fifth argument: the localized label for the host-owned
            // "rename" entry. Absent or blank means no custom item is added.
            let rename_label = arguments
                .next()
                .map(|value| value.to_string_lossy().into_owned())
                .filter(|value| !value.trim().is_empty());
            if arguments.next().is_some() {
                return Err("unexpected extra arguments".to_string());
            }
            return Ok(ProxyRequest::ContextMenu {
                background: first == "--folder-background-menu",
                path: PathBuf::from(path),
                screen_x,
                screen_y,
                dark,
                rename_label,
            });
        }

        let mode = match first.to_string_lossy().as_ref() {
            "--icon-only" => {
                first = arguments
                    .next()
                    .ok_or_else(|| "missing icon path argument".to_string())?;
                ExtractionMode::Icon
            }
            "--icon-with-overlays" => {
                first = arguments
                    .next()
                    .ok_or_else(|| "missing icon path argument".to_string())?;
                ExtractionMode::IconWithOverlays
            }
            _ => ExtractionMode::Thumbnail,
        };

        let size = arguments
            .next()
            .and_then(|value| value.to_string_lossy().parse::<i32>().ok())
            .unwrap_or(256)
            .clamp(MIN_THUMBNAIL_SIZE, MAX_THUMBNAIL_SIZE);
        if arguments.next().is_some() {
            return Err("unexpected extra arguments".to_string());
        }

        Ok(ProxyRequest::Extract {
            path: PathBuf::from(first),
            size,
            mode,
        })
    }

    fn parse_coordinate(value: Option<OsString>, name: &str) -> Result<i32, String> {
        value
            .ok_or_else(|| format!("missing context menu {name} coordinate"))?
            .to_string_lossy()
            .parse::<i32>()
            .map_err(|_| format!("invalid context menu {name} coordinate"))
    }

    #[derive(Debug)]
    enum ImageExtractionError {
        NoThumbnail,
        OnlineOnly,
        Failed(String),
    }

    impl From<String> for ImageExtractionError {
        fn from(message: String) -> Self {
            Self::Failed(message)
        }
    }

    /// The caller owns the STA for the entire single request or batch.
    fn extract_shell_image_payload(
        path: &Path,
        size: i32,
        mode: ExtractionMode,
    ) -> Result<Vec<u8>, ImageExtractionError> {
        // A queued file can become online-only before this STA reaches it.
        // Check before either the overlay API or the Shell image factory.
        // A cloud folder can carry recall flags for its children.
        match file_attributes(path) {
            Some(attributes) if is_online_only_file(attributes) => {
                return Err(ImageExtractionError::OnlineOnly);
            }
            Some(_) => {}
            None if matches!(mode, ExtractionMode::Thumbnail) || !path.exists() => {
                return Err("Shell image source is unavailable".to_string().into());
            }
            // Some namespace or share roots support icons but not a file stat.
            None => {}
        }

        let parsing_name: Vec<u16> = path
            .as_os_str()
            .encode_wide()
            .chain(std::iter::once(0))
            .collect();
        if matches!(mode, ExtractionMode::IconWithOverlays)
            && let Ok(bytes) = load_shell_icon_with_overlays(&parsing_name)
        {
            return Ok(bytes);
        }

        // SAFETY: The parsing name remains alive for the call and the generic
        // return type supplies the exact requested COM interface IID.
        let factory_result: Result<Vec<u8>, ImageExtractionError> = (|| {
            let factory: IShellItemImageFactory =
                unsafe { SHCreateItemFromParsingName(PCWSTR(parsing_name.as_ptr()), None) }
                    .map_err(|error| format!("Shell item creation failed: {error}"))?;
            let flags = match mode {
                // THUMBNAILONLY is important: returning an icon here would make a
                // missing third-party thumbnail indistinguishable from a real preview.
                ExtractionMode::Thumbnail => {
                    SIIGBF_THUMBNAILONLY | SIIGBF_BIGGERSIZEOK | SIIGBF_SCALEUP
                }
                // ICONONLY asks the Shell item itself to resolve PIDL/AppUserModelID
                // shortcuts. ADDOVERLAYS is deliberately omitted so DeskBox's
                // "hide shortcut arrows" setting remains effective. Do not request
                // SCALEUP here: Shell can otherwise place a 32/48 px glyph inside
                // a 256 px transparent canvas, which renders as a tiny shortcut
                // icon in the fixed file tile.
                ExtractionMode::Icon => SIIGBF_ICONONLY | SIIGBF_BIGGERSIZEOK,
                // SHGetFileInfoW above is the API that supports Shell overlays. If
                // it cannot supply an icon, keep the item visible by falling back
                // to the high-resolution base icon from IShellItemImageFactory.
                ExtractionMode::IconWithOverlays => SIIGBF_ICONONLY | SIIGBF_BIGGERSIZEOK,
            };
            // SAFETY: The returned bitmap is owned by the caller and released by
            // BitmapGuard after its pixels have been copied.
            let bitmap = unsafe { factory.GetImage(SIZE { cx: size, cy: size }, flags) }.map_err(
                |error| {
                    // WINCODEC_ERR_CODECNOTHUMBNAIL explicitly identifies missing artwork.
                    // Access, provider, and RPC failures can recover without a file edit.
                    if matches!(mode, ExtractionMode::Thumbnail)
                        && error.code().0 as u32 == 0x8898_2F44
                    {
                        ImageExtractionError::NoThumbnail
                    } else {
                        ImageExtractionError::Failed(format!(
                            "Shell image extraction failed: {error}"
                        ))
                    }
                },
            )?;
            let bitmap_guard = BitmapGuard(bitmap);
            Ok(bitmap_to_bmp_bytes(bitmap_guard.0)?)
        })();

        match factory_result {
            Ok(bytes) => Ok(bytes),
            Err(factory_error) => {
                if matches!(mode, ExtractionMode::Icon)
                    && let Ok(bytes) = load_shell_base_icon_without_overlays(&parsing_name, size)
                {
                    return Ok(bytes);
                }
                Err(factory_error)
            }
        }
    }

    fn load_shell_base_icon_without_overlays(
        parsing_name: &[u16],
        requested_size: i32,
    ) -> Result<Vec<u8>, String> {
        let mut index_info = SHFILEINFOW::default();
        // SAFETY: parsing_name is zero terminated and index_info is valid for
        // the call. SHGFI_SYSICONINDEX fills iIcon only; no handle is returned.
        let index_queried = unsafe {
            SHGetFileInfoW(
                PCWSTR(parsing_name.as_ptr()),
                FILE_FLAGS_AND_ATTRIBUTES(0),
                Some(&mut index_info),
                size_of::<SHFILEINFOW>() as u32,
                SHGFI_SYSICONINDEX,
            )
        } != 0;
        let base_index = if index_queried { index_info.iIcon } else { -1 };

        if base_index >= 0 {
            let image_lists = if requested_size <= 48 {
                [SHIL_EXTRALARGE as i32, SHIL_JUMBO as i32]
            } else {
                [SHIL_JUMBO as i32, SHIL_EXTRALARGE as i32]
            };
            for shell_image_list in image_lists {
                // SAFETY: the image-list interface is released at the end of
                // the iteration and the icon handle is owned by IconGuard.
                let Ok(image_list) = (unsafe { SHGetImageList::<IImageList>(shell_image_list) })
                else {
                    continue;
                };
                let Ok(base_icon) = (unsafe { image_list.GetIcon(base_index, ILD_TRANSPARENT.0) })
                else {
                    continue;
                };
                let base = IconGuard(base_icon);

                if shell_image_list == SHIL_JUMBO as i32
                    && requested_size > 48
                    && icon_artwork_is_padded(base.0)
                {
                    continue;
                }

                if let Ok(bytes) = icon_to_bmp_bytes(base.0) {
                    return Ok(bytes);
                }
            }
        }

        let mut file_info = SHFILEINFOW::default();
        // SAFETY: parsing_name is zero terminated and file_info is valid for
        // the duration of the call. SHGFI_ICON transfers ownership of hIcon.
        let image_list = unsafe {
            SHGetFileInfoW(
                PCWSTR(parsing_name.as_ptr()),
                FILE_FLAGS_AND_ATTRIBUTES(0),
                Some(&mut file_info),
                size_of::<SHFILEINFOW>() as u32,
                SHGFI_ICON | SHGFI_LARGEICON,
            )
        };
        if image_list == 0 || file_info.hIcon.is_invalid() {
            return Err("Shell base icon extraction failed".to_string());
        }

        let icon = IconGuard(file_info.hIcon);
        icon_to_bmp_bytes(icon.0)
    }

    fn load_shell_icon_with_overlays(parsing_name: &[u16]) -> Result<Vec<u8>, String> {
        // Index-first through the system image list: the JUMBO slot holds the
        // Shell-rendered base icon at up to 256 px. The overlay index has to
        // be queried through the SHGFI_ICON pairing (SHGFI_OVERLAYINDEX is
        // documented as a modifier of SHGFI_ICON and fills the upper eight
        // bits of iIcon only there), so the 32 px icon that call yields is
        // discarded and only its encoded index is kept. The overlay is then
        // drawn onto the base bitmap explicitly — the same construction the
        // legacy SHGFI_ICON | SHGFI_ADDOVERLAYS request produced, but at full
        // resolution instead of the fixed 32 px LARGEICON cap.
        let mut index_info = SHFILEINFOW::default();
        // SAFETY: parsing_name is zero terminated and index_info is valid for
        // the call. SHGFI_SYSICONINDEX fills iIcon only; no handle is handed
        // back, so there is nothing to release.
        let index_queried = unsafe {
            SHGetFileInfoW(
                PCWSTR(parsing_name.as_ptr()),
                FILE_FLAGS_AND_ATTRIBUTES(0),
                Some(&mut index_info),
                size_of::<SHFILEINFOW>() as u32,
                SHGFI_SYSICONINDEX,
            )
        } != 0;
        // A failed query leaves iIcon at 0, which would silently resolve to
        // the generic file icon in the JUMBO list; a negative index forces
        // the 32 px compatibility fallback below instead.
        let base_index = if index_queried { index_info.iIcon } else { -1 };

        let mut overlay_info = SHFILEINFOW::default();
        // SAFETY: parsing_name is zero terminated and overlay_info is valid
        // for the call; the hIcon ownership is released below.
        let overlay_queried = unsafe {
            SHGetFileInfoW(
                PCWSTR(parsing_name.as_ptr()),
                FILE_FLAGS_AND_ATTRIBUTES(0),
                Some(&mut overlay_info),
                size_of::<SHFILEINFOW>() as u32,
                SHGFI_ICON | SHGFI_LARGEICON | SHGFI_ADDOVERLAYS | SHGFI_OVERLAYINDEX,
            )
        };
        let overlay_index = if overlay_queried != 0 {
            // SHGFI_OVERLAYINDEX encodes the overlay index in the upper
            // eight bits of iIcon (0x020000CA means overlay 2, the shortcut
            // link overlay) — verified against the live API.
            (overlay_info.iIcon >> 24) & 0xFF
        } else {
            0
        };
        if overlay_queried != 0 && !overlay_info.hIcon.is_invalid() {
            // SAFETY: the handle came from SHGetFileInfoW and is not needed.
            let _ = unsafe { DestroyIcon(overlay_info.hIcon) };
        }

        if base_index >= 0 {
            // JUMBO first, then EXTRALARGE: a shortcut whose icon resource
            // lacks a genuine 256 px frame gets a small glyph centered on the
            // full JUMBO canvas (the "padded icon" case — the whole tile then
            // renders as a tiny glyph). Measuring the artwork's share of the
            // canvas detects it, and the 48 px slot serves the native frame.
            for shell_image_list in [SHIL_JUMBO as i32, SHIL_EXTRALARGE as i32] {
                // SAFETY: the image-list interface is released at the end of
                // the iteration and the icon handle is owned by IconGuard.
                let Ok(image_list) = (unsafe { SHGetImageList::<IImageList>(shell_image_list) })
                else {
                    continue;
                };
                let Ok(base_icon) = (unsafe { image_list.GetIcon(base_index, ILD_TRANSPARENT.0) })
                else {
                    continue;
                };
                let base = IconGuard(base_icon);

                if shell_image_list == SHIL_JUMBO as i32 && icon_artwork_is_padded(base.0) {
                    // Padded JUMBO frame — continue to the 48 px slot.
                    continue;
                }

                if let Some(bytes) = composite_overlay_bitmap(&image_list, base.0, overlay_index) {
                    return Ok(bytes);
                }

                if let Ok(bytes) = icon_to_bmp_bytes(base.0) {
                    return Ok(bytes);
                }
            }
        }

        // Compatibility fallback: the direct 32 px overlay icon, used only
        // when the system image list could not serve the item.
        let mut file_info = SHFILEINFOW::default();
        // SAFETY: parsing_name is zero terminated and file_info is valid for
        // the duration of the call. SHGFI_ICON transfers ownership of hIcon.
        let image_list = unsafe {
            SHGetFileInfoW(
                PCWSTR(parsing_name.as_ptr()),
                FILE_FLAGS_AND_ATTRIBUTES(0),
                Some(&mut file_info),
                size_of::<SHFILEINFOW>() as u32,
                SHGFI_ICON | SHGFI_LARGEICON | SHGFI_ADDOVERLAYS,
            )
        };
        if image_list == 0 || file_info.hIcon.is_invalid() {
            return Err("Shell overlay icon extraction failed".to_string());
        }

        let icon = IconGuard(file_info.hIcon);
        icon_to_bmp_bytes(icon.0)
    }

    /// Draws the item's overlay icon (shortcut arrow and friends) onto the
    /// base icon's color bitmap and returns the composed bytes. Returns None
    /// when there is no overlay or drawing is not possible; the caller then
    /// keeps the plain base icon.
    fn composite_overlay_bitmap(
        image_list: &IImageList,
        base_icon: HICON,
        overlay_index: i32,
    ) -> Option<Vec<u8>> {
        if overlay_index <= 0 {
            return None;
        }

        // The overlay mask member itself, resolved to its image-list index.
        // SAFETY: the call only reads the list.
        let overlay_list_index = unsafe { image_list.GetOverlayImage(overlay_index) }.ok()?;
        // SAFETY: the returned icon handle is owned by IconGuard.
        let overlay_icon = unsafe { image_list.GetIcon(overlay_list_index, ILD_TRANSPARENT.0) }
            .map(IconGuard)
            .ok()?;

        // SAFETY: GetIconInfo hands out copies of the overlay icon's bitmaps;
        // the bitmaps are released by IconInfoBitmapGuard.
        let mut overlay_info = ICONINFO::default();
        unsafe { GetIconInfo(overlay_icon.0, &mut overlay_info) }.ok()?;
        let overlay_bitmaps = IconInfoBitmapGuard(overlay_info);
        if overlay_bitmaps.0.hbmColor.is_invalid() {
            return None;
        }

        let mut overlay_bitmap = BITMAP::default();
        // SAFETY: the bitmap handle is valid and outlives the read.
        if unsafe {
            GetObjectW(
                overlay_bitmaps.0.hbmColor.into(),
                size_of::<BITMAP>() as i32,
                Some((&mut overlay_bitmap) as *mut BITMAP as *mut core::ffi::c_void),
            )
        } == 0
            || overlay_bitmap.bmWidth <= 0
            || overlay_bitmap.bmHeight <= 0
        {
            return None;
        }

        // SAFETY: GetIconInfo hands out copies of the icon's bitmaps; the
        // bitmaps are released by IconInfoBitmapGuard.
        let mut icon_info = ICONINFO::default();
        unsafe { GetIconInfo(base_icon, &mut icon_info) }.ok()?;
        let bitmaps = IconInfoBitmapGuard(icon_info);
        if bitmaps.0.hbmColor.is_invalid() {
            return None;
        }

        let mut base = BITMAP::default();
        // SAFETY: the bitmap handle is valid and outlives the read.
        if unsafe {
            GetObjectW(
                bitmaps.0.hbmColor.into(),
                size_of::<BITMAP>() as i32,
                Some((&mut base) as *mut BITMAP as *mut core::ffi::c_void),
            )
        } == 0
        {
            return None;
        }

        // Explorer draws the shortcut arrow in the lower-left corner at
        // roughly a third of the icon's edge. The overlay member lives on a
        // full JUMBO canvas whose actual arrow artwork occupies only a small
        // center patch, so the source rectangle is the artwork's alpha
        // bounding box — blending the whole canvas would shrink the arrow to
        // that patch's share of the target edge.
        let overlay_source = measure_overlay_artwork(&overlay_bitmaps.0.hbmColor).unwrap_or((
            0,
            0,
            overlay_bitmap.bmWidth,
            overlay_bitmap.bmHeight,
        ));
        let overlay_edge = (base.bmWidth.max(base.bmHeight) / 3).max(16);
        let x = 0;
        let y = base.bmHeight - overlay_edge;

        // SAFETY: the DC owns nothing but the temporarily selected bitmaps,
        // which are restored before the DCs are deleted.
        let dc = unsafe { GetDC(None) };
        if dc.is_invalid() {
            return None;
        }

        let memory_dc = unsafe { CreateCompatibleDC(Some(dc)) };
        let previous = unsafe { SelectObject(memory_dc, bitmaps.0.hbmColor.into()) };
        let overlay_dc = unsafe { CreateCompatibleDC(Some(dc)) };
        let overlay_previous =
            unsafe { SelectObject(overlay_dc, overlay_bitmaps.0.hbmColor.into()) };
        let blend = BLENDFUNCTION {
            BlendOp: AC_SRC_OVER as u8,
            BlendFlags: 0,
            SourceConstantAlpha: 255,
            AlphaFormat: AC_SRC_ALPHA as u8,
        };
        // SAFETY: both DCs stay alive with their bitmaps selected for the
        // blend call; the source rectangle covers only the arrow artwork.
        let drawn = unsafe {
            AlphaBlend(
                memory_dc,
                x,
                y,
                overlay_edge,
                overlay_edge,
                overlay_dc,
                overlay_source.0,
                overlay_source.1,
                overlay_source.2,
                overlay_source.3,
                blend,
            )
        };
        unsafe {
            SelectObject(overlay_dc, overlay_previous);
            let _ = DeleteDC(overlay_dc);
            SelectObject(memory_dc, previous);
            let _ = DeleteDC(memory_dc);
            ReleaseDC(None, dc);
        }
        if !drawn.as_bool() {
            return None;
        }

        bitmap_to_bmp_bytes(bitmaps.0.hbmColor).ok()
    }

    /// True when the icon's artwork occupies only a small share of its
    /// bitmap canvas — the Shell serves a small native frame centered on a
    /// full-size canvas when the icon resource has no high-resolution entry.
    fn icon_artwork_is_padded(icon: HICON) -> bool {
        // SAFETY: GetIconInfo hands out bitmap copies that the guard frees.
        let mut icon_info = ICONINFO::default();
        if unsafe { GetIconInfo(icon, &mut icon_info) }.is_err() {
            return false;
        }

        let bitmaps = IconInfoBitmapGuard(icon_info);
        if bitmaps.0.hbmColor.is_invalid() {
            return true;
        }

        let Some((left, top, width, height)) = measure_overlay_artwork(&bitmaps.0.hbmColor) else {
            return true;
        };

        let mut canvas = BITMAP::default();
        // SAFETY: the handle is valid for the duration of the call.
        if unsafe {
            GetObjectW(
                bitmaps.0.hbmColor.into(),
                size_of::<BITMAP>() as i32,
                Some((&mut canvas) as *mut BITMAP as *mut core::ffi::c_void),
            )
        } == 0
            || canvas.bmWidth <= 0
            || canvas.bmHeight <= 0
        {
            return true;
        }

        let _ = (left, top);
        // A genuine 256 px frame fills most of its canvas; the padded frame
        // centers a glyph at roughly a 32/256 share.
        let share =
            (width as f64 / canvas.bmWidth as f64).min(height as f64 / canvas.bmHeight as f64);
        share < 0.7
    }

    /// Measures the bounding box of the actual artwork on a 32 bpp alpha
    /// bitmap (the overlay member's arrow occupies only a small patch of its
    /// JUMBO canvas). Returns (x, y, width, height), or None when the pixels
    /// cannot be read.
    fn measure_overlay_artwork(bitmap_handle: &HBITMAP) -> Option<(i32, i32, i32, i32)> {
        let mut bitmap = BITMAP::default();
        // SAFETY: the handle is valid and the structure is writable for the
        // duration of the call.
        if unsafe {
            GetObjectW(
                (*bitmap_handle).into(),
                size_of::<BITMAP>() as i32,
                Some((&mut bitmap) as *mut BITMAP as *mut core::ffi::c_void),
            )
        } == 0
            || bitmap.bmWidth <= 0
            || bitmap.bmHeight <= 0
        {
            return None;
        }

        let width = bitmap.bmWidth;
        let height = bitmap.bmHeight;
        let pixel_byte_count = (width as usize)
            .checked_mul(height as usize)?
            .checked_mul(4)?;
        let mut pixels = vec![0u8; pixel_byte_count];
        let mut bitmap_info = BITMAPINFO::default();
        bitmap_info.bmiHeader.biSize =
            size_of::<windows::Win32::Graphics::Gdi::BITMAPINFOHEADER>() as u32;
        bitmap_info.bmiHeader.biWidth = width;
        bitmap_info.bmiHeader.biHeight = -height;
        bitmap_info.bmiHeader.biPlanes = 1;
        bitmap_info.bmiHeader.biBitCount = 32;
        bitmap_info.bmiHeader.biCompression = BI_RGB.0;
        bitmap_info.bmiHeader.biSizeImage = pixel_byte_count as u32;

        // SAFETY: the DC is balanced and pixels/bitmap_info stay valid and
        // correctly sized for the requested top-down 32-bit DIB.
        let dc = unsafe { GetDC(None) };
        if dc.is_invalid() {
            return None;
        }

        let copied_rows = unsafe {
            GetDIBits(
                dc,
                *bitmap_handle,
                0,
                height as u32,
                Some(pixels.as_mut_ptr().cast::<core::ffi::c_void>()),
                &mut bitmap_info,
                DIB_RGB_COLORS,
            )
        };
        unsafe { ReleaseDC(None, dc) };
        if copied_rows != height {
            return None;
        }

        // Top-down BGRA: the alpha channel is every fourth byte. A small
        // threshold skips decoder noise at fully transparent edges.
        const ALPHA_THRESHOLD: u8 = 8;
        let mut left = width;
        let mut top = height;
        let mut right: i32 = -1;
        let mut bottom: i32 = -1;
        for row in 0..height {
            for column in 0..width {
                let alpha = pixels[(row * width + column) as usize * 4 + 3];
                if alpha >= ALPHA_THRESHOLD {
                    if column < left {
                        left = column;
                    }
                    if row < top {
                        top = row;
                    }
                    if column > right {
                        right = column;
                    }
                    if row > bottom {
                        bottom = row;
                    }
                }
            }
        }

        if right < left || bottom < top {
            return None;
        }

        Some((left, top, right - left + 1, bottom - top + 1))
    }

    fn icon_to_bmp_bytes(icon: HICON) -> Result<Vec<u8>, String> {
        let mut icon_info = ICONINFO::default();
        // SAFETY: icon is valid and the output structure is initialized.
        unsafe { GetIconInfo(icon, &mut icon_info) }
            .map_err(|error| format!("unable to read Shell overlay icon: {error}"))?;
        let bitmaps = IconInfoBitmapGuard(icon_info);
        if bitmaps.0.hbmColor.is_invalid() {
            return Err("Shell overlay icon has no color bitmap".to_string());
        }

        bitmap_to_bmp_bytes(bitmaps.0.hbmColor)
    }

    fn initialize_com() -> Result<ComGuard, String> {
        // SAFETY: COM is balanced by ComGuard and every Shell interface stays
        // on this single STA thread for the lifetime of the request.
        unsafe { CoInitializeEx(None, COINIT_APARTMENTTHREADED) }
            .ok()
            .map_err(|error| format!("COM initialization failed: {error}"))?;
        Ok(ComGuard)
    }

    struct BatchExtractRequest {
        path: PathBuf,
        size: i32,
        mode: ExtractionMode,
    }

    /// The Shell namespace is shared by files and folders. Concurrent
    /// SHCreateItemFromParsingName calls can terminate Windows.FileExplorer.Common
    /// during lazy initialization. One STA per worker, even across manifests.
    /// The parent owns the idle lifetime. Closing its pipe ends this session.
    fn run_extract_batch(streaming: bool) -> Result<i32, String> {
        let mut stdin = io::stdin().lock();
        let mut requests = read_batch_manifest(&mut stdin)?;
        let _com = initialize_com()?;
        let _ = extract_shell_image_payload(
            Path::new(CONTEXT_MENU_WARMUP_PATH),
            48,
            ExtractionMode::Icon,
        );
        loop {
            if !write_extracted_items(&requests) || !streaming {
                return Ok(0);
            }
            match stdin.fill_buf() {
                Ok([]) | Err(_) => return Ok(0),
                Ok(_) => requests = read_batch_manifest(&mut stdin)?,
            }
        }
    }

    fn write_extracted_items(requests: &[BatchExtractRequest]) -> bool {
        for (index, request) in requests.iter().enumerate() {
            let payload = extract_shell_image_payload(&request.path, request.size, request.mode);
            let frame = match payload {
                Ok(bytes) => encode_batch_frame(index as u32, 0, &bytes),
                Err(ImageExtractionError::NoThumbnail) => encode_batch_frame(index as u32, 2, &[]),
                Err(ImageExtractionError::OnlineOnly) => encode_batch_frame(index as u32, 3, &[]),
                Err(ImageExtractionError::Failed(error)) => {
                    eprintln!("batch extract {index} failed: {error}");
                    encode_batch_frame(index as u32, 1, &[])
                }
            };
            if write_batch_frame(&frame).is_err() {
                return false;
            }
        }
        true
    }

    fn read_batch_manifest(input: &mut impl BufRead) -> Result<Vec<BatchExtractRequest>, String> {
        let mut header = [0u8; 12];
        input
            .read_exact(&mut header)
            .map_err(|error| format!("manifest header: {error}"))?;
        let magic = u32::from_le_bytes(header[0..4].try_into().unwrap());
        let version = u32::from_le_bytes(header[4..8].try_into().unwrap());
        let count = u32::from_le_bytes(header[8..12].try_into().unwrap());
        if magic != EXTRACT_BATCH_MAGIC {
            return Err("unsupported batch protocol magic".to_string());
        }
        if version != EXTRACT_BATCH_VERSION {
            return Err("unsupported batch protocol version".to_string());
        }
        if count == 0 || count > EXTRACT_BATCH_MAX_REQUESTS {
            return Err("batch request count out of range".to_string());
        }

        let mut requests = Vec::with_capacity(count as usize);
        for _ in 0..count {
            let mut entry = [0u8; 12];
            input
                .read_exact(&mut entry)
                .map_err(|error| format!("manifest entry: {error}"))?;
            let mode_value = u32::from_le_bytes(entry[0..4].try_into().unwrap());
            let size = u32::from_le_bytes(entry[4..8].try_into().unwrap()) as i32;
            let path_len = u32::from_le_bytes(entry[8..12].try_into().unwrap()) as usize;
            if path_len == 0
                || !path_len.is_multiple_of(2)
                || path_len > EXTRACT_BATCH_MAX_PATH_BYTES
            {
                return Err("batch path length out of range".to_string());
            }

            let mut path_bytes = vec![0u8; path_len];
            input
                .read_exact(&mut path_bytes)
                .map_err(|error| format!("manifest path: {error}"))?;
            let wide: Vec<u16> = path_bytes
                .chunks_exact(2)
                .map(|pair| u16::from_le_bytes([pair[0], pair[1]]))
                .collect();
            let mode = match mode_value {
                0 => ExtractionMode::Thumbnail,
                1 => ExtractionMode::Icon,
                2 => ExtractionMode::IconWithOverlays,
                _ => return Err("unknown batch extraction mode".to_string()),
            };

            requests.push(BatchExtractRequest {
                path: PathBuf::from(OsString::from_wide(&wide)),
                size: size.clamp(MIN_THUMBNAIL_SIZE, MAX_THUMBNAIL_SIZE),
                mode,
            });
        }

        Ok(requests)
    }

    fn encode_batch_frame(index: u32, status: u32, payload: &[u8]) -> Vec<u8> {
        let mut frame = Vec::with_capacity(12 + payload.len());
        frame.extend_from_slice(&index.to_le_bytes());
        frame.extend_from_slice(&status.to_le_bytes());
        frame.extend_from_slice(&(payload.len() as u32).to_le_bytes());
        frame.extend_from_slice(payload);
        frame
    }

    fn write_batch_frame(frame: &[u8]) -> Result<(), String> {
        write_stdout(frame).map_err(|error| format!("batch stdout: {error}"))
    }

    fn initialize_ole() -> Result<OleGuard, String> {
        // SAFETY: Context-menu hosting uses OLE clipboard & drag-drop services
        // (CFSFolder "copy"/"cut" calls OleSetClipboard); balanced by OleGuard.
        unsafe { OleInitialize(None) }
            .map_err(|error| format!("OLE initialization failed: {error}"))?;
        Ok(OleGuard)
    }

    fn current_thread_owns_clipboard() -> bool {
        let owner = unsafe { GetClipboardOwner() }.unwrap_or_default();
        if owner.0.is_null() {
            return false;
        }
        let mut owner_pid = 0u32;
        let owner_tid = unsafe { GetWindowThreadProcessId(owner, Some(&mut owner_pid)) };
        owner_pid == unsafe { GetCurrentProcessId() }
            && owner_tid == unsafe { GetCurrentThreadId() }
    }

    fn is_safe_local_clipboard_flush_source(path: &Path) -> bool {
        let raw = path.as_os_str().to_string_lossy();
        if let Some(stripped) = raw.strip_prefix(r"\\?\") {
            if stripped.starts_with("UNC\\") || stripped.starts_with("unc\\") {
                return false;
            }
        } else if raw.starts_with(r"\\") {
            // UNC shares / WebDAV / WSL paths can stall synchronously inside
            // OleFlushClipboard if the server is slow or unreachable.
            return false;
        }

        has_resident_file_data(path)
    }

    fn file_attributes(path: &Path) -> Option<u32> {
        let wide = encode_wide_path(path);
        let mut attr_data = WIN32_FILE_ATTRIBUTE_DATA::default();
        if unsafe {
            GetFileAttributesExW(
                PCWSTR(wide.as_ptr()),
                GetFileExInfoStandard,
                (&mut attr_data as *mut WIN32_FILE_ATTRIBUTE_DATA).cast(),
            )
        }
        .is_err()
        {
            return None;
        }
        Some(attr_data.dwFileAttributes)
    }

    const RECALL_MASK: u32 = FILE_ATTRIBUTE_OFFLINE.0
        | FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS.0
        | FILE_ATTRIBUTE_RECALL_ON_OPEN.0;

    fn is_online_only_file(attributes: u32) -> bool {
        attributes & FILE_ATTRIBUTE_DIRECTORY.0 == 0 && attributes & RECALL_MASK != 0
    }

    fn has_resident_file_data(path: &Path) -> bool {
        // Clipboard flushing has the stricter rule even for directories.
        file_attributes(path).is_some_and(|attributes| attributes & RECALL_MASK == 0)
    }

    /// Validates the batch manifest parser against a handcrafted two-request
    /// manifest. Runs as part of `--self-test`; uses explicit error returns
    /// instead of assert so a regression surfaces as exit code 4, not a
    /// panic in the shipped binary.
    fn self_test_batch_manifest() -> Result<(), String> {
        let mut manifest: Vec<u8> = Vec::new();
        manifest.extend_from_slice(&EXTRACT_BATCH_MAGIC.to_le_bytes());
        manifest.extend_from_slice(&EXTRACT_BATCH_VERSION.to_le_bytes());
        manifest.extend_from_slice(&2u32.to_le_bytes());

        let first_path: Vec<u16> = OsStr::new(r"C:\a.png").encode_wide().collect();
        manifest.extend_from_slice(&1u32.to_le_bytes()); // Icon
        manifest.extend_from_slice(&48u32.to_le_bytes());
        manifest.extend_from_slice(&((first_path.len() * 2) as u32).to_le_bytes());
        for unit in &first_path {
            manifest.extend_from_slice(&unit.to_le_bytes());
        }

        let second_path: Vec<u16> = OsStr::new(r"C:\b.jpg").encode_wide().collect();
        manifest.extend_from_slice(&0u32.to_le_bytes()); // Thumbnail
        manifest.extend_from_slice(&4096u32.to_le_bytes()); // clamps to MAX
        manifest.extend_from_slice(&((second_path.len() * 2) as u32).to_le_bytes());
        for unit in &second_path {
            manifest.extend_from_slice(&unit.to_le_bytes());
        }

        let requests = read_batch_manifest(&mut manifest.as_slice())?;
        if requests.len() != 2 {
            return Err("self-test batch manifest parsed wrong count".to_string());
        }
        if !matches!(requests[0].mode, ExtractionMode::Icon) || requests[0].size != 48 {
            return Err("self-test batch manifest parsed wrong icon request".to_string());
        }
        if !matches!(requests[1].mode, ExtractionMode::Thumbnail)
            || requests[1].size != MAX_THUMBNAIL_SIZE
        {
            return Err("self-test batch manifest parsed wrong thumbnail request".to_string());
        }
        if requests[0].path != Path::new(r"C:\a.png") {
            return Err("self-test batch manifest parsed wrong path".to_string());
        }

        Ok(())
    }

    enum MenuTarget<'a> {
        Item(Option<&'a str>),
        Background,
    }

    fn show_context_menu(
        path: &Path,
        screen_x: i32,
        screen_y: i32,
        dark: bool,
        target: MenuTarget<'_>,
    ) -> Result<i32, String> {
        apply_per_monitor_dpi_awareness();
        set_process_menu_theme(dark);
        let _ole_guard = initialize_ole()?;
        let owner = create_context_menu_window()?;
        run_menu_on_owner(owner.0, path, screen_x, screen_y, dark, b"ready\n", target)
    }

    /// Builds, shows, and invokes the Shell context menu for one item on an
    /// already-created owner window. `announce` is written to stdout right
    /// before the menu opens (the one-shot mode handshakes with "ready", the
    /// server mode reports "shown"); every earlier failure returns Err.
    /// `rename_label`, when present, appends the host-owned rename entry.
    fn run_menu_on_owner(
        owner: HWND,
        path: &Path,
        screen_x: i32,
        screen_y: i32,
        dark: bool,
        announce: &[u8],
        target: MenuTarget<'_>,
    ) -> Result<i32, String> {
        if !path.exists() {
            return Err("Shell context menu source does not exist".to_string());
        }

        apply_menu_theme(owner, dark);
        let (context_menu, rename_label, flags) = match target {
            MenuTarget::Item(label) => (
                create_shell_context_menu(owner, path)?,
                label,
                CMF_NORMAL | CMF_EXPLORE | CMF_ITEMMENU,
            ),
            MenuTarget::Background => (
                create_background_context_menu(owner, path)?,
                None,
                CMF_NORMAL | CMF_EXPLORE,
            ),
        };
        let context_menu3 = context_menu.cast::<IContextMenu3>().ok();
        let context_menu2 = if context_menu3.is_none() {
            context_menu.cast::<IContextMenu2>().ok()
        } else {
            None
        };
        let message_handler = context_menu3
            .as_ref()
            .map(|menu| ContextMenuMessageHandler::ContextMenu3(menu.clone()))
            .or_else(|| {
                context_menu2
                    .as_ref()
                    .map(|menu| ContextMenuMessageHandler::ContextMenu2(menu.clone()))
            });
        // SAFETY: The menu is owned by MenuGuard and destroyed after all Shell
        // menu interaction is complete.
        let menu = MenuGuard(
            unsafe { CreatePopupMenu() }
                .map_err(|error| format!("Popup menu creation failed: {error}"))?,
        );
        // SAFETY: The COM interface, menu, command range, and STA all remain
        // valid for the duration of this call.
        let query_result = unsafe {
            context_menu.QueryContextMenu(
                menu.0,
                0,
                CONTEXT_MENU_FIRST_COMMAND_ID,
                CONTEXT_MENU_LAST_COMMAND_ID,
                flags,
            )
        };
        query_result
            .ok()
            .map_err(|error| format!("Shell menu population failed: {error}"))?;
        remove_unsupported_non_explorer_items(&context_menu, menu.0);
        insert_host_rename_item(&context_menu, menu.0, rename_label)?;
        LAST_INVOKE_FAILURE_HR.store(0, Ordering::Relaxed);
        LAST_INVOKE_FAILURE_VERB.with(|slot| *slot.borrow_mut() = None);

        ACTIVE_CONTEXT_MENU.with(|active| {
            *active.borrow_mut() = message_handler;
        });
        struct ActiveMenuReset;
        impl Drop for ActiveMenuReset {
            fn drop(&mut self) {
                ACTIVE_CONTEXT_MENU.with(|active| {
                    *active.borrow_mut() = None;
                });
            }
        }
        let _active_menu_reset = ActiveMenuReset;

        write_stdout(announce)?;
        // TrackPopupMenuEx requires its owner to be the foreground window so an
        // outside click reliably dismisses the menu. The proxy owns this hidden
        // HWND in-process; DeskBox grants it the foreground right explicitly.
        let foreground_ok = unsafe { SetForegroundWindow(owner) }.as_bool();
        MENU_CANCELLED_BY_OUTSIDE_CLICK.store(false, Ordering::Relaxed);
        MENU_FOREGROUND_OK.store(foreground_ok, Ordering::Relaxed);
        ACTIVE_MENU_OWNER.store(owner.0 as isize, Ordering::Release);
        struct ActiveMenuOwnerReset;
        impl Drop for ActiveMenuOwnerReset {
            fn drop(&mut self) {
                ACTIVE_MENU_OWNER.store(0, Ordering::Release);
            }
        }
        let _active_owner_reset = ActiveMenuOwnerReset;
        // The hook covers what activation cannot: clicks on DeskBox's own
        // topmost, non-activating widget windows.
        let _mouse_hook = install_menu_mouse_hook();
        MENU_HOOK_INSTALLED.store(_mouse_hook.is_some(), Ordering::Relaxed);
        // TPM_NONOTIFY must NOT be set: it suppresses WM_INITMENUPOPUP, which
        // is what fills the Shell's delay-generated submenus ("Send to",
        // "Open with", archiver menus) - they would open empty. TPM_RETURNCMD
        // already routes the selection through the return value.
        let track_flags = TPM_RETURNCMD.0 | TPM_LEFTALIGN | TPM_RIGHTBUTTON | TPM_VERTICAL;
        // SAFETY: The proxy-owned hidden HWND is the in-process owner and its
        // window procedure forwards owner-drawn menu messages to the active
        // Shell interface.
        let selected =
            unsafe { TrackPopupMenuEx(menu.0, track_flags, screen_x, screen_y, owner, None) }.0
                as u32;
        drop(_active_owner_reset);
        // The menu is closed, so the input hook has no job left. It MUST be
        // gone before InvokeCommand: a low-level hook whose owning thread is
        // blocked stops receiving mouse input and stalls the desktop input
        // pipeline for the whole blocked span.
        drop(_mouse_hook);
        // SAFETY: WM_NULL completes the documented Shell menu teardown pattern.
        let _ = unsafe { PostMessageW(Some(owner), WM_NULL, WPARAM(0), LPARAM(0)) };
        if selected == 0 {
            return Ok(CONTEXT_MENU_EXIT_CANCELLED);
        }
        if selected >= CONTEXT_MENU_CUSTOM_COMMAND_FIRST {
            // Host-owned command (rename today). Hand foreground activation
            // permission back to DeskBox before returning so inline rename can
            // claim Win32 foreground on desktop-pinned / popover surfaces.
            unsafe {
                let _ = AllowSetForegroundWindow(ASFW_ANY);
            }
            return Ok(CONTEXT_MENU_EXIT_CUSTOM_COMMAND);
        }
        if selected < CONTEXT_MENU_FIRST_COMMAND_ID {
            return Err("Shell returned an invalid menu command".to_string());
        }

        invoke_menu_command(owner, path, &context_menu, selected, screen_x, screen_y)
    }

    fn invoke_menu_command(
        owner: HWND,
        path: &Path,
        context_menu: &IContextMenu,
        selected: u32,
        screen_x: i32,
        screen_y: i32,
    ) -> Result<i32, String> {
        let command_offset = (selected - CONTEXT_MENU_FIRST_COMMAND_ID) as usize;
        // Handlers such as "Git Bash Here" read the working directory; pass the
        // item's parent in both ANSI and Unicode form because the Shell asks
        // hosts to keep valid strings of each kind alongside CMIC_MASK_UNICODE.
        let parent_path = path
            .parent()
            .filter(|parent| !parent.as_os_str().is_empty());
        let parent_wide: Vec<u16> = parent_path.map(encode_wide_path).unwrap_or_default();
        let parent_ansi: Vec<u8> = if parent_wide.is_empty() {
            Vec::new()
        } else {
            encode_ansi_directory_path(&parent_wide)
        };
        // Capture the modifier state at invocation time; Shift+Delete and
        // friends must be reported to the handler, not polled later. The
        // high-order bit of GetKeyState means the key is down.
        let shift_down = unsafe { GetKeyState(VK_SHIFT.0.into()) < 0 };
        let control_down = unsafe { GetKeyState(VK_CONTROL.0.into()) < 0 };
        let mut invoke_mask = CMIC_MASK_UNICODE | CMIC_MASK_PTINVOKE;
        if shift_down {
            invoke_mask |= CMIC_MASK_SHIFT_DOWN;
        }
        if control_down {
            invoke_mask |= CMIC_MASK_CONTROL_DOWN;
        }
        let invoke_info = CMINVOKECOMMANDINFOEX {
            cbSize: size_of::<CMINVOKECOMMANDINFOEX>() as u32,
            fMask: invoke_mask,
            hwnd: owner,
            lpVerb: PCSTR(command_offset as *const u8),
            lpParameters: PCSTR::null(),
            lpDirectory: if parent_ansi.len() > 1 {
                PCSTR(parent_ansi.as_ptr())
            } else {
                PCSTR::null()
            },
            nShow: SW_SHOWNORMAL.0,
            dwHotKey: 0,
            hIcon: HANDLE::default(),
            lpTitle: PCSTR::null(),
            lpVerbW: PCWSTR(command_offset as *const u16),
            lpParametersW: PCWSTR::null(),
            lpDirectoryW: if parent_wide.is_empty() {
                PCWSTR::null()
            } else {
                PCWSTR(parent_wide.as_ptr())
            },
            lpTitleW: PCWSTR::null(),
            ptInvoke: POINT {
                x: screen_x,
                y: screen_y,
            },
        };
        let selected_verb = shell_menu_item_verb(context_menu, selected);
        // SAFETY: CMINVOKECOMMANDINFOEX is ABI-compatible with the
        // CMINVOKECOMMANDINFO prefix the interface expects; numeric lpVerb
        // offsets are the documented IContextMenu ABI and the structure lives
        // through the call.
        if let Err(error) = unsafe {
            context_menu.InvokeCommand((&invoke_info as *const CMINVOKECOMMANDINFOEX).cast())
        } {
            // A refused command is a classified outcome, not a proxy failure:
            // the exit code lets the host say "unsupported"/"cancelled"/
            // "permission" instead of a generic "did not complete", and the
            // HRESULT rides along in the server result line.
            let hresult = error.code().0 as u32;
            LAST_INVOKE_FAILURE_HR.store(hresult, Ordering::Relaxed);
            let sanitized_verb = selected_verb.as_deref().and_then(sanitize_protocol_token);
            LAST_INVOKE_FAILURE_VERB.with(|slot| *slot.borrow_mut() = sanitized_verb.clone());
            if let Some(verb) = sanitized_verb.as_deref() {
                eprintln!(
                    "Shell command invocation failed: {error} (hr=0x{hresult:08X} verb={verb})"
                );
            } else {
                eprintln!("Shell command invocation failed: {error} (hr=0x{hresult:08X})");
            }
            return Ok(classify_invoke_failure(hresult));
        }

        pump_messages_once();
        let is_copy_verb = selected_verb
            .as_deref()
            .is_some_and(|verb| verb.eq_ignore_ascii_case("copy"));
        let is_cut_verb = selected_verb
            .as_deref()
            .is_some_and(|verb| verb.eq_ignore_ascii_case("cut"));
        if current_thread_owns_clipboard()
            && (is_copy_verb || (!is_cut_verb && selected_verb.is_none()))
            && is_safe_local_clipboard_flush_source(path)
        {
            // Materialize HGLOBAL clipboard formats (CF_HDROP, Shell IDList Array,
            // Preferred DropEffect) immediately for local non-placeholder files so
            // Explorer paste never blocks on cross-process STA RPC and survives
            // proxy server idle teardown. Cut and cloud/UNC items stay live on the
            // zero-latency STA message pump to preserve move feedback & avoid hydration.
            unsafe {
                let _ = OleFlushClipboard();
            }
            pump_messages_once();
        }

        // Verbs that return before finishing (posted-message completion, STA
        // callbacks, dialogs parented to the owner) need a pumping thread; the
        // grace window lets that work drain instead of dying with the round.
        // Synchronous clipboard verbs ("copy"/"cut") settle immediately.
        let grace = if is_copy_verb || is_cut_verb {
            Duration::from_millis(30)
        } else {
            CONTEXT_MENU_INVOKE_GRACE
        };
        pump_messages(grace);
        Ok(CONTEXT_MENU_EXIT_INVOKED)
    }

    /// Inserts the host-owned "rename" entry into a populated Shell menu,
    /// directly above the Shell's Properties entry when that verb can be
    /// located, so the layout matches Explorer's (... delete, rename,
    /// ---, Properties). Falls back to appending at the end when Properties
    /// cannot be identified.
    fn insert_host_rename_item(
        context_menu: &IContextMenu,
        menu: HMENU,
        rename_label: Option<&str>,
    ) -> Result<(), String> {
        insert_host_rename_item_with_verb_probe(menu, rename_label, |command_id| {
            shell_menu_item_verb(context_menu, command_id)
        })
    }

    /// Verb probe for a populated Shell menu command id. GCS_VERBW is queried
    /// first; handlers that only implement the legacy ANSI variant fall back
    /// to GCS_VERBA. Handlers that implement neither fail, which the caller
    /// treats as "unknown item".
    fn shell_menu_item_verb(context_menu: &IContextMenu, command_id: u32) -> Option<String> {
        if !(CONTEXT_MENU_FIRST_COMMAND_ID..=CONTEXT_MENU_LAST_COMMAND_ID).contains(&command_id) {
            return None;
        }

        let offset = (command_id - CONTEXT_MENU_FIRST_COMMAND_ID) as usize;
        let mut wide_buffer = [0u16; 64];
        // SAFETY: The buffer outlives the call; GCS_VERBW writes wide
        // characters through the byte-typed parameter, which is the documented
        // ABI for the wide variant.
        let wide_queried = unsafe {
            context_menu.GetCommandString(
                offset,
                GCS_VERBW,
                None,
                PSTR(wide_buffer.as_mut_ptr().cast()),
                wide_buffer.len() as u32,
            )
        };
        if wide_queried.is_ok() {
            let length = wide_buffer
                .iter()
                .position(|&wide| wide == 0)
                .unwrap_or(wide_buffer.len());
            if length > 0 {
                return Some(String::from_utf16_lossy(&wide_buffer[..length]));
            }
        }

        let mut ansi_buffer = [0u8; 128];
        // SAFETY: The buffer outlives the call; GCS_VERBA writes a
        // NUL-terminated ANSI verb string up to cchMax bytes.
        let ansi_queried = unsafe {
            context_menu.GetCommandString(
                offset,
                GCS_VERBA,
                None,
                PSTR(ansi_buffer.as_mut_ptr()),
                ansi_buffer.len() as u32,
            )
        };
        if ansi_queried.is_err() {
            return None;
        }

        let length = ansi_buffer
            .iter()
            .position(|&byte| byte == 0)
            .unwrap_or(ansi_buffer.len());
        if length == 0 {
            return None;
        }

        Some(String::from_utf8_lossy(&ansi_buffer[..length]).into_owned())
    }

    /// Shell verbs that Windows 10 1909+ and Windows 11 restrict exclusively
    /// to explorer.exe; invoking them from any third-party host always fails
    /// with E_ACCESSDENIED (0x80070005), even when running elevated.
    fn is_unsupported_non_explorer_shell_verb(verb: &str) -> bool {
        let trimmed = verb.trim();
        matches!(
            trimmed.to_ascii_lowercase().as_str(),
            "pintostartscreen"
                | "windows.pintostartscreen"
                | "startpin"
                | "startunpin"
                | "unpinfromstartscreen"
                | "taskbarpin"
                | "taskbarunpin"
        )
    }

    fn sanitize_protocol_token(raw: &str) -> Option<String> {
        let cleaned: String = raw
            .trim()
            .chars()
            .filter(|ch| ch.is_ascii_graphic() && !ch.is_whitespace())
            .take(64)
            .collect();
        (!cleaned.is_empty()).then_some(cleaned)
    }

    /// Removes top-level Shell menu items whose canonical verb is known to be
    /// restricted to explorer.exe and cleans up any orphaned separators left
    /// behind by the removal.
    fn remove_unsupported_non_explorer_items(context_menu: &IContextMenu, menu: HMENU) {
        remove_unsupported_non_explorer_items_with_verb_probe(menu, |command_id| {
            shell_menu_item_verb(context_menu, command_id)
        });
    }

    fn remove_unsupported_non_explorer_items_with_verb_probe(
        menu: HMENU,
        verb_of_command_id: impl Fn(u32) -> Option<String>,
    ) {
        let count = unsafe { GetMenuItemCount(Some(menu)) };
        if count <= 0 {
            return;
        }

        let mut removed_any = false;
        for index in (0..count as u32).rev() {
            let mut info = MENUITEMINFOW {
                cbSize: size_of::<MENUITEMINFOW>() as u32,
                fMask: MIIM_ID | MIIM_FTYPE,
                ..Default::default()
            };
            // SAFETY: Read-only query over a valid index of this menu.
            if unsafe { GetMenuItemInfoW(menu, index, true, &mut info) }.is_err() {
                continue;
            }
            if info.fType == MFT_SEPARATOR {
                continue;
            }
            if !(CONTEXT_MENU_FIRST_COMMAND_ID..=CONTEXT_MENU_LAST_COMMAND_ID).contains(&info.wID) {
                continue;
            }

            let is_unsupported = verb_of_command_id(info.wID)
                .is_some_and(|verb| is_unsupported_non_explorer_shell_verb(&verb));
            if is_unsupported {
                // SAFETY: index is within the current menu item range and
                // iterating in reverse keeps lower indexes stable.
                if unsafe { DeleteMenu(menu, index, MF_BYPOSITION) }.is_ok() {
                    removed_any = true;
                }
            }
        }

        if removed_any {
            prune_redundant_separators(menu);
        }
    }

    fn prune_redundant_separators(menu: HMENU) {
        let mut index: u32 = 0;
        let mut previous_was_separator = true;
        loop {
            let count = unsafe { GetMenuItemCount(Some(menu)) };
            if count <= 0 || index >= count as u32 {
                break;
            }

            if menu_item_is_separator(menu, index) {
                if previous_was_separator {
                    // SAFETY: index < count for this menu.
                    let _ = unsafe { DeleteMenu(menu, index, MF_BYPOSITION) };
                    continue;
                }
                previous_was_separator = true;
            } else {
                previous_was_separator = false;
            }

            index += 1;
        }

        loop {
            let count = unsafe { GetMenuItemCount(Some(menu)) };
            if count <= 0 {
                break;
            }
            let last = (count - 1) as u32;
            if !menu_item_is_separator(menu, last) {
                break;
            }
            // SAFETY: last == count - 1 is valid because count > 0.
            if unsafe { DeleteMenu(menu, last, MF_BYPOSITION) }.is_err() {
                break;
            }
        }
    }

    fn insert_host_rename_item_with_verb_probe(
        menu: HMENU,
        rename_label: Option<&str>,
        verb_of_command_id: impl Fn(u32) -> Option<String>,
    ) -> Result<(), String> {
        let Some(label) = rename_label.map(str::trim) else {
            return Ok(());
        };
        if label.is_empty() || label.len() > CONTEXT_MENU_CUSTOM_LABEL_MAX_LEN {
            return Ok(());
        }

        if let Some(index) = find_properties_item_index(menu, &verb_of_command_id) {
            // Explorer closes the edit group with a separator before
            // Properties; joining that group keeps the native layout instead
            // of stacking rename directly beneath Properties.
            let insert_at = if index > 0 && menu_item_is_separator(menu, index - 1) {
                index - 1
            } else {
                index
            };
            let mut label_buffer: Vec<u16> =
                label.encode_utf16().chain(std::iter::once(0)).collect();
            let item = MENUITEMINFOW {
                cbSize: size_of::<MENUITEMINFOW>() as u32,
                fMask: MIIM_ID | MIIM_STRING | MIIM_FTYPE,
                fType: MFT_STRING,
                wID: CONTEXT_MENU_CUSTOM_RENAME_COMMAND_ID,
                cch: (label_buffer.len().saturating_sub(1)) as u32,
                dwTypeData: PWSTR(label_buffer.as_mut_ptr()),
                ..Default::default()
            };
            // SAFETY: The info struct and label buffer stay alive for the call
            // and the index came from this same menu's item count.
            unsafe { InsertMenuItemW(menu, insert_at, true, &item) }
                .map_err(|error| format!("Host menu rename insert failed: {error}"))?;
            return Ok(());
        }

        // Properties could not be identified (a localized or minimal handler
        // that fails the verb probe, or a menu without it): keep the previous
        // end-of-menu placement.
        append_host_rename_item(menu, Some(label))
    }

    fn find_properties_item_index(
        menu: HMENU,
        verb_of_command_id: &dyn Fn(u32) -> Option<String>,
    ) -> Option<u32> {
        let count = unsafe { GetMenuItemCount(Some(menu)) };
        if count <= 0 {
            return None;
        }

        for index in 0..count as u32 {
            let mut info = MENUITEMINFOW {
                cbSize: size_of::<MENUITEMINFOW>() as u32,
                fMask: MIIM_ID,
                ..Default::default()
            };
            // SAFETY: Read-only query against a valid index of this menu.
            if unsafe { GetMenuItemInfoW(menu, index, true, &mut info) }.is_err() {
                continue;
            }

            let is_properties = verb_of_command_id(info.wID)
                .is_some_and(|verb| verb.eq_ignore_ascii_case("properties"));
            if is_properties {
                return Some(index);
            }
        }

        None
    }

    fn menu_item_is_separator(menu: HMENU, index: u32) -> bool {
        let mut info = MENUITEMINFOW {
            cbSize: size_of::<MENUITEMINFOW>() as u32,
            fMask: MIIM_FTYPE,
            ..Default::default()
        };
        // SAFETY: Read-only query against a valid index of this menu.
        unsafe { GetMenuItemInfoW(menu, index, true, &mut info) }.is_ok()
            && info.fType == MFT_SEPARATOR
    }

    /// Appends the host-owned "rename" entry to a populated Shell menu. The id
    /// sits above the range offered to the Shell handlers, so it can never
    /// collide. A plain text item matches the classic Win10 menu look (no
    /// icon, no owner-draw); the trailing separator is skipped when the Shell
    /// menu already ends with one, so no blank gap is doubled.
    fn append_host_rename_item(menu: HMENU, rename_label: Option<&str>) -> Result<(), String> {
        let Some(label) = rename_label.map(str::trim) else {
            return Ok(());
        };
        if label.is_empty() || label.len() > CONTEXT_MENU_CUSTOM_LABEL_MAX_LEN {
            return Ok(());
        }

        let mut separator_needed = true;
        // SAFETY: Read-only menu query; the info struct is the documented
        // MENUITEMINFOW for the last position.
        let item_count = unsafe { GetMenuItemCount(Some(menu)) };
        if item_count > 0 {
            let mut info = MENUITEMINFOW {
                cbSize: size_of::<MENUITEMINFOW>() as u32,
                fMask: MIIM_FTYPE,
                ..Default::default()
            };
            // SAFETY: The last item index is valid because item_count > 0 and
            // the menu is not concurrently modified on this STA thread.
            let query = unsafe { GetMenuItemInfoW(menu, (item_count - 1) as u32, true, &mut info) };
            if query.is_ok() && info.fType == MFT_SEPARATOR {
                separator_needed = false;
            }
        }

        if separator_needed {
            // SAFETY: Appending a separator cannot affect Shell-owned ids.
            unsafe { AppendMenuW(menu, MF_SEPARATOR, 0, PCWSTR::null()) }
                .map_err(|error| format!("Host menu separator append failed: {error}"))?;
        }

        let wide: Vec<u16> = label.encode_utf16().chain(std::iter::once(0)).collect();
        // SAFETY: The label buffer is NUL-terminated and outlives the append.
        unsafe {
            AppendMenuW(
                menu,
                Default::default(),
                CONTEXT_MENU_CUSTOM_RENAME_COMMAND_ID as usize,
                PCWSTR(wide.as_ptr()),
            )
        }
        .map_err(|error| format!("Host menu rename append failed: {error}"))?;
        Ok(())
    }

    /// Maps a failed InvokeCommand HRESULT onto the protocol's classified
    /// exit codes. E_FAIL is the documented "handler does not own this
    /// command" answer; cancelled and permission families get their own codes
    /// so the host can show a specific message instead of a generic failure.
    fn classify_invoke_failure(hresult: u32) -> i32 {
        const E_FAIL: u32 = 0x8000_4005;
        const E_ABORT: u32 = 0x8000_4004;
        const ERROR_CANCELLED_AS_HRESULT: u32 = 0x8007_04C7;
        const E_ACCESSDENIED: u32 = 0x8007_0005;
        const ERROR_ELEVATION_REQUIRED_AS_HRESULT: u32 = 0x8007_02E4;
        match hresult {
            E_FAIL => CONTEXT_MENU_EXIT_FAILED_UNSUPPORTED,
            E_ABORT | ERROR_CANCELLED_AS_HRESULT => CONTEXT_MENU_EXIT_FAILED_CANCELLED,
            E_ACCESSDENIED | ERROR_ELEVATION_REQUIRED_AS_HRESULT => {
                CONTEXT_MENU_EXIT_FAILED_ACCESS_DENIED
            }
            _ => CONTEXT_MENU_EXIT_FAILED,
        }
    }

    /// Long-lived context-menu server: one STA apartment and owner window are
    /// reused across right-clicks so third-party handler DLLs load once. The
    /// process exits by itself when DeskBox closes its stdin pipe, retires
    /// after CONTEXT_MENU_SERVER_MAX_MENUS menus, or after repeated failures
    /// that suggest a poisoned apartment.
    fn run_context_menu_server(initial_dark: bool) -> Result<i32, String> {
        apply_per_monitor_dpi_awareness();
        // The process-wide theme should be in place before the first window or
        // menu exists; later rounds re-apply it when DeskBox's theme changes.
        set_process_menu_theme(initial_dark);
        let _ole_guard = initialize_ole()?;
        let owner = create_context_menu_window()?;
        let command_event = HandleGuard(
            unsafe { CreateEventW(None, false, false, PCWSTR::null()) }
                .map_err(|error| format!("Context menu event creation failed: {error}"))?,
        );
        let command_event_raw = command_event.0.0 as isize;
        write_stdout(b"ready\n")?;

        let (command_sender, command_receiver) = mpsc::channel::<String>();
        // The reader thread owns stdin so the STA thread below stays free to
        // dispatch messages between commands; EOF (DeskBox exited) surfaces as
        // a disconnected channel. Cancellation is handled here rather than in
        // the loop because the main thread is blocked inside TrackPopupMenuEx
        // while the menu is open, and only a posted key ends its modal loop.
        let owner_raw = owner.0.0 as isize;
        std::thread::spawn(move || {
            let notify_sta = || unsafe {
                let _ = SetEvent(HANDLE(command_event_raw as *mut c_void));
            };
            let stdin = io::stdin();
            let mut lines = stdin.lock();
            loop {
                let mut line = String::new();
                match lines.read_line(&mut line) {
                    Ok(0) | Err(_) => {
                        dismiss_open_menu(owner_raw);
                        drop(command_sender);
                        notify_sta();
                        break;
                    }
                    Ok(_) => {
                        let command = normalize_command_line(&line);
                        if command == "cancel" {
                            dismiss_open_menu(owner_raw);
                            continue;
                        }
                        if command == "quit" {
                            dismiss_open_menu(owner_raw);
                            let _ = command_sender.send("quit".to_string());
                            notify_sta();
                            break;
                        }
                        if command_sender.send(command.to_string()).is_err() {
                            break;
                        }
                        notify_sta();
                    }
                }
            }
        });

        let mut menus_served: u32 = 0;
        let mut consecutive_failures: u32 = 0;
        let mut last_menu_source_safe_for_flush = false;
        loop {
            pump_messages_once();
            let line = match command_receiver.try_recv() {
                Ok(line) => line,
                Err(mpsc::TryRecvError::Empty) => {
                    unsafe {
                        let wait_handles = [command_event.0];
                        let _ = MsgWaitForMultipleObjectsEx(
                            Some(&wait_handles),
                            5_000,
                            QS_ALLINPUT,
                            MWMO_INPUTAVAILABLE,
                        );
                    }
                    continue;
                }
                Err(mpsc::TryRecvError::Disconnected) => break,
            };
            let command = line;
            if command == "quit" {
                break;
            }
            if command == "warmup" {
                match warm_context_menu_handlers(owner.0) {
                    Ok(()) => write_stdout(b"warm ok\n")?,
                    Err(error) => {
                        eprintln!("{error}");
                        write_stdout(b"warm err\n")?;
                    }
                }
                continue;
            }
            let Some(payload) = command.strip_prefix("menu\t") else {
                // Third-party handlers may printf into the shared stdout, so
                // unknown input is not fatal. Report it anyway: a dropped
                // protocol line used to fail silently for 15s per attempt.
                if !command.is_empty() {
                    eprintln!("ignored unexpected command line: {command}");
                }
                continue;
            };
            let result_code = match parse_menu_command(payload) {
                Ok((path, screen_x, screen_y, dark, rename_label)) => {
                    last_menu_source_safe_for_flush = is_safe_local_clipboard_flush_source(&path);
                    match run_menu_on_owner(
                        owner.0,
                        &path,
                        screen_x,
                        screen_y,
                        dark,
                        b"shown\n",
                        MenuTarget::Item(rename_label.as_deref()),
                    ) {
                        Ok(code) => code,
                        Err(error) => {
                            eprintln!("{error}");
                            CONTEXT_MENU_EXIT_FAILED
                        }
                    }
                }
                Err(error) => {
                    eprintln!("{error}");
                    CONTEXT_MENU_EXIT_FAILED
                }
            };
            let mut detail = format!(
                "result {result_code} src={} fg={} hook={}",
                if MENU_CANCELLED_BY_OUTSIDE_CLICK.load(Ordering::Relaxed) {
                    "outside-click"
                } else {
                    "menu"
                },
                if MENU_FOREGROUND_OK.load(Ordering::Relaxed) {
                    1
                } else {
                    0
                },
                if MENU_HOOK_INSTALLED.load(Ordering::Relaxed) {
                    1
                } else {
                    0
                },
            );
            if result_code == CONTEXT_MENU_EXIT_CUSTOM_COMMAND {
                detail.push_str(" custom=rename");
            }
            let invoke_hr = LAST_INVOKE_FAILURE_HR.load(Ordering::Relaxed);
            if invoke_hr != 0 {
                detail.push_str(&format!(" hr=0x{invoke_hr:08X}"));
            }
            LAST_INVOKE_FAILURE_VERB.with(|slot| {
                if let Some(verb) = slot.borrow().as_deref() {
                    detail.push_str(&format!(" verb={verb}"));
                }
            });
            // The host reads this with a line reader; without the terminating
            // newline the round stalls until the pipe EOFs or the 10-minute
            // interaction budget expires, swallowing every later right-click.
            detail.push('\n');
            write_stdout(detail.as_bytes())?;
            menus_served += 1;
            if result_code == CONTEXT_MENU_EXIT_FAILED {
                consecutive_failures += 1;
            } else {
                consecutive_failures = 0;
            }
            if should_retire_context_menu_server(result_code, menus_served, consecutive_failures) {
                if last_menu_source_safe_for_flush && current_thread_owns_clipboard() {
                    unsafe {
                        let _ = OleFlushClipboard();
                    }
                    pump_messages_once();
                }
                write_stdout(b"bye\n")?;
                return Ok(0);
            }
        }
        if last_menu_source_safe_for_flush && current_thread_owns_clipboard() {
            unsafe {
                let _ = OleFlushClipboard();
            }
            pump_messages_once();
        }
        Ok(0)
    }

    /// Retires the warm context-menu server once its menu budget or consecutive
    /// failure cap is reached, except on host-owned custom commands (such as
    /// rename): destroying the foreground proxy owner HWND immediately after
    /// `AllowSetForegroundWindow(ASFW_ANY)` causes Windows to hand foreground to
    /// an arbitrary third-party window and revokes DeskBox's foreground grant
    /// before the inline rename editor can activate.
    fn should_retire_context_menu_server(
        result_code: i32,
        menus_served: u32,
        consecutive_failures: u32,
    ) -> bool {
        if consecutive_failures >= CONTEXT_MENU_SERVER_MAX_CONSECUTIVE_FAILURES {
            return true;
        }

        result_code != CONTEXT_MENU_EXIT_CUSTOM_COMMAND
            && menus_served >= CONTEXT_MENU_SERVER_MAX_MENUS
    }

    /// Loads and populates one throwaway menu so the shared handler DLLs are
    /// warm before the first real right-click.
    fn warm_context_menu_handlers(owner: HWND) -> Result<(), String> {
        let warm_path = Path::new(CONTEXT_MENU_WARMUP_PATH);
        let context_menu = create_shell_context_menu(owner, warm_path)?;
        let menu = MenuGuard(
            unsafe { CreatePopupMenu() }
                .map_err(|error| format!("Popup menu creation failed: {error}"))?,
        );
        // SAFETY: Same population call as the interactive path; the menu is
        // destroyed immediately instead of being displayed.
        unsafe {
            context_menu.QueryContextMenu(
                menu.0,
                0,
                CONTEXT_MENU_FIRST_COMMAND_ID,
                CONTEXT_MENU_LAST_COMMAND_ID,
                CMF_NORMAL | CMF_EXPLORE | CMF_ITEMMENU,
            )
        }
        .ok()
        .map_err(|error| format!("Shell menu population failed: {error}"))
    }

    fn create_background_context_menu(owner: HWND, path: &Path) -> Result<IContextMenu, String> {
        if !path.is_absolute() || !path.is_dir() {
            return Err("Folder background requires an existing directory".to_string());
        }
        let wide = encode_wide_path(path);
        // SAFETY: the PIDL is resolved by the Shell on the menu STA. The owner
        // belongs to the same STA and lives through TrackPopupMenu and InvokeCommand.
        unsafe {
            let item: IShellItem = SHCreateItemFromParsingName(PCWSTR(wide.as_ptr()), None)
                .map_err(|e| format!("Folder resolution failed: {e}"))?;
            let folder: IShellFolder = item
                .BindToHandler(None, &windows::Win32::UI::Shell::BHID_SFObject)
                .map_err(|e| format!("Folder binding failed: {e}"))?;
            folder
                .CreateViewObject(owner)
                .map_err(|e| format!("Folder background menu unavailable: {e}"))
        }
    }

    fn create_shell_context_menu(owner: HWND, path: &Path) -> Result<IContextMenu, String> {
        create_selection_context_menu(owner, &[path.to_path_buf()])
    }

    fn create_selection_context_menu(
        owner: HWND,
        paths: &[PathBuf],
    ) -> Result<IContextMenu, String> {
        let mut pidls = Vec::with_capacity(paths.len());
        let mut children = Vec::with_capacity(paths.len());
        let mut parent = None;
        for path in paths {
            let parsing_name: Vec<u16> = encode_wide_path(path);
            let mut absolute_pidl: *mut ITEMIDLIST = std::ptr::null_mut();
            // SAFETY: The zero-terminated parsing name and output storage remain
            // valid for the call.
            unsafe {
                SHParseDisplayName(
                    PCWSTR(parsing_name.as_ptr()),
                    None,
                    &mut absolute_pidl,
                    0,
                    None,
                )
            }
            .map_err(|error| format!("Shell item parsing failed: {error}"))?;
            if absolute_pidl.is_null() {
                return Err("Shell item parsing returned no item ID list".to_string());
            }
            pidls.push(ItemIdListGuard(absolute_pidl));

            let mut child_pidl: *mut ITEMIDLIST = std::ptr::null_mut();
            // SAFETY: absolute_pidl remains alive in pidls. The returned
            // child pointer is borrowed from that allocation.
            let shell_folder: IShellFolder =
                unsafe { SHBindToParent(absolute_pidl, Some(&mut child_pidl)) }
                    .map_err(|error| format!("Shell parent binding failed: {error}"))?;
            if child_pidl.is_null() {
                return Err("Shell parent binding returned no child item".to_string());
            }
            parent.get_or_insert(shell_folder);
            children.push(child_pidl as *const ITEMIDLIST);
        }
        let shell_folder = parent.ok_or("empty selection")?;
        // SAFETY: each child is borrowed from a live absolute PIDL in the same parent.
        unsafe { shell_folder.GetUIObjectOf(owner, &children, None) }
            .map_err(|error| format!("Shell context menu creation failed: {error}"))
    }

    /// Strips transport noise from one protocol line. A leading byte order
    /// mark arrives when a managed writer uses the BOM-emitting UTF-8 encoder;
    /// without this the command is silently discarded as handler noise.
    fn normalize_command_line(line: &str) -> &str {
        line.trim_end_matches(['\r', '\n'])
            .trim_start_matches('\u{feff}')
    }

    /// Ends an open Shell menu from the stdin reader thread. TrackPopupMenuEx
    /// only ends its modal loop when its owner receives input, and DeskBox's
    /// widget windows are non-activating, so an outside click on them never
    /// produces the WM_ACTIVATE(WA_INACTIVE) that would otherwise dismiss the
    /// menu. Posting Escape to the owner is that input.
    #[rustfmt::skip]
    fn dismiss_open_menu(owner_raw: isize) {
        if ACTIVE_MENU_OWNER.load(Ordering::Acquire) == 0 {
            return;
        }
        let owner = HWND(owner_raw as *mut std::ffi::c_void);
        // SAFETY: The handle belongs to this process and outlives the reader
        // thread; posting Escape only while a menu is actively tracked avoids
        // queueing stale keystrokes that could dismiss the next popup menu.
        unsafe {
            let _ = PostMessageW(Some(owner), WM_KEYDOWN, WPARAM(VK_ESCAPE.0 as usize), LPARAM(0));
            let _ = PostMessageW(Some(owner), WM_KEYUP, WPARAM(VK_ESCAPE.0 as usize), LPARAM(0));
        }
    }

    fn parse_menu_command(
        payload: &str,
    ) -> Result<(PathBuf, i32, i32, bool, Option<String>), String> {
        // "x\ty\tdark\tpath[\trename-label]". Tabs are invalid in Windows
        // paths, so splitting on the next tab cannot truncate a real path.
        let mut fields = payload.splitn(5, '\t');
        let screen_x = fields
            .next()
            .and_then(|value| value.parse::<i32>().ok())
            .ok_or("invalid context menu x coordinate")?;
        let screen_y = fields
            .next()
            .and_then(|value| value.parse::<i32>().ok())
            .ok_or("invalid context menu y coordinate")?;
        let dark = fields
            .next()
            .map(menu_dark_from_token)
            .ok_or("missing context menu theme")?;
        let path = fields
            .next()
            .filter(|value| !value.is_empty())
            .ok_or("missing context menu path")?;
        let rename_label = fields
            .next()
            .map(|value| value.to_string())
            .filter(|value| !value.trim().is_empty());
        Ok((PathBuf::from(path), screen_x, screen_y, dark, rename_label))
    }

    fn encode_wide_path(path: &Path) -> Vec<u16> {
        path.as_os_str()
            .encode_wide()
            .chain(std::iter::once(0))
            .collect()
    }

    fn apply_per_monitor_dpi_awareness() {
        // SAFETY: Called before any window exists in this process. The value
        // matches DeskBox's PerMonitorV2 host so screen coordinates and
        // owner-drawn menu content use the same physical pixels. A failure
        // keeps the system default and only degrades scaled displays.
        unsafe {
            let _ = SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        }
    }

    /// Dispatches pending messages for the STA thread once without blocking.
    fn pump_messages_once() {
        // SAFETY: The message and its windows belong to this STA thread; only
        // messages addressed to the proxy's own windows are dispatched.
        unsafe {
            let mut message = MSG::default();
            while PeekMessageW(&mut message, None, 0, 0, PM_REMOVE).as_bool() {
                let _ = TranslateMessage(&message);
                DispatchMessageW(&message);
            }
        }
    }

    /// Keeps the STA thread dispatching for `duration` so verbs that complete
    /// through posted messages or callbacks after InvokeCommand returns are
    /// not terminated mid-flight. Uses MsgWaitForMultipleObjectsEx so incoming
    /// cross-process COM/OLE SendMessage calls wake the STA immediately.
    fn pump_messages(duration: Duration) {
        let deadline = Instant::now() + duration;
        pump_messages_once();
        loop {
            let now = Instant::now();
            if now >= deadline {
                break;
            }
            let remaining_ms = deadline
                .saturating_duration_since(now)
                .as_millis()
                .min(CONTEXT_MENU_SERVER_POLL.as_millis()) as u32;
            if remaining_ms == 0 {
                break;
            }
            unsafe {
                let _ = MsgWaitForMultipleObjectsEx(
                    None,
                    remaining_ms,
                    QS_ALLINPUT,
                    MWMO_INPUTAVAILABLE,
                );
            }
            pump_messages_once();
        }
    }

    fn create_context_menu_window() -> Result<WindowGuard, String> {
        let class_name: Vec<u16> = "DeskBoxShellContextMenuProxyWindow"
            .encode_utf16()
            .chain(std::iter::once(0))
            .collect();
        // SAFETY: The current module handle is valid for class registration and
        // hidden-window creation in this process.
        let module = unsafe { GetModuleHandleW(None) }
            .map_err(|error| format!("Module handle lookup failed: {error}"))?;
        let window_class = WNDCLASSW {
            lpfnWndProc: Some(context_menu_window_proc),
            hInstance: module.into(),
            lpszClassName: PCWSTR(class_name.as_ptr()),
            ..Default::default()
        };
        // RegisterClassW can legitimately report zero if an earlier request in
        // the same process registered the identical class; CreateWindowExW is
        // the authoritative success check.
        unsafe { RegisterClassW(&window_class) };
        // SAFETY: Class data stays alive for the call. A zero-sized, invisible
        // top-level HWND is sufficient as an in-process context-menu owner.
        // WS_EX_TOPMOST puts the owned menu popup into the TOPMOST band so it
        // renders above DeskBox's deliberately topmost widget surfaces (the
        // stack popover host is permanently topmost).
        let window = unsafe {
            CreateWindowExW(
                WS_EX_TOPMOST,
                PCWSTR(class_name.as_ptr()),
                PCWSTR::null(),
                WINDOW_STYLE::default(),
                0,
                0,
                0,
                0,
                None,
                None,
                Some(module.into()),
                None,
            )
        }
        .map_err(|error| format!("Context menu owner window creation failed: {error}"))?;
        Ok(WindowGuard(window))
    }

    const PICK_DIALOG_EXIT_PICKED: i32 = 0;
    const PICK_DIALOG_EXIT_CANCELLED: i32 = 2;
    const PICK_DIALOG_EXIT_FAILED: i32 = 3;
    const HRESULT_ERROR_CANCELLED: i32 = 0x8007_04C7_u32 as i32;

    struct CoTaskMemStringGuard(PWSTR);

    impl Drop for CoTaskMemStringGuard {
        fn drop(&mut self) {
            if !self.0.is_null() {
                // SAFETY: Allocated by IShellItem::GetDisplayName via CoTaskMemAlloc.
                unsafe {
                    CoTaskMemFree(Some(self.0.0.cast()));
                }
            }
        }
    }

    fn create_picker_owner_window(
        anchor_x: i32,
        anchor_y: i32,
        top_most: bool,
    ) -> Result<WindowGuard, String> {
        let class_name: Vec<u16> = "STATIC\0".encode_utf16().collect();
        let window_name: Vec<u16> = "DeskBox Picker Host\0".encode_utf16().collect();
        let module = unsafe { GetModuleHandleW(None) }
            .map_err(|error| format!("Module handle lookup failed: {error}"))?;
        let mut ex_style = WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_TRANSPARENT;
        if top_most {
            ex_style |= WS_EX_TOPMOST;
        }
        let window = unsafe {
            CreateWindowExW(
                ex_style,
                PCWSTR(class_name.as_ptr()),
                PCWSTR(window_name.as_ptr()),
                WS_POPUP,
                anchor_x,
                anchor_y,
                1,
                1,
                None,
                None,
                Some(module.into()),
                None,
            )
        }
        .map_err(|error| format!("Picker owner window creation failed: {error}"))?;

        let guard = WindowGuard(window);
        unsafe {
            let _ = SetLayeredWindowAttributes(window, COLORREF(0), 0, LWA_ALPHA);
            let _ = ShowWindow(window, SW_SHOWNORMAL);
            let flags = SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE;
            if top_most {
                let _ = SetWindowPos(window, Some(HWND_TOPMOST), 0, 0, 0, 0, flags);
                let _ = SetForegroundWindow(window);
            } else if !SetForegroundWindow(window).as_bool() {
                let _ = SetWindowPos(window, Some(HWND_TOPMOST), 0, 0, 0, 0, flags);
                let _ = SetWindowPos(window, Some(HWND_NOTOPMOST), 0, 0, 0, 0, flags);
            }
        }
        pump_messages_once();
        Ok(guard)
    }

    fn shell_item_filesystem_path(
        item: &IShellItem,
    ) -> Result<Option<String>, windows::core::Error> {
        let raw_name = unsafe { item.GetDisplayName(SIGDN_FILESYSPATH) }?;
        let _guard = CoTaskMemStringGuard(raw_name);
        if raw_name.is_null() {
            return Ok(None);
        }

        // SAFETY: GetDisplayName returns a NUL-terminated UTF-16 string on S_OK.
        let mut len = 0usize;
        unsafe {
            while *raw_name.0.add(len) != 0 {
                len += 1;
            }
            let slice = std::slice::from_raw_parts(raw_name.0, len);
            let text = OsString::from_wide(slice).to_string_lossy().into_owned();
            if text.is_empty() {
                Ok(None)
            } else {
                Ok(Some(text))
            }
        }
    }

    fn close_current_process_file_dialogs() {
        unsafe extern "system" fn close_dialog_callback(hwnd: HWND, l_param: LPARAM) -> BOOL {
            let target_pid = l_param.0 as u32;
            let mut window_pid = 0u32;
            unsafe {
                let _ = GetWindowThreadProcessId(hwnd, Some(&mut window_pid));
            }
            if window_pid != target_pid {
                return BOOL(1);
            }

            let mut class_buf = [0u16; 32];
            let len = unsafe { GetClassNameW(hwnd, &mut class_buf) };
            if len > 0 {
                let class_name = String::from_utf16_lossy(&class_buf[..len as usize]);
                if class_name == "#32770" {
                    unsafe {
                        let _ = PostMessageW(Some(hwnd), WM_CLOSE, WPARAM(0), LPARAM(0));
                    }
                }
            }
            BOOL(1)
        }

        let self_pid = std::process::id() as isize;
        unsafe {
            let _ = EnumWindows(Some(close_dialog_callback), LPARAM(self_pid));
        }
    }

    fn spawn_picker_stdin_eof_watchdog(picker_done: &Arc<AtomicBool>) {
        let done = Arc::clone(picker_done);
        let _ = std::thread::Builder::new()
            .name("picker-stdin-eof".to_string())
            .spawn(move || {
                let mut buf = [0u8; 1];
                loop {
                    match io::stdin().read(&mut buf) {
                        Ok(0) | Err(_) => break,
                        Ok(_) => continue,
                    }
                }
                if !done.load(Ordering::Acquire) {
                    close_current_process_file_dialogs();
                    std::thread::sleep(Duration::from_millis(350));
                    if !done.load(Ordering::Acquire) {
                        std::process::exit(PICK_DIALOG_EXIT_CANCELLED);
                    }
                }
            });
    }

    fn parse_file_filter_entries(raw: Option<&str>) -> Vec<(String, String)> {
        let Some(raw_text) = raw else {
            return Vec::new();
        };
        let mut patterns: Vec<String> = Vec::new();
        for token in raw_text.split(';') {
            let trimmed = token.trim();
            if trimmed.is_empty() {
                continue;
            }
            if trimmed == "*" || trimmed == "*.*" || trimmed == ".*" {
                return Vec::new();
            }
            let normalized = if let Some(stripped) = trimmed.strip_prefix("*.") {
                format!("*.{stripped}")
            } else if let Some(stripped) = trimmed.strip_prefix('.') {
                format!("*.{stripped}")
            } else {
                format!("*.{trimmed}")
            };
            if normalized.len() <= 2 {
                continue;
            }
            if !patterns
                .iter()
                .any(|existing| existing.eq_ignore_ascii_case(&normalized))
            {
                patterns.push(normalized);
            }
        }
        if patterns.is_empty() {
            return Vec::new();
        }
        if patterns.len() == 1 {
            let single = patterns.remove(0);
            return vec![(single.clone(), single)];
        }
        let combined_spec = patterns.join(";");
        let combined_label = patterns.join("; ");
        let mut entries = Vec::with_capacity(patterns.len() + 1);
        entries.push((combined_label, combined_spec));
        for pattern in patterns {
            entries.push((pattern.clone(), pattern));
        }
        entries
    }

    fn run_pick_folder(
        anchor_x: i32,
        anchor_y: i32,
        dark: bool,
        watch_stdin: bool,
        top_most: bool,
    ) -> Result<i32, String> {
        apply_per_monitor_dpi_awareness();
        set_process_menu_theme(dark);
        let picker_done = Arc::new(AtomicBool::new(false));
        if watch_stdin {
            spawn_picker_stdin_eof_watchdog(&picker_done);
        }
        let _com_guard = initialize_com()?;
        let outcome: Result<Option<String>, windows::core::Error> = (|| {
            let owner = create_picker_owner_window(anchor_x, anchor_y, top_most).ok();
            let owner_hwnd = owner.as_ref().map(|guard| guard.0);
            if let Some(hwnd) = owner_hwnd {
                apply_menu_theme(hwnd, dark);
            }
            let dialog: IFileOpenDialog =
                unsafe { CoCreateInstance(&FileOpenDialog, None, CLSCTX_INPROC_SERVER) }?;
            let options: FILEOPENDIALOGOPTIONS =
                FOS_PICKFOLDERS | FOS_FORCEFILESYSTEM | FOS_PATHMUSTEXIST;
            unsafe { dialog.SetOptions(options) }?;
            let show_result = unsafe { dialog.Show(owner_hwnd) };
            unsafe {
                let _ = AllowSetForegroundWindow(ASFW_ANY);
            }
            show_result?;
            let item = unsafe { dialog.GetResult() }?;
            let picked = shell_item_filesystem_path(&item)?;
            drop(item);
            drop(dialog);
            drop(owner);
            pump_messages_once();
            Ok(picked)
        })();
        picker_done.store(true, Ordering::Release);

        match outcome {
            Ok(Some(folder)) => {
                let mut payload = folder;
                payload.push('\n');
                write_stdout(payload.as_bytes())?;
                unsafe {
                    let _ = AllowSetForegroundWindow(ASFW_ANY);
                }
                Ok(PICK_DIALOG_EXIT_PICKED)
            }
            Ok(None) => Ok(PICK_DIALOG_EXIT_CANCELLED),
            Err(error) if error.code().0 == HRESULT_ERROR_CANCELLED => {
                Ok(PICK_DIALOG_EXIT_CANCELLED)
            }
            Err(error) => {
                eprintln!("hr=0x{:08X} {error}", error.code().0 as u32);
                Ok(PICK_DIALOG_EXIT_FAILED)
            }
        }
    }

    #[allow(clippy::too_many_arguments)]
    fn run_pick_files(
        anchor_x: i32,
        anchor_y: i32,
        default_folder: Option<&Path>,
        filter_spec: Option<&str>,
        allow_multi_select: bool,
        no_dereference_links: bool,
        dark: bool,
        watch_stdin: bool,
        top_most: bool,
    ) -> Result<i32, String> {
        apply_per_monitor_dpi_awareness();
        set_process_menu_theme(dark);
        let picker_done = Arc::new(AtomicBool::new(false));
        if watch_stdin {
            spawn_picker_stdin_eof_watchdog(&picker_done);
        }
        let _com_guard = initialize_com()?;
        let filter_entries = parse_file_filter_entries(filter_spec);
        let outcome: Result<Vec<String>, windows::core::Error> = (|| {
            let owner = create_picker_owner_window(anchor_x, anchor_y, top_most).ok();
            let owner_hwnd = owner.as_ref().map(|guard| guard.0);
            if let Some(hwnd) = owner_hwnd {
                apply_menu_theme(hwnd, dark);
            }
            let dialog: IFileOpenDialog =
                unsafe { CoCreateInstance(&FileOpenDialog, None, CLSCTX_INPROC_SERVER) }?;
            let mut options: FILEOPENDIALOGOPTIONS =
                FOS_FORCEFILESYSTEM | FOS_PATHMUSTEXIST | FOS_FILEMUSTEXIST;
            if allow_multi_select {
                options |= FOS_ALLOWMULTISELECT;
            }
            if no_dereference_links {
                options |= FOS_NODEREFERENCELINKS;
            }
            unsafe { dialog.SetOptions(options) }?;

            let wide_filters: Vec<(Vec<u16>, Vec<u16>)> = filter_entries
                .iter()
                .map(|(label, spec)| {
                    let wide_label: Vec<u16> =
                        label.encode_utf16().chain(std::iter::once(0)).collect();
                    let wide_spec: Vec<u16> =
                        spec.encode_utf16().chain(std::iter::once(0)).collect();
                    (wide_label, wide_spec)
                })
                .collect();
            if !wide_filters.is_empty() {
                let specs: Vec<COMDLG_FILTERSPEC> = wide_filters
                    .iter()
                    .map(|(wide_label, wide_spec)| COMDLG_FILTERSPEC {
                        pszName: PCWSTR(wide_label.as_ptr()),
                        pszSpec: PCWSTR(wide_spec.as_ptr()),
                    })
                    .collect();
                unsafe { dialog.SetFileTypes(&specs) }?;
                unsafe { dialog.SetFileTypeIndex(1) }?;
            }

            if let Some(folder_path) = default_folder {
                let wide: Vec<u16> = folder_path
                    .as_os_str()
                    .encode_wide()
                    .chain(std::iter::once(0))
                    .collect();
                if let Ok(folder_item) = unsafe {
                    SHCreateItemFromParsingName::<_, _, IShellItem>(PCWSTR(wide.as_ptr()), None)
                } {
                    let _ = unsafe { dialog.SetDefaultFolder(&folder_item) };
                }
            }

            let show_result = unsafe { dialog.Show(owner_hwnd) };
            unsafe {
                let _ = AllowSetForegroundWindow(ASFW_ANY);
            }
            show_result?;
            let mut paths = Vec::new();
            if allow_multi_select {
                let results: IShellItemArray = unsafe { dialog.GetResults() }?;
                let count = unsafe { results.GetCount() }?;
                paths.reserve(count as usize);
                for index in 0..count {
                    let item = unsafe { results.GetItemAt(index) }?;
                    if let Some(path) = shell_item_filesystem_path(&item)? {
                        paths.push(path);
                    }
                }
            } else {
                let item = unsafe { dialog.GetResult() }?;
                if let Some(path) = shell_item_filesystem_path(&item)? {
                    paths.push(path);
                }
            }
            drop(dialog);
            drop(owner);
            pump_messages_once();
            Ok(paths)
        })();
        picker_done.store(true, Ordering::Release);

        match outcome {
            Ok(paths) if !paths.is_empty() => {
                let mut payload = paths.join("\n");
                payload.push('\n');
                write_stdout(payload.as_bytes())?;
                unsafe {
                    let _ = AllowSetForegroundWindow(ASFW_ANY);
                }
                Ok(PICK_DIALOG_EXIT_PICKED)
            }
            Ok(_) => Ok(PICK_DIALOG_EXIT_CANCELLED),
            Err(error) if error.code().0 == HRESULT_ERROR_CANCELLED => {
                Ok(PICK_DIALOG_EXIT_CANCELLED)
            }
            Err(error) => {
                eprintln!("hr=0x{:08X} {error}", error.code().0 as u32);
                Ok(PICK_DIALOG_EXIT_FAILED)
            }
        }
    }

    #[allow(clippy::too_many_arguments)]
    fn run_pick_save_file(
        anchor_x: i32,
        anchor_y: i32,
        default_folder: Option<&Path>,
        default_name: Option<&str>,
        default_extension: Option<&str>,
        filter_entries: &[(String, String)],
        dark: bool,
        watch_stdin: bool,
        top_most: bool,
    ) -> Result<i32, String> {
        apply_per_monitor_dpi_awareness();
        set_process_menu_theme(dark);
        let picker_done = Arc::new(AtomicBool::new(false));
        if watch_stdin {
            spawn_picker_stdin_eof_watchdog(&picker_done);
        }
        let _com_guard = initialize_com()?;
        let outcome: Result<Option<String>, windows::core::Error> = (|| {
            let owner = create_picker_owner_window(anchor_x, anchor_y, top_most).ok();
            let owner_hwnd = owner.as_ref().map(|guard| guard.0);
            if let Some(hwnd) = owner_hwnd {
                apply_menu_theme(hwnd, dark);
            }
            let dialog: IFileSaveDialog =
                unsafe { CoCreateInstance(&FileSaveDialog, None, CLSCTX_INPROC_SERVER) }?;
            let options: FILEOPENDIALOGOPTIONS = FOS_FORCEFILESYSTEM
                | FOS_PATHMUSTEXIST
                | FOS_OVERWRITEPROMPT
                | FOS_NOREADONLYRETURN;
            unsafe { dialog.SetOptions(options) }?;

            let wide_filters: Vec<(Vec<u16>, Vec<u16>)> = filter_entries
                .iter()
                .map(|(label, spec)| {
                    let wide_label: Vec<u16> =
                        label.encode_utf16().chain(std::iter::once(0)).collect();
                    let wide_spec: Vec<u16> =
                        spec.encode_utf16().chain(std::iter::once(0)).collect();
                    (wide_label, wide_spec)
                })
                .collect();
            if !wide_filters.is_empty() {
                let specs: Vec<COMDLG_FILTERSPEC> = wide_filters
                    .iter()
                    .map(|(wide_label, wide_spec)| COMDLG_FILTERSPEC {
                        pszName: PCWSTR(wide_label.as_ptr()),
                        pszSpec: PCWSTR(wide_spec.as_ptr()),
                    })
                    .collect();
                unsafe { dialog.SetFileTypes(&specs) }?;
                unsafe { dialog.SetFileTypeIndex(1) }?;
            }

            if let Some(ext) = default_extension.filter(|value| !value.trim().is_empty()) {
                let wide_ext: Vec<u16> = ext
                    .trim()
                    .trim_start_matches('.')
                    .encode_utf16()
                    .chain(std::iter::once(0))
                    .collect();
                unsafe { dialog.SetDefaultExtension(PCWSTR(wide_ext.as_ptr())) }?;
            }

            if let Some(name) = default_name.filter(|value| !value.trim().is_empty()) {
                let wide_name: Vec<u16> = name.encode_utf16().chain(std::iter::once(0)).collect();
                unsafe { dialog.SetFileName(PCWSTR(wide_name.as_ptr())) }?;
            }

            if let Some(folder_path) = default_folder {
                let wide: Vec<u16> = folder_path
                    .as_os_str()
                    .encode_wide()
                    .chain(std::iter::once(0))
                    .collect();
                if let Ok(folder_item) = unsafe {
                    SHCreateItemFromParsingName::<_, _, IShellItem>(PCWSTR(wide.as_ptr()), None)
                } {
                    let _ = unsafe { dialog.SetDefaultFolder(&folder_item) };
                }
            }

            let show_result = unsafe { dialog.Show(owner_hwnd) };
            unsafe {
                let _ = AllowSetForegroundWindow(ASFW_ANY);
            }
            show_result?;
            let item = unsafe { dialog.GetResult() }?;
            let picked = shell_item_filesystem_path(&item)?;
            drop(item);
            drop(dialog);
            drop(owner);
            pump_messages_once();
            Ok(picked)
        })();
        picker_done.store(true, Ordering::Release);

        match outcome {
            Ok(Some(path)) if !path.trim().is_empty() => {
                let mut payload = path;
                payload.push('\n');
                write_stdout(payload.as_bytes())?;
                unsafe {
                    let _ = AllowSetForegroundWindow(ASFW_ANY);
                }
                Ok(PICK_DIALOG_EXIT_PICKED)
            }
            Ok(_) => Ok(PICK_DIALOG_EXIT_CANCELLED),
            Err(error) if error.code().0 == HRESULT_ERROR_CANCELLED => {
                Ok(PICK_DIALOG_EXIT_CANCELLED)
            }
            Err(error) => {
                eprintln!("hr=0x{:08X} {error}", error.code().0 as u32);
                Ok(PICK_DIALOG_EXIT_FAILED)
            }
        }
    }

    unsafe extern "system" fn context_menu_window_proc(
        hwnd: HWND,
        message: u32,
        w_param: WPARAM,
        l_param: LPARAM,
    ) -> LRESULT {
        let handled = ACTIVE_CONTEXT_MENU.with(|active| {
            active
                .borrow()
                .as_ref()
                .and_then(|handler| unsafe { handler.handle(message, w_param, l_param) })
        });
        if let Some(result) = handled {
            return result;
        }

        // Delay-generated Shell submenus ("Send to", "Open with", archiver
        // menus) are filled during WM_INITMENUPOPUP. Report the resulting item
        // count: an empty flyout with count 0 means the message never reached a
        // populating handler, which is a different bug from a drawing problem.
        if message == WM_INITMENUPOPUP {
            // SAFETY: w_param of WM_INITMENUPOPUP is the submenu handle.
            let count = unsafe { GetMenuItemCount(Some(HMENU(w_param.0 as *mut c_void))) };
            eprintln!("initmenupopup items={count}");
        }

        // SAFETY: Unhandled messages are delegated to the system default window
        // procedure for the proxy-owned window.
        unsafe { DefWindowProcW(hwnd, message, w_param, l_param) }
    }

    fn is_context_menu2_message(message: u32, w_param: WPARAM) -> bool {
        message == WM_INITMENUPOPUP
            || ((message == WM_DRAWITEM || message == WM_MEASUREITEM) && w_param.0 == 0)
    }

    fn bitmap_to_bmp_bytes(bitmap_handle: HBITMAP) -> Result<Vec<u8>, String> {
        let mut bitmap = BITMAP::default();
        // SAFETY: bitmap points to writable BITMAP storage and the handle is
        // valid for the duration of this function.
        let object_size = unsafe {
            GetObjectW(
                HGDIOBJ(bitmap_handle.0),
                size_of::<BITMAP>() as i32,
                Some((&mut bitmap as *mut BITMAP).cast::<c_void>()),
            )
        };
        if object_size != size_of::<BITMAP>() as i32 || bitmap.bmWidth <= 0 || bitmap.bmHeight == 0
        {
            return Err("Shell returned an invalid image bitmap".to_string());
        }

        let width = bitmap.bmWidth;
        let height = bitmap.bmHeight.abs();
        let pixel_byte_count = (width as usize)
            .checked_mul(height as usize)
            .and_then(|value| value.checked_mul(4))
            .ok_or_else(|| "thumbnail dimensions overflowed".to_string())?;
        let mut pixels = vec![0u8; pixel_byte_count];
        let mut bitmap_info = BITMAPINFO::default();
        bitmap_info.bmiHeader.biSize =
            size_of::<windows::Win32::Graphics::Gdi::BITMAPINFOHEADER>() as u32;
        bitmap_info.bmiHeader.biWidth = width;
        bitmap_info.bmiHeader.biHeight = -height;
        bitmap_info.bmiHeader.biPlanes = 1;
        bitmap_info.bmiHeader.biBitCount = 32;
        bitmap_info.bmiHeader.biCompression = BI_RGB.0;
        bitmap_info.bmiHeader.biSizeImage = pixel_byte_count as u32;

        // SAFETY: GetDC/ReleaseDC are balanced. pixels and bitmap_info remain
        // valid and correctly sized for the requested top-down 32-bit DIB.
        let device_context = unsafe { GetDC(None) };
        if device_context.0.is_null() {
            return Err("unable to acquire a screen device context".to_string());
        }
        let copied_rows = unsafe {
            GetDIBits(
                device_context,
                bitmap_handle,
                0,
                height as u32,
                Some(pixels.as_mut_ptr().cast::<c_void>()),
                &mut bitmap_info,
                DIB_RGB_COLORS,
            )
        };
        unsafe {
            let _ = ReleaseDC(None, device_context);
        }
        if copied_rows != height {
            return Err("unable to copy Shell image pixels".to_string());
        }

        encode_bgra_as_bitmap_v5(width, height, pixels)
    }

    fn encode_bgra_as_bitmap_v5(
        width: i32,
        height: i32,
        mut pixels: Vec<u8>,
    ) -> Result<Vec<u8>, String> {
        if width <= 0 || height <= 0 || pixels.len() != width as usize * height as usize * 4 {
            return Err("invalid BGRA thumbnail payload".to_string());
        }

        // Several legacy Shell handlers return an opaque DDB with every alpha
        // byte cleared. Preserve that compatibility only when color data is
        // actually present; an all-zero bitmap is a blank result and must not
        // be promoted to an opaque black image or cached by DeskBox.
        if pixels.chunks_exact(4).all(|pixel| pixel[3] == 0) {
            if !pixels
                .chunks_exact(4)
                .any(|pixel| pixel[0] != 0 || pixel[1] != 0 || pixel[2] != 0)
            {
                return Err("Shell returned an empty transparent bitmap".to_string());
            }

            for pixel in pixels.chunks_exact_mut(4) {
                pixel[3] = 0xFF;
            }
        }

        let total_size = BITMAP_PIXEL_OFFSET
            .checked_add(pixels.len())
            .ok_or_else(|| "thumbnail payload is too large".to_string())?;
        let mut output = Vec::with_capacity(total_size);
        output.extend_from_slice(b"BM");
        write_u32(&mut output, total_size as u32);
        write_u16(&mut output, 0);
        write_u16(&mut output, 0);
        write_u32(&mut output, BITMAP_PIXEL_OFFSET as u32);

        write_u32(&mut output, BITMAP_V5_HEADER_SIZE as u32);
        write_i32(&mut output, width);
        write_i32(&mut output, -height);
        write_u16(&mut output, 1);
        write_u16(&mut output, 32);
        write_u32(&mut output, BI_BITFIELDS);
        write_u32(&mut output, pixels.len() as u32);
        write_i32(&mut output, 0);
        write_i32(&mut output, 0);
        write_u32(&mut output, 0);
        write_u32(&mut output, 0);
        write_u32(&mut output, 0x00FF_0000);
        write_u32(&mut output, 0x0000_FF00);
        write_u32(&mut output, 0x0000_00FF);
        write_u32(&mut output, 0xFF00_0000);
        write_u32(&mut output, LCS_SRGB);
        output.resize(output.len() + 36, 0);
        write_u32(&mut output, 0);
        write_u32(&mut output, 0);
        write_u32(&mut output, 0);
        write_u32(&mut output, LCS_GM_IMAGES);
        write_u32(&mut output, 0);
        write_u32(&mut output, 0);
        write_u32(&mut output, 0);
        debug_assert_eq!(output.len(), BITMAP_PIXEL_OFFSET);
        output.extend_from_slice(&pixels);
        Ok(output)
    }

    static PROTOCOL_STDOUT: OnceLock<Mutex<Option<std::fs::File>>> = OnceLock::new();

    fn isolate_protocol_stdout() -> &'static Mutex<Option<std::fs::File>> {
        PROTOCOL_STDOUT.get_or_init(|| {
            // SAFETY: Duplicates the inherited stdout pipe into a private File
            // handle before any third-party Shell/WIC/cloud DLL runs, then
            // redirects Win32 STD_OUTPUT_HANDLE and ucrtbase fd=1 to NUL so
            // stray printf/cout bytes can never corrupt structured payloads.
            unsafe {
                let Ok(raw_stdout) = GetStdHandle(STD_OUTPUT_HANDLE) else {
                    return Mutex::new(None);
                };
                if raw_stdout.is_invalid() || raw_stdout.0.is_null() {
                    return Mutex::new(None);
                }

                let current_process = GetCurrentProcess();
                let mut private_stdout = HANDLE::default();
                if DuplicateHandle(
                    current_process,
                    raw_stdout,
                    current_process,
                    &mut private_stdout,
                    0,
                    false,
                    DUPLICATE_SAME_ACCESS,
                )
                .is_err()
                    || private_stdout.is_invalid()
                    || private_stdout.0.is_null()
                {
                    return Mutex::new(None);
                }

                let protocol_file = std::fs::File::from_raw_handle(private_stdout.0 as RawHandle);

                if let Ok(nul_file) = std::fs::OpenOptions::new()
                    .read(true)
                    .write(true)
                    .open("NUL")
                {
                    let nul_base = HANDLE(nul_file.into_raw_handle() as *mut c_void);
                    let mut nul_for_std = HANDLE::default();
                    if DuplicateHandle(
                        current_process,
                        nul_base,
                        current_process,
                        &mut nul_for_std,
                        0,
                        false,
                        DUPLICATE_SAME_ACCESS,
                    )
                    .is_ok()
                        && !nul_for_std.is_invalid()
                        && !nul_for_std.0.is_null()
                    {
                        let _ = SetStdHandle(STD_OUTPUT_HANDLE, nul_for_std);
                    }

                    redirect_ucrtbase_stdout_to_nul(current_process, nul_base);
                    let _ = CloseHandle(nul_base);
                }

                Mutex::new(Some(protocol_file))
            }
        })
    }

    unsafe fn redirect_ucrtbase_stdout_to_nul(current_process: HANDLE, nul_base: HANDLE) {
        type GetOsfHandleFn = unsafe extern "C" fn(i32) -> isize;
        type OpenOsfHandleFn = unsafe extern "C" fn(isize, i32) -> i32;
        type Dup2Fn = unsafe extern "C" fn(i32, i32) -> i32;
        type CloseFn = unsafe extern "C" fn(i32) -> i32;

        const UCRTBASE_NAME: [u16; 13] = [
            b'u' as u16,
            b'c' as u16,
            b'r' as u16,
            b't' as u16,
            b'b' as u16,
            b'a' as u16,
            b's' as u16,
            b'e' as u16,
            b'.' as u16,
            b'd' as u16,
            b'l' as u16,
            b'l' as u16,
            0,
        ];

        let Ok(ucrt) = (unsafe { GetModuleHandleW(PCWSTR(UCRTBASE_NAME.as_ptr())) }) else {
            return;
        };
        if ucrt.is_invalid() {
            return;
        }

        let get_ptr = unsafe { GetProcAddress(ucrt, PCSTR(b"_get_osfhandle\0".as_ptr())) };
        let open_ptr = unsafe { GetProcAddress(ucrt, PCSTR(b"_open_osfhandle\0".as_ptr())) };
        let dup2_ptr = unsafe { GetProcAddress(ucrt, PCSTR(b"_dup2\0".as_ptr())) };
        let close_ptr = unsafe { GetProcAddress(ucrt, PCSTR(b"_close\0".as_ptr())) };
        let (Some(get_raw), Some(open_raw), Some(dup2_raw), Some(close_raw)) =
            (get_ptr, open_ptr, dup2_ptr, close_ptr)
        else {
            return;
        };

        let get_osfhandle: GetOsfHandleFn = unsafe { std::mem::transmute(get_raw) };
        let existing_handle = unsafe { get_osfhandle(1) };
        if existing_handle <= 0 {
            return;
        }
        let mut handle_flags = 0u32;
        if unsafe {
            GetHandleInformation(HANDLE(existing_handle as *mut c_void), &mut handle_flags)
        }
        .is_err()
        {
            return;
        }

        let mut nul_for_ucrt = HANDLE::default();
        if unsafe {
            DuplicateHandle(
                current_process,
                nul_base,
                current_process,
                &mut nul_for_ucrt,
                0,
                false,
                DUPLICATE_SAME_ACCESS,
            )
        }
        .is_err()
            || nul_for_ucrt.is_invalid()
            || nul_for_ucrt.0.is_null()
        {
            return;
        }

        let open_osfhandle: OpenOsfHandleFn = unsafe { std::mem::transmute(open_raw) };
        let dup2_fn: Dup2Fn = unsafe { std::mem::transmute(dup2_raw) };
        let close_fn: CloseFn = unsafe { std::mem::transmute(close_raw) };
        let fd = unsafe { open_osfhandle(nul_for_ucrt.0 as isize, 0) };
        if fd < 0 {
            unsafe {
                let _ = CloseHandle(nul_for_ucrt);
            }
            return;
        }
        if fd != 1 {
            unsafe {
                let _ = dup2_fn(fd, 1);
                let _ = close_fn(fd);
            }
        }
    }

    pub(crate) fn write_stdout(bytes: &[u8]) -> Result<(), String> {
        let protocol = isolate_protocol_stdout();
        let mut guard = protocol
            .lock()
            .map_err(|_| "protocol stdout lock poisoned".to_string())?;
        if let Some(file) = guard.as_mut() {
            return file
                .write_all(bytes)
                .and_then(|()| file.flush())
                .map_err(|error| format!("unable to write thumbnail payload: {error}"));
        }
        drop(guard);

        let stdout = io::stdout();
        let mut handle = stdout.lock();
        handle
            .write_all(bytes)
            .and_then(|_| handle.flush())
            .map_err(|error| format!("unable to write thumbnail payload: {error}"))
    }

    fn write_u16(output: &mut Vec<u8>, value: u16) {
        output.extend_from_slice(&value.to_le_bytes());
    }

    fn write_u32(output: &mut Vec<u8>, value: u32) {
        output.extend_from_slice(&value.to_le_bytes());
    }

    fn write_i32(output: &mut Vec<u8>, value: i32) {
        output.extend_from_slice(&value.to_le_bytes());
    }

    #[cfg(test)]
    mod tests {
        use super::*;

        #[test]
        fn queued_image_requests_do_not_open_an_offline_file() {
            use windows::Win32::Storage::FileSystem::{FILE_ATTRIBUTE_NORMAL, SetFileAttributesW};
            let path = std::env::temp_dir().join(format!(
                "deskbox-queued-thumbnail-{}.clip",
                std::process::id()
            ));
            let file = std::fs::File::create_new(&path).unwrap();
            drop(file);
            let wide = encode_wide_path(&path);
            // SAFETY: both calls operate on our temporary file and the
            // null-terminated path stays alive throughout the test.
            unsafe { SetFileAttributesW(PCWSTR(wide.as_ptr()), FILE_ATTRIBUTE_OFFLINE).unwrap() };
            let results = [
                ExtractionMode::Thumbnail,
                ExtractionMode::Icon,
                ExtractionMode::IconWithOverlays,
            ]
            .map(|mode| extract_shell_image_payload(&path, 96, mode));
            unsafe { SetFileAttributesW(PCWSTR(wide.as_ptr()), FILE_ATTRIBUTE_NORMAL).unwrap() };
            let available = has_resident_file_data(&path);
            std::fs::remove_file(&path).unwrap();
            for result in results {
                assert!(matches!(result, Err(ImageExtractionError::OnlineOnly)));
            }
            assert!(available);
        }

        #[test]
        fn recall_flags_are_file_specific_when_reading_icons() {
            for flag in [
                FILE_ATTRIBUTE_OFFLINE.0,
                FILE_ATTRIBUTE_RECALL_ON_OPEN.0,
                FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS.0,
            ] {
                assert!(is_online_only_file(flag));
                assert!(!is_online_only_file(flag | FILE_ATTRIBUTE_DIRECTORY.0));
            }
            // FILE_ATTRIBUTE_UNPINNED alone is common on fully resident files.
            assert!(!is_online_only_file(0x0010_0000));
        }

        #[test]
        fn extension_request_rejects_unrelated_or_unbounded_selections() {
            let parse = |paths: Vec<&str>| {
                parse_request_from(
                    std::iter::once("--context-menu-items")
                        .chain(paths)
                        .map(OsString::from),
                )
            };
            assert!(parse(vec![]).is_err());
            assert!(parse(vec!["relative.txt"]).is_err());
            assert!(parse(vec![r"C:\a\one", r"C:\b\two"]).is_err());
            assert!(parse(vec![r"C:\file"; 33]).is_err());
            assert!(matches!(
                parse(vec![r"C:\a\one", r"C:\a\two"]),
                Ok(ProxyRequest::ContextMenuItems(items)) if items.len() == 2
            ));
        }

        #[test]
        fn context_menu_request_accepts_folder_and_signed_coordinates() {
            let request = parse_request_from(
                ["--context-menu", r"C:\Desk Box", "-120", "845", "dark"]
                    .into_iter()
                    .map(OsString::from),
            )
            .expect("context menu request");

            match request {
                ProxyRequest::ContextMenu {
                    path,
                    screen_x,
                    screen_y,
                    dark,
                    ..
                } => {
                    assert_eq!(path, PathBuf::from(r"C:\Desk Box"));
                    assert_eq!(screen_x, -120);
                    assert_eq!(screen_y, 845);
                    assert!(dark);
                }
                _ => panic!("unexpected proxy request"),
            }
        }

        #[test]
        fn context_menu_request_defaults_to_light_theme() {
            let request = parse_request_from(
                ["--context-menu", r"C:\Desk Box", "1", "2"]
                    .into_iter()
                    .map(OsString::from),
            )
            .expect("context menu request");

            match request {
                ProxyRequest::ContextMenu { dark, .. } => assert!(!dark),
                _ => panic!("unexpected proxy request"),
            }
        }

        #[test]
        fn context_menu_request_rejects_missing_coordinate() {
            let error = match parse_request_from(
                ["--context-menu", r"C:\Desk Box", "120"]
                    .into_iter()
                    .map(OsString::from),
            ) {
                Err(error) => error,
                Ok(_) => panic!("missing y coordinate must be rejected"),
            };

            assert!(error.contains("missing context menu y coordinate"));
        }

        #[test]
        fn context_menu_server_request_parses_without_extra_arguments() {
            let request = parse_request_from(
                ["--context-menu-server", "dark"]
                    .into_iter()
                    .map(OsString::from),
            )
            .expect("context menu server request");

            match request {
                ProxyRequest::ContextMenuServer { dark } => assert!(dark),
                _ => panic!("unexpected proxy request"),
            }

            let light =
                parse_request_from(["--context-menu-server"].into_iter().map(OsString::from))
                    .expect("default theme");
            match light {
                ProxyRequest::ContextMenuServer { dark } => assert!(!dark),
                _ => panic!("unexpected proxy request"),
            }

            let error = parse_request_from(
                ["--context-menu-server", "dark", "extra"]
                    .into_iter()
                    .map(OsString::from),
            )
            .expect_err("extra arguments must be rejected");
            assert!(error.contains("unexpected extra arguments"));
        }

        #[test]
        fn command_line_normalization_strips_crlf_and_byte_order_mark() {
            assert_eq!(normalize_command_line("warmup\r\n"), "warmup");
            assert_eq!(normalize_command_line("\u{feff}warmup\n"), "warmup");
            assert_eq!(
                normalize_command_line("\u{feff}menu\t1\t2\tdark\tC:/file\n"),
                "menu\t1\t2\tdark\tC:/file"
            );
            assert_eq!(normalize_command_line(""), "");
        }

        #[test]
        fn menu_command_payload_accepts_signed_coordinates_and_spaced_paths() {
            let (path, screen_x, screen_y, dark, rename_label) =
                parse_menu_command("120\t-845\tdark\tC:\\Desk Box\\my file.txt")
                    .expect("menu command payload");

            assert_eq!(path, PathBuf::from(r"C:\Desk Box\my file.txt"));
            assert_eq!(screen_x, 120);
            assert_eq!(screen_y, -845);
            assert!(dark);
            assert!(
                rename_label.is_none(),
                "no label field means no custom item"
            );
        }

        #[test]
        fn menu_command_payload_accepts_optional_rename_label() {
            let (path, screen_x, screen_y, dark, rename_label) =
                parse_menu_command("120\t-845\tlight\tC:\\file.txt\t重命名 (&R)")
                    .expect("menu command payload with label");

            assert_eq!(path, PathBuf::from(r"C:\file.txt"));
            assert_eq!(screen_x, 120);
            assert_eq!(screen_y, -845);
            assert!(!dark);
            assert_eq!(
                rename_label.as_deref(),
                Some("重命名 (&R)"),
                "label may be any localized text"
            );

            let (_, _, _, _, blank) = parse_menu_command("120\t-845\tlight\tC:\\file.txt\t   ")
                .expect("whitespace-only label still parses");
            assert!(blank.is_none(), "blank label means no custom item");
        }

        #[test]
        fn menu_command_payload_rejects_missing_path_and_bad_coordinates() {
            assert!(parse_menu_command("120\t845").is_err());
            assert!(parse_menu_command("x\t845\tlight\tC:\\file").is_err());
            assert!(parse_menu_command("120\t845\tlight\t").is_err());
        }

        #[test]
        fn folder_background_has_a_distinct_request_kind() {
            let request = parse_request_from(
                [
                    "--folder-background-menu",
                    r"C:\test folder",
                    "-50",
                    "12",
                    "dark",
                ]
                .into_iter()
                .map(OsString::from),
            )
            .expect("folder background");
            assert!(matches!(
                request,
                ProxyRequest::ContextMenu {
                    background: true,
                    screen_x: -50,
                    screen_y: 12,
                    dark: true,
                    rename_label: None,
                    ..
                }
            ));
        }

        #[test]
        #[ignore = "Windows shell integration smoke, no menu verbs invoked"]
        fn real_folder_background_can_be_queried() {
            let _ole = initialize_ole().unwrap();
            let owner = create_context_menu_window().unwrap();
            let path = std::env::temp_dir();
            let handler = create_background_context_menu(owner.0, &path).unwrap();
            // SAFETY: initialized OLE apartment, owned popup and valid id range.
            unsafe {
                let popup = MenuGuard(CreatePopupMenu().unwrap());
                handler
                    .QueryContextMenu(popup.0, 0, 1, 0x7000, CMF_NORMAL | CMF_EXPLORE)
                    .ok()
                    .unwrap();
                assert!(GetMenuItemCount(Some(popup.0)) > 0);
            }
            assert!(
                create_background_context_menu(owner.0, &std::env::current_exe().unwrap()).is_err()
            );
        }

        #[test]
        fn one_shot_context_menu_request_accepts_optional_rename_label() {
            let request = parse_request_from(
                [
                    "--context-menu",
                    r"C:\file.txt",
                    "120",
                    "-845",
                    "dark",
                    "Rename",
                ]
                .into_iter()
                .map(OsString::from),
            )
            .expect("one-shot request with label");

            match request {
                ProxyRequest::ContextMenu {
                    path,
                    screen_x,
                    screen_y,
                    dark,
                    rename_label,
                    background: false,
                } => {
                    assert_eq!(path, PathBuf::from(r"C:\file.txt"));
                    assert_eq!(screen_x, 120);
                    assert_eq!(screen_y, -845);
                    assert!(dark);
                    assert_eq!(rename_label.as_deref(), Some("Rename"));
                }
                _ => panic!("unexpected proxy request"),
            }

            let unlabeled = parse_request_from(
                ["--context-menu", r"C:\file.txt", "120", "-845", "light"]
                    .into_iter()
                    .map(OsString::from),
            )
            .expect("one-shot request without label");
            match unlabeled {
                ProxyRequest::ContextMenu { rename_label, .. } => {
                    assert!(rename_label.is_none());
                }
                _ => panic!("unexpected proxy request"),
            }

            let error = parse_request_from(
                [
                    "--context-menu",
                    r"C:\file.txt",
                    "120",
                    "-845",
                    "light",
                    "Rename",
                    "extra",
                ]
                .into_iter()
                .map(OsString::from),
            )
            .expect_err("extra arguments must still be rejected");
            assert!(error.contains("unexpected extra arguments"));
        }

        #[test]
        fn invoke_command_failures_are_classified_into_protocol_exit_codes() {
            assert_eq!(
                classify_invoke_failure(0x8000_4005),
                CONTEXT_MENU_EXIT_FAILED_UNSUPPORTED,
                "E_FAIL is the documented unrecognized-verb answer"
            );
            assert_eq!(
                classify_invoke_failure(0x8000_4004),
                CONTEXT_MENU_EXIT_FAILED_CANCELLED
            );
            assert_eq!(
                classify_invoke_failure(0x8007_04C7),
                CONTEXT_MENU_EXIT_FAILED_CANCELLED
            );
            assert_eq!(
                classify_invoke_failure(0x8007_007A),
                CONTEXT_MENU_EXIT_FAILED
            );
            assert_eq!(
                classify_invoke_failure(0x8007_0005),
                CONTEXT_MENU_EXIT_FAILED_ACCESS_DENIED
            );
            assert_eq!(
                classify_invoke_failure(0x8007_02E4),
                CONTEXT_MENU_EXIT_FAILED_ACCESS_DENIED,
                "elevation required reads as a permission problem"
            );
            assert_eq!(
                classify_invoke_failure(0xC000_0005),
                CONTEXT_MENU_EXIT_FAILED
            );
            assert_eq!(
                classify_invoke_failure(0x8007_0057),
                CONTEXT_MENU_EXIT_FAILED
            );
            // The custom command id must stay outside the Shell handler range
            // so a handler can never mint it.
            const {
                assert!(CONTEXT_MENU_CUSTOM_RENAME_COMMAND_ID > CONTEXT_MENU_LAST_COMMAND_ID);
            }
            assert_eq!(CONTEXT_MENU_EXIT_CUSTOM_COMMAND, 5);
        }

        #[test]
        fn host_rename_item_inserts_above_properties_joining_the_edit_group() {
            let menu = MenuGuard(unsafe { CreatePopupMenu() }.expect("popup menu"));
            let push_item = |label: &str, id: u32| {
                let wide: Vec<u16> = label.encode_utf16().chain(std::iter::once(0)).collect();
                unsafe {
                    AppendMenuW(
                        menu.0,
                        Default::default(),
                        id as usize,
                        PCWSTR(wide.as_ptr()),
                    )
                }
                .expect("seed item");
            };
            unsafe {
                AppendMenuW(menu.0, MF_SEPARATOR, 0, PCWSTR::null()).expect("seed separator");
            }
            push_item("Cut", 1);
            push_item("Copy", 2);
            unsafe {
                AppendMenuW(menu.0, MF_SEPARATOR, 0, PCWSTR::null())
                    .expect("separator before properties");
            }
            push_item("Properties", 3);

            // Verb probe answers only for the Properties command id.
            insert_host_rename_item_with_verb_probe(menu.0, Some("Rename"), |command_id| {
                (command_id == 3).then(|| "properties".to_string())
            })
            .expect("rename inserted");

            let count = unsafe { GetMenuItemCount(Some(menu.0)) };
            assert_eq!(count, 6, "rename joined without adding items");
            let mut info = MENUITEMINFOW {
                cbSize: size_of::<MENUITEMINFOW>() as u32,
                fMask: MIIM_ID,
                ..Default::default()
            };
            // SAFETY: Read-only queries over valid indexes of this menu.
            unsafe { GetMenuItemInfoW(menu.0, 3, true, &mut info) }.expect("item at 3");
            assert_eq!(
                info.wID, CONTEXT_MENU_CUSTOM_RENAME_COMMAND_ID,
                "rename sits above the separator that closes the edit group"
            );
            unsafe { GetMenuItemInfoW(menu.0, 5, true, &mut info) }.expect("item at 5");
            assert_eq!(info.wID, 3, "properties stays last");
        }

        #[test]
        fn host_rename_item_inserts_directly_above_properties_without_separator() {
            let menu = MenuGuard(unsafe { CreatePopupMenu() }.expect("popup menu"));
            let wide: Vec<u16> = "Properties"
                .encode_utf16()
                .chain(std::iter::once(0))
                .collect();
            unsafe {
                AppendMenuW(menu.0, Default::default(), 7, PCWSTR(wide.as_ptr()))
                    .expect("seed properties");
            }

            insert_host_rename_item_with_verb_probe(menu.0, Some("Rename"), |command_id| {
                (command_id == 7).then(|| "Properties".to_string())
            })
            .expect("rename inserted");

            let mut info = MENUITEMINFOW {
                cbSize: size_of::<MENUITEMINFOW>() as u32,
                fMask: MIIM_ID,
                ..Default::default()
            };
            // SAFETY: Read-only query over a valid index of this menu.
            unsafe { GetMenuItemInfoW(menu.0, 0, true, &mut info) }.expect("item at 0");
            assert_eq!(
                info.wID, CONTEXT_MENU_CUSTOM_RENAME_COMMAND_ID,
                "rename lands directly above properties when no separator divides them"
            );
        }

        #[test]
        fn host_rename_item_falls_back_to_append_when_verb_probe_fails() {
            let menu = MenuGuard(unsafe { CreatePopupMenu() }.expect("popup menu"));
            let wide: Vec<u16> = "Open".encode_utf16().chain(std::iter::once(0)).collect();
            unsafe {
                AppendMenuW(menu.0, Default::default(), 1, PCWSTR(wide.as_ptr()))
                    .expect("seed item");
            }

            insert_host_rename_item_with_verb_probe(menu.0, Some("Rename"), |_| None)
                .expect("fallback append");
            let count = unsafe { GetMenuItemCount(Some(menu.0)) };
            assert_eq!(count, 3, "separator + rename appended at the end");

            let mut info = MENUITEMINFOW {
                cbSize: size_of::<MENUITEMINFOW>() as u32,
                fMask: MIIM_ID,
                ..Default::default()
            };
            // SAFETY: Read-only query over a valid index of this menu.
            unsafe { GetMenuItemInfoW(menu.0, 2, true, &mut info) }.expect("item at 2");
            assert_eq!(info.wID, CONTEXT_MENU_CUSTOM_RENAME_COMMAND_ID);
        }

        #[test]
        fn host_rename_item_appends_after_shell_items_with_separator_guard() {
            let menu = MenuGuard(unsafe { CreatePopupMenu() }.expect("popup menu"));
            // Two plain Shell-style items: separator logic must see the last
            // one is not a separator and add its own.
            unsafe {
                AppendMenuW(menu.0, MF_SEPARATOR, 0, PCWSTR::null()).expect("seed separator");
                let item: Vec<u16> = "Open".encode_utf16().chain(std::iter::once(0)).collect();
                AppendMenuW(menu.0, Default::default(), 1, PCWSTR(item.as_ptr()))
                    .expect("seed item");
            }

            append_host_rename_item(menu.0, Some("Rename")).expect("rename item appended");
            let count = unsafe { GetMenuItemCount(Some(menu.0)) };
            assert_eq!(count, 4, "separator + rename appended after two items");

            // Trailing separator already present: no second separator added.
            let menu2 = MenuGuard(unsafe { CreatePopupMenu() }.expect("popup menu"));
            unsafe {
                AppendMenuW(menu2.0, MF_SEPARATOR, 0, PCWSTR::null())
                    .expect("seed trailing separator");
            }
            append_host_rename_item(menu2.0, Some("Rename")).expect("rename item appended");
            let count2 = unsafe { GetMenuItemCount(Some(menu2.0)) };
            assert_eq!(count2, 2, "existing trailing separator is reused");

            // No label: the menu must be untouched.
            let menu3 = MenuGuard(unsafe { CreatePopupMenu() }.expect("popup menu"));
            append_host_rename_item(menu3.0, None).expect("no label is a no-op");
            append_host_rename_item(menu3.0, Some("   ")).expect("blank label is a no-op");
            let count3 = unsafe { GetMenuItemCount(Some(menu3.0)) };
            assert_eq!(count3, 0, "no custom item without a label");
        }

        #[test]
        fn icon_with_overlays_request_has_a_distinct_extraction_mode() {
            let request = parse_request_from(
                ["--icon-with-overlays", r"C:\Desk Box\Steam.url", "256"]
                    .into_iter()
                    .map(OsString::from),
            )
            .expect("overlay icon request");

            match request {
                ProxyRequest::Extract { path, size, mode } => {
                    assert_eq!(path, PathBuf::from(r"C:\Desk Box\Steam.url"));
                    assert_eq!(size, 256);
                    assert!(matches!(mode, ExtractionMode::IconWithOverlays));
                }
                _ => panic!("unexpected proxy request"),
            }
        }

        #[test]
        fn context_menu2_message_filter_rejects_non_menu_and_control_draw_messages() {
            assert!(is_context_menu2_message(WM_INITMENUPOPUP, WPARAM(0)));
            assert!(is_context_menu2_message(WM_DRAWITEM, WPARAM(0)));
            assert!(is_context_menu2_message(WM_MEASUREITEM, WPARAM(0)));
            assert!(!is_context_menu2_message(WM_DRAWITEM, WPARAM(1)));
            assert!(!is_context_menu2_message(WM_MEASUREITEM, WPARAM(1)));
            assert!(!is_context_menu2_message(WM_MENUCHAR, WPARAM(0)));
        }

        #[test]
        fn bitmap_v5_payload_has_alpha_header_and_opaque_legacy_fallback() {
            let payload = encode_bgra_as_bitmap_v5(1, 1, vec![0x11, 0x22, 0x33, 0x00])
                .expect("bitmap payload");

            assert_eq!(&payload[0..2], b"BM");
            assert_eq!(
                u32::from_le_bytes(payload[10..14].try_into().unwrap()) as usize,
                BITMAP_PIXEL_OFFSET,
            );
            assert_eq!(
                u32::from_le_bytes(payload[54..58].try_into().unwrap()),
                0x00FF_0000,
            );
            assert_eq!(payload[BITMAP_PIXEL_OFFSET + 3], 0xFF);
        }

        #[test]
        fn bitmap_v5_payload_rejects_empty_transparent_result() {
            let error = encode_bgra_as_bitmap_v5(1, 1, vec![0x00, 0x00, 0x00, 0x00])
                .expect_err("empty transparent bitmap must be rejected");

            assert!(error.contains("empty transparent bitmap"));
        }

        #[test]
        fn classify_invoke_failure_maps_win32_cancelled_and_not_insufficient_buffer() {
            assert_eq!(
                classify_invoke_failure(0x8007_04C7),
                CONTEXT_MENU_EXIT_FAILED_CANCELLED,
                "HRESULT_FROM_WIN32(ERROR_CANCELLED = 1223) must classify as cancelled"
            );
            assert_eq!(
                classify_invoke_failure(0x8000_4004),
                CONTEXT_MENU_EXIT_FAILED_CANCELLED,
                "E_ABORT must classify as cancelled"
            );
            assert_eq!(
                classify_invoke_failure(0x8007_007A),
                CONTEXT_MENU_EXIT_FAILED,
                "ERROR_INSUFFICIENT_BUFFER (122) must not be misclassified as cancelled"
            );
            assert_eq!(
                classify_invoke_failure(0x8007_0005),
                CONTEXT_MENU_EXIT_FAILED_ACCESS_DENIED
            );
            assert_eq!(
                classify_invoke_failure(0x8007_02E4),
                CONTEXT_MENU_EXIT_FAILED_ACCESS_DENIED
            );
        }

        #[test]
        fn unsupported_non_explorer_pin_verbs_are_matched_case_insensitively() {
            for verb in [
                "pintostartscreen",
                "PinToStartScreen",
                "Windows.pintostartscreen",
                "  startpin ",
                "startunpin",
                "unpinfromstartscreen",
                "taskbarpin",
                "TaskbarUnpin",
            ] {
                assert!(
                    is_unsupported_non_explorer_shell_verb(verb),
                    "expected verb '{verb}' to be filtered as explorer-only"
                );
            }

            for allowed in ["open", "properties", "cut", "copy", "delete", "runas", ""] {
                assert!(
                    !is_unsupported_non_explorer_shell_verb(allowed),
                    "expected verb '{allowed}' to remain visible"
                );
            }
        }

        #[test]
        fn non_explorer_pin_items_are_removed_and_redundant_separators_are_pruned() {
            let menu = MenuGuard(unsafe { CreatePopupMenu() }.expect("popup menu"));
            let push_item = |label: &str, id: u32| {
                let wide: Vec<u16> = label.encode_utf16().chain(std::iter::once(0)).collect();
                unsafe {
                    AppendMenuW(
                        menu.0,
                        Default::default(),
                        id as usize,
                        PCWSTR(wide.as_ptr()),
                    )
                }
                .expect("seed item");
            };
            let push_sep = || {
                unsafe { AppendMenuW(menu.0, MF_SEPARATOR, 0, PCWSTR::null()) }
                    .expect("seed separator");
            };

            // Leading pin item followed by separator, middle pin group between
            // two separators, normal edit/properties items, and trailing pin.
            push_item("Pin to Start", 1);
            push_sep();
            push_item("Open", 2);
            push_sep();
            push_item("Pin to taskbar", 3);
            push_item("Unpin from Start", 4);
            push_sep();
            push_item("Properties", 5);
            push_sep();
            push_item("Windows Pin", 6);

            let verb_of = |command_id: u32| -> Option<String> {
                match command_id {
                    1 => Some("pintostartscreen".to_string()),
                    2 => Some("open".to_string()),
                    3 => Some("taskbarpin".to_string()),
                    4 => Some("unpinfromstartscreen".to_string()),
                    5 => Some("properties".to_string()),
                    6 => Some("Windows.pintostartscreen".to_string()),
                    _ => None,
                }
            };

            remove_unsupported_non_explorer_items_with_verb_probe(menu.0, &verb_of);
            insert_host_rename_item_with_verb_probe(menu.0, Some("Rename"), &verb_of)
                .expect("rename inserted");

            // Expected layout: [Open (2), Rename (0x7001), SEP, Properties (5)]
            let count = unsafe { GetMenuItemCount(Some(menu.0)) };
            assert_eq!(count, 4, "all pin verbs and redundant separators removed");

            let read_entry = |index: u32| -> (u32, bool) {
                let mut info = MENUITEMINFOW {
                    cbSize: size_of::<MENUITEMINFOW>() as u32,
                    fMask: MIIM_ID | MIIM_FTYPE,
                    ..Default::default()
                };
                unsafe { GetMenuItemInfoW(menu.0, index, true, &mut info) }.expect("menu entry");
                (info.wID, info.fType == MFT_SEPARATOR)
            };

            assert_eq!(read_entry(0), (2, false));
            assert_eq!(
                read_entry(1),
                (CONTEXT_MENU_CUSTOM_RENAME_COMMAND_ID, false)
            );
            assert_eq!(read_entry(2).1, true);
            assert_eq!(read_entry(3), (5, false));
        }

        #[test]
        fn media_session_server_request_parses_without_extra_arguments() {
            let parsed =
                parse_request_from(["--media-session-server"].into_iter().map(OsString::from))
                    .expect("media session server request");
            assert!(matches!(parsed, ProxyRequest::MediaSessionServer));

            let rejected = parse_request_from(
                ["--media-session-server", "extra"]
                    .into_iter()
                    .map(OsString::from),
            )
            .expect_err("extra arguments must be rejected");
            assert!(rejected.contains("unexpected extra arguments"));
        }

        #[test]
        fn pick_folder_and_pick_files_requests_parse_coordinates_and_optional_folder() {
            let folder_req = parse_request_from(
                ["--pick-folder", "320", "240"]
                    .into_iter()
                    .map(OsString::from),
            )
            .expect("pick folder request");
            assert!(matches!(
                folder_req,
                ProxyRequest::PickFolder {
                    anchor_x: 320,
                    anchor_y: 240,
                    dark: false,
                    watch_stdin: false,
                    top_most: false,
                }
            ));

            let folder_dark_watched = parse_request_from(
                [
                    "--pick-folder",
                    "320",
                    "240",
                    "--theme",
                    "dark",
                    "--watch-stdin",
                    "--topmost",
                ]
                .into_iter()
                .map(OsString::from),
            )
            .expect("pick folder dark watched");
            assert!(matches!(
                folder_dark_watched,
                ProxyRequest::PickFolder {
                    anchor_x: 320,
                    anchor_y: 240,
                    dark: true,
                    watch_stdin: true,
                    top_most: true,
                }
            ));

            let files_without_default = parse_request_from(
                ["--pick-files", "-100", "480"]
                    .into_iter()
                    .map(OsString::from),
            )
            .expect("pick files without default folder");
            assert!(matches!(
                files_without_default,
                ProxyRequest::PickFiles {
                    anchor_x: -100,
                    anchor_y: 480,
                    default_folder: None,
                    filter_spec: None,
                    allow_multi_select: true,
                    no_dereference_links: true,
                    dark: false,
                    watch_stdin: false,
                    top_most: false,
                }
            ));

            let files_with_default = parse_request_from(
                ["--pick-files", "120", "160", r"C:\Work"]
                    .into_iter()
                    .map(OsString::from),
            )
            .expect("pick files with default folder");
            match files_with_default {
                ProxyRequest::PickFiles {
                    anchor_x,
                    anchor_y,
                    default_folder,
                    filter_spec,
                    allow_multi_select,
                    no_dereference_links,
                    dark,
                    watch_stdin,
                    top_most,
                } => {
                    assert_eq!((anchor_x, anchor_y), (120, 160));
                    assert_eq!(default_folder, Some(PathBuf::from(r"C:\Work")));
                    assert_eq!(filter_spec, None);
                    assert!(allow_multi_select);
                    assert!(no_dereference_links);
                    assert!(!dark);
                    assert!(!watch_stdin);
                    assert!(!top_most);
                }
                other => panic!("unexpected request: {other:?}"),
            }

            let filtered_single = parse_request_from(
                [
                    "--pick-files",
                    "40",
                    "80",
                    "--theme",
                    "dark",
                    "--watch-stdin",
                    "--topmost",
                    "--single",
                    "--dereference-links",
                    "--default-folder",
                    "shell:::{20D04FE0-3AEA-1069-A2D8-08002B30309D}",
                    "--filter",
                    "*.png;*.jpg",
                ]
                .into_iter()
                .map(OsString::from),
            )
            .expect("filtered single file request");
            match filtered_single {
                ProxyRequest::PickFiles {
                    anchor_x,
                    anchor_y,
                    default_folder,
                    filter_spec,
                    allow_multi_select,
                    no_dereference_links,
                    dark,
                    watch_stdin,
                    top_most,
                } => {
                    assert_eq!((anchor_x, anchor_y), (40, 80));
                    assert_eq!(
                        default_folder,
                        Some(PathBuf::from(
                            "shell:::{20D04FE0-3AEA-1069-A2D8-08002B30309D}"
                        ))
                    );
                    assert_eq!(filter_spec.as_deref(), Some("*.png;*.jpg"));
                    assert!(!allow_multi_select);
                    assert!(!no_dereference_links);
                    assert!(dark);
                    assert!(watch_stdin);
                    assert!(top_most);
                }
                other => panic!("unexpected request: {other:?}"),
            }

            let save_req = parse_request_from(
                [
                    "--pick-save",
                    "50",
                    "60",
                    "--theme",
                    "dark",
                    "--watch-stdin",
                    "--topmost",
                    "--default-name",
                    "Export",
                    "--default-ext",
                    ".xlsx",
                    "--filter-choice",
                    "Excel",
                    "*.xlsx",
                ]
                .into_iter()
                .map(OsString::from),
            )
            .expect("save file request");
            match save_req {
                ProxyRequest::PickSaveFile {
                    anchor_x,
                    anchor_y,
                    default_folder,
                    default_name,
                    default_extension,
                    filter_entries,
                    dark,
                    watch_stdin,
                    top_most,
                } => {
                    assert_eq!((anchor_x, anchor_y), (50, 60));
                    assert_eq!(default_folder, None);
                    assert_eq!(default_name.as_deref(), Some("Export"));
                    assert_eq!(default_extension.as_deref(), Some("xlsx"));
                    assert_eq!(
                        filter_entries,
                        vec![("Excel".to_string(), "*.xlsx".to_string())]
                    );
                    assert!(dark);
                    assert!(watch_stdin);
                    assert!(top_most);
                }
                other => panic!("unexpected request: {other:?}"),
            }
        }

        #[test]
        fn parse_file_filter_entries_builds_combined_and_per_extension_specs() {
            assert!(parse_file_filter_entries(None).is_empty());
            assert!(parse_file_filter_entries(Some("*.*")).is_empty());
            assert_eq!(
                parse_file_filter_entries(Some(".zip")),
                vec![("*.zip".to_string(), "*.zip".to_string())]
            );
            assert_eq!(
                parse_file_filter_entries(Some("*.png; .jpg ; *.PNG")),
                vec![
                    ("*.png; *.jpg".to_string(), "*.png;*.jpg".to_string()),
                    ("*.png".to_string(), "*.png".to_string()),
                    ("*.jpg".to_string(), "*.jpg".to_string()),
                ]
            );
        }

        #[test]
        fn context_menu_server_retirement_defers_for_custom_rename_command() {
            assert!(!should_retire_context_menu_server(
                CONTEXT_MENU_EXIT_CUSTOM_COMMAND,
                CONTEXT_MENU_SERVER_MAX_MENUS,
                0
            ));
            assert!(should_retire_context_menu_server(
                CONTEXT_MENU_EXIT_INVOKED,
                CONTEXT_MENU_SERVER_MAX_MENUS,
                0
            ));
            assert!(should_retire_context_menu_server(
                CONTEXT_MENU_EXIT_CANCELLED,
                CONTEXT_MENU_SERVER_MAX_MENUS,
                0
            ));
            assert!(should_retire_context_menu_server(
                CONTEXT_MENU_EXIT_FAILED,
                1,
                CONTEXT_MENU_SERVER_MAX_CONSECUTIVE_FAILURES
            ));
        }

        #[test]
        fn encode_ansi_directory_path_preserves_ascii_and_rejects_unmappable_emoji_under_non_utf8_acp()
         {
            let ascii_wide = encode_wide_path(Path::new(r"C:\Users\Public\DeskBox"));
            let ascii_ansi = encode_ansi_directory_path(&ascii_wide);
            assert_eq!(ascii_ansi, b"C:\\Users\\Public\\DeskBox\0".to_vec());

            let emoji_wide = encode_wide_path(Path::new(
                r"C:\Users\Public\🚀NonExistentEmojiDir_DeskBoxTest",
            ));
            let emoji_ansi = encode_ansi_directory_path(&emoji_wide);
            unsafe extern "system" {
                fn GetACP() -> u32;
            }
            let acp = unsafe { GetACP() };
            if acp == 65001 {
                assert!(!emoji_ansi.is_empty());
                assert_eq!(*emoji_ansi.last().unwrap(), 0);
            } else {
                // Non-UTF8 ACP (e.g. GBK 936 or Windows-1252) cannot represent 🚀 losslessly
                // and the path does not exist on disk (no 8.3 short name), so it must fall back
                // to empty (PCSTR::null()) rather than passing '?' or raw UTF-8 Mojibake.
                assert!(emoji_ansi.is_empty());
            }
        }
    }

    fn encode_ansi_directory_path(wide_nul_terminated: &[u16]) -> Vec<u8> {
        if wide_nul_terminated.len() <= 1 {
            return Vec::new();
        }

        const CP_ACP: u32 = 0;
        const CP_UTF8: u32 = 65001;
        const WC_NO_BEST_FIT_CHARS: u32 = 0x0000_0400;

        #[link(name = "kernel32")]
        unsafe extern "system" {
            fn GetACP() -> u32;
            fn WideCharToMultiByte(
                code_page: u32,
                dw_flags: u32,
                lp_wide_char_str: *const u16,
                cch_wide_char: i32,
                lp_multi_byte_str: *mut u8,
                cb_multi_byte: i32,
                lp_default_char: *const u8,
                lp_used_default_char: *mut i32,
            ) -> i32;
            fn GetShortPathNameW(
                lpsz_long_path: *const u16,
                lpsz_short_path: *mut u16,
                cch_buffer: u32,
            ) -> u32;
        }

        fn try_encode_lossless_acp(wide: &[u16], acp: u32) -> Option<Vec<u8>> {
            if acp == CP_UTF8 {
                let needed = unsafe {
                    WideCharToMultiByte(
                        CP_UTF8,
                        0,
                        wide.as_ptr(),
                        -1,
                        std::ptr::null_mut(),
                        0,
                        std::ptr::null(),
                        std::ptr::null_mut(),
                    )
                };
                if needed <= 1 {
                    return None;
                }
                let mut buf = vec![0u8; needed as usize];
                let written = unsafe {
                    WideCharToMultiByte(
                        CP_UTF8,
                        0,
                        wide.as_ptr(),
                        -1,
                        buf.as_mut_ptr(),
                        needed,
                        std::ptr::null(),
                        std::ptr::null_mut(),
                    )
                };
                return (written == needed).then_some(buf);
            }

            let mut used_default: i32 = 0;
            let needed = unsafe {
                WideCharToMultiByte(
                    CP_ACP,
                    WC_NO_BEST_FIT_CHARS,
                    wide.as_ptr(),
                    -1,
                    std::ptr::null_mut(),
                    0,
                    std::ptr::null(),
                    &mut used_default,
                )
            };
            if needed <= 1 || used_default != 0 {
                return None;
            }

            let mut buf = vec![0u8; needed as usize];
            used_default = 0;
            let written = unsafe {
                WideCharToMultiByte(
                    CP_ACP,
                    WC_NO_BEST_FIT_CHARS,
                    wide.as_ptr(),
                    -1,
                    buf.as_mut_ptr(),
                    needed,
                    std::ptr::null(),
                    &mut used_default,
                )
            };
            (written == needed && used_default == 0).then_some(buf)
        }

        let acp = unsafe { GetACP() };
        if let Some(encoded) = try_encode_lossless_acp(wide_nul_terminated, acp) {
            return encoded;
        }

        // Fall back to 8.3 short path when the folder contains Unicode characters
        // outside the active legacy code page (e.g. Japanese/Emoji on CP936).
        let short_needed =
            unsafe { GetShortPathNameW(wide_nul_terminated.as_ptr(), std::ptr::null_mut(), 0) };
        if short_needed > 1 {
            let mut short_buf = vec![0u16; short_needed as usize];
            let short_written = unsafe {
                GetShortPathNameW(
                    wide_nul_terminated.as_ptr(),
                    short_buf.as_mut_ptr(),
                    short_needed,
                )
            };
            if short_written > 0 && (short_written as usize) < short_buf.len() {
                short_buf.truncate((short_written as usize) + 1);
                short_buf[short_written as usize] = 0;
                if let Some(encoded_short) = try_encode_lossless_acp(&short_buf, acp) {
                    return encoded_short;
                }
            }
        }

        Vec::new()
    }
}

#[cfg(windows)]
fn main() {
    match windows_proxy::run() {
        Ok(exit_code) => std::process::exit(exit_code),
        Err(error) => {
            eprintln!("{error}");
            std::process::exit(4);
        }
    }
}
