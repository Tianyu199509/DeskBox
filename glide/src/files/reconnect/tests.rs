// SPDX-License-Identifier: GPL-3.0-only
//! DeskBox ExternalWidgetFolderRenameSyncTests. Isolated fixture folders only.
use super::*;
use crate::model::{Panel, Tab};
use std::fs;

fn sync(layout: &mut Layout, state: &mut State) -> Vec<u64> {
    let ready = probe(roots(layout), state);
    let moved = commit(layout, &ready).unwrap();
    *state = ready.after;
    moved
}
fn two() -> (tempfile::TempDir, Layout, State) {
    let temp = tempfile::tempdir().unwrap();
    let mut layout = Layout::default();
    for (name, file) in [("Один", "а.txt"), ("Два", "б.txt")] {
        let mut tab = Tab::new(temp.path().join(name));
        fs::create_dir(&tab.folder).unwrap();
        let item = tab.folder.join(file);
        fs::write(&item, name).unwrap();
        tab.order.push(item);
        layout.panels.push(Panel::new(tab));
    }
    let mut state = State::default();
    assert!(sync(&mut layout, &mut state).is_empty());
    (temp, layout, state)
}
#[test]
fn offline_rename_heals_the_missing_root_and_keeps_manual_order() {
    let (temp, mut layout, state) = two();
    let mut restart = state.startup();
    let old = temp.path().join("Один");
    let new = temp.path().join("После закрытия");
    fs::rename(&old, &new).unwrap();
    let id = layout.panels[0].tabs[0].id;
    assert_eq!(sync(&mut layout, &mut restart), [id]);
    let tab = &layout.panels[0].tabs[0];
    assert_eq!(tab.folder, new);
    assert_eq!(tab.name, "После закрытия");
    assert_eq!(tab.order, [new.join("а.txt")]);
    assert_eq!(fs::read_to_string(&tab.order[0]).unwrap(), "Один");
    assert!(!old.exists());
    assert!(sync(&mut layout, &mut restart).is_empty());
}
#[test]
fn startup_prefers_existing_path_and_refreshes_the_identity() {
    let (temp, mut layout, state) = two();
    let mut restart = state.startup();
    let old = temp.path().join("Один");
    fs::rename(&old, temp.path().join("Старая папка")).unwrap();
    fs::create_dir(&old).unwrap();
    assert!(sync(&mut layout, &mut restart).is_empty());
    assert_eq!(layout.panels[0].tabs[0].folder, old);
    let new = temp.path().join("Текущая папка");
    fs::rename(&old, &new).unwrap();
    assert_eq!(sync(&mut layout, &mut restart).len(), 1);
    assert_eq!(layout.panels[0].tabs[0].folder, new);
}
#[test]
fn live_swap_resolves_both_tabs_against_one_snapshot() {
    let (temp, mut layout, mut state) = two();
    let a = temp.path().join("Один");
    let b = temp.path().join("Два");
    let tmp = temp.path().join("Промежуточная");
    layout.panels[1].tabs[0].name = "Свой заголовок".into();
    fs::rename(&a, &tmp).unwrap();
    fs::rename(&b, &a).unwrap();
    fs::rename(&tmp, &b).unwrap();
    assert_eq!(sync(&mut layout, &mut state).len(), 2);
    let first = &layout.panels[0].tabs[0];
    let second = &layout.panels[1].tabs[0];
    assert_eq!(first.folder, b);
    assert_eq!(second.folder, a);
    assert_eq!(first.name, "Два");
    assert_eq!(second.name, "Свой заголовок");
    assert_eq!(first.entries().unwrap()[0].path, b.join("а.txt"));
    assert_eq!(second.entries().unwrap()[0].path, a.join("б.txt"));
    assert_eq!(first.order, [b.join("а.txt")]);
    assert_eq!(second.order, [a.join("б.txt")]);
    assert!(sync(&mut layout, &mut state).is_empty());
}
#[test]
fn stale_worker_cannot_override_a_new_manual_mapping() {
    let (temp, mut layout, state) = two();
    fs::rename(temp.path().join("Один"), temp.path().join("Три")).unwrap();
    let pending = probe(roots(&layout), &state);
    layout.panels[0].tabs[0].folder = temp.path().join("Назначено вручную");
    assert!(commit(&mut layout, &pending).is_none());
    assert_eq!(
        layout.panels[0].tabs[0].folder,
        temp.path().join("Назначено вручную")
    );
}
#[test]
fn claimed_and_internal_locations_are_not_taken_over() {
    let (temp, mut layout, state) = two();
    let mut restart = state.startup();
    let path = temp.path().join("Уже подключена");
    fs::rename(temp.path().join("Один"), &path).unwrap();
    fs::rename(
        temp.path().join("Два"),
        temp.path().join(".deskbox-migration-temp"),
    )
    .unwrap();
    layout.panels.push(Panel::new(Tab::new(path)));
    assert!(sync(&mut layout, &mut restart).is_empty());
    assert_eq!(layout.panels[0].tabs[0].folder, temp.path().join("Один"));
    assert_eq!(layout.panels[1].tabs[0].folder, temp.path().join("Два"));
}
#[test]
fn no_recovery_without_the_original_parent_identity() {
    let temp = tempfile::tempdir().unwrap();
    let old = temp.path().join("Папка");
    fs::create_dir_all(old.join("Один")).unwrap();
    let mut layout = Layout::default();
    layout.panels.push(Panel::new(Tab::new(old.join("Один"))));
    let mut state = State::default();
    sync(&mut layout, &mut state);
    let moved = temp.path().join("Уехала");
    fs::rename(&old, &moved).unwrap();
    fs::create_dir(&old).unwrap();
    fs::rename(moved.join("Один"), old.join("Два")).unwrap();
    assert!(sync(&mut layout, &mut state).is_empty());
    assert_eq!(layout.panels[0].tabs[0].folder, old.join("Один"));
}

