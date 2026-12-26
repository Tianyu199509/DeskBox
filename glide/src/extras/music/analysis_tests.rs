use super::*;
#[test]
fn perceptual_bands_match_reference_tones() {
    for (hz, range) in [(85., 0..=5), (1100., 10..=16), (8500., 19..=23)] {
        let mut a = Analyzer::new(48000);
        for i in 0..SAMPLES {
            a.push(0.75 * (std::f32::consts::TAU * hz * i as f32 / 48000.).sin());
        }
        let levels = a.spectrum();
        let best = (0..BANDS)
            .max_by(|&i, &j| levels[i].total_cmp(&levels[j]))
            .unwrap();
        assert!(range.contains(&best) && levels[best] > 0.55, "{hz}: {best}");
    }
    assert_eq!((SAMPLES, BANDS), (1024, 24));
}

#[test]
fn rms_gate_ignores_noise_and_nonfinite_samples() {
    let mut a = Analyzer::new(44100);
    for i in 0..SAMPLES {
        a.push(if i % 2 == 0 { f32::NAN } else { 0.0001 });
    }
    assert!(a.spectrum().iter().all(|&x| x == 0.));
}
#[test]
fn fallback_crossfades_then_stops_and_recovers() {
    let mut m = Motion::default();
    for _ in 0..30 {
        m.advance(0.032, true, true, [0.; BANDS]);
    }
    assert_eq!(m.blend, 0.);
    for _ in 0..20 {
        m.advance(0.032, true, true, [0.; BANDS]);
    }
    assert!(m.levels.iter().all(|v| (0.08..=0.56).contains(v)));
    for _ in 0..8 {
        m.advance(0.032, true, true, [0.8; BANDS]);
    }
    assert_eq!(m.blend, 0.);
    assert!(m.levels[0] > 0.55);
    m.advance(0.032, false, false, [0.8; BANDS]);
    assert_eq!(m.levels, [0.; BANDS]);
    for _ in 0..24 {
        m.advance(0.032, true, false, [0.; BANDS]);
    }
    assert!(m.levels.iter().any(|&v| v > 0.12));
}

#[test]
fn wave_peak_halo_and_badge_distribute_bass() {
    let mut levels = [0.; BANDS];
    levels[..4].copy_from_slice(&[1., 0.9, 0.8, 0.75]);
    let bar = |mode, i, n| map(&levels, mode, i, n);
    assert!(bar(Style::Wave, 11, 24) > 0.75 && bar(Style::Wave, 12, 24) > 0.75);
    assert!(bar(Style::Wave, 0, 24) < 0.05 && bar(Style::Wave, 23, 24) < 0.05);
    assert!(bar(Style::Peaks, 0, 16) > 0.8 && bar(Style::Matrix, 15, 16) < 0.05);
    assert!(bar(Style::Halo, 20, 40) > 0.8);
    assert!((bar(Style::Halo, 0, 40) - bar(Style::Halo, 39, 40)).abs() < 0.08);
    assert!(badge(&levels)[0] > 0.7 && badge(&levels)[3] == 0.);
}

#[test]
fn adaptive_layout_and_explicit_style_priority() {
    assert_eq!(Layout::Auto.resolve(179.9, 300.), Layout::Cover);
    assert_eq!(Layout::Auto.resolve(320., 179.9), Layout::Cover);
    assert_eq!(Layout::Auto.resolve(180., 180.), Layout::Controls);
    for (layout, style) in [
        (Layout::Cover, Style::Wave),
        (Layout::Controls, Style::Silk),
        (Layout::Vertical, Style::Halo),
        (Layout::Horizontal, Style::Peaks),
    ] {
        assert_eq!(Style::Auto.resolve(layout), style);
        for (explicit, _) in Style::OPTIONS.into_iter().skip(1) {
            assert_eq!(explicit.resolve(layout), explicit);
        }
    }
    assert_eq!(Layout::OPTIONS.len(), 5);
    assert_eq!(Style::OPTIONS.len(), 8);
    assert_eq!(
        [180., 250., 320., 480.].map(button_size),
        [28., 30., 32., 32.]
    );
}
