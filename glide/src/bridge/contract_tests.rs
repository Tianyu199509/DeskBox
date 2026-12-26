//! Public contracts adapted from DeskBox 1.6.5 DeskBoxAgentCliEntry.cs (GPL-3.0-only).
use super::*;
fn get(name: &str, args: Value) -> Result<Value, String> {
    let temp = tempfile::tempdir().unwrap();
    let text = call(temp.path(), &json!({"name":name,"arguments":args}))?;
    assert_eq!(std::fs::read_dir(temp.path()).unwrap().count(), 0);
    serde_json::from_str(&text).map_err(|e| e.to_string())
}
const SPEC: &str = "deskbox_get_widget_spec";
const CAP: &str = "glide_get_capability_spec";
#[test]
fn distinct_studio_entries_load_from_cli_and_tool() {
    let spec = get(SPEC, json!({"detail":"full"})).unwrap();
    let rows = spec["templates"].as_array().unwrap();
    assert_eq!(rows.len(), 23 + 14 + 1);
    let mut ids = std::collections::BTreeSet::new();
    for row in rows {
        let id = row["id"].as_str().unwrap();
        assert!(ids.insert(id));
        let doc = studio::specification(Some(id)).unwrap();
        studio::validate(&doc).unwrap();
        assert_eq!(serde_json::from_str::<Value>(&doc).unwrap()["id"], id);
    }
}
#[test]
fn compact_and_full_keep_existing_clients_working() {
    let legacy = get(SPEC, json!({})).unwrap();
    let compact = get(SPEC, json!({"detail":"compact"})).unwrap();
    let full = get(
        "glide_get_widget_spec",
        json!({"detail":"full","includeSchema":true}),
    )
    .unwrap();
    assert!(legacy.get("example").is_some());
    assert!(compact.get("schema").is_none());
    assert!(compact.to_string().len() < full.to_string().len());
    assert_eq!(full["schema"], studio::schema());
    assert_eq!(full["capabilities"], studio::capabilities(&Value::Null));
    assert_eq!(
        get(SPEC, json!({"detail":"compact","includeSchema":true})).unwrap()["schema"],
        studio::schema()
    );
}
#[test]
fn designs_and_components_are_working_manifests() {
    for mode in ["composition", "design"] {
        let info = get(SPEC, json!({"detail":mode})).unwrap();
        let example = info["example"].to_string();
        studio::validate(&example).unwrap();
        let report = studio::exercise_options(&example, &info).unwrap();
        assert_eq!(
            serde_json::from_str::<Value>(&report).unwrap()["behaviorVerified"],
            true
        );
    }
}
#[test]
fn local_catalog_does_not_read_live_widgets() {
    let entries = get(SPEC, json!({"detail":"market","query":"ПоГоДа"})).unwrap();
    assert!(
        entries["templates"]
            .as_array()
            .unwrap()
            .iter()
            .any(|r| r["id"] == "glide.forecast")
    );
    let doc = get(SPEC, json!({"templateId":"glide.gallery.world-clock"})).unwrap();
    assert_eq!(doc["id"], "glide.gallery.world-clock");
    assert!(doc["script"]["inline"].is_string());
    assert_eq!(
        get(SPEC, json!({"detail":"market","templateId":doc["id"]})).unwrap(),
        doc
    );
    assert!(get(SPEC, json!({"detail":"market","widgetId":"live"})).is_err());
}
#[test]
fn filtered_contracts_include_dependencies_and_token_matches() {
    let c = get(CAP, json!({"capabilityId":"calendar-grid"})).unwrap();
    let names = c["matches"]
        .as_array()
        .unwrap()
        .iter()
        .map(|x| x["name"].as_str().unwrap())
        .collect::<std::collections::BTreeSet<_>>();
    assert_eq!(
        names,
        std::collections::BTreeSet::from(["calendar", "CalendarGrid"])
    );
    let q = get(CAP, json!({"query":"$sys.cpu.percent"})).unwrap();
    assert!(
        q["matches"]
            .as_array()
            .unwrap()
            .iter()
            .any(|e| e["name"] == "systemMetrics")
    );
    assert!(get(CAP, json!({"capabilityId":"not-implemented"})).is_err());
    let all = get(CAP, json!({"includeFullReference":true})).unwrap();
    assert_eq!(all["schema"], studio::schema());
    assert!(all["matches"].as_array().unwrap().len() > 60);
}
#[test]
fn fields_advertised_and_malformed_requests_rejected() {
    let tools = catalog();
    let fields = |name: &str| {
        &tools["tools"]
            .as_array()
            .unwrap()
            .iter()
            .find(|t| t["name"] == name)
            .unwrap()["inputSchema"]["properties"]
    };
    assert!(
        fields("glide_get_widget_spec")["detail"]["enum"]
            .as_array()
            .unwrap()
            .contains(&json!("market"))
    );
    let ids = fields(CAP)["capabilityId"]["enum"].as_array().unwrap();
    assert!(ids.contains(&json!("calendar-grid")));
    for id in ids {
        let cap = get(CAP, json!({"capabilityId":id})).unwrap();
        assert!(!cap["matches"].as_array().unwrap().is_empty(), "{id}");
    }
    for args in [
        json!({"detail":"unknown"}),
        json!({"includeSchema":0}),
        json!({"detail":"plan","request":" "}),
        json!({"detail":"full","templateId":"glide.counter"}),
        json!({"detail":"market","query":"x","templateId":"glide.counter"}),
    ] {
        assert!(get(SPEC, args.clone()).is_err(), "{args}");
    }
}
#[test]
fn local_plan_has_real_templates_and_size() {
    let reply=get(SPEC,json!({"detail":"plan","request":"Покажи погоду утром","width":380,"height":260,"editing":true})).unwrap();
    assert_eq!(reply["templateId"], "glide.forecast");
    assert_eq!(reply["width"], 380);
    assert_eq!(reply["height"], 260);
    assert_eq!(reply["editing"], true);
    assert_eq!(reply["autoCommit"], false);
}

