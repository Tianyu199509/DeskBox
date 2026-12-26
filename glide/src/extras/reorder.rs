//! Move visible rows as a block. Hidden slots are invariant. Return the exact
//! old-to-new index map, including for duplicate titles and identical notes.
use super::*;
use std::collections::BTreeSet;

#[derive(Clone, Copy, Debug)]
pub(super) struct Move {
    pub source: usize,
    pub target: usize,
    pub after: bool,
}
#[derive(Clone, Copy)]
struct Payload {
    list: egui::Id,
    source: usize,
}
pub(super) fn grip(ui: &mut Ui, list: egui::Id, index: usize, selected: &mut BTreeSet<usize>) {
    let (r, response) = ui.allocate_exact_size(vec2(16., 22.), Sense::click_and_drag());
    let response = response.on_hover_cursor(egui::CursorIcon::Grab);
    if response.clicked() && !selected.remove(&index) {
        selected.insert(index);
    }
    if selected.contains(&index) {
        ui.painter()
            .rect_filled(r, 4, accent(ui).gamma_multiply(0.2));
    }
    ui.painter().text(
        r.center(),
        Align2::CENTER_CENTER,
        crate::style::GRIP,
        symbols(13.),
        if selected.contains(&index) || response.hovered() {
            accent(ui)
        } else {
            quiet(ui)
        },
    );
    response.dnd_set_drag_payload(Payload {
        list,
        source: index,
    });
    response.on_hover_text("Перетащите строку. Нажмите здесь для группового выбора.");
}
pub(super) fn target(
    ui: &Ui,
    response: egui::Response,
    list: egui::Id,
    index: usize,
) -> Option<Move> {
    let current = response.dnd_hover_payload::<Payload>()?;
    if current.list != list || current.source == index {
        return None;
    }
    let after = ui.input(|i| {
        i.pointer
            .hover_pos()
            .is_some_and(|p| p.y >= response.rect.center().y)
    });
    let y = if after {
        response.rect.bottom()
    } else {
        response.rect.top()
    };
    ui.painter().hline(
        response.rect.x_range(),
        y,
        egui::Stroke::new(2., accent(ui)),
    );
    response.dnd_release_payload::<Payload>().map(|drag| Move {
        source: drag.source,
        target: index,
        after,
    })
}
pub(super) fn apply<T>(
    data: &mut [T],
    visible: &[usize],
    selected: &BTreeSet<usize>,
    request: Move,
) -> Option<Vec<usize>> {
    reorder_slots(data, visible, selected, request, false)
}
pub(super) fn reorder_slots<T>(
    data: &mut [T],
    visible: &[usize],
    selected: &BTreeSet<usize>,
    request: Move,
    physical_slots: bool,
) -> Option<Vec<usize>> {
    if !visible.contains(&request.source)
        || !visible.contains(&request.target)
        || visible.iter().any(|&x| x >= data.len())
        || visible.iter().copied().collect::<BTreeSet<_>>().len() != visible.len()
    {
        return None;
    }
    let multi = selected.contains(&request.source);
    let moving = |i: &usize| {
        if multi {
            selected.contains(i)
        } else {
            *i == request.source
        }
    };
    if moving(&request.target) {
        return None;
    }
    let mut order: Vec<_> = visible.iter().copied().filter(|i| !moving(i)).collect();
    let to = order.iter().position(|i| *i == request.target)? + usize::from(request.after);
    order.splice(to..to, visible.iter().copied().filter(moving));
    if order == visible {
        return None;
    }
    let mut mapped: Vec<_> = (0..data.len()).collect();
    let mut slots = visible.to_vec();
    if physical_slots {
        slots.sort_unstable();
    }
    for (slot, source) in slots.iter().zip(order) {
        mapped[source] = *slot;
    }
    // Bring the expected identity into each slot without cloning the records.
    let mut remaining = mapped.clone();
    for &i in visible {
        while remaining[i] != i {
            let j = remaining[i];
            data.swap(i, j);
            remaining.swap(i, j);
        }
    }
    Some(mapped)
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn parity05_manual_order_uses_projected_task_positions() {
        let mut values = ['a', 'X', 'b', 'c'];
        let map = reorder_slots(
            &mut values,
            &[3, 0, 2],
            &BTreeSet::new(),
            Move {
                source: 2,
                target: 3,
                after: false,
            },
            true,
        )
        .unwrap();
        assert_eq!(values, ['b', 'X', 'c', 'a']);
        assert_eq!(map, [3, 1, 0, 2]);
    }
    #[test]
    fn move_filtered_selection_keeps_hidden_rows_and_identity() {
        let mut values = ['a', 'b', 'c', 'd', 'e', 'f', 'g'];
        let visible = [0, 2, 3, 5, 6];
        let moved = apply(
            &mut values,
            &visible,
            &BTreeSet::from([0, 1, 3]),
            Move {
                source: 0,
                target: 5,
                after: true,
            },
        )
        .unwrap();
        assert_eq!(values, ['c', 'b', 'f', 'a', 'e', 'd', 'g']);
        assert_eq!(moved, [3, 1, 0, 5, 4, 2, 6]);
        assert!(
            apply(
                &mut values,
                &visible,
                &BTreeSet::new(),
                Move {
                    source: 0,
                    target: 1,
                    after: false
                }
            )
            .is_none()
        );
    }
    #[test]
    fn stable_move_in_all_directions_and_duplicate_rows() {
        for from in 0..6 {
            for to in 0..6 {
                for after in [false, true] {
                    let mut rows = [0, 1, 2, 3, 4, 5];
                    let mut expected = rows.to_vec();
                    if from != to {
                        expected.remove(from);
                        let at = expected.iter().position(|&x| x == to).unwrap();
                        expected.insert(at + usize::from(after), from);
                    }
                    let result = apply(
                        &mut rows,
                        &[0, 1, 2, 3, 4, 5],
                        &BTreeSet::new(),
                        Move {
                            source: from,
                            target: to,
                            after,
                        },
                    );
                    assert_eq!(expected, rows);
                    if let Some(ids) = result {
                        for i in 0..6 {
                            assert_eq!(rows[ids[i]], i);
                        }
                    }
                }
            }
        }
    }
}
