//! Natural scheduling for the quick add field. Parsing never mutates a task.
//! Ambiguous numeric dates and clock times need an explicit choice. An anchor
//! freezes relative reminders while the user edits the draft.
use super::*;
use chrono::{Days, NaiveDateTime, NaiveTime, TimeDelta, Timelike};
use regex::{Captures, Regex};
use std::sync::LazyLock;

#[cfg(test)]
mod parity;

macro_rules! rule {
    ($source:literal) => {{
        static PATTERN: LazyLock<Regex> =
            LazyLock::new(|| Regex::new($source).expect("schedule rule"));
        &*PATTERN
    }};
}
mod phrases;
mod preferences;
mod repeat;
pub(super) use preferences::Preferences;
use repeat::Repetition;
#[derive(Clone)]
#[cfg_attr(test, derive(Debug))]
pub(super) struct Plan {
    pub task: Task,
    pub alternate: Option<Task>,
    pub issue: Option<&'static str>,
}
const INVALID: &str = "Проверьте дату или время.";
const CONFLICT: &str = "Найдено несколько сроков. Укажите один.";
fn plain(text: &str, day: Option<NaiveDate>, now: NaiveDateTime) -> Task {
    Task {
        text: text.trim().to_string(),
        date: day.map(|d| d.to_string()),
        reminder: day.map(|_| 0),
        created_at: Some(now.to_string()),
        ..Default::default()
    }
}
fn number(s: &str) -> Option<u32> {
    if let Ok(n) = s.parse() {
        return Some(n);
    }
    let small = |c| match c {
        '一' => Some(1),
        '二' | '兩' | '两' => Some(2),
        '三' => Some(3),
        '四' => Some(4),
        '五' => Some(5),
        '六' => Some(6),
        '七' => Some(7),
        '八' => Some(8),
        '九' => Some(9),
        '〇' | '零' => Some(0),
        _ => None,
    };
    if let Some((lo, hi)) = s.split_once('十') {
        let tens = if lo.is_empty() {
            1
        } else {
            small(lo.chars().next()?)?
        };
        return Some(
            10 * tens
                + if hi.is_empty() {
                    0
                } else {
                    small(hi.chars().next()?)?
                },
        );
    }
    if s.chars().count() == 1 {
        small(s.chars().next()?)
    } else {
        None
    }
}
fn digits(text: &str) -> String {
    text.chars()
        .map(|c| {
            for zero in ['０', '٠', '۰', '०', '০'] {
                let diff = (c as u32).wrapping_sub(zero as u32);
                if diff <= 9 {
                    return (b'0' + diff as u8) as char;
                }
            }
            match c {
                '：' => ':',
                '／' => '/',
                '點' => '点',
                '鐘' => '钟',
                '時' => '时',
                '個' => '个',
                '兩' => '两',
                '後' => '后',
                _ => c,
            }
        })
        .collect()
}
pub(super) fn edit_time(text: &str) -> Option<NaiveTime> {
    let s = digits(text.trim());
    if s.contains(':') {
        return schedule::time(&s);
    }
    if !s.bytes().all(|c| c.is_ascii_digit()) || !(1..=4).contains(&s.len()) {
        return None;
    }
    let value = s.parse::<u32>().ok()?;
    let (h, m) = if s.len() <= 2 {
        (value, 0)
    } else {
        (value / 100, value % 100)
    };
    NaiveTime::from_hms_opt(h, m, 0)
}
pub(super) fn lead(text: &str) -> Option<u16> {
    let s = digits(text.trim());
    s.bytes()
        .all(|b| b.is_ascii_digit())
        .then(|| s.parse().ok())
        .flatten()
        .filter(|&n| n <= 10080)
}
fn date_options(
    a: u32,
    b: u32,
    year: Option<i32>,
    today: NaiveDate,
) -> Option<(NaiveDate, Option<NaiveDate>)> {
    let make = |m, d| match year {
        Some(y) => NaiveDate::from_ymd_opt(y, m, d),
        None => (0..=4)
            .filter_map(|i| NaiveDate::from_ymd_opt(today.year() + i, m, d))
            .find(|&d| d >= today),
    };
    let one = make(b, a);
    let two = make(a, b);
    Some((
        one.or(two)?,
        two.filter(|d| Some(*d) != one && one.is_some()),
    ))
}
fn parse_slash(c: &Captures<'_>, today: NaiveDate) -> Option<(NaiveDate, Option<NaiveDate>)> {
    let a = c[1].parse::<u32>().ok()?;
    let b = c[2].parse::<u32>().ok()?;
    let tail = c.get(3).and_then(|t| t.as_str().parse::<u32>().ok());
    if c[1].len() == 4 {
        return Some((NaiveDate::from_ymd_opt(a as i32, b, tail?)?, None));
    }
    if tail.is_some_and(|y| y < 1000) {
        return None;
    }
    date_options(a, b, tail.map(|y| y as i32), today)
}
fn duration(text: &str) -> Option<u32> {
    if matches!(text, "полчаса" | "半小时") {
        return Some(30);
    }
    if matches!(text, "полтора часа" | "一个半小时" | "一小时半") {
        return Some(90);
    }
    let re = rule!(
        r"(?i)([0-9一两二三四五六七八九十]+)\s*(час(?:а|ов)?|ч\b|hours?|hrs?|小时|分钟|minutes?|mins?|мин(?:ут[уые]?)?)"
    );
    let mut minutes = 0u32;
    for c in re.captures_iter(text) {
        let n = number(&c[1])?;
        let mult = if c[2].to_lowercase().starts_with(['ч', 'h', '小']) {
            60
        } else {
            1
        };
        minutes = minutes.checked_add(n.checked_mul(mult)?)?;
    }
    (1..=10080).contains(&minutes).then_some(minutes)
}
fn relative(s: &str) -> Option<(std::ops::Range<usize>, u32)> {
    let c=rule!(r"(?i)(?:\b(?:через|in|dans)\s+(полчаса|полтора часа|[0-9]+\s*(?:час(?:а|ов)?|ч\b|hours?|hrs?|minutes?|mins?|мин(?:ут[уые]?)?)(?:\s*[0-9]+\s*(?:мин(?:ут[уые]?)?|minutes?|mins?))?)|((?:一个半小时|一小时半|半小时|[0-9一两二三四五六七八九十]+(?:小时|分钟|min)){1,2})后)").captures(s)?;
    let value = c.get(1).or_else(|| c.get(2))?.as_str().to_lowercase();
    Some((c.get(0)?.range(), duration(&value)?))
}
fn notification(text: &mut String) -> Result<Option<Option<u16>>, &'static str> {
    if let Some(m) =
        rule!(r"(?i)(?:без напоминания|не напоминай|不用提醒|不要提醒|no reminder)").find(text)
    {
        text.replace_range(m.range(), " ");
        return Ok(Some(None));
    }
    if let Some(c)=rule!(r"(?i)(?:(?:напомни(?: мне)? )?за\s+|提前\s*|remind me\s+)(半小时|полчаса|[0-9一两二三四五六七八九十]+\s*(?:分钟|小时|час(?:а|ов)?|мин(?:ут[уы]?)?|minutes?|hours?))(?:提醒我?| before| до начала)?").captures(text){
        let n=duration(&c[1].to_lowercase()).ok_or(INVALID)?;
        text.replace_range(c.get(0).unwrap().range()," ");
        return Ok(Some(Some(n as u16)))
    }
    Ok(None)
}