#[test]
fn late_recreation_of_the_configured_path_cancels_the_whole_startup_batch() {
    let (temp, mut layout, state) = two();
    let first = temp.path().join("Один");
    fs::rename(&first, temp.path().join("Три")).unwrap();
    fs::rename(temp.path().join("Два"), temp.path().join("Четыре")).unwrap();
    let before = roots(&layout);
    let pending = probe(before.clone(), &state.startup());
    assert_eq!(pending.moves.len(), 2);
    fs::create_dir(&first).unwrap();
    assert!(commit(&mut layout, &pending).is_none());
    assert_eq!(roots(&layout), before);
}

#[test]
fn never_follow_a_live_replacement_or_an_unrelated_tree() {
    let (temp, mut layout, mut state) = two();
    let source = temp.path().join("Один");
    let other = temp.path().join("Другая папка");
    fs::create_dir(&other).unwrap();
    fs::rename(&source, other.join("Наша")).unwrap();
    fs::create_dir(&source).unwrap();
    assert!(sync(&mut layout, &mut state).is_empty());
    fs::rename(&source, temp.path().join("Чужая")).unwrap();
    assert!(sync(&mut layout, &mut state).is_empty());
    let mine = temp.path().join("Точно наша");
    fs::rename(other.join("Наша"), &mine).unwrap();
    assert_eq!(sync(&mut layout, &mut state).len(), 1);
    assert_eq!(layout.panels[0].tabs[0].folder, mine);
}
#[test]
fn reject_ambiguous_names_remote_reparse_and_system_ancestors_before_enumeration() {
    assert!(allowed(Path::new(r"Q:\Стенд\Папка")));
    for path in [
        r"Q:\Стенд\..\Чужая",
        r"\\host\share\Папка",
        r"\\?\Q:\Стенд\Папка",
        r"Q:\$Recycle.Bin\Папка",
        r"Q:\Стенд\.glide-rust-abc",
        r"Q:\Стенд\картинка.jpg:ads",
        r"Q:\Стенд\папка.",
        r"Q:\Стенд\.Trashes\Чужая",
        r"Q:\Стенд\VirtualDrops\Папка",
        r"Q:\Стенд\NUL",
    ] {
        assert!(!allowed(Path::new(path)), "{path}");
    }
    assert!(disk::plain(0x10));
    for mask in [4, 0x400, 0x1000, 0x40000, 0x400000] {
        assert!(!disk::plain(0x10 | mask))
    }
    assert!(!disk::plain(0x20));
}

