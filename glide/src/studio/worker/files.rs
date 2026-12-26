//! The picker passes approved text and base names, never access to a path.
//! Validate in the UI process and repeat the check inside the worker.
use super::{Result, Value};

const INVALID: &str = "Проверьте передаваемые имена и содержимое файлов";
const MAX_TEXT: usize = 96 * 1024;

fn list(reply: &Value) -> Result<&[Value]> {
    let selected = reply["files"].as_array().ok_or(INVALID)?;
    if selected.len() > 16
        || selected.is_empty()
        || reply["cancelled"] != false
        || reply["ok"] != true
    {
        return Err(INVALID.into());
    }
    let mut left = MAX_TEXT;
    for item in selected {
        let name = item["name"].as_str().ok_or(INVALID)?;
        let ext = item["extension"].as_str().ok_or(INVALID)?;
        let size = item["size"].as_u64().ok_or(INVALID)?;
        let text = item["text"].as_str().ok_or(INVALID)?;
        let folder = item["isFolder"].as_bool().ok_or(INVALID)?;
        // A byte-order mark or UTF-16 affects the original file size. The
        // budget applies to the UTF-8 contents crossing the process boundary.
        left = left
            .checked_sub(text.len())
            .ok_or("Текст файлов превышает 96 КиБ")?;
        if item.as_object().is_none_or(|o| o.len() != 5)
            || name.trim().is_empty()
            || name.len() > 1024
            || name.ends_with(['.', ' '])
            || name.contains(['/', '\\', ':'])
            || name.chars().any(char::is_control)
            || text.contains('\0')
        {
            return Err(INVALID.into());
        }
        if folder {
            if size != 0 || !text.is_empty() || !ext.is_empty() {
                return Err(INVALID.into());
            }
        } else {
            let suffix = ext.strip_prefix('.').ok_or(INVALID)?;
            if suffix.is_empty()
                || suffix.len() > 32
                || !suffix.bytes().all(|b| b.is_ascii_alphanumeric())
                || name
                    .rsplit_once('.')
                    .is_none_or(|(stem, s)| stem.is_empty() || !suffix.eq_ignore_ascii_case(s))
            {
                return Err(INVALID.into());
            }
        }
    }
    Ok(selected)
}

pub(in crate::studio) fn attach(data: &mut Value, reply: &Value) -> Result<()> {
    if reply["cancelled"] == true || reply["ok"] != true {
        data["jobResult"]["files"] = Value::Array(Vec::new());
        return Ok(());
    }
    let selected = list(reply)?;
    data["event"]["kind"] = "files".into();
    data["event"]["files"] = reply["files"].clone();
    data["event"]["drop"] = selected[0].clone();
    data["jobResult"]["files"] = reply["files"].clone();
    Ok(())
}

pub(super) fn validate(data: &Value) -> Result<()> {
    let event = &data["event"];
    let reply = &data["jobResult"];
    let nonempty = |v: &Value| !v.is_null() && v.as_array().is_none_or(|a| !a.is_empty());
    if reply["type"] != "file.pick" || reply["ok"] != true || reply["cancelled"] == true {
        if nonempty(&event["files"]) || !event["drop"].is_null() || nonempty(&reply["files"]) {
            return Err(INVALID.into());
        }
        return Ok(());
    }
    let selected = list(reply)?;
    if event["kind"] != "files"
        || event["files"] != reply["files"]
        || event["drop"] != selected[0]
        || data["allowCopy"] != false
    {
        return Err(INVALID.into());
    }
    Ok(())
}
