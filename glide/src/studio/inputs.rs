//! Opt-in per-widget source bindings. Data lives only for the current session.
//! The recipe never grants access and is never used as a local path.
mod feed;
mod local;
pub(super) use local::chosen_text;
mod mapping;
mod network;
mod usage;
use super::{
    Result,
    graph::{field, key, list},
};
use eframe::egui::{self, Ui};
use mapping::Data;
use serde_json::{Map, Value, json};
use std::{
    collections::{HashSet, VecDeque},
    path::PathBuf,
    sync::{
        Arc, Mutex,
        mpsc::{self, Receiver, TryRecvError},
    },
    time::{Duration, Instant},
};

pub(super) const KNOWN: &[&str] = &[
    "aiMonitor",
    "clock",
    "calendar",
    "deviceState",
    "systemMetrics",
    "countdown",
    "pomodoro",
    "todo",
    "music",
    "storageDrives",
    "clipboard",
    "weather",
    "fileText",
    "localFolder",
    "httpJson",
    "rss",
];
fn kind(spec: &Value) -> &str {
    field(spec, "type")
}
pub(super) fn id(spec: &Value) -> &str {
    let s = field(spec, "id");
    if s.is_empty() { kind(spec) } else { s }
}
fn target(spec: &Value) -> Option<&str> {
    let s = field(spec, "targetCollection");
    (!s.is_empty()).then_some(s)
}
fn online(spec: &Value) -> bool {
    matches!(kind(spec), "httpJson" | "rss")
}
fn period(spec: &Value) -> u64 {
    if online(spec) {
        spec["intervalMs"]
            .as_u64()
            .unwrap_or(300000)
            .clamp(15_000, 86_400_000)
    } else {
        spec["intervalMs"]
            .as_u64()
            .unwrap_or(5000)
            .clamp(1000, 3_600_000)
    }
}
fn managed(spec: &Value) -> bool {
    if online(spec) {
        return true;
    }
    matches!(kind(spec), "fileText" | "localFolder" | "aiMonitor")
}
pub(super) fn local_answer(stream: std::net::TcpStream) -> Result<String> {
    network::read_response(stream)
}
fn dynamic_url(s: &Value) -> bool {
    let url = field(s, "url");
    ["${$computed.", "${$settings."].iter().any(|prefix| {
        url.strip_prefix(prefix)
            .and_then(|s| s.strip_suffix('}'))
            .is_some_and(key)
    })
}
impl super::runtime::Runtime {
    /// The permission is tied to the entire resolved descriptor. Even an edit to
    /// the path or query invalidates the old grant before polling queued I/O.
    pub(super) fn bind_addresses(&self, doc: &Value) -> Option<Value> {
        let specs = list(doc, "sources");
        if !specs.iter().any(dynamic_url) {
            return None;
        }
        let env = super::runtime::Env {
            doc,
            item: &Value::Null,
            value: &Value::Null,
        };
        let mut out = specs.to_vec();
        for s in &mut out {
            if online(s) && dynamic_url(s) {
                s["url"] = self.resolve(&env, &s["url"]);
            }
        }
        Some(json!({"sources":out,"name":doc["name"]}))
    }
}
pub(super) fn checked_url(raw: &str) -> Result<String> {
    network::Address::parse(&json!({"url":raw})).map(|a| a.display().to_owned())
}
pub(super) fn validate(doc: &Value) -> Result<()> {
    if doc.get("sources").is_some_and(|v| !v.is_array()) || list(doc, "sources").len() > 16 {
        return Err("Источники задаются списком до 16 записей".into());
    }
    let mut used = HashSet::new();
    for s in list(doc, "sources") {
        if !KNOWN.contains(&kind(s)) {
            return Err(format!("Неизвестный тип источника «{}»", kind(s)));
        }
        if !managed(s) {
            continue;
        }
        if online(s) {
            if dynamic_url(s) {
                if s.get("headers")
                    .is_some_and(|h| !h.is_null() && !h.as_object().is_some_and(|o| o.is_empty()))
                {
                    return Err("Заголовки для адреса из параметров запрещены.".into());
                }
            } else {
                network::Address::parse(s)?;
            }
        }
        if !key(id(s)) || !used.insert(id(s)) || used.len() > 8 {
            return Err("Укажите уникальные id для источников данных (до 8)".into());
        }
        if target(s).is_some_and(|k| !key(k))
            || (!field(s, "stateKey").is_empty() && !key(field(s, "stateKey")))
        {
            return Err("Проверьте ключи привязки источника".into());
        }
        if target(s).is_none() && (!field(s, "itemsPath").is_empty() || s["fieldMap"].is_object()) {
            return Err("Полям itemsPath и fieldMap нужен targetCollection".into());
        }
        for name in ["stateMap", "fieldMap"] {
            if s[name].is_null() {
                continue;
            }
            let m = s[name].as_object().ok_or("Ожидается карта полей JSON")?;
            if m.len() > 64
                || m.iter().any(|(k, v)| {
                    !key(k) || v.as_str().is_none_or(|p| p.is_empty() || p.len() > 512)
                })
            {
                return Err("Проверьте карту полей JSON (до 64 полей)".into());
            }
        }
        if s.get("extensions").is_some_and(|v| {
            !v.is_null()
                && v.as_array().is_none_or(|l| {
                    l.len() > 100
                        || l.iter()
                            .any(|e| e.as_str().is_none_or(|v| v.is_empty() || v.len() > 32))
                })
        }) {
            return Err("Проверьте список расширений".into());
        }
    }
    Ok(())
}

