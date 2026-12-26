//! Display and controls for the date card's slideshow. One in-flight operation
//! per card. Never replace the visible texture while waiting for the next one.
use super::feeds::{self, Entry, PhotoResult, Provider};
use super::*;
use crate::files::operations::local_meta;
use std::{
    fs,
    io::{Cursor, Read},
    path::{Component, Prefix},
    sync::mpsc::{self, Receiver, TryRecvError},
    time::Instant,
};

#[derive(Serialize, Deserialize, Default, PartialEq, Eq, Clone, Copy)]
enum Focus {
    #[default]
    Center,
    Top,
    Bottom,
    Left,
    Right,
}
#[derive(Serialize, Deserialize, Default, PartialEq, Eq, Clone, Copy)]
enum Transition {
    Off,
    #[default]
    Fade,
    Slide,
    Zoom,
}
#[derive(Serialize, Deserialize, Default, PartialEq, Eq, Clone, Copy)]
enum Ink {
    #[default]
    Auto,
    Light,
    Dark,
    Theme,
}

#[derive(Serialize, Deserialize)]
#[serde(default)]
pub(super) struct Album {
    folder: Option<PathBuf>,
    provider: Provider,
    period: u32,
    index: usize,
    paused: bool,
    shuffled: bool,
    fit: bool,
    focus: Focus,
    transition: Transition,
    duration: u32,
    ink: Ink,
    opacity: u8,
    shade: u8,
    controls: bool,
    #[serde(skip)]
    player: Player,
}
impl Default for Album {
    fn default() -> Self {
        Self {
            folder: None,
            provider: Provider::Local,
            period: 300,
            index: 0,
            paused: false,
            shuffled: false,
            fit: false,
            focus: Focus::Center,
            transition: Transition::Fade,
            duration: 650,
            ink: Ink::Auto,
            opacity: 100,
            shade: 34,
            controls: true,
            player: Player::default(),
        }
    }
}
struct Frame {
    tex: TextureHandle,
    luma: f32,
    tint: Color32,
    meta: Entry,
}
struct Ready {
    image: ColorImage,
    luma: f32,
}
enum Response {
    List(PhotoResult<Vec<Entry>>),
    Frame(usize, PhotoResult<Ready>),
}
#[derive(Default)]
struct Player {
    entries: Vec<Entry>,
    requested: Option<usize>,
    fetching: Option<Receiver<Response>>,
    active: Option<Frame>,
    previous: Option<Frame>,
    transition_start: Option<Instant>,
    changed: Option<Instant>,
    fetched: Option<Instant>,
    error: Option<&'static str>,
    failures: usize,
    history: Vec<usize>,
    pending_refresh: bool,
}
fn local(p: &Path) -> bool {
    let mut parts = p.components();
    matches!(parts.next(),Some(Component::Prefix(prefix)) if matches!(prefix.kind(),Prefix::Disk(_)))
        && p.is_absolute()
        && parts.all(|c| match c {
            Component::RootDir => true,
            Component::Normal(n) => !n.to_string_lossy().contains(':'),
            _ => false,
        })
        && p.ancestors()
            .take_while(|x| x.parent().is_some())
            .all(|x| local_meta(x).is_ok())
}
fn supported(p: &Path) -> bool {
    p.extension().and_then(|s| s.to_str()).is_some_and(|x| {
        matches!(
            x.to_ascii_lowercase().as_str(),
            "png" | "jpg" | "jpeg" | "webp" | "bmp" | "gif"
        )
    })
}
fn list(
    provider: Provider,
    paths: Vec<PathBuf>,
    folder: Option<PathBuf>,
) -> PhotoResult<Vec<Entry>> {
    if provider != Provider::Local {
        return feeds::fetch(&provider);
    }
    let entries = if let Some(p) = folder {
        if !local(&p) {
            return Err("Папка недоступна локально");
        }
        let mut files = fs::read_dir(p)
            .map_err(|_| "Не удалось прочитать папку")?
            .take(20_000)
            .flatten()
            .map(|e| e.path())
            .filter(|p| supported(p))
            .take(4096)
            .collect::<Vec<_>>();
        files.sort_unstable();
        files
    } else {
        paths
    };
    let out = entries
        .into_iter()
        .filter(|p| supported(p))
        .take(4096)
        .map(Entry::local)
        .collect::<Vec<_>>();
    if out.is_empty() {
        Err("Нет подходящих фотографий")
    } else {
        Ok(out)
    }
}
fn picture(item: &Entry) -> PhotoResult<Ready> {
    const TOO_LARGE: &str = "Фотография больше 32 МБ";
    const BAD: &str = "Не удалось открыть фотографию";
    let b = if item.remote.is_empty() {
        let p = &item.path;
        if !local(p) {
            return Err("Фотография недоступна локально");
        }
        let file = fs::File::open(p).map_err(|_| BAD)?;
        const LIMIT: u64 = 32 << 20;
        if file.metadata().map_err(|_| BAD)?.len() > LIMIT {
            return Err(TOO_LARGE);
        }
        let mut buf = Vec::new();
        file.take(LIMIT + 1)
            .read_to_end(&mut buf)
            .map_err(|_| BAD)?;
        if buf.len() > LIMIT as usize {
            return Err(TOO_LARGE);
        }
        buf
    } else {
        feeds::download(item)?
    };
    decode(b)
}
fn decode(bytes: Vec<u8>) -> PhotoResult<Ready> {
    const BAD: &str = "Неверный формат или слишком большой размер снимка";
    let mut limits = image::Limits::default();
    limits.max_alloc = Some(128 << 20);
    limits.max_image_height = Some(10000);
    limits.max_image_width = Some(10000);
    let mut reader = image::ImageReader::new(Cursor::new(bytes))
        .with_guessed_format()
        .map_err(|_| BAD)?;
    reader.limits(limits);
    use image::ImageDecoder;
    let mut decoder = reader.into_decoder().map_err(|_| BAD)?;
    let rotation = decoder.orientation().ok();
    let mut image = image::DynamicImage::from_decoder(decoder).map_err(|_| BAD)?;
    if let Some(o) = rotation {
        image.apply_orientation(o)
    }
    let image = image.thumbnail(1600, 1200).into_rgba8();
    let (w, h) = image.dimensions();
    if w == 0 || h == 0 {
        return Err(BAD);
    }
    let mut total = 0.;
    let mut weight = 0.;
    for p in image.pixels().step_by(((w * h) as usize / 4000).max(1)) {
        let [r, g, b, a] = p.0;
        let lum = 0.2126 * r as f32 + 0.7152 * g as f32 + 0.0722 * b as f32;
        total += lum * a as f32;
        weight += a as f32;
    }
    Ok(Ready {
        luma: if weight > 0. { total / weight } else { 128. },
        image: ColorImage::from_rgba_unmultiplied([w as usize, h as usize], &image),
    })
}
fn spawn(work: impl FnOnce() -> Response + Send + 'static) -> Receiver<Response> {
    use std::sync::{Condvar, Mutex};
    static LIMIT: (Mutex<usize>, Condvar) = (Mutex::new(0), Condvar::new());
    struct Occupied;
    impl Drop for Occupied {
        fn drop(&mut self) {
            let mut n = LIMIT.0.lock().unwrap_or_else(|e| e.into_inner());
            *n -= 1;
            LIMIT.1.notify_one();
        }
    }
    let (tx, rx) = mpsc::channel();
    let _ = std::thread::Builder::new()
        .name("glide-photo".into())
        .spawn(move || {
            let lock = LIMIT.0.lock().unwrap_or_else(|e| e.into_inner());
            let mut n = LIMIT
                .1
                .wait_while(lock, |count| *count >= 2)
                .unwrap_or_else(|e| e.into_inner());
            *n += 1;
            drop(n);
            let _permit = Occupied;
            let _ = tx.send(work());
        });
    rx
}
fn placement(r: Rect, size: Vec2, fit: bool, focus: Focus, zoom: f32) -> (Rect, Rect) {
    let fraction = r.size() / size.max(Vec2::splat(1.));
    let ratio = if fit {
        fraction.x.min(fraction.y)
    } else {
        fraction.x.max(fraction.y)
    } * zoom;
    let shown = size * ratio;
    let visible = r.size().min(shown);
    let anchor = match focus {
        Focus::Top => vec2(0.5, 0.),
        Focus::Left => vec2(0., 0.5),
        Focus::Right => vec2(1., 0.5),
        Focus::Bottom => vec2(0.5, 1.),
        Focus::Center => vec2(0.5, 0.5),
    };
    let uv = (visible / shown).min(Vec2::splat(1.));
    (
        Rect::from_min_size(r.min + (r.size() - visible) * anchor, visible),
        Rect::from_min_size(((Vec2::splat(1.) - uv) * anchor).to_pos2(), uv),
    )
}

