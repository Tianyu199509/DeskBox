//! Synthetic fixtures for DeskBox 1.6.5 WidgetLayoutStore, TodoWidgetStore,
//! QuickCaptureStore and GlanceWidgetStore. No installed profile needed.
use super::*;
use crate::model::Sort;

fn write(root: &Path, name: &str, value: Value) -> PathBuf {
    let path = root.join(name);
    fs::create_dir_all(path.parent().unwrap()).unwrap();
    fs::write(&path, format!("\u{feff}{value}")).unwrap();
    path
}
fn layout(root: &Path, payload: Value) -> PathBuf {
    write(
        root,
        "widget-layout.json",
        json!({"schemaVersion":3,"layout":payload}),
    )
}

#[test]
fn recurrence_and_note_fields_survive_without_foreign_links() {
    let row = json!({"text":"Встреча","dueDate":"2026-01-01T12:00:00+00:00",
        "recurrence":{"mode":"weekly","weekdayMask":165},"externalId":"SECRET"});
    let t = task(&row, 4).unwrap().unwrap();
    assert_eq!(t["weekday_mask"], 37);
    assert!(!t.to_string().contains("SECRET"));
    let n = note(
        &json!({"body":"Шаг","isPinned":true,"pinnedSortOrder":3,"appearancePreset":"MistBlue"}),
    )
    .unwrap();
    assert_eq!(n["appearance"], "mistBlue");
    assert_eq!(n["pin_order"], 3);
}

