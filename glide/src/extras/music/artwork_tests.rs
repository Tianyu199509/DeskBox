use super::*;
#[test]
fn artwork_ignores_transparency_and_favors_chromatic_pixels() {
    let mut p = [[14, 12, 12, 255]; 100];
    p[80..].fill([225, 35, 45, 255]);
    assert_eq!(dominant(p), Some([225, 35, 45]));
    assert_eq!(dominant([[0, 100, 110, 128]]), Some([0, 199, 219]));
    assert_eq!(dominant([[0, 0, 0, 0]]), None);
    assert!((45..=70).contains(&backdrop([2; 3])[0]));
    assert!((195..=220).contains(&backdrop([254; 3])[0]));
}
