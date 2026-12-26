//! Copy virtual attachments from browsers and mail clients. Only a deliberate
//! menu click reads descriptors. File contents are requested after confirmation.
//! A clipboard object never crosses an apartment or enters the saved layout.
use super::{
    file_size,
    operations::{self, Receipt, Result},
};
use crate::style;
use eframe::egui::{Context, Label, Ui};
use std::{
    collections::HashSet,
    fs::File,
    io::{Read, Seek, Write},
    mem::{offset_of, size_of},
    path::PathBuf,
    sync::{
        Arc,
        mpsc::{self, Receiver},
    },
};
use windows::Win32::{
    Foundation::HGLOBAL,
    Storage::FileSystem::{FILE_ATTRIBUTE_DIRECTORY, FILE_ATTRIBUTE_REPARSE_POINT},
    System::{
        Com::{
            DVASPECT_CONTENT, FORMATETC, IDataObject, STGMEDIUM, TYMED_HGLOBAL, TYMED_ISTORAGE,
            TYMED_ISTREAM,
        },
        DataExchange::{GetClipboardSequenceNumber, RegisterClipboardFormatW},
        Memory::{GlobalLock, GlobalSize, GlobalUnlock},
        Ole::{OleGetClipboard, OleInitialize, OleUninitialize, ReleaseStgMedium},
    },
    UI::Shell::{
        CFSTR_FILECONTENTS, CFSTR_FILEDESCRIPTORW, FD_ATTRIBUTES, FD_FILESIZE, FILEDESCRIPTORW,
    },
};
use windows::core::PCWSTR;

const COUNT: usize = 64;
const MAX_FILE: u64 = 64 << 20;
const MAX_ALL: u64 = 256 << 20;
const GROUP_LIMIT: usize = 4 + size_of::<FILEDESCRIPTORW>() * COUNT + 4096;
const CHANGED: &str = "Буфер обмена изменился. Выберите вложения заново.";
const LIMIT: &str = "Превышен лимит вложений. До 64 МиБ на файл и 256 МиБ суммарно.";
const TRUNCATED: &str = "Размер вложения не совпадает с описанием.";
const UNAVAILABLE: &str = "Нет виртуальных файлов. Скопируйте вложения в почте или браузере.";
fn err(e: impl std::fmt::Display) -> String {
    e.to_string()
}

#[derive(Clone, Debug, Eq, PartialEq)]
struct Item {
    name: String,
    size: Option<u64>,
}

fn parse(group: &[u8]) -> Result<Vec<Item>> {
    let count = group
        .first_chunk::<4>()
        .map(|b| u32::from_le_bytes(*b) as usize)
        .ok_or(UNAVAILABLE)?;
    if count == 0 || count > COUNT {
        return Err("Выберите от 1 до 64 вложений".into());
    }
    let size = size_of::<FILEDESCRIPTORW>();
    if group.len() < 4 + count * size {
        return Err("Список вложений повреждён".into());
    }
    let mut seen = HashSet::new();
    let mut items = Vec::with_capacity(count);
    for descriptor in group[4..].chunks_exact(size).take(count) {
        let word = |at: usize| u32::from_le_bytes(descriptor[at..at + 4].try_into().unwrap());
        let flags = word(offset_of!(FILEDESCRIPTORW, dwFlags));
        let attrs = word(offset_of!(FILEDESCRIPTORW, dwFileAttributes));
        if flags & FD_ATTRIBUTES.0 as u32 != 0
            && attrs & (FILE_ATTRIBUTE_DIRECTORY.0 | FILE_ATTRIBUTE_REPARSE_POINT.0) != 0
        {
            return Err("Папки и системные ссылки не поддерживаются".into());
        }
        let words = descriptor[offset_of!(FILEDESCRIPTORW, cFileName)..]
            .as_chunks::<2>()
            .0;
        let end = words
            .iter()
            .position(|w| *w == [0, 0])
            .ok_or("Нет конца имени вложения")?;
        let utf16: Vec<_> = words[..end]
            .iter()
            .map(|w| u16::from_le_bytes(*w))
            .collect();
        let name = String::from_utf16(&utf16).map_err(err)?;
        if !operations::valid_name(&name)
            || name.contains([
                '\u{202a}', '\u{202b}', '\u{202c}', '\u{202d}', '\u{202e}', '\u{2066}', '\u{2067}',
                '\u{2068}', '\u{2069}',
            ])
            || matches!(
                name.to_ascii_lowercase().as_str(),
                "desktop.ini" | "thumbs.db" | "autorun.inf"
            )
        {
            return Err("Недопустимое имя или путь вложения".into());
        }
        if !seen.insert(name.to_lowercase()) {
            return Err(format!("Повтор имени вложения — {name}"));
        }
        let size = (flags & FD_FILESIZE.0 as u32 != 0).then(|| {
            (u64::from(word(offset_of!(FILEDESCRIPTORW, nFileSizeHigh))) << 32)
                | u64::from(word(offset_of!(FILEDESCRIPTORW, nFileSizeLow)))
        });
        if size.is_some_and(|n| n > MAX_FILE) {
            return Err(LIMIT.into());
        }
        items.push(Item { name, size });
    }
    Ok(items)
}