impl Album {
    pub fn enabled(&self, photos: &[PathBuf]) -> bool {
        self.folder.is_some() || self.provider != Provider::Local || !photos.is_empty()
    }
    fn refresh(&mut self, paths: &[PathBuf]) {
        if self.player.fetching.is_some() {
            self.player.pending_refresh = true;
            return;
        }
        let (provider, folder) = (self.provider.clone(), self.folder.clone());
        let files = paths.iter().take(4096).cloned().collect();
        self.player.fetched = Some(Instant::now());
        self.player.requested = None;
        self.player.fetching = Some(spawn(move || Response::List(list(provider, files, folder))));
    }
    fn step(&mut self, forward: bool) {
        let total = self.player.entries.len();
        if total == 0 {
            return;
        }
        let old = self.player.requested.unwrap_or(self.index) % total;
        let index = if self.shuffled && total > 1 {
            if forward {
                if self.player.history.len() >= 256 {
                    self.player.history.remove(0);
                }
                self.player.history.push(old);
                let mix = std::time::SystemTime::now()
                    .duration_since(std::time::UNIX_EPOCH)
                    .unwrap_or_default()
                    .subsec_nanos() as usize;
                (old + 1 + mix % (total - 1)) % total
            } else {
                self.player
                    .history
                    .pop()
                    .unwrap_or((old + total - 1) % total)
            }
        } else if forward {
            (old + 1) % total
        } else {
            (old + total - 1) % total
        };
        self.player.requested = Some(index);
        self.player.changed = Some(Instant::now());
    }
    fn process(&mut self, ctx: &Context, msg: Response) {
        self.player.fetching = None;
        if self.player.pending_refresh {
            return;
        }
        match msg {
            Response::List(Ok(list)) => {
                self.index = self
                    .player
                    .active
                    .as_ref()
                    .and_then(|f| list.iter().position(|e| e == &f.meta))
                    .unwrap_or(self.index % list.len());
                self.player.entries = list;
                self.player.history.clear();
                self.player.failures = 0;
                self.player.requested = Some(self.index);
            }
            Response::Frame(i, _) if self.player.requested.is_some_and(|j| j != i) => {}
            Response::Frame(i, Ok(data)) => {
                if let Some(meta) = self.player.entries.get(i).cloned() {
                    // Reuse the decoded image once, before transferring it to the GPU.
                    let mut rgb = [0u64; 3];
                    let mut alpha = 0u64;
                    let pixels = data.image.pixels();
                    for pixel in pixels.iter().step_by((pixels.len() / 2000).max(1)) {
                        alpha += u64::from(pixel.a());
                        for (sum, byte) in rgb.iter_mut().zip(pixel.to_array()) {
                            *sum += u64::from(byte);
                        }
                    }
                    let [r, g, b] = rgb.map(|sum| (sum * 255 / alpha.max(1)).min(255) as u8);
                    let f = Frame {
                        tex: ctx.load_texture("glance", data.image, TextureOptions::LINEAR),
                        luma: data.luma,
                        tint: Color32::from_rgb(r, g, b),
                        meta,
                    };
                    self.index = i;
                    self.player.previous = self.player.active.replace(f);
                    self.player.transition_start = Some(Instant::now());
                    self.player.changed = Some(Instant::now());
                    self.player.error = None;
                    self.player.failures = 0;
                    self.player.requested = None;
                }
            }
            Response::List(Err(e)) => {
                self.player.error = Some(e);
                self.player.fetched = Some(Instant::now());
            }
            Response::Frame(i, Err(e)) => {
                self.player.failures += 1;
                self.player.error = Some(e);
                self.player.changed = Some(Instant::now());
                self.player.requested = None;
                if self.player.failures < self.player.entries.len().min(5) {
                    self.player.requested = Some((i + 1) % self.player.entries.len());
                }
            }
        }
    }
    fn poll(&mut self, ctx: &Context, photos: &[PathBuf]) {
        if crate::testing() || !self.enabled(photos) {
            return;
        }
        if let Some(rx) = &self.player.fetching {
            match rx.try_recv() {
                Ok(msg) => self.process(ctx, msg),
                Err(TryRecvError::Disconnected) => {
                    self.player.fetching = None;
                    self.player.error = Some("Не удалось загрузить фото");
                    self.player.requested = None;
                }
                Err(TryRecvError::Empty) => {
                    ctx.request_repaint_after(Duration::from_millis(60));
                    return;
                }
            }
        }
        let age = if self.player.error.is_some() {
            300
        } else if self.folder.is_some() {
            900
        } else {
            6 * 3600
        };
        let stale = (self.folder.is_some() || self.provider != Provider::Local)
            && !self.paused
            && self
                .player
                .fetched
                .is_some_and(|t| t.elapsed().as_secs() > age);
        if self.player.fetched.is_none() || self.player.pending_refresh || stale {
            self.player.pending_refresh = false;
            self.refresh(photos);
        } else {
            if !self.paused
                && self.player.entries.len() > 1
                && self.player.requested.is_none()
                && self
                    .player
                    .changed
                    .is_some_and(|t| t.elapsed().as_secs() >= self.period.clamp(5, 86400) as u64)
            {
                self.step(true)
            }
            if let Some(i) = self.player.requested
                && let Some(item) = self.player.entries.get(i).cloned()
            {
                self.player.fetching = Some(spawn(move || Response::Frame(i, picture(&item))));
            }
        }
        if self.player.fetching.is_some() {
            ctx.request_repaint_after(Duration::from_millis(60));
        }
    }
    pub(super) fn calendar_tint(&self, ui: &Ui, foreground: Color32) -> Color32 {
        let Some(frame) = &self.player.active else {
            return well(ui);
        };
        let contrast = if foreground == Color32::WHITE {
            Color32::BLACK
        } else {
            Color32::WHITE
        };
        frame.tint.lerp_to_gamma(contrast, 0.48)
    }

