use super::*;
use chrono::Days;

fn date(s: &str) -> NaiveDate {
    s.parse().unwrap()
}

#[test]
fn month_arrows_and_spillover_cells_respect_supported_dates() {
    let mut b = agenda::Browser::default();
    let today = date("2026-01-31");
    for (boundary, forward) in [("1900-01-01", false), ("2100-12-31", true)] {
        let d = date(boundary);
        b.choose(d);
        b.change(d, true, forward);
        assert_eq!(b.day(today), d);
        b.choose(if forward {
            d + Days::new(1)
        } else {
            d - Days::new(1)
        });
        assert_eq!(b.day(today), d);
    }
    b.change(date("2024-01-31"), true, true);
    assert_eq!(b.day(today), date("2024-02-29"));
}

#[test]
fn wheel_moves_one_month_per_gesture_and_resets_after_silence() {
    let mut b = agenda::Browser::default();
    let today = date("2026-08-19");
    b.wheel(today, 0., 0.);
    assert_eq!(b.day(today), today);
    b.wheel(today, 960., 0.1);
    let july = date("2026-07-01");
    assert_eq!(b.day(today), july);
    b.wheel(july, 120., 0.25);
    b.wheel(july, 120., 0.4);
    assert_eq!(b.day(today), july);
    b.wheel(july, -960., 0.59);
    assert_eq!(b.day(today), date("2026-08-01"));
    for (s, sign) in [("1900-01-01", 120.), ("2100-12-01", -120.)] {
        let d = date(s);
        b.choose(d);
        b.wheel(d, sign, 10.);
        assert_eq!(b.day(today), d);
        b.wheel(d, sign, 11.);
        assert_eq!(b.day(today), d);
    }
}

#[test]
fn calendar_auto_uses_interface_language_and_manual_override_wins() {
    use CalendarMode::*;
    for (language, expected) in [
        ("ru-RU", Julian),
        ("zh-TW", Chinese),
        ("zh-CN", Chinese),
        ("ar-SA", UmAlQura),
        ("hi-IN", Indian),
        ("bn-BD", Bangla),
        ("ja-JP", Japanese),
        ("he-IL", Hebrew),
        ("fa-IR", Persian),
        ("th-TH", Thai),
        ("RU_ru", Julian),
        ("en-US", Gregorian),
    ] {
        assert!(Auto.resolve(language) == expected);
        assert!(Hijri.resolve(language) == Hijri);
    }
    let d = date("2026-01-14");
    assert_eq!(Auto.label(d), Julian.label(d));
    assert_eq!(Auto.secondary(d, false, false).as_deref(), Some("1/1"));
    assert_eq!(
        Julian.secondary(d + Days::new(1), false, false).as_deref(),
        Some("2")
    );
}

#[test]
fn secondary_dates_cover_regional_new_years_and_skip_duplicate_days() {
    use CalendarMode::*;
    for (mode, new_year) in [(Indian, "2024-03-21"), (Bangla, "2026-04-14")] {
        let d = date(new_year);
        assert_eq!(mode.secondary(d, true, true).as_deref(), Some("1/1"));
        assert_eq!(
            mode.secondary(d - Days::new(1), true, true).as_deref(),
            Some("30")
        );
    }
    for mode in [Gregorian, Japanese, Thai] {
        assert!(mode.secondary(date("2024-02-10"), true, true).is_none());
    }
}

#[test]
fn lunar_leap_month_keeps_dates_and_festival_takes_precedence() {
    let chinese = CalendarMode::Chinese;
    let d = date("2024-02-10");
    assert_eq!(chinese.secondary(d, false, false).as_deref(), Some("1/1"));
    assert_eq!(
        chinese.secondary(d, true, false),
        chinese.event(d, true, false)
    );
    let leap = date("2025-07-25");
    assert_eq!(lunar_key(leap), None);
    assert_eq!(
        chinese.secondary(leap, false, false).as_deref(),
        Some("1/6+")
    );
    assert_eq!(
        chinese
            .secondary(leap + Days::new(1), false, false)
            .as_deref(),
        Some("2")
    );
}

#[test]
fn compact_and_expanded_calendar_do_not_hide_weeks() {
    use calendar::Layout;
    let layout = |h, rows| Layout::new(300., h, rows, true, true);
    assert_eq!(layout(259., 5).clock, 0.);
    assert_eq!(layout(260., 5).clock, 46.);
    assert_eq!(layout(319., 5).clock, 46.);
    assert!(layout(320., 5).clock > 46.);
    assert_eq!(Layout::new(300., 400., 6, false, true).clock, 0.);
    assert!(layout(314., 5).cell > layout(314., 6).cell);
    assert_eq!(layout(500., 6).cell, 42.);
    for n in [1, 4, 5, 6] {
        for h in [104., 180., 230., 260., 285., 320., 500., 630.] {
            let l = layout(h, n);
            assert!(l.cell >= 7.);
            assert!(l.clock + l.head + l.weekdays + l.cell * n as f32 <= h + 0.01);
        }
    }
    assert!(layout(500., 6).details);
    assert!(!Layout::new(259., 500., 6, true, true).details);
    assert!(!layout(140., 6).details);
}