#[test]
fn mixed_group_preserves_order_current_owner_and_read_only_sources() {
    let tmp = tempfile::tempdir().unwrap();
    let root = tmp.path();
    let first = root.join("Фото");
    let second = root.join("Книги");
    fs::create_dir(&first).unwrap();
    fs::create_dir(&second).unwrap();
    let path = layout(
        root,
        json!({
            "widgets":[
                {"id":"A","widgetKind":"File","name":"Фото","mappedFolderPath":first,"sortMode":"Manual",
                 "items":[{"path":first.join("two"),"sortOrder":2},{"path":first.join("one"),"sortOrder":1},{"path":second.join("SECRET")}]},
                {"id":"B","widgetKind":0,"mappedFolderPath":second,"viewMode":1,"sortMode":3,"sortDescending":true},
                {"id":"DO","widgetKind":3,"name":"Сегодня"},
                {"id":"N","widgetKind":"QuickCapture"},
                {"id":"G","widgetKind":"Glance","metadata":{"script":"SECRET"}}
            ],
            "widgetGroups":[{"memberIds":["DO","b","n","A","G"],"activeMemberId":"do","x":-80,"width":490,"isSizeLocked":true}],
            "options":{"grant":"SECRET"},"permissions":["SECRET"],"studio":{"library":["SECRET"]}
        }),
    );
    let todo = write(
        root,
        "widgets/DO/todo.json",
        json!({"version":4,"items":[
        {"text":"Второе","sortOrder":2,"attachments":[{"filePath":"SECRET"}],"externalId":"SECRET"},
        {"text":"Первое","sortOrder":1,"steps":[{"text":"Шаг","isCompleted":true}]},
        {"text":"SECRET","isDeleted":true}]}),
    );
    write(
        root,
        "quick-capture/quick-capture.json",
        json!({"version":4,
        "items":[{"body":"Своя"},{"body":"Своя"},{"body":"SECRET","sourceKind":"Clipboard"},{"body":"SECRET","isRecent":true}],
        "recentItems":[{"body":"SECRET"}],"mirrorFolderPath":"SECRET"}),
    );
    write(
        root,
        "glance/widgets/G.json",
        json!({"version":11,"style":"WeekStrip","showSeconds":true,
        "traditionalCalendarMode":"IndianSaka","timeFormat":"Hour24","localFolderPath":"SECRET","online":"SECRET"}),
    );
    let original = (fs::read(&path).unwrap(), fs::read(&todo).unwrap());
    let current = Layout {
        dark: false,
        extras: json!({"notes":["Своя"],"tasks":[{"text":"Моя"}],"options":{"grant":false},
        "screens":{"saved":true},"groups":[],"instances":[],"pins":[]}),
        ..Layout::default()
    };
    let preview = mixed::preview(&path, &current).unwrap();
    assert!(preview.can_apply);
    for name in ["Фото", "Книги", "Сегодня", "вложен", "буфер"] {
        assert!(
            preview.report.to_lowercase().contains(&name.to_lowercase()),
            "{}",
            preview.report
        );
    }
    assert!(!preview.report.contains("SECRET"));
    assert!(current.panels.is_empty());
    let merged = preview.confirm(&current).unwrap();
    assert_eq!(
        original,
        (fs::read(&path).unwrap(), fs::read(&todo).unwrap())
    );
    assert!(!merged.dark);
    let p = &merged.panels[0];
    assert_eq!((p.tabs.len(), p.x, p.w, p.locked), (2, -80., 490., true));
    assert_eq!(p.tabs[0].sort, Sort::Modified);
    assert!(p.tabs[0].descending && p.tabs[0].list);
    assert_eq!(p.tabs[1].order, [first.join("one"), first.join("two")]);
    let e = &merged.extras;
    assert_eq!(e["options"], current.extras["options"]);
    assert_eq!(e["screens"], current.extras["screens"]);
    assert_eq!(e["tasks"], current.extras["tasks"]);
    assert_eq!(e["notes"].as_array().unwrap().len(), 2);
    assert_eq!(e["instances"][0]["data"]["tasks"][0]["text"], "Первое");
    assert_eq!(
        e["instances"][0]["data"]["tasks"][0]["steps"],
        json!([[true, "Шаг"]])
    );
    assert_eq!(e["instances"][1]["data"]["prefs"]["face"], "WeekStrip");
    assert_eq!(e["instances"][1]["data"]["calendar"], "Indian");
    let g = &e["groups"][0];
    assert_eq!(g["host"], json!({"Panel":p.id}));
    assert_eq!(g["current"], json!({"Instance":1}));
    assert_eq!(
        g["order"],
        json!([{"Instance":1},{"Folder":p.tabs[0].id},{"Tool":"Notes"},{"Folder":p.tabs[1].id},{"Instance":2}])
    );
    let bytes = serde_json::to_vec(&merged).unwrap();
    assert!(!String::from_utf8_lossy(&bytes).contains("SECRET"));
    let restored = crate::model::decode(&bytes).unwrap();
    let mut groups = crate::groups::Groups::read(&restored.extras["groups"]);
    let copies = crate::instances::Instance::read(
        &restored.extras["instances"],
        &root.join("synthetic.json"),
    );
    let pins: Vec<crate::widgets::Pin> =
        serde_json::from_value(restored.extras["pins"].clone()).unwrap();
    groups.normalize(&restored, &pins, &copies);
    assert_eq!(json!(groups), e["groups"]);
    assert_eq!(copies.len(), 2);
    assert_eq!(copies[0].save()["data"]["tasks"][1]["text"], "Второе");
}

#[test]
fn task_lists_stay_separate_and_multiplicity_is_preserved() {
    let tmp = tempfile::tempdir().unwrap();
    let root = tmp.path();
    let path = layout(
        root,
        json!({"widgets":[{"id":"a","widgetKind":"Todo"},{"id":"b","widgetKind":"todo"}],
        "widgetGroups":[{"memberIds":["b","a"],"activeMemberId":"a","isCollapsed":true,"x":123}]}),
    );
    for id in ["a", "b"] {
        write(
            root,
            &format!("widgets/{id}/todo.json"),
            json!({"version":4,"items":[{"text":id},{"text":id}]}),
        );
    }
    let current = Layout {
        extras: json!({"instances":[{"id":1,"pin":{"tool":"Tasks","x":0,"y":0,"w":400,"h":300,"collapsed":false},
       "shown":true,"data":{"tasks":[{"text":"Старая"}]}}]}),
        ..Layout::default()
    };
    let v = mixed::preview(&path, &current)
        .unwrap()
        .confirm(&current)
        .unwrap();
    let e = &v.extras;
    assert_eq!(e["instances"][0], current.extras["instances"][0]);
    assert_eq!(
        e["instances"][1]["data"]["tasks"].as_array().unwrap().len(),
        2
    );
    assert_eq!(e["instances"][1]["data"]["tasks"][0]["text"], "b");
    assert_eq!(e["instances"][2]["data"]["tasks"][0]["text"], "a");
    assert_eq!(e["instances"][1]["pin"]["collapsed"], true);
    assert_eq!(e["groups"][0]["host"], json!({"Instance":2}));
    assert_eq!(e["groups"][0]["current"], json!({"Instance":3}));
}

