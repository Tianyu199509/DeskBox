//! A shared in-flight Open-Meteo observation per rounded coordinate pair.
//! No key, city name or coordinates are logged or persisted in this registry.
use super::*;
use std::{
    collections::HashMap,
    sync::{Arc, LazyLock, Mutex, OnceLock, Weak},
};

type Job = OnceLock<Result<Forecast>>;
fn shared(key: String, request: impl FnOnce() -> Result<Forecast>) -> Result<Forecast> {
    subscribed(key, || {}, request)
}
fn subscribed(
    key: String,
    acquired: impl FnOnce(),
    request: impl FnOnce() -> Result<Forecast>,
) -> Result<Forecast> {
    static FETCH: LazyLock<Mutex<HashMap<String, Weak<Job>>>> = LazyLock::new(Mutex::default);
    let item = {
        let mut jobs = FETCH.lock().unwrap_or_else(|e| e.into_inner());
        jobs.retain(|_, weak| weak.strong_count() > 0);
        if let Some(item) = jobs.get(&key).and_then(Weak::upgrade) {
            item
        } else {
            let item = Arc::new(Job::new());
            jobs.insert(key, Arc::downgrade(&item));
            item
        }
    };
    acquired();
    item.get_or_init(request).clone()
}
pub(super) fn open(city: City) -> Result<Box<Snapshot>> {
    if !city.valid() {
        return Err(INVALID);
    }
    let path = city.forecast_path();
    let data = shared(path.clone(), || observations::parse(&get(FORECAST, &path)?))?;
    Ok(Box::new(Snapshot {
        city,
        received: Local::now().timestamp(),
        data,
        from_msn: false,
    }))
}

