//! Downgrade scenarios on wholly synthetic layouts and local snapshots.
use super::*;
use serde_json::json;

fn stamped(marker: &str, version: Value) -> Vec<u8> {
    let mut profile = serde_json::to_value(Layout::default()).unwrap();
    profile[marker] = version;
    profile["unknownFutureField"] = json!({"keep":[1,2,"Новая раскладка"]});
    serde_json::to_vec_pretty(&profile).unwrap()
}

#[test]
fn future_primary_never_uses_an_older_backup_or_accepts_an_exit_save() {
    let temp = tempfile::tempdir().unwrap();
    let file = temp.path().join("layout.json");
    let backup = file.with_added_extension("bak");
    let old = serde_json::to_vec(&Layout::default()).unwrap();
    fs::write(&backup, &old).unwrap();
    for future in [
        stamped("schemaVersion", json!(99)),
        stamped("version", json!(99)),
        [
            b"\xef\xbb\xbf".as_slice(),
            &stamped("schemaVersion", json!(99)),
        ]
        .concat(),
        br#"{"schemaVersion":99,"nextFormat":true}"#.to_vec(),
        br#"{"schemaVersion":99,"schemaVersion":1,"panels":[]}"#.to_vec(),
        br#"{"schema\u0056ersion":99,"layout":null}"#.to_vec(),
    ] {
        fs::write(&file, &future).unwrap();
        let (_, message, writable) = crate::initial(&file, true);
        assert!(!writable, "future profile must not start writable");
        assert!(message.contains("99"), "{message}");
        assert!(decode(&future).is_err());
        assert!(load(&file).is_err());
        let changed = Layout {
            dark: false,
            ..Default::default()
        };
        assert!(save(&file, &changed).unwrap_err().contains("99"));
        assert_eq!(fs::read(&file).unwrap(), future);
        assert_eq!(fs::read(&backup).unwrap(), old);
        assert!(!temp.path().join("recovery").exists());
    }
}

#[test]
fn future_external_change_after_open_is_protected_on_every_save() {
    let temp = tempfile::tempdir().unwrap();
    let file = temp.path().join("layout.json");
    save(&file, &Layout::default()).unwrap();
    let mut edit = load(&file).unwrap();
    edit.icon_size = 54.;
    let future = stamped("schemaVersion", json!(99));
    fs::write(&file, &future).unwrap();
    for _ in 0..2 {
        assert!(save(&file, &edit).is_err());
        assert_eq!(fs::read(&file).unwrap(), future);
        assert!(!file.with_added_extension("bak").exists());
    }
}

#[test]
fn future_backup_cannot_be_rotated_over_or_replaced_after_bad_primary() {
    for raw in [
        Some(serde_json::to_vec(&Layout::default()).unwrap()),
        Some(b"{bad".to_vec()),
        None,
    ] {
        let temp = tempfile::tempdir().unwrap();
        let file = temp.path().join("layout.json");
        let backup = file.with_added_extension("bak");
        let future = stamped("schemaVersion", json!(99));
        fs::write(&backup, &future).unwrap();
        if let Some(data) = &raw {
            fs::write(&file, data).unwrap();
        }
        if raw.as_ref().is_none_or(|d| d == b"{bad") {
            assert!(load(&file).is_err());
        }
        let changed = Layout {
            dark: false,
            ..Default::default()
        };
        assert!(save(&file, &changed).unwrap_err().contains("99"));
        assert_eq!(fs::read(&file).ok(), raw);
        assert_eq!(fs::read(&backup).unwrap(), future);
        assert!(!temp.path().join("recovery").exists());
    }
}

#[test]
fn automatic_copy_cannot_publish_stale_backup_of_a_newer_profile() {
    for future in [
        stamped("schemaVersion", json!(99)),
        br#"{"schemaVersion":99,"newLayout":[]}"#.to_vec(),
    ] {
        let temp = tempfile::tempdir().unwrap();
        let file = temp.path().join("layout.json");
        let backup = file.with_added_extension("bak");
        let old = serde_json::to_vec(&Layout::default()).unwrap();
        fs::write(&backup, &old).unwrap();
        fs::write(&file, &future).unwrap();
        let mut automatic = crate::backup::Backup::default();
        automatic.schedule(&file);
        assert!(!temp.path().join("snapshots").exists());
        assert_eq!(fs::read(&file).unwrap(), future);
        assert_eq!(fs::read(&backup).unwrap(), old);
    }
}

#[test]
fn schema_guard_only_checks_top_level_and_keeps_legacy_snapshot_bytes() {
    let tmp = tempfile::tempdir().unwrap();
    let file = tmp.path().join("layout.json");
    let l = Layout {
        extras: json!({"version":99,"schemaVersion":99,"notes":["schemaVersion: 99"]}),
        ..Default::default()
    };
    save(&file, &l).unwrap();
    assert_eq!(
        fs::read(&file).unwrap(),
        serde_json::to_vec_pretty(&l).unwrap()
    );
    assert_eq!(load(&file).unwrap().extras, l.extras);
    for v in [0, 1] {
        assert!(decode(&stamped("schemaVersion", json!(v))).is_ok());
    }
    for v in [
        json!("99"),
        json!(null),
        json!(99.5),
        json!(-1),
        json!({"v":99}),
    ] {
        assert!(decode(&stamped("schemaVersion", v)).is_err());
    }
}
