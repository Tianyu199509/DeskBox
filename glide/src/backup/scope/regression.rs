use super::*;
fn data(v: Value) -> Layout {
    Layout {
        extras: v,
        ..Default::default()
    }
}
#[test]
fn cloud_uses_only_journal_fields_and_cannot_inject_hidden_metadata() {
    let raw = data(json!({
      "tasks":[{"text":"Текст задачи","steps":[[false,"Шаг"]],"notes":"Описание","owner":{"path":"PRIVATE"},"secret":"PRIVATE",
                "mcp":{"id":"PRIVATE"},"files":["PRIVATE"],"external_source":"PRIVATE","external_id":"PRIVATE"}],
      "notes":[{"body":"Заметка","pinned":true,"files":["PRIVATE"],"future":[{"path":"PRIVATE"}],"apiKey":"PRIVATE","mirror_id":"PRIVATE"},"Обычная запись"],
      "studio":{"active":0,"library":[],"server":"PRIVATE"},
      "glideCloud":{"tasks":true,"notes":true}
    }));
    let scope = Scope {
        tasks: true,
        notes: true,
        widgets: true,
        ..Scope::default()
    };
    let bytes = scope.encode(&raw).unwrap();
    assert!(!std::str::from_utf8(&bytes).unwrap().contains("PRIVATE"));
    let restored = Restore::remote(raw)
        .unwrap()
        .prepare(&Layout::default())
        .unwrap()
        .0;
    assert!(!restored.extras.to_string().contains("PRIVATE"));
    assert_eq!(restored.extras["tasks"][0]["steps"][0][1], "Шаг");
    assert_eq!(restored.extras["notes"][0]["body"], "Заметка");
    assert_eq!(restored.extras["notes"][0]["pinned"], true);
    assert_eq!(restored.extras["notes"][1], "Обычная запись");
}
#[test]
fn empty_remote_sections_never_erase_local_entries_or_legacy_style() {
    let local = data(
        json!({"tasks":[{"text":"Местная"}],"notes":["Местная"],"studio":{"library":[{"instance":"local"}]}}),
    );
    let src = Layout {
        dark: false,
        icon_size: 65.,
        ..data(json!({"tasks":[],"notes":["Пришло"],"studio":{"library":[]}}))
    };
    let mut plan = Restore::remote(src).unwrap();
    plan.merge = false;
    let final_data = plan.prepare(&local).unwrap().0;
    assert_eq!(final_data.extras["tasks"], local.extras["tasks"]);
    assert_eq!(final_data.extras["studio"], local.extras["studio"]);
    assert_eq!(final_data.extras["notes"], json!(["Пришло"]));
    assert_eq!(
        (final_data.dark, final_data.icon_size),
        (local.dark, local.icon_size)
    );
    assert!(Restore::remote(data(json!({"tasks":[],"glideCloud":{"tasks":true}}))).is_err());
    assert!(Restore::remote(data(json!({"notes":[],"studio":{"library":[]}}))).is_err());
}
#[test]
fn merge_keeps_local_unknowns_and_deduplicates_cloud_shaped_notes() {
    let local = data(
        json!({"tasks":[{"text":"Первая","mcp":{"x":2},"privateExtra":true,"files":["локально"]}],
        "notes":[{"body":"Короткая","files":["только на ПК"]}],"selected":0,"manual_task_order":true,
        "instances":[{"value":1}],"untouched":{"any":"да"}}),
    );
    let incoming = data(json!({"tasks":[{"text":"Первая"}],"notes":["Короткая"]}));
    let merged = Restore::remote(incoming)
        .unwrap()
        .prepare(&local)
        .unwrap()
        .0;
    assert_eq!(merged.extras, local.extras);
}
#[test]
fn partial_zip_includes_only_copied_rows_even_when_local_tokens_collide() {
    let local = data(
        json!({"tasks":[{"text":"Своя","files":["@glide-attachment/001-B.txt"]}],
      "notes":[{"body":"Своя","files":["@glide-attachment/000-A.txt","@glide-attachment/001-B.txt"]}],
      "instances":[{"data":{"tasks":[{"files":["@glide-attachment/002-C.txt"]}]}}]}),
    );
    let archive = data(
        json!({"tasks":[{"text":"Пришла","files":["@glide-attachment/001-B.txt"]}],
      "notes":[{"body":"Чужая","files":["@glide-attachment/000-A.txt"]}],
      "instances":[{"data":{"tasks":[{"files":["@glide-attachment/002-C.txt"]}]}}]}),
    );
    let mut plan = Restore::archive(
        archive,
        vec![
            ("000-A.txt".into(), vec![1]),
            ("001-B.txt".into(), vec![2]),
            ("002-C.txt".into(), vec![3]),
        ]
        .into(),
    );
    plan.full = false;
    plan.choice = Scope {
        tasks: true,
        ..Scope::default()
    };
    let (result, files) = plan.prepare(&local).unwrap();
    assert_eq!(files.len(), 1);
    assert_eq!(files.first().unwrap().0, "001-B.txt");
    assert_eq!(result.extras["tasks"][0], local.extras["tasks"][0]);
    assert_eq!(result.extras["notes"], local.extras["notes"]);
    assert_eq!(result.extras["instances"], local.extras["instances"]);
}
#[test]
fn viewed_selection_rejects_late_selected_edit_only() {
    let local = data(json!({"tasks":[{"text":"До"}],"notes":["Своё"]}));
    let view = || {
        let mut plan = Restore::remote(data(json!({"tasks":[{"text":"Из копии"}]}))).unwrap();
        plan.merge = false;
        let ctx = eframe::egui::Context::default();
        let result = ctx.run_ui(eframe::egui::RawInput::default(), |ui| {
            assert!(plan.ui(ui, &local));
        });
        result.drop_without_applying_deltas();
        plan
    };
    let mut changed = local.clone();
    changed.extras["tasks"][0]["text"] = "После".into();
    assert!(view().prepare(&changed).is_err());
    let mut other = local.clone();
    other.extras["notes"][0] = "После".into();
    let result = view().prepare(&other).unwrap().0;
    assert_eq!(result.extras["notes"], other.extras["notes"]);
}

