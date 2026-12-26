//! Synthetic work areas only. Never enumerate monitors or open a window here.
use super::placement::Binding;
use super::*;
use crate::model::{Panel, Tab};

fn display(id: &str, number: u8, primary: bool, left: f32) -> Screen {
    Screen::new(
        id,
        format!(r"\\.\DISPLAY{number}"),
        [left, 0., 1200., 850.],
        primary,
    )
}
fn pair() -> [Screen; 2] {
    [
        display("internal", 1, true, 0.),
        display("dock", 2, false, 1200.),
    ]
}
fn panel_at(x: f32) -> Layout {
    let mut layout = Layout::default();
    let mut p = Panel::new(Tab::new("synthetic".into()));
    [p.x, p.y, p.w, p.h] = [x, 60., 300., 240.];
    layout.panels.push(p);
    layout
}
fn tick(d: &mut Displays, key: &str, screens: &[Screen], layout: &mut Layout) {
    d.transition(
        key.into(),
        screens,
        layout,
        &mut [],
        &mut [],
        &mut [20., 30.],
    );
}
fn saved(d: &Displays, layout: &Layout) -> Value {
    d.value(layout, &[], &[], [20., 30.])
}
fn pin(s: &Screen) -> Binding {
    Binding::Pinned(s.id.unwrap())
}
#[test]
fn selection_moves_only_the_chosen_panel_and_can_be_cleared() {
    let mut d = Displays::default();
    let mut l = panel_at(100.);
    l.panels.extend(panel_at(180.).panels);
    let screens = pair();
    tick(&mut d, "AB", &screens, &mut l);
    let id = l.panels[0].id;
    let choices = d.panel_choices(id);
    assert_eq!(choices.len(), 4);
    assert!(
        choices
            .iter()
            .any(|(b, _, selected)| *b == Binding::Free && *selected)
    );
    assert!(d.bind_panel(&mut l.panels[0], pin(&screens[1])));
    assert_eq!(l.panels[0].x, 1300.);
    assert_eq!(l.panels[1].x, 180.);
    assert!(!d.bind_panel(&mut l.panels[0], pin(&screens[1])));
    l.panels[0].x = 115.;
    tick(&mut d, "AB", &screens, &mut l);
    assert_eq!(l.panels[0].x, 1315.);
    assert!(d.bind_panel(&mut l.panels[0], Binding::Free));
    l.panels[0].x = 140.;
    tick(&mut d, "AB", &screens, &mut l);
    assert_eq!(l.panels[0].x, 140.);
}

#[test]
fn primary_change_alias_swap_and_negative_origin_have_independent_results() {
    let screens = pair();
    let mut d = Displays::default();
    let mut l = panel_at(100.);
    l.panels.extend(panel_at(1380.).panels);
    l.panels.extend(panel_at(270.).panels);
    tick(&mut d, "AB", &screens, &mut l);
    d.bind_panel(&mut l.panels[0], pin(&screens[0]));
    d.bind_panel(&mut l.panels[1], Binding::FollowPrimary);
    assert_eq!(l.panels[1].x, 180.);
    let swapped = [
        display("INTERNAL", 2, false, -1200.),
        display("dock", 1, true, 0.),
    ];
    tick(&mut d, "BA", &swapped, &mut l);
    assert_eq!(l.panels[0].x, 100.);
    tick(&mut d, "BA", &swapped, &mut l);
    assert_eq!(l.panels[0].x, -1100.);
    assert_eq!(l.panels[1].x, 180.);
    assert_eq!(l.panels[2].x, -930.);
    assert!(
        d.panel_choices(l.panels[0].id)
            .iter()
            .any(|(b, label, selected)| *b == pin(&screens[0]) && *selected && label.contains('2'))
    );
}

