use super::*;
#[test]
fn selection_does_not_authorize_automatic_reads_or_reuse_old_results() {
    let mut lib = Library::default();
    let mut lyrics = Lyrics::default();
    lib.add(PathBuf::from(r"D:\Тестовая папка"));
    lib.add(PathBuf::from(r"d:\тестовая папка"));
    assert_eq!(lib.folders.len(), 1);
    assert!(!lib.enabled && lib.work.is_none());
    lib.set_enabled(true, &mut lyrics);
    let cancelled = Arc::new(AtomicBool::new(false));
    let (_tx, rx) = mpsc::channel();
    lib.work = Some(Work {
        stop: cancelled.clone(),
        rx,
    });
    lib.set_enabled(false, &mut lyrics);
    assert!(cancelled.load(Ordering::Relaxed));
    assert!(!lib.enabled && lib.work.is_none());
    assert!(lib.cache.is_empty());
}
#[test]
fn manual_open_wins_while_old_search_is_finishing() {
    let mut lib = Library::default();
    let mut lyrics = Lyrics::default();
    let stop = Arc::new(AtomicBool::new(false));
    let (tx, rx) = mpsc::channel();
    lib.work = Some(Work {
        stop: stop.clone(),
        rx,
    });
    lib.manual(&mut lyrics, Lyrics::parse("[00:00]Вручную"));
    assert!(stop.load(Ordering::Relaxed));
    assert!(tx.send(Reply::Search(Cache::default(), Ok(None))).is_err());
    assert_eq!(lyrics.current(0), Some("Вручную"));
    assert!(lib.manual_override);
}
#[test]
fn per_song_delay_survives_cache_clear_and_never_bleeds_into_new_song() {
    let mut lib = Library::default();
    let a = Song::new("Маркер 1", "Образец", "", 120).unwrap();
    let b = Song::new("Маркер 2", "Образец", "", 120).unwrap();
    lib.set_offset(&a, 250);
    assert_eq!(lib.offset(&b), 0);
    lib.cache.clear();
    assert_eq!(lib.offset(&a), 250);
    lib.set_offset(&a, 0);
    assert_eq!(lib.offset(&a), 0);
}

#[test]
fn replacing_a_track_discards_queued_result_before_paint() {
    let mut lib = Library::default();
    lib.add(r"D:\Метки".into());
    let mut lyrics = Lyrics::default();
    lib.set_enabled(true, &mut lyrics);
    lib.set_track(Song::new("Тест 1", "", "", 0));
    let (tx, rx) = mpsc::channel();
    lib.work = Some(Work {
        stop: Arc::new(AtomicBool::new(false)),
        rx,
    });
    let found = Found {
        doc: Lyrics::parse("[00:00]Ранее"),
        name: "Тест 1.lrc".into(),
    };
    assert!(
        tx.send(Reply::Search(Cache::default(), Ok(Some(found))))
            .is_ok()
    );
    lib.set_track(Song::new("Тест 2", "", "", 0));
    lib.tick(&mut lyrics);
    assert!(lyrics.rows.is_empty() && lib.work.is_none());
}
#[test]
fn revoked_grant_clears_automatic_text_and_remembers_manual_choice() {
    let mut lib = Library::default();
    let mut doc = Lyrics::default();
    lib.add(r"D:\Синтетика".into());
    lib.set_enabled(true, &mut doc);
    doc = Lyrics::parse("[00:00]Автоматически");
    lib.set_enabled(false, &mut doc);
    assert!(doc.rows.is_empty());
    lib.manual(&mut doc, Lyrics::parse("[00:00]Вручную"));
    lib.set_enabled(true, &mut doc);
    lib.set_enabled(false, &mut doc);
    assert_eq!(doc.current(0), Some("Вручную"));
}

#[test]
fn adding_another_root_requires_fresh_queue_permission_and_restarts_after_close() {
    let mut lib = Library::default();
    let mut lyrics = Lyrics::default();
    lib.add(r"D:\Стенд\CloudMusic".into());
    lib.set_enabled(true, &mut lyrics);
    lib.queue_grant = true;
    lib.add(r"D:\Другой\CloudMusic".into());
    assert!(!lib.queue_grant);
    lib.close(&mut lyrics);
    lib.set_enabled(false, &mut lyrics);
    lib.set_enabled(true, &mut lyrics);
    assert!(!lib.manual_override && lib.pending);
}
#[test]
fn test_mode_prevents_dispatch_even_if_an_explicit_grant_is_simulated() {
    let mut lib = Library::default();
    lib.add(r"D:\Стенд".into());
    let mut lyrics = Lyrics::default();
    lib.set_enabled(true, &mut lyrics);
    lib.set_track(Song::new("Заглушка", "Пример", "", 42));
    lib.tick(&mut lyrics);
    assert!(!lib.busy() && lyrics.rows.is_empty());
    assert!(lib.cache.is_empty());
}
