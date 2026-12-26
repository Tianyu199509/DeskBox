//! Interactive, one-request approval. No requests or replies are logged or left on disk.
use super::*;
use crate::instances::Instance;
use crate::{extras::Extras, local_pipe::Pipe};
use std::collections::BTreeMap;
use std::sync::{
    Arc,
    atomic::{AtomicBool, Ordering},
    mpsc::{self, Receiver, SyncSender},
};

const ROLE: &str = "mcp";
const TTL: Duration = Duration::from_secs(120);
type Response = Result<String, String>;

fn selection(
    op: &str,
    args: &Value,
    copies: &[Instance],
) -> Result<(String, Option<Value>), String> {
    let mut lists = vec![json!({"widgetId":"main","name":"Задачи"})];
    lists.extend(
        copies
            .iter()
            .filter(|c| c.pin.tool == crate::widgets::Tool::Tasks)
            .map(|c| json!({"widgetId":format!("copy-{}",c.id),"name":c.label})),
    );
    let mut keys = Vec::new();
    let mut visit = |op: &str, args: &Value| {
        if op.starts_with("todo.") || op == "todo_note.link" || args["kind"] == "todo" {
            keys.push(args["widgetId"].as_str().unwrap_or_default().to_owned());
        }
    };
    if op == "todo_note.batch" {
        for action in args["operations"].as_array().into_iter().flatten() {
            visit(
                action["op"].as_str().unwrap_or_default(),
                &action["arguments"],
            );
        }
    } else {
        visit(op, args);
    }
    if lists.len() > 1 && keys.iter().any(String::is_empty) {
        if op == "todo.list" {
            return Ok(("lists".into(), Some(json!({"lists":lists}))));
        }
        return Err("Укажите widgetId списка задач".into());
    }
    keys.retain(|k| !k.is_empty());
    let key = keys.first().map_or("main", String::as_str);
    if keys.iter().any(|k| k != key) {
        return Err("Укажите один список на пакет".into());
    }
    if lists.iter().all(|v| v["widgetId"] != key) {
        return Err("Список больше недоступен".into());
    }
    Ok((key.to_owned(), None))
}
fn copy_data<'a>(key: &str, copies: &'a mut [Instance]) -> Result<&'a mut Extras, String> {
    let id = key
        .strip_prefix("copy-")
        .and_then(|s| s.parse::<u64>().ok())
        .ok_or("Проверьте widgetId")?;
    copies
        .iter_mut()
        .find(|c| c.id == id)
        .and_then(Instance::task_data)
        .ok_or_else(|| "Список недоступен".into())
}
fn snapshot(main: &Extras, key: &str, copies: &mut [Instance]) -> Result<Value, String> {
    let mut value = main.journal_snapshot()?;
    if key != "main" {
        value["tasks"] = copy_data(key, copies)?.journal_snapshot()?["tasks"].take();
    }
    Ok(value)
}
fn commit(
    main: &mut Extras,
    key: &str,
    copies: &mut [Instance],
    plan: &personal::Plan,
) -> Result<(), String> {
    if snapshot(main, key, copies)? != plan.before {
        return Err("Журнал изменился во время просмотра. Повторите запрос".into());
    }
    if plan.journal == plan.before {
        return Ok(());
    }
    if key == "main" {
        return main.apply_journal(&plan.journal);
    }
    let other = copy_data(key, copies)?;
    let mut a = main.journal_snapshot()?;
    let mut b = other.journal_snapshot()?;
    a["notes"] = plan.journal["notes"].clone();
    a["selected"] = plan.journal["selected"].clone();
    b["tasks"] = plan.journal["tasks"].clone();
    crate::extras::validate_snapshot(&a)?;
    crate::extras::validate_snapshot(&b)?;
    if plan.journal["notes"] != plan.before["notes"] {
        main.apply_journal(&a)?;
    }
    if plan.journal["tasks"] != plan.before["tasks"] {
        other.apply_journal(&b)?;
    }
    Ok(())
}
fn change_list_label(value: &mut Value, key: &str) {
    match value {
        Value::Object(o) => {
            if o.get("widgetId").is_some_and(|v| v == "main") {
                o.insert("widgetId".into(), key.into());
            }
            for v in o.values_mut() {
                change_list_label(v, key);
            }
        }
        Value::Array(a) => {
            for v in a {
                change_list_label(v, key);
            }
        }
        _ => {}
    }
}
struct Request {
    op: String,
    args: Value,
    reply: SyncSender<Response>,
    live: Arc<AtomicBool>,
    until: Instant,
    summary: String,
    target: String,
    lists: Option<Value>,
    plan: Option<personal::Plan>,
}
impl Request {
    fn active(&self) -> bool {
        self.live.load(Ordering::Acquire) && Instant::now() < self.until
    }
    fn apply(
        &mut self,
        tools: &mut Extras,
        studio: &mut studio::Studio,
        trash: &mut BTreeMap<String, personal::Trash>,
        copies: &mut [Instance],
    ) -> Response {
        if !self.active() {
            return Err("Редактор отключён или истекло время ожидания".into());
        }
        if personal::OPS.contains(&self.op.as_str())
            && selection(&self.op, &self.args, copies)? != (self.target.clone(), self.lists.clone())
        {
            return Err("Изменился выбранный список".into());
        }
        if let Some(lists) = self.lists.take() {
            return Ok(lists.to_string());
        }
        if let Some(plan) = self.plan.take() {
            commit(tools, &self.target, copies, &plan)?;
            if let Some((index, topmost)) = plan.open {
                tools.open_journal_note(index, topmost)?;
            }
            trash.insert(self.target.clone(), plan.trash);
            return Ok(plan.result.to_string());
        }
        studio.external(&self.op, &self.args)
    }
}

