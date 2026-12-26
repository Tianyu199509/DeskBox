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
}
impl Checks {
    pub fn new(profile: Option<&PathBuf>) -> Option<Self> {
        let out = profile?.join("frames");
        if !std::env::args_os().any(|s| s == "--check-ui") || std::fs::create_dir_all(&out).is_err()
        {
            return None;
        }
        Some(Self { out, pass: 0 })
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
            ("glance", Page::Tool(Tool::Glance)),
            ("studio", Page::Tool(Tool::Studio)),
            ("rules", Page::Rules),
            ("clipboard", Page::Tool(Tool::Clipboard)),
            ("search", Page::Settings),
            ("keys", Page::Settings),
            ("capsules", Page::Settings),
            ("apps", Page::Settings),
            ("about", Page::Settings),
            ("copies", Page::Settings),
            ("light", Page::Settings),
        ];
        let Some(&(name, page)) = pages.get(ix) else {
            // Exercise the real child viewports while retaining an inactive manager.
            let stage = ix - pages.len();
            if stage == 0 && self.pass.is_multiple_of(5) {
                d.layout.dark = true;
                crate::style::theme(ctx, true);
                d.visible = true;
                d.pins = vec![Pin::new(Tool::Glance, 0)];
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
            if stage == 4 {
                d.quick = Some(false);
                d.quick_query = "=3×(8+2)".into();
            }
            if stage >= 6 {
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
            d.go(page);
            d.settings_page = match name {
                "keys" => 2,
                "copies" => 3,
                "capsules" => {
                    d.options.unified = true;
                    d.options.vertical = true;
                    1
                }
                "apps" => 4,
                "about" => 5,
                _ => 0,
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
            Surface::Panel(_) => "panel",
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
