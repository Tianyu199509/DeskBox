//! Bounded, newline-delimited MCP stdio. External clients can only stage drafts.
//! No local API listener, shell execution, clipboard, ambient credential or profile access.
use crate::studio;
use eframe::egui::Ui;
use serde_json::{Value, json};
use std::{
    fs,
    io::{self, BufRead, Read, Write},
    path::{Path, PathBuf},
    time::{Duration, Instant},
};
const MAX: u64 = 2 * 1024 * 1024;
fn catalog() -> Value {
    let spec = json!({"type":"object","additionalProperties":false,"required":["manifestJson"],"properties":{"manifestJson":{"type":"string","maxLength":MAX}}});
    json!({"tools":[
        {"name":"glide_get_widget_spec","description":"Local Glide Rust widget schema","inputSchema":{"type":"object","properties":{}}},
        {"name":"glide_validate_manifest","description":"Validate declarative widget JSON offline","inputSchema":spec},
        {"name":"glide_stage_widget","description":"Send a draft to Studio for human review. Never applies it.","inputSchema":spec}
    ]})
}
fn call(profile: &Path, p: &Value) -> Result<String, String> {
    let name = p["name"].as_str().unwrap_or_default();
    if name == "glide_get_widget_spec" || name == "deskbox_get_widget_spec" {
        return Ok(r#"schemaVersion 1. No scripts, commands or network. Example {"schemaVersion":1,"id":"local.hello","name":"Привет","root":"a","elements":{"a":{"type":"Text","text":"Здравствуйте"}}}"#.into());
    }
    let args = &p["arguments"];
    if args["commit"] == true {
        return Err("Примените виджет в окне студии".into());
    }
    let doc = args["manifestJson"]
        .as_str()
        .ok_or("Нужно поле manifestJson")?;
    studio::validate(doc)?;
    match name {
        "glide_validate_manifest" | "deskbox_validate_manifest" => {
            Ok("Манифест прошёл проверку".into())
        }
        "glide_stage_widget" | "deskbox_upsert_widget" => {
            let dir = profile.join("inbox");
            fs::create_dir_all(&dir).map_err(|e| e.to_string())?;
            if dir.read_dir().map_err(|e| e.to_string())?.take(32).count() >= 32 {
                return Err("Очередь предложений заполнена".into());
            }
            let mut temp = tempfile::Builder::new()
                .prefix("draft-")
                .tempfile_in(&dir)
                .map_err(|e| e.to_string())?;
            temp.write_all(doc.as_bytes()).map_err(|e| e.to_string())?;
            temp.as_file().sync_all().map_err(|e| e.to_string())?;
            let stage = temp.path().with_extension("json");
            temp.persist_noclobber(&stage).map_err(|e| e.to_string())?;
            Ok(format!(
                "Черновик {} ожидает просмотра в Glide Rust",
                stage.file_stem().unwrap().to_string_lossy()
            ))
        }
        _ => Err("Неизвестный инструмент".into()),
    }
}
fn rpc(profile: &Path, request: &Value) -> Option<Value> {
    let id = request.get("id")?;
    let result = match request["method"].as_str()? {
        "initialize" => {
            json!({"protocolVersion":"2025-06-18","capabilities":{"tools":{}},"serverInfo":{"name":"glide-rust","version":env!("CARGO_PKG_VERSION")}})
        }
        "ping" => json!({}),
        "tools/list" => catalog(),
        "resources/list" => json!({"resources":[]}),
        "prompts/list" => json!({"prompts":[]}),
        "tools/call" => {
            let result = call(profile, &request["params"]);
            json!({"isError":result.is_err(),"content":[{"type":"text","text":result.unwrap_or_else(|e|e)}]})
        }
        _ => {
            return Some(
                json!({"jsonrpc":"2.0","id":id,"error":{"code":-32601,"message":"Method not found"}}),
            );
        }
    };
    Some(json!({"jsonrpc":"2.0","id":id,"result":result}))
}
pub fn serve(profile: &Path) {
    let mut input = io::stdin().lock();
    let mut out = io::stdout().lock();
    loop {
        let mut line = vec![];
        let Ok(n) = input.by_ref().take(MAX * 3).read_until(b'\n', &mut line) else {
            break;
        };
        if n == 0 || n as u64 >= MAX * 3 {
            break;
        }
        let result = match serde_json::from_slice::<Value>(&line) {
            Ok(request) => rpc(profile, &request),
            Err(_) => Some(
                json!({"jsonrpc":"2.0","id":null,"error":{"code":-32700,"message":"Parse error"}}),
            ),
        };
        if let Some(r) = result
            && writeln!(out, "{r}").and_then(|_| out.flush()).is_err()
        {
            break;
        }
    }
}
#[derive(Default)]
pub struct Inbox {
    next: Option<Instant>,
    draft: Option<(PathBuf, String)>,
    status: String,
}
impl Inbox {
    pub fn pending(&self) -> bool {
        self.draft.is_some()
    }
    pub fn poll(&mut self, profile: &Path) {
        if self.pending() || self.next.is_some_and(|next| next > Instant::now()) {
            return;
        }
        self.next = Some(Instant::now() + Duration::from_secs(3));
        let Ok(files) = profile.join("inbox").read_dir() else {
            return;
        };
        for e in files.flatten().take(32) {
            let path = e.path();
            if path.extension().is_some_and(|x| x == "json")
                && e.file_type().is_ok_and(|k| k.is_file())
                && e.metadata().is_ok_and(|m| m.len() <= MAX)
                && let Ok(doc) = fs::read_to_string(&path)
                && studio::validate(&doc).is_ok()
            {
                self.draft = Some((path, doc));
                break;
            }
        }
    }
    pub fn ui(&mut self, ui: &mut Ui) -> Option<String> {
        if !self.status.is_empty() {
            ui.weak(&self.status);
        }
        let (path, doc) = self.draft.as_ref()?;
        let (mut open, mut dismiss) = (false, false);
        ui.horizontal_wrapped(|ui| {
            ui.label("Предложение от внешнего редактора");
            open = ui.button("Предпросмотр").clicked();
            dismiss = ui.button("Отложить").clicked();
        });
        if open || dismiss {
            let dir = path.parent()?.parent()?.join("review");
            let dest = dir.join(path.file_name()?);
            if dest.exists()
                || fs::create_dir_all(dir)
                    .and_then(|_| fs::rename(path, &dest))
                    .is_err()
            {
                self.status = "Не удалось переместить черновик в папку review".into();
                return None;
            }
            self.status = "Копия черновика сохранена в папке review".into();
            let result = open.then(|| doc.clone());
            self.draft = None;
            return result;
        }
        None
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn staged_only() {
        let dir = tempfile::tempdir().unwrap();
        let doc = json!({"schemaVersion":1,"id":"hello","name":"Тест","root":"a","elements":{"a":{"type":"Text","text":"Тест"}}});
        let mut args = json!({"name":"glide_stage_widget","arguments":{"manifestJson":doc.to_string(),"commit":true}});
        assert!(call(dir.path(), &args).is_err());
        args["arguments"]["commit"] = false.into();
        call(dir.path(), &args).unwrap();
        let mut inbox = Inbox::default();
        inbox.poll(dir.path());
        assert!(inbox.pending());
        assert!(!dir.path().join("layout.json").exists());
        assert!(rpc(dir.path(), &json!({"method":"notifications/initialized"})).is_none());
    }
}
