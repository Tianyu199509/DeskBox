//! Explicit, session-local script grants. A task never holds a UI lock across worker I/O.
use super::{
    Result,
    graph::{check_size, field},
    runtime::{Env, Runtime},
    worker,
};
use crate::style::*;
use chrono::Local;
use eframe::egui::*;
use serde_json::{Map, Value, json};
use std::{
    collections::{BTreeMap, HashSet},
    sync::{
        Arc, Mutex,
        mpsc::{self, Receiver, TryRecvError},
    },
    time::{Duration, Instant},
};

type Pending = Arc<Mutex<Receiver<Result<Value>>>>;
#[derive(Clone, Default)]
pub(super) struct Session {
    pub enabled: bool,
    pub computed: Map<String, Value>,
    pub preview: bool,
    pending: Option<Pending>,
    last: Option<Instant>,
    notice: String,
}

impl Runtime {
    pub(super) fn begin_js(&mut self, env: &Env<'_>, action: &Value) -> Result<()> {
        if !self.js.enabled {
            return Err("Сначала разрешите JavaScript для этого виджета".into());
        }
        if self.js.pending.is_some() {
            return Err("Дождитесь завершения сценария".into());
        }
        let name = field(action, "fn");
        if !worker::function_name(name) {
            return Err("Проверьте имя функции".into());
        }
        let now = Local::now();
        let mut limits = Map::new();
        if let Some(collections) = env.doc["collections"].as_object() {
            for (key, v) in collections {
                limits.insert(
                    key.clone(),
                    Value::from(v["maxItems"].as_u64().unwrap_or(200).clamp(1, 500)),
                );
            }
        }
        let mut args = Map::new();
        if let Some(source) = action["args"].as_object() {
            for (k, v) in source.iter().take(64) {
                args.insert(k.clone(), self.resolve(env, v));
            }
        }
        let arg = self.resolve(env, &action["arg"]);
        let payload = json!({
            "function":name,"source":env.doc["script"]["inline"],
            "context":{
                "state":self.state,"settings":self.settings,"computed":self.js.computed,
                "env":{"nowMs":now.timestamp_millis(),"isoDate":now.format("%Y-%m-%d").to_string(),
                    "isPreview":self.js.preview,"locale":"ru-RU"},
                "event":{"arg":arg,"value":env.value,"item":env.item},"item":env.item,
                "limits":limits,"rows":self.rows,"serial":self.serial,"args":args,"arg":arg,
                "sources":self.sources.values
            }
        });
        let (tx, rx) = mpsc::channel();
        std::thread::Builder::new()
            .name("glide-widget-js".into())
            .spawn(move || {
                let _ = tx.send(worker::run(payload));
            })
            .map_err(|_| "Не удалось начать сценарий")?;
        self.js.pending = Some(Arc::new(Mutex::new(rx)));
        self.js.last = Some(Instant::now());
        Ok(())
    }

    fn accept_js(&mut self, doc: &Value, result: Value) -> Result<()> {
        let bad = "Сценарий вернул данные вне разрешённой схемы";
        if !check_size(&result, 0) {
            return Err(bad.into());
        }
        let mut next = self.clone();
        next.state = result["state"].as_object().ok_or(bad)?.clone();
        next.settings = result["settings"].as_object().ok_or(bad)?.clone();
        next.js.computed = result["computed"].as_object().ok_or(bad)?.clone();
        next.serial = result["serial"]
            .as_u64()
            .filter(|n| *n >= self.serial && *n < 9_000_000_000_000_000)
            .ok_or(bad)?;
        let rows: BTreeMap<String, Vec<Value>> =
            serde_json::from_value(result["rows"].clone()).map_err(|_| bad)?;
        for (name, items) in &rows {
            let config = &doc["collections"][name];
            let mut seen = HashSet::new();
            if !config.is_object()
                || items.len() > config["maxItems"].as_u64().unwrap_or(200).clamp(1, 500) as usize
                || items
                    .iter()
                    .any(|r| field(r, "id").is_empty() || !seen.insert(field(r, "id")))
            {
                return Err(bad.into());
            }
        }
        next.rows = rows;
        if !next.within_quota() {
            return Err("Сценарий превысил лимит данных 512 КБ".into());
        }
        next.js.notice = field(&result, "notice").chars().take(150).collect();
        *self = next;
        Ok(())
    }

