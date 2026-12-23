use std::{
    ffi::{OsStr, OsString, c_void},
    fs,
    mem::{size_of, zeroed},
    os::windows::ffi::{OsStrExt, OsStringExt},
    path::{Path, PathBuf},
    ptr::null_mut,
    sync::{
        Mutex,
        atomic::{AtomicIsize, AtomicUsize, Ordering},
    },
    time::{Duration, Instant},
};

use windows::Win32::{
    Foundation::{
        CLASS_E_CLASSNOTAVAILABLE, CLASS_E_NOAGGREGATION, CloseHandle, ERROR_IO_PENDING,
        ERROR_PIPE_BUSY, E_FAIL, E_INVALIDARG, E_NOTIMPL, E_OUTOFMEMORY, E_POINTER, GENERIC_READ,
        GENERIC_WRITE, GetLastError, HANDLE, HINSTANCE, HMODULE, HWND, INVALID_HANDLE_VALUE,
        STILL_ACTIVE, S_FALSE, S_OK, WAIT_OBJECT_0,
    },
    Globalization::GetUserDefaultUILanguage,
    Storage::FileSystem::{
        CreateFileW, FILE_FLAG_OVERLAPPED, FILE_FLAGS_AND_ATTRIBUTES, OPEN_EXISTING, ReadFile,
        SECURITY_IDENTIFICATION, SECURITY_SQOS_PRESENT, WriteFile,
    },
    System::{
        Com::{
            CoCreateGuid, CoTaskMemAlloc, CoTaskMemFree, IBindCtx, IClassFactory,
            IClassFactory_Impl, IServiceProvider,
        },
        IO::{CancelIoEx, GetOverlappedResult, OVERLAPPED},
        LibraryLoader::{DisableThreadLibraryCalls, GetModuleFileNameW},
        Memory::{FILE_MAP_READ, MapViewOfFile, OpenFileMappingW, UnmapViewOfFile},
        Ole::{IObjectWithSite, IObjectWithSite_Impl},
        Pipes::WaitNamedPipeW,
        RemoteDesktop::ProcessIdToSessionId,
        SystemServices::{DLL_PROCESS_ATTACH, SFGAO_FLAGS},
        Threading::{
            CREATE_UNICODE_ENVIRONMENT, CreateEventW, CreateProcessW,
            DeleteProcThreadAttributeList, EVENT_MODIFY_STATE, EXTENDED_STARTUPINFO_PRESENT,
            GetCurrentProcessId, GetExitCodeProcess, InitializeProcThreadAttributeList,
            LPPROC_THREAD_ATTRIBUTE_LIST, OpenEventW, OpenProcess, PROCESS_INFORMATION,
            PROCESS_QUERY_LIMITED_INFORMATION, ResetEvent, STARTUPINFOEXW, STARTUPINFOW,
            SYNCHRONIZATION_SYNCHRONIZE, SetEvent, UpdateProcThreadAttribute, WaitForSingleObject,
        },
    },
    UI::{
        Shell::{
            ECF_DEFAULT, ECF_HASSUBCOMMANDS, ECF_ISSEPARATOR, ECS_ENABLED, ECS_HIDDEN,
            FOLDERID_Desktop, FOLDERID_LocalAppData, FOLDERID_Profile, FOLDERID_PublicDesktop,
            IEnumExplorerCommand, IEnumExplorerCommand_Impl, IExplorerCommand,
            IExplorerCommand_Impl, IFolderView, IPersistFolder2, IShellBrowser, IShellItem,
            IShellItemArray, KF_FLAG_DEFAULT, KNOWN_FOLDER_FLAG, SHCreateItemFromIDList,
            SHGetKnownFolderPath, SID_STopLevelBrowser, SIGDN_FILESYSPATH, ShellExecuteW,
        },
        WindowsAndMessaging::SW_SHOWNORMAL,
    },
};
use windows_core::{BOOL, GUID, HRESULT, IUnknown, Interface, PCWSTR, PWSTR, Ref, Result, implement};

use crate::model::{
    ATTR_FILESYSTEM, ATTR_FOLDER, ATTR_STREAM, BackgroundLocation, BackgroundSubCommandSpec,
    DistributionChannel, ItemSubCommandSpec, MAX_MAP_FOLDER_SELECTION, PRODUCTION_INSTANCE_SCOPE,
    ShellMenuState, build_background_subcommand_specs, build_item_subcommand_specs,
    is_pure_filesystem_folder_attrs, parse_primary_owner_payload, paths_equal_ci,
    serialize_shell_ipc_command,
};

// Direct Sparse MSIX (`TianyuZhu.DeskBox.Shell`) CLSIDs
pub const CLSID_DIRECT_ITEM_MENU: GUID = GUID::from_u128(0x8a7e4c10_5b92_4d3e_9a11_2f6c8b40e101);
pub const CLSID_DIRECT_BG_MENU: GUID = GUID::from_u128(0x8a7e4c11_5b92_4d3e_9a11_2f6c8b40e102);

// Microsoft Store MSIX (`D1FC332A.DeskBoxWidgets`) CLSIDs
pub const CLSID_STORE_ITEM_MENU: GUID = GUID::from_u128(0x8a7e4c20_5b92_4d3e_9a11_2f6c8b40e201);
pub const CLSID_STORE_BG_MENU: GUID = GUID::from_u128(0x8a7e4c21_5b92_4d3e_9a11_2f6c8b40e202);

static MODULE_HANDLE: AtomicIsize = AtomicIsize::new(0);
static GLOBAL_OBJECT_COUNT: AtomicUsize = AtomicUsize::new(0);
static GLOBAL_LOCK_COUNT: AtomicUsize = AtomicUsize::new(0);

struct ObjectCountGuard;

impl ObjectCountGuard {
    fn new() -> Self {
        GLOBAL_OBJECT_COUNT.fetch_add(1, Ordering::Relaxed);
        Self
    }
}

impl Drop for ObjectCountGuard {
    fn drop(&mut self) {
        GLOBAL_OBJECT_COUNT.fetch_sub(1, Ordering::Release);
    }
}

#[derive(Clone, Copy)]
enum RootMenuKind {
    Item(DistributionChannel),
    Background(DistributionChannel),
}

#[unsafe(no_mangle)]
pub unsafe extern "system" fn DllMain(
    hinst_dll: HINSTANCE,
    fdw_reason: u32,
    _lpv_reserved: *mut c_void,
) -> BOOL {
    if fdw_reason == DLL_PROCESS_ATTACH {
        MODULE_HANDLE.store(hinst_dll.0 as isize, Ordering::Release);
        unsafe {
            let _ = DisableThreadLibraryCalls(HMODULE(hinst_dll.0));
        }
    }
    BOOL(1)
}

#[unsafe(no_mangle)]
pub unsafe extern "system" fn DllGetClassObject(
    rclsid: *const GUID,
    riid: *const GUID,
    ppv: *mut *mut c_void,
) -> HRESULT {
    if ppv.is_null() {
        return E_POINTER;
    }
    unsafe {
        *ppv = null_mut();
    }
    if rclsid.is_null() || riid.is_null() {
        return E_INVALIDARG;
    }

    let clsid = unsafe { *rclsid };
    let kind = match clsid {
        CLSID_DIRECT_ITEM_MENU => RootMenuKind::Item(DistributionChannel::Direct),
        CLSID_DIRECT_BG_MENU => RootMenuKind::Background(DistributionChannel::Direct),
        CLSID_STORE_ITEM_MENU => RootMenuKind::Item(DistributionChannel::Store),
        CLSID_STORE_BG_MENU => RootMenuKind::Background(DistributionChannel::Store),
        _ => return CLASS_E_CLASSNOTAVAILABLE,
    };

    let factory: IClassFactory = DeskBoxClassFactory::new(kind).into();
    unsafe { factory.query(riid, ppv) }
}

#[unsafe(no_mangle)]
pub unsafe extern "system" fn DllCanUnloadNow() -> HRESULT {
    if GLOBAL_OBJECT_COUNT.load(Ordering::Acquire) == 0
        && GLOBAL_LOCK_COUNT.load(Ordering::Acquire) == 0
    {
        S_OK
    } else {
        S_FALSE
    }
}

#[implement(IClassFactory)]
struct DeskBoxClassFactory {
    _guard: ObjectCountGuard,
    kind: RootMenuKind,
}

impl DeskBoxClassFactory {
    fn new(kind: RootMenuKind) -> Self {
        Self {
            _guard: ObjectCountGuard::new(),
            kind,
        }
    }
}

impl IClassFactory_Impl for DeskBoxClassFactory_Impl {
    fn CreateInstance(
        &self,
        punkouter: Ref<IUnknown>,
        riid: *const GUID,
        ppvobject: *mut *mut c_void,
    ) -> Result<()> {
        if ppvobject.is_null() {
            return Err(E_POINTER.into());
        }
        unsafe {
            *ppvobject = null_mut();
        }
        if !punkouter.is_null() {
            return Err(CLASS_E_NOAGGREGATION.into());
        }
        if riid.is_null() {
            return Err(E_INVALIDARG.into());
        }

        let unknown: IUnknown = match self.kind {
            RootMenuKind::Item(channel) => RootItemCommand::new(channel).into(),
            RootMenuKind::Background(channel) => RootBackgroundCommand::new(channel).into(),
        };
        unsafe { unknown.query(riid, ppvobject).ok() }
    }

    fn LockServer(&self, flock: BOOL) -> Result<()> {
        if flock.as_bool() {
            GLOBAL_LOCK_COUNT.fetch_add(1, Ordering::Relaxed);
        } else {
            let _ = GLOBAL_LOCK_COUNT.fetch_update(Ordering::Release, Ordering::Relaxed, |v| {
                Some(v.saturating_sub(1))
            });
        }
        Ok(())
    }
}

#[implement(IExplorerCommand, IObjectWithSite)]
struct RootItemCommand {
    _guard: ObjectCountGuard,
    channel: DistributionChannel,
    site: Mutex<Option<IUnknown>>,
}

impl RootItemCommand {
    fn new(channel: DistributionChannel) -> Self {
        Self {
            _guard: ObjectCountGuard::new(),
            channel,
            site: Mutex::new(None),
        }
    }
}

