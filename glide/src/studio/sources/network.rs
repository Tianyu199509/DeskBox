//! Only short-lived numeric traffic counters leave the Windows table.
//! The table itself is released on the requesting thread. No subscriptions,
//! addresses, interface names, or background polling survive an idle widget.
use super::{Counters, Duration, Instant, Value, append, json};
use std::sync::{Mutex, OnceLock};
use windows_sys::Win32::NetworkManagement::IpHelper::{FreeMibTable, GetIfTable2, MIB_IF_TABLE2};

fn eligible(up: i32, kind: u32, flags: u8) -> bool {
    up == 1 && !matches!(kind, 24 | 131) && flags & 2 == 0
}

struct Table(*mut MIB_IF_TABLE2);
impl Drop for Table {
    fn drop(&mut self) {
        // SAFETY: ownership came from exactly one successful GetIfTable2.
        unsafe { FreeMibTable(self.0.cast()) };
    }
}
fn sample() -> Option<Counters> {
    let mut pointer = std::ptr::null_mut();
    // SAFETY: pointer points to writable output. No borrowed row escapes.
    if unsafe { GetIfTable2(&mut pointer) } != 0 || pointer.is_null() {
        return None;
    }
    let table = Table(pointer);
    let mut totals = Counters::new();
    // SAFETY: MIB_IF_TABLE2 provides a count followed by a variable-length
    // array of MIB_IF_ROW2. A raw field pointer avoids a borrow of a fictitious
    // one-element slice. Cap the count before any pointer arithmetic.
    unsafe {
        let count = (*table.0).NumEntries as usize;
        if count > 16384 {
            return None;
        }
        let rows = std::ptr::addr_of!((*table.0).Table)
            .cast::<windows_sys::Win32::NetworkManagement::IpHelper::MIB_IF_ROW2>();
        for i in 0..count {
            let r = &*rows.add(i);
            if eligible(
                r.OperStatus,
                r.Type,
                r.InterfaceAndOperStatusFlags._bitfield,
            ) {
                totals.insert(u64::from(r.InterfaceIndex), (r.InOctets, r.OutOctets));
            }
        }
    }
    Some(totals)
}

#[derive(Default)]
struct Cache {
    started: Option<Instant>,
    running: bool,
    latest: Option<(Instant, Counters)>,
}
static TRAFFIC: OnceLock<Mutex<Cache>> = OnceLock::new();

pub(super) fn snapshot() -> Option<(Instant, Counters)> {
    if crate::testing() {
        return None;
    }
    let shared = TRAFFIC.get_or_init(Default::default);
    let mut cache = shared.lock().ok()?;
    if !cache.running
        && cache
            .started
            .is_none_or(|last| last.elapsed() >= Duration::from_millis(950))
    {
        cache.running = true;
        cache.started = Some(Instant::now());
        if std::thread::Builder::new()
            .name("glide-traffic".into())
            .spawn(move || {
                let result = sample().map(|rows| (Instant::now(), rows));
                if let Ok(mut state) = shared.lock() {
                    state.latest = result;
                    state.running = false;
                }
            })
            .is_err()
        {
            cache.running = false;
        }
    }
    cache
        .latest
        .as_ref()
        .filter(|(time, _)| time.elapsed() < Duration::from_secs(12))
        .cloned()
}

#[derive(Default, Clone)]
pub(super) struct Traffic {
    last: Option<(Instant, Counters)>,
    history: Vec<f64>,
    upload: Vec<f64>,
}
fn rate(n: f64) -> String {
    if n >= 1_048_576. {
        format!("{:.1} МБ/с", n / 1_048_576.)
    } else {
        format!("{} КБ/с", (n / 1024.).round())
    }
}
fn point(bytes: f64) -> f64 {
    ((bytes / 131_072.).clamp(0., 100.) * 10.).round_ties_even() / 10.
}
impl Traffic {
    pub(super) fn update(&mut self, input: Option<(Instant, Counters)>) -> Option<Value> {
        let Some((at, rows)) = input else {
            self.last = None;
            return Some(
                json!({"available":false,"history":"","upHistory":"","downHistory":"","downText":"—","upText":"—","summaryText":"Нет данных"}),
            );
        };
        let Some((prior, old)) = &self.last else {
            self.last = Some((at, rows));
            return Some(
                json!({"available":false,"history":"","upHistory":"","downHistory":"","downText":rate(0.),"upText":rate(0.),"summaryText":"Ожидание замера"}),
            );
        };
        let dt = at.saturating_duration_since(*prior);
        if dt < Duration::from_millis(100) {
            return None;
        }
        let (mut received, mut sent) = (0u64, 0u64);
        for (key, &(rx, tx)) in &rows {
            // A newly connected interface has no baseline. Ignore it until
            // the next sample instead of counting its entire lifetime.
            if let Some(&(a, b)) = old.get(key) {
                received = received.saturating_add(rx.saturating_sub(a));
                sent = sent.saturating_add(tx.saturating_sub(b));
            }
        }
        self.last = Some((at, rows));
        let down = received as f64 / dt.as_secs_f64();
        let up = sent as f64 / dt.as_secs_f64();
        let down_text = rate(down);
        let up_text = rate(up);
        let history = append(&mut self.history, point(down));
        Some(
            json!({"available":true, "downText":down_text, "upText":up_text,
            "downBytesPerSecond":down.round(),"upBytesPerSecond":up.round(),
            "summaryText":format!("↓ {down_text}  ↑ {up_text}"),
            "history":history, "downHistory":history, "upHistory":append(&mut self.upload,point(up))}),
        )
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn monitor_skips_disconnected_loopback_tunnel_and_duplicate_interfaces() {
        assert!(eligible(1, 6, 1));
        assert!(eligible(1, 71, 0));
        assert!(!eligible(2, 6, 0));
        assert!(!eligible(1, 24, 0));
        assert!(!eligible(1, 131, 0));
        assert!(!eligible(1, 6, 2));
        assert!(snapshot().is_none());
    }
    #[test]
    fn monitor_no_fake_points_on_fast_refresh_or_baseline() {
        let now = Instant::now();
        let mut p = Traffic::default();
        let mut input = Counters::from([(1, (0, 0))]);
        assert_eq!(
            p.update(Some((now, input.clone()))).unwrap()["available"],
            false
        );
        assert!(
            p.update(Some((now + Duration::from_millis(99), input.clone())))
                .is_none()
        );
        input.insert(1, (1024 << 20, 1 << 20));
        let v = p
            .update(Some((now + Duration::from_secs(1), input)))
            .unwrap();
        assert_eq!(v["history"], "100");
        assert_eq!(v["upHistory"], "8");
        assert_eq!(v["upText"], "1.0 МБ/с");
        assert!(!v.to_string().contains("Interface"));
    }
}
