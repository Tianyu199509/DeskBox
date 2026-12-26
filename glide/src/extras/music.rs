//! Windows GSMTC integration. Slow providers never run on the UI thread.
//! Covers come from the current local media session. LRC is explicit, per song.
use super::*;
use std::{
    io::{Cursor, Read},
    path::Path,
};
use windows::Media::{
    Control::{
        GlobalSystemMediaTransportControlsSession as Session,
        GlobalSystemMediaTransportControlsSessionMediaProperties as Properties,
    },
    MediaPlaybackAutoRepeatMode as LoopMode,
};
use windows::Storage::Streams::DataReader;

enum Command {
    Refresh,
    Prev,
    Toggle,
    Next,
    Choose(Option<String>),
    Seek(i64),
    Shuffle(bool),
    Loop(LoopMode),
}

#[derive(Default)]
struct Track {
    provider: String,
    players: Vec<String>,
    selected: Option<String>,
    title: String,
    artist: String,
    album: String,
    cover: Option<egui::ColorImage>,
    playing: bool,
    prev: bool,
    toggle: bool,
    next: bool,
    shuffle: Option<bool>,
    repeat: Option<LoopMode>,
    playback: Option<Timeline>,
    failed: bool,
}

#[derive(Clone, Copy)]
struct Timeline {
    start: i64,
    length: i64,
    current: i64,
    rate: f64,
    measured: Instant,
    seek: bool,
}
const TICKS: f64 = 10_000_000.;
impl Timeline {
    fn position(&self) -> i64 {
        let delta = (self.measured.elapsed().as_secs_f64() * self.rate * TICKS) as i64;
        self.current.saturating_add(delta).clamp(0, self.length)
    }
    fn timestamp(ticks: i64) -> String {
        let seconds = ticks / 10_000_000;
        format!("{}:{:02}", seconds / 60, seconds % 60)
    }
    fn query(session: &Session, rate: f64, seek: bool) -> Option<Self> {
        let t = session.GetTimelineProperties().ok()?;
        let start = t.StartTime().ok()?.Duration;
        let length = t.EndTime().ok()?.Duration.checked_sub(start)?;
        if length <= 0 {
            return None;
        }
        let mut current = t.Position().ok()?.Duration.saturating_sub(start);
        if rate > 0.
            && let Ok(updated) = t.LastUpdatedTime()
        {
            let unix_ticks = updated
                .UniversalTime
                .saturating_sub(116_444_736_000_000_000);
            let now = chrono::Utc::now().timestamp_micros().saturating_mul(10);
            let elapsed = now.saturating_sub(unix_ticks);
            if (0..864_000_000_000).contains(&elapsed) {
                current = current.saturating_add((elapsed as f64 * rate) as i64);
            }
        }
        Some(Self {
            start,
            length,
            current,
            rate,
            measured: Instant::now(),
            seek,
        })
    }
    fn draw(self, ui: &mut Ui) -> Option<Command> {
        let position = self.position();
        let now = Self::timestamp(position);
        let duration = Self::timestamp(self.length);
        let (rect, response) = ui.allocate_exact_size(
            vec2(ui.available_width(), 22.),
            if self.seek {
                Sense::click_and_drag()
            } else {
                Sense::hover()
            },
        );
        let left = rect.left_center() + vec2(52., 0.);
        let right = rect.right_center() - vec2(52., 0.);
        if left.x >= right.x {
            return None;
        }
        let paint = ui.painter();
        paint.text(
            rect.left_center(),
            Align2::LEFT_CENTER,
            now,
            bold(12.),
            quiet(ui),
        );
        paint.text(
            rect.right_center(),
            Align2::RIGHT_CENTER,
            duration,
            bold(12.),
            quiet(ui),
        );
        let fraction = position as f32 / self.length as f32;
        let point = left + (right - left) * fraction;
        paint.line_segment([left, right], egui::Stroke::new(4., well(ui)));
        paint.line_segment([left, point], egui::Stroke::new(4., accent(ui)));
        if self.seek {
            paint.circle_filled(point, 4., accent(ui));
            let pointer = ui.input(|input| input.pointer.latest_pos())?;
            let part = ((pointer.x - left.x) / (right.x - left.x)).clamp(0., 1.);
            let target = (part as f64 * self.length as f64) as i64;
            if response.clicked() || response.drag_stopped() {
                return Some(Command::Seek(self.start.saturating_add(target)));
            }
            response
                .on_hover_text(Self::timestamp(target))
                .on_hover_cursor(egui::CursorIcon::PointingHand);
        }
        None
    }
}

