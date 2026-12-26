//! Native drop target for Glide's own file windows. Ordinary CF_HDROP and
//! virtual FileGroupDescriptorW are accepted as copy-only offers. Delivery
//! never writes to the panel before the destination and action are confirmed.
use super::{Prompt, attachments::Dialog};
use eframe::egui::{Context, ViewportId};
use std::{
    cell::{Cell, RefCell},
    collections::HashMap,
    ffi::OsString,
    mem::ManuallyDrop,
    os::windows::ffi::OsStringExt,
    path::{Path, PathBuf},
    rc::Rc,
    sync::mpsc::{self, Receiver, SyncSender},
};
use windows::{
    Win32::{
        Foundation::{E_FAIL, HWND, LPARAM, LRESULT, POINTL, S_OK, WPARAM},
        System::{
            Com::{
                DVASPECT_CONTENT, FORMATETC, IDataObject, IStream,
                Marshal::CoMarshalInterThreadInterfaceInStream, STGMEDIUM,
                StructuredStorage::CoGetInterfaceAndReleaseStream, TYMED_HGLOBAL,
            },
            DataExchange::RegisterClipboardFormatW,
            Ole::{
                CF_HDROP, DROPEFFECT, DROPEFFECT_COPY, DROPEFFECT_NONE, IDropTarget,
                IDropTarget_Impl, OleInitialize, OleUninitialize, RegisterDragDrop,
                ReleaseStgMedium, RevokeDragDrop,
            },
            SystemServices::MODIFIERKEYS_FLAGS,
        },
        UI::{
            Shell::{
                CFSTR_FILEDESCRIPTORW, DefSubclassProc, DragAcceptFiles, DragFinish,
                DragQueryFileW, HDROP, IDataObjectAsyncCapability, RemoveWindowSubclass,
                SetWindowSubclass,
            },
            WindowsAndMessaging::{WM_DESTROY, WM_DROPFILES},
        },
    },
    core::{Interface, Ref, Result as ComResult, implement},
};

type Offer = Result<Prompt, String>;

#[derive(Clone, Copy, Default, Eq, PartialEq, Debug)]
enum Kind {
    #[default]
    Neither,
    Paths,
    Virtual,
}
fn format(id: u16) -> FORMATETC {
    FORMATETC {
        cfFormat: id,
        dwAspect: DVASPECT_CONTENT.0,
        lindex: -1,
        tymed: TYMED_HGLOBAL.0 as u32,
        ..Default::default()
    }
}
fn kind(data: &IDataObject) -> Kind {
    let supports = |id| unsafe { data.QueryGetData(&format(id)) == S_OK };
    // Real items take precedence over virtual representations exposed by Explorer.
    if supports(CF_HDROP.0) {
        return Kind::Paths;
    }
    let id = unsafe { RegisterClipboardFormatW(CFSTR_FILEDESCRIPTORW) };
    if id != 0 && supports(id as u16) {
        Kind::Virtual
    } else {
        Kind::Neither
    }
}

fn paths(handle: HDROP) -> Result<Vec<PathBuf>, String> {
    const BAD: &str = "Не удалось прочитать список перетаскиваемых файлов";
    if handle.is_invalid() {
        return Err(BAD.into());
    }
    // SAFETY: handle is kept live by either its STGMEDIUM or WM_DROPFILES
    // until the complete list has been copied. No filesystem access occurs.
    unsafe {
        let count = DragQueryFileW(handle, u32::MAX, None);
        if count == 0 || count > 4096 {
            return Err("Выберите от 1 до 4096 файлов".into());
        }
        let mut result = Vec::with_capacity(count as usize);
        let mut total = 0usize;
        for index in 0..count {
            let length = DragQueryFileW(handle, index, None);
            total += length as usize;
            if length == 0 || length > 32767 || total > 4 << 20 {
                return Err(BAD.into());
            }
            let mut buf = vec![0u16; length as usize + 1];
            if DragQueryFileW(handle, index, Some(&mut buf)) != length {
                return Err(BAD.into());
            }
            let path = PathBuf::from(OsString::from_wide(&buf[..length as usize]));
            if !path.is_absolute() {
                return Err(BAD.into());
            }
            result.push(path);
        }
        Ok(result)
    }
}

