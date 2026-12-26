// SPDX-License-Identifier: GPL-3.0-only
//! Glide Rust, 2026-12-27. Based on DeskBox 1.6.5 DesktopIconPositionService,
//! DesktopIconPositionLedgerStore and DesktopIconPositionInterop (b0adc5e).
//! Coordinates are hints in a local journal. Only the caller's confirmed, successful
//! undo may trigger placement. This module never moves files or authorizes undo.

use super::{Journal, Mode, Planned, Receipt, Stamp, operations};
use serde::{Deserialize, Serialize};
use std::{
    collections::{HashMap, HashSet},
    path::{Path, PathBuf},
    time::{Duration, SystemTime, UNIX_EPOCH},
};

type Point = [i32; 2];
// Device name and location of the view point in screen coordinates.
type Display = (String, Point);
const MAX_ENTRIES: usize = 512;
const TTL: u64 = 30 * 86400;

#[derive(Clone, Serialize, Deserialize)]
pub(super) struct Saved {
    source: PathBuf,
    output: PathBuf,
    stamp: Stamp,
    point: Point,
    display: Display,
    captured: u64,
    #[serde(default)]
    pending: bool,
}

trait View {
    type Item;
    fn manual(&self) -> bool;
    fn items(&self, wanted: &HashSet<&Path>) -> HashMap<PathBuf, Self::Item>;
    fn position(&self, item: &Self::Item) -> Option<Point>;
    fn display(&self, point: Point) -> Option<Display>;
    fn place(&mut self, item: &Self::Item, point: Point) -> bool;
}

fn now() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_secs()
}

fn inside([x, y]: Point, [left, top, right, bottom]: [i32; 4]) -> bool {
    (left..right).contains(&x) && (top..bottom).contains(&y)
}

fn drive_path(path: &Path) -> bool {
    use std::path::{Component, Prefix};
    path.is_absolute()
        && matches!(path.components().next(), Some(Component::Prefix(p)) if matches!(p.kind(), Prefix::Disk(_)))
}

fn direct(path: &Path, roots: &[PathBuf]) -> bool {
    drive_path(path)
        && path.file_name().is_some()
        && roots.iter().any(|r| path.parent() == Some(r.as_path()))
}

fn capture_in(v: &impl View, roots: &[PathBuf], plan: &[Planned], time: u64) -> Vec<Saved> {
    let moves: Vec<_> = plan
        .iter()
        .filter(|p| p.mode == Mode::Move && direct(&p.source, roots))
        .filter_map(|p| Some((p, p.mode.output(&p.source, &p.folder)?)))
        .filter(|(_, out)| drive_path(out) && !direct(out, roots))
        .collect();
    if moves.is_empty() || !v.manual() {
        return Vec::new();
    }
    let wanted = moves.iter().map(|(p, _)| p.source.as_path()).collect();
    let items = v.items(&wanted);
    moves
        .into_iter()
        .filter_map(|(p, output)| {
            let point = v.position(items.get(&p.source)?)?;
            Some(Saved {
                source: p.source.clone(),
                output,
                stamp: p.before,
                point,
                display: v.display(point)?,
                captured: time,
                pending: false,
            })
        })
        .collect()
}

fn prune(entries: &mut Vec<Saved>, time: u64) {
    entries.retain(|s| time.checked_sub(s.captured).is_some_and(|age| age <= TTL));
}

// Keep the full active batch within Journal's size limit. The 512-slot cap
// applies after matching successful moves: even the first item of a large
// batch might be the only one renamed before a crash.
fn checkpoint(entries: &mut Vec<Saved>, captured: &[Saved], time: u64) {
    entries.retain(|s| !s.pending);
    prune(entries, time);
    entries.extend(captured.iter().cloned().map(|mut s| {
        s.pending = true;
        s
    }));
}

// The file plan is already authenticated and recover() verifies each physical
// move. Never replay a completed ledger or derive ownership from an icon.
fn reconcile<'a>(
    entries: &mut Vec<Saved>,
    plan: &[Planned],
    completed: impl IntoIterator<Item = (&'a Path, &'a Path)>,
    time: u64,
) -> bool {
    if !entries.iter().any(|s| s.pending) {
        return false;
    }
    let moves: HashMap<_, _> = plan
        .iter()
        .filter(|p| p.mode == Mode::Move)
        .filter_map(|p| {
            Some((
                p.source.as_path(),
                (p.mode.output(&p.source, &p.folder)?, p.before),
            ))
        })
        .collect();
    let captured: Vec<_> = entries
        .iter()
        .filter(|s| {
            s.pending
                && moves
                    .get(s.source.as_path())
                    .is_some_and(|(dest, before)| *dest == s.output && *before == s.stamp)
        })
        .cloned()
        .map(|mut s| {
            s.pending = false;
            s
        })
        .collect();
    if captured.is_empty() {
        return false;
    }
    merge(entries, captured, completed, time);
    true
}