pub(super) fn send(scope: &Path, op: &str, args: &Value) -> Response {
    let mut pipe = Pipe::connect(scope, ROLE)
        .map_err(|_| "Включите доступ MCP в студии Glide Rust. Канал может быть занят.")?;
    let body = serde_json::to_vec(&json!({"op":op,"args":args})).map_err(|_| "Неверный запрос")?;
    pipe.send(&body).map_err(|_| "Не удалось передать запрос")?;
    let response = pipe
        .receive(TTL + Duration::from_secs(10))
        .map_err(|_| "Нет ответа студии. Проверьте состояние в приложении.")?;
    let _ = pipe.send(&[]);
    serde_json::from_slice(&response).map_err(|_| "Неверный ответ студии")?
}
fn summary(args: &Value) -> String {
    fn redact(v: &mut Value) {
        match v {
            Value::Array(items) => {
                for item in items {
                    redact(item);
                }
            }
            Value::Object(map) => {
                for (key, item) in map {
                    if key.ends_with("Base64") {
                        *item = format!("вложение, {} символов", item.as_str().map_or(0, str::len))
                            .into();
                    } else {
                        redact(item);
                    }
                }
            }
            _ => {}
        }
    }
    let mut visible = args.clone();
    redact(&mut visible);
    let text = serde_json::to_string_pretty(&visible).unwrap_or_default();
    if text.len() <= 24000 {
        text
    } else {
        format!(
            "{} …\nСокращённый текст. Полный запрос занимает {} байт.",
            text.chars().take(8000).collect::<String>(),
            text.len()
        )
    }
}
fn handle(mut pipe: Pipe, tx: SyncSender<Request>) {
    let Ok(bytes) = pipe.receive(Duration::from_secs(10)) else {
        return;
    };
    let Ok(req) = serde_json::from_slice::<Value>(&bytes) else {
        return;
    };
    let Some(op) = req["op"].as_str() else { return };
    let args = &req["args"];
    let (reply, rx) = mpsc::sync_channel(1);
    let until = Instant::now() + TTL;
    let live = Arc::new(AtomicBool::new(true));
    let item = Request {
        op: op.to_owned(),
        args: args.clone(),
        reply,
        live: live.clone(),
        until,
        summary: summary(args),
        target: String::new(),
        lists: None,
        plan: None,
    };
    if tx.send(item).is_err() {
        return;
    }
    let result = loop {
        if Instant::now() >= until || pipe.available().is_err() {
            break Err("Запрос утратил силу".into());
        }
        match rx.recv_timeout(Duration::from_millis(100)) {
            Ok(out) => break out,
            Err(mpsc::RecvTimeoutError::Disconnected) => break Err("Запрос отменён".into()),
            _ => {}
        }
    };
    live.store(false, Ordering::Release);
    if let Ok(data) = serde_json::to_vec(&result)
        && pipe.send(&data).is_ok()
    {
        let _ = pipe.receive(Duration::from_secs(3));
    }
}

