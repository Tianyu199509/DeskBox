// Original Glide mark. Render once for the PE resource, tray and application.
use std::{env, fs, path::PathBuf};

fn sample(x: f32, y: f32) -> [u8; 4] {
    let (x, y) = (x - 0.5, y - 0.5);
    let edge = (x.abs() - 0.28).max(0.).hypot((y.abs() - 0.28).max(0.));
    if edge > 0.21 {
        return [0; 4];
    }
    // Three swept feathers with a shared leading edge.
    let u = x + 0.5;
    let v = y + 0.5 + 0.22 * x;
    for (left, right, top, rgb) in [
        (0.14, 0.87, 0.252, [200, 217, 255, 255]),
        (0.21, 0.755, 0.432, [126, 168, 255, 255]),
        (0.295, 0.631, 0.612, [83, 119, 221, 255]),
    ] {
        let t = (v - top) / 0.144;
        if (0.0..=1.0).contains(&t) && u >= left + 0.097 * t * t && u < right - 0.103 * t {
            return rgb;
        }
    }
    // Copper edge identifies the Rust edition in the notification area.
    if edge > 0.168 {
        return [255, 158, 105, 255];
    }
    [29, 31, 47, 255]
}
fn main() {
    println!("cargo:rerun-if-changed=build.rs");
    let out = PathBuf::from(env::var_os("OUT_DIR").unwrap());
    weather(&out);
    let sizes = [16u8, 24, 32, 48, 64, 128];
    let mut ico = vec![0, 0, 1, 0, sizes.len() as u8, 0];
    let mut data = Vec::new();
    for n in sizes {
        let sz = u32::from(n);
        let mut dib = Vec::new();
        for d in [40, sz, sz * 2, 0x200001, 0, sz * sz * 4, 0, 0, 0, 0] {
            dib.extend(d.to_le_bytes());
        }
        let mut rgba = Vec::new();
        for y in 0..sz {
            for x in 0..sz {
                let mut pixel = [0u32; 4];
                for i in 0..4 {
                    for j in 0..4 {
                        let s = sample(
                            (4 * x + i) as f32 / (4 * sz) as f32,
                            (4 * y + j) as f32 / (4 * sz) as f32,
                        );
                        for k in 0..4 {
                            pixel[k] += s[k] as u32;
                        }
                    }
                }
                let div = (pixel[3] / 255).max(1);
                rgba.extend([
                    (pixel[0] / div) as u8,
                    (pixel[1] / div) as u8,
                    (pixel[2] / div) as u8,
                    (pixel[3] / 16) as u8,
                ]);
            }
        }
        if n == 128 {
            fs::write(out.join("logo.rgba"), &rgba).unwrap();
        }
        for row in rgba.chunks(n as usize * 4).rev() {
            for p in row.chunks(4) {
                dib.extend([p[2], p[1], p[0], p[3]]);
            }
        }
        dib.resize(dib.len() + (sz.div_ceil(32) * 4 * sz) as usize, 0);
        ico.extend([n, n, 0, 0, 1, 0, 32, 0]);
        ico.extend((dib.len() as u32).to_le_bytes());
        ico.extend(((6 + 16 * sizes.len() + data.len()) as u32).to_le_bytes());
        data.extend(dib);
    }
    ico.extend(data);
    let path = out.join("glide.ico");
    fs::write(&path, ico).unwrap();
    tauri_winres::WindowsResource::new()
        .set_icon(path.to_str().unwrap())
        .set("ProductName", "Glide Rust")
        .set("FileDescription", "Glide Rust — панели рабочего стола")
        .set(
            "LegalCopyright",
            "Unofficial fork of DeskBox © 2026 Tianyu Zhu. GPL-3.0-only.",
        )
        .compile()
        .unwrap();
}

// Rasterize the vendored weather artwork at compile time. The Windows binary
// needs neither a browser nor an SVG library at runtime.
fn weather(out: &std::path::Path) {
    use resvg::{tiny_skia, usvg};
    println!("cargo:rerun-if-changed=assets/weather");
    let mut entries =
        String::from("fn asset(pack:u8,name:&str)->Option<&'static [u8]>{match (pack,name){\n");
    for (index, pack) in ["cirrus", "flat", "fluent", "line"].into_iter().enumerate() {
        let dir = PathBuf::from("assets/weather").join(pack);
        let mut paths: Vec<_> = fs::read_dir(dir)
            .unwrap()
            .flatten()
            .map(|e| e.path())
            .collect();
        paths.sort();
        for path in paths {
            if path.extension().is_none_or(|x| x != "svg") {
                continue;
            }
            let name = path.file_stem().unwrap().to_str().unwrap();
            let file = format!("{pack}-{name}.rgba");
            let tree = usvg::Tree::from_data(&fs::read(&path).unwrap(), &usvg::Options::default())
                .unwrap();
            let mut pix = tiny_skia::Pixmap::new(112, 112).unwrap();
            let size = tree.size();
            let scale = 112. / size.width().max(size.height());
            let transform = tiny_skia::Transform::from_scale(scale, scale).post_translate(
                (112. - size.width() * scale) / 2.,
                (112. - size.height() * scale) / 2.,
            );
            resvg::render(&tree, transform, &mut pix.as_mut());
            assert!(pix.data().iter().any(|x| *x > 0), "empty icon {file}");
            fs::write(out.join(&file), pix.data()).unwrap();
            entries.push_str(&format!(
                "({},\"{name}\")=>Some(include_bytes!(\"{file}\")),\n",
                index + 1
            ));
        }
    }
    entries.push_str("_=>None}}\n");
    fs::write(out.join("weather.rs"), entries).unwrap();
}