fn merge<'a>(
    entries: &mut Vec<Saved>,
    captured: Vec<Saved>,
    completed: impl IntoIterator<Item = (&'a Path, &'a Path)>,
    time: u64,
) {
    let completed: HashSet<_> = completed.into_iter().collect();
    let outputs: HashSet<_> = completed.iter().map(|&(_, out)| out).collect();
    // A later move to the same path supersedes the old slot, even if COM failed.
    entries.retain(|s| !s.pending && !outputs.contains(s.output.as_path()));
    entries.extend(
        captured
            .into_iter()
            .filter(|s| completed.contains(&(s.source.as_path(), s.output.as_path()))),
    );
    prune(entries, time);
    entries.drain(..entries.len().saturating_sub(MAX_ENTRIES));
}

fn take_return(
    entries: &mut Vec<Saved>,
    source: &Path,
    output: &Path,
    returned: &Path,
    time: u64,
) -> Option<Saved> {
    if source != returned {
        return None;
    }
    prune(entries, time);
    let index = entries
        .iter()
        .rposition(|s| !s.pending && s.output == output && s.source == source)?;
    Some(entries.remove(index))
}

fn place_return(
    v: &mut impl View,
    roots: &[PathBuf],
    saved: &Saved,
    identity: impl Fn() -> Option<Stamp>,
    mut wait: impl FnMut(Duration),
) -> bool {
    if !direct(&saved.source, roots) || !drive_path(&saved.output) || direct(&saved.output, roots) {
        return false;
    }
    let wanted = HashSet::from([saved.source.as_path()]);
    // The Shell can publish the returned item asynchronously. Retry lookup only,
    // never a write. No refresh, focus, selection or auto-arrange changes.
    for delay in [0, 80, 140, 220, 320, 450] {
        if delay != 0 {
            wait(Duration::from_millis(delay));
        }
        if !v.manual() || v.display(saved.point).as_ref() != Some(&saved.display) {
            return false;
        }
        let Some(item) = v.items(&wanted).remove(&saved.source) else {
            continue;
        };
        let Some(current) = v.position(&item) else {
            return false;
        };
        // A manual drag while resolving the file takes priority over the hint.
        if identity() != Some(saved.stamp) || v.position(&item) != Some(current) {
            return false;
        }
        return current == saved.point
            || (v.manual()
                && v.display(saved.point).as_ref() == Some(&saved.display)
                && v.place(&item, saved.point)
                && v.position(&item) == Some(saved.point));
    }
    false
}

/// Run on the organizer worker, before applying its checked plan.
pub(super) fn capture(plan: &[Planned]) -> Vec<Saved> {
    if crate::testing() || !plan.iter().any(|p| p.mode == Mode::Move) {
        return vec![];
    }
    shell_view::with_desktop(
        |roots| {
            plan.iter()
                .any(|p| p.mode == Mode::Move && direct(&p.source, roots))
        },
        |v, roots| capture_in(v, roots, plan, now()),
    )
    .unwrap_or_default()
}

/// Write before the first rename, separately from the file plan. An unfinished
/// entry cannot be used by restore_after_undo, even with matching paths.
pub(super) fn stage(file: &Journal, captured: &[Saved]) -> Result<(), String> {
    if crate::testing() || captured.is_empty() {
        return Ok(());
    }
    let mut entries = file.read::<Vec<Saved>>()?.unwrap_or_default();
    checkpoint(&mut entries, captured, now());
    file.save(&entries)
}

fn completed_paths(receipts: &[Receipt]) -> impl Iterator<Item = (&Path, &Path)> {
    receipts
        .iter()
        .filter(|r| r.can_undo())
        .filter_map(|r| Some((r.source.as_deref()?, r.output.as_path())))
}

/// Called only after recover() has checked both disappearance of the source
/// and the exact Stamp at the destination. Rebuild the ledger, never the view.
pub(super) fn recover_checked(
    file: &Journal,
    plan: &[Planned],
    done: &[Receipt],
) -> Result<(), String> {
    if crate::testing() || !plan.iter().any(|row| row.mode == Mode::Move) {
        return Ok(());
    }
    let Some(mut entries) = file.read::<Vec<Saved>>()? else {
        return Ok(());
    };
    if reconcile(&mut entries, plan, completed_paths(done), now()) {
        file.save(&entries)?;
    }
    Ok(())
}

