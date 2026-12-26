//! Local, read-only, per-widget sources. No paths or process listings.
use super::graph::{field, list};
use chrono::{Datelike, Local};
use serde_json::{Map, Value, json};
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
    cpu: Vec<f64>,
    memory: Vec<f64>,
    last: Option<Instant>,
    measured: Option<Instant>,
    traffic: network::Traffic,
}
fn append<T: ToString>(hist: &mut Vec<T>, v: T) -> String {
    hist.push(v);
    if hist.len() > 160 {
        hist.remove(0);
    }
    hist.iter()
        .map(ToString::to_string)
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
#[path = "sources/disk.rs"]
mod disk;
#[path = "sources/network.rs"]
mod network;
pub(super) fn selected_disk(
    summary: &Value,
    rows: &[Value],
    settings: &Map<String, Value>,
) -> Value {
    disk::selected_disk(summary, rows, settings)
}
#[cfg(test)]
#[path = "sources/monitor_tests.rs"]
mod monitor_tests;
fn cpu_exact((idle, total): (u64, u64), (next_idle, next_total): (u64, u64)) -> Option<f64> {
    let elapsed = next_total.checked_sub(total)?;
    let busy = elapsed.saturating_sub(next_idle.checked_sub(idle)?);
    (elapsed > 0).then(|| busy as f64 * 100. / elapsed as f64)
}
fn cpu_ratio(old: (u64, u64), new: (u64, u64)) -> Option<u64> {
    cpu_exact(old, new).map(|n| n.round_ties_even() as u64)
}

#[derive(Clone, Copy)]
struct Power {
    percent: u8,
    flags: u8,
    ac: u8,
}
type Counters = std::collections::BTreeMap<u64, (u64, u64)>;
#[derive(Default)]
struct Sample {
    cpu: Option<(u64, u64)>,
    memory: Option<(u64, u64)>,
    seconds: u64,
    power: Option<Power>,
    network: Option<(Instant, Counters)>,
}
fn power() -> Option<Power> {
    if crate::testing() {
        return None;
    }
    let mut p = SYSTEM_POWER_STATUS::default();
    // SAFETY: p is a local, writable buffer with the native layout.
    (unsafe { GetSystemPowerStatus(&mut p) } != 0).then_some(Power {
        percent: p.BatteryLifePercent,
        flags: p.BatteryFlag,
        ac: p.ACLineStatus,
    })
}
fn battery(power: Option<Power>) -> Value {
    let Some(p) = power else {
        return Value::Null;
    };
    let has_battery = p.percent <= 100 && p.flags & 128 == 0;
    let on_ac = p.ac == 1;
    let status = if !has_battery {
        if on_ac {
            "От сети".into()
        } else {
            "Нет данных".into()
        }
    } else if on_ac {
        format!("{}% (Зарядка)", p.percent)
    } else {
        format!("{}%", p.percent)
    };
    json!({"hasBattery":has_battery,"percent":has_battery.then_some(p.percent),
        "charging":has_battery&&p.flags&8!=0, "onAC":on_ac,
        "status":status,"statusText":status})
}
fn uptime(seconds: u64) -> String {
    let minutes = seconds / 60;
    let hours = minutes / 60;
    if hours >= 24 {
        format!("{} дн. {:02} ч", hours / 24, hours % 24)
    } else if hours > 0 {
        format!("{hours} ч {:02} мин", minutes % 60)
    } else {
        format!("{} мин", minutes.max(1))
    }
}
fn interval(source: &Value, settings: &Map<String, Value>) -> Duration {
    let ms = |v: &Value| v.as_i64().or_else(|| v.as_str()?.trim().parse().ok());
    let raw = settings
        .get("refreshRate")
        .and_then(ms)
        .or_else(|| ms(&source["intervalMs"]).filter(|v| *v > 0))
        .unwrap_or(2000);
    Duration::from_millis(raw.clamp(1000, 5000) as u64)
}
fn tenth(n: f64) -> f64 {
    (n * 10.).round_ties_even() / 10.
}
impl Sample {
    fn capture() -> Self {
        if crate::testing() {
            return Self::default();
        }
        let mut status = MEMORYSTATUSEX {
            dwLength: size_of::<MEMORYSTATUSEX>() as u32,
            ..Default::default()
        };
        // SAFETY: the initialized struct includes the required native size.
        let memory = (unsafe { GlobalMemoryStatusEx(&mut status) } != 0)
            .then_some((status.ullTotalPhys, status.ullAvailPhys));
        Self {
            cpu: sample_cpu(),
            memory,
            // SAFETY: this API takes no memory arguments.
            seconds: unsafe { GetTickCount64() } / 1000,
            power: power(),
            network: network::snapshot(),
        }
    }
}
impl Sources {
    fn clear_monitor(&mut self) {
        self.previous = None;
        self.cpu.clear();
        self.memory.clear();
        self.measured = None;
        self.traffic = network::Traffic::default();
        // Disk permissions are granted and revoked independently by Host.
        if let Some(map) = self.values.get_mut("sys").and_then(Value::as_object_mut) {
            for key in [
                "cpu", "memory", "ram", "mem", "net", "network", "battery", "uptime", "status",
            ] {
                map.remove(key);
            }
        }
    }
    fn observe(&mut self, now: Instant, input: Sample) {
        if self
            .measured
            .is_some_and(|t| now.saturating_duration_since(t) > Duration::from_secs(300))
        {
            self.clear_monitor();
        }
        self.measured = Some(now);
        let sys = &mut self.values["sys"];
        if let Some((total, avail)) = input.memory.filter(|&(total, _)| total > 0) {
            let used = total.saturating_sub(avail);
            let percent = used as f64 * 100. / total as f64;
            let used = used as f64 / 1_073_741_824.;
            let total = total as f64 / 1_073_741_824.;
            let summary = format!("{used:.1} из {total:.0} ГБ");
            let ram = json!({"percent":percent.round_ties_even() as u64,
                "usedGb":tenth(used),"totalGb":total.round_ties_even(),
                "summaryText":summary,"summary":summary,
                "compactText":format!("{used:.1}/{total:.0} ГБ"),
                "history":append(&mut self.memory,tenth(percent))});
            for name in ["memory", "mem", "ram"] {
                sys[name] = ram.clone();
            }
        } else {
            for name in ["memory", "mem", "ram"] {
                sys[name] = Value::Null;
            }
        }
        if let Some(sample) = input.cpu {
            match self.previous.replace(sample) {
                None => {
                    sys["cpu"] =
                        json!({"available":false,"percent":0,"percentExact":"0.0","history":""})
                }
                Some(prev) => {
                    if let Some(percent) = cpu_ratio(prev, sample)
                        && let Some(exact) = cpu_exact(prev, sample)
                    {
                        sys["cpu"] = json!({"available":true,"percent":percent,"percentExact":format!("{exact:.1}"),
                            "history":append(&mut self.cpu,tenth(exact))});
                    }
                }
            }
        } else {
            self.previous = None;
            sys["cpu"] = Value::Null;
        }
        if let Some(net) = self.traffic.update(input.network) {
            sys["net"] = net.clone();
            sys["network"] = net;
        }
        let text = uptime(input.seconds);
        sys["uptime"] = json!({"seconds":input.seconds,"text":text});
        let battery = battery(input.power);
        sys["status"] = if battery["hasBattery"] == true {
            let value = if battery["onAC"] == true {
                battery["statusText"].clone()
            } else {
                Value::from(format!("{}% (От батареи)", battery["percent"]))
            };
            json!({"label":"Состояние батареи","value":value})
        } else {
            json!({"label":"Время работы системы","value":text})
        };
        sys["battery"] = battery;
    }
}
impl Sources {
    pub fn invalidate(&mut self) {
        self.last = None;
    }
    #[cfg(test)]
    pub fn refresh(&mut self, doc: &Value) {
        self.refresh_with_settings(doc, &Map::new());
    }

    pub fn refresh_with_settings(&mut self, doc: &Value, settings: &Map<String, Value>) {
        let sources = list(doc, "sources");
        let current = Instant::now();
        let monitor = sources.iter().find(|s| field(s, "type") == "systemMetrics");
        if let Some(source) = monitor {
            let delay = interval(source, settings);
            if !crate::testing()
                && (self.last.is_none()
                    || self
                        .measured
                        .is_none_or(|last| current.saturating_duration_since(last) >= delay))
            {
                self.observe(current, Sample::capture());
            }
        } else {
            self.clear_monitor();
        }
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
            self.values["device"]["battery"] = battery(power());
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
    fn monitor_cpu_rounds_instead_of_truncating_and_handles_long_ticks() {
        assert_eq!(cpu_ratio((0, 0), (1, 3)), Some(67));
        assert_eq!(cpu_ratio((0, 0), (0, u64::MAX)), Some(100));
        assert_eq!(cpu_ratio((4, 7), (0, 2)), None);
    }

    #[test]
    fn monitor_history_keeps_the_last_160_values() {
        let mut series = Vec::new();
        for n in 0..170 {
            append(&mut series, n);
        }
        let line = append(&mut series, 170);
        assert_eq!(line.split(',').count(), 160);
        assert!(line.starts_with("11,12,"));
        assert!(line.ends_with(",169,170"));
    }

    #[test]
    fn monitor_source_removal_resets_metrics_without_touching_host_grants() {
        let mut s = Sources {
            values: json!({"sys":{"cpu":{"history":"30,25"},"disk":{"name":"D:"}},"drives":{"count":1}}),
            ..Default::default()
        };
        s.refresh(&json!({"sources":[{"type":"storageDrives"}]}));
        assert!(s.get("$sys.cpu.history").is_none());
        assert_eq!(s.get("$sys.disk.name").and_then(Value::as_str), Some("D:"));
        assert_eq!(s.get("$drives.count"), Some(&json!(1)));
    }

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