#[test]
fn narrow_month_uses_week_without_forgetting_user_choice() {
    assert!(!calendar::month_fits(235., 300.));
    assert!(!calendar::month_fits(360., 199.));
    assert!(calendar::month_fits(236., 200.));
    assert!(!calendar::Layout::new(299., 190., 1, true, true).details);
    assert!(calendar::Layout::new(300., 150., 1, true, true).details);
}

#[test]
fn decoration_fades_neighboring_days_and_emphasizes_festivals() {
    assert_eq!(calendar::opacity(true, false), (1., 0.62));
    assert_eq!(calendar::opacity(true, true), (1., 0.88));
    assert_eq!(calendar::opacity(false, true), (0.42, 0.34));
}

#[test]
fn calendar_cache_invalidates_when_date_or_layer_changes() {
    use CalendarMode::*;
    let d = date("2024-02-10");
    let mut cache = calendar::Details::default();
    let first = cache.days(d, 7, Chinese, false, false);
    assert_eq!(first[0].text.as_deref(), Some("1/1"));
    assert!(!first[0].festival);
    let next = cache.days(d, 7, Chinese, true, false);
    assert!(next[0].festival);
    assert_eq!(next[0].text.as_deref(), Some("Китайский Новый год"));
    let new_page = cache.days(d + Days::new(1), 35, Chinese, true, false);
    assert_eq!(new_page.len(), 35);
    assert_eq!(new_page[0].text.as_deref(), Some("2"));
    assert!(cache.days(d, 7, Gregorian, true, true)[0].text.is_none());
}

#[test]
fn today_card_caps_agenda_rows_by_available_space() {
    for (h, n) in [(180., 0), (240., 1), (260., 2), (360., 3), (400., 5)] {
        assert_eq!(calendar::agenda_capacity(360., h), n);
    }
    assert_eq!(calendar::agenda_capacity(180., 440.), 0);
}

#[test]
fn seconds_enable_clock_and_hiding_clock_clears_seconds() {
    let (mut time, mut seconds) = (false, true);
    calendar::sync_clock(&mut time, &mut seconds, true);
    assert!(time && seconds);
    time = false;
    calendar::sync_clock(&mut time, &mut seconds, false);
    assert!(!time && !seconds);
}

#[test]
fn agenda_summary_orders_overdue_before_today_and_counts_remaining_items() {
    let d = date("2026-10-10");
    let item = |date, text: &str| agenda::AgendaItem {
        date,
        time: None,
        important: false,
        marker: 0,
        text: text.into(),
        source: "Тест".into(),
    };
    let items = agenda::sorted(vec![
        item(d, "Урок"),
        item(d - Days::new(1), "Встреча"),
        item(d + Days::new(1), "Завтра"),
    ]);
    assert_eq!(
        agenda::summary(&items, d, d).as_deref(),
        Some("Встреча · ещё 1")
    );
    assert_eq!(
        agenda::summary(&items, d + Days::new(1), d).as_deref(),
        Some("Завтра")
    );
    assert!(agenda::summary(&items, d + Days::new(2), d).is_none());
}

#[test]
fn day_caption_includes_work_swaps_and_keeps_festivals_when_holidays_are_enabled() {
    let caption =
        |date, holidays| calendar::caption(CalendarMode::Chinese, date, true, false, holidays);
    let work = date("2026-10-10");
    assert_eq!(
        caption(work, true).as_deref(),
        Some("Рабочий день по переносу в Китае")
    );
    assert_eq!(caption(work, false), None);
    let new_year = date("2026-02-17");
    let text = caption(new_year, true).unwrap();
    assert!(text.contains("день 3 из 9"));
    assert_eq!(text.matches("Китайский Новый год").count(), 1);
    assert_eq!(
        caption(new_year, false).as_deref(),
        Some("Китайский Новый год")
    );
}

