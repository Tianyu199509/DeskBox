//! Offscreen rendering, fixed local dates and synthetic tasks.
use super::*;
use chrono::TimeZone;

fn example(face: Face) -> Glance {
    let mut g = Glance::default();
    g.prefs.face = face;
    g.prefs.clock = Clock::Hour24;
    g.agenda = sorted(
        [
            ("2026-12-26", "Отчёт"),
            ("2026-12-27", "Звонок"),
            ("2026-12-28", "Поездка"),
        ]
        .into_iter()
        .map(|(date, text)| AgendaItem {
            date: date.parse().unwrap(),
            time: None,
            important: false,
            marker: 4,
            text: text.into(),
            source: "Планы".into(),
        })
        .collect(),
    );
    g
}

fn draw(g: &mut Glance, width: f32, height: f32) -> Vec<(String, f32)> {
    let ctx = Context::default();
    let mut defs = FontDefinitions::default();
    let fonts = defs.families[&FontFamily::Proportional].clone();
    defs.families.insert(FontFamily::Name("semi".into()), fonts);
    ctx.set_fonts(defs);
    let rect = Rect::from_min_size(Pos2::ZERO, vec2(width, height));
    let now = Local
        .with_ymd_and_hms(2026, 12, 27, 13, 35, 57)
        .single()
        .unwrap();
    let mut out = ctx.run_ui(
        RawInput {
            focused: true,
            screen_rect: Some(rect),
            ..Default::default()
        },
        |ui| match g.prefs.face {
            Face::PhotoClock | Face::Editorial => g.clock_face(ui, rect, now, Color32::WHITE),
            Face::TodayCard => g.today_face(ui, rect, now, Color32::WHITE),
            _ => g.calendar_face(ui, rect, now, now.date_naive(), Color32::WHITE),
        },
    );
    out.textures_delta.clear();
    out.shapes
        .iter()
        .filter_map(|s| match &s.shape {
            epaint::Shape::Text(t) => Some((
                t.galley.text().to_owned(),
                t.galley.job.sections.first()?.format.font_id.size,
            )),
            _ => None,
        })
        .collect()
}

fn visible(g: &mut Glance, height: f32) -> String {
    draw(g, 460., height)
        .into_iter()
        .map(|(s, _)| s)
        .collect::<Vec<_>>()
        .join("\n")
}

#[test]
fn editorial_prioritizes_overdue_then_today_and_respects_consent() {
    let mut g = example(Face::Editorial);
    let shown = visible(&mut g, 275.);
    assert!(
        shown.contains("Отчёт · ещё 1") && !shown.contains("Поездка"),
        "{shown}"
    );
    g.prefs.tasks = false;
    assert!(!visible(&mut g, 275.).contains("Отчёт"));
    g.prefs.tasks = true;
    g.prefs.face = Face::PhotoClock;
    assert!(!visible(&mut g, 275.).contains("Отчёт"));
}

#[test]
fn week_strip_keeps_one_line_only_above_threshold() {
    let mut g = example(Face::WeekStrip);
    assert!(!visible(&mut g, 189.).contains("Отчёт"));
    for height in [190., 350.] {
        let shown = visible(&mut g, height);
        assert!(
            shown.contains("Отчёт · ещё 1") && !shown.contains("Звонок"),
            "{shown}"
        );
    }
}

#[test]
fn today_card_keeps_only_rows_that_fit_and_reports_remainder() {
    let mut g = example(Face::TodayCard);
    let short = visible(&mut g, 209.);
    assert!(!short.contains("Отчёт"), "{short}");
    let narrow = draw(&mut g, 199., 300.);
    assert!(!narrow.iter().any(|(s, _)| s.contains("Отчёт")));
    let medium = visible(&mut g, 230.);
    assert!(
        medium.contains("Отчёт") && medium.contains("Ещё 1") && !medium.contains("Звонок"),
        "{medium}"
    );
    let tall = visible(&mut g, 280.);
    assert!(
        tall.contains("Отчёт") && tall.contains("Звонок") && !tall.contains("Поездка"),
        "{tall}"
    );
}

