//! Author diagnostics always operate on a supplied declaration, not the user's live layout.
use super::{
    Draft, Result,
    graph::{NODES, field, list},
    package, preview,
};
use base64::{Engine, engine::general_purpose::STANDARD};
use serde_json::{Value, json};
use std::collections::BTreeSet;

pub(crate) fn schema() -> Value {
    json!({"title":"Glide Rust widget v1","type":"object","required":["id","name","root","elements"],
        "properties":{
            "schemaVersion":{"const":1},
            "id":{"type":"string","minLength":1,"maxLength":128},
            "name":{"type":"string","minLength":1,"maxLength":256},
            "root":{"type":"string"},
            "elements":{"type":"object","maxProperties":256,"additionalProperties":{
                "type":"object","required":["type"],"properties":{"type":{"enum":NODES.iter().copied().chain(["Component"]).collect::<Vec<_>>()},
                "children":{"type":"array","items":{"type":"string"}},"bind":{"type":"string"},"text":{"type":"string"}}}},
            "script":{"type":"object","required":["entry"],"properties":{"entry":{"const":"logic.js"},"inline":{"type":"string","maxLength":131072},"tickIntervalMs":{"type":"integer","minimum":1000}}},
            "state":{"type":"object"},"computed":{"type":"object"},"components":{"type":"object"},"collections":{"type":"object"},"events":{"type":"object"},
            "settings":{"type":"array"},"sources":{"type":"array","items":{"type":"object","properties":{"type":{"enum":super::inputs::KNOWN}}}}
        }
    })
}
pub(crate) fn capabilities(args: &Value) -> Value {
    let query = ["query", "name", "capability", "id", "type"]
        .into_iter()
        .find_map(|key| args[key].as_str())
        .unwrap_or_default()
        .to_lowercase();
    let actions = [
        "state.set",
        "state.toggle",
        "state.increment",
        "settings.set",
        "text.transform",
        "collection.append",
        "collection.prepend",
        "collection.remove",
        "collection.update",
        "collection.clear",
        "event.emit",
        "popover.open",
        "popover.close",
        "popover.toggle",
        "ai.refresh",
        "ai.run",
        "job.cancel",
        "file.pick",
        "countdown.upsert",
        "countdown.pin",
        "countdown.delete",
        "source.refresh",
        "script.run",
    ];
    let mut entries = Vec::new();
    for (kind, items) in [
        ("element", NODES),
        ("element", &["Component"]),
        ("action", &actions),
        ("action", super::rhythm::ACTIONS),
        ("action", super::host::TODO),
        ("action", &["clipboard.copy"]),
        ("formula", super::zones::NAMES),
        ("source", super::inputs::KNOWN),
        (
            "formula",
            &["round", "sum", "avg", "min", "max", "count", "countIf"],
        ),
    ] {
        for &name in items {
            let contract = match name {
                "file.pick" => "Manual local file selection. The manifest cannot supply the path.",
                "ai.refresh" => "Refresh a declared aiMonitor source.",
                "ai.run" => {
                    "jobKey, onComplete. Requires a script and local confirmation before sending."
                }
                "job.cancel" => "jobKey. Cancel this instance's pending job.",
                "source.refresh" => "targetId of a declared source. Grants remain mandatory.",
                "countdown.upsert" | "countdown.pin" | "countdown.delete" => {
                    "Requires a countdown source."
                }
                "fileText" => {
                    "Manual file grant only. UTF-8/16, tailLines, stateKey or stateMap, itemsPath, fieldMap, targetCollection, maxItems."
                }
                "localFolder" => {
                    "Manual folder grant only. extensions, recursive, sort, targetCollection, maxItems."
                }
                "httpJson" => {
                    "Reviewed static public HTTPS GET, no headers. stateMap, itemsPath, fieldMap, targetCollection, maxItems, intervalMs."
                }
                "rss" => {
                    "RSS or Atom at a reviewed public HTTPS url. targetCollection (items), maxItems, intervalMs."
                }
                "tz" => {
                    "tz(zone, .NET format, optional time shift in hours). IANA, UTC offsets and Windows aliases."
                }
                "tzWorkState" => {
                    "tzWorkState(zone, '09:00-18:00', optional time shift in hours) -> work, edge, sleep."
                }
                "countdown" => {
                    "events, workHours, urgentDays, sortMode. $countdown.hero.title, .days, .progress, $countdown.work.percent, $countdown.year.percent."
                }
                "pomodoro" => {
                    "Two clocks: rhythmMode pomodoro or sedentary. $pomodoro.timeText, .progressPercent, .todayCompleted, .sedentaryIsDue."
                }
                "todo" => {
                    "Explicit grant. Main tasks projected as todos. Counts at $todo.*. Each todo action requires separate confirmation."
                }
                "weather" => {
                    "Saved city forecast only. city or active city. $weather.city, .tempText, .condition."
                }
                "storageDrives" => {
                    "Per-session permission. drives rows, $drives.count, .primaryPercent, .primaryFreeGb, .summary."
                }
                "music" => {
                    "Per-session permission. Media session metadata and timeline only. $music.title, .artist, .positionText."
                }
                "clipboard" => {
                    "One user-selected, filtered text snapshot. $clipboard.text, .preview, .length."
                }
                "Table" => {
                    "collection, columns[{key,header,type,editable,aggregate}], searchable, sortable, pageSize, allowAdd, allowImport"
                }
                "List" | "ItemsGrid" | "ItemsWrap" => {
                    "collection, itemTemplate, maxItems, emptyText"
                }
                "Text" | "Badge" | "Caption" => "text, color, style, fontSize, when",
                "Button" | "IconButton" => "text, icon, enabled, onClick, tooltip, variant",
                "CheckBox" | "Toggle" | "Input" | "TextArea" | "Slider" | "NumberBox"
                | "Select" | "RadioGroup" | "Segmented" => {
                    "bind, value, onChange, options, min, max, step"
                }
                "Component" => {
                    "component, props. Reference $props and $local in components.<id>.elements."
                }
                "script.run" => {
                    "fn, arg, args. Last action only. Requires explicit local session grant."
                }
                "event.emit" => "name. Expands a declared action sequence from events.",
                "systemMetrics" => {
                    "$sys.cpu.percent, $sys.memory.percent, $sys.memory.summaryText, $sys.battery.statusText, $sys.uptime.text"
                }
                "deviceState" => {
                    "$device.battery.statusText, $device.battery.onAC, $device.battery.charging, $device.recycleBinCount, $device.recycleBinItems, $device.recycleBinStatus (session grant)"
                }
                "clock" => "$clock.fullTime, $clock.unixSeconds, $clock.date, $clock.utcTime",
                "calendar" => "$calendar.today, $calendar.monthTitle, $calendar.weekday",
                _ if name.starts_with("collection.") => "collection, item, targetId",
                _ if kind == "action" => "key, value, guard",
                _ if kind == "formula" => "Use in computed.<key> and reference computed.<key>.",
                _ => "See schema and examples. Some v1 properties have no renderer.",
            };
            entries.push(json!({"kind":kind,"name":name,"contract":contract}));
        }
    }
    super::directory::select(args, entries, &query)
}

