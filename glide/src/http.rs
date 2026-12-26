use std::{ffi::c_void, ptr};
use windows::{
    Win32::Networking::WinHttp::*,
    core::{HSTRING, PCWSTR, w},
};
const OFFLINE: &str = "Сервер недоступен. Проверьте адрес и подключение.";
const INVALID: &str = "Превышен размер данных.";
type Result<T> = std::result::Result<T, &'static str>;
/// Own exactly one successful WinHTTP call result, on the requesting thread.
struct Internet(*mut c_void);

impl Internet {
    fn checked(handle: *mut c_void) -> Result<Self> {
        if handle.is_null() {
            Err(OFFLINE)
        } else {
            Ok(Self(handle))
        }
    }
}

impl Drop for Internet {
    fn drop(&mut self) {
        // SAFETY: handles are never copied and close in reverse creation order.
        unsafe {
            let _ = WinHttpCloseHandle(self.0);
        }
    }
}

// Only called with a fixed weather host or a validated HTTPS host. WinHTTP performs TLS
// validation. Do not follow redirects to unrelated servers.
pub fn request(
    host: PCWSTR,
    port: u16,
    path: &str,
    method: &str,
    headers: &str,
    body: &[u8],
    limit: usize,
) -> Result<Vec<u8>> {
    if crate::testing() {
        return Err("Сеть отключена в тестовом режиме");
    }
    let method = HSTRING::from(method);
    let range = headers.starts_with("Range: bytes=0-");
    let headers: Vec<u16> = headers.encode_utf16().collect();
    let len = u32::try_from(body.len()).map_err(|_| INVALID)?;
    let path = HSTRING::from(path);
    // SAFETY: all arguments and output buffers live through their synchronous
    // calls. The request is closed before its connection and parent session.
    unsafe {
        let session = Internet::checked(WinHttpOpen(
            w!("GlideRust/0.3"),
            WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY,
            PCWSTR::null(),
            PCWSTR::null(),
            0,
        ))?;
        WinHttpSetTimeouts(session.0, 5000, 5000, 5000, 8000).map_err(|_| OFFLINE)?;
        let connection = Internet::checked(WinHttpConnect(session.0, host, port, 0))?;
        let request = Internet::checked(WinHttpOpenRequest(
            connection.0,
            &method,
            &path,
            PCWSTR::null(),
            PCWSTR::null(),
            ptr::null(),
            WINHTTP_FLAG_SECURE | WINHTTP_FLAG_ESCAPE_DISABLE_QUERY,
        ))?;
        WinHttpSetOption(
            Some(request.0),
            WINHTTP_OPTION_REDIRECT_POLICY,
            Some(&WINHTTP_OPTION_REDIRECT_POLICY_NEVER.to_ne_bytes()),
        )
        .map_err(|_| OFFLINE)?;
        WinHttpSendRequest(
            request.0,
            (!headers.is_empty()).then_some(&headers),
            (len > 0).then_some(body.as_ptr().cast()),
            len,
            len,
            0,
        )
        .map_err(|_| OFFLINE)?;
        WinHttpReceiveResponse(request.0, ptr::null_mut()).map_err(|_| OFFLINE)?;
        let mut status = 0u32;
        let mut size = size_of::<u32>() as u32;
        WinHttpQueryHeaders(
            request.0,
            WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER,
            PCWSTR::null(),
            Some(ptr::from_mut(&mut status).cast()),
            &mut size,
            ptr::null_mut(),
        )
        .map_err(|_| OFFLINE)?;
        match status {
            200..=204 => {}
            206 if range => {}
            401 | 403 => return Err("Сервер отклонил доступ"),
            404 => return Err("Файл или каталог на сервере не найден"),
            412 => return Err("На сервере уже есть такой файл. Выберите другое имя"),
            429 => return Err("Слишком много запросов. Попробуйте позже."),
            _ => return Err(OFFLINE),
        }
        let mut bytes = Vec::new();
        let mut buffer = [0u8; 8192];
        loop {
            let mut read = 0;
            WinHttpReadData(
                request.0,
                buffer.as_mut_ptr().cast(),
                buffer.len() as u32,
                &mut read,
            )
            .map_err(|_| OFFLINE)?;
            if read == 0 {
                return Ok(bytes);
            }
            if range && bytes.len() + read as usize > limit {
                bytes.extend_from_slice(&buffer[..limit - bytes.len()]);
                return Ok(bytes);
            }
            if bytes.len() + read as usize > limit {
                return Err(INVALID);
            }
            bytes.extend_from_slice(&buffer[..read as usize]);
        }
    }
}
