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
pub const MAX: usize = 64;
const TOKEN: usize = 0x47524C;
thread_local! {static RESPONSE:RefCell<Option<Vec<u8>>>=const { RefCell::new(None) };}
fn packet(hwnd: u32, text: &str, offset: u32) -> Vec<u8> {
    let mut bytes: Vec<u8> = [hwnd, TOKEN as u32, 4, offset, MAX as u32, 4, 1]
        .into_iter()
        .flat_map(u32::to_le_bytes)
        .collect();
    bytes.extend(text.encode_utf16().chain([0]).flat_map(u16::to_le_bytes));
    bytes
}
fn parse(data: &[u8], expected_offset: u32) -> Option<(Vec<PathBuf>, Option<u32>)> {
    let read = |i: usize| Some(u32::from_le_bytes(*data.get(i..)?.first_chunk()?));
    let total = read(0)?;
    let count = read(4)?;
    let offset = read(8)?;
    let end = offset.checked_add(count)?;
    let n = count as usize;
    if offset != expected_offset
        || end > total
        || n > MAX
        || read(12)? != 4
        || data.len() < 20 + 8 * n
    {
        return None;
    }
    // The provider offset counts native rows, even if a path below or a
    // category filter in the UI drops every visible result on this page.
    let next = (count != 0 && end < total).then_some(end);
    let mut out = Vec::with_capacity(n);
    for i in 0..n {
        let offset = read(24 + 8 * i)? as usize;
        if offset < 20 + 8 * n {
            return None;
        }
        let len = read(offset)? as usize;
        if len > 32767 {
            return None;
        }
        let bytes = data.get(offset..)?.get(4..4 + 2 * len + 2)?;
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
    Some((out, next))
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
pub fn query(text: &str, offset: u32) -> Result<(Vec<PathBuf>, Option<u32>), &'static str> {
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
        let mut bytes = packet(h as usize as u32, text, offset);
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
                result = parse(&bytes, offset).ok_or("Неверный ответ Everything");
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
    fn page(total: u32, offset: u32, paths: &[&str]) -> Vec<u8> {
        let mut data: Vec<_> = [total, paths.len() as u32, offset, 4, 1]
            .into_iter()
            .flat_map(u32::to_le_bytes)
            .collect();
        data.resize(20 + paths.len() * 8, 0);
        for (i, path) in paths.iter().enumerate() {
            let begin = 24 + i * 8;
            let pos = data.len() as u32;
            data[begin..begin + 4].copy_from_slice(&pos.to_le_bytes());
            data.extend((path.encode_utf16().count() as u32).to_le_bytes());
            data.extend(path.encode_utf16().chain([0]).flat_map(u16::to_le_bytes));
        }
        data
    }

    #[test]
    fn ipc_v2_query_encodes_page_offset_limit_and_utf16() {
        let query = packet(7, "я", 0x12345678);
        let expected = [7u32, TOKEN as u32, 4, 0x12345678, 64, 4, 1];
        assert_eq!(
            &query[..28],
            expected
                .into_iter()
                .flat_map(u32::to_le_bytes)
                .collect::<Vec<_>>()
        );
        assert_eq!(&query[28..], &[0x4f, 4, 0, 0]);
    }

    #[test]
    fn ipc_v2_pagination_advances_before_local_filtering() {
        let path = r"D:\Данные\лето.txt";
        let batch = page(100, 64, &[path, "relative.txt"]);
        assert_eq!(parse(&batch, 64), Some((vec![path.into()], Some(66))));
        assert_eq!(
            parse(&page(100, 66, &["relative"]), 66),
            Some((vec![], Some(67)))
        );
        assert_eq!(
            parse(&page(100, 99, &[path]), 99),
            Some((vec![path.into()], None))
        );
        assert_eq!(parse(&page(100, 99, &[]), 99), Some((vec![], None)));
        assert_eq!(parse(&page(0, 0, &[]), 0), Some((vec![], None)));
        let full = [path; MAX];
        assert_eq!(parse(&page(65, 0, &full), 0).unwrap().1, Some(64));
        assert_eq!(parse(&page(64, 0, &full), 0).unwrap().1, None);
    }

    #[test]
    fn ipc_v2_pagination_rejects_stale_inconsistent_or_overflowing_replies() {
        let p = r"D:\Atlas";
        for (data, offset) in [
            (page(100, 0, &[p]), 64),
            (page(1, 0, &[p, p]), 0),
            (page(4, 4, &[p]), 4),
            (page(4, 5, &[]), 5),
            (page(65, 0, &[p; MAX + 1]), 0),
            (page(u32::MAX, u32::MAX, &[p]), u32::MAX),
        ] {
            assert!(parse(&data, offset).is_none());
        }
        let last = page(u32::MAX, u32::MAX - 1, &[p]);
        assert_eq!(parse(&last, u32::MAX - 1), Some((vec![p.into()], None)));
    }
    #[test]
    fn ipc_v2_utf16_and_truncation() {
        let file = r"C:\Папка\весна.txt";
        let mut data: Vec<_> = [1u32, 1, 0, 4, 1, 0, 28, file.encode_utf16().count() as u32]
            .into_iter()
            .flat_map(u32::to_le_bytes)
            .collect();
        data.extend(file.encode_utf16().chain([0]).flat_map(u16::to_le_bytes));
        assert_eq!(parse(&data, 0).unwrap(), (vec![PathBuf::from(file)], None));
        for i in 0..data.len() {
            assert!(parse(&data[..i], 0).is_none())
        }
        data[24..28].copy_from_slice(&u32::MAX.to_le_bytes());
        assert!(parse(&data, 0).is_none());
    }
}