fn decode_cover(data: Vec<u8>) -> Option<egui::ColorImage> {
    let mut source = image::ImageReader::new(Cursor::new(data))
        .with_guessed_format()
        .ok()?;
    let mut limits = image::Limits::default();
    limits.max_image_width = Some(4096);
    limits.max_image_height = Some(4096);
    limits.max_alloc = Some(48 * 1024 * 1024);
    source.limits(limits);
    let pixels = source.decode().ok()?.thumbnail(256, 256).into_rgba8();
    if pixels.width() == 0 || pixels.height() == 0 {
        return None;
    }
    Some(egui::ColorImage::from_rgba_unmultiplied(
        [pixels.width() as usize, pixels.height() as usize],
        pixels.as_raw(),
    ))
}
fn cover(props: &Properties) -> Option<egui::ColorImage> {
    let stream = props.Thumbnail().ok()?.OpenReadAsync().ok()?.join().ok()?;
    let size = u32::try_from(stream.Size().ok()?).ok()?;
    if !(16..=4 * 1024 * 1024).contains(&size) {
        return None;
    }
    let reader = DataReader::CreateDataReader(&stream.GetInputStreamAt(0).ok()?).ok()?;
    if reader.LoadAsync(size).ok()?.join().ok()? != size {
        return None;
    }
    let mut data = vec![0u8; size as usize];
    reader.ReadBytes(&mut data).ok()?;
    decode_cover(data)
}

fn tint_from(image: &egui::ColorImage) -> egui::Color32 {
    let mut totals = [0usize; 3];
    for c in image.pixels() {
        totals[0] += c.r() as usize;
        totals[1] += c.g() as usize;
        totals[2] += c.b() as usize;
    }
    let [r, g, b] = totals.map(|value| (value / image.pixels().len().max(1)) as u8);
    egui::Color32::from_rgba_unmultiplied(r, g, b, 62)
}

