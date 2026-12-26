use super::*;
use runtime::Env;
use std::io::{Cursor, Write};

fn env(doc: &Value) -> Env<'_> {
    Env {
        doc,
        item: &Value::Null,
        value: &Value::Null,
    }
}
fn example(i: usize) -> Draft {
    Draft::parse(templates::ALL[i].2).unwrap()
}

#[test]
fn graph_checks_references_versions_and_privileges() {
    let base = example(0).manifest;
    for (key, data) in [
        ("root", json!("absent")),
        ("schemaVersion", json!(2)),
        ("minAppVersion", json!("v1.6.6")),
        ("sources", json!([{"type":"httpJson"}])),
        ("script", json!({"entry":"logic.js"})),
        ("permissions", json!(["internet"])),
        ("state", json!("malformed")),
    ] {
        let mut doc = base.clone();
        doc[key] = data;
        assert!(validate(&doc.to_string()).is_err(), "{key}");
    }
    let mut cycle = base.clone();
    cycle["elements"]["add"]["children"] = json!(["body"]);
    assert!(graph::check(&cycle).is_err());
    let mut shadow = base.clone();
    shadow["elements"]["hidden"] = json!({"type":"Stack","itemTemplate":"hidden"});
    assert!(graph::check(&shadow).is_err());
    let mut bad = base.clone();
    bad["elements"]["add"]["onClick"]["type"] = json!("command.run");
    assert!(graph::check(&bad).is_err());
    let mut large = base;
    large["elements"]["body"]["children"] = json!(vec!["controls"; 150]);
    assert!(graph::check(&large).is_err());
}

#[test]
fn preview_never_becomes_live_without_confirmation() {
    let mut studio = Studio::default();
    studio.preview(templates::ALL[0].2).unwrap();
    assert!(studio.preview(templates::ALL[1].2).is_err());
    let staged = studio.staged.as_mut().unwrap();
    staged.run.state.insert("count".into(), json!(42));
    assert_eq!(studio.value()["library"], json!([]));
    studio.confirm().unwrap();
    assert_eq!(studio.library[0].run.state["count"], 0);
    studio.library[0].run.state.insert("count".into(), json!(7));
    studio.stage(studio.library[0].clone(), Some(0));
    studio
        .staged
        .as_mut()
        .unwrap()
        .run
        .state
        .insert("count".into(), json!(77));
    studio.confirm().unwrap();
    let restored = Studio::new(&studio.value());
    assert_eq!(restored.library[0].run.state["count"], 7);
    studio.preview(templates::ALL[1].2).unwrap();
    studio.cancel();
    assert_eq!(studio.value(), restored.value());
}

#[test]
fn state_guards_numeric_expressions_and_computed_cycles() {
    let mut d = example(0);
    d.manifest["computed"] = json!({"loop":"${$computed.loop}","twice":"${state.count * 2}"});
    let e = env(&d.manifest);
    let actions = &d.manifest["elements"];
    d.run.dispatch(&e, &actions["minus"]["onClick"]).unwrap();
    assert_eq!(d.run.state["count"], 0);
    d.run.dispatch(&e, &actions["add"]["onClick"]).unwrap();
    assert_eq!(d.run.resolve(&e, &actions["total"]["text"]), "1 из 10");
    assert_eq!(d.run.resolve(&e, &json!("${$computed.twice}")), 2);
    assert_eq!(d.run.resolve(&e, &json!("${$computed.loop}")), Value::Null);
    assert_eq!(
        d.run
            .resolve(&e, &json!("${state.count == 1 ? 'да' : 'нет'}")),
        "да"
    );
    assert_eq!(d.run.resolve(&e, &json!("${(state.count + 2) * 3}")), 9);
    assert_eq!(d.run.resolve(&e, &json!("${state.count / 0}")), Value::Null);
    assert!(d.run.dispatch(&e, &json!({"type":"script.run"})).is_err());
}

