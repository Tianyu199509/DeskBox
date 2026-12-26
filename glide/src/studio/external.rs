//! Called only after an individual approval in Studio. No filesystem paths in responses.
use super::*;
use base64::{Engine, engine::general_purpose::STANDARD};

pub(super) fn instance_id() -> String {
    // SAFETY: CoCreateGuid does not require a COM apartment or caller-owned pointers.
    unsafe { windows::Win32::System::Com::CoCreateGuid() }
        .map(|id| format!("widget-{id:?}"))
        .unwrap_or_default()
}

impl Studio {
    fn resolve_instance(&self, id: &str) -> Result<usize> {
        if id.trim().is_empty() {
            return Err("Укажите widgetId".into());
        }
        let mut ids = self
            .library
            .iter()
            .enumerate()
            .filter(|(_, d)| d.instance == id || d.manifest["id"] == id)
            .map(|(i, _)| i);
        let i = ids.next().ok_or("Виджет не найден")?;
        if ids.next().is_some() {
            return Err("Найдено несколько виджетов. Выберите конкретный widgetId".into());
        }
        Ok(i)
    }
    pub(crate) fn external(&mut self, op: &str, args: &Value) -> Result<String> {
        let key = args["widgetId"].as_str();
        let index = key.map(|k| self.resolve_instance(k)).transpose()?;
        match op {
            "list_widgets" if index.is_none() => {
                let list: Vec<_> = self
                    .library
                    .iter()
                    .map(|d| json!({"widgetId":d.instance,"name":d.name(),"id":d.manifest["id"]}))
                    .collect();
                return Ok(json!({"widgets":list}).to_string());
            }
            "get_studio_context" => {
                let d = index
                    .and_then(|i| self.library.get(i))
                    .or(self.staged.as_ref())
                    .or_else(|| self.library.get(self.active));
                let mut out = json!({"editing":self.editing,"preview":self.staged.is_some(),"liveProfile":true});
                if let Some(d) = d {
                    out["name"] = d.name().into();
                    out["widgetId"] = d.instance.clone().into();
                    if args["includeManifest"] != false {
                        out["manifest"] = d.source().clone();
                    }
                }
                return Ok(out.to_string());
            }
            "upsert_widget" if args["commit"] == true && args["stageId"].is_string() => {
                if self.staged.is_some() || self.editing || self.assistant.is_some() {
                    return Err("Завершите открытый черновик".into());
                }
                let draft = Draft::parse(args["manifestJson"].as_str().ok_or("Нужен черновик")?)?;
                if let Some(i) = index {
                    let old = &self.library[i];
                    let loss = old
                        .run
                        .state
                        .keys()
                        .any(|k| !draft.run.state.contains_key(k))
                        || old
                            .run
                            .settings
                            .keys()
                            .any(|k| !draft.run.settings.contains_key(k))
                        || old.run.rows.iter().any(|(k, v)| {
                            !v.is_empty() && draft.manifest["collections"].get(k).is_none()
                        });
                    if loss && args["confirmDataLoss"] != true {
                        return Err("Изменение затрагивает данные. Потребуются confirmDataLoss и подтверждение в студии".into());
                    }
                }
                self.stage(draft, index);
                if let Err(err) = self.confirm() {
                    self.cancel();
                    return Err(err);
                }
                return Ok(json!({"applied":true,"widgetId":self.library[self.active].instance,"scriptsExecuted":false}).to_string());
            }
            _ => {}
        }
        let d = self
            .library
            .get_mut(index.ok_or("Укажите widgetId")?)
            .ok_or("Виджет не найден")?;
        match op {
            "list_widgets" => {
                let mut info = json!({"widgetId":d.instance,"name":d.name(),"state":d.run.state,
                   "collectionCounts":d.run.rows.iter().map(|(k,v)|(k.clone(),json!(v.len()))).collect::<serde_json::Map<_,_>>()});
                if args["includeManifest"] != false {
                    info["manifest"] = d.source().clone();
                }
                Ok(info.to_string())
            }
            "test_widget" => exercise_options(&d.source().to_string(), args),
            "capture_widget_preview" => {
                let image = preview::measure(d, args)?;
                let metrics = image.metrics();
                Ok(json!({"mimeType":"image/png","data":STANDARD.encode(image.png()?),"layout":metrics}).to_string())
            }
            "push_widget_data" => push(d, args),
            _ => Err("Неизвестное действие студии".into()),
        }
    }
}
fn push(d: &mut Draft, args: &Value) -> Result<String> {
    let mut run = d.run.clone();
    let valid =
        |v: &Value| !v.is_object() && !v.is_array() && v.as_str().is_none_or(|s| s.len() <= 16384);
    if let Some(patch) = args["state"].as_object() {
        for (k, value) in patch {
            if !run.state.contains_key(k) || !valid(value) {
                return Err("Нужно объявленное простое поле state".into());
            }
            run.state.insert(k.clone(), value.clone());
        }
    }
    if let Some(collection) = args["collection"].as_str() {
        let config = d.manifest["collections"]
            .get(collection)
            .ok_or("Коллекция не объявлена")?;
        let max = config["maxItems"].as_u64().unwrap_or(200).clamp(1, 500) as usize;
        let rows = run.rows.entry(collection.to_owned()).or_default();
        let mode = args["mode"].as_str().unwrap_or("append");
        if !matches!(mode, "prepend" | "append" | "upsert" | "replace" | "clear") {
            return Err("Неизвестный режим коллекции".into());
        }
        if matches!(mode, "replace" | "clear") {
            rows.clear();
        }
        let entries = args["items"].as_array().map_or(&[][..], Vec::as_slice);
        if (mode == "clear") != entries.is_empty() {
            return Err("Укажите items для режима записи. Для clear оставьте список пустым".into());
        }
        for (n, entry) in entries.iter().enumerate() {
            let mut item = entry.as_object().ok_or("Требуется запись")?.clone();
            if item.is_empty() || item.len() > 32 || !item.values().all(valid) {
                return Err("Проверьте поля записи".into());
            }
            let id = if let Some(id) = item.get("id") {
                let id = id
                    .as_str()
                    .filter(|s| !s.is_empty() && s.len() <= 160)
                    .ok_or("Нужен текстовый id")?;
                if let Ok(number) = id.parse::<u64>() {
                    run.serial = run.serial.max(number);
                }
                id.to_owned()
            } else {
                if mode == "upsert" {
                    return Err("Для upsert нужен id".into());
                }
                run.serial = run
                    .serial
                    .checked_add(1)
                    .ok_or("Достигнут предел записей")?;
                run.serial.to_string()
            };
            item.insert("id".into(), json!(id));
            if let Some(old) = rows.iter_mut().find(|v| v["id"] == id) {
                if mode != "upsert" {
                    return Err("Запись с таким id уже есть".into());
                }
                old.as_object_mut().ok_or("Запись повреждена")?.extend(item);
            } else if mode == "prepend" {
                rows.insert(n, Value::Object(item));
            } else {
                rows.push(Value::Object(item));
            }
        }
        if rows.len() > max {
            return Err(format!("В коллекцию помещается не больше {max} записей"));
        }
    } else if !args["state"].is_object()
        || args.get("mode").is_some()
        || args.get("items").is_some()
    {
        return Err("Укажите state или collection".into());
    }
    if !run.within_quota() {
        return Err("Превышен размер данных".into());
    }
    run.invalidate_dates();
    d.run = run;
    Ok(json!({"ok":true,"widgetId":d.instance}).to_string())
}
#[test]
fn consent_commit_data_patch_and_loss_guard() {
    let mut s = Studio::default();
    let mut doc: Value =
        serde_json::from_str(&specification(Some("glide.counter")).unwrap()).unwrap();
    doc["collections"] = json!({"log":{"maxItems":2}});
    doc["state"]["extra"] = 1.into();
    let response = s
        .external(
            "upsert_widget",
            &json!({"stageId":"draft-ok","commit":true,"manifestJson":doc.to_string()}),
        )
        .unwrap();
    let data: Value = serde_json::from_str(&response).unwrap();
    let key = &data["widgetId"];
    s.external(
        "push_widget_data",
        &json!({"widgetId":key,"state":{"count":21},"collection":"log","items":[{"text":"one"}]}),
    )
    .unwrap();
    let stored = s.value();
    let mut s = Studio::new(&stored);
    assert!(s.external("push_widget_data",&json!({"widgetId":key,"state":{"count":0},"collection":"log","items":[{"text":"two"},{"text":"three"}]})).is_err());
    assert_eq!(s.value(), stored);
    s.external("push_widget_data",&json!({"widgetId":key,"collection":"log","mode":"upsert","items":[{"id":"1","text":"other"}]})).unwrap();
    assert_eq!(s.library[0].run.rows["log"][0]["text"], "other");
    doc["state"].as_object_mut().unwrap().remove("extra");
    assert!(s.external("upsert_widget",&json!({"widgetId":key,"stageId":"draft-x","commit":true,"manifestJson":doc.to_string()})).is_err());
    assert_eq!(s.library[0].run.state["count"], 21);
}
