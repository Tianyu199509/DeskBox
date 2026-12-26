//! Per-user notification identity on an opt-in Start link. No COM server.
//! Only a strict app protocol can wake an absent instance.
use super::*;
use windows::{
    Win32::{
        Foundation::PROPERTYKEY,
        System::{
            Com::StructuredStorage::{
                InitPropVariantFromCLSID, PROPVARIANT, PVCHF_DEFAULT, PropVariantChangeType,
                PropVariantToGUID,
            },
            Variant::VT_LPWSTR,
        },
        UI::Shell::{PropertiesSystem::IPropertyStore, SLGP_RAWPATH},
    },
    core::{BSTR, GUID},
};
const MODEL: GUID = GUID::from_u128(0x9f4c2855_9f79_4b39_a8d0_e1d42de1d5f3);
const ID: PROPERTYKEY = PROPERTYKEY {
    fmtid: MODEL,
    pid: 5,
};
const ACTIVATOR: PROPERTYKEY = PROPERTYKEY {
    fmtid: MODEL,
    pid: 26,
};
const STUB: GUID = GUID::from_u128(0xe38d2cf0_f416_4178_80ec_0ff8dd3ca7b2);
pub(super) fn configure(link: &IShellLinkW) -> windows::core::Result<()> {
    let properties: IPropertyStore = link.cast()?;
    // SAFETY: all variants are owned by this frame. SetValue copies them.
    unsafe {
        let mut id = PROPVARIANT::default();
        PropVariantChangeType(
            &mut id,
            &PROPVARIANT::from(crate::links::APP_ID),
            PVCHF_DEFAULT,
            VT_LPWSTR,
        )?;
        let clsid = InitPropVariantFromCLSID(&STUB)?;
        properties.SetValue(&ID, &id)?;
        properties.SetValue(&ACTIVATOR, &clsid)?;
        properties.Commit()
    }
}
pub(super) fn notification_shortcut(source: &Path) -> Result<Vec<u8>, String> {
    build_link(source, true)
}
pub(super) fn notification_matches(data: &[u8], source: &Path) -> Result<bool, String> {
    if data.len() > 128 * 1024 || !data.starts_with(&[0x4c, 0, 0, 0, 1, 0x14, 2, 0]) {
        return Ok(false);
    }
    // SAFETY: the link is parsed in memory, never resolved or invoked.
    with_com(|| unsafe {
        let link: IShellLinkW = CoCreateInstance(&ShellLink, None, CLSCTX_INPROC_SERVER)?;
        let persist: IPersistStream = link.cast()?;
        let stream = SHCreateMemStream(Some(data)).ok_or(E_OUTOFMEMORY)?;
        persist.Load(&stream)?;
        let store: IPropertyStore = link.cast()?;
        let id = store.GetValue(&ID)?;
        if BSTR::try_from(&id)? != crate::links::APP_ID {
            return Ok(false);
        }
        let stub = store.GetValue(&ACTIVATOR)?;
        if PropVariantToGUID(&stub)? != STUB {
            return Ok(false);
        }
        let mut target = vec![0u16; 32768];
        link.GetPath(&mut target, std::ptr::null_mut(), SLGP_RAWPATH.0 as u32)?;
        let n = target.iter().position(|v| *v == 0).unwrap_or(0);
        let mut args = [0u16; 1024];
        link.GetArguments(&mut args)?;
        Ok(args[0] == 0 && Path::new(&OsString::from_wide(&target[..n])) == source)
    })
}

/// Publish a complete new link once. A link pointing at any other build
/// is left untouched, even if it has our display name.
pub(super) fn create(exe: &Path, link: &Path) -> Result<(), String> {
    use crate::files::operations::local_meta;
    use std::{io::Read, os::windows::fs::OpenOptionsExt};
    use windows::Win32::Storage::FileSystem::FILE_FLAG_OPEN_REPARSE_POINT;
    let folder = link.parent().ok_or("Недоступная папка ярлыков")?;
    if !exe.is_absolute()
        || !folder.is_absolute()
        || [exe, folder]
            .iter()
            .any(|p| p.to_string_lossy().starts_with(['\\', '/']))
        || !local_meta(exe)?.is_file()
        || !local_meta(folder)?.is_dir()
    {
        return Err("Для уведомлений нужен локальный путь к программе и меню «Пуск».".into());
    }
    let conflict =
        "Ярлык уже существует и не подходит этой копии программы. Он оставлен без изменений.";
    if link.try_exists().map_err(|e| e.to_string())? {
        if !local_meta(link)?.is_file() {
            return Err(conflict.into());
        }
        let mut bytes = Vec::new();
        File::options()
            .read(true)
            .share_mode(1)
            .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT.0)
            .open(link)
            .map_err(|e| e.to_string())?
            .take(128 * 1024 + 1)
            .read_to_end(&mut bytes)
            .map_err(|e| e.to_string())?;
        if notification_matches(&bytes, exe).unwrap_or(false) {
            return Ok(());
        }
        return Err(conflict.into());
    }
    let bytes = notification_shortcut(exe)?;
    if !notification_matches(&bytes, exe)? {
        return Err("Проверка ярлыка не пройдена.".into());
    }
    crate::backup::write_new(link, &bytes)
}