#[test]
fn day_number_is_independent_from_header_and_uses_bounded_scale() {
    for (scale, expected) in [(-1., 90.), (0.5, 67.5), (1., 90.), (1.3, 117.), (3., 121.5)] {
        let mut g:Glance = serde_json::from_value(serde_json::json!({"prefs":{"face":"TodayCard","date":false,"weekday":false,"time":false,"time_scale":scale}})).unwrap();
        let drawn = draw(&mut g, 300., 350.);
        assert!(
            drawn
                .iter()
                .any(|(s, sz)| s == "27" && (sz - expected).abs() < 0.1),
            "{drawn:?}"
        );
    }
}

#[test]
fn year_cannot_be_an_orphan_label() {
    let prefs = Display {
        date: false,
        year: true,
        weekday: false,
        ..Default::default()
    };
    assert_eq!(prefs.date("2026-12-27".parse().unwrap()), "");
}

#[test]
fn calendar_surface_and_time_preferences_survive_restart() {
    let prefs = serde_json::json!({"time_scale":1.25, "calendar_material":"FollowImage", "image_transparency":0.75, "time_font":"Monospace"});
    let g: Glance = serde_json::from_value(serde_json::json!({"prefs":prefs})).unwrap();
    let saved = serde_json::to_value(g).unwrap();
    for (k, v) in prefs.as_object().unwrap() {
        assert_eq!(&saved["prefs"][k], v, "{k}");
    }
}
#[test]
fn week_strip_header_survives_when_clock_is_hidden() {
    let mut g = example(Face::WeekStrip);
    g.prefs.time = false;
    let shown = visible(&mut g, 260.);
    assert!(
        shown.contains("Воскресенье") && shown.contains("27 декабря") && !shown.contains("13:35"),
        "{shown}"
    );
}

#[test]
fn holiday_countdown_is_a_fallback_instead_of_a_second_agenda() {
    for face in [Face::Editorial, Face::TodayCard, Face::WeekStrip] {
        let mut g = example(face);
        g.prefs.holidays = true;
        let with_tasks = visible(&mut g, 300.);
        assert!(
            with_tasks.contains("Отчёт") && !with_tasks.contains("через"),
            "{face:?} {with_tasks}"
        );
        g.agenda = sorted(vec![]);
        let without_tasks = visible(&mut g, 300.);
        assert_eq!(
            without_tasks.matches("через").count(),
            1,
            "{face:?} {without_tasks}"
        );
    }
}

#[test]
fn clock_scale_changes_rendered_time_across_faces() {
    for face in [
        Face::Editorial,
        Face::PhotoClock,
        Face::WeekStrip,
        Face::MonthCalendar,
    ] {
        let size = |scale: f32| {
            let mut g: Glance = serde_json::from_value(
                serde_json::json!({"prefs":{"face":face,"clock":"Hour24","time_scale":scale}}),
            )
            .unwrap();
            let labels = draw(&mut g, 460., 360.);
            labels
                .iter()
                .find(|(s, _)| s == "13:35")
                .unwrap_or_else(|| panic!("{face:?} {labels:?}"))
                .1
        };
        assert!(size(0.75) < size(1.25), "{face:?}");
    }
}

#[test]
fn settings_and_sizes_match_style_policy_at_boundaries() {
    let mut p = Display {
        date: false,
        year: true,
        ..Default::default()
    };
    p.sync_date(true);
    assert!(p.date && p.year);
    p.date = false;
    p.sync_date(false);
    assert!(!p.date && !p.year);
    let r = Rect::from_min_size(Pos2::ZERO, vec2(320., 250.));
    assert_eq!(p.clock_size(Face::WeekStrip, r, false), 38.5);
    assert_eq!(p.clock_size(Face::WeekStrip, r, true), 28.);
    assert_eq!(p.clock_size(Face::TodayCard, r, true), 90.);
    for invalid in [f32::NAN, f32::INFINITY, -1., 0.] {
        p.time_scale = invalid;
        assert_eq!(p.clock_size(Face::TodayCard, r, false), 90.);
    }
}

