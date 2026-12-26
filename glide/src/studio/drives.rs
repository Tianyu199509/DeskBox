use serde_json::{Value, json};
use std::{
    sync::{Arc, Mutex, OnceLock},
    time::{Duration, Instant},
};
use windows_sys::Win32::Storage::FileSystem::{
    GetDiskFreeSpaceExW, GetDriveTypeW, GetLogicalDrives,
};
#[derive(Clone, Default)]
pub(super) struct Snapshot {
    pub summary: Value,
    pub items: Arc<Vec<Value>>,
}
#[derive(Default)]
struct Cache {
    value: Snapshot,
    started: Option<Instant>,
    running: bool,
}
static CACHE: OnceLock<Mutex<Cache>> = OnceLock::new();

pub(super) fn snapshot() -> Snapshot {
    let cache = CACHE.get_or_init(Default::default);
    let Ok(mut c) = cache.lock() else {
        return Snapshot::default();
    };
    if !crate::testing()
        && !c.running
        && c.started
            .is_none_or(|t| t.elapsed() > Duration::from_secs(30))
    {
        c.running = true;
        c.started = Some(Instant::now());
        if std::thread::Builder::new()
            .name("glide-storage".into())
            .spawn(move || {
                let v = query();
                if let Ok(mut c) = cache.lock() {
                    c.value = v;
                    c.running = false;
                }
            })
            .is_err()
        {
            c.running = false;
        }
    }
    c.value.clone()
}
fn query() -> Snapshot {
    let mut drives = vec![];
    // SAFETY: fixed-size, NUL-terminated drive names and stack-owned outputs.
    unsafe {
        let logical = GetLogicalDrives();
        for n in 0..26u8 {
            if logical & (1u32 << n) == 0 {
                continue;
            }
            let d = (b'A' + n) as char;
            let name = [d as u16, b':' as u16, b'\\' as u16, 0];
            if !matches!(GetDriveTypeW(name.as_ptr()), 2 | 3) {
                continue;
            }
            let (mut free, mut total) = (0, 0);
            if GetDiskFreeSpaceExW(name.as_ptr(), &mut free, &mut total, std::ptr::null_mut()) != 0
                && total > 0
            {
                drives.push((format!("{d}:"), free.min(total), total))
            }
        }
    }
    let primary = std::env::var("SystemDrive").unwrap_or("C:".into());
    pack(drives, &primary)
}
fn pack(drives: Vec<(String, u64, u64)>, primary: &str) -> Snapshot {
    let mut rows = Vec::new();
    let mut labels = Vec::new();
    let gb = |n: u64| (n as f64 / 1_073_741_824. * 10.).round() / 10.;
    for (drive, free, total) in drives {
        if total == 0 || free > total {
            continue;
        }
        let used = total - free;
        let pct = (used as f64 * 100. / total as f64).round() as u32;
        let summary = format!("{drive} {pct}%");
        labels.push(summary.clone());
        let sub = format!("Свободно {} из {} ГБ", gb(free), gb(total));
        rows.push(json!({"id":drive,"drive":drive,"letter":drive,"name":drive,"title":drive,"text":drive,
            "root":format!("{drive}\\"),"percent":pct,"usedPercent":pct,"totalGb":gb(total),"freeGb":gb(free),
            "usedGb":gb(used),"summary":summary,"subtitle":sub,"detail":sub,"progress":pct}));
    }
    let p = rows
        .iter()
        .find(|v| {
            v["name"]
                .as_str()
                .is_some_and(|n| n.eq_ignore_ascii_case(primary))
        })
        .or_else(|| rows.first())
        .unwrap_or(&Value::Null);
    let summary = json!({"count":rows.len(),"summary":labels.join("  ·  "),"primaryPercent":p["percent"],
        "primaryFreeGb":p["freeGb"],"primaryTotalGb":p["totalGb"],"primaryName":p["name"],
        "primarySummary":p["subtitle"],"freeGb":p["freeGb"],"totalGb":p["totalGb"],"percent":p["percent"]});
    Snapshot {
        summary,
        items: Arc::new(rows),
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn drive_data_uses_system_drive_and_excludes_invalid_totals() {
        let s = pack(
            vec![
                ("D:".into(), 2 << 30, 10 << 30),
                ("C:".into(), 1 << 30, 4 << 30),
                ("F:".into(), 0, 0),
            ],
            "C:",
        );
        assert_eq!(s.summary["count"], 2);
        assert_eq!(s.summary["percent"], 75);
        assert_eq!(s.items[0]["percent"], 80);
    }
}
