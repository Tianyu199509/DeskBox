use super::*;
use std::collections::HashMap;
use std::time::{Duration, SystemTime};

#[derive(Default)]
struct Synthetic {
    files: HashMap<PathBuf, Vec<u8>>,
    dirs: HashMap<PathBuf, u64>,
    reads: Vec<PathBuf>,
    lists: usize,
    revision: u64,
}
impl Synthetic {
    fn put(&mut self, path: &str, body: &str) {
        let p = PathBuf::from(path);
        for dir in p.ancestors().skip(1) {
            self.dirs.entry(dir.to_owned()).or_default();
        }
        *self.dirs.entry(p.parent().unwrap().to_owned()).or_default() += 1;
        self.files.insert(p, body.as_bytes().to_vec());
    }
}
impl Source for Synthetic {
    fn read_player_cache(&mut self, path: &Path) -> Option<Vec<u8>> {
        self.read(path)
    }
    fn temp_name(&self, id: &str) -> Option<String> {
        (id == "44").then(|| "a".repeat(32))
    }
    fn stamp(&self, path: &Path) -> Option<Stamp> {
        let size = self
            .dirs
            .get(path)
            .copied()
            .or_else(|| self.files.get(path).map(|b| b.len() as u64))?;
        Some((
            size,
            SystemTime::UNIX_EPOCH + Duration::from_secs(self.revision),
        ))
    }
    fn list(
        &mut self,
        path: &Path,
        remaining: usize,
        _stop: &AtomicBool,
    ) -> Result<Vec<PathBuf>, ()> {
        self.lists += 1;
        Ok(self
            .files
            .keys()
            .filter(|p| p.parent() == Some(path))
            .take(remaining)
            .cloned()
            .collect())
    }
    fn read(&mut self, path: &Path) -> Option<Vec<u8>> {
        self.reads.push(path.to_owned());
        self.files.get(path).cloned()
    }
}
fn song() -> Song {
    Song::new("Макет (Live)", "Сектор / Друг", "Стенд", 125).unwrap()
}
fn folders() -> Vec<PathBuf> {
    vec!["Лево".into(), "Право".into()]
}
fn lookup(fs: &mut Synthetic, cache: &mut Cache, q: &Song, at: u64) -> Option<Found> {
    cache
        .find(
            fs,
            q,
            &folders(),
            Duration::from_secs(at),
            &AtomicBool::new(false),
        )
        .unwrap()
}
#[test]
fn disabled_or_cancelled_never_enumerates_or_opens() {
    let mut fs = Synthetic::default();
    fs.put("Лево/Макет.lrc", "[00:01]Тест");
    let mut c = Cache::default();
    assert!(
        c.find(
            &mut fs,
            &song(),
            &[],
            Duration::ZERO,
            &AtomicBool::new(false)
        )
        .unwrap()
        .is_none()
    );
    assert!(
        c.find(
            &mut fs,
            &song(),
            &folders(),
            Duration::ZERO,
            &AtomicBool::new(true)
        )
        .is_err()
    );
    assert!(fs.reads.is_empty() && fs.lists == 0);
    assert!(Song::new("", "Группа", "Альбом", 0).is_none());
    assert!(Song::new("Медиаплеер", "", "", 0).is_none());
}
#[test]
fn folder_priority_double_extension_and_translation_suffix() {
    let mut fs = Synthetic::default();
    fs.put("Лево/Сектор - Макет.flac.lrc", "[00:01]Левый");
    fs.put("Лево/Сектор - Макет.flac_ts.lrc", "[00:01.20]Дубль");
    fs.put("Лево/Сектор - Макет.flac_roma.lrc", "[00:01]Пропустить");
    fs.put("Право/Сектор - Макет.yrc", "[1000,80]Правый");
    let mut c = Cache::default();
    let r = lookup(&mut fs, &mut c, &song(), 0).unwrap();
    assert_eq!(r.doc.current(1000), Some("Левый\nДубль"));
    assert_eq!(fs.reads.len(), 2);
    let r = c
        .find(
            &mut fs,
            &song(),
            &[PathBuf::from("Право")],
            Duration::ZERO,
            &AtomicBool::new(false),
        )
        .unwrap()
        .unwrap();
    assert_eq!(r.doc.current(1000), Some("Правый"));
}
#[test]
fn filename_duration_album_artist_and_malformed_candidate_fallback() {
    let mut fs = Synthetic::default();
    fs.put("Лево/Lyrics/Чужой - Макет.lrc", "[00:01]Не этот");
    fs.put(
        "Лево/Сектор - Макет - 125 - Стенд_qm.qrc",
        "неподдерживаемый контейнер",
    );
    fs.put(
        "Лево/Сектор/Стенд/01. Макет - Сектор.ogg.lrcx",
        "[00:01]Выбран",
    );
    fs.put(
        "Лево/Сектор - Макет - 345 - Стенд_qm.qrc",
        "[00:01]Иное время",
    );
    fs.put("Лево/Макет_tr.lrc", "[00:01]Сосед");
    let hit = lookup(&mut fs, &mut Cache::default(), &song(), 0).unwrap();
    assert_eq!(hit.doc.current(1000), Some("Выбран"));
    assert!(
        !fs.reads
            .iter()
            .any(|p| p.to_string_lossy().contains("Чужой"))
    );
}
#[test]
fn no_escape_by_metadata_and_no_audio_or_romaji_reads() {
    let roots = folders();
    let query = Song::new("Макет", r"..\выход", r"C:\иной", 0).unwrap();
    let dirs = directories(&roots, &query);
    assert!(
        dirs.iter()
            .all(|p| roots.iter().any(|r| p.starts_with(r)) && !p.to_string_lossy().contains(".."))
    );
    let mut fs = Synthetic::default();
    for path in [
        "Лево/Макет.lrc.mp3",
        "Лево/Макет.roma.yrc",
        "Лево/Макет_qmts.lrc",
        "Лево/Макет.wav",
    ] {
        fs.put(path, "[00:01]Метка");
    }
    assert!(lookup(&mut fs, &mut Cache::default(), &query, 0).is_none());
    assert!(fs.reads.is_empty());
}
#[test]
fn memory_cache_refreshes_on_changes_and_expires() {
    let mut fs = Synthetic::default();
    fs.put("Лево/Макет.lrc", "[00:01]Вариант 1");
    let mut cache = Cache::default();
    for t in [0, 1, 3600] {
        assert!(lookup(&mut fs, &mut cache, &song(), t).is_some());
    }
    assert_eq!(fs.reads.len(), 1);
    fs.put("Лево/Макет.lrc", "[00:01]Вариант 2");
    fs.revision += 1;
    assert_eq!(
        lookup(&mut fs, &mut cache, &song(), 7200)
            .unwrap()
            .doc
            .current(1000),
        Some("Вариант 2")
    );
    assert_eq!(fs.reads.len(), 2);
    lookup(&mut fs, &mut cache, &song(), 7200 + 30 * 86400);
    assert_eq!(fs.reads.len(), 3);
    cache.clear();
    assert!(cache.is_empty());
}
#[test]
fn negative_cache_expires_and_new_file_wins_immediately() {
    let mut fs = Synthetic::default();
    fs.put("Лево/Другое.lrc", "[00:01]Другой");
    let mut cache = Cache::default();
    for t in [0, 86399] {
        assert!(lookup(&mut fs, &mut cache, &song(), t).is_none());
    }
    assert_eq!(fs.lists, 1);
    assert!(lookup(&mut fs, &mut cache, &song(), 86400).is_none());
    assert_eq!(fs.lists, 2);
    fs.put("Лево/Макет.lrc", "[00:01]Есть");
    assert!(lookup(&mut fs, &mut cache, &song(), 86401).is_some());
}
#[test]
fn lru_and_directory_index_limits() {
    let mut fs = Synthetic::default();
    let mut cache = Cache::default();
    for n in 0..25 {
        fs.put(&format!("Лево/Серия {n}.lrc"), "[00:01]Тест");
    }
    for n in 0..25 {
        let q = Song::new(&format!("Серия {n}"), "", "", 0).unwrap();
        assert!(lookup(&mut fs, &mut cache, &q, n).is_some());
    }
    assert_eq!(fs.lists, 1);
    assert_eq!(cache.len(), 20);
    let q = Song::new("Серия 0", "", "", 0).unwrap();
    assert!(lookup(&mut fs, &mut cache, &q, 601).is_some());
    assert_eq!(fs.reads.len(), 26);
}