#[test]
fn untrusted_widgets_never_grant_permissions_or_read_path_overrides() {
    let tmp = tempfile::tempdir().unwrap();
    let root = tmp.path();
    let file = layout(
        root,
        json!({"widgets":[
        {"id":"c","widgetKind":"Custom","name":"Сценарий","script":"SECRET","permissions":["SECRET"]},
        {"id":"p","widgetKind":"Clipboard","name":"Буфер"},{"id":"gone","widgetKind":"Todo","name":"Удалённый"},
        {"id":"disabled","widgetKind":"Todo","name":"Отключённый","isDisabled":true},
        {"id":"f","widgetKind":"Future","name":"Будущий","mappedFolderPath":root},
        {"id":"..","widgetKind":"Todo","name":"Переход"},
        {"id":"bad","widgetKind":"File","mappedFolderPath":r"\\server\share"},
        {"id":"ads","widgetKind":"File","mappedFolderPath":r"D:\foo:stream"},
        {"id":"escape","mappedFolderPath":r"D:\foo\..\bar"},
        {"id":"device","mappedFolderPath":r"\\?\D:\foo"},
        {"id":"reserved","mappedFolderPath":r"D:\foo\CON.txt"}],
        "deletedWidgetIds":["GONE"]}),
    );
    write(root, "todo.json", json!({"items":[{"text":"SECRET"}]}));
    let local = Layout::default();
    let preview = mixed::preview(&file, &local).unwrap();
    assert!(!preview.can_apply);
    for name in [
        "Сценарий",
        "Буфер",
        "Удалённый",
        "Отключённый",
        "Будущий",
        "Переход",
    ] {
        assert!(preview.report.contains(name));
    }
    assert!(preview.confirm(&local).is_err());
    assert!(local.panels.is_empty());
}

#[test]
fn strict_envelope_missing_and_broken_stores_are_visible_before_confirmation() {
    let tmp = tempfile::tempdir().unwrap();
    let root = tmp.path();
    let local = Layout::default();
    for bad in [
        json!({"schemaVersion":99,"layout":{"widgets":[]}}),
        json!({"schemaVersion":3,"widgets":[]}),
        json!({"layout":{"widgets":"ошибка"}}),
        json!({"layout":{"widgets":[],"deletedWidgetIds":false}}),
    ] {
        let f = write(root, "widget-layout.json", bad);
        assert!(mixed::preview(&f, &local).is_err());
    }
    let path = layout(
        root,
        json!({"widgets":[{"id":"a","widgetKind":"Todo","name":"Нет файла"},
        {"id":"b","widgetKind":"Todo","name":"Сломанный"},{"id":"c","widgetKind":"Todo","name":"Будущая версия"},
        {"id":"d","widgetKind":"Glance","name":"Часы"}]}),
    );
    fs::create_dir_all(root.join("widgets/b")).unwrap();
    fs::write(root.join("widgets/b/todo.json"), "{").unwrap();
    write(
        root,
        "widgets/c/todo.json",
        json!({"version":99,"items":[]}),
    );
    write(
        root,
        "glance/glance.json",
        json!({"version":9,"showCalendar":true,"layout":"Centered"}),
    );
    let preview = mixed::preview(&path, &local).unwrap();
    for reason in ["Нет файла", "Сломанный", "Будущая версия", "JSON", "Часы"]
    {
        assert!(preview.report.contains(reason), "{}", preview.report);
    }
    let result = preview.confirm(&local).unwrap();
    assert!(
        result.extras["instances"]
            .as_array()
            .unwrap()
            .iter()
            .any(|w| w["data"]["prefs"]["face"] == "MonthCalendar")
    );
}