impl Track {
    fn identity(&self) -> (&str, &str, &str, &str) {
        (&self.provider, &self.title, &self.artist, &self.album)
    }
    fn query(
        manager: &Sessions,
        command: Command,
        selected: &mut Option<String>,
        known: &mut String,
    ) -> windows::core::Result<Self> {
        let mut players = Vec::new();
        let mut chosen = None;
        if let Command::Choose(ref id) = command {
            selected.clone_from(id);
        }
        if let Ok(all) = manager.GetSessions() {
            for n in 0..all.Size()?.min(64) {
                let Ok(player) = all.GetAt(n) else {
                    continue;
                };
                let Ok(id) = player.SourceAppUserModelId() else {
                    continue;
                };
                let id = id.to_string_lossy();
                if chosen.is_none() && selected.as_ref() == Some(&id) {
                    chosen = Some(player);
                }
                if !players.contains(&id) {
                    players.push(id);
                }
            }
        }
        let session = if let Some(player) = chosen {
            player
        } else {
            if selected.take().is_some()
                && !matches!(command, Command::Choose(_) | Command::Refresh)
            {
                // Never redirect a command to another player after disconnect.
                return Self::query(manager, Command::Refresh, selected, known);
            }
            manager.GetCurrentSession()?
        };
        let provider = session
            .SourceAppUserModelId()
            .unwrap_or_default()
            .to_string_lossy();
        let failed = match command {
            Command::Refresh | Command::Choose(_) => false,
            Command::Prev => !session.TrySkipPreviousAsync()?.join()?,
            Command::Next => !session.TrySkipNextAsync()?.join()?,
            Command::Seek(t) => !session.TryChangePlaybackPositionAsync(t)?.join()?,
            Command::Shuffle(on) => !session.TryChangeShuffleActiveAsync(on)?.join()?,
            Command::Loop(mode) => !session.TryChangeAutoRepeatModeAsync(mode)?.join()?,
            Command::Toggle => {
                let current = session.GetPlaybackInfo()?;
                if current.Controls()?.IsPlayPauseToggleEnabled()? {
                    !session.TryTogglePlayPauseAsync()?.join()?
                } else if current.PlaybackStatus()? == Status::Playing {
                    !session.TryPauseAsync()?.join()?
                } else {
                    !session.TryPlayAsync()?.join()?
                }
            }
        };
        let playback = session.GetPlaybackInfo()?;
        let controls = playback.Controls()?;
        let playing = playback.PlaybackStatus()? == Status::Playing;
        let rate = if playing {
            playback
                .PlaybackRate()
                .and_then(|r| r.Value())
                .unwrap_or(1.)
                .clamp(0., 8.)
        } else {
            0.
        };
        let props = session
            .TryGetMediaPropertiesAsync()
            .and_then(|op| op.join())
            .ok();
        let mut title = props
            .as_ref()
            .and_then(|p| p.Title().ok())
            .unwrap_or_default()
            .to_string_lossy();
        if title.is_empty() {
            title = "Медиаплеер".into();
        }
        let artist = props
            .as_ref()
            .and_then(|p| p.Artist().ok())
            .unwrap_or_default()
            .to_string_lossy();
        let album = props
            .as_ref()
            .and_then(|p| p.AlbumTitle().ok())
            .unwrap_or_default()
            .to_string_lossy();
        let fingerprint = format!("{provider}\0{title}\0{artist}\0{album}");
        let image = if *known != fingerprint {
            *known = fingerprint;
            props.as_ref().and_then(cover)
        } else {
            None
        };
        Ok(Self {
            provider,
            players,
            selected: selected.clone(),
            title,
            artist,
            album,
            playing,
            cover: image,
            failed,
            prev: controls.IsPreviousEnabled().unwrap_or(false),
            toggle: controls.IsPlayPauseToggleEnabled().unwrap_or(false)
                || if playing {
                    controls.IsPauseEnabled().unwrap_or(false)
                } else {
                    controls.IsPlayEnabled().unwrap_or(false)
                },
            next: controls.IsNextEnabled().unwrap_or(false),
            shuffle: controls.IsShuffleEnabled().unwrap_or(false).then(|| {
                playback
                    .IsShuffleActive()
                    .and_then(|v| v.Value())
                    .unwrap_or(false)
            }),
            repeat: controls.IsRepeatEnabled().unwrap_or(false).then(|| {
                playback
                    .AutoRepeatMode()
                    .and_then(|v| v.Value())
                    .unwrap_or(LoopMode::None)
            }),
            playback: Timeline::query(
                &session,
                rate,
                controls.IsPlaybackPositionEnabled().unwrap_or(false),
            ),
        })
    }
}

