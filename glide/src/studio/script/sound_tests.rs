// SPDX-License-Identifier: GPL-3.0-only
//! Real bundled handlers, isolated worker, synthetic input only. No audio backend.
use super::*;
use crate::studio::{gallery, graph};

fn sample(name: &str) -> (Value, Runtime) {
    let id = format!("glide.gallery.{name}");
    let doc = gallery::ALL
        .iter()
        .map(|(_, _, source)| graph::parse(source).unwrap())
        .find(|doc| doc["id"] == id)
        .unwrap();
    let mut run = Runtime::new(&doc);
    run.js.enabled = true;
    (doc, run)
}

fn invoke(doc: &Value, run: &mut Runtime, action: Value) -> Result<()> {
    let env = Env {
        doc,
        item: &Value::Null,
        value: &Value::Null,
    };
    let ctx = run.script_parameters(&env, &action, Local::now())?;
    assert_eq!(ctx["allowCopy"], false);
    let result = worker::run(
        json!({"function":action["fn"],"source":doc["script"]["inline"],"context":ctx}),
    )?;
    run.accept_js(doc, result)?;
    assert!(run.js.enabled && run.js.refresh.is_none());
    Ok(())
}

#[test]
fn focus_session_starts_pauses_and_resets_without_playback() {
    let (doc, mut run) = sample("focus-dial");
    invoke(&doc, &mut run, json!({"fn":"setDuration","arg":"25"})).unwrap();
    assert_eq!(run.state["durationMin"], 25);
    assert!(run.js.silent_audio);
    invoke(&doc, &mut run, json!({"fn":"toggleSession"})).unwrap();
    assert_eq!(run.state["isRunning"], true);
    invoke(&doc, &mut run, json!({"fn":"toggleSession"})).unwrap();
    assert_eq!(run.state["isRunning"], false);
    invoke(&doc, &mut run, json!({"fn":"handleSecondaryAction"})).unwrap();
    assert_eq!(run.state["hasStarted"], false);
    assert_eq!(run.state["remainingSec"], 1500);
}

#[test]
fn focus_elapsed_keeps_both_notification_and_completed_session() {
    let (doc, mut run) = sample("focus-dial");
    run.state.insert("isRunning".into(), true.into());
    run.state.insert("endUnixSec".into(), 1.into());
    run.state.insert("noiseMode".into(), "night".into());
    run.state.insert("durationMin".into(), 25.into());
    invoke(&doc, &mut run, json!({"fn":"onTick"})).unwrap();
    assert_eq!(run.state["isRunning"], false);
    assert_eq!(run.state["todaySessions"], 1);
    assert_eq!(run.state["todayMinutes"], 25);
    assert!(
        run.js
            .notice
            .contains(doc["i18n"]["completeToastTitle"].as_str().unwrap())
    );
    assert!(run.js.notice.contains("25"));
    let notice = run.js.notice.clone();
    invoke(&doc, &mut run, json!({"fn":"onTick"})).unwrap();
    assert_eq!(run.js.notice, notice);
}

#[test]
fn selecting_a_builtin_scene_remains_silent_and_does_not_break_volume_controls() {
    let (doc, mut run) = sample("focus-dial");
    for mode in ["rain", "pink", "brown", "night", "off"] {
        invoke(&doc, &mut run, json!({"fn":"selectSound","arg":mode})).unwrap();
        assert_eq!(run.state["noiseMode"], mode);
        invoke(&doc, &mut run, json!({"fn":"setVolume","arg":"42"})).unwrap();
        assert_eq!(run.state["level"], 42);
    }
}

#[test]
fn hydration_keeps_the_record_and_localized_message_when_cue_enabled() {
    let (doc, mut run) = sample("hydration");
    run.settings.insert("soundCue".into(), true.into());
    invoke(
        &doc,
        &mut run,
        json!({"fn":"logPresetVessel","args":{"vessel":"teaCup"}}),
    )
    .unwrap();
    assert_eq!(run.rows["logs"].len(), 1);
    assert_eq!(run.rows["logs"][0]["amountMl"], "300");
    assert_eq!(run.js.computed["todayMlDisplay"], "300");
    assert!(run.js.notice.contains("300"));
}

#[test]
fn ai_inbox_keeps_synthetic_result_and_row_when_cue_enabled() {
    let (doc, mut run) = sample("ai-inbox");
    run.settings.insert("soundCue".into(), true.into());
    run.state.insert("pendingSourceText".into(), "Проба".into());
    invoke(
        &doc,
        &mut run,
        json!({"fn":"onAiDone","jobResult":{"ok":true,"text":"Готовый текст","type":"ai.run"}}),
    )
    .unwrap();
    assert_eq!(run.state["resultText"], "Готовый текст");
    assert_eq!(run.rows["items"][0]["text"], "Готовый текст");
    assert_eq!(run.rows["items"].len(), 1);
    assert!(run.js.silent_audio);
}

#[test]
fn neither_audio_resources_nor_other_commands_are_authorized() {
    let bad = [
        json!({"type":"audio.play","src":"https://invalid.example/file","trackId":"ambient"}),
        json!({"type":"audio.play","src":"file:example","trackId":"ambient"}),
        json!({"type":"audio.play","src":"noise:rain","trackId":"../other"}),
        json!({"type":"audio.cue","cue":"pop","url":"other"}),
        json!({"type":"audio.cue","cue":"pop","volume":101}),
        json!({"type":"audio.cue","cue":"some-file"}),
        json!({"type":"audio.stopAll","afterScript":{"type":"ai.run"}}),
        json!({"type":"audio.setVolume","trackId":"ambient","value":"1e8"}),
        json!({"type":"audio.download"}),
        json!({"type":"command.run"}),
    ];
    for action in bad {
        let mut run = Runtime::default();
        let result = json!({"state":{"uncommitted":true},"rows":{},"settings":{},"serial":0,"computed":{},"actions":[action]});
        assert!(run.accept_js(&json!({}), result).is_err(), "{action}");
        assert!(run.state.is_empty());
    }
}
