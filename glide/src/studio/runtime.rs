use super::{
    Result,
    graph::{field, list},
};
use chrono::{Local, Utc};
use serde::{Deserialize, Serialize};
use serde_json::{Map, Value, json};
use std::collections::BTreeMap;

#[derive(Clone, Default, Deserialize, Serialize)]
#[serde(default)]
pub(super) struct Runtime {
    pub state: Map<String, Value>,
    pub settings: Map<String, Value>,
    pub rows: BTreeMap<String, Vec<Value>>,
    pub serial: u64,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub rhythm: Option<Box<super::rhythm::Rhythm>>,
    #[serde(skip)]
    pub popover: String,
    #[serde(skip)]
    pub error: String,
    #[serde(skip)]
    pub tables: super::table::Tables,
    #[serde(skip)]
    pub js: super::script::Session,
    #[serde(skip)]
    pub pick: Option<super::picker::Pick>,
    #[serde(skip)]
    pub inference: super::inference::Service,
    #[serde(skip)]
    pub sources: super::sources::Sources,
    #[serde(skip)]
    pub bin: super::bin_ui::Card,
    #[serde(skip)]
    pub inputs: super::inputs::Inputs,
    #[serde(skip)]
    pub host: super::host::Access,
    #[serde(skip)]
    pub host_live: bool,
    #[serde(skip)]
    pub calendar: super::countdown::Calendar,
    #[serde(skip)]
    pub edited_setting: Option<String>,
}

pub(super) fn text(v: &Value) -> String {
    match v {
        Value::Bool(b) => b.to_string(),
        Value::Number(n) => n.to_string(),
        Value::String(t) => t.to_owned(),
        _ => String::new(),
    }
}
pub(super) fn number(v: &Value) -> Option<f64> {
    v.as_f64()
        .or_else(|| v.as_str()?.parse().ok())
        .filter(|v| v.is_finite())
}
fn numeric(n: f64) -> Value {
    if n.fract() == 0. && n.abs() < 9e15 {
        Value::from(n as i64)
    } else {
        Value::from(n)
    }
}
pub(super) fn truth(v: &Value) -> bool {
    match v {
        Value::String(s) => !matches!(s.as_str(), "" | "0" | "false"),
        Value::Number(n) => n.as_f64() != Some(0.0),
        Value::Bool(v) => *v,
        _ => false,
    }
}
pub(super) fn state_key(name: &str) -> &str {
    name.strip_prefix("state.").unwrap_or(name)
}
fn scalar(v: &Value) -> Result<()> {
    if v.is_object()
        || v.is_array()
        || v.as_str()
            .is_some_and(|s| !super::graph::fits_text(s, 16384))
    {
        Err("Слишком длинное или составное значение поля".into())
    } else {
        Ok(())
    }
}
pub(super) struct Env<'a> {
    pub doc: &'a Value,
    pub item: &'a Value,
    pub value: &'a Value,
}