#[derive(Default)]
struct Lyrics {
    rows: Vec<(i64, String)>,
    error: bool,
}
impl Lyrics {
    fn parse(text: &str) -> Self {
        let mut rows = Vec::new();
        let mut offset = 0i64;
        for line in text.trim_start_matches('\u{feff}').lines() {
            let mut tail = line.trim();
            let mut times = Vec::new();
            while let Some((tag, remainder)) =
                tail.strip_prefix('[').and_then(|t| t.split_once(']'))
            {
                tail = remainder;
                if let Some(raw) = tag.strip_prefix("offset:") {
                    offset = raw.parse().unwrap_or(0);
                    continue;
                }
                let Some((min, sec)) = tag.split_once(':') else {
                    continue;
                };
                let (Ok(min), Ok(sec)) = (min.parse::<u16>(), sec.parse::<f64>()) else {
                    continue;
                };
                if (0.0..60.).contains(&sec) {
                    times.push((min as i64) * 60_000 + (sec * 1000.).round() as i64);
                }
            }
            // Bound repeated timestamps even for a malformed local document.
            for ms in times.into_iter().take(32) {
                rows.push((ms, tail.trim().chars().take(500).collect::<String>()));
                if rows.len() >= 8000 {
                    return Self {
                        error: true,
                        ..Default::default()
                    };
                }
            }
        }
        for (ms, _) in &mut rows {
            *ms = ms.saturating_sub(offset);
        }
        rows.sort_by_key(|row| row.0);
        Self {
            error: rows.is_empty(),
            rows,
        }
    }
    fn open(path: &Path) -> Self {
        let mut text = String::new();
        let result = std::fs::File::open(path)
            .and_then(|f| f.take(512 * 1024 + 1).read_to_string(&mut text));
        if result.is_err() || text.len() > 512 * 1024 {
            return Self {
                error: true,
                ..Default::default()
            };
        }
        Self::parse(&text)
    }
    fn current(&self, ms: i64) -> Option<&str> {
        let i = self
            .rows
            .partition_point(|(at, _)| *at <= ms)
            .checked_sub(1)?;
        Some(self.rows[i].1.as_str())
    }
}

