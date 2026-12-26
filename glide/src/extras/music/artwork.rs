//! Artwork tint adapted from DeskBox 1.6.5 MusicDominantColorExtractor,
//! © 2026 Tianyu Zhu. GPL-3.0-only. Input pixels are premultiplied RGBA.
#[derive(Default, Copy, Clone)]
struct Bucket {
    weight: f64,
    rgb: [f64; 3],
}
impl Bucket {
    fn add(&mut self, rgb: [f64; 3], w: f64) {
        self.weight += w;
        for (sum, v) in self.rgb.iter_mut().zip(rgb) {
            *sum += w * v;
        }
    }
}
pub(super) fn dominant(pixels: impl IntoIterator<Item = [u8; 4]>) -> Option<[u8; 3]> {
    let mut total = Bucket::default();
    let mut hues = [Bucket::default(); 12];
    for [r, g, b, a] in pixels {
        if a < 28 {
            continue;
        }
        let alpha = f64::from(a) / 255.;
        let rgb = [r, g, b].map(|v| (f64::from(v) / alpha).round().min(255.));
        let [r, g, b] = rgb;
        let hi = r.max(g).max(b);
        let d = hi - r.min(g).min(b);
        let s = d / hi.max(1.);
        let v = hi / 255.;
        total.add(rgb, alpha * (0.4 + s));
        if s < 0.14 || !(0.1..=0.97).contains(&v) {
            continue;
        }
        let h = if hi == r {
            (g - b) / d
        } else if hi == g {
            (b - r) / d + 2.
        } else {
            (r - g) / d + 4.
        };
        let weight = alpha * (0.30 + s * 1.65) * (1. - ((v - 0.58).abs() * 0.85).min(0.55));
        hues[(h.rem_euclid(6.) * 2.) as usize % 12].add(rgb, weight);
    }
    if total.weight <= 0.01 {
        return None;
    }
    let chosen = if hues.iter().map(|b| b.weight).sum::<f64>() >= 0.04 * total.weight {
        hues.into_iter()
            .max_by(|a, b| a.weight.total_cmp(&b.weight))?
    } else {
        total
    };
    Some(chosen.rgb.map(|v| (v / chosen.weight).round() as u8))
}
pub(super) fn backdrop(rgb: [u8; 3]) -> [u8; 3] {
    let lo = f64::from(*rgb.iter().min().unwrap());
    let hi = f64::from(*rgb.iter().max().unwrap());
    let l = (lo + hi) * 0.5;
    let new = l.clamp(0.22 * 255., 0.82 * 255.);
    let scale = new.min(255. - new) / l.min(255. - l).max(1.);
    rgb.map(|v| (new + (f64::from(v) - l) * scale).round() as u8)
}
#[cfg(test)]
#[path = "artwork_tests.rs"]
mod tests;