    pub fn paint(&mut self, ui: &Ui, r: Rect, photos: &[PathBuf]) -> Color32 {
        ui.painter().rect_filled(r, 18, well(ui));
        self.poll(ui.ctx(), photos);
        if let Some(frame) = &self.player.active {
            let mut t = 1.;
            if self.transition != Transition::Off
                && self.player.previous.is_some()
                && let Some(start) = self.player.transition_start
            {
                t = (start.elapsed().as_secs_f32() * 1000. / self.duration.clamp(100, 4000) as f32)
                    .min(1.);
                t = t * t * (3. - 2. * t);
            }
            let draw = |f: &Frame, a: f32, offset: f32, zoom: f32| {
                let (rect, uv) = placement(r, f.tex.resolution_vec2(), self.fit, self.focus, zoom);
                let tint = Color32::WHITE.gamma_multiply(a * self.opacity.min(100) as f32 / 100.);
                let mut shape =
                    epaint::RectShape::filled(rect.translate(vec2(offset, 0.)), 18, tint);
                shape = shape.with_texture(f.tex.id(), uv);
                ui.painter()
                    .with_clip_rect(ui.clip_rect().intersect(r))
                    .add(shape);
            };
            if t < 1.
                && let Some(prev) = &self.player.previous
            {
                draw(prev, if self.fit { 1. - t } else { 1. }, 0., 1.);
                ui.ctx().request_repaint();
            }
            let shift = if self.transition == Transition::Slide {
                (1. - t) * r.width() * 0.18
            } else {
                0.
            };
            let zoom = if self.transition == Transition::Zoom {
                1. + (1. - t) * 0.12
            } else {
                1.
            };
            draw(frame, t, shift, zoom);
            let luma = frame.luma;
            if t >= 1. {
                self.player.previous = None;
            }
            let a = self.opacity.min(100) as f32 / 100.;
            let brightness = luma * a + well(ui).r() as f32 * (1. - a);
            let white = match self.ink {
                Ink::Auto => brightness < 145.,
                Ink::Theme => ui.visuals().dark_mode,
                Ink::Light => true,
                Ink::Dark => false,
            };
            let shadow = if white {
                Color32::from_black_alpha(self.shade)
            } else {
                Color32::from_white_alpha(self.shade)
            };
            ui.painter().rect_filled(r, 18, shadow);
            if white {
                Color32::WHITE
            } else {
                Color32::from_rgb(18, 23, 31)
            }
        } else {
            ui.visuals().text_color()
        }
    }
    fn reset(&mut self) {
        self.player = Player::default();
        self.index = 0;
        self.paused = false;
    }
    pub fn controls(&mut self, ui: &mut Ui, photos: &[PathBuf]) {
        if !self.enabled(photos) || !self.controls {
            return;
        }
        if self.player.entries.len() > 1 {
            if ui
                .small_button("‹")
                .on_hover_text("Предыдущее фото")
                .clicked()
            {
                self.step(false)
            }
            if ui
                .small_button(if self.paused {
                    "Пуск"
                } else {
                    "Пауза"
                })
                .clicked()
            {
                self.paused = !self.paused;
                self.player.changed = Some(Instant::now());
            }
            if ui
                .small_button("›")
                .on_hover_text("Следующее фото")
                .clicked()
            {
                self.step(true)
            }
        }
        if let Some(err) = self.player.error {
            ui.colored_label(ui.visuals().warn_fg_color, "!")
                .on_hover_text(err);
        } else if self.player.fetching.is_some() {
            ui.spinner();
        }
    }

