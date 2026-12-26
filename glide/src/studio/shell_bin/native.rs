// SPDX-License-Identifier: GPL-3.0-only
//! Native, thread-confined adapter. Never invoke a verb, a file, or a delete
//! operation. Never find a recycled item by name or by enumerating the bin.
use super::super::{
    native_bin::WindowsBin,
    recycle::{Adapter, Error},
};
use super::{
    Failure, Identity, Provider, binding, dos_path,
    files::{Lease, Parents, still_same},
};
use std::{fs::File, path::Path, rc::Rc};
use windows::{
    Win32::{
        Foundation::PROPERTYKEY,
        System::{
            Com::CoTaskMemFree,
            Ole::{OleInitialize, OleUninitialize},
        },
        UI::Shell::{
            BHID_Transfer, FOLDERID_RecycleBinFolder, IShellItem, IShellItem2, ITransferSource,
            KF_FLAG_DEFAULT, PropertiesSystem::PSGetPropertyKeyFromName,
            SHCreateItemFromParsingName, SHGetIDListFromObject, SHGetKnownFolderItem,
            SHOpenFolderAndSelectItems, SICHINT_CANONICAL, SIGDN_FILESYSPATH, SIGDN_NORMALDISPLAY,
            TSF_FAIL_EXIST,
        },
    },
    core::{HSTRING, Interface, PCWSTR, PWSTR, w},
};

type Result<T> = std::result::Result<T, Failure>;
const BLOCK: Failure = Failure::Blocked;
const FAILED: Failure = Failure::Failed;
const FLAGS: u32 = TSF_FAIL_EXIST.0 as u32;

struct Apartment;
impl Drop for Apartment {
    fn drop(&mut self) {
        // SAFETY: exactly balances successful initialization on this worker.
        unsafe { OleUninitialize() }
    }
}
pub(in crate::studio) struct Native {
    apartment: Rc<Apartment>,
    count: WindowsBin,
}
pub(in crate::studio) struct Object {
    item: IShellItem,
    file: File,
    // COM references must be released before the worker uninitializes OLE.
    _apartment: Rc<Apartment>,
}
impl Native {
    pub(in crate::studio) fn new() -> std::result::Result<Self, Error> {
        if cfg!(test) || crate::testing() {
            return Err(Error::Access);
        }
        // SAFETY: called once on the new worker, which exclusively owns all
        // COM objects. Rc makes the apartment and the receipt thread-affine.
        unsafe { OleInitialize(None) }.map_err(|_| Error::Unavailable)?;
        Ok(Self {
            apartment: Rc::new(Apartment),
            count: WindowsBin::default(),
        })
    }
}

