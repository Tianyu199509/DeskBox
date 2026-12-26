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
            "{:?} exceeds {:?} while editing {}, staged {}, count {}, draft {}",
            ui.min_rect(),
            dims,
            studio.editing,
            studio.staged.is_some(),
            studio.library.len(),
            studio.library.last().map_or("—", Draft::name)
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
    assert_eq!(templates::ALL.len(), 23);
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

#[test]
fn timezone_expressions_and_nested_ternary_resolve_in_the_real_evaluator() {
    let d = json!({"state":{"shift":-1},"settings":[{"key":"city","default":"Asia/Tokyo"}]});
    let run = Runtime::new(&d);
    let e = env(&d);
    assert_eq!(
        run.resolve(&e, &json!("${tzCity($settings.city)}")),
        "Токио"
    );
    assert_eq!(
        run.resolve(&e, &json!("${false ? 'no' : 5 > 3 ? 'yes' : 'no'}")),
        "yes"
    );
    let time = run.resolve(
        &e,
        &json!("${tz('UTC', true ? 'HH:mm' : 'hh:mm tt', state.shift)}"),
    );
    assert_eq!(time.as_str().unwrap().len(), 5);
    assert!(matches!(
        run.resolve(
            &e,
            &json!("${tzWorkState('Asia/Tokyo', '08:30-17:30', state.shift)}")
        )
        .as_str(),
        Some("work" | "edge" | "sleep")
    ));
}

