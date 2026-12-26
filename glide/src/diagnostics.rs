//! A diagnostics export is an allowlist, never a scrubbed copy of the profile.
//! Only fixed codes and numeric observations are retained, not third-party log
//! text, paths, monitor IDs, search requests, prompts or administrative secrets.
use crate::{style, workspace::Desk};
use eframe::egui::{self, Ui};
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use std::{
    collections::VecDeque,
    io::{Cursor, Write},
    path::Path,
    time::Instant,
};
use windows_sys::Win32::{
    Foundation::FILETIME,
    System::{
        ProcessStatus::{K32GetProcessMemoryInfo, PROCESS_MEMORY_COUNTERS},
        Threading::*,
    },
};
const HISTORY: usize = 180;
#[derive(Serialize, Clone, Copy, Debug, PartialEq, Eq)]
#[serde(rename_all = "snake_case")]
pub enum Code {
    Started,
    HotkeysReady,
    HotkeyConflict,
    SettingsOpened,
    SettingsClosed,
    StorageError,
    StorageRecovered,
    ReadOnly,
    Restored,
    LayoutChanged,
}
#[derive(Clone, Serialize, Default)]
struct Sample {
    seconds: u64,
    windows: usize,
    update_ms: u32,
    frames: u32,
    cpu_percent: Option<f32>,
    working_set_kib: Option<usize>,
    peak_set_kib: Option<usize>,
    handles: Option<u32>,
    gdi: u32,
    user: u32,
}
impl Sample {
    fn collect() -> (Self, Option<u64>) {
        let mut s = Self::default();
        let mut memory = PROCESS_MEMORY_COUNTERS::default();
        let len = size_of::<PROCESS_MEMORY_COUNTERS>() as u32;
        memory.cb = len;
        let mut count = 0;
        let mut files = [FILETIME::default(); 4];
        let ticks = |f: &FILETIME| ((f.dwHighDateTime as u64) << 32) + f.dwLowDateTime as u64;
        // SAFETY: querying only the current process. All Win32 output pointers
        // refer to distinct, correctly sized buffers and no handle is retained.
        let cpu = unsafe {
            let h = GetCurrentProcess();
            if K32GetProcessMemoryInfo(h, &mut memory, len) != 0 {
                s.working_set_kib = Some(memory.WorkingSetSize / 1024);
                s.peak_set_kib = Some(memory.PeakWorkingSetSize / 1024);
            }
            if GetProcessHandleCount(h, &mut count) != 0 {
                s.handles = Some(count);
            }
            s.gdi = GetGuiResources(h, GR_GDIOBJECTS);
            s.user = GetGuiResources(h, GR_USEROBJECTS);
            (GetProcessTimes(
                h,
                &mut files[0],
                &mut files[1],
                &mut files[2],
                &mut files[3],
            ) != 0)
                .then(|| ticks(&files[2]).saturating_add(ticks(&files[3])))
        };
        (s, cpu)
    }
}
pub struct Diagnostics {
    start: Instant,
    last_cpu: Option<(Instant, u64)>,
    peak_ms: u32,
    frames: u32,
    events: VecDeque<(u64, Code)>,
    samples: VecDeque<Sample>,
    previous: Option<(usize, usize, usize)>,
    storage_failed: bool,
    cores: usize,
}
impl Default for Diagnostics {
    fn default() -> Self {
        Self {
            start: Instant::now(),
            peak_ms: 0,
            frames: 0,
            last_cpu: None,
            events: VecDeque::from([(0, Code::Started)]),
            samples: VecDeque::new(),
            previous: None,
            storage_failed: false,
            cores: std::thread::available_parallelism().map_or(1, |c| c.get()),
        }
    }
}
impl Diagnostics {
    pub fn event(&mut self, code: Code) {
        if self.events.back().map(|v| v.1) == Some(code) {
            return;
        }
        if self.events.len() >= 256 {
            self.events.pop_front();
        }
        self.events
            .push_back((self.start.elapsed().as_secs(), code));
    }
    pub fn save(&mut self, ok: bool) {
        if self.storage_failed == ok {
            self.event(if ok {
                Code::StorageRecovered
            } else {
                Code::StorageError
            });
            self.storage_failed = !ok;
        }
    }
    pub fn frame(&mut self, begin: Instant) {
        self.peak_ms = self
            .peak_ms
            .max(begin.elapsed().as_millis().min(600_000) as u32);
        self.frames = self.frames.saturating_add(1);
    }
    pub fn tick(&mut self, panels: usize, widgets: usize, windows: usize) {
        let layout = (panels, widgets, windows);
        if self.previous.replace(layout).is_some_and(|l| l != layout) {
            self.event(Code::LayoutChanged);
        }
        let now = Instant::now();
        let (mut sample, cpu) = Sample::collect();
        if let Some(cpu) = cpu
            && let Some((t, last)) = self.last_cpu.replace((now, cpu))
        {
            let elapsed = now.duration_since(t).as_secs_f64();
            if elapsed >= 0.01 {
                let pct =
                    cpu.saturating_sub(last) as f64 / (elapsed * 100_000. * self.cores as f64);
                sample.cpu_percent = Some(((pct.clamp(0., 100.) * 100.).round() / 100.) as f32);
            }
        }
        sample.seconds = self.start.elapsed().as_secs();
        sample.windows = windows;
        sample.update_ms = std::mem::take(&mut self.peak_ms);
        sample.frames = std::mem::take(&mut self.frames);
        if self.samples.len() >= HISTORY {
            self.samples.pop_front();
        }
        self.samples.push_back(sample);
    }
    fn packed(
        &self,
        report: &Value,
        monitors: &[[f32; 4]],
        crashes: &[Crash],
    ) -> Result<Vec<u8>, String> {
        let mut zip = zip::ZipWriter::new(Cursor::new(Vec::new()));
        let options = zip::write::SimpleFileOptions::default()
            .compression_method(zip::CompressionMethod::Deflated);
        let mut add = |name: &str, bytes: &[u8]| -> Result<(), String> {
            zip.start_file(name, options)
                .map_err(|_| "Не удалось подготовить отчёт")?;
            zip.write_all(bytes)
                .map_err(|_| "Не удалось записать отчёт".to_owned())
        };
        add("README.txt",concat!("Glide Rust ",env!("CARGO_PKG_VERSION"),"\r\n",
            "Выгрузка создана локально. Автоматическая отправка отключена.\r\n",
            "Содержит типы событий текущего сеанса, размеры экранов, время работы, счётчики процесса и метаданные сбоев.\r\n",
            "Память дана в КиБ. CPU указан в процентах от доступных логических процессоров. Время событий — секунды от запуска.\r\n",
            "Тексты, снимки экрана, адреса, пути, содержимое виджетов и идентификаторы устройств не собираются.\r\n").as_bytes())?;
        for (name, data) in [
            ("diagnostics.json", report.clone()),
            ("events.json", json!(self.events)),
            ("performance.json", json!(self.samples)),
            ("screens.json", json!(monitors)),
            ("crash-metadata.json", json!(crashes)),
        ] {
            add(
                name,
                &serde_json::to_vec_pretty(&data).map_err(|_| "Некорректные показатели")?,
            )?;
        }
        zip.finish()
            .map(|c| c.into_inner())
            .map_err(|_| "Не удалось завершить архив".into())
    }
}

