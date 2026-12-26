//! Windows GSMTC integration. Slow providers never run on the UI thread.
//! Covers come from the current local media session. Local lyrics require opt-in.
use super::*;
mod artwork;
mod library;
mod local;
mod local_files;
mod lyrics;
use library::Library;
mod timeline;
mod view;
mod volume;
use super::spectrum::{Layout, button_size};
use lyrics::Lyrics;
use std::io::Cursor;
use timeline::Timeline;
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
    Volume(volume::Change),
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
    levels: volume::Levels,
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

impl Timeline {
    fn query(session: &Session, rate: f64, seek: bool) -> Option<Self> {
        let t = session.GetTimelineProperties().ok()?;
        let start = t.StartTime().ok()?.Duration;
        let length = t.EndTime().ok()?.Duration.saturating_sub(start).max(0);
        let raw = t.Position().ok()?.Duration.saturating_sub(start).max(0);
        if length == 0 && raw == 0 {
            return None;
        }
        let stamp = t.LastUpdatedTime().map_or(0, |t| t.UniversalTime);
        let now = chrono::Utc::now().timestamp_micros().saturating_mul(10);
        let age = now.saturating_sub(stamp.saturating_sub(116_444_736_000_000_000));
        Some(Self {
            start,
            length,
            current: timeline::reported(raw, length, rate, age),
            rate,
            measured: Instant::now(),
            seek: seek && length > 0,
            snapshot: Some((raw, stamp)),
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
    let Some(rgb) = artwork::dominant(image.pixels().iter().map(|p| [p.r(), p.g(), p.b(), p.a()]))
    else {
        return egui::Color32::TRANSPARENT;
    };
    let [r, g, b] = artwork::backdrop(rgb);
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
        let (levels, volume_failed) = volume::update(&provider, &command);
        let failed = match command {
            Command::Volume(_) => volume_failed,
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
            timeline::normalize_rate(
                playback
                    .PlaybackRate()
                    .and_then(|r| r.Value())
                    .unwrap_or(1.),
            )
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
        let timeline = Timeline::query(
            &session,
            rate,
            controls.IsPlaybackPositionEnabled().unwrap_or(false),
        )
        .or_else(|| Timeline::fallback(&title, rate));
        if title.trim().is_empty() {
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
            levels,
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
            playback: timeline,
        })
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
    appearance: view::Appearance,
    library: Library,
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
            appearance: Default::default(),
            library: Library::default(),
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
                snapshot: None,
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
    fn update(&mut self, ctx: &egui::Context) {
        match self.rx.try_recv() {
            Ok(mut track) => {
                if self.track.as_ref().map(Track::identity) != track.as_ref().map(Track::identity) {
                    self.spectrum.stop();
                    self.library.set_track(track.as_ref().and_then(|t| {
                        local::Song::new(
                            &t.title,
                            &t.artist,
                            &t.album,
                            t.playback
                                .map_or(0, |p| p.length.max(0) as u64 / 10_000_000),
                        )
                    }));
                    self.lyrics = Lyrics::default();
                    self.cover = None;
                } else if let (Some(old), Some(next)) = (
                    self.track.as_ref().and_then(|t| t.playback),
                    track.as_mut().and_then(|t| t.playback.as_mut()),
                ) {
                    next.follow(old);
                }
                if let Some(image) = track.as_mut().and_then(|t| t.cover.take()) {
                    let color = tint_from(&image);
                    self.cover = Some((
                        ctx.load_texture("album", image, egui::TextureOptions::LINEAR),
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
        self.update(ui.ctx());
        if !self.unavailable {
            self.library.tick(&mut self.lyrics);
        }
        let size = ui.available_size();
        if self.unavailable || self.track.is_none() {
            self.spectrum.stop();
        }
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
                    self.library.menu(ui, &mut self.lyrics, false);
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
                    track.levels.show(ui, &track.provider, &mut next);
                    ui.separator();
                    self.appearance.options(ui);
                    self.spectrum.options(ui);
                    self.library.menu(ui, &mut self.lyrics, true);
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
                });
                self.spectrum.badge(ui);
            });
            let layout = self.appearance.layout.resolve(size.x, size.y);
            self.spectrum.begin(ui, track.playing, layout);
            self.header(ui, track, layout, size.y);
            let playback = track.playback.unwrap_or_else(|| Timeline::local(0.));
            if playback.length > 0 {
                if let Some(seek) = playback.draw(ui) {
                    next = Some(seek);
                }
            } else if !self.appearance.hide_missing {
                let elapsed = Timeline::timestamp(playback.position());
                let duration = self
                    .lyrics
                    .duration
                    .map(|ms| Timeline::timestamp(ms * 10_000))
                    .unwrap_or_else(|| "—".into());
                ui.weak(format!("Примерное время  {elapsed} / {duration}"));
            }
            let progress = if playback.length > 0 {
                playback.position() as f32 / playback.length as f32
            } else {
                0.
            };
            if let Some(fraction) = self
                .spectrum
                .strip(ui, progress.clamp(0., 1.), playback.seek)
            {
                next =
                    Some(Command::Seek(playback.start.saturating_add(
                        (fraction as f64 * playback.length as f64) as i64,
                    )));
            }
            let side = button_size(ui.available_width());

            ui.horizontal(|ui| {
                ui.add_space(
                    ((ui.available_width() - 3. * side - 4. - 2. * ui.spacing().item_spacing.x)
                        * 0.5)
                        .max(0.),
                );
                if ui
                    .add_enabled(
                        track.prev,
                        symbol_button(ui, "\u{e892}").min_size(vec2(side, side)),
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
                        .min_size(vec2(side + 4., side + 4.))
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
                        symbol_button(ui, "\u{e893}").min_size(vec2(side, side)),
                    )
                    .on_hover_text("Следующая запись")
                    .clicked()
                {
                    next = Some(Command::Next);
                }
            });
            if let Some(seek) = self.lyrics.show(ui, playback) {
                next = Some(seek);
            }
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
        ui.ctx().request_repaint_after(Duration::from_millis(
            if self.pending || self.library.busy() {
                100
            } else if !self.lyrics.hidden && !self.lyrics.rows.is_empty() {
                200
            } else {
                1000
            },
        ));
    }
}

// Read the same SMTC snapshot as the player. Metadata only, no lyrics,
// process lists, artwork path or audio buffer in the widget payload.
impl Media {
    pub(super) fn for_widget(&mut self, ctx: &egui::Context) -> Value {
        use serde_json::json;
        self.update(ctx);
        if !self.pending
            && !self.unavailable
            && self
                .last
                .is_none_or(|t| t.elapsed() >= Duration::from_secs(2))
        {
            self.send(Command::Refresh);
        }
        let Some(t) = &self.track else {
            return json!({"hasSession":false,"isPlaying":false,"status":"Нет воспроизведения","progressPercent":0});
        };
        let (pos, len) = t
            .playback
            .map(|v| (v.position(), v.length))
            .unwrap_or_default();
        let limit = |s: &str| s.chars().take(300).collect::<String>();
        json!({"hasSession":true,"isPlaying":t.playing,"status":if t.playing{"Играет"}else{"Пауза"},
            "title":limit(&t.title),"artist":limit(&t.artist),"album":limit(&t.album),"sourceApp":limit(&t.provider),
            "coverPath":"","positionSeconds":pos/10_000_000,"durationSeconds":len/10_000_000,
            "positionText":Timeline::timestamp(pos),"durationText":Timeline::timestamp(len),
            "progressPercent":if len>0{(100.*pos as f64/len as f64).clamp(0.,100.)}else{0.}})
    }
}
impl Extras {
    pub(crate) fn widget_media(&mut self, ctx: &egui::Context) -> Value {
        self.media.get_or_insert_with(Media::start).for_widget(ctx)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn local_timestamp_order_offset_and_seeking() {
        let l = Lyrics::parse(
            "[offset:-100]\n[00:02.50]Вторая\n[00:01.25][00:05.25]Первая\n[99:xx]неверно",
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

#[test]
fn pause_smoothing_and_seek_respect_track_duration() {
    let old = Timeline {
        start: 0,
        length: 600_000_000,
        current: 80_000_000,
        rate: 1.,
        measured: Instant::now() - Duration::from_secs(2),
        seek: true,
        snapshot: None,
    };
    let mut stopped = Timeline { rate: 0., ..old };
    stopped.follow(old);
    assert!((100_000_000..112_000_000).contains(&stopped.position()));
    let mut seek = Timeline {
        current: 500_000_000,
        rate: 0.,
        ..old
    };
    seek.follow(old);
    assert_eq!(seek.position(), 500_000_000);
    assert_eq!(Timeline::timestamp(3661 * 10000000), "1:01:01");
}
