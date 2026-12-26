//! Fake clock, synthetic layouts, inert test storage. No Windows toast or registration.
use super::{reopen::*, *};
use chrono::{FixedOffset, TimeZone};
use serde_json::json;
use std::{fs, path::Path};

fn clock() -> DateTime<FixedOffset> {
    FixedOffset::east_opt(3 * 3600)
        .unwrap()
        .with_ymd_and_hms(2028, 8, 25, 8, 15, 0)
        .unwrap()
}

fn keys() -> [[u8; 32]; 6] {
    std::array::from_fn(|i| [i as u8 + 1; 32])
}

fn ringing(owner: Option<u64>) -> Desk {
    let task = json!({"tasks":[{"text":"Обзор <&>\nЛичное","date":"2028-08-25","time":"08:15","reminder":0,"notes":"Закрытая запись"}]});
    let mut layout = crate::model::Layout {
        extras: task.clone(),
        ..Default::default()
    };
    layout.extras["instances"] =
        json!([{"id":15,"pin":crate::widgets::Pin::new(Tool::Tasks,0),"data":task}]);
    let mut d = Desk::new(&Context::default(), layout, "synthetic/layout.json".into());
    d.alert_owner = owner;
    d.alert = journal(&mut d, owner)
        .unwrap()
        .synthetic_reminder(clock().naive_local());
    assert!(d.alert.is_some());
    d
}

fn restart(mut d: Desk) -> Desk {
    d.persist_extras();
    let tmp = tempfile::tempdir().unwrap();
    let path = tmp.path().join("layout.json");
    crate::model::save(&path, &d.layout).unwrap();
    let saved = crate::model::load(&path).unwrap();
    Desk::new(&Context::default(), saved, path)
}

fn fake(dir: &Path) -> Store {
    Store::synthetic(&dir.join("layout.json"))
}

#[test]
fn protocol_has_six_distinct_opaque_routes_and_no_untrusted_arguments() {
    let mut d = ringing(Some(15));
    let (receipt, xml) = prepare(&mut d, &clock(), keys()).unwrap();
    let raw = serde_json::to_string(&receipt).unwrap();
    for private in [
        "Обзор",
        "Личное",
        "Закрытая запись",
        "layout.json",
        "0101010101010101",
    ] {
        assert!(!raw.contains(private));
    }
    for private in [
        "Личное",
        "Закрытая запись",
        "itemId",
        "widgetId",
        "source=",
        "action=",
        "layout.json",
    ] {
        assert!(!xml.contains(private));
    }
    let doc = roxmltree::Document::parse(&xml).unwrap();
    assert!(doc.descendants().any(|e| e.text() == Some("Обзор <&>")));
    let routes: Vec<_> = doc
        .descendants()
        .filter(|e| e.has_tag_name("toast") || e.has_tag_name("action"))
        .map(|e| {
            assert_eq!(e.attribute("activationType"), Some("protocol"));
            reminder_token(
                e.attribute("launch")
                    .or_else(|| e.attribute("arguments"))
                    .unwrap(),
            )
            .unwrap()
        })
        .collect();
    assert_eq!(routes, keys());
    let valid = format!("glide-rust://reminder/{}", "ab".repeat(32));
    assert_eq!(reminder_token(&valid), Some([0xab; 32]));
    for s in [
        "",
        "glide-rust://reminder/",
        &valid[..valid.len() - 1],
        &valid.to_uppercase(),
        &valid.replace("ab", "AB"),
        &valid.replace("ab", "%2f"),
        &format!("{valid}/"),
        &format!("{valid}?action=complete"),
        &format!("{valid}\0"),
        &format!("{valid} --mcp"),
    ] {
        assert!(reminder_token(s).is_none());
    }
    assert!(prepare(&mut d, &clock(), [[4; 32]; 6]).is_none());
}