impl IObjectWithSite_Impl for RootItemCommand_Impl {
    fn SetSite(&self, punksite: Ref<IUnknown>) -> Result<()> {
        if let Ok(mut guard) = self.site.lock() {
            *guard = punksite.cloned();
        }
        Ok(())
    }

    fn GetSite(&self, riid: *const GUID, ppvsite: *mut *mut c_void) -> Result<()> {
        query_stored_site(&self.site, riid, ppvsite)
    }
}

impl IExplorerCommand_Impl for RootItemCommand_Impl {
    fn GetTitle(&self, _psiitemarray: Ref<IShellItemArray>) -> Result<PWSTR> {
        let state = load_channel_menu_state(self.channel);
        alloc_pwstr(&state.strings.root_send_to_deskbox)
    }

    fn GetIcon(&self, _psiitemarray: Ref<IShellItemArray>) -> Result<PWSTR> {
        let state = load_channel_menu_state(self.channel);
        let icon_spec = resolve_icon_resource_spec(&state);
        alloc_pwstr(&icon_spec)
    }

    fn GetToolTip(&self, _psiitemarray: Ref<IShellItemArray>) -> Result<PWSTR> {
        Err(E_NOTIMPL.into())
    }

    fn GetCanonicalName(&self) -> Result<GUID> {
        Ok(match self.channel {
            DistributionChannel::Direct => CLSID_DIRECT_ITEM_MENU,
            DistributionChannel::Store => CLSID_STORE_ITEM_MENU,
        })
    }

    fn GetState(&self, psiitemarray: Ref<IShellItemArray>, _foktobeslow: BOOL) -> Result<u32> {
        let state = load_channel_menu_state(self.channel);
        if !state.enabled || is_opposite_channel_primary_running(self.channel, &state.instance_scope)
        {
            return Ok(ECS_HIDDEN.0 as u32);
        }

        // Every item-root subcommand moves or maps files (build_item_subcommand_specs),
        // so a suppressed host hides the whole root here instead of showing a verb that
        // expands to nothing. Deciding in GetState keeps it independent of whether the
        // host calls GetState and EnumSubCommands in that order or only one of them.
        if state.suppress_file_operations {
            return Ok(ECS_HIDDEN.0 as u32);
        }

        let Some(items) = psiitemarray.as_ref() else {
            return Ok(ECS_HIDDEN.0 as u32);
        };
        if !has_at_least_one_filesystem_item(items) {
            return Ok(ECS_HIDDEN.0 as u32);
        }

        Ok(ECS_ENABLED.0 as u32)
    }

    fn Invoke(&self, _psiitemarray: Ref<IShellItemArray>, _pbc: Ref<IBindCtx>) -> Result<()> {
        Ok(())
    }

    fn GetFlags(&self) -> Result<u32> {
        Ok(ECF_HASSUBCOMMANDS.0 as u32)
    }

    fn EnumSubCommands(&self) -> Result<IEnumExplorerCommand> {
        let state = load_channel_menu_state(self.channel);
        let specs = build_item_subcommand_specs(&state);
        let commands: Vec<IExplorerCommand> = specs
            .into_iter()
            .map(|spec| ItemSubCommand::new(self.channel, spec).into())
            .collect();
        Ok(ExplorerCommandEnumerator::new(commands).into())
    }
}

#[implement(IExplorerCommand, IObjectWithSite)]
struct ItemSubCommand {
    _guard: ObjectCountGuard,
    channel: DistributionChannel,
    spec: ItemSubCommandSpec,
    site: Mutex<Option<IUnknown>>,
}

impl ItemSubCommand {
    fn new(channel: DistributionChannel, spec: ItemSubCommandSpec) -> Self {
        Self {
            _guard: ObjectCountGuard::new(),
            channel,
            spec,
            site: Mutex::new(None),
        }
    }
}

impl IObjectWithSite_Impl for ItemSubCommand_Impl {
    fn SetSite(&self, punksite: Ref<IUnknown>) -> Result<()> {
        if let Ok(mut guard) = self.site.lock() {
            *guard = punksite.cloned();
        }
        Ok(())
    }

    fn GetSite(&self, riid: *const GUID, ppvsite: *mut *mut c_void) -> Result<()> {
        query_stored_site(&self.site, riid, ppvsite)
    }
}

impl IExplorerCommand_Impl for ItemSubCommand_Impl {
    fn GetTitle(&self, _psiitemarray: Ref<IShellItemArray>) -> Result<PWSTR> {
        match &self.spec {
            ItemSubCommandSpec::SendToWidget { title, .. }
            | ItemSubCommandSpec::MoreWidgets { title }
            | ItemSubCommandSpec::CreateWidgetAndImport { title }
            | ItemSubCommandSpec::MapFoldersAsWidgets { title } => alloc_pwstr(title),
            ItemSubCommandSpec::Separator => Ok(PWSTR::null()),
        }
    }

    fn GetIcon(&self, _psiitemarray: Ref<IShellItemArray>) -> Result<PWSTR> {
        Err(E_NOTIMPL.into())
    }

    fn GetToolTip(&self, _psiitemarray: Ref<IShellItemArray>) -> Result<PWSTR> {
        Err(E_NOTIMPL.into())
    }

    fn GetCanonicalName(&self) -> Result<GUID> {
        Err(E_NOTIMPL.into())
    }

    fn GetState(&self, psiitemarray: Ref<IShellItemArray>, _foktobeslow: BOOL) -> Result<u32> {
        match &self.spec {
            ItemSubCommandSpec::Separator => Ok(ECS_ENABLED.0 as u32),
            ItemSubCommandSpec::MapFoldersAsWidgets { .. } => {
                let Some(items) = psiitemarray.as_ref() else {
                    return Ok(ECS_HIDDEN.0 as u32);
                };
                if are_all_items_pure_folders(items) {
                    Ok(ECS_ENABLED.0 as u32)
                } else {
                    Ok(ECS_HIDDEN.0 as u32)
                }
            }
            _ => Ok(ECS_ENABLED.0 as u32),
        }
    }

    fn Invoke(&self, psiitemarray: Ref<IShellItemArray>, _pbc: Ref<IBindCtx>) -> Result<()> {
        let Some(items) = psiitemarray.as_ref() else {
            return Ok(());
        };
        let paths = collect_filesystem_paths(items);
        if paths.is_empty() {
            return Ok(());
        }

        let state = load_channel_menu_state(self.channel);
        match &self.spec {
            ItemSubCommandSpec::SendToWidget { widget_id, .. } => {
                dispatch_command_to_deskbox(self.channel, &state, "send_to_widget", Some(widget_id), &paths);
            }
            ItemSubCommandSpec::MoreWidgets { .. } => {
                dispatch_command_to_deskbox(self.channel, &state, "more_widgets", None, &paths);
            }
            ItemSubCommandSpec::CreateWidgetAndImport { .. } => {
                dispatch_command_to_deskbox(
                    self.channel,
                    &state,
                    "create_widget_and_import",
                    None,
                    &paths,
                );
            }
            ItemSubCommandSpec::MapFoldersAsWidgets { .. } => {
                let capped = &paths[..paths.len().min(MAX_MAP_FOLDER_SELECTION as usize)];
                dispatch_command_to_deskbox(self.channel, &state, "map_folders", None, capped);
            }
            ItemSubCommandSpec::Separator => {}
        }
        Ok(())
    }

    fn GetFlags(&self) -> Result<u32> {
        match &self.spec {
            ItemSubCommandSpec::Separator => Ok(ECF_ISSEPARATOR.0 as u32),
            _ => Ok(ECF_DEFAULT.0 as u32),
        }
    }

    fn EnumSubCommands(&self) -> Result<IEnumExplorerCommand> {
        Err(E_NOTIMPL.into())
    }
}

#[implement(IExplorerCommand, IObjectWithSite)]
struct RootBackgroundCommand {
    _guard: ObjectCountGuard,
    channel: DistributionChannel,
    site: Mutex<Option<IUnknown>>,
    cached_location: Mutex<Option<BackgroundLocation>>,
}

impl RootBackgroundCommand {
    fn new(channel: DistributionChannel) -> Self {
        Self {
            _guard: ObjectCountGuard::new(),
            channel,
            site: Mutex::new(None),
            cached_location: Mutex::new(None),
        }
    }

    fn resolve_location(&self, psi: Option<&IShellItemArray>) -> Option<BackgroundLocation> {
        let site = self.site.lock().ok().and_then(|g| g.clone());
        let folder_path = resolve_background_folder_path(psi, site.as_ref())?;
        let location = classify_background_location(&folder_path);
        if let Ok(mut guard) = self.cached_location.lock() {
            *guard = Some(location.clone());
        }
        Some(location)
    }
}

impl IObjectWithSite_Impl for RootBackgroundCommand_Impl {
    fn SetSite(&self, punksite: Ref<IUnknown>) -> Result<()> {
        if let Ok(mut guard) = self.site.lock() {
            *guard = punksite.cloned();
        }
        Ok(())
    }

    fn GetSite(&self, riid: *const GUID, ppvsite: *mut *mut c_void) -> Result<()> {
        query_stored_site(&self.site, riid, ppvsite)
    }
}

impl IExplorerCommand_Impl for RootBackgroundCommand_Impl {
    fn GetTitle(&self, _psiitemarray: Ref<IShellItemArray>) -> Result<PWSTR> {
        let state = load_channel_menu_state(self.channel);
        alloc_pwstr(&state.strings.root_background)
    }

    fn GetIcon(&self, _psiitemarray: Ref<IShellItemArray>) -> Result<PWSTR> {
        let state = load_channel_menu_state(self.channel);
        let icon_spec = resolve_icon_resource_spec(&state);
        alloc_pwstr(&icon_spec)
    }

    fn GetToolTip(&self, _psiitemarray: Ref<IShellItemArray>) -> Result<PWSTR> {
        Err(E_NOTIMPL.into())
    }

    fn GetCanonicalName(&self) -> Result<GUID> {
        Ok(match self.channel {
            DistributionChannel::Direct => CLSID_DIRECT_BG_MENU,
            DistributionChannel::Store => CLSID_STORE_BG_MENU,
        })
    }

