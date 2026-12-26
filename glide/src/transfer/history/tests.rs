//! Synthetic WebDAV responses. No network endpoints or credentials.
use super::*;

fn entry(path: &str, tag: &str, modified: &str) -> String {
    format!(
        r#"<d:response><d:href>{path}</d:href><d:propstat><d:prop><d:resourcetype/><d:getetag>{tag}</d:getetag><d:getcontentlength>1024</d:getcontentlength><d:getlastmodified>{modified}</d:getlastmodified></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>"#
    )
}
fn xml(text: &str) -> Vec<u8> {
    format!(r#"<d:multistatus xmlns:d="DAV:">{text}</d:multistatus>"#).into_bytes()
}
fn sample() -> Url {
    checked_url("https://example.test/backups/My.json").unwrap()
}
#[test]
fn filters_history_to_one_origin_one_series_and_real_utc_dates() {
    let valid = "/backups/My-20261227-040322.json";
    let mut listing = entry(valid, "&quot;good&quot;", "Sun, 27 Dec 2026 10:30:00 GMT");
    for path in [
        "https://example.test/backups/My-20261227-040323.json",
        "//other.test/backups/My-20261227-040324.json",
        "/backups/../backups/My-20261227-040325.json",
        "/backups/My-20261227-040326.json?override",
        "/backups/My-20260229-040326.json",
        "/backups/My-20261227-330000.json",
        "/backups/My-20261227-040325.json/",
        "/backups/Other-20261227-040322.json",
        "/backups/a/My-20261227-040322.json",
        "/backups/My-20261227-040327.json%2fother",
        "https://user@example.test/backups/My-20261227-040328.json",
        "http://example.test/backups/My-20261227-040329.json",
    ] {
        listing += &entry(path, "W/&quot;weak&quot;", "");
    }
    listing += &entry("/backups/My-20261227-040330.json", "", "").replace(
        "<d:resourcetype/>",
        "<d:resourcetype><d:collection/></d:resourcetype>",
    );
    listing +=
        &entry("/backups/My-20261227-040331.json", "", "").replace("200 OK", "404 Not Found");
    let list = history(&sample(), &xml(&listing)).unwrap();
    assert_eq!(list.len(), 2);
    assert_eq!(list[0].url.path(), valid);
    assert_eq!(list[0].etag.as_deref(), Some("\"good\""));
    assert!(list[1].etag.is_none());
}
#[test]
fn multistatus_rejects_ambiguous_names_dtd_and_non_dav_responses() {
    let row = entry("/backups/My-20261227-040322.json", "", "");
    assert!(history(&sample(), &xml(&row.repeat(2))).is_err());
    assert!(history(&sample(), b"<!DOCTYPE x><x/>").is_err());
    assert!(history(&sample(), b"<multistatus/>").is_err());
    assert!(history(&sample(), &xml(&row.repeat(10001))).is_err());
    let base = checked_url("https://example.test/папка/Мой%20снимок.json").unwrap();
    let target = super::super::dated(&base, "20260226-162245").unwrap();
    let data = xml(&entry(target.path(), "&quot;bad&#13;&#10;Header&quot;", ""));
    let list = history(&base, &data).unwrap();
    assert_eq!(list[0].url, target);
    assert!(list[0].etag.is_none());
}
#[test]
fn remove_requires_same_series_strong_etag_and_a_valid_glide_snapshot() {
    use serde_json::json;
    let base = sample();
    let mut row = history(
        &base,
        &xml(&entry(
            "/backups/My-20261227-040322.json",
            "&quot;match&quot;",
            "",
        )),
    )
    .unwrap()
    .remove(0);
    let sample = crate::model::Layout {
        extras: json!({"tasks":[{"text":"Проект"}]}),
        ..Default::default()
    };
    let raw = crate::backup::Scope {
        tasks: true,
        ..Default::default()
    }
    .encode(&sample)
    .unwrap();
    row.len = Some(raw.len() as u64);
    let mut methods = Vec::new();
    remove_one(&base, &row, |url, method, headers| {
        assert_eq!(url, &row.url);
        assert!(headers.contains("If-Match: \"match\"\r\n"));
        methods.push(method.to_owned());
        Ok(raw.clone())
    })
    .unwrap();
    assert_eq!(methods, ["GET", "DELETE"]);
    for err in [
        Err("changed".to_owned()),
        Ok(vec![]),
        Ok(vec![b' '; raw.len()]),
    ] {
        assert!(
            remove_one(&base, &row, |_, method, _| {
                assert_eq!(method, "GET");
                err.clone()
            })
            .is_err()
        );
    }
    assert!(
        remove_one(
            &checked_url("https://else.test/backups/My.json").unwrap(),
            &row,
            |_, _, _| panic!()
        )
        .is_err()
    );
    row.etag = None;
    assert!(remove_one(&base, &row, |_, _, _| panic!()).is_err());
}
#[test]
fn retention_does_not_authorize_an_unverified_or_newer_copy() {
    let list = history(
        &sample(),
        &xml(&(1..=8)
            .map(|d| {
                entry(
                    &format!("/backups/My-202612{d:02}-012345.json"),
                    "&quot;ok&quot;",
                    "",
                )
            })
            .collect::<String>()),
    )
    .unwrap();
    let stale = excess(&list, 5);
    assert_eq!(stale.len(), 3);
    assert!(stale[0].url.path().ends_with("20261203-012345.json"));
    assert!(excess(&list, 0).is_empty());
    assert!(excess(&list, 14).is_empty());
    let mut unverified = list.clone();
    unverified[0].etag = None;
    assert!(excess(&unverified, 5).is_empty());
}

#[test]
fn stale_listing_or_wrong_account_never_confirms_removal() {
    let mut h = History::default();
    let base = sample();
    h.fixture(&base);
    let account = "test";
    let mut plan = Plan {
        base: base.clone(),
        login: account.into(),
        original: h.rows.clone(),
        keep: Some(5),
        targets: h.rows[5..].iter().rev().cloned().collect(),
    };
    assert!(plan.confirmed(&base, account, &h.rows));
    assert!(!plan.confirmed(&base, "other", &h.rows));
    assert!(!plan.confirmed(&base.join("Other.json").unwrap(), account, &h.rows));
    assert!(!plan.confirmed(&base, account, &h.rows[1..]));
    plan.targets.pop();
    assert!(!plan.confirmed(&base, account, &h.rows));
    plan.keep = None;
    assert!(plan.confirmed(&base, account, &h.rows));
    h.rows[1].etag = None;
    assert!(!plan.confirmed(&base, account, &h.rows));
    plan.original = h.rows.clone();
    plan.targets = vec![h.rows[1].clone()];
    assert!(!plan.confirmed(&base, account, &h.rows));
}

#[test]
fn dropped_history_cancels_queued_requests_without_network() {
    let active = Arc::new(AtomicBool::new(true));
    let (_tx, rx) = mpsc::channel();
    let h = History {
        pending: Some(Job {
            rx,
            active: active.clone(),
        }),
        ..Default::default()
    };
    assert!(h.busy());
    drop(h);
    assert!(!active.load(Ordering::Acquire));
    assert!(run(sample(), String::new(), String::new(), None, &active).is_err());
}
mod review;

#[test]
fn pages_never_hide_a_copy_or_exceed_the_list() {
    assert_eq!(page_range(0, 0), 0..0);
    assert_eq!(page_range(1, 7), 5..7);
    assert_eq!(page_range(usize::MAX, 4), 0..4);
    let all: Vec<_> = (0..820).flat_map(|p| page_range(p, 4096)).collect();
    assert_eq!(all, (0..4096).collect::<Vec<_>>());
}

#[test]
fn verify_newer_copies_before_retention_and_stop_if_session_ends() {
    let base = sample();
    let mut h = History::default();
    h.fixture(&base);
    let body = Scope {
        tasks: true,
        ..Default::default()
    }
    .encode(&crate::model::Layout {
        extras: serde_json::json!({"tasks":[{"text":"пример"}]}),
        ..Default::default()
    })
    .unwrap();
    for row in &mut h.rows {
        row.len = Some(body.len() as u64);
    }
    let keep = 5;
    let plan = Plan {
        base: base.clone(),
        login: "test".into(),
        original: h.rows.clone(),
        targets: h.rows[keep..].iter().rev().cloned().collect(),
        keep: Some(keep),
    };
    for case in [
        "changed",
        "corrupt",
        "cancel",
        "success",
        "server_kept_target",
    ] {
        let active = AtomicBool::new(true);
        let mut reads = vec![];
        let mut deletes = vec![];
        let mut calls = 0;
        let result = process(
            &base,
            "test",
            Some(plan.clone()),
            &active,
            || {
                calls += 1;
                let mut rows = h.rows.clone();
                if case == "changed" {
                    rows[1].etag = None;
                }
                if calls > 1 && case != "server_kept_target" {
                    rows.truncate(keep);
                }
                Ok(rows)
            },
            |url, method, headers| {
                let index = h.rows.iter().position(|row| &row.url == url).unwrap();
                assert!(headers.contains(h.rows[index].etag.as_ref().unwrap()));
                match method {
                    "GET" => {
                        reads.push(index);
                        if case == "corrupt" && index == 3 {
                            return Ok(vec![0; body.len()]);
                        }
                        if case == "cancel" && index == 6 {
                            active.store(false, Ordering::Release);
                        }
                        Ok(body.clone())
                    }
                    "DELETE" => {
                        assert!(reads.starts_with(&[0, 1, 2, 3, 4]));
                        deletes.push(index);
                        Ok(vec![])
                    }
                    _ => unreachable!(),
                }
            },
        );
        assert_eq!(result.is_ok(), case == "success", "{case}");
        if case == "changed" {
            assert!(reads.is_empty());
        }
        if matches!(case, "changed" | "corrupt" | "cancel") {
            assert!(deletes.is_empty());
        } else {
            assert_eq!(deletes, [6, 5]);
            assert_eq!(calls, 2);
        }
    }
}
