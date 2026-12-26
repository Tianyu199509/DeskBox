//! Windows Shell integration for Glide. No command-line interpolation or script host.
use std::{
    ffi::{OsStr, OsString},
    fs::File,
    io::{ErrorKind, Write},
    os::windows::ffi::OsStringExt,
    path::{Path, PathBuf},
};

use eframe::egui;
use windows::{
    Win32::{
        Foundation::{
            E_FAIL, E_OUTOFMEMORY, ERROR_ALREADY_EXISTS, ERROR_FILE_EXISTS, RPC_E_CHANGED_MODE,
        },
        Graphics::Gdi::{
            BI_RGB, BITMAPINFO, BITMAPINFOHEADER, BLACKNESS, CreateCompatibleDC, CreateDIBSection,
            DIB_RGB_COLORS, DeleteDC, GdiFlush, HDC, PatBlt, SelectObject, WHITENESS,
        },
        Storage::FileSystem::CopyFileW,
        System::Com::{
            CLSCTX_INPROC_SERVER, COINIT_APARTMENTTHREADED, CoCreateInstance, CoInitializeEx,
            CoTaskMemFree, CoUninitialize, IPersistStream, STATFLAG_NONAME, STATSTG,
            STREAM_SEEK_SET,
        },
        UI::{
            Shell::{
                FOLDERID_Desktop, IShellLinkW, KF_FLAG_DEFAULT, SEE_MASK_INVOKEIDLIST,
                SEE_MASK_NOASYNC, SHCreateMemStream, SHELLEXECUTEINFOW, SHFILEINFOW, SHGFI_ICON,
                SHGFI_LARGEICON, SHGetFileInfoW, SHGetKnownFolderPath, SHOpenFolderAndSelectItems,
                SHParseDisplayName, ShellExecuteExW, ShellLink,
            },
            WindowsAndMessaging::{
                DI_NORMAL, DrawIconEx, GetSystemMetrics, SM_CXICON, SW_SHOWNORMAL,
            },
        },
    },
    core::{HSTRING, Interface, Owned, PCWSTR, w},
};

fn with_com<T>(operation: impl FnOnce() -> windows::core::Result<T>) -> Result<T, String> {
    struct Apartment;
    impl Drop for Apartment {
        fn drop(&mut self) {
            // SAFETY: this guard never leaves the thread that initialized COM.
            unsafe { CoUninitialize() }
        }
    }
    // Balance both S_OK and S_FALSE. A pre-existing MTA belongs to the caller.
    let hr = unsafe { CoInitializeEx(None, COINIT_APARTMENTTHREADED) };
    let _guard = if hr == RPC_E_CHANGED_MODE {
        None
    } else {
        hr.ok().map_err(|e| e.to_string())?;
        Some(Apartment)
    };
    operation().map_err(|e| e.to_string())
}

fn wide(path: &Path) -> Result<HSTRING, String> {
    let s = HSTRING::from(path);
    if s.is_empty() || s.contains(&0) {
        return Err("Недопустимый путь".into());
    }
    Ok(s)
}

pub fn desktop() -> PathBuf {
    if let Some(test) = std::env::var_os("GLIDE_RUST_TEST_PROFILE")
        .map(PathBuf::from)
        .filter(|p| p.is_absolute())
    {
        return test.join("Desktop");
    }
    with_com(|| unsafe {
        let raw = SHGetKnownFolderPath(&FOLDERID_Desktop, KF_FLAG_DEFAULT, None)?;
        let path = OsString::from_wide(raw.as_wide());
        CoTaskMemFree(Some(raw.0.cast()));
        Ok(PathBuf::from(path))
    })
    .unwrap_or_else(|_| {
        PathBuf::from(std::env::var_os("USERPROFILE").unwrap_or_default()).join("Desktop")
    })
}

