#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]
// Glide — independent Rust port of DeskBox 1.6.5, GPL-3.0-only.
mod activation;
mod archive;
mod backup;
mod bridge;
mod calculator;
mod checks;
mod desktop;
mod diagnostics;
mod displays;
mod everything;
mod extras;
mod files;
mod find;
mod gestures;
mod glance;
mod groups;
mod hotkeys;
mod http;
mod import_job;
mod instances;
mod library;
mod links;
mod local_pipe;
mod maintenance;
mod migration;
mod model;
mod organize;
mod platform;
mod search;
mod settings;
mod shell;
mod studio;
mod style;
mod thumbnails;
mod transfer;
mod weather;
mod widgets;
mod workspace;

use eframe::egui::{self, Context, ViewportCommand as V, ViewportId};
use model::{Layout, Panel, Tab};
use platform::{Command, Controls};
use std::{
    env,
    path::PathBuf,
    sync::{Arc, Mutex},
    time::{Duration, Instant},
};
use workspace::Desk;

struct Glide {
    desk: Arc<Mutex<Desk>>,
    controls: Controls,
    reminders: Option<links::Inbox>,
    last: Instant,
    storage: PathBuf,
    last_saved: Vec<u8>,
    writable: bool,
    checks: Option<checks::Checks>,
    preferences: settings::remote::Host,
}

fn initial(path: &std::path::Path, testing: bool) -> (Layout, String, bool) {
    let desktop = || {
        let mut tab = Tab::new(if testing {
            path.with_file_name("Desktop")
        } else {
            shell::desktop()
        });
        tab.name = if testing {
            "Тестовая папка"
        } else {
            "Рабочий стол"
        }
        .into();
        Layout {
            panels: vec![Panel::new(tab)],
            ..Default::default()
        }
    };
    if path.exists() || path.with_added_extension("bak").exists() {
        return match model::load(path) {
            Ok(l) => (l, String::new(), true),
            Err(e) => (
                desktop(),
                format!("{e}. Сохранение отключено, исходный файл в безопасности."),
                false,
            ),
        };
    }
    (desktop(), String::new(), true)
}

