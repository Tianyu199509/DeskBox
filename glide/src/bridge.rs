//! Bounded MCP stdio with offline drafts and per-request approval for live data.
//! Live requests pass through a same-user, same-executable local pipe.
use crate::studio;
#[path = "studio/consent.rs"]
mod consent;
#[cfg(test)]
mod contract_tests;
#[path = "studio/personal.rs"]
mod personal;
use eframe::egui::Ui;
use serde_json::{Value, json};
use std::{
    fs,
    io::{self, BufRead, Read, Write},
    path::{Path, PathBuf},
    time::{Duration, Instant},
};
const MAX: u64 = 2 * 1024 * 1024;
pub fn js_worker() {
    studio::worker_entry();
}
pub fn cli(profile: &Path) {
    let args: Vec<String> = std::env::args_os()
        .skip(2)
        .map(|s| s.to_string_lossy().into_owned())
        .collect();
    match cli_call(profile, &args) {
        Ok(output) => println!("{output}"),
        Err(e) => {
            eprintln!("{e}");
            std::process::exit(2);
        }
    }
}
fn cli_call(profile: &Path, args: &[String]) -> Result<String, String> {
    let kind = args.first().map_or("help", String::as_str);
    let name=match kind{
        "spec"=>return studio::specification(args.get(1).map(String::as_str)),
        "schema"=>return Ok(studio::schema().to_string()),
        "capabilities"=>return Ok(studio::capabilities(&json!({"query":args.get(1)})).to_string()),
        "list"=>return call(profile,&json!({"name":"glide_list_widgets"})),
        "diagnose"=>"glide_diagnose_widget",
        "preview"=>"glide_capture_widget_preview",
        "export"=>"glide_export_widget",
        "selftest" if crate::testing()=>return studio::worker_selftest(),
        "tools"=>return Ok(catalog().to_string()),
        "validate"=>"glide_validate_manifest",
        "stage"=>"glide_stage_widget",
        "test"=>"glide_test_widget",
        "help"|"--help"=>return Ok("Glide Rust --studio spec [templateId] | schema | capabilities [query] | tools | list | diagnose <file> | validate <file> | test <file> [steps.json] | preview <file> <out.png> | export <file> <out.dbxwidget> | stage <file>".into()),
        _=>return Err("Неизвестная команда студии".into())
    };
    let path = Path::new(args.get(1).ok_or("Укажите .json или .dbxwidget")?);
    let doc = studio::load_source(path)?;
    let mut arguments = json!({"manifestJson":doc});
    if kind == "test"
        && let Some(path) = args.get(2)
    {
        let steps: Value = serde_json::from_str(&studio::load_source(Path::new(path))?)
            .map_err(|_| "Проверьте JSON шагов")?;
        arguments["steps"] = steps.get("steps").cloned().unwrap_or(steps);
    }
    let reply = call(profile, &json!({"name":name,"arguments":arguments}))?;
    if matches!(kind, "preview" | "export") {
        use base64::{Engine, engine::general_purpose::STANDARD};
        let target = Path::new(args.get(2).ok_or("Укажите новый выходной файл")?);
        let (ext, key) = if kind == "preview" {
            ("png", "data")
        } else {
            ("dbxwidget", "base64")
        };
        if !target
            .extension()
            .is_some_and(|e| e.eq_ignore_ascii_case(ext))
        {
            return Err(format!("Нужно расширение .{ext}"));
        }
        let result: Value = serde_json::from_str(&reply).map_err(|e| e.to_string())?;
        let bytes = STANDARD
            .decode(result[key].as_str().ok_or("Нет данных экспорта")?)
            .map_err(|e| e.to_string())?;
        let mut file = fs::File::create_new(target).map_err(|e| e.to_string())?;
        file.write_all(&bytes)
            .and_then(|_| file.sync_all())
            .map_err(|e| e.to_string())?;
        return Ok(json!({"written":bytes.len(),"format":ext}).to_string());
    }
    Ok(reply)
}
fn catalog() -> Value {
    let common = json!({"includeSchema":{"type":"boolean"},"detail":{"enum":studio::MODES},"request":{"type":"string","maxLength":4096},"editing":{"type":"boolean"},"category":{"type":"string"},"capabilityId":{"enum":studio::capability_ids().collect::<Vec<_>>()},"includeFullReference":{"type":"boolean"},"manifestJson":{"type":"string","maxLength":MAX},"logicJs":{"type":"string","maxLength":131072},
        "templateId":{"type":"string"},"stageId":{"type":"string"},"baseStageId":{"type":"string"},
        "width":{"type":"integer","minimum":180,"maximum":1024},"height":{"type":"integer","minimum":180,"maximum":1024},
        "theme":{"enum":["dark","light"]},"query":{"type":"string"},"name":{"type":"string"},"id":{"type":"string"},
        "upsertElements":{"type":"object"},"patchRoot":{"type":"object"},"state":{"type":"object"},
        "steps":{"type":"array","maxItems":80,"items":{"type":"object"}},"format":{"enum":["json","dbxwidget"]}});
    let spec = "manifestJson logicJs templateId stageId";
    let tools=[
        ("glide_get_widget_spec","Read offline guides, browse local templates (detail=market) or get a plan and suggested draft checks","templateId detail request editing width height category query includeSchema"),
        ("glide_get_capability_spec","Find supported elements, formulas, actions and local sources","query capabilityId includeFullReference"),
        ("glide_get_widget_schema","Read the JSON Schema for this version",""),
        ("glide_get_studio_context","Inspect a supplied draft or the anonymous queue count. No live profile.",spec),
        ("glide_list_widgets","List pending proposals only, without live desktop state",""),
        ("glide_validate_manifest","Validate JSON and its flat element graph offline",spec),
        ("glide_diagnose_widget","Inspect the compiled graph, warnings and measured egui layout","manifestJson logicJs templateId stageId width height theme"),
        ("glide_create_from_template","Build a new draft from a template and stage it for review","templateId name id state"),
        ("glide_stage_widget","Stage a new proposal or revised copy. No automatic commit.","manifestJson logicJs templateId baseStageId patchRoot upsertElements name id"),
        ("glide_test_widget","Run isolated declarative clicks, inputs, reloads and assertions. No scripts.","manifestJson logicJs templateId stageId steps width height theme"),
        ("glide_capture_widget_preview","Render an in-memory PNG, without a desktop screenshot or scripts.","manifestJson logicJs templateId stageId width height theme"),
        ("glide_push_widget_data","Stage an independent copy with changed initial fields. No live writes.","manifestJson templateId stageId state"),
        ("glide_export_widget","Return a sanitized declaration as base64 JSON or dbxwidget, no live data.","manifestJson logicJs templateId stageId format"),
    ].map(|(name,description,fields)|{
        let mut properties=serde_json::Map::new();
        for field in fields.split_whitespace(){properties.insert(field.to_owned(),common[field].clone());}
        json!({"name":name,"description":description,"inputSchema":{"type":"object","additionalProperties":false,"properties":properties}})
    });
    let mut tools = tools.to_vec();
    let live = json!({"widgetId":{"type":"string"},"live":{"type":"boolean"},"includeManifest":{"type":"boolean"},"confirmDataLoss":{"type":"boolean"},"commit":{"type":"boolean"},"collection":{"type":"string"},"mode":{"enum":["append","prepend","replace","upsert","clear"]},"items":{"type":"array","items":{"type":"object"},"maxItems":500}});
    let mut upsert = tools
        .iter()
        .find(|t| t["name"] == "glide_stage_widget")
        .unwrap()
        .clone();
    upsert["name"] = "glide_upsert_widget".into();
    upsert["description"] =
        "Stage a new widget or commit a stageId with interactive consent. Never starts scripts."
            .into();
    tools.push(upsert);
    for tool in &mut tools {
        let additions = match tool["name"].as_str().unwrap_or_default() {
            "glide_upsert_widget" => "widgetId commit confirmDataLoss stageId",
            "glide_list_widgets" | "glide_get_studio_context" => "live widgetId includeManifest",
            "glide_capture_widget_preview" | "glide_test_widget" => "widgetId",
            "glide_push_widget_data" => "widgetId collection mode items",
            _ => continue,
        };
        if tool["name"] != "glide_upsert_widget" {
            tool["description"] = format!(
                "{} Specify widgetId or live=true (where supported) to request interactive access.",
                tool["description"].as_str().unwrap_or_default()
            )
            .into();
        }
        for k in additions.split_whitespace() {
            tool["inputSchema"]["properties"][k] = live.get(k).unwrap_or(&common[k]).clone();
        }
    }
    tools.extend(personal::tools());
    json!({"tools":tools})
}

