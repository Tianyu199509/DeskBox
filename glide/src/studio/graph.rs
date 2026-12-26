//! Validation of the flat v1 element graph. Script execution is separately gated.
use super::{Result, package};
use serde_json::Value;
use std::collections::{HashMap, HashSet};

pub(super) fn field<'a>(node: &'a Value, key: &str) -> &'a str {
    node.get(key).and_then(Value::as_str).unwrap_or_default()
}
pub(super) fn list<'a>(node: &'a Value, key: &str) -> &'a [Value] {
    node.get(key)
        .and_then(Value::as_array)
        .map_or(&[], Vec::as_slice)
}
fn key(id: &str) -> bool {
    !id.is_empty()
        && id.len() <= 128
        && id.chars().all(|c| c.is_alphanumeric() || "_-.".contains(c))
}
pub(super) fn check_size(v: &Value, depth: u8) -> bool {
    depth < 24
        && match v {
            Value::Array(a) => a.len() <= 1024 && a.iter().all(|v| check_size(v, depth + 1)),
            Value::Object(o) => {
                o.len() <= 1024
                    && o.iter().all(|(k, v)| {
                        k.len() <= 256
                            && (check_size(v, depth + 1)
                                || (k == "inline"
                                    && depth == 1
                                    && v.as_str().is_some_and(|s| s.len() <= 128 * 1024)))
                    })
            }
            Value::String(s) => s.len() <= 16384,
            _ => true,
        }
}
fn version(version: &str) -> bool {
    let mut parts = [0u32; 4];
    let clean = version
        .trim()
        .trim_start_matches(['v', 'V'])
        .split(['+', '-'])
        .next()
        .unwrap_or_default();
    for (i, s) in clean.split('.').enumerate() {
        let Ok(n) = s.parse::<u32>() else {
            return false;
        };
        let Some(slot) = parts.get_mut(i) else {
            return false;
        };
        *slot = n;
    }
    parts <= [1, 6, 5, 0]
}
fn check_action(action: &Value, doc: &Value) -> Result<()> {
    let ty = field(action, "type");
    match ty {
        "script.run"
            if doc["script"].is_object() && super::worker::function_name(field(action, "fn")) => {}
        "state.set" | "state.toggle" | "state.increment" | "settings.set" | "text.transform" => {
            if !key(field(action, "key")) {
                return Err(format!("У действия {ty} нет корректного key"));
            }
        }
        "collection.append" | "collection.prepend" | "collection.update" | "collection.remove"
        | "collection.clear" => {
            let name = field(action, "collection");
            if !key(name) || !doc["collections"][name].is_object() {
                return Err(format!("Не объявлена коллекция {name}"));
            }
        }
        "popover.open" | "popover.close" | "popover.toggle" => {
            if ty != "popover.close" && !doc["popovers"][field(action, "popoverId")].is_object() {
                return Err("Не найдена всплывающая панель".into());
            }
        }
        _ => return Err(format!("Действие «{ty}» недоступно в локальном режиме")),
    }
    Ok(())
}

pub(super) const NODES: &[&str] = &[
    "Stack",
    "Grid",
    "Scroll",
    "Wrap",
    "AdaptiveRow",
    "Card",
    "List",
    "ItemsWrap",
    "ItemsGrid",
    "Expander",
    "Text",
    "Caption",
    "Badge",
    "CodeBlock",
    "Divider",
    "Spacer",
    "Input",
    "TextArea",
    "Button",
    "IconButton",
    "Toggle",
    "CheckBox",
    "NumberBox",
    "Slider",
    "Segmented",
    "RadioGroup",
    "Select",
    "ProgressBar",
    "ProgressRow",
    "ProgressRing",
    "RingGauge",
    "KeyValueRow",
    "StatCard",
    "Table",
    "BarList",
    "Sparkline",
    "EmptyState",
    "Icon",
    "ControlTile",
];
fn validate_node(doc: &Value, id: &str, node: &Value) -> Result<()> {
    let ty = field(node, "type");
    if !key(id) {
        return Err(format!("Недопустимое имя элемента «{id}»"));
    }
    if !NODES.contains(&ty) {
        return Err(format!("Элемент {id} имеет неподдерживаемый тип «{ty}»"));
    }
    if node.get("children").is_some() && !node["children"].is_array() {
        return Err(format!("У элемента {id} поле children должно быть списком"));
    }
    for (k, v) in node.as_object().ok_or("Ожидался объект элемента")? {
        if k.starts_with("on") {
            if !matches!(
                k.as_str(),
                "onClick" | "onChange" | "onSubmit" | "onRowClick"
            ) {
                return Err(format!("Событие {k} недоступно"));
            }
            let actions = v.as_array().map_or(std::slice::from_ref(v), Vec::as_slice);
            if actions.len() > 32 {
                return Err("Слишком много действий за раз".into());
            }
            for action in actions {
                check_action(action, doc)?;
            }
        }
    }
    if ty == "Table" {
        let raw = ["collection", "items"]
            .into_iter()
            .map(|k| field(node, k))
            .find(|s| !s.is_empty())
            .unwrap_or_default();
        let name = raw
            .strip_prefix("${")
            .and_then(|s| s.strip_suffix('}'))
            .unwrap_or(raw);
        if !doc["collections"][name].is_object() || list(node, "columns").is_empty() {
            return Err(format!(
                "Для таблицы {id} нужны объявленная коллекция и список столбцов"
            ));
        }
        let mut keys = HashSet::new();
        for column in list(node, "columns") {
            let name = field(column, "key");
            if !key(name) || name == "id" || name.starts_with('-') || !keys.insert(name) {
                return Err(format!(
                    "Недопустимое или повторное имя столбца в таблице {id}"
                ));
            }
        }
    }
    if list(node, "options").len() > 64 || list(node, "columns").len() > 16 {
        return Err(format!("Слишком много вариантов или столбцов в {id}"));
    }
    Ok(())
}