pub(crate) fn patch(raw: &str, args: &Value) -> Result<String> {
    let mut doc = super::graph::parse(raw)?;
    if !doc.is_object() || !doc["elements"].is_object() {
        return Err("Проверьте карту элементов".into());
    }
    if let Some(name) = args["name"].as_str() {
        doc["name"] = name.into();
    }
    if let Some(id) = args["id"].as_str() {
        doc["id"] = id.into();
    }
    if let Some(patch) = args["patchRoot"].as_object() {
        for (key, value) in patch {
            if !matches!(
                key.as_str(),
                "name"
                    | "description"
                    | "state"
                    | "computed"
                    | "events"
                    | "components"
                    | "root"
                    | "design"
                    | "collections"
                    | "settings"
                    | "sources"
            ) {
                return Err(format!("Нельзя изменить поле {key} этим способом"));
            }
            if let (Some(existing), Some(changes)) = (doc[key].as_object_mut(), value.as_object()) {
                existing.extend(changes.clone());
            } else {
                doc[key] = value.clone();
            }
        }
    }
    if let Some(changes) = args["upsertElements"].as_object() {
        for (id, props) in changes {
            let map = props.as_object().ok_or("Нужен объект свойств")?;
            if let Some(node) = doc["elements"][id].as_object_mut() {
                node.extend(map.clone());
            } else {
                doc["elements"][id] = props.clone();
            }
        }
    }
    if let Some(state) = args["state"].as_object() {
        if !doc["state"].is_object() {
            return Err("Нет объявленных полей state".into());
        }
        for (key, val) in state {
            if doc["state"].get(key).is_none() || val.is_object() || val.is_array() {
                return Err("Можно изменить только объявленные простые поля черновика".into());
            }
            doc["state"][key] = val.clone();
        }
    }
    let updated = doc.to_string();
    super::validate(&updated)?;
    Ok(updated)
}

pub(crate) fn inspect(raw: &str, args: &Value, mode: &str) -> Result<String> {
    let draft = Draft::parse(raw)?;
    let doc = &draft.manifest;
    let nodes = doc["elements"].as_object().ok_or("Нет элементов")?;
    if mode == "capture" {
        let image = preview::measure(&draft, args)?;
        let metrics = image.metrics();
        return Ok(
            json!({"mimeType":"image/png","data":STANDARD.encode(image.png()?),"layout":metrics})
                .to_string(),
        );
    }
    if mode == "export" {
        let packed = args["format"] != "json";
        let bytes = package::encode(&draft, packed)?;
        return Ok(
            json!({"format":if packed{"dbxwidget"}else{"json"},"size":bytes.len(),
            "base64":STANDARD.encode(bytes),"runtimeData":false})
            .to_string(),
        );
    }
    let mut used = BTreeSet::new();
    let mut stack = vec![field(doc, "root")];
    if let Some(pops) = doc["popovers"].as_object() {
        stack.extend(pops.values().map(|p| field(p, "root")));
    }
    while let Some(id) = stack.pop() {
        if used.insert(id)
            && let Some(n) = nodes.get(id)
        {
            stack.extend(
                list(n, "children")
                    .iter()
                    .chain(list(n, "hoverActions"))
                    .chain(n.get("itemTemplate"))
                    .filter_map(Value::as_str),
            );
        }
    }
    let mut warnings = Vec::new();
    for (id, n) in nodes {
        if !used.contains(id.as_str()) {
            warnings.push(format!("Не используется элемент {id}"));
        }
        if n.get("bind").is_some()
            && doc["state"]
                .get(super::runtime::state_key(field(n, "bind")))
                .is_none()
        {
            warnings.push(format!("У {id} нет начального значения bind"));
        }
    }
    let mut report = json!({"valid":true,"id":doc["id"],"name":draft.name(),"root":doc["root"],
        "elements":nodes.len(),"reachable":used.len(),"scriptRequiresConsent":doc["script"].is_object(),
        "warnings":warnings,"liveProfile":false,"scriptsExecuted":false,"committed":false});
    if mode == "diagnose" {
        report["layout"] = preview::measure(&draft, args)?.metrics();
        report["tree"] = Value::Array(
            nodes
                .iter()
                .map(|(id, n)| json!({"id":id,"type":n["type"],"children":n["children"]}))
                .collect(),
        );
    }
    Ok(report.to_string())
}
