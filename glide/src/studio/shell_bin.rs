// SPDX-License-Identifier: GPL-3.0-only
//! The only mutation verbs in this adapter are recycle and return.
//! A receipt owns the returned Shell object and the original file handle.
use super::recycle::{Adapter, Failure};
mod access;
mod files;
mod native;
pub(super) use native::Native;
#[cfg(test)]
mod tests;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) struct Identity {
    volume: u32,
    parent: u64,
    file: u64,
    created: u64,
    modified: u64,
    length: u64,
}
pub(super) struct Receipt<T> {
    path: String,
    original: Identity,
    object: T,
}
pub(super) struct Shell<S>(pub(super) S);
pub(super) trait Provider {
    fn can_recycle(&mut self, path: &str, id: Identity) -> bool;
    fn reveal_source(&mut self, path: &str, id: Identity) -> Result<(), Failure>;
    fn reveal_item(&mut self, path: &str, id: Identity, item: &Self::Item) -> Result<(), Failure>;
    type Lease;
    type Item;
    fn count(&mut self) -> Option<i64>;
    fn lock(&mut self, path: &str) -> Result<(Identity, Self::Lease), Failure>;
    fn recycle(
        &mut self,
        path: &str,
        id: Identity,
        lease: Self::Lease,
    ) -> Result<Self::Item, Failure>;
    fn verify(&mut self, path: &str, id: Identity, item: &Self::Item) -> Result<(), Failure>;
    fn return_item(&mut self, path: &str, id: Identity, item: &Self::Item) -> Result<(), Failure>;
}

impl<S: Provider> Adapter for Shell<S> {
    type Watch = ();
    type Identity = Identity;
    type Receipt = Receipt<S::Item>;
    fn watch(&mut self) -> Option<()> {
        Some(())
    }
    fn count(&mut self) -> Option<i64> {
        self.0.count()
    }
    fn can_recycle(&mut self, path: &str, id: &Identity) -> bool {
        self.0.can_recycle(path, *id)
    }
    fn inspect(&mut self, path: &str) -> Result<Identity, Failure> {
        self.0.lock(path).map(|p| p.0)
    }
    fn move_to_bin(&mut self, path: &str, expected: &Identity) -> Result<Self::Receipt, Failure> {
        let (original, lease) = self.0.lock(path)?;
        if original != *expected {
            return Err(Failure::Blocked);
        }
        let object = self.0.recycle(path, original, lease).map_err(dispatched)?;
        // A successful HRESULT alone is insufficient. Verify both ends and
        // never retry a mutation whose outcome is unknown.
        self.0
            .verify(path, original, &object)
            .map_err(|_| Failure::Unverified)?;
        Ok(Receipt {
            path: path.to_owned(),
            original,
            object,
        })
    }
    fn restore(&mut self, path: &str, receipt: &Self::Receipt) -> Result<(), Failure> {
        if receipt.path != path {
            return Err(Failure::Blocked);
        }
        self.0.verify(path, receipt.original, &receipt.object)?;
        self.0
            .return_item(path, receipt.original, &receipt.object)
            .map_err(dispatched)?;
        match self.inspect(path) {
            Ok(current) if current == receipt.original => Ok(()),
            _ => Err(Failure::Unverified),
        }
    }

    fn reveal_source(&mut self, path: &str, id: &Identity) -> Result<(), Failure> {
        if self.inspect(path)? != *id {
            return Err(Failure::Blocked);
        }
        self.0.reveal_source(path, *id)
    }
    fn reveal_receipt(&mut self, path: &str, r: &Self::Receipt) -> Result<(), Failure> {
        if r.path != path {
            return Err(Failure::Blocked);
        }
        self.0.verify(path, r.original, &r.object)?;
        self.0.reveal_item(path, r.original, &r.object)
    }
}

fn dispatched(err: Failure) -> Failure {
    match err {
        Failure::Blocked => Failure::Blocked,
        _ => Failure::Unverified,
    }
}
fn ordinary_volume(device: &str, fs: &str, kind: u32) -> bool {
    kind == 3 && fs.eq_ignore_ascii_case("NTFS") && local_device(device)
}
fn local_device(device: &str) -> bool {
    device
        .strip_prefix(r"\Device\HarddiskVolume")
        .is_some_and(|id| !id.is_empty() && id.bytes().all(|b| b.is_ascii_digit()))
}
fn valid_attributes(attributes: u32, links: u32, directory: bool) -> bool {
    const DIRECTORY: u32 = 0x10;
    use windows_sys::Win32::Storage::FileSystem::{
        FILE_ATTRIBUTE_ENCRYPTED, FILE_ATTRIBUTE_OFFLINE, FILE_ATTRIBUTE_READONLY,
        FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS, FILE_ATTRIBUTE_RECALL_ON_OPEN,
        FILE_ATTRIBUTE_REPARSE_POINT, FILE_ATTRIBUTE_SYSTEM,
    };
    const UNSAFE: u32 = FILE_ATTRIBUTE_REPARSE_POINT
        | FILE_ATTRIBUTE_OFFLINE
        | FILE_ATTRIBUTE_RECALL_ON_OPEN
        | FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS;
    const RESTRICTED: u32 =
        FILE_ATTRIBUTE_READONLY | FILE_ATTRIBUTE_SYSTEM | FILE_ATTRIBUTE_ENCRYPTED;
    attributes & UNSAFE == 0
        && (attributes & DIRECTORY != 0) == directory
        && (directory || (links == 1 && attributes & RESTRICTED == 0))
}
fn dos_path(path: &str) -> &str {
    path.strip_prefix(r"\\?\").unwrap_or(path)
}
fn binding(path: &str, file: &str, shell: &str, parent: &str, name: &str) -> bool {
    let Some((folder, leaf)) = path.rsplit_once('\\') else {
        return false;
    };
    let file = dos_path(file);
    let prefix = path.get(..3);
    !file.is_empty()
        && path != file
        && prefix.is_some()
        && prefix == file.get(..3)
        && file == dos_path(shell)
        && folder == dos_path(parent).trim_end_matches('\\')
        && name == leaf
}