fn physical(data: &IDataObject, dir: PathBuf) -> Offer {
    struct Group(STGMEDIUM);
    impl Drop for Group {
        fn drop(&mut self) {
            unsafe { ReleaseStgMedium(&mut self.0) }
        }
    }
    let group = Group(unsafe { data.GetData(&format(CF_HDROP.0)) }.map_err(|e| e.to_string())?);
    if group.0.tymed != TYMED_HGLOBAL.0 as u32 {
        return Err("Неподдерживаемый список файлов".into());
    }
    let handle = HDROP(unsafe { group.0.u.hGlobal }.0);
    Ok(Prompt::Transfer(paths(handle)?, dir))
}

struct State {
    ctx: Context,
    owner: ViewportId,
    destination: RefCell<Option<PathBuf>>,
    original: RefCell<Option<super::reconnect::ImportTarget>>,
    tab: Cell<u64>,
    kind: Cell<Kind>,
    position: Cell<Option<(i32, i32)>>,
    waiting: Cell<bool>,
    tx: SyncSender<Offer>,
}
impl State {
    fn repaint(&self) {
        self.ctx.request_repaint_of(self.owner);
    }
    fn offer(&self, offer: Offer) -> bool {
        let offer = if self
            .original
            .borrow()
            .as_ref()
            .is_some_and(|target| !target.current())
        {
            Err("Папка изменилась. Повторите перенос.".into())
        } else {
            offer
        };
        let accepted = offer.is_ok();
        if self.tx.try_send(offer).is_err() {
            return false;
        }
        self.waiting.set(true);
        self.repaint();
        accepted
    }
    fn allowed(&self) -> bool {
        self.kind.get() != Kind::Neither
            && !self.waiting.get()
            && self.destination.borrow().is_some()
    }
    fn receive(self: &Rc<Self>, data: &IDataObject) -> bool {
        let dir = self.destination.borrow().clone();
        let Some(dir) = dir else {
            return false;
        };
        self.original
            .replace(Some(super::reconnect::ImportTarget::new(
                Some(self.tab.get()),
                &dir,
            )));
        match self.kind.get() {
            Kind::Paths => self.offer(physical(data, dir)),
            Kind::Virtual => {
                if let Some(result) = begin_async(data, dir.clone(), self.clone()) {
                    return result;
                }
                // Without IDataObjectAsyncCapability the provider owns the
                // stream only until Drop returns. Materialize it synchronously.
                self.offer(Dialog::from_drop(data, dir).map(Prompt::Attachments))
            }
            Kind::Neither => false,
        }
    }
}

struct Pending {
    capability: IDataObjectAsyncCapability,
    target: Rc<State>,
    result: Receiver<Offer>,
}
thread_local! {
    static PENDING:RefCell<Vec<Pending>>=const{RefCell::new(Vec::new())};
    static WINDOWS:RefCell<HashMap<ViewportId,Binding>>=RefCell::new(HashMap::new());
}

// EndOperation must run back on the original STA. Process completions before
// a frame, even when the user has navigated away from the original tab.
fn finish_async() {
    let active = PENDING.take();
    for task in active {
        let offer = match task.result.try_recv() {
            Err(mpsc::TryRecvError::Empty) => {
                PENDING.with(|v| v.borrow_mut().push(task));
                continue;
            }
            Err(_) => Err("Не удалось получить вложение".into()),
            Ok(result) => result,
        };
        let ok = task.target.offer(offer);
        unsafe {
            let _ = task.capability.EndOperation(
                if ok { S_OK } else { E_FAIL },
                None,
                if ok { DROPEFFECT_COPY.0 } else { 0 },
            );
        }
    }
}

