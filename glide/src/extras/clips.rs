//! History is off at startup. No unencrypted clipboard data in the layout.
//! Persisting selected text is a separate, explicit action.
use super::*;
mod edit;
mod queue;
mod rich;
mod titles;
mod vault;
use arboard::{Clipboard, SetExtWindows};
use base64::{Engine, engine::general_purpose::STANDARD};
use std::path::{Path, PathBuf};
use windows::Win32::{
    Foundation::{HLOCAL, LocalFree},
    Security::Cryptography::{
        CRYPT_INTEGER_BLOB, CRYPTPROTECT_UI_FORBIDDEN, CryptProtectData, CryptUnprotectData,
    },
    System::DataExchange::{
        GetClipboardSequenceNumber, IsClipboardFormatAvailable, RegisterClipboardFormatW,
    },
};
use windows::core::w;

fn privacy_marker() -> bool {
    unsafe {
        [
            w!("ExcludeClipboardContentFromMonitorProcessing"),
            w!("CanIncludeInClipboardHistory"),
            w!("Clipboard Viewer Ignore"),
        ]
        .iter()
        .any(|&name| {
            let format = RegisterClipboardFormatW(name);
            format == 0 || IsClipboardFormatAvailable(format).is_ok()
        })
    }
}

const MAX_TEXT: usize = 64 * 1024;
const MAX_PIXELS: usize = 3 * 1024 * 1024;
const LIMIT: usize = 30;
const MAX_PINS: usize = 12;

// A separate DPAPI purpose string keeps pinned entries distinct from other
// protected data owned by this Windows account. Never fall back to plaintext.
fn dpapi(data: &[u8], protect: bool) -> Option<Vec<u8>> {
    fn blob(data: &[u8]) -> Option<CRYPT_INTEGER_BLOB> {
        Some(CRYPT_INTEGER_BLOB {
            cbData: u32::try_from(data.len()).ok()?,
            pbData: data.as_ptr().cast_mut(),
        })
    }
    let input = blob(data)?;
    let entropy = blob(b"Glide.Rust/Clipboard/v1")?;
    let mut output = CRYPT_INTEGER_BLOB::default();
    // SAFETY: input and entropy remain live for both synchronous calls. DPAPI
    // allocates the returned buffer with LocalAlloc, released here exactly once.
    unsafe {
        if protect {
            CryptProtectData(
                &input,
                w!("Glide Rust"),
                Some(&entropy),
                None,
                None,
                CRYPTPROTECT_UI_FORBIDDEN,
                &mut output,
            )
            .ok()?;
        } else {
            CryptUnprotectData(
                &input,
                None,
                Some(&entropy),
                None,
                None,
                CRYPTPROTECT_UI_FORBIDDEN,
                &mut output,
            )
            .ok()?;
        }
        if output.pbData.is_null() {
            return None;
        }
        let view = std::slice::from_raw_parts_mut(output.pbData, output.cbData as usize);
        let result = view.to_vec();
        view.fill(0);
        let _ = LocalFree(Some(HLOCAL(output.pbData.cast())));
        Some(result)
    }
}

fn owner_name() -> Option<String> {
    use windows_sys::Win32::{
        Foundation::CloseHandle,
        System::{
            DataExchange::GetClipboardOwner,
            Threading::{
                OpenProcess, PROCESS_QUERY_LIMITED_INFORMATION, QueryFullProcessImageNameW,
            },
        },
        UI::WindowsAndMessaging::GetWindowThreadProcessId,
    };
    // SAFETY: query-only process access, checked handle, length in UTF-16 units.
    unsafe {
        let hwnd = GetClipboardOwner();
        let mut id = 0;
        if hwnd.is_null() || GetWindowThreadProcessId(hwnd, &mut id) == 0 {
            return None;
        }
        let process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, id);
        if process.is_null() {
            return None;
        }
        let mut path = [0u16; 1024];
        let mut len = path.len() as u32;
        let ok = QueryFullProcessImageNameW(process, 0, path.as_mut_ptr(), &mut len);
        CloseHandle(process);
        if ok == 0 {
            return None;
        }
        let raw = String::from_utf16_lossy(path.get(..len as usize)?);
        Some(
            Path::new(&raw)
                .file_name()?
                .to_string_lossy()
                .to_lowercase(),
        )
    }
}

