//! Source comparison. This fixture is deliberately opt-in. No existing widget or
//! installed profile is loaded and scripts from the checkout are never executed.
use super::*;

const NAMES: [&str; 14] = [
    "agent-hud",
    "ai-inbox",
    "ai-pulse",
    "countdown",
    "dev-toolbox",
    "focus-dial",
    "hydration",
    "news-rss",
    "pomodoro",
    "snippet-grid",
    "sys-pulse",
    "todo-agenda",
    "weather-desk",
    "world-clock",
];
fn load_fixture(folder: &std::path::Path, name: &str) -> Result<String> {
    use zip::write::SimpleFileOptions;
    let mut zip = zip::ZipWriter::new(Cursor::new(Vec::new()));
    for entry in [
        "manifest.json",
        "locales/en-US.json",
        "locales/ru-RU.json",
        "logic.js",
    ] {
        let path = folder.join(name).join(entry);
        if entry != "manifest.json" && !path.is_file() {
            continue;
        }
        let raw = std::fs::read(path).map_err(|e| format!("{entry}: {e}"))?;
        zip.start_file(entry, SimpleFileOptions::default())
            .map_err(|e| e.to_string())?;
        zip.write_all(&raw).map_err(|e| e.to_string())?;
    }
    let temp = tempfile::tempdir().map_err(|e| e.to_string())?;
    let archive = temp.path().join("fixture.dbxwidget");
    std::fs::write(
        &archive,
        zip.finish().map_err(|e| e.to_string())?.into_inner(),
    )
    .map_err(|e| e.to_string())?;
    package::load(&archive)
}
#[test]
#[ignore = "Требуется локальная копия исходников DeskBox b0adc5e рядом с glide"]
fn reference_manifests_and_rendering() {
    let dir = std::path::Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("../src/DeskBox/Assets/CustomWidgets/Templates");
    let mut errors = vec![];
    for name in NAMES {
        eprintln!("CHECK: {name}");
        let mut studio = Studio::default();
        let test = load_fixture(&dir, name).and_then(|content| studio.preview(&content));
        if let Err(why) = test {
            errors.push(format!("{name}: {why}"));
            continue;
        }
        let rendered = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
            let ctx = Context::default();
            crate::style::fonts(&ctx);
            for dark in [true, false] {
                crate::style::theme(&ctx, dark);
                let labels = draw(&ctx, &mut studio, vec2(600., 480.), vec![]);
                assert!(!labels.is_empty(), "{name}");
            }
            studio.confirm().unwrap();
            for dark in [true, false] {
                crate::style::theme(&ctx, dark);
                draw(&ctx, &mut studio, vec2(340., 280.), vec![]);
            }
        }));
        if rendered.is_err() {
            errors.push(format!("{name}: не прошла отрисовка"));
            continue;
        }
        eprintln!("OK: {name}");
    }
    assert!(
        errors.is_empty(),
        "{} из {} не прошли\n{}",
        errors.len(),
        NAMES.len(),
        errors.join("\n")
    );
}
