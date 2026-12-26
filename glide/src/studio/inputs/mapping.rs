//! Project one bounded input into ephemeral fields and rows. Producers never
//! patch saved widget state, and a partial/invalid document cannot publish.
use super::{Result, field, id, kind, target};
use crate::studio::graph::check_size;
use serde_json::{Map, Value, json};
use std::collections::HashSet;

#[derive(Default, Debug, PartialEq)]
pub(super) struct Data {
    pub state: Map<String, Value>,
    pub collection: Option<(String, Vec<Value>)>,
}
impl Data {
    pub fn bounded(self) -> Result<Self> {
        let len = serde_json::to_vec(&(&self.state, &self.collection))
            .map_err(|_| "Ошибка снимка")?
            .len();
        if len > 5 * 1024 * 1024 {
            return Err("Слишком большой результат чтения (5 МБ)".into());
        }
        Ok(self)
    }
}
pub(super) fn max_items(spec: &Value) -> usize {
    spec["maxItems"].as_u64().unwrap_or(20).clamp(1, 500) as usize
}
pub(super) fn structured(spec: &Value) -> bool {
    !field(spec, "itemsPath").is_empty()
        || ["stateMap", "fieldMap"]
            .iter()
            .any(|k| spec[*k].as_object().is_some_and(|o| !o.is_empty()))
}
fn path<'a>(mut v: &'a Value, raw: &str) -> Option<&'a Value> {
    let mut path = raw.trim().strip_prefix('$').unwrap_or(raw.trim());
    for _ in 0..24 {
        if path.is_empty() {
            return Some(v);
        }
        if let Some(index) = path.strip_prefix('[') {
            let (key, next) = index.split_once(']')?;
            if let Some(key) = key.strip_prefix('\'').and_then(|k| k.strip_suffix('\'')) {
                v = v.get(key)?;
            } else {
                v = v.get(index_number(key)?)?;
            }
            path = next;
        } else {
            path = path.strip_prefix('.').unwrap_or(path);
            let n = path.find(['.', '[']).unwrap_or(path.len());
            let (key, next) = path.split_at(n);
            if key.is_empty() {
                return None;
            }
            v = v.get(key).or_else(|| {
                v.as_object()?
                    .iter()
                    .find(|(k, _)| k.eq_ignore_ascii_case(key))
                    .map(|(_, x)| x)
            })?;
            path = next;
        }
    }
    path.is_empty().then_some(v)
}
fn index_number(key: &str) -> Option<usize> {
    (!key.is_empty() && key.bytes().all(|b| b.is_ascii_digit()))
        .then(|| key.parse().ok())
        .flatten()
}
fn row_value(v: &Value) -> Result<Value> {
    if v.is_null() {
        return Ok("".into());
    }
    if v.is_object() || v.is_array() {
        let s = v.to_string();
        if s.len() > 16384 {
            return Err("Ячейка превышает 16 КБ".into());
        }
        return Ok(Value::from(s));
    }
    if !check_size(v, 0) {
        return Err("Ячейка превышает 16 КБ".into());
    }
    Ok(v.clone())
}
fn mapped(spec: &Value, root: &Value) -> Result<Data> {
    let mut out = Data::default();
    let mut remaining = 1024 * 1024usize;
    if let Some(map) = spec["stateMap"].as_object() {
        for (key, p) in map {
            let value = path(root, p.as_str().unwrap_or(""))
                .ok_or("В JSON отсутствует обязательное поле stateMap")?;
            if !check_size(value, 0) {
                return Err("Слишком сложное поле JSON".into());
            }
            remaining = remaining
                .checked_sub(value.to_string().len())
                .ok_or("Превышен размер снимка JSON")?;
            out.state.insert(
                key.strip_prefix("state.").unwrap_or(key).into(),
                value.clone(),
            );
        }
    }
    if let Some(key) = target(spec) {
        let items = path(root, field(spec, "itemsPath"))
            .and_then(Value::as_array)
            .ok_or("В JSON отсутствует список itemsPath")?;
        let mut rows = Vec::new();
        let mut ids = HashSet::new();
        for (i, item) in items.iter().take(max_items(spec)).enumerate() {
            let mut fields = Map::new();
            if let Some(map) = spec["fieldMap"].as_object().filter(|m| !m.is_empty()) {
                for (name, source) in map {
                    let value = source
                        .as_str()
                        .and_then(|p| path(item, p))
                        .unwrap_or(&Value::Null);
                    fields.insert(name.clone(), row_value(value)?);
                }
            } else if let Some(obj) = item.as_object() {
                for (name, value) in obj.iter().take(64) {
                    if name.len() <= 128 {
                        fields.insert(name.clone(), row_value(value)?);
                    }
                }
            } else {
                fields.insert("text".into(), row_value(item)?);
                fields.insert("title".into(), row_value(item)?);
            }
            let mut row = Value::Object(fields);
            let key = field(&row, "id");
            if key.is_empty() || !ids.insert(key.to_string()) {
                let mut suffix = i + 1;
                let mut key = format!("{}-{suffix}", id(spec));
                while !ids.insert(key.clone()) {
                    suffix += 1;
                    key = format!("{}-{suffix}", id(spec));
                }
                row["id"] = key.into();
            }
            remaining = remaining
                .checked_sub(row.to_string().len())
                .ok_or("Превышен размер списка JSON")?;
            rows.push(row);
        }
        out.collection = Some((key.into(), rows));
    }
    Ok(out)
}
fn put(state: &mut Map<String, Value>, name: &str, id: &str, v: Value) {
    state.insert(name.into(), v.clone());
    state.insert(format!("{name}.{id}"), v);
}
pub(super) fn project(spec: &Value, body: &str) -> Result<Data> {
    let mut out = if structured(spec) || kind(spec) == "httpJson" {
        let value: Value = serde_json::from_str(body).map_err(|_| "Ожидается полный JSON")?;
        let mut d = mapped(spec, &value)?;
        if kind(spec) == "httpJson" && !structured(spec) && target(spec).is_none() {
            if !check_size(&value, 0) {
                return Err("Проверьте карту полей JSON".into());
            }
            d.state.insert(id(spec).into(), value);
        }
        d
    } else {
        let mut d = Data::default();
        if let Some(key) = target(spec) {
            let rows = body
                .lines()
                .filter(|s| !s.trim().is_empty())
                .take(max_items(spec))
                .enumerate()
                .map(|(i, s)| json!({"id":format!("{}-{}",id(spec),i+1),"text":s,"index":i+1}))
                .collect();
            d.collection = Some((key.into(), rows));
        }
        d
    };
    if kind(spec) == "fileText" {
        let key = field(spec, "stateKey");
        let key = if key.is_empty() {
            id(spec)
        } else {
            key.strip_prefix("state.").unwrap_or(key)
        };
        put(&mut out.state, "fileText", id(spec), body.into());
        put(
            &mut out.state,
            "fileLineCount",
            id(spec),
            Value::from(body.lines().count()),
        );
        out.state.insert(key.into(), body.into());
        out.state.insert("fileContent".into(), body.into());
    }
    out.bounded()
}