#[test]
fn partial_index_cannot_hide_complete_listing_on_next_search() {
    let mut fs = Synthetic::default();
    fs.put("Лево/Один.lrc", "[00:01]A");
    fs.put("Лево/Два.lrc", "[00:02]Б");
    let dir = Path::new("Лево");
    let mut c = Cache::default();
    let stamp = fs.stamp(dir).unwrap();
    let stop = AtomicBool::new(false);
    let mut remaining = 1;
    assert_eq!(
        c.index(&mut fs, dir, stamp, Duration::ZERO, &mut remaining, &stop)
            .unwrap()
            .len(),
        1
    );
    remaining = MAX_SCANNED;
    assert_eq!(
        c.index(&mut fs, dir, stamp, Duration::ZERO, &mut remaining, &stop)
            .unwrap()
            .len(),
        2
    );
}
#[test]
fn exact_numeric_title_is_kept_and_an_artist_name_is_not_a_title() {
    let q = Matcher::new(&Song::new("123 - Проверка", "Группа", "", 65).unwrap());
    assert!(q.score("123 - проверка").is_some());
    assert!(q.score("123 - проверка - группа").is_some());
    let q = Matcher::new(&Song::new("Маяк", "Тест", "", 65).unwrap());
    assert!(q.score("маяк - delivery").is_none());
}
#[test]
fn invalid_file_replaced_by_valid_content_refreshes_negative_entry() {
    let mut fs = Synthetic::default();
    fs.put("Лево/Макет.lrc", "Данных нет");
    let mut c = Cache::default();
    assert!(lookup(&mut fs, &mut c, &song(), 0).is_none());
    fs.files
        .insert("Лево/Макет.lrc".into(), b"[00:00]test".to_vec());
    assert!(lookup(&mut fs, &mut c, &song(), 1).is_some());
}