/// Keep only successful moves in the local, profile-bound organizer-icons.dat.
pub(super) fn commit(
    file: &Journal,
    captured: Vec<Saved>,
    receipts: &[Receipt],
) -> Result<(), String> {
    if crate::testing() || (captured.is_empty() && !receipts.iter().any(|r| r.source.is_some())) {
        return Ok(());
    }
    let mut entries = file.read::<Vec<Saved>>()?.unwrap_or_default();
    if captured.is_empty() && entries.is_empty() {
        return Ok(());
    }
    merge(&mut entries, captured, completed_paths(receipts), now());
    file.save(&entries)
}

/// Only after the user's confirmation and a successful Receipt::undo().
/// Failure is cosmetic and must never change the undo result.
pub(super) fn restore_after_undo(file: &Journal, receipt: &Receipt) -> bool {
    if crate::testing() {
        return false;
    }
    let (Some(source), Some(returned)) = (receipt.source.as_deref(), receipt.undone.as_deref())
    else {
        return false;
    };
    if source != returned {
        return false;
    }
    let Ok(Some(mut entries)) = file.read::<Vec<Saved>>() else {
        return false;
    };
    let Some(saved) = take_return(&mut entries, source, &receipt.output, returned, now()) else {
        return false;
    };
    // The file is already back. Consume this hint once, even if a monitor went
    // away, so it cannot be applied to a later manual drop or a different file.
    if file.save(&entries).is_err() {
        return false;
    }
    shell_view::with_desktop(
        |roots| direct(returned, roots),
        |v, roots| {
            place_return(
                v,
                roots,
                &saved,
                || operations::stamp(returned).ok(),
                std::thread::sleep,
            )
        },
    )
    .unwrap_or(false)
}

mod shell_view {
    use super::{Display, HashMap, HashSet, Path, PathBuf, Point, View, inside};
    use std::{ffi::OsString, os::windows::ffi::OsStringExt};
    use windows::{
        Win32::{
            Foundation::{HWND, POINT, RECT, S_FALSE},
            Graphics::Gdi::{
                ClientToScreen, GetMonitorInfoW, MONITOR_DEFAULTTONULL, MONITORINFOEXW,
                MonitorFromPoint,
            },
            System::{
                Com::{
                    CLSCTX_INPROC_SERVER, COINIT_APARTMENTTHREADED, CoCreateInstance,
                    CoInitializeEx, CoTaskMemFree, CoUninitialize, IServiceProvider,
                },
                Ole::GetActiveObject,
                Variant::VARIANT,
            },
            UI::{
                Shell::{
                    Common::ITEMIDLIST, FOLDERID_Desktop, FOLDERID_PublicDesktop, IEnumIDList,
                    IFolderView, IShellBrowser, IShellFolder, IShellItem, IShellView,
                    IShellWindows, KF_FLAG_DONT_VERIFY, SHCreateItemWithParent,
                    SHGetKnownFolderPath, SID_STopLevelBrowser, SIGDN_FILESYSPATH, SVGIO_ALLVIEW,
                    SVSI_POSITIONITEM, SWC_DESKTOP, SWFO_NEEDDISPATCH, ShellWindows,
                },
                WindowsAndMessaging::{GetClientRect, GetShellWindow},
            },
        },
        core::{Interface, PWSTR},
    };

    struct Apartment;
    impl Drop for Apartment {
        fn drop(&mut self) {
            // SAFETY: this guard is local to the initializing thread. Both S_OK
            // and S_FALSE require one matching CoUninitialize.
            unsafe { CoUninitialize() }
        }
    }
    pub(super) struct Desktop {
        shell: IShellView,
        view: IFolderView,
        folder: IShellFolder,
    }
    pub(super) struct Child(*mut ITEMIDLIST);
    impl Drop for Child {
        fn drop(&mut self) {
            // SAFETY: the enumerator transfers one task-allocated PIDL to us.
            unsafe { CoTaskMemFree(Some(self.0.cast())) }
        }
    }

    // SAFETY: the caller transfers ownership of a task-allocated, terminated
    // wide string returned by SHGetKnownFolderPath or IShellItem::GetDisplayName.
    unsafe fn take_path(raw: PWSTR) -> Option<PathBuf> {
        if raw.is_null() {
            return None;
        }
        let path = unsafe { PathBuf::from(OsString::from_wide(raw.as_wide())) };
        unsafe { CoTaskMemFree(Some(raw.0.cast())) };
        path.is_absolute().then_some(path)
    }

