//! The host supplies only its already approved snapshot. This module cannot
//! enumerate disks. No path or descriptive text from a row is forwarded.
use super::{Map, Value, json};
fn letter(text: &str) -> Option<u8> {
    let raw = text.trim().trim_end_matches(['\\', '/']);
    let ([name] | [name, b':']) = raw.as_bytes() else {
        return None;
    };
    name.is_ascii_alphabetic()
        .then(|| name.to_ascii_uppercase())
}
fn decode(row: &Value) -> Option<(u8, f64, f64, u64)> {
    let name = letter(row["name"].as_str()?)?;
    let total = row["totalGb"].as_f64()?;
    let free = row["freeGb"].as_f64()?;
    if !(0.0..=total).contains(&free) || total <= 0. || total > 1e12 {
        return None;
    }
    let percent = row["percent"]
        .as_u64()
        .filter(|&p| p <= 100)
        .unwrap_or_else(|| ((1. - free / total) * 100.).round_ties_even() as u64);
    Some((name, free, total, percent))
}
pub(super) fn selected_disk(
    summary: &Value,
    rows: &[Value],
    settings: &Map<String, Value>,
) -> Value {
    let preferred = settings
        .get("targetDrive")
        .and_then(Value::as_str)
        .and_then(letter);
    let primary = summary["primaryName"].as_str().and_then(letter);
    let valid = rows.iter().filter_map(decode);
    let count = valid.clone().count();
    let Some((name, free, total, percent)) =
        valid.min_by_key(|(name, ..)| (Some(*name) != preferred, Some(*name) != primary))
    else {
        return Value::Null;
    };
    let name = format!("{}:", char::from(name));
    let summary = format!("Свободно {free:.0} ГБ · Занято {percent}%");
    let free = free.round_ties_even() as u64;
    let total = total.round_ties_even() as u64;
    let mut out = json!({"count":count,"name":name,"freeGb":free,"totalGb":total,"percent":percent,"summary":summary});
    // All three spellings resolve to the selected drive in DeskBox 1.6.5.
    for prefix in ["selected", "primary"] {
        out[format!("{prefix}Name")] = Value::from(name.clone());
        out[format!("{prefix}FreeGb")] = Value::from(free);
        out[format!("{prefix}TotalGb")] = Value::from(total);
        out[format!("{prefix}Percent")] = Value::from(percent);
        out[format!("{prefix}Summary")] = Value::from(summary.clone());
    }
    out
}