impl Runtime {
    pub fn visible_state(&self, key: &str) -> Option<&Value> {
        self.inputs.state(key).or_else(|| self.state.get(key))
    }
    pub fn records(&self, key: &str) -> &[Value] {
        if let Some(k) = key.strip_prefix("$ai.")
            && matches!(k, "providers" | "daily28")
        {
            return self
                .inputs
                .state(&key[1..])
                .and_then(Value::as_array)
                .map_or(&[], Vec::as_slice);
        }
        self.host
            .rows(key)
            .or_else(|| self.calendar.rows(key))
            .or_else(|| self.inputs.rows(key))
            .unwrap_or_else(|| self.rows.get(key).map_or(&[][..], Vec::as_slice))
    }
    pub fn new(doc: &Value) -> Self {
        let mut run = Self::default();
        if let Some(values) = doc["state"].as_object() {
            run.state = values.clone();
        }
        for s in list(doc, "settings") {
            run.settings
                .insert(field(s, "key").to_owned(), s["default"].clone());
        }
        run
    }
    pub fn merged(&self, doc: &Value) -> Self {
        let mut run = Self::new(doc);
        for (k, v) in &self.state {
            if run.state.contains_key(k) {
                run.state.insert(k.clone(), v.clone());
            }
        }
        for (k, v) in &self.settings {
            if run.settings.contains_key(k) {
                run.settings.insert(k.clone(), v.clone());
            }
        }
        run.rows = self.rows.clone();
        run.serial = self.serial;
        if super::rhythm::enabled(doc) {
            run.rhythm = self.rhythm.clone();
        }
        run
    }
    // Only simple expressions in interpolation slots. The parser has no host functions.
    pub fn resolve(&self, env: &Env<'_>, v: &Value) -> Value {
        let Some(s) = v.as_str() else {
            return if v.is_object() || v.is_array() {
                Value::Null
            } else {
                v.clone()
            };
        };
        let mut budget = 128;
        if let Some(inner) = s.strip_prefix("${").and_then(|s| s.strip_suffix('}'))
            && !inner.contains('}')
        {
            return self.eval(env, inner.trim(), 0, &mut budget);
        }
        let mut rest = s;
        let mut out = String::new();
        while let Some((prefix, tail)) = rest.split_once("${") {
            let Some((expr, next)) = tail.split_once('}') else {
                break;
            };
            out.push_str(prefix);
            out.push_str(&text(&self.eval(env, expr.trim(), 0, &mut budget)));
            if out.len() > 3 * 16384 || budget == 0 {
                return Value::Null;
            }
            rest = next;
        }
        out.push_str(rest);
        if !super::graph::fits_text(&out, 16384) {
            Value::Null
        } else {
            Value::String(out)
        }
    }
    fn eval(&self, env: &Env<'_>, expr: &str, depth: u8, budget: &mut usize) -> Value {
        if depth >= 12 || *budget == 0 || expr.len() > 1024 {
            return Value::Null;
        }
        *budget -= 1;
        let mut ev = |s: &str| self.eval(env, s.trim(), depth + 1, budget);
        if let Some((test, a, b)) = condition(expr) {
            return if truth(&ev(test)) { ev(a) } else { ev(b) };
        }
        for op in [
            "||", "&&", "==", "!=", ">=", "<=", ">", "<", "+", "-", "*", "/",
        ] {
            if let Some((a, b)) = split(expr, op)
                && !a.trim().is_empty()
            {
                let x = ev(a);
                if op == "||" {
                    return if truth(&x) { x } else { ev(b) };
                }
                if op == "&&" {
                    return if truth(&x) { ev(b) } else { Value::Bool(false) };
                }
                let y = ev(b);
                if matches!(op, "==" | "!=") {
                    return Value::Bool((text(&x) == text(&y)) == (op == "=="));
                }
                let Some((a, b)) = number(&x).zip(number(&y)) else {
                    return Value::Null;
                };
                return match op {
                    ">" => Value::Bool(a > b),
                    "<" => Value::Bool(a < b),
                    ">=" => Value::Bool(a >= b),
                    "<=" => Value::Bool(a <= b),
                    "+" => numeric(a + b),
                    "-" => numeric(a - b),
                    "*" => numeric(a * b),
                    "/" if b != 0. => numeric(a / b),
                    _ => Value::Null,
                };
            }
        }
        if let Some(s) = expr.strip_prefix('!') {
            return Value::Bool(!truth(&ev(s)));
        }
        if let Some((function, params)) = expr.strip_suffix(')').and_then(|s| s.split_once('(')) {
            if super::zones::NAMES
                .iter()
                .any(|f| f.eq_ignore_ascii_case(function))
            {
                let args = arguments(params)
                    .into_iter()
                    .take(4)
                    .map(ev)
                    .collect::<Vec<_>>();
                return super::zones::call(function, &args, Utc::now(), "ru-RU");
            }
            if function.is_empty() && split(params, ")").is_none() {
                return ev(params);
            }
            if function == "round" {
                let (input, places) = params.rsplit_once(',').unwrap_or((params, "0"));
                let factor = 10f64.powi(
                    places
                        .trim()
                        .parse::<i32>()
                        .unwrap_or_default()
                        .clamp(0, 12),
                );
                return number(&ev(input))
                    .map_or(Value::Null, |v| numeric((v * factor).round() / factor));
            }
            if matches!(
                function,
                "sum" | "avg" | "min" | "max" | "count" | "countIf"
            ) {
                let mut args = params
                    .split(',')
                    .map(|s| s.trim().trim_matches(['\'', '"']));
                let collection = args.next().unwrap_or_default();
                let rows = self.records(collection);
                let key = args.next().unwrap_or_default();
                let value = args.next();
                if function == "count" {
                    return Value::from(rows.len());
                }
                if function == "countIf" {
                    return Value::from(
                        rows.iter()
                            .filter(|r| {
                                value.map_or_else(
                                    || truth(&r[key]),
                                    |v| text(&r[key]).to_lowercase() == v.to_lowercase(),
                                )
                            })
                            .count(),
                    );
                }
                let data = rows
                    .iter()
                    .filter_map(|r| number(&r[key]))
                    .collect::<Vec<_>>();
                return match function {
                    "sum" => numeric(data.iter().sum()),
                    "avg" if !data.is_empty() => {
                        numeric(data.iter().sum::<f64>() / data.len() as f64)
                    }
                    "min" => data
                        .into_iter()
                        .reduce(f64::min)
                        .map_or(Value::Null, numeric),
                    "max" => data
                        .into_iter()
                        .reduce(f64::max)
                        .map_or(Value::Null, numeric),
                    _ => Value::Null,
                };
            }
        }
        if let Some(s) = expr.strip_prefix('(').and_then(|s| s.strip_suffix(')')) {
            return ev(s);
        }
        if let Some(s) = expr.strip_prefix('\'').and_then(|s| s.strip_suffix('\'')) {
            return Value::from(s);
        }
        if let Some(s) = expr.strip_prefix('"').and_then(|s| s.strip_suffix('"')) {
            return Value::from(s);
        }
        if let Ok(n) = expr.parse::<f64>() {
            return numeric(n);
        }
        if let Some(name) = expr
            .strip_prefix("collections.")
            .and_then(|s| s.strip_suffix(".count"))
        {
            return Value::from(self.records(name).len());
        }
        if expr == "$time.date" {
            return Value::from(Local::now().date_naive().to_string());
        }
        if let Some(k) = expr.strip_prefix("$i18n.") {
            return env.doc["i18n"]
                .get(k)
                .filter(|v| v.is_string())
                .cloned()
                .unwrap_or_default();
        }
        let v = if let Some(key) = expr
            .strip_prefix("state.")
            .or_else(|| expr.strip_prefix("$state."))
        {
            self.visible_state(key)
        } else if let Some(key) = expr.strip_prefix("$settings.") {
            self.settings.get(key)
        } else if let Some(key) = expr.strip_prefix("$item.") {
            env.item.get(key)
        } else if let Some(key) = expr
            .strip_prefix("$computed.")
            .or_else(|| expr.strip_prefix("computed."))
        {
            if let Some(v) = self.js.lookup(key) {
                return v;
            }
            let formula = &env.doc["computed"][key];
            let raw = formula
                .as_str()
                .unwrap_or_else(|| field(formula, "expression"));
            return ev(raw
                .strip_prefix("${")
                .and_then(|s| s.strip_suffix('}'))
                .unwrap_or(raw));
        } else {
            match expr {
                "true" => return Value::Bool(true),
                "false" => return Value::Bool(false),
                "$value" => Some(env.value),
                "$clock.fullTime" => {
                    return Value::from(Local::now().format("%H:%M:%S").to_string());
                }
                "$clock.time" => return Value::from(Local::now().format("%H:%M").to_string()),
                "$clock.date" => return Value::from(Local::now().format("%d.%m.%Y").to_string()),
                "$clock.utcTime" => return Value::from(Utc::now().format("%H:%M:%S").to_string()),
                "$clock.unixSeconds" => return Value::from(Utc::now().timestamp()),
                "$clock.iso" => return Value::from(Local::now().to_rfc3339()),
                _ if expr.starts_with("$ai.") => self.inputs.state(&expr[1..]),
                _ => self.sources.get(expr),
            }
        };
        v.filter(|v| !v.is_object() && !v.is_array())
            .cloned()
            .unwrap_or_default()
    }
    pub fn allows(&self, env: &Env<'_>, v: &Value) -> bool {
        v.is_null() || truth(&self.resolve(env, v))
    }
    pub fn dispatch(&mut self, env: &Env<'_>, actions: &Value) -> Result<()> {
        if actions.is_null() {
            return Ok(());
        }
        let items = actions
            .as_array()
            .map_or(std::slice::from_ref(actions), Vec::as_slice);
        // Commit an event as a single transaction. A failed save must not clear the input.
        let mut next = self.clone();
        for (index, action) in items.iter().take(32).enumerate() {
            if field(action, "type") == "script.run" {
                let follow = index + 2 == items.len() && items[index + 1]["type"] == "ai.run";
                if index + 1 == items.len() || follow {
                    if !next.allows(env, &action["guard"]) {
                        break;
                    }
                    let mut safe = action.clone();
                    if let Some(map) = safe.as_object_mut() {
                        map.remove("jobResult");
                        map.remove("afterScript");
                        if follow {
                            map.insert("afterScript".into(), items[index + 1].clone());
                        }
                    }
                    next.begin_js(env, &safe)?;
                    break;
                }
                return Err("Сценарий должен завершать список действий".into());
            }
            if !next.allows(env, &action["guard"]) {
                continue;
            }
            next.apply(env, action)?;
            if !next.within_quota() {
                return Err("Превышен лимит данных виджета в 512 КБ".into());
            }
        }
        next.invalidate_dates();
        *self = next;
        Ok(())
    }
    pub fn within_quota(&self) -> bool {
        serde_json::to_vec(self).is_ok_and(|data| data.len() <= 512 * 1024)
    }
    fn apply(&mut self, env: &Env<'_>, action: &Value) -> Result<()> {
        let kind = field(action, "type");
        let key = state_key(field(action, "key"));
        let val = self.resolve(env, &action["value"]);
        if (kind.starts_with("state.") || kind == "text.transform")
            && self.inputs.state(key).is_some()
        {
            return Err("Поле источника доступно только для чтения".into());
        }
        if kind.starts_with("collection.")
            && (self.inputs.rows(field(action, "collection")).is_some()
                || self.host.rows(field(action, "collection")).is_some())
        {
            return Err("Записи источника доступны только для чтения".into());
        }
        let current = self.state.get(key).unwrap_or(&Value::Null);
        let next = match kind {
            k if super::host::supports(env.doc, k) => return self.request_action(env, action),
            k if super::rhythm::ACTIONS.contains(&k) && super::rhythm::enabled(env.doc) => {
                let value = if val.is_null() {
                    self.resolve(env, &action["arg"])
                } else {
                    val
                };
                return self.timer(k, &value);
            }
            "file.pick" => return self.request_pick(action),
            "ai.run" | "job.cancel" => return self.inference_action(env, action),
            "ai.refresh" => {
                let spec = list(env.doc, "sources")
                    .iter()
                    .find(|x| x["type"] == "aiMonitor")
                    .ok_or("Подключите журнал статистики")?;
                return self.inputs.request_refresh(super::inputs::id(spec));
            }
            "countdown.upsert" | "countdown.delete" | "countdown.pin" => {
                return self.edit_countdown(env, action);
            }
            "source.refresh" => {
                let name = field(action, "targetId");
                let spec = super::graph::list(env.doc, "sources")
                    .iter()
                    .find(|s| super::inputs::id(s) == name)
                    .ok_or("Источник с таким именем не объявлен")?;
                match field(spec, "type") {
                    "deviceState" | "systemMetrics" | "clock" | "calendar" => {
                        self.sources.invalidate()
                    }
                    "weather" | "todo" | "music" | "storageDrives"
                        if self.host.granted(field(spec, "type")) =>
                    {
                        self.sources.invalidate()
                    }
                    _ => self.inputs.request_refresh(name)?,
                }
                return Ok(());
            }
            "script.run" => return self.begin_js(env, action),
            "state.set" => val,
            "state.toggle" => Value::Bool(!truth(current)),
            "state.increment" => {
                let step = if val.is_null() {
                    self.resolve(env, &action["delta"])
                } else {
                    val
                };
                let delta = if step.is_null() {
                    1.
                } else {
                    number(&step).ok_or("Неверный шаг счётчика")?
                };
                let n = numeric(number(current).unwrap_or_default() + delta);
                if n.is_null() {
                    return Err("Число вне диапазона".into());
                }
                n
            }
            "settings.set" => {
                scalar(&val)?;
                return self.set_preference(key, val);
            }
            "text.transform" => {
                let raw = text(&self.resolve(env, &action["text"]));
                match field(action, "format") {
                    "upper" => Value::from(raw.to_uppercase()),
                    "lower" => Value::from(raw.to_lowercase()),
                    "trim" => Value::from(raw.trim()),
                    "wordCount" => Value::from(raw.split_whitespace().count()),
                    "jsonPretty" | "jsonMinify" => {
                        let data: Value =
                            serde_json::from_str(&raw).map_err(|_| "Проверьте формат JSON")?;
                        let result = if field(action, "format") == "jsonPretty" {
                            serde_json::to_string_pretty(&data)
                        } else {
                            serde_json::to_string(&data)
                        };
                        Value::from(result.map_err(|e| e.to_string())?)
                    }
                    _ => return Err("Неизвестное преобразование текста".into()),
                }
            }
            "popover.open" | "popover.close" | "popover.toggle" => {
                let name = field(action, "popoverId");
                if kind == "popover.close" || (kind == "popover.toggle" && self.popover == name) {
                    self.popover.clear();
                } else {
                    self.popover = name.to_owned();
                }
                return Ok(());
            }
            "collection.prepend" | "collection.append" | "collection.remove"
            | "collection.clear" | "collection.update" => {
                let name = field(action, "collection");
                let cap = env.doc["collections"][name]["maxItems"]
                    .as_u64()
                    .unwrap_or(200)
                    .clamp(1, 500) as usize;
                let mut fields = Map::new();
                if let Some(obj) = ["item", "fields", "value"]
                    .into_iter()
                    .find_map(|k| action[k].as_object())
                {
                    if obj.len() > 32 {
                        return Err("В записи больше 32 полей".into());
                    }
                    for (k, v) in obj {
                        let cell = self.resolve(env, v);
                        scalar(&cell)?;
                        if k != "id" {
                            fields.insert(k.clone(), cell);
                        }
                    }
                }
                let target = self.resolve(env, &action["targetId"]);
                let rows = self.rows.entry(name.to_owned()).or_default();
                match kind {
                    "collection.clear" => rows.clear(),
                    "collection.remove" | "collection.update" => {
                        let pos = rows
                            .iter()
                            .position(|r| !target.is_null() && r["id"] == target)
                            .ok_or("Запись не найдена")?;
                        if kind == "collection.remove" {
                            rows.remove(pos);
                        } else {
                            rows[pos]
                                .as_object_mut()
                                .ok_or("Запись повреждена")?
                                .extend(fields);
                        }
                    }
                    _ => {
                        if fields.is_empty() {
                            return Err("В записи нет полей".into());
                        }
                        if rows.len() >= cap {
                            return Err("В коллекции больше нет места".into());
                        }
                        self.serial = self
                            .serial
                            .checked_add(1)
                            .ok_or("Достигнут предел записей")?;
                        fields.insert("id".into(), json!(self.serial.to_string()));
                        rows.insert(
                            if kind == "collection.append" {
                                rows.len()
                            } else {
                                0
                            },
                            Value::Object(fields),
                        );
                    }
                }
                return Ok(());
            }
            _ => return Err("Действие недоступно".into()),
        };
        scalar(&next)?;
        self.state.insert(key.to_owned(), next);
        Ok(())
    }
}