#[test]
fn unplugged_fallback_does_not_replace_pin_or_home_after_restart() {
    let screens = pair();
    let mut d = Displays::default();
    let mut l = panel_at(1300.);
    tick(&mut d, "AB", &screens, &mut l);
    let selected = pin(&screens[1]);
    d.bind_panel(&mut l.panels[0], selected);
    tick(&mut d, "A", &screens[..1], &mut l);
    // Imitate Windows relocating a window while the new topology settles.
    l.panels[0].x = 0.;
    tick(&mut d, "A", &screens[..1], &mut l);
    assert_eq!(l.panels[0].x, 100.);
    l.panels[0].x = 450.;
    tick(&mut d, "A", &screens[..1], &mut l);
    let state = saved(&d, &l);
    let mut restored = Displays::new(&state);
    tick(&mut restored, "A", &screens[..1], &mut l);
    assert_eq!(l.panels[0].x, 450.);
    assert!(
        restored
            .panel_choices(l.panels[0].id)
            .iter()
            .any(|(b, _, active)| *b == selected && *active)
    );
    let new = [
        display("internal", 2, true, 0.),
        display("dock", 1, false, -1200.),
    ];
    for _ in 0..2 {
        tick(&mut restored, "AB2", &new, &mut l);
    }
    assert_eq!(l.panels[0].x, -1100.);
    for _ in 0..2 {
        tick(&mut restored, "AB", &screens, &mut l);
    }
    assert_eq!(l.panels[0].x, 1300.);
}

#[test]
fn follow_primary_overrides_legacy_profile_and_survives_restart() {
    let screens = pair();
    let mut l = panel_at(50.);
    let id = l.panels[0].id.to_string();
    let legacy = serde_json::json!({
        "AB": {id.clone(): [1310.,70.,300.,240.]},
        "BA": {id: [300.,50.,300.,240.]}
    });
    let mut d = Displays::new(&legacy);
    tick(&mut d, "AB", &screens, &mut l);
    assert_eq!(l.panels[0].x, 1310.);
    d.bind_panel(&mut l.panels[0], Binding::FollowPrimary);
    assert_eq!(l.panels[0].x, 110.);
    let mut restored = Displays::new(&saved(&d, &l));
    let swapped = [
        display("internal", 1, false, 0.),
        display("dock", 2, true, 1200.),
    ];
    tick(&mut restored, "BA", &swapped, &mut l);
    assert_eq!(l.panels[0].x, 1310.);
    assert_eq!(l.panels[0].y, 70.);
}

#[test]
fn renumbering_same_topology_updates_menu_without_replaying_profile() {
    let screens = pair();
    let mut l = panel_at(1300.);
    let mut d = Displays::default();
    tick(&mut d, "AB", &screens, &mut l);
    d.bind_panel(&mut l.panels[0], pin(&screens[1]));
    l.panels[0].x = 1410.;
    let renamed = [
        display("dock", 1, false, 1200.),
        display("internal", 2, true, 0.),
    ];
    tick(&mut d, "AB", &renamed, &mut l);
    assert_eq!(l.panels[0].x, 1410.);
    let choices = d.panel_choices(l.panels[0].id);
    assert!(
        choices
            .iter()
            .any(|(_, label, active)| *active && label.contains('1'))
    );
}

#[test]
fn ambiguous_and_transient_ids_cannot_be_pinned() {
    let mut d = Displays::default();
    let mut l = panel_at(100.);
    let screens = [
        display("dock", 1, true, 0.),
        display(" DOCK ", 2, false, 1200.),
    ];
    tick(&mut d, "twins", &screens, &mut l);
    assert_eq!(d.panel_choices(l.panels[0].id).len(), 2);
    assert!(!d.bind_panel(&mut l.panels[0], pin(&screens[0])));
    for id in [
        "",
        r"\\.\DISPLAY1",
        "unknown-display",
        "WinDisc",
        "Default_Monitor",
    ] {
        assert_eq!(display(id, 1, true, 0.).id, None);
    }
}

#[test]
fn right_bottom_margins_survive_new_work_area_and_sizes_are_clamped() {
    let mut d = Displays::default();
    let mut l = panel_at(2075.);
    l.panels[0].y = 580.;
    tick(&mut d, "AB", &pair(), &mut l);
    d.bind_panel(&mut l.panels[0], pin(&pair()[1]));
    let mut screens = pair();
    screens[1].area = [-1500., -200., 1500., 1000.];
    for _ in 0..2 {
        tick(&mut d, "new", &screens, &mut l);
    }
    let p = &l.panels[0];
    assert_eq!([p.x, p.y, p.w, p.h], [-325., 530., 300., 240.]);
    screens[1].area = [-260., 0., 260., 180.];
    for _ in 0..2 {
        tick(&mut d, "small", &screens, &mut l);
    }
    let p = &l.panels[0];
    assert_eq!([p.x, p.y, p.w, p.h], [-260., 0., 260., 180.]);
}