pub(super) struct Media {
    tx: SyncSender<Command>,
    rx: Receiver<Option<Track>>,
    track: Option<Track>,
    last: Option<Instant>,
    pending: bool,
    unavailable: bool,
    cover: Option<(egui::TextureHandle, egui::Color32)>,
    lyrics: Lyrics,
    spectrum: super::spectrum::Spectrum,
}
impl Media {
    pub fn start() -> Self {
        let (tx, requests) = mpsc::sync_channel(1);
        let (updates, rx) = mpsc::channel();
        if !isolated() {
            let _ = std::thread::Builder::new()
                .name("media".into())
                .spawn(move || {
                    // SAFETY: all WinRT objects are dropped before matching uninit.
                    if unsafe { RoInitialize(RO_INIT_MULTITHREADED) }.is_err() {
                        return;
                    }
                    if let Ok(manager) = Sessions::RequestAsync().and_then(|op| op.join()) {
                        let mut selected = None;
                        let mut known = String::new();
                        while let Ok(command) = requests.recv() {
                            let result =
                                Track::query(&manager, command, &mut selected, &mut known).ok();
                            if result.is_none() {
                                known.clear();
                            }
                            if updates.send(result).is_err() {
                                break;
                            }
                        }
                    }
                    unsafe { RoUninitialize() };
                });
        }
        Self {
            tx,
            rx,
            track: None,
            last: None,
            pending: false,
            unavailable: false,
            cover: None,
            lyrics: Lyrics::default(),
            spectrum: Default::default(),
        }
    }
    #[cfg(test)]
    pub fn fixture() -> Self {
        let mut m = Self::start();
        m.track = Some(Track {
            title: "Запись".repeat(50),
            artist: "Исполнитель".into(),
            provider: "Плеер".into(),
            playback: Some(Timeline {
                start: 0,
                length: 100_000_000,
                current: 42_000_000,
                rate: 0.,
                measured: Instant::now(),
                seek: true,
            }),
            ..Default::default()
        });
        m.last = Some(Instant::now());
        m
    }
    fn send(&mut self, command: Command) {
        if self.tx.try_send(command).is_ok() {
            self.pending = true;
            self.last = Some(Instant::now());
        }
    }
    fn update(&mut self, ui: &Ui) {
        match self.rx.try_recv() {
            Ok(mut track) => {
                if self.track.as_ref().map(Track::identity) != track.as_ref().map(Track::identity) {
                    self.lyrics = Lyrics::default();
                    self.cover = None;
                }
                if let Some(image) = track.as_mut().and_then(|t| t.cover.take()) {
                    let color = tint_from(&image);
                    self.cover = Some((
                        ui.ctx()
                            .load_texture("album", image, egui::TextureOptions::LINEAR),
                        color,
                    ));
                }
                self.track = track;
                self.pending = false;
            }
            Err(mpsc::TryRecvError::Disconnected) if !isolated() => self.unavailable = true,
            _ => {}
        }
    }
    pub fn ui(&mut self, ui: &mut Ui) {
        self.update(ui);
        if self.unavailable {
            ui.weak("Windows не предоставила доступ к плееру.");
            if ui.button("Повторить").clicked() {
                *self = Self::start();
            }
            return;
        }
        let mut next = None;
        ScrollArea::vertical().show(ui, |ui| {
            let Some(track) = &self.track else {
                if self.pending || self.last.is_none() {
                    ui.spinner();
                } else {
                    ui.heading("Нет воспроизведения");
                    ui.weak("Запустите музыку в браузере или плеере.");
                }
                return;
            };
            ui.horizontal(|ui| {
                let provider = crate::style::ellipsis(
                    ui,
                    &track.provider,
                    bold(13.),
                    (ui.available_width() - 105.).max(50.),
                );
                ui.menu_button(dropdown(ui, &provider), |ui| {
                    if ui
                        .selectable_label(track.selected.is_none(), "Текущий плеер Windows")
                        .clicked()
                    {
                        next = Some(Command::Choose(None));
                        ui.close();
                    }
                    for player in &track.players {
                        if ui
                            .selectable_label(track.selected.as_ref() == Some(player), player)
                            .clicked()
                        {
                            next = Some(Command::Choose(Some(player.clone())));
                            ui.close();
                        }
                    }
                });
                ui.menu_button("···", |ui| {
                    self.spectrum.options(ui);
                    if let Some(enabled) = track.shuffle
                        && ui.selectable_label(enabled, "Вперемешку").clicked()
                    {
                        next = Some(Command::Shuffle(!enabled));
                        ui.close();
                    }
                    if let Some(mode) = track.repeat {
                        for (value, name) in [
                            (LoopMode::None, "Без повтора"),
                            (LoopMode::Track, "Повтор записи"),
                            (LoopMode::List, "Повтор плейлиста"),
                        ] {
                            if ui.selectable_label(mode == value, name).clicked() {
                                next = Some(Command::Loop(value));
                                ui.close();
                            }
                        }
                    }
                    if ui.button("Открыть текст .lrc…").clicked()
                        && !isolated()
                        && let Some(path) = rfd::FileDialog::new()
                            .add_filter("LRC", &["lrc"])
                            .pick_file()
                    {
                        self.lyrics = Lyrics::open(&path);
                        ui.close();
                    }
                    if !self.lyrics.rows.is_empty() && ui.button("Скрыть текст").clicked()
                    {
                        self.lyrics = Lyrics::default();
                        ui.close();
                    }
                });
            });
            let tint = self
                .cover
                .as_ref()
                .map_or_else(|| well(ui), |(_, color)| *color);
            egui::Frame::new()
                .inner_margin(10)
                .corner_radius(14)
                .fill(tint)
                .show(ui, |ui| {
                    ui.set_min_width(ui.available_width());
                    ui.horizontal(|ui| {
                        if let Some((art, _)) = &self.cover {
                            let side = if ui.available_width() >= 500. {
                                108.
                            } else {
                                55.
                            };
                            ui.add(
                                egui::Image::new((art.id(), vec2(side, side))).corner_radius(10),
                            );
                        }
                        ui.vertical(|ui| {
                            ui.add(
                                Label::new(RichText::new(&track.title).font(bold(16.))).truncate(),
                            )
                            .on_hover_text(&track.title);
                            if !track.artist.is_empty() {
                                ui.add(Label::new(RichText::new(&track.artist).weak()).truncate());
                            }
                            if !track.album.is_empty() {
                                ui.add(
                                    Label::new(RichText::new(&track.album).small().weak())
                                        .truncate(),
                                );
                            }
                        });
                    });
                });
            if let Some(playback) = track.playback
                && let Some(seek) = playback.draw(ui)
            {
                next = Some(seek);
            }
            ui.horizontal(|ui| {
                ui.add_space(((ui.available_width() - 130.) * 0.5).max(0.));
                if ui
                    .add_enabled(
                        track.prev,
                        symbol_button(ui, "\u{e892}").min_size(vec2(38., 28.)),
                    )
                    .on_hover_text("Предыдущая запись")
                    .clicked()
                {
                    next = Some(Command::Prev);
                }
                if ui
                    .add_enabled(
                        track.toggle,
                        Button::new(
                            RichText::new(if track.playing {
                                "\u{e769}"
                            } else {
                                "\u{e768}"
                            })
                            .font(symbols(14.))
                            .color(on_accent(ui)),
                        )
                        .fill(accent(ui))
                        .min_size(vec2(33., 33.))
                        .corner_radius(17),
                    )
                    .on_hover_text(if track.playing {
                        "Пауза"
                    } else {
                        "Играть"
                    })
                    .clicked()
                {
                    next = Some(Command::Toggle);
                }
                if ui
                    .add_enabled(
                        track.next,
                        symbol_button(ui, "\u{e893}").min_size(vec2(38., 28.)),
                    )
                    .on_hover_text("Следующая запись")
                    .clicked()
                {
                    next = Some(Command::Next);
                }
            });
            if self.lyrics.error {
                ui.weak("Для синхронизации нужен LRC в UTF-8 с временными метками.");
            }
            if !self.lyrics.rows.is_empty() {
                if let Some(p) = track.playback {
                    let line = self.lyrics.current(p.position() / 10_000).unwrap_or("…");
                    ui.vertical_centered(|ui| {
                        ui.label(RichText::new(line).font(bold(15.)).color(accent(ui)));
                    });
                } else {
                    ui.weak("Плеер не передаёт позицию воспроизведения.");
                }
            }
            self.spectrum.show(ui, track.playing);
            if track.failed {
                ui.weak("Плеер отклонил команду.");
            }
        });
        if let Some(command) = next {
            self.send(command);
        } else if !self.pending
            && self
                .last
                .is_none_or(|t| t.elapsed() >= Duration::from_secs(2))
        {
            self.send(Command::Refresh);
        }
        ui.ctx()
            .request_repaint_after(Duration::from_millis(if self.pending {
                100
            } else if !self.lyrics.rows.is_empty() {
                200
            } else {
                1000
            }));
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn local_timestamp_order_offset_and_seeking() {
        let l = Lyrics::parse(
            "[offset:100]\n[00:02.50]Вторая\n[00:01.25][00:05.25]Первая\n[99:xx]неверно",
        );
        assert_eq!(l.current(1149), None);
        assert_eq!(l.current(1150), Some("Первая"));
        assert_eq!(l.current(2400), Some("Вторая"));
        assert_eq!(l.current(5150), Some("Первая"));
        assert_eq!(Timeline::timestamp(615_000_000), "1:01");
    }
    #[test]
    fn bounded_cover_decode() {
        let mut cursor = Cursor::new(Vec::new());
        let img = image::RgbaImage::from_pixel(500, 500, image::Rgba([100, 10, 150, 255]));
        img.write_to(&mut cursor, image::ImageFormat::Png).unwrap();
        let image = decode_cover(cursor.into_inner()).unwrap();
        assert_eq!(image.resolution(), [256, 256]);
        assert_eq!(
            tint_from(&image),
            egui::Color32::from_rgba_unmultiplied(100, 10, 150, 62)
        );
        assert!(decode_cover(vec![0; 100]).is_none());
    }
}
