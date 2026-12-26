//! Isolated authoring API. Exercise a supplied manifest, never a live instance.
use super::{
    Draft, Result, SCRIPT_EXAMPLE,
    graph::field,
    runtime::{Env, state_key},
    templates,
};
use serde_json::{Value, json};

pub(crate) fn specification(id: Option<&str>) -> Result<String> {
    if let Some(id) = id {
        if id == "glide.script" {
            return Ok(SCRIPT_EXAMPLE.into());
        }
        for &(_, _, raw) in templates::ALL.iter().chain(super::gallery::ALL) {
            if super::graph::parse(raw)?["id"] == id {
                return Ok(raw.to_owned());
            }
        }
        return Err("Неизвестный шаблон".into());
    }
    Ok(overview()?.to_string())
}

pub(super) fn overview() -> Result<Value> {
    let mut samples = Vec::new();
    for (category, entries) in [("basic", templates::ALL), ("gallery", super::gallery::ALL)] {
        for &(name, _, raw) in entries {
            let doc = super::graph::parse(raw)?;
            samples.push(json!({"id":doc["id"],"name":name,"category":category,"script":doc["script"].is_object()}));
        }
    }
    samples.push(json!({"id":"glide.script","name":"Сценарий","category":"script","script":true}));
    Ok(
        json!({"schemaVersion":1,"required":["id","name","root","elements"],
            "templateId":"Pass one of the ids below, or glide.script for the isolated JavaScript example.",
            "templates":samples,"sources":super::inputs::KNOWN,
            "events":["onClick","onChange","onSubmit","onRowClick","event.emit"],
            "composition":"components.<name> = {params, state, root, elements}; nodes {type: Component, component, props}. Bind $props.name and $local.name.",
            "computed":["count","countIf","sum","avg","min","max","round"],
            "scripts":"Optional script.entry logic.js and script.inline or separate logicJs. No native imports. Needs in-app user grant at each launch. External clients cannot run scripts.",
            "lifecycle":"Validate, then test with steps, then stage for local review. Only the user can apply a proposal.",
            "steps":[{"op":"click","id":"add"},{"op":"assert","state":"count","value":1},{"op":"reload"}],
            "example":super::graph::parse(templates::ALL[0].2)?
        }),
    )
}

pub(crate) fn with_script(raw: &str, script: &str) -> Result<String> {
    let mut doc = super::graph::parse(raw)?;
    if !doc.is_object()
        || !doc["script"].is_object()
        || doc["script"].get("inline").is_some()
        || doc["script"]["entry"] != "logic.js"
    {
        return Err("Объявите script.entry как logic.js без второго сценария".into());
    }
    doc["script"]["inline"] = Value::from(script);
    Ok(doc.to_string())
}

#[cfg(test)]
fn exercise(raw: &str, steps: &Value) -> Result<String> {
    exercise_options(raw, &json!({"steps":steps}))
}
pub(crate) fn exercise_options(raw: &str, options: &Value) -> Result<String> {
    let steps = &options["steps"];
    let mut dimensions =
        json!({"width":options["width"],"height":options["height"],"theme":options["theme"]});
    let mut views = vec![];
    let mut draft = Draft::parse(raw)?;
    if !steps.is_null() && !steps.is_array() {
        return Err("steps должен быть списком".into());
    }
    let steps = steps.as_array().map_or(&[][..], Vec::as_slice);
    if steps.len() > 80 {
        return Err("Максимум 80 шагов за проверку".into());
    }
    let mut assertions = 0;
    let mut changes = 0;
    for (i, step) in steps.iter().enumerate() {
        let id = field(step, "id");
        let doc = &draft.manifest;
        let run = &mut draft.run;
        let env = Env {
            doc,
            item: &Value::Null,
            value: &step["value"],
        };
        match field(step, "op") {
            "resize" => {
                if views.len() >= 8 {
                    return Err("Не больше восьми измерений за тест".into());
                }
                for key in ["width", "height", "theme"] {
                    if let Some(v) = step.get(key) {
                        dimensions[key] = v.clone();
                    }
                }
                views.push(super::preview::measure(&draft, &dimensions)?.metrics());
            }
            "reload" => {
                *run =
                    serde_json::from_value(serde_json::to_value(&*run).map_err(|e| e.to_string())?)
                        .map_err(|e| e.to_string())?;
            }
            "assert" => {
                if !id.is_empty() {
                    let node = doc["elements"].get(id).ok_or("Не найден элемент")?;
                    let rendered = super::runtime::text(&run.resolve(&env, &node["text"]));
                    let drawable = run.allows(&env, &node["when"]);
                    if let Some(s) = step["text"].as_str() {
                        if s != rendered {
                            return Err(format!("Текст не совпадает на шаге {}", i + 1));
                        }
                        assertions += 1;
                    }
                    if let Some(visible) = step["visible"].as_bool() {
                        if views.len() >= 8 {
                            return Err("Не больше восьми измерений за тест".into());
                        }
                        let frame = super::preview::measure(&draft, &dimensions)?;
                        let present = drawable
                            && !rendered.is_empty()
                            && frame.labels.iter().any(|s| s == &rendered);
                        if present != visible {
                            return Err(format!(
                                "Условие видимости на шаге {} не выполнено",
                                i + 1
                            ));
                        }
                        views.push(frame.metrics());
                        assertions += 1;
                    }
                    if step["visible"].as_bool().is_none() && step["text"].as_str().is_none() {
                        return Err("Укажите text или visible".into());
                    }
                    continue;
                }
                let expected = step.get("value").ok_or("Укажите ожидаемое значение")?;
                let actual = if let Some(key) = step["state"].as_str() {
                    run.state.get(key).cloned().ok_or("Переменная не найдена")?
                } else if let Some(key) = step["computed"].as_str() {
                    if doc["computed"].get(key).is_none() {
                        return Err("Формула не найдена".into());
                    }
                    run.resolve(&env, &Value::from(format!("${{computed.{key}}}")))
                } else if let Some(key) = step["collection"].as_str() {
                    if doc["collections"].get(key).is_none() {
                        return Err("Коллекция не найдена".into());
                    }
                    Value::from(run.rows.get(key).map_or(0, Vec::len))
                } else {
                    return Err("Проверка требует state, computed или collection".into());
                };
                if &actual != expected
                    && !(actual.is_number()
                        && expected.is_number()
                        && actual.as_f64() == expected.as_f64())
                {
                    return Err(format!("Проверка в шаге {} не прошла", i + 1));
                }
                assertions += 1;
            }
            op @ ("click" | "set" | "change" | "input") => {
                let node = doc["elements"].get(id).ok_or("Не найден элемент")?;
                if !run.allows(&env, &node["when"]) || !run.allows(&env, &node["enabled"]) {
                    return Err("Элемент скрыт или недоступен".into());
                }
                let event = if op == "click" {
                    if node["onClick"].is_null() {
                        return Err("Нет действия onClick".into());
                    }
                    "onClick"
                } else {
                    let key = state_key(field(node, "bind"));
                    let value = step.get("value").ok_or("Укажите значение ввода")?;
                    if key.is_empty()
                        || value.is_array()
                        || value.is_object()
                        || value.to_string().len() > 16384
                    {
                        return Err("Проверьте bind и значение поля".into());
                    }
                    run.state.insert(key.to_owned(), value.clone());
                    "onChange"
                };
                run.dispatch(&env, &node[event])?;
                if !run.within_quota() {
                    return Err("Данные превышают 512 КБ".into());
                }
                changes += 1;
            }
            _ => return Err(format!("Неизвестное действие на шаге {}", i + 1)),
        }
    }
    views.push(super::preview::measure(&draft, &dimensions)?.metrics());
    Ok(
        json!({"valid":true,"steps":steps.len(),"assertions":assertions,"actions":changes,"views":views,
        "behaviorVerified":assertions>0&&changes>0,"scriptsExecuted":false,"desktopChanged":false})
        .to_string(),
    )
}

