//! Validate outputs again in the parent. The guest never approves its own proposals.
use super::{Env, Result, Runtime, Value, field, json, worker};
use crate::studio::{graph, host, rhythm};
use std::time::Instant;

// DeskBox 1.6.5 CustomWidgetAiAndLocalActionExecutor, audio intents used by
// the bundled handlers. They only set a local caption. No path, URL, device,
// executable, media payload or arbitrary track is ever accepted or resolved.
fn visual_signal(a: &Value) -> Result<()> {
    let invalid = "Виджет запросил неподдерживаемый звуковой сигнал";
    let fields = a.as_object().ok_or(invalid)?;
    let only = |allowed: &[&str]| {
        fields
            .keys()
            .all(|key| key == "type" || allowed.contains(&key.as_str()))
    };
    let level = |v: &Value| {
        v.as_u64()
            .or_else(|| {
                let s = v.as_str()?;
                (s.len() <= 3 && s.bytes().all(|b| b.is_ascii_digit()))
                    .then(|| s.parse::<u64>().ok())?
            })
            .is_some_and(|n| n <= 100)
    };
    let track = matches!(field(a, "trackId"), "ambient" | "sub");
    let valid = match field(a, "type") {
        "audio.cue" => {
            let cue = match (a.get("cue"), a.get("value")) {
                (Some(v), None) | (None, Some(v)) => v.as_str(),
                _ => None,
            };
            only(&["cue", "value", "volume"])
                && matches!(cue, Some("tick" | "soft" | "pop" | "complete" | "bell"))
                && a.get("volume").is_none_or(level)
        }
        "audio.play" => {
            only(&["trackId", "src", "loop", "volume"])
                && track
                && matches!(field(a, "src"), "noise:rain" | "noise:brown" | "noise:pink")
                && a.get("loop").is_none_or(Value::is_boolean)
                && a.get("volume").is_none_or(level)
        }
        "audio.stop" => only(&["trackId"]) && track,
        "audio.stopAll" => only(&[]),
        "audio.setVolume" => only(&["trackId", "value"]) && track && level(&a["value"]),
        _ => false,
    };
    if valid { Ok(()) } else { Err(invalid.into()) }
}

/// Only the host selects a model or destination. Guests may request one
/// reviewed text prompt, or cancellation of a job in the same widget.
pub(super) fn validate_job(a: &Value, allow_cancel: bool) -> Result<()> {
    let err = "Неверное задание для модели";
    let Some(map) = a.as_object() else {
        return Err(err.into());
    };
    if !graph::key(field(a, "jobKey")) {
        return Err(err.into());
    }
    if allow_cancel && a["type"] == "job.cancel" && map.len() == 2 {
        return Ok(());
    }
    let prompt = field(a, "prompt");
    let computed = prompt
        .strip_prefix("${$computed.")
        .or_else(|| prompt.strip_prefix("${computed."))
        .and_then(|s| s.strip_suffix('}'))
        .is_some_and(graph::key);
    let guard_ok = match &a["guard"] {
        Value::Null | Value::Bool(_) => true,
        Value::String(s) => s == "${state.pendingSourceText != ''}",
        _ => false,
    };
    if a["type"] != "ai.run"
        || !map.keys().all(|k| {
            matches!(
                k.as_str(),
                "type" | "jobKey" | "prompt" | "onComplete" | "guard"
            )
        })
        || !worker::function_name(field(a, "onComplete"))
        || !guard_ok
        || prompt.trim().is_empty()
        || !graph::fits_text(prompt, 65536)
        || prompt.contains('\0')
        || (prompt.contains("${") && !computed)
    {
        return Err(err.into());
    }
    Ok(())
}

