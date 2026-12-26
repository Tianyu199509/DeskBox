//! Optional offline fixture audit. The upstream templates are not linked into
//! the application. An explicitly invoked test uses the 1.6.5 reference tree.
use super::*;
use chrono::TimeZone;
use std::{fs, path::Path};

const TEMPLATES: &[&str] = &[
    "agent-hud",
    "ai-inbox",
    "ai-pulse",
    "countdown",
    "dev-toolbox",
    "focus-dial",
    "hydration",
    "news-rss",
    "pomodoro",
    "snippet-grid",
    "sys-pulse",
    "todo-agenda",
    "weather-desk",
    "world-clock",
];

fn read_fixture(path: &Path) -> Result<String> {
    let meta = path
        .symlink_metadata()
        .map_err(|_| "нет локального эталона b0adc5e")?;
    if !meta.is_file() || meta.len() > 512 * 1024 {
        return Err("ожидается короткий файл".into());
    }
    fs::read_to_string(path)
        .map(|s| s.trim_start_matches('\u{feff}').to_owned())
        .map_err(|_| "ошибка UTF-8".into())
}
fn fixture_json(path: &Path) -> Result<Value> {
    serde_json::from_str(&read_fixture(path)?).map_err(|_| "ошибка JSON в эталоне".into())
}