fn begin_async(data: &IDataObject, folder: PathBuf, target: Rc<State>) -> Option<bool> {
    let capability = data.cast::<IDataObjectAsyncCapability>().ok()?;
    if !unsafe { capability.GetAsyncMode() }.ok()?.as_bool() {
        return None;
    }
    // Marshal the data object instead of sharing an apartment-bound pointer.
    // Start the thread before marshalling so launch failure leaks no COM data.
    let (send, stream) = mpsc::sync_channel::<usize>(1);
    let (tx, result) = mpsc::channel();
    let ctx = target.ctx.clone();
    std::thread::Builder::new()
        .name("glide-drop".into())
        .spawn(move || {
            let Ok(()) = (unsafe { OleInitialize(None) }) else {
                return;
            };
            if let Ok(raw) = stream.recv() {
                // CoGetInterfaceAndReleaseStream consumes the marshalled stream,
                // including on failure. No second release via the Rust wrapper.
                let packet = ManuallyDrop::new(unsafe { IStream::from_raw(raw as *mut _) });
                let object: ComResult<IDataObject> =
                    unsafe { CoGetInterfaceAndReleaseStream(&*packet) };
                let outcome = object
                    .map_err(|e| e.to_string())
                    .and_then(|data| Dialog::from_drop(&data, folder).map(Prompt::Attachments));
                let _ = tx.send(outcome);
                ctx.request_repaint_of(ViewportId::ROOT);
            }
            unsafe { OleUninitialize() };
        })
        .ok()?;
    unsafe { capability.StartOperation(None) }.ok()?;
    let packet = match unsafe { CoMarshalInterThreadInterfaceInStream(&IDataObject::IID, data) } {
        Ok(packet) => packet,
        Err(_) => {
            unsafe {
                let _ = capability.EndOperation(E_FAIL, None, 0);
            }
            return Some(false);
        }
    };
    if let Err(error) = send.send(packet.into_raw() as usize) {
        let packet = ManuallyDrop::new(unsafe { IStream::from_raw(error.0 as *mut _) });
        unsafe {
            let _: ComResult<IDataObject> = CoGetInterfaceAndReleaseStream(&*packet);
            let _ = capability.EndOperation(E_FAIL, None, 0);
        }
        return Some(false);
    }
    target.waiting.set(true);
    PENDING.with(|v| {
        v.borrow_mut().push(Pending {
            capability,
            target,
            result,
        })
    });
    Some(true)
}

#[implement(IDropTarget)]
struct DropObject {
    state: Rc<State>,
}

