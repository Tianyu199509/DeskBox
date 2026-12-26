//! A persistent child process keeps Shell icon handlers and image decoding off the UI process.
use eframe::egui::ColorImage;
use std::{
    io::{self, BufRead, Read, Write},
    os::windows::{io::AsRawHandle, process::CommandExt},
    path::{Path, PathBuf},
    process::{Child, Command, Stdio},
    ptr,
    sync::mpsc::{self, Receiver},
    time::Duration,
};
use windows_sys::Win32::{
    Foundation::{CloseHandle, HANDLE},
    System::JobObjects::*,
};

fn thumbnail(path: &Path) -> Option<ColorImage> {
    if !matches!(
        path.extension()?.to_str()?.to_ascii_lowercase().as_str(),
        "jpg" | "jpeg" | "png" | "bmp" | "webp" | "gif"
    ) {
        return None;
    }
    let meta = path.symlink_metadata().ok()?;
    if !meta.is_file() || meta.len() > 24 * 1024 * 1024 {
        return None;
    }
    let mut reader = image::ImageReader::open(path)
        .ok()?
        .with_guessed_format()
        .ok()?;
    let mut limits = image::Limits::default();
    limits.max_image_width = Some(8192);
    limits.max_image_height = Some(8192);
    limits.max_alloc = Some(128 * 1024 * 1024);
    reader.limits(limits);
    let pic = reader.decode().ok()?;
    let rgba = if pic.width() > 96 || pic.height() > 96 {
        pic.thumbnail(96, 96)
    } else {
        pic
    }
    .into_rgba8();
    Some(ColorImage::from_rgba_unmultiplied(
        [rgba.width() as usize, rgba.height() as usize],
        &rgba,
    ))
}
fn allowed(path: &Path) -> bool {
    match std::env::var_os("GLIDE_RUST_TEST_PROFILE") {
        Some(dir) => Path::new(&dir)
            .canonicalize()
            .ok()
            .zip(path.canonicalize().ok())
            .is_some_and(|(root, item)| item.starts_with(root)),
        None => path.is_absolute(),
    }
}
pub fn serve() -> io::Result<()> {
    let mut input = io::stdin().lock();
    let mut output = io::stdout().lock();
    loop {
        let mut data = vec![];
        if input.by_ref().take(131073).read_until(b'\n', &mut data)? == 0 {
            return Ok(());
        }
        if data.len() > 131072 {
            return Err(io::ErrorKind::InvalidData.into());
        }
        let (path, images): (PathBuf, bool) = serde_json::from_slice(&data)?;
        let image = if allowed(&path) {
            (if images { thumbnail(&path) } else { None }).or_else(|| crate::shell::icon(&path))
        } else {
            None
        };
        if let Some(pic) = image {
            let [w, h] = pic.resolution();
            output.write_all(&[w as u8, h as u8])?;
            let bytes: Vec<_> = pic.pixels().iter().flat_map(|p| p.to_array()).collect();
            output.write_all(&bytes)?;
        } else {
            output.write_all(&[0, 0])?
        }
        output.flush()?;
    }
}
fn read_one(r: &mut impl Read) -> io::Result<Option<ColorImage>> {
    let mut header = [0; 2];
    r.read_exact(&mut header)?;
    let [w, h] = header.map(usize::from);
    if w == 0 && h == 0 {
        return Ok(None);
    }
    if w == 0 || h == 0 || w > 128 || h > 128 {
        return Err(io::ErrorKind::InvalidData.into());
    }
    let mut data = vec![0; w * h * 4];
    r.read_exact(&mut data)?;
    Ok(Some(ColorImage::from_rgba_premultiplied([w, h], &data)))
}
struct Server {
    child: Child,
    job: HANDLE,
    rx: Receiver<Option<ColorImage>>,
}
impl Drop for Server {
    fn drop(&mut self) {
        // The job is private, only the icon helper belongs to it.
        if !self.job.is_null() {
            unsafe {
                CloseHandle(self.job);
            }
        }
        let _ = self.child.kill();
        let _ = self.child.wait();
    }
}
impl Server {
    fn open() -> io::Result<Self> {
        let child = Command::new(std::env::current_exe()?)
            .arg("--thumbnail-worker")
            .creation_flags(0x08000000)
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::null())
            .spawn()?;
        let (tx, rx) = mpsc::channel();
        let mut s = Self {
            child,
            job: unsafe { CreateJobObjectW(ptr::null(), ptr::null()) },
            rx,
        };
        let limits = JOBOBJECT_EXTENDED_LIMIT_INFORMATION {
            ProcessMemoryLimit: 256 * 1024 * 1024,
            BasicLimitInformation: JOBOBJECT_BASIC_LIMIT_INFORMATION {
                ActiveProcessLimit: 1,
                LimitFlags: JOB_OBJECT_LIMIT_ACTIVE_PROCESS
                    | JOB_OBJECT_LIMIT_PROCESS_MEMORY
                    | JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                    | JOB_OBJECT_LIMIT_DIE_ON_UNHANDLED_EXCEPTION,
                ..Default::default()
            },
            ..Default::default()
        };
        if s.job.is_null()
            || unsafe {
                SetInformationJobObject(
                    s.job,
                    JobObjectExtendedLimitInformation,
                    ptr::from_ref(&limits).cast(),
                    size_of_val(&limits) as u32,
                ) == 0
                    || AssignProcessToJobObject(s.job, s.child.as_raw_handle()) == 0
            }
        {
            return Err(io::Error::last_os_error());
        }
        let mut output = s.child.stdout.take().unwrap();
        std::thread::spawn(move || {
            while let Ok(pic) = read_one(&mut output) {
                if tx.send(pic).is_err() {
                    break;
                }
            }
        });
        Ok(s)
    }
    fn query(&mut self, path: &Path, images: bool) -> io::Result<Option<ColorImage>> {
        let mut data = serde_json::to_vec(&(path, images))?;
        data.push(b'\n');
        if data.len() > 131072 {
            return Err(io::ErrorKind::InvalidInput.into());
        }
        self.child.stdin.as_mut().unwrap().write_all(&data)?;
        self.rx
            .recv_timeout(Duration::from_secs(5))
            .map_err(|_| io::ErrorKind::TimedOut.into())
    }
}
#[derive(Default)]
pub struct Worker(Option<Server>);
impl Worker {
    pub fn icon(&mut self, path: &Path, images: bool) -> Option<ColorImage> {
        if cfg!(test) {
            return thumbnail(path);
        }
        if self.0.is_none() {
            self.0 = Server::open().ok();
        }
        let result = self.0.as_mut()?.query(path, images);
        if result.is_err() {
            self.0 = None;
        }
        result.ok().flatten()
    }
}
#[test]
fn bounds_and_aspect() {
    let d = tempfile::tempdir().unwrap();
    let p = d.path().join("фон.png");
    image::RgbaImage::new(480, 240).save(&p).unwrap();
    assert_eq!(thumbnail(&p).unwrap().resolution(), [96, 48]);
    assert!(read_one(&mut &[255, 1][..]).is_err());
    assert!(read_one(&mut &[1, 1, 0][..]).is_err());
    assert!(read_one(&mut &[0, 0][..]).unwrap().is_none());
}