fn excluded(exceptions: &str, owner: Option<&str>) -> bool {
    let mut names = exceptions
        .split([',', ';', '\n'])
        .map(str::trim)
        .filter(|s| !s.is_empty());
    let Some(owner) = owner else {
        return names.next().is_some();
    };
    names.any(|n| {
        n.eq_ignore_ascii_case(owner) || n.eq_ignore_ascii_case(owner.trim_end_matches(".exe"))
    })
}
fn sensitive(text: &str) -> bool {
    let s = text.trim().to_lowercase();
    [
        "password",
        "passwd",
        "пароль",
        "паролем",
        "bearer ",
        "api_key",
        "api-key",
        "apikey",
        "access_token",
        "secret",
        "private key",
        "ghp_",
        "github_pat_",
        "sk-proj-",
        "xoxb-",
        "token=",
        "токен",
        "код подтверждения",
    ]
    .iter()
    .any(|word| s.contains(word))
        || ((4..=8).contains(&s.len()) && s.bytes().all(|b| b.is_ascii_digit()))
        || (s.len() >= 12
            && !s.contains(char::is_whitespace)
            && !s.starts_with("https://")
            && !s.starts_with("http://")
            && s.chars().any(|c| c.is_ascii_digit())
            && s.chars().any(|c| c.is_alphabetic())
            && (s.len() >= 24 || s.chars().any(|c| !c.is_alphanumeric())))
}
fn swatch(text: &str) -> Option<egui::Color32> {
    if text.len() > 80 {
        return None;
    }
    let value = text.trim().to_ascii_lowercase();
    if let Some((name, args)) = value.split_once('(') {
        let mut parts = args.strip_suffix(')')?.split(',').map(str::trim);
        let (a, b, c) = (parts.next()?, parts.next()?, parts.next()?);
        let alpha = if matches!(name, "rgba" | "hsla") {
            let n = parts.next()?.parse::<f32>().ok()?;
            if !(0.0..=1.0).contains(&n) {
                return None;
            }
            (n * 255.).round() as u8
        } else {
            255
        };
        if parts.next().is_some() {
            return None;
        }
        let [r, g, b] = match name {
            "rgb" | "rgba" => [a.parse().ok()?, b.parse().ok()?, c.parse().ok()?],
            "hsl" | "hsla" => {
                let hue = a
                    .trim_end_matches("deg")
                    .parse::<f32>()
                    .ok()?
                    .rem_euclid(360.)
                    / 60.;
                let percent = |s: &str| {
                    s.strip_suffix('%')?
                        .trim()
                        .parse::<f32>()
                        .ok()
                        .filter(|v| (0.0..=100.).contains(v))
                        .map(|v| v / 100.)
                };
                let (sat, light) = (percent(b)?, percent(c)?);
                if !hue.is_finite() {
                    return None;
                }
                let chroma = (1. - (2. * light - 1.).abs()) * sat;
                let offset = light - chroma * 0.5;
                let x = chroma * (1. - (hue % 2. - 1.).abs());
                match hue as i32 {
                    0 => [chroma, x, 0.],
                    1 => [x, chroma, 0.],
                    2 => [0., chroma, x],
                    3 => [0., x, chroma],
                    4 => [x, 0., chroma],
                    _ => [chroma, 0., x],
                }
                .map(|v| ((v + offset) * 255.).round() as u8)
            }
            _ => return None,
        };
        return Some(egui::Color32::from_rgba_unmultiplied(r, g, b, alpha));
    }
    let code = text.trim().strip_prefix('#')?;
    if !code.bytes().all(|b| b.is_ascii_hexdigit()) {
        return None;
    }
    let value = u32::from_str_radix(code, 16).ok()?;
    let [_, r, g, b] = value.to_be_bytes();
    match code.len() {
        8 => {
            let [r, g, b, a] = value.to_be_bytes();
            Some(egui::Color32::from_rgba_unmultiplied(r, g, b, a))
        }
        6 => Some(egui::Color32::from_rgb(r, g, b)),
        3 => Some(egui::Color32::from_rgb(
            (g & 15) * 17,
            (b >> 4) * 17,
            (b & 15) * 17,
        )),
        _ => None,
    }
}

fn clean_url(s: &str) -> Option<String> {
    if s.trim().contains(char::is_whitespace) {
        return None;
    }
    let mut url = url::Url::parse(s.trim()).ok()?;
    if !matches!(url.scheme(), "https" | "http") {
        return None;
    }
    let host = url.host_str()?;
    let domain = |d: &str| {
        host == d
            || host
                .strip_suffix(d)
                .is_some_and(|prefix| prefix.ends_with('.'))
    };
    let wechat = domain("weixin.qq.com");
    let media = domain("youtube.com")
        || host == "youtu.be"
        || domain("spotify.com")
        || domain("music.163.com");
    let original = url.query()?;
    let value = original
        .split('&')
        .filter(|pair| {
            let key = url::form_urlencoded::parse(pair.as_bytes())
                .next()
                .map(|(k, _)| k.trim().to_ascii_lowercase())
                .unwrap_or_default();
            let key = key.as_str();
            let universal = key.starts_with("utm_")
                || matches!(
                    key,
                    "fbclid"
                        | "gclid"
                        | "dclid"
                        | "msclkid"
                        | "twclid"
                        | "igshid"
                        | "yclid"
                        | "mc_cid"
                        | "mc_eid"
                        | "_hsenc"
                        | "_hsmi"
                        | "mkt_tok"
                        | "vero_id"
                        | "oly_anon_id"
                        | "oly_enc_id"
                        | "rb_clickid"
                        | "s_kwcid"
                        | "wickedid"
                        | "spm"
                        | "spm_id_from"
                        | "from_spmid"
                        | "vd_source"
                        | "unique_k"
                        | "buvid"
                        | "is_story_h5"
                        | "share_source"
                        | "share_medium"
                        | "share_plat"
                        | "share_session_id"
                        | "share_tag"
                        | "share_from"
                        | "xsec_source"
                        | "xsec_token"
                        | "xhsshare"
                        | "appuid"
                        | "apptime"
                        | "tt_from"
                );
            let channel = wechat
                && matches!(
                    key,
                    "chksm"
                        | "mpshare"
                        | "scene"
                        | "srcid"
                        | "sharer_shareinfo"
                        | "sharer_shareinfo_first"
                        | "ascene"
                        | "devicetype"
                        | "version"
                        | "nettype"
                        | "abtest_cookie"
                        | "wx_header"
                        | "poc_token"
                );
            let player = media && matches!(key, "si" | "pp" | "feature");
            !(universal || channel || player)
        })
        .collect::<Vec<_>>()
        .join("&");
    if value == original {
        return None;
    }
    url.set_query((!value.is_empty()).then_some(value.as_str()));
    Some(url.into())
}
fn join_lines(s: &str) -> String {
    let mut output = String::new();
    let mut paragraph = false;
    let cjk = |c: char| matches!(c as u32,0x3000..=0x30ff|0x3400..=0x9fff|0xac00..=0xd7af|0xff00..=0xffef|0x20000..=0x2fa1f);
    let normalized = s.replace("\r\n", "\n").replace('\r', "\n");
    for line in normalized.lines().map(str::trim) {
        if line.is_empty() {
            paragraph = true;
            continue;
        }
        if !output.is_empty() {
            if paragraph {
                output.push_str("\n\n");
            } else if ["- ", "• ", "* ", "– ", "— ", "▪ "]
                .iter()
                .any(|p| line.starts_with(p))
                || line.split_once(['.', ')']).is_some_and(|(n, tail)| {
                    !n.is_empty()
                        && n.len() <= 5
                        && n.bytes().all(|b| b.is_ascii_digit())
                        && tail.starts_with(char::is_whitespace)
                })
            {
                output.push('\n');
            } else if output.ends_with('-') && line.starts_with(char::is_lowercase) {
                output.pop();
            } else if !(output.ends_with(cjk) && line.starts_with(cjk)) {
                output.push(' ');
            }
        }
        paragraph = false;
        output.push_str(line);
    }
    output
}