fn execute(path: &Path, verb: PCWSTR) -> Result<(), String> {
    let file = wide(path)?;
    let directory = path
        .parent()
        .filter(|p| !p.as_os_str().is_empty())
        .map(HSTRING::from);
    let mut request = SHELLEXECUTEINFOW {
        cbSize: size_of::<SHELLEXECUTEINFOW>() as u32,
        fMask: SEE_MASK_INVOKEIDLIST | SEE_MASK_NOASYNC,
        lpVerb: verb,
        lpFile: PCWSTR(file.as_ptr()),
        lpDirectory: directory
            .as_ref()
            .map_or(PCWSTR::null(), |p| PCWSTR(p.as_ptr())),
        nShow: SW_SHOWNORMAL.0,
        ..Default::default()
    };
    // SAFETY: the file, its parent and the verb all outlive the synchronous call.
    with_com(|| unsafe { ShellExecuteExW(&mut request) })
}

pub fn open(path: &Path) -> Result<(), String> {
    execute(path, PCWSTR::null())
}

pub fn properties(path: &Path) -> Result<(), String> {
    execute(path, w!("properties"))
}

pub fn reveal(path: &Path) -> Result<(), String> {
    let file = wide(path)?;
    with_com(|| unsafe {
        let mut pidl = std::ptr::null_mut();
        SHParseDisplayName(&file, None, &mut pidl, 0, None)?;
        // No child list means "select this full PIDL in its parent".
        let result = SHOpenFolderAndSelectItems(pidl, None, 0);
        CoTaskMemFree(Some(pidl.cast()));
        result
    })
}

// Build the complete .lnk in memory. IPersistFile::Save could replace a file
// created by another program between a filename check and the actual write.
fn shortcut_bytes(source: &Path) -> Result<Vec<u8>, String> {
    build_link(source, false)
}
fn build_link(source: &Path, notification: bool) -> Result<Vec<u8>, String> {
    let target = wide(source)?;
    with_com(|| unsafe {
        let shortcut: IShellLinkW = CoCreateInstance(&ShellLink, None, CLSCTX_INPROC_SERVER)?;
        shortcut.SetPath(&target)?;
        if let Some(parent) = source.parent() {
            shortcut.SetWorkingDirectory(&HSTRING::from(parent))?;
        }
        if notification {
            notification_identity::configure(&shortcut)?;
        }
        let persist: IPersistStream = shortcut.cast()?;
        let stream = SHCreateMemStream(None).ok_or(E_OUTOFMEMORY)?;
        persist.Save(&stream, false)?;
        let mut stat = STATSTG::default();
        stream.Stat(&mut stat, STATFLAG_NONAME)?;
        let len = u32::try_from(stat.cbSize).map_err(|_| E_OUTOFMEMORY)?;
        stream.Seek(0, STREAM_SEEK_SET, None)?;
        let mut data = vec![0_u8; len as usize];
        let mut count = 0;
        stream
            .Read(data.as_mut_ptr().cast(), len, Some(&mut count))
            .ok()?;
        if count != len || count == 0 {
            return Err(E_FAIL.into());
        }
        Ok(data)
    })
}

mod notification_identity;
#[cfg(test)]
use notification_identity::{notification_matches, notification_shortcut};

pub(crate) fn prepare_notifications() -> Result<(), String> {
    if crate::testing() {
        return Err("Изолированный режим".into());
    }
    let path = crate::maintenance::entry_path()?;
    // SAFETY: use only the Programs folder of the current user.
    let folder = with_com(|| unsafe {
        use windows::Win32::UI::Shell::FOLDERID_Programs;
        let raw = SHGetKnownFolderPath(&FOLDERID_Programs, KF_FLAG_DEFAULT, None)?;
        let location = OsString::from_wide(raw.as_wide());
        CoTaskMemFree(Some(raw.0.cast()));
        Ok(PathBuf::from(location))
    })?;
    notification_identity::create(&path, &folder.join("Glide Rust — напоминания.lnk"))
}

