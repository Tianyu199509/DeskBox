//! ZIP restoration through the real egui confirmation and isolated Windows fixtures.
use super::*;
use serde_json::json;
use std::os::windows::fs::OpenOptionsExt;
use windows_sys::Win32::Storage::FileSystem::FILE_SHARE_READ;
const PAYLOAD: &[u8] = b"fixture from zip";
const NEIGHBOR: &[u8] = b"existing sibling must survive";
struct Case {
    desk: Desk,
    ctx: Context,
    home: tempfile::TempDir,
    src: PathBuf,
    archive: PathBuf,
    old: Vec<u8>,
    zip_bytes: Vec<u8>,
}
fn names(path: &Path) -> Vec<String> {
    let mut list = fs::read_dir(path)
        .unwrap()
        .map(|f| f.unwrap().file_name().to_string_lossy().to_string())
        .collect::<Vec<_>>();
    list.sort();
    list
}
impl Case {
    fn new() -> Self {
        assert!(crate::testing());
        let home = tempfile::Builder::new()
            .prefix("test-zip-")
            .tempdir()
            .unwrap();
        let profile = home.path().join("layout.json");
        let ctx = Context::default();
        let mut defs = FontDefinitions::default();
        for n in ["semi", "symbols"] {
            defs.families.insert(
                FontFamily::Name(n.into()),
                defs.families[&FontFamily::Proportional].clone(),
            );
        }
        ctx.set_fonts(defs);
        let before = Layout {
            extras: json!({"notes":["До восстановления"]}),
            ..Default::default()
        };
        model::save(&profile, &before).unwrap();
        let old = fs::read(&profile).unwrap();
        let src = home.path().join("объект.txt");
        fs::write(&src, PAYLOAD).unwrap();
        let incoming = Layout {
            extras: json!({"notes":[{"body":"После восстановления","files":[src]}]}),
            ..Default::default()
        };
        let archive = home.path().join("набор.zip");
        pack(
            &archive,
            portable(&incoming),
            [src.clone()].into_iter().collect(),
        )
        .unwrap();
        let zip_bytes = fs::read(&archive).unwrap();
        let preview = load(&archive).unwrap();
        assert_eq!(preview.files.len(), 1);
        let mut desk = Desk::new(&ctx, before, profile);
        desk.dialog = Some(Dialog::Restore(Box::new(preview.plan())));
        assert!(!home.path().join("attachments").exists());
        assert!(!home.path().join("snapshots").exists());
        Self {
            desk,
            ctx,
            home,
            src,
            archive,
            old,
            zip_bytes,
        }
    }
    fn attachments(&self) -> PathBuf {
        self.home.path().join("attachments")
    }
    fn snapshots(&self) -> PathBuf {
        self.home.path().join("snapshots")
    }
    fn neighbor(&self) -> PathBuf {
        self.attachments().join("restore-existing")
    }
    fn seed(&self) {
        fs::create_dir_all(self.neighbor()).unwrap();
        fs::write(self.neighbor().join("000-прежний.txt"), NEIGHBOR).unwrap();
    }
    fn untouched(&self) {
        assert_eq!(fs::read(&self.src).unwrap(), PAYLOAD);
        assert_eq!(fs::read(&self.archive).unwrap(), self.zip_bytes);
        if self.neighbor().is_dir() {
            assert_eq!(
                fs::read(self.neighbor().join("000-прежний.txt")).unwrap(),
                NEIGHBOR
            );
        }
        assert!(!names(self.home.path()).iter().any(|n| n.ends_with(".tmp")));
    }
    fn unchanged(&self) {
        assert!(!self.desk.restored);
        assert_eq!(fs::read(&self.desk.path).unwrap(), self.old);
        self.untouched();
    }
    fn snapshot(&self) {
        let dir = self.snapshots();
        let files = names(&dir);
        assert_eq!(files.len(), 1);
        assert!(files[0].starts_with("before-"));
        assert_eq!(
            model::load(&dir.join(&files[0])).unwrap().extras["notes"][0],
            "До восстановления"
        );
    }
    fn frame(&mut self, events: Vec<Event>) -> Vec<(String, Pos2)> {
        let input = RawInput {
            screen_rect: Some(Rect::from_min_size(Pos2::ZERO, vec2(1050., 850.))),
            events,
            ..Default::default()
        };
        let output = self.ctx.run_ui(input, |ui| {
            self.desk.restore_test_modal(ui.ctx());
            self.desk.files.notice.paint(ui);
        });
        let result = output
            .shapes
            .iter()
            .filter_map(|s| match &s.shape {
                Shape::Text(t) => Some((
                    t.galley.text().to_owned(),
                    t.visual_bounding_rect().center(),
                )),
                _ => None,
            })
            .collect();
        output.drop_without_applying_deltas();
        result
    }
    fn ready(&mut self) -> Vec<(String, Pos2)> {
        self.frame(vec![]);
        self.frame(vec![]);
        let labels = self.frame(vec![]);
        assert!(
            labels.iter().any(|(s, _)| s == "Что восстановить?"),
            "{labels:?}"
        );
        assert!(
            labels
                .iter()
                .any(|(s, _)| s.contains("вложения выбранных разделов")),
            "{labels:?}"
        );
        assert!(!self.snapshots().is_dir());
        if self.attachments().is_dir() {
            assert_eq!(names(&self.attachments()), ["restore-existing"])
        }
        self.unchanged();
        labels
    }
    fn click(&mut self, target: &str) {
        let labels = self.ready();
        let pos = labels
            .iter()
            .find(|(s, _)| s == target)
            .unwrap_or_else(|| panic!("{target} {labels:?}"))
            .1;
        self.frame(vec![Event::PointerMoved(pos)]);
        for pressed in [true, false] {
            self.frame(vec![Event::PointerButton {
                pos,
                pressed,
                button: PointerButton::Primary,
                modifiers: Modifiers::NONE,
            }]);
        }
        assert!(self.desk.dialog.is_none());
    }
    fn stage(&self) -> (PathBuf, StageGuard) {
        let (layout, files) = load(&self.archive)
            .unwrap()
            .plan()
            .prepare(&self.desk.layout)
            .unwrap();
        let (l, guard) = Preview { layout, files }.stage(self.home.path()).unwrap();
        let out = PathBuf::from(l.extras["notes"][0]["files"][0].as_str().unwrap());
        assert!(out.starts_with(self.attachments()));
        assert!(out.exists());
        (out, guard)
    }
}
#[test]
fn cancel_button_discards_real_preview_without_extracting() {
    let mut case = Case::new();
    case.click("Отмена");
    assert!(!case.attachments().exists() && !case.snapshots().exists());
    case.unchanged();
}
#[test]
fn cancel_escape_discards_real_preview_without_extracting() {
    let mut case = Case::new();
    case.ready();
    case.frame(vec![Event::Key {
        key: Key::Escape,
        physical_key: Some(Key::Escape),
        pressed: true,
        repeat: false,
        modifiers: Modifiers::NONE,
    }]);
    assert!(case.desk.dialog.is_none());
    assert!(!case.attachments().exists() && !case.snapshots().exists());
    case.unchanged();
}
#[test]
fn apply_commits_real_zip_only_after_confirm_and_preserves_zone_and_neighbor() {
    let mut case = Case::new();
    case.seed();
    case.click("Применить");
    assert!(case.desk.restored, "{}", case.desk.error);
    let restored = model::load(&case.desk.path).unwrap();
    assert_eq!(restored.extras["notes"][0]["body"], "После восстановления");
    let path = Path::new(restored.extras["notes"][0]["files"][0].as_str().unwrap());
    assert!(path.starts_with(case.attachments()) && !path.starts_with(case.neighbor()));
    assert_eq!(fs::read(path).unwrap(), PAYLOAD);
    assert!(
        fs::read_to_string(format!("{}:Zone.Identifier", path.display()))
            .unwrap()
            .contains("ZoneId=3")
    );
    case.snapshot();
    assert_eq!(names(&case.attachments()).len(), 2);
    case.untouched();
}
#[test]
fn locked_destination_blocks_layout_replacement_and_rolls_back() {
    let mut case = Case::new();
    case.seed();
    let lock = fs::File::options()
        .read(true)
        .share_mode(FILE_SHARE_READ)
        .open(&case.desk.path)
        .unwrap();
    case.click("Применить");
    drop(lock);
    assert!(case.desk.error.contains("Не удалось сохранить"));
    assert_eq!(names(&case.attachments()), ["restore-existing"]);
    case.snapshot();
    case.unchanged();
}
#[test]
fn readonly_layout_refuses_save_and_rolls_back_new_files() {
    let mut case = Case::new();
    case.seed();
    let originals = fs::metadata(&case.desk.path).unwrap().permissions();
    let mut readonly = originals.clone();
    readonly.set_readonly(true);
    fs::set_permissions(&case.desk.path, readonly).unwrap();
    case.click("Применить");
    fs::set_permissions(&case.desk.path, originals).unwrap();
    assert!(case.desk.error.contains("Не удалось сохранить"));
    assert_eq!(names(&case.attachments()), ["restore-existing"]);
    case.snapshot();
    case.unchanged();
}
#[test]
fn blocked_attachment_root_preserves_snapshot_and_layout() {
    let mut case = Case::new();
    fs::write(case.attachments(), NEIGHBOR).unwrap();
    case.click("Применить");
    let labels = case.frame(vec![]);
    assert!(
        labels.iter().any(|(s, _)| s.contains("папку вложений")),
        "{labels:?}"
    );
    assert_eq!(fs::read(case.attachments()).unwrap(), NEIGHBOR);
    case.snapshot();
    case.unchanged();
}
#[test]
fn blocked_safety_snapshot_stops_before_new_files() {
    let mut case = Case::new();
    fs::write(case.snapshots(), NEIGHBOR).unwrap();
    case.click("Применить");
    let labels = case.frame(vec![]);
    assert!(
        labels
            .iter()
            .any(|(s, _)| s.contains("Восстановление остановлено")),
        "{labels:?}"
    );
    assert_eq!(fs::read(case.snapshots()).unwrap(), NEIGHBOR);
    assert!(!case.attachments().exists());
    case.unchanged();
}
#[test]
fn zip_open_exclusive_prevents_second_preview_and_all_writes() {
    let case = Case::new();
    let lock = fs::File::options()
        .read(true)
        .share_mode(0)
        .open(&case.archive)
        .unwrap();
    assert!(load(&case.archive).is_err());
    drop(lock);
    assert!(!case.attachments().exists() && !case.snapshots().exists());
    case.unchanged();
}
#[test]
fn rollback_while_staged_attachment_locked_does_not_leave_files() {
    let case = Case::new();
    case.seed();
    let (path, guard) = case.stage();
    let lock = try_lock(&path);
    drop(guard);
    drop(lock);
    case.unchanged();
    assert_eq!(
        names(&case.attachments()),
        ["restore-existing"],
        "locked attachment remained after rollback"
    );
}
#[test]
fn rollback_after_directory_substitution_never_deletes_the_replacement() {
    let case = Case::new();
    case.seed();
    let (path, guard) = case.stage();
    let staged = path.parent().unwrap();
    let moved = case.attachments().join("renamed-test-folder");
    match fs::rename(staged, &moved) {
        Err(err) => {
            assert!(matches!(err.raw_os_error(), Some(5 | 32)));
            drop(guard);
        }
        Ok(()) => {
            fs::create_dir(staged).unwrap();
            let witness = staged.join("witness-test-only.txt");
            fs::write(&witness, NEIGHBOR).unwrap();
            assert!(witness.exists());
            drop(guard);
            case.unchanged();
            assert!(
                witness.exists(),
                "rollback removed unrelated synthetic replacement"
            );
            assert_eq!(fs::read(witness).unwrap(), NEIGHBOR);
        }
    }
}