#[cfg(test)]
mod tests {
    use super::*;
    const SAMPLE: &str = r#"{
        "id":"glide.components","name":"Трекеры","root":"body",
        "collections":{"records":{"maxItems":100}},
        "computed":{"minutes":"sum(records, 'minutes')","progress":"round(computed.minutes * 100 / 60, 1)","times":"count(records)"},
        "events":{"logged":[{"type":"state.set","key":"last","value":"${computed.minutes}"}]},
        "components":{"tracker":{"params":{"label":null,"minutes":10},"state":{"n":0},"root":"card","elements":{
            "card":{"type":"Card","children":["label","add"]},
            "label":{"type":"Text","text":"${$props.label} · ${$local.n}"},
            "add":{"type":"Button","text":"Записать","onClick":[
                {"type":"state.increment","key":"$local.n","value":1},
                {"type":"collection.append","collection":"records","fields":{"minutes":"${$props.minutes}"}},
                {"type":"event.emit","name":"logged"}]}}}},
        "elements":{"body":{"type":"Stack","children":["read","study"]},
            "read":{"type":"Component","component":"tracker","props":{"label":"Книги"}},
            "study":{"type":"Component","component":"tracker","props":{"label":"Учёба","minutes":20}}}
    }"#;
    #[test]
    fn two_component_instances_and_event_aggregates() {
        let steps = json!([
            {"op":"click","id":"read__add"},{"op":"assert","state":"read__n","value":1},
            {"op":"assert","state":"study__n","value":0},{"op":"assert","state":"last","value":10},
            {"op":"click","id":"study__add"},{"op":"assert","computed":"minutes","value":30},
            {"op":"assert","computed":"progress","value":50},{"op":"reload"},
            {"op":"assert","computed":"times","value":2},{"op":"assert","state":"study__n","value":1}
        ]);
        let report = exercise(SAMPLE, &steps).unwrap();
        assert!(report.contains("\"behaviorVerified\":true"));
        let draft = Draft::parse(SAMPLE).unwrap();
        assert!(draft.source()["components"].is_object());
        assert_eq!(
            draft.manifest["elements"]["study__label"]["text"],
            "Учёба · ${state.study__n}"
        );
    }
    #[test]
    fn reject_recursive_events_components_and_unapproved_scripts() {
        let mut sample = super::super::graph::parse(SAMPLE).unwrap();
        sample["events"]["logged"] = json!({"type":"event.emit","name":"logged"});
        assert!(Draft::parse(&sample.to_string()).is_err());
        sample["components"]["tracker"]["elements"]["card"] = sample["elements"]["read"].clone();
        assert!(Draft::parse(&sample.to_string()).is_err());
        assert!(exercise(SCRIPT_EXAMPLE, &json!([{"op":"click","id":"run"}])).is_err());
    }
}
