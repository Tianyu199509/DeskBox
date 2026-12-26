// SPDX-License-Identifier: GPL-3.0-only
//! Synthetic sessions only. Never create a Shell worker or access a real bin.
use super::*;
use crate::{
    instances::Instance,
    model::Layout,
    studio::{Studio, templates},
    widgets::{Key, Pin, Tool},
    workspace::{Desk, Page},
};
use eframe::egui::{Context, RawInput, ViewportEvent, ViewportId};
use serde_json::json;

fn queue(studio: &mut Studio) -> Arc<AtomicBool> {
    let template = templates::ALL.iter().find(|t| t.0 == "Корзина").unwrap();
    studio.preview(template.2).unwrap();
    studio.confirm().unwrap();
    let run = &mut studio.library[studio.active].run;
    let (sender, request) = mpsc::sync_channel(1);
    let (_reply, receiver) = mpsc::sync_channel(1);
    let mut worker = Worker {
        sender,
        receiver,
        active: None,
        last: Instant::now(),
        view: Some(View {
            state: State { count: 4 },
            prompt: Some("Проверка".into()),
            message: String::new(),
            can_undo: false,
            restoring: false,
            can_reveal: false,
            manual_only: false,
        }),
    };
    worker.send(Request::Decide(true));
    run.bin.worker = Some(worker);
    project(&mut run.sources.values, Some(State { count: 4 }));
    request.try_recv().unwrap().cancelled
}

fn assert_revoked(studio: &Studio, stop: &AtomicBool) {
    assert!(
        stop.load(Ordering::Acquire),
        "подтверждение осталось в очереди"
    );
    for draft in &studio.library {
        assert!(draft.run.bin.worker.is_none());
        assert!(draft.run.sources.get("$device.recycleBinCount").is_none());
    }
}

fn pin(tool: Tool) -> Pin {
    let mut pin = Pin::new(tool, 0);
    // Closing a collapsed window does not render its inner card. The test
    // therefore cannot pass solely because cfg(test) suppresses live cards.
    pin.collapsed = true;
    pin
}

fn close(ctx: &Context, desk: &mut Desk, key: Key) {
    let mut input = RawInput::default();
    input
        .viewports
        .entry(ViewportId::ROOT)
        .or_default()
        .events
        .push(ViewportEvent::Close);
    ctx.run_ui(input, |ui| desk.widget(ui, key))
        .drop_without_applying_deltas();
}

#[test]
fn applying_another_widget_revokes_only_on_commit() {
    let mut studio = Studio::default();
    let stop = queue(&mut studio);
    studio.preview(templates::ALL[0].2).unwrap();
    assert!(!stop.load(Ordering::Acquire));
    studio.confirm().unwrap();
    assert_revoked(&studio, &stop);
}

#[test]
fn opening_a_timer_also_leaves_the_previous_card() {
    let mut studio = Studio::default();
    let timer = templates::ALL
        .iter()
        .find(|t| t.2.contains("pomodoro.toggle"))
        .unwrap();
    studio.preview(timer.2).unwrap();
    studio.confirm().unwrap();
    let timer_id = studio.library[0].instance.clone();
    let stop = queue(&mut studio);
    assert!(studio.timer_action(&timer_id, "open"));
    assert_revoked(&studio, &stop);
}

#[test]
fn leaving_manager_without_a_pin_revokes_the_only_card() {
    let dir = tempfile::tempdir().unwrap();
    let mut desk = Desk::new(
        &Context::default(),
        Layout::default(),
        dir.path().join("layout.json"),
    );
    desk.go(Page::Tool(Tool::Studio));
    let stop = queue(&mut desk.studio);
    desk.go(Page::Settings);
    assert_revoked(&desk.studio, &stop);
}

#[test]
fn pin_survives_manager_navigation_until_its_own_window_closes() {
    let dir = tempfile::tempdir().unwrap();
    let ctx = Context::default();
    let mut desk = Desk::new(&ctx, Layout::default(), dir.path().join("layout.json"));
    desk.go(Page::Tool(Tool::Studio));
    desk.pins.push(pin(Tool::Studio));
    let stop = queue(&mut desk.studio);
    desk.go(Page::Settings);
    assert!(!stop.load(Ordering::Acquire));
    close(&ctx, &mut desk, Key::Tool(Tool::Studio));
    assert!(desk.pins.is_empty());
    assert_revoked(&desk.studio, &stop);
}

#[test]
fn closing_a_copy_or_its_group_does_not_revoke_another_window() {
    for grouped in [false, true] {
        let dir = tempfile::tempdir().unwrap();
        let ctx = Context::default();
        let mut desk = Desk::new(&ctx, Layout::default(), dir.path().join("layout.json"));
        desk.pins.push(pin(Tool::Studio));
        let main = queue(&mut desk.studio);
        desk.instances = Instance::read(
            &json!([{"id":7,"pin":pin(Tool::Studio),"shown":true,"data":{}}]),
            &desk.path,
        );
        let copy = queue(desk.instances[0].studio_mut().unwrap());
        let member = Key::Instance(7);
        let host = if grouped {
            desk.pins.push(pin(Tool::Notes));
            let host = Key::Tool(Tool::Notes);
            desk.groups = crate::groups::Groups::read(
                &json!([{"host":host,"order":[host,member],"current":member}]),
            );
            host
        } else {
            member
        };
        close(&ctx, &mut desk, host);
        assert!(!main.load(Ordering::Acquire));
        assert_revoked(desk.instances[0].studio_mut().unwrap(), &copy);
    }
}

#[test]
fn switching_from_a_grouped_bin_to_another_tab_revokes_the_previous_card() {
    let dir = tempfile::tempdir().unwrap();
    let ctx = Context::default();
    let mut desk = Desk::new(&ctx, Layout::default(), dir.path().join("layout.json"));
    desk.pins.push(Pin::new(Tool::Studio, 0));
    desk.instances = Instance::read(
        &json!([{"id":7,"pin":pin(Tool::Studio),"shown":true,"data":{}}]),
        &desk.path,
    );
    let copy = queue(desk.instances[0].studio_mut().unwrap());
    let host = Key::Tool(Tool::Studio);
    let member = Key::Instance(7);
    desk.groups =
        crate::groups::Groups::read(&json!([{"host":host,"order":[host,member],"current":member}]));
    let ctrl = eframe::egui::Modifiers::CTRL;
    let input = RawInput {
        events: vec![eframe::egui::Event::Key {
            key: eframe::egui::Key::Tab,
            pressed: true,
            repeat: false,
            physical_key: None,
            modifiers: ctrl,
        }],
        ..Default::default()
    };
    ctx.run_ui(input, |ui| {
        ui.input_mut(|i| i.modifiers = ctrl);
        desk.widget(ui, host);
    })
    .drop_without_applying_deltas();
    assert!(json!(desk.groups)[0]["current"].is_null());
    assert_revoked(desk.instances[0].studio_mut().unwrap(), &copy);
}