    pub(super) fn with_desktop<T>(
        relevant: impl FnOnce(&[PathBuf]) -> bool,
        action: impl FnOnce(&mut Desktop, &[PathBuf]) -> T,
    ) -> Option<T> {
        // SAFETY: all interfaces, variants, PIDLs and the STA guard stay on
        // this worker. Do not switch an existing MTA or activate a local server.
        unsafe {
            if CoInitializeEx(None, COINIT_APARTMENTTHREADED).is_err() {
                return None;
            }
            let _sta = Apartment;
            let roots = [
                take_path(
                    SHGetKnownFolderPath(&FOLDERID_Desktop, KF_FLAG_DONT_VERIFY, None).ok()?,
                )?,
                take_path(
                    SHGetKnownFolderPath(&FOLDERID_PublicDesktop, KF_FLAG_DONT_VERIFY, None)
                        .ok()?,
                )?,
            ];
            if !relevant(&roots) || GetShellWindow().is_invalid() {
                return None;
            }
            let windows: IShellWindows =
                CoCreateInstance(&ShellWindows, None, CLSCTX_INPROC_SERVER)
                    .ok()
                    .or_else(|| {
                        // A running Shell may already publish this class. Never request
                        // out-of-process activation if the in-process class is unavailable.
                        let mut active = None;
                        GetActiveObject(&ShellWindows, None, &mut active).ok()?;
                        active?.cast().ok()
                    })?;
            let dispatch = windows
                .FindWindowSW(
                    &VARIANT::default(),
                    &VARIANT::default(),
                    SWC_DESKTOP,
                    &mut 0,
                    SWFO_NEEDDISPATCH,
                )
                .ok()?;
            let provider: IServiceProvider = dispatch.cast().ok()?;
            let browser: IShellBrowser = provider.QueryService(&SID_STopLevelBrowser).ok()?;
            let shell = browser.QueryActiveShellView().ok()?;
            let view: IFolderView = shell.cast().ok()?;
            let folder = view.GetFolder().ok()?;
            let mut desktop = Desktop {
                shell,
                view,
                folder,
            };
            Some(action(&mut desktop, &roots))
        }
    }

    impl Desktop {
        fn path(&self, child: &Child) -> Option<PathBuf> {
            // SAFETY: the enumerated PIDL is relative to this view's folder.
            // SIGDN_FILESYSPATH excludes virtual items and keeps real extensions.
            unsafe {
                let item: IShellItem = SHCreateItemWithParent(None, &self.folder, child.0).ok()?;
                take_path(item.GetDisplayName(SIGDN_FILESYSPATH).ok()?)
            }
        }
        fn window(&self) -> Option<HWND> {
            // SAFETY: IOleWindow is an inherited interface of the active shell view.
            unsafe { self.shell.GetWindow().ok().filter(|h| !h.is_invalid()) }
        }
    }