    fn GetState(&self, psiitemarray: Ref<IShellItemArray>, _foktobeslow: BOOL) -> Result<u32> {
        let state = load_channel_menu_state(self.channel);
        if !state.enabled || is_opposite_channel_primary_running(self.channel, &state.instance_scope)
        {
            return Ok(ECS_HIDDEN.0 as u32);
        }

        if self.resolve_location(psiitemarray.as_ref()).is_none() {
            return Ok(ECS_HIDDEN.0 as u32);
        }

        Ok(ECS_ENABLED.0 as u32)
    }

    fn Invoke(&self, _psiitemarray: Ref<IShellItemArray>, _pbc: Ref<IBindCtx>) -> Result<()> {
        Ok(())
    }

    fn GetFlags(&self) -> Result<u32> {
        Ok(ECF_HASSUBCOMMANDS.0 as u32)
    }

    fn EnumSubCommands(&self) -> Result<IEnumExplorerCommand> {
        let location = self
            .cached_location
            .lock()
            .ok()
            .and_then(|g| g.clone())
            .or_else(|| self.resolve_location(None))
            .ok_or_else(|| windows_core::Error::from(E_FAIL))?;

        let state = load_channel_menu_state(self.channel);
        let specs = build_background_subcommand_specs(&state, &location);
        let commands: Vec<IExplorerCommand> = specs
            .into_iter()
            .map(|spec| BackgroundSubCommand::new(self.channel, spec).into())
            .collect();
        Ok(ExplorerCommandEnumerator::new(commands).into())
    }
}

#[implement(IExplorerCommand, IObjectWithSite)]
struct BackgroundSubCommand {
    _guard: ObjectCountGuard,
    channel: DistributionChannel,
    spec: BackgroundSubCommandSpec,
    site: Mutex<Option<IUnknown>>,
}

impl BackgroundSubCommand {
    fn new(channel: DistributionChannel, spec: BackgroundSubCommandSpec) -> Self {
        Self {
            _guard: ObjectCountGuard::new(),
            channel,
            spec,
            site: Mutex::new(None),
        }
    }
}

impl IObjectWithSite_Impl for BackgroundSubCommand_Impl {
    fn SetSite(&self, punksite: Ref<IUnknown>) -> Result<()> {
        if let Ok(mut guard) = self.site.lock() {
            *guard = punksite.cloned();
        }
        Ok(())
    }

    fn GetSite(&self, riid: *const GUID, ppvsite: *mut *mut c_void) -> Result<()> {
        query_stored_site(&self.site, riid, ppvsite)
    }
}

impl IExplorerCommand_Impl for BackgroundSubCommand_Impl {
    fn GetTitle(&self, _psiitemarray: Ref<IShellItemArray>) -> Result<PWSTR> {
        match &self.spec {
            BackgroundSubCommandSpec::OrganizeDesktopNow { title }
            | BackgroundSubCommandSpec::CreateManagedWidget { title }
            | BackgroundSubCommandSpec::ToggleAllWidgets { title }
            | BackgroundSubCommandSpec::DisplayRecovery { title }
            | BackgroundSubCommandSpec::MapCurrentFolderAsWidget { title, .. }
            | BackgroundSubCommandSpec::OpenSettings { title } => alloc_pwstr(title),
            BackgroundSubCommandSpec::Separator => Ok(PWSTR::null()),
        }
    }

    fn GetIcon(&self, _psiitemarray: Ref<IShellItemArray>) -> Result<PWSTR> {
        Err(E_NOTIMPL.into())
    }

    fn GetToolTip(&self, _psiitemarray: Ref<IShellItemArray>) -> Result<PWSTR> {
        Err(E_NOTIMPL.into())
    }

    fn GetCanonicalName(&self) -> Result<GUID> {
        Err(E_NOTIMPL.into())
    }

    fn GetState(&self, _psiitemarray: Ref<IShellItemArray>, _foktobeslow: BOOL) -> Result<u32> {
        Ok(ECS_ENABLED.0 as u32)
    }

    fn Invoke(&self, psiitemarray: Ref<IShellItemArray>, _pbc: Ref<IBindCtx>) -> Result<()> {
        let state = load_channel_menu_state(self.channel);
        match &self.spec {
            BackgroundSubCommandSpec::OrganizeDesktopNow { .. } => {
                dispatch_command_to_deskbox(self.channel, &state, "organize_desktop", None, &[]);
            }
            BackgroundSubCommandSpec::CreateManagedWidget { .. } => {
                dispatch_command_to_deskbox(
                    self.channel,
                    &state,
                    "create_managed_widget",
                    None,
                    &[],
                );
            }
            BackgroundSubCommandSpec::DisplayRecovery { .. } => {
                dispatch_command_to_deskbox(self.channel, &state, "display_recovery", None, &[]);
            }
            BackgroundSubCommandSpec::ToggleAllWidgets { .. } => {
                dispatch_command_to_deskbox(self.channel, &state, "toggle_widgets", None, &[]);
            }
            BackgroundSubCommandSpec::MapCurrentFolderAsWidget { folder_path, .. } => {
                let effective_folder = if !folder_path.is_empty() {
                    Some(folder_path.clone())
                } else {
                    let site = self.site.lock().ok().and_then(|g| g.clone());
                    resolve_background_folder_path(psiitemarray.as_ref(), site.as_ref())
                };
                if let Some(folder) = effective_folder {
                    dispatch_command_to_deskbox(
                        self.channel,
                        &state,
                        "map_folders",
                        None,
                        &[folder],
                    );
                }
            }
            BackgroundSubCommandSpec::OpenSettings { .. } => {
                dispatch_command_to_deskbox(self.channel, &state, "open_settings", None, &[]);
            }
            BackgroundSubCommandSpec::Separator => {}
        }
        Ok(())
    }

    fn GetFlags(&self) -> Result<u32> {
        match &self.spec {
            BackgroundSubCommandSpec::Separator => Ok(ECF_ISSEPARATOR.0 as u32),
            _ => Ok(ECF_DEFAULT.0 as u32),
        }
    }

    fn EnumSubCommands(&self) -> Result<IEnumExplorerCommand> {
        Err(E_NOTIMPL.into())
    }
}

#[implement(IEnumExplorerCommand)]
struct ExplorerCommandEnumerator {
    _guard: ObjectCountGuard,
    commands: Vec<IExplorerCommand>,
    index: AtomicUsize,
}

impl ExplorerCommandEnumerator {
    fn new(commands: Vec<IExplorerCommand>) -> Self {
        Self {
            _guard: ObjectCountGuard::new(),
            commands,
            index: AtomicUsize::new(0),
        }
    }
}

impl IEnumExplorerCommand_Impl for ExplorerCommandEnumerator_Impl {
    fn Next(
        &self,
        celt: u32,
        puicommand: *mut Option<IExplorerCommand>,
        pceltfetched: *mut u32,
    ) -> HRESULT {
        if puicommand.is_null() {
            return E_POINTER;
        }
        if celt > 1 && pceltfetched.is_null() {
            return E_INVALIDARG;
        }

        let mut fetched = 0u32;
        while fetched < celt {
            let current = self.index.load(Ordering::Acquire);
            if current >= self.commands.len() {
                break;
            }
            if self
                .index
                .compare_exchange(current, current + 1, Ordering::AcqRel, Ordering::Acquire)
                .is_err()
            {
                continue;
            }
            unsafe {
                puicommand
                    .add(fetched as usize)
                    .write(Some(self.commands[current].clone()));
            }
            fetched += 1;
        }

        if !puicommand.is_null() && fetched < celt {
            for tail in fetched..celt {
                unsafe {
                    puicommand.add(tail as usize).write(None);
                }
            }
        }

        if !pceltfetched.is_null() {
            unsafe {
                *pceltfetched = fetched;
            }
        }

        if fetched == celt { S_OK } else { S_FALSE }
    }

    fn Skip(&self, celt: u32) -> Result<()> {
        let len = self.commands.len();
        let prev = self
            .index
            .fetch_update(Ordering::AcqRel, Ordering::Acquire, |cur| {
                Some(cur.saturating_add(celt as usize).min(len))
            })
            .unwrap_or(len);
        if prev.saturating_add(celt as usize) <= len {
            Ok(())
        } else {
            Err(S_FALSE.into())
        }
    }

    fn Reset(&self) -> Result<()> {
        self.index.store(0, Ordering::Release);
        Ok(())
    }

    fn Clone(&self) -> Result<IEnumExplorerCommand> {
        let cloned = ExplorerCommandEnumerator::new(self.commands.clone());
        cloned
            .index
            .store(self.index.load(Ordering::Acquire), Ordering::Release);
        Ok(cloned.into())
    }
}

fn query_stored_site(
    site_lock: &Mutex<Option<IUnknown>>,
    riid: *const GUID,
    ppvsite: *mut *mut c_void,
) -> Result<()> {
    if ppvsite.is_null() {
        return Err(E_POINTER.into());
    }
    unsafe {
        *ppvsite = null_mut();
    }
    if riid.is_null() {
        return Err(E_INVALIDARG.into());
    }

    let site = site_lock
        .lock()
        .ok()
        .and_then(|g| g.clone())
        .ok_or_else(|| windows_core::Error::from(E_FAIL))?;
    unsafe { site.query(riid, ppvsite).ok() }
}

fn alloc_pwstr(text: &str) -> Result<PWSTR> {
    let mut wide: Vec<u16> = text.encode_utf16().collect();
    wide.push(0);
    let byte_len = wide.len() * size_of::<u16>();
    let raw = unsafe { CoTaskMemAlloc(byte_len) } as *mut u16;
    if raw.is_null() {
        return Err(E_OUTOFMEMORY.into());
    }
    unsafe {
        std::ptr::copy_nonoverlapping(wide.as_ptr(), raw, wide.len());
    }
    Ok(PWSTR(raw))
}

fn to_wide_null(text: &str) -> Vec<u16> {
    OsStr::new(text).encode_wide().chain(std::iter::once(0)).collect()
}