#[test]
fn selecting_a_zip_rewrites_only_imported_occurrences_of_shared_filename() {
    let original = data(json!({
        "tasks":[{"text":"Сохранить","files":["@glide-attachment/000-X.txt"]}],
        "notes":[{"body":"Сохранить","files":["@glide-attachment/000-X.txt"]}],
        "instances":[{"data":{"notes":[{"files":["@glide-attachment/000-X.txt"]}]}}]
    }));
    for merge in [false, true] {
        let source =
            data(json!({"tasks":[{"text":"Добавить","files":["@glide-attachment/000-X.txt"]}]}));
        let mut plan = Restore::archive(source, vec![("000-X.txt".into(), vec![0])].into());
        plan.full = false;
        plan.merge = merge;
        let (mut result, files) = plan.prepare(&original).unwrap();
        let dir = std::path::Path::new("Макет");
        files.resolve(&mut result, dir);
        let incoming = usize::from(merge);
        assert_eq!(
            result.extras["tasks"][incoming]["files"][0],
            json!(dir.join("000-X.txt"))
        );
        if merge {
            assert_eq!(result.extras["tasks"][0], original.extras["tasks"][0]);
        }
        assert_eq!(result.extras["notes"], original.extras["notes"]);
        assert_eq!(result.extras["instances"], original.extras["instances"]);
    }
}
#[test]
fn explicit_local_replacement_can_restore_an_empty_section_and_keeps_local_extensions() {
    let local =
        data(json!({"tasks":[{"text":"Моя"}],"notes":[{"body":"Запись","privateExtra":2}]}));
    let mut plan = Restore::local(data(json!({"tasks":[],"notes":["Не брать"]})));
    plan.full = false;
    plan.choice = Scope {
        tasks: true,
        ..Scope::default()
    };
    plan.merge = false;
    let result = plan.prepare(&local).unwrap().0;
    assert_eq!(result.extras["tasks"], json!([]));
    assert_eq!(result.extras["notes"], local.extras["notes"]);
}
#[test]
fn invalid_remote_markers_and_entries_are_never_an_implicit_reset() {
    for v in [
        json!({"tasks":[],"glideCloud":{"invalid":true}}),
        json!({"tasks":[],"glideCloud":{"notes":true}}),
        json!({"tasks":[{}]}),
        json!({"notes":[{"future":"private"}]}),
        json!({"tasks":[{"text":{},"steps":[[true,{"key":"PRIVATE"}]]}]}),
    ] {
        let local = data(json!({"tasks":[{"text":"Сохранить"}],"notes":["Сохранить"]}));
        let draft = Restore::remote(data(v));
        if let Ok(mut draft) = draft {
            draft.merge = false;
            assert!(draft.prepare(&local).is_err());
        }
    }
}

