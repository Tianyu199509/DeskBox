//! Two independent clocks: focus/break and a movement reminder. Only
//! deadlines and transitions are persisted. Rendering does not advance time.
use super::{
    Result, Studio,
    graph::{field, list},
    runtime::{Runtime, number, text, truth},
};
use chrono::{Local, NaiveDate};
use serde::{Deserialize, Serialize};
use serde_json::{Map, Value, json};
use std::collections::VecDeque;
pub(super) const ACTIONS: &[&str] = &[
    "pomodoro.toggle",
    "pomodoro.reset",
    "pomodoro.extend",
    "pomodoro.setPhase",
    "pomodoro.cyclePhase",
    "pomodoro.skip",
    "pomodoro.sedentaryConfirm",
    "pomodoro.sedentarySnooze",
];
const MOVES: [&str; 6] = [
    "Время встать и немного пройтись.",
    "Сделайте короткую паузу и смените позу.",
    "Отойдите от экрана на пару минут.",
    "Пора размяться.",
    "Встаньте и пройдитесь за водой.",
    "Ненадолго прервитесь и отдохните от экрана.",
];
#[derive(Clone, Copy, Default, Debug, Deserialize, Serialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
enum Phase {
    #[default]
    Focus,
    ShortBreak,
    LongBreak,
}
impl Phase {
    fn name(self) -> &'static str {
        match self {
            Self::Focus => "focus",
            Self::ShortBreak => "shortBreak",
            Self::LongBreak => "longBreak",
        }
    }
    fn label(self) -> &'static str {
        match self {
            Self::Focus => "Работа",
            Self::ShortBreak => "Короткий перерыв",
            Self::LongBreak => "Длинный перерыв",
        }
    }
    fn advance(self, cycle: u32) -> (Self, u32) {
        match self {
            Self::Focus if cycle >= 4 => (Self::LongBreak, 4),
            Self::Focus => (Self::ShortBreak, cycle),
            Self::ShortBreak => (Self::Focus, (cycle + 1).min(4)),
            Self::LongBreak => (Self::Focus, 1),
        }
    }
}
#[derive(Clone)]
struct Prefs {
    focus: u32,
    short: u32,
    long: u32,
    goal: u32,
    auto_break: bool,
    auto_work: bool,
    movement: bool,
    interval: u32,
    idle: u32,
    background: bool,
    notify: bool,
    sound: bool,
}
impl Prefs {
    fn read(v: &Map<String, Value>) -> Self {
        let get = |k: &str| v.get(k).unwrap_or(&Value::Null);
        let int = |key: &str, default: u32, min, max| {
            number(get(key))
                .map_or(default, |n| n as u32)
                .clamp(min, max)
        };
        let preset = text(get("breakPreset"));
        let mut parts = preset.split(',').map(|s| s.trim().parse::<u32>().ok());
        let short = parts
            .next()
            .flatten()
            .unwrap_or_else(|| int("shortBreakMinutes", 5, 1, 60))
            .clamp(1, 60);
        let long = parts
            .next()
            .flatten()
            .unwrap_or_else(|| int("longBreakMinutes", 15, 1, 90))
            .clamp(1, 90);
        let flow = get("flowMode").as_str().unwrap_or("semi");
        let notice = get("notifyMode").as_str().unwrap_or("toast");
        Self {
            focus: int("focusMinutes", 25, 1, 180) * 60,
            short: short * 60,
            long: long * 60,
            goal: int("dailyGoal", 8, 1, 30),
            auto_break: matches!(flow, "auto" | "semi"),
            auto_work: flow == "auto",
            movement: get("rhythmMode") == "sedentary",
            interval: int("sedentaryIntervalMin", 50, 20, 180) * 60,
            idle: int("idleAutoResetMin", 5, 0, 60) * 60,
            background: truth(get("backgroundSedentary")),
            notify: !matches!(notice, "none" | "off" | "silent"),
            sound: matches!(notice, "toast_sound" | "sound"),
        }
    }
    fn duration(&self, p: Phase) -> u32 {
        match p {
            Phase::Focus => self.focus,
            Phase::ShortBreak => self.short,
            Phase::LongBreak => self.long,
        }
    }
}
#[derive(Default, Clone, Serialize, Deserialize, Debug, PartialEq, Eq)]
#[serde(default)]
struct Track {
    total: u32,
    left: u32,
    end: Option<i64>,
    paused: bool,
}
impl Track {
    fn set(&mut self, n: u32, now: i64, start: bool) {
        self.total = n;
        self.left = n;
        self.paused = false;
        self.end = start.then(|| now.saturating_add(n as i64));
    }
    fn sync(&mut self, n: u32, now: i64) {
        if self.end.is_none() && !self.paused {
            self.set(n, now, false)
        }
        self.total = self.total.clamp(1, 10800);
        self.left = self.left.min(self.total);
        if let Some(end) = self.end {
            self.end = Some(end.min(now.saturating_add(self.total as i64)))
        }
    }
    fn remaining(&self, now: i64) -> u32 {
        self.end.map_or(self.left, |e| {
            e.saturating_sub(now).clamp(0, self.total as i64) as u32
        })
    }
    fn toggle(&mut self, now: i64) {
        if self.end.is_some() {
            self.left = self.remaining(now);
            self.end = None;
            self.paused = true
        } else {
            if self.left == 0 {
                self.left = self.total;
            }
            self.end = Some(now.saturating_add(self.left as i64));
            self.paused = false;
        }
    }
    fn add(&mut self, now: i64, extra: u32) {
        self.left = self.remaining(now).saturating_add(extra).clamp(1, 10800);
        self.total = self.total.saturating_add(extra).clamp(self.left, 10800);
        if self.end.is_some() {
            self.end = Some(now.saturating_add(self.left as i64))
        }
    }
    fn display(&self, now: i64) -> String {
        let n = self.remaining(now);
        format!("{:02}:{:02}", n / 60, n % 60)
    }
    fn progress(&self, now: i64) -> f64 {
        (1000. * (1. - self.remaining(now) as f64 / self.total.max(1) as f64))
            .round()
            .clamp(0., 1000.)
            / 10.
    }
}
#[derive(Clone, Copy)]
struct Moment {
    i: i64,
    day: NaiveDate,
    idle: Option<f64>,
}
impl Moment {
    fn now(idle: Option<f64>) -> Self {
        let date = Local::now();
        Self {
            i: date.timestamp(),
            day: date.date_naive(),
            idle,
        }
    }
}
#[derive(Clone, Default, Serialize, Deserialize)]
#[serde(default)]
pub(super) struct Rhythm {
    phase: Phase,
    focus: Track,
    cycle: u32,
    date: Option<NaiveDate>,
    completed: u32,
    minutes: u32,
    streak: u32,
    last_goal: Option<NaiveDate>,
    movement: Track,
    due: bool,
    away: bool,
    stood: u32,
    longest: u32,
    due_count: u32,
    #[serde(skip)]
    queue: VecDeque<Message>,
}
#[derive(Clone, Debug)]
struct Message {
    text: String,
    movement: bool,
    sound: bool,
}
#[derive(Clone, Debug)]
pub(crate) struct TimerNotice {
    pub id: String,
    pub message: String,
    pub movement: bool,
    pub sound: bool,
}
impl Rhythm {
    fn sync(&mut self, p: &Prefs, t: Moment) {
        if self.date != Some(t.day) {
            self.date = Some(t.day);
            self.completed = 0;
            self.minutes = 0;
            self.stood = 0;
            self.longest = 0;
            self.due_count = 0;
            if self
                .last_goal
                .is_some_and(|d| d != t.day && Some(d) != t.day.pred_opt())
            {
                self.streak = 0
            }
        }
        self.cycle = self.cycle.clamp(1, 4);
        self.focus.sync(p.duration(self.phase), t.i);
        if !self.due && !self.away {
            self.movement.sync(p.interval, t.i)
        } else {
            self.movement.total = self.movement.total.clamp(1, 10800);
            self.movement.left = self.movement.left.min(self.movement.total);
        }
    }
    fn movement_running(&self) -> bool {
        self.movement.end.is_some() || self.away || self.due
    }
    fn movement_start(&mut self, p: &Prefs, t: Moment) {
        self.movement.set(p.interval, t.i, true);
        self.due = false;
        self.away = false;
        self.queue.retain(|m| !m.movement);
    }
    fn record_break(&mut self, t: Moment) {
        self.longest = self.longest.max(
            self.movement
                .total
                .saturating_sub(self.movement.remaining(t.i)),
        );
        self.stood = self.stood.saturating_add(1);
    }
    fn send(&mut self, p: &Prefs, text: String, movement: bool) {
        if p.notify && self.queue.len() < 4 {
            self.queue.push_back(Message {
                text,
                movement,
                sound: p.sound,
            });
        }
    }
    fn pump_movement(&mut self, p: &Prefs, t: Moment) {
        if !self.movement_running() {
            return;
        }
        let idle = t.idle.unwrap_or(0.);
        if self.away {
            if p.idle == 0 || idle <= 1.5 {
                self.movement_start(p, t)
            }
            return;
        }
        if p.idle > 0 && idle >= p.idle as f64 {
            if self.due {
                self.record_break(t);
                self.movement.set(p.interval, t.i, false);
                self.queue.retain(|m| !m.movement);
            } else {
                self.movement.left = self.movement.remaining(t.i);
                self.longest = self
                    .longest
                    .max(self.movement.total.saturating_sub(self.movement.left));
                self.movement.end = None;
            }
            self.away = true;
            self.due = false;
            return;
        }
        if !self.due && self.movement.remaining(t.i) == 0 {
            self.longest = self.longest.max(self.movement.total);
            self.due = true;
            self.movement.end = None;
            self.movement.left = 0;
            self.due_count = self.due_count.saturating_add(1);
            self.send(p, self.tip().into(), true);
        }
    }
    fn tip(&self) -> &'static str {
        MOVES[(self.due_count.saturating_sub(1) as usize) % MOVES.len()]
    }
    fn next(&mut self, p: &Prefs, t: Moment, auto: bool) {
        (self.phase, self.cycle) = self.phase.advance(self.cycle);
        self.focus.set(p.duration(self.phase), t.i, auto);
    }
    fn pump(&mut self, p: &Prefs, t: Moment) -> Option<Value> {
        self.sync(p, t);
        self.pump_movement(p, t);
        if self.focus.end.is_none_or(|end| end > t.i) {
            return None;
        }
        if self.phase != Phase::Focus {
            self.next(p, t, p.auto_work);
            self.send(
                p,
                "Перерыв окончен. Время вернуться к работе.".into(),
                false,
            );
            return None;
        }
        let minutes = self.focus.total.div_ceil(60);
        self.completed = self.completed.saturating_add(1);
        self.minutes = self.minutes.saturating_add(minutes);
        if self.completed >= p.goal && self.last_goal != Some(t.day) {
            self.streak = if self.last_goal == t.day.pred_opt() {
                self.streak.saturating_add(1)
            } else {
                1
            };
            self.last_goal = Some(t.day)
        }
        let record = json!({"id":super::external::instance_id(),"date":t.day.to_string(),"duration":format!("{minutes} мин."),
            "tag":format!("{minutes} мин."),"cycle":format!("#{}/4",self.cycle)});
        self.next(p, t, p.auto_break);
        self.send(
            p,
            format!(
                "Рабочий интервал окончен. {} · {} мин.",
                self.phase.label(),
                self.focus.total / 60
            ),
            false,
        );
        Some(record)
    }

    fn apply(&mut self, p: &Prefs, t: Moment, action: &str, arg: &Value) -> Result<()> {
        self.sync(p, t);
        let extra = |default| number(arg).map_or(default, |n| n as u32).clamp(1, 10800);
        match action {
            "pomodoro.toggle" if p.movement => {
                if self.due {
                    self.record_break(t);
                    self.movement_start(p, t);
                } else if self.away {
                    self.movement_start(p, t);
                } else {
                    self.movement.toggle(t.i);
                }
            }
            "pomodoro.toggle" => {
                self.focus.toggle(t.i);
                if p.background && self.focus.end.is_some() && !self.movement_running() {
                    self.movement_start(p, t);
                }
            }
            "pomodoro.sedentaryConfirm" if self.movement_running() => {
                self.record_break(t);
                self.movement_start(p, t);
            }
            "pomodoro.sedentarySnooze" if self.movement_running() => {
                let n = self
                    .movement
                    .remaining(t.i)
                    .saturating_add(extra(900))
                    .clamp(1, 10800);
                self.movement.left = n;
                self.movement.total = self.movement.total.max(n);
                self.movement.end = Some(t.i.saturating_add(n as i64));
                self.movement.paused = false;
                self.due = false;
                self.away = false;
                self.queue.retain(|m| !m.movement);
            }
            "pomodoro.sedentaryConfirm" | "pomodoro.sedentarySnooze" => (),
            "pomodoro.reset" if p.movement => {
                self.away = false;
                self.due = false;
                self.movement.set(p.interval, t.i, false);
                self.queue.retain(|m| !m.movement);
            }
            "pomodoro.reset" => self.focus.set(p.duration(self.phase), t.i, false),
            "pomodoro.extend" if p.movement && !self.due => self.movement.add(t.i, extra(300)),
            "pomodoro.extend" if p.movement => (),
            "pomodoro.extend" => self.focus.add(t.i, extra(300)),
            "pomodoro.skip" | "pomodoro.setPhase" | "pomodoro.cyclePhase" if p.movement => (),
            "pomodoro.skip" => self.next(p, t, false),
            "pomodoro.setPhase" | "pomodoro.cyclePhase" => {
                self.phase = if action == "pomodoro.cyclePhase" {
                    match self.phase {
                        Phase::Focus => Phase::ShortBreak,
                        Phase::ShortBreak => Phase::LongBreak,
                        Phase::LongBreak => Phase::Focus,
                    }
                } else {
                    match arg.as_str() {
                        Some("focus") => Phase::Focus,
                        Some("shortBreak") => Phase::ShortBreak,
                        Some("longBreak") => Phase::LongBreak,
                        _ => return Err("Неизвестный этап таймера".into()),
                    }
                };
                self.focus.set(p.duration(self.phase), t.i, false);
            }
            _ => return Err("Неизвестное действие таймера".into()),
        }
        Ok(())
    }
    fn snapshot(&self, p: &Prefs, t: Moment) -> Value {
        let mode = if p.movement { "sedentary" } else { "pomodoro" };
        let phase = if p.movement {
            "sedentary"
        } else {
            self.phase.name()
        };
        let label = if p.movement {
            "Разминка"
        } else {
            self.phase.label()
        };
        let clock = if p.movement {
            &self.movement
        } else {
            &self.focus
        };
        let tm = clock.display(t.i);
        let running = if p.movement {
            self.movement_running()
        } else {
            self.focus.end.is_some()
        };
        let pct = clock.progress(t.i);
        let angle = (pct * 3.6 - 90.).to_radians();
        let goal = (self.completed as f64 * 100. / p.goal as f64).min(100.);
        let sat = self
            .movement
            .total
            .saturating_sub(self.movement.remaining(t.i))
            / 60;
        let action = if p.movement && self.due {
            "Подтвердить"
        } else if running {
            "Пауза"
        } else if clock.paused {
            "Продолжить"
        } else {
            "Начать"
        };
        let hint = if p.movement && self.away {
            "Пауза до возвращения"
        } else if self.due {
            self.tip()
        } else if running {
            "Идёт отсчёт"
        } else {
            "Можно начать"
        };
        let stats = format!(
            "Перерывов на разминку — {} · максимум {} мин.",
            self.stood,
            self.longest / 60
        );
        let goal_line = format!(
            "{} из {} интервалов · {} мин.",
            self.completed, p.goal, self.minutes
        );
        let mut v = json!({"mode":mode,"rhythmMode":mode,"phase":phase,"phaseLabel":label,"isRunning":running,"isPaused":clock.paused,
            "remainingSeconds":clock.remaining(t.i),"totalSeconds":clock.total,"timeText":tm,"remainingText":tm,"time":tm,"remaining":tm,
            "primaryActionText":action,"cycle":self.cycle,"cycleBadge":format!("{}/4",self.cycle),"progressPercent":pct,
            "dailyGoal":p.goal,"todayCompleted":self.completed,"completedToday":self.completed,"todayMinutes":self.minutes,"goalPercent":goal,
            "streakDays":self.streak,"todayDate":t.day.to_string(),"todayDurationText":format!("{} мин.",self.minutes),
            "tipX":78.+68.*angle.cos(),"tipY":78.+68.*angle.sin(),"phaseHint":hint,"goalSummary":goal_line});
        let health = json!({"isAway":p.movement&&self.away,"isAwaySuspended":p.movement&&self.away,"isDue":p.movement&&self.due,
            "satMinutes":sat,"satMinutesText":sat,"intervalMin":p.interval/60,"sedentaryIntervalMin":p.interval/60,
            "stoodCount":self.stood,"longestSitMin":self.longest/60,"microAction":self.tip(),"healthSummary":stats,
            "confirmActionText":"Я встал","snoozeActionText":"Через 15 минут","sedentaryIsRunning":self.movement_running(),
            "sedentaryIsDue":self.due,"sedentaryIsAway":self.away,"sedentaryProgressPercent":self.movement.progress(t.i),
            "sedentarySatMinutes":sat,"pomodoroIsRunning":self.focus.end.is_some(),"pomodoroTimeText":self.focus.display(t.i),
            "capsuleTitle":label,"capsuleBadge":tm,"capsuleSummary":hint,"headerPill":label,"dialSubtext":hint,"phasePill":label,
            "streakBadge":format!("Серия · {} дн.",self.streak)});
        v.as_object_mut()
            .unwrap()
            .extend(health.as_object().unwrap().clone());
        v
    }
}
pub(super) fn enabled(doc: &Value) -> bool {
    list(doc, "sources")
        .iter()
        .any(|s| field(s, "type") == "pomodoro")
}
fn idle() -> Option<f64> {
    if crate::testing() {
        return None;
    }
    use windows_sys::Win32::{
        System::SystemInformation::GetTickCount64,
        UI::Input::KeyboardAndMouse::{GetLastInputInfo, LASTINPUTINFO},
    };
    let mut info = LASTINPUTINFO {
        cbSize: size_of::<LASTINPUTINFO>() as u32,
        dwTime: 0,
    };
    // SAFETY: retrieves only the last input timestamp for this session.
    // No key codes, mouse positions or application names are requested.
    unsafe {
        (GetLastInputInfo(&mut info) != 0)
            .then(|| (GetTickCount64() as u32).wrapping_sub(info.dwTime) as f64 / 1000.)
    }
}
impl TimerNotice {
    pub fn play(&self) {
        if !self.sound || crate::testing() {
            return;
        }
        use windows::{
            Win32::Media::Audio::{PlaySoundW, SND_ALIAS, SND_ASYNC, SND_NODEFAULT, SND_NOSTOP},
            core::w,
        };
        // SAFETY: a static system alias, no path or pointer supplied by a widget.
        unsafe {
            let _ = PlaySoundW(
                w!("SystemNotification"),
                None,
                SND_ALIAS | SND_ASYNC | SND_NODEFAULT | SND_NOSTOP,
            );
        }
    }
}
impl Runtime {
    pub(super) fn timer(&mut self, action: &str, value: &Value) -> Result<()> {
        let prefs = Prefs::read(&self.settings);
        let clock = self.rhythm.get_or_insert_with(Default::default);
        let t = Moment::now(None);
        clock.apply(&prefs, t, action, value)?;
        self.sources.values["pomodoro"] = clock.snapshot(&prefs, t);
        Ok(())
    }
    pub(super) fn draw_timer(&mut self, doc: &Value, live: bool) {
        if !enabled(doc) {
            return;
        }
        let p = Prefs::read(&self.settings);
        let t = Moment::now(None);
        let mut empty = Rhythm::default();
        let state = self.rhythm.as_deref_mut().unwrap_or(&mut empty);
        if live {
            state.sync(&p, t)
        } else {
            state.pump(&p, t);
        }
        self.sources.values["pomodoro"] = state.snapshot(&p, t);
    }
    fn pump_timer(&mut self, doc: &Value, t: Moment) {
        let Some(clock) = self.rhythm.as_mut() else {
            return;
        };
        let prefs = Prefs::read(&self.settings);
        if let Some(mut rec) = clock.pump(&prefs, t) {
            let label = self
                .state
                .get("currentTask")
                .and_then(Value::as_str)
                .unwrap_or_default()
                .trim();
            let label = if label.is_empty() {
                format!("Интервал {}", clock.completed)
            } else {
                label.chars().take(200).collect()
            };
            rec["task"] = label.clone().into();
            rec["text"] = label.into();
            let max = doc["collections"]["sessions"]["maxItems"]
                .as_u64()
                .unwrap_or(100)
                .clamp(1, 100) as usize;
            let rows = self.rows.entry("sessions".into()).or_default();
            rows.insert(0, rec);
            rows.truncate(max);
            while !self.within_quota() && self.rows.get("sessions").is_some_and(|r| !r.is_empty()) {
                self.rows.get_mut("sessions").unwrap().pop();
            }
        }
    }
}
impl Studio {
    pub(crate) fn advance_timers(&mut self) {
        let mut away = None;
        for draft in &mut self.library {
            if let Some(c) = &draft.run.rhythm
                && enabled(&draft.manifest)
            {
                let read_idle = c.movement_running() && Prefs::read(&draft.run.settings).idle > 0;
                let idle = if read_idle {
                    *away.get_or_insert_with(idle)
                } else {
                    None
                };
                draft.run.pump_timer(&draft.manifest, Moment::now(idle));
            }
        }
    }
    pub(crate) fn timer_notice(&mut self) -> Option<TimerNotice> {
        for d in &mut self.library {
            if let Some(c) = d.run.rhythm.as_mut()
                && let Some(m) = c.queue.pop_front()
            {
                return Some(TimerNotice {
                    id: d.instance.clone(),
                    message: format!("{} · {}", d.name(), m.text),
                    movement: m.movement,
                    sound: m.sound,
                });
            }
        }
        None
    }
    pub(crate) fn timer_action(&mut self, id: &str, action: &str) -> bool {
        if let Some(i) = self
            .library
            .iter()
            .position(|d| d.instance == id && enabled(&d.manifest))
        {
            if action == "open" {
                self.select_widget(i);
                return true;
            }
            let d = &mut self.library[i];
            if !d.run.rhythm.as_ref().is_some_and(|r| r.due) {
                return false;
            }
            return d.run.timer(action, &Value::Null).is_ok();
        }
        false
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn t(i: i64, idle: u32) -> Moment {
        Moment {
            i,
            day: NaiveDate::from_ymd_opt(2026, 6, 1).unwrap(),
            idle: Some(idle as f64),
        }
    }
    fn prefs(v: Value) -> Prefs {
        Prefs::read(v.as_object().unwrap())
    }
    fn start(r: &mut Rhythm, p: &Prefs) {
        r.apply(p, t(0, 0), "pomodoro.toggle", &Value::Null)
            .unwrap()
    }
    #[test]
    fn independent_mode_switch_pause_and_restore() {
        let mut r = Rhythm::default();
        let mut p = prefs(json!({}));
        start(&mut r, &p);
        assert_eq!(r.snapshot(&p, t(30, 0))["timeText"], "24:30");
        p.movement = true;
        r.apply(&p, t(30, 0), "pomodoro.toggle", &Value::Null)
            .unwrap();
        r.apply(&p, t(60, 0), "pomodoro.skip", &Value::Null)
            .unwrap();
        assert_eq!(r.phase, Phase::Focus);
        let mut r: Rhythm = serde_json::from_value(json!(r)).unwrap();
        assert_eq!(r.snapshot(&p, t(90, 0))["pomodoroTimeText"], "23:30");
        r.apply(&p, t(90, 0), "pomodoro.toggle", &Value::Null)
            .unwrap();
        p.movement = false;
        assert_eq!(r.snapshot(&p, t(180, 0))["timeText"], "22:00");
        assert_eq!(r.movement.remaining(200), 2940);
        assert!(r.movement.paused);
    }
    #[test]
    fn idle_pauses_away_then_resets_on_return() {
        let p = prefs(json!({"rhythmMode":"sedentary","sedentaryIntervalMin":20}));
        let mut r = Rhythm::default();
        start(&mut r, &p);
        r.pump(&p, t(400, 290));
        assert!(!r.away);
        r.pump(&p, t(410, 300));
        assert!(r.away);
        let held = r.movement.remaining(410);
        r.pump(&p, t(1800, 1000));
        assert_eq!(r.movement.remaining(1800), held);
        assert!(r.queue.is_empty());
        r.pump(&p, t(1801, 1));
        assert_eq!(r.movement.remaining(1801), 1200);
        assert!(!r.away);
    }
    #[test]
    fn due_once_snooze_and_automatic_confirmation() {
        let p = prefs(json!({"rhythmMode":"sedentary","sedentaryIntervalMin":20}));
        let mut r = Rhythm::default();
        start(&mut r, &p);
        r.pump(&p, t(1200, 0));
        r.pump(&p, t(1220, 0));
        assert_eq!(r.queue.len(), 1);
        assert!(r.due);
        let hint = r.tip();
        r.apply(&p, t(1221, 0), "pomodoro.sedentarySnooze", &json!(900))
            .unwrap();
        assert!(!r.due);
        assert_eq!(r.movement.remaining(1221), 900);
        r.pump(&p, t(2121, 0));
        assert_ne!(hint, r.tip());
        r.apply(&p, t(2122, 0), "pomodoro.sedentaryConfirm", &Value::Null)
            .unwrap();
        assert_eq!(r.stood, 1);
        assert!(!r.due);
        assert_eq!(r.movement.remaining(2122), 1200);
        r.pump(&p, t(3322, 0));
        assert!(r.due);
        r.pump(&p, t(3630, 300));
        assert!(r.away);
        assert!(!r.due);
        assert_eq!(r.stood, 2);
        assert!(r.queue.is_empty());
        let mut tomorrow = t(86400, 0);
        tomorrow.day = tomorrow.day.succ_opt().unwrap();
        r.pump(&p, tomorrow);
        assert_eq!(r.stood, 0);
        assert_eq!(r.longest, 0);
    }
    #[test]
    fn auto_flow_tracks_cycles_sessions_and_goal_without_duplicate_completion() {
        let p = prefs(
            json!({"focusMinutes":1,"breakPreset":"1,2","dailyGoal":2,"flowMode":"auto","notifyMode":"silent"}),
        );
        let mut r = Rhythm::default();
        start(&mut r, &p);
        for i in 0..4 {
            let now = i * 120 + 60;
            assert!(r.pump(&p, t(now, 0)).is_some());
            assert!(r.pump(&p, t(now, 0)).is_none());
            if i < 3 {
                assert_eq!(r.phase, Phase::ShortBreak);
                r.pump(&p, t(now + 60, 0));
            }
        }
        assert_eq!(r.phase, Phase::LongBreak);
        assert_eq!(r.minutes, 4);
        assert_eq!(r.streak, 1);
        r.pump(&p, t(540, 0));
        assert_eq!(r.cycle, 1);
        assert_eq!(r.phase, Phase::Focus);
        assert!(r.queue.is_empty());
    }
    #[test]
    fn disabled_idle_tracking_keeps_background_reminder() {
        let p = prefs(
            json!({"focusMinutes":180,"backgroundSedentary":true,"sedentaryIntervalMin":20,"idleAutoResetMin":0}),
        );
        let mut r = Rhythm::default();
        start(&mut r, &p);
        r.pump(&p, t(1200, 600));
        assert!(r.due && !r.away);
        let snap = r.snapshot(&p, t(1200, 600));
        assert_eq!(snap["mode"], "pomodoro");
        assert_eq!(snap["sedentaryIsDue"], true);
        assert_eq!(snap["remainingSeconds"], 9600);
        assert_eq!(r.queue.len(), 1);
    }
}