/// Adding a file never moves it. Preserve existing shortcuts, including URL
/// metadata and alternate data streams (e.g. Windows' Mark of the Web).
pub fn link(source: &Path, folder: &Path) -> Result<PathBuf, String> {
    let source = std::path::absolute(source).map_err(|e| e.to_string())?;
    let meta = source.metadata().map_err(|e| e.to_string())?;
    if !folder.is_dir() {
        return Err("Папка для ярлыка недоступна".into());
    }
    let copy_ext = source.extension().filter(|ext| {
        meta.is_file() && (ext.eq_ignore_ascii_case("lnk") || ext.eq_ignore_ascii_case("url"))
    });
    let stem = if meta.is_dir() {
        source.file_name()
    } else {
        source.file_stem()
    }
    .ok_or("Не удалось определить имя ярлыка")?;
    let ext = copy_ext.unwrap_or_else(|| OsStr::new("lnk"));
    let content = if copy_ext.is_some() {
        None
    } else {
        Some(shortcut_bytes(&source)?)
    };
    let original = wide(&source)?;
    for n in 1..=10_000 {
        let mut name = stem.to_owned();
        if n > 1 {
            name.push(format!(" ({n})"));
        }
        name.push(".");
        name.push(ext);
        let dest = folder.join(name);
        if dest.exists() {
            continue;
        }
        if let Some(data) = &content {
            let mut file = match File::create_new(&dest) {
                Ok(file) => file,
                Err(e) if e.kind() == ErrorKind::AlreadyExists => continue,
                Err(e) => return Err(e.to_string()),
            };
            file.write_all(data)
                .and_then(|_| file.sync_all())
                .map_err(|e| e.to_string())?;
        } else {
            // SAFETY: both strings are NUL-terminated. TRUE forbids replacement.
            let dest_w = wide(&dest)?;
            if let Err(e) = unsafe { CopyFileW(&original, &dest_w, true) } {
                if e.code() == ERROR_FILE_EXISTS.to_hresult()
                    || e.code() == ERROR_ALREADY_EXISTS.to_hresult()
                {
                    continue;
                }
                return Err(e.to_string());
            }
        }
        return Ok(dest);
    }
    Err("Не удалось подобрать свободное имя ярлыка".into())
}

struct MemoryDc(HDC);
impl Drop for MemoryDc {
    fn drop(&mut self) {
        // SAFETY: this DC was created by CreateCompatibleDC and isn't shared.
        unsafe {
            let _ = DeleteDC(self.0);
        }
    }
}

/// Render against black and white. Their difference gives transparency even
/// for old-style icons that store an AND mask instead of an alpha channel.
pub fn icon(path: &Path) -> Option<egui::ColorImage> {
    let file = wide(path).ok()?;
    with_com(|| unsafe {
        let mut info = SHFILEINFOW::default();
        if SHGetFileInfoW(
            &file,
            Default::default(),
            Some(&mut info),
            size_of::<SHFILEINFOW>() as u32,
            SHGFI_ICON | SHGFI_LARGEICON,
        ) == 0
        {
            return Err(E_FAIL.into());
        }
        let handle = Owned::new(info.hIcon);
        let size = GetSystemMetrics(SM_CXICON).clamp(32, 128);
        let bmi = BITMAPINFO {
            bmiHeader: BITMAPINFOHEADER {
                biSize: size_of::<BITMAPINFOHEADER>() as u32,
                biWidth: size * 2,
                biHeight: -size,
                biPlanes: 1,
                biBitCount: 32,
                biCompression: BI_RGB.0,
                ..Default::default()
            },
            ..Default::default()
        };
        let mut bits = std::ptr::null_mut();
        let bitmap = Owned::new(CreateDIBSection(
            None,
            &bmi,
            DIB_RGB_COLORS,
            &mut bits,
            None,
            0,
        )?);
        // Drop the DC before releasing its selected bitmap, including on errors.
        let dc = MemoryDc(CreateCompatibleDC(None));
        if dc.0.is_invalid() || bits.is_null() || SelectObject(dc.0, (*bitmap).into()).is_invalid()
        {
            return Err(E_FAIL.into());
        }
        for (x, fill) in [(0, BLACKNESS), (size, WHITENESS)] {
            PatBlt(dc.0, x, 0, size, size, fill).ok()?;
            DrawIconEx(dc.0, x, 0, *handle, size, size, 0, None, DI_NORMAL)?;
        }
        GdiFlush().ok()?;
        // SAFETY: a 32-bit top-down DIB has exactly 8*size bytes per row, and
        // GDI finished writing before we borrow the explicitly owned bitmap.
        let n = size as usize;
        let pixels = std::slice::from_raw_parts(bits.cast::<u8>(), n * n * 8);
        let mut rgba = Vec::with_capacity(n * n * 4);
        for row in pixels.chunks_exact(n * 8) {
            let (black, white) = row.split_at(n * 4);
            for (b, w) in black
                .as_chunks::<4>()
                .0
                .iter()
                .zip(white.as_chunks::<4>().0)
            {
                let alpha = 255 - w[1].saturating_sub(b[1]);
                rgba.extend_from_slice(&[b[2], b[1], b[0], alpha]);
            }
        }
        Ok(egui::ColorImage::from_rgba_premultiplied([n, n], &rgba))
    })
    .ok()
}