pub(super) fn finish(
    primary: Result<Box<Snapshot>>,
    fallback: impl FnOnce() -> Result<Box<Snapshot>>,
    allowed: bool,
) -> Result<Reply> {
    let mut s = match primary {
        Ok(mut s) => {
            observations::insert_observation(&mut s.data);
            if allowed
                && observations::needs_backup(&s.data)
                && let Ok(alt) = fallback()
            {
                observations::blend(&mut s, &alt);
            }
            s
        }
        Err(e) if allowed => {
            let mut s = fallback().map_err(|_| e)?;
            s.data.details.fallback = true;
            s
        }
        Err(e) => return Err(e),
    };
    observations::insert_observation(&mut s.data);
    if !s.valid() {
        return Err(INVALID);
    }
    Ok(Reply::Weather(s))
}
fn retry(failures: u32) -> i64 {
    60 * match failures {
        0 => 0,
        1 => 2,
        2 => 5,
        3 => 15,
        _ => 30,
    }
}
#[derive(Default)]
pub(super) struct Refresh {
    next: i64,
    failures: u32,
    background: bool,
}
impl Refresh {
    pub fn reset(&mut self) {
        *self = Self::default();
    }
    fn failed(&mut self, now: i64) {
        self.background = false;
        self.failures = self.failures.saturating_add(1);
        self.next = now.saturating_add(retry(self.failures));
    }
    fn ready(&self, now: i64, received: i64, mins: u32) -> bool {
        if !matches!(mins, 15 | 30 | 60 | 120 | 180) {
            return false;
        }
        if self.next != 0 {
            return now >= self.next;
        }
        now.saturating_sub(received) >= i64::from(mins) * 60 || received > now.saturating_add(60)
    }
}
impl Weather {
    pub(super) fn schedule(&mut self, now: i64) {
        if crate::testing()
            || self.pending.is_some()
            || self.choosing
            || self.msn.enabled
            || self.msn.target.is_some()
        {
            return;
        }
        if let Some(s) = self.saved.as_ref()
            && !s.from_msn
            && self.refresh.ready(now, s.received, self.prefs.minutes)
        {
            let city = s.city.clone();
            self.refresh.background = true;
            self.request(move || forecast(city));
        }
    }
    pub(super) fn on_error(&mut self, error: &'static str) {
        if self.refresh.background {
            self.refresh.failed(Local::now().timestamp());
        }
        self.error = Some(error);
    }
    pub(super) fn remember_provider(&mut self, entry: &Snapshot) {
        let other = self
            .saved
            .iter()
            .map(|s| &**s)
            .chain(self.others.iter())
            .find(|s| s.city.same(&entry.city) && s.from_msn != entry.from_msn);
        self.alternates
            .retain(|s| !s.city.same(&entry.city) || s.from_msn != entry.from_msn);
        if let Some(old) = other {
            self.alternates.retain(|s| !s.city.same(&entry.city));
            self.alternates.insert(0, old.clone());
            self.alternates.truncate(MAX_CITIES);
        }
    }
    pub(super) fn clean_sources(&mut self) {
        let (current, others) = (&self.saved, &self.others);
        self.alternates.retain(|s| {
            current
                .iter()
                .map(|s| &**s)
                .chain(others.iter())
                .any(|entry| entry.city.same(&s.city) && s.from_msn != entry.from_msn)
        });
    }
    pub(super) fn switch_offline(&mut self) {
        let Some(s) = &self.saved else { return };
        if let Some(i) = self
            .alternates
            .iter()
            .position(|x| x.city.same(&s.city) && x.from_msn != s.from_msn)
        {
            let alt = self.alternates.remove(i);
            self.activate(Box::new(alt));
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::{AtomicUsize, Ordering};
    fn snapshot() -> Box<Snapshot> {
        serde_json::from_value(super::super::tests::fixture()).unwrap()
    }
    #[test]
    fn bounded_backoff_and_future_cache_timestamps() {
        let mut r = Refresh::default();
        assert!(!r.ready(100, 5, 0));
        assert!(!r.ready(600, 25, 15));
        assert!(r.ready(1200, 25, 15));
        assert!(r.ready(600, 1000, 15));
        for sec in [120, 300, 900, 1800, 1800] {
            r.failed(3000);
            assert!(!r.ready(2999 + sec, 60, 15));
            assert!(r.ready(3000 + sec, 60, 15));
        }
        r.reset();
        assert!(!r.ready(3100, 3000, 60));
    }
    #[test]
    fn one_fallback_per_job_and_no_network_without_opt_in() {
        let calls = AtomicUsize::new(0);
        let backup = || {
            calls.fetch_add(1, Ordering::Relaxed);
            Ok(snapshot())
        };
        assert!(finish(Err(INVALID), backup, false).is_err());
        assert_eq!(calls.load(Ordering::Relaxed), 0);
        let Reply::Weather(alt) = finish(Err(INVALID), backup, true).unwrap() else {
            panic!()
        };
        assert!(alt.data.details.fallback);
        let mut primary = snapshot();
        primary.from_msn = true;
        assert!(finish(Ok(primary), backup, true).is_ok());
        assert_eq!(calls.load(Ordering::Relaxed), 2);
    }
    #[test]
    fn concurrent_waiters_share_the_same_fetch() {
        let (tx, rx) = std::sync::mpsc::channel();
        let (entered, started) = std::sync::mpsc::channel();
        let calls = AtomicUsize::new(0);
        std::thread::scope(|scope| {
            let count = &calls;
            let first = scope.spawn(move || {
                shared("fixture-1".into(), || {
                    count.fetch_add(1, Ordering::Relaxed);
                    entered.send(()).unwrap();
                    rx.recv_timeout(Duration::from_secs(3)).unwrap();
                    Ok(snapshot().data)
                })
            });
            started.recv_timeout(Duration::from_secs(3)).unwrap();
            let second = scope.spawn(|| {
                subscribed(
                    "fixture-1".into(),
                    || tx.send(()).unwrap(),
                    || {
                        count.fetch_add(1, Ordering::Relaxed);
                        Err(OFFLINE)
                    },
                )
            });

            assert!(first.join().unwrap().is_ok());
            assert!(second.join().unwrap().is_ok());
        });
        assert_eq!(calls.load(Ordering::Relaxed), 1);
    }
    #[test]
    fn provider_cache_survives_a_restart_and_is_removed_with_the_city() {
        let mut w = Weather::default();
        w.activate(snapshot());
        let mut msn = snapshot();
        msn.from_msn = true;
        msn.data.current.temperature_2m = 32.;
        w.activate(msn);
        let mut w = Weather::new(&w.value());
        assert_eq!(w.alternates.len(), 1);
        w.switch_offline();
        assert!(!w.saved.as_ref().unwrap().from_msn);
        assert_eq!(w.alternates[0].data.current.temperature_2m, 32.);
        w.saved = None;
        w.clean_sources();
        assert!(w.alternates.is_empty());
    }
}