impl Runtime {
    pub(super) fn check_data(&mut self, before: &Runtime) -> Result<()> {
        // Never expose hidden settings to the worker or accept an authored change
        // to a hidden setting. Administrative host data remains in its owner.
        for map in [&self.settings, &self.state] {
            if map.keys().any(|k| worker::private_key(k)) {
                return Err("Изменение закрытого поля запрещено".into());
            }
        }
        if self
            .settings
            .iter()
            .any(|(k, v)| !graph::key(k) || v.is_array() || v.is_object())
        {
            return Err("Некорректный параметр сценария".into());
        }
        for (prev, next) in [
            (&before.state, &mut self.state),
            (&before.settings, &mut self.settings),
        ] {
            for (k, v) in prev {
                if worker::private_key(k) {
                    next.insert(k.clone(), v.clone());
                }
            }
        }
        // A partial set, e.g. an over-cap collection left by a previous manifest,
        // must not allow a script to silently discard the user's rows.
        for (name, items) in &before.rows {
            if !self.rows.contains_key(name) && !items.is_empty() {
                return Err("Сценарий потерял часть коллекции".into());
            }
        }
        Ok(())
    }
    pub(super) fn apply_actions(&mut self, doc: &Value, result: &Value) -> Result<()> {
        let foreground =
            std::mem::take(&mut self.js.interactive) && self.host_live && !self.js.preview;
        let job_gesture = std::mem::take(&mut self.js.job_gesture) && foreground;
        let after = self.js.after_script.take();
        let handling_source = std::mem::take(&mut self.js.handling_source);
        if after.is_some() && result["invoked"] != true {
            return Err("Обработчик запроса не выполнен".into());
        }
        let empty = Value::Array(Vec::new());
        let value = result.get("actions").unwrap_or(&empty);
        let actions = value
            .as_array()
            .filter(|v| v.len() <= 16)
            .ok_or("Неверный список запросов сценария")?;
        let env = Env {
            doc,
            item: &Value::Null,
            value: &Value::Null,
        };
        let mut requested = false;
        for action in actions.iter().chain(after.iter()) {
            let kind = field(action, "type");
            match kind {
                k if k.starts_with("audio.") => {
                    visual_signal(action)?;
                    self.js.silent_audio = true;
                }
                "popover.open" | "popover.close" | "popover.toggle" => {
                    if kind != "popover.close"
                        && !doc["popovers"][field(action, "popoverId")].is_object()
                    {
                        return Err("Неизвестная всплывающая панель".into());
                    }
                    self.dispatch(&env, &json!({"type":kind,"popoverId":action["popoverId"]}))?;
                }
                k if rhythm::ACTIONS.contains(&k) && rhythm::enabled(doc) => {
                    let value = action
                        .get("value")
                        .or_else(|| action.get("arg"))
                        .unwrap_or(&Value::Null);
                    if value.is_object() || value.is_array() {
                        return Err("Проверьте значение таймера".into());
                    }
                    self.timer(k, value)?;
                }
                "script.run" => {
                    // One local follow-up, such as Pomodoro's refreshView. A fresh
                    // worker has no inherited gesture and cannot chain a third call.
                    let name = field(action, "fn");
                    if !foreground
                        || actions.len() != 1
                        || after.is_some()
                        || action.as_object().is_none_or(|m| m.len() != 2)
                        || !worker::function_name(name)
                        || matches!(
                            name,
                            "onInit" | "onTick" | "onSourceData" | "onSettingsChange"
                        )
                    {
                        return Err("Повторный вызов сценария запрещён".into());
                    }
                    self.js.gesture = None;
                    self.begin_js(&env, &json!({"fn":name}))?;
                }
                "ai.run" | "job.cancel" => {
                    if !job_gesture || requested {
                        return Err(
                            "Каждый запрос к модели требует отдельного нажатия в рабочем виджете"
                                .into(),
                        );
                    }
                    validate_job(action, true)?;
                    requested = true;
                    self.dispatch(&env, action)?;
                }
                k if host::supports(doc, k) => {
                    if requested {
                        return Err("Подтверждайте действия по одному".into());
                    }
                    requested = true;
                    if !foreground {
                        return Err(
                            "Для этого действия требуется нажатие в работающем виджете".into()
                        );
                    }
                    // Guest-provided values are literal. Never reinterpret a string
                    // as a request to interpolate a different host-side field.
                    if action.to_string().contains("${") {
                        return Err("В запросе действия допустим только готовый текст".into());
                    }
                    let mut payload = action.clone();
                    if let Some(date) = action.get("dueIso") {
                        payload["dueDate"] = date.clone();
                    }
                    self.request_action(&env, &payload)?;
                }
                "source.refresh" => {
                    let target = field(action, "targetId");
                    if !graph::key(target)
                        || !graph::list(doc, "sources")
                            .iter()
                            .any(|s| crate::studio::inputs::id(s) == target)
                    {
                        return Err(
                            "Запрос обновления не относится к объявленному источнику".into()
                        );
                    }
                    if !handling_source
                        && self.host_live
                        && !self.js.preview
                        && self.js.refresh.is_none()
                    {
                        self.js.refresh = Some((target.to_owned(), Instant::now()));
                    }
                }
                _ => return Err("Неподдерживаемое действие сценария".into()),
            }
        }
        Ok(())
    }
}