#[test]
fn cloud_queue_requires_separate_consent_and_never_traverses_to_parent() {
    let mut fs = Synthetic::default();
    let root = PathBuf::from("Стенд/CloudMusic");
    fs.dirs.insert(root.join("Cache"), 1);
    fs.put(
        "Стенд/CloudMusic/webdata/file/playingList",
        r#"{"list":[{"track":{"id":"57","name":"Макет","ar":[{"name":"Сектор"}],"dt":125000}}]}"#,
    );
    fs.put(
        "Стенд/CloudMusic/webdata/lyric/57",
        r#"{"lrc":{"lyric":"[00:01]Образец"}}"#,
    );
    let mut c = Cache::default();
    let stop = AtomicBool::new(false);
    assert!(
        c.find(
            &mut fs,
            &song(),
            std::slice::from_ref(&root),
            Duration::ZERO,
            &stop
        )
        .unwrap()
        .is_none()
    );
    assert!(fs.reads.is_empty());
    c.set_queue(true);
    assert!(
        c.find(
            &mut fs,
            &song(),
            &[root.join("Cache")],
            Duration::ZERO,
            &stop
        )
        .unwrap()
        .is_none()
    );
    assert!(fs.reads.is_empty());
    let doc = c
        .find(
            &mut fs,
            &song(),
            std::slice::from_ref(&root),
            Duration::ZERO,
            &stop,
        )
        .unwrap()
        .unwrap()
        .doc;
    assert_eq!(doc.current(1000), Some("Образец"));
    assert_eq!(doc.duration, Some(125000));
    c.set_queue(false);
    assert!(
        c.find(&mut fs, &song(), &[root], Duration::ZERO, &stop)
            .unwrap()
            .is_none()
    );
    assert_eq!(fs.reads.len(), 2);
}
#[test]
fn queue_identifiers_are_strict_and_temp_text_precedes_legacy() {
    let mut fs = Synthetic::default();
    fs.put("CloudMusic/webdata/file/fmPlay",r#"{"queue":[{"id":"../файл","name":"Макет","artists":[{"name":"Сектор"}]},{"id":44,"name":"Макет","artists":[{"name":"Сектор"}]}]}"#);
    fs.put(
        "CloudMusic/Temp/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
        "[00:00]Предпочтительный",
    );
    fs.put("CloudMusic/Cache/Lyric/44", "[00:00]Другой");
    let mut c = Cache::default();
    c.set_queue(true);
    let hit = c
        .find(
            &mut fs,
            &song(),
            &["CloudMusic".into()],
            Duration::ZERO,
            &AtomicBool::new(false),
        )
        .unwrap()
        .unwrap();
    assert_eq!(hit.doc.current(0), Some("Предпочтительный"));
    assert!(fs.reads.iter().all(|p| !p.to_string_lossy().contains("..")));
}

#[test]
fn missing_roots_must_not_be_cached_as_a_no_match() {
    let mut fs = Synthetic::default();
    let mut c = Cache::default();
    let stop = AtomicBool::new(false);
    assert!(
        c.find(
            &mut fs,
            &song(),
            &["НетДоступа".into()],
            Duration::ZERO,
            &stop
        )
        .is_err()
    );
    assert!(c.is_empty());
}