#[test]
fn ids_are_consumed_once_and_hidden_panels_remain_hidden() {
    let tmp = tempfile::tempdir().unwrap();
    let root = tmp.path();
    let file = layout(
        root,
        json!({"widgets":[{"id":"a","mappedFolderPath":root},{"id":"b","mappedFolderPath":root},
        {"id":"A","mappedFolderPath":root},{"id":"q","widgetKind":"Weather","isVisible":false}],
        "widgetGroups":[{"memberIds":["a","a","missing","b"],"activeMemberId":"b","isVisible":false},{"memberIds":["a"]}]}),
    );
    let local = Layout::default();
    let preview = mixed::preview(&file, &local).unwrap();
    assert!(preview.report.to_lowercase().contains("повтор"));
    let merged = preview.confirm(&local).unwrap();
    assert_eq!(merged.panels.len(), 1);
    assert_eq!(
        (
            merged.panels[0].active,
            merged.panels[0].tabs.len(),
            merged.panels[0].visible
        ),
        (1, 2, false)
    );
    assert_eq!(merged.extras["instances"][0]["shown"], false);
    assert!(merged.extras["instances"][0]["data"].is_null());
}

#[test]
fn existing_notes_owner_and_limits_never_get_replaced() {
    let tmp = tempfile::tempdir().unwrap();
    let root = tmp.path();
    let mut widgets = vec![json!({"id":"qq","widgetKind":"QuickCapture","x":50})];
    widgets.extend((1..=25).map(|id| json!({"id":format!("w{id}"),"widgetKind":"Weather"})));
    let file = layout(root, json!({"widgets":widgets}));
    write(
        root,
        "quick-capture/quick-capture.json",
        json!({"items":[{"body":"Текст"}]}),
    );
    let local = Layout {
        extras: json!({"pins":[{"tool":"Notes","x":8,"y":0,"w":420,"h":300,"collapsed":false}]}),
        ..Default::default()
    };
    let preview = mixed::preview(&file, &local).unwrap();
    assert!(preview.report.contains("24"));
    let merged = preview.confirm(&local).unwrap();
    assert_eq!(merged.extras["pins"], local.extras["pins"]);
    assert_eq!(merged.extras["instances"].as_array().unwrap().len(), 24);
    assert_eq!(merged.extras["notes"][0]["body"], "Текст");
}

#[test]
fn approval_does_not_reopen_inputs_or_overwrite_intervening_changes() {
    let tmp = tempfile::tempdir().unwrap();
    let root = tmp.path();
    let file = layout(root, json!({"widgets":[{"id":"t","widgetKind":"Todo"}]}));
    let input = write(
        root,
        "widgets/t/todo.json",
        json!({"items":[{"text":"Снимок"}]}),
    );
    let mut local = Layout::default();
    let preview = mixed::preview(&file, &local).unwrap();
    fs::write(input, "invalid").unwrap();
    local.extras["tasks"] = json!([{"text":"Изменено позже"}]);
    let merged = preview.confirm(&local).unwrap();
    assert_eq!(merged.extras["tasks"], local.extras["tasks"]);
    assert_eq!(
        merged.extras["instances"][0]["data"]["tasks"][0]["text"],
        "Снимок"
    );
}

#[test]
fn daily_boundary_and_timestamps_are_kept_but_no_external_actions() {
    let d = "2026-11-12T14:30:00+03:00";
    let t=task(&json!({"text":"Событие","isCompleted":true,"dueDate":d,"createdAt":d,"completedAt":d,
        "recurrence":{"mode":"daily","intervalDays":3,"dayStartHour":7},"externalId":"SECRET","deviceId":"SECRET"}),4).unwrap().unwrap();
    assert_eq!(t["created_at"], d);
    assert_eq!(t["completed_at"], d);
    assert_eq!(t["day_start_hour"], 7);
    assert!(!t.to_string().contains("SECRET"));
}