#[test]
fn click_after_restart_targets_only_one_journal_and_spends_all_buttons() {
    for owner in [None, Some(15)] {
        for (i, key) in keys().into_iter().enumerate() {
            let tmp = tempfile::tempdir().unwrap();
            let mut first = ringing(owner);
            let (receipt, _) = prepare(&mut first, &clock(), keys()).unwrap();
            assert!(fake(tmp.path()).save(&receipt));
            let mut d = restart(first);
            let other = if owner.is_some() { None } else { Some(15) };
            let unchanged = journal(&mut d, other).unwrap().value();
            let now = clock() + TimeDelta::minutes(2);
            let store = fake(tmp.path());
            assert!(store.claim([98; 32], now.timestamp()).is_none());
            let grant = store.claim(key, now.timestamp()).unwrap();
            let result = apply_saved(&mut d, grant, &now).unwrap();
            let task = journal(&mut d, owner).unwrap().value()["tasks"][0].clone();
            match i {
                0 => {
                    assert_eq!(result, Outcome::Opened);
                    assert_eq!(task["done"], false);
                }
                1 => {
                    assert_eq!(result, Outcome::Completed);
                    assert_eq!(task["done"], true);
                }
                _ => {
                    let at = ["08:27", "08:47", "09:17", "09:00"][i - 2];
                    let date = if i == 5 { "2028-08-26" } else { "2028-08-25" };
                    let expected = format!("{date}T{at}:00");
                    assert_eq!(result, Outcome::Snoozed(expected.parse().unwrap()));
                    assert_eq!(task["snooze"], expected);
                }
            }
            assert_eq!(journal(&mut d, other).unwrap().value(), unchanged);
            let mut saved = restart(d);
            assert_eq!(
                journal(&mut saved, owner).unwrap().value()["tasks"][0],
                task
            );
            for later in keys() {
                assert!(store.claim(later, now.timestamp()).is_none());
            }
        }
    }
}

fn simultaneous() -> Desk {
    let mut layout = crate::model::Layout {
        extras: json!({"tasks":[
            {"text":"Основная","date":"2028-08-25","time":"08:16","reminder":1},
            {"text":"Уже выполнена","date":"2028-08-25","time":"08:15","reminder":0,"done":true},
            {"text":"Позже","date":"2028-08-25","time":"18:00","reminder":0}
        ]}),
        ..Default::default()
    };
    layout.extras["instances"] = json!([
        {"id":5,"pin":crate::widgets::Pin::new(Tool::Tasks,0),"data":{"tasks":[
            {"text":"Вторая","date":"2028-08-25","time":"08:15","reminder":0}
        ]}},
        {"id":15,"pin":crate::widgets::Pin::new(Tool::Tasks,1),"data":{"tasks":[
            {"text":"Соседняя","date":"2028-08-25","time":"08:18","reminder":3},
            {"text":"Ранняя <&>\nЛичное","date":"2028-08-24","time":"14:12","reminder":0,"snooze":"2028-08-25T08:15:00"}
        ]}}
    ]);
    Desk::new(&Context::default(), layout, "synthetic/layout.json".into())
}

#[test]
fn simultaneous_lists_emit_one_earliest_read_only_alert_and_no_replay() {
    let now = clock().naive_local();
    let mut d = simultaneous();
    d.poll_task_alert(now, None);
    let summary = d.task_summary.unwrap();
    assert_eq!(summary.count, 4);
    assert_eq!(summary.heading(), "Напоминание · 4 задачи");
    assert!(summary.today);
    assert_eq!(d.alert_owner, Some(15));
    assert!(d.alert.as_deref().unwrap().contains("Ранняя"));
    let offer = current(&mut d, now).unwrap();
    let target = offer.target;
    let xml = offer.foreground();
    let doc = roxmltree::Document::parse(&xml).unwrap();
    assert!(xml.contains("Ранняя &lt;&amp;&gt;") && xml.contains("14:12") && xml.contains('4'));
    assert!(!xml.contains("Личное") && !xml.contains("Соседняя") && !xml.contains("Вторая"));
    assert_eq!(
        doc.descendants()
            .filter(|n| n.has_tag_name("action"))
            .count(),
        1
    );
    assert!(doc.root_element().attribute("scenario").is_none());
    assert_eq!(
        target.route(doc.root_element().attribute("launch").unwrap(), None),
        Ok(Action::Open { today: true })
    );
    let primary = d.tools.value();
    assert_eq!(primary["tasks"][0]["notified"], true);
    assert_eq!(primary["tasks"][1]["notified"], false);
    assert_eq!(primary["tasks"][2]["notified"], false);
    for window in &d.instances {
        let value = window.save();
        for task in value["data"]["tasks"].as_array().unwrap() {
            assert_eq!(task["notified"], true);
            assert!(task["snooze"].is_null());
            assert_eq!(task["done"], false);
        }
    }
    for fake in [Action::Complete, Action::Snooze(Delay::Ten)] {
        let mut notifications = Notifications::default();
        notifications.gate.consent(true);
        notifications.gate.offer(Some(target));
        let before = d.instances[1].save();
        assert_eq!(notifications.accept(&mut d, target, fake, &clock()), None);
        assert_eq!(d.instances[1].save(), before);
        assert!(d.alert.is_some());
    }
    let mut d = restart(d);
    d.poll_task_alert(now, None);
    assert!(d.alert.is_none() && d.task_summary.is_none());
}