#[derive(Clone)]
enum Content {
    Text(String, Option<String>),
    Secret(Vec<u8>),
    Files(Vec<PathBuf>),
    Image(arboard::ImageData<'static>),
}
pub(super) struct Entry {
    uid: u64,
    note: String,
    recognized: Option<String>,
    value: Content,
    rtf: Option<Vec<u8>>,
    pinned: bool,
    thumb: Option<egui::TextureHandle>,
}
impl Entry {
    fn paste_text(&self) -> Option<&str> {
        // Quick paste sends plain text only. Do not pass rich data or values
        // that could submit a dialog, paste a command or advance keyboard focus.
        self.text()
            .filter(|s| s.len() <= 4096 && !s.contains(char::is_control) && !sensitive(s))
    }
    pub fn text(&self) -> Option<&str> {
        if let Content::Text(t, _) = &self.value {
            Some(t)
        } else {
            None
        }
    }
    fn label(&self) -> String {
        match &self.value {
            Content::Text(t, _) => t
                .chars()
                .take(180)
                .collect::<String>()
                .replace(['\r', '\n', '\t'], " "),
            Content::Secret(_) => "••••••    Скрытый текст".into(),
            Content::Files(files) => format!(
                "{} шт. · {}",
                files.len(),
                files
                    .first()
                    .and_then(|p| p.file_name())
                    .unwrap_or_default()
                    .to_string_lossy()
            ),
            Content::Image(img) => format!(
                "Изображение · {} × {}{}",
                img.width,
                img.height,
                if self.recognized.is_some() {
                    " · OCR"
                } else {
                    ""
                }
            ),
        }
    }
    fn copy(&self, clipboard: &mut Clipboard) -> Result<(), arboard::Error> {
        if let (Some(bytes), Some(text)) = (&self.rtf, self.text()) {
            return rich::write(text, bytes).ok_or(arboard::Error::ClipboardOccupied);
        }
        let write = clipboard.set().exclude_from_monitoring();
        match &self.value {
            Content::Text(t, Some(html)) => write.html(html.as_str(), Some(t.as_str())),
            Content::Text(t, None) => write.text(t.as_str()),
            Content::Secret(cipher) => {
                let text = dpapi(cipher, false)
                    .and_then(|b| String::from_utf8(b).ok())
                    .ok_or(arboard::Error::ConversionFailure)?;
                write.text(text)
            }
            Content::Files(files) => write.file_list(files),
            Content::Image(image) => write.image(image.clone()),
        }
    }
}

fn recognize(img: arboard::ImageData<'static>) -> windows::core::Result<String> {
    use windows::{
        Graphics::Imaging::{BitmapPixelFormat, SoftwareBitmap},
        Media::Ocr::OcrEngine,
        Storage::Streams::DataWriter,
    };
    let mut bgra = img.bytes.into_owned();
    for pixel in bgra.as_chunks_mut::<4>().0 {
        pixel.swap(0, 2);
    }
    let writer = DataWriter::new()?;
    writer.WriteBytes(&bgra)?;
    let pixels = writer.DetachBuffer()?;
    let bitmap = SoftwareBitmap::CreateCopyFromBuffer(
        &pixels,
        BitmapPixelFormat::Bgra8,
        img.width as i32,
        img.height as i32,
    )?;
    let text = OcrEngine::TryCreateFromUserProfileLanguages()?
        .RecognizeAsync(&bitmap)?
        .join()?
        .Text()?;
    Ok(text.to_string_lossy())
}

#[derive(Default)]
pub(super) struct Clips {
    queue: queue::Queue,
    edit: Option<edit::Draft>,
    pub volume: Option<PathBuf>,
    vault: vault::Vault,
    titles: titles::Titles,
    auto_ocr: bool,
    pub enabled: bool,
    pub history: Vec<Entry>,
    sequence: u32,
    pub query: String,
    exceptions: String,
    message: Option<&'static str>,
    pub focus: bool,
    cursor: usize,
    saved: Vec<String>,
    ocr: Option<(u64, Receiver<Option<String>>)>,
    focus_quick: bool,
    paste_requested: bool,
    pasted_sequence: u32,
    generation: u64,
    quick_generation: Option<u64>,
}

impl Extras {
    pub fn focus_clipboard(&mut self) {
        super::paste::remember();
        self.clipboard.query.clear();
        self.clipboard.focus_quick = true;
        self.clipboard.quick_generation = None;
        self.clipboard.cursor = 0;
        self.clipboard.paste_requested = false;
        self.clipboard.pasted_sequence = 0;
    }
    pub fn take_paste(&mut self) -> bool {
        std::mem::take(&mut self.clipboard.paste_requested)
    }
    pub fn paste_sequence(&self) -> u32 {
        self.clipboard.pasted_sequence
    }
}

fn verified_copy(text: &str) -> Option<u32> {
    if isolated() {
        return None;
    }
    let mut c = Clipboard::new().ok()?;
    c.set().exclude_from_monitoring().text(text).ok()?;
    // Capture the sequence number on both sides of the readback. The caller
    // must check it once more after returning focus to the recorded HWND.
    let seq = unsafe { GetClipboardSequenceNumber() };
    (seq != 0 && c.get_text().ok()? == text && unsafe { GetClipboardSequenceNumber() } == seq)
        .then_some(seq)
}
impl Clips {
    fn finish_ocr(&mut self, id: u64, text: String) {
        let Some(item) = self
            .history
            .iter_mut()
            .find(|item| item.uid == id && matches!(item.value, Content::Image(_)))
        else {
            return;
        };
        if text.trim().is_empty() || text.len() > MAX_TEXT {
            return;
        }
        // Keep the recognized text available for search on the original row.
        // Private OCR outcomes use only the existing protected representation.
        item.recognized = (!sensitive(&text)).then(|| text.trim().to_owned());
        self.generation = self.generation.wrapping_add(1);
        self.remember(text);
        self.message = Some("Распознанный текст добавлен в историю.");
    }
    fn start_ocr(&mut self, id: u64, img: arboard::ImageData<'static>) {
        if isolated() || self.ocr.is_some() {
            return;
        }
        let (tx, rx) = mpsc::channel();
        self.ocr = Some((id, rx));
        self.message = Some("Распознавание текста…");
        let _ = std::thread::Builder::new()
            .name("clipboard-ocr".into())
            .spawn(move || {
                // SAFETY: matched init/uninit on a fresh thread. No WinRT interfaces escape.
                if unsafe { RoInitialize(RO_INIT_MULTITHREADED) }.is_err() {
                    return;
                }
                let result = recognize(img).ok();
                unsafe { RoUninitialize() };
                let _ = tx.send(result);
            });
    }
    pub fn new(value: &Value) -> Self {
        let saved = value
            .as_array()
            .into_iter()
            .flatten()
            .take(MAX_PINS)
            .filter_map(|v| v.as_str().filter(|s| s.len() < 100_000).map(str::to_owned))
            .collect();
        let mut clips = Self::default();
        clips
            .exceptions
            .push_str("KeePass.exe, KeePassXC.exe, 1Password.exe, Bitwarden.exe");
        clips.saved = saved;
        clips
    }
    pub fn saved(&self) -> Option<Value> {
        (!self.saved.is_empty()).then(|| serde_json::json!(self.saved))
    }
    fn save_pins(&mut self) {
        let mut pins = Vec::new();
        for item in self.history.iter().filter(|e| e.pinned) {
            let cipher = match &item.value {
                Content::Text(t, _) => dpapi(t.as_bytes(), true),
                Content::Secret(cipher) => Some(cipher.clone()),
                _ => continue,
            };
            let Some(cipher) = cipher else {
                self.message = Some("Windows не смогла защитить историю.");
                return;
            };
            pins.push(STANDARD.encode(cipher));
        }
        self.saved = pins;
        self.message = Some("Текст сохранён под защитой Windows");
    }
    fn load_pins(&mut self) {
        let mut failed = false;
        for cipher in self.saved.clone().iter().rev() {
            let Some(text) = STANDARD
                .decode(cipher)
                .ok()
                .and_then(|b| dpapi(&b, false))
                .and_then(|b| String::from_utf8(b).ok())
                .filter(|t| t.len() <= MAX_TEXT && !t.trim().is_empty())
            else {
                failed = true;
                continue;
            };
            self.remember(text);
            if let Some(first) = self.history.first_mut() {
                first.pinned = true;
            }
        }
        if failed {
            self.message = Some("Часть записей недоступна этой учётной записи.");
        }
    }
    pub fn remember(&mut self, text: String) {
        self.insert(Content::Text(text, None));
    }
    fn insert(&mut self, value: Content) {
        let value = match value {
            Content::Text(t, html) => {
                if t.len() > MAX_TEXT || t.trim().is_empty() {
                    return;
                }
                if sensitive(&t) {
                    let Some(cipher) = dpapi(t.as_bytes(), true) else {
                        return;
                    };
                    Content::Secret(cipher)
                } else {
                    Content::Text(t, html.filter(|s| s.len() <= MAX_TEXT))
                }
            }
            Content::Files(ref items) if items.is_empty() || items.len() > 128 => return,
            Content::Image(ref image)
                if image.bytes.len() > MAX_PIXELS * 4
                    || image
                        .width
                        .checked_mul(image.height)
                        .and_then(|px| px.checked_mul(4))
                        != Some(image.bytes.len())
                    || image.bytes.is_empty() =>
            {
                return;
            }
            c => c,
        };
        let existing = self.history.iter().position(|e| match (&e.value, &value) {
            (Content::Text(a, _), Content::Text(b, _)) => a == b,
            (Content::Secret(a), Content::Secret(b)) => {
                dpapi(a, false).is_some_and(|plain| Some(plain) == dpapi(b, false))
            }
            (Content::Files(a), Content::Files(b)) => a == b,
            (Content::Image(a), Content::Image(b)) => {
                a.width == b.width && a.height == b.height && a.bytes == b.bytes
            }
            _ => false,
        });
        let (pinned, uid, note, recognized) = if let Some(i) = existing {
            let old = self.history.remove(i);
            (old.pinned, old.uid, old.note, old.recognized)
        } else {
            (false, next_transient_id(), String::new(), None)
        };
        self.generation = self.generation.wrapping_add(1);
        self.history.insert(
            0,
            Entry {
                uid,
                note,
                recognized,
                value,
                rtf: None,
                pinned,
                thumb: None,
            },
        );
        let mut pixels = 0;
        self.history.retain(|item| {
            if let Content::Image(img) = &item.value {
                pixels += img.bytes.len();
                return pixels <= 32 * 1024 * 1024;
            }
            true
        });
        while self.history.len() > LIMIT {
            let i = self
                .history
                .iter()
                .rposition(|e| !e.pinned)
                .unwrap_or(LIMIT);
            self.history.remove(i);
        }
        self.queue.inserted(&self.history);
        self.cursor = 0;
    }
    pub fn poll(&mut self) {
        if !self.enabled || isolated() {
            return;
        }
        self.flush(false);
        if let Some((id, rx)) = &self.ocr {
            let id = *id;
            match rx.try_recv() {
                Ok(Some(s)) if !s.trim().is_empty() && s.len() <= MAX_TEXT => {
                    self.ocr = None;
                    self.finish_ocr(id, s);
                }
                Err(mpsc::TryRecvError::Empty) => {}
                _ => {
                    self.ocr = None;
                    self.message = Some("Текст не найден или язык OCR недоступен.");
                }
            }
        }
        // Check privacy hints and ownership before reading any format, then
        // make sure the same owner still owns the data after all reads.
        let seq = unsafe { GetClipboardSequenceNumber() };
        if seq == 0 || seq == self.sequence {
            return;
        }
        let private = privacy_marker();
        if private || excluded(&self.exceptions, owner_name().as_deref()) {
            self.sequence = seq;
            return;
        }
        let Ok(mut c) = Clipboard::new() else {
            return;
        };
        let item = match c.get_text() {
            Ok(text) if !text.trim().is_empty() => Some(Content::Text(text, c.get().html().ok())),
            Err(arboard::Error::ClipboardOccupied) => return,
            _ => c
                .get()
                .file_list()
                .ok()
                .filter(|v| !v.is_empty())
                .map(Content::Files)
                .or_else(|| c.get_image().ok().map(Content::Image)),
        };
        let rtf = if let Some(Content::Text(text, _)) = &item
            && !sensitive(text)
            && text.len() <= MAX_TEXT
        {
            rich::read()
        } else {
            None
        };
        if unsafe { GetClipboardSequenceNumber() } != seq {
            return;
        }
        self.sequence = seq;
        self.message = None;
        if let Some(item) = item {
            let previous = self.generation;
            self.insert(item);
            if self.generation != previous
                && let Some(first) = self.history.first_mut()
            {
                first.rtf = rtf;
                if self.auto_ocr
                    && self.ocr.is_none()
                    && first.recognized.is_none()
                    && let Content::Image(img) = &first.value
                {
                    let (id, copy) = (first.uid, img.clone());
                    self.start_ocr(id, copy);
                }
            }
            self.flush(false);
        }
    }
    fn ids(&self) -> Vec<usize> {
        let query = self.query.trim().to_lowercase();
        let mut ids: Vec<_> = self
            .history
            .iter()
            .enumerate()
            .filter(|(_, e)| queue::matches(e, &query))
            .map(|(i, _)| i)
            .collect();
        ids.sort_by_key(|&i| !self.history[i].pinned);
        ids
    }
    fn options(&mut self, ui: &mut Ui) {
        self.storage_options(ui);
        if self.enabled {
            self.queue.options(ui);
        }
        if ui
            .checkbox(&mut self.auto_ocr, "Распознавать картинки на ПК")
            .changed()
        {
            self.generation = self.generation.wrapping_add(1);
        }
        ui.label("Не запоминать из приложений");
        if ui
            .add(
                TextEdit::singleline(&mut self.exceptions)
                    .char_limit(1024)
                    .desired_width(216.)
                    .hint_text("Браузер.exe, Мессенджер.exe"),
            )
            .changed()
        {
            self.generation = self.generation.wrapping_add(1);
        }
        ui.add(Label::new("Если источник неизвестен и есть исключения, запись пропускается. Защита распознаёт не все пароли.").wrap());
        if self.enabled
            && self
                .history
                .iter()
                .any(|e| e.pinned && matches!(e.value, Content::Text(..) | Content::Secret(_)))
            && ui
                .button("Сохранить закреплённый текст")
                .on_hover_text("Снимок под защитой DPAPI для этой учётной записи Windows")
                .clicked()
        {
            self.save_pins();
            ui.close();
        }
        if !self.saved.is_empty() {
            if self.enabled && ui.button("Загрузить сохранённые").clicked() {
                self.load_pins();
                ui.close();
            }
            if ui.button("Забыть сохранённые").clicked() {
                self.saved.clear();
                self.message = Some("Снимок убран из текущей раскладки");
                ui.close();
            }
        }
        if ui
            .button(if self.vault.active {
                "Очистить защищённую историю"
            } else {
                "Очистить список сеанса"
            })
            .clicked()
        {
            self.history.clear();
            self.queue = queue::Queue::default();
            self.edit = None;
            self.generation = self.generation.wrapping_add(1);
            self.message = None;
            self.flush(true);
            self.ocr = None;
            ui.close();
        }
    }

