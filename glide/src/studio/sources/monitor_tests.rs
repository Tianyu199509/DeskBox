use super::*;
use std::collections::BTreeMap;

fn sample(now: Instant, idle: u64, total: u64, rx: u64, tx: u64) -> Sample {
    Sample {
        cpu: Some((idle, total)),
        memory: Some((16 << 30, 6 << 30)),
        seconds: 53 * 3600,
        power: Some(Power {
            percent: 255,
            flags: 128,
            ac: 1,
        }),
        network: Some((now, BTreeMap::from([(1, (rx, tx))]))),
    }
}
#[test]
fn monitor_fractional_graph_ram_aliases_and_uptime() {
    let mut s = Sources::default();
    let t = Instant::now();
    s.observe(t, sample(t, 0, 0, 0, 0));
    let later = t + Duration::from_secs(2);
    s.observe(later, sample(later, 1, 3, 0, 0));
    assert_eq!(s.values["sys"]["cpu"]["percentExact"], "66.7");
    assert_eq!(s.values["sys"]["cpu"]["history"], "66.7");
    for name in ["memory", "mem", "ram"] {
        let ram = &s.values["sys"][name];
        assert_eq!(ram["usedGb"], 10.);
        assert_eq!(ram["totalGb"], 16.);
        assert_eq!(ram["history"], "62.5,62.5");
        assert_eq!(ram["compactText"], "10.0/16 ГБ");
    }
    assert_eq!(s.values["sys"]["status"]["value"], "2 дн. 05 ч");
    assert_eq!(s.values["sys"]["battery"]["hasBattery"], false);
    assert_eq!(s.values["sys"]["battery"]["status"], "От сети");
}
#[test]
fn monitor_network_uses_deltas_ignores_hotplug_and_resets() {
    let mut s = Sources::default();
    let t = Instant::now();
    s.observe(t, sample(t, 0, 0, 100, 200));
    let next = t + Duration::from_secs(2);
    let mut b = sample(next, 1, 4, 100 + (4 << 20), 200 + 1024);
    b.network
        .as_mut()
        .unwrap()
        .1
        .insert(2, (u64::MAX, u64::MAX));
    s.observe(next, b);
    for key in ["net", "network"] {
        assert_eq!(s.values["sys"][key]["downText"], "2.0 МБ/с");
        assert_eq!(s.values["sys"][key]["upText"], "1 КБ/с");
        assert_eq!(s.values["sys"][key]["history"], "16");
    }
    let next = next + Duration::from_secs(1);
    s.observe(next, sample(next, 0, 0, 2, 2));
    assert_eq!(s.values["sys"]["net"]["history"], "16,0");
    assert!(!s.values.to_string().contains(&u64::MAX.to_string()));
}
#[test]
fn monitor_rolling_history_survives_short_pause_only() {
    let mut s = Sources::default();
    let t = Instant::now();
    for dt in [0, 120] {
        let now = t + Duration::from_secs(dt);
        s.observe(now, sample(now, 0, dt, 0, 0));
    }
    assert_eq!(s.memory.len(), 2);
    let now = t + Duration::from_secs(421);
    s.observe(now, sample(now, 0, 421, 0, 0));
    assert_eq!(s.memory.len(), 1);
    assert!(s.cpu.is_empty());
}
#[test]
fn monitor_selected_disk_requires_clean_letters_and_hides_paths() {
    let rows = [
        json!({"name":"C:","freeGb":2.,"totalGb":4.}),
        json!({"name":"D:","freeGb":720.,"totalGb":1000.,"root":"private"}),
    ];
    let primary = json!({"primaryName":"C:","summary":"private"});
    let mut prefs = Map::new();
    prefs.insert("targetDrive".into(), Value::from("d:\\"));
    let selected = selected_disk(&primary, &rows, &prefs);
    assert_eq!(selected["selectedName"], "D:");
    assert_eq!(selected["selectedPercent"], 28);
    assert_eq!(selected["primarySummary"], "Свободно 720 ГБ · Занято 28%");
    assert!(!selected.to_string().contains("private"));
    prefs.insert("targetDrive".into(), Value::from("D:\\private"));
    assert_eq!(selected_disk(&primary, &rows, &prefs)["name"], "C:");
    assert!(selected_disk(&primary, &[], &prefs).is_null());
}
#[test]
fn monitor_interval_uses_widget_override_with_bounds() {
    let source = json!({"type":"systemMetrics","intervalMs":3000});
    let mut map = Map::new();
    assert_eq!(interval(&source, &map), Duration::from_secs(3));
    map.insert("refreshRate".into(), json!("500"));
    assert_eq!(interval(&source, &map), Duration::from_secs(1));
    map.insert("refreshRate".into(), json!(60_000));
    assert_eq!(interval(&source, &map), Duration::from_secs(5));
}