#[test]
fn expired_approval_cannot_steal_existing_window_or_repeat_notes() {
    let tmp = tempfile::tempdir().unwrap();
    let root = tmp.path();
    let f = layout(
        root,
        json!({"widgets":[{"id":"g","widgetKind":9},{"id":"n","widgetKind":1}]}),
    );
    write(
        root,
        "quick-capture/quick-capture.json",
        json!({"items":[{"body":"План"}]}),
    );
    let mut current = Layout::default();
    let first = mixed::preview(&f, &current).unwrap();
    let second = mixed::preview(&f, &current).unwrap();
    current = first.confirm(&current).unwrap();
    assert!(second.confirm(&current).is_err());
    let repeated = mixed::preview(&f, &current).unwrap();
    assert!(repeated.report.contains("совпад"));
    assert_eq!(
        repeated.confirm(&current).unwrap().extras["notes"]
            .as_array()
            .unwrap()
            .len(),
        1
    );
}

#[test]
fn hostile_metadata_and_duplicate_references_cannot_hide_losses() {
    let tmp = tempfile::tempdir().unwrap();
    let root = tmp.path();
    let path = layout(
        root,
        json!({"widgets":[{"id":"t","widgetKind":"Todo","name":"Работа\nПодмена"},
        {"id":"m","widgetKind":"Music"},{"id":"x","widgetKind":6},{"id":"c","widgetKind":11}],
        "widgetTopologyLayouts":{"a":{"hidden":"SECRET"}}}),
    );
    write(
        root,
        "widgets/t/todo.json",
        json!({"items":[{"text":"План","reminderOffsetMinutes":10,
        "dueDate":"2026-11-12T14:30:00+03:00","attachments":[{"filePath":"SECRET"}],"mcp":{"consent":"SECRET"}},
        {"text":"Повреждение","dueDate":"invalid"},{"text":"SECRET","isDeleted":true}]}),
    );
    let current = Layout::default();
    let p = mixed::preview(&path, &current).unwrap();
    assert!(!p.report.contains("\nПодмена"));
    assert!(!p.report.contains("SECRET"));
    assert!(p.report.contains("дат") && p.report.contains("напомин"));
    let value = p.confirm(&current).unwrap();
    let task = &value.extras["instances"][0]["data"]["tasks"][0];
    assert!(task["reminder"].is_null());
    assert!(task["files"].as_array().unwrap().is_empty());
    assert!(!value.extras.to_string().contains("SECRET"));
}

#[test]
fn numeric_appearance_and_case_insensitive_feature_switches() {
    assert_eq!(
        note(&json!({"appearancePreset":5,"body":"Верно"})).unwrap()["appearance"],
        "mint"
    );
    let tmp = tempfile::tempdir().unwrap();
    let root = tmp.path();
    let file = layout(
        root,
        json!({"widgets":[{"id":"n","widgetKind":1},{"id":"t","widgetKind":"Todo"},
        {"id":"f","widgetKind":"file","mappedFolderPath":root}],
        "featureWidgetEnabledStates":{"quickcapture":false,"TODO":false,"File":false}}),
    );
    write(
        root,
        "widgets/t/todo.json",
        json!({"items":[{"text":"Исключено"}]}),
    );
    write(
        root,
        "quick-capture/quick-capture.json",
        json!({"items":[{"body":"Исключено"}]}),
    );
    let local = Layout::default();
    let v = mixed::preview(&file, &local)
        .unwrap()
        .confirm(&local)
        .unwrap();
    assert_eq!(v.panels.len(), 1);
    assert!(!v.extras.to_string().contains("Исключено"));
}

#[test]
fn inaccessible_approved_folder_does_not_leave_a_partial_journal() {
    let tmp = tempfile::tempdir().unwrap();
    let root = tmp.path();
    let f = layout(
        root,
        json!({"widgets":[{"id":"bad","mappedFolderPath":root.join("Нету")},{"id":"a","widgetKind":3}]}),
    );
    write(
        root,
        "widgets/a/todo.json",
        json!({"items":[{"text":"Данные"}]}),
    );
    let local = Layout::default();
    let preview = mixed::preview(&f, &local).unwrap();
    assert!(preview.report.contains("Нету"));
    assert!(preview.confirm(&local).unwrap_err().contains("Нету"));
    assert!(local.panels.is_empty() && local.extras["tasks"].is_null());
}