// This object lives on the UI's OLE STA. No callback acquires the app mutex.
// Copy is the only effect offered: moving or deleting files at source is forbidden.
#[allow(non_snake_case)]
impl IDropTarget_Impl for DropObject_Impl {
    fn DragEnter(
        &self,
        data: Ref<IDataObject>,
        keys: MODIFIERKEYS_FLAGS,
        point: &POINTL,
        effect: *mut DROPEFFECT,
    ) -> ComResult<()> {
        let state = &self.state;
        let candidate = if state.destination.borrow().is_some() && !state.waiting.get() {
            data.as_ref().map_or(Kind::Neither, kind)
        } else {
            Kind::Neither
        };
        state.kind.set(candidate);
        state.repaint();
        self.DragOver(keys, point, effect)
    }
    fn DragOver(
        &self,
        _: MODIFIERKEYS_FLAGS,
        point: &POINTL,
        effect: *mut DROPEFFECT,
    ) -> ComResult<()> {
        let selected = unsafe { effect.as_mut() }.ok_or(E_FAIL)?;
        *selected = if selected.contains(DROPEFFECT_COPY) && self.state.allowed() {
            let p = Some((point.x, point.y));
            if self.state.position.replace(p) != p {
                self.state.repaint();
            }
            DROPEFFECT_COPY
        } else {
            self.state.position.set(None);
            DROPEFFECT_NONE
        };
        Ok(())
    }
    fn DragLeave(&self) -> ComResult<()> {
        self.state.kind.set(Kind::Neither);
        self.state.position.set(None);
        self.state.repaint();
        Ok(())
    }
    fn Drop(
        &self,
        data: Ref<IDataObject>,
        _: MODIFIERKEYS_FLAGS,
        _: &POINTL,
        effect: *mut DROPEFFECT,
    ) -> ComResult<()> {
        let selected = unsafe { effect.as_mut() }.ok_or(E_FAIL)?;
        let allowed = selected.contains(DROPEFFECT_COPY) && self.state.allowed();
        *selected = DROPEFFECT_NONE;
        if allowed
            && let Some(data) = data.as_ref()
            && self.state.receive(data)
        {
            *selected = DROPEFFECT_COPY;
        }
        self.DragLeave()
    }
}
const SUBCLASS: usize = 0x474c4452;
struct Binding {
    surface: Option<super::interpanel::Surface>,
    window: HWND,
    state: Rc<State>,
    incoming: Receiver<Offer>,
    registered: bool,
    apartment: bool,
}
impl Binding {
    fn attach(ctx: &Context, window: HWND) -> Option<Self> {
        let (tx, incoming) = mpsc::sync_channel(1);
        let state = Rc::new(State {
            ctx: ctx.clone(),
            owner: ctx.viewport_id(),
            tx,
            kind: Cell::default(),
            position: Cell::default(),
            tab: Cell::default(),
            original: RefCell::new(None),
            destination: RefCell::new(None),
            waiting: Cell::default(),
        });
        // Only windows created on the current UI thread for this application
        // reach this point. Never revoke winit's handler on other viewports.
        unsafe {
            if !SetWindowSubclass(window, Some(messages), SUBCLASS, 0).as_bool() {
                return None;
            }
            let apartment = OleInitialize(None).is_ok();
            let registered = if apartment {
                let target: IDropTarget = DropObject {
                    state: state.clone(),
                }
                .into();
                RegisterDragDrop(window, &target).is_ok()
            } else {
                false
            };
            // Legacy WM_DROPFILES also keeps ordinary files working in the
            // unlikely event that this STA cannot register a COM drop target.
            DragAcceptFiles(window, true);
            Some(Self {
                surface: None,
                window,
                state,
                incoming,
                registered,
                apartment,
            })
        }
    }
    fn detach(self) {
        // SAFETY: called at WM_DESTROY on the same thread as registration.
        unsafe {
            if self.registered {
                let _ = RevokeDragDrop(self.window);
            }
            DragAcceptFiles(self.window, false);
            let _ = RemoveWindowSubclass(self.window, Some(messages), SUBCLASS);
            if self.apartment {
                OleUninitialize();
            }
        }
    }
}

unsafe extern "system" fn messages(
    window: HWND,
    msg: u32,
    w: WPARAM,
    l: LPARAM,
    _: usize,
    _: usize,
) -> LRESULT {
    if msg == WM_DESTROY {
        let closing = WINDOWS
            .try_with(|all| {
                let mut all = all.borrow_mut();
                let key = all
                    .iter()
                    .find_map(|(id, item)| (item.window == window).then_some(*id))?;
                all.remove(&key)
            })
            .ok()
            .flatten();
        if let Some(binding) = closing {
            binding.detach();
        }
    } else if msg == WM_DROPFILES {
        let handle = HDROP(w.0 as *mut _);
        let result = paths(handle);
        unsafe { DragFinish(handle) };
        if let Some(state) = WINDOWS
            .try_with(|all| {
                all.borrow()
                    .values()
                    .find(|item| item.window == window)
                    .map(|item| item.state.clone())
            })
            .ok()
            .flatten()
            && !state.waiting.get()
            && let Some(dir) = state.destination.borrow().clone()
        {
            state
                .original
                .replace(Some(super::reconnect::ImportTarget::new(
                    Some(state.tab.get()),
                    &dir,
                )));
            state.offer(result.map(|files| Prompt::Transfer(files, dir)));
        }
        return LRESULT(0);
    }
    unsafe { DefSubclassProc(window, msg, w, l) }
}