#[test]
fn collection_changes_keep_the_correct_row_and_are_atomic() {
    let mut d = example(4);
    d.manifest["collections"]["tasks"]["maxItems"] = 2.into();
    let e = env(&d.manifest);
    let actions = &d.manifest["elements"]["add"]["onClick"];
    for title in ["Первая", "Вторая"] {
        d.run.state.insert("task".into(), title.into());
        d.run.dispatch(&e, actions).unwrap();
        assert_eq!(d.run.state["task"], "");
    }
    d.run.state.insert("task".into(), "Третья".into());
    assert!(d.run.dispatch(&e, actions).is_err());
    assert_eq!(d.run.state["task"], "Третья");
    let row = d.run.rows["tasks"][1].clone();
    let e = Env {
        doc: &d.manifest,
        item: &row,
        value: &Value::Bool(true),
    };
    d.run
        .dispatch(&e, &d.manifest["elements"]["row"]["onChange"])
        .unwrap();
    assert_eq!(d.run.rows["tasks"][0]["done"], false);
    assert_eq!(d.run.rows["tasks"][1]["done"], true);
    d.run
        .dispatch(
            &e,
            &json!({"type":"collection.remove","collection":"tasks","targetId":"${$item.id}"}),
        )
        .unwrap();
    assert_eq!(d.run.rows["tasks"].len(), 1);
    assert_eq!(d.run.rows["tasks"][0]["text"], "Первая");
}

#[test]
fn export_only_templates_never_live_values_or_existing_targets() {
    let dir = tempfile::tempdir().unwrap();
    let mut d = example(1);
    d.run.state.insert("input".into(), "секрет".into());
    d.run
        .dispatch(
            &env(&d.manifest),
            &d.manifest["elements"]["save"]["onClick"],
        )
        .unwrap();
    for name in ["пример.dbxwidget", "пример.json"] {
        let file = dir.path().join(name);
        package::save(&file, &d).unwrap();
        let raw = package::load(&file).unwrap();
        assert!(!raw.contains("секрет"));
        assert_eq!(Draft::parse(&raw).unwrap().manifest, d.manifest);
        assert!(package::save(&file, &d).is_err());
        assert_eq!(package::load(&file).unwrap(), raw);
    }
    d.manifest["state"]["input"] = json!("C:\\Users\\Example\\Documents");
    assert!(package::save(&dir.path().join("private.json"), &d).is_err());
}

#[test]
fn script_package_roundtrip_keeps_grant_disabled() {
    let dir = tempfile::tempdir().unwrap();
    let file = dir.path().join("offline.dbxwidget");
    let mut draft = Draft::parse(SCRIPT_EXAMPLE).unwrap();
    draft.run.js.enabled = true;
    package::save(&file, &draft).unwrap();
    let source = package::load(&file).unwrap();
    let restored = Draft::parse(&source).unwrap();
    assert_eq!(restored.manifest, draft.manifest);
    assert!(!restored.run.js.enabled);
    assert_eq!(restored.run.state["count"], 0);
}