// Shell returns task-allocator strings, including for GetString.
fn owned(p: PWSTR) -> Result<String> {
    if p.is_null() {
        return Err(BLOCK);
    }
    // SAFETY: the two callers pass ownership of a NUL-terminated Shell string.
    let text = unsafe { p.to_string() };
    unsafe { CoTaskMemFree(Some(p.0.cast())) };
    text.map_err(|_| BLOCK)
}
fn display(item: &IShellItem) -> Result<String> {
    owned(unsafe { item.GetDisplayName(SIGDN_FILESYSPATH) }.map_err(|_| BLOCK)?)
}
fn property(item: &IShellItem, name: PCWSTR) -> Result<String> {
    let item: IShellItem2 = item.cast().map_err(|_| BLOCK)?;
    let mut key = PROPERTYKEY::default();
    // SAFETY: name is a static UTF-16 literal and key is valid for both calls.
    unsafe { PSGetPropertyKeyFromName(name, &mut key) }.map_err(|_| BLOCK)?;
    owned(unsafe { item.GetString(&key) }.map_err(|_| BLOCK)?)
}
fn shell_item(path: &str) -> Result<IShellItem> {
    // Only canonical local NTFS names checked by the lease are parsed.
    let item: IShellItem =
        unsafe { SHCreateItemFromParsingName(&HSTRING::from(path), None) }.map_err(|_| BLOCK)?;
    if dos_path(&display(&item)?) != path {
        return Err(BLOCK);
    }
    Ok(item)
}
fn bin() -> Result<IShellItem> {
    // The destination is fixed by the host, never received from a widget.
    unsafe { SHGetKnownFolderItem(&FOLDERID_RecycleBinFolder, KF_FLAG_DEFAULT, None) }
        .map_err(|_| BLOCK)
}
fn transfer(folder: &IShellItem) -> Result<ITransferSource> {
    unsafe { folder.BindToHandler(None, &BHID_Transfer) }.map_err(|_| BLOCK)
}
fn in_bin(item: &IShellItem) -> Result<()> {
    let parent = unsafe { item.GetParent() }.map_err(|_| BLOCK)?;
    let root = bin()?;
    if unsafe { parent.Compare(&root, SICHINT_CANONICAL.0 as u32) }.map_err(|_| BLOCK)? != 0 {
        return Err(BLOCK);
    }
    Ok(())
}
// Require both providers before offering the operation, then repeat this
// preflight under the fresh lease immediately before the confirmed call.
fn route(path: &str) -> Result<(IShellItem, ITransferSource, IShellItem)> {
    let (folder, _) = path.rsplit_once('\\').ok_or(BLOCK)?;
    let source = shell_item(path)?;
    let parent = unsafe { source.GetParent() }.map_err(|_| BLOCK)?;
    if dos_path(&display(&parent)?) != folder {
        return Err(BLOCK);
    }
    let from = transfer(&parent)?;
    let to = bin()?;
    let _return_provider = transfer(&to)?;
    Ok((source, from, to))
}
impl Provider for Native {
    fn can_recycle(&mut self, path: &str, id: Identity) -> bool {
        let Ok((current, lease)) = self.lock(path) else {
            return false;
        };
        current == id && lease.private() && route(path).is_ok() && lease.current(path, id).is_ok()
    }
    type Lease = Lease;
    type Item = Object;
    fn count(&mut self) -> Option<i64> {
        self.count.count()
    }
    fn lock(&mut self, path: &str) -> Result<(Identity, Lease)> {
        Lease::lock(path, true)
    }
    fn recycle(&mut self, path: &str, id: Identity, lease: Lease) -> Result<Object> {
        if !lease.private() {
            return Err(BLOCK);
        }
        let (source, from, to) = route(path)?;
        let file = lease.witness(path, id)?;
        lease.current(path, id)?;
        // RecycleItem is a distinct operation from RemoveItem. No "delete if
        // recycle fails", overwrite, auto-rename or copy/delete fallback flag.
        let item = unsafe { from.RecycleItem(&source, &to, FLAGS) }.map_err(|_| FAILED)?;
        Ok(Object {
            item,
            file,
            _apartment: self.apartment.clone(),
        })
    }
    fn verify(&mut self, path: &str, id: Identity, obj: &Object) -> Result<()> {
        let _parents = Parents::vacant(path, id)?;
        in_bin(&obj.item)?;
        let original = property(&obj.item, w!("System.Recycle.DeletedFrom"))?;
        let name = property(&obj.item, w!("System.FileName"))?;
        let shell = display(&obj.item)?;
        let held = still_same(&obj.file, id)?;
        if !binding(path, &held, &shell, &original, &name) {
            // Some providers report a generated filesystem name. Accept
            // only a complete original display name, never infer extensions.
            let name =
                owned(unsafe { obj.item.GetDisplayName(SIGDN_NORMALDISPLAY) }.map_err(|_| BLOCK)?)?;
            if !binding(path, &held, &shell, &original, &name) {
                return Err(BLOCK);
            }
        }
        Ok(())
    }
    fn return_item(&mut self, path: &str, id: Identity, obj: &Object) -> Result<()> {
        let (parent, leaf) = path.rsplit_once('\\').ok_or(BLOCK)?;
        let _parents = Parents::vacant(path, id)?;
        let dest = shell_item(parent)?;
        let from = transfer(&bin()?)?;
        self.verify(path, id, obj)?;
        // Move only the object returned by RecycleItem back to the original
        // folder. The flags require an error on a concurrent name collision.
        let item = unsafe { from.MoveItem(&obj.item, &dest, &HSTRING::from(leaf), FLAGS) }
            .map_err(|_| FAILED)?;
        if dos_path(&display(&item).map_err(|_| FAILED)?) != path
            || still_same(&obj.file, id).map_err(|_| FAILED)? != path
        {
            return Err(FAILED);
        }
        Ok(())
    }
    fn reveal_source(&mut self, path: &str, id: Identity) -> Result<()> {
        let (current, lease) = self.lock(path)?;
        if current != id {
            return Err(BLOCK);
        }
        crate::shell::open(Path::new("shell:RecycleBinFolder")).map_err(|_| FAILED)?;
        lease.current(path, id)?;
        crate::shell::reveal(Path::new(path)).map_err(|_| FAILED)
    }
    fn reveal_item(&mut self, path: &str, id: Identity, obj: &Object) -> Result<()> {
        self.verify(path, id, obj)?;
        // SAFETY: select the full PIDL in its own virtual parent. Never invoke
        // the default verb, a shortcut or any file in the Recycle Bin.
        let pidl = unsafe { SHGetIDListFromObject(&obj.item) }.map_err(|_| BLOCK)?;
        if pidl.is_null() {
            return Err(BLOCK);
        }
        let res = unsafe { SHOpenFolderAndSelectItems(pidl, None, 0) };
        unsafe { CoTaskMemFree(Some(pidl.cast())) };
        res.map_err(|_| FAILED)
    }
}