fn own_window(ctx: &Context) -> Option<HWND> {
    use windows_sys::Win32::{
        Foundation::HWND as RawHwnd,
        System::Threading::GetCurrentThreadId,
        UI::WindowsAndMessaging::{EnumThreadWindows, GetWindowTextW},
    };
    struct Search {
        title: Vec<u16>,
        window: Option<HWND>,
    }
    unsafe extern "system" fn find(window: RawHwnd, param: isize) -> i32 {
        // SAFETY: the synchronous enumeration holds an exclusive borrow of Search.
        let search = unsafe { &mut *(param as *mut Search) };
        let mut text = [0; 1024];
        let n = unsafe { GetWindowTextW(window, text.as_mut_ptr(), 1024) };
        if n > 0 && text[..n as usize] == search.title[..] {
            search.window = Some(HWND(window));
            return 0;
        }
        1
    }
    let title = ctx.input(|i| i.viewport().title.clone())?;
    if !title.starts_with("Glide Rust") {
        return None;
    }
    let mut search = Search {
        title: title.encode_utf16().collect(),
        window: None,
    };
    unsafe {
        EnumThreadWindows(
            GetCurrentThreadId(),
            Some(find),
            std::ptr::from_mut(&mut search) as isize,
        );
    }
    search.window
}

/// OLE supplies physical screen coordinates. Only convert them within the
/// owning viewport, never poll the cursor outside an active drag.
pub(super) fn activity(ctx: &Context) -> (Option<eframe::egui::Pos2>, bool) {
    viewport_activity(ctx, ctx.viewport_id())
}
pub(super) fn viewport_activity(
    ctx: &Context,
    owner: ViewportId,
) -> (Option<eframe::egui::Pos2>, bool) {
    if crate::testing() {
        return (None, false);
    }
    WINDOWS.with(|all| {
        let bindings = all.borrow();
        let Some(binding) = bindings.get(&owner) else {
            return (None, false);
        };
        let position = binding.state.position.get().and_then(|(x, y)| {
            let mut point = windows_sys::Win32::Foundation::POINT { x, y };
            if unsafe {
                windows_sys::Win32::Graphics::Gdi::ScreenToClient(binding.window.0, &mut point)
            } == 0
            {
                return None;
            }
            let scale = ctx.pixels_per_point();
            Some(eframe::egui::pos2(
                point.x as f32 / scale,
                point.y as f32 / scale,
            ))
        });
        (position, binding.state.waiting.get())
    })
}