/// Let Windows show the actual per-user file association picker, including
/// packaged applications. No command line or user-provided verb is involved.
pub fn open_with(path: &Path) -> Result<(), String> {
    use windows::Win32::UI::Shell::{OAIF_EXEC, OPENASINFO, SHOpenWithDialog};
    let file = wide(path)?;
    let info = OPENASINFO {
        pcszFile: PCWSTR(file.as_ptr()),
        pcszClass: PCWSTR::null(),
        oaifInFlags: OAIF_EXEC,
    };
    with_com(|| unsafe { SHOpenWithDialog(None, &info) })
}

pub fn copy_new(from: &Path, to: &Path) -> Result<(), String> {
    let from = wide(from)?;
    let to = wide(to)?;
    // Preserve all alternate streams (including Mark of the Web).
    unsafe { CopyFileW(&from, &to, true) }.map_err(|e| e.to_string())
}

/// The shell builds an IDataObject for the original selection, including
/// CF_HDROP. Keep the OLE apartment alive until the drag or probe finishes.
fn with_selection<T>(
    files: &[PathBuf],
    callback: impl FnOnce(&windows::Win32::System::Com::IDataObject) -> windows::core::Result<T>,
) -> Result<T, String> {
    use windows::Win32::UI::Shell::BHID_DataObject;
    with_items(files, |items| {
        // SAFETY: the OLE apartment outlives both the shell items and the data object.
        let data = unsafe { items.BindToHandler(None, &BHID_DataObject) }?;
        callback(&data)
    })
}
pub(crate) fn with_items<T>(
    files: &[PathBuf],
    callback: impl FnOnce(&windows::Win32::UI::Shell::IShellItemArray) -> windows::core::Result<T>,
) -> Result<T, String> {
    use windows::Win32::{
        System::Ole::{OleInitialize, OleUninitialize},
        UI::Shell::{Common::ITEMIDLIST, SHCreateShellItemArrayFromIDLists},
    };
    struct Apartment;
    impl Drop for Apartment {
        fn drop(&mut self) {
            unsafe { OleUninitialize() };
        }
    }
    struct IdList(*mut ITEMIDLIST);
    impl Drop for IdList {
        fn drop(&mut self) {
            // SAFETY: each successful SHParseDisplayName returns a CoTaskMem PIDL.
            unsafe { CoTaskMemFree(Some(self.0.cast())) };
        }
    }
    if files.is_empty() || files.len() > 4096 {
        return Err("Выберите от 1 до 4096 объектов".into());
    }
    if files.iter().any(|p| !p.is_absolute() || !p.exists()) {
        return Err("Некоторые объекты уже недоступны".into());
    }
    // SAFETY: calls and matching uninitialization stay on this STA thread.
    unsafe { OleInitialize(None) }.map_err(|e| e.to_string())?;
    let _guard = Apartment;
    let mut owned = Vec::with_capacity(files.len());
    for path in files {
        let mut pidl = std::ptr::null_mut();
        unsafe { SHParseDisplayName(&wide(path)?, None, &mut pidl, 0, None) }
            .map_err(|e| e.to_string())?;
        owned.push(IdList(pidl));
    }
    let pointers: Vec<_> = owned.iter().map(|item| item.0.cast_const()).collect();
    // SAFETY: the owned PIDLs outlive the array and data object.
    let items =
        unsafe { SHCreateShellItemArrayFromIDLists(&pointers) }.map_err(|e| e.to_string())?;
    callback(&items).map_err(|e| e.to_string())
}

