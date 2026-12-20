//! One-shot Shell host. The parent supplies a complete user environment at
//! CreateProcess time, so even in-process handlers and link expansion see it.
use super::*;
use windows::Win32::{
    System::Com::IDataObject,
    UI::Shell::{
        ASSOC_FILTER, BHID_DataObject, OAIF_ALLOW_REGISTRATION, OAIF_EXEC, OPENASINFO,
        SEE_MASK_NOASYNC, SHAssocEnumHandlers, SHELLEXECUTEINFOW, SHOpenWithDialog,
        ShellExecuteExW,
    },
};

fn field(input: &mut impl Read) -> io::Result<Vec<u16>> {
    let mut len = [0; 4];
    input.read_exact(&mut len)?;
    let n = u32::from_le_bytes(len) as usize;
    if n > 32767 {
        return Err(io::ErrorKind::InvalidData.into());
    }
    let mut bytes = vec![0; n * 2];
    input.read_exact(&mut bytes)?;
    let mut text: Vec<_> = bytes
        .chunks_exact(2)
        .map(|pair| u16::from_le_bytes([pair[0], pair[1]]))
        .collect();
    if text.contains(&0) {
        return Err(io::ErrorKind::InvalidData.into());
    }
    text.push(0);
    Ok(text)
}

fn optional(text: &[u16]) -> PCWSTR {
    if text.len() == 1 {
        PCWSTR::null()
    } else {
        PCWSTR(text.as_ptr())
    }
}

/// A child must not keep the receipt pipe open if this worker dies in
/// ShellExecuteEx. The private protocol duplicate is also non-inheritable.
pub(super) fn keep_receipt_private() -> Result<(), String> {
    use windows::Win32::Foundation::{HANDLE_FLAG_INHERIT, HANDLE_FLAGS, SetHandleInformation};
    // SAFETY: the parent redirects our standard output to a dedicated pipe.
    unsafe {
        let handle = GetStdHandle(STD_OUTPUT_HANDLE).map_err(|e| e.to_string())?;
        SetHandleInformation(handle, HANDLE_FLAG_INHERIT.0, HANDLE_FLAGS(0))
            .map_err(|e| e.to_string())
    }
}

/// The parent sends nothing until COM and both protocol ends are available.
/// Publish the Shell result before COM teardown or DLL detach can alter the
/// process exit status. The original v1 command keeps its exit-code contract.
pub(super) fn run_with_receipt() -> Result<i32, String> {
    write_stdout(b"DBR2")?;
    let code = run()?;
    let mut reply = *b"DBA2\0\0\0\0";
    reply[4..].copy_from_slice(&code.to_le_bytes());
    write_stdout(&reply)?;
    Ok(0)
}

pub(super) fn run() -> Result<i32, String> {
    let mut input = io::stdin().lock();
    let mut header = [0; 9];
    input.read_exact(&mut header).map_err(|e| e.to_string())?;
    let owner = HWND(u64::from_le_bytes(header[1..].try_into().unwrap()) as *mut c_void);
    let file = field(&mut input).map_err(|e| e.to_string())?;
    let verb = field(&mut input).map_err(|e| e.to_string())?;
    let params = field(&mut input).map_err(|e| e.to_string())?;
    let directory = field(&mut input).map_err(|e| e.to_string())?;
    drop(input);
    if file.len() == 1 {
        return Err("Missing Shell target".into());
    }

    // SAFETY: Each pointer refers to a NUL-terminated buffer kept alive for
    // the complete synchronous STA dispatch. No process handle is requested.
    let result = unsafe {
        let _ = AllowSetForegroundWindow(ASFW_ANY);
        match header[0] {
            0 => {
                let mut info = SHELLEXECUTEINFOW {
                    cbSize: size_of::<SHELLEXECUTEINFOW>() as u32,
                    fMask: SEE_MASK_NOASYNC,
                    hwnd: owner,
                    lpVerb: optional(&verb),
                    lpFile: PCWSTR(file.as_ptr()),
                    lpParameters: optional(&params),
                    lpDirectory: optional(&directory),
                    nShow: SW_SHOWNORMAL.0,
                    ..Default::default()
                };
                ShellExecuteExW(&mut info)
            }
            1 => SHOpenWithDialog(
                Some(owner),
                &OPENASINFO {
                    pcszFile: PCWSTR(file.as_ptr()),
                    pcszClass: PCWSTR::null(),
                    oaifInFlags: OAIF_ALLOW_REGISTRATION | OAIF_EXEC,
                },
            ),
            2 => return invoke_handler(&file, &verb, &params),
            _ => return Err("Invalid Shell operation".into()),
        }
    };
    Ok(result.err().map_or(0, |e| e.code().0))
}

// The association object is apartment-bound. Reacquire it by canonical name
// in this STA. Positive 1 means no handler was invoked (safe local fallback).
fn invoke_handler(file: &[u16], name: &[u16], extension: &[u16]) -> Result<i32, String> {
    // SAFETY: The Shell owns all interface lifetimes through COM references.
    // GetName transfers one task-allocated string; free it after comparison.
    unsafe {
        let Ok(handlers) = SHAssocEnumHandlers(optional(extension), ASSOC_FILTER(1)) else {
            return Ok(1);
        };
        loop {
            let mut item = [None];
            let mut fetched = 0;
            if handlers.Next(&mut item, Some(&mut fetched)).is_err() || fetched == 0 {
                return Ok(1);
            }
            let Some(handler) = item[0].take() else {
                return Ok(1);
            };
            let Ok(candidate) = handler.GetName() else {
                continue;
            };
            if candidate.is_null() {
                continue;
            }
            let matches = candidate.as_wide() == &name[..name.len() - 1];
            CoTaskMemFree(Some(candidate.0.cast()));
            if !matches {
                continue;
            }
            let Ok(shell_item): windows::core::Result<IShellItem> =
                SHCreateItemFromParsingName(PCWSTR(file.as_ptr()), None)
            else {
                return Ok(1);
            };
            let Ok(data): windows::core::Result<IDataObject> =
                shell_item.BindToHandler(None, &BHID_DataObject)
            else {
                return Ok(1);
            };
            return Ok(handler.Invoke(&data).err().map_or(0, |e| e.code().0));
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn fields_preserve_utf16_and_reject_corrupt_frames() {
        assert_eq!(
            field(&mut &[2, 0, 0, 0, 0x2d, 0x4e, 0x3d, 0][..]).unwrap(),
            [0x4e2d, 0x3d, 0]
        );
        assert!(field(&mut &[1, 0, 0, 0, 0, 0][..]).is_err());
        assert!(field(&mut &[0xff, 0xff, 0xff, 0xff][..]).is_err());
        assert!(field(&mut &[1, 0, 0, 0, 1][..]).is_err());
        assert!(optional(&[0]).is_null());
    }
}