fn extract_day(
    s: &mut String,
    today: NaiveDate,
) -> Result<(Option<NaiveDate>, Option<NaiveDate>), &'static str> {
    if let Some(c) = rule!(r"\b([0-9]{1,4})/([0-9]{1,2})(?:/([0-9]{1,4}))?\b").captures(s) {
        if c.get(3).is_none() && (c[1].len() != 2 || c[2].len() != 2) {
            return Ok((None, None));
        }
        let (first, second) = parse_slash(&c, today).ok_or(INVALID)?;
        s.replace_range(c.get(0).unwrap().range(), " ");
        return Ok((Some(first), second));
    }
    if let Some(c) =
        rule!(r"(?:(明年|今年|[0-9]{4}年))?([0-9]{1,2})月([0-9]{1,2})[日号號]").captures(s)
    {
        let year = match c.get(1).map(|t| t.as_str()) {
            Some("明年") => today.year() + 1,
            Some("今年") | None => today.year(),
            Some(v) => v.trim_end_matches('年').parse().map_err(|_| INVALID)?,
        };
        let when = NaiveDate::from_ymd_opt(
            year,
            c[2].parse().map_err(|_| INVALID)?,
            c[3].parse().map_err(|_| INVALID)?,
        )
        .ok_or(INVALID)?;
        s.replace_range(c.get(0).unwrap().range(), " ");
        return Ok((Some(when), None));
    }
    if let Some(c) =
        rule!(r"\b(?:[0-9]{4}-[0-9]{2}-[0-9]{2}|[0-9]{2}\.[0-9]{2}\.[0-9]{4})\b").find(s)
    {
        let t = c
            .as_str()
            .parse::<NaiveDate>()
            .or_else(|_| NaiveDate::parse_from_str(c.as_str(), "%d.%m.%Y"))
            .map_err(|_| INVALID)?;
        s.replace_range(c.range(), " ");
        return Ok((Some(t), None));
    }
    let re = rule!(
        r"(?i)(明后天|后天|послезавтра|day after tomorrow|今天|今日|сегодня|today|明天|明日|내일|завтра|tomorrow|morgen|demain|mañana|amanhã|yarın|غد[ً]?ا[ً]?|कल|আগামীকাল)"
    );
    let matches = re
        .find_iter(s)
        .filter(|m| {
            let c = m.as_str().chars().next().unwrap();
            if c.is_ascii_alphabetic() || ('А'..='я').contains(&c) {
                return !s[..m.start()]
                    .chars()
                    .next_back()
                    .is_some_and(char::is_alphabetic)
                    && !s[m.end()..].chars().next().is_some_and(char::is_alphabetic);
            }
            true
        })
        .collect::<Vec<_>>();
    if matches.len() > 1 {
        return Err(CONFLICT);
    }
    if let Some(m) = matches.first() {
        let ahead = match m.as_str().to_lowercase().as_str() {
            "今天" | "今日" | "сегодня" | "today" => 0,
            "后天" | "послезавтра" | "day after tomorrow" => 2,
            _ => 1,
        };
        let range = m.range();
        s.replace_range(range, " ");
        return Ok((
            Some(today.checked_add_days(Days::new(ahead)).ok_or(INVALID)?),
            None,
        ));
    }
    Ok((None, None))
}
struct ClockMatch {
    span: std::ops::Range<usize>,
    time: NaiveTime,
    unclear: bool,
    alarm: bool,
}
fn find_clocks(s: &str) -> Result<Vec<ClockMatch>, &'static str> {
    let re = rule!(
        r"(?i)(?:(?:\b(?:в|at|um|saat|à|às)\s+|a las\s+|الساعة\s+))?(?:(下午|上午|中午|今晚|晚上|早上|凌晨|午后|오후|오전|днём|вечером|утром|дня|вечера|утра|दोपहर|বিকেল)\s*)?([0-9]{1,2}|[零〇一二两三四五六七八九十]{1,3})(?:(?::([0-9]{1,2}))|(?:\s*(点|时|시|Uhr\b|h\b|बजे|টা)(?:([0-9]{1,2})分|半|に|에|য়)?))?(?:\s*(am\b|pm\b|de la tarde|de la mañana|مساءً?|صباحًا|час(?:а|ов)?(?: дня| вечера| утра)?\b|дня\b|вечера\b|утра\b))?"
    );
    let mut result = vec![];
    for c in re.captures_iter(s) {
        let m = c.get(0).unwrap();
        let context = c.get(1).map_or("", |m| m.as_str());
        let suffix = c.get(6).map_or("", |m| m.as_str());
        let before = &s[..m.start()];
        let after = &s[m.end()..];
        if (context.is_empty() && suffix.is_empty() && c.get(3).is_none() && c.get(4).is_none())
            || before.ends_with(['.', ':', '/', '-'])
            || before.chars().last().is_some_and(|x| x.is_ascii_digit())
            || after.starts_with(':')
            || after.starts_with("子")
        {
            continue;
        }
        if c.get(3).is_some_and(|v| v.as_str().len() != 2) {
            return Err(INVALID);
        }
        let mut h = number(&c[2]).ok_or(INVALID)?;
        let mins = if m.as_str().ends_with('半') {
            30
        } else {
            c.get(3)
                .or_else(|| c.get(5))
                .and_then(|d| number(d.as_str()))
                .unwrap_or(0)
        };
        let period = format!("{context} {suffix}").to_lowercase();
        let pm = [
            "pm",
            "下午",
            "晚上",
            "中午",
            "今晚",
            "午后",
            "오후",
            "днём",
            "вечером",
            "дня",
            "вечера",
            "de la tarde",
            "مساء",
            "दोपहर",
            "বিকেল",
        ]
        .iter()
        .any(|k| period.contains(k));
        let am = [
            "am",
            "上午",
            "早上",
            "凌晨",
            "오전",
            "утром",
            "утра",
            "صباح",
            "de la mañana",
        ]
        .iter()
        .any(|k| period.contains(k));
        if (am || pm) && h > 12 {
            return Err(INVALID);
        }
        if pm && h < 12 {
            h += 12
        } else if am && h == 12 {
            h = 0
        }
        let unclear = !pm
            && !am
            && (1..=11).contains(&h)
            && c.get(4).is_some_and(|m| matches!(m.as_str(), "点" | "时"));
        let time = NaiveTime::from_hms_opt(h, mins, 0).ok_or(INVALID)?;
        let alarm = after.trim_start().starts_with("提醒")
            || before.trim_end().ends_with("напомни в")
            || before.trim_end().ends_with("напомни");
        result.push(ClockMatch {
            span: m.range(),
            time,
            unclear,
            alarm,
        });
        if result.len() > 2 {
            return Err(CONFLICT);
        }
    }
    Ok(result)
}
fn recurrence(s: &mut String) {
    if let Some(c) = rule!(r"每隔([0-9一两二三四五六七八九十]+)天").captures(s)
        && let Some(n) = number(&c[1])
    {
        s.replace_range(c.get(0).unwrap().range(), &format!(" каждые {n} дней "));
    }
    for (source, ru) in [
        ("工作日", "по будням"),
        ("每周末", "по сб вс"),
        ("每週末", "по сб вс"),
        ("每天", "ежедневно"),
        ("每月", "ежемесячно"),
        ("每周", "еженедельно"),
    ] {
        *s = s.replace(source, &format!(" {ru} "));
    }
    for (en, ru) in [
        (rule!(r"(?i)\b(?:every day|daily)\b"), "ежедневно"),
        (rule!(r"(?i)\b(?:on weekdays|every weekday)\b"), "по будням"),
        (rule!(r"(?i)\b(?:every week|weekly)\b"), "еженедельно"),
        (rule!(r"(?i)\b(?:every month|monthly)\b"), "ежемесячно"),
    ] {
        *s = en.replace_all(s, ru).into_owned();
    }
}

