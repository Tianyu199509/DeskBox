//! Opt-in Windows render-endpoint spectrum. The worker retains only a short
//! analysis window in memory. Only band magnitudes reach the UI. No microphone.
use super::*;
use windows::Win32::{
    Media::Audio::*,
    System::Com::{CLSCTX_ALL, CoCreateInstance, CoTaskMemFree},
};
const SAMPLES: usize = 2048;
const BANDS: usize = 28;
const MIN_HZ: f32 = 50.;
const MAX_HZ: f32 = 15_000.;
type Levels = [f32; BANDS];

struct Analyzer {
    samples: [f32; SAMPLES],
    window: [f32; SAMPLES],
    pos: usize,
    bands: [usize; SAMPLES / 2],
}
impl Analyzer {
    fn new(sample_rate: u32) -> Self {
        let max = MAX_HZ.min(sample_rate as f32 * 0.5);
        Self {
            samples: [0.; SAMPLES],
            pos: 0,
            window: std::array::from_fn(|i| {
                0.5 - 0.5 * (std::f32::consts::TAU * i as f32 / SAMPLES as f32).cos()
            }),
            bands: std::array::from_fn(|i| {
                let freq = i as f32 * sample_rate as f32 / SAMPLES as f32;
                if freq > max || freq < MIN_HZ {
                    return BANDS;
                }
                (((freq / MIN_HZ).ln() / (max / MIN_HZ).ln() * BANDS as f32) as usize)
                    .min(BANDS - 1)
            }),
        }
    }
    fn push(&mut self, v: f32) {
        self.samples[self.pos] = if v.is_finite() { v.clamp(-1., 1.) } else { 0. };
        self.pos = (self.pos + 1) % SAMPLES;
    }
    fn spectrum(&self) -> Levels {
        // Radix-2, decimation in time with bit-reversed windowed input.
        let mut bins = [(0f32, 0f32); SAMPLES];
        for i in 0..SAMPLES {
            let dst = i.reverse_bits() >> (usize::BITS - SAMPLES.ilog2());
            bins[dst].0 = self.samples[(self.pos + i) % SAMPLES] * self.window[i];
        }
        let mut width = 2;
        while width <= SAMPLES {
            let (sin, cos) = (-std::f32::consts::TAU / width as f32).sin_cos();
            for block in bins.chunks_exact_mut(width) {
                let (left, right) = block.split_at_mut(width / 2);
                let (mut c, mut s) = (1., 0.);
                for (a, b) in left.iter_mut().zip(right) {
                    let (re, im) = (b.0 * c - b.1 * s, b.0 * s + b.1 * c);
                    *b = (a.0 - re, a.1 - im);
                    *a = (a.0 + re, a.1 + im);
                    (c, s) = (c * cos - s * sin, s * cos + c * sin);
                }
            }
            width *= 2;
        }
        let mut values = [0f32; BANDS];
        for (&band, &(x, y)) in self.bands.iter().zip(&bins) {
            if band < BANDS {
                values[band] = values[band].max(x.hypot(y));
            }
        }
        values.map(|mag| {
            ((20. * (mag * 4. / SAMPLES as f32).max(1e-6).log10() + 72.) / 72.).clamp(0., 1.)
        })
    }
}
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
        let endpoint = devices.GetDefaultAudioEndpoint(eRender, eMultimedia).ok()?;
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
    active: bool,
    worker: Option<Worker>,
    levels: Levels,
    last: Option<Instant>,
}
impl Spectrum {
    pub fn options(&mut self, ui: &mut Ui) {
        ui.add_enabled(
            !isolated(),
            egui::Checkbox::new(&mut self.active, "Спектр системного звука"),
        )
        .on_hover_text(
            "Показывать частоты всего выводимого звука при воспроизведении. Без записи на диск.",
        );
    }
    pub fn show(&mut self, ui: &mut Ui, playing: bool) {
        if !self.active || !playing || isolated() {
            self.worker = None;
            return;
        }
        if self
            .last
            .is_some_and(|t| t.elapsed() > Duration::from_millis(750))
        {
            self.worker = None;
        }
        self.last = Some(Instant::now());
        if self.worker.is_none() {
            self.worker = Worker::start();
        }
        if let Some(worker) = &self.worker
            && !matches!(
                worker.keep.try_send(()),
                Err(mpsc::TrySendError::Disconnected(_))
            )
        {
            for values in worker.rx.try_iter() {
                for (level, new) in self.levels.iter_mut().zip(values) {
                    *level = (*level * 0.82).max(new);
                }
            }
        } else {
            ui.weak("Спектр недоступен для этого устройства.");
            self.active = false;
            return;
        }
        let (r, _) = ui.allocate_exact_size(vec2(ui.available_width(), 54.), Sense::hover());
        let step = r.width() / BANDS as f32;
        for (i, level) in self.levels.iter().enumerate() {
            let h = (level * 49.).max(2.);
            let center = pos2(r.left() + step * (i as f32 + 0.5), r.bottom() - h * 0.5);
            let color = accent(ui).gamma_multiply(0.4 + 0.6 * level);
            ui.painter().rect_filled(
                egui::Rect::from_center_size(center, vec2((step - 3.).clamp(2., 14.), h)),
                4,
                color,
            );
        }
        ui.ctx().request_repaint_after(Duration::from_millis(33));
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
        assert_eq!(best, a.bands[40]);
        assert!(levels[best] > 0.8);
        assert!(Worker::start().is_none());
        assert_eq!(Sample::I16.read(&[0, 128]), -1.);
        assert_eq!(Sample::I24.read(&[0, 0, 128]), -1.);
    }
}
