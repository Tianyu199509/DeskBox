//! Opt-in native renderer check, only with an explicit isolated test profile.
//! Read back our own OpenGL viewport, without capturing the Windows desktop.
use crate::{
    widgets::{Key as Surface, Pin, Tool},
    workspace::{Desk, Page},
};
use eframe::egui::*;
use std::{path::PathBuf, time::Duration};
pub struct Checks {
    out: PathBuf,
    pass: usize,
    review_started: Option<std::time::Instant>,
    awaiting_preferences: Option<std::time::Instant>,
}
impl Checks {
    pub fn new(profile: Option<&PathBuf>) -> Option<Self> {
        let out = profile?.join("frames");
        if !std::env::args_os().any(|s| s == "--check-ui") || std::fs::create_dir_all(&out).is_err()
        {
            return None;
        }
        Some(Self {
            out,
            pass: 0,
            review_started: None,
            awaiting_preferences: None,
        })
    }
    pub fn run(&mut self, ctx: &Context, d: &mut Desk) {
        let ix = self.pass / 5;
        let pages = [
            (
                "files",
                d.layout
                    .panels
                    .first()
                    .map(|p| Page::Group(p.id))
                    .unwrap_or(Page::Settings),
            ),
            ("settings", Page::Settings),
            ("tasks", Page::Tool(Tool::Tasks)),
            ("notes", Page::Tool(Tool::Notes)),
            ("calendar", Page::Tool(Tool::Calendar)),
            ("weather", Page::Tool(Tool::Weather)),
            ("weather-details", Page::Tool(Tool::Weather)),
            ("search-widget", Page::Tool(Tool::Search)),
            ("glance", Page::Tool(Tool::Glance)),
            ("glance-today", Page::Tool(Tool::Glance)),
            ("glance-week", Page::Tool(Tool::Glance)),
            ("glance-month", Page::Tool(Tool::Glance)),
            ("glance-editorial", Page::Tool(Tool::Glance)),
            ("studio", Page::Tool(Tool::Studio)),
            ("studio-bin", Page::Tool(Tool::Studio)),
            ("studio-bin-light", Page::Tool(Tool::Studio)),
            ("studio-world", Page::Tool(Tool::Studio)),
            ("studio-system", Page::Tool(Tool::Studio)),
            ("studio-system-light", Page::Tool(Tool::Studio)),
            ("studio-agenda", Page::Tool(Tool::Studio)),
            ("studio-agenda-light", Page::Tool(Tool::Studio)),
            ("studio-feed", Page::Tool(Tool::Studio)),
            ("studio-feed-light", Page::Tool(Tool::Studio)),
            ("studio-forecast", Page::Tool(Tool::Studio)),
            ("studio-forecast-light", Page::Tool(Tool::Studio)),
            ("studio-focus", Page::Tool(Tool::Studio)),
            ("studio-countdown", Page::Tool(Tool::Studio)),
            ("studio-world-light", Page::Tool(Tool::Studio)),
            ("studio-focus-light", Page::Tool(Tool::Studio)),
            ("studio-countdown-light", Page::Tool(Tool::Studio)),
            ("rules", Page::Rules),
            ("clipboard", Page::Tool(Tool::Clipboard)),
            ("search", Page::Settings),
            ("keys", Page::Settings),
            ("reminder-settings", Page::Settings),
            ("capsules", Page::Settings),
            ("apps", Page::Settings),
            ("about", Page::Settings),
            ("copies", Page::Settings),
            ("webdav-history", Page::Settings),
            ("panels-review", Page::Settings),
            ("restore-review", Page::Settings),
            ("light", Page::Settings),
        ];
        let Some(&(name, page)) = pages.get(ix) else {
            // Exercise the real child viewports while retaining an inactive manager.
            let stage = ix - pages.len();
            if stage == 0 && self.pass.is_multiple_of(5) {
                d.layout.dark = true;
                crate::style::theme(ctx, true);
                d.visible = true;
                d.pins = vec![Pin::new(Tool::Glance, 0), Pin::new(Tool::Tasks, 1)];
                if let Some(panel) = d.layout.panels.first()
                    && panel.tabs.len() >= 2
                {
                    d.groups = crate::groups::Groups::read(&serde_json::json!([{
                        "host":Surface::Panel(panel.id),
                        "order":[Surface::Folder(panel.tabs[0].id),Surface::Tool(Tool::Tasks),Surface::Folder(panel.tabs[1].id)],
                        "current":null
                    }]));
                }
                let mut pin = Pin::new(Tool::Weather, 2);
                pin.w = 510.;
                pin.h = 421.;
                d.instances = crate::instances::Instance::read(
                    &serde_json::json!([{"id":1,"pin":pin,"shown":true,"data":d.layout.extras["weather"]}]),
                    &d.path,
                );
            }
            if stage == 2 {
                d.options.unified = true;
                d.options.vertical = true;
                for p in &mut d.layout.panels {
                    p.collapsed = true;
                }
                for p in &mut d.pins {
                    p.collapsed = true;
                }
            }
            if stage == 3 && self.pass.is_multiple_of(5) {
                let _ =
                    crate::maintenance::install_fixture(&self.out.with_file_name("installation"));
                let _ = d.diagnostic_fixture(
                    ctx.pixels_per_point(),
                    &self.out.with_file_name("diagnostics.zip"),
                );
            }
            if stage == 4 {
                d.quick = Some(false);
                d.quick_query = "=3×(8+2)".into();
            }
            if stage >= 6
                && (self.out.join("preferences-applied.png").exists()
                    || self
                        .awaiting_preferences
                        .get_or_insert_with(std::time::Instant::now)
                        .elapsed()
                        >= Duration::from_secs(35))
            {
                d.quick = None;
                d.visible = false;
                ctx.send_viewport_cmd(ViewportCommand::Close);
            }
            self.pass += 1;
            ctx.request_repaint_after(Duration::from_millis(65));
            return;
        };
        d.visible = false;
        if self.pass.is_multiple_of(5) {
            d.studio.fixture(name);
            if name.starts_with("studio-") || name == "rules" {
                d.layout.dark = !name.ends_with("-light");
                crate::style::theme(ctx, d.layout.dark);
            }
            d.glance.fixture(name);
            d.weather.fixture_view(name);
            d.backup.fixture_history(name == "webdav-history");
            d.go(page);
            if name == "settings" {
                d.open_preferences = true;
            }
            ctx.data_mut(|d| {
                d.insert_temp(Id::unique("check-dav-history"), name == "webdav-history");
                d.insert_temp(Id::unique("check-all-day"), name == "reminder-settings")
            });
            d.settings_page = match name {
                "keys" | "reminder-settings" => 2,
                "copies" | "webdav-history" | "restore-review" => 3,
                "panels-review" => 1,
                "capsules" => {
                    d.options.unified = true;
                    d.options.vertical = true;
                    1
                }
                "apps" => 4,
                "about" => 5,
                _ => 0,
            };
            self.review_started = name.ends_with("-review").then(std::time::Instant::now);
            d.dialog = match name {
                "panels-review" => {
                    let mut panel = crate::model::Panel::new(crate::model::Tab::new(
                        r"Q:\Проекты\Эскизы".into(),
                    ));
                    panel
                        .tabs
                        .push(crate::model::Tab::new(r"Q:\Проекты\Материалы".into()));
                    Some(crate::workspace::Dialog::Panels(vec![panel]))
                }
                "restore-review" => {
                    d.persist_extras();
                    let mut snapshot = d.layout.clone();
                    if let Some(tasks) = snapshot.extras["tasks"].as_array_mut() {
                        tasks.truncate(1);
                    }
                    Some(crate::workspace::Dialog::Restore(Box::new(
                        crate::backup::Restore::local(snapshot),
                    )))
                }
                _ => None,
            };
            if name == "light" {
                d.layout.dark = false;
                crate::style::theme(ctx, false);
            }
            if name == "search" {
                d.query = "проект".into();
            }
        }
        if self.pass % 5 == 2 {
            // The window can repaint several times before the modal fade has
            // finished. Wait for the dialog without blocking the UI thread.
            if let Some(started) = self.review_started {
                let remaining = Duration::from_millis(380).saturating_sub(started.elapsed());
                if !remaining.is_zero() {
                    ctx.request_repaint_after(remaining);
                    return;
                }
            }
            let path = self.out.join(format!("{name}.png"));
            capture(ctx, path);
        }
        self.pass += 1;
        ctx.request_repaint_after(Duration::from_millis(45));
    }

