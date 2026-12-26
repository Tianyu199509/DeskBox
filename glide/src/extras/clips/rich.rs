//! Preserve RTF bytes with a text fallback. No RTF object is activated here.
use super::*;
use windows::Win32::{
    Foundation::{GlobalFree, HANDLE, HGLOBAL, HWND},
    System::{DataExchange::*, Memory::*},
};

const MAX: usize = 256 * 1024;
pub(super) fn valid(data: &[u8]) -> bool {
    data.starts_with(br"{\rtf") && data.len() <= MAX
}
struct Lock;
impl Drop for Lock {
    fn drop(&mut self) {
        unsafe {
            let _ = CloseClipboard();
        }
    }
}

pub(super) fn read() -> Option<Vec<u8>> {
    if isolated() {
        return None;
    }
    // SAFETY: the clipboard stays open while its movable buffer is locked;
    // bytes are copied before unlocking. Ownership remains with Windows.
    unsafe {
        let format = RegisterClipboardFormatW(w!("Rich Text Format"));
        if format == 0 || IsClipboardFormatAvailable(format).is_err() {
            return None;
        }
        OpenClipboard(None).ok()?;
        let _lock = Lock;
        let h = HGLOBAL(GetClipboardData(format).ok()?.0);
        let len = GlobalSize(h);
        if !(6..=MAX + 1).contains(&len) {
            return None;
        }
        let ptr = GlobalLock(h).cast::<u8>();
        if ptr.is_null() {
            return None;
        }
        let mut data = std::slice::from_raw_parts(ptr, len).to_vec();
        let _ = GlobalUnlock(h);
        while data.last() == Some(&0) {
            data.pop();
        }
        valid(&data).then_some(data)
    }
}
struct Block(HGLOBAL);
impl Drop for Block {
    fn drop(&mut self) {
        unsafe {
            let _ = GlobalFree(Some(self.0));
        }
    }
}
impl Block {
    fn copy(data: &[u8]) -> Option<Self> {
        // SAFETY: destination is sized to the source plus a zero terminator.
        unsafe {
            let memory = Self(GlobalAlloc(GMEM_MOVEABLE | GMEM_ZEROINIT, data.len() + 2).ok()?);
            let ptr = GlobalLock(memory.0).cast::<u8>();
            if ptr.is_null() {
                return None;
            }
            std::ptr::copy_nonoverlapping(data.as_ptr(), ptr, data.len());
            let _ = GlobalUnlock(memory.0);
            Some(memory)
        }
    }
    fn give(self, id: u32) -> Option<()> {
        // Windows owns the block only on successful transfer.
        unsafe {
            SetClipboardData(id, Some(HANDLE(self.0.0))).ok()?;
        }
        std::mem::forget(self);
        Some(())
    }
}
pub(super) fn write(text: &str, bytes: &[u8]) -> Option<()> {
    if isolated() || !valid(bytes) {
        return None;
    }
    let plain = Block::copy(
        &text
            .encode_utf16()
            .flat_map(u16::to_le_bytes)
            .collect::<Vec<_>>(),
    )?;
    let rich = Block::copy(bytes)?;
    let marker = Block::copy(&[0; 4])?;
    // SAFETY: use a window of this thread, not another program's foreground
    // window. Prepare all allocations before opening the clipboard.
    unsafe {
        let hwnd = HWND(windows_sys::Win32::UI::Input::KeyboardAndMouse::GetActiveWindow());
        if hwnd.is_invalid() {
            return None;
        }
        let rtf = RegisterClipboardFormatW(w!("Rich Text Format"));
        let privacy = RegisterClipboardFormatW(w!("ExcludeClipboardContentFromMonitorProcessing"));
        if rtf == 0 || privacy == 0 {
            return None;
        }
        OpenClipboard(Some(hwnd)).ok()?;
        let _lock = Lock;
        EmptyClipboard().ok()?;
        marker.give(privacy)?;
        plain.give(13)?;
        rich.give(rtf)
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn rtf_bounds_and_isolation() {
        let content = br"{\rtf1\ansi Test}";
        assert!(valid(content));
        assert!(!valid(b"text"));
        assert!(!valid(&[content.as_slice(), &vec![4; MAX]].concat()));
        assert!(read().is_none());
        assert!(write("Test", content).is_none());
    }
}