const KF_FLAG_NO_PACKAGE_REDIRECTION_RAW: KNOWN_FOLDER_FLAG = KNOWN_FOLDER_FLAG(0x0001_0000);
const MAX_MENU_STATE_FILE_BYTES: u64 = 512 * 1024;
const SHARED_MEM_VIEW_BYTES: usize = 4096;
const PIPE_TOTAL_TIMEOUT_MS: u64 = 1000;
const PROC_THREAD_ATTRIBUTE_DESKTOP_APP_POLICY_ID: usize = 0x0002_0012;
const PROCESS_CREATION_DESKTOP_APP_BREAKAWAY_ENABLE_PROCESS_TREE_FLAG: u32 = 0x01;

fn get_known_folder_path_with_flags(folder_id: &GUID, flags: KNOWN_FOLDER_FLAG) -> Option<PathBuf> {
    let raw = unsafe { SHGetKnownFolderPath(folder_id, flags, None) }.ok()?;
    if raw.is_null() {
        return None;
    }
    let result = unsafe {
        let mut len = 0usize;
        while *raw.0.add(len) != 0 {
            len += 1;
        }
        let slice = std::slice::from_raw_parts(raw.0, len);
        PathBuf::from(OsString::from_wide(slice))
    };
    unsafe {
        CoTaskMemFree(Some(raw.0 as *const c_void));
    }
    Some(result)
}

fn get_known_folder_path(folder_id: &GUID) -> Option<PathBuf> {
    get_known_folder_path_with_flags(folder_id, KF_FLAG_DEFAULT)
}

fn get_local_app_data_path(channel: DistributionChannel) -> Option<PathBuf> {
    if channel == DistributionChannel::Direct {
        get_known_folder_path_with_flags(&FOLDERID_LocalAppData, KF_FLAG_NO_PACKAGE_REDIRECTION_RAW)
            .or_else(|| get_known_folder_path(&FOLDERID_LocalAppData))
    } else {
        get_known_folder_path(&FOLDERID_LocalAppData)
    }
}

fn current_dll_directory() -> Option<PathBuf> {
    let raw_handle = MODULE_HANDLE.load(Ordering::Acquire);
    if raw_handle == 0 {
        return None;
    }
    let mut buf = vec![0u16; 2048];
    let len = unsafe { GetModuleFileNameW(Some(HMODULE(raw_handle as *mut c_void)), &mut buf) } as usize;
    if len == 0 || len >= buf.len() {
        return None;
    }
    let full_path = PathBuf::from(OsString::from_wide(&buf[..len]));
    full_path.parent().map(Path::to_path_buf)
}

fn load_channel_menu_state(channel: DistributionChannel) -> ShellMenuState {
    let lang_id = unsafe { GetUserDefaultUILanguage() };
    let mut candidates = Vec::with_capacity(2);

    if channel == DistributionChannel::Store {
        // Store durable root (%USERPROFILE%\.deskbox) cannot suffer from MSIX LocalAppData VFS
        // fall-through to a co-installed Direct edition's state file.
        if let Some(profile) = get_known_folder_path(&FOLDERID_Profile) {
            candidates.push(profile.join(".deskbox").join("shell-menu-state.json"));
        }
        if let Some(local_app_data) = get_local_app_data_path(DistributionChannel::Store) {
            candidates.push(local_app_data.join("DeskBox").join("shell-menu-state.json"));
        }
    } else if let Some(local_app_data) = get_local_app_data_path(DistributionChannel::Direct) {
        candidates.push(local_app_data.join("DeskBox").join("shell-menu-state.json"));
    }

    load_menu_state_from_candidates(channel, lang_id, &candidates)
}

fn load_menu_state_from_candidates(
    channel: DistributionChannel,
    lang_id: u16,
    candidates: &[PathBuf],
) -> ShellMenuState {
    for candidate in candidates {
        let Ok(metadata) = fs::metadata(candidate) else {
            continue;
        };
        if !metadata.is_file() || metadata.len() > MAX_MENU_STATE_FILE_BYTES {
            continue;
        }
        let Ok(raw) = fs::read_to_string(candidate) else {
            continue;
        };
        if raw.len() as u64 > MAX_MENU_STATE_FILE_BYTES {
            continue;
        }
        let Some(parsed) = ShellMenuState::from_json_str(&raw, lang_id) else {
            continue;
        };
        // A Store command requires positive consent from a Store snapshot.
        if channel == DistributionChannel::Store && parsed.channel != Some(channel) {
            continue;
        }
        // Guard against MSIX VFS fall-through reading the opposite channel's file.
        if let Some(file_channel) = parsed.channel
            && file_channel != channel
        {
            continue;
        }
        return parsed;
    }

    let mut fallback = ShellMenuState::default_for_lang(lang_id);
    fallback.enabled = channel == DistributionChannel::Direct;
    fallback
}

fn resolve_deskbox_exe_path(state: &ShellMenuState) -> Option<PathBuf> {
    if let Some(configured) = state.exe_path.as_deref() {
        let candidate = PathBuf::from(configured);
        if candidate.is_file() {
            return Some(candidate);
        }
    }
    if let Some(dir) = current_dll_directory() {
        let sibling = dir.join("DeskBox.exe");
        if sibling.is_file() {
            return Some(sibling);
        }
    }
    None
}

fn resolve_icon_resource_spec(state: &ShellMenuState) -> String {
    if let Some(exe) = resolve_deskbox_exe_path(state) {
        format!("{},-0", exe.display())
    } else if let Some(dir) = current_dll_directory() {
        format!("{},-0", dir.join("DeskBox.exe").display())
    } else {
        "DeskBox.exe,-0".to_string()
    }
}

fn current_session_id() -> u32 {
    let mut session_id = 0u32;
    let pid = unsafe { GetCurrentProcessId() };
    let _ = unsafe { ProcessIdToSessionId(pid, &mut session_id) };
    session_id
}

fn is_process_alive(pid: u32) -> bool {
    if pid == 0 {
        return false;
    }
    let Ok(handle) = (unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid) }) else {
        // ERROR_ACCESS_DENIED (5) means the process exists at a higher integrity level.
        return unsafe { GetLastError().0 } == 5;
    };
    let mut exit_code = 0u32;
    let ok = unsafe { GetExitCodeProcess(handle, &mut exit_code) }.is_ok();
    unsafe {
        let _ = CloseHandle(handle);
    }
    ok && exit_code == STILL_ACTIVE.0 as u32
}

fn is_opposite_channel_primary_running(
    current_channel: DistributionChannel,
    instance_scope: &str,
) -> bool {
    let scope = if instance_scope.is_empty() {
        PRODUCTION_INSTANCE_SCOPE
    } else {
        instance_scope
    };
    let session_id = current_session_id();
    let mapping_name = format!("DeskBox_PrimaryOwner_{scope}_S{session_id}");
    let wide_name = to_wide_null(&mapping_name);

    let Ok(mapping) = (unsafe { OpenFileMappingW(FILE_MAP_READ.0, false, PCWSTR(wide_name.as_ptr())) })
    else {
        return false;
    };

    let view = unsafe { MapViewOfFile(mapping, FILE_MAP_READ, 0, 0, SHARED_MEM_VIEW_BYTES) };
    if view.Value.is_null() {
        unsafe {
            let _ = CloseHandle(mapping);
        }
        return false;
    }

    let payload_opt = unsafe {
        read_volatile_shared_memory_payload(view.Value as *const u8, SHARED_MEM_VIEW_BYTES)
    };

    unsafe {
        let _ = UnmapViewOfFile(view);
        let _ = CloseHandle(mapping);
    }

    let Some(payload) = payload_opt else {
        return false;
    };
    let Some(owner) = parse_primary_owner_payload(&payload) else {
        return false;
    };
    owner.channel != current_channel && is_process_alive(owner.pid)
}

unsafe fn read_volatile_shared_memory_payload(
    base_ptr: *const u8,
    mapping_bytes: usize,
) -> Option<String> {
    if base_ptr.is_null() || mapping_bytes <= size_of::<i32>() {
        return None;
    }
    let max_payload = mapping_bytes - size_of::<i32>();
    let len = unsafe { std::ptr::read_volatile(base_ptr as *const i32) };
    if len <= 0 || (len as usize) > max_payload {
        return None;
    }
    let byte_len = len as usize;
    let payload_ptr = unsafe { base_ptr.add(size_of::<i32>()) };
    let mut local_buf = vec![0u8; byte_len];
    for (idx, slot) in local_buf.iter_mut().enumerate() {
        *slot = unsafe { std::ptr::read_volatile(payload_ptr.add(idx)) };
    }
    String::from_utf8(local_buf).ok()
}

fn has_at_least_one_filesystem_item(items: &IShellItemArray) -> bool {
    let Ok(count) = (unsafe { items.GetCount() }) else {
        return false;
    };
    if count == 0 {
        return false;
    }
    let fs_flag = SFGAO_FLAGS(ATTR_FILESYSTEM);
    for idx in 0..count {
        let Ok(item) = (unsafe { items.GetItemAt(idx) }) else {
            continue;
        };
        if let Ok(attrs) = unsafe { item.GetAttributes(fs_flag) }
            && (attrs.0 & ATTR_FILESYSTEM) != 0
        {
            return true;
        }
    }
    false
}

fn are_all_items_pure_folders(items: &IShellItemArray) -> bool {
    let Ok(count) = (unsafe { items.GetCount() }) else {
        return false;
    };
    if !(1..=MAX_MAP_FOLDER_SELECTION).contains(&count) {
        return false;
    }
    let mask = SFGAO_FLAGS(ATTR_FILESYSTEM | ATTR_FOLDER | ATTR_STREAM);
    for idx in 0..count {
        let Ok(item) = (unsafe { items.GetItemAt(idx) }) else {
            return false;
        };
        let Ok(attrs) = (unsafe { item.GetAttributes(mask) }) else {
            return false;
        };
        if !is_pure_filesystem_folder_attrs(attrs.0) {
            return false;
        }
    }
    true
}

fn shell_item_fs_path(item: &IShellItem) -> Option<String> {
    let raw = unsafe { item.GetDisplayName(SIGDN_FILESYSPATH) }.ok()?;
    if raw.is_null() {
        return None;
    }
    let text = unsafe {
        let mut len = 0usize;
        while *raw.0.add(len) != 0 {
            len += 1;
        }
        let slice = std::slice::from_raw_parts(raw.0, len);
        OsString::from_wide(slice).to_string_lossy().into_owned()
    };
    unsafe {
        CoTaskMemFree(Some(raw.0 as *const c_void));
    }
    let trimmed = text.trim();
    if trimmed.is_empty() {
        None
    } else {
        Some(trimmed.to_string())
    }
}