#[test]
fn monitor_first_sample_has_status_without_inventing_a_chart_point() {
    let now = Instant::now();
    let mut s = Sources::default();
    s.observe(now, sample(now, 11, 30, 1000, 20));
    assert_eq!(s.get("$sys.cpu.percent"), Some(&json!(0)));
    assert_eq!(s.get("$sys.cpu.percentExact"), Some(&json!("0.0")));
    assert_eq!(s.get("$sys.cpu.history"), Some(&json!("")));
    assert_eq!(s.get("$sys.net.history"), Some(&json!("")));
    assert_eq!(s.get("$sys.net.available"), Some(&json!(false)));
}

#[test]
fn monitor_suspend_preserves_non_metric_properties_and_stops_host_reads() {
    let mut s = Sources {
        values: json!({"sys":{"cpu":{"percent":13},"searchShortcut":"Ctrl+L"},"weather":{"temperature":25},"music":{"title":"Образец"}}),
        ..Default::default()
    };
    s.refresh_with_settings(&json!({"sources":[]}), &Map::new());
    assert_eq!(s.get("$sys.searchShortcut"), Some(&json!("Ctrl+L")));
    assert_eq!(s.get("$music.title"), Some(&json!("Образец")));
    assert_eq!(s.get("$weather.temperature"), Some(&json!(25)));
    assert!(s.get("$sys.cpu").is_none());
    s.refresh_with_settings(
        &json!({"sources":[{"type":"systemMetrics"},{"type":"storageDrives"}]}),
        &Map::new(),
    );
    assert!(
        s.get("$sys.cpu").is_none()
            && s.get("$sys.disk").is_none()
            && s.get("$sys.topProcesses").is_none()
    );
    assert!(s.measured.is_none());
}
#[test]
fn monitor_missing_drive_keeps_count_and_valid_fallback_only() {
    let rows = [
        json!({"name":"F:","freeGb":5.,"totalGb":10.}),
        json!({"name":"M:","freeGb":5.,"totalGb":0.}),
        json!({"name":"D:\\private","freeGb":8.,"totalGb":15.}),
    ];
    let mut settings = Map::new();
    settings.insert("targetDrive".into(), json!("Q"));
    let v = selected_disk(&json!({"primaryName":"C:","count":3}), &rows, &settings);
    assert_eq!(v["name"], "F:");
    assert_eq!(v["count"], 1);
    assert_eq!(v["percent"], 50);
    assert!(!v.to_string().contains("private"));
}
#[test]
fn monitor_laptop_status_is_localized_and_never_discloses_an_identifier() {
    let now = Instant::now();
    let mut s = Sources::default();
    let mut input = sample(now, 0, 0, 0, 0);
    input.power = Some(Power {
        percent: 43,
        flags: 1,
        ac: 0,
    });
    s.observe(now, input);
    assert_eq!(s.get("$sys.status.value"), Some(&json!("43% (От батареи)")));
    assert_eq!(s.get("$sys.battery.hasBattery"), Some(&json!(true)));
    let data = battery(Some(Power {
        percent: 40,
        flags: 8,
        ac: 1,
    }));
    assert_eq!(data["status"], "40% (Зарядка)");
    assert_eq!(data["charging"], true);
    assert_eq!(uptime(0), "1 мин");
    assert_eq!(uptime(65 * 60), "1 ч 05 мин");
}
