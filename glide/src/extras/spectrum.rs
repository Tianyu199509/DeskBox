//! Opt-in Windows render-endpoint spectrum. The worker retains only a short
//! analysis window in memory. Only band magnitudes reach the UI. No microphone.
use super::*;
use windows::Win32::{
    Media::Audio::*,
    System::Com::{CLSCTX_ALL, CoCreateInstance, CoTaskMemFree},
};
#[path = "music/analysis.rs"]
mod analysis;
use analysis::{Analyzer, BANDS, Levels, Motion, SAMPLES, Style, map};
pub(super) use analysis::{Layout, button_size};
#[derive(Clone, Copy)]
enum Sample {
    Float,
    I16,
    I24,
    I32,
}
impl Sample {
    fn read(self, s: &[u8]) -> f32 {
        match self {
            Self::Float => f32::from_le_bytes(s.try_into().unwrap()),
            Self::I16 => i16::from_le_bytes(s.try_into().unwrap()) as f32 / 32768.,
            Self::I24 => i32::from_le_bytes([0, s[0], s[1], s[2]]) as f32 / 2147483648.,
            Self::I32 => i32::from_le_bytes(s.try_into().unwrap()) as f32 / 2147483648.,
        }
    }
    fn parse(tag: u16, bits: u16) -> Option<Self> {
        match (tag, bits) {
            (3, 32) => Some(Self::Float),
            (1, 16) => Some(Self::I16),
            (1, 24) => Some(Self::I24),
            (1, 32) => Some(Self::I32),
            _ => None,
        }
    }
}
struct Mix(*mut WAVEFORMATEX);
impl Drop for Mix {
    fn drop(&mut self) {
        unsafe { CoTaskMemFree(Some(self.0.cast())) };
    }
}
fn capture(keep: mpsc::Receiver<()>, levels: SyncSender<Levels>) -> Option<()> {
    if isolated() {
        return None;
    }
    // SAFETY: initialized MTA thread, all COM references stay on this thread.
    // GetMixFormat provides a WAVEFORMATEX and cbSize bytes of extension.
    unsafe {
        let devices: IMMDeviceEnumerator =
            CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_ALL).ok()?;
        let endpoint = devices
            .GetDefaultAudioEndpoint(eRender, eMultimedia)
            .or_else(|_| devices.GetDefaultAudioEndpoint(eRender, eConsole))
            .ok()?;
        let client: IAudioClient = endpoint.Activate(CLSCTX_ALL, None).ok()?;
        let mix = Mix(client.GetMixFormat().ok()?);
        if mix.0.is_null() {
            return None;
        }
        let fmt = mix.0.read_unaligned();
        let tag = if fmt.wFormatTag == 0xfffe && fmt.cbSize >= 22 {
            let sub = mix
                .0
                .cast::<WAVEFORMATEXTENSIBLE>()
                .read_unaligned()
                .SubFormat;
            match sub.to_u128() {
                0x00000003_0000_0010_8000_00aa00389b71 => 3,
                0x00000001_0000_0010_8000_00aa00389b71 => 1,
                _ => return None,
            }
        } else {
            fmt.wFormatTag
        };
        let sample = Sample::parse(tag, fmt.wBitsPerSample)?;
        let sample_rate = fmt.nSamplesPerSec;
        let bytes = usize::from(fmt.wBitsPerSample / 8);
        let channels = usize::from(fmt.nChannels);
        let stride = usize::from(fmt.nBlockAlign);
        if !(1..=32).contains(&channels)
            || !(8000..=384000).contains(&sample_rate)
            || bytes * channels != stride
        {
            return None;
        }
        client
            .Initialize(
                AUDCLNT_SHAREMODE_SHARED,
                AUDCLNT_STREAMFLAGS_LOOPBACK,
                500_000,
                0,
                mix.0,
                None,
            )
            .ok()?;
        let reader: IAudioCaptureClient = client.GetService().ok()?;
        let mut analyzer = Analyzer::new(fmt.nSamplesPerSec);
        client.Start().ok()?;
        let mut heartbeat = Instant::now();
        loop {
            match keep.try_recv() {
                Ok(()) => heartbeat = Instant::now(),
                Err(mpsc::TryRecvError::Disconnected) => break,
                Err(mpsc::TryRecvError::Empty)
                    if heartbeat.elapsed() > Duration::from_millis(750) =>
                {
                    break;
                }
                _ => {}
            }
            let mut filled = false;
            for _ in 0..64 {
                if reader.GetNextPacketSize().ok()? == 0 {
                    break;
                }
                let (mut data, mut frames, mut flags) = (std::ptr::null_mut(), 0, 0);
                reader
                    .GetBuffer(&mut data, &mut frames, &mut flags, None, None)
                    .ok()?;
                // The frame buffer is owned by WASAPI until ReleaseBuffer.
                // A silent packet may supply a null pointer.
                if frames > 0 {
                    filled = true;
                    if flags & AUDCLNT_BUFFERFLAGS_SILENT.0 as u32 != 0 || data.is_null() {
                        for _ in 0..frames.min(SAMPLES as u32) {
                            analyzer.push(0.);
                        }
                    } else {
                        let pcm = std::slice::from_raw_parts(data, frames as usize * stride);
                        for frame in pcm.chunks_exact(stride) {
                            let mono = frame
                                .chunks_exact(bytes)
                                .map(|v| sample.read(v))
                                .sum::<f32>()
                                / channels as f32;
                            analyzer.push(mono);
                        }
                    }
                }
                reader.ReleaseBuffer(frames).ok()?;
            }
            let frame = if filled {
                analyzer.spectrum()
            } else {
                [0.; BANDS]
            };
            if matches!(
                levels.try_send(frame),
                Err(mpsc::TrySendError::Disconnected(_))
            ) {
                break;
            }
            std::thread::sleep(Duration::from_millis(24));
        }
        let _ = client.Stop();
    }
    Some(())
}
struct Worker {
    keep: SyncSender<()>,
    rx: Receiver<Levels>,
}
impl Worker {
    fn start() -> Option<Self> {
        if isolated() {
            return None;
        }
        let (keep, requests) = mpsc::sync_channel(1);
        let (tx, rx) = mpsc::sync_channel(2);
        std::thread::Builder::new()
            .name("music-spectrum".into())
            .spawn(move || {
                if unsafe { RoInitialize(RO_INIT_MULTITHREADED) }.is_err() {
                    return;
                }
                capture(requests, tx);
                unsafe { RoUninitialize() };
            })
            .ok()?;
        Some(Self { keep, rx })
    }
}
#[derive(Default)]
pub(super) struct Spectrum {
    live: bool,
    unavailable: bool,
    style: Style,
    current: Style,
    worker: Option<Worker>,
    input: Levels,
    motion: Motion,
    last: Option<Instant>,
    received: Option<Instant>,
}
impl Spectrum {
    pub fn options(&mut self, ui: &mut Ui) {
        ui.menu_button("Спектр", |ui| {
            for (value, label) in Style::OPTIONS {
                if ui.selectable_value(&mut self.style, value, label).clicked() {
                    ui.close();
                }
            }
            ui.separator();
            let hint = concat!(
                "По умолчанию используется анимация. ",
                "Анализ охватывает весь звук устройства вывода, ",
                "без микрофона и записи на диск."
            );
            if ui
                .add_enabled(
                    !isolated() && self.style != Style::Off,
                    egui::Checkbox::new(&mut self.live, "Анализ системного звука"),
                )
                .on_hover_text(hint)
                .changed()
            {
                self.unavailable = false;
            }
            if self.unavailable {
                ui.weak("Нет доступа к звуку. Включена анимация.");
            }
        });
    }
    pub fn stop(&mut self) {
        self.worker = None;
        self.input = [0.; BANDS];
        self.last = None;
        self.received = None;
        self.motion = Motion::default();
    }
    pub fn begin(&mut self, ui: &Ui, playing: bool, layout: Layout) {
        self.current = self.style.resolve(layout);
        if !playing || self.current == Style::Off || !ui.is_visible() {
            self.stop();
            return;
        }
        let now = Instant::now();
        if self
            .last
            .is_some_and(|t| t.elapsed() > Duration::from_millis(750))
        {
            self.stop();
        }
        let dt = self
            .last
            .replace(now)
            .map_or(0.032, |t| now.saturating_duration_since(t).as_secs_f32());
        if self.live && !isolated() {
            if self.worker.is_none() {
                self.worker = Worker::start();
            }
            if let Some(worker) = &self.worker
                && !matches!(
                    worker.keep.try_send(()),
                    Err(mpsc::TrySendError::Disconnected(_))
                )
            {
                if let Some(frame) = worker.rx.try_iter().last() {
                    self.input = frame;
                    self.received = Some(now);
                } else if self
                    .received
                    .is_none_or(|t| t.elapsed() > Duration::from_millis(125))
                {
                    self.input = [0.; BANDS];
                }
            } else {
                self.live = false;
                self.unavailable = true;
            }
        }
        if !self.live || isolated() {
            self.worker = None;
            self.input = [0.; BANDS];
        }
        self.motion
            .advance(dt, true, self.worker.is_some(), self.input);
        ui.ctx().request_repaint_after(Duration::from_millis(33));
    }
    pub fn halo(&self) -> bool {
        self.current == Style::Halo
    }
    pub fn ring(&self, ui: &Ui, center: egui::Pos2, radius: f32) {
        if self.last.is_none() || !self.halo() {
            return;
        }
        for i in 0..64 {
            let a = std::f32::consts::TAU * i as f32 / 64.;
            let direction = vec2(a.sin(), -a.cos());
            let v = map(&self.motion.levels, Style::Halo, i, 64);
            ui.painter().line_segment(
                [
                    center + direction * (radius * 0.78),
                    center + direction * (radius * (0.8 + 0.2 * v)),
                ],
                egui::Stroke::new(
                    (radius * 0.047).clamp(1., 3.),
                    accent(ui).gamma_multiply(0.55 + 0.45 * v),
                ),
            );
        }
    }
    pub fn badge(&self, ui: &mut Ui) {
        if self.last.is_none() || ui.available_width() < 24. {
            return;
        }
        let (r, _) = ui.allocate_exact_size(vec2(19., 16.), Sense::hover());
        for (i, v) in analysis::badge(&self.motion.levels).into_iter().enumerate() {
            let base = pos2(r.left() + 2. + i as f32 * 4.5, r.bottom());
            ui.painter().line_segment(
                [base, base - vec2(0., 2. + v * 13.)],
                egui::Stroke::new(2.5, accent(ui)),
            );
        }
    }
    pub fn strip(&self, ui: &mut Ui, progress: f32, seek: bool) -> Option<f32> {
        if self.halo()
            || self.current == Style::Off
            || (self.last.is_none() && self.current != Style::Scrub)
        {
            return None;
        }
        let scrub = self.current == Style::Scrub && seek;
        let (r, response) = ui.allocate_exact_size(
            vec2(ui.available_width().max(1.), 28.),
            if scrub {
                Sense::click_and_drag()
            } else {
                Sense::hover()
            },
        );
        let n = (r.width() / 5.).clamp(12., 128.) as usize;
        let width = r.width() / n as f32;
        let p = ui.painter_at(r);
        let tint = accent(ui);
        let mut prev = [None; 3];
        for i in 0..n {
            let t = (i as f32 + 0.5) / n as f32;
            let x = r.left() + t * r.width();
            let level = map(&self.motion.levels, self.current, i, n);
            let h = 2. + level * (r.height() - 5.);
            let line = |y: f32, h: f32, color: egui::Color32| {
                p.rect_filled(
                    egui::Rect::from_center_size(pos2(x, y), vec2(width * 0.65, h)),
                    2,
                    color,
                );
            };
            match self.current {
                Style::Silk => {
                    for (k, last) in prev.iter_mut().enumerate() {
                        let phase = k as f32 * 1.6 + self.motion.time * (1.55 + k as f32 * 0.3);
                        let pt = pos2(
                            x,
                            r.center().y + (t * 10. + phase).sin() * (3. + level * 9.),
                        );
                        if let Some(a) = last.replace(pt) {
                            p.line_segment(
                                [a, pt],
                                egui::Stroke::new(
                                    2. + level * 3.,
                                    tint.gamma_multiply(0.78 - 0.18 * k as f32),
                                ),
                            );
                        }
                    }
                }
                Style::Matrix => {
                    for j in 0..7 {
                        let color = if j as f32 / 7. < level {
                            tint
                        } else {
                            tint.gamma_multiply(0.12)
                        };
                        line(r.bottom() - 2. - j as f32 * 4., 2.8, color);
                    }
                }
                Style::Peaks => {
                    let peak = map(&self.motion.peaks, self.current, i, n);
                    line(r.bottom() - h / 2., h, tint.gamma_multiply(0.7));
                    line(r.bottom() - 3. - peak * (r.height() - 5.), 1.8, tint);
                }
                _ => {
                    let color = if self.current == Style::Scrub && t > progress {
                        quiet(ui)
                    } else {
                        tint
                    };
                    line(r.center().y, h, color);
                }
            }
        }
        if scrub {
            let commit = response.clicked() || response.drag_stopped();
            response
                .on_hover_cursor(egui::CursorIcon::PointingHand)
                .on_hover_text("Перемотка по волне");
            if commit && let Some(pt) = ui.input(|s| s.pointer.latest_pos()) {
                return Some(((pt.x - r.left()) / r.width()).clamp(0., 1.));
            }
        }
        None
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn tone_and_silence_are_distinct_without_audio_devices() {
        let mut a = Analyzer::new(48000);
        assert!(a.spectrum().iter().all(|&v| v == 0.));
        for i in 0..SAMPLES {
            a.push((i as f32 * std::f32::consts::TAU * 40. / SAMPLES as f32).sin() * 0.5);
        }
        let levels = a.spectrum();
        let best = levels
            .iter()
            .enumerate()
            .max_by(|a, b| a.1.total_cmp(b.1))
            .unwrap()
            .0;
        assert!((13..=16).contains(&best));
        assert!(levels[best] > 0.8);
        assert!(Worker::start().is_none());
        assert_eq!(Sample::I16.read(&[0, 128]), -1.);
        assert_eq!(Sample::I24.read(&[0, 0, 128]), -1.);
    }

    #[test]
    fn all_styles_render_without_capture_and_clear_on_pause() {
        let ctx = egui::Context::default();
        for (style, _) in Style::OPTIONS {
            let mut s = Spectrum {
                style,
                live: true,
                ..Default::default()
            };
            let output = ctx.run_ui(
                egui::RawInput {
                    screen_rect: Some(egui::Rect::from_min_size(
                        egui::Pos2::ZERO,
                        vec2(150., 150.),
                    )),
                    ..Default::default()
                },
                |ui| {
                    s.begin(ui, true, Layout::Horizontal);
                    assert!(s.worker.is_none());
                    s.badge(ui);
                    s.ring(ui, pos2(60., 60.), 38.);
                    assert!(s.strip(ui, 0.5, true).is_none());
                    assert!(ui.min_rect().width() <= 150.1);
                    s.begin(ui, false, Layout::Horizontal);
                    assert!(s.last.is_none() && s.worker.is_none());
                    assert_eq!(s.motion.levels, [0.; BANDS]);
                },
            );
            output.drop_without_applying_deltas();
        }
    }
}