fn collect_filesystem_paths(items: &IShellItemArray) -> Vec<String> {
    let Ok(count) = (unsafe { items.GetCount() }) else {
        return Vec::new();
    };
    let mut paths = Vec::with_capacity(count as usize);
    for idx in 0..count {
        if let Ok(item) = unsafe { items.GetItemAt(idx) }
            && let Some(path) = shell_item_fs_path(&item)
        {
            paths.push(path);
        }
    }
    paths
}

fn resolve_background_folder_path(
    psi: Option<&IShellItemArray>,
    site: Option<&IUnknown>,
) -> Option<String> {
    if let Some(items) = psi
        && let Ok(count) = unsafe { items.GetCount() }
        && count > 0
        && let Ok(first) = unsafe { items.GetItemAt(0) }
        && let Some(path) = shell_item_fs_path(&first)
    {
        return Some(path);
    }

    let site_unk = site?;
    let provider: IServiceProvider = site_unk.cast().ok()?;

    let folder_view: IFolderView = unsafe { provider.QueryService(&IFolderView::IID) }
        .or_else(|_| {
            let browser: IShellBrowser = unsafe { provider.QueryService(&SID_STopLevelBrowser) }?;
            let shell_view = unsafe { browser.QueryActiveShellView() }?;
            shell_view.cast::<IFolderView>()
        })
        .ok()?;

    if let Ok(shell_item) = unsafe { folder_view.GetFolder::<IShellItem>() }
        && let Some(path) = shell_item_fs_path(&shell_item)
    {
        return Some(path);
    }

    if let Ok(persist_folder) = unsafe { folder_view.GetFolder::<IPersistFolder2>() }
        && let Ok(pidl) = unsafe { persist_folder.GetCurFolder() }
        && !pidl.is_null()
    {
        let item_res = unsafe { SHCreateItemFromIDList::<IShellItem>(pidl) };
        unsafe {
            CoTaskMemFree(Some(pidl as *const c_void));
        }
        if let Ok(item) = item_res
            && let Some(path) = shell_item_fs_path(&item)
        {
            return Some(path);
        }
    }

    None
}

fn classify_background_location(folder_path: &str) -> BackgroundLocation {
    if let Some(user_desktop) = get_known_folder_path(&FOLDERID_Desktop)
        && paths_equal_ci(folder_path, &user_desktop.to_string_lossy())
    {
        return BackgroundLocation::Desktop;
    }
    if let Some(public_desktop) = get_known_folder_path(&FOLDERID_PublicDesktop)
        && paths_equal_ci(folder_path, &public_desktop.to_string_lossy())
    {
        return BackgroundLocation::Desktop;
    }
    BackgroundLocation::Folder(folder_path.to_string())
}

fn dispatch_command_to_deskbox(
    channel: DistributionChannel,
    state: &ShellMenuState,
    action: &str,
    target_widget_id: Option<&str>,
    paths: &[String],
) {
    let request_id = unsafe { CoCreateGuid() }.ok().map(|guid| format!("{guid:?}"));
    let payload = serialize_shell_ipc_command(request_id.as_deref(), action, target_widget_id, paths);
    if try_send_over_named_pipe(state, &payload) {
        return;
    }

    if write_pending_import_queue_file(channel, state, &payload) {
        wake_or_launch_deskbox(channel, state);
    }
}

fn resolve_pipe_name(state: &ShellMenuState) -> String {
    if let Some(name) = state.pipe_name.as_deref() {
        return name.to_string();
    }
    let session_id = current_session_id();
    format!("DeskBox_Shell_Ipc_{}_S{}", state.instance_scope, session_id)
}

fn remaining_deadline_ms(deadline: Instant) -> Option<u32> {
    let rem = deadline.checked_duration_since(Instant::now())?;
    if rem.is_zero() {
        None
    } else {
        Some(rem.as_millis().min(u32::MAX as u128) as u32)
    }
}

unsafe fn cancel_and_drain_overlapped(pipe: HANDLE, event: HANDLE, overlapped: &OVERLAPPED) {
    let _ = unsafe { CancelIoEx(pipe, None) };
    let wait_status = unsafe { WaitForSingleObject(event, 200) };
    let mut dummy = 0u32;
    let must_block = wait_status != WAIT_OBJECT_0;
    let _ = unsafe { GetOverlappedResult(pipe, overlapped, &mut dummy, must_block) };
}

fn overlapped_pipe_write_chunk(
    pipe: HANDLE,
    event: HANDLE,
    chunk: &[u8],
    deadline: Instant,
) -> Option<u32> {
    let _ = remaining_deadline_ms(deadline)?;
    let _ = unsafe { ResetEvent(event) };

    let mut overlapped: OVERLAPPED = unsafe { zeroed() };
    overlapped.hEvent = event;
    let mut transferred = 0u32;

    let write_res = unsafe { WriteFile(pipe, Some(chunk), None, Some(&mut overlapped)) };
    if write_res.is_ok() {
        unsafe { GetOverlappedResult(pipe, &overlapped, &mut transferred, false) }.ok()?;
        return Some(transferred);
    }

    if unsafe { GetLastError() } != ERROR_IO_PENDING {
        return None;
    }

    let wait_ms = remaining_deadline_ms(deadline).unwrap_or(0);
    if unsafe { WaitForSingleObject(event, wait_ms) } == WAIT_OBJECT_0
        && unsafe { GetOverlappedResult(pipe, &overlapped, &mut transferred, false) }.is_ok()
    {
        return Some(transferred);
    }

    unsafe {
        cancel_and_drain_overlapped(pipe, event, &overlapped);
    }
    None
}

fn overlapped_pipe_read_chunk(
    pipe: HANDLE,
    event: HANDLE,
    buf: &mut [u8],
    deadline: Instant,
) -> Option<u32> {
    let _ = remaining_deadline_ms(deadline)?;
    let _ = unsafe { ResetEvent(event) };

    let mut overlapped: OVERLAPPED = unsafe { zeroed() };
    overlapped.hEvent = event;
    let mut transferred = 0u32;

    let read_res = unsafe { ReadFile(pipe, Some(buf), None, Some(&mut overlapped)) };
    if read_res.is_ok() {
        unsafe { GetOverlappedResult(pipe, &overlapped, &mut transferred, false) }.ok()?;
        return Some(transferred);
    }

    if unsafe { GetLastError() } != ERROR_IO_PENDING {
        return None;
    }

    let wait_ms = remaining_deadline_ms(deadline).unwrap_or(0);
    if unsafe { WaitForSingleObject(event, wait_ms) } == WAIT_OBJECT_0
        && unsafe { GetOverlappedResult(pipe, &overlapped, &mut transferred, false) }.is_ok()
    {
        return Some(transferred);
    }

    unsafe {
        cancel_and_drain_overlapped(pipe, event, &overlapped);
    }
    None
}

fn try_send_over_named_pipe(state: &ShellMenuState, json_payload: &str) -> bool {
    let deadline = Instant::now() + Duration::from_millis(PIPE_TOTAL_TIMEOUT_MS);
    let pipe_path = format!(r"\\.\pipe\{}", resolve_pipe_name(state));
    let wide_pipe = to_wide_null(&pipe_path);
    let flags = FILE_FLAGS_AND_ATTRIBUTES(
        FILE_FLAG_OVERLAPPED.0 | SECURITY_SQOS_PRESENT.0 | SECURITY_IDENTIFICATION.0,
    );

    let mut handle = open_pipe_client(&wide_pipe, flags);
    if handle.is_none()
        && unsafe { GetLastError() } == ERROR_PIPE_BUSY
        && let Some(rem) = remaining_deadline_ms(deadline)
    {
        let _ = unsafe { WaitNamedPipeW(PCWSTR(wide_pipe.as_ptr()), rem.min(350)) };
        if remaining_deadline_ms(deadline).is_some() {
            handle = open_pipe_client(&wide_pipe, flags);
        }
    }

    let Some(pipe) = handle else {
        return false;
    };

    let Ok(event) = (unsafe { CreateEventW(None, true, false, PCWSTR::null()) }) else {
        unsafe {
            let _ = CloseHandle(pipe);
        }
        return false;
    };

    let mut frame = Vec::with_capacity(json_payload.len() + 1);
    frame.extend_from_slice(json_payload.as_bytes());
    frame.push(b'\n');

    let mut write_ok = true;
    let mut offset = 0usize;
    while offset < frame.len() {
        match overlapped_pipe_write_chunk(pipe, event, &frame[offset..], deadline) {
            Some(written) if written > 0 => {
                offset += written as usize;
            }
            _ => {
                write_ok = false;
                break;
            }
        }
    }

    // Intentionally never call FlushFileBuffers(pipe): on Win32 Named Pipes, FlushFileBuffers
    // blocks synchronously in kernel mode if DeskBox.exe is hung even on FILE_FLAG_OVERLAPPED
    // handles. Reading the server's "ok\n" ack under our bounded overlapped deadline proves
    // user-mode receipt without risking an unkillable hang in Explorer/dllhost.exe.
    let mut ack_ok = false;
    if write_ok {
        let mut ack = [0u8; 16];
        let mut total_read = 0usize;
        while total_read < 2 && total_read < ack.len() {
            match overlapped_pipe_read_chunk(pipe, event, &mut ack[total_read..], deadline) {
                Some(read_bytes) if read_bytes > 0 => {
                    total_read += read_bytes as usize;
                }
                _ => break,
            }
        }
        ack_ok = total_read >= 2 && &ack[..2] == b"ok";
    }

    unsafe {
        let _ = CloseHandle(pipe);
        let _ = CloseHandle(event);
    }
    ack_ok
}

fn open_pipe_client(wide_pipe: &[u16], flags: FILE_FLAGS_AND_ATTRIBUTES) -> Option<HANDLE> {
    let handle = unsafe {
        CreateFileW(
            PCWSTR(wide_pipe.as_ptr()),
            GENERIC_READ.0 | GENERIC_WRITE.0,
            windows::Win32::Storage::FileSystem::FILE_SHARE_NONE,
            None,
            OPEN_EXISTING,
            flags,
            None,
        )
    }
    .ok()?;
    if handle == INVALID_HANDLE_VALUE || handle.is_invalid() {
        None
    } else {
        Some(handle)
    }
}