fn try_lock(path: &Path) -> Option<fs::File> {
    match fs::File::options()
        .read(true)
        .share_mode(FILE_SHARE_READ)
        .open(path)
    {
        Ok(lock) => Some(lock),
        Err(e) => {
            assert!(matches!(e.raw_os_error(), Some(5 | 32)), "{e}");
            None
        }
    }
}

#[test]
fn failed_save_under_two_live_locks_leaves_no_unpublished_attachment() {
    let case = Case::new();
    case.seed();
    let (layout, files) = load(&case.archive)
        .unwrap()
        .plan()
        .prepare(&case.desk.layout)
        .unwrap();
    crate::backup::save_previous(&case.desk.path, &case.desk.layout).unwrap();
    let blocked = fs::File::options()
        .read(true)
        .share_mode(FILE_SHARE_READ)
        .open(&case.desk.path)
        .unwrap();
    let (mut current, guard) = Preview { layout, files }.stage(case.home.path()).unwrap();
    let path = PathBuf::from(current.extras["notes"][0]["files"][0].as_str().unwrap());
    assert!(path.starts_with(case.attachments()));
    assert!(path.exists());
    let hold = try_lock(&path);
    crate::backup::preserve_search(&mut current, &case.desk.layout.extras);
    current.extras["clipboard_pins"] = case.desk.tools.value()["clipboard_pins"].clone();
    current.extras["visible"] = false.into();
    let err = model::save(&case.desk.path, &current).unwrap_err();
    assert!(err.contains("Не удалось сохранить"));
    drop(guard);
    drop(hold);
    drop(blocked);
    case.unchanged();
    case.snapshot();
    assert!(
        !path.exists() && !path.parent().unwrap().exists(),
        "rollback left the attachment and its directory behind"
    );
}
#[test]
fn rollback_preserves_extra_synthetic_file_in_same_temporary_directory() {
    let case = Case::new();
    case.seed();
    let (path, guard) = case.stage();
    let other = path.with_file_name("added-by-another-process-test-only.txt");
    fs::write(&other, NEIGHBOR).unwrap();
    assert_eq!(fs::read(&other).unwrap(), NEIGHBOR);
    let message = guard.abort("Профиль не сохранён".into());
    case.unchanged();
    assert!(!path.exists());
    assert_eq!(
        fs::read(&other).ok().as_deref(),
        Some(NEIGHBOR),
        "rollback removed an unrelated fixture inside its temporary folder"
    );
    assert!(
        message.contains("Профиль не сохранён")
            && message.contains("Не удалось")
            && message.contains(path.parent().unwrap().to_str().unwrap()),
        "{message}"
    );
}