    pub fn path(&self, key: Surface) -> PathBuf {
        let name = match key {
            Surface::Instance(_) => "instance",
            Surface::Note(_) => "note",
            Surface::Panel(_) | Surface::Folder(_) => "panel",
            Surface::Tool(_) => "widget",
            Surface::Bar => "bar",
            Surface::Alert => "alert",
            Surface::Quick(_) => "quick",
        };
        self.out.join(format!("{name}.png"))
    }
}
pub fn capture(ctx: &Context, path: PathBuf) {
    if path.exists() {
        return;
    }
    ctx.request_repaint_after(Duration::from_millis(70));
    ctx.request_screenshot(move |im| {
        if let Ok(file) = std::fs::File::create_new(path) {
            let bytes: Vec<u8> = im.pixels().iter().flat_map(|p| p.to_array()).collect();
            use image::ImageEncoder;
            let _ = image::codecs::png::PngEncoder::new(file).write_image(
                &bytes,
                im.width() as u32,
                im.height() as u32,
                image::ExtendedColorType::Rgba8,
            );
        }
    });
}

pub fn isolated(path: &std::path::Path, l: &crate::model::Layout) -> bool {
    let Some(root) = path.parent() else {
        return false;
    };
    let Ok(real) = root.canonicalize() else {
        return false;
    };
    l.panels.iter().flat_map(|p| &p.tabs).all(|t| {
        t.folder.starts_with(root) && t.folder.canonicalize().is_ok_and(|p| p.starts_with(&real))
    })
}
#[cfg(test)]
mod tests {
    use super::*;
    use crate::model::{Layout, Panel, Tab};
    #[test]
    fn isolated_profile_has_no_ambient_fallback() {
        let p = tempfile::tempdir().unwrap();
        let data = p.path().join("profile");
        let path = data.join("layout.json");
        std::fs::create_dir_all(data.join("Desktop")).unwrap();
        let (l, _, _) = crate::initial(&path, true);
        assert!(isolated(&path, &l));
        let mut bad = Layout::default();
        bad.panels.push(Panel::new(Tab::new(data.join(".."))));
        assert!(!isolated(&path, &bad));
    }
}

