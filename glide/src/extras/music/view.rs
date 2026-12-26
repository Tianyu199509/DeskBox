//! Glide Rust music widget. GPL-3.0-only.
use super::*;

pub(super) struct Appearance {
    pub(super) layout: Layout,
    backdrop: bool,
    hover: bool,
    pub(super) hide_missing: bool,
}
impl Default for Appearance {
    fn default() -> Self {
        Self {
            layout: Layout::Auto,
            backdrop: true,
            hover: true,
            hide_missing: true,
        }
    }
}
impl Appearance {
    pub(super) fn options(&mut self, ui: &mut Ui) {
        ui.menu_button("Вид плеера", |ui| {
            for (value, label) in Layout::OPTIONS {
                if ui
                    .selectable_value(&mut self.layout, value, label)
                    .clicked()
                {
                    ui.close();
                }
            }
            ui.separator();
            ui.checkbox(&mut self.backdrop, "Фон в цвет обложки");
            ui.checkbox(&mut self.hover, "Оживлять обложку при наведении");
            ui.checkbox(&mut self.hide_missing, "Скрывать время без данных плеера");
        });
    }
}
impl Media {
    pub(super) fn header(&self, ui: &mut Ui, track: &Track, layout: Layout, height: f32) {
        let color = self
            .cover
            .as_ref()
            .filter(|_| self.appearance.backdrop)
            .map_or_else(|| well(ui), |(_, color)| *color);
        egui::Frame::new()
            .inner_margin(7)
            .corner_radius(14)
            .fill(color)
            .show(ui, |ui| {
                let w = ui.available_width().max(1.);
                ui.set_min_width(w);
                let record = matches!(layout, Layout::Vertical | Layout::Horizontal);
                let art = |ui: &mut Ui, side: f32| {
                    let side = side.min(w);
                    let (r, response) = ui.allocate_exact_size(vec2(side, side), Sense::hover());
                    let hover = ui
                        .ctx()
                        .animate_bool(response.id, self.appearance.hover && response.hovered());
                    let center = r.center();
                    let radius = side * (0.47 + hover * 0.025);
                    let outer = if self.spectrum.halo() {
                        radius * 0.74
                    } else {
                        radius
                    };
                    self.spectrum.ring(ui, center, radius);
                    let p = ui.painter();
                    if record {
                        p.circle_filled(center, outer, egui::Color32::from_rgb(25, 27, 34));
                        for i in 0..5 {
                            p.circle_stroke(
                                center,
                                outer * (0.55 + i as f32 * 0.09),
                                egui::Stroke::new(0.7, egui::Color32::from_white_alpha(30)),
                            );
                        }
                        let angle = track
                            .playback
                            .map_or(0., |t| t.position() as f32 / 10_000_000.)
                            * 0.95;
                        let ray = vec2(angle.cos(), angle.sin());
                        p.line_segment(
                            [center + ray * (outer * 0.56), center + ray * (outer * 0.94)],
                            egui::Stroke::new(1.6, egui::Color32::from_white_alpha(90)),
                        );
                        if track.playing {
                            ui.ctx().request_repaint_after(Duration::from_millis(40));
                        }
                    }
                    let radius = if record { outer * 0.5 } else { outer };
                    if let Some((texture, _)) = &self.cover {
                        let rect =
                            egui::Rect::from_center_size(center, vec2(2. * radius, 2. * radius));
                        let corner = if record || self.spectrum.halo() {
                            radius as u8
                        } else {
                            9
                        };
                        egui::Image::new((texture.id(), rect.size()))
                            .corner_radius(corner)
                            .paint_at(ui, rect);
                    } else {
                        p.circle_filled(center, radius, accent(ui).gamma_multiply(0.28));
                        p.text(
                            center,
                            Align2::CENTER_CENTER,
                            "\u{e8d6}",
                            symbols(radius * 0.9),
                            accent(ui),
                        );
                    }
                    if record {
                        p.circle_filled(center, (radius * 0.13).max(1.), well(ui));
                    }
                };
                let labels = |ui: &mut Ui| {
                    ui.add(Label::new(RichText::new(&track.title).font(bold(16.))).truncate())
                        .on_hover_text(&track.title);
                    if !track.artist.is_empty() {
                        ui.add(Label::new(RichText::new(&track.artist).weak()).truncate())
                            .on_hover_text(&track.artist);
                    }
                    if height >= 215. && layout != Layout::Cover && !track.album.is_empty() {
                        ui.add(Label::new(RichText::new(&track.album).small().weak()).truncate())
                            .on_hover_text(&track.album);
                    }
                };
                match layout {
                    Layout::Vertical => {
                        ui.vertical_centered(|ui| {
                            art(ui, w.min((height - 176.).clamp(54., 144.)));
                            labels(ui);
                        });
                    }
                    Layout::Cover if height >= 235. => {
                        ui.vertical_centered(|ui| {
                            art(ui, w.min((height - 176.).clamp(48., 104.)));
                            labels(ui);
                        });
                    }
                    _ => {
                        ui.horizontal(|ui| {
                            let compact = layout == Layout::Cover;
                            let side = (w * 0.32)
                                .min((height - 140.).clamp(34., if record { 96. } else { 68. }));
                            if record || compact {
                                art(ui, side);
                            }
                            let label_width = (w - side - ui.spacing().item_spacing.x).max(1.);
                            ui.vertical(|ui| {
                                ui.set_width(label_width);
                                labels(ui);
                            });
                            if !record && !compact {
                                art(ui, side);
                            }
                        });
                    }
                }
            });
    }
}
impl Library {
    fn show_folders(&mut self, ui: &mut Ui, lyrics: &mut Lyrics) {
        ui.set_max_width(ui.available_width().min(330.));
        ui.weak("Папки по порядку поиска. Учитываются подпапки текстов, исполнителя и альбома.");
        let mut changed = false;
        let mut remove = None;
        let mut promote = None;
        for (i, dir) in self.folders.iter().enumerate() {
            ui.horizontal(|ui| {
                if ui
                    .add_enabled(i > 0, Button::new("↑"))
                    .on_hover_text("Искать в этой папке раньше")
                    .clicked()
                {
                    promote = Some(i);
                }
                if ui
                    .small_button("Убрать")
                    .on_hover_text("Исключить из поиска, сохранив файлы")
                    .clicked()
                {
                    remove = Some(i);
                }
                let path = dir.to_string_lossy();
                ui.add(Label::new(format!("{}. {path}", i + 1)).truncate())
                    .on_hover_text(path.as_ref());
            });
        }
        if let Some(i) = remove {
            self.folders.remove(i);
            changed = true;
        } else if let Some(i) = promote {
            self.folders.swap(i, i - 1);
            changed = true;
        }
        let before = self.folders.len();
        if ui
            .add_enabled(
                !isolated() && before < local::MAX_FOLDERS,
                Button::new("Добавить папку…"),
            )
            .clicked()
            && !isolated()
            && let Some(dir) = rfd::FileDialog::new()
                .set_title("Папка синхронных текстов")
                .pick_folder()
        {
            self.add(dir);
        }
        ui.separator();
        ui.collapsing("Предложить папки плееров", |ui| {
            ui.weak(concat!(
                "По кнопке ниже Glide Rust проверит стандартные пути и настройки папок ",
                "QQ Music, KuGou и NetEase на локальных дисках. ",
                "Папки нужно добавить вручную."
            ));
            if ui
                .add_enabled(
                    !isolated() && !self.busy(),
                    Button::new("Проверить расположения"),
                )
                .clicked()
            {
                self.suggest();
            }
            let mut selected = None;
            ScrollArea::vertical().max_height(152.).show(ui, |ui| {
                for dir in &self.hints {
                    let text = dir.to_string_lossy();
                    ui.horizontal(|ui| {
                        if ui
                            .add_enabled(
                                !self.contains(dir) && self.folders.len() < local::MAX_FOLDERS,
                                Button::new("Добавить"),
                            )
                            .clicked()
                        {
                            selected = Some(dir.clone());
                        }
                        ui.add(Label::new(text.as_ref()).truncate())
                            .on_hover_text(text.as_ref());
                    });
                }
            });
            if let Some(dir) = selected {
                self.add(dir);
            }
        });
        if changed || before != self.folders.len() {
            self.set_enabled(self.enabled, lyrics);
        }
        ui.separator();
        ui.label(format!("В кэше записей — {} из 20", self.cache.len()));
        ui.weak("Тексты, список папок и задержки хранятся в памяти до закрытия приложения.");
        if ui
            .add_enabled(
                !self.cache.is_empty() || self.busy(),
                Button::new("Очистить кэш"),
            )
            .clicked()
        {
            self.clear();
        }
    }
    pub(super) fn menu(&mut self, ui: &mut Ui, lyrics: &mut Lyrics, has_track: bool) {
        ui.menu_button("Текст записи", |ui| {
            self.controls(ui, lyrics, has_track)
        });
    }
    fn controls(&mut self, ui: &mut Ui, lyrics: &mut Lyrics, has_track: bool) {
        ui.set_max_width(ui.available_width().min(330.));
        if ui
            .add_enabled(has_track && !isolated(), Button::new("Открыть файл…"))
            .clicked()
            && !isolated()
            && let Some(path) = rfd::FileDialog::new()
                .add_filter("Синхронный текст", local::EXTENSIONS)
                .pick_file()
        {
            self.open(path);
            ui.close();
        }
        ui.menu_button("Папки и кэш", |ui| self.show_folders(ui, lyrics));
        let mut enabled = self.enabled;
        let hint = concat!(
            "При смене записи искать текст по названию и исполнителю. ",
            "Файлы остаются на компьютере."
        );
        if ui
            .add_enabled(
                !isolated() && !self.folders.is_empty(),
                egui::Checkbox::new(&mut enabled, "Искать в выбранных папках"),
            )
            .on_hover_text(hint)
            .changed()
        {
            self.set_enabled(enabled, lyrics);
        }
        if self.enabled && self.folders.iter().any(|dir| local::supports_queue(dir)) {
            ui.weak("Для файлов без названий можно разрешить чтение очереди в выбранной папке CloudMusic.");
            if ui
                .add_enabled(
                    !isolated(),
                    egui::Checkbox::new(&mut self.queue_grant, "Читать локальную очередь NetEase"),
                )
                .changed()
            {
                self.set_enabled(true, lyrics);
            }
        }
        if self.folders.is_empty() {
            ui.weak("Для автопоиска сначала добавьте папку.");
        }
        if has_track && self.enabled && ui.button("Искать заново").clicked() {
            self.refresh(lyrics);
        }
        if !self.status.is_empty() {
            ui.add(Label::new(RichText::new(&self.status).weak()).wrap());
        }
        if !has_track || (lyrics.rows.is_empty() && !lyrics.instrumental && !lyrics.error) {
            return;
        }
        ui.separator();
        if !lyrics.rows.is_empty() {
            ui.checkbox(&mut lyrics.hidden, "Скрыть для этой записи");
            ui.checkbox(&mut lyrics.expanded, "Показывать соседние строки");
            ui.label("Задержка текста для этой записи");
            let previous = lyrics.adjust;
            ui.add(
                egui::Slider::new(&mut lyrics.adjust, -10_000..=10_000)
                    .step_by(50.)
                    .suffix(" мс"),
            );
            if ui.button("Сбросить задержку").clicked() {
                lyrics.adjust = 0;
            }
            if lyrics.adjust != previous {
                self.adjust(lyrics.adjust);
            }
        }
        if ui.button("Закрыть текст").clicked() {
            self.close(lyrics);
            ui.close();
        }
    }
}

