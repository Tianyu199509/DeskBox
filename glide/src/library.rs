//! Folder scans and shell extensions can block. Keep both off the UI thread.
use crate::model::{Entry, Layout, Tab};
use eframe::egui::{self, Context, TextureHandle, ViewportId};
use std::{
    collections::{HashMap, HashSet},
    path::{Path, PathBuf},
    sync::{
        Arc,
        mpsc::{self, Receiver, Sender},
    },
    time::{Duration, Instant},
};

pub type Listing = Result<Arc<Vec<Entry>>, String>;
type Scan = (u64, Listing);
type Icon = (PathBuf, bool, Option<egui::ColorImage>);

pub struct Library {
    scan: Sender<Tab>,
    rows: Receiver<Scan>,
    pending: HashSet<u64>,
    images: Receiver<Icon>,
    request: Sender<(PathBuf, bool)>,
    previews: bool,
    icons: HashMap<PathBuf, Option<TextureHandle>>,
    listings: HashMap<u64, Listing>,
    nested: HashMap<u64, Tab>,
    refresh: Instant,
}
impl Library {
    pub fn new(ctx: &Context) -> Self {
        let (scan, reader) = mpsc::channel::<Tab>();
        let (results, rows) = mpsc::channel();
        let (request, paths) = mpsc::channel::<(PathBuf, bool)>();
        let (textures, images) = mpsc::channel();
        let c = ctx.clone();
        std::thread::spawn(move || {
            for tab in reader {
                if results.send((tab.id, tab.entries().map(Arc::new))).is_err() {
                    break;
                }
                c.request_repaint_of(ViewportId::ROOT);
            }
        });
        let c = ctx.clone();
        std::thread::spawn(move || {
            let mut helper = crate::thumbnails::Worker::default();
            for (path, mode) in paths {
                let icon = helper.icon(&path, mode);
                if textures.send((path, mode, icon)).is_err() {
                    break;
                }
                c.request_repaint_after_for(Duration::from_millis(32), ViewportId::ROOT);
            }
        });
        Self {
            scan,
            rows,
            request,
            previews: false,
            images,
            pending: HashSet::new(),
            icons: HashMap::new(),
            listings: HashMap::new(),
            nested: HashMap::new(),
            refresh: Instant::now(),
        }
    }
    pub fn sync(&mut self, layout: &Layout, ctx: &Context) -> bool {
        let mut changed = false;
        for (id, result) in self.rows.try_iter() {
            self.pending.remove(&id);
            let differs = match (self.listings.get(&id), &result) {
                (Some(Ok(old)), Ok(new)) => {
                    old.len() != new.len()
                        || old.iter().zip(new.iter()).any(|(a, b)| {
                            a.path != b.path
                                || a.is_dir != b.is_dir
                                || a.size != b.size
                                || a.modified != b.modified
                        })
                }
                (Some(Err(a)), Err(b)) => a != b,
                _ => true,
            };
            // Stable Arc identities also keep derived stack listings valid.
            if differs {
                changed = true;
                self.listings.insert(id, result);
            }
        }
        for (path, mode, im) in self.images.try_iter() {
            if mode != self.previews {
                continue;
            }
            self.icons.insert(
                path,
                im.map(|v| ctx.load_texture("shell", v, egui::TextureOptions::LINEAR)),
            );
            changed = true;
        }
        if self.refresh <= Instant::now() {
            self.refresh = Instant::now() + Duration::from_secs(4);
            let mut live = HashSet::new();
            for tab in layout.panels.iter().flat_map(|p| &p.tabs) {
                live.insert(tab.id);
                self.queue(tab);
            }
            self.nested.retain(|parent, _| live.contains(parent));
            for tab in self.nested.values().cloned().collect::<Vec<_>>() {
                live.insert(tab.id);
                self.queue(&tab);
            }
            self.listings.retain(|id, _| live.contains(id));
            if self.icons.len() > 1500 {
                self.icons.clear();
            }
        }
        changed
    }
    fn queue(&mut self, tab: &Tab) {
        if self.pending.insert(tab.id) {
            let _ = self.scan.send(tab.clone());
        }
    }
    /// Track the open subfolder separately, leaving the mapped root and
    /// the root listing used for global search unchanged.
    pub fn nested(&mut self, root: u64, current: Option<&Tab>) {
        let Some(tab) = current else {
            self.nested.remove(&root);
            return;
        };
        if self.nested.get(&root).is_none_or(|old| {
            old.id != tab.id
                || old.sort != tab.sort
                || old.descending != tab.descending
                || old.order != tab.order
        }) {
            self.nested.insert(root, tab.clone());
            self.update(tab);
        }
    }
    pub fn update(&mut self, tab: &Tab) {
        if self.pending.contains(&tab.id) {
            let _ = self.scan.send(tab.clone());
        } else {
            self.queue(tab);
        }
    }
    pub fn rows(&self, id: u64) -> Option<Listing> {
        self.listings.get(&id).cloned()
    }
    pub fn icon(&mut self, path: &Path) -> Option<egui::TextureId> {
        if !self.icons.contains_key(path) {
            self.icons.insert(path.to_owned(), None);
            let _ = self.request.send((path.to_owned(), self.previews));
        }
        self.icons.get(path)?.as_ref().map(|t| t.id())
    }
    pub fn previews(&mut self, on: bool) {
        if self.previews != on {
            self.previews = on;
            self.refresh();
        }
    }
    pub fn refresh(&mut self) {
        self.refresh = Instant::now();
        self.icons.clear();
    }
}
