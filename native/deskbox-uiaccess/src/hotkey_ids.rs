//! Session-scoped `RegisterHotKey` ids for the three relay slots.
//!
//! Another process can only forge a `WM_HOTKEY` by naming a live id, so the ids must not
//! be the predictable 1/2/3. They are folded out of the 32-byte session token the helper
//! shares with DeskBox: the token never leaves the two processes, the mapping is fixed for
//! the life of the session (so `SyncHotkeys` re-registers with the same ids), and the host
//! never needs the values because `WM_HOTKEY` arrives only here and the event travels back
//! over the authenticated pipe as a slot number.

/// Application hotkey ids must stay in 0x0000..=0xBFFF (0xC000 and up belong to DLLs).
/// 0 is skipped so "unset" stays distinguishable.
pub const HOTKEY_ID_LOWEST: u32 = 1;
pub const HOTKEY_ID_RANGE: u32 = 0xBFFF;

/// Derives three distinct ids from the 32-byte session token.
///
/// Deterministic. A collision with an earlier slot is resolved by re-hashing with a rising
/// probe, which is guaranteed to terminate: at most two of the 49151 candidates are taken
/// and the probe term sweeps every residue.
pub fn derive_hotkey_ids(session_token: &[u8]) -> [i32; 3] {
    let word = |index: usize| -> u32 {
        let start = (index % 8) * 4;
        u32::from_le_bytes([
            session_token[start],
            session_token[start + 1],
            session_token[start + 2],
            session_token[start + 3],
        ])
    };

    let mut ids = [0i32; 3];
    for idx in 0..3 {
        let mut probe = 0u32;
        let mut candidate = (HOTKEY_ID_LOWEST + word(idx) % HOTKEY_ID_RANGE) as i32;
        while ids[..idx].contains(&candidate) {
            probe += 1;
            let mixed = word(idx + probe as usize * 3).wrapping_add(probe);
            candidate = (HOTKEY_ID_LOWEST + mixed % HOTKEY_ID_RANGE) as i32;
        }

        ids[idx] = candidate;
    }

    ids
}

/// 1-based slot number that owns `id`, or `None` when no live slot does. 0 is never a live
/// id, so it names no slot even before the table has been installed.
pub fn slot_for_hotkey_id(ids: &[i32; 3], id: i32) -> Option<u8> {
    if id < HOTKEY_ID_LOWEST as i32 || id as u32 >= HOTKEY_ID_LOWEST + HOTKEY_ID_RANGE {
        return None;
    }

    ids.iter()
        .position(|live| *live == id)
        .map(|idx| idx as u8 + 1)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn assert_valid(ids: &[i32; 3]) {
        for id in ids {
            assert!(
                (HOTKEY_ID_LOWEST as i32..(HOTKEY_ID_LOWEST + HOTKEY_ID_RANGE) as i32).contains(id),
                "id {id} outside the application range"
            );
        }

        let mut unique = ids.to_vec();
        unique.sort_unstable();
        unique.dedup();
        assert_eq!(3, unique.len(), "slot ids must not collide: {ids:?}");
    }

    #[test]
    fn derived_ids_are_stable_distinct_and_inside_the_application_range() {
        let mut token = [0u8; 32];
        for (i, byte) in token.iter_mut().enumerate() {
            *byte = (i * 7 + 3) as u8;
        }

        // Stable for the life of a session (SyncHotkeys re-registers with the same ids).
        let ids = derive_hotkey_ids(&token);
        assert_eq!(ids, derive_hotkey_ids(&token));
        assert_valid(&ids);
        assert_ne!(ids, [1, 2, 3], "the fixed historical ids must not come back");

        // Degenerate tokens whose slots all hash to the same first candidate still resolve
        // into distinct ids.
        assert_valid(&derive_hotkey_ids(&[0xFFu8; 32]));
        assert_valid(&derive_hotkey_ids(&[0u8; 32]));

        // Another session gets another mapping, so a leaked id is useless next time.
        assert_ne!(ids, derive_hotkey_ids(&[0xABu8; 32]));

        // Every slot index samples a different word, so a token with varied words spreads.
        let varied: [u8; 32] = core::array::from_fn(|i| (i as u8).wrapping_mul(37).wrapping_add(11));
        assert_valid(&derive_hotkey_ids(&varied));
    }

    #[test]
    fn slot_lookup_maps_live_ids_and_rejects_everything_else() {
        let ids = [17, 0x1234, 0xBFFF];
        assert_eq!(slot_for_hotkey_id(&ids, 17), Some(1));
        assert_eq!(slot_for_hotkey_id(&ids, 0x1234), Some(2));
        assert_eq!(slot_for_hotkey_id(&ids, 0xBFFF), Some(3));

        // With nothing installed no id names a slot, historical fixed ids included.
        for id in [0i32, 1, 2, 3, 18, 0x1235, 0x4000] {
            assert_eq!(slot_for_hotkey_id(&[0; 3], id), None);
            assert_eq!(slot_for_hotkey_id(&ids, id), None);
        }
    }
}