fn check(base: &Path, name: &str) -> Result<usize> {
    let dir = base.join(name);
    let mut doc = fixture_json(&dir.join("manifest.json"))?;
    let dictionary = fixture_json(&dir.join("locales/ru-RU.json"))?;
    if doc["id"] != format!("deskbox.{name}") || !dictionary.is_object() {
        return Err("неверная версия шаблона".into());
    }
    let mut runtime = Runtime::new(&doc);
    runtime.js.preview = true;
    if matches!(name, "ai-pulse" | "countdown" | "sys-pulse") {
        if doc["script"].is_object()
            || dir.join("logic.js").exists()
            || doc["sources"].as_array().is_none_or(Vec::is_empty)
        {
            return Err("ожидался декларативный шаблон".into());
        }
        let ctx = Context::default();
        let output = ctx.run_ui(RawInput::default(), |ui| {
            assert!(runtime.script_controls(ui, &doc, false))
        });
        output.drop_without_applying_deltas();
        if runtime.js.enabled || runtime.js.pending.is_some() {
            return Err("неожиданный запуск".into());
        }
        return Ok(0);
    }
    if doc["script"]["entry"] != "logic.js" {
        return Err("нет сценария".into());
    }
    let source = read_fixture(&dir.join("logic.js"))?;
    doc["i18n"] = dictionary;
    // Supply neither credentials nor actual system data. Never service intents.
    runtime.sources.values = json!({"clipboard":{"text":"","hasText":false},"todo":{"count":0},
        "device":{"battery":{"percent":67}},"weather":{"city":"Тест","temp":"7","humidity":"45"}});
    runtime.settings.insert("soundCue".into(), false.into());
    runtime.settings.insert("hapticTicks".into(), false.into());
    runtime.js.size = Some([360, 360]);
    let mut count = 0;
    let mut invoke = |run: &mut Runtime, handler: &str, args: Value| -> Result<()> {
        let env = Env {
            doc: &doc,
            item: &Value::Null,
            value: &Value::Null,
        };
        let now = Local
            .with_ymd_and_hms(2026, 12, 23, 12, 0, 0)
            .single()
            .ok_or("локальная дата")?;
        let mut action = json!({"fn":handler,"args":args});
        if matches!(handler, "onAiDone" | "onFileLoaded") {
            action["args"] = json!({});
            action["jobResult"] = args;
        }
        let context = run.script_parameters(&env, &action, now)?;
        if context["allowCopy"] != false {
            return Err("лишнее разрешение".into());
        }
        let out = worker::run(json!({"function":handler,"source":source,"context":context}))
            .map_err(|e| format!("{handler} • {e}"))?;
        if out["invoked"] != true {
            return Err(format!("не вызван {handler}"));
        }
        if out["actions"].as_array().is_none_or(|a| !a.is_empty()) {
            return Err(format!("{handler} • внешний запрос не выполнялся"));
        }
        run.accept_js(&doc, out)
            .map_err(|e| format!("{handler} • {e}"))?;
        count += 1;
        Ok(())
    };
    invoke(&mut runtime, "onInit", json!({}))?;
    if runtime.js.computed.is_empty() {
        return Err("пустой computed после onInit".into());
    }
    let hooks = runtime.js.handlers.ok_or("не получены события")?;
    for (i, key) in ["onTick", "onSettingsChange", "onSourceData"]
        .iter()
        .enumerate()
    {
        if hooks[i] {
            invoke(&mut runtime, key, json!({}))?;
        }
    }
    match name {
        "ai-inbox" => {
            let body = "я".repeat(12000);
            invoke(
                &mut runtime,
                "onFileLoaded",
                json!({"type":"file.pick","ok":true,"cancelled":false,"files":[{"name":"пример.txt","size":body.len(),"extension":".txt","isFolder":false,"text":body}]}),
            )?;
            if runtime.state.get("draft").and_then(Value::as_str) != Some(body.as_str()) {
                return Err("не передан текст файла из 12000 русских букв".into());
            }
            invoke(&mut runtime, "prepareDraftRun", json!({}))?;
            let prompt = runtime
                .js
                .computed
                .get("aiPrompt")
                .and_then(Value::as_str)
                .ok_or("нет задания модели")?;
            if !prompt.contains(&body) || prompt.encode_utf16().count() > 65536 {
                return Err("задание модели обрезано или превышен лимит".into());
            }
            println!(
                "  ai-inbox: draft {} UTF-16, aiPrompt {} UTF-16, отправок 0",
                body.encode_utf16().count(),
                prompt.encode_utf16().count()
            );
            runtime
                .settings
                .insert("autoCopyResult".into(), false.into());
            for response in [
                json!({"ok":false,"cancelled":true}),
                json!({"ok":false,"error":"Пример"}),
                json!({"ok":true,"text":"Ответ"}),
            ] {
                runtime
                    .state
                    .insert("pendingSourceText".into(), "Вопрос".into());
                invoke(&mut runtime, "onAiDone", response.clone())?;
                if response["cancelled"] == true && runtime.state["aiStatus"] != "idle" {
                    return Err("статус отмены".into());
                }
                if response["ok"] == true
                    && (runtime.state["resultText"] != "Ответ"
                        || runtime
                            .state
                            .get("resultId")
                            .is_none_or(|x| x.as_str().is_none_or(str::is_empty)))
                {
                    return Err("история ответа".into());
                }
                if response["error"].is_string() && runtime.state["aiError"] != "Пример" {
                    return Err("сообщение об ошибке".into());
                }
            }
        }
        "agent-hud" => {
            let cmd = runtime
                .js
                .lookup("cliQuickCmd")
                .ok_or("нет подсказки CLI")?;
            if !cmd
                .as_str()
                .is_some_and(|s| s.contains("deskbox.agent-hud") && !s.contains("{cli}"))
            {
                return Err("нет подстановки именованных переменных".into());
            }
            invoke(&mut runtime, "simulateStep", json!({}))?;
        }
        "snippet-grid" => {
            let badge = runtime.js.lookup("capsuleBadge").ok_or("нет счётчика")?;
            if runtime.records("snippets").is_empty()
                || !badge
                    .as_str()
                    .is_some_and(|s| s.chars().any(|c| c.is_ascii_digit()))
            {
                return Err("не заполнен счётчик карточек".into());
            }
            invoke(&mut runtime, "setGroup", json!({"group":"dev"}))?;
        }
        "hydration" => {
            let initial = runtime.records("logs").len();
            invoke(&mut runtime, "logPresetVessel", json!({"vessel":"teaCup"}))?;
            if runtime.records("logs").len() != initial + 1
                || runtime.records("logs")[0]["amountMl"] != "300"
            {
                return Err("добавление напитка".into());
            }
            invoke(&mut runtime, "undoLastToday", json!({}))?;
            if runtime.records("logs").len() != initial {
                return Err("отмена записи".into());
            }
        }
        "focus-dial" => {
            for (kind, hook, x, y) in [
                ("pointerDown", "onDialPointerDown", 34., 72.),
                ("pointerMove", "onDialPointerMove", 104., 1.),
                ("pointerUp", "onDialPointerUp", 104., 1.),
            ] {
                runtime
                    .js
                    .event("dial", kind, Some([x, y, x / 208., y / 144.]));
                invoke(&mut runtime, hook, json!({}))?;
            }
            if runtime.state["pointerZone"] != "" || runtime.state["durationMin"] != 45 {
                return Err("стрелка не зафиксирована на 45 минутах".into());
            }
        }
        "world-clock" => invoke(&mut runtime, "refreshScrub", json!({}))?,
        _ => {}
    }
    Ok(count)
}

#[test]
#[ignore = "requires an explicit isolated profile and the 1.6.5 reference tree"]
fn local_widget_templates() {
    let profile = std::env::var_os("GLIDE_RUST_TEST_PROFILE").expect("Нужен тестовый профиль");
    assert!(Path::new(&profile).is_absolute());
    let base =
        Path::new(env!("CARGO_MANIFEST_DIR")).join("../src/DeskBox/Assets/CustomWidgets/Templates");
    let mut failed = vec![];
    let mut calls = 0;
    for &name in TEMPLATES {
        match check(&base, name) {
            Ok(0) => println!("  {name}: без JS, запуск отсутствует"),
            Ok(n) => {
                println!("  {name}: OK, вызовов {n}");
                calls += n;
            }
            Err(e) => {
                println!("  {name}: ошибка • {e}");
                failed.push(name);
            }
        }
    }
    println!(
        "  Шаблонов {}, ошибок {}, успешных вызовов в прошедших сценариях {calls}",
        TEMPLATES.len(),
        failed.len()
    );
    assert!(failed.is_empty(), "{failed:?}");
}
