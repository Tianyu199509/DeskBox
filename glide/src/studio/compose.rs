//! Expand named v1 components with per-instance state and event actions.
//! Only the compiled graph runs; the editable definition survives round trips.
use super::{
    Result,
    graph::{check_size, field},
    package,
    runtime::text,
};
use serde_json::{Map, Value};
use std::collections::HashSet;

fn key(s: &str) -> bool {
    !s.is_empty() && s.len() <= 120 && s.bytes().all(|c| c.is_ascii_alphanumeric() || c == b'_')
}
fn replace(s: &mut String, from: &str, to: &str) -> Result<()> {
    let growth = to.len().saturating_sub(from.len()) * s.matches(from).count();
    if s.len() + growth > 16384 {
        return Err("Слишком длинная подстановка компонента".into());
    }
    *s = s.replace(from, to);
    Ok(())
}
fn substitute(v: &mut Value, prefix: &str, props: &Map<String, Value>) -> Result<()> {
    match v {
        Value::String(s) => {
            replace(s, "$local.", &format!("state.{prefix}__"))?;
            for (key, value) in props {
                let token = format!("${{$props.{key}}}");
                if *s == token {
                    *v = value.clone();
                    return Ok(());
                }
                replace(s, &token, &text(value))?;
            }
        }
        Value::Object(o) => {
            for child in o.values_mut() {
                substitute(child, prefix, props)?;
            }
        }
        Value::Array(a) => {
            for child in a {
                substitute(child, prefix, props)?;
            }
        }
        _ => {}
    }
    Ok(())
}
fn rewrite(id: &mut Value, parent: &str, root: &str) -> Result<()> {
    let name = id
        .as_str()
        .filter(|s| key(s))
        .ok_or("Некорректная ссылка в компоненте")?;
    *id = Value::from(if name == root {
        parent.to_owned()
    } else {
        format!("{parent}__{name}")
    });
    Ok(())
}

fn inline(
    actions: &Value,
    events: &Value,
    stack: &mut HashSet<String>,
    out: &mut Vec<Value>,
    budget: &mut usize,
) -> Result<()> {
    let actions = actions
        .as_array()
        .map_or(std::slice::from_ref(actions), Vec::as_slice);
    for a in actions {
        *budget = budget
            .checked_sub(1)
            .ok_or("Слишком много связанных действий")?;
        if out.len() >= 32 {
            return Err("Событие разворачивается более чем в 32 действия".into());
        }
        if field(a, "type") == "event.emit" {
            let name = field(a, "name");
            if !key(name)
                || stack.len() >= 8
                || !stack.insert(name.to_owned())
                || a.get("guard").is_some()
            {
                return Err("Рекурсивное или неподдерживаемое событие".into());
            }
            inline(
                events.get(name).ok_or("Неизвестное событие")?,
                events,
                stack,
                out,
                budget,
            )?;
            stack.remove(name);
        } else {
            out.push(a.clone());
        }
    }
    Ok(())
}

pub(super) fn expand(source: &Value) -> Result<Value> {
    if !source.is_object() || !check_size(source, 0) {
        return Err("Проверьте поля и размер манифеста".into());
    }
    let mut doc = source.clone();
    let root = doc.as_object_mut().ok_or("Нужен объект манифеста")?;
    let components = root.remove("components").unwrap_or_default();
    let events = root.remove("events").unwrap_or_default();
    let mut limit = package::MAX;
    for _ in 0..64 {
        let Some((id, instance)) = doc["elements"]
            .as_object()
            .and_then(|o| {
                o.iter()
                    .find(|(_, node)| field(node, "type") == "Component")
            })
            .map(|(id, n)| (id.clone(), n.clone()))
        else {
            break;
        };
        let class = field(&instance, "component");
        let def = &components[class];
        let declared = field(def, "root");
        if !key(class)
            || !key(&id)
            || id.matches("__").count() > 6
            || !def["elements"][declared].is_object()
        {
            return Err(format!("Не удалось развернуть компонент {id}"));
        }
        let mut props = def["params"].as_object().cloned().unwrap_or_default();
        if let Some(args) = instance["props"].as_object() {
            props.extend(args.clone());
        }
        if props.len() > 32
            || props
                .iter()
                .any(|(k, v)| !key(k) || v.is_object() || v.is_array() || v.is_null())
        {
            return Err(format!("Проверьте параметры компонента {id}"));
        }
        if let Some(local) = def["state"].as_object() {
            if !doc["state"].is_null() && !doc["state"].is_object() {
                return Err("Некорректный state".into());
            }
            for (name, v) in local {
                let generated = format!("{id}__{name}");
                if !key(name) || doc["state"].get(&generated).is_some() {
                    return Err("Конфликт имён локального состояния".into());
                }
                limit = limit
                    .checked_sub(v.to_string().len())
                    .ok_or("Слишком большой компонент")?;
                doc["state"][generated] = v.clone();
            }
        }
        let nodes = doc["elements"]
            .as_object_mut()
            .ok_or("Нет карты элементов")?;
        nodes.remove(&id);
        for (name, source_node) in def["elements"]
            .as_object()
            .ok_or("Нет элементов компонента")?
        {
            let mut node = source_node.clone();
            substitute(&mut node, &id, &props)?;
            for k in ["children", "hoverActions"] {
                if let Some(children) = node.get_mut(k).and_then(Value::as_array_mut) {
                    for child in children {
                        rewrite(child, &id, declared)?;
                    }
                }
            }
            if let Some(child) = node.get_mut("itemTemplate") {
                rewrite(child, &id, declared)?;
            }
            let dest = if name == declared {
                id.clone()
            } else {
                format!("{id}__{name}")
            };
            if !key(name) || nodes.len() >= 256 || nodes.contains_key(&dest) {
                return Err("Конфликт или лимит элементов компонента".into());
            }
            limit = limit
                .checked_sub(node.to_string().len())
                .ok_or("Слишком большой компонент")?;
            nodes.insert(dest, node);
        }
    }
    let mut budget = 2048;
    if let Some(nodes) = doc["elements"].as_object_mut() {
        for node in nodes.values_mut() {
            for k in ["onClick", "onChange", "onSubmit", "onRowClick"] {
                if let Some(action) = node.get_mut(k) {
                    let mut out = vec![];
                    inline(action, &events, &mut HashSet::new(), &mut out, &mut budget)?;
                    let expanded = Value::Array(out);
                    limit = limit
                        .checked_sub(expanded.to_string().len())
                        .ok_or("Слишком много действий")?;
                    *action = expanded;
                }
            }
        }
    }
    if doc.to_string().len() > package::MAX {
        return Err("После раскрытия компонентов файл больше 2 МБ".into());
    }
    Ok(doc)
}
