//! Adapted from DeskBox TodoNaturalScheduleTests, b0adc5e (GPL-3.0-only).
use super::*;
use serde_json::json;

fn now() -> NaiveDateTime {
    NaiveDate::from_ymd_opt(2026, 12, 16)
        .unwrap()
        .and_hms_opt(10, 0, 0)
        .unwrap()
}

#[test]
fn single_chinese_weekday_uses_calendar_not_current_day() {
    for (name, day) in [
        ("周六", 19),
        ("星期六", 19),
        ("禮拜六", 19),
        ("週6", 19),
        ("下周六", 26),
        ("周日", 20),
        ("下周一", 21),
        ("本周三", 16),
    ] {
        let p = parse(&format!("{name}下午三点提醒我开会"), None, now());
        assert_eq!(p.issue, None, "{name}");
        assert_eq!(p.task.date, Some(format!("2026-12-{day}")), "{name}");
        assert_eq!(p.task.text, "开会");
        assert_eq!(p.task.time.as_deref(), Some("15:00"));
        assert_eq!(p.task.reminder, Some(0));
        assert_eq!(p.task.repeat, Repeat::None);
    }
    for text in ["周六周日15点会议", "明天周六15点会议", "周六和周日15点会议"]
    {
        assert_eq!(parse(text, None, now()).issue, Some(CONFLICT), "{text}");
    }
}

#[test]
fn scheduled_title_and_source_are_separate_and_private_by_default() {
    let text = "明天下午3点提醒我开会，sallo周会";
    let p = parse(text, None, now());
    assert_eq!(p.task.text, "sallo 周会");
    assert!(p.task.notes.is_empty());
    assert_eq!(p.task.date.as_deref(), Some("2026-12-17"));
    let mut d = Draft::default();
    d.update(text, None, now());
    assert_eq!(d.selected().unwrap(), p.task);
    let labels = crate::extras::rendered_labels(|ui| d.ui(ui));
    assert!(
        labels.contains("Сохранить исходную фразу в пояснении"),
        "{labels}"
    );
    assert!(d.selected().unwrap().notes.is_empty());
    let mut e = Extras::default();
    e.quick_add(Kind::Tasks, text).unwrap();
    let stored = e.value();
    assert_eq!(stored["tasks"][0]["text"], "sallo 周会");
    assert!(!stored.to_string().contains(text));
    for (s, expected) in [
        ("明天15点提醒我開會，Team週會", "Team 週會"),
        ("明天15点提醒我开会，定预算", "开会，定预算"),
        ("明日午後3時に会議をリマインドして", "会議"),
        ("Завтра в 15:00 собрать план", "собрать план"),
    ] {
        assert_eq!(parse(s, None, now()).task.text, expected);
    }
    assert_eq!(
        parse("开会，sallo周会", None, now()).task.text,
        "开会，sallo周会"
    );
}

#[test]
fn per_list_periods_reach_both_composers_without_rewriting_existing_tasks() {
    let saved = json!({"tasks":[{"text":"Было","time":"19:00"}],
        "natural_input":{"morning":490,"noon":735,"afternoon":925,"evening":1155,"bedtime":1330}});
    let mut e = Extras::new(&saved);
    for (s, t) in [
        ("今晚提醒我读书", "19:15"),
        ("明早提醒我喝水", "08:10"),
        ("Дела завтра утром", "08:10"),
        ("Завтра в полдень обед", "12:15"),
        ("Завтра днём обед", "15:25"),
        ("Напомни вечером прочитать книгу", "19:15"),
        ("Завтра перед сном проверить будильник", "22:10"),
        ("Напомни завтра вечером в 18:20 позвонить", "18:20"),
        ("明天晚上8点提醒我吃饭", "20:00"),
    ] {
        let mut via_search = Extras::new(&saved);
        via_search.quick_add(Kind::Tasks, s).unwrap();
        assert_eq!(via_search.journal.tasks[0].time.as_deref(), Some(t), "{s}");
        e.draft = s.into();
        e.add_task(None);
        assert_eq!(e.journal.tasks[0].time.as_deref(), Some(t), "{s}");
        assert_eq!(e.journal.tasks[0].reminder, Some(0));
    }
    assert_eq!(
        e.journal.tasks.last().unwrap().time.as_deref(),
        Some("19:00")
    );
    let copy = Extras::new(&e.value());
    assert_eq!(copy.value()["natural_input"]["evening"], 1155);
    let old = Extras::new(&json!({"tasks":[]}));
    assert!(old.value().get("natural_input").is_none());
    assert_eq!(
        parse("今晚提醒我读书", None, now()).task.time.as_deref(),
        Some("20:00")
    );
    assert!(
        parse("今天早上8点提醒我读书", None, now())
            .task
            .overdue(now())
    );
    assert_eq!(
        parse("Завтра утром и вечером принять лекарство", None, now()).issue,
        Some(CONFLICT)
    );
}