#[derive(Clone)]
enum Grant {
    File(PathBuf),
    Network(network::Address),
}
impl Grant {
    fn read(&self, spec: &Value) -> Result<Data> {
        match self {
            Self::File(path) => local::load(spec, path),
            Self::Network(url) => url.read(spec),
        }
    }
}
#[derive(Clone)]
struct Slot {
    spec: Value,
    grant: Grant,
    due: Instant,
    success: Option<(u64, Arc<Data>)>,
    attempt: u64,
    status: Map<String, Value>,
    failure: Option<String>,
}
impl Slot {
    fn new(spec: &Value, grant: Grant) -> Self {
        Self {
            spec: spec.clone(),
            grant,
            due: Instant::now(),
            success: None,
            attempt: 0,
            status: Map::new(),
            failure: None,
        }
    }
    fn update(&mut self, sequence: u64, result: Result<Data>) -> bool {
        self.attempt = sequence;
        let name = id(&self.spec);
        let now = chrono::Local::now().to_rfc3339();
        let interval = period(&self.spec);
        self.due = Instant::now() + Duration::from_millis(interval);
        let mut status = |key: &str, value: &str| {
            self.status.insert(format!("{key}.{name}"), value.into());
            self.status.insert(key.into(), value.into());
        };
        let state = match result {
            Ok(data) => {
                let changed = self
                    .success
                    .as_ref()
                    .is_none_or(|(_, old)| old.as_ref() != &data);
                self.success = Some((sequence, Arc::new(data)));
                self.failure = None;
                status("sourceStatus", "ok");
                status("sourceError", "");
                status("sourceLastSuccessAt", &now);
                status("sourceUpdatedAt", &now);
                ("ok", changed)
            }
            Err(e) => {
                let message = if self.success.is_some() {
                    "stale"
                } else {
                    "error"
                };
                status("sourceStatus", message);
                status("sourceError", &e);
                self.failure = Some(e);
                (message, false)
            }
        };
        if kind(&self.spec) == "fileText" {
            status("fileStatus", state.0);
            status("fileError", self.failure.as_deref().unwrap_or(""));
        }
        state.1
    }
}
#[derive(Clone)]
struct Job {
    key: String,
    rx: Arc<Mutex<Receiver<Result<Data>>>>,
}
#[derive(Default, Clone)]
pub(crate) struct Inputs {
    grants: Vec<Slot>,
    job: Option<Job>,
    sequence: u64,
    changed: VecDeque<String>,
}
impl Inputs {
    pub fn state(&self, key: &str) -> Option<&Value> {
        self.grants
            .iter()
            .flat_map(|s| {
                let status = s.status.get(key).map(|v| (s.attempt, v));
                let field = s
                    .success
                    .as_ref()
                    .and_then(|(at, d)| d.state.get(key).map(|v| (*at, v)));
                [field, status].into_iter().flatten()
            })
            .max_by_key(|(at, _)| *at)
            .map(|(_, v)| v)
    }
    pub fn rows(&self, key: &str) -> Option<&[Value]> {
        self.grants
            .iter()
            .filter_map(|s| {
                let (at, d) = s.success.as_ref()?;
                let (k, rows) = d.collection.as_ref()?;
                (key == k).then_some((*at, rows.as_slice()))
            })
            .max_by_key(|(at, _)| *at)
            .map(|(_, v)| v)
    }
    fn forget(&mut self, key: &str) {
        self.sequence = self.sequence.saturating_add(1);
        self.grants.retain(|s| id(&s.spec) != key);
        self.changed.retain(|k| k != key);
        if self.job.as_ref().is_some_and(|p| p.key == key) {
            self.job = None;
        }
    }
    fn bind(&mut self, spec: &Value, grant: Grant) {
        self.forget(id(spec));
        self.grants.push(Slot::new(spec, grant));
    }
    /// Schedule an existing binding. Never turn a recipe string into a grant.
    pub(super) fn request_refresh(&mut self, name: &str) -> Result<()> {
        let slot = self
            .grants
            .iter_mut()
            .find(|s| id(&s.spec) == name)
            .ok_or("Подключите этот источник в разделе «Источники»")?;
        if self.job.as_ref().is_some_and(|j| j.key == name) {
            return Ok(());
        }
        slot.due = Instant::now();
        Ok(())
    }
    fn ensure(&mut self, doc: &Value) {
        let stale: Vec<_> = self
            .grants
            .iter()
            .filter(|s| !list(doc, "sources").contains(&s.spec))
            .map(|s| id(&s.spec).to_string())
            .collect();
        for k in stale {
            self.forget(&k);
        }
    }
    fn poll(&mut self) {
        if let Some(p) = &self.job {
            let outcome = match p.rx.lock().map(|r| r.try_recv()) {
                Ok(Ok(result)) => result,
                Ok(Err(TryRecvError::Empty)) => return,
                _ => Err("Чтение было прервано".into()),
            };
            self.sequence = self.sequence.saturating_add(1);
            if let Some(s) = self.grants.iter_mut().find(|s| id(&s.spec) == p.key)
                && s.update(self.sequence, outcome)
                && !self.changed.contains(&p.key)
            {
                self.changed.push_back(p.key.clone());
            }
            self.job = None;
        }
        let Some(slot) = self
            .grants
            .iter_mut()
            .filter(|s| s.due <= Instant::now())
            .min_by_key(|s| s.due)
        else {
            return;
        };
        let key = id(&slot.spec).to_string();
        let grant = slot.grant.clone();
        let spec = slot.spec.clone();
        let (tx, rx) = mpsc::channel();
        self.job = Some(Job {
            key,
            rx: Arc::new(Mutex::new(rx)),
        });
        let _ = std::thread::Builder::new()
            .name("glide-input".into())
            .spawn(move || {
                let _ = tx.send(grant.read(&spec));
            });
    }
    pub fn revision(&self) -> u64 {
        self.sequence
    }
    pub fn next_event(&mut self) -> Option<String> {
        self.changed.pop_front()
    }
    pub fn script_response(&self, name: &str) -> Option<Value> {
        let source = self.grants.iter().find(|s| id(&s.spec) == name)?;
        let (seq, data) = source.success.as_ref()?;
        if *seq != source.attempt || source.failure.is_some() {
            return None;
        }
        let mut rows = Map::new();
        if let Some((key, values)) = &data.collection {
            rows.insert(key.clone(), Value::Array(values.clone()));
        }
        let snap = json!({"rows":rows,"state":data.state});
        (serde_json::to_vec(&snap).ok()?.len() <= 1200 * 1024).then_some(snap)
    }
    pub fn for_script(&self) -> Result<Value> {
        // Do not allocate multiple megabytes per frame/record. Large files remain
        // readable in the native view, and scripts receive a descriptive error.
        let mut keys = HashSet::new();
        let mut rows = Map::new();
        for s in &self.grants {
            keys.extend(s.status.keys());
            if let Some((_, d)) = &s.success {
                keys.extend(d.state.keys());
                if let Some((k, _)) = &d.collection {
                    rows.insert(
                        k.clone(),
                        Value::Array(self.rows(k).unwrap_or_default().to_vec()),
                    );
                }
            }
        }
        let mut state = Map::new();
        let mut budget = 1200 * 1024usize;
        for k in keys {
            if let Some(v) = self.state(k) {
                budget = budget
                    .checked_sub(v.to_string().len())
                    .ok_or("Снимок слишком большой для сценария")?;
                state.insert(k.clone(), v.clone());
            }
        }
        Ok(json!({"state":state,"rows":rows}))
    }
    pub fn show(&mut self, ui: &mut Ui, doc: &Value, live: bool) {
        self.ensure(doc);
        let specs: Vec<_> = list(doc, "sources").iter().filter(|s| managed(s)).collect();
        if specs.is_empty() {
            return;
        }
        if !live {
            ui.weak("Внешние данные недоступны в предпросмотре");
            return;
        }
        self.poll();
        if self.job.is_some() {
            ui.ctx().request_repaint_after(Duration::from_millis(120))
        }
        let label = format!("Источники  ·  {} из {}", self.grants.len(), specs.len());
        egui::CollapsingHeader::new(label).id_salt("source-bindings").default_open(self.grants.is_empty()).show(ui,|ui|{
            ui.weak("Только до выхода. Виджет и его разрешённый сценарий смогут читать данные и сохранять выбранные значения в виджете.");
            for spec in &specs{
                let name=id(spec);
                let folder=kind(spec)=="localFolder";
                if kind(spec)=="aiMonitor"{ui.weak("Выберите журнал JSONL или сводку JSON. До 10 000 последних строк и 512 КБ. Виджету доступны только итоговые показатели.");}
                let url=if online(spec){network::Address::parse(spec).ok()}else{None};
                ui.push_id(name,|ui|{
                    let mut forget=false;
                    let mut pick=false;
                    if online(spec)&&url.is_none(){ui.weak(format!("{name} · укажите публичный HTTPS-адрес в настройках виджета"));return;}
                    if let Some(address)=&url{
                        ui.add(egui::Label::new(address.display()).wrap());
                        ui.weak(format!("HTTPS · обновление каждые {} с · без учётных данных",period(spec)/1000));
                    }
                    ui.horizontal_wrapped(|ui|{
                        ui.strong(name);
                        if let Some(slot)=self.grants.iter_mut().find(|s|id(&s.spec)==name){
                            if let Grant::File(p)=&slot.grant{
                                ui.label(p.file_name().unwrap_or_default().to_string_lossy()).on_hover_text(p.to_string_lossy());
                            }
                            if self.job.as_ref().is_some_and(|j|j.key==name){ui.spinner();}
                            else if ui.small_button("Обновить").clicked(){slot.due=Instant::now()}
                            forget=ui.small_button("Отключить").clicked();
                        }else{
                            let label=if url.is_some(){"Разрешить загрузку"}else if folder{"Выбрать папку…"}else{"Выбрать файл…"};
                            pick=ui.add_enabled(!crate::testing(),egui::Button::new(label)).clicked();
                        }
                    });
                    if folder{
                        ui.weak("Виджет получит имена, полные пути, размер и дату изменения.");
                        if spec["recursive"]==true{ui.weak("Включая файлы в подпапках.");}
                    }
                    if forget{self.forget(name);}
                    if pick&&let Some(address)=url{self.bind(spec,Grant::Network(address));}
                    else if pick&&!online(spec){
                        let dialog=rfd::FileDialog::new().set_title(format!("Разрешить чтение для «{}»",field(doc,"name")));
                        let chosen=if folder{dialog.pick_folder()}else{dialog.pick_file()};
                        if let Some(path)=chosen{self.bind(spec,Grant::File(path))}
                    }
                });
            }
        });
        for slot in &self.grants {
            if let Some(e) = &slot.failure {
                let stale = if slot.success.is_some() {
                    " · показан предыдущий снимок"
                } else {
                    ""
                };
                ui.colored_label(
                    ui.visuals().warn_fg_color,
                    format!("{} · {e}{stale}", id(&slot.spec)),
                );
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::studio::{
        runtime::{Env, Runtime},
        worker,
    };
    use std::fs;
    fn device() -> Value {
        json!({"type":"fileText","id":"device","itemsPath":"$.devices","targetCollection":"devices",
            "fieldMap":{"id":"key","percent":"charge","meta":"$.details[0].title"},
            "stateMap":{"state.revision":"$.version"},"maxItems":2,"tailLines":1})
    }
    const GOOD: &str = r#"{"version":1,"devices":[{"key":"a","charge":0,"details":[{"Title":"one"}]},{"key":"b"},{"key":"c"}]}"#;
    #[test]
    fn json_snapshot_is_transactional_and_recovers() {
        let spec = device();
        let mut slot = Slot::new(&spec, Grant::File(PathBuf::new()));
        assert!(!slot.update(1, mapping::project(&spec, "{")));
        assert_eq!(slot.status["sourceStatus.device"], "error");
        assert!(slot.update(2, mapping::project(&spec, GOOD)));
        let prev = slot.success.as_ref().unwrap().1.clone();
        let stamp = slot.status["sourceLastSuccessAt.device"].clone();
        let entries = &prev.collection.as_ref().unwrap().1;
        assert_eq!(entries.len(), 2);
        assert_eq!(entries[0], json!({"id":"a","percent":0,"meta":"one"}));
        assert_eq!(entries[1], json!({"id":"b","percent":"","meta":""}));
        assert_eq!(prev.state["revision"], 1);
        for bad in [
            "",
            "{",
            "text",
            r#"{"version":2}"#,
            r#"{"version":2,"devices":{}}"#,
            r#"{"devices":[]}"#,
        ] {
            assert!(!slot.update(3, mapping::project(&spec, bad)));
            assert!(Arc::ptr_eq(&prev, &slot.success.as_ref().unwrap().1));
            assert_eq!(slot.status["sourceStatus.device"], "stale");
            assert_eq!(slot.status["sourceLastSuccessAt.device"], stamp);
        }
        assert!(slot.update(4, mapping::project(&spec, r#"{"version":2,"devices":[]}"#)));
        assert_eq!(slot.status["sourceStatus.device"], "ok");
        assert_eq!(slot.status["sourceError.device"], "");
        let current = &slot.success.as_ref().unwrap().1;
        assert_eq!(current.state["revision"], 2);
        assert!(current.collection.as_ref().unwrap().1.is_empty());
    }
    #[test]
    fn source_path_is_chosen_by_user_and_never_serialized() {
        let dir = tempfile::tempdir().unwrap();
        let p = dir.path().join("source.json");
        fs::write(&p, GOOD).unwrap();
        let mut spec = device();
        spec["path"] = "should-not-open.json".into();
        let doc = json!({"sources":[spec],"state":{"revision":77}});
        validate(&doc).unwrap();
        let mut run = Runtime::new(&doc);
        let env = Env {
            doc: &doc,
            item: &Value::Null,
            value: &Value::Null,
        };
        assert_eq!(run.visible_state("revision").unwrap(), 77);
        run.inputs.bind(&spec, Grant::File(p));
        let end = Instant::now() + Duration::from_secs(3);
        while Instant::now() < end && run.inputs.changed.is_empty() {
            run.inputs.poll();
            std::thread::sleep(Duration::from_millis(10));
        }
        assert_eq!(run.inputs.next_event().as_deref(), Some("device"));
        assert_eq!(run.resolve(&env, &json!("${state.revision}")), 1);
        assert_eq!(run.resolve(&env, &json!("${count('devices')}")), 2);
        assert_eq!(run.records("devices")[0]["id"], "a");
        assert!(
            run.dispatch(
                &env,
                &json!({"type":"state.set","key":"revision","value":0})
            )
            .is_err()
        );
        let saved = serde_json::to_string(&run).unwrap();
        assert!(
            !saved.contains("source.json")
                && !saved.contains("device")
                && !saved.contains("charge")
        );
        spec["path"] = "different.json".into();
        run.inputs.ensure(&json!({"sources":[spec]}));
        assert_eq!(run.visible_state("revision").unwrap(), 77);
        assert!(run.records("devices").is_empty());
    }
    #[test]
    fn last_writer_survives_another_grant_changing() {
        let a = device();
        let mut b = a.clone();
        b["id"] = "second".into();
        let mut inputs = Inputs::default();
        for (i, spec) in [&a, &b].into_iter().enumerate() {
            inputs.bind(spec, Grant::File(PathBuf::new()));
            inputs.grants[i].update(
                i as u64 + 1,
                mapping::project(
                    spec,
                    &GOOD.replace("version\":1", &format!("version\":{}", i + 1)),
                ),
            );
        }
        assert_eq!(inputs.state("revision").unwrap(), 2);
        inputs.forget("device");
        assert_eq!(inputs.state("revision").unwrap(), 2);
        assert!(inputs.state("fileText.device").is_none());
        inputs.forget("second");
        assert!(inputs.state("revision").is_none());
    }
    #[test]
    fn lines_bom_limits_and_paths() {
        let dir = tempfile::tempdir().unwrap();
        let p = dir.path().join("проверка.txt");
        let mut spec =
            json!({"type":"fileText","id":"example","stateKey":"raw","targetCollection":"items"});
        let bytes: Vec<u8> = "\u{feff}привет\r\nмир"
            .encode_utf16()
            .flat_map(u16::to_le_bytes)
            .collect();
        fs::write(&p, bytes).unwrap();
        let d = local::load(&spec, &p).unwrap();
        assert_eq!(d.state["raw"], "привет\r\nмир");
        assert_eq!(d.collection.unwrap().1[1]["text"], "мир");
        spec["tailLines"] = 1.into();
        assert_eq!(local::load(&spec, &p).unwrap().state["raw"], "мир");
        fs::write(&p, format!("{}\nend\n", " ".repeat(524288))).unwrap();
        assert!(local::load(&device(), &p).unwrap_err().contains("512"));
        assert_eq!(local::load(&spec, &p).unwrap().state["raw"], "end");
        for path in [
            r"\\server\share\example",
            r"invalid",
            r"C:\tmp\record:stream",
            r"\\.\NUL",
        ] {
            assert!(local::load(&spec, std::path::Path::new(path)).is_err());
        }
        let invalid = json!({"sources":[{"type":"fileText","itemsPath":"$.rows"}]});
        assert!(validate(&invalid).is_err());
    }
    #[test]
    fn local_folder_filters_recursive_sorts_and_limits() {
        let dir = tempfile::tempdir().unwrap();
        let p = dir.path();
        fs::create_dir(p.join("sub")).unwrap();
        for (name, data) in [("note.TXT", "a"), ("sub/b.txt", "bcd"), ("a.md", "ignore")] {
            fs::write(p.join(name), data).unwrap();
        }
        let mut spec =
            json!({"type":"localFolder","id":"docs","extensions":["*.txt"],"sort":"largest"});
        let first = local::load(&spec, p).unwrap();
        assert_eq!(first.state["folderItemCount.docs"], 1);
        spec["recursive"] = true.into();
        let all = local::load(&spec, p).unwrap();
        assert_eq!(all.state["folderItemCount"], 2);
        assert_eq!(all.collection.as_ref().unwrap().1[0]["title"], "b");
        spec["maxItems"] = 1.into();
        assert_eq!(
            local::load(&spec, p).unwrap().collection.unwrap().1.len(),
            1
        );
    }
    #[test]
    fn js_reads_ephemeral_values_without_copying_them_back() {
        let mut inputs = Inputs::default();
        let spec = device();
        inputs.bind(&spec, Grant::File(PathBuf::new()));
        inputs.grants[0].update(1, mapping::project(&spec, GOOD));
        let data = json!({"source":"export function onSourceData(ctx) { ctx.computed.read=ctx.state.revision+ctx.collections.get('devices').length; }",
            "function":"onSourceData","context":{"inputs":inputs.for_script().unwrap(),"state":{"revision":77},"computed":{},"limits":{},"rows":{},"serial":0}});
        let result = worker::run(data).unwrap();
        assert_eq!(result["computed"]["read"], 3);
        assert_eq!(result["state"], json!({"revision":77}));
        assert_eq!(result["rows"], json!({}));
    }

    #[test]
    fn parity_refresh_targets_a_single_approved_source_without_implicit_io() {
        let spec = device();
        let doc = json!({"sources":[spec]});
        let env = Env {
            doc: &doc,
            item: &Value::Null,
            value: &Value::Null,
        };
        let action = json!([{"type":"source.refresh","targetId":"device"}]);
        let mut app = Runtime::new(&doc);
        assert!(app.dispatch(&env, &action).is_err());
        assert!(app.inputs.grants.is_empty());
        app.inputs
            .bind(&spec, Grant::File(PathBuf::from("synthetic.json")));
        app.inputs.grants[0].due = Instant::now() + std::time::Duration::from_secs(300);
        assert!(
            app.dispatch(&env, &json!([{"type":"source.refresh","targetId":"other"}]))
                .is_err()
        );
        assert!(app.inputs.grants[0].due > Instant::now());
        app.dispatch(&env, &action).unwrap();
        assert!(app.inputs.grants[0].due <= Instant::now());
        assert!(app.inputs.job.is_none());
        app.inputs.forget("device");
        assert!(app.dispatch(&env, &action).is_err());
    }
    #[test]
    fn motion_changed_url_revokes_snapshot_and_approval_before_new_access() {
        let spec = json!({"type":"rss","id":"articles","url":"${$computed.feedUrl}"});
        let doc = json!({"sources":[spec]});
        let mut app = Runtime::new(&doc);
        app.js
            .computed
            .insert("feedUrl".into(), "https://example.org/news".into());
        let a = app.bind_addresses(&doc).unwrap();
        let spec = &a["sources"][0];
        app.inputs
            .bind(spec, Grant::Network(network::Address::parse(spec).unwrap()));
        app.inputs.ensure(&a);
        app.inputs.request_refresh("articles").unwrap();
        app.js
            .computed
            .insert("feedUrl".into(), "https://example.org/news?lang=ru".into());
        app.inputs.ensure(&app.bind_addresses(&doc).unwrap());
        assert!(app.inputs.grants.is_empty());
        assert!(app.inputs.request_refresh("articles").is_err());
    }

    #[test]
    fn inference_project_local_file_includes_only_ai_statistics() {
        let root = tempfile::tempdir().unwrap();
        let file = root.path().join("sensitive-file.jsonl");
        fs::write(&file,r#"{"type":"assistant","message":{"id":"PRIVATE","content":"PRIVATE","usage":{"input_tokens":1,"output_tokens":42}}}"#).unwrap();
        let spec = json!({"type":"aiMonitor","id":"stats","targetKey":"raw"});
        let mut sources = Inputs::default();
        sources.bind(&spec, Grant::File(file.clone()));
        let data = local::load(&spec, &file).unwrap();
        assert!(sources.grants[0].update(1, Ok(data)));
        assert_eq!(sources.state("ai.todayTokensRaw"), Some(&json!(43)));
        let response = sources.script_response("stats").unwrap();
        assert_eq!(
            response["state"]["ai.daily28"].as_array().unwrap().len(),
            28
        );
        for projection in [response, sources.for_script().unwrap()] {
            let serial = projection.to_string();
            for forbidden in ["PRIVATE", "sensitive-file", "content", "input_tokens"] {
                assert!(!serial.contains(forbidden));
            }
        }
        sources.forget("stats");
        assert!(sources.script_response("stats").is_none());
    }
    #[test]
    fn inference_callback_uses_only_the_named_fresh_snapshot() {
        let spec = device();
        let mut sources = Inputs::default();
        sources.bind(&spec, Grant::File(PathBuf::new()));
        assert!(sources.grants[0].update(1, mapping::project(&spec, GOOD)));
        let snap = sources.script_response("device").unwrap();
        assert_eq!(snap["rows"]["devices"][0]["id"], "a");
        assert_eq!(snap["state"]["revision"], 1);
        assert!(sources.script_response("different").is_none());
        assert!(!sources.grants[0].update(2, mapping::project(&spec, "broken")));
        assert!(sources.script_response("device").is_none());
        assert_eq!(sources.state("revision"), Some(&json!(1)));
    }
}