#[test]
fn group_ui_renders_without_mutation_and_navigation_is_read_only() {
    let mut d = simultaneous();
    d.poll_task_alert(clock().naive_local(), None);
    let before = d.instances[1].save();
    let ctx = Context::default();
    let output = ctx.run_ui(Default::default(), |ui| d.widget(ui, Key::Alert));
    fn text(shape: &eframe::egui::Shape, strings: &mut Vec<String>) {
        match shape {
            eframe::egui::Shape::Vec(children) => {
                for child in children {
                    text(child, strings);
                }
            }
            eframe::egui::Shape::Text(t) => strings.push(t.galley.text().to_string()),
            _ => (),
        }
    }
    let mut labels = Vec::new();
    for s in &output.shapes {
        text(&s.shape, &mut labels);
    }
    output.drop_without_applying_deltas();
    assert!(labels.iter().any(|t| t == "Показать"));
    assert!(labels.iter().any(|t| t == "Напоминание · 4 задачи"));
    assert!(
        labels
            .iter()
            .all(|t| t != "Готово" && t != "10 мин" && t != "Отложить" && t != "До завтра")
    );
    let t = current(&mut d, clock().naive_local()).unwrap().target;
    let mut notifications = Notifications::default();
    notifications.gate.consent(true);
    assert!(notifications.gate.offer(Some(t)));
    assert_eq!(
        notifications.accept(&mut d, t, Action::Open { today: true }, &clock()),
        Some(Outcome::Opened)
    );
    assert_eq!(d.instances[1].save(), before);
    assert!(d.alert.is_none() && d.task_summary.is_none());
}

#[test]
fn summary_link_can_only_open_the_exact_earliest_entry_after_restart() {
    let tmp = tempfile::tempdir().unwrap();
    let store = fake(tmp.path());
    let mut d = simultaneous();
    d.poll_task_alert(clock().naive_local(), None);
    let (receipt, xml) = prepare(&mut d, &clock(), keys()).unwrap();
    let doc = roxmltree::Document::parse(&xml).unwrap();
    let launch = doc.root_element().attribute("launch").unwrap();
    assert_eq!(reminder_token(launch), Some(keys()[0]));
    let buttons: Vec<_> = doc
        .descendants()
        .filter(|n| n.has_tag_name("action"))
        .collect();
    assert_eq!(buttons.len(), 1);
    assert_eq!(buttons[0].attribute("arguments"), Some(launch));
    assert!(!xml.contains("выполненной") && !xml.contains("минут") && !xml.contains("Личное"));
    assert!(store.save(&receipt));
    let mut restored = restart(d);
    for key in &keys()[1..] {
        assert!(store.claim(*key, clock().timestamp()).is_none());
    }
    let grant = store.claim(keys()[0], clock().timestamp()).unwrap();
    assert_eq!(grant.owner, Some(15));
    let before = restored.instances[1].save();
    assert_eq!(
        apply_saved(&mut restored, grant, &clock()),
        Some(Outcome::Opened)
    );
    assert_eq!(restored.instances[1].save(), before);
    assert!(store.claim(keys()[0], clock().timestamp()).is_none());
}