fn resolve_pending_imports_dir(channel: DistributionChannel, state: &ShellMenuState) -> Option<PathBuf> {
    if let Some(configured) = state.pending_imports_dir.as_deref() {
        let candidate = PathBuf::from(configured);
        if candidate.is_absolute() {
            return Some(candidate);
        }
    }
    match channel {
        DistributionChannel::Store => get_known_folder_path(&FOLDERID_Profile)
            .map(|p| p.join(".deskbox").join("pending-shell-imports"))
            .or_else(|| {
                get_local_app_data_path(DistributionChannel::Store)
                    .map(|p| p.join("DeskBox").join("pending-shell-imports"))
            }),
        DistributionChannel::Direct => get_local_app_data_path(DistributionChannel::Direct)
            .map(|p| p.join("DeskBox").join("pending-shell-imports")),
    }
}

fn write_pending_import_queue_file(
    channel: DistributionChannel,
    state: &ShellMenuState,
    json_payload: &str,
) -> bool {
    let Some(queue_dir) = resolve_pending_imports_dir(channel, state) else {
        return false;
    };
    if fs::create_dir_all(&queue_dir).is_err() {
        return false;
    }

    let guid = unsafe { CoCreateGuid() }.unwrap_or(GUID::from_u128(0x11111111_2222_4333_8444_555555555555));
    let id_hex = format!("{:032x}", guid.to_u128());
    let temp_path = queue_dir.join(format!("{id_hex}.tmp"));
    let final_path = queue_dir.join(format!("{id_hex}.json"));

    if fs::write(&temp_path, json_payload.as_bytes()).is_err() {
        let _ = fs::remove_file(&temp_path);
        return false;
    }
    if fs::rename(&temp_path, &final_path).is_err() {
        let _ = fs::remove_file(&temp_path);
        return false;
    }
    true
}

fn wake_or_launch_deskbox(channel: DistributionChannel, state: &ShellMenuState) {
    let event_name = state
        .activation_event_name
        .clone()
        .unwrap_or_else(|| format!("DeskBox_Activate_Event_{}", state.instance_scope));
    let wide_event = to_wide_null(&event_name);
    if let Ok(evt) = unsafe {
        OpenEventW(
            EVENT_MODIFY_STATE | SYNCHRONIZATION_SYNCHRONIZE,
            false,
            PCWSTR(wide_event.as_ptr()),
        )
    } {
        let signalled = unsafe { SetEvent(evt) }.is_ok();
        unsafe {
            let _ = CloseHandle(evt);
        }
        if signalled {
            return;
        }
    }

    if let Some(exe_path) = resolve_deskbox_exe_path(state)
        && try_spawn_deskbox_process(channel, &exe_path)
    {
        return;
    }

    if channel == DistributionChannel::Store {
        let uri_wide = to_wide_null("deskbox://shell-queue");
        let verb_wide = to_wide_null("open");
        let _ = unsafe {
            ShellExecuteW(
                Some(HWND(null_mut())),
                PCWSTR(verb_wide.as_ptr()),
                PCWSTR(uri_wide.as_ptr()),
                PCWSTR::null(),
                PCWSTR::null(),
                SW_SHOWNORMAL,
            )
        };
    }
}

struct ProcThreadAttrListGuard {
    list: LPPROC_THREAD_ATTRIBUTE_LIST,
}

impl Drop for ProcThreadAttrListGuard {
    fn drop(&mut self) {
        unsafe {
            DeleteProcThreadAttributeList(self.list);
        }
    }
}

fn close_process_info_handles(proc_info: &PROCESS_INFORMATION) {
    unsafe {
        if !proc_info.hThread.is_invalid() {
            let _ = CloseHandle(proc_info.hThread);
        }
        if !proc_info.hProcess.is_invalid() {
            let _ = CloseHandle(proc_info.hProcess);
        }
    }
}

fn try_spawn_deskbox_process(channel: DistributionChannel, exe_path: &Path) -> bool {
    if channel == DistributionChannel::Direct
        && try_spawn_via_desktop_explorer(exe_path, "--shell-queue")
    {
        return true;
    }

    let app_wide = to_wide_null(&exe_path.to_string_lossy());
    let work_dir_wide = exe_path
        .parent()
        .map(|p| to_wide_null(&p.to_string_lossy()));
    let work_dir_ptr = work_dir_wide
        .as_ref()
        .map_or(PCWSTR::null(), |d| PCWSTR(d.as_ptr()));

    if channel == DistributionChannel::Direct {
        let mut attr_size = 0usize;
        let _ = unsafe { InitializeProcThreadAttributeList(None, 1, None, &mut attr_size) };
        if attr_size > 0 {
            let mut attr_storage = vec![0usize; attr_size.div_ceil(size_of::<usize>())];
            let attr_list = LPPROC_THREAD_ATTRIBUTE_LIST(attr_storage.as_mut_ptr() as *mut c_void);
            if unsafe {
                InitializeProcThreadAttributeList(Some(attr_list), 1, None, &mut attr_size)
            }
            .is_ok()
            {
                let _attr_guard = ProcThreadAttrListGuard { list: attr_list };
                let breakaway_policy: u32 =
                    PROCESS_CREATION_DESKTOP_APP_BREAKAWAY_ENABLE_PROCESS_TREE_FLAG;
                if unsafe {
                    UpdateProcThreadAttribute(
                        attr_list,
                        0,
                        PROC_THREAD_ATTRIBUTE_DESKTOP_APP_POLICY_ID,
                        Some(&breakaway_policy as *const u32 as *const c_void),
                        size_of::<u32>(),
                        None,
                        None,
                    )
                }
                .is_ok()
                {
                    let mut cmd_wide =
                        to_wide_null(&format!("\"{}\" --shell-queue", exe_path.display()));
                    let mut startup_ex: STARTUPINFOEXW = unsafe { zeroed() };
                    startup_ex.StartupInfo.cb = size_of::<STARTUPINFOEXW>() as u32;
                    startup_ex.lpAttributeList = attr_list;
                    let mut proc_info: PROCESS_INFORMATION = unsafe { zeroed() };

                    let ok = unsafe {
                        CreateProcessW(
                            PCWSTR(app_wide.as_ptr()),
                            Some(PWSTR(cmd_wide.as_mut_ptr())),
                            None,
                            None,
                            false,
                            CREATE_UNICODE_ENVIRONMENT | EXTENDED_STARTUPINFO_PRESENT,
                            None,
                            work_dir_ptr,
                            &startup_ex.StartupInfo,
                            &mut proc_info,
                        )
                    }
                    .is_ok();

                    if ok {
                        close_process_info_handles(&proc_info);
                    }
                    return ok;
                }
            }
        }
    }

    let mut cmd_wide = to_wide_null(&format!("\"{}\" --shell-queue", exe_path.display()));
    let mut startup: STARTUPINFOW = unsafe { zeroed() };
    startup.cb = size_of::<STARTUPINFOW>() as u32;
    let mut proc_info: PROCESS_INFORMATION = unsafe { zeroed() };

    let ok = unsafe {
        CreateProcessW(
            PCWSTR(app_wide.as_ptr()),
            Some(PWSTR(cmd_wide.as_mut_ptr())),
            None,
            None,
            false,
            CREATE_UNICODE_ENVIRONMENT,
            None,
            work_dir_ptr,
            &startup,
            &mut proc_info,
        )
    }
    .is_ok();

    if ok {
        close_process_info_handles(&proc_info);
    }
    ok
}

const COINIT_APARTMENTTHREADED_FLAG: u32 = 0x2;
const CLSCTX_INPROC_AND_LOCAL_SERVER: u32 = 0x1 | 0x4;
const SWC_DESKTOP_WINDOW: i32 = 8;
const SWFO_NEEDDISPATCH_FLAG: i32 = 1;
const VT_EMPTY_TAG: u16 = 0;
const VT_I4_TAG: u16 = 3;
const VT_BSTR_TAG: u16 = 8;
const VT_DISPATCH_TAG: u16 = 9;
const DISPATCH_METHOD_FLAG: u16 = 0x1;
const DISPATCH_PROPERTYGET_FLAG: u16 = 0x2;
const LCID_NEUTRAL_ID: u32 = 0x0400;

const CLSID_SHELL_WINDOWS: GUID = GUID::from_u128(0x9ba05972_f6a8_11cf_a442_00a0c90a8f39);
const IID_ISHELL_WINDOWS: GUID = GUID::from_u128(0x85cb6900_4d95_11cf_960c_0080c7f4ee85);
const IID_NULL_GUID: GUID = GUID::from_u128(0);

#[repr(C)]
#[derive(Clone, Copy)]
struct RawVariant {
    vt: u16,
    reserved1: u16,
    reserved2: u16,
    reserved3: u16,
    data1: usize,
    data2: usize,
}

impl Default for RawVariant {
    fn default() -> Self {
        Self {
            vt: VT_EMPTY_TAG,
            reserved1: 0,
            reserved2: 0,
            reserved3: 0,
            data1: 0,
            data2: 0,
        }
    }
}

#[repr(C)]
struct RawDispParams {
    rgvarg: *mut RawVariant,
    rgdispid_named_args: *mut i32,
    c_args: u32,
    c_named_args: u32,
}

#[link(name = "ole32")]
unsafe extern "system" {
    fn CoInitializeEx(pv_reserved: *const c_void, dw_coinit: u32) -> i32;
    fn CoUninitialize();
    fn CoCreateInstance(
        rclsid: *const GUID,
        p_unk_outer: *mut c_void,
        dw_cls_context: u32,
        riid: *const GUID,
        ppv: *mut *mut c_void,
    ) -> i32;
    fn CoAllowSetForegroundWindow(p_unk: *mut c_void, lpv_reserved: *mut c_void) -> i32;
}

#[link(name = "oleaut32")]
unsafe extern "system" {
    fn SysAllocString(psz: *const u16) -> *mut u16;
    fn SysFreeString(bstr_string: *mut u16);
    fn VariantClear(pvarg: *mut RawVariant) -> i32;
}

