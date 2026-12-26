use super::{Env, Map, Result, Runtime, Session, Value, field, json};
use crate::studio::runtime::text;
use chrono::{DateTime, Datelike, Local};

#[derive(Debug, Clone)]
pub(super) struct Gesture {
    pub id: String,
    pub kind: String,
    pub xy: Option<[f32; 4]>,
}
impl Session {
    /// One-shot metadata from the actual egui response. No Windows screen coordinates.
    pub(in crate::studio) fn event(&mut self, id: &str, kind: &str, coords: Option<[f32; 4]>) {
        self.gesture = Some(Gesture {
            id: id.into(),
            kind: kind.into(),
            xy: coords,
        });
    }

    pub(in crate::studio) fn lookup(&self, key: &str) -> Option<Value> {
        if let Some(item) = self.computed.get(key) {
            return Some(item.clone());
        }
        let (base, mut tail) = key.split_at(key.find(['.', '['])?);
        let mut v = self.computed.get(base)?;
        for _ in 0..24 {
            if tail.is_empty() {
                return Some(v.clone());
            }
            if let Some(s) = tail.strip_prefix('.') {
                let (k, rest) = s.split_at(s.find(['.', '[']).unwrap_or(s.len()));
                if k == "length"
                    && rest.is_empty()
                    && let Some(list) = v.as_array()
                {
                    return Some(list.len().into());
                }
                v = v.get(k)?;
                tail = rest;
            } else {
                let (pos, rest) = tail.strip_prefix('[')?.split_once(']')?;
                let list = v.as_array()?;
                let i = pos.parse::<isize>().ok()?;
                let index = if i < 0 {
                    list.len().checked_sub(i.unsigned_abs())?
                } else {
                    i as usize
                };
                v = list.get(index)?;
                tail = rest;
            }
        }
        None
    }
}

fn argument(run: &Runtime, env: &Env<'_>, v: &Value, depth: u8) -> Result<Value> {
    if depth > 12 {
        return Err("Слишком глубокие аргументы сценария".into());
    }
    match v {
        Value::Object(map) => {
            if map.len() > 64 {
                return Err("Слишком много полей в аргументе".into());
            }
            let mut value = Map::new();
            for (k, x) in map {
                value.insert(k.clone(), argument(run, env, x, depth + 1)?);
            }
            Ok(Value::Object(value))
        }
        Value::Array(arr) => arr
            .iter()
            .map(|x| argument(run, env, x, depth + 1))
            .collect::<Result<Vec<_>>>()
            .map(Value::Array),
        _ => Ok(run.resolve(env, v)),
    }
}