struct Apartment;
impl Drop for Apartment {
    fn drop(&mut self) {
        unsafe { OleUninitialize() };
    }
}
struct Medium(STGMEDIUM);
impl Drop for Medium {
    fn drop(&mut self) {
        // SAFETY: the owner is unique even when pUnkForRelease is supplied.
        unsafe { ReleaseStgMedium(&mut self.0) };
    }
}
struct Locked(HGLOBAL);
impl Drop for Locked {
    fn drop(&mut self) {
        unsafe {
            let _ = GlobalUnlock(self.0);
        }
    }
}

const GLOBAL: u32 = TYMED_HGLOBAL.0 as u32;
const STREAM: u32 = TYMED_ISTREAM.0 as u32;
const STORAGE: u32 = TYMED_ISTORAGE.0 as u32;
impl Medium {
    fn contents(data: &IDataObject, index: i32) -> Result<Self> {
        // Older mail providers accept only one exact medium at a time.
        for kind in [STREAM | GLOBAL | STORAGE, STREAM, GLOBAL, STORAGE] {
            if let Ok(medium) = Self::get(data, CFSTR_FILECONTENTS, index, kind) {
                return Ok(medium);
            }
        }
        Err(UNAVAILABLE.into())
    }
    fn get(data: &IDataObject, format: PCWSTR, index: i32, kind: u32) -> Result<Self> {
        // SAFETY: the registered format name is a static NUL-terminated literal.
        let clipboard_id = unsafe { RegisterClipboardFormatW(format) };
        if clipboard_id == 0 {
            return Err(UNAVAILABLE.into());
        }
        Self::request(data, clipboard_id as u16, index, kind)
    }
    fn request(data: &IDataObject, clipboard_id: u16, index: i32, kind: u32) -> Result<Self> {
        let spec = FORMATETC {
            cfFormat: clipboard_id,
            dwAspect: DVASPECT_CONTENT.0,
            lindex: index,
            tymed: kind,
            ..Default::default()
        };
        unsafe { data.GetData(&spec) }.map(Self).map_err(err)
    }
    fn global<T>(&self, limit: usize, read: impl FnOnce(&[u8]) -> Result<T>) -> Result<T> {
        if self.0.tymed != GLOBAL {
            return Err(UNAVAILABLE.into());
        }
        // SAFETY: tymed selects hGlobal. The medium owns the allocation throughout
        // this call. The read-only view is bounded by GlobalSize and cannot escape.
        unsafe {
            let handle = self.0.u.hGlobal;
            if handle.is_invalid() {
                return Err(UNAVAILABLE.into());
            }
            let length = GlobalSize(handle);
            if length > limit {
                return Err(LIMIT.into());
            }
            if length == 0 {
                return read(&[]);
            }
            let ptr = GlobalLock(handle);
            if ptr.is_null() {
                return Err(UNAVAILABLE.into());
            }
            let _lock = Locked(handle);
            read(std::slice::from_raw_parts(ptr.cast(), length))
        }
    }
    fn transfer(&self, expected: Option<u64>, limit: u64, writer: &mut impl Write) -> Result<u64> {
        if expected.is_some_and(|length| length > limit) {
            return Err(LIMIT.into());
        }
        let n = match self.0.tymed {
            GLOBAL => self.global(MAX_FILE as usize + 4096, |data| {
                // GlobalSize may include allocator padding. Respect explicit sizes.
                let bytes = expected.unwrap_or(data.len() as u64);
                if bytes > limit {
                    return Err(LIMIT.into());
                }
                let content = data.get(..bytes as usize).ok_or(TRUNCATED)?;
                writer.write_all(content).map_err(err)?;
                Ok(bytes)
            })?,
            STREAM => {
                // SAFETY: tymed selects pstm. The medium retains its COM reference.
                let stream = unsafe { &self.0.u.pstm }.as_ref().ok_or(UNAVAILABLE)?;
                let mut buf = vec![0u8; 64 << 10];
                let mut bytes = 0u64;
                loop {
                    let mut count = 0u32;
                    // SAFETY: the output buffer is live for its full reported length.
                    let hr = unsafe {
                        stream.Read(buf.as_mut_ptr().cast(), buf.len() as u32, Some(&mut count))
                    };
                    hr.ok().map_err(err)?;
                    if count == 0 {
                        break;
                    }
                    bytes += u64::from(count);
                    if bytes > limit {
                        return Err(LIMIT.into());
                    }
                    if expected.is_some_and(|n| n < bytes) {
                        return Err(TRUNCATED.into());
                    }
                    writer
                        .write_all(buf.get(..count as usize).ok_or(TRUNCATED)?)
                        .map_err(err)?;
                    if hr == windows::Win32::Foundation::S_FALSE {
                        break;
                    }
                }
                bytes
            }
            STORAGE => {
                // IStorage is a tree, not a byte stream. Rebuilding the compound
                // container can change sector padding and therefore its length.
                let storage = unsafe { &self.0.u.pstg }.as_ref().ok_or(UNAVAILABLE)?;
                return super::compound::write(storage, limit, writer);
            }
            _ => return Err("Неподдерживаемый формат содержимого вложения".into()),
        };
        if expected.is_some_and(|size| size != n) {
            return Err(TRUNCATED.into());
        }
        Ok(n)
    }
}

