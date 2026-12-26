//! Per-list recognition defaults from DeskBox TodoSettingsSlice. No source
//! text, opt-in or external account information is stored in this record.
use super::*;
use egui::DragValue;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default)]
pub(in crate::extras) struct Preferences {
    pub(in crate::extras) enabled: bool,
    pub(super) month_first: bool,
    pub(super) morning: u16,
    pub(super) noon: u16,
    pub(super) afternoon: u16,
    pub(super) evening: u16,
    pub(super) bedtime: u16,
}

impl Default for Preferences {
    fn default() -> Self {
        Self {
            enabled: true,
            month_first: false,
            morning: 540,
            noon: 720,
            afternoon: 900,
            evening: 1200,
            bedtime: 1320,
        }
    }
}

impl Preferences {
    pub(in crate::extras) fn standard(&self) -> bool {
        *self == Self::default()
    }

    pub(in crate::extras) fn read<'de, D: serde::Deserializer<'de>>(
        data: D,
    ) -> Result<Self, D::Error> {
        let mut prefs = Self::deserialize(data)?;
        let defaults = Self::default();
        for (minute, fallback) in [
            (&mut prefs.morning, defaults.morning),
            (&mut prefs.noon, defaults.noon),
            (&mut prefs.afternoon, defaults.afternoon),
            (&mut prefs.evening, defaults.evening),
            (&mut prefs.bedtime, defaults.bedtime),
        ] {
            if *minute >= 1440 {
                *minute = fallback;
            }
        }
        Ok(prefs)
    }

    pub(in crate::extras) fn controls(&mut self, ui: &mut Ui) {
        ui.checkbox(&mut self.enabled, "Распознавать сроки в новых задачах");
        ui.add_enabled_ui(self.enabled, |ui| {
            ui.checkbox(
                &mut self.month_first,
                "В записи 03/04 сначала предлагать 4 марта",
            )
            .on_hover_text("Для неоднозначной даты всегда требуется выбор.");
            ui.weak("Время по умолчанию, если час не указан");
            egui::Grid::new("task-period-times")
                .num_columns(2)
                .show(ui, |ui| {
                    for (title, minute) in [
                        ("Утром", &mut self.morning),
                        ("В полдень", &mut self.noon),
                        ("Днём", &mut self.afternoon),
                        ("Вечером", &mut self.evening),
                        ("Перед сном", &mut self.bedtime),
                    ] {
                        ui.label(title);
                        ui.horizontal(|ui| {
                            let (mut h, mut m) = (*minute / 60, *minute % 60);
                            for (v, max) in [(&mut h, 23), (&mut m, 59)] {
                                if max == 59 {
                                    ui.label(":");
                                }
                                ui.add(
                                    DragValue::new(v)
                                        .range(0..=max)
                                        .custom_formatter(|n, _| format!("{n:02.0}")),
                                );
                            }
                            *minute = h * 60 + m;
                        });
                        ui.end_row();
                    }
                });
        });
        if ui.small_button("Вернуть настройки распознавания").clicked()
        {
            *self = Self::default();
        }
    }
}