unsafe fn release_com_ptr(ptr: *mut c_void) {
    if !ptr.is_null() {
        let vtable = unsafe { *(ptr as *const *const usize) };
        let release: unsafe extern "system" fn(*mut c_void) -> u32 =
            unsafe { std::mem::transmute(*vtable.add(2)) };
        unsafe {
            release(ptr);
        }
    }
}

unsafe fn dispatch_get_id_of_name(dispatch: *mut c_void, name_utf16: &[u16]) -> Option<i32> {
    let mut name_ptr = name_utf16.as_ptr();
    let mut disp_id = -1i32;
    let vtable = unsafe { *(dispatch as *const *const usize) };
    let get_ids_of_names: unsafe extern "system" fn(
        *mut c_void,
        *const GUID,
        *const *const u16,
        u32,
        u32,
        *mut i32,
    ) -> i32 = unsafe { std::mem::transmute(*vtable.add(5)) };
    let hr = unsafe {
        get_ids_of_names(
            dispatch,
            &IID_NULL_GUID,
            &mut name_ptr,
            1,
            LCID_NEUTRAL_ID,
            &mut disp_id,
        )
    };
    if hr >= 0 { Some(disp_id) } else { None }
}

unsafe fn dispatch_get_property(dispatch: *mut c_void, name_utf16: &[u16]) -> Option<*mut c_void> {
    let disp_id = unsafe { dispatch_get_id_of_name(dispatch, name_utf16) }?;
    let mut empty_params = RawDispParams {
        rgvarg: null_mut(),
        rgdispid_named_args: null_mut(),
        c_args: 0,
        c_named_args: 0,
    };
    let mut result = RawVariant::default();
    let vtable = unsafe { *(dispatch as *const *const usize) };
    let invoke: unsafe extern "system" fn(
        *mut c_void,
        i32,
        *const GUID,
        u32,
        u16,
        *mut RawDispParams,
        *mut RawVariant,
        *mut c_void,
        *mut c_void,
    ) -> i32 = unsafe { std::mem::transmute(*vtable.add(6)) };
    let hr = unsafe {
        invoke(
            dispatch,
            disp_id,
            &IID_NULL_GUID,
            LCID_NEUTRAL_ID,
            DISPATCH_PROPERTYGET_FLAG,
            &mut empty_params,
            &mut result,
            null_mut(),
            null_mut(),
        )
    };
    if hr >= 0 && result.vt == VT_DISPATCH_TAG && result.data1 != 0 {
        let out_ptr = result.data1 as *mut c_void;
        result.vt = VT_EMPTY_TAG;
        result.data1 = 0;
        unsafe {
            let _ = VariantClear(&mut result);
        }
        Some(out_ptr)
    } else {
        unsafe {
            let _ = VariantClear(&mut result);
        }
        None
    }
}

fn try_spawn_via_desktop_explorer(exe_path: &Path, arguments: &str) -> bool {
    let target = exe_path.to_string_lossy().into_owned();
    let args = arguments.to_string();
    let work_dir = exe_path
        .parent()
        .map(|p| p.to_string_lossy().into_owned())
        .unwrap_or_default();

    let (tx, rx) = std::sync::mpsc::channel::<bool>();
    if std::thread::Builder::new()
        .name("deskbox-shell-explorer-launch".to_string())
        .spawn(move || {
            let ok = unsafe { execute_via_desktop_explorer_sta(&target, &args, &work_dir) };
            let _ = tx.send(ok);
        })
        .is_err()
    {
        return false;
    }

    rx.recv_timeout(Duration::from_millis(2500))
        .unwrap_or(false)
}

