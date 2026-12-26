//! Non-activating desktop layer policy, adapted from DeskBox 1.6.5
//! (Tianyu Zhu, GPL-3.0-only). No native calls. Ranks run from top to bottom.
use std::collections::{BTreeMap, BTreeSet};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(super) struct Host {
    pub root: usize,
    pub view: usize,
    pub top: bool,
}

#[derive(Debug, PartialEq, Eq)]
pub(super) struct Peer {
    // Pair HWND with the Glide viewport identity to reject recycled handles.
    pub key: u64,
    pub bounds: [i32; 4],
    pub top: bool,
    pub ready: bool,
}

#[derive(Debug, PartialEq, Eq)]
pub(super) struct Frame {
    pub host: Option<Host>,
    pub foreground: usize,
    pub order: Vec<usize>,
    // Unrelated HWNDs are opaque boundaries in order, never in peers.
    pub peers: BTreeMap<usize, Peer>,
}

#[derive(Debug, PartialEq, Eq, Clone, Copy)]
pub(super) enum Kind {
    Lift,
    Release,
    Order,
}

#[derive(Debug, PartialEq, Eq)]
pub(super) struct Batch {
    pub kind: Kind,
    pub windows: Vec<usize>,
    pub after: usize,
}

#[derive(Default)]
pub(super) struct Session {
    lifted: BTreeMap<usize, (u64, Host)>,
    returning: BTreeMap<usize, u64>,
    previous: BTreeMap<(usize, u64), usize>,
    preferred: Option<(usize, u64)>,
}

impl Session {
    // Only a committed batch can create a temporary topmost lease.
    pub fn applied(&mut self, f: &Frame, batch: &Batch) {
        for &h in &batch.windows {
            match batch.kind {
                Kind::Lift => {
                    if let Some(host) = f.host {
                        self.lifted.insert(h, (f.peers[&h].key, host));
                    }
                }
                Kind::Release => {
                    self.returning.insert(h, f.peers[&h].key);
                }
                Kind::Order => {
                    self.returning.remove(&h);
                }
            }
        }
    }

    pub fn next(&mut self, f: &Frame) -> Option<Batch> {
        let ranks: BTreeMap<_, _> = f
            .order
            .iter()
            .copied()
            .enumerate()
            .map(|(i, h)| (h, i))
            .collect();
        if ranks.len() != f.order.len() || ranks.contains_key(&0) {
            return None;
        }
        let same = |h: &usize, key: &u64| f.peers.get(h).is_some_and(|p| p.key == *key);
        // A launcher can temporarily share its title with a desktop viewport.
        // Keep the receipt, but never use it until both identifiers agree.
        self.lifted.retain(|h, (key, _)| {
            let Some(p) = f.peers.get(h) else {
                return ranks.contains_key(h);
            };
            if p.key != *key {
                return false;
            }
            if !p.top {
                // Explorer may have lowered the band before the next sample.
                self.returning.insert(*h, *key);
            }
            p.top
        });
        self.returning.retain(|h, key| same(h, key));
        if let Some((h, key)) = self.preferred
            && !same(&h, &key)
        {
            self.preferred = None;
        }
        let windows: Vec<_> = f
            .order
            .iter()
            .copied()
            .filter(|h| {
                f.peers.get(h).is_some_and(|p| p.ready)
                    && self.lifted.get(h).is_some_and(|(_, owner)| {
                        // A successful native call does not guarantee insertion
                        // above the desktop. Undo a stranded lift before retrying.
                        Some(*owner) != f.host
                            || ranks.get(&owner.root).is_some_and(|pos| ranks[h] > *pos)
                    })
            })
            .collect();
        if !windows.is_empty() {
            return Some(Batch {
                kind: Kind::Release,
                windows,
                after: 0,
            });
        }
        let host = f.host?;
        let boundary = *ranks.get(&host.root)?;
        let app = ranks
            .get(&f.foreground)
            .copied()
            .filter(|_| f.foreground != host.root && !f.peers.contains_key(&f.foreground));
        // Foreground notification can precede the shell's final descent.
        if !host.top && app.is_some_and(|rank| rank > boundary) {
            return None;
        }
        if let Some(peer) = f.peers.get(&f.foreground)
            && peer.ready
            && !peer.top
        {
            self.preferred = Some((f.foreground, peer.key));
        }
        let mut windows = Vec::new();
        for (rank, &h) in f.order.iter().enumerate() {
            let Some(p) = f.peers.get(&h) else {
                continue;
            };
            if !p.ready || p.top && !self.lifted.contains_key(&h) {
                continue;
            }
            let stranded = !host.top
                && h != f.foreground
                && (self.returning.contains_key(&h) || app.is_some_and(|a| rank < a));
            if rank > boundary || stranded {
                windows.push(h);
            }
        }
        if !windows.is_empty() {
            // The shell may have reversed multiple siblings. New peers keep
            // their current relative order after the last known group.
            windows.sort_by_key(|h| {
                self.previous
                    .get(&(*h, f.peers[h].key))
                    .copied()
                    .unwrap_or(usize::MAX)
            });
            let moving: BTreeSet<_> = windows.iter().copied().collect();
            let after = f.order[..boundary]
                .iter()
                .rev()
                .copied()
                .find(|h| !moving.contains(h))
                .unwrap_or(0);
            return Some(Batch {
                kind: if host.top { Kind::Lift } else { Kind::Order },
                windows,
                after,
            });
        }
        if !host.top {
            if let Some(batch) = self.overlap(f, &ranks) {
                return Some(batch);
            }
            self.previous.clear();
            for (&h, p) in &f.peers {
                if p.ready
                    && !p.top
                    && let Some(&rank) = ranks.get(&h)
                {
                    self.previous.insert((h, p.key), rank);
                }
            }
        }
        None
    }

    fn overlap(&self, f: &Frame, ranks: &BTreeMap<usize, usize>) -> Option<Batch> {
        let (h, _) = self.preferred?;
        let p = f.peers.get(&h)?;
        if p.top || !p.ready {
            return None;
        }
        let [l, t, r, b] = p.bounds;
        let mut highest = None;
        for i in (0..*ranks.get(&h)?).rev() {
            let Some(other) = f.peers.get(&f.order[i]) else {
                break;
            };
            if other.top || !other.ready {
                break;
            }
            let [x, y, right, bottom] = other.bounds;
            if x < r && l < right && y < b && t < bottom {
                highest = Some(i);
            }
        }
        let after = highest?.checked_sub(1).map_or(0, |i| f.order[i]);
        Some(Batch {
            kind: Kind::Order,
            windows: vec![h],
            after,
        })
    }
}