#[test]
fn an_active_timer_or_task_keeps_the_batch_waiting_past_the_due_minute() {
    let now = clock().naive_local();
    for timer in [true, false] {
        let mut d = simultaneous();
        d.alert = Some("Первое".into());
        d.alert_owner = Some(19);
        d.timer_notice = timer.then(|| crate::studio::TimerNotice {
            id: "pause".into(),
            message: "Перерыв".into(),
            movement: false,
            sound: false,
        });
        d.poll_task_alert(now, None);
        assert_eq!(d.alert.as_deref(), Some("Первое"));
        assert_eq!(d.alert_owner, Some(19));
        assert_eq!(d.timer_notice.is_some(), timer);
        assert!(d.task_summary.is_none());
        assert_eq!(d.tools.value()["tasks"][0]["notified"], false);
        d.timer_notice = None;
        d.alert = None;
        d.alert_owner = None;
        d.poll_task_alert(now + TimeDelta::minutes(10), None);
        assert_eq!(d.task_summary.unwrap().count, 4);
        assert_eq!(d.alert_owner, Some(15));
    }
}

#[test]
fn a_single_due_entry_keeps_all_actions_and_a_blocked_edit_is_not_marked() {
    let now = clock().naive_local();
    let mut d = simultaneous();
    d.alert = Some("Опубликовано".into());
    d.poll_task_alert(now, None);
    d.instances.clear();
    d.alert = None;
    d.poll_task_alert(now, None);
    assert!(d.task_summary.is_none() && d.alert_owner.is_none());
    let offer = current(&mut d, now).unwrap();
    assert!(offer.foreground().contains("action=complete"));
    let mut notifications = Notifications::default();
    notifications.gate.consent(true);
    let target = offer.target;
    notifications.gate.offer(Some(target));
    assert_eq!(
        notifications.accept(&mut d, target, Action::Complete, &clock()),
        Some(Outcome::Completed)
    );
    assert_eq!(d.tools.value()["tasks"][0]["done"], true);
}

#[test]
fn receipt_publication_never_replaces_foreign_empty_or_linked_files() {
    let (receipt, _) = prepare(&mut ringing(None), &clock(), keys()).unwrap();
    for data in [b"foreign data".as_slice(), b"", b"{}", &[1u8; 17000]] {
        let dir = tempfile::tempdir().unwrap();
        let store = fake(dir.path());
        fs::write(store.path(), data).unwrap();
        assert!(!store.save(&receipt));
        assert_eq!(fs::read(store.path()).unwrap(), data);
    }
    let d = tempfile::tempdir().unwrap();
    let own = fake(d.path());
    assert!(own.save(&receipt));
    let before = fs::read(own.path()).unwrap();
    let other = tempfile::tempdir().unwrap();
    let foreign = fake(other.path());
    fs::copy(own.path(), foreign.path()).unwrap();
    assert!(!foreign.save(&receipt));
    assert_eq!(fs::read(foreign.path()).unwrap(), before);
    fs::hard_link(own.path(), d.path().join("elsewhere")).unwrap();
    assert!(!own.save(&receipt));
    assert!(!own.revoke());
    assert_eq!(fs::read(own.path()).unwrap(), before);
}

#[test]
fn managed_update_reuses_its_slot_but_never_uses_another_builds_grant() {
    let d = tempfile::tempdir().unwrap();
    let layout = d.path().join("layout.json");
    let previous = Store::synthetic_build(&layout, Path::new("main.exe"), Path::new("main.exe"));
    let current = Store::synthetic_build(&layout, Path::new("main.exe"), Path::new("v2.exe"));
    let stranger = Store::synthetic_build(
        &layout,
        Path::new("different.exe"),
        Path::new("different.exe"),
    );
    let (a, _) = prepare(&mut ringing(None), &clock(), keys()).unwrap();
    let changed = keys().map(|mut k| {
        k[0] += 20;
        k
    });
    let (b, _) = prepare(&mut ringing(None), &clock(), changed).unwrap();
    let now = clock().timestamp();
    assert!(previous.save(&a));
    assert!(!stranger.save(&b));
    assert!(current.claim(keys()[1], now).is_none());
    assert!(current.save(&b));
    assert!(previous.claim(changed[1], now).is_none());
    assert!(current.claim(keys()[1], now).is_none());
    assert!(current.claim(changed[1], now).is_some());
    assert!(previous.save(&a));
    assert!(!stranger.save(&b));
}