#[test]
fn parity_package_holds_selected_dictionary_for_script_and_ui() {
    let mut zip = zip::ZipWriter::new(Cursor::new(Vec::new()));
    for (entry, data) in [
        (
            "manifest.json",
            r#"{"name":"${$i18n.title}","action":"${$i18n.title}"}"#,
        ),
        (
            "locales/ru-RU.json",
            r#"{"title":"Раздел","clock.hour":"Час"}"#,
        ),
        ("locales/en-US.json", r#"{"title":"Section"}"#),
    ] {
        zip.start_file(entry, zip::write::SimpleFileOptions::default())
            .unwrap();
        zip.write_all(data.as_bytes()).unwrap();
    }
    let dir = tempfile::tempdir().unwrap();
    let path = dir.path().join("translations.dbxwidget");
    std::fs::write(&path, zip.finish().unwrap().into_inner()).unwrap();
    let doc: Value = serde_json::from_str(&package::load(&path).unwrap()).unwrap();
    assert_eq!(doc["name"], "Раздел");
    assert_eq!(doc["action"], "${$i18n.title}");
    assert_eq!(doc["i18n"]["clock.hour"], "Час");
    assert_eq!(doc["i18n"]["title"], "Раздел");
}

#[test]
fn parity_layout_nested_values() {
    let mut d = example(0);
    let e = env(&d.manifest);
    d.run
        .js
        .computed
        .insert("clock".into(), json!({"hours":[1,2],"now":{"day":4}}));
    assert_eq!(d.run.resolve(&e, &json!("${$computed.clock.now.day}")), 4);
}
#[test]
fn parity_layout_manifest_keeps_nested_tabs() {
    let mut doc = example(0).manifest;
    doc["elements"] = json!({
        "root":{"type":"Tabs","bind":"state.activeTab","children":["today","stats"]},
        "today":{"type":"ModuleStack","title":"Сегодня","bind":"settings.modules","children":["hello"]},
        "stats":{"type":"ZStack","title":"Неделя","children":["hello"]},
        "hello":{"type":"Text","text":"Привет"}
    });
    doc["root"] = "root".into();
    Draft::parse(&doc.to_string()).unwrap();
}

#[path = "reference.rs"]
mod reference;

#[test]
fn parity_preferences_and_tabs_use_real_section_order() {
    let mut doc = example(0).manifest;
    doc["settings"] = json!([{"key":"modules","label":"Блоки","type":"moduleList",
        "default":"b:1,a:1,c:0","options":[{"value":"a","label":"Первый"},{"value":"b","label":"Второй"},{"value":"c","label":"Третий"}]}]);
    doc["state"] = json!({"activeTab":"today"});
    doc["root"] = "tabs".into();
    doc["elements"] = json!({
        "tabs":{"type":"Tabs","bind":"state.activeTab","children":["today","stats"]},
        "today":{"type":"ModuleStack","title":"Обзор","bind":"settings.modules","children":["a","b","c"]},
        "stats":{"type":"ZStack","title":"Детали","children":["other"]},
        "other":{"type":"Text","text":"Итог"},
        "a":{"type":"Text","text":"Альфа"},
        "b":{"type":"Text","text":"Бета"},
        "c":{"type":"Text","text":"Скрытый"}});
    let mut st = Studio::default();
    st.preview(&doc.to_string()).unwrap();
    st.confirm().unwrap();
    let ctx = Context::default();
    crate::style::fonts(&ctx);
    let dims = vec2(360., 560.);
    let labels = draw(&ctx, &mut st, dims, vec![]);
    let ypos = |s: &str| {
        labels
            .iter()
            .find(|(t, _)| t == s)
            .unwrap_or_else(|| panic!("Нет {s}: {labels:?}"))
            .1
            .y
    };
    assert!(ypos("Бета") < ypos("Альфа"));
    assert!(!labels.iter().any(|(t, _)| t == "Скрытый" || t == "Итог"));
    click(&ctx, &mut st, dims, "Детали");
    assert!(
        draw(&ctx, &mut st, dims, vec![])
            .iter()
            .any(|(t, _)| t == "Итог")
    );
    click(&ctx, &mut st, dims, "Обзор");
    click(&ctx, &mut st, dims, "Настройки виджета");
    for _ in 0..20 {
        draw(&ctx, &mut st, dims, vec![]);
    }
    click(&ctx, &mut st, dims, "Третий");
    let labels = draw(&ctx, &mut st, dims, vec![]);
    for name in ["Альфа", "Бета", "Скрытый"] {
        assert!(
            labels.iter().any(|(t, _)| t == name),
            "Пропал {name}: {labels:?}"
        );
    }
    assert_eq!(
        st.library.last().unwrap().run.settings["modules"],
        "b:1,a:1,c:1"
    );
}

fn widget_scene(map: Value) -> (Context, Studio) {
    let mut doc = example(0).manifest;
    doc["elements"] = map;
    doc["state"] = json!({"selected":"2024-02-13","log":"старое"});
    doc["root"] = "root".into();
    let mut st = Studio::default();
    st.preview(&doc.to_string()).unwrap();
    st.confirm().unwrap();
    let ctx = Context::default();
    crate::style::fonts(&ctx);
    (ctx, st)
}
#[test]
fn control_calendar_chooses_leap_day_and_runs_change_handler() {
    let (ctx, mut st) = widget_scene(
        json!({"root":{"type":"CalendarGrid","bind":"selected","onChange":[{"type":"state.set","key":"log","value":"${$value}"}]}}),
    );
    let dims = vec2(344., 540.);
    let labels = draw(&ctx, &mut st, dims, vec![]);
    assert!(labels.iter().any(|(s, _)| s.contains("2024")));
    assert!(!labels.iter().any(|(s, _)| s == "30"));
    click(&ctx, &mut st, dims, "29");
    let run = &st.library[0].run;
    assert_eq!(run.state["selected"], "2024-02-29");
    assert_eq!(run.state["log"], "2024-02-29");
}
#[test]
fn control_date_picker_expands_without_changing_date_and_selects() {
    let (ctx, mut st) = widget_scene(json!({"root":{"type":"DatePicker","bind":"state.selected"}}));
    let dims = vec2(342., 570.);
    click(&ctx, &mut st, dims, "13.02.2024");
    assert_eq!(st.library[0].run.state["selected"], "2024-02-13");
    click(&ctx, &mut st, dims, "28");
    assert_eq!(st.library[0].run.state["selected"], "2024-02-28");
}
#[test]
fn control_menu_validates_every_nested_action() {
    let mut doc = example(0).manifest;
    doc["root"] = "root".into();
    doc["elements"] = json!({"root":{"type":"DropDownButton","label":"Режим",
        "menuItems":[{"label":"Один","onClick":{"type":"state.set","key":"mode","value":1}},{"separator":true},{"label":"Два","onClick":[{"type":"state.set","key":"mode","value":2}]}]}});
    Draft::parse(&doc.to_string()).unwrap();
    doc["elements"]["root"]["menuItems"][2]["onClick"][0]["type"] = "unknown.unreviewed".into();
    assert!(Draft::parse(&doc.to_string()).is_err());
}
#[test]
fn control_colored_text_and_info_labels_are_visible() {
    let (ctx, mut st) = widget_scene(json!({
        "root":{"type":"Stack","children":["badge","bar","rich"]},
        "badge":{"type":"InfoBadge","value":37},
        "bar":{"type":"InfoBar","title":"Примечание","text":"Проверьте данные","severity":"warning"},
        "rich":{"type":"RichText","text":"Резерв","items":[{"text":"Фрагмент","color":"accent"},{"text":" текста","bold":true}]}
    }));
    let labels = draw(&ctx, &mut st, vec2(340., 400.), vec![]);
    for expected in ["37", "Примечание", "Проверьте данные", "Фрагмент текста"]
    {
        assert!(
            labels.iter().any(|(t, _)| t == expected),
            "Нет {expected} в {labels:?}"
        );
    }
}
#[test]
fn control_vector_dial_graph_and_heatmap_are_finite() {
    let shapes = json!([
      {"type":"circle","cx":24,"cy":30,"r":14,"fill":"#00aaaa"},
      {"type":"arc","cx":24,"cy":30,"r":16,"startAngle":0,"sweepAngle":270,"strokeWidth":3,"stroke":"accent"},
      {"type":"line","x1":0,"x2":200,"y1":63,"y2":63,"stroke":"accent"},
      {"type":"text","x":108,"y":34,"text":"Метка","fill":"#5588dd"},
      {"type":"rect","x":103,"y":33,"width":2e99,"height":1,"fill":"accent"}]);
    let (ctx, mut st) = widget_scene(json!({
        "root":{"type":"Stack","children":["draw","chart","hm"]},
        "draw":{"type":"Canvas","height":65,"viewBox":"0 0 208 65","elementsSource":shapes.to_string()},
        "chart":{"type":"Chart","height":120,"title":"Измерения","items":[{"label":"А","value":-12},{"label":"Б","value":13}]},
        "hm":{"type":"HeatmapGrid","days":28,"dateField":"date","valueField":"result","items":[]}
    }));
    for dims in [vec2(322., 480.), vec2(201., 480.)] {
        let labels = draw(&ctx, &mut st, dims, vec![]);
        assert!(labels.iter().any(|(s, _)| s == "Метка"), "{labels:?}");
        assert!(labels.iter().any(|(s, _)| s == "Измерения"));
        assert!(
            labels
                .iter()
                .all(|(_, p)| p.x.is_finite() && p.y.is_finite())
        );
    }
}
#[test]
fn control_manifest_capabilities_never_grant_access() {
    let mut doc = example(0).manifest;
    doc["capabilities"] = json!([
        "world-clock",
        "script-sandbox",
        "advanced-inputs-and-styling"
    ]);
    let d = Draft::parse(&doc.to_string()).unwrap();
    assert!(!d.run.js.enabled);
    doc["capabilities"] = json!([{"files":"*"}]);
    assert!(Draft::parse(&doc.to_string()).is_err());
    doc["capabilities"] = json!(["internet"]);
    assert!(Draft::parse(&doc.to_string()).is_err());
}

#[test]
fn motion_countdown_crud_and_rollback() {
    let doc = json!({"sources":[{"type":"countdown"}],"collections":{"events":{"maxItems":2}}});
    let e = env(&doc);
    let mut r = runtime::Runtime::new(&doc);
    let add = json!({"type":"countdown.upsert","item":{"title":"Лето","date":"2027-06-01","repeat":"yearly","emoji":"🌿","pinned":true}});
    r.dispatch(&e, &add).unwrap();
    let a = r.records("events")[0]["id"].clone();
    assert_eq!(r.records("events")[0]["emoji"], "🌿");
    r.dispatch(&e,&json!({"type":"countdown.upsert","item":{"title":"Осень","date":"2027-09-01","pinned":true}})).unwrap();
    assert_eq!(r.records("events")[0]["pinned"], false);
    assert!(r.dispatch(&e, &add).is_err());
    assert_eq!(r.records("events").len(), 2);
    r.dispatch(&e, &json!({"type":"countdown.pin","targetId":a}))
        .unwrap();
    assert_eq!(r.records("events")[0]["pinned"], true);
    assert_eq!(r.records("events")[1]["pinned"], false);
    assert!(r.dispatch(&e,&json!([{"type":"countdown.delete","targetId":a},{"type":"countdown.delete","targetId":"absent"}])).is_err());
    assert_eq!(r.records("events").len(), 2);
    r.dispatch(&e, &json!({"type":"countdown.delete","targetId":a}))
        .unwrap();
    assert_eq!(r.records("events")[0]["title"], "Осень");
}
#[test]
fn motion_runtime_resolves_reference_fields() {
    let doc = json!({"i18n":{"hours":"часов"},"collections":{"events":{}}});
    let mut r = runtime::Runtime::new(&doc);
    r.rows
        .insert("events".into(), vec![json!({"title":"ветка"})]);
    let e = env(&doc);
    assert_eq!(r.resolve(&e, &json!("${$i18n.hours}")), "часов");
    assert_eq!(r.resolve(&e, &json!("${collections.events.count}")), 1);
    assert_eq!(
        r.resolve(&e, &json!("${$time.date}")),
        chrono::Local::now().date_naive().to_string()
    );
}
#[test]
fn motion_approved_actions_cannot_open_external_resources_in_preview() {
    for a in [
        json!({"type":"url.open","url":"https://example.org/article"}),
        json!({"type":"launcher.open","targetId":"ms-screenclip:"}),
        json!({"type":"deskbox.search"}),
        json!({"type":"system.control","targetId":"power.keepAwakeToggle"}),
        json!({"type":"collection.exportMarkdown","collection":"records"}),
    ] {
        let mut d = example(0).manifest;
        d["collections"] = json!({"records":{}});
        d["elements"] = json!({"act":{"type":"Button","onClick":[a]}});
        d["root"] = "act".into();
        let mut draft = Draft::parse(&d.to_string()).unwrap();
        assert!(draft.run.dispatch(&env(&d), &a).is_err());
    }
}
#[test]
fn motion_dynamic_rss_binding_needs_an_explicit_concrete_address() {
    let mut doc = example(0).manifest;
    let src = json!({"type":"rss","id":"mainFeed","url":"${$computed.feedUrl}","targetCollection":"articles"});
    doc["sources"] = json!([src]);
    let mut d = Draft::parse(&doc.to_string()).unwrap();
    d.run
        .js
        .computed
        .insert("feedUrl".into(), "https://example.org/test".into());
    assert!(d.run.inputs.request_refresh("mainFeed").is_err());
    doc["sources"][0]["url"] = "https://example.org/a?value=${$computed.secret}".into();
    assert!(Draft::parse(&doc.to_string()).is_err());
    doc["sources"][0]["url"] = "${$computed.feedUrl}".into();
    doc["sources"][0]["headers"] = json!({"Authorization":"x"});
    assert!(Draft::parse(&doc.to_string()).is_err());
}

#[test]
fn inference_approval_is_local_and_bound_to_one_task() {
    let d = json!({"script":{"entry":"logic.js","inline":"export function done(){}"}});
    let mut r = runtime::Runtime::new(&d);
    let env = env(&d);
    let a = json!({"type":"ai.run","prompt":"Сводка теста","jobKey":"summary","onComplete":"done"});
    assert!(r.dispatch(&env, &a).is_err());
    r.host_live = true;
    r.js.enabled = true;
    r.dispatch(&env, &a).unwrap();
    assert_eq!(r.state["aiStatus"], "running");
    assert!(r.dispatch(&env, &a).is_err());
    assert!(
        r.dispatch(&env, &json!({"type":"job.cancel","jobKey":"different"}))
            .is_err()
    );
    assert!(!serde_json::to_string(&r).unwrap().contains("Сводка теста"));
    r.dispatch(&env, &json!({"type":"job.cancel","jobKey":"summary"}))
        .unwrap();
    assert_eq!(r.state["aiStatus"], "cancelled");
    assert!(
        r.dispatch(&env, &json!({"type":"ai.run","jobKey":"other","prompt":""}))
            .is_err()
    );
}
#[test]
fn inference_usage_requires_a_selected_source() {
    let mut doc = example(0).manifest;
    doc["sources"] = json!([{"type":"aiMonitor","intervalMs":60000}]);
    let mut d = Draft::parse(&doc.to_string()).unwrap();
    assert!(
        d.run
            .dispatch(&env(&doc), &json!({"type":"ai.refresh"}))
            .is_err()
    );
    assert!(d.run.sources.get("$ai.providers").is_none());
}

#[test]
fn inference_guard_blocks_the_dependent_job() {
    let doc = json!({"script":{"entry":"logic.js","inline":"export function prepare(){}"}});
    let mut r = runtime::Runtime::new(&doc);
    r.host_live = true;
    r.js.enabled = true;
    let actions = json!([{"type":"script.run","fn":"prepare","guard":false},
        {"type":"ai.run","jobKey":"attached","prompt":"Не должен отправляться","onComplete":"done"}]);
    r.dispatch(&env(&doc), &actions).unwrap();
    assert!(!r.state.contains_key("aiStatus"));
}

#[test]
fn monitor_and_feed_are_useful_without_scripts_or_implicit_io() {
    for id in ["glide.pulse", "glide.news", "glide.forecast"] {
        let draft = templates::ALL
            .iter()
            .filter_map(|(_, _, s)| Draft::parse(s).ok())
            .find(|d| d.manifest["id"] == id)
            .unwrap_or_else(|| panic!("{id}"));
        assert!(draft.manifest.get("script").is_none());
        assert!(!draft.run.js.enabled);
        assert!(!draft.run.host.granted("weather"));
        assert_eq!(draft.run.inputs.revision(), 0);
    }
}

#[test]
fn compatible_gallery_is_unique_local_and_inactive_until_accepted() {
    let mut names = std::collections::HashSet::new();
    assert_eq!(gallery::ALL.len(), 14);
    let mut scripts = 0;
    for &(title, _, raw) in templates::ALL.iter().chain(gallery::ALL) {
        let mut studio = Studio::default();
        studio
            .preview(raw)
            .unwrap_or_else(|e| panic!("{title} — {e}"));
        let draft = studio.staged.as_ref().unwrap();
        let id = graph::field(&draft.manifest, "id");
        assert!(
            id.starts_with("glide.") && names.insert(id.to_owned()),
            "{title} — {id}"
        );
        assert!(!draft.run.js.enabled);
        assert_eq!(draft.run.inputs.revision(), 0);
        assert!(!raw.to_ascii_lowercase().contains("deskbox.fun"));
        if draft.manifest["script"].is_object() {
            scripts += 1;
        }
        studio.confirm().unwrap();
        assert!(!studio.library[0].run.js.enabled);
    }
    assert_eq!(scripts, 11);
}

#[test]
fn runtime_accepts_a_12000_letter_russian_document_without_relaxing_the_total_quota() {
    let body = "я".repeat(12000);
    assert!(graph::check_size(&json!({"draft":body}), 0));
    assert!(graph::check_size(&json!("😀".repeat(8192)), 0));
    assert!(!graph::check_size(&json!("😀".repeat(8193)), 0));
    assert!(!graph::check_size(&json!("x".repeat(16385)), 0));
    let mut doc = example(0).manifest;
    doc["state"]["draft"] = body.into();
    let mut r = runtime::Runtime::new(&doc);
    let phrase = r.resolve(&env(&doc), &json!("Материал ${state.draft}"));
    assert_eq!(phrase.as_str().unwrap().chars().count(), 12009);
    r.state.insert("tooMuch".into(), json!("я".repeat(300000)));
    assert!(!r.within_quota());
}
