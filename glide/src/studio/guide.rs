//! Offline subset of DeskBox 1.6.5 DeskBoxAgentCliEntry.cs, © 2026 Tianyu Zhu.
//! GPL-3.0-only. Neither live profiles nor a remote market are inspected.
use super::{Result, author, capabilities, schema};
use serde_json::{Value, json};
pub(crate) const MODES: &[&str] = &["compact", "full", "composition", "design", "market", "plan"];
fn composition() -> Value {
    json!({"detail":"composition","description":"Два независимых экземпляра компонента. Событие обновляет счётчик общего состояния.",
        "example":{"schemaVersion":1,"id":"glide.pair","name":"Парные счётчики","root":"body","state":{"total":0},
        "events":{"added":[{"type":"state.increment","key":"total","value":1}]},
        "components":{"counter":{"params":{"label":null},"state":{"n":0},"root":"add","elements":{"add":{
            "type":"Button","text":"${$props.label} · ${$local.n}","onClick":[
            {"type":"state.increment","key":"$local.n","value":1},{"type":"event.emit","name":"added"}]}}}},
        "elements":{"body":{"type":"Stack","children":["left","right"]},
           "left":{"type":"Component","component":"counter","props":{"label":"Утро"}},
           "right":{"type":"Component","component":"counter","props":{"label":"Вечер"}}}},
        "steps":[{"op":"click","id":"left"},{"op":"assert","state":"left__n","value":1},
          {"op":"assert","state":"right__n","value":0},{"op":"assert","state":"total","value":1}]})
}
fn plan(args: &Value) -> Result<Value> {
    let request = args["request"]
        .as_str()
        .unwrap_or_default()
        .trim()
        .to_lowercase();
    if request.is_empty() {
        return Err("Опишите задачу виджета".into());
    }
    let choices = [
        ("glide.forecast", "погод прогноз weather forecast"),
        ("glide.pulse", "процессор память cpu ram монитор"),
        ("glide.news", "rss лент новост feed"),
        ("glide.countdown", "отсчёт отсчет countdown осталось"),
        ("glide.pomodoro", "помодор фокус pomodoro focus"),
        ("glide.timer", "таймер timer"),
        ("glide.clock.world", "миров world пояса поясах"),
        ("glide.clock", "врем час clock time"),
        ("glide.budget", "бюджет расход budget"),
        ("glide.checklist", "список checklist"),
        ("glide.agenda", "задач план todo расписан"),
        ("glide.journal", "запис замет note журнал"),
        ("glide.water", "вод water"),
        ("glide.habits", "привыч habit"),
        ("glide.bin", "корзин recycle"),
    ];
    let id = choices
        .into_iter()
        .find(|(_, words)| {
            words.split_whitespace().any(|k| {
                request
                    .split(|c: char| !c.is_alphanumeric())
                    .any(|s| s.starts_with(k))
            })
        })
        .map_or("glide.counter", |(id, _)| id);
    let example: Value =
        serde_json::from_str(&author::specification(Some(id))?).map_err(|e| e.to_string())?;
    let editing = args["editing"] == true;
    let width = args["width"].as_u64().unwrap_or(360);
    let height = args["height"].as_u64().unwrap_or(320);
    Ok(
        json!({"detail":"plan","templateId":id,"width":width,"height":height,"editing":editing,"autoCommit":false,
       "example":example,"workflow":[if editing{"Сохраните исходный черновик и меняйте копию."}else{"Создайте копию шаблона."},
       "Уточните источники и разрешения.","Проверьте размер и обе темы до подтверждения."],
       "checks":[{"name":"glide_validate_manifest","arguments":{"templateId":id}},
       {"name":"glide_capture_widget_preview","arguments":{"templateId":id,"width":width,"height":height,"theme":"dark"}},
       {"name":"glide_capture_widget_preview","arguments":{"templateId":id,"width":width,"height":height,"theme":"light"}}]}),
    )
}
pub(crate) fn describe(args: &Value) -> Result<String> {
    let mode = args["detail"].as_str().unwrap_or("full");
    let template = args["templateId"].as_str();
    let plan_args = ["width", "height", "editing", "request"]
        .iter()
        .any(|key| args.get(key).is_some());
    let filters = args.get("query").is_some() || args.get("category").is_some();
    if (plan_args && mode != "plan") || (filters && mode != "market") {
        return Err("Размеры и запрос относятся к плану, фильтры — к каталогу".into());
    }
    if let Some(id) = template {
        if filters
            || args["includeSchema"] == true
            || (args.get("detail").is_some() && mode != "market")
        {
            return Err(
                "Для чтения шаблона укажите только templateId или выберите режим market".into(),
            );
        }
        return author::specification(Some(id));
    }
    let mut info = match mode {
        "plan" => plan(args)?,
        "composition" => composition(),
        _ => {
            let mut guide = author::overview()?;
            match mode {
                "market" => {
                    let query = args["query"]
                        .as_str()
                        .unwrap_or_default()
                        .trim()
                        .to_lowercase();
                    let category = args["category"]
                        .as_str()
                        .unwrap_or_default()
                        .trim()
                        .to_lowercase();
                    let mut rows = guide["templates"].take();
                    if let Some(entries) = rows.as_array_mut() {
                        entries.retain(|entry| {
                            (category.is_empty() || entry["category"] == category)
                                && ["name", "id", "category"].iter().any(|k| {
                                    entry[k]
                                        .as_str()
                                        .is_some_and(|s| s.to_lowercase().contains(&query))
                                })
                        });
                    }
                    json!({"detail":"market","templates":rows,"localOnly":true})
                }
                "compact" => {
                    json!({"detail":"compact","schemaVersion":1,"required":guide["required"],"capabilityIds":super::capability_ids().collect::<Vec<_>>(),
         "templates":guide["templates"].as_array().unwrap().iter().map(|t|&t["id"]).collect::<Vec<_>>(),
         "lifecycle":guide["lifecycle"]})
                }
                "design" => {
                    json!({"detail":"design","example":guide["example"],"steps":guide["steps"],"themes":["dark","light"],
         "guidance":["Используйте Stack или AdaptiveRow для меняющейся ширины.","Размещайте главное значение в Text со стилем hero.","Проверяйте длинные подписи и пустые состояния в обеих темах."]})
                }
                "full" => {
                    if args.get("detail").is_some() {
                        guide["detail"] = "full".into();
                        guide["capabilities"] = capabilities(&Value::Null);
                    }
                    guide
                }
                _ => return Err("Неизвестный раздел справки".into()),
            }
        }
    };
    if args["includeSchema"] == true {
        info["schema"] = schema();
    }
    Ok(info.to_string())
}