pub fn drag_copy(files: &[PathBuf]) -> Result<bool, String> {
    use windows::Win32::{Foundation::HWND, System::Ole::DROPEFFECT_COPY, UI::Shell::SHDoDragDrop};
    use windows_sys::Win32::UI::Input::KeyboardAndMouse::{
        GetActiveWindow, GetCapture, ReleaseCapture,
    };
    // Only an explicit drag on the export handle reaches this function.
    // Give Windows a copy-only effect. Never remove or rename source files.
    with_selection(files, |data| unsafe {
        let captured = GetCapture();
        let owner = if captured.is_null() {
            GetActiveWindow()
        } else {
            ReleaseCapture();
            captured
        };
        if owner.is_null() {
            return Err(E_FAIL.into());
        }
        Ok(SHDoDragDrop(Some(HWND(owner)), data, None, DROPEFFECT_COPY)? == DROPEFFECT_COPY)
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::fs;

    #[test]
    fn explorer_payload_lists_only_selected_files_without_starting_a_drag() {
        use windows::Win32::{
            System::Com::{DVASPECT_CONTENT, FORMATETC, TYMED_HGLOBAL},
            UI::Shell::{IShellItemArray, SHCreateShellItemArrayFromDataObject},
        };
        let dir = tempfile::tempdir().unwrap();
        let files = ["Фото 1.txt", "Заметка.md"].map(|name| dir.path().join(name));
        for file in &files {
            fs::write(file, "исходник").unwrap();
        }
        let format = FORMATETC {
            cfFormat: 15,
            ptd: std::ptr::null_mut(),
            dwAspect: DVASPECT_CONTENT.0,
            lindex: -1,
            tymed: TYMED_HGLOBAL.0 as u32,
        };
        let count = with_selection(&files, |data| unsafe {
            data.QueryGetData(&format).ok()?;
            let array: IShellItemArray = SHCreateShellItemArrayFromDataObject(data)?;
            array.GetCount()
        })
        .unwrap();
        assert_eq!(count, 2);
        for file in files {
            assert_eq!(fs::read_to_string(file).unwrap(), "исходник");
        }
        assert!(with_selection(&[], |_| Ok(())).is_err());
        assert!(with_selection(&[dir.path().join("missing")], |_| Ok(())).is_err());
    }

    #[test]
    fn copy_shortcuts_without_replacing_or_moving() {
        let dir = tempfile::tempdir().unwrap();
        for ext in ["URL", "Lnk"] {
            let src = dir.path().join(format!("Ссылка.{ext}"));
            fs::write(&src, b"unchanged").unwrap();
            let first = link(&src, dir.path()).unwrap();
            let second = link(&src, dir.path()).unwrap();
            assert_ne!(first, second);
            assert_ne!(first, src);
            for file in [src, first, second] {
                assert_eq!(fs::read(file).unwrap(), b"unchanged");
            }
        }
    }

    #[test]
    fn new_shortcuts_preserve_sources_and_existing_files() {
        let dir = tempfile::tempdir().unwrap();
        let folder = dir.path().join("Папка 1.0");
        fs::create_dir(&folder).unwrap();
        let file = dir.path().join("Пример.txt");
        let taken = dir.path().join("Пример.lnk");
        fs::write(&file, b"original").unwrap();
        fs::write(&taken, b"existing").unwrap();
        for source in [&file, &folder] {
            let shortcut = link(source, dir.path()).unwrap();
            assert!(source.exists());
            let bytes = fs::read(&shortcut).unwrap();
            assert!(bytes.starts_with(&[0x4c, 0, 0, 0, 1, 0x14, 2, 0]));
            // Load via Explorer's own COM interface. The format can represent a path
            // either as a PIDL or as a string, depending on the Windows installation.
            let target = with_com(|| unsafe {
                use windows::Win32::System::Com::{IPersistFile, STGM_READ};
                let shell: IShellLinkW = CoCreateInstance(&ShellLink, None, CLSCTX_INPROC_SERVER)?;
                let persist: IPersistFile = shell.cast()?;
                persist.Load(&HSTRING::from(shortcut.as_path()), STGM_READ)?;
                let mut raw = [0; 1024];
                shell.GetPath(&mut raw, std::ptr::null_mut(), 0)?;
                let len = raw.iter().position(|ch| *ch == 0).unwrap();
                Ok(PathBuf::from(OsString::from_wide(&raw[..len])))
            })
            .unwrap();
            assert_eq!(
                target.canonicalize().unwrap(),
                source.canonicalize().unwrap()
            );
        }
        assert_eq!(fs::read(&file).unwrap(), b"original");
        assert_eq!(fs::read(&taken).unwrap(), b"existing");
    }

    #[test]
    fn native_icons_are_visible_and_transparent() {
        let dir = tempfile::tempdir().unwrap();
        let file = dir.path().join("Файл.txt");
        fs::write(&file, b"sample").unwrap();
        let shortcut = link(&file, dir.path()).unwrap();
        let url = dir.path().join("Пустая страница.url");
        fs::write(&url, b"[InternetShortcut]\r\nURL=about:blank\r\n").unwrap();
        for path in [
            dir.path(),
            &file,
            &shortcut,
            &url,
            &std::env::current_exe().unwrap(),
        ] {
            let image = icon(path).unwrap();
            assert!(image.width() >= 32);
            assert!(image.pixels().iter().any(|pixel| pixel.a() == 0));
            assert!(image.pixels().iter().any(|pixel| pixel.a() > 128));
        }
    }
}

#[test]
fn notification_shortcut_has_own_identity_without_altering_regular_links() {
    let dir = tempfile::tempdir().unwrap();
    let exe = dir.path().join("Пример проверки.exe");
    std::fs::write(&exe, b"fixture").unwrap();
    let plain = shortcut_bytes(&exe).unwrap();
    let data = notification_shortcut(&exe).unwrap();
    assert!(data.starts_with(&[0x4c, 0, 0, 0, 1, 0x14, 2, 0]));
    let name = crate::links::APP_ID
        .encode_utf16()
        .flat_map(u16::to_le_bytes)
        .collect::<Vec<_>>();
    assert!(!plain.windows(name.len()).any(|w| w == name));
    assert!(data.windows(name.len()).any(|w| w == name));
    assert!(notification_matches(&data, &exe).unwrap());
    assert!(!notification_matches(&data, &dir.path().join("Другой.exe")).unwrap());
    assert!(!notification_matches(&plain, &exe).unwrap_or(false));
    assert!(!notification_matches(b"not-a-shortcut", &exe).unwrap_or(false));
}

#[test]
fn start_identity_is_idempotent_and_never_takes_another_shortcut() {
    let dir = tempfile::tempdir().unwrap();
    let exe = dir.path().join("Test Glide.exe");
    std::fs::write(&exe, b"fixture").unwrap();
    let link = dir.path().join("Test Glide.lnk");
    notification_identity::create(&exe, &link).unwrap();
    let a = std::fs::read(&link).unwrap();
    notification_identity::create(&exe, &link).unwrap();
    assert_eq!(std::fs::read(&link).unwrap(), a);
    let other = dir.path().join("Other.lnk");
    std::fs::write(&other, b"other").unwrap();
    assert!(notification_identity::create(&exe, &other).is_err());
    assert_eq!(std::fs::read(&other).unwrap(), b"other");
    assert!(prepare_notifications().is_err());
}