#[test]
fn empty_cloud_upload_requires_content_or_an_explicit_style_selection() {
    let empty = data(json!({"tasks":[],"notes":[],"studio":{"library":[]}}));
    for scope in [
        Scope {
            tasks: true,
            ..Scope::default()
        },
        Scope {
            notes: true,
            ..Scope::default()
        },
        Scope {
            widgets: true,
            ..Scope::default()
        },
        Scope {
            tasks: true,
            notes: true,
            widgets: true,
            style: false,
        },
    ] {
        assert!(scope.encode(&empty).is_err(), "{scope:?}");
    }
    let style = Scope {
        tasks: true,
        style: true,
        ..Scope::default()
    };
    let uploaded = style.encode(&empty).unwrap();
    let plan = Restore::remote(crate::model::decode(&uploaded).unwrap()).unwrap();
    assert_eq!(
        plan.selective(),
        Some(Scope {
            style: true,
            ..Scope::default()
        })
    );
}

#[test]
fn reimport_never_equates_a_similar_local_name_to_a_zip_attachment_without_proof() {
    let local = data(
        json!({"tasks":[{"text":"Общая","files":["C:/Пример/attachments/restore-synthetic/000-Вложение.txt"]}]}),
    );
    let source =
        data(json!({"tasks":[{"text":"Общая","files":["@glide-attachment/000-Вложение.txt"]}]}));
    let mut plan = Restore::archive(
        source,
        vec![("000-Вложение.txt".into(), vec![9, 8, 7])].into(),
    );
    plan.full = false;
    let (working, files) = plan.prepare(&local).unwrap();
    assert_eq!(working.extras["tasks"].as_array().unwrap().len(), 2);
    assert_eq!(working.extras["tasks"][0], local.extras["tasks"][0]);
    assert_eq!(files.len(), 1);
}

#[test]
fn equal_text_and_unresolved_local_marker_are_not_verified_attachment_identity() {
    let original =
        data(json!({"notes":[{"body":"Запись","files":["@glide-attachment/000-A.txt"]}]}));
    let mut plan = Restore::archive(
        original.clone(),
        vec![("000-A.txt".into(), vec![3, 2, 1])].into(),
    );
    plan.full = false;
    let (mut result, files) = plan.prepare(&original).unwrap();
    assert_eq!(result.extras["notes"].as_array().unwrap().len(), 2);
    assert_eq!(files.len(), 1);
    let dir = std::path::Path::new("Макет");
    files.resolve(&mut result, dir);
    assert_eq!(result.extras["notes"][0], original.extras["notes"][0]);
    assert_eq!(
        result.extras["notes"][1]["files"][0],
        json!(dir.join("000-A.txt"))
    );
}