unsafe fn execute_via_desktop_explorer_sta(
    file: &str,
    arguments: &str,
    working_directory: &str,
) -> bool {
    let co_hr = unsafe { CoInitializeEx(std::ptr::null(), COINIT_APARTMENTTHREADED_FLAG) };
    if co_hr < 0 {
        return false;
    }
    let should_uninit = co_hr == 0 || co_hr == 1;

    let mut shell_windows: *mut c_void = null_mut();
    let mut desktop_browser: *mut c_void = null_mut();
    let mut document_dispatch: *mut c_void = null_mut();
    let mut shell_dispatch: *mut c_void = null_mut();
    let mut launched = false;

    let create_hr = unsafe {
        CoCreateInstance(
            &CLSID_SHELL_WINDOWS,
            null_mut(),
            CLSCTX_INPROC_AND_LOCAL_SERVER,
            &IID_ISHELL_WINDOWS,
            &mut shell_windows,
        )
    };
    if create_hr >= 0 && !shell_windows.is_null() {
        let mut var_loc = RawVariant::default();
        let mut var_loc_root = RawVariant::default();
        let mut desktop_hwnd = 0i32;
        let sw_vtable = unsafe { *(shell_windows as *const *const usize) };
        let find_window_sw: unsafe extern "system" fn(
            *mut c_void,
            *mut RawVariant,
            *mut RawVariant,
            i32,
            *mut i32,
            i32,
            *mut *mut c_void,
        ) -> i32 = unsafe { std::mem::transmute(*sw_vtable.add(15)) };
        let find_hr = unsafe {
            find_window_sw(
                shell_windows,
                &mut var_loc,
                &mut var_loc_root,
                SWC_DESKTOP_WINDOW,
                &mut desktop_hwnd,
                SWFO_NEEDDISPATCH_FLAG,
                &mut desktop_browser,
            )
        };
        if find_hr >= 0 && !desktop_browser.is_null() {
            let doc_name = to_wide_null("Document");
            let app_name = to_wide_null("Application");
            let exec_name = to_wide_null("ShellExecute");
            if let Some(doc) = unsafe { dispatch_get_property(desktop_browser, &doc_name) } {
                document_dispatch = doc;
                if let Some(app) = unsafe { dispatch_get_property(document_dispatch, &app_name) } {
                    shell_dispatch = app;
                    let _ = unsafe { CoAllowSetForegroundWindow(shell_dispatch, null_mut()) };
                    if let Some(exec_id) =
                        unsafe { dispatch_get_id_of_name(shell_dispatch, &exec_name) }
                    {
                        let wide_file = to_wide_null(file);
                        let wide_args = to_wide_null(arguments);
                        let wide_dir = to_wide_null(working_directory);
                        let wide_verb = to_wide_null("open");
                        let bstr_file = unsafe { SysAllocString(wide_file.as_ptr()) };
                        let bstr_args = unsafe { SysAllocString(wide_args.as_ptr()) };
                        let bstr_dir = unsafe { SysAllocString(wide_dir.as_ptr()) };
                        let bstr_verb = unsafe { SysAllocString(wide_verb.as_ptr()) };

                        if !bstr_file.is_null()
                            && !bstr_args.is_null()
                            && !bstr_dir.is_null()
                            && !bstr_verb.is_null()
                        {
                            let mut call_args = [
                                RawVariant {
                                    vt: VT_I4_TAG,
                                    data1: SW_SHOWNORMAL.0 as usize,
                                    ..RawVariant::default()
                                },
                                RawVariant {
                                    vt: VT_BSTR_TAG,
                                    data1: bstr_verb as usize,
                                    ..RawVariant::default()
                                },
                                RawVariant {
                                    vt: VT_BSTR_TAG,
                                    data1: bstr_dir as usize,
                                    ..RawVariant::default()
                                },
                                RawVariant {
                                    vt: VT_BSTR_TAG,
                                    data1: bstr_args as usize,
                                    ..RawVariant::default()
                                },
                                RawVariant {
                                    vt: VT_BSTR_TAG,
                                    data1: bstr_file as usize,
                                    ..RawVariant::default()
                                },
                            ];
                            let mut disp_params = RawDispParams {
                                rgvarg: call_args.as_mut_ptr(),
                                rgdispid_named_args: null_mut(),
                                c_args: 5,
                                c_named_args: 0,
                            };
                            let mut invoke_result = RawVariant::default();
                            let sd_vtable = unsafe { *(shell_dispatch as *const *const usize) };
                            let invoke: unsafe extern "system" fn(
                                *mut c_void,
                                i32,
                                *const GUID,
                                u32,
                                u16,
                                *mut RawDispParams,
                                *mut RawVariant,
                                *mut c_void,
                                *mut c_void,
                            ) -> i32 = unsafe { std::mem::transmute(*sd_vtable.add(6)) };
                            let invoke_hr = unsafe {
                                invoke(
                                    shell_dispatch,
                                    exec_id,
                                    &IID_NULL_GUID,
                                    LCID_NEUTRAL_ID,
                                    DISPATCH_METHOD_FLAG,
                                    &mut disp_params,
                                    &mut invoke_result,
                                    null_mut(),
                                    null_mut(),
                                )
                            };
                            launched = invoke_hr >= 0;
                            unsafe {
                                let _ = VariantClear(&mut invoke_result);
                            }
                        }

                        unsafe {
                            if !bstr_verb.is_null() {
                                SysFreeString(bstr_verb);
                            }
                            if !bstr_dir.is_null() {
                                SysFreeString(bstr_dir);
                            }
                            if !bstr_args.is_null() {
                                SysFreeString(bstr_args);
                            }
                            if !bstr_file.is_null() {
                                SysFreeString(bstr_file);
                            }
                        }
                    }
                }
            }
        }
    }

    unsafe {
        release_com_ptr(shell_dispatch);
        release_com_ptr(document_dispatch);
        release_com_ptr(desktop_browser);
        release_com_ptr(shell_windows);
        if should_uninit {
            CoUninitialize();
        }
    }
    launched
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::{
        mem::MaybeUninit,
        sync::{Arc, Barrier},
        thread,
    };
    use windows::Win32::{
        Storage::FileSystem::PIPE_ACCESS_DUPLEX,
        System::Pipes::{
            ConnectNamedPipe, CreateNamedPipeW, PIPE_READMODE_BYTE, PIPE_TYPE_BYTE,
            PIPE_UNLIMITED_INSTANCES, PIPE_WAIT,
        },
    };

    #[test]
    fn separator_subcommands_return_ok_null_pwstr_and_separator_flag() {
        let item_sep: IExplorerCommand =
            ItemSubCommand::new(DistributionChannel::Direct, ItemSubCommandSpec::Separator).into();
        let item_title = unsafe { item_sep.GetTitle(None) }.expect("Item separator GetTitle S_OK");
        assert!(item_title.is_null());
        let item_flags = unsafe { item_sep.GetFlags() }.expect("Item separator GetFlags");
        assert_eq!(item_flags, ECF_ISSEPARATOR.0 as u32);

        let bg_sep: IExplorerCommand = BackgroundSubCommand::new(
            DistributionChannel::Store,
            BackgroundSubCommandSpec::Separator,
        )
        .into();
        let bg_title =
            unsafe { bg_sep.GetTitle(None) }.expect("Background separator GetTitle S_OK");
        assert!(bg_title.is_null());
        let bg_flags = unsafe { bg_sep.GetFlags() }.expect("Background separator GetFlags");
        assert_eq!(bg_flags, ECF_ISSEPARATOR.0 as u32);
    }

    #[test]
    fn enumerator_next_zero_fills_remaining_tail_slots() {
        let cmd1: IExplorerCommand = ItemSubCommand::new(
            DistributionChannel::Direct,
            ItemSubCommandSpec::MoreWidgets {
                title: "More".to_string(),
            },
        )
        .into();
        let cmd2: IExplorerCommand =
            ItemSubCommand::new(DistributionChannel::Direct, ItemSubCommandSpec::Separator).into();

        let enumerator: IEnumExplorerCommand =
            ExplorerCommandEnumerator::new(vec![cmd1, cmd2]).into();

        let mut raw_slots: [MaybeUninit<Option<IExplorerCommand>>; 4] =
            [const { MaybeUninit::new(None) }; 4];
        // Poison the raw memory with non-zero bytes to prove .write(None) zeroes tail slots
        // without dropping uninitialized pointers.
        for slot in &mut raw_slots {
            unsafe {
                std::ptr::write_bytes(slot.as_mut_ptr(), 0xA5, 1);
            }
        }

        let mut fetched = 99u32;
        let hr = unsafe {
            (Interface::vtable(&enumerator).Next)(
                Interface::as_raw(&enumerator),
                4,
                raw_slots.as_mut_ptr() as *mut *mut c_void,
                &mut fetched,
            )
        };
        assert_eq!(hr, S_FALSE);
        assert_eq!(fetched, 2);

        let initialized: [Option<IExplorerCommand>; 4] =
            raw_slots.map(|slot| unsafe { slot.assume_init() });
        assert!(initialized[0].is_some());
        assert!(initialized[1].is_some());
        assert!(initialized[2].is_none());
        assert!(initialized[3].is_none());
    }

    #[test]
    fn volatile_shared_memory_reader_copies_safely_and_guards_bounds() {
        let mut buf = vec![0u8; SHARED_MEM_VIEW_BYTES];
        let text = b"channel=Store\r\npid=7788\r\n";
        let len_bytes = (text.len() as i32).to_le_bytes();
        buf[..4].copy_from_slice(&len_bytes);
        buf[4..4 + text.len()].copy_from_slice(text);

        let decoded =
            unsafe { read_volatile_shared_memory_payload(buf.as_ptr(), buf.len()) }.unwrap();
        assert_eq!(decoded, "channel=Store\r\npid=7788\r\n");

        // Oversized length (> 4092) must be rejected without out-of-bounds read.
        buf[..4].copy_from_slice(&(5000i32).to_le_bytes());
        assert!(unsafe { read_volatile_shared_memory_payload(buf.as_ptr(), buf.len()) }.is_none());

        // Zero / negative length must be rejected.
        buf[..4].copy_from_slice(&(0i32).to_le_bytes());
        assert!(unsafe { read_volatile_shared_memory_payload(buf.as_ptr(), buf.len()) }.is_none());
        buf[..4].copy_from_slice(&(-1i32).to_le_bytes());
        assert!(unsafe { read_volatile_shared_memory_payload(buf.as_ptr(), buf.len()) }.is_none());
    }

    #[test]
    fn store_menu_requires_consent_even_before_the_first_app_launch() {
        assert!(!load_menu_state_from_candidates(DistributionChannel::Store, 0x0409, &[]).enabled);
        assert!(load_menu_state_from_candidates(DistributionChannel::Direct, 0x0409, &[]).enabled);
        let store = |raw| ShellMenuState::from_json_str(raw, 0x0409).unwrap().enabled;
        assert!(!store(r#"{"channel":"Store"}"#));
        assert!(!store(r#"{"channel":"Store","enabled":"true"}"#));
        assert!(store(r#"{"channel":"Store","enabled":true}"#));
        assert!(store(r#"{"channel":"Direct"}"#));
    }

    #[test]
    fn menu_state_loader_caps_file_size_at_512_kib() {
        let temp_dir = std::env::temp_dir().join(format!(
            "deskbox_shell_ext_test_{}",
            unsafe { GetCurrentProcessId() }
        ));
        let _ = fs::create_dir_all(&temp_dir);
        let oversized = temp_dir.join("oversized.json");
        let valid = temp_dir.join("valid.json");

        let filler = "x".repeat(520 * 1024);
        fs::write(
            &oversized,
            format!("{{\"channel\":\"Direct\",\"enabled\":false,\"pad\":\"{filler}\"}}"),
        )
        .unwrap();
        fs::write(
            &valid,
            r#"{"channel":"Direct","enabled":false,"instanceScope":"AABBCCDD"}"#,
        )
        .unwrap();

        let state = load_menu_state_from_candidates(
            DistributionChannel::Direct,
            0x0409,
            &[oversized.clone(), valid.clone()],
        );
        assert!(!state.enabled);
        assert_eq!(state.instance_scope, "AABBCCDD");

        let only_oversized =
            load_menu_state_from_candidates(DistributionChannel::Direct, 0x0409, &[oversized]);
        // Falls back to default enabled=true because oversized file was skipped before read.
        assert!(only_oversized.enabled);
        assert_eq!(only_oversized.instance_scope, PRODUCTION_INSTANCE_SCOPE);

        let _ = fs::remove_dir_all(&temp_dir);
    }

    #[test]
    fn direct_local_app_data_lookup_resolves_real_path() {
        let path =
            get_local_app_data_path(DistributionChannel::Direct).expect("LocalAppData path");
        assert!(path.is_absolute());
    }

    #[test]
    fn overlapped_named_pipe_client_succeeds_with_ack_and_times_out_when_server_hangs() {
        let pid = unsafe { GetCurrentProcessId() };
        // 1. Happy path: server reads JSON line and writes "ok\n".
        let pipe_name_ok = format!("DeskBox_Shell_Ipc_TestOk_{pid}");
        let full_pipe_ok = to_wide_null(&format!(r"\\.\pipe\{pipe_name_ok}"));
        let server_ok = unsafe {
            CreateNamedPipeW(
                PCWSTR(full_pipe_ok.as_ptr()),
                PIPE_ACCESS_DUPLEX,
                PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT,
                PIPE_UNLIMITED_INSTANCES,
                16 * 1024,
                16 * 1024,
                0,
                None,
            )
        };
        assert!(!server_ok.is_invalid() && server_ok != INVALID_HANDLE_VALUE);
        let server_ok_raw = server_ok.0 as isize;

        let server_thread = thread::spawn(move || {
            let server_handle = HANDLE(server_ok_raw as *mut c_void);
            let _ = unsafe { ConnectNamedPipe(server_handle, None) };
            let mut buf = [0u8; 256];
            let mut read = 0u32;
            let _ = unsafe { ReadFile(server_handle, Some(&mut buf), Some(&mut read), None) };
            let mut written = 0u32;
            let _ = unsafe { WriteFile(server_handle, Some(b"ok\n"), Some(&mut written), None) };
            unsafe {
                let _ = CloseHandle(server_handle);
            }
            String::from_utf8_lossy(&buf[..read as usize]).into_owned()
        });

        let mut state_ok = ShellMenuState::default_for_lang(0x0409);
        state_ok.pipe_name = Some(pipe_name_ok);
        let payload = r#"{"schemaVersion":1,"action":"open_settings","targetWidgetId":null,"paths":[]}"#;
        assert!(try_send_over_named_pipe(&state_ok, payload));
        let received = server_thread.join().unwrap();
        assert_eq!(received, format!("{payload}\n"));

        // 2. Hung server path: pre-posted pipe instance accepts in kernel mode, but server never
        // reads or replies. Client must cancel overlapped I/O and return false in ~1s.
        let pipe_name_hung = format!("DeskBox_Shell_Ipc_TestHung_{pid}");
        let full_pipe_hung = to_wide_null(&format!(r"\\.\pipe\{pipe_name_hung}"));
        let server_hung = unsafe {
            CreateNamedPipeW(
                PCWSTR(full_pipe_hung.as_ptr()),
                PIPE_ACCESS_DUPLEX,
                PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT,
                PIPE_UNLIMITED_INSTANCES,
                16 * 1024,
                16 * 1024,
                0,
                None,
            )
        };
        assert!(!server_hung.is_invalid() && server_hung != INVALID_HANDLE_VALUE);
        let server_hung_raw = server_hung.0 as isize;

        let release_barrier = Arc::new(Barrier::new(2));
        let server_barrier = Arc::clone(&release_barrier);
        let hung_thread = thread::spawn(move || {
            let server_handle = HANDLE(server_hung_raw as *mut c_void);
            server_barrier.wait();
            unsafe {
                let _ = CloseHandle(server_handle);
            }
        });

        let mut state_hung = ShellMenuState::default_for_lang(0x0409);
        state_hung.pipe_name = Some(pipe_name_hung);
        let started = Instant::now();
        let hung_result = try_send_over_named_pipe(&state_hung, payload);
        let elapsed = started.elapsed();
        release_barrier.wait();
        hung_thread.join().unwrap();

        assert!(!hung_result);
        assert!(
            elapsed < Duration::from_millis(2500),
            "expected bounded overlapped timeout (~1s), got {elapsed:?}"
        );
    }

    #[test]
    fn raw_automation_structs_match_win64_oleaut_abi() {
        assert_eq!(size_of::<RawVariant>(), 24);
        assert_eq!(size_of::<RawDispParams>(), 24);
    }
}