#[test]
fn poll_persists_a_profile_bound_binding_and_reloads_after_offline_rename() {
    use crate::{files::FileView, library::Library, organize::Organizer};
    use std::time::{Duration, Instant};
    let (temp, mut layout, _) = two();
    let profile = temp.path().join("layout.json");
    let ctx = eframe::egui::Context::default();
    let mut lib = Library::new(&ctx);
    let mut rules = Organizer::default();
    let mut view = FileView::default();
    view.set_profile(&profile);
    let deadline = Instant::now() + Duration::from_secs(5);
    while !view.value()["folder_links"].is_string() && Instant::now() < deadline {
        view.poll(&mut layout, &mut lib, &mut rules);
        std::thread::sleep(Duration::from_millis(8));
    }
    let value = view.value();
    let sealed = value["folder_links"]
        .as_str()
        .expect("ожидалась локальная привязка вкладок");
    assert!(!sealed.contains("Один"));
    drop(view);
    let old = temp.path().join("Один");
    let new = temp.path().join("Другая");
    fs::rename(&old, &new).unwrap();
    let mut view = FileView::new(&value);
    view.set_profile(&profile);
    let deadline = Instant::now() + Duration::from_secs(5);
    let id = layout.panels[0].tabs[0].id;
    while Instant::now() < deadline {
        view.poll(&mut layout, &mut lib, &mut rules);
        lib.sync(&layout, &ctx);
        if layout.panels[0].tabs[0].folder == new && lib.rows(id).is_some() {
            break;
        }
        std::thread::sleep(Duration::from_millis(8));
    }
    assert_eq!(layout.panels[0].tabs[0].folder, new);
    assert_eq!(lib.rows(id).unwrap().unwrap()[0].path, new.join("а.txt"));
    assert_ne!(view.value()["folder_links"], value["folder_links"]);
    assert!(!old.exists());
}

#[test]
fn replacement_of_a_verified_destination_before_publish_cannot_hijack_the_tab() {
    let (temp, mut layout, state) = two();
    let folder = temp.path().join("Один");
    let dest = temp.path().join("Переименована");
    fs::rename(&folder, &dest).unwrap();
    let pending = probe(roots(&layout), &state.startup());
    assert_eq!(pending.moves.len(), 1);
    match fs::rename(&dest, temp.path().join("Дальше")) {
        Err(err) => assert!(matches!(err.raw_os_error(), Some(5 | 32)), "{err}"),
        Ok(()) => {
            fs::create_dir(&dest).unwrap();
            assert!(commit(&mut layout, &pending).is_none());
        }
    }
    assert_eq!(layout.panels[0].tabs[0].folder, folder);
}
#[test]
fn live_case_only_rename_keeps_the_exact_disk_spelling() {
    let (temp, mut layout, mut state) = two();
    let a = temp.path().join("Один");
    let b = temp.path().join("ОДИН");
    let tmp = temp.path().join("Промежуточная");
    fs::rename(a, &tmp).unwrap();
    fs::rename(tmp, &b).unwrap();
    assert_eq!(sync(&mut layout, &mut state).len(), 1);
    assert_eq!(layout.panels[0].tabs[0].folder, b);
    assert_eq!(layout.panels[0].tabs[0].name, "ОДИН");
}

#[test]
fn import_holds_the_destination_and_its_parent_only_during_the_worker() {
    let temp = tempfile::tempdir().unwrap();
    let parent = temp.path().join("Входящие");
    let dest = parent.join("Вкладка");
    let other = temp.path().join("Переименованный родитель");
    let renamed = parent.join("Другая вкладка");
    fs::create_dir_all(&dest).unwrap();
    let target = ImportTarget::new(Some(55), &dest);
    let pins = target.hold().unwrap();
    assert!(fs::rename(&dest, &renamed).is_err());
    assert!(fs::rename(&parent, &other).is_err());
    drop(pins);
    fs::rename(&dest, &renamed).unwrap();
    fs::rename(&parent, &other).unwrap();
}