pub(super) fn register_surface(
    ui: &eframe::egui::Ui,
    tab: &crate::model::Tab,
    trail: &super::Trail,
    stack: bool,
) {
    if crate::testing() {
        return;
    }
    WINDOWS.with(|windows| {
        if let Some(binding) = windows.borrow_mut().get_mut(&ui.ctx().viewport_id()) {
            binding.surface = Some(super::interpanel::Surface::new(ui, tab, trail, stack));
        }
    });
}
pub(super) fn stack_zone(
    ctx: &Context,
    rect: eframe::egui::Rect,
    key: super::navigation::Category,
) {
    if crate::testing() {
        return;
    }
    WINDOWS.with(|windows| {
        if let Some(surface) = windows
            .borrow_mut()
            .get_mut(&ctx.viewport_id())
            .and_then(|binding| binding.surface.as_mut())
        {
            surface.zone(rect, key);
        }
    });
}
/// Called only on a primary-button release from an in-process file gesture.
/// Windows gives us the topmost window even when the origin holds capture.
pub(super) fn internal_destination(source: ViewportId) -> Option<super::interpanel::Destination> {
    use windows_sys::Win32::{
        Foundation::POINT,
        Graphics::Gdi::ScreenToClient,
        UI::WindowsAndMessaging::{GetCursorPos, WindowFromPoint},
    };
    if crate::testing() {
        return None;
    }
    let mut point = POINT::default();
    if unsafe { GetCursorPos(&mut point) } == 0 {
        return None;
    }
    let hwnd = unsafe { WindowFromPoint(point) };
    WINDOWS.with(|windows| {
        let list = windows.borrow();
        let (id, binding) = list.iter().find(|(_, binding)| binding.window.0 == hwnd)?;
        if binding.state.waiting.get() || unsafe { ScreenToClient(hwnd, &mut point) } == 0 {
            return None;
        }
        let destination = binding
            .surface
            .as_ref()?
            .hit(eframe::egui::pos2(point.x as f32, point.y as f32))?;
        // The source was reset at the start of this same frame. Other
        // viewports need to still advertise their last rendered destination.
        if *id != source && binding.state.destination.borrow().as_ref() != Some(&destination.folder)
        {
            return None;
        }
        Some(destination)
    })
}

pub(super) fn reset(ctx: &Context) {
    if crate::testing() {
        return;
    }
    finish_async();
    WINDOWS.with(|all| {
        if let Some(binding) = all.borrow().get(&ctx.viewport_id()) {
            binding.state.destination.replace(None);
        }
    });
}