#[test]
fn exclusive_stage_prevents_read_write_and_relocation_until_save() {
    let case = Case::new();
    let (path, guard) = case.stage();
    let dir = path.parent().unwrap();
    assert!(try_lock(&path).is_none());
    assert!(fs::File::open(&path).is_err());
    assert!(fs::File::options().write(true).open(&path).is_err());
    assert!(fs::rename(&path, path.with_file_name("relocation.txt")).is_err());
    assert!(fs::rename(dir, dir.with_file_name("renamed-directory")).is_err());
    assert!(
        fs::rename(
            case.attachments(),
            case.home.path().join("moved-attachments")
        )
        .is_err()
    );
    assert!(guard.commit());
    assert_eq!(fs::read(&path).unwrap(), PAYLOAD);
    assert!(
        fs::read_to_string(format!("{}:Zone.Identifier", path.display()))
            .unwrap()
            .contains("ZoneId=3")
    );
    case.untouched();
}

#[test]
fn collision_with_an_existing_link_after_partial_write_never_takes_ownership() {
    let case = Case::new();
    let locks = replay::guard_home(case.home.path()).unwrap();
    let home = case.attachments();
    let mut pending = staging::Pending::new(locks.last().unwrap(), &home).unwrap();
    let dir = home.join(names(&home).first().unwrap());
    let other = dir.join("001-прежний.txt");
    if let Err(e) = fs::hard_link(&case.src, &other) {
        // Windows normally refuses creating a new hard link under this
        // protected directory. Still exercise a real second-member collision.
        assert!(matches!(e.raw_os_error(), Some(5 | 32)), "{e}");
        assert!(!other.exists());
        fs::write(&other, PAYLOAD).unwrap();
    }
    let entries: Files = vec![
        ("000-новый.txt".to_owned(), b"new".to_vec()),
        ("001-прежний.txt".to_owned(), b"do not replace".to_vec()),
    ]
    .into();
    let cause = pending.write(&entries).unwrap_err();
    let message = pending.abort(cause);
    assert!(message.contains(dir.to_str().unwrap()), "{message}");
    assert_eq!(names(&dir), ["001-прежний.txt"]);
    assert_eq!(fs::read(other).unwrap(), PAYLOAD);
    case.unchanged();
}

#[test]
fn rollback_preserves_an_unrelated_data_stream_when_windows_allows_adding_one() {
    for directory in [false, true] {
        check_other_stream(directory);
    }
}

fn check_other_stream(directory: bool) {
    let case = Case::new();
    let (path, guard) = case.stage();
    let host = if directory {
        path.parent().unwrap()
    } else {
        &path
    };
    let other = format!("{}:extra-test-stream", host.display());
    match fs::write(&other, NEIGHBOR) {
        Ok(()) => {
            assert_eq!(fs::read(&other).unwrap(), NEIGHBOR);
            let message = guard.abort("Ошибка сохранения".into());
            assert_eq!(fs::read(&other).ok().as_deref(), Some(NEIGHBOR));
            assert!(
                message.contains(path.parent().unwrap().to_str().unwrap()),
                "{message}"
            );
        }
        Err(e) => {
            assert!(matches!(e.raw_os_error(), Some(5 | 32)), "{e}");
            drop(guard);
            assert!(!path.exists());
        }
    }
    case.unchanged();
}
