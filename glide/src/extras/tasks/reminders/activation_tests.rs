//! Synthetic journal, detached task windows and a fake clock. No system toast is created.
use super::*;
use chrono::{FixedOffset, TimeZone};
use serde_json::json;

fn now() -> DateTime<FixedOffset> {
    FixedOffset::east_opt(8 * 3600)
        .unwrap()
        .with_ymd_and_hms(2026, 8, 25, 8, 15, 0)
        .single()
        .unwrap()
}

fn desk(owner: Option<u64>) -> (Desk, Target) {
    let source =
        json!({"tasks":[{"text":"Обзор","date":"2026-08-25","time":"08:15","reminder":0}]});
    let mut model = crate::model::Layout {
        extras: source.clone(),
        ..Default::default()
    };
    model.extras["instances"] =
        json!([{"id":15,"pin":crate::widgets::Pin::new(Tool::Tasks,0),"data":source}]);
    let mut d = Desk::new(&Context::default(), model, "synthetic/layout.json".into());
    d.alert_owner = owner;
    d.alert = journal(&mut d, owner)
        .unwrap()
        .synthetic_reminder(now().naive_local());
    let target = current(&mut d, now().naive_local()).unwrap().target;
    (d, target)
}

#[test]
fn complete_targets_only_the_detached_window_and_cannot_toggle_back() {
    let (mut d, t) = desk(Some(15));
    let before = d.tools.value();
    let mut notifications = Notifications::default();
    notifications.gate.consent(true);
    assert!(notifications.gate.offer(Some(t)));
    assert_eq!(
        notifications.accept(&mut d, t, Action::Complete, &now()),
        Some(Outcome::Completed)
    );
    assert!(d.alert.is_none() && d.alert_owner.is_none());
    assert_eq!(d.tools.value(), before);
    assert_eq!(d.instances[0].save()["data"]["tasks"][0]["done"], true);
    let after = d.instances[0].save();
    assert_eq!(
        notifications.accept(&mut d, t, Action::Complete, &now()),
        None
    );
    assert_eq!(d.instances[0].save(), after);
}

#[test]
fn stale_alert_foreign_owner_and_withdrawn_consent_leave_data_alone() {
    for mode in 0..5 {
        let (mut d, t) = desk(None);
        let mut notifications = Notifications::default();
        notifications.gate.consent(true);
        assert!(notifications.gate.offer(Some(t)));
        match mode {
            0 => d.alert = None,
            1 => d.alert_owner = Some(15),
            2 => notifications.gate.consent(false),
            3 => d.tools = Extras::new(&d.tools.value()),
            _ => {
                d.timer_notice = Some(crate::studio::TimerNotice {
                    id: "clock".into(),
                    message: "Перерыв".into(),
                    movement: false,
                    sound: false,
                })
            }
        }
        let base = d.tools.value();
        let other = d.instances[0].save();
        let alert = d.alert.clone();
        assert_eq!(
            notifications.accept(&mut d, t, Action::Complete, &now()),
            None
        );
        assert_eq!(base, d.tools.value());
        assert_eq!(other, d.instances[0].save());
        assert_eq!(alert, d.alert);
    }
}

#[test]
fn exact_delays_survive_roundtrip_and_confirmation_follows_success_only() {
    for (choice, expected) in [
        (Delay::Ten, "2026-08-25T08:25:00"),
        (Delay::Thirty, "2026-08-25T08:45:00"),
        (Delay::Hour, "2026-08-25T09:15:00"),
        (Delay::Tomorrow, "2026-08-26T09:00:00"),
    ] {
        let (mut d, t) = desk(None);
        let mut notifications = Notifications::default();
        notifications.gate.consent(true);
        assert!(notifications.gate.offer(Some(t)));
        let action = Action::Snooze(choice);
        let at = expected.parse::<NaiveDateTime>().unwrap();
        assert_eq!(
            notifications.accept(&mut d, t, action, &now()),
            Some(Outcome::Snoozed(at))
        );
        let after = d.tools.value();
        assert_eq!(after["tasks"][0]["snooze"], expected);
        assert_eq!(after["tasks"][0]["notified"], false);
        assert!(after["tasks"][0].get("reminder_id").is_none());
        assert_eq!(notifications.accept(&mut d, t, action, &now()), None);
        assert_eq!(after, d.tools.value());
        let mut restored = Extras::new(&after);
        assert!(
            restored
                .synthetic_reminder(at - chrono::TimeDelta::seconds(1))
                .is_none()
        );
        assert!(restored.synthetic_reminder(at).is_some());
    }
}

