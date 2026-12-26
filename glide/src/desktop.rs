//! Native backdrops, wallpaper and opt-in local Windows integration.
use crate::{style::*, workspace::Desk};
use eframe::egui::*;
use std::{
    path::Path,
    ptr,
    sync::mpsc::{self, Receiver},
    time::Instant,
};
use windows_sys::Win32::{
    Foundation::HWND,
    Graphics::Dwm::*,
    System::{Registry::*, Threading::GetCurrentThreadId},
    UI::{Controls::MARGINS, WindowsAndMessaging::*},
};
#[derive(Default)]
pub struct Desktop {
    requested: Option<(u8, bool, usize)>,
    last: Option<Instant>,
    supported: bool,
    image: Option<TextureHandle>,
    loaded: bool,
    update: Option<Receiver<Result<String, String>>>,
    update_status: String,
    release: Option<String>,
}
struct Paint {
    surface: u8,
    dark: bool,
    done: bool,
}
// Only this UI thread's own Glide windows are eligible for compositor changes.
unsafe extern "system" fn decorate(h: HWND, p: isize) -> i32 {
    let paint = unsafe { &mut *(p as *mut Paint) };
    let mut name = [0; 256];
    let len = unsafe { GetWindowTextW(h, name.as_mut_ptr(), 256) };
    if len <= 0 || !String::from_utf16_lossy(&name[..len as usize]).starts_with("Glide Rust") {
        return 1;
    }
    let typ: u32 = match paint.surface {
        1 => 2,
        2 => 3,
        _ => 1,
    };
    let dark = u32::from(paint.dark);
    let edge = if typ > 1 { -1 } else { 0 };
    let margins = MARGINS {
        cxLeftWidth: edge,
        cxRightWidth: edge,
        cyTopHeight: edge,
        cyBottomHeight: edge,
    };
    unsafe {
        DwmSetWindowAttribute(
            h,
            DWMWA_USE_IMMERSIVE_DARK_MODE as u32,
            ptr::from_ref(&dark).cast(),
            4,
        );
        if DwmSetWindowAttribute(
            h,
            DWMWA_SYSTEMBACKDROP_TYPE as u32,
            ptr::from_ref(&typ).cast(),
            4,
        ) >= 0
            && DwmExtendFrameIntoClientArea(h, &margins) >= 0
        {
            paint.done = true;
        }
    }
    1
}
fn decode(bytes: &[u8]) -> Result<ColorImage, String> {
    if bytes.len() > 24 * 1024 * 1024 {
        return Err("Допустимый размер изображения до 24 МБ".into());
    }
    let mut r = image::ImageReader::new(std::io::Cursor::new(bytes))
        .with_guessed_format()
        .map_err(|e| e.to_string())?;
    let mut lim = image::Limits::default();
    lim.max_image_width = Some(12000);
    lim.max_image_height = Some(12000);
    lim.max_alloc = Some(192 * 1024 * 1024);
    r.limits(lim);
    let pic = r.decode().map_err(|_| "Не удалось прочитать изображение")?;
    let rgba = if pic.width() > 4096 || pic.height() > 4096 {
        pic.thumbnail(4096, 4096)
    } else {
        pic
    }
    .into_rgba8();
    Ok(ColorImage::from_rgba_unmultiplied(
        [rgba.width() as usize, rgba.height() as usize],
        rgba.as_raw(),
    ))
}
fn photo(file: &Path) -> Result<ColorImage, String> {
    if !file
        .metadata()
        .is_ok_and(|m| m.is_file() && m.len() <= 24 * 1024 * 1024)
    {
        return Err("Выберите изображение до 24 МБ".into());
    }
    decode(&std::fs::read(file).map_err(|e| e.to_string())?)
}
fn crop(target: Rect, canvas: Rect, size: Vec2) -> Rect {
    let scale = (canvas.width() / size.x).max(canvas.height() / size.y);
    let full = Rect::from_center_size(canvas.center(), size * scale);
    let map = |pos: Pos2| ((pos - full.min) / full.size()).to_pos2();
    Rect::from_min_max(map(target.min), map(target.max))
}
impl Desk {
    pub fn background(&mut self, ui: &Ui) {
        let surface = self.options.surface;
        let target = ui.ctx().content_rect();
        let state = (
            surface,
            self.layout.dark,
            ui.input(|i| i.raw.viewports.len()),
        );
        let sys = &mut self.system;
        if !crate::testing()
            && (sys.requested != Some(state)
                || ((1..=2).contains(&surface)
                    && sys.last.is_none_or(|t| t.elapsed().as_secs() >= 3)))
        {
            let mut paint = Paint {
                surface,
                dark: self.layout.dark,
                done: false,
            };
            unsafe {
                EnumThreadWindows(
                    GetCurrentThreadId(),
                    Some(decorate),
                    ptr::from_mut(&mut paint) as isize,
                );
            }
            sys.supported = paint.done;
            sys.requested = Some(state);
            sys.last = Some(Instant::now());
        }
        let mut glass = matches!(surface, 1 | 2) && sys.supported;
        if surface == 3 {
            if !sys.loaded {
                sys.loaded = true;
                if let Ok(pic) = photo(&self.path.with_file_name("wallpaper.png")) {
                    sys.image = Some(ui.ctx().load_texture(
                        "Glide background",
                        pic,
                        TextureOptions::LINEAR,
                    ));
                }
            }
            if let Some(tex) = &sys.image {
                let (window, canvas) = ui.input(|i| {
                    let w = i.viewport().inner_rect.unwrap_or(target);
                    let whole = i
                        .raw
                        .viewports
                        .values()
                        .filter_map(|v| v.inner_rect)
                        .filter(|r| r.left() > -30000.)
                        .fold(w, |a, b| a.union(b));
                    (w, whole)
                });
                ui.painter().image(
                    tex.id(),
                    target,
                    crop(window, canvas, tex.resolution_vec2()),
                    Color32::WHITE,
                );
                glass = true;
            }
        }
        if glass {
            let a = (self.options.dim as f32 * 2.55) as u8;
            let shade = if self.layout.dark {
                Color32::from_rgba_unmultiplied(24, 25, 41, a)
            } else {
                Color32::from_rgba_unmultiplied(244, 241, 252, a)
            };
            ui.painter().rect_filled(target, 0, shade);
        } else {
            backdrop(ui)
        }
    }
    pub fn appearance(&mut self, ui: &mut Ui) {
        ui.horizontal_wrapped(|ui| {
            for (i, s) in ["Smooth", "Mica", "Acrylic", "Панорама"]
                .into_iter()
                .enumerate()
            {
                ui.selectable_value(&mut self.options.surface, i as u8, s);
            }
        });
        if self.options.surface == 3 {
            if ui.button("Выбрать фон…").clicked()
                && let Some(p) = rfd::FileDialog::new()
                    .add_filter("Изображения", &["png", "jpg", "jpeg", "webp"])
                    .pick_file()
            {
                let result = photo(&p).and_then(|pic| {
                    let rgba: Vec<_> = pic
                        .pixels()
                        .iter()
                        .flat_map(|p| p.to_srgba_unmultiplied())
                        .collect();
                    use image::ImageEncoder;
                    let mut buf = vec![];
                    image::codecs::png::PngEncoder::new(&mut buf)
                        .write_image(
                            &rgba,
                            pic.width() as u32,
                            pic.height() as u32,
                            image::ExtendedColorType::Rgba8,
                        )
                        .map_err(|e| e.to_string())?;
                    if buf.len() > 24 * 1024 * 1024 {
                        return Err("Выберите фон меньшего разрешения".into());
                    }
                    let mut tmp = tempfile::NamedTempFile::new_in(self.path.parent().unwrap())
                        .map_err(|e| e.to_string())?;
                    std::io::Write::write_all(&mut tmp, &buf).map_err(|e| e.to_string())?;
                    tmp.persist(self.path.with_file_name("wallpaper.png"))
                        .map_err(|e| e.to_string())?;
                    self.system.image = Some(ui.ctx().load_texture(
                        "Glide background",
                        pic,
                        TextureOptions::LINEAR,
                    ));
                    self.system.loaded = true;
                    Ok(())
                });
                self.files.notice.check(result);
            }
            ui.weak("Одно локальное изображение для всех открытых панелей.");
        } else if self.options.surface != 0 && !self.system.supported {
            ui.weak("Системный эффект недоступен. Используется фон Smooth.");
        }
        if self.options.surface != 0 {
            ui.add(
                Slider::new(&mut self.options.dim, 20..=95)
                    .text("Плотность тонировки")
                    .suffix("%"),
            );
        }
        ui.add_space(12.);
    }
    pub fn check_updates(&mut self, ui: &mut Ui) {
        let sys = &mut self.system;
        if let Some(answer) = sys.update.as_ref().and_then(|rx| rx.try_recv().ok()) {
            sys.update = None;
            match answer {
                Ok(version) => {
                    sys.update_status = format!("Доступна версия {version}");
                    sys.release = Some(version);
                }
                Err(s) => sys.update_status = s,
            }
        }
        if ui
            .add_enabled(
                !crate::testing() && sys.update.is_none(),
                Button::new("Проверить обновления на GitHub"),
            )
            .clicked()
        {
            let (tx, rx) = mpsc::channel();
            sys.update = Some(rx);
            sys.update_status = "Идёт проверка…".into();
            sys.release = None;
            std::thread::spawn(move || {
                let result = crate::http::request(
                    windows::core::w!("api.github.com"),
                    443,
                    "/repos/Falmz/Glide/releases?per_page=50",
                    "GET",
                    "Accept: application/vnd.github+json\r\n",
                    &[],
                    2 * 1024 * 1024,
                )
                .map_err(str::to_owned)
                .and_then(|bytes| latest(&bytes, env!("CARGO_PKG_VERSION")));
                let _ = tx.send(result);
            });
        }
        ui.weak(&sys.update_status);
        if let Some(v) = &sys.release {
            ui.hyperlink_to(
                "Открыть страницу выпуска",
                format!("https://github.com/Falmz/Glide/releases/tag/rust-v{v}"),
            );
        }
    }
    pub fn windows_settings(&mut self, ui: &mut Ui) {
        ui.add_space(10.);
        caption(ui, "WINDOWS");
        ui.add_enabled_ui(!crate::testing(), |ui| {
            for (action, label) in [
                (Action::Start, "Запуск при входе в Windows"),
                (Action::Menu, "Пункт Glide Rust в меню рабочего стола"),
                (Action::Link, "Открывать ссылки glide-rust://"),
            ] {
                let mut active = action.enabled();
                if ui.checkbox(&mut active, label).changed() {
                    self.files.notice.check(action.set(active));
                }
            }
        });
        ui.weak("Настройки Windows действуют для вашей учётной записи и текущего пути к EXE.");
    }
}
fn version(s: &str) -> Option<[u32; 3]> {
    let mut a = s.split('.');
    let v = [
        a.next()?.parse().ok()?,
        a.next()?.parse().ok()?,
        a.next()?.parse().ok()?,
    ];
    a.next().is_none().then_some(v)
}
fn latest(b: &[u8], current: &str) -> Result<String, String> {
    let releases: Vec<serde_json::Value> =
        serde_json::from_slice(b).map_err(|_| "Ошибка ответа GitHub")?;
    let v = releases
        .iter()
        .filter(|e| e["draft"] != true && e["prerelease"] != true)
        .filter_map(|e| version(e["tag_name"].as_str()?.strip_prefix("rust-v")?))
        .max()
        .ok_or("Выпусков Glide Rust пока нет")?;
    if v > version(current).unwrap_or_default() {
        Ok(format!("{}.{}.{}", v[0], v[1], v[2]))
    } else {
        Err("Установлена актуальная версия".into())
    }
}
#[derive(Clone, Copy)]
enum Action {
    Start,
    Menu,
    Link,
}
fn wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain([0]).collect()
}
const MENU: &str = r"Software\Classes\DesktopBackground\Shell\GlideRust";
impl Action {
    fn entry(self) -> (&'static str, &'static str) {
        match self {
            Self::Start => (
                r"Software\Microsoft\Windows\CurrentVersion\Run",
                "GlideRust",
            ),
            Self::Link => (r"Software\Classes\glide-rust\shell\open\command", ""),
            Self::Menu => (
                r"Software\Classes\DesktopBackground\Shell\GlideRust\command",
                "",
            ),
        }
    }
    fn read(self) -> Option<Vec<u16>> {
        if crate::testing() {
            return None;
        }
        let (path, value) = self.entry();
        let mut data = vec![0u16; 32768];
        let mut bytes = (data.len() * 2) as u32;
        let code = unsafe {
            RegGetValueW(
                HKEY_CURRENT_USER,
                wide(path).as_ptr(),
                wide(value).as_ptr(),
                RRF_RT_REG_SZ,
                ptr::null_mut(),
                data.as_mut_ptr().cast(),
                &mut bytes,
            )
        };
        if code == 0 {
            data.truncate(bytes as usize / 2);
            Some(data)
        } else {
            None
        }
    }
    fn enabled(self) -> bool {
        self.read()
            .is_some_and(|v| command_line(self).is_ok_and(|s| wide(&s) == v))
    }
    fn set(self, on: bool) -> Result<(), String> {
        if crate::testing() {
            return Err("Изолированный режим".into());
        }
        let path = command_line(self)?;
        if self.read().is_some_and(|v| v != wide(&path)) {
            return Err("Запись принадлежит другой копии программы".into());
        }
        let (key, value) = self.entry();
        fn update(key: &str, name: &str, data: Option<&str>) -> Result<(), String> {
            let k = wide(key);
            let v = wide(name);
            let code = unsafe {
                if let Some(text) = data {
                    let buf = wide(text);
                    RegSetKeyValueW(
                        HKEY_CURRENT_USER,
                        k.as_ptr(),
                        v.as_ptr(),
                        REG_SZ,
                        buf.as_ptr().cast(),
                        (buf.len() * 2) as u32,
                    )
                } else {
                    RegDeleteKeyValueW(HKEY_CURRENT_USER, k.as_ptr(), v.as_ptr())
                }
            };
            if code == 0 || (data.is_none() && code == 2) {
                Ok(())
            } else {
                Err(std::io::Error::from_raw_os_error(code as i32).to_string())
            }
        }
        update(key, value, on.then_some(path.as_str()))?;
        if matches!(self, Self::Link) {
            const URI: &str = r"Software\Classes\glide-rust";
            update(URI, "", on.then_some("URL:Glide Rust"))?;
            update(URI, "URL Protocol", on.then_some(""))?;
            if !on {
                for k in [
                    key,
                    r"Software\Classes\glide-rust\shell\open",
                    r"Software\Classes\glide-rust\shell",
                    URI,
                ] {
                    unsafe {
                        RegDeleteKeyW(HKEY_CURRENT_USER, wide(k).as_ptr());
                    }
                }
            }
        }
        if matches!(self, Self::Menu) {
            update(MENU, "", on.then_some("Открыть Glide Rust"))?;
            if !on {
                unsafe {
                    RegDeleteKeyW(HKEY_CURRENT_USER, wide(key).as_ptr());
                    RegDeleteKeyW(HKEY_CURRENT_USER, wide(MENU).as_ptr());
                }
            }
        }
        Ok(())
    }
}
fn command_line(action: Action) -> Result<String, String> {
    let p = std::env::current_exe().map_err(|e| e.to_string())?;
    let extra = if matches!(action, Action::Link) {
        r#" --open-link "%1""#
    } else {
        ""
    };
    Ok(format!(r#""{}"{extra}"#, p.display()))
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn rust_channel_only() {
        let data=br#"[{"tag_name":"v9.9.9"},{"tag_name":"rust-v0.4.0","prerelease":true},{"tag_name":"rust-v0.10.1"},{"tag_name":"rust-v0.8.1"}]"#;
        assert_eq!(latest(data, "0.3.0").unwrap(), "0.10.1");
        assert!(latest(data, "0.10.1").is_err());
        assert!(version("0.4.2/foo").is_none());
    }
    #[test]
    fn background_alignment() {
        let left = Rect::from_min_size(pos2(-100., 0.), vec2(100., 100.));
        let right = left.translate(vec2(100., 0.));
        let a = crop(left, left.union(right), vec2(300., 100.));
        let b = crop(right, left.union(right), vec2(300., 100.));
        assert_eq!(a.right(), b.left());
        assert!(a.left() >= 0. && b.right() <= 1.);
        assert!(decode(b"not an image").is_err());
    }
    #[test]
    fn test_mode_never_touches_registry() {
        assert!(Action::Start.set(true).is_err());
        assert!(Action::Menu.set(false).is_err());
    }
}