fn plain_directory(path: &Path) -> bool {
    use std::os::windows::fs::MetadataExt;
    path.symlink_metadata()
        .is_ok_and(|meta| meta.is_dir() && meta.file_attributes() & 0x400 == 0)
}
fn stage_path(profile: &Path, id: &str) -> Result<PathBuf, String> {
    use std::os::windows::fs::MetadataExt;
    if !id.starts_with("draft-")
        || id.len() > 64
        || !id
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || b == b'-' || b == b'_')
    {
        return Err("Проверьте номер черновика".into());
    }
    let dir = profile.join("inbox");
    if !plain_directory(profile) || !plain_directory(&dir) {
        return Err("Очередь недоступна".into());
    }
    let file = dir.join(format!("{id}.json"));
    if !file
        .symlink_metadata()
        .is_ok_and(|m| m.is_file() && m.len() <= MAX && m.file_attributes() & 0x400 == 0)
    {
        return Err("Черновик недоступен".into());
    }
    Ok(file)
}
fn pending(profile: &Path) -> Vec<String> {
    if !plain_directory(profile) || !plain_directory(&profile.join("inbox")) {
        return Vec::new();
    }
    let Ok(items) = profile.join("inbox").read_dir() else {
        return Vec::new();
    };
    let mut ids = items
        .flatten()
        .take(32)
        .filter_map(|entry| {
            let id = entry
                .file_name()
                .to_str()?
                .strip_suffix(".json")?
                .to_owned();
            stage_path(profile, &id).ok()?;
            Some(id)
        })
        .collect::<Vec<_>>();
    ids.sort();
    ids
}
fn source(profile: &Path, args: &Value) -> Result<String, String> {
    let kinds = ["manifestJson", "templateId", "stageId", "baseStageId"];
    if kinds.iter().filter(|k| args.get(**k).is_some()).count() != 1 {
        return Err(
            "Укажите один источник — manifestJson, templateId, stageId или baseStageId".into(),
        );
    }
    let raw = if let Some(id) = args["templateId"].as_str() {
        studio::specification(Some(id))?
    } else if let Some(id) = args["stageId"]
        .as_str()
        .or_else(|| args["baseStageId"].as_str())
    {
        let doc =
            studio::load_source(&stage_path(profile, id)?).map_err(|_| "Черновик недоступен")?;
        studio::validate(&doc).map_err(|_| "Повреждённый черновик")?;
        doc
    } else {
        args["manifestJson"]
            .as_str()
            .ok_or("Нужен текст манифеста")?
            .to_owned()
    };
    if let Some(js) = args["logicJs"].as_str() {
        studio::with_script(&raw, js)
    } else {
        Ok(raw)
    }
}

