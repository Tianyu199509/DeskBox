use super::*;

const FIRST: &str = r"C:\Тест\мой файл & (1).pdf";
const NEXT: &str = r"D:\Тест\второй.txt";

struct Fake {
    now: Instant,
    module: Option<Module>,
    fails: bool,
    probes: usize,
    sent: Vec<String>,
}

impl Default for Fake {
    fn default() -> Self {
        Self {
            now: Instant::now(),
            module: Some(Module {
                pid: 8,
                started: 112_000,
                version: (0, 96),
                visible: false,
            }),
            fails: false,
            probes: 0,
            sent: vec![],
        }
    }
}

impl Adapter for Fake {
    fn now(&self) -> Instant {
        self.now
    }

    fn probe(&mut self, _: Option<u32>) -> Option<Module> {
        self.probes += 1;
        self.module
    }

    fn activate(&mut self, path: &Path) -> bool {
        if self.fails {
            return false;
        }
        self.sent.push(path.to_str().unwrap().into());
        true
    }
}

fn enabled() -> Session {
    let mut session = Session::default();
    session.set_enabled(true);
    session
}

#[test]
fn opt_in_is_required_and_disabling_forgets_the_session_without_io() {
    let mut session = Session::default();
    let mut fake = Fake::default();
    assert!(!session.enabled());
    assert_eq!(
        session.click(Click::Toggle(Path::new(FIRST)), &mut fake),
        Outcome::Builtin
    );
    session.set_enabled(true);
    session.click(Click::Switch(Path::new(NEXT)), &mut fake);
    session.click(Click::Close, &mut fake);
    assert_eq!(fake.probes, 0);
    session.click(Click::Toggle(Path::new(FIRST)), &mut fake);
    session.set_enabled(false);
    session.set_enabled(true);
    session.click(Click::Switch(Path::new(NEXT)), &mut fake);
    assert_eq!(fake.probes, 1);
    assert_eq!(fake.sent, [FIRST]);
}

#[test]
fn missing_module_or_unreadable_version_uses_the_builtin_preview() {
    let mut fake = Fake {
        module: None,
        ..Fake::default()
    };
    let mut session = enabled();
    assert_eq!(
        session.click(Click::Toggle(Path::new(FIRST)), &mut fake),
        Outcome::Builtin
    );
    session.click(Click::Switch(Path::new(NEXT)), &mut fake);
    assert_eq!(fake.probes, 1);
    assert!(fake.sent.is_empty());
}

#[test]
fn numeric_file_versions_use_the_cli_floor() {
    for (version, expected) in [
        ((0, 0), false),
        ((0, 90), false),
        ((0, 95), false),
        ((0, 96), true),
        ((0, 102), true),
        ((1, 0), true),
    ] {
        let mut fake = Fake::default();
        fake.module.as_mut().unwrap().version = version;
        let outcome = enabled().click(Click::Toggle(Path::new(FIRST)), &mut fake);
        assert_eq!(outcome == Outcome::Sent, expected, "{version:?}");
        assert_eq!(fake.sent.len(), usize::from(expected));
    }
}

#[test]
fn rapid_switches_do_not_extend_the_300_ms_grace_or_resend_the_same_file() {
    let mut fake = Fake::default();
    let mut session = enabled();
    session.click(Click::Toggle(Path::new(FIRST)), &mut fake);
    session.click(Click::Switch(Path::new(FIRST)), &mut fake);
    fake.now += Duration::from_millis(299);
    session.click(Click::Switch(Path::new(NEXT)), &mut fake);
    fake.now += Duration::from_millis(1);
    session.click(Click::Switch(Path::new(FIRST)), &mut fake);
    fake.module.as_mut().unwrap().visible = true;
    session.click(Click::Switch(Path::new(FIRST)), &mut fake);
    assert_eq!(fake.sent, [FIRST, NEXT]);
}

#[test]
fn changed_case_is_not_a_switch_and_close_uses_the_original_path() {
    let mut fake = Fake::default();
    let mut session = enabled();
    let alternate = PathBuf::from(FIRST.to_uppercase());
    session.click(Click::Toggle(Path::new(FIRST)), &mut fake);
    fake.module.as_mut().unwrap().visible = true;
    session.click(Click::Switch(&alternate), &mut fake);
    assert_eq!(fake.probes, 1);
    session.click(Click::Toggle(&alternate), &mut fake);
    assert!(session.current_path().is_none());
    assert_eq!(fake.sent, [FIRST, FIRST]);
}

#[test]
fn choosing_another_viewer_does_not_send_a_close_or_keep_following() {
    let mut fake = Fake::default();
    let mut session = enabled();
    session.click(Click::Toggle(Path::new(FIRST)), &mut fake);
    session.forget();
    session.click(Click::Switch(Path::new(NEXT)), &mut fake);
    assert_eq!(fake.probes, 1);
    assert_eq!(fake.sent, [FIRST]);
    assert!(session.enabled());
}

#[test]
fn failed_switch_drops_the_session_without_opening_any_other_viewer() {
    let mut fake = Fake::default();
    let mut session = enabled();
    session.click(Click::Toggle(Path::new(FIRST)), &mut fake);
    fake.fails = true;
    assert_eq!(
        session.click(Click::Switch(Path::new(NEXT)), &mut fake),
        Outcome::Ignored
    );
    fake.fails = false;
    session.click(Click::Close, &mut fake);
    assert_eq!(fake.sent, [FIRST]);
    assert!(session.current_path().is_none());
}

