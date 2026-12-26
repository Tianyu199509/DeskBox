//! Session-scoped opt-in lyric library. Work is cancellable and never shares
//! control of the media player. Derived from DeskBox 1.6.5 LyricsService,
//! © 2026 Tianyu Zhu. GPL-3.0-only.
use super::{
    local::{Cache, Found, MAX_FOLDERS, Song, Source},
    local_files::{self, Disk},
    lyrics::Lyrics,
};
use std::{
    collections::VecDeque,
    path::{Path, PathBuf},
    sync::{
        Arc,
        atomic::{AtomicBool, Ordering},
        mpsc,
    },
    time::Instant,
};

enum Reply {
    Search(Cache, Result<Option<Found>, ()>),
    File(Lyrics),
    Hints(Vec<PathBuf>),
}
struct Work {
    stop: Arc<AtomicBool>,
    rx: mpsc::Receiver<Reply>,
}
impl Drop for Work {
    fn drop(&mut self) {
        self.stop.store(true, Ordering::Relaxed);
    }
}

#[derive(Default)]
pub(super) struct Library {
    pub(super) enabled: bool,
    pub(super) queue_grant: bool,
    pub(super) folders: Vec<PathBuf>,
    pub(super) hints: Vec<PathBuf>,
    pub(super) status: String,
    pub(super) cache: Cache,
    work: Option<Work>,
    manual_override: bool,
    pending: bool,
    current: Option<Song>,
    since: Option<Instant>,
    offsets: VecDeque<(Song, i64)>,
}