    fn poll_js(&mut self, doc: &Value) -> Result<()> {
        let Some(rx) = &self.js.pending else {
            return Ok(());
        };
        let reply = rx
            .lock()
            .map_err(|_| "Ошибка обмена с процессом сценария")?
            .try_recv();
        match reply {
            Ok(result) => {
                self.js.pending = None;
                self.accept_js(doc, result?)
            }
            Err(TryRecvError::Disconnected) => Err("Процесс сценария завершился".into()),
            Err(TryRecvError::Empty) => Ok(()),
        }
    }

    pub(super) fn script_controls(&mut self, ui: &mut Ui, doc: &Value, live: bool) -> bool {
        let script = &doc["script"];
        if script.is_null() {
            return true;
        }
        self.js.preview = !live;
        if let Err(e) = self.poll_js(doc) {
            self.error = e;
            self.js = Session::default();
        }
        let source = field(script, "inline");
        let interval = Duration::from_millis(
            script["tickIntervalMs"]
                .as_u64()
                .unwrap_or(0)
                .clamp(1000, 3_600_000),
        );
        let tick = script["tickIntervalMs"].as_u64().is_some_and(|i| i != 0);
        if self.js.enabled {
            ui.horizontal_wrapped(|ui| {
                caption(ui, "JavaScript разрешён до закрытия");
                if ui.button("Отключить").clicked() {
                    self.js = Session::default();
                }
                if self.js.pending.is_some() {
                    ui.spinner();
                }
            });
            if !self.js.notice.is_empty() {
                ui.label(&self.js.notice);
            }
            if self.js.enabled && tick && self.js.pending.is_none() {
                let elapsed = self.js.last.map_or(interval, |i| i.elapsed());
                if elapsed >= interval {
                    let env = Env {
                        doc,
                        item: &Value::Null,
                        value: &Value::Null,
                    };
                    if let Err(e) = self.begin_js(&env, &json!({"fn":"onTick"})) {
                        self.error = e;
                        self.js = Session::default();
                    }
                } else {
                    ui.ctx().request_repaint_after(interval - elapsed);
                }
            }
        } else {
            ui.collapsing("JavaScript отключён · Посмотреть код",|ui|{
                ui.label("Сценарий получит данные только этого виджета и выбранные показатели. Доступ к файлам, командам и сети закрыт. Лимит процесса 128 МБ, время вызова до 1,8 с.");
                ScrollArea::vertical().max_height(160.).id_salt("source-review").show(ui,|ui|ui.add(Label::new(RichText::new(source).monospace()).wrap()));
                if primary(ui,"Разрешить до закрытия").clicked(){
                    self.js.enabled=true;
                    let env=Env{doc,item:&Value::Null,value:&Value::Null};
                    if let Err(e)=self.begin_js(&env,&json!({"fn":"onInit"})){self.error=e;self.js=Session::default();}
                }
            });
        }
        if self.js.pending.is_some() {
            ui.ctx().request_repaint_after(Duration::from_millis(50));
            false
        } else {
            true
        }
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    use crate::studio::Draft;
    #[test]
    fn grants_are_session_only_and_failed_results_are_transactional() {
        let mut draft = Draft::parse(super::super::SCRIPT_EXAMPLE).unwrap();
        let env = Env {
            doc: &draft.manifest,
            item: &Value::Null,
            value: &Value::Null,
        };
        let action = &draft.manifest["elements"]["run"]["onClick"];
        assert!(draft.run.dispatch(&env, action).is_err());
        draft.run.js.enabled = true;
        draft.run.dispatch(&env, action).unwrap();
        for _ in 0..100 {
            if draft.run.js.pending.is_none() {
                break;
            }
            std::thread::sleep(Duration::from_millis(25));
            draft.run.poll_js(&draft.manifest).unwrap();
        }
        assert_eq!(draft.run.state["count"], 1);
        let restored: Runtime =
            serde_json::from_value(serde_json::to_value(&draft.run).unwrap()).unwrap();
        assert!(!restored.js.enabled);
        assert!(draft.run.accept_js(&draft.manifest,json!({"state":{"count":4},"rows":{"foreign":[]},"serial":0,"computed":{},"settings":{}})).is_err());
        assert_eq!(draft.run.state["count"], 1);
    }
}