#[derive(Default)]
pub(super) struct Desk {
    enabled: bool,
    server: Option<Pipe>,
    waiting: Option<Receiver<Request>>,
    request: Option<Request>,
    trash: BTreeMap<String, personal::Trash>,
    message: String,
}
impl Desk {
    pub fn pending(&self) -> bool {
        self.request.as_ref().is_some_and(Request::active)
    }
    pub fn poll(&mut self, scope: &Path) {
        for bin in self.trash.values_mut() {
            bin.clear_expired();
        }
        if !self.enabled {
            return;
        }
        if self.request.as_ref().is_some_and(|r| !r.active()) {
            self.request = None;
            self.message = "Запрос устарел".into();
        }
        if self.request.is_some() {
            return;
        }
        if let Some(rx) = &self.waiting {
            match rx.try_recv() {
                Ok(r) => self.request = Some(r),
                Err(mpsc::TryRecvError::Empty) => return,
                Err(_) => {}
            }
            self.waiting = None;
            return;
        }
        if self.server.is_none() {
            match Pipe::bind(scope, ROLE) {
                Ok(pipe) => self.server = Some(pipe),
                Err(err) if matches!(err.raw_os_error(), Some(5 | 231)) => return,
                Err(_) => {
                    self.message = "Канал недоступен".into();
                    self.enabled = false;
                    return;
                }
            }
        }
        if let Some(pipe) = &self.server {
            match pipe.accepted() {
                Ok(true) => {
                    if let Some(pipe) = self.server.take() {
                        let (tx, rx) = mpsc::sync_channel(1);
                        self.waiting = Some(rx);
                        std::thread::spawn(move || handle(pipe, tx));
                    }
                }
                Err(_) => self.server = None,
                _ => {}
            }
        }
    }
    fn prepare(&mut self, tools: &Extras, copies: &mut [Instance]) -> Result<(), String> {
        if let Some(r) = &mut self.request
            && personal::OPS.contains(&r.op.as_str())
            && r.plan.is_none()
        {
            personal::validate(&r.op, &r.args)?;
            if r.target.is_empty() {
                (r.target, r.lists) = selection(&r.op, &r.args, copies)?;
            }
            if r.lists.is_none() {
                let mut plan = personal::Plan::prepare(
                    &r.op,
                    &r.args,
                    snapshot(tools, &r.target, copies)?,
                    self.trash.entry(r.target.clone()).or_default(),
                )?;
                change_list_label(&mut plan.result, &r.target);
                r.plan = Some(plan);
            }
        }
        Ok(())
    }
    fn answer(
        &mut self,
        yes: bool,
        tools: &mut Extras,
        studio: &mut studio::Studio,
        copies: &mut [Instance],
    ) {
        if let Some(mut r) = self.request.take() {
            let result = if yes {
                r.apply(tools, studio, &mut self.trash, copies)
            } else {
                Err("Запрос отклонён".into())
            };
            self.message = match &result {
                Ok(_) => "Отправлен разовый ответ".into(),
                Err(msg) => msg.clone(),
            };
            let _ = r.reply.try_send(result);
        }
    }
    pub fn ui(
        &mut self,
        ui: &mut Ui,
        tools: &mut Extras,
        studio: &mut studio::Studio,
        copies: &mut [Instance],
    ) {
        ui.horizontal_wrapped(|ui|{
            if ui.checkbox(&mut self.enabled,"MCP до выхода").on_hover_text("Разрешить запросы из редактора. Каждая операция с журналом и библиотекой требует отдельного подтверждения.").changed(){
                self.message.clear();
                if !self.enabled{self.answer(false,tools,studio,copies);self.server=None;self.waiting=None;}
            }
            if self.enabled && self.server.is_some(){ui.weak("Ожидание запроса");}
            if !self.message.is_empty(){ui.weak(&self.message);}
        });
        if let Err(msg) = self.prepare(tools, copies) {
            if let Some(r) = self.request.take() {
                let _ = r.reply.try_send(Err(msg.clone()));
            }
            self.message = msg;
        }
        if let Some(r) = &self.request {
            let mut choice = None;
            let title = match r.op.as_str() {
                "list_widgets" => "Показать библиотеку виджетов",
                "get_studio_context" => "Передать контекст студии",
                "capture_widget_preview" => "Передать снимок виджета",
                "push_widget_data" => "Обновить данные виджета",
                "upsert_widget" => "Применить черновик к библиотеке",
                "test_widget" => "Проверить копию виджета",
                op => personal::title(op),
            };
            ui.group(|ui|{
                ui.strong(format!("Запрос редактора · {title}"));
                ui.label("Проверьте параметры. Записи или содержимое виджетов могут стать доступны внешнему клиенту.");
                eframe::egui::ScrollArea::vertical().max_height(158.).id_salt("mcp-approval").show(ui,|ui|{
                    ui.monospace(&r.summary);
                    if let Some(lists)=&r.lists{ui.monospace(summary(lists));}
                    if let Some(plan)=&r.plan{
                        ui.strong(if plan.before!=plan.journal{"Изменит журнал и передаст результат"}else{"Ответ редактору"});
                        ui.monospace(summary(&plan.result));
                    }
                });
                ui.horizontal(|ui|{
                    if ui.button("Отклонить").clicked(){choice=Some(false);}
                    if ui.add_enabled(r.active(),eframe::egui::Button::new("Разрешить один раз")).clicked(){choice=Some(true);}
                    ui.weak(format!("{} с",r.until.saturating_duration_since(Instant::now()).as_secs()));
                });
            });
            if let Some(yes) = choice {
                self.answer(yes, tools, studio, copies);
            }
        }
    }
}

