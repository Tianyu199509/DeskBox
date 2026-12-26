//! Sample committed window order from the existing UI pass, including when
//! the manager is hidden. No keyboard or global shell hooks are installed.
use super::{native, order};
use crate::{widgets::Key, workspace::Desk};
use std::{
    hash::{DefaultHasher, Hash, Hasher},
    time::{Duration, Instant},
};

#[derive(Default)]
pub(super) struct Layer {
    session: order::Session,
    last: Option<Instant>,
}

pub(super) fn participates(key: Key) -> bool {
    matches!(
        key,
        Key::Panel(_) | Key::Tool(_) | Key::Instance(_) | Key::Bar
    )
}

pub(super) fn enabled(testing: bool, visible: bool, raised: bool) -> bool {
    !testing && visible && !raised
}

impl Desk {
    pub(crate) fn observe_desktop_layer(&mut self) {
        if !enabled(crate::testing(), self.visible, self.raised) {
            // A deliberate raise belongs to Glide's regular viewport builder.
            self.system.layer = Layer::default();
            return;
        }
        if self
            .system
            .layer
            .last
            .is_some_and(|t| t.elapsed() < Duration::from_millis(250))
        {
            return;
        }
        self.system.layer.last = Some(Instant::now());
        let mut catalog = native::Catalog::default();
        for (id, builder, key) in self.windows() {
            let Some(title) = builder.title else {
                continue;
            };
            // A transient launcher can have the same title as a pinned tool.
            // Register exclusions as well, so collisions fail closed.
            let token = participates(key).then(|| {
                let mut hash = DefaultHasher::new();
                id.hash(&mut hash);
                hash.finish()
            });
            catalog.add(title, token);
        }
        native::repair(&mut self.system.layer.session, &catalog);
    }
}