fn walk<'a>(
    doc: &'a Value,
    id: &'a str,
    path: &mut HashSet<&'a str>,
    seen: &mut HashMap<&'a str, (usize, usize)>,
) -> Result<(usize, usize)> {
    if let Some(&cached) = seen.get(id) {
        return Ok(cached);
    }
    if path.len() >= 16 || !path.insert(id) {
        return Err(format!("Цикл или слишком большая глубина в {id}"));
    }
    let node = doc["elements"]
        .get(id)
        .ok_or_else(|| format!("Не найден элемент «{id}»"))?;
    let (mut size, mut depth) = (1, 1);
    for child in list(node, "children")
        .iter()
        .chain(list(node, "hoverActions"))
        .chain(node.get("itemTemplate"))
    {
        let child = child
            .as_str()
            .ok_or("Вместо имени элемента получен объект")?;
        let (s, d) = walk(doc, child, path, seen)?;
        size += s;
        depth = depth.max(d + 1);
        if size > 512 || depth > 16 {
            return Err("Слишком большой граф элементов".into());
        }
    }
    path.remove(id);
    seen.insert(id, (size, depth));
    Ok((size, depth))
}

pub(super) fn parse(json: &str) -> Result<Value> {
    if json.len() > package::MAX {
        return Err("Манифест больше 2 МБ".into());
    }
    let doc: Value = serde_json::from_str(json.trim_start_matches('\u{feff}'))
        .map_err(|e| format!("Ошибка JSON в строке {}, столбец {}", e.line(), e.column()))?;
    Ok(doc)
}
pub(super) fn check(doc: &Value) -> Result<()> {
    if !doc.is_object() || !check_size(doc, 0) {
        return Err("Нужен объект JSON без чрезмерной вложенности и длинных полей".into());
    }
    for k in ["schemaVersion", "minSchemaVersion"] {
        if let Some(v) = doc.get(k)
            && v != 1
            && v != "1"
        {
            return Err("Поддерживается схема виджетов версии 1".into());
        }
    }
    if doc.get("minAppVersion").is_some() && !version(field(doc, "minAppVersion")) {
        return Err("Виджету нужна более новая версия исходного приложения".into());
    }
    if !key(field(doc, "id"))
        || field(doc, "name").trim().is_empty()
        || field(doc, "name").len() > 256
    {
        return Err("Укажите короткое имя name и идентификатор id".into());
    }
    if let Some(script) = doc.get("script")
        && (field(script, "entry") != "logic.js"
            || field(script, "inline").trim().is_empty()
            || field(script, "inline").len() > 128 * 1024)
    {
        return Err("Нужен logic.js в пакете или поле script.inline до 128 КБ".into());
    }
    if [
        "scripts",
        "view",
        "permissions",
        "capabilities",
        "components",
        "logic",
        "onInit",
        "onTick",
        "onLoad",
    ]
    .iter()
    .any(|k| {
        doc.get(k)
            .is_some_and(|v| !v.is_null() && !v.as_array().is_some_and(Vec::is_empty))
    }) {
        return Err("Виджет содержит неподдерживаемое поле или внешнее разрешение".into());
    }
    if let Some(sources) = doc.get("sources")
        && (!sources.is_array()
            || list(doc, "sources").iter().any(|s| {
                !matches!(
                    field(s, "type"),
                    "clock" | "calendar" | "systemMetrics" | "deviceState"
                )
            }))
    {
        return Err("Разрешены источники clock, calendar, systemMetrics и deviceState".into());
    }
    for k in ["state", "collections", "popovers", "computed"] {
        if doc.get(k).is_some_and(|v| !v.is_object()) {
            return Err(format!("Поле {k} должно быть объектом"));
        }
    }
    if doc.get("settings").is_some_and(|s| !s.is_array()) {
        return Err("Поле settings должно быть списком".into());
    }
    if let Some(cols) = doc["collections"].as_object() {
        for (name, col) in cols {
            if !key(name) || !col.is_object() {
                return Err(format!("Ошибка в описании коллекции {name}"));
            }
        }
    }
    let elements = doc["elements"].as_object().ok_or("Нет карты elements")?;
    if elements.is_empty() || elements.len() > 256 {
        return Err("Нужно от 1 до 256 элементов".into());
    }
    let mut path = HashSet::new();
    let mut seen = HashMap::new();
    walk(doc, field(doc, "root"), &mut path, &mut seen)?;
    for (id, node) in elements {
        validate_node(doc, id, node)?;
        walk(doc, id, &mut path, &mut seen)?;
    }
    if let Some(popovers) = doc["popovers"].as_object() {
        for pop in popovers.values() {
            walk(doc, field(pop, "root"), &mut path, &mut seen)?;
        }
    }
    Ok(())
}