#[derive(Clone, Debug, PartialEq, Eq)]
struct Snapshot {
    sequence: u32,
    items: Vec<Item>,
}

fn clipboard<T>(run: impl FnOnce(&IDataObject, Snapshot) -> Result<T>) -> Result<T> {
    if crate::testing() {
        return Err("В тестовом профиле буфер обмена недоступен".into());
    }
    // SAFETY: OLE initialization, calls and cleanup occur on the same worker.
    unsafe { OleInitialize(None) }.map_err(err)?;
    let _apartment = Apartment;
    let sequence = unsafe { GetClipboardSequenceNumber() };
    let data = unsafe { OleGetClipboard() }.map_err(|_| UNAVAILABLE)?;
    let items = Medium::get(&data, CFSTR_FILEDESCRIPTORW, -1, GLOBAL)
        .map_err(|_| UNAVAILABLE)?
        .global(GROUP_LIMIT, parse)?;
    if sequence == 0 || sequence != unsafe { GetClipboardSequenceNumber() } {
        return Err(CHANGED.into());
    }
    run(&data, Snapshot { sequence, items })
}

#[derive(Clone)]
pub(super) struct Request {
    dropped: Option<Arc<Vec<File>>>,
    dir: PathBuf,
    snapshot: Snapshot,
    selected: Vec<bool>,
}
impl Request {
    fn total(&self) -> u64 {
        self.snapshot
            .items
            .iter()
            .zip(&self.selected)
            .filter(|(_, yes)| **yes)
            .map(|(item, _)| item.size.unwrap_or(0))
            .sum()
    }
    pub fn save(self, record: impl FnMut(Result<Receipt>)) -> Result<()> {
        if let Some(files) = &self.dropped {
            return self.write_files(
                &self.snapshot,
                |index, size, limit, out| {
                    let mut input = &files[index as usize];
                    input.rewind().map_err(err)?;
                    let copied = std::io::copy(&mut input.take(limit + 1), out).map_err(err)?;
                    if copied > limit || size != Some(copied) {
                        return Err(TRUNCATED.into());
                    }
                    Ok(copied)
                },
                record,
            );
        }
        clipboard(|data, snapshot| {
            self.save_from(&snapshot, |index| Medium::contents(data, index), record)
        })
    }
    fn save_from(
        &self,
        current: &Snapshot,
        mut get: impl FnMut(i32) -> Result<Medium>,
        record: impl FnMut(Result<Receipt>),
    ) -> Result<()> {
        self.write_files(
            current,
            |index, size, limit, out| get(index)?.transfer(size, limit, out),
            record,
        )
    }
    fn write_files(
        &self,
        current: &Snapshot,
        mut read: impl FnMut(i32, Option<u64>, u64, &mut File) -> Result<u64>,
        mut record: impl FnMut(Result<Receipt>),
    ) -> Result<()> {
        if &self.snapshot != current || current.items.len() != self.selected.len() {
            return Err(CHANGED.into());
        }
        if self.total() > MAX_ALL {
            return Err(LIMIT.into());
        }
        if !self.dir.is_absolute() || !operations::local_meta(&self.dir)?.is_dir() {
            return Err("Недоступная папка назначения".into());
        }
        let mut jobs = Vec::new();
        for (index, item) in current.items.iter().enumerate() {
            if !self.selected[index] {
                continue;
            }
            let target = self.dir.join(&item.name);
            if target.try_exists().map_err(err)? {
                return Err(format!("Имя занято — {}", item.name));
            }
            jobs.push((index, item, target));
        }
        if jobs.is_empty() {
            return Err("Выберите вложения".into());
        }
        let stage = operations::stage(&self.dir)?;
        let mut remaining = MAX_ALL;
        let mut ready = Vec::new();
        for (index, item, target) in jobs {
            let path = stage.path().join(index.to_string());
            let mut out = File::create_new(&path).map_err(err)?;
            remaining -= read(index as i32, item.size, MAX_FILE.min(remaining), &mut out)
                .map_err(|e| format!("{} — {e}", item.name))?;
            out.sync_all().map_err(err)?;
            drop(out);
            // Treat external content as internet-originated even if the source
            // omitted zone information. Never publish an unmarked attachment.
            let mut zone = File::create_new(operations::zone_stream(&path))
                .map_err(|_| "Выберите диск с поддержкой метки зоны безопасности (NTFS)")?;
            zone.write_all(b"[ZoneTransfer]\r\nZoneId=3\r\n")
                .and_then(|_| zone.sync_all())
                .map_err(err)?;
            ready.push((path, target));
        }
        for (path, target) in ready {
            record(
                operations::commit(&path, &target).map(|()| Receipt::created("Вложение", target)),
            );
        }
        Ok(())
    }
}

