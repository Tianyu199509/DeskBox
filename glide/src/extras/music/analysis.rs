//! Adapted from DeskBox 1.6.5 MusicSpectrumFft and MusicWidgetContent,
//! © 2026 Tianyu Zhu. GPL-3.0-only. No audio devices or UI dependencies.
use std::f32::consts::{PI, TAU};

pub const SAMPLES: usize = 1024;
pub const BANDS: usize = 24;
pub type Levels = [f32; BANDS];

#[derive(Default, Debug, Clone, Copy, PartialEq, Eq)]
pub enum Layout {
    #[default]
    Auto,
    Cover,
    Controls,
    Vertical,
    Horizontal,
}
impl Layout {
    pub const OPTIONS: [(Self, &'static str); 5] = [
        (Self::Auto, "По размеру окна"),
        (Self::Cover, "Обложка"),
        (Self::Controls, "Управление"),
        (Self::Vertical, "Пластинка сверху"),
        (Self::Horizontal, "Пластинка слева"),
    ];
    pub fn resolve(self, w: f32, h: f32) -> Self {
        match self {
            Self::Auto if w.min(h) < 180. => Self::Cover,
            Self::Auto => Self::Controls,
            _ => self,
        }
    }
}

pub fn button_size(width: f32) -> f32 {
    (28. + ((width - 180.) / 140.).clamp(0., 1.) * 4.).round()
}

#[derive(Default, Debug, Clone, Copy, PartialEq, Eq)]
pub enum Style {
    #[default]
    Auto,
    Wave,
    Scrub,
    Peaks,
    Silk,
    Matrix,
    Halo,
    Off,
}
impl Style {
    pub const OPTIONS: [(Self, &'static str); 8] = [
        (Self::Auto, "По виду плеера"),
        (Self::Wave, "Симметричная волна"),
        (Self::Scrub, "Волна с перемоткой"),
        (Self::Peaks, "Столбики с пиками"),
        (Self::Silk, "Северное сияние"),
        (Self::Matrix, "Светодиоды"),
        (Self::Halo, "Кольцо вокруг обложки"),
        (Self::Off, "Выключен"),
    ];
    pub fn resolve(self, layout: Layout) -> Self {
        if self != Self::Auto {
            return self;
        }
        match layout {
            Layout::Auto | Layout::Controls => Self::Silk,
            Layout::Cover => Self::Wave,
            Layout::Vertical => Self::Halo,
            Layout::Horizontal => Self::Peaks,
        }
    }
}

pub struct Analyzer {
    samples: [f32; SAMPLES],
    window: [f32; SAMPLES],
    pos: usize,
    specs: [(f32, f32, f32); BANDS],
    peak: f32,
}
impl Analyzer {
    pub fn new(rate: u32) -> Self {
        let bins = SAMPLES as f32 / rate.max(8000) as f32;
        let edge = |i: usize| 45. * (15000_f32 / 45.).powf(i as f32 / BANDS as f32);
        Self {
            samples: [0.; SAMPLES],
            pos: 0,
            peak: 0.35,
            window: std::array::from_fn(|i| {
                0.5 - 0.5 * (TAU * i as f32 / (SAMPLES - 1) as f32).cos()
            }),
            specs: std::array::from_fn(|i| {
                let (lo, hi) = (edge(i), edge(i + 1));
                let tilt = ((lo * hi).sqrt() / 180.).powf(0.34).clamp(0.78, 2.85);
                (lo * bins, hi * bins, tilt)
            }),
        }
    }
    pub fn push(&mut self, v: f32) {
        self.samples[self.pos] = if v.is_finite() { v.clamp(-1., 1.) } else { 0. };
        self.pos = (self.pos + 1) % SAMPLES;
    }
    pub fn spectrum(&mut self) -> Levels {
        let power = self.samples.iter().map(|x| x * x).sum::<f32>();
        if power < 0.00035_f32.powi(2) * SAMPLES as f32 {
            return [0.; BANDS];
        }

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
        const MAX: usize = SAMPLES / 2 - 1;
        let magnitude: [f32; SAMPLES / 2] = std::array::from_fn(|i| {
            let (re, im) = bins[i];
            (re * re + im * im).sqrt() * (4. / SAMPLES as f32)
        });
        let raw = self.specs.map(|(lo, hi, gain)| {
            let value = if hi - lo < 1.15 {
                interpolate(((lo + hi) * 0.5).clamp(1., MAX as f32), MAX, |i| {
                    magnitude[i]
                })
            } else {
                let first = (lo.floor() as usize).clamp(1, MAX);
                let last = (hi.ceil() as usize).clamp(first, MAX);
                strength(&magnitude[first..=last])
            };
            value * gain
        });
        let peak = raw.into_iter().fold(0., f32::max);
        self.peak += if peak > self.peak {
            (peak - self.peak) * 0.24
        } else {
            (peak.max(0.18) - self.peak) * 0.025
        };
        let gain = (0.52 / self.peak.max(0.12)).clamp(0.75, 3.);
        raw.map(|x| {
            ((20. * (x * gain + 1e-6).log10() + 46.) / 43.)
                .clamp(0., 1.)
                .powf(1.22)
        })
    }
}
fn strength(values: &[f32]) -> f32 {
    values.iter().copied().fold(0., f32::max) * 0.68
        + values.iter().sum::<f32>() * 0.32 / values.len() as f32
}
pub fn badge(v: &Levels) -> [f32; 4] {
    std::array::from_fn(|i| strength(&v[i * 6..i * 6 + 6]))
}
fn interpolate(at: f32, last: usize, sample: impl Fn(usize) -> f32) -> f32 {
    let i = (at as usize).min(last);
    let a = sample(i);
    a + (sample((i + 1).min(last)) - a) * at.fract()
}
pub fn map(v: &Levels, style: Style, i: usize, count: usize) -> f32 {
    let t = i as f32 / (count - 1).max(1) as f32;
    let pair = |u: f32, side: usize| interpolate(u * 11., 11, |k| v[2 * k + side]);
    match style {
        Style::Wave | Style::Scrub => {
            let d = (2. * t - 1.).abs();
            pair(d, usize::from(t >= 0.5)) * (0.56 + 0.44 * (d * PI * 0.5).cos())
        }
        Style::Halo => {
            let d = (2. * i as f32 / count as f32 - 1.).abs();
            let avg = (pair(d, 0) + pair(d, 1)) * 0.5;
            let side = pair(d, usize::from(i > count / 2));
            (avg + (side - avg) * (d * PI).sin() * 0.75) * (1. - 0.28 * d)
        }
        _ => interpolate(t * 23., 23, |k| v[k]) * (0.88 + 0.14 * (t * PI).sin()),
    }
    .clamp(0., 1.)
}

#[derive(Default)]
pub struct Motion {
    pub levels: Levels,
    pub peaks: Levels,
    pub time: f32,
    silent: f32,
    blend: f32,
}
impl Motion {
    pub fn advance(&mut self, dt: f32, playing: bool, live: bool, input: Levels) {
        if !playing {
            *self = Self::default();
            return;
        }
        let dt = dt.clamp(0.001, 0.25);
        self.time = (self.time + dt) % 3600.;
        let t = self.time;
        if live && input.iter().any(|&v| v > 0.) {
            self.silent = 0.;
        } else {
            self.silent += dt;
        }
        self.blend = if self.silent >= if live { 1. } else { 0.2 } {
            (self.blend + dt / 0.45).min(1.)
        } else {
            (self.blend - dt / 0.12).max(0.)
        };
        let breath = 0.72 + 0.28 * (t * 1.45).sin();
        for (i, &sample) in input.iter().enumerate() {
            let k = i as f32;
            let wave = 0.5
                + 0.225 * (t * 3.1 + k * 0.48).sin()
                + 0.175 * (t * 4.7 - k * 0.33 + 1.1).sin()
                + 0.1 * (t * 1.9 + k * 0.77 + 2.4).sin();
            let fallback =
                ((0.12 + 0.42 * wave * (1. - 0.34 * k / 23.)) * breath).clamp(0.08, 0.56);
            let level = sample + (fallback - sample) * self.blend;
            self.levels[i] = (self.levels[i] - dt * 3.4).max(level);
            self.peaks[i] = (self.peaks[i] - dt * 0.76).max(self.levels[i]);
        }
    }
}

#[cfg(test)]
#[path = "analysis_tests.rs"]
mod tests;
