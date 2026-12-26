//! Serialize TYMED_ISTORAGE (e.g. an Outlook message) into a compound file.
//! Bound the backing store during CopyTo, before allocations can exceed quota.
use std::{ffi::c_void, io::Write};
use windows::{
    Win32::{
        Foundation::STG_E_MEDIUMFULL,
        System::Com::{
            STATFLAG_NONAME, STATSTG, STGM_CREATE, STGM_READWRITE, STGM_SHARE_EXCLUSIVE,
            StructuredStorage::{
                CreateILockBytesOnHGlobal, ILockBytes, ILockBytes_Impl, IStorage,
                StgCreateDocfileOnILockBytes,
            },
        },
    },
    core::{Result, implement},
};

#[implement(ILockBytes)]
struct Limited {
    backing: ILockBytes,
    limit: u64,
}

impl Limited_Impl {
    fn check(&self, offset: u64, n: u32) -> Result<()> {
        if offset > self.limit || u64::from(n) > self.limit - offset {
            return Err(STG_E_MEDIUMFULL.into());
        }
        Ok(())
    }
}

// SAFETY: every operation is forwarded to a private HGLOBAL-backed ILockBytes.
// Buffers belong to the structured-storage library and are used synchronously.
// OLE's native in-memory implementation supplies the locking semantics.
#[allow(non_snake_case)]
impl ILockBytes_Impl for Limited_Impl {
    fn ReadAt(&self, offset: u64, data: *mut c_void, n: u32, read: *mut u32) -> Result<()> {
        unsafe { self.backing.ReadAt(offset, data, n, Some(read)) }
    }
    fn WriteAt(&self, offset: u64, data: *const c_void, n: u32, written: *mut u32) -> Result<()> {
        self.check(offset, n)?;
        unsafe { self.backing.WriteAt(offset, data, n, Some(written)) }
    }
    fn SetSize(&self, size: u64) -> Result<()> {
        self.check(size, 0)?;
        unsafe { self.backing.SetSize(size) }
    }
    fn Flush(&self) -> Result<()> {
        unsafe { self.backing.Flush() }
    }
    fn LockRegion(&self, offset: u64, n: u64, kind: u32) -> Result<()> {
        unsafe { self.backing.LockRegion(offset, n, kind) }
    }
    fn UnlockRegion(&self, offset: u64, n: u64, kind: u32) -> Result<()> {
        unsafe { self.backing.UnlockRegion(offset, n, kind) }
    }
    fn Stat(&self, stat: *mut STATSTG, flags: u32) -> Result<()> {
        unsafe { self.backing.Stat(stat, flags) }
    }
}

fn serialize(storage: &IStorage, limit: u64) -> Result<(ILockBytes, u64)> {
    // SAFETY: the source and all destination interfaces live on this OLE
    // apartment and are released before leaving the worker. No object activation.
    unsafe {
        let bytes: ILockBytes = Limited {
            backing: CreateILockBytesOnHGlobal(None, true)?,
            limit,
        }
        .into();
        let output = StgCreateDocfileOnILockBytes(
            &bytes,
            STGM_CREATE | STGM_READWRITE | STGM_SHARE_EXCLUSIVE,
            0,
        )?;
        let mut meta = STATSTG::default();
        storage.Stat(&mut meta, STATFLAG_NONAME.0 as u32)?;
        output.SetClass(&meta.clsid)?;
        storage.CopyTo(None, None, &output)?;
        output.Commit(0)?;
        drop(output);
        let mut info = STATSTG::default();
        bytes.Stat(&mut info, STATFLAG_NONAME.0 as u32)?;
        if info.cbSize > limit {
            return Err(STG_E_MEDIUMFULL.into());
        }
        Ok((bytes, info.cbSize))
    }
}

pub(super) fn write(
    storage: &IStorage,
    limit: u64,
    writer: &mut impl Write,
) -> std::result::Result<u64, String> {
    let (bytes, length) = serialize(storage, limit)
        .map_err(|e| format!("Не удалось сохранить составное вложение в пределах лимита. {e}"))?;
    let mut buffer = vec![0u8; 65536];
    let mut at = 0;
    while at < length {
        let mut read = 0;
        let n = (length - at).min(buffer.len() as u64) as u32;
        unsafe { bytes.ReadAt(at, buffer.as_mut_ptr().cast(), n, Some(&mut read)) }
            .map_err(|e| e.to_string())?;
        if read != n {
            return Err("Поток составного файла оборвался".into());
        }
        writer
            .write_all(&buffer[..n as usize])
            .map_err(|e| e.to_string())?;
        at += u64::from(n);
    }
    Ok(length)
}

#[cfg(test)]
mod tests {
    use super::*;
    use windows::{
        Win32::System::{
            Com::{STGM_READ, StructuredStorage::StgOpenStorageOnILockBytes},
            Ole::{OleInitialize, OleUninitialize},
        },
        core::w,
    };
    #[test]
    fn compound_message_preserves_child_streams_and_limits_allocation() {
        // In-memory synthetic storage only. Never touch the clipboard.
        unsafe {
            OleInitialize(None).unwrap();
            {
                let source = CreateILockBytesOnHGlobal(None, true).unwrap();
                let mode = STGM_CREATE | STGM_SHARE_EXCLUSIVE | STGM_READWRITE;
                let doc = StgCreateDocfileOnILockBytes(&source, mode, 0).unwrap();
                let data = b"attachment test";
                let group = doc.CreateStorage(w!("Attachment"), mode, 0, 0).unwrap();
                let stream = group.CreateStream(w!("message"), mode, 0, 0).unwrap();
                stream
                    .Write(data.as_ptr().cast(), data.len() as u32, None)
                    .ok()
                    .unwrap();
                drop(stream);
                group.Commit(0).unwrap();
                drop(group);
                doc.Commit(0).unwrap();
                assert!(serialize(&doc, 100).is_err());
                let (output, size) = serialize(&doc, 1 << 20).unwrap();
                assert!(size > 512);
                let mut result = Vec::new();
                assert_eq!(write(&doc, 1 << 20, &mut result).unwrap(), size);
                assert_eq!(
                    &result[..8],
                    &[0xd0, 0xcf, 0x11, 0xe0, 0xa1, 0xb1, 0x1a, 0xe1]
                );
                let mode = STGM_READ | STGM_SHARE_EXCLUSIVE;
                let copied = StgOpenStorageOnILockBytes(&output, None, mode, None, None).unwrap();
                let group = copied
                    .OpenStorage(w!("Attachment"), None, mode, std::ptr::null(), 0)
                    .unwrap();
                let stream = group.OpenStream(w!("message"), None, mode, 0).unwrap();
                let mut text = vec![0u8; data.len()];
                stream
                    .Read(text.as_mut_ptr().cast(), text.len() as u32, None)
                    .ok()
                    .unwrap();
                assert_eq!(text, data);
            }
            OleUninitialize();
        }
    }
}