#[test]
fn malformed_and_hidden_groups_do_not_promote_hidden_children() {
    let tmp = tempfile::tempdir().unwrap();
    let root = tmp.path();
    let f = layout(
        root,
        json!({"widgets":[{"id":"private","widgetKind":"Todo"},
        {"id":"bad","mappedFolderPath":format!("{}\\x\u{202e}abc",root.display())}],
        "widgetGroups":[{"memberIds":["private","bad"],"isVisible":false}]}),
    );
    let local = Layout::default();
    let merged = mixed::preview(&f, &local).unwrap().confirm(&local).unwrap();
    assert!(merged.panels.is_empty());
    assert_eq!(merged.extras["instances"][0]["shown"], false);
}

#[test]
fn preview_rejects_changed_journal_if_it_would_reintroduce_a_note() {
    let tmp = tempfile::tempdir().unwrap();
    let root = tmp.path();
    let f = layout(
        root,
        json!({"widgets":[{"id":"n","widgetKind":1,"isVisible":false}]}),
    );
    write(
        root,
        "quick-capture/quick-capture.json",
        json!({"items":[{"body":"Книга"}]}),
    );
    let mut local = Layout::default();
    let p = mixed::preview(&f, &local).unwrap();
    local.extras["notes"] = json!(["Книга"]);
    assert!(p.confirm(&local).is_err());
}

#[test]
fn bad_source_shape_and_reserved_sidecar_ids_never_enter_the_profile() {
    let tmp = tempfile::tempdir().unwrap();
    let root = tmp.path();
    let f = layout(
        root,
        json!({"widgets":[{"id":"NUL.json","widgetKind":"Glance"},
        {"id":"..\\data","widgetKind":"Todo"},{"id":"c","widgetKind":"Clipboard"}]}),
    );
    let local = Layout::default();
    assert!(!mixed::preview(&f, &local).unwrap().can_apply);
    let malformed = Layout {
        extras: json!({"notes":"повреждение"}),
        ..Default::default()
    };
    assert!(mixed::preview(&f, &malformed).is_err());
}

#[test]
fn manual_order_accepts_simple_file_names_only_under_the_mapped_folder() {
    let tmp = tempfile::tempdir().unwrap();
    let root = tmp.path();
    let f = layout(
        root,
        json!({"widgets":[{"id":"folder","mappedFolderPath":root,
       "sortMode":4,"items":[{"path":"two","sortOrder":2},{"path":"one","sortOrder":1},
       {"path":"../escape"},{"path":"bad:stream"},{"path":"LPT1"},{"path":"subdir/file"}]}]}),
    );
    let local = Layout::default();
    let p = mixed::preview(&f, &local).unwrap();
    let v = p.confirm(&local).unwrap();
    assert_eq!(
        v.panels[0].tabs[0].order,
        [root.join("one"), root.join("two")]
    );
}

#[test]
fn singleton_search_uses_only_local_preferences_and_inactive_state_is_defensive() {
    let tmp = tempfile::tempdir().unwrap();
    let root = tmp.path();
    let f = layout(
        root,
        json!({"widgets":[{"id":"a","widgetKind":"Glance","isVisible":"false"},
        {"id":"s","widgetKind":7,"metadata":{"url":"SECRET","grant":"SECRET"}},
        {"id":"q","widgetKind":1,"isVisible":false}],
        "widgetGroups":[{"memberIds":["s","a"],"activeMemberId":"a","isVisible":null}]}),
    );
    let local = Layout {
        extras: json!({"options":{"discover":{"engine":1}}}),
        ..Default::default()
    };
    let p = mixed::preview(&f, &local).unwrap();
    let v = p.confirm(&local).unwrap();
    assert!(v.extras["pins"].is_null());
    assert_eq!(v.extras["instances"][0]["shown"], false);
    assert_eq!(v.extras["options"], local.extras["options"]);
    assert!(!v.extras.to_string().contains("SECRET"));
}