#[test]
fn save_during_transient_disconnect_preserves_last_confirmed_layout() {
    let mut l = panel_at(1300.);
    let mut d = Displays::default();
    let screens = pair();
    tick(&mut d, "AB", &screens, &mut l);
    tick(&mut d, "A", &screens[..1], &mut l);
    l.panels[0].x = 0.;
    let mut restarted = Displays::new(&saved(&d, &l));
    tick(&mut restarted, "AB", &screens, &mut l);
    assert_eq!(l.panels[0].x, 1300.);
    tick(&mut restarted, "", &[], &mut l);
    assert_eq!(l.panels[0].x, 1300.);
}

#[test]
fn fallback_position_remains_on_its_screen_while_home_is_still_offline() {
    let mut l = panel_at(1300.);
    let mut d = Displays::default();
    let screens = pair();
    tick(&mut d, "AB", &screens, &mut l);
    d.bind_panel(&mut l.panels[0], pin(&screens[1]));
    for _ in 0..2 {
        tick(&mut d, "A", &screens[..1], &mut l);
    }
    l.panels[0].x = 450.;
    let mut restored = Displays::new(&saved(&d, &l));
    let substitute = [
        display("internal", 2, true, 0.),
        display("other", 1, false, 1200.),
    ];
    tick(&mut restored, "AC", &substitute, &mut l);
    assert_eq!(l.panels[0].x, 450.);
    let moved = [
        display("internal", 1, true, 0.),
        display("dock", 3, false, 1500.),
    ];
    for _ in 0..2 {
        tick(&mut restored, "AB2", &moved, &mut l);
    }
    assert_eq!(l.panels[0].x, 1600.);
}

#[test]
fn three_cancelled_topology_changes_recover_the_last_confirmed_neighbors() {
    let mut l = panel_at(1300.);
    l.panels.extend(panel_at(1620.).panels);
    let mut d = Displays::default();
    let screens = pair();
    tick(&mut d, "AB", &screens, &mut l);
    d.bind_panel(&mut l.panels[0], pin(&screens[1]));
    let ids = [l.panels[0].id, l.panels[1].id];
    for _ in 0..3 {
        tick(&mut d, "A", &screens[..1], &mut l);
        for p in &mut l.panels {
            [p.x, p.y] = [0., 0.];
        }
        tick(&mut d, "AB", &screens, &mut l);
        assert_eq!([l.panels[0].id, l.panels[1].id], ids);
        assert_eq!([l.panels[0].x, l.panels[1].x], [1300., 1620.]);
        assert_eq!([l.panels[0].y, l.panels[1].y], [60., 60.]);
    }
}

#[test]
fn empty_monitor_list_cannot_overwrite_confirmed_positions_on_save() {
    let mut l = panel_at(1300.);
    let mut d = Displays::default();
    tick(&mut d, "AB", &pair(), &mut l);
    tick(&mut d, "", &[], &mut l);
    l.panels[0].x = 0.;
    let mut restored = Displays::new(&saved(&d, &l));
    tick(&mut restored, "AB", &pair(), &mut l);
    assert_eq!(l.panels[0].x, 1300.);
}

#[test]
fn missing_identity_prefers_direction_then_size_over_renumbered_alias() {
    let mut l = panel_at(1300.);
    let mut d = Displays::default();
    tick(&mut d, "AB", &pair(), &mut l);
    d.bind_panel(&mut l.panels[0], pin(&pair()[1]));
    let mut others = [
        display("internal", 1, true, 0.),
        display("left", 2, false, -1200.),
        display("wide", 3, false, 1200.),
        display("right", 4, false, 3200.),
    ];
    others[2].area[2] = 2000.;
    for _ in 0..2 {
        tick(&mut d, "other", &others, &mut l);
    }
    assert_eq!(l.panels[0].x, 3300.);
}

#[test]
fn one_pixel_overlap_is_not_the_source_screen() {
    let mut l = panel_at(1199.);
    let mut d = Displays::default();
    tick(&mut d, "AB", &pair(), &mut l);
    assert_eq!(l.panels[0].x, 1200.);
}