#[test]
fn previous_layout_upgrade_roundtrip() {
    use crate::{
        model::{self, Layout, Panel, Tab},
        workspace::Desk,
    };
    let dir = tempfile::tempdir().unwrap();
    let storage = dir.path().join("layout.json");
    let mut old = Layout {
        panels: vec![Panel::new(Tab::new(dir.path().into()))],
        ..Default::default()
    };
    old.extras = serde_json::json!({"notes":["Оставить"],"tasks":[{"text":"Встреча","date":"2028-02-29"}],"options":{"keys":[9,10,11,6],"everything":true,"unified":true,"screen_memory":false},"visible":false,"pins":[]});
    model::save(&storage, &old).unwrap();
    let ctx = eframe::egui::Context::default();
    let mut desk = Desk::new(&ctx, model::load(&storage).unwrap(), storage.clone());
    assert!(desk.options.everything && desk.options.unified && !desk.options.screen_memory);
    assert!(!desk.options.desktop_click && !desk.options.double_ctrl);
    desk.persist_extras();
    model::save(&storage, &desk.layout).unwrap();
    let new = model::load(&storage).unwrap();
    assert_eq!(new.extras["notes"][0], "Оставить");
    assert_eq!(new.extras["tasks"][0]["text"], "Встреча");
    assert_eq!(
        old.extras,
        model::load(&storage.with_added_extension("bak"))
            .unwrap()
            .extras
    );
}