#[test]
fn disabled_recognition_and_scoped_restore_keep_local_preferences() {
    let mut e = Extras::new(&json!({"natural_input":{"enabled":false,"evening":1155}}));
    for text in [
        "今晚提醒我读书",
        "Позвонить завтра в 15:00",
        "Через 20 минут напомни мне обед",
    ] {
        e.quick_add(Kind::Tasks, text).unwrap();
        let task = &e.journal.tasks[0];
        assert_eq!(task.text, text);
        assert!(task.due().is_none() && task.time.is_none());
    }
    e.draft = "Завтра купить чай".into();
    e.add_task(Some(now().date()));
    let t = &e.journal.tasks[0];
    assert_eq!(t.text, "Завтра купить чай");
    assert_eq!(t.due(), Some(now().date()));
    let incoming = json!({"tasks":[],"notes":[],"natural_input":{"enabled":true}});
    e.restore_selected(&incoming, true, false).unwrap();
    e.merge_journal(&incoming, 0, 0).unwrap();
    e.apply_journal(&incoming).unwrap();
    let value = e.value();
    assert_eq!(value["natural_input"]["enabled"], false);
    assert_eq!(value["natural_input"]["evening"], 1155);
    assert!(
        crate::extras::rendered_labels(|ui| e.all_day_settings(ui)).contains("Распознавать сроки")
    );
    assert_eq!(e.value(), value);
}

#[test]
fn recurring_series_is_set_on_first_save_and_survives_two_completions() {
    for (input, days, mask) in [
        ("每周一三五下午三点提醒我开会", [16, 18, 21], 42),
        ("每隔两天下午三点提醒我开会", [16, 18, 20], 0),
        ("工作日下午三点提醒我开会", [16, 17, 18], 0),
    ] {
        let mut e = Extras::new(&json!({"tasks":[{"text":"Прежняя","series":0}]}));
        e.draft = input.into();
        e.add_task(Some(now().date()));
        e = Extras::new(&e.value());
        let id = e.journal.tasks[0].series;
        assert_ne!(id, 0);
        assert_eq!(e.journal.tasks[1].series, 0);
        for (i, day) in days.into_iter().enumerate() {
            let t = &e.journal.tasks[i];
            assert_eq!(t.series, id);
            assert_eq!(t.weekday_mask, mask);
            assert_eq!(t.date, Some(format!("2026-12-{day}")));
            assert_eq!(t.time.as_deref(), Some("15:00"));
            assert_eq!(t.reminder, Some(0));
            if i < 2 {
                let at = if i == 0 {
                    now()
                } else {
                    t.due().unwrap().and_time(t.clock().unwrap())
                };
                e.journal.toggle(i, at);
                e = Extras::new(&e.value());
            }
        }
        e.quick_add(Kind::Tasks, "Другой звонок ежедневно в 16:00")
            .unwrap();
        let other = e.journal.tasks[0].series;
        assert!(other != 0 && other != id);
    }
}

#[test]
fn relative_draft_keeps_anchor_and_detaching_keeps_typed_title() {
    for (text, minutes) in [
        ("半小时后提醒我喝水", 30),
        ("一个半小时后提醒我喝水", 90),
        ("2小时30分钟后提醒我喝水", 150),
        ("15分钟后提醒我喝水", 15),
        ("30min后提醒我喝水", 30),
        ("remind me in 20 minutes to call", 20),
        ("dans 10 minutes rappelle-moi de partir", 10),
        ("Позвонить через полтора часа", 90),
    ] {
        let mut draft = Draft::default();
        draft.update(text, None, now());
        let edited = format!("{text}!");
        draft.update(&edited, None, now() + TimeDelta::minutes(5));
        let t = draft.selected().unwrap();
        assert_eq!(
            t.reminder_trigger(reminders::AllDay::default()),
            Some(now() + TimeDelta::minutes(minutes))
        );
        draft.detached = true;
        assert_eq!(draft.selected().unwrap().text, edited);
        assert_eq!(draft.selected().unwrap().date, None);
    }
}

#[test]
fn recognition_preferences_stay_out_of_cloud_tasks_and_survive_local_restore() {
    let mut e = Extras::new(&json!({"natural_input":{"morning":502,"month_first":true}}));
    e.quick_add(Kind::Tasks, "Напомни мне завтра утром проверить план")
        .unwrap();
    let layout = crate::model::Layout {
        extras: e.value(),
        ..Default::default()
    };
    let snapshot = crate::backup::portable(&layout);
    e.restore(&snapshot.extras);
    assert_eq!(e.value()["natural_input"]["morning"], 502);
    let scope = crate::backup::Scope {
        tasks: true,
        ..Default::default()
    };
    let cloud = String::from_utf8(scope.encode(&layout).unwrap()).unwrap();
    assert!(!cloud.contains("natural_input"));
    assert!(!cloud.contains("Напомни мне"));
    assert!(cloud.contains("08:22"));
}

