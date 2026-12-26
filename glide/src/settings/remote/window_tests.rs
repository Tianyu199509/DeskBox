use super::*;
use std::sync::mpsc;

struct Capture(Vec<u8>, mpsc::Sender<Vec<u8>>);
impl Write for Capture {
    fn write(&mut self, data: &[u8]) -> io::Result<usize> {
        self.0.extend(data);
        Ok(data.len())
    }
    fn flush(&mut self) -> io::Result<()> {
        self.1
            .send(std::mem::take(&mut self.0))
            .map_err(|_| io::ErrorKind::BrokenPipe.into())
    }
}
fn fixture(ctx: &Context) -> (Window, mpsc::SyncSender<Reply>, mpsc::Receiver<Vec<u8>>) {
    // Mirror the application's named heading face using built-in fonts.
    let mut fonts = egui::FontDefinitions::default();
    let built_in = fonts.families[&egui::FontFamily::Proportional].clone();
    fonts
        .families
        .insert(egui::FontFamily::Name("semi".into()), built_in);
    ctx.set_fonts(fonts);
    let options = Options::default();
    let baseline = State::capture(&options, true, false, 40.);
    let (responses, channel) = Inbox::fixture();
    let (tx, outgoing) = mpsc::channel();
    let writer = Outbox::start(Capture(Vec::new(), tx), ctx.clone()).unwrap();
    let w = Window {
        channel,
        writer,
        baseline,
        options,
        dark: true,
        single: false,
        size: 40.,
        tab: 0,
        editor: hotkeys::Editor::local(),
        pending: None,
        lost: None,
        message: String::new(),
        preview: None,
        frames: 0,
        preview_request: None,
        close_check: false,
        closing: false,
    };
    (w, responses, outgoing)
}

#[test]
fn data_tab_shows_both_host_destinations() {
    let ctx = Context::default();
    let (mut w, _responses, _outgoing) = fixture(&ctx);
    w.tab = 3;
    let mut output = ctx.run_ui(
        egui::RawInput {
            screen_rect: Some(egui::Rect::from_min_size(
                egui::Pos2::ZERO,
                egui::vec2(680., 510.),
            )),
            ..Default::default()
        },
        |ui| w.controls(ui),
    );
    output.textures_delta.clear();
    let mut text = Vec::new();
    fn labels(shape: &egui::epaint::Shape, text: &mut Vec<String>) {
        match shape {
            egui::epaint::Shape::Text(t) => text.push(t.galley.text().to_string()),
            egui::epaint::Shape::Vec(v) => {
                for s in v {
                    labels(s, text)
                }
            }
            _ => {}
        }
    }
    for c in output.shapes {
        labels(&c.shape, &mut text)
    }
    for expected in ["Импорт DeskBox и папки", "Резервные копии"] {
        assert!(
            text.iter().any(|label| label == expected),
            "{expected} отсутствует на вкладке, показано {text:?}"
        );
    }
}

#[test]
fn data_buttons_send_the_right_page_while_maintaining_the_local_draft() {
    let ctx = Context::default();
    let (mut w, responses, outgoing) = fixture(&ctx);
    w.tab = 3;
    w.options.auto_backup = !w.options.auto_backup;
    let draft = w.edit();
    let mut buttons = Vec::new();
    let draw = |events: Vec<egui::Event>, w: &mut Window| {
        let mut output = ctx.run_ui(
            egui::RawInput {
                events,
                focused: true,
                screen_rect: Some(egui::Rect::from_min_size(
                    egui::Pos2::ZERO,
                    egui::vec2(680., 510.),
                )),
                ..Default::default()
            },
            |ui| w.controls(ui),
        );
        output.textures_delta.clear();
        output.shapes
    };
    for c in draw(vec![], &mut w) {
        if let egui::epaint::Shape::Text(t) = c.shape {
            match t.galley.text() {
                "Импорт DeskBox и папки" => {
                    buttons.push((t.visual_bounding_rect().center(), 1usize))
                }
                "Резервные копии" => {
                    buttons.push((t.visual_bounding_rect().center(), 3usize))
                }
                _ => {}
            }
        }
    }
    assert_eq!(buttons.len(), 2);
    for (pos, expected) in buttons {
        for pressed in [true, false] {
            draw(
                vec![
                    egui::Event::PointerMoved(pos),
                    egui::Event::PointerButton {
                        pos,
                        button: egui::PointerButton::Primary,
                        pressed,
                        modifiers: egui::Modifiers::NONE,
                    },
                ],
                &mut w,
            );
        }
        let bytes = outgoing.recv_timeout(Duration::from_secs(2)).unwrap();
        let req = read_packet::<Request>(&mut bytes.as_slice()).unwrap();
        assert!(matches!(req.action, Action::Manage(page) if page==expected));
        assert!(w.working());
        w.send(Action::Reload);
        assert!(matches!(w.pending,Some((Expect::Manage(page),_)) if page==expected));
        responses.try_send(Reply::Managed(expected)).unwrap();
        w.poll(&ctx);
        assert!(w.available());
        assert_eq!(w.edit(), draft);
    }
}
#[test]
fn unsolicited_apply_cannot_replace_the_draft() {
    let ctx = Context::default();
    let (mut w, tx, _outgoing) = fixture(&ctx);
    let original = w.baseline.clone();
    let mut modified = original.clone();
    modified.color = 3;

    tx.send(Reply::Applied(modified)).unwrap();
    w.poll(&ctx);
    assert_eq!(w.baseline, original);
    assert!(w.lost.is_some());
}
#[test]
fn a_delayed_reload_must_not_acknowledge_an_apply() {
    let ctx = Context::default();
    let (mut w, tx, _outgoing) = fixture(&ctx);
    let original = w.baseline.clone();
    let mut modified = original.clone();
    modified.color = 3;
    w.pending = Some((Expect::Apply, Instant::now() + REPLY_LIMIT));

    tx.send(Reply::Show {
        state: modified,
        tab: usize::MAX,
    })
    .unwrap();
    w.poll(&ctx);
    assert_eq!(w.baseline, original);
    assert!(w.lost.is_some());
}

#[test]
fn a_missing_reply_expires_even_if_focus_requests_arrive() {
    let ctx = Context::default();
    let (mut w, tx, _outgoing) = fixture(&ctx);
    w.send(Action::Reload);
    let until = w.pending.unwrap().1;
    w.writer.expect_written();
    tx.try_send(Reply::Focus).unwrap();
    w.poll_at(&ctx, until - Duration::from_millis(1)).unwrap();
    assert!(w.working());
    assert_eq!(w.pending.unwrap().1, until);
    w.writer.expect_written();
    assert_eq!(
        w.poll_at(&ctx, until).unwrap_err().kind(),
        io::ErrorKind::TimedOut
    );
    w.pending = Some((Expect::Reload, Instant::now()));
    w.poll(&ctx);
    assert!(!w.working() && !w.available() && !w.message.is_empty());
    w.send(Action::Manage(1));
    assert!(!w.working());
}
#[test]
fn delayed_requests_do_not_survive_a_long_host_pause_or_clock_reversal() {
    let r = Request::new(Action::Reload);
    assert!(r.fresh(r.sent));
    assert!(!r.fresh(r.sent + REQUEST_LIMIT));
    assert!(!r.fresh(r.sent - Duration::from_secs(1)));
    assert!(REQUEST_LIMIT + HOTKEY_LIMIT < REPLY_LIMIT);
}