#[test]
fn spending_and_revoking_keep_an_authenticated_reusable_slot() {
    let (receipt, _) = prepare(&mut ringing(None), &clock(), keys()).unwrap();
    let d = tempfile::tempdir().unwrap();
    let slot = fake(d.path());
    assert!(slot.save(&receipt));
    assert!(slot.claim(keys()[1], clock().timestamp()).is_some());
    assert!(!fs::read(slot.path()).unwrap().is_empty());
    assert!(slot.save(&receipt));
    assert!(slot.revoke());
    assert!(!fs::read(slot.path()).unwrap().is_empty());
    assert!(slot.save(&receipt));
    assert!(slot.claim(keys()[2], clock().timestamp()).is_some());
}

#[test]
fn wrong_profile_expiration_corruption_and_revocation_fail_closed() {
    let a = tempfile::tempdir().unwrap();
    let b = tempfile::tempdir().unwrap();
    let store = fake(a.path());
    let other = fake(b.path());
    let (receipt, _) = prepare(&mut ringing(None), &clock(), keys()).unwrap();
    let key = keys()[1];
    let t = clock().timestamp();
    assert!(store.save(&receipt));
    fs::copy(store.path(), other.path()).unwrap();
    assert!(other.claim(key, t).is_none());
    assert!(store.claim(key, t - 1).is_none());
    assert!(store.claim(key, t + 600).is_none());
    assert!(store.save(&receipt));
    assert!(store.claim(key, t + 599).is_some());
    assert!(store.save(&receipt));
    assert!(store.revoke());
    assert!(store.claim(key, t).is_none());
    for data in [vec![0; 100_000], b"{}".to_vec()] {
        fs::write(store.path(), data).unwrap();
        assert!(store.claim(key, t).is_none());
    }
    let ordinary = a.path().join("unrelated");
    fs::write(&ordinary, b"keep").unwrap();
    let other_dir = tempfile::tempdir().unwrap();
    let linked = fake(other_dir.path());
    fs::hard_link(&ordinary, linked.path()).unwrap();
    assert!(linked.claim(key, t).is_none());
    assert_eq!(fs::read(&ordinary).unwrap(), b"keep");
    assert!(Store::live(&a.path().join("layout.json")).is_none());
}

#[test]
fn closed_alert_cannot_mutate_an_edited_duplicate_or_replaced_task() {
    for mode in 0..7 {
        let tmp = tempfile::tempdir().unwrap();
        let store = fake(tmp.path());
        let mut d = ringing(Some(15));
        let (receipt, _) = prepare(&mut d, &clock(), keys()).unwrap();
        assert!(store.save(&receipt));
        let mut d = restart(d);
        let mut data = journal(&mut d, Some(15)).unwrap().value();
        let task = data["tasks"][0].clone();
        match mode {
            0 => data["tasks"][0]["notes"] = "Изменено".into(),
            1 => data["tasks"] = json!([task, task]),
            2 => data["tasks"][0]["done"] = true.into(),
            3 => data["tasks"][0]["reminder"] = json!(null),
            4 => data["tasks"][0]["notified"] = false.into(),
            5 => data["tasks"][0]["time"] = "08:16".into(),
            _ => {}
        }
        *journal(&mut d, Some(15)).unwrap() = Extras::new(&data);
        if mode == 6 {
            d.instances.clear();
        }
        let before = d.tools.value();
        let grant = store.claim(keys()[1], clock().timestamp()).unwrap();
        assert!(apply_saved(&mut d, grant, &clock()).is_none());
        assert_eq!(d.tools.value(), before);
        if mode != 6 {
            assert_eq!(journal(&mut d, Some(15)).unwrap().value(), data);
        }
    }
}
