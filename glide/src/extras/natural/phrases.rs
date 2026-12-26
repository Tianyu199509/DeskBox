//! Additional schedule phrases from TodoNaturalDateParser.Calendar and
//! TodoNaturalDateParser.Vocabulary (DeskBox 1.6.5, GPL-3.0-only).
use super::*;

fn weekday(s: &str) -> usize {
    match s {
        "一" | "1" => 0,
        "二" | "2" => 1,
        "三" | "3" => 2,
        "四" | "4" => 3,
        "五" | "5" => 4,
        "六" | "6" => 5,
        _ => 6,
    }
}

/// Remove the day before scanning clock digits. The numeral in 周六 is
/// Saturday, while the adjacent 三 in 周六三点 belongs to the clock.
pub(super) fn chinese_week(
    s: &mut String,
    today: NaiveDate,
) -> Result<Option<NaiveDate>, &'static str> {
    let week = rule!(r"(每个?|下|这|這|本)?(?:周|週|星期|礼拜|禮拜)([一二三四五六日天1-7])");
    let Some(c) = week.captures(s) else {
        return Ok(None);
    };
    let prefix = c.get(1).map_or("", |v| v.as_str());
    let mut span = c.get(0).unwrap().range();
    let mut days = vec![weekday(&c[2])];
    let more = rule!(r"^(?:[、,，和及]\s*(?:周|週|星期|礼拜|禮拜)?)?([一二三四五六日天])");
    while let Some(c) = more.captures(&s[span.end..]) {
        let end = span.end + c.get(0).unwrap().end();
        if s[end..].trim_start().starts_with(['点', '时', '十']) {
            break;
        }
        days.push(weekday(&c[1]));
        if days.len() > 7 {
            return Err(CONFLICT);
        }
        span.end = end;
    }
    if week.is_match(&s[span.end..]) {
        return Err(CONFLICT);
    }
    if prefix.starts_with('每') {
        let names = ["пн", "вт", "ср", "чт", "пт", "сб", "вс"];
        let list = days.iter().map(|&i| names[i]).collect::<Vec<_>>().join(" ");
        s.replace_range(span, &format!(" по {list} "));
        return Ok(None);
    }
    if days.len() != 1 {
        return Err(CONFLICT);
    }
    let current = today.weekday().num_days_from_monday() as usize;
    let ahead = if prefix == "下" {
        7 - current + days[0]
    } else {
        (days[0] + 7 - current) % 7
    };
    s.replace_range(span, " ");
    today
        .checked_add_days(Days::new(ahead as u64))
        .map(Some)
        .ok_or(INVALID)
}

pub(super) fn expand_day(s: &mut String) {
    for (short, full) in [
        ("今晚", "今天晚上"),
        ("今夜", "今天晚上"),
        ("明晚", "明天晚上"),
        ("今早", "今天早上"),
        ("明早", "明天早上"),
    ] {
        if s.contains(short) {
            *s = s.replace(short, full);
        }
    }
}

/// Explicit hours take precedence over a list's period defaults.
pub(super) fn period(
    s: &mut String,
    prefs: Preferences,
    clock: &mut Option<NaiveTime>,
) -> Result<(), &'static str> {
    let periods = rule!(
        r"(?ix)(清晨|早晨|早上|上午|午前|아침|오전|\b(?:утром|morning|morgens|matin|sabah)\b)|
        (中午|正午|정오|\b(?:(?:в\s+)?полдень|noon|mittag|midi|mediodía|meio-dia|öğlen)\b)|
        (下午|午后|오후|\b(?:дн[её]м|afternoon|nachmittag|après-midi|por\s+la\s+tarde|da\s+tarde|दोपहर|বিকেল)\b)|
        (晚上|傍晚|夕方|저녁|\b(?:вечером|evening|tonight|abends?|soir|à\s+noite|akşam)\b)|
        ([临臨]?睡前|寝る前|자기\s*전|\b(?:перед\s+сном|bedtime|before\s+bed|vor\s+dem\s+schlafen|avant\s+de\s+dormir|antes\s+de\s+dormir)\b)|
        (凌晨|午夜|\b(?:(?:в\s+)?полночь|midnight)\b)"
    );
    let mut matches = periods.captures_iter(s);
    let Some(c) = matches.next() else {
        return Ok(());
    };
    if matches.next().is_some() {
        return Err(CONFLICT);
    }
    let minutes = [
        prefs.morning,
        prefs.noon,
        prefs.afternoon,
        prefs.evening,
        prefs.bedtime,
        0,
    ]
    .into_iter()
    .enumerate()
    .find_map(|(i, m)| c.get(i + 1).map(|_| m))
    .ok_or(INVALID)?;
    if clock.is_none() {
        *clock = Some(
            NaiveTime::from_hms_opt((minutes / 60).into(), (minutes % 60).into(), 0)
                .ok_or(INVALID)?,
        );
    }
    s.replace_range(c.get(0).unwrap().range(), " ");
    Ok(())
}

pub(super) fn clean_title(s: &str, original: &str) -> String {
    let text = s.trim_matches(|c: char| {
        c.is_whitespace() || matches!(c, ',' | '，' | '、' | ';' | '。' | ':' | '：')
    });
    let text = if original.contains("リマインド") {
        text.trim_start_matches(['に', 'の'])
            .trim_end_matches('を')
            .trim()
    } else {
        text
    };
    if text.is_empty() {
        return original.trim().to_owned();
    }
    if let Some(c) =
        rule!(r"^(?:开会|開會|会议|會議)[，,：:、\s]+(.+(?:会|會|会议|會議))$").captures(text)
    {
        return rule!(r"([a-zA-Z0-9])((?:周|週|例|年|月|晨|评审|評審)[会會])$")
            .replace(&c[1], "$1 $2")
            .into_owned();
    }
    text.to_owned()
}