fn try_plan(
    text: &str,
    day: Option<NaiveDate>,
    now: NaiveDateTime,
    prefs: Preferences,
) -> Result<Plan, &'static str> {
    let unchanged = || Plan {
        task: plain(text, day, now),
        alternate: None,
        issue: None,
    };
    if !prefs.enabled
        || text.len() > 4096
        || text.contains(['\n', '\r'])
        || text.contains("://")
        || text.contains('\\')
        || rule!(r"(?i)\.(?:pdf|docx?|xlsx?|pptx?|txt|md|png|jpg|zip|exe|lnk)$")
            .is_match(text.trim())
    {
        return Ok(unchanged());
    }
    let mut s = digits(text);
    phrases::expand_day(&mut s);
    if rule!(r"(?i)(?:晚点提醒|напомни позже|remind me later)").is_match(&s) {
        return Err("Укажите точное время напоминания.");
    }
    let mut offset = notification(&mut s)?;
    let weekday = phrases::chinese_week(&mut s, now.date())?;
    let mut alt_t = None;
    let mut clock = None;
    let mut alt_d = None;
    let mut date;
    if let Some((span, minutes)) = relative(&s) {
        let when = now
            .checked_add_signed(TimeDelta::minutes(minutes as i64))
            .ok_or(INVALID)?;
        date = Some(when.date());
        clock = Some(when.time());
        s.replace_range(span, " ");
        if weekday.is_some()
            || extract_day(&mut s, now.date())?.0.is_some()
            || relative(&s).is_some()
            || !find_clocks(&s)?.is_empty()
        {
            return Err(CONFLICT);
        }
    } else {
        (date, alt_d) = extract_day(&mut s, now.date())?;
        if date.is_some() && (weekday.is_some() || extract_day(&mut s, now.date())?.0.is_some()) {
            return Err(CONFLICT);
        }
        date = date.or(weekday);
        if alt_d.is_some() && prefs.month_first {
            std::mem::swap(&mut date, &mut alt_d);
        }
        if let Some(m) =
            rule!(r"(?i)\b(?:через|in)\s+([1-9][0-9]{0,3})\s+(?:день|дня|дней|days?)\b")
                .captures(&s)
        {
            if date.is_some() {
                return Err(CONFLICT);
            }
            date = Some(
                now.date()
                    .checked_add_days(Days::new(m[1].parse().map_err(|_| INVALID)?))
                    .ok_or(INVALID)?,
            );
            s.replace_range(m.get(0).unwrap().range(), " ");
        }
        let clocks = find_clocks(&s)?;
        match clocks.as_slice() {
            [one] => {
                clock = Some(one.time);
                if one.unclear {
                    alt_t = one.time.with_hour(one.time.hour() + 12);
                }
            }
            [a, b] if a.alarm != b.alarm => {
                let (event, alarm) = if a.alarm { (b, a) } else { (a, b) };
                let mut due = event.time;
                let mut reminder = alarm.time;
                if event.unclear && reminder.hour() >= 12 {
                    due = due.with_hour(due.hour() + 12).ok_or(INVALID)?;
                }
                if alarm.unclear && due.hour() >= 12 {
                    reminder = reminder.with_hour(reminder.hour() + 12).ok_or(INVALID)?;
                }
                let lead = (due - reminder).num_minutes();
                if !(0..=10080).contains(&lead) || offset.is_some() {
                    return Err(CONFLICT);
                }
                clock = Some(due);
                offset = Some(Some(lead as u16));
            }
            [] => {}
            _ => return Err(CONFLICT),
        }
        for m in clocks.iter().rev() {
            s.replace_range(m.span.clone(), " ");
        }
        phrases::period(&mut s, prefs, &mut clock)?;
    }
    if alt_t.is_some() && alt_d.is_some() {
        return Err(CONFLICT);
    }
    recurrence(&mut s);
    if clock.is_some() || date.is_some() {
        s=rule!(r"(?i)(?:напомни(?: мне)?\b|напомнить\b|remind me(?: to)?\b|rappelle-moi(?: de)?\b|提醒我?|リマインドして|알려 줘|erinnere mich\b|recuérdame\b|lembre-me(?: de)?\b|ذكرني|hatırlat|याद दिलाना|মনে করিয়ে দাও)").replace_all(&s," ").into_owned();
        s = rule!(r"(?i)^\s*(?:to|в|на|о|an den)\s+")
            .replace(&s, "")
            .into_owned();
    }
    let title = phrases::clean_title(&s, text);
    let input = if let Some(t) = clock {
        format!("{} {title}", t.format("%H:%M"))
    } else {
        title
    };
    let mut t = Task::parse(&input, date.or(day), now);
    if let Some(d) = date {
        t.date = Some(d.to_string());
    }
    if let Some(clock) = clock {
        t.time = Some(clock.format("%H:%M").to_string());
        if t.due().is_none() {
            t.date = Some(now.date().to_string());
        }
        t.reminder = Some(0);
    }
    if let Some(value) = offset {
        t.reminder = value;
    } else if t.due().is_some() && t.time.is_none() {
        // Only newly created tasks inherit a reminder. A saved None is an explicit opt-out.
        t.reminder.get_or_insert(0);
    }
    if t.due().is_none() && t.repeat == Repeat::None && t.time.is_none() {
        if offset.is_some_and(|n| n.is_some()) {
            return Err("Для напоминания нужен срок.");
        }
        return Ok(unchanged());
    }
    if date.is_none()
        && day.is_some()
        && offset.is_none()
        && clock.is_none()
        && t.repeat == Repeat::None
        && t.text == input
    {
        t.text = text.trim().to_string();
    }
    let alternate = if alt_d.is_some() || alt_t.is_some() {
        let mut alt = t.clone();
        if let Some(d) = alt_d {
            alt.date = Some(d.to_string());
        }
        if let Some(when) = alt_t {
            alt.time = Some(when.format("%H:%M").to_string());
            if date.is_none() && day.is_none() {
                alt.date = Some(
                    if when < now.time() {
                        now.date().succ_opt().unwrap_or(now.date())
                    } else {
                        now.date()
                    }
                    .to_string(),
                );
            }
        }
        Some(alt)
    } else {
        None
    };
    let issue = if alternate.is_some() {
        Some("Выберите один из двух сроков.")
    } else {
        None
    };
    Ok(Plan {
        task: t,
        alternate,
        issue,
    })
}
impl Preferences {
    pub(super) fn parse(self, text: &str, day: Option<NaiveDate>, now: NaiveDateTime) -> Plan {
        try_plan(text, day, now, self).unwrap_or_else(|e| Plan {
            task: plain(text, day, now),
            alternate: None,
            issue: Some(e),
        })
    }
}
#[cfg(test)]
pub(super) fn parse(text: &str, day: Option<NaiveDate>, now: NaiveDateTime) -> Plan {
    Preferences::default().parse(text, day, now)
}