#[test]
fn archives_can_translate_labels_but_not_run_scripts_or_escape() {
    let dir = tempfile::tempdir().unwrap();
    let mut doc = example(0).manifest;
    doc["name"] = json!("${$i18n.widgetName}");
    let contents = doc.to_string();
    for (i, name) in [
        "locales/ru-RU.json",
        "logic.js",
        "../secret",
        "other/../../bad",
        "C:/test",
    ]
    .iter()
    .enumerate()
    {
        let mut zip = zip::ZipWriter::new(Cursor::new(Vec::new()));
        for (entry, data) in [
            ("manifest.json", contents.as_str()),
            (*name, r#"{"widgetName":"Перевод"}"#),
        ] {
            zip.start_file(entry, zip::write::SimpleFileOptions::default())
                .unwrap();
            zip.write_all(data.as_bytes()).unwrap();
        }
        let path = dir.path().join(format!("{i}.dbxwidget"));
        std::fs::write(&path, zip.finish().unwrap().into_inner()).unwrap();
        let result = package::load(&path);
        if i == 0 {
            assert_eq!(Draft::parse(&result.unwrap()).unwrap().name(), "Перевод");
        } else {
            assert!(result.is_err(), "{name}");
        }
    }
}

fn draw(ctx: &Context, studio: &mut Studio, dims: Vec2, events: Vec<Event>) -> Vec<(String, Pos2)> {
    let compact = dims.x < 400.;
    let input = RawInput {
        screen_rect: Some(Rect::from_min_size(Pos2::ZERO, dims)),
        events,
        ..Default::default()
    };
    let output = ctx.run_ui(input, |ui| {
        if compact {
            studio.widget(ui);
        } else {
            studio.ui(ui);
        }
        assert!(
            ui.min_rect().width() <= dims.x + 2.,
            "{:?} exceeds {:?} while editing {}, staged {}, count {}",
            ui.min_rect(),
            dims,
            studio.editing,
            studio.staged.is_some(),
            studio.library.len()
        );
    });
    let labels = output
        .shapes
        .iter()
        .filter_map(|shape| {
            if let Shape::Text(text) = &shape.shape {
                Some((
                    text.galley.text().to_owned(),
                    text.visual_bounding_rect().center(),
                ))
            } else {
                None
            }
        })
        .collect();
    output.drop_without_applying_deltas();
    labels
}

#[test]
fn all_examples_render_in_editor_preview_and_compact_widget() {
    let ctx = Context::default();
    crate::style::fonts(&ctx);
    for dark in [true, false] {
        crate::style::theme(&ctx, dark);
        for dims in [vec2(510., 355.), vec2(600., 440.)] {
            let mut studio = Studio::default();
            draw(&ctx, &mut studio, dims, vec![]);
            studio.assistant = Some(handoff::Handoff::default());
            draw(&ctx, &mut studio, dims, vec![]);
            studio.assistant.as_mut().unwrap().direct = true;
            draw(&ctx, &mut studio, dims, vec![]);
            studio.assistant = None;
            for &(_, _, source) in templates::ALL {
                validate(source).unwrap();
                studio.preview(source).unwrap();
                draw(&ctx, &mut studio, dims, vec![]);
                studio.editing = true;
                draw(&ctx, &mut studio, dims, vec![]);
                studio.editing = false;
                studio.confirm().unwrap();
                draw(&ctx, &mut studio, dims, vec![]);
                draw(&ctx, &mut studio, vec2(340., 208.), vec![]);
            }
        }
    }
}

fn click(ctx: &Context, studio: &mut Studio, dims: Vec2, label: &str) {
    draw(ctx, studio, dims, vec![]);
    let labels = draw(ctx, studio, dims, vec![]);
    let pos = labels
        .iter()
        .find(|(s, _)| s == label)
        .unwrap_or_else(|| panic!("No {label} in {labels:?}"))
        .1;
    assert!(
        Rect::from_min_size(Pos2::ZERO, dims).contains(pos),
        "{label} outside {dims:?}"
    );
    draw(ctx, studio, dims, vec![Event::PointerMoved(pos)]);
    for pressed in [true, false] {
        draw(
            ctx,
            studio,
            dims,
            vec![Event::PointerButton {
                pos,
                pressed,
                button: PointerButton::Primary,
                modifiers: Modifiers::NONE,
            }],
        );
    }
}

#[test]
fn click_through_template_preview_confirm_and_pinned_counter() {
    let ctx = Context::default();
    crate::style::fonts(&ctx);
    crate::style::theme(&ctx, true);
    let dims = vec2(510., 355.);
    let mut studio = Studio::default();
    click(&ctx, &mut studio, dims, "Счётчик");
    click(&ctx, &mut studio, dims, "+1");
    assert_eq!(studio.staged.as_ref().unwrap().run.state["count"], 1);
    assert!(studio.library.is_empty());
    click(&ctx, &mut studio, dims, "Добавить виджет");
    assert_eq!(studio.library[0].run.state["count"], 0);
    click(&ctx, &mut studio, vec2(340., 235.), "+1");
    assert_eq!(studio.library[0].run.state["count"], 1);
}

fn act(d: &mut Draft, id: &str, item: &Value, value: &Value) {
    let e = Env {
        doc: &d.manifest,
        item,
        value,
    };
    let node = &d.manifest["elements"][id];
    assert!(d.run.allows(&e, &node["enabled"]), "{id} disabled");
    assert!(d.run.allows(&e, &node["when"]), "{id} hidden");
    let action = node
        .get("onClick")
        .or_else(|| node.get("onChange"))
        .unwrap();
    d.run.dispatch(&e, action).unwrap();
}
fn press(d: &mut Draft, id: &str) {
    act(d, id, &Value::Null, &Value::Null);
}
fn inspect(d: &Draft, raw: &str) -> Value {
    d.run.resolve(&env(&d.manifest), &Value::from(raw))
}

#[test]
fn all_local_templates_have_unique_names_and_portable_declarations() {
    assert_eq!(templates::ALL.len(), 14);
    let dir = tempfile::tempdir().unwrap();
    let mut ids = std::collections::HashSet::new();
    for (i, (name, _, _)) in templates::ALL.iter().enumerate() {
        let d = example(i);
        assert_eq!(d.name(), *name);
        assert!(ids.insert(field(&d.manifest, "id").to_owned()));
        let file = dir.path().join(format!("{i}.dbxwidget"));
        package::save(&file, &d).unwrap();
        let copy = package::load(&file).unwrap();
        assert_eq!(Draft::parse(&copy).unwrap().manifest, d.manifest);
    }
}

#[test]
fn timer_can_pause_resume_and_expire_without_a_background_thread() {
    let mut d = example(8);
    press(&mut d, "start");
    let seconds = inspect(&d, "${$computed.remaining}").as_i64().unwrap();
    assert!((1490..=1500).contains(&seconds));
    press(&mut d, "pause");
    let left = d.run.state["left"].clone();
    d.run.state.insert("ends".into(), 0.into());
    assert_eq!(inspect(&d, "${$computed.remaining}"), left);
    press(&mut d, "resume");
    assert!(d.run.state["running"].as_bool().unwrap());
    d.run.state.insert("ends".into(), 1.into());
    assert!(d.run.allows(
        &env(&d.manifest),
        &d.manifest["elements"]["finished"]["when"]
    ));
    press(&mut d, "reset");
    assert_eq!(inspect(&d, "${$computed.remaining}"), 0);
}

#[test]
fn habits_water_and_goals_follow_local_day_and_independent_counters() {
    let mut habits = example(9);
    habits.run.state.insert("habit".into(), "Прогулка".into());
    press(&mut habits, "add");
    for checked in [true, false, true] {
        let item = habits.run.rows["habits"][0].clone();
        act(&mut habits, "habit", &item, &Value::Bool(checked));
        assert_eq!(habits.run.rows["habits"][0]["days"], i32::from(checked));
    }
    let mut yesterday = habits.run.rows["habits"][0].clone();
    yesterday["last"] = "01.01.2000".into();
    let env = Env {
        doc: &habits.manifest,
        item: &yesterday,
        value: &Value::Null,
    };
    assert_eq!(
        habits
            .run
            .resolve(&env, &habits.manifest["elements"]["habit"]["value"]),
        false
    );
    let mut water = example(12);
    press(&mut water, "plus");
    assert_eq!(inspect(&water, "${$computed.today}"), 250);
    water.run.state.insert("day".into(), "01.01.2000".into());
    assert_eq!(inspect(&water, "${$computed.today}"), 0);
    press(&mut water, "plus");
    assert_eq!(water.run.state["drank"], 250);
    press(&mut water, "minus");
    assert_eq!(water.run.state["drank"], 0);
    let mut goals = example(10);
    for name in ["Книги", "Тренировки"] {
        goals.run.state.insert("target".into(), name.into());
        press(&mut goals, "add");
    }
    let item = goals.run.rows["targets"][1].clone();
    act(&mut goals, "more", &item, &Value::Null);
    assert_eq!(goals.run.rows["targets"][1]["done"], 1);
    assert_eq!(goals.run.rows["targets"][0]["done"], 0);
}

#[test]
fn projects_schedule_bookmarks_and_snippets_keep_real_text_in_rows() {
    for (i, fields, button, collection, column) in [
        (6, vec!["name", "deadline"], "save", "projects", "work"),
        (7, vec!["event", "time"], "add", "events", "event"),
        (11, vec!["address"], "add", "links", "address"),
        (13, vec!["text"], "save", "snippets", "content"),
    ] {
        let mut d = example(i);
        let message = "Текст ${state.name}";
        for field in fields {
            d.run.state.insert(field.into(), message.into());
        }
        press(&mut d, button);
        let row = d.run.rows[collection][0].clone();
        assert_eq!(row[column], message);
        if i == 13 {
            act(&mut d, "reuse", &row, &Value::Null);
            assert_eq!(d.run.state["text"], message);
        }
    }
}

#[test]
fn template_filter_finds_the_last_entry_in_a_small_window() {
    let ctx = Context::default();
    crate::style::fonts(&ctx);
    crate::style::theme(&ctx, false);
    let mut studio = Studio {
        filter: "фраг".into(),
        ..Default::default()
    };
    let dims = vec2(510., 355.);
    click(&ctx, &mut studio, dims, "Фрагменты");
    assert_eq!(studio.staged.as_ref().unwrap().name(), "Фрагменты");
    studio.confirm().unwrap();
    assert!(studio.filter.is_empty() && !studio.gallery);
}

#[test]
fn preserve_unsupported_and_excess_records_on_save() {
    let draft = Draft::parse(templates::ALL[0].2).unwrap();
    let mut items = vec![json!(draft); LIMIT + 2];
    let future = json!({"manifest":{"schemaVersion":999},"extra":"preserve"});
    items.push(future.clone());
    let restored = Studio::new(&json!({"library":items}));
    assert_eq!(restored.library.len(), LIMIT);
    let snapshot = restored.value();
    assert_eq!(snapshot["library"].as_array().unwrap().len(), LIMIT + 3);
    assert_eq!(snapshot["library"][LIMIT + 2], future);
}