// DeskBox 1.6.5 GlanceFestivalService and the calendar it uses. The two
// exceptional month starts also affect forecasts in the holiday schedule.
#[test]
fn lunar_month_boundaries_and_festivals_follow_the_reference_calendar() {
    let chinese = CalendarMode::Chinese;
    for (start, month) in [("2089-09-04", 8), ("2097-08-07", 7)] {
        let first = date(start);
        assert_eq!(lunar_key(first - Days::new(1)), Some((month - 1, 29)));
        for day in 1_u8..=30 {
            let d = first + Days::new(u64::from(day - 1));
            assert_eq!(lunar_key(d), Some((month, day)), "{d}");
            let expected = if day == 1 {
                format!("1/{month}")
            } else {
                day.to_string()
            };
            assert_eq!(chinese.secondary(d, false, false), Some(expected));
            assert_eq!(
                chinese.label(d),
                Some(format!("Лунный календарь   ·   день {day}, месяц {month}"))
            );
        }
        assert_eq!(lunar_key(first + Days::new(30)), Some((month + 1, 1)));
    }
    for (d, event) in [
        ("2089-09-18", "Праздник середины осени"),
        ("2097-08-13", "Циси"),
        ("2097-08-21", "Чжунъюань"),
    ] {
        assert_eq!(festival(date(d)), Some(event));
        assert_eq!(festival(date(d) + Days::new(1)), None);
    }
    assert_eq!(holiday::mark(date("2089-09-18")), Some(holiday::Mark::Off));
    assert_eq!(holiday::mark(date("2089-09-19")), None);
}

#[test]
fn no_false_lunar_eve_before_the_first_supported_day() {
    assert_eq!(festival(date("1901-02-18")), None);
    assert_eq!(festival(date("1901-02-19")), Some("Китайский Новый год"));
    assert_eq!(festival(date("1900-04-05")), Some("Цинмин"));
}

#[test]
fn qingming_has_one_date_in_the_festival_and_period_layers() {
    for year in 1901..=2100 {
        let first = NaiveDate::from_ymd_opt(year, 4, 1).unwrap();
        let terms = first
            .iter_days()
            .take(10)
            .filter(|&d| solar_term(d) == Some("Цинмин"))
            .collect::<Vec<_>>();
        assert_eq!(terms.len(), 1, "{year}");
        assert_eq!(festival(terms[0]), Some("Цинмин"), "{year}");
    }
    assert_eq!(
        CalendarMode::Chinese
            .event(date("2100-04-04"), true, true)
            .as_deref(),
        Some("Цинмин")
    );
    assert_eq!(
        CalendarMode::Chinese.event(date("2100-04-05"), true, true),
        None
    );
}

// Near-midnight checks in China Standard Time. The 2021 winter solstice
// was at 15:59 UT (U.S. Naval Observatory, https://aa.usno.navy.mil/data/Earth_Seasons).
#[test]
fn approximate_terms_at_china_midnight_and_one_per_sector() {
    for (day, title) in [
        ("2013-07-22", "Большая жара"),
        ("2014-03-06", "Пробуждение насекомых"),
        ("2016-07-07", "Малая жара"),
        ("2019-06-21", "Летнее солнцестояние"),
        ("2021-12-21", "Зимнее солнцестояние"),
        ("2035-05-05", "Начало лета"),
    ] {
        let d = date(day);
        assert_eq!(solar_term(d), Some(title), "{day}");
        assert_eq!(solar_term(d - Days::new(1)), None);
        assert_eq!(solar_term(d + Days::new(1)), None);
    }
    for y in 1901..=2100 {
        let start = NaiveDate::from_ymd_opt(y, 1, 1).unwrap();
        let dates = start
            .iter_days()
            .take_while(|d| d.year() == y)
            .filter_map(solar_term)
            .collect::<Vec<_>>();
        assert_eq!(dates.len(), 24, "{y}");
        assert_eq!(
            dates
                .iter()
                .collect::<std::collections::BTreeSet<_>>()
                .len(),
            24,
            "{y}"
        );
    }
}

// Reproduce the independently checked years from Rust alone with --nocapture.
// The numerical reference tables are not embedded or downloaded at runtime.
#[test]
fn annual_term_pairs_for_reference_years() {
    for year in [2013, 2014, 2016, 2019, 2025, 2026, 2027, 2028, 2035] {
        let mut dates = Vec::new();
        for month in 1..=12 {
            let first = NaiveDate::from_ymd_opt(year, month, 1).unwrap();
            let days = first
                .iter_days()
                .take_while(|d| d.month() == month)
                .filter(|d| solar_term(*d).is_some())
                .map(|d| d.day())
                .collect::<Vec<_>>();
            assert_eq!(days.len(), 2, "{year}-{month}: {days:?}");
            dates.push(format!("{}-{}", days[0], days[1]));
        }
        println!("Glance UTC+8 {year}: {}", dates.join(" "));
    }
}