#[test]
fn live_transport_rejects_disconnect_and_detects_concurrent_edit() {
    let dir = tempfile::tempdir().unwrap();
    let scope = dir.path();
    let mut desk = Desk::default();
    let mut tools = Extras::default();
    let mut studio = studio::Studio::default();
    let mut copies = Instance::read(
        &json!([{"id":5,"pin":crate::widgets::Pin::new(crate::widgets::Tool::Tasks,0),"shown":true,"data":{}}]),
        &scope.join("layout.json"),
    );
    let op = "todo.add";
    let args = json!({"text":"Запись","widgetId":"copy-5"});
    assert!(send(scope, op, &args).is_err());
    assert!(selection("todo.add", &json!({}), &copies).is_err());
    assert_eq!(
        selection("todo.list", &json!({}), &copies)
            .unwrap()
            .1
            .unwrap()["lists"]
            .as_array()
            .unwrap()
            .len(),
        2
    );
    desk.enabled = true;
    let wait = |desk: &mut Desk, listener: bool| {
        let until = Instant::now() + Duration::from_secs(5);
        while Instant::now() < until {
            desk.poll(scope);
            if if listener {
                desk.server.is_some()
            } else {
                desk.pending()
            } {
                return;
            }
            std::thread::sleep(Duration::from_millis(10));
        }
        panic!("pipe timed out")
    };
    wait(&mut desk, true);
    let mut client = Pipe::connect(scope, ROLE).unwrap();
    client
        .send(json!({"op":op,"args":args}).to_string().as_bytes())
        .unwrap();
    wait(&mut desk, false);
    desk.prepare(&tools, &mut copies).unwrap();
    drop(client);
    let end = Instant::now() + Duration::from_secs(3);
    while desk.pending() && Instant::now() < end {
        std::thread::sleep(Duration::from_millis(10));
    }
    assert!(!desk.pending());
    desk.answer(true, &mut tools, &mut studio, &mut copies);
    for mode in 0..3 {
        wait(&mut desk, true);
        let path = scope.to_owned();
        let p = json!({"name":"deskbox_todo_add","arguments":args});
        let client = std::thread::spawn(move || call(&path, &p));
        wait(&mut desk, false);
        desk.prepare(&tools, &mut copies).unwrap();
        if mode == 1 {
            tools
                .quick_add(crate::extras::Kind::Notes, "Текст")
                .unwrap();
        }
        desk.answer(mode != 0, &mut tools, &mut studio, &mut copies);
        let response = client.join().unwrap();
        assert_eq!(response.is_ok(), mode == 2);
        assert_eq!(
            copies[0].save()["data"]["tasks"].as_array().unwrap().len(),
            usize::from(mode == 2)
        );
    }
    assert_eq!(tools.value()["tasks"], json!([]));
}
