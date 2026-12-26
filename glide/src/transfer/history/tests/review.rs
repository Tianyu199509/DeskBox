//! Independent fixtures for the WebDAV history review. No transport is opened.
use super::*;
use crate::model::Layout;
use serde_json::json;

fn copy_for(body: &[u8]) -> Row {
    let path = "/backups/My-20261227-040322.json";
    let mut row = history(&sample(), &xml(&entry(path, "&quot;version&quot;", "")))
        .unwrap()
        .remove(0);
    row.len = Some(body.len() as u64);
    row
}

fn fixture() -> Layout {
    Layout {
        extras: json!({"tasks":[{"text":"Проект"}],"notes":[],"studio":{"active":0,"library":[]}}),
        ..Default::default()
    }
}

#[test]
fn own_copy_with_an_empty_selected_domain_can_be_verified() {
    // A real upload can include a checked domain with zero rows. The
    // declared mask then contains only the domains that can be restored.
    for (notes, widgets) in [(true, false), (false, true), (true, true)] {
        let raw = Scope {
            tasks: true,
            notes,
            widgets,
            style: false,
        }
        .encode(&fixture())
        .unwrap();
        let mut sent = Vec::new();
        let result = remove_one(&sample(), &copy_for(&raw), |_, method, _| {
            sent.push(method.to_owned());
            Ok(raw.clone())
        });
        assert!(
            result.is_ok(),
            "notes={notes}, widgets={widgets}: {result:?}"
        );
        assert_eq!(sent, ["GET", "DELETE"]);
    }
}

#[test]
fn an_undeclared_nonempty_domain_or_unknown_content_never_authorizes_delete() {
    let raw = Scope {
        tasks: true,
        ..Scope::default()
    }
    .encode(&fixture())
    .unwrap();
    let mut layout = crate::model::decode(&raw).unwrap();
    for (key, value) in [
        ("notes", json!(["Отдельная запись"])),
        (
            "studio",
            json!({"library":[{"manifest":{"title":"Ещё один раздел"}}]}),
        ),
        ("unknown", json!({"extra":"Полезные данные"})),
    ] {
        layout.extras[key] = value;
        let body = serde_json::to_vec(&layout).unwrap();
        let result = remove_one(&sample(), &copy_for(&body), |_, method, _| {
            assert_eq!(method, "GET");
            Ok(body.clone())
        });
        assert!(result.is_err(), "{key}");
        layout.extras.as_object_mut().unwrap().remove(key);
    }
}

#[test]
fn server_version_change_after_a_successful_read_is_final() {
    let body = Scope {
        tasks: true,
        ..Scope::default()
    }
    .encode(&fixture())
    .unwrap();
    let mut methods = Vec::new();
    let result = remove_one(&sample(), &copy_for(&body), |_, method, headers| {
        assert!(headers.lines().any(|s| s == "If-Match: \"version\""));
        methods.push(method.to_owned());
        match method {
            "GET" => Ok(body.clone()),
            "DELETE" => Err("Версия изменилась".into()),
            _ => panic!("Лишний запрос"),
        }
    });
    assert!(result.is_err());
    assert_eq!(methods, ["GET", "DELETE"]);
}

#[test]
fn size_and_version_must_be_valid_before_a_single_request() {
    let mut row = copy_for(&[1, 2, 3]);
    for len in [None, Some(0), Some(24 * 1024 * 1024 + 1), Some(u64::MAX)] {
        row.len = len;
        assert!(remove_one(&sample(), &row, |_, _, _| panic!("Не ожидается запрос")).is_err());
    }
    row.len = Some(3);
    for value in ["*", "W/\"weak\"", "\"one\",\"two\"", "\"text\r\nnext\""] {
        row.etag = Some(value.to_owned());
        assert!(remove_one(&sample(), &row, |_, _, _| panic!("Не ожидается запрос")).is_err());
    }
}

#[test]
fn mixed_xml_content_cannot_be_truncated_to_a_valid_href() {
    let path = "/backups/My-20261227-040322.json";
    for tail in ["<d:name/>.unrelated", "<!-- split -->.unrelated"] {
        let body = xml(&entry(&format!("{path}{tail}"), "&quot;ok&quot;", ""));
        if let Ok(rows) = history(&sample(), &body) {
            assert!(rows.is_empty(), "Составной href принят как {rows:?}");
        }
    }
}

#[test]
fn last_modified_beats_the_clock_in_the_name_for_retention() {
    let mut text = entry(
        "/backups/My-20261202-001500.json",
        "&quot;new&quot;",
        "Sun, 27 Dec 2026 14:15:16 GMT",
    );
    text += &entry(
        "/backups/My-20261227-001500.json",
        "&quot;old&quot;",
        "Mon, 21 Dec 2026 12:00:00 GMT",
    );
    let rows = history(&sample(), &xml(&text)).unwrap();
    assert_eq!(rows.len(), 2);
    assert_eq!(rows[0].etag.as_deref(), Some("\"new\""));
}