#[test]
fn unknown_binding_does_not_drop_other_panels_or_profiles() {
    let mut l = panel_at(120.);
    l.panels.extend(panel_at(220.).panels);
    let mut d = Displays::default();
    let screens = pair();
    tick(&mut d, "AB", &screens, &mut l);
    for p in &mut l.panels {
        d.bind_panel(p, pin(&screens[1]));
    }
    let mut state = saved(&d, &l);
    assert!(!state.to_string().contains("dock"));
    let id = l.panels[0].id;
    state["panels"][id.to_string()]["binding"] = "Unexpected".into();
    let mut restored = Displays::new(&state);
    l.panels[0].x = 0.;
    tick(&mut restored, "AB", &screens, &mut l);
    assert_eq!(l.panels[0].x, 1320.);
    assert!(
        restored
            .panel_choices(id)
            .iter()
            .any(|(b, _, selected)| *selected && *b == Binding::Free)
    );
    assert!(
        restored
            .panel_choices(l.panels[1].id)
            .iter()
            .any(|(b, _, selected)| *selected && *b == pin(&screens[1]))
    );
}

#[test]
fn monitor_lookup_skips_inactive_and_disconnected_interfaces() {
    let entries = [
        (false, "stale"),
        (true, "WinDisc"),
        (true, r"\\.\DISPLAY1"),
        (true, "external"),
        (true, "ignored"),
    ];
    let utf16 = |id: &str| {
        let mut raw = [0u16; 128];
        for (slot, c) in raw.iter_mut().zip(id.encode_utf16()) {
            *slot = c;
        }
        raw
    };
    let mut calls = 0;
    let mut key = DefaultHasher::new();
    let id = monitor_identity(&[0u16; 32], &mut key, |n| {
        calls += 1;
        entries
            .get(n as usize)
            .map(|&(active, id)| (active, utf16(id)))
    });
    assert_eq!(calls, 4);
    assert_eq!(id, "external");
    let mut key = DefaultHasher::new();
    let missing = monitor_identity(&[0u16; 32], &mut key, |n| {
        entries
            .get(n as usize)
            .filter(|_| n < 3)
            .map(|&(active, id)| (active, utf16(id)))
    });
    assert!(missing.is_empty());
}

#[test]
fn monitor_lookup_keeps_the_old_profile_key_for_normal_devices() {
    let mut raw = [0u16; 128];
    let path = r"\\?\DISPLAY#ABC1234#source#{class}";
    for (slot, c) in raw.iter_mut().zip(path.encode_utf16()) {
        *slot = c;
    }
    let mut old = DefaultHasher::new();
    raw.hash(&mut old);
    let mut now = DefaultHasher::new();
    let found = monitor_identity(&[0u16; 32], &mut now, |n| {
        assert_eq!(n, 0);
        Some((true, raw))
    });
    assert_eq!(found, path);
    assert_eq!(old.finish(), now.finish());
}

#[test]
fn malformed_data_is_isolated_to_that_profile_and_panel() {
    let mut l = panel_at(140.);
    l.panels.extend(panel_at(220.).panels);
    let screens = pair();
    let id = l.panels[0].id.to_string();
    let legacy = serde_json::json!({
        "broken":{"bad":"not a rectangle"},
        "AB":{id.clone():[1330.,70.,300.,240.]}
    });
    let mut d = Displays::new(&legacy);
    tick(&mut d, "AB", &screens, &mut l);
    assert_eq!(l.panels[0].x, 1330.);
    for p in &mut l.panels {
        d.bind_panel(p, pin(&screens[1]));
    }
    let mut state = saved(&d, &l);
    state["panels"][&id]["home"]["screen"]["area"] = serde_json::json!([1e39, 0., -1., 850.]);
    let mut restored = Displays::new(&state);
    let moved = [
        display("internal", 1, true, 0.),
        display("dock", 2, false, -1200.),
    ];
    tick(&mut restored, "BA", &moved, &mut l);
    assert!(l.panels[0].x.is_finite());
    assert_eq!(l.panels[1].x, -980.);
    assert!(
        restored
            .panel_choices(l.panels[0].id)
            .iter()
            .any(|(b, _, selected)| *selected && *b == Binding::Free)
    );
}