    pub fn menu(&mut self, ui: &mut Ui, photos: &mut Vec<PathBuf>) {
        ui.menu_button("Фон",|ui|{
            ui.set_max_width(325.);
            if let Some(active)=&self.player.active{
                ui.strong(&active.meta.title);
                if !active.meta.credit.is_empty(){ui.label(&active.meta.credit);}
                ui.horizontal_wrapped(|ui|{
                    if let Some(u)=&active.meta.source{ui.hyperlink_to("Источник",u);}
                    if let Some(u)=&active.meta.license{ui.hyperlink_to("Лицензия",u);}
                    ui.weak(format!("{} из {}",self.index+1,self.player.entries.len()));
                });
                ui.separator();
            }
            if let Some(err)=self.player.error{ui.colored_label(ui.visuals().warn_fg_color,err);}
            ui.horizontal(|ui|{
                if ui.button("Фотографии…").clicked() && let Some(files)=rfd::FileDialog::new().add_filter("Фото",&["png","jpg","jpeg","webp","bmp","gif"]).pick_files(){
                    self.provider=Provider::Local;self.folder=None;
                    *photos=files.into_iter().take(4096).collect();
                    self.reset();
                }
                if ui.button("Папка…").clicked() && let Some(p)=rfd::FileDialog::new().pick_folder(){
                    self.provider=Provider::Local;self.folder=Some(p);photos.clear();self.reset();
                }
            });
            ui.menu_button("Фотографии из интернета",|ui|{
                ui.set_max_width(260.);
                ui.weak("После выбора Glide будет запрашивать фотографии по HTTPS у соответствующего сервиса.");
                let mut provider=self.provider.clone();
                ui.selectable_value(&mut provider,Provider::Bing,"Bing  ·  фото дня");
                ui.separator();
                ui.strong("Wikimedia Commons");
                for (i,n) in feeds::THEMES.iter().enumerate(){ui.selectable_value(&mut provider,Provider::Commons(i as u8),*n);}
                if provider!=self.provider{self.provider=provider;self.folder=None;photos.clear();self.reset();ui.close();}
            });
            if !self.enabled(photos){return;}
            ui.horizontal(|ui|{
                if ui.button("Обновить").clicked(){self.player.pending_refresh=true;}
                if ui.button("Однотонный фон").clicked(){
                    self.provider=Provider::Local;self.folder=None;photos.clear();self.reset();ui.close();
                }
            });
            ui.separator();
            ui.menu_button("Слайд-шоу",|ui|{
                ui.checkbox(&mut self.controls,"Показывать управление");
                if ui.checkbox(&mut self.paused,"Приостановить").changed(){self.player.changed=Some(Instant::now());}
                ui.checkbox(&mut self.shuffled,"В случайном порядке");
                ui.separator();
                for (value,title) in [(5,"5 секунд"),(30,"30 секунд"),(60,"1 минута"),(300,"5 минут"),(900,"15 минут"),(1800,"30 минут"),(3600,"1 час"),(86400,"Сутки")]{
                    if ui.selectable_value(&mut self.period,value,title).clicked(){self.player.changed=Some(Instant::now());}
                }
            });
            ui.menu_button("Эффект смены",|ui|{
                for (v,s) in [(Transition::Off,"Мгновенно"),(Transition::Fade,"Растворение"),(Transition::Slide,"Сдвиг"),(Transition::Zoom,"Масштаб")]{
                    ui.selectable_value(&mut self.transition,v,s);
                }
                ui.separator();
                for (v,s) in [(250,"Быстро"),(650,"Обычно"),(1400,"Медленно")]{ui.selectable_value(&mut self.duration,v,s);}
            });
            ui.menu_button("Масштаб и положение",|ui|{
                ui.selectable_value(&mut self.fit,false,"Заполнить");
                ui.selectable_value(&mut self.fit,true,"Вместить");
                ui.separator();
                for (v,s) in [(Focus::Center,"Центр"),(Focus::Top,"Верх"),(Focus::Bottom,"Низ"),(Focus::Left,"Слева"),(Focus::Right,"Справа")]{
                    ui.selectable_value(&mut self.focus,v,s);
                }
            });
            ui.menu_button("Цвет и контраст",|ui|{
                for (v,s) in [(Ink::Auto,"Автоматически"),(Ink::Light,"Светлый текст"),(Ink::Dark,"Тёмный текст"),(Ink::Theme,"По теме приложения")]{ui.selectable_value(&mut self.ink,v,s);}
                ui.separator();
                ui.add(Slider::new(&mut self.opacity,0..=100).suffix("%").text("Плотность"));
                for (v,s) in [(0,"Без подложки"),(34,"Мягкий контраст"),(125,"Сильный контраст")]{ui.selectable_value(&mut self.shade,v,s);}
            });
        });
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn focus_changes_position_and_respects_aspect() {
        let r = Rect::from_min_size(Pos2::ZERO, vec2(100., 100.));
        let (frame, uv) = placement(r, vec2(300., 100.), false, Focus::Right, 1.);
        assert_eq!(frame, r);
        assert!((uv.width() - 1. / 3.).abs() < 0.0001);
        assert_eq!(uv.right(), 1.);
        let (frame, uv) = placement(r, vec2(300., 100.), true, Focus::Bottom, 1.);
        assert!((frame.height() - 100. / 3.).abs() < 0.001);
        assert_eq!(frame.bottom(), 100.);
        assert_eq!(uv.size(), vec2(1., 1.));
    }
    #[test]
    fn local_folder_decoding_and_malformed_photos() {
        let tmp = tempfile::tempdir().unwrap();
        let p = tmp.path().join("snow.JPG");
        image::RgbImage::from_pixel(4, 3, image::Rgb([250; 3]))
            .save(&p)
            .unwrap();
        fs::write(tmp.path().join("bad.png"), b"invalid").unwrap();
        fs::write(tmp.path().join("notes.txt"), b"ignored").unwrap();
        let files = list(Provider::Local, vec![], Some(tmp.path().to_owned())).unwrap();
        assert_eq!(files.len(), 2);
        assert!(picture(&files[0]).is_err());
        assert!(picture(&files[1]).unwrap().luma > 230.);
        assert!(!local(Path::new(r"\\host\share\picture.png")));
        assert!(!local(Path::new(r"C:\x.png:photo.png")));
    }
    #[test]
    fn calendar_tint_uses_the_active_synthetic_photo_and_contrasts_with_ink() {
        let ctx = Context::default();
        let mut a = Album::default();
        a.process(
            &ctx,
            Response::List(Ok(vec![Entry::local("fixture.png".into())])),
        );
        a.process(
            &ctx,
            Response::Frame(
                0,
                Ok(Ready {
                    image: ColorImage::filled([2, 2], Color32::from_rgb(35, 205, 86)),
                    luma: 160.,
                }),
            ),
        );
        let mut output = ctx.run_ui(RawInput::default(), |ui| {
            let dark = a.calendar_tint(ui, Color32::WHITE);
            let light = a.calendar_tint(ui, Color32::BLACK);
            assert!(dark.g() > dark.r() && dark.g() > dark.b());
            assert!(light.g() > light.r() && light.g() > light.b());
            assert!(dark.g() < light.g() && dark.b() < light.b());
        });
        output.textures_delta.clear();
    }

    #[test]
    fn skip_stale_responses_and_retain_texture_on_failure() {
        let ctx = Context::default();
        let mut a = Album::default();
        let frame = || {
            Ok(Ready {
                image: ColorImage::filled([2, 2], Color32::WHITE),
                luma: 230.,
            })
        };
        a.process(
            &ctx,
            Response::List(Ok((0..3)
                .map(|i| Entry::local(format!("{i}.png").into()))
                .collect())),
        );
        a.process(&ctx, Response::Frame(0, frame()));
        a.step(true);
        a.step(true);
        a.process(&ctx, Response::Frame(1, frame()));
        assert_eq!(a.index, 0);
        assert_eq!(a.player.requested, Some(2));
        a.process(&ctx, Response::Frame(2, Err("broken")));
        assert_eq!(a.player.active.as_ref().unwrap().meta.title, "0.png");
        a.step(false);
        a.process(&ctx, Response::Frame(2, frame()));
        assert_eq!(a.index, 2);
        assert!(a.player.previous.is_some());
        a.shuffled = true;
        a.step(true);
        assert_ne!(a.player.requested, Some(2));
        a.step(false);
        assert_eq!(a.player.requested, Some(2));
    }
}