impl Glide {
    fn new(ctx: &Context, profile: Option<PathBuf>) -> Self {
        let testing = profile.is_some();
        let checks = checks::Checks::new(profile.as_ref());
        if env::args_os().any(|a| a == "--check-ui") && checks.is_none() {
            std::process::exit(2);
        }
        let storage = profile
            .unwrap_or_else(|| {
                PathBuf::from(env::var_os("LOCALAPPDATA").expect("LOCALAPPDATA")).join("GlideRust")
            })
            .join("layout.json");
        let (layout, msg, writable) = initial(&storage, testing);
        if testing
            && (storage.exists() || storage.with_added_extension("bak").exists())
            && !checks::isolated(&storage, &layout)
        {
            std::process::exit(3);
        }
        diagnostics::install(&storage);
        style::fonts(ctx);
        style::theme(ctx, layout.dark);
        let mut desk = Desk::new(ctx, layout, storage.clone());
        let controls = Controls::new(ctx, testing, hotkeys::selected(&desk.options));
        desk.has_tray = controls.tray.is_some();
        if writable {
            if !msg.is_empty() {
                desk.files.notice.set(msg);
            }
        } else {
            desk.health.event(diagnostics::Code::ReadOnly);
            desk.error = msg;
        }
        Self {
            desk: Arc::new(Mutex::new(desk)),
            controls,
            reminders: links::Inbox::start(),
            last: Instant::now(),
            storage,
            last_saved: Vec::new(),
            writable: writable && checks.is_none(),
            checks,
            preferences: Default::default(),
        }
    }
    fn save_changes(&mut self) {
        if self.checks.is_some() {
            return;
        }
        let mut d = self.desk.lock().unwrap();
        if std::mem::take(&mut d.restored) {
            d.health.event(diagnostics::Code::Restored);
            self.writable = true;
            self.last_saved.clear();
        }
        if !self.writable {
            return;
        }
        d.persist_extras();
        let Ok(snapshot) = serde_json::to_vec(&d.layout) else {
            return;
        };
        if snapshot != self.last_saved {
            match model::save(&self.storage, &d.layout) {
                Ok(()) => {
                    d.health.save(true);
                    self.last_saved = snapshot;
                    d.error.clear();
                }
                Err(e) => {
                    d.health.save(false);
                    d.error = e;
                }
            }
        }
    }
}
impl eframe::App for Glide {
    fn clear_color(&self, _: &egui::Visuals) -> [f32; 4] {
        [0.; 4]
    }
    fn logic(&mut self, ctx: &Context, _: &mut eframe::Frame) {
        let begin = Instant::now();
        let tick = self.last.elapsed() >= Duration::from_millis(950);
        let mut activated = false;
        let token = self.reminders.as_mut().and_then(|inbox| inbox.poll(begin));
        {
            let mut d = self.desk.lock().unwrap();
            while let Ok(cmd) = self.controls.rx.try_recv() {
                match cmd {
                    Command::Quit => ctx.send_viewport_cmd(V::Close),
                    Command::Home => d.show_manager(ctx),
                    Command::Preferences => d.open_preferences = true,
                    Command::Studio | Command::Notes | Command::Tasks => {
                        d.show_manager(ctx);
                        d.go(workspace::Page::Tool(match cmd {
                            Command::Studio => widgets::Tool::Studio,
                            Command::Tasks => widgets::Tool::Tasks,
                            _ => widgets::Tool::Notes,
                        }));
                    }
                    Command::Search | Command::Clipboard => {
                        let clips = matches!(cmd, Command::Clipboard);
                        d.quick = if d.quick == Some(clips) {
                            None
                        } else {
                            Some(clips)
                        };
                        d.quick_query.clear();
                        d.quick_focus = true;
                        ctx.send_viewport_cmd_to(ViewportId::ROOT, V::RequestPaintWhileHidden);
                        if clips {
                            d.paste_to = platform::PasteTarget::current();
                            d.tools.focus_clipboard();
                        }
                        if d.quick.is_some() {
                            ctx.send_viewport_cmd_to(widgets::Key::Quick(clips).id(), V::Focus);
                        }
                    }
                    Command::Capture => {
                        d.tools.capture();
                        d.show_manager(ctx);
                        d.go(workspace::Page::Tool(widgets::Tool::Notes));
                    }
                    Command::Toggle => {
                        d.toggle(ctx);
                    }
                    Command::Reveal => d.reveal(ctx),
                    Command::Registered(result) => {
                        d.health.event(if result.conflict == 0 {
                            diagnostics::Code::HotkeysReady
                        } else {
                            diagnostics::Code::HotkeyConflict
                        });
                        self.controls.registered(&mut d, result)
                    }
                }
            }
            self.controls
                .gestures(d.options.double_ctrl, d.options.desktop_click);
            self.preferences
                .tick(ctx, &mut d, self.writable || self.checks.is_some());
            if let Some(keyboard) = &mut self.controls.keyboard {
                let workspace::Desk {
                    options,
                    key_editor,
                    ..
                } = &mut *d;
                keyboard.update(options, key_editor);
            }
            // Consume a restart before scanning for the next due reminder.
            if let Some(token) = token
                && self.writable
                && !testing()
                && links::registered()
            {
                let mut notifications = std::mem::take(&mut d.notifications);
                activated = notifications.activate(&mut d, ctx, token);
                d.notifications = notifications;
                if !activated {
                    d.files
                        .notice
                        .set("Напоминание устарело или уже обработано. Действие отменено.");
                }
            }
            d.tick(ctx, tick);
            if self.writable {
                let mut notifications = std::mem::take(&mut d.notifications);
                notifications.update(&mut d, ctx);
                d.notifications = notifications;
            } else {
                d.notifications = Default::default();
            }
            d.health.frame(begin);
            if tick {
                let (panels, widgets, count) = (
                    d.layout.panels.len(),
                    d.pins.len() + d.instances.len(),
                    d.windows().len(),
                );
                d.health.tick(panels, widgets, count);
            }
        }
        if tick || activated {
            self.save_changes();
        }
        if tick {
            self.last = Instant::now();
        }
        ctx.request_repaint_after_for(
            Duration::from_secs(1).saturating_sub(self.last.elapsed()),
            ViewportId::ROOT,
        );
    }
    fn ui(&mut self, ui: &mut egui::Ui, _: &mut eframe::Frame) {
        let ctx = ui.ctx().clone();
        let windows = {
            let mut d = self.desk.lock().unwrap();
            if let Some(checks) = &mut self.checks {
                checks.run(&ctx, &mut d);
            }
            crate::files::reset_drop(&ctx);
            d.manager(ui);
            d.windows()
        };
        for (id, builder, key) in windows {
            let desk = self.desk.clone();
            let capture = self.checks.as_ref().map(|checks| checks.path(key));
            ctx.show_viewport_deferred(id, builder, move |ui, _| {
                desk.lock().unwrap().widget(ui, key);
                if let Some(path) = &capture {
                    checks::capture(ui.ctx(), path.clone());
                }
            });
        }
        crate::files::show_popovers(&ctx, self.desk.clone());
    }
    fn on_exit(&mut self, _: Option<&eframe::glow::Context>) {
        self.save_changes();
    }
}
fn testing() -> bool {
    cfg!(test) || env::var_os("GLIDE_RUST_TEST_PROFILE").is_some()
}
fn main() {
    if let Some(code) = maintenance::forward() {
        std::process::exit(code);
    }
    if env::args_os()
        .nth(1)
        .is_some_and(|a| a == "--thumbnail-worker")
    {
        if thumbnails::serve().is_err() {
            std::process::exit(1);
        }
        return;
    }
    if env::args_os()
        .nth(1)
        .is_some_and(|arg| arg == "--studio-js-worker")
    {
        bridge::js_worker();
        return;
    }
    let test = env::var_os("GLIDE_RUST_TEST_PROFILE").map(PathBuf::from);
    if test.as_ref().is_some_and(|p| !p.is_absolute())
        || (test.is_none() && env::args_os().any(|a| a == "--check-ui"))
    {
        std::process::exit(2);
    }
    if env::args_os()
        .nth(1)
        .is_some_and(|arg| arg == "--preferences-worker")
    {
        if settings::remote::run(test).is_err() {
            std::process::exit(2);
        }
        return;
    }
    if env::args_os()
        .nth(1)
        .is_some_and(|arg| arg == "--studio" || arg == "widget" || arg == "--widget-cli")
    {
        let profile = test.clone().unwrap_or_else(|| {
            PathBuf::from(env::var_os("LOCALAPPDATA").expect("LOCALAPPDATA")).join("GlideRust")
        });
        bridge::cli(&profile);
        return;
    }
    if env::args_os().nth(1).is_some_and(|a| a == "--mcp") {
        let profile = test.unwrap_or_else(|| {
            PathBuf::from(env::var_os("LOCALAPPDATA").expect("LOCALAPPDATA")).join("GlideRust")
        });
        bridge::serve(&profile);
        return;
    }
    let _guard = if test.is_none() {
        let Some(instance) = platform::Instance::acquire() else {
            links::signal();
            return;
        };
        Some(instance)
    } else {
        None
    };
    let options = eframe::NativeOptions {
        viewport: egui::ViewportBuilder::default()
            .with_transparent(true)
            .with_title(platform::TITLE)
            .with_inner_size([985., 682.])
            .with_min_inner_size([810., 546.])
            .with_icon(platform::logo())
            .with_drag_and_drop(crate::testing())
            .with_active(test.is_none()),
        centered: true,
        persist_window: false,
        ..Default::default()
    };
    if let Err(e) = eframe::run_native(
        platform::TITLE,
        options,
        Box::new(move |cc| Ok(Box::new(Glide::new(&cc.egui_ctx, test)))),
    ) {
        let _ = rfd::MessageDialog::new()
            .set_title("Glide Rust")
            .set_description(format!("Не удалось открыть окно. {e}"))
            .set_level(rfd::MessageLevel::Error)
            .show();
    }
}