#[test]
fn visible_window_follows_then_closes_using_last_successful_path_once() {
    let mut fake = Fake::default();
    let mut session = enabled();
    session.click(Click::Toggle(Path::new(FIRST)), &mut fake);
    fake.module.as_mut().unwrap().visible = true;
    fake.now += Duration::from_secs(2);
    session.click(Click::Switch(Path::new(NEXT)), &mut fake);
    session.click(Click::Close, &mut fake);
    session.click(Click::Close, &mut fake);
    session.click(Click::Switch(Path::new(FIRST)), &mut fake);
    assert_eq!(fake.sent, [FIRST, NEXT, NEXT]);
}

#[test]
fn hidden_window_is_never_reopened_by_close_even_within_grace() {
    for command in [Click::Close, Click::Toggle(Path::new(FIRST))] {
        let mut fake = Fake::default();
        let mut session = enabled();
        session.click(Click::Toggle(Path::new(FIRST)), &mut fake);
        assert_eq!(session.click(command, &mut fake), Outcome::Ignored);
        session.click(Click::Switch(Path::new(NEXT)), &mut fake);
        assert_eq!(fake.sent, [FIRST]);
    }
}

#[test]
fn replacement_process_cannot_inherit_a_switch_or_close() {
    for command in [Click::Switch(Path::new(NEXT)), Click::Close] {
        let mut fake = Fake::default();
        let mut session = enabled();
        session.click(Click::Toggle(Path::new(FIRST)), &mut fake);
        fake.module.as_mut().unwrap().pid += 1;
        fake.module.as_mut().unwrap().visible = true;
        session.click(command, &mut fake);
        assert_eq!(fake.sent, [FIRST]);
    }
}

#[test]
fn reused_pid_does_not_inherit_a_preview() {
    let mut fake = Fake::default();
    let mut session = enabled();
    session.click(Click::Toggle(Path::new(FIRST)), &mut fake);
    fake.module.as_mut().unwrap().started += 10;
    fake.module.as_mut().unwrap().visible = true;
    session.click(Click::Switch(Path::new(NEXT)), &mut fake);
    assert!(session.current_path().is_none());
    assert_eq!(fake.sent, [FIRST]);
}

#[test]
fn failed_activation_does_not_leave_an_active_session() {
    let mut fake = Fake {
        fails: true,
        ..Fake::default()
    };
    let mut session = enabled();
    assert_eq!(
        session.click(Click::Toggle(Path::new(FIRST)), &mut fake),
        Outcome::Builtin
    );
    fake.fails = false;
    session.click(Click::Switch(Path::new(NEXT)), &mut fake);
    assert!(fake.sent.is_empty());
}

#[test]
fn reject_ambiguous_paths_before_any_probe() {
    let mut fake = Fake::default();
    for bad in [
        "",
        r"relative",
        r"C:drive",
        r"\\server\share\x",
        r"\\.\pipe\test",
        r"\\?\C:\test",
        "C:\\bad\rname",
        "C:\\bad\0name",
        "C:\\bad\"name",
        r"C:\bad|cmd",
        r"C:\a:stream",
        r"C:\folder\..\file",
        r"C:\NUL",
        r"C:\Docs\con.txt",
        r"C:\COM1.jpg",
        r"C:\lpt9",
        r"C:\PRN .pdf",
        r"C:\CONOUT$",
    ] {
        enabled().click(Click::Toggle(Path::new(bad)), &mut fake);
    }
    assert_eq!(fake.probes, 0);
    assert!(fake.sent.is_empty());
}

#[test]
fn direct_command_has_a_single_literal_unicode_argument() {
    let exe = Path::new(r"C:\Program Files\PowerToys\WinUI3Apps\PowerToys.Peek.UI.exe");
    let command = activation_command(exe, Path::new(FIRST));
    assert_eq!(command.get_program(), exe);
    assert_eq!(command.get_current_dir(), exe.parent());
    assert_eq!(command.get_args().collect::<Vec<_>>(), [FIRST]);
}

#[test]
fn command_does_not_inherit_search_paths_or_use_the_document_directory() {
    let exe = Path::new(r"C:\Trusted App\PowerToys\WinUI3Apps\PowerToys.Peek.UI.exe");
    let document = Path::new(r"D:\Документы\Имя & ярлык.txt");
    let command = activation_command(exe, document);
    assert_eq!(command.get_program(), exe);
    assert_eq!(command.get_current_dir(), exe.parent());
    assert_eq!(
        command.get_args().collect::<Vec<_>>(),
        [document.as_os_str()]
    );
    let paths = command
        .get_envs()
        .find(|(name, _)| name.eq_ignore_ascii_case("PATH"));
    assert_eq!(
        paths.and_then(|(_, v)| v),
        exe.parent().map(Path::as_os_str)
    );
}

#[test]
fn ambiguous_drive_paths_stop_before_module_discovery() {
    let mut fake = Fake::default();
    for invalid in [
        r"C:\\work\item.txt",
        r"C:\work//item.txt",
        r"C:\work\COM¹.txt",
        r"C:\work\.\item.txt",
    ] {
        assert_eq!(
            enabled().click(Click::Toggle(Path::new(invalid)), &mut fake),
            Outcome::Builtin
        );
    }
    assert_eq!(fake.probes, 0);
    assert!(fake.sent.is_empty());
}