#[test]
fn oversized_panels_or_too_many_references_do_not_truncate_the_live_layout() {
    let tmp = tempfile::tempdir().unwrap();
    let root = tmp.path();
    let local = Layout::default();
    let widgets = (0..257)
        .map(|i| json!({"id":i.to_string(),"mappedFolderPath":root}))
        .collect::<Vec<_>>();
    let f = layout(root, json!({"widgets":widgets}));
    let p = mixed::preview(&f, &local).unwrap();
    assert!(!p.can_apply && p.report.contains("256"));
    assert!(p.confirm(&local).is_err());
    let f = layout(
        root,
        json!({"widgets":[],"widgetGroups":[{"memberIds":vec!["x";8193]}]}),
    );
    assert!(mixed::preview(&f, &local).is_err());
    assert!(local.panels.is_empty());
}

#[test]
fn notes_only_without_a_folder_use_the_layout_scoped_store_and_preserve_manual_pins() {
    let tmp = tempfile::tempdir().unwrap();
    let root = tmp.path();
    let f = layout(
        root,
        json!({"widgets":[{"id":"n","widgetKind":"QuickCapture","isVisible":false}]}),
    );
    write(
        root,
        "quick-capture/quick-capture.json",
        json!({"version":4,"items":[{"title":"Заголовок","body":"- строка","appearancePreset":"Rose"},
        {"body":"SECRET","sourceKind":"1"},{"body":"SECRET","isDeleted":true},{"body":"SECRET","sourceKind":"Future"}],
        "recentItems":[{"body":"SECRET"}]}),
    );
    write(
        root,
        "widgets/other/todo.json",
        json!({"version":4,"items":[{"text":"SECRET"}]}),
    );
    let local = Layout::default();
    let v = mixed::preview(&f, &local).unwrap().confirm(&local).unwrap();
    assert_eq!(v.extras["notes"][0]["body"], "# Заголовок\n\n- строка");
    assert_eq!(v.extras["notes"][0]["appearance"], "rose");
    assert!(!v.extras.to_string().contains("SECRET"));
    assert!(v.panels.is_empty() && v.extras["pins"].is_null());
    let next = mixed::preview(&f, &v).unwrap();
    assert!(!next.can_apply && next.report.contains("совпад"));
}

#[test]
fn report_distinguishes_unnamed_lists_and_reports_omitted_fields() {
    let tmp = tempfile::tempdir().unwrap();
    let root = tmp.path();
    let f = layout(
        root,
        json!({"widgets":[{"id":"a","widgetKind":"Todo"},{"id":"b","widgetKind":3}]}),
    );
    write(
        root,
        "widgets/b/todo.json",
        json!({"items":[{"text":"Пункт","steps":[{"text":"Верно"},{"text":" "}],
        "recurrence":{"mode":"unknown"},"dueDate":"2027-01-01T07:25:00+03:00"}]}),
    );
    let p = mixed::preview(&f, &Layout::default()).unwrap();
    assert!(
        p.report.contains("№1") && p.report.contains("№2"),
        "{}",
        p.report
    );
    assert!(p.report.contains("шаг") && p.report.contains("повтор"));
    assert!(!p.report.contains("Пункт"));
}

#[test]
fn activation_never_reuses_local_panel_or_moves_a_local_pin() {
    use crate::model::{Panel, Tab};
    let tmp = tempfile::tempdir().unwrap();
    let root = tmp.path();
    let f = layout(
        root,
        json!({"widgets":[{"id":"a","widgetKind":"Search","metadata":{"browser":"SECRET"}},
        {"id":"b","mappedFolderPath":root}],
        "widgetGroups":[{"memberIds":["a","b"],"activeMemberId":"b"}]}),
    );
    let panel = Panel::new(Tab::new(root.to_path_buf()));
    let local = Layout {
        panels: vec![panel],
        extras: json!({"options":{"discover":{"remember":false}}}),
        ..Default::default()
    };
    let result = mixed::preview(&f, &local).unwrap().confirm(&local).unwrap();
    assert_eq!(json!(result.panels[0]), json!(local.panels[0]));
    assert_eq!(
        result.extras["groups"][0]["host"],
        json!({"Panel":result.panels[1].id})
    );
    assert!(result.extras["groups"][0]["current"].is_null());
    assert_eq!(result.extras["pins"][0]["tool"], "Search");
    assert_eq!(result.extras["options"], local.extras["options"]);
    assert!(!result.extras.to_string().contains("SECRET"));
}