#[derive(Debug, Clone, Serialize, Deserialize, Eq, PartialEq)]
#[serde(deny_unknown_fields)]
struct Crash {
    utc_hour: i64,
    build: [u16; 3],
}
fn crash_folder(path: &Path) -> Option<std::path::PathBuf> {
    let root = path.parent()?;
    crate::files::operations::local_meta(root)
        .ok()?
        .is_dir()
        .then(|| root.join("crash-markers"))
}
pub fn install(path: &Path) {
    if crate::testing() {
        return;
    }
    let root = path.to_owned();
    let prior = std::panic::take_hook();
    std::panic::set_hook(Box::new(move |payload| {
        let marker = Crash {
            utc_hour: chrono::Utc::now().timestamp().div_euclid(3600),
            build: [
                env!("CARGO_PKG_VERSION_MAJOR").parse().unwrap_or_default(),
                env!("CARGO_PKG_VERSION_MINOR").parse().unwrap_or_default(),
                env!("CARGO_PKG_VERSION_PATCH").parse().unwrap_or_default(),
            ],
        };
        if let Some(dir) = crash_folder(&root) {
            let _ = std::fs::create_dir(&dir);
            if crate::files::operations::local_meta(&dir).is_ok_and(|m| m.is_dir())
                && let Ok(mut f) =
                    std::fs::File::create_new(dir.join(format!("panic-{}.json", marker.utc_hour)))
            {
                let _ = serde_json::to_writer(&mut f, &marker);
            }
        }
        prior(payload)
    }));
}
fn crashes(path: &Path) -> Vec<Crash> {
    let Some(dir) = crash_folder(path) else {
        return vec![];
    };
    if !crate::files::operations::local_meta(&dir).is_ok_and(|m| m.is_dir()) {
        return vec![];
    }
    let Ok(files) = dir.read_dir() else {
        return vec![];
    };
    let mut events = files
        .take(4096)
        .flatten()
        .filter_map(|f| {
            let p = f.path();
            if !crate::files::operations::local_meta(&p).is_ok_and(|m| m.is_file() && m.len() < 256)
            {
                return None;
            }
            let c: Crash = serde_json::from_slice(&std::fs::read(&p).ok()?).ok()?;
            (p.file_name()?.to_str()? == format!("panic-{}.json", c.utc_hour)).then_some(c)
        })
        .collect::<Vec<_>>();
    events.sort_by_key(|e| std::cmp::Reverse(e.utc_hour));
    events.truncate(32);
    events
}
impl Desk {
    fn diagnostic_summary(&self, scale: f32) -> Value {
        json!({
            "app":"Glide Rust","version":env!("CARGO_PKG_VERSION"),"arch":std::env::consts::ARCH,
            "panels":self.layout.panels.len(),"widgets":self.pins.len(),"copies":self.instances.len(),
            "windows":self.windows().len(),"tabs":self.layout.panels.iter().map(|p|p.tabs.len()).sum::<usize>(),
            "scale":scale,
            "recoverable":self.path.with_added_extension("bak").is_file(),
            "snapshots":self.path.with_file_name("snapshots").read_dir().map_or(0,|it|it.take(10000).count()),
            "graphics":self.options.surface,"hotkey_error":self.key_editor.errors!=0,
            "conflicting_bindings":self.key_editor.errors.count_ones(),"tray":self.has_tray,
            "memory_enabled":self.options.screen_memory,"preview_enabled":self.options.previews,
            "logical_cpus":self.health.cores,
        })
    }
    fn diagnostic_bundle(&self, scale: f32) -> Result<Vec<u8>, String> {
        let screens = crate::displays::bounds();
        self.health.packed(
            &self.diagnostic_summary(scale),
            &screens,
            &crashes(&self.path),
        )
    }
    pub fn diagnostic_fixture(&self, scale: f32, dest: &Path) -> Result<(), String> {
        if !crate::testing() {
            return Err("Только тестовый профиль".into());
        }
        crate::backup::write_new(dest, &self.diagnostic_bundle(scale)?)
    }
    pub fn diagnostics(&self, ui: &mut Ui) -> Option<String> {
        let mut status = None;
        ui.group(|ui|{
            ui.set_width(ui.available_width());
            ui.label(egui::RichText::new("Диагностика").font(style::bold(16.)));
            if let Some(point)=self.health.samples.back(){
                let field=|v:Option<String>|v.unwrap_or_else(||"—".into());
                ui.horizontal_wrapped(|ui|{
                    ui.label(format!("Память {}",field(point.working_set_kib.map(|v|format!("{:.1} МБ",v as f64/1024.)))));
                    ui.separator();
                    ui.label(format!("Процессор {}",field(point.cpu_percent.map(|v|format!("{v:.1}%")))));
                    ui.separator();
                    ui.label(format!("Окон {}",point.windows));
                    ui.separator();
                    ui.label(format!("Обработка до {} мс",point.update_ms)).on_hover_text("Наибольшее время шага логики за последний интервал, без времени вывода кадра.");
                });
                if self.health.samples.len()>2{
                    let (r,response)=ui.allocate_exact_size(egui::vec2(ui.available_width(),48.),egui::Sense::hover());
                    let count=self.health.samples.len();
                    ui.painter().rect_filled(r,7,style::well(ui));
                    let pts=self.health.samples.iter().enumerate().filter_map(|(i,v)|Some(egui::pos2(
                        r.left()+4.+(r.width()-8.)*i as f32/(count-1)as f32,r.bottom()-5.-(r.height()-10.)*v.cpu_percent?/100.))).collect::<Vec<_>>();
                    if pts.len()>=2{ui.painter().add(egui::Shape::line(pts,egui::Stroke::new(1.7,style::accent(ui))));}
                    response.on_hover_text("Загрузка процессора приложением, от 0 до 100%. До 180 последних наблюдений.");
                }
            }
            ui.weak("Отчёт без имён и путей. В архив также входят параметры экранов, счётчики нагрузки и события Glide Rust. Передача по сети отключена.");
            ui.horizontal_wrapped(|ui|{
                for (bundle,label,ext) in [(false,"Сводка JSON…","json"),(true,"Архив диагностики…","zip")]{
                    if ui.button(label).clicked()
                    && let Some(path)=rfd::FileDialog::new().set_file_name(format!("GlideRust-diagnostics.{ext}")).add_filter("Отчёт",&[ext]).save_file(){
                        let payload=if bundle{self.diagnostic_bundle(ui.ctx().pixels_per_point())}
                            else{serde_json::to_vec_pretty(&self.diagnostic_summary(ui.ctx().pixels_per_point())).map_err(|e|e.to_string())};
                        status=Some(match payload.and_then(|b|crate::backup::write_new(&path,&b)){
                            Ok(())=>"Отчёт сохранён".into(),Err(e)=>e
                        });
                    }
                }
            });
        });
        status
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    use crate::model::{Layout, Panel, Tab};
    use std::io::Read;
    #[test]
    fn no_paths_or_profile_content_in_any_archive_entry() {
        let temp = tempfile::tempdir().unwrap();
        let path = temp.path().join("layout.json");
        let mut layout = Layout::default();
        layout.panels.push(Panel::new(Tab::new(
            temp.path().join("CONFIDENTIAL_FOLDER"),
        )));
        layout.extras = json!({"tasks":[{"text":"PERSONAL_BODY"}],"notes":["PERSONAL_BODY"],"private":"UNRELATED"});
        let mut d = Desk::new(&egui::Context::default(), layout, path.clone());
        d.options.discover.history.push("PRIVATE_SEARCH".into());
        d.error = "PRIVATE_ERROR".into();
        d.health.save(false);
        d.health.save(true);
        d.health.tick(1, 0, 1);
        let dir = crash_folder(&path).unwrap();
        std::fs::create_dir(&dir).unwrap();
        std::fs::write(
            dir.join("panic-9.json"),
            br#"{"utc_hour":9,"build":[0,4,0],"path":"PRIVATE_ERROR"}"#,
        )
        .unwrap();
        std::fs::write(
            dir.join("panic-10.json"),
            br#"{"utc_hour":10,"build":[0,4,0]}"#,
        )
        .unwrap();
        assert_eq!(crashes(&path).len(), 1);
        let buf = d.diagnostic_bundle(1.).unwrap();
        let mut archive = zip::ZipArchive::new(Cursor::new(buf)).unwrap();
        assert_eq!(archive.len(), 6);
        for i in 0..archive.len() {
            let mut f = archive.by_index(i).unwrap();
            let mut value = String::new();
            f.read_to_string(&mut value).unwrap();
            for key in [
                "PRIVATE_",
                "PERSONAL_",
                "UNRELATED",
                "CONFIDENTIAL_",
                temp.path().file_name().unwrap().to_str().unwrap(),
            ] {
                assert!(!value.contains(key));
            }
            if f.name().unwrap().ends_with(".json") {
                serde_json::from_str::<Value>(&value).unwrap();
            }
        }
    }
    #[test]
    fn bounded_events_and_process_counters() {
        let mut monitor = Diagnostics::default();
        for n in 0..520 {
            monitor.save(n % 2 == 1);
        }
        assert_eq!(monitor.events.len(), 256);
        monitor.tick(1, 2, 3);
        monitor.tick(2, 2, 4);
        let point = monitor.samples.back().unwrap();
        assert!(point.handles.is_some_and(|n| n > 0));
        assert!(point.working_set_kib.is_some_and(|n| n > 0));
        assert_eq!(point.windows, 4);
        assert_eq!(monitor.events.back().unwrap().1, Code::LayoutChanged);
    }
}
