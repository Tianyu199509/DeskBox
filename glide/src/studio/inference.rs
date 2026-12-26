//! Session-scoped model jobs. No profile discovery, cloud default or manifest-selected server.
use super::{
    Result,
    graph::{field, key},
    runtime::{Env, Runtime, text},
    worker,
};
use eframe::egui::{self, Ui};
use serde_json::{Value, json};
use std::{
    io::Write,
    net::{Ipv4Addr, SocketAddr, TcpStream},
    sync::{Arc, Mutex, mpsc},
    time::{Duration, Instant},
};

// The last owner of a request shuts down both halves of the socket. The
// worker holds a weak reference so a closed widget cannot keep a job alive.
#[derive(Default)]
struct Connection(Mutex<Option<TcpStream>>);
impl Drop for Connection {
    fn drop(&mut self) {
        if let Some(stream) = self.0.get_mut().unwrap_or_else(|e| e.into_inner()).take() {
            let _ = stream.shutdown(std::net::Shutdown::Both);
        }
    }
}
type Lease = std::sync::Weak<Connection>;
impl Job {
    fn start(&mut self, rx: mpsc::Receiver<Result<String>>) -> Lease {
        let owner = Arc::new(Connection::default());
        let lease = Arc::downgrade(&owner);
        self.connection = Some(owner);
        self.pending = Some(Arc::new(Mutex::new(rx)));
        lease
    }
}
type Reply = Arc<Mutex<mpsc::Receiver<Result<String>>>>;
#[derive(Clone)]
struct Job {
    id: String,
    key: String,
    callback: String,
    prompt: String,
    started: Instant,
    pending: Option<Reply>,
    connection: Option<Arc<Connection>>,
    answer: String,
    model: String,
    result: Option<Value>,
}
#[derive(Clone)]
pub(super) struct Service {
    job: Option<Job>,
    model: String,
    port: u16,
}
impl Default for Service {
    fn default() -> Self {
        Self {
            job: None,
            model: String::new(),
            port: 11434,
        }
    }
}
fn decode(raw: &str) -> Result<String> {
    let body: Value = serde_json::from_str(raw).map_err(|_| "Модель вернула неверный формат.")?;
    body["choices"][0]["message"]["content"]
        .as_str()
        .filter(|s| !s.trim().is_empty() && super::graph::fits_text(s, 16384) && !s.contains('\0'))
        .map(str::to_owned)
        .ok_or_else(|| "Нужен непустой ответ модели до 16 384 знаков.".into())
}
fn send(lease: Lease, port: u16, model: &str, prompt: &str) -> Result<String> {
    if crate::testing() || port < 1024 {
        return Err("Сеть отключена.".into());
    }
    let stopped = "Запрос отменён.";
    if lease.strong_count() == 0 {
        return Err(stopped.into());
    }
    let host = SocketAddr::from((Ipv4Addr::LOCALHOST, port));
    let mut stream = TcpStream::connect_timeout(&host, Duration::from_secs(2))
        .map_err(|_| "Локальная модель недоступна. Проверьте порт.")?;
    let err = "Не удалось связаться с локальной моделью.";
    {
        let owner = lease.upgrade().ok_or(stopped)?;
        let copy = stream.try_clone().map_err(|_| err)?;
        *owner.0.lock().map_err(|_| err)? = Some(copy);
    }
    stream
        .set_write_timeout(Some(Duration::from_secs(4)))
        .map_err(|_| err)?;
    stream
        .set_read_timeout(Some(Duration::from_secs(90)))
        .map_err(|_| err)?;
    let body=json!({"model":model,"messages":[{"role":"user","content":prompt}],"stream":false,"max_tokens":2048}).to_string();
    write!(stream,"POST /v1/chat/completions HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nConnection: close\r\nContent-Type: application/json\r\nContent-Length: {}\r\n\r\n{body}",body.len()).map_err(|_|err)?;
    decode(&super::inputs::local_answer(stream)?)
}
impl Job {
    fn finish(&mut self, answer: Result<String>, cancelled: bool) {
        let ok = answer.is_ok() && !cancelled;
        let (text, error) = match answer {
            Ok(value) => (value, String::new()),
            Err(e) => (String::new(), e),
        };
        let status = if cancelled {
            "cancelled"
        } else if ok {
            "success"
        } else {
            "error"
        };
        self.result = Some(
            json!({"id":self.id,"jobKey":self.key,"type":"ai.run","status":status,
            "ok":ok,"cancelled":cancelled,"error":error,"text":text,"data":Value::Null,
            "timedOut":self.pending.is_some()&&self.started.elapsed()>=Duration::from_secs(120),"durationMs":self.started.elapsed().as_millis()as u64,
            "meta":{"model":self.model}}),
        );
        self.connection = None;
        self.pending = None;
    }
    fn poll(&mut self) {
        if self.result.is_some() {
            return;
        }
        if self.pending.is_some() && self.started.elapsed() >= Duration::from_secs(120) {
            self.finish(Err("Время запроса истекло.".into()), false);
            return;
        }
        if let Some(rx) = &self.pending {
            let outcome = match rx.lock().map(|ch| ch.try_recv()) {
                Ok(Ok(result)) => result,
                Ok(Err(mpsc::TryRecvError::Empty)) => return,
                _ => Err("Обработка прервана".into()),
            };
            self.finish(outcome, false);
        }
    }
}
impl Runtime {
    pub(super) fn inference_action(&mut self, env: &Env<'_>, a: &Value) -> Result<()> {
        if !self.host_live || !self.js.enabled || self.js.preview {
            return Err("Сначала разрешите сценарий рабочего виджета.".into());
        }
        let tag = field(a, "jobKey");
        if !key(tag) {
            return Err("Укажите ключ задания.".into());
        }
        if a["type"] == "job.cancel" {
            let current = self
                .inference
                .job
                .as_mut()
                .filter(|j| j.key == tag && j.result.is_none())
                .ok_or("Нет активного запроса с таким ключом.")?;
            current.finish(Ok(String::new()), true);
            self.state.insert("aiStatus".into(), "cancelled".into());
            return Ok(());
        }
        if self.inference.job.is_some() {
            return Err("Дождитесь завершения текущего задания.".into());
        }
        let prompt = text(&self.resolve(env, &a["prompt"]));
        let callback = field(a, "onComplete");
        if !worker::function_name(callback)
            || prompt.trim().is_empty()
            || !super::graph::fits_text(&prompt, 65536)
            || prompt.contains('\0')
        {
            return Err("Проверьте обработчик и текст задания до 65 536 знаков.".into());
        }
        self.inference.job = Some(Job {
            id: super::external::instance_id(),
            key: tag.into(),
            prompt,
            callback: callback.into(),
            started: Instant::now(),
            pending: None,
            connection: None,
            answer: String::new(),
            result: None,
            model: String::new(),
        });
        self.state.insert("aiStatus".into(), "running".into());
        Ok(())
    }
    pub(super) fn inference_ui(&mut self, ui: &mut Ui, doc: &Value, ready: bool) {
        if !self.js.enabled || !self.host_live {
            if self.inference.job.take().is_some() {
                self.state.insert("aiStatus".into(), "cancelled".into());
            }
            return;
        }
        let svc = &mut self.inference;
        let Some(job) = &mut svc.job else { return };
        job.poll();
        if job.pending.is_some() {
            ui.ctx().request_repaint_after(Duration::from_millis(120));
        }
        if job.result.is_none() {
            ui.group(|ui|{
                ui.strong("Запрос виджета к модели");
                if job.pending.is_none(){
                    ui.weak("Проверьте текст. Модель и порт выбираете вы. Адрес доступен только на этом компьютере.");
                    egui::ScrollArea::vertical().id_salt("job-text").max_height(160.).show(ui,|ui|{
                        ui.add(egui::Label::new(&job.prompt).wrap().selectable(true));
                    });
                    ui.horizontal_wrapped(|ui|{
                        ui.label("127.0.0.1");
                        ui.add(egui::DragValue::new(&mut svc.port).range(1024..=65535));
                        ui.add(egui::TextEdit::singleline(&mut svc.model).hint_text("Модель").char_limit(90).desired_width(126.));
                    });
                    if ui.add_enabled(!crate::testing()&&!svc.model.trim().is_empty(),egui::Button::new("Отправить один раз")).clicked(){
                        let (tx,rx)=mpsc::channel();
                        let (port,model,prompt)=(svc.port,svc.model.clone(),job.prompt.clone());
                        job.model=model.clone();job.started=Instant::now();
                        let lease=job.start(rx);
                        let _=std::thread::Builder::new().name("glide-model".into()).spawn(move||{let _=tx.send(send(lease,port,&model,&prompt));});
                    }
                    ui.collapsing("Вставить ответ вручную",|ui|{
                        ui.add(egui::TextEdit::multiline(&mut job.answer).desired_width(ui.available_width()).char_limit(16384));
                        if ui.add_enabled(!job.answer.trim().is_empty()&&super::graph::fits_text(&job.answer,16384),egui::Button::new("Передать виджету")).clicked(){
                            job.finish(Ok(job.answer.clone()),false);
                        }
                    });
                }else{ui.horizontal(|ui|{ui.spinner();ui.label("Ожидание ответа");});}
                if ui.button("Отменить запрос").clicked(){job.finish(Ok(String::new()),true);}
            });
        }
        if ready && let Some(result) = job.result.take() {
            let cb = job.callback.clone();
            self.state
                .insert("aiStatus".into(), result["status"].clone());
            self.state.insert("aiError".into(), result["error"].clone());
            self.inference.job = None;
            let env = Env {
                doc,
                item: &Value::Null,
                value: &Value::Null,
            };
            if let Err(e) = self.begin_js(&env, &json!({"fn":cb,"jobResult":result})) {
                self.error = e;
            }
        }
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn model_reply_extracts_text_only_and_rejects_tools_and_oversize() {
        assert_eq!(
            decode(r#"{"choices":[{"message":{"content":"Ответ"}}]}"#).unwrap(),
            "Ответ"
        );
        for row in [
            json!({}),
            json!({"choices":[{"message":{"tool_calls":[]}}]}),
            json!({"choices":[{"message":{"content":"x".repeat(16385)}}]}),
        ] {
            assert!(decode(&row.to_string()).is_err());
        }
    }

    #[test]
    fn request_lifetime_ends_when_the_last_runtime_releases_it() {
        let mut r = Runtime {
            host_live: true,
            ..Default::default()
        };
        r.js.enabled = true;
        let doc = json!({});
        let env = Env {
            doc: &doc,
            item: &Value::Null,
            value: &Value::Null,
        };
        let prompt = "я".repeat(12000);
        r.inference_action(
            &env,
            &json!({"type":"ai.run","jobKey":"summary","onComplete":"done","prompt":prompt}),
        )
        .unwrap();
        let (_, rx) = mpsc::channel();
        let weak = r.inference.job.as_mut().unwrap().start(rx);
        let copy = r.clone();
        assert!(weak.upgrade().is_some());
        r.inference_action(&env, &json!({"type":"job.cancel","jobKey":"summary"}))
            .unwrap();
        assert!(weak.upgrade().is_some()); // transactional copy is still active
        drop(copy);
        assert!(weak.upgrade().is_none());
        assert_eq!(r.inference.job.unwrap().result.unwrap()["cancelled"], true);
    }
}