#[test]
fn real_date_conflicts_never_silently_replace_a_schedule() {
    for text in [
        "Завтра в 15:00 через 20 минут напомни мне обед",
        "Завтра 2026-12-19 в 15:00 отправить",
        "明天2小时后提醒我喝水",
        "Позвонить через 30 минут в 16:00",
    ] {
        assert_eq!(parse(text, None, now()).issue, Some(CONFLICT), "{text}");
    }
}

#[test]
fn choosing_recurrence_moves_start_then_preserves_interval_while_editing() {
    let mut draft = Draft::default();
    draft.update("明天下午3点提醒我开会", None, now());
    let mut t = draft.selected().unwrap();
    assert_eq!(t.date.as_deref(), Some("2026-12-17"));
    t.repeat = Repeat::Weekly;
    t.weekday_mask = 42;
    draft.choose(t);
    let mut t = draft.selected().unwrap();
    assert_eq!(t.date.as_deref(), Some("2026-12-18"));
    assert_eq!(t.time.as_deref(), Some("15:00"));
    assert_eq!(t.weekday_mask, 42);
    t.repeat = Repeat::Daily;
    t.every = 3;
    draft.choose(t);
    draft.update("明天下午3点提醒我开会，sallo周会", None, now());
    let t = draft.selected().unwrap();
    assert_eq!(t.repeat, Repeat::Daily);
    assert_eq!((t.every, t.weekday_mask), (3, 0));
    assert_eq!(t.reminder, Some(0));
    assert_eq!(t.text, "sallo 周会");
}

#[test]
fn switching_from_saturday_to_weekdays_preserves_alarm_and_clock() {
    let mut draft = Draft::default();
    draft.update("周六下午三点提醒我开会", None, now());
    let mut t = draft.selected().unwrap();
    assert_eq!(t.date.as_deref(), Some("2026-12-19"));
    t.repeat = Repeat::Weekdays;
    draft.choose(t);
    let t = draft.selected().unwrap();
    assert_eq!(t.date.as_deref(), Some("2026-12-21"));
    assert_eq!(t.time.as_deref(), Some("15:00"));
    assert_eq!(t.reminder, Some(0));
    assert_eq!(t.repeat, Repeat::Weekdays);
    let labels = crate::extras::rendered_labels(|ui| draft.ui(ui));
    assert!(labels.contains("Повтор…"), "{labels}");
}

#[test]
fn removing_schedule_then_adding_date_does_not_rearm_series_or_alarm() {
    let mut draft = Draft::default();
    let text = "每天早上9点提醒我开会";
    draft.update(text, None, now());
    assert_eq!(draft.selected().unwrap().repeat, Repeat::Daily);
    draft.detached = true;
    let edited = format!("{text}，sallo周会");
    draft.update(&edited, None, now() + TimeDelta::minutes(5));
    let mut t = draft.selected().unwrap();
    assert_eq!(t.text, edited);
    assert_eq!(t.date, None);
    t.date = Some("2026-12-18".into());
    t.time = Some("10:00".into());
    draft.choose(t);
    draft.update(&format!("{edited}!"), None, now());
    let saved = draft.selected().unwrap();
    assert_eq!(saved.repeat, Repeat::None);
    assert_eq!(saved.reminder, None);
    assert_eq!(saved.date.as_deref(), Some("2026-12-18"));
    draft.update("", None, now());
    draft.update(text, None, now());
    assert_eq!(draft.selected().unwrap().repeat, Repeat::Daily);
    assert_eq!(draft.selected().unwrap().reminder, Some(0));
}

#[test]
fn source_opt_in_is_revocable_after_manual_schedule_edits() {
    let mut d = Draft::default();
    let text = "明天下午三点开会提前45分钟提醒我";
    d.update(text, None, now());
    d.save_source = true;
    let mut t = d.selected().unwrap();
    assert_eq!(t.notes, text);
    t.reminder = Some(25);
    d.choose(t);
    assert_eq!(d.selected().unwrap().notes, text);
    d.save_source = false;
    assert!(d.selected().unwrap().notes.is_empty());
    d.save_source = true;
    d.update(&format!("{text}!"), None, now());
    assert!(d.selected().unwrap().notes.is_empty());
}

#[test]
fn date_order_is_a_preference_not_implicit_consent() {
    for (month_first, first, alt) in [
        (false, "2027-04-03", "2027-03-04"),
        (true, "2027-03-04", "2027-04-03"),
    ] {
        let prefs = Preferences {
            month_first,
            ..Default::default()
        };
        let mut d = Draft::default();
        d.update_with("03/04 15:00 call", None, now(), prefs);
        assert!(d.selected().is_none());
        let p = d.plan.as_ref().unwrap();
        assert_eq!(p.task.date.as_deref(), Some(first));
        let second = p.alternate.clone().unwrap();
        assert_eq!(second.date.as_deref(), Some(alt));
        d.choose(second);
        assert_eq!(d.selected().unwrap().date.as_deref(), Some(alt));
    }
}