impl Library {
    pub(super) fn busy(&self) -> bool {
        self.work.is_some()
    }
    pub(super) fn set_track(&mut self, key: Option<Song>) {
        self.work = None;
        self.manual_override = false;
        self.status.clear();
        self.current = key;
        self.pending = true;
    }
    fn offset(&self, song: &Song) -> i64 {
        self.offsets
            .iter()
            .find(|(q, _)| q == song)
            .map_or(0, |(_, n)| *n)
    }
    fn set_offset(&mut self, song: &Song, ms: i64) {
        self.offsets.retain(|(q, _)| q != song);
        if ms != 0 {
            self.offsets
                .push_front((song.clone(), ms.clamp(-10_000, 10_000)));
            self.offsets.truncate(128);
        }
    }
    pub(super) fn adjust(&mut self, ms: i64) {
        if let Some(key) = self.current.clone() {
            self.set_offset(&key, ms);
        }
    }
    pub(super) fn contains(&self, dir: &Path) -> bool {
        let key = dir.to_string_lossy().replace('/', "\\").to_lowercase();
        self.folders
            .iter()
            .any(|p| p.to_string_lossy().replace('/', "\\").to_lowercase() == key)
    }
    pub(super) fn add(&mut self, dir: PathBuf) {
        if !local_files::local_syntax(&dir) || dir.parent().is_none() {
            self.status = "Выберите локальную папку внутри диска.".into();
        } else if self.contains(&dir) {
            self.status = "Эта папка уже добавлена.".into();
        } else if self.folders.len() >= MAX_FOLDERS {
            self.status = format!("Можно добавить до {MAX_FOLDERS} папок.");
        } else {
            if super::local::supports_queue(&dir) {
                self.queue_grant = false;
            }
            self.folders.push(dir);
            self.status.clear();
        }
    }
    pub(super) fn set_enabled(&mut self, allow: bool, lyrics: &mut Lyrics) {
        self.enabled = allow && !self.folders.is_empty();
        if !self.enabled
            || !self
                .folders
                .iter()
                .any(|dir| super::local::supports_queue(dir))
        {
            self.queue_grant = false;
        }
        self.work = None;
        self.cache.clear();
        self.pending = self.enabled;
        self.manual_override &= !lyrics.rows.is_empty() || lyrics.instrumental;
        self.status.clear();
        if !self.manual_override {
            *lyrics = Lyrics::default();
        }
    }
    pub(super) fn refresh(&mut self, lyrics: &mut Lyrics) {
        self.manual_override = false;
        self.set_enabled(self.enabled, lyrics);
    }
    pub(super) fn clear(&mut self) {
        self.work = None;
        self.cache.clear();
        self.pending = false;
        self.status = "Кэш очищен. Открытый текст оставлен на экране.".into();
    }
    pub(super) fn close(&mut self, lyrics: &mut Lyrics) {
        self.work = None;
        self.manual_override = true;
        self.pending = false;
        self.status.clear();
        *lyrics = Lyrics::default();
    }
    fn install(&self, current: &mut Lyrics, mut doc: Lyrics) {
        doc.adjust = self.current.as_ref().map_or(0, |song| self.offset(song));
        doc.expanded = current.expanded;
        doc.hidden = current.hidden;
        *current = doc;
    }
    fn manual(&mut self, current: &mut Lyrics, doc: Lyrics) {
        self.work = None;
        if doc.error {
            self.status =
                "Не удалось прочитать файл. Нужен открытый текст с метками времени до 2 МБ.".into();
            if current.rows.is_empty() && !current.instrumental {
                current.error = true;
            }
            return;
        }
        self.manual_override = true;
        self.pending = false;
        self.install(current, doc);
        self.status = "Текст выбран вручную.".into();
    }
    fn spawn(&mut self, task: impl FnOnce(&AtomicBool) -> Reply + Send + 'static) {
        self.work = None;
        if crate::testing() {
            return;
        }
        let stop = Arc::new(AtomicBool::new(false));
        let check = stop.clone();
        let (tx, rx) = mpsc::channel();
        let started = std::thread::Builder::new()
            .name("local-lyrics".into())
            .spawn(move || {
                if check.load(Ordering::Relaxed) {
                    return;
                }
                let reply = task(&check);
                if !check.load(Ordering::Relaxed) {
                    let _ = tx.send(reply);
                }
            });
        if started.is_ok() {
            self.work = Some(Work { stop, rx });
        } else {
            self.status = "Не удалось запустить поиск.".into();
        }
    }
    pub(super) fn suggest(&mut self) {
        if self.busy() {
            return;
        }
        self.hints.clear();
        self.status = "Проверяем стандартные папки плееров…".into();
        self.spawn(|stop| Reply::Hints(local_files::detect(stop)));
    }
    pub(super) fn open(&mut self, path: PathBuf) {
        self.status = "Читаем файл…".into();
        self.spawn(move |_| {
            let doc = Disk.read(&path).map_or_else(
                || Lyrics {
                    error: true,
                    ..Default::default()
                },
                |data| Lyrics::from_bytes(&data),
            );
            Reply::File(doc)
        });
    }
    pub(super) fn tick(&mut self, lyrics: &mut Lyrics) {
        if let Some(work) = &self.work {
            let result = work.rx.try_recv();
            if matches!(result, Err(mpsc::TryRecvError::Empty)) {
                return;
            }
            self.work = None;
            match result {
                Ok(Reply::File(doc)) => self.manual(lyrics, doc),
                Ok(Reply::Hints(paths)) => {
                    self.hints = paths;
                    self.status = if self.hints.is_empty() {
                        "Стандартные папки не найдены."
                    } else {
                        "Выберите нужные папки из списка."
                    }
                    .into();
                }
                Ok(Reply::Search(cache, found)) if self.enabled && !self.manual_override => {
                    self.cache = cache;
                    match found {
                        Ok(Some(hit)) => {
                            self.status = format!("Открыт файл «{}»", hit.name);
                            self.install(lyrics, hit.doc);
                        }
                        Ok(None) => self.status = "Совпадений не найдено.".into(),
                        Err(()) => {
                            self.status =
                                "Не все папки удалось проверить. Уточните доступ и размер папок."
                                    .into()
                        }
                    }
                }
                Ok(Reply::Search(..)) => {}
                Err(_) => self.status = "Поиск прерван.".into(),
            }
        }
        if !self.pending || self.manual_override || !self.enabled || crate::testing() {
            return;
        }
        let Some(song) = self.current.clone() else {
            return;
        };
        self.pending = false;
        let folders = self.folders.clone();
        let mut cache = std::mem::take(&mut self.cache);
        cache.set_queue(self.queue_grant);
        let elapsed = self.since.get_or_insert_with(Instant::now).elapsed();
        self.status = "Ищем текст в выбранных папках…".into();
        self.spawn(move |stop| {
            let result = cache.find(&mut Disk, &song, &folders, elapsed, stop);
            Reply::Search(cache, result)
        });
    }
}

#[cfg(test)]
#[path = "library_tests.rs"]
mod tests;