fn call(profile: &Path, p: &Value) -> Result<String, String> {
    let name = p["name"].as_str().unwrap_or_default();
    let kind = name
        .strip_prefix("glide_")
        .or_else(|| name.strip_prefix("deskbox_"))
        .ok_or("Неизвестный инструмент")?;
    let empty = json!({});
    let args = p.get("arguments").unwrap_or(&empty);
    if let Some(op) = personal::kind(kind) {
        personal::validate(op, args)?;
        return consent::send(profile, op, args);
    }
    let tool_name = format!("glide_{kind}");
    let tools = catalog();
    let allowed = tools["tools"]
        .as_array()
        .and_then(|list| list.iter().find(|t| t["name"] == tool_name))
        .ok_or("Неизвестный инструмент")?;
    if let Some(args) = p.get("arguments") {
        for (key, value) in args.as_object().ok_or("Требуется объект arguments")? {
            if key == "commit" && value == false {
                continue;
            }
            let rule = allowed["inputSchema"]["properties"]
                .get(key)
                .ok_or("Недопустимое поле команды")?;
            let valid = match rule["type"].as_str() {
                Some("string") if key == "request" => value.as_str().is_some_and(|v| {
                    v.chars().count() as u64 <= rule["maxLength"].as_u64().unwrap_or(1024)
                }),
                Some("string") => value
                    .as_str()
                    .is_some_and(|v| v.len() as u64 <= rule["maxLength"].as_u64().unwrap_or(1024)),
                Some("object") => value.is_object(),
                Some("boolean") => value.is_boolean(),
                Some("integer") => value.as_u64().is_some_and(|v| (180..=1024).contains(&v)),
                Some("array") => value.as_array().is_some_and(|list| {
                    list.len() <= rule["maxItems"].as_u64().unwrap_or(80) as usize
                        && list.iter().all(Value::is_object)
                }),
                _ => rule["enum"]
                    .as_array()
                    .is_some_and(|list| list.contains(value)),
            };
            if !valid {
                return Err(format!("Проверьте поле {key}"));
            }
        }
    }
    if kind == "upsert_widget" && args["commit"] == true {
        if !args["stageId"].is_string()
            || args.as_object().is_none_or(|m| {
                m.keys().any(|k| {
                    !matches!(
                        k.as_str(),
                        "commit" | "confirmDataLoss" | "stageId" | "widgetId"
                    )
                })
            })
        {
            return Err("Для применения укажите только stageId, commit и при необходимости widgetId и confirmDataLoss".into());
        }
        let mut approved = args.clone();
        approved["manifestJson"] = source(profile, args)?.into();
        return consent::send(profile, kind, &approved);
    }
    if args["live"] == true || args.get("widgetId").is_some() {
        if kind == "upsert_widget" {
            return Err(
                "Для создания черновика укажите манифест. Выберите widgetId при применении".into(),
            );
        }
        return consent::send(profile, kind, args);
    }
    match kind{
        "get_widget_spec"=>return studio::describe(args),
        "get_widget_schema"=>return Ok(studio::schema().to_string()),
        "get_capability_spec"=>return Ok(studio::capabilities(args).to_string()),
        "list_widgets"=>return Ok(json!({"scope":"pendingOnly","stageIds":pending(profile)}).to_string()),
        "get_studio_context" if args.get("stageId").is_none()&&args.get("manifestJson").is_none()&&args.get("templateId").is_none()=>
            return Ok(json!({"pending":pending(profile).len(),"liveProfile":false,"autoCommit":false,"scriptsExecuted":false}).to_string()),
        "create_from_template" if args["templateId"].as_str().is_none()=>return Err("Укажите templateId".into()),
        "push_widget_data" if !args["state"].is_object()=>return Err("Укажите поля state".into()),
        _=>{}
    }
    let doc = source(profile, args)?;
    match kind {
        "test_widget" => studio::exercise_options(&doc, args),
        "get_studio_context" => studio::inspect(&doc, args, "summary"),
        "diagnose_widget" => studio::inspect(&doc, args, "diagnose"),
        "capture_widget_preview" => studio::inspect(&doc, args, "capture"),
        "export_widget" => studio::inspect(&doc, args, "export"),
        "validate_manifest" => {
            studio::validate(&doc)?;
            Ok("Манифест прошёл проверку".into())
        }
        "stage_widget" | "upsert_widget" | "create_from_template" | "push_widget_data" => {
            let doc = studio::patch(&doc, args)?;
            let dir = profile.join("inbox");
            fs::create_dir_all(profile).map_err(|_| "Профиль недоступен")?;
            if !plain_directory(profile) {
                return Err("Профиль недоступен".into());
            }
            fs::create_dir_all(&dir).map_err(|_| "Очередь недоступна")?;
            if !plain_directory(&dir) {
                return Err("Очередь недоступна".into());
            }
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
            let id = stage
                .file_stem()
                .and_then(|s| s.to_str())
                .ok_or("Некорректное имя черновика")?;
            Ok(json!({"stageId":id,"pendingReview":true,"applied":false}).to_string())
        }
        _ => Err("Неизвестный инструмент".into()),
    }
}
fn rpc(profile: &Path, request: &Value) -> Option<Value> {
    let id = request.get("id")?;
    if request["jsonrpc"] != "2.0" || !(id.is_string() || id.is_number()) {
        return Some(
            json!({"jsonrpc":"2.0","id":null,"error":{"code":-32600,"message":"Invalid request"}}),
        );
    }
    let result = match request["method"].as_str()? {
        "initialize" => {
            json!({"protocolVersion":"2025-06-18","capabilities":{"tools":{},"resources":{}},"serverInfo":{"name":"glide-rust","version":env!("CARGO_PKG_VERSION")}})
        }
        "ping" => json!({}),
        "tools/list" => catalog(),
        "resources/list" => json!({"resources":[
            {"uri":"glide-rust://widget/schema","name":"Widget JSON Schema","mimeType":"application/json"},
            {"uri":"glide-rust://widget/capabilities","name":"Supported capabilities","mimeType":"application/json"}
        ]}),
        "resources/read" => {
            let uri = &request["params"]["uri"];
            let text = match uri.as_str() {
                Some("glide-rust://widget/schema") => studio::schema(),
                Some("glide-rust://widget/capabilities") => studio::capabilities(&Value::Null),
                _ => {
                    return Some(
                        json!({"jsonrpc":"2.0","id":id,"error":{"code":-32002,"message":"Resource not found"}}),
                    );
                }
            };
            json!({"contents":[{"uri":uri,"mimeType":"application/json","text":text.to_string()}]})
        }
        "prompts/list" => json!({"prompts":[]}),
        "tools/call" => {
            let result = call(profile, &request["params"]);
            if request["params"]["name"]
                .as_str()
                .is_some_and(|n| n.ends_with("_capture_widget_preview"))
                && let Ok(reply) = &result
                && let Ok(img) = serde_json::from_str::<Value>(reply)
            {
                json!({"isError":false,"content":[{"type":"image","mimeType":"image/png","data":img["data"]},{"type":"text","text":img["layout"].to_string()}]})
            } else {
                json!({"isError":result.is_err(),"content":[{"type":"text","text":result.unwrap_or_else(|e|e)}]})
            }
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
    requests: consent::Desk,
    next: Option<Instant>,
    draft: Option<(PathBuf, String)>,
    status: String,
}
impl Inbox {
    pub fn requests_ui(
        &mut self,
        ui: &mut Ui,
        tools: &mut crate::extras::Extras,
        studio: &mut studio::Studio,
        copies: &mut [crate::instances::Instance],
    ) {
        self.requests.ui(ui, tools, studio, copies);
    }
    pub fn pending(&self) -> bool {
        self.draft.is_some() || self.requests.pending()
    }
    pub fn poll(&mut self, profile: &Path) {
        self.requests.poll(profile);
        if self.pending() || self.next.is_some_and(|next| next > Instant::now()) {
            return;
        }
        self.next = Some(Instant::now() + Duration::from_secs(3));
        for id in pending(profile) {
            if let Ok(path) = stage_path(profile, &id)
                && let Ok(doc) = studio::load_source(&path)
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
                || fs::create_dir_all(&dir)
                    .and_then(|_| {
                        if plain_directory(&dir) {
                            Ok(())
                        } else {
                            Err(io::Error::from(io::ErrorKind::PermissionDenied))
                        }
                    })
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
    fn mcp_limits_and_contract() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path();
        assert_eq!(catalog()["tools"].as_array().unwrap().len(), 32);
        for name in [
            "glide_stage_widget",
            "glide_file_read",
            "deskbox_unknown",
            "bad_upsert_widget",
        ] {
            assert!(call(root,&json!({"name":name,"arguments":{"templateId":"glide.counter","path":"layout.json"}})).is_err());
        }
        assert!(!root.join("inbox").exists());
        let mut req = json!({"jsonrpc":"2.0","id":1,"method":"resources/read","params":{"uri":"file:///layout.json"}});
        assert!(rpc(root, &req).unwrap()["error"].is_object());
        req["params"]["uri"] = "glide-rust://widget/schema".into();
        assert!(
            rpc(root, &req).unwrap()["result"]["contents"][0]["text"]
                .as_str()
                .unwrap()
                .contains("elements")
        );
        req["method"] = "tools/call".into();
        req["params"] = json!({"name":"glide_capture_widget_preview","arguments":{"templateId":"glide.counter","width":310,"theme":"light"}});
        assert_eq!(
            rpc(root, &req).unwrap()["result"]["content"][0]["type"],
            "image"
        );
    }
    #[test]
    fn mcp_draft_copy_and_cli_file_exports() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path();
        let query = |name: &str, arguments: Value| -> Value {
            serde_json::from_str(&call(root, &json!({"name":name,"arguments":arguments})).unwrap())
                .unwrap()
        };
        let a = query(
            "glide_create_from_template",
            json!({"templateId":"glide.counter","name":"Тест"}),
        );
        let b = query(
            "glide_push_widget_data",
            json!({"stageId":a["stageId"],"state":{"count":9}}),
        );
        assert_ne!(a["stageId"], b["stageId"]);
        assert_eq!(
            query("glide_diagnose_widget", json!({"stageId":a["stageId"]}))["name"],
            "Тест"
        );
        for (draft, count) in [(a, 0), (b, 9)] {
            let steps =
                json!([{"op":"resize","width":380},{"op":"assert","state":"count","value":count}]);
            assert_eq!(
                query(
                    "glide_test_widget",
                    json!({"stageId":draft["stageId"],"steps":steps})
                )["views"][0]["width"],
                380
            );
            let file = stage_path(root, draft["stageId"].as_str().unwrap()).unwrap();
            let (op, ext, magic) = if count == 0 {
                ("preview", "png", &b"\x89PNG"[..])
            } else {
                ("export", "dbxwidget", &b"PK"[..])
            };
            let output = root.join(format!("test.{ext}"));
            let args = [
                op.into(),
                file.display().to_string(),
                output.display().to_string(),
            ];
            cli_call(root, &args).unwrap();
            assert!(fs::read(output).unwrap().starts_with(magic));
            assert!(cli_call(root, &args).is_err());
        }
        assert!(!root.join("layout.json").exists());
    }
    #[test]
    fn mcp_and_cli_replay_only_in_disposable_widget_data() {
        let dir = tempfile::tempdir().unwrap();
        let root = dir.path();
        let template = cli_call(root, &["spec".into(), "glide.counter".into()]).unwrap();
        let request = json!({"name":"glide_stage_widget","arguments":{"manifestJson":template}});
        let result: Value = serde_json::from_str(&call(root, &request).unwrap()).unwrap();
        assert_eq!(result["applied"], false);
        let steps = json!([{"op":"click","id":"add"},{"op":"reload"},{"op":"assert","state":"count","value":1}]);
        let mut test = json!({"name":"deskbox_test_widget","arguments":{"stageId":result["stageId"],"steps":steps}});
        assert!(
            call(root, &test)
                .unwrap()
                .contains("\"behaviorVerified\":true")
        );
        test["arguments"]["stageId"] = "draft-../../not-allowed".into();
        assert!(call(root, &test).is_err());
        let path = root.join("manifest.json");
        let checks = root.join("steps.json");
        fs::write(&path, &template).unwrap();
        fs::write(&checks, steps.to_string()).unwrap();
        let output = cli_call(
            root,
            &[
                "test".into(),
                path.display().to_string(),
                checks.display().to_string(),
            ],
        )
        .unwrap();
        assert!(output.contains("\"assertions\":1"));
        assert!(!root.join("layout.json").exists());
    }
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