    pub fn ui(&mut self, ui: &mut Ui) {
        self.titles.poll();
        self.titles.retain(&self.history);
        ui.horizontal_wrapped(|ui| {
            if ui
                .add_enabled(
                    !isolated(),
                    egui::Checkbox::new(
                        &mut self.enabled,
                        if self.vault.active {
                            "История с DPAPI"
                        } else {
                            "История до выхода"
                        },
                    ),
                )
                .changed()
            {
                self.message = None;
                if self.vault.active {
                    self.flush(true);
                    self.vault.active = false;
                }
                self.history.clear();
                self.queue = queue::Queue::default();
                self.edit = None;
                self.ocr = None;
                self.query.clear();
                if self.enabled {
                    self.sequence = unsafe { GetClipboardSequenceNumber() };
                    self.focus = true;
                }
            }
            ui.menu_button("···", |ui| {
                ui.set_width(230.);
                self.options(ui);
            });
        });
        if isolated() {
            ui.weak("Буфер Windows недоступен в тестовом профиле.");
            return;
        }
        if !self.enabled {
            if let Some(message) = self.message {
                ui.weak(message);
            }
            ui.weak("Для сохранения между запусками выберите «Открыть историю с DPAPI» в меню.");
            ui.weak("До 30 записей. Текст, ссылки, файлы и изображения хранятся в памяти. Пароли могут попасть в историю.");
            if !self.saved.is_empty() {
                ui.weak("Есть сохранённый текст. После включения загрузите его через меню.");
            }
            return;
        }
        if self.edit.is_some() {
            self.edit_ui(ui);
            return;
        }
        let edit = ui.add(
            TextEdit::singleline(&mut self.query)
                .desired_width(f32::INFINITY)
                .hint_text("Поиск по истории"),
        );
        let quick = ui.ctx().viewport_id() == crate::widgets::Key::Quick(true).id();
        if (quick && self.focus_quick) || self.focus {
            edit.request_focus();
            if quick {
                self.focus_quick = false;
            }
            self.focus = false;
        }
        if edit.changed() {
            self.cursor = 0;
        }
        let stable = quick && self.quick_generation == Some(self.generation);
        let queued = self.toolbar(ui, quick, stable);
        if queued.copy.is_some() || queued.paste.is_some() {
            self.query.clear();
        }
        let ids = self.ids();
        if ids.is_empty() {
            ui.weak(if self.history.is_empty() {
                "Здесь появятся новые записи."
            } else {
                "Ничего не найдено."
            });
            return;
        }
        let nav = edit.has_focus() || edit.lost_focus();
        let hit = |key| nav && ui.input(|i| i.key_pressed(key));
        let up = hit(egui::Key::ArrowUp);
        let down = hit(egui::Key::ArrowDown);
        self.cursor = self.cursor.min(ids.len() - 1);
        if up {
            self.cursor = (self.cursor + ids.len() - 1) % ids.len();
        }
        if down {
            self.cursor = (self.cursor + 1) % ids.len();
        }
        let enter = hit(egui::Key::Enter);
        let ctrl = ui.input(|i| i.modifiers.ctrl);
        let mut copy = queued
            .copy
            .or_else(|| (enter && !ctrl).then_some(ids[self.cursor]));
        let mut paste = queued
            .paste
            .or_else(|| (quick && enter && ctrl).then_some(ids[self.cursor]));
        if quick {
            self.quick_generation = Some(self.generation);
        }
        let mut transform = queued.text;
        let mut image = None;
        let mut remove = None;
        ui.weak(self.message.unwrap_or(if quick {
            "↑ ↓  Выбор   ·   Enter  Копировать   ·   Ctrl + Enter  Вставить"
        } else {
            "↑ ↓  Выбор   ·   Enter  Копировать"
        }));
        let pins = self.history.iter().filter(|e| e.pinned).count();
        ScrollArea::vertical().show(ui, |ui| {
            for (pos, &i) in ids.iter().enumerate() {
                let item = &mut self.history[i];
                ui.push_id(item.uid, |ui| {
                    ui.horizontal(|ui| {
                        let (rect, row) = ui.allocate_exact_size(
                            vec2((ui.available_width() - if quick{144.}else{52.}).max(64.),36.),
                            Sense::click(),
                        );
                        if self.cursor == pos {
                            ring(ui, rect, 11);
                            if up || down {
                                row.scroll_to_me(None);
                            }
                        } else if row.hovered() {
                            ui.painter().rect_filled(rect, 11, well(ui));
                        }
                        let icon = egui::Rect::from_center_size(
                            rect.left_center() + vec2(20., 0.),
                            vec2(26., 26.),
                        );
                        let color = item.text().and_then(swatch);
                        ui.painter()
                            .rect_filled(icon, 8, color.unwrap_or_else(|| well(ui)));
                        if let Content::Image(img) = &item.value {
                            let thumb = item.thumb.get_or_insert_with(|| {
                                let image = egui::ColorImage::from_rgba_unmultiplied(
                                    [img.width, img.height],
                                    &img.bytes,
                                );
                                ui.ctx()
                                    .load_texture("clip", image, egui::TextureOptions::LINEAR)
                            });
                            ui.painter().image(
                                thumb.id(),
                                icon,
                                egui::Rect::from_min_max(pos2(0., 0.), pos2(1., 1.)),
                                egui::Color32::WHITE,
                            );
                        } else if color.is_none() {
                            let glyph = if item.pinned {
                                "\u{e718}"
                            } else {
                                match &item.value {
                                    Content::Secret(_) => "\u{e72e}",
                                    Content::Files(_) => "\u{e8b7}",
                                    Content::Text(t, _) if t.starts_with("http") => "\u{e71b}",
                                    _ => "\u{e8d2}",
                                }
                            };
                            ui.painter().text(
                                icon.center(),
                                Align2::CENTER_CENTER,
                                glyph,
                                symbols(14.),
                                quiet(ui),
                            );
                        }
                        let font = FontId::proportional(13.);
                        let line = crate::style::ellipsis(
                            ui,
                            &if !item.note.is_empty(){format!("{}  ·  {}",item.note,item.label())}else if let Some(title)=self.titles.label(item.text()){format!("{title}  ·  {}",item.label())}else if item.rtf.is_some(){format!("RTF  ·  {}",item.label())}else{item.label()},
                            font.clone(),
                            rect.width() - 48.,
                        );
                        ui.painter().text(
                            rect.left_center() + vec2(40., 0.),
                            Align2::LEFT_CENTER,
                            line,
                            font,
                            ui.visuals().text_color(),
                        );
                        if let Some(label)=self.queue.badge(item.uid){
                            let rect=egui::Rect::from_center_size(icon.center(),vec2(27.,24.));
                            ui.painter().rect_filled(rect,8,accent(ui));
                            ui.painter().text(rect.center(),Align2::CENTER_CENTER,label,bold(12.),on_accent(ui));
                        }
                        if row
                            .on_hover_cursor(egui::CursorIcon::PointingHand)
                            .clicked()
                        {
                            self.cursor = pos;
                            if ctrl||self.queue.selecting(){self.queue.toggle(item.uid);}else{copy=Some(i);}
                        }
                        if quick && ui.add_enabled(stable && item.paste_text().is_some(), Button::new("Вставить"))
                            .on_hover_text("Вставить строку в прежнее поле. Для полей UI Automation используется Ctrl + V. Если фокус изменился, останется только копия.")
                            .on_disabled_hover_text("Можно вставить только обычную строку до 4 КБ без скрытых данных.")
                            .clicked(){
                            paste=Some(i);
                        }
                        ui.menu_button("···", |ui| {
                            if ui.button(if item.text().is_some(){"Править текст и примечание"}else{"Изменить примечание"}).clicked(){
                                self.edit=Some(edit::Draft::from_entry(item));self.message=None;ui.close();
                            }
                            if let Some(s)=item.text(){self.titles.button(ui,s);}
                            if let Some(s)=&item.recognized && ui.button("Копировать распознанный текст").clicked(){
                                transform=Some(s.clone());ui.close();
                            }
                            if let Content::Image(img) = &item.value
                                && ui
                                    .add_enabled(
                                        self.ocr.is_none(),
                                        Button::new("Распознать текст на ПК"),
                                    )
                                    .clicked()
                            {
                                image = Some((item.uid,img.clone()));
                                ui.close();
                            }
                            if !matches!(item.value, Content::Image(_))
                                && ui
                                    .add_enabled(
                                        item.pinned || pins < MAX_PINS,
                                        Button::new(if item.pinned {
                                            "Открепить"
                                        } else {
                                            "Закрепить вверху"
                                        }),
                                    )
                                    .clicked()
                            {
                                item.pinned = !item.pinned;
                                self.generation=self.generation.wrapping_add(1);
                                ui.close();
                            }
                            if let Some(t) = item.text() {
                                let mut apply = |label: &str, value: String| {
                                    if ui.button(label).clicked() {
                                        transform = Some(value);
                                        ui.close();
                                    }
                                };
                                apply("Только текст", t.to_owned());
                                apply("ПРОПИСНЫЕ", t.to_uppercase());
                                apply("строчные", t.to_lowercase());
                                apply(
                                    "Убрать лишние пробелы",
                                    t.split_whitespace().collect::<Vec<_>>().join(" "),
                                );
                                if t.contains('\n') {
                                    apply("Склеить строки PDF", join_lines(t));
                                }
                                if let Some(clean) = clean_url(t) {
                                    apply("Без меток отслеживания", clean);
                                }
                                if let Ok(v) = serde_json::from_str::<Value>(t)
                                    && (v.is_array() || v.is_object())
                                {
                                    apply(
                                        "Форматировать JSON",
                                        serde_json::to_string_pretty(&v).unwrap_or_default(),
                                    );
                                    apply("Сжать JSON", v.to_string());
                                }
                            }
                            if ui.button("Убрать из списка").clicked() {
                                remove = Some(i);
                                ui.close();
                            }
                        });
                    })
                });
            }
        });
        if let Some((id, img)) = image {
            self.start_ocr(id, img);
        }
        if let Some(index) = paste {
            self.paste_requested = false;
            self.pasted_sequence = 0;
            if !stable || self.quick_generation != Some(self.generation) {
                self.message = Some("Список изменился. Выберите запись ещё раз.");
            } else if let Some(text) = self.history[index].paste_text() {
                if let Some(seq) = verified_copy(text) {
                    self.paste_requested = true;
                    self.pasted_sequence = seq;
                    if queued.paste == Some(index) {
                        self.queue_delivered(index);
                    }
                    self.message = None;
                } else {
                    self.message = Some("Не удалось проверить запись. Вставка отменена.");
                }
            } else {
                self.message = Some("Для этой записи доступно только копирование.");
            }
        } else if copy.is_some() || transform.is_some() {
            let result = Clipboard::new().and_then(|mut c| match transform {
                Some(text) => c.set().exclude_from_monitoring().text(text),
                None => self.history[copy.unwrap()].copy(&mut c),
            });
            if result.is_ok()
                && let Some(index) = queued.copy
            {
                self.queue_delivered(index);
            }
            self.message = Some(if result.is_ok() {
                "Скопировано. Для вставки нажмите Ctrl + V."
            } else {
                "Не удалось скопировать запись."
            });
            edit.request_focus();
        }
        if let Some(index) = remove {
            self.generation = self.generation.wrapping_add(1);
            self.history.remove(index);
            self.queue.trim(&self.history);
        }
        self.flush(false);
    }
}

// Only an explicit, single request from the native host controls can read
// text. Follow the same privacy hints as the history panel and reject changes
// of owner between the permission check and the end of the read.
impl Extras {
    pub(crate) fn widget_clip(&self, expected: u32) -> Result<Value, String> {
        if isolated() {
            return Err("Буфер недоступен в тестовом режиме".into());
        }
        let seq = unsafe { GetClipboardSequenceNumber() };
        if seq != expected
            || seq == 0
            || privacy_marker()
            || excluded(&self.clipboard.exceptions, owner_name().as_deref())
        {
            return Err("Программа запретила чтение буфера".into());
        }
        let t = Clipboard::new()
            .and_then(|mut c| c.get_text())
            .map_err(|_| "В буфере нет текста")?;
        if t.trim().is_empty()
            || t.len() > 16384
            || sensitive(&t)
            || unsafe { GetClipboardSequenceNumber() } != seq
        {
            return Err(
                "Буфер изменился, не содержит подходящего текста или содержит личные данные".into(),
            );
        }
        let (kind, label) = if url::Url::parse(t.trim())
            .is_ok_and(|url| matches!(url.scheme(), "http" | "https"))
        {
            ("url", "Ссылка")
        } else if serde_json::from_str::<Value>(t.trim())
            .is_ok_and(|v| v.is_object() || v.is_array())
        {
            ("json", "JSON")
        } else {
            ("text", "Текст")
        };
        Ok(
            serde_json::json!({"hasText":true,"hasImage":false,"text":t,"content":t,"kind":kind,"type":kind,"kindLabel":label,
            "length":t.chars().count(),"chars":t.chars().count(),"lineCount":t.lines().count(),"lines":t.lines().count(),"preview":t.chars().take(160).collect::<String>()}),
        )
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn parity04_color_formats() {
        assert_eq!(
            swatch("#11223380"),
            Some(egui::Color32::from_rgba_unmultiplied(17, 34, 51, 128))
        );
        assert_eq!(swatch("rgb(16, 185, 129)"), swatch("#10b981"));
        assert_eq!(swatch("hsl(0, 100%, 50%)"), swatch("#f00"));
        assert_eq!(swatch("HSL(120, 100%, 50%)"), swatch("#0f0"));
        assert!(swatch("rgb(310, 2, 4)").is_none());
        assert!(swatch("hsl(120, nan%, 10%)").is_none());
    }
    #[test]
    fn parity04_tracking_params_are_host_scoped() {
        assert_eq!(
            clean_url("https://mp.weixin.qq.com/s?keep=%2F&poc_token=xx&scene=4&spm=test#part")
                .as_deref(),
            Some("https://mp.weixin.qq.com/s?keep=%2F#part")
        );
        assert_eq!(
            clean_url("https://youtu.be/sample?si=xx&t=2").as_deref(),
            Some("https://youtu.be/sample?t=2")
        );
        assert!(clean_url("https://notyoutube.com/test?si=useful").is_none());
        assert!(clean_url("https://example.invalid/test?scene=4&si=useful").is_none());
    }
    #[test]
    fn parity04_pdf_lists_and_cjk() {
        assert_eq!(
            join_lines("示例\n文本\n\n1. Первая\n2. Вторая"),
            "示例文本\n\n1. Первая\n2. Вторая"
        );
    }
    #[test]
    fn parity04_clipboard_queue_is_explicit_in_options() {
        let mut c = Clips::new(&Value::Null);
        c.enabled = true;
        c.remember("Первая".into());
        c.remember("Вторая".into());
        let labels = rendered_labels(|ui| c.options(ui));
        assert!(labels.contains("Очередь вставки"), "{labels}");
    }
    #[test]
    fn parity04_clipboard_semantic_filters() {
        let mut c = Clips::new(&Value::Null);
        for s in [
            "https://example.invalid/page",
            "Конверт",
            "#abc",
            "[\n1,2\n]",
            "mail@example.invalid",
        ] {
            c.remember(s.into());
        }
        for (filter, index) in [("ссылки", 4), ("цвета", 2), ("код", 1), ("почта", 0)]
        {
            c.query = format!("тип:{filter}");
            assert_eq!(c.ids(), vec![index]);
        }
    }
    #[test]
    fn quick_paste_is_single_line_and_never_runs_in_test_profile() {
        let mut c = Clips::new(&Value::Null);
        for t in [
            "пароль = test-value",
            "строка\nдругая",
            "вкладка\tзначение",
            "123456",
        ] {
            c.remember(t.into());
            assert!(c.history[0].paste_text().is_none());
        }
        c.remember("Привет".into());
        assert_eq!(c.history[0].paste_text(), Some("Привет"));
        assert!(verified_copy("Привет").is_none());
    }
    #[test]
    fn dpapi_pin_snapshot_is_explicit_and_masked() {
        let mut c = Clips::new(&Value::Null);
        c.remember("пароль = unit-test".into());
        c.remember("Простой текст".into());
        assert!(c.history[1].text().is_none());
        assert!(!c.history[1].label().contains("unit-test"));
        c.history[0].pinned = true;
        c.history[1].pinned = true;
        assert!(c.saved().is_none());
        c.save_pins();
        let value = c.saved().unwrap();
        assert!(!value.to_string().contains("unit-test"));
        assert!(!value.to_string().contains("Простой"));
        let mut loaded = Clips::new(&value);
        assert!(!loaded.enabled);
        assert!(loaded.history.is_empty());
        loaded.load_pins();
        assert_eq!(loaded.history[0].text(), Some("Простой текст"));
        assert_eq!(loaded.history.len(), 2);
        assert!(loaded.history[1].text().is_none());
    }
    #[test]
    fn excluded_and_transforms() {
        assert!(excluded("app.exe, Ctrl", Some("ctrl.exe")));
        assert!(excluded("app.exe", None));
        assert!(!excluded("app.exe", Some("other.exe")));
        assert_eq!(
            clean_url("https://example.test/x?utm_source=foo&abc=42&gclid=8#top").as_deref(),
            Some("https://example.test/x?abc=42#top")
        );
        assert_eq!(swatch("#f90"), swatch("#ff9900"));
        assert_eq!(
            join_lines("Пере-\nнос строки\nпробел\n\n• ещё"),
            "Перенос строки пробел\n\n• ещё"
        );
    }
}