impl Runtime {
    pub(super) fn script_parameters(
        &mut self,
        env: &Env<'_>,
        action: &Value,
        now: DateTime<Local>,
    ) -> Result<Value> {
        let name = field(action, "fn");
        let job = action.get("jobResult");
        let foreground = job.is_none()
            && !matches!(
                name,
                "onInit" | "onTick" | "onSettingsChange" | "onSourceData"
            );
        let gesture = self.js.gesture.take().filter(|_| foreground);
        let typed = env.doc["script"]["typedEvents"] == true;
        // A private parameter must not become visible via an interpolated argument.
        let mut projected = self.clone();
        projected
            .settings
            .retain(|k, _| !super::worker::private_key(k));
        projected
            .state
            .retain(|k, _| !super::worker::private_key(k));
        let mut arg = text(&projected.resolve(env, &action["arg"]));
        if let Some(reply) = job {
            if !reply["ok"].is_boolean() {
                return Err("Некорректный ответ на задание сценария".into());
            }
            if arg.is_empty() {
                arg = field(reply, "id").to_owned();
            }
        }
        let args = if action["args"].is_object() {
            argument(&projected, env, &action["args"], 0)?
        } else {
            json!({})
        };
        let kind = gesture.as_ref().map_or("", |g| g.kind.as_str());
        let id = gesture.as_ref().map_or_else(
            || {
                if matches!(name, "onSourceData" | "onSettingsChange") {
                    arg.as_str()
                } else {
                    ""
                }
            },
            |g| g.id.as_str(),
        );
        let mut event = json!({"arg":arg,"args":args,"id":id,"item":env.item,"drop":null});
        if typed {
            event["typed"] = true.into();
            if !env.value.is_null() {
                event["value"] = env.value.clone();
            }
        } else {
            event["value"] = text(env.value).into();
        }
        if !kind.is_empty() {
            event["kind"] = kind.into();
            event["text"] = text(env.value).into();
            if matches!(kind, "pointerDown" | "pointerMove" | "pointerUp") {
                event["isPressed"] = (kind != "pointerUp").into();
            }
        }
        if let Some(coords) = gesture.as_ref().and_then(|g| g.xy) {
            if !coords.iter().all(|n| n.is_finite()) {
                return Err("Некорректные координаты события".into());
            }
            for (k, n) in ["x", "y", "normX", "normY"].into_iter().zip(coords) {
                event[k] = if k.starts_with("norm") {
                    n.clamp(0., 1.)
                } else {
                    n
                }
                .into();
            }
        }
        let mut limits = Map::new();
        if let Some(columns) = env.doc["collections"].as_object() {
            for (key, v) in columns {
                limits.insert(
                    key.clone(),
                    v["maxItems"].as_u64().unwrap_or(200).clamp(1, 500).into(),
                );
            }
        }
        let mut inputs = self.inputs.for_script()?;
        let mut keys = vec!["todos", "drives"];
        if let Some(sources) = env.doc["sources"].as_array() {
            for s in sources {
                if let Some(k) = s["targetCollection"].as_str() {
                    keys.push(k);
                }
            }
        }
        for key in keys {
            if let Some(rows) = self.host.rows(key) {
                inputs["rows"][key] = json!(rows);
            }
        }
        let date = now.format("%Y-%m-%d").to_string();
        let mut environment = json!({
            "widgetId":field(env.doc,"id"),"nowMs":now.timestamp_millis(),"date":date,"isoDate":date,
            "isoDateTime":now.to_rfc3339(),"time":now.format("%H:%M:%S").to_string(),
            "dayOfWeek":now.weekday().num_days_from_sunday(),"timeZone":now.format("%:z").to_string(),
            "locale":"ru-RU","isPreview":self.js.preview,"ambientPlaying":false
        });
        if let Some([w, h]) = self.js.size {
            environment["windowWidth"] = w.into();
            environment["windowHeight"] = h.into();
        }
        if let Some(sources) = self.sources.values.as_object() {
            for k in [
                "sys",
                "device",
                "todo",
                "music",
                "weather",
                "clipboard",
                "calendar",
                "clock",
                "drives",
                "pomodoro",
            ] {
                if let Some(v) = sources.get(k) {
                    environment[k] = v.clone();
                }
            }
        }
        let can_suggest = self.host_live
            && !self.js.preview
            && foreground
            && matches!(kind, "click" | "submit" | "pointerUp");
        self.js.interactive = can_suggest;
        self.js.job_gesture = can_suggest && matches!(kind, "click" | "submit");
        let dictionary = env
            .doc
            .get("i18n")
            .or_else(|| env.doc["locales"].get("ru-RU"));
        let mut data = json!({"state":self.state,"settings":self.settings,"computed":self.js.computed,
            "env":environment,"event":event,"item":env.item,"limits":limits,"rows":self.rows,"serial":self.serial,
            "args":args,"arg":arg,"sources":self.sources.values,"inputs":inputs,"allowCopy":can_suggest,
            "i18n":dictionary});
        if name == "onSourceData"
            && job.is_none()
            && let Some(snapshot) = self.inputs.script_response(&arg)
        {
            data["sourceData"] = snapshot;
        }
        if let Some(reply) = job {
            let mut allowed = json!({});
            for key in [
                "id",
                "jobKey",
                "type",
                "status",
                "ok",
                "cancelled",
                "error",
                "text",
                "data",
                "timedOut",
                "durationMs",
            ] {
                if let Some(v) = reply.get(key) {
                    allowed[key] = v.clone();
                }
            }
            if let Some(model) = reply["meta"]["model"].as_str() {
                allowed["meta"] = json!({"model":model});
            }
            if !super::check_size(&allowed, 0) {
                return Err("Ответ на задание превысил допустимый объём".into());
            }
            data["jobResult"] = allowed;
            if reply["type"] == "file.pick" {
                super::worker::files::attach(&mut data, reply)?;
            }
        }
        super::super::worker::scrub(&mut data);
        // Redacting a nested key from a persisted object would erase it at
        // write-back. Refuse such snapshots instead of truncating user data.
        if self
            .rows
            .iter()
            .any(|(k, v)| data["rows"].get(k).and_then(Value::as_array) != Some(v))
            || self
                .state
                .iter()
                .any(|(k, v)| !super::worker::private_key(k) && data["state"].get(k) != Some(v))
        {
            return Err(
                "Коллекция или состояние содержит закрытое поле. Передача отменена.".into(),
            );
        }
        Ok(data)
    }
}