impl Lyrics {
    pub(super) fn show(&self, ui: &mut Ui, p: Timeline) -> Option<Command> {
        if self.error {
            ui.weak("Нужен доступный локальный файл с метками времени до 2 МБ.");
        }
        if self.instrumental && !self.hidden {
            ui.weak("Инструментальная запись");
        }
        if self.hidden || self.rows.is_empty() {
            return None;
        }
        let ms = p.position() / 10_000;
        let active = self.index(ms);
        let mut next = None;
        ui.vertical_centered(|ui| {
            if !self.expanded {
                ui.label(
                    RichText::new(self.current(ms).unwrap_or("…"))
                        .font(bold(15.))
                        .color(accent(ui)),
                );
            } else {
                let center = active.unwrap_or(0);
                for i in center.saturating_sub(2)..(center + 3).min(self.rows.len()) {
                    let line = &self.rows[i].1;
                    if line.is_empty() {
                        continue;
                    }
                    let text = if active == Some(i) {
                        RichText::new(line).font(bold(15.)).color(accent(ui))
                    } else {
                        RichText::new(line).weak()
                    };
                    if p.seek {
                        let time = self.start(i).saturating_mul(10_000).clamp(0, p.length);
                        if ui
                            .link(text)
                            .on_hover_text(format!("Перейти к {}", Timeline::timestamp(time)))
                            .clicked()
                        {
                            next = Some(Command::Seek(p.start.saturating_add(time)));
                        }
                    } else {
                        ui.label(text);
                    }
                }
            }
            if p.length == 0 {
                ui.weak("Время отсчитывается с момента подключения к плееру.");
            }
        });
        next
    }
}

#[cfg(test)]
mod lyric_menu_tests {
    use super::*;
    #[test]
    fn synthetic_menu_lays_out_long_names_and_preserves_consent() {
        let ctx = egui::Context::default();
        let mut lib = Library::default();
        let mut text = Lyrics::parse("[00:01]Метка");
        lib.add(format!("D:\\Стенд\\{}", "Пример".repeat(24)).into());
        lib.status = "Проверяем настройки отображения".into();
        for width in [280., 360.] {
            let output = ctx.run_ui(
                egui::RawInput {
                    screen_rect: Some(egui::Rect::from_min_size(
                        egui::Pos2::ZERO,
                        vec2(width, 760.),
                    )),
                    ..Default::default()
                },
                |ui| {
                    lib.show_folders(ui, &mut text);
                    lib.controls(ui, &mut text, true);
                    assert!(ui.min_rect().width() <= width + 1.);
                },
            );
            output.drop_without_applying_deltas();
        }
        assert!(!lib.busy() && !lib.enabled);
        assert_eq!(text.current(1000), Some("Метка"));
    }
}
