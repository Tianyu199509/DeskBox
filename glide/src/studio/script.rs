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

mod actions;
mod events;
#[cfg(test)]
mod sound_tests;
type Pending = Arc<Mutex<Receiver<Result<Value>>>>;
#[derive(Clone, Default)]
pub(super) struct Session {
    pub enabled: bool,
    pub computed: Map<String, Value>,
    pub preview: bool,
    gesture: Option<events::Gesture>,
    interactive: bool,
    job_gesture: bool,
    after_script: Option<Value>,
    size: Option<[u32; 2]>,
    refresh: Option<(String, Instant)>,
    handlers: Option<[bool; 3]>,
    fingerprint: Option<u64>,
    grant: Option<(String, Arc<str>)>,
    handling_source: bool,
    pending: Option<Pending>,
    last: Option<Instant>,
    notice: String,
    notice_time: Option<Instant>,
    silent_audio: bool,
}

impl Runtime {
    /// An in-flight response never belongs to a replacement script.
    fn verify_grant(&mut self, doc: &Value) -> Result<()> {
        if let Some((id, code)) = &self.js.grant
            && (field(doc, "id") != id || field(&doc["script"], "inline") != code.as_ref())
        {
            self.js = Session::default();
            return Err("Сценарий изменился. Проверьте код и разрешите его заново.".into());
        }
        Ok(())
    }
    pub(super) fn begin_js(&mut self, env: &Env<'_>, action: &Value) -> Result<()> {
        if !self.js.enabled {
            return Err("Сначала разрешите JavaScript для этого виджета".into());
        }
        if self.js.pending.is_some() {
            return Err("Дождитесь завершения сценария".into());
        }
        self.verify_grant(env.doc)?;
        let name = field(action, "fn");
        if !worker::function_name(name) {
            return Err("Проверьте имя функции".into());
        }
        let context = self.script_parameters(env, action, Local::now())?;
        self.js.after_script = if let Some(after) = action.get("afterScript") {
            if !self.js.job_gesture {
                return Err("Для запроса к модели нажмите кнопку рабочего виджета".into());
            }
            actions::validate_job(after, false)?;
            Some(after.clone())
        } else {
            None
        };
        self.js.grant.get_or_insert_with(|| {
            (
                field(env.doc, "id").to_owned(),
                Arc::from(field(&env.doc["script"], "inline")),
            )
        });
        self.js.handling_source = name == "onSourceData";
        self.js.fingerprint = Some(self.js_fingerprint());
        let payload =
            json!({"function":name,"source":env.doc["script"]["inline"],"context":context});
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

    fn js_fingerprint(&self) -> u64 {
        use std::hash::{DefaultHasher, Hash, Hasher};
        let mut hash = DefaultHasher::new();
        self.state.hash(&mut hash);
        self.settings.hash(&mut hash);
        self.rows.hash(&mut hash);
        self.serial.hash(&mut hash);
        self.inputs.revision().hash(&mut hash);
        hash.finish()
    }
    fn accept_js(&mut self, doc: &Value, mut result: Value) -> Result<()> {
        if self
            .js
            .fingerprint
            .take()
            .is_some_and(|old| old != self.js_fingerprint())
        {
            return Err("Данные изменились во время обработки. Повторите действие.".into());
        }
        let bad = "Сценарий вернул данные вне разрешённой схемы";
        // Accept a longer prompt only in its dedicated slot. The rest of the
        // payload still passes through the manifest's regular size validator.
        let prompt = result
            .get_mut("computed")
            .and_then(|o| o.get_mut("aiPrompt"))
            .map(Value::take);
        let mut proposals = Vec::new();
        if let Some(actions) = result.get_mut("actions").and_then(Value::as_array_mut) {
            for (index, action) in actions.iter_mut().enumerate() {
                if action["type"] == "ai.run"
                    && let Some(text) = action.get_mut("prompt")
                {
                    proposals.push((index, text.take()));
                }
            }
        }
        if !check_size(&result, 0) {
            return Err(bad.into());
        }
        for text in prompt.iter().chain(proposals.iter().map(|(_, s)| s)) {
            if !text
                .as_str()
                .is_some_and(|s| crate::studio::graph::fits_text(s, 65536) && !s.contains('\0'))
            {
                return Err(
                    "Текст задания превышает допустимый объём или содержит нулевой символ".into(),
                );
            }
        }
        if let Some(text) = prompt {
            result["computed"]["aiPrompt"] = text;
        }
        for (index, text) in proposals {
            result["actions"][index]["prompt"] = text;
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
        next.check_data(self)?;
        next.apply_actions(doc, &result)?;
        if let Some(hooks) = result["hooks"].as_array().filter(|h| h.len() == 3) {
            next.js.handlers = Some([hooks[0] == true, hooks[1] == true, hooks[2] == true]);
        }
        // Computed output is transient and skipped by Runtime's serializer.
        // Count it alongside persisted data before publishing the transaction.
        if !serde_json::to_vec(&(&next, &next.js.computed))
            .is_ok_and(|data| data.len() <= 512 * 1024)
        {
            return Err("Сценарий превысил лимит данных 512 КБ".into());
        }
        let notice = field(&result, "notice");
        // A one-second timer tick must not immediately erase its completion message.
        if !notice.is_empty() {
            next.js.notice = notice.chars().take(150).collect();
            next.js.notice_time = Some(Instant::now());
        } else if next
            .js
            .notice_time
            .is_none_or(|t| t.elapsed() >= Duration::from_secs(5))
        {
            next.js.notice.clear();
            next.js.notice_time = None;
        }
        next.invalidate_dates();
        *self = next;
        Ok(())
    }

    fn poll_js(&mut self, doc: &Value) -> Result<()> {
        self.verify_grant(doc)?;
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
            if self.js.enabled {
                self.js = Session::default();
            }
            return true;
        }
        self.js.preview = !live;
        self.js.gesture = None;
        self.js.size = Some([
            ui.available_width().clamp(1., 8192.) as u32,
            ui.available_height().clamp(1., 8192.) as u32,
        ]);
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
        let hooks = self.js.handlers.unwrap_or([false; 3]);
        let tick = hooks[0] && script["tickIntervalMs"].as_u64().is_some_and(|i| i != 0);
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
            if self.js.silent_audio {
                ui.weak("Звук виджета отключён. Уведомления показываются здесь.");
            }
            if !self.js.notice.is_empty() {
                ui.label(&self.js.notice);
            }
            if live
                && let Some((target, requested)) = self.js.refresh.take()
                && requested.elapsed() < Duration::from_secs(120)
            {
                let mut ask = true;
                ui.horizontal_wrapped(|ui| {
                    ui.label(format!("Сценарий просит обновить источник «{target}»."));
                    if ui.button("Обновить один раз").clicked() {
                        ask = false;
                        let env = Env {
                            doc,
                            item: &Value::Null,
                            value: &Value::Null,
                        };
                        if let Err(e) =
                            self.dispatch(&env, &json!({"type":"source.refresh","targetId":target}))
                        {
                            self.error = e;
                        }
                    }
                    if ui.button("Отклонить").clicked() {
                        ask = false;
                    }
                });
                if ask {
                    self.js.refresh = Some((target, requested));
                }
            }
            if self.js.enabled
                && self.js.pending.is_none()
                && let Some(key) = self.edited_setting.take()
                && hooks[1]
                && !worker::private_key(&key)
            {
                let value = self.settings.get(&key).cloned().unwrap_or(Value::Null);
                let env = Env {
                    doc,
                    item: &Value::Null,
                    value: &value,
                };
                if let Err(e) = self.begin_js(&env, &json!({"fn":"onSettingsChange","arg":key})) {
                    self.error = e;
                    self.js = Session::default();
                }
            }
            if self.js.enabled
                && self.js.pending.is_none()
                && let Some(id) = self.inputs.next_event()
                && hooks[2]
                && self.inputs.script_response(&id).is_some()
            {
                let env = Env {
                    doc,
                    item: &Value::Null,
                    value: &Value::Null,
                };
                if let Err(e) = self.begin_js(&env, &json!({"fn":"onSourceData","arg":id})) {
                    self.error = e;
                    self.js = Session::default();
                }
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
#[cfg(test)]
mod lifecycle {
    use super::*;
    fn invoke(typed: bool, value: Value) -> Runtime {
        let mut run = Runtime::default();
        run.js.enabled = true;
        let doc = json!({"id":"sample","script":{"typedEvents":typed,"inline":r#"export function apply(ctx,e){
            ctx.computed.result={type:typeof e.value,arg:e.arg,args:e.args,key:ctx.env.widgetId,date:ctx.env.date,dow:ctx.env.dayOfWeek};
        }"#}});
        let env = Env {
            doc: &doc,
            item: &Value::Null,
            value: &value,
        };
        run.begin_js(
            &env,
            &json!({"fn":"apply","arg":4,"args":{"nested":[true,3]}}),
        )
        .unwrap();
        for _ in 0..100 {
            if run.js.pending.is_none() {
                break;
            }
            std::thread::sleep(Duration::from_millis(25));
            run.poll_js(&doc).unwrap();
        }
        run
    }
    #[test]
    fn typed_and_legacy_events() {
        for (typed, value, expected) in [
            (true, Value::Null, "undefined"),
            (true, json!(false), "boolean"),
            (true, json!(4), "number"),
            (false, json!(4), "string"),
        ] {
            let run = invoke(typed, value);
            let result = &run.js.computed["result"];
            assert_eq!(result["type"], expected);
            assert_eq!(result["arg"], "4");
            assert_eq!(result["args"]["nested"], json!([true, 3]));
            assert_eq!(result["key"], "sample");
            assert!(result["date"].is_string() && result["dow"].is_number());
        }
    }
    #[test]
    fn unsupported_intent_discards_whole_result() {
        let mut run = Runtime::default();
        run.state.insert("n".into(), 2.into());
        let result=run.accept_js(&json!({}),json!({"state":{"n":9},"settings":{},"rows":{},"computed":{},"serial":0,"actions":[{"type":"command.run"}]}));
        assert!(result.is_err());
        assert_eq!(run.state["n"], 2);
    }
}
#[cfg(test)]
mod boundaries {
    use super::*;
    use crate::studio::runtime::Env;
    #[test]
    fn pointer_is_one_shot_and_nested_rows_are_addressable() {
        let mut run = Runtime {
            host_live: true,
            ..Default::default()
        };
        run.js
            .event("dial", "pointerDown", Some([24., 36., 0.2, 0.4]));
        let doc = json!({"id":"demo","script":{"typedEvents":true}});
        let env = Env {
            doc: &doc,
            item: &Value::Null,
            value: &Value::Null,
        };
        let params = run
            .script_parameters(&env, &json!({"fn":"sample"}), Local::now())
            .unwrap();
        assert_eq!(params["event"]["id"], "dial");
        assert_eq!(params["event"]["x"], 24.);
        assert_eq!(params["event"]["isPressed"], true);
        assert_eq!(params["allowCopy"], false);
        let again = run
            .script_parameters(&env, &json!({"fn":"onTick"}), Local::now())
            .unwrap();
        assert!(again["event"].get("x").is_none());
        run.js
            .event("dial", "pointerUp", Some([f32::INFINITY, 0., 0., 0.]));
        assert!(
            run.script_parameters(&env, &json!({"fn":"sample"}), Local::now())
                .is_err()
        );
        run.js
            .computed
            .insert("root".into(), json!({"rows":[{"text":"А"},{"text":"Б"}]}));
        assert_eq!(run.js.lookup("root.rows[-1].text"), Some(json!("Б")));
        assert_eq!(run.js.lookup("root.rows.length"), Some(json!(2)));
        assert_eq!(run.js.lookup("root.rows[-3]"), None);
    }
    #[test]
    fn private_fields_are_hidden_and_retained() {
        let mut run = Runtime::default();
        run.settings.insert("apiKey".into(), "fixture".into());
        let doc = json!({"id":"demo"});
        let env = Env {
            doc: &doc,
            item: &Value::Null,
            value: &Value::Null,
        };
        let params = run.script_parameters(
            &env,
            &json!({"fn":"example","args":{"other":"${settings.apiKey}"}}),
            Local::now(),
        );
        assert!(params.is_err() || !params.unwrap().to_string().contains("fixture"));
        let output = json!({"state":{},"settings":{},"rows":{},"computed":{},"serial":0});
        run.accept_js(&doc, output).unwrap();
        assert_eq!(run.settings["apiKey"], "fixture");
    }
    #[test]
    fn background_cannot_queue_host_actions() {
        let mut run = Runtime {
            host_live: true,
            ..Default::default()
        };
        let result = json!({"state":{},"settings":{},"rows":{},"computed":{},"serial":0,"actions":[{"type":"clipboard.copy","text":"пример"}]});
        assert!(run.accept_js(&json!({}), result.clone()).is_err());
        run.js.interactive = true;
        run.accept_js(&json!({}), result.clone()).unwrap();
        // A single input may approve a single proposal, never an automatic copy.
        assert!(run.accept_js(&json!({}), result).is_err());
    }
    #[test]
    fn popover_requires_declared_panel() {
        let mut run = Runtime::default();
        let result = json!({"state":{},"settings":{},"rows":{},"computed":{},"serial":0,"actions":[{"type":"popover.open","popoverId":"detail"}]});
        assert!(run.accept_js(&json!({}), result.clone()).is_err());
        run.accept_js(&json!({"popovers":{"detail":{"root":"text"}}}), result)
            .unwrap();
        assert_eq!(run.popover, "detail");
    }
}
#[cfg(test)]
mod guards {
    use super::*;
    #[test]
    fn stale_reply_cannot_overwrite_newer_edit() {
        let doc = json!({"id":"sample","script":{"inline":"export function onInit(ctx){ctx.state.field='response';}"}});
        let mut run = Runtime::default();
        run.js.enabled = true;
        run.begin_js(
            &Env {
                doc: &doc,
                item: &Value::Null,
                value: &Value::Null,
            },
            &json!({"fn":"onInit"}),
        )
        .unwrap();
        run.state.insert("field".into(), "edit".into());
        let mut rejected = false;
        for _ in 0..100 {
            std::thread::sleep(Duration::from_millis(25));
            if run.poll_js(&doc).is_err() {
                rejected = true;
                break;
            }
            if run.js.pending.is_none() {
                break;
            }
        }
        assert!(rejected);
        assert_eq!(run.state["field"], "edit");
    }
    #[test]
    fn undeclared_source_refresh_is_rejected() {
        let mut run = Runtime {
            host_live: true,
            ..Default::default()
        };
        let output = json!({"state":{},"settings":{},"rows":{},"computed":{},"serial":0,"actions":[{"type":"source.refresh","targetId":"missing"}]});
        assert!(run.accept_js(&json!({}), output).is_err());
    }
}
#[cfg(test)]
mod upstream;
#[cfg(test)]
mod approval_contract {
    use super::*;
    #[test]
    fn job_results_are_not_foreground_gestures() {
        let mut run = Runtime {
            host_live: true,
            ..Default::default()
        };
        run.js.event("button", "click", None);
        let doc = json!({"id":"demo"});
        let env = Env {
            doc: &doc,
            item: &Value::Null,
            value: &Value::Null,
        };
        let data=run.script_parameters(&env,&json!({"fn":"onAiDone","jobResult":{"ok":false,"cancelled":true,"token":"private","error":"Отмена"}}),Local::now()).unwrap();
        assert_eq!(data["jobResult"]["cancelled"], true);
        assert!(!data.to_string().contains("private"));
        assert_eq!(data["allowCopy"], false);
    }
    #[test]
    fn only_ai_proposals_can_follow_the_foreground_handler() {
        let doc = json!({"id":"demo","script":{"inline":"export function action(ctx){}"}});
        let env = Env {
            doc: &doc,
            item: &Value::Null,
            value: &Value::Null,
        };
        for (interactive, action) in [
            (false, json!({"type":"ai.run","prompt":"фоновое задание"})),
            (true, json!({"type":"command.run"})),
            (
                true,
                json!({"type":"ai.run","prompt":"текст","url":"denied"}),
            ),
        ] {
            let mut run = Runtime {
                host_live: true,
                ..Default::default()
            };
            run.js.enabled = true;
            if interactive {
                run.js.event("button", "click", None);
            }
            assert!(
                run.begin_js(&env, &json!({"fn":"action","afterScript":action}))
                    .is_err()
            );
        }
    }
}
#[cfg(test)]
mod guarded_scripts {
    use super::*;
    fn poll(run: &mut Runtime, doc: &Value) -> Result<()> {
        for _ in 0..140 {
            if run.js.pending.is_none() {
                return Ok(());
            }
            std::thread::sleep(Duration::from_millis(25));
            run.poll_js(doc)?;
        }
        Err("Истёк срок выполнения".into())
    }
    fn env(doc: &Value) -> Env<'_> {
        Env {
            doc,
            item: &Value::Null,
            value: &Value::Null,
        }
    }
    fn enabled() -> Runtime {
        let mut run = Runtime {
            host_live: true,
            ..Default::default()
        };
        run.js.enabled = true;
        run
    }
    #[test]
    fn replacing_script_discards_pending_result_and_revokes_session() {
        let mut doc = json!({"id":"sample","script":{"inline":"export function onInit(ctx){ctx.state.old=true;}" }});
        let mut run = enabled();
        run.begin_js(&env(&doc), &json!({"fn":"onInit"})).unwrap();
        doc["script"]["inline"] = "export function onInit(ctx){ctx.state.new=true;}".into();
        assert!(poll(&mut run, &doc).is_err());
        assert!(!run.state.contains_key("old") && !run.js.enabled);
    }
    #[test]
    fn ai_followup_runs_only_after_true_guard_and_approved_click() {
        let doc = json!({"id":"demo","script":{"inline":"export function prepare(ctx){ctx.state.pendingSourceText='Вопрос';ctx.computed.aiPrompt='Пример';}" }});
        let env = env(&doc);
        let mut run = enabled();
        let mut call = json!([{"type":"script.run","fn":"prepare"},
            {"type":"ai.run","jobKey":"demo","onComplete":"onAiDone","guard":false,"prompt":"${$computed.aiPrompt}"}]);
        assert!(run.dispatch(&env, &call).is_err());
        run.js.event("button", "click", None);
        run.dispatch(&env, &call).unwrap();
        poll(&mut run, &doc).unwrap();
        let cancel = json!({"type":"job.cancel","jobKey":"demo"});
        assert!(run.dispatch(&env, &cancel).is_err());
        call[1]["guard"] = "${state.pendingSourceText != ''}".into();
        run.js.event("button", "click", None);
        run.dispatch(&env, &call).unwrap();
        poll(&mut run, &doc).unwrap();
        assert_eq!(run.state["aiStatus"], "running");
        run.dispatch(&env, &cancel).unwrap();
        assert_eq!(run.state["aiStatus"], "cancelled");
    }
    #[test]
    fn untrusted_job_fields_and_background_proposals_are_denied() {
        let doc = json!({"id":"demo"});
        let request =
            json!({"type":"ai.run","jobKey":"demo","onComplete":"onAiDone","prompt":"Пример"});
        for (gesture, field, value) in [
            ("pointerUp", "prompt", "Пример"),
            ("click", "url", "unexpected"),
            ("click", "prompt", "${settings.apiKey}"),
            ("click", "onComplete", "not an identifier"),
            ("click", "guard", "${settings.token}"),
            ("click", "afterScript", "nested"),
        ] {
            let mut run = enabled();
            run.js.event("button", gesture, None);
            run.script_parameters(&env(&doc), &json!({"fn":"prepare"}), Local::now())
                .unwrap();
            let mut action = request.clone();
            action[field] = value.into();
            let changes = json!({"actions":[action],"state":{"n":1},"settings":{},"rows":{},"computed":{},"serial":0});
            assert!(run.accept_js(&doc, changes).is_err());
            assert!(run.state.is_empty());
        }
    }
    #[test]
    fn local_refresh_runs_once_and_cannot_request_another_run() {
        for repeat in [false, true] {
            let script = if repeat {
                "export function edit(ctx){ctx.dispatch({type:'script.run',fn:'edit'});}"
            } else {
                "export function edit(ctx){ctx.dispatch([{type:'settings.set',key:'focusMinutes',value:'35'},{type:'script.run',fn:'refreshView'}])} export function refreshView(ctx){ctx.computed.view=ctx.settings.focusMinutes;}"
            };
            let doc = json!({"id":"demo","script":{"inline":script}});
            let mut run = enabled();
            run.settings.insert("focusMinutes".into(), "25".into());
            run.js.event("button", "click", None);
            run.begin_js(&env(&doc), &json!({"fn":"edit"})).unwrap();
            if repeat {
                assert!(poll(&mut run, &doc).is_err());
            } else {
                poll(&mut run, &doc).unwrap();
                assert_eq!(run.js.computed["view"], "35");
            }
        }
    }
}
#[cfg(test)]
mod file_pick {
    use super::*;
    fn params(reply: &Value) -> Result<Value> {
        let doc = json!({"id":"demo","script":{"typedEvents":true}});
        let mut run = Runtime {
            host_live: true,
            ..Default::default()
        };
        run.js.event("open", "click", None);
        let env = Env {
            doc: &doc,
            item: &Value::Null,
            value: &Value::Null,
        };
        run.script_parameters(
            &env,
            &json!({"fn":"onFileLoaded","jobResult":reply}),
            Local::now(),
        )
    }
    fn sample() -> Value {
        json!({"type":"file.pick","ok":true,"cancelled":false,"files":[
        {"name":"пример.txt","text":"сырой текст","size":42,"isFolder":false,"extension":".txt"}]})
    }
    #[test]
    fn confirmed_files_reach_only_the_readonly_event() {
        let ctx = params(&sample()).unwrap();
        assert_eq!(ctx["event"]["files"], sample()["files"]);
        assert_eq!(ctx["event"]["drop"], sample()["files"][0]);
        assert_eq!(ctx["allowCopy"], false);
        let source = r#"export function onFileLoaded(ctx){
           const f=ctx.event.files[0]; ctx.state.out=[f.name,ctx.event.drop.text,f.path===undefined,
           Object.isFrozen(ctx.event.files),Object.isFrozen(f),ctx.event.kind,ctx.ui.copy("Нет")];}"#;
        let out =
            worker::run(json!({"function":"onFileLoaded","source":source,"context":ctx})).unwrap();
        assert_eq!(
            out["state"]["out"],
            json!([
                "пример.txt",
                "сырой текст",
                true,
                true,
                true,
                "files",
                false
            ])
        );
    }
    #[test]
    fn rejects_untrusted_paths_and_respects_aggregate_text_budget() {
        for (key, value) in [
            ("name", json!("../example.txt")),
            ("name", json!("C:\\example.txt")),
            ("isFolder", json!(true)),
            ("path", json!("never")),
            ("text", json!("A\0B")),
        ] {
            let mut reply = sample();
            reply["files"][0][key] = value;
            assert!(params(&reply).is_err(), "accepted {key}");
        }
        let mut large = sample();
        large["files"][0]["text"] = "Ж".repeat(48 * 1024).into();
        large["files"][0]["size"] = (96 * 1024).into();
        assert!(params(&large).is_ok());
        large["files"]
            .as_array_mut()
            .unwrap()
            .push(sample()["files"][0].clone());
        assert!(params(&large).is_err());
        large["files"] = json!(vec![sample()["files"][0].clone(); 17]);
        assert!(params(&large).is_err());
    }
    #[test]
    fn folders_expose_their_name_only() {
        let mut fixture = sample();
        fixture["files"][0] =
            json!({"name":"Пример","isFolder":true,"size":0,"extension":"","text":""});
        let context = params(&fixture).unwrap();
        assert_eq!(context["event"]["files"][0], fixture["files"][0]);
        assert_eq!(context["event"]["drop"]["name"], "Пример");
        fixture["files"][0]["size"] = 3.into();
        assert!(params(&fixture).is_err());
    }
    #[test]
    fn non_file_callback_and_cancel_do_not_receive_files() {
        let mut reply = sample();
        reply["type"] = "ai.run".into();
        assert!(!params(&reply).unwrap().to_string().contains("сырой текст"));
        reply["type"] = "file.pick".into();
        reply["cancelled"] = true.into();
        reply["ok"] = false.into();
        assert!(!params(&reply).unwrap().to_string().contains("сырой текст"));
    }
    #[test]
    fn worker_rejects_direct_untrusted_file_metadata() {
        let mut ctx = json!({"event":{"files":[{"name":"a.txt","path":"forbidden"}]}});
        for tag in ["ai.run", "file.pick"] {
            ctx["jobResult"] = json!({"type":tag,"ok":true});
            assert!(worker::run(json!({"function":"onFileLoaded","source":"export function onFileLoaded(ctx){}","context":ctx})).is_err());
        }
    }
}
#[cfg(test)]
mod unicode_limits {
    use super::*;
    #[test]
    fn computed_prompt_has_its_own_limit_and_regular_fields_do_not() {
        for (bucket, key) in [
            ("computed", "aiPrompt"),
            ("computed", "ordinary"),
            ("state", "aiPrompt"),
        ] {
            let mut runtime = Runtime::default();
            let mut result = json!({"state":{},"settings":{},"computed":{},"rows":{},"serial":0});
            let limit = if bucket == "computed" && key == "aiPrompt" {
                65536
            } else {
                16384
            };
            let mut text = "я".repeat(limit - 2);
            text.push('🪴');
            result[bucket][key] = text.clone().into();
            assert!(runtime.accept_js(&json!({}), result.clone()).is_ok());
            text.push('я');
            result[bucket][key] = text.into();
            assert!(runtime.accept_js(&json!({}), result).is_err());
        }
    }
    #[test]
    fn model_job_accepts_a_full_unicode_prompt_and_nothing_larger() {
        let mut action =
            json!({"type":"ai.run","jobKey":"a","onComplete":"done","prompt":"я".repeat(65536)});
        assert!(actions::validate_job(&action, true).is_ok());
        action["prompt"] = "я".repeat(65537).into();
        assert!(actions::validate_job(&action, true).is_err());
    }
}
