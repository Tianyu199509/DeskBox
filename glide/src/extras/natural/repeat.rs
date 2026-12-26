//! Transient recurrence editor for a new task. Only the applied selection
//! moves the start date. Changing individual checkboxes must not move it.
use super::*;

#[derive(Default, Debug, Clone, Copy, PartialEq, Eq)]
pub(super) struct Repetition {
    mode: Repeat,
    interval: u16,
    mask: u8,
}

const DAYS: [&str; 7] = ["Пн", "Вт", "Ср", "Чт", "Пт", "Сб", "Вс"];

impl From<&Task> for Repetition {
    fn from(task: &Task) -> Self {
        Self {
            mode: task.repeat,
            interval: task.every,
            mask: task.weekday_mask,
        }
        .normalized()
    }
}

impl Repetition {
    fn normalized(mut self) -> Self {
        if self.mode != Repeat::Daily || !(2..=365).contains(&self.interval) {
            self.interval = 0;
        }
        self.mask &= if self.mode == Repeat::Weekly { 127 } else { 0 };
        self
    }

    pub(super) fn apply(self, t: &mut Task) {
        let r = self.normalized();
        t.repeat = r.mode;
        t.every = r.interval;
        t.weekday_mask = r.mask;
        if let Some(day) = t.due() {
            let first = match r.mode {
                Repeat::Weekdays => schedule::business_day(day),
                Repeat::Weekly if r.mask != 0 => schedule::masked(day, r.mask),
                _ => None,
            };
            if let Some(first) = first {
                t.date = Some(first.to_string());
            }
        }
    }

    pub(super) fn caption(self) -> String {
        if self.interval > 1 {
            format!("Интервал {} дн.", self.interval)
        } else if self.mask != 0 {
            DAYS.iter()
                .enumerate()
                .filter_map(|(i, label)| (self.mask & (1 << ((i + 1) % 7)) != 0).then_some(*label))
                .collect::<Vec<_>>()
                .join(", ")
        } else {
            self.mode.caption().to_owned()
        }
    }

    pub(super) fn ui(&mut self, ui: &mut Ui) {
        ui.horizontal_wrapped(|ui| {
            for mode in [
                Repeat::None,
                Repeat::Daily,
                Repeat::Weekdays,
                Repeat::Weekly,
                Repeat::Monthly,
            ] {
                ui.selectable_value(&mut self.mode, mode, mode.caption());
            }
        });
        if self.mode == Repeat::Daily {
            self.interval = self.interval.max(1);
            ui.add(
                egui::DragValue::new(&mut self.interval)
                    .range(1..=365)
                    .prefix("Интервал ")
                    .suffix(" дн."),
            );
        } else if self.mode == Repeat::Weekly {
            ui.horizontal_wrapped(|ui| {
                for (i, label) in DAYS.iter().enumerate() {
                    let bit = 1 << ((i + 1) % 7);
                    if ui.selectable_label(self.mask & bit != 0, *label).clicked() {
                        self.mask ^= bit;
                    }
                }
            });
            if self.mask == 0 {
                ui.weak("День недели совпадает со сроком.");
            }
        }
    }
}