#[test]
fn offset_changes_use_elapsed_time_and_never_schedule_an_ambiguous_wall_time() {
    let zone = chrono_tz::Europe::Berlin;
    let spring = zone
        .with_ymd_and_hms(2026, 3, 29, 1, 55, 0)
        .single()
        .unwrap();
    assert_eq!(
        until(&spring, Delay::Ten).unwrap().to_string(),
        "2026-03-29 03:05:00"
    );
    let autumn = zone
        .with_ymd_and_hms(2026, 10, 25, 1, 55, 0)
        .single()
        .unwrap();
    assert!(until(&autumn, Delay::Ten).is_none());
    assert_eq!(
        until(&autumn, Delay::Tomorrow).unwrap().to_string(),
        "2026-10-26 09:00:00"
    );
}

#[test]
fn open_is_not_a_completion_and_test_mode_never_launches_the_native_worker() {
    let (mut d, t) = desk(None);
    let before = d.tools.value();
    let mut notifications = Notifications::default();
    notifications.gate.consent(true);
    notifications.update(&mut d, &Context::default());
    assert!(notifications.delivery.is_none());
    assert!(notifications.gate.offer(Some(t)));
    assert_eq!(
        notifications.accept(&mut d, t, Action::Open { today: true }, &now()),
        Some(Outcome::Opened)
    );
    assert!(d.alert.is_none());
    assert_eq!(d.tools.value(), before);
}

#[test]
fn actual_toast_xml_is_well_formed_and_the_dropdown_is_bound_to_snooze() {
    let target = Target::new(Some(15), 42).unwrap();
    let title = "Обзор <задач> \"сегодня\" & завтра";
    let xml = target.xml(title, true);
    let dom = roxmltree::Document::parse(&xml).unwrap();
    let root = dom.root_element();
    assert!(root.has_tag_name("toast"));
    assert_eq!(root.attribute("activationType"), Some("foreground"));
    assert_eq!(
        target.route(root.attribute("launch").unwrap(), None),
        Ok(Action::Open { today: true })
    );
    let text = root
        .descendants()
        .filter(|n| n.has_tag_name("text"))
        .filter_map(|n| n.text())
        .collect::<Vec<_>>();
    assert_eq!(text, ["Glide Rust · Задачи", title]);
    let input = root
        .descendants()
        .find(|n| n.has_tag_name("input"))
        .unwrap();
    assert_eq!(input.attribute("id"), Some(router::INPUT));
    let controls = root
        .descendants()
        .filter(|n| n.has_tag_name("action"))
        .collect::<Vec<_>>();
    assert_eq!(controls.len(), 2);
    assert_eq!(controls[1].attribute("hint-inputId"), input.attribute("id"));
    let complete = controls[0].attribute("arguments").unwrap();
    let snooze = controls[1].attribute("arguments").unwrap();
    assert_eq!(target.route(complete, None), Ok(Action::Complete));
    for selection in input.children().filter(|n| n.has_tag_name("selection")) {
        assert!(matches!(
            target.route(snooze, selection.attribute("id")),
            Ok(Action::Snooze(_))
        ));
    }
}

#[test]
fn failure_does_not_close_the_local_alert_and_later_success_reports_local_time() {
    let (mut d, t) = desk(None);
    let mut notifications = Notifications::default();
    let before = d.tools.value();
    let original = d.alert.clone();
    notifications.unavailable(&mut d);
    assert_eq!(original, d.alert);
    assert_eq!(before, d.tools.value());
    notifications.gate.consent(true);
    assert!(notifications.gate.offer(Some(t)));
    let result = notifications
        .accept(&mut d, t, Action::Snooze(Delay::Tomorrow), &now())
        .unwrap();
    let ctx = Context::default();
    ctx.run_ui(Default::default(), |ui| {
        notifications.present(&mut d, ui.ctx(), t, result)
    })
    .drop_without_applying_deltas();
    assert_eq!(
        notifications.status.as_deref(),
        Some("Напоминание отложено до 26.08.2026 09:00")
    );
    assert!(d.alert.is_none());
}

#[test]
fn a_missing_widget_cannot_redirect_a_button_to_the_main_journal() {
    let (mut d, t) = desk(Some(15));
    let mut notifications = Notifications::default();
    notifications.gate.consent(true);
    assert!(notifications.gate.offer(Some(t)));
    d.instances.clear();
    let before = d.tools.value();
    let original = d.alert.clone();
    assert_eq!(
        notifications.accept(&mut d, t, Action::Complete, &now()),
        None
    );
    assert_eq!(d.tools.value(), before);
    assert_eq!(original, d.alert);
}