// A delayed result belongs to the folder selected when the drop started.
fn checked_drop(
    offer: Offer,
    target: &super::reconnect::ImportTarget,
    tab: &crate::model::Tab,
) -> Offer {
    if !target.matches(tab) || !target.current() {
        return Err("Папка изменилась. Повторите перенос.".into());
    }
    check_target(offer, &tab.folder)
}
fn check_target(offer: Offer, folder: &Path) -> Offer {
    let prompt = offer?;
    let current = match &prompt {
        Prompt::Transfer(_, dir) => dir == folder,
        Prompt::Attachments(dialog) => dialog.dropped_into(folder),
        _ => false,
    };
    if !current {
        return Err("Папка изменилась. Повторите перенос в нужную папку.".into());
    }
    Ok(prompt)
}
pub(super) fn poll(
    ctx: &Context,
    tab: &crate::model::Tab,
) -> (Option<Offer>, bool, Option<super::reconnect::ImportTarget>) {
    let folder = &tab.folder;
    if crate::testing() {
        return (None, false, None);
    }
    let id = ctx.viewport_id();
    if !WINDOWS.with(|all| all.borrow().contains_key(&id)) {
        let Some(binding) = own_window(ctx).and_then(|window| Binding::attach(ctx, window)) else {
            return (None, false, None);
        };
        WINDOWS.with(|all| all.borrow_mut().insert(id, binding));
    }
    WINDOWS.with(|all| {
        let all = all.borrow();
        let Some(binding) = all.get(&id) else {
            return (None, false, None);
        };
        let state = &binding.state;
        if !state.waiting.get() {
            state.destination.replace(Some(folder.to_owned()));
            state.tab.set(tab.id);
        }
        let mut captured = None;
        let offer = binding.incoming.try_recv().ok().map(|offer| {
            captured = state.original.take();
            if state.tab.get() == tab.id
                && let Some(target) = &captured
            {
                checked_drop(offer, target, tab)
            } else {
                Err("Вкладка изменилась. Повторите перенос.".to_owned())
            }
        });
        if offer.is_some() {
            state.waiting.set(false);
            state.destination.replace(None);
        }
        (offer, state.allowed() || state.waiting.get(), captured)
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn physical_drop_is_copy_only_and_keeps_source_paths() {
        use windows::Win32::System::Ole::DROPEFFECT_MOVE;
        let root = tempfile::tempdir().unwrap();
        let dest = root.path().join("входящие");
        std::fs::create_dir(&dest).unwrap();
        let original = root.path().join("файл.md");
        std::fs::write(&original, "пример").unwrap();
        let ctx = Context::default();
        let (tx, rx) = mpsc::sync_channel(1);
        let state = Rc::new(State {
            ctx,
            owner: ViewportId::ROOT,
            tx,
            kind: Cell::default(),
            position: Cell::default(),
            tab: Cell::default(),
            original: RefCell::new(None),
            destination: RefCell::new(Some(dest.clone())),
            waiting: Cell::default(),
        });
        // Synthetic COM calls only. Do not register a real window or start a drag.
        crate::shell::with_items(std::slice::from_ref(&original), |items| unsafe {
            let data: IDataObject =
                items.BindToHandler(None, &windows::Win32::UI::Shell::BHID_DataObject)?;
            let target: IDropTarget = DropObject {
                state: state.clone(),
            }
            .into();
            let mut effect = DROPEFFECT_MOVE;
            target.DragEnter(&data, Default::default(), POINTL::default(), &mut effect)?;
            assert_eq!(effect, DROPEFFECT_NONE);
            effect = DROPEFFECT_COPY | DROPEFFECT_MOVE;
            target.DragOver(Default::default(), POINTL::default(), &mut effect)?;
            assert_eq!(effect, DROPEFFECT_COPY);
            target.Drop(&data, Default::default(), POINTL::default(), &mut effect)?;
            assert_eq!(effect, DROPEFFECT_COPY);
            Ok(())
        })
        .unwrap();
        let Ok(Prompt::Transfer(files, folder)) = rx.try_recv().unwrap() else {
            panic!()
        };
        // Explorer expands 8.3 segments in the PIDL before returning CF_HDROP.
        assert_eq!(files.len(), 1);
        assert_eq!(
            files[0].canonicalize().unwrap(),
            original.canonicalize().unwrap()
        );
        assert_eq!(folder, dest);
        assert!(original.exists());
        assert_eq!(std::fs::read_dir(&dest).unwrap().count(), 0);
        assert!(!state.allowed());
    }
}

#[test]
fn late_drop_never_switches_target_after_navigation() {
    let root = tempfile::tempdir().unwrap();
    let a = root.path().join("A");
    let b = root.path().join("B");
    let original = root.path().join("исходный.txt");
    std::fs::write(&original, "образец").unwrap();
    let offer = || Ok(Prompt::Transfer(vec![original.clone()], a.clone()));
    assert!(check_target(offer(), &b).is_err());
    assert!(check_target(offer(), &a).is_ok());
    assert_eq!(std::fs::read_to_string(original).unwrap(), "образец");
    assert!(!b.exists());
}

#[test]
fn delayed_offer_rejects_replaced_folder_even_when_tab_and_path_are_unchanged() {
    let root = tempfile::tempdir().unwrap();
    let dest = root.path().join("Отложенный импорт");
    let source = root.path().join("Заметка.txt");
    std::fs::create_dir(&dest).unwrap();
    std::fs::write(&source, b"original").unwrap();
    let tab = crate::model::Tab::new(dest.clone());
    let target = super::reconnect::ImportTarget::new(Some(tab.id), &dest);
    let offer = || Ok(Prompt::Transfer(vec![source.clone()], dest.clone()));
    assert!(checked_drop(offer(), &target, &tab).is_ok());
    std::fs::rename(&dest, root.path().join("Раньше")).unwrap();
    std::fs::create_dir(&dest).unwrap();
    assert!(checked_drop(offer(), &target, &tab).is_err());
    assert_eq!(std::fs::read(source).unwrap(), b"original");
    assert!(std::fs::read_dir(dest).unwrap().next().is_none());
}