pub(super) struct Dialog {
    loading: Receiver<Result<Request>>,
    value: Option<Result<Request>>,
}
impl Dialog {
    pub(super) fn dropped_into(&self, folder: &std::path::Path) -> bool {
        matches!(&self.value,Some(Ok(request)) if request.dir==folder && request.dropped.is_some())
    }
    pub(super) fn from_drop(data: &IDataObject, dir: PathBuf) -> Result<Self> {
        let mut items =
            Medium::get(data, CFSTR_FILEDESCRIPTORW, -1, GLOBAL)?.global(GROUP_LIMIT, parse)?;
        if items.iter().filter_map(|item| item.size).sum::<u64>() > MAX_ALL {
            return Err(LIMIT.into());
        }
        let mut files = Vec::with_capacity(items.len());
        let mut remaining = MAX_ALL;
        for (index, item) in items.iter_mut().enumerate() {
            // An OLE source can release all data as soon as Drop returns. Keep
            // anonymous, delete-on-close files until the user chooses Save.
            let mut out = tempfile::tempfile().map_err(err)?;
            let copied = Medium::contents(data, index as i32)?.transfer(
                item.size,
                remaining.min(MAX_FILE),
                &mut out,
            )?;
            item.size = Some(copied);
            remaining -= copied;
            files.push(out);
        }
        Ok(Self {
            loading: mpsc::channel().1,
            value: Some(Ok(Request {
                dir,
                selected: vec![true; items.len()],
                snapshot: Snapshot { sequence: 0, items },
                dropped: Some(Arc::new(files)),
            })),
        })
    }
    pub fn new(ctx: &Context, dir: PathBuf) -> Self {
        let (tx, loading) = mpsc::channel();
        let id = ctx.viewport_id();
        let ctx = ctx.clone();
        std::thread::spawn(move || {
            let result = clipboard(|_, snapshot| {
                Ok(Request {
                    selected: vec![true; snapshot.items.len()],
                    dropped: None,
                    snapshot,
                    dir,
                })
            });
            let _ = tx.send(result);
            ctx.request_repaint_of(id);
        });
        Self {
            loading,
            value: None,
        }
    }
    pub fn ui(&mut self, ui: &mut Ui) -> Option<Request> {
        style::caption(ui, "Вставить вложения");
        if self.value.is_none() {
            self.value = match self.loading.try_recv() {
                Err(mpsc::TryRecvError::Empty) => None,
                Err(_) => Some(Err(UNAVAILABLE.into())),
                Ok(v) => Some(v),
            };
        }
        let request = match self.value.as_mut() {
            None => {
                ui.spinner();
                return None;
            }
            Some(Err(e)) => {
                ui.label(e.as_str());
                return None;
            }
            Some(Ok(v)) => v,
        };
        ui.add(Label::new(request.dir.display().to_string()).truncate())
            .on_hover_text(request.dir.display().to_string());
        ui.weak("Копии без замены файлов. Лимит 64 МиБ на файл, всего 256 МиБ. Источник может загрузить содержимое из интернета.");
        for (index, item) in request.snapshot.items.iter().enumerate() {
            ui.push_id(index, |ui| {
                ui.horizontal(|ui| {
                    ui.checkbox(
                        &mut request.selected[index],
                        item.size
                            .map_or_else(|| "Размер неизвестен".into(), file_size),
                    );
                    ui.add(Label::new(&item.name).truncate())
                        .on_hover_text(&item.name);
                });
            });
        }
        let count = request.selected.iter().filter(|v| **v).count();
        if request.total() > MAX_ALL {
            ui.label(LIMIT);
        } else if count > 0 && style::primary(ui, &format!("Сохранить · {count}")).clicked()
        {
            return Some(request.clone());
        }
        None
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::{fs, mem::ManuallyDrop, path::Path};
    use windows::Win32::{
        System::{
            Com::STGMEDIUM_0,
            Memory::{GMEM_MOVEABLE, GMEM_ZEROINIT, GlobalAlloc},
        },
        UI::Shell::SHCreateMemStream,
    };

    // Fixtures are entirely in memory. No OleGetClipboard, registration,
    // shell window, or external source is touched by these tests.
    fn descriptors(names: &[(&str, u64)]) -> Vec<u8> {
        let size = size_of::<FILEDESCRIPTORW>();
        let mut data = vec![0; 4 + size * names.len()];
        data[..4].copy_from_slice(&(names.len() as u32).to_le_bytes());
        for (bytes, (name, n)) in data[4..].chunks_exact_mut(size).zip(names) {
            bytes[..4].copy_from_slice(&(FD_FILESIZE.0 | FD_ATTRIBUTES.0).to_le_bytes());
            bytes[64..68].copy_from_slice(&((*n >> 32) as u32).to_le_bytes());
            bytes[68..72].copy_from_slice(&(*n as u32).to_le_bytes());
            for (slot, c) in bytes[72..]
                .as_chunks_mut::<2>()
                .0
                .iter_mut()
                .zip(name.encode_utf16())
            {
                slot.copy_from_slice(&c.to_le_bytes());
            }
        }
        data
    }
    fn stream(bytes: &[u8]) -> Medium {
        // SAFETY: SHCreateMemStream creates its own backing store. The
        // reference is transferred to ReleaseStgMedium in the normal path.
        let pstm = unsafe { SHCreateMemStream(Some(bytes)) };
        assert!(pstm.is_some());
        Medium(STGMEDIUM {
            tymed: STREAM,
            u: STGMEDIUM_0 {
                pstm: ManuallyDrop::new(pstm),
            },
            ..Default::default()
        })
    }
    fn global(bytes: &[u8]) -> Medium {
        unsafe {
            let h = GlobalAlloc(GMEM_MOVEABLE | GMEM_ZEROINIT, bytes.len()).unwrap();
            let ptr = GlobalLock(h);
            assert!(!ptr.is_null());
            std::ptr::copy_nonoverlapping(bytes.as_ptr(), ptr.cast(), bytes.len());
            let _ = GlobalUnlock(h);
            Medium(STGMEDIUM {
                tymed: GLOBAL,
                u: STGMEDIUM_0 { hGlobal: h },
                ..Default::default()
            })
        }
    }
    fn fixture(dir: &Path) -> Request {
        let bytes = descriptors(&[("Пример 1.txt", 3), ("письмо.eml", 5)]);
        let items = global(&bytes).global(GROUP_LIMIT, parse).unwrap();
        Request {
            dir: dir.to_owned(),
            dropped: None,
            snapshot: Snapshot {
                sequence: 13,
                items,
            },
            selected: vec![true, true],
        }
    }
    #[test]
    fn synthetic_data_object_serves_descriptors_and_contents_without_clipboard() {
        use windows::Win32::UI::Shell::SHCreateDataObject;
        // A private COM object in this test's STA. The two arbitrary format IDs
        // are local to it and are never registered or published.
        unsafe { OleInitialize(None) }.unwrap();
        let _apartment = Apartment;
        let data: IDataObject = unsafe { SHCreateDataObject(None, None, None) }.unwrap();
        let make = |id: u16, index: i32, bytes: &[u8]| {
            let spec = FORMATETC {
                cfFormat: id,
                lindex: index,
                tymed: GLOBAL,
                dwAspect: DVASPECT_CONTENT.0,
                ..Default::default()
            };
            let medium = global(bytes);
            unsafe { data.SetData(&spec, &medium.0, true) }.unwrap();
            std::mem::forget(medium);
        };
        make(0xf210, -1, &descriptors(&[("тест.txt", 3)]));
        make(0xf211, 0, b"abc");
        let items = Medium::request(&data, 0xf210, -1, GLOBAL)
            .unwrap()
            .global(GROUP_LIMIT, parse)
            .unwrap();
        assert_eq!(items[0].name, "тест.txt");
        let mut bytes = Vec::new();
        Medium::request(&data, 0xf211, 0, GLOBAL)
            .unwrap()
            .transfer(items[0].size, MAX_FILE, &mut bytes)
            .unwrap();
        assert_eq!(bytes, b"abc");
    }
    #[test]
    fn descriptors_reject_paths_duplicates_attributes_and_lies() {
        assert_eq!(size_of::<FILEDESCRIPTORW>(), 592);
        assert_eq!(offset_of!(FILEDESCRIPTORW, cFileName), 72);
        for bad in [
            "",
            "..",
            "../x",
            "x/y",
            r"..\test",
            r"C:\тест",
            "x:ads",
            "NUL.txt",
            "COM5",
            "a.",
            "desktop.ini",
            "x\u{202e}fdp.exe",
        ] {
            assert!(parse(&descriptors(&[(bad, 1)])).is_err(), "{bad:?}");
        }
        assert!(parse(&descriptors(&[("x", 1), ("X", 2)])).is_err());
        assert!(parse(&descriptors(&[("x", MAX_FILE + 1)])).is_err());
        assert!(parse(&descriptors(&[("x", 1 << 32)])).is_err());
        assert!(parse(&[0xff; 4]).is_err());
        let mut bad = descriptors(&[("x", 1)]);
        assert!(parse(&bad[..bad.len() - 1]).is_err());
        bad[4 + 36] = 0x10;
        assert!(parse(&bad).is_err());
        bad[4 + 36] = 0;
        bad[4 + 72..].fill(1);
        assert!(parse(&bad).is_err());
    }
    #[test]
    fn stream_and_global_limits_and_exact_sizes() {
        let mut content = Vec::new();
        assert!(stream(b"abcd").transfer(Some(3), 5, &mut content).is_err());
        assert!(stream(b"ab").transfer(Some(3), 5, &mut content).is_err());
        assert!(stream(b"abcd").transfer(None, 3, &mut content).is_err());
        assert!(global(b"abcd").transfer(None, 3, &mut content).is_err());
        let bytes = vec![42; 135000];
        let mut result = Vec::new();
        assert_eq!(
            stream(&bytes)
                .transfer(None, MAX_FILE, &mut result)
                .unwrap(),
            135000
        );
        assert_eq!(result, bytes);
    }
    #[test]
    fn staged_virtual_files_keep_zone_and_names_and_support_undo() {
        let folder = tempfile::tempdir().unwrap();
        let req = fixture(folder.path());
        let mut history = Vec::new();
        req.save_from(
            &req.snapshot,
            |i| {
                Ok(if i == 0 {
                    stream(b"abc")
                } else {
                    global(b"email")
                })
            },
            |item| history.push(item.unwrap()),
        )
        .unwrap();
        assert_eq!(history.len(), 2);
        for (item, bytes) in history
            .iter_mut()
            .zip([b"abc".as_slice(), b"email".as_slice()])
        {
            assert_eq!(fs::read(&item.output).unwrap(), bytes);
            let label = fs::read_to_string(operations::zone_stream(&item.output)).unwrap();
            assert!(label.contains("ZoneId=3"));
            item.undo().unwrap();
            assert!(!item.output.exists());
        }
    }
    #[test]
    fn stale_selection_and_partial_transfer_never_publish_or_overwrite() {
        let folder = tempfile::tempdir().unwrap();
        let mut req = fixture(folder.path());
        let mut stale = req.snapshot.clone();
        stale.sequence += 1;
        assert!(req.save_from(&stale, |_| panic!(), |_| panic!()).is_err());
        let got = req.save_from(
            &req.snapshot,
            |i| {
                if i == 0 {
                    Ok(global(b"abc"))
                } else {
                    Err("нет данных".into())
                }
            },
            |_| panic!(),
        );
        assert!(got.is_err());
        assert_eq!(fs::read_dir(folder.path()).unwrap().count(), 0);
        let existing = folder.path().join("Пример 1.txt");
        fs::write(&existing, "keep").unwrap();
        assert!(
            req.save_from(&req.snapshot, |_| panic!(), |_| panic!())
                .is_err()
        );
        req.selected[0] = false;
        req.save_from(
            &req.snapshot,
            |index| {
                assert_eq!(index, 1);
                Ok(stream(b"email"))
            },
            |item| assert!(item.is_ok()),
        )
        .unwrap();
        assert_eq!(fs::read(existing).unwrap(), b"keep");
        assert_eq!(
            fs::read(folder.path().join("письмо.eml")).unwrap(),
            b"email"
        );
    }
}