// Quoted clock formats can contain colons, question marks and commas. Split
// nested conditionals at their matching colon rather than the last colon.
fn condition(s: &str) -> Option<(&str, &str, &str)> {
    let mut paren = 0u32;
    let mut nested = 0u32;
    let mut first = None;
    let mut quote = None;
    let mut escaped = false;
    for (i, c) in s.char_indices() {
        if let Some(q) = quote {
            if escaped {
                escaped = false
            } else if c == '\\' {
                escaped = true
            } else if c == q {
                quote = None
            }
            continue;
        }
        match c {
            '\'' | '"' => quote = Some(c),
            '(' => paren += 1,
            ')' => paren = paren.saturating_sub(1),
            '?' if paren == 0 => {
                first.get_or_insert(i);
                nested += 1;
            }
            ':' if paren == 0 && nested > 0 => {
                nested -= 1;
                if nested == 0 {
                    let start = first?;
                    return Some((&s[..start], &s[start + 1..i], &s[i + 1..]));
                }
            }
            _ => (),
        }
    }
    None
}
fn arguments(mut s: &str) -> Vec<&str> {
    if s.trim().is_empty() {
        return vec![];
    }
    let mut args = Vec::new();
    while let Some((l, r)) = split(s, ",") {
        if args.len() >= 32 {
            return vec![];
        }
        args.push(r.trim());
        s = l;
    }
    args.push(s.trim());
    args.reverse();
    args
}

// Find an operator outside string literals and parentheses.
fn split<'a>(s: &'a str, op: &str) -> Option<(&'a str, &'a str)> {
    let mut quote = None;
    let mut depth = 0usize;
    let mut found = None;
    for (i, c) in s.char_indices() {
        if let Some(q) = quote {
            if c == q {
                quote = None;
            }
        } else if matches!(c, '\'' | '"') {
            quote = Some(c);
        } else if c == '(' {
            depth += 1;
        } else if c == ')' {
            depth = depth.saturating_sub(1);
        } else if depth == 0 && s[i..].starts_with(op) {
            found = Some((&s[..i], &s[i + op.len()..]));
        }
    }
    found
}