#[test]
fn today_card_keeps_overdue_and_independent_time_format() {
    let mut g = example(Face::TodayCard);
    g.prefs.clock = Clock::Hour12;
    g.prefs.time = false;
    let mut items = g.agenda.to_vec();
    items[1].time = Some(chrono::NaiveTime::from_hms_opt(16, 25, 0).unwrap());
    g.agenda = sorted(items);
    let labels = visible(&mut g, 360.);
    assert!(
        labels.contains("Просрочено") && labels.contains("4:25 PM") && !labels.contains("1:35 PM"),
        "{labels}"
    );
    g.prefs.tasks = false;
    let hidden = visible(&mut g, 360.);
    assert!(
        !hidden.contains("Просрочено") && !hidden.contains("4:25") && !hidden.contains("Звонок")
    );
}

#[test]
fn task_projection_trims_unicode_without_editing_the_journal() {
    let v = serde_json::json!({"tasks":[
        {"date":"2026-12-27","text":""},
        {"date":"2026-12-27","text":"  \t\n\u{00a0} "},
        {"date":"2026-12-27","text":"  \u{00a0}Проект  на завтра\t  ","marker":6},
        {"date":"2026-12-27","text":"Готово","done":true},
        {"text":"Не назначена"}
    ],"notes":[]});
    let extras = crate::extras::Extras::new(&v);
    let mut tasks = Vec::new();
    extras.agenda(&mut tasks, "Работа");
    assert_eq!(tasks.len(), 1, "{tasks:?}");
    assert_eq!(tasks[0].text, "Проект  на завтра");
    assert_eq!(tasks[0].marker, 6);
    assert_eq!(
        extras.journal_snapshot().unwrap()["tasks"][2]["text"],
        v["tasks"][2]["text"]
    );
}

fn timed_month(clock: Clock) -> Glance {
    let mut g = example(Face::MonthCalendar);
    g.prefs.clock = clock;
    g.prefs.time = false;
    let mut items = g.agenda.to_vec();
    items[1].time = Some(chrono::NaiveTime::from_hms_opt(16, 25, 0).unwrap());
    g.agenda = sorted(items);
    g
}

#[test]
fn monthly_agenda_rows_obey_the_selected_clock_even_with_header_hidden() {
    for (clock, expected, other) in [
        (Clock::Hour12, "4:25 PM", "16:25"),
        (Clock::Hour24, "16:25", "4:25 PM"),
    ] {
        let labels = visible(&mut timed_month(clock), 520.);
        assert!(
            labels.contains("Звонок") && labels.contains(expected) && !labels.contains(other),
            "{labels}"
        );
    }
}

#[test]
fn monthly_hover_uses_the_same_clock_as_the_day_popup() {
    let mut g = timed_month(Clock::Hour12);
    let ctx = Context::default();
    let mut defs = FontDefinitions::default();
    let fonts = defs.families[&FontFamily::Proportional].clone();
    defs.families.insert(FontFamily::Name("semi".into()), fonts);
    ctx.set_fonts(defs);
    let rect = Rect::from_min_size(Pos2::ZERO, vec2(440., 230.));
    let now = Local
        .with_ymd_and_hms(2026, 12, 27, 13, 35, 57)
        .single()
        .unwrap();
    let mut frame = |time, events| {
        let mut output = ctx.run_ui(
            RawInput {
                focused: true,
                time: Some(time),
                events,
                screen_rect: Some(rect),
                ..Default::default()
            },
            |ui| g.calendar_face(ui, rect, now, now.date_naive(), Color32::WHITE),
        );
        output.textures_delta.clear();
        output.shapes
    };
    let cells = frame(0., vec![]);
    let pos = cells
        .iter()
        .find_map(|s| match &s.shape {
            epaint::Shape::Text(t) if t.galley.text() == "27" => {
                Some(t.visual_bounding_rect().center())
            }
            _ => None,
        })
        .expect("Ячейка текущего дня");
    frame(0.1, vec![Event::PointerMoved(pos)]);
    frame(1., vec![]);
    frame(2., vec![]);
    let mut shown = String::new();
    for s in frame(3., vec![]) {
        if let epaint::Shape::Text(t) = s.shape {
            shown.push_str(t.galley.text());
            shown.push('\n');
        }
    }
    assert!(
        shown.contains("Планы") && shown.contains("Звонок"),
        "Не найдена подсказка: {shown}"
    );
    assert!(
        shown.contains("4:25 PM") && !shown.contains("16:25"),
        "{shown}"
    );
}