#[derive(Default)]
pub(super) struct Draft {
    source: String,
    preferences: Preferences,
    save_source: bool,
    day: Option<NaiveDate>,
    anchor: Option<NaiveDateTime>,
    plan: Option<Plan>,
    detached: bool,
    manual: Option<(String, String, String)>,
    repeat_edit: Option<Repetition>,
    error: Option<&'static str>,
    override_due: Option<(Option<String>, Option<String>)>,
    override_alarm: Option<Option<u16>>,
    override_repeat: Option<Repetition>,
}
fn caption(t: &Task) -> String {
    let mut s = t
        .due()
        .map(|d| d.format("%d.%m.%Y").to_string())
        .unwrap_or_default();
    if let Some(clock) = t.time.as_deref() {
        s.push_str(&format!("  {clock}"));
    }
    s
}
impl Draft {
    #[cfg(test)]
    pub fn update(&mut self, text: &str, day: Option<NaiveDate>, now: NaiveDateTime) {
        self.update_with(text, day, now, Preferences::default())
    }

    pub(super) fn update_with(
        &mut self,
        text: &str,
        day: Option<NaiveDate>,
        now: NaiveDateTime,
        prefs: Preferences,
    ) {
        if text.trim().is_empty() {
            *self = Self::default();
            return;
        }
        if self.source == text
            && self.day == day
            && self.preferences == prefs
            && self.plan.is_some()
        {
            return;
        }
        let changed_day = self.day != day;
        if changed_day {
            *self = Self::default();
        }
        if relative(&digits(text)).map(|p| p.1) != relative(&digits(&self.source)).map(|p| p.1) {
            self.anchor = None;
        }
        self.source = text.to_string();
        self.save_source = false;
        self.preferences = prefs;
        self.day = day;
        let anchor = *self.anchor.get_or_insert(now);
        let mut plan = prefs.parse(text, day, anchor);
        if let Some((date, time)) = &self.override_due {
            plan.task.date.clone_from(date);
            plan.task.time.clone_from(time);
            plan.issue = None;
            plan.alternate = None;
        }
        for task in std::iter::once(&mut plan.task).chain(plan.alternate.iter_mut()) {
            if let Some(alarm) = self.override_alarm {
                task.reminder = alarm;
            }
            if let Some(repetition) = self.override_repeat {
                repetition.apply(task);
            }
        }
        self.plan = Some(plan);
    }
    pub fn selected(&self) -> Option<Task> {
        let plan = self.plan.as_ref()?;
        if self.manual.is_some() || self.repeat_edit.is_some() {
            return None;
        }
        if self.detached {
            return Some(plain(&self.source, None, self.anchor?));
        }
        if plan.issue.is_some() {
            return None;
        }
        let mut t = plan.task.clone();
        if self.save_source && t.notes.is_empty() && t.text != self.source.trim() {
            t.notes = self.source.trim().to_owned();
        }
        Some(t)
    }
    fn choose(&mut self, mut t: Task) {
        // Never cache the optional source note. Revoking the checkbox or
        // changing the draft must revoke consent before the task is added.
        t.notes.clear();
        let previous = self.plan.as_ref().map(|plan| &plan.task);
        let repetition = Repetition::from(&t);
        if self.detached || previous.map(Repetition::from) != Some(repetition) {
            self.override_repeat = Some(repetition);
            repetition.apply(&mut t);
        }
        if self.detached
            || self.plan.as_ref().is_some_and(|p| p.issue.is_some())
            || previous.is_none_or(|old| old.date != t.date || old.time != t.time)
        {
            self.override_due = Some((t.date.clone(), t.time.clone()));
        }
        if self.detached || previous.is_none_or(|old| old.reminder != t.reminder) {
            self.override_alarm = Some(t.reminder);
        }
        self.plan = Some(Plan {
            task: t,
            alternate: None,
            issue: None,
        });
        self.manual = None;
        self.repeat_edit = None;
        self.error = None;
        self.detached = false;
    }
    pub fn ui(&mut self, ui: &mut Ui) {
        let Some(Plan {
            task,
            alternate,
            issue,
        }) = self.plan.clone()
        else {
            return;
        };
        if let Some(edit) = &mut self.repeat_edit {
            edit.ui(ui);
            ui.horizontal(|ui| {
                if ui.button("Применить").clicked() {
                    let mut t = task;
                    self.repeat_edit.unwrap().apply(&mut t);
                    self.choose(t);
                } else if ui.button("Отмена").clicked() {
                    self.repeat_edit = None;
                }
            });
            return;
        }
        if let Some((date, time, lead_text)) = &mut self.manual {
            let mut apply = false;
            let mut cancel = false;
            ui.horizontal_wrapped(|ui| {
                ui.add(
                    TextEdit::singleline(date)
                        .hint_text("ДД.ММ.ГГГГ")
                        .desired_width(92.),
                );
                ui.add(
                    TextEdit::singleline(time)
                        .hint_text("ЧЧ:ММ")
                        .desired_width(62.),
                );
                ui.add(
                    TextEdit::singleline(lead_text)
                        .hint_text("За мин")
                        .desired_width(64.),
                )
                .on_hover_text("Пусто — без напоминания. 0 — в срок. До 10080 минут.");
                apply = ui.button("Готово").clicked();
                cancel = ui.button("Отмена").clicked();
            });
            if apply {
                let d = NaiveDate::parse_from_str(date.trim(), "%d.%m.%Y")
                    .or_else(|_| date.trim().parse::<NaiveDate>())
                    .ok();
                let time_value = edit_time(time);
                let minutes = lead(lead_text);
                if let Some(d) = d
                    && (time.trim().is_empty() || time_value.is_some())
                    && (lead_text.trim().is_empty() || minutes.is_some())
                {
                    let mut t = task;
                    if self.detached {
                        Repetition::default().apply(&mut t);
                    }
                    t.date = Some(d.to_string());
                    t.time = time_value.map(|t| t.format("%H:%M").to_string());
                    t.reminder = minutes;
                    self.choose(t);
                } else {
                    self.error = Some("Проверьте дату, время и интервал от 0 до 10 080 минут.");
                }
            } else if cancel {
                self.manual = None;
                self.error = None;
            }
            if let Some(e) = self.error {
                ui.colored_label(ui.visuals().error_fg_color, e);
            }
            return;
        }
        if self.detached {
            ui.horizontal_wrapped(|ui| {
                if ui
                    .small_button("Без срока  ·  вернуть распознавание")
                    .clicked()
                {
                    *self = Self::default();
                } else if ui.small_button("Срок…").clicked() {
                    self.manual = Some((
                        Local::now().format("%d.%m.%Y").to_string(),
                        String::new(),
                        String::new(),
                    ));
                }
            });
            return;
        }
        if let Some(reason) = issue {
            ui.colored_label(ui.visuals().warn_fg_color, reason);
        }
        if issue.is_none() && task.date.is_some() && task.text != self.source.trim() {
            ui.checkbox(
                &mut self.save_source,
                "Сохранить исходную фразу в пояснении",
            )
            .on_hover_text(
                "Только для этой задачи. Пояснения входят в её экспорт и резервные копии.",
            );
        }
        ui.horizontal_wrapped(|ui| {
            if let Some(alt) = alternate {
                for t in [&task, &alt] {
                    if ui.button(caption(t)).clicked() {
                        self.choose(t.clone());
                    }
                }
            } else if let Some(t) = self.selected()
                && let Some(day) = t.due()
            {
                let past = day.and_time(
                    t.clock()
                        .unwrap_or(NaiveTime::from_hms_opt(23, 59, 59).unwrap()),
                ) < Local::now().naive_local();
                ui.label(RichText::new(caption(&t)).color(if past {
                    ui.visuals().warn_fg_color
                } else {
                    accent(ui)
                }));
                if past {
                    ui.weak("Срок прошёл");
                }
                if t.time.is_some()
                    && ui
                        .small_button("Время ×")
                        .on_hover_text("Убрать время, напоминание и повтор")
                        .clicked()
                {
                    let mut edited = t.clone();
                    edited.time = None;
                    edited.reminder = None;
                    Repetition::default().apply(&mut edited);
                    self.choose(edited);
                    self.override_repeat = Some(Repetition::default());
                    self.override_alarm = Some(None);
                }
                if let Some(n) = t.reminder
                    && ui
                        .small_button(if n == 0 {
                            "В срок ×".to_string()
                        } else {
                            format!("За {n} мин ×")
                        })
                        .clicked()
                {
                    let mut edited = t.clone();
                    edited.reminder = None;
                    self.choose(edited);
                }
                if t.repeat != Repeat::None
                    && ui
                        .small_button(format!("{} ×", Repetition::from(&t).caption()))
                        .clicked()
                {
                    let mut edited = t.clone();
                    Repetition::default().apply(&mut edited);
                    self.choose(edited);
                }
                if ui.small_button("Повтор…").clicked() {
                    self.repeat_edit = Some(Repetition::from(&t));
                }
            }
            if ui.small_button("Срок…").clicked() {
                let t = self.selected().unwrap_or_else(|| task.clone());
                self.manual = Some((
                    t.due()
                        .unwrap_or_else(|| Local::now().date_naive())
                        .format("%d.%m.%Y")
                        .to_string(),
                    t.time.unwrap_or_default(),
                    t.reminder.map(|n| n.to_string()).unwrap_or_default(),
                ));
            }
            if (issue.is_some() || task.date.is_some())
                && ui
                    .small_button("Как текст")
                    .on_hover_text("Оставить введённую фразу без срока")
                    .clicked()
            {
                self.detached = true;
                self.save_source = false;
            }
        });
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn now() -> NaiveDateTime {
        NaiveDate::from_ymd_opt(2026, 12, 17)
            .unwrap()
            .and_hms_opt(10, 0, 0)
            .unwrap()
    }
    #[test]
    fn input_language_does_not_depend_on_the_russian_ui() {
        for text in [
            "明天下午3点提醒我开会，sallo周会",
            "明天下午３點提醒我開會",
            "Remind me to call tomorrow at 3 pm",
            "明日午後3時に会議をリマインドして",
            "내일 오후 3시에 회의 알려 줘",
            "Erinnere mich morgen um 15 Uhr an den Termin",
            "Rappelle-moi de téléphoner demain à 15h",
            "Recuérdame llamar mañana a las 3 de la tarde",
            "Lembre-me de ligar amanhã às 15:00",
            "Yarın saat 15:00 toplantıyı hatırlat",
            "Напомни мне завтра в 15:00 позвонить",
            "ذكرني غدًا الساعة ٣ مساءً بالاجتماع",
            "कल दोपहर ३ बजे मीटिंग याद दिलाना",
            "আগামীকাল বিকেল ৩টায় মিটিং মনে করিয়ে দাও",
        ] {
            let p = parse(text, None, now());
            let t = &p.task;
            assert!(
                p.issue.is_none()
                    && t.date.as_deref() == Some("2026-12-18")
                    && t.time.as_deref() == Some("15:00")
                    && t.reminder == Some(0),
                "{text} => {p:?}"
            );
        }
    }
    #[test]
    fn event_and_alarm_are_independent() {
        for (text, offset) in [
            ("明天下午三点开会提前45分钟提醒我", Some(45)),
            ("明天下午3点开会，提前两小时提醒", Some(120)),
            ("明天15点开会，2点提醒", Some(60)),
            ("明天下午2点提醒我，3点开会", Some(60)),
            ("明天下午3点开会，下午2点提醒我", Some(60)),
            ("明天15:00开会，提前20分钟提醒", Some(20)),
            ("明天15:00开会，提前半小时提醒", Some(30)),
            ("明天下午3点开会，不用提醒", None),
            ("Звонок завтра в 15:00, напомни за 45 минут", Some(45)),
            ("Звонок завтра в 15:00 без напоминания", None),
            ("Встреча завтра в 15:00, напомни в 14:20", Some(40)),
        ] {
            let p = parse(text, None, now());
            assert!(
                p.issue.is_none()
                    && p.task.time.as_deref() == Some("15:00")
                    && p.task.reminder == offset,
                "{text} => {p:?}"
            );
        }
    }
    #[test]
    fn relative_times_are_frozen_and_manual_override_survives_title_edits() {
        for (text, min) in [
            ("半小时后提醒我喝水", 30),
            ("一个半小时后提醒我喝水", 90),
            ("2小时30分钟后提醒我喝水", 150),
            ("15分钟后提醒我喝水", 15),
            ("30min后提醒我喝水", 30),
            ("remind me in 20 minutes to call", 20),
            ("dans 10 minutes rappelle-moi de partir", 10),
            ("Позвонить через полтора часа", 90),
            ("Через 2 часа 30 минут встреча", 150),
        ] {
            let mut draft = Draft::default();
            draft.update(text, None, now());
            draft.update(&format!("{text} !"), None, now() + TimeDelta::minutes(7));
            let t = draft.selected().unwrap();
            assert_eq!(
                t.clock(),
                Some((now() + TimeDelta::minutes(min)).time()),
                "{text} => {t:?}"
            );
            let mut manual = t.clone();
            manual.reminder = None;
            manual.time = Some("16:30".into());
            draft.choose(manual);
            draft.update(
                &format!("Новое {text}"),
                None,
                now() + TimeDelta::minutes(15),
            );
            let t = draft.selected().unwrap();
            assert_eq!(t.time.as_deref(), Some("16:30"));
            assert!(t.reminder.is_none());
        }
    }
    #[test]
    fn never_commit_unclear_or_invalid_dates_silently() {
        for text in [
            "03/04 15:00 call",
            "明天3点提醒我开会",
            "晚点提醒我开会",
            "明天下午3点到4点开会",
            "明天25:90开会",
            "2027-02-29 提交",
        ] {
            let mut d = Draft::default();
            d.update(text, None, now());
            assert!(d.selected().is_none(), "{text}");
            d.detached = true;
            assert_eq!(d.selected().unwrap().text, text);
        }
        for text in [
            "明年2月28号下午三点提醒我开会",
            "02/28/2027 15:00 remind me to call",
            "28/02/2027 15:00 remind me to call",
            "2027/02/28 15:00 remind me to call",
        ] {
            let p = parse(text, None, now());
            assert!(
                p.issue.is_none()
                    && p.task.date.as_deref() == Some("2027-02-28")
                    && p.task.time.as_deref() == Some("15:00"),
                "{text} =>{p:?}"
            );
        }
    }
    #[test]
    fn non_schedule_is_never_rewritten() {
        for text in [
            "https://test.com/2026-12-17/15:00",
            r"C:\文档\明天15点提醒我开会.docx",
            "明天下午提醒我开会.pdf",
            "发布 v1.2.3",
            "1/2 + 1/3",
            "喝 1/2 杯水",
            "三个点子",
            "Заметка 3.14",
            "Черновик расписания",
        ] {
            let p = parse(text, None, now());
            assert!(
                p.issue.is_none() && p.task.date.is_none() && p.task.text == text,
                "{text} => {p:?}"
            );
        }
    }
    #[test]
    fn editing_compact_clock_lead_and_recurrence() {
        for (input, expected) in [
            ("09:30", 570),
            ("915", 555),
            ("０９：３５", 575),
            ("١٦٣٠", 990),
            ("0", 0),
            ("23", 1380),
            ("24:00", -1),
            ("23:60", -1),
            ("15:", -1),
            ("", -1),
        ] {
            assert_eq!(
                edit_time(input).map_or(-1, |t| (t.num_seconds_from_midnight() / 60) as i32),
                expected
            );
        }
        for (s, ok) in [
            ("０", true),
            ("10080", true),
            ("10081", false),
            ("3.5", false),
            ("-1", false),
            ("abc", false),
        ] {
            assert_eq!(lead(s).is_some(), ok);
        }
        for (s, r) in [
            ("每周一三五下午三点提醒我开会", Repeat::Weekly),
            ("每隔两天下午三点提醒我开会", Repeat::Daily),
            ("工作日下午三点提醒我开会", Repeat::Weekdays),
        ] {
            let p = parse(s, None, now());
            assert_eq!(p.task.repeat, r, "{p:?}");
        }
    }
}
