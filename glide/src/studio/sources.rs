//! Local, read-only, per-widget sources. No paths or process listings.
use super::graph::{field, list};
use chrono::{Datelike, Local};
use serde_json::{Value, json};
use std::time::{Duration, Instant};
use windows_sys::Win32::{
    Foundation::FILETIME,
    System::{
        Power::{GetSystemPowerStatus, SYSTEM_POWER_STATUS},
        SystemInformation::{GetTickCount64, GlobalMemoryStatusEx, MEMORYSTATUSEX},
        Threading::GetSystemTimes,
    },
};

#[derive(Default, Clone)]
pub(super) struct Sources {
    pub values: Value,
    previous: Option<(u64, u64)>,
    cpu: Vec<u64>,
    memory: Vec<u64>,
    last: Option<Instant>,
}
fn append(hist: &mut Vec<u64>, v: u64) -> String {
    hist.push(v);
    if hist.len() > 60 {
        hist.remove(0);
    }
    hist.iter()
        .map(u64::to_string)
        .collect::<Vec<_>>()
        .join(",")
}
fn sample_cpu() -> Option<(u64, u64)> {
    let (mut idle, mut kernel, mut user) = (
        FILETIME::default(),
        FILETIME::default(),
        FILETIME::default(),
    );
    // SAFETY: writable FILETIME buffers are local to this call.
    if unsafe { GetSystemTimes(&mut idle, &mut kernel, &mut user) } == 0 {
        return None;
    }
    let t = |x: FILETIME| (u64::from(x.dwHighDateTime) << 32) | u64::from(x.dwLowDateTime);
    Some((t(idle), t(kernel).saturating_add(t(user))))
}
fn cpu_ratio((idle, total): (u64, u64), (idle2, total2): (u64, u64)) -> Option<u64> {
    let elapsed = total2.checked_sub(total)?;
    elapsed
        .saturating_sub(idle2.checked_sub(idle)?)
        .saturating_mul(100)
        .checked_div(elapsed)
}
fn battery() -> Value {
    let mut p = SYSTEM_POWER_STATUS::default();
    // SAFETY: p points to a temporary power status buffer.
    if unsafe { GetSystemPowerStatus(&mut p) } == 0 {
        return Value::Null;
    }
    let amount = (p.BatteryLifePercent <= 100).then_some(p.BatteryLifePercent);
    json!({"percent":amount,"charging":p.BatteryFlag!=255 && p.BatteryFlag&8!=0,
        "onAC":p.ACLineStatus==1,"statusText":amount.map(|n|format!("{n}%")).unwrap_or_else(||"Нет данных".into())})
}

impl Sources {
    pub fn refresh(&mut self, doc: &Value) {
        let sources = list(doc, "sources");
        if sources.is_empty()
            || self
                .last
                .is_some_and(|t| t.elapsed() < Duration::from_millis(950))
        {
            return;
        }
        self.last = Some(Instant::now());
        let now = Local::now();
        let has = |name: &str| sources.iter().any(|v| field(v, "type") == name);
        if has("calendar") {
            let weekday = [
                "Понедельник",
                "Вторник",
                "Среда",
                "Четверг",
                "Пятница",
                "Суббота",
                "Воскресенье",
            ][now.weekday().num_days_from_monday() as usize];
            let month = [
                "Январь",
                "Февраль",
                "Март",
                "Апрель",
                "Май",
                "Июнь",
                "Июль",
                "Август",
                "Сентябрь",
                "Октябрь",
                "Ноябрь",
                "Декабрь",
            ][now.month0() as usize];
            self.values["calendar"] = json!({"today":now.format("%Y-%m-%d").to_string(),"weekday":weekday,"monthTitle":format!("{month} {}",now.year()),"day":now.day()});
        }
        if has("clock") {
            self.values["clock"] = json!({"fullTime":now.format("%H:%M:%S").to_string(),"date":now.format("%d.%m.%Y").to_string(),"unixSeconds":now.timestamp(),"iso":now.to_rfc3339()});
        }
        if has("deviceState") {
            self.values["device"] = json!({"battery":battery()});
        }
        if has("systemMetrics") {
            let mut status = MEMORYSTATUSEX {
                dwLength: size_of::<MEMORYSTATUSEX>() as u32,
                ..Default::default()
            };
            // SAFETY: the struct size is initialized as required by GlobalMemoryStatusEx.
            if unsafe { GlobalMemoryStatusEx(&mut status) } != 0 {
                let used = status.ullTotalPhys.saturating_sub(status.ullAvailPhys);
                let hist = append(&mut self.memory, status.dwMemoryLoad.into());
                self.values["sys"]["memory"] = json!({"percent":status.dwMemoryLoad,"history":hist,
                    "summaryText":format!("{:.1} из {:.1} ГБ",used as f64/1073741824.,status.ullTotalPhys as f64/1073741824.)});
            }
            if let Some(sample) = sample_cpu()
                && let Some(prev) = self.previous.replace(sample)
                && let Some(pct) = cpu_ratio(prev, sample)
            {
                self.values["sys"]["cpu"] =
                    json!({"percent":pct,"history":append(&mut self.cpu,pct)});
            }
            // SAFETY: GetTickCount64 does not take caller-owned memory.
            let seconds = unsafe { GetTickCount64() } / 1000;
            self.values["sys"]["uptime"] =
                json!({"seconds":seconds,"text":format!("{} ч {} мин",seconds/3600,seconds/60%60)});
            self.values["sys"]["battery"] = battery();
        }
    }
    pub fn get(&self, expr: &str) -> Option<&Value> {
        let mut v = &self.values;
        for field in expr.strip_prefix('$')?.split('.') {
            v = v.get(field)?;
        }
        Some(v)
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn source_scope_and_cpu_sampling() {
        assert_eq!(cpu_ratio((10, 100), (35, 200)), Some(75));
        assert_eq!(cpu_ratio((10, 100), (10, 100)), None);
        let mut s = Sources::default();
        s.refresh(&json!({"sources":[{"type":"calendar"}]}));
        assert!(s.get("$calendar.weekday").is_some());
        assert!(s.get("$sys.memory.percent").is_none());
    }
}
