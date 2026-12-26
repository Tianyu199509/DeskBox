//! Local Everything IPC v2, adapted from DeskBox Platform/EverythingNativeMethods.cs
//! © 2026 Tianyu Zhu, GPL-3.0-only. Only the full name field is requested.
use std::{
    cell::RefCell,
    path::PathBuf,
    ptr::{null, null_mut},
    time::{Duration, Instant},
};
use windows_sys::{
    Win32::{
        Foundation::*,
        System::{DataExchange::COPYDATASTRUCT, LibraryLoader::GetModuleHandleW},
        UI::WindowsAndMessaging::*,
    },
    w,
};
const MAX: usize = 64;
const TOKEN: usize = 0x47524C;
thread_local! {static RESPONSE:RefCell<Option<Vec<u8>>>=const { RefCell::new(None) };}
fn parse(data: &[u8]) -> Option<Vec<PathBuf>> {
    let read = |i: usize| Some(u32::from_le_bytes(data.get(i..i + 4)?.try_into().ok()?) as usize);
    let n = read(4)?;
    if n > MAX || read(12)? != 4 || data.len() < 20 + 8 * n {
        return None;
    }
    let mut out = Vec::with_capacity(n);
    for i in 0..n {
        let offset = read(24 + 8 * i)?;
        if offset < 20 + 8 * n {
            return None;
        }
        let len = read(offset)?;
        if len > 32767 {
            return None;
        }
        let start = offset + 4;
        let bytes = data.get(start..start + 2 * len + 2)?;
        let mut units: Vec<_> = bytes
            .as_chunks::<2>()
            .0
            .iter()
            .copied()
            .map(u16::from_le_bytes)
            .collect();
        if units.pop() != Some(0) || units.contains(&0) {
            return None;
        }
        let path = PathBuf::from(String::from_utf16(&units).ok()?);
        if path.is_absolute() {
            out.push(path);
        }
    }
    Some(out)
}
unsafe extern "system" fn reply(hwnd: HWND, msg: u32, w: WPARAM, l: LPARAM) -> LRESULT {
    // WM_COPYDATA is copied and marshalled by Windows for the duration of the call.
    unsafe {
        if msg == WM_COPYDATA && l != 0 {
            let data = &*(l as *const COPYDATASTRUCT);
            if data.dwData == TOKEN
                && (20..=5_000_000).contains(&data.cbData)
                && !data.lpData.is_null()
            {
                let bytes =
                    std::slice::from_raw_parts(data.lpData.cast::<u8>(), data.cbData as usize);
                RESPONSE.set(Some(bytes.to_vec()));
                return 1;
            }
            return 0;
        }
        DefWindowProcW(hwnd, msg, w, l)
    }
}
pub fn query(text: &str) -> Result<Vec<PathBuf>, &'static str> {
    if text.len() > 768 || text.contains('\0') {
        return Err("Слишком длинный запрос");
    }
    unsafe {
        let mut dest = FindWindowW(w!("EVERYTHING_TASKBAR_NOTIFICATION"), null());
        if dest.is_null() {
            dest = FindWindowW(w!("EVERYTHING_TASKBAR_NOTIFICATION_(1.5a)"), null());
        }
        if dest.is_null() {
            return Err("Everything не запущен");
        }
        let class = WNDCLASSW {
            lpfnWndProc: Some(reply),
            hInstance: GetModuleHandleW(null()),
            lpszClassName: w!("GlideRustEverythingV2"),
            ..Default::default()
        };
        RegisterClassW(&class);
        let h = CreateWindowExW(
            0,
            class.lpszClassName,
            null(),
            0,
            0,
            0,
            0,
            0,
            HWND_MESSAGE,
            null_mut(),
            class.hInstance,
            null(),
        );
        if h.is_null() {
            return Err("Не удалось начать поиск");
        }
        RESPONSE.set(None);
        let mut bytes: Vec<u8> = [h as usize as u32, TOKEN as u32, 4, 0, MAX as u32, 4, 1]
            .into_iter()
            .flat_map(u32::to_le_bytes)
            .collect();
        bytes.extend(text.encode_utf16().chain([0]).flat_map(u16::to_le_bytes));
        let packet = COPYDATASTRUCT {
            dwData: 18,
            cbData: bytes.len() as u32,
            lpData: bytes.as_mut_ptr().cast(),
        };
        let mut ack = 0;
        let ok = SendMessageTimeoutW(
            dest,
            WM_COPYDATA,
            h as usize,
            (&packet as *const COPYDATASTRUCT) as isize,
            SMTO_ABORTIFHUNG,
            500,
            &mut ack,
        );
        let start = Instant::now();
        let mut result = Err("Нет ответа Everything");
        while ok != 0 && ack != 0 && start.elapsed() < Duration::from_millis(1200) {
            let mut msg = MSG::default();
            while PeekMessageW(&mut msg, h, 0, 0, PM_REMOVE) != 0 {
                DispatchMessageW(&msg);
            }
            if let Some(bytes) = RESPONSE.take() {
                result = parse(&bytes).ok_or("Неверный ответ Everything");
                break;
            }
            std::thread::sleep(Duration::from_millis(8));
        }
        DestroyWindow(h);
        result
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn ipc_v2_utf16_and_truncation() {
        let file = r"C:\Папка\весна.txt";
        let mut data: Vec<_> = [1u32, 1, 0, 4, 1, 0, 28, file.encode_utf16().count() as u32]
            .into_iter()
            .flat_map(u32::to_le_bytes)
            .collect();
        data.extend(file.encode_utf16().chain([0]).flat_map(u16::to_le_bytes));
        assert_eq!(parse(&data).unwrap(), [PathBuf::from(file)]);
        for i in 0..data.len() {
            assert!(parse(&data[..i]).is_none())
        }
        data[24..28].copy_from_slice(&u32::MAX.to_le_bytes());
        assert!(parse(&data).is_none());
    }
}