#[test]
fn timer_and_clock_in_plans_have_distinct_templates() {
    for (request, id) in [
        ("Timer for work", "glide.timer"),
        ("Таймер на час", "glide.timer"),
        ("World clock", "glide.clock.world"),
        ("Мировые часы", "glide.clock.world"),
        ("Time in my city", "glide.clock"),
    ] {
        assert_eq!(
            get(SPEC, json!({"detail":"plan","request":request})).unwrap()["templateId"],
            id
        );
    }
}
#[test]
fn narrow_query_also_returns_required_entries() {
    let result = get(CAP, json!({"query":"CalendarGrid"})).unwrap();
    let names = result["matches"]
        .as_array()
        .unwrap()
        .iter()
        .map(|row| row["name"].as_str().unwrap())
        .collect::<std::collections::BTreeSet<_>>();
    assert_eq!(
        names,
        std::collections::BTreeSet::from(["calendar", "CalendarGrid"])
    );
}
#[test]
fn market_returns_only_requested_category() {
    for (category, count) in [("basic", 23), ("gallery", 14), ("script", 1)] {
        let r = get(SPEC, json!({"detail":"market","category":category})).unwrap();
        let rows = r["templates"].as_array().unwrap();
        assert_eq!(rows.len(), count);
        assert!(rows.iter().all(|t| t["category"] == category));
    }
}

#[test]
fn plan_request_limit_uses_unicode_characters() {
    for s in ["я".repeat(4096), "🌐".repeat(4096)] {
        assert!(get(SPEC, json!({"detail":"plan","request":s})).is_ok());
        assert!(get(SPEC, json!({"detail":"plan","request":format!("{s}ё")})).is_err());
    }
}