    impl View for Desktop {
        type Item = Child;
        fn manual(&self) -> bool {
            // SAFETY: use the typed ABI because Result<()> discards S_FALSE.
            // Only S_FALSE means manual positioning. S_OK and errors both skip.
            unsafe { (self.view.vtable().GetAutoArrange)(self.view.as_raw()) == S_FALSE }
        }
        fn items(&self, wanted: &HashSet<&Path>) -> HashMap<PathBuf, Child> {
            let mut found = HashMap::new();
            // SAFETY: request one child per call. Drop frees unmatched PIDLs
            // immediately and matched PIDLs after the last synchronous use.
            unsafe {
                let Ok(list): windows::core::Result<IEnumIDList> = self.view.Items(SVGIO_ALLVIEW)
                else {
                    return found;
                };
                let Ok(count) = self.view.ItemCount(SVGIO_ALLVIEW) else {
                    return found;
                };
                for _ in 0..count {
                    let mut raw = [std::ptr::null_mut()];
                    let result = list.Next(&mut raw, None);
                    if raw[0].is_null() {
                        break;
                    }
                    let child = Child(raw[0]);
                    if result.is_err() {
                        break;
                    }
                    if let Some(path) = self.path(&child)
                        && wanted.contains(path.as_path())
                    {
                        found.insert(path, child);
                        if found.len() == wanted.len() {
                            break;
                        }
                    }
                }
            }
            found
        }
        fn position(&self, item: &Child) -> Option<Point> {
            // SAFETY: the PIDL belongs to this view and is live for the call.
            let p = unsafe { self.view.GetItemPosition(item.0).ok()? };
            Some([p.x, p.y])
        }
        fn display(&self, point: Point) -> Option<Display> {
            let hwnd = self.window()?;
            let mut client = RECT::default();
            let mut p = POINT {
                x: point[0],
                y: point[1],
            };
            let mut info = MONITORINFOEXW::default();
            info.monitorInfo.cbSize = size_of::<MONITORINFOEXW>() as u32;
            // SAFETY: all output buffers are local. Validate both the client
            // rectangle and a real monitor, including gaps in a multi-screen view.
            unsafe {
                GetClientRect(hwnd, &mut client).ok()?;
                if !inside(
                    point,
                    [client.left, client.top, client.right, client.bottom],
                ) || !ClientToScreen(hwnd, &mut p).as_bool()
                {
                    return None;
                }
                let monitor = MonitorFromPoint(p, MONITOR_DEFAULTTONULL);
                if monitor.is_invalid()
                    || !GetMonitorInfoW(monitor, &mut info.monitorInfo).as_bool()
                {
                    return None;
                }
            }
            let work = info.monitorInfo.rcWork;
            let screen = [p.x, p.y];
            if !inside(screen, [work.left, work.top, work.right, work.bottom]) {
                return None;
            }
            let len = info.szDevice.iter().position(|&u| u == 0)?;
            let name = String::from_utf16(&info.szDevice[..len]).ok()?;
            (!name.is_empty()).then_some((name, screen))
        }
        fn place(&mut self, item: &Child, point: Point) -> bool {
            let pidl = item.0.cast_const();
            let p = POINT {
                x: point[0],
                y: point[1],
            };
            // SAFETY: one live PIDL and exactly one POINT, borrowed synchronously.
            // SVSI_POSITIONITEM alone neither edits the label nor requests focus.
            unsafe {
                self.view
                    .SelectAndPositionItems(1, &pidl, Some(&p), SVSI_POSITIONITEM.0 as u32)
                    .is_ok()
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::cell::Cell;

    const A: &str = r"C:\Me\Desktop\План";
    const LINK: &str = r"C:\Me\Desktop\План.lnk";
    const PUBLIC: &str = r"C:\Public\Desktop\План.lnk";
    const DEST: &str = r"C:\Sorted";

    #[derive(Default)]
    struct Model {
        icons: HashMap<PathBuf, Point>,
        automatic: bool,
        disconnected: bool,
        changed: bool,
        delay: Cell<usize>,
        writes: usize,
        ignore_write: bool,
        auto_after_lookup: bool,
        looked_up: Cell<bool>,
        drag: std::rc::Rc<Cell<bool>>,
    }

    impl View for Model {
        type Item = PathBuf;
        fn manual(&self) -> bool {
            !(self.automatic || (self.auto_after_lookup && self.looked_up.get()))
        }
        fn items(&self, wanted: &HashSet<&Path>) -> HashMap<PathBuf, PathBuf> {
            if self.delay.get() != 0 {
                self.delay.set(self.delay.get() - 1);
                return HashMap::new();
            }
            self.icons
                .keys()
                .filter(|p| wanted.contains(p.as_path()))
                .map(|p| (p.clone(), p.clone()))
                .collect()
        }
        fn position(&self, item: &PathBuf) -> Option<Point> {
            self.looked_up.set(true);
            if self.drag.get() {
                return Some([52, 13]);
            }
            self.icons.get(item).copied()
        }
        fn display(&self, p: Point) -> Option<Display> {
            if self.disconnected && p[0] >= 1000 {
                return None;
            }
            Some((
                if self.changed {
                    "replacement"
                } else {
                    "monitor"
                }
                .to_owned(),
                p,
            ))
        }
        fn place(&mut self, item: &PathBuf, p: Point) -> bool {
            self.writes += 1;
            if !self.ignore_write {
                self.icons.insert(item.clone(), p);
            }
            true
        }
    }

    fn roots() -> Vec<PathBuf> {
        vec![r"C:\Me\Desktop".into(), r"C:\Public\Desktop".into()]
    }
    fn stamp(index: u64) -> Stamp {
        serde_json::from_value(serde_json::json!({
            "volume":1, "index":index, "created":2, "modified":3, "size":4
        }))
        .unwrap()
    }
    fn plan(path: &str, mode: Mode) -> Planned {
        Planned {
            mode,
            source: path.into(),
            folder: DEST.into(),
            before: stamp(1),
            output: None,
            size: 4,
            modified: 3,
        }
    }
    fn model() -> Model {
        Model {
            icons: [
                (A.into(), [15, 3]),
                (LINK.into(), [1200, 4]),
                (PUBLIC.into(), [5, 7]),
            ]
            .into(),
            ..Default::default()
        }
    }
    fn single() -> Saved {
        capture_in(&model(), &roots(), &[plan(LINK, Mode::Move)], 7)
            .pop()
            .unwrap()
    }

    #[test]
    fn exact_paths_separate_same_stem_link_and_public_desktop() {
        let mut plan = [
            plan(A, Mode::Move),
            plan(LINK, Mode::Move),
            plan(PUBLIC, Mode::Move),
        ];
        plan[2].folder = r"C:\PublicSorted".into();
        let mut v = model();
        let captures = capture_in(&v, &roots(), &plan, 7);
        assert_eq!(captures.len(), 3);
        let mut entries = Vec::new();
        let outputs: Vec<_> = plan
            .iter()
            .map(|p| p.folder.join(p.source.file_name().unwrap()))
            .collect();
        merge(
            &mut entries,
            captures,
            plan.iter()
                .zip(&outputs)
                .map(|(p, o)| (p.source.as_path(), o.as_path())),
            8,
        );
        let bytes = serde_json::to_vec(&entries).unwrap();
        let mut reloaded = serde_json::from_slice(&bytes).unwrap();
        let original = Path::new(LINK);
        let saved = take_return(&mut reloaded, original, &outputs[1], original, 9).unwrap();
        v.icons.insert(original.into(), [80, 80]);
        assert!(place_return(
            &mut v,
            &roots(),
            &saved,
            || Some(stamp(1)),
            |_| panic!()
        ));
        assert_eq!(v.icons[original], [1200, 4]);
        assert_eq!(v.icons[Path::new(A)], [15, 3]);
        assert_eq!(v.icons[Path::new(PUBLIC)], [5, 7]);
        assert_eq!(v.writes, 1);
        assert_eq!(reloaded.len(), 2);
        assert!(take_return(&mut reloaded, original, &outputs[1], original, 9).is_none());
    }

    #[test]
    fn copies_links_archives_subfolders_and_desktop_to_desktop_do_not_capture() {
        let mut v = model();
        for mode in [Mode::Copy, Mode::Link, Mode::Archive] {
            assert!(capture_in(&v, &roots(), &[plan(LINK, mode)], 0).is_empty());
        }
        let nested = r"C:\Me\Desktop\Docs\Дело.pdf";
        v.icons.insert(nested.into(), [41, 92]);
        let mut direct = plan(LINK, Mode::Move);
        direct.folder = roots()[1].clone();
        assert!(capture_in(&v, &roots(), &[direct, plan(nested, Mode::Move)], 0).is_empty());
        assert!(capture(&[plan(LINK, Mode::Move)]).is_empty());
    }

    #[test]
    fn only_successful_moves_commit_and_conflicts_do_not_claim_a_slot() {
        let captured = capture_in(
            &model(),
            &roots(),
            &[plan(LINK, Mode::Move), plan(A, Mode::Move)],
            7,
        );
        let mut entries = Vec::new();
        let original = Path::new(LINK);
        let output = Path::new(r"C:\Sorted\План.lnk");
        merge(&mut entries, captured, [(original, output)], 8);
        assert_eq!(entries.len(), 1);
        for (source, out, returned) in [
            (original, output, Path::new(r"C:\Me\Desktop\План (2).lnk")),
            (original, output, Path::new(PUBLIC)),
            (original, Path::new(r"C:\Other\План.lnk"), original),
            (Path::new(A), output, original),
        ] {
            assert!(take_return(&mut entries, source, out, returned, 9).is_none());
        }
        assert_eq!(entries.len(), 1);
    }

    #[test]
    fn never_write_with_auto_arrange_or_missing_or_changed_screen() {
        let saved = single();
        for mut view in [
            Model {
                automatic: true,
                ..model()
            },
            Model {
                disconnected: true,
                ..model()
            },
            Model {
                changed: true,
                ..model()
            },
        ] {
            view.icons.insert(LINK.into(), [80, 80]);
            assert!(!place_return(
                &mut view,
                &roots(),
                &saved,
                || Some(stamp(1)),
                |_| panic!()
            ));
            assert_eq!(view.writes, 0);
        }
        assert!(
            capture_in(
                &Model {
                    automatic: true,
                    ..model()
                },
                &roots(),
                &[plan(A, Mode::Move)],
                0
            )
            .is_empty()
        );
    }

    #[test]
    fn delayed_icon_uses_fresh_identity_and_bounded_retries() {
        let saved = single();
        let mut v = model();
        v.icons.insert(LINK.into(), [80, 80]);
        v.delay.set(2);
        let mut waits = 0;
        assert!(place_return(
            &mut v,
            &roots(),
            &saved,
            || Some(stamp(1)),
            |_| waits += 1
        ));
        assert_eq!((waits, v.writes), (2, 1));
        v.icons.remove(Path::new(LINK));
        waits = 0;
        assert!(!place_return(
            &mut v,
            &roots(),
            &saved,
            || Some(stamp(1)),
            |_| waits += 1
        ));
        assert_eq!((waits, v.writes), (5, 1));
    }

    #[test]
    fn replaced_file_and_changed_desktop_are_ignored() {
        let saved = single();
        let mut v = model();
        v.icons.insert(LINK.into(), [80, 80]);
        assert!(!place_return(
            &mut v,
            &roots(),
            &saved,
            || Some(stamp(2)),
            |_| panic!()
        ));
        assert!(!place_return(
            &mut v,
            &roots(),
            &saved,
            || None,
            |_| panic!()
        ));
        assert!(!place_return(
            &mut v,
            &[r"C:\Other".into()],
            &saved,
            || Some(stamp(1)),
            |_| panic!()
        ));
        assert_eq!(v.writes, 0);
    }

    #[test]
    fn unchanged_slot_needs_no_write_and_ignored_com_request_is_not_success() {
        let saved = single();
        let mut v = model();
        assert!(place_return(
            &mut v,
            &roots(),
            &saved,
            || Some(stamp(1)),
            |_| panic!()
        ));
        assert_eq!(v.writes, 0);
        v.ignore_write = true;
        v.icons.insert(LINK.into(), [80, 80]);
        assert!(!place_return(
            &mut v,
            &roots(),
            &saved,
            || Some(stamp(1)),
            |_| panic!()
        ));
        assert_eq!(v.writes, 1);
    }

    #[test]
    fn journal_expires_and_caps_entries_and_clears_a_reused_destination() {
        let saved = single();
        let mut entries = vec![saved.clone()];
        assert!(
            take_return(
                &mut entries,
                &saved.source,
                &saved.output,
                &saved.source,
                7 + 30 * 86400 + 1
            )
            .is_none()
        );
        assert!(entries.is_empty());
        entries.push(saved.clone());
        merge(
            &mut entries,
            vec![],
            [(saved.source.as_path(), saved.output.as_path())],
            9,
        );
        assert!(entries.is_empty());
        let captures: Vec<_> = (0..520)
            .map(|i| Saved {
                output: Path::new(DEST).join(i.to_string()),
                ..saved.clone()
            })
            .collect();
        merge(
            &mut entries,
            captures.clone(),
            captures
                .iter()
                .map(|s| (s.source.as_path(), s.output.as_path())),
            10,
        );
        assert_eq!(entries.len(), 512);
        assert_eq!(
            entries.last().unwrap().output,
            captures.last().unwrap().output
        );
    }

    #[test]
    fn boundaries_exclude_right_bottom_and_gaps() {
        let rect = [-500, -200, 0, 300];
        assert!(inside([-500, -200], rect));
        assert!(inside([-1, 299], rect));
        assert!(!inside([0, 299], rect));
        assert!(!inside([-200, 300], rect));
        assert!(!inside([i32::MAX, i32::MIN], rect));
    }

    #[test]
    fn a_user_drag_during_the_final_checks_wins_over_an_old_slot() {
        let mut v = model();
        let drag = v.drag.clone();
        v.icons.insert(LINK.into(), [80, 80]);
        assert!(!place_return(
            &mut v,
            &roots(),
            &single(),
            || {
                // The position changed while the file identity was being verified.
                drag.set(true);
                Some(stamp(1))
            },
            |_| panic!()
        ));
        assert_eq!(v.writes, 0);
    }

    #[test]
    fn unc_and_device_namespaces_are_not_local_desktop_roots() {
        for root in [
            r"\\server\share\Desktop",
            r"\\?\UNC\server\share\Desktop",
            r"\\.\share\Desktop",
        ] {
            let root = PathBuf::from(root);
            assert!(!direct(&root.join("example.lnk"), &[root]));
        }
        assert!(direct(Path::new(LINK), &roots()));
    }

    #[test]
    fn auto_arrange_enabled_during_lookup_blocks_the_write() {
        let mut v = model();
        v.icons.insert(LINK.into(), [80, 80]);
        v.auto_after_lookup = true;
        assert!(!place_return(
            &mut v,
            &roots(),
            &single(),
            || Some(stamp(1)),
            |_| panic!()
        ));
        assert_eq!(v.writes, 0);
    }

    #[test]
    fn crash_after_partial_move_recovers_only_verified_coordinates_and_only_once() {
        let rows = [plan(LINK, Mode::Move), plan(A, Mode::Move)];
        let captured = capture_in(&model(), &roots(), &rows, 7);
        let mut ledger = Vec::new();
        checkpoint(&mut ledger, &captured, 7);
        // Process dies after the first rename. The snapshot survives only via the private journal.
        let bytes = serde_json::to_vec(&ledger).unwrap();
        let mut after: Vec<Saved> = serde_json::from_slice(&bytes).unwrap();
        assert_eq!(after.iter().filter(|s| s.pending).count(), 2);
        let src = Path::new(LINK);
        let dst = Path::new(r"C:\Sorted\План.lnk");
        let mut view = model();
        view.icons.insert(src.to_owned(), [10, 20]);
        assert!(reconcile(&mut after, &rows, [(src, dst)], 8));
        assert_eq!(after.len(), 1);
        assert!(!after[0].pending);
        assert_eq!(view.writes, 0);
        // A second crash after the icon commit but before clearing the file plan.
        assert!(!reconcile(&mut after, &rows, [(src, dst)], 9));
        let saved = take_return(&mut after, src, dst, src, 10).unwrap();
        assert!(place_return(
            &mut view,
            &roots(),
            &saved,
            || Some(stamp(1)),
            |_| panic!()
        ));
        assert_eq!(view.icons[src], [1200, 4]);
        assert_eq!(view.writes, 1);
        assert!(!reconcile(&mut after, &rows, [(src, dst)], 11));
        assert!(after.is_empty());
    }

    #[test]
    fn cancelled_move_releases_the_checkpoint_without_replacing_an_older_receipt() {
        let old = Saved {
            point: [13, 6],
            ..single()
        };
        let mut entries = vec![old];
        checkpoint(&mut entries, &[single()], 7);
        assert_eq!(entries.len(), 2);
        let rows = [plan(LINK, Mode::Move)];
        assert!(reconcile(&mut entries, &rows, [], 8));
        assert_eq!(entries.len(), 1);
        assert_eq!(entries[0].point, [13, 6]);
        assert!(!entries[0].pending);
    }

    #[test]
    fn wrong_stamp_unrelated_plan_and_copy_never_publish_pending_coordinates() {
        let saved = single();
        let mut replaced = plan(LINK, Mode::Move);
        replaced.before = stamp(9);
        for row in [replaced, plan(LINK, Mode::Copy), plan(A, Mode::Move)] {
            let mut entries = vec![];
            checkpoint(&mut entries, std::slice::from_ref(&saved), 7);
            reconcile(
                &mut entries,
                &[row],
                [(saved.source.as_path(), saved.output.as_path())],
                8,
            );
            assert!(entries.iter().all(|s| s.pending));
        }
    }

    #[test]
    fn legacy_committed_icons_survive_replay_but_expired_checkpoints_do_not() {
        let saved = single();
        let mut legacy = serde_json::to_value(&saved).unwrap();
        legacy.as_object_mut().unwrap().remove("pending");
        let mut entries: Vec<Saved> = vec![serde_json::from_value(legacy).unwrap()];
        let rows = [plan(LINK, Mode::Move)];
        let completed = [(saved.source.as_path(), saved.output.as_path())];
        assert!(!reconcile(&mut entries, &rows, completed, 9));
        assert_eq!(entries.len(), 1);
        entries.clear();
        checkpoint(&mut entries, std::slice::from_ref(&saved), 7);
        assert!(reconcile(&mut entries, &rows, completed, 7 + TTL + 1));
        assert!(entries.is_empty());
    }

    #[test]
    fn provisional_slots_are_private_and_a_large_partial_batch_keeps_its_first_move() {
        let saved = single();
        let mut entries = vec![];
        for _ in 0..2 {
            checkpoint(&mut entries, std::slice::from_ref(&saved), 7);
        }
        assert_eq!(entries.len(), 1);
        assert!(
            take_return(&mut entries, &saved.source, &saved.output, &saved.source, 7).is_none()
        );
        let snapshots: Vec<_> = (0..530)
            .map(|n| Saved {
                source: Path::new(r"C:\Me\Desktop").join(n.to_string()),
                output: Path::new(DEST).join(n.to_string()),
                ..saved.clone()
            })
            .collect();
        checkpoint(&mut entries, &snapshots, 7);
        assert_eq!(
            entries.last().unwrap().source,
            snapshots.last().unwrap().source
        );
        // With a large batch, a crash can leave just its very first item moved.
        // Apply retention to successful moves, never to the tail of the plan.
        let first = &snapshots[0];
        let row = plan(first.source.to_str().unwrap(), Mode::Move);
        assert!(reconcile(
            &mut entries,
            &[row],
            [(first.source.as_path(), first.output.as_path())],
            9
        ));
        assert_eq!(entries.len(), 1);
        assert_eq!(entries[0].source, first.source);
    }

    #[test]
    fn normal_completion_discards_pending_hints_even_if_no_item_moved() {
        let saved = single();
        let mut entries = vec![];
        checkpoint(&mut entries, std::slice::from_ref(&saved), 7);
        merge(&mut entries, vec![saved.clone()], [], 8);
        assert!(entries.is_empty());
        checkpoint(&mut entries, std::slice::from_ref(&saved), 9);
        merge(
            &mut entries,
            vec![saved.clone()],
            [(saved.source.as_path(), saved.output.as_path())],
            10,
        );
        assert_eq!(entries.len(), 1);
        assert!(!entries[0].pending);
    }
}
