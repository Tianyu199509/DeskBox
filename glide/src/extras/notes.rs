use super::*;
use pulldown_cmark::{Event, Options, Parser, Tag, TagEnd};
use std::{
    collections::{BTreeMap, BTreeSet},
    fs,
    io::{Read, Write},
    path::{Path, PathBuf},
};

#[derive(Clone, Default, Serialize, Deserialize)]
#[serde(default)]
pub(super) struct Note {
    pub body: String,
    pub pinned: bool,
    pub archived: bool,
    pub files: Vec<PathBuf>,
}

impl From<&str> for Note {
    fn from(s: &str) -> Self {
        Self {
            body: s.to_owned(),
            ..Self::default()
        }
    }
}
impl From<String> for Note {
    fn from(body: String) -> Self {
        Self {
            body,
            ..Self::default()
        }
    }
}

pub(super) fn read_notes<'de, D: serde::Deserializer<'de>>(d: D) -> Result<Vec<Note>, D::Error> {
    #[derive(Deserialize)]
    #[serde(untagged)]
    enum Stored {
        Plain(String),
        Rich(Note),
    }
    Ok(Vec::<Stored>::deserialize(d)?
        .into_iter()
        .map(|s| match s {
            Stored::Plain(s) => s.into(),
            Stored::Rich(n) => n,
        })
        .collect())
}
pub(super) fn write_notes<S: serde::Serializer>(notes: &[Note], s: S) -> Result<S::Ok, S::Error> {
    use serde::ser::SerializeSeq;
    let mut seq = s.serialize_seq(Some(notes.len()))?;
    for note in notes {
        if !note.pinned && !note.archived && note.files.is_empty() {
            seq.serialize_element(&note.body)?;
        } else {
            seq.serialize_element(note)?;
        }
    }
    seq.end()
}

pub(super) fn save_markdown(text: &str, status: &mut String) {
    let Some(path) = rfd::FileDialog::new()
        .add_filter("Markdown", &["md"])
        .set_file_name("Запись.md")
        .save_file()
    else {
        return;
    };
    *status = match write_new(&path, text) {
        Ok(()) => "Файл сохранён".into(),
        Err(e) if e.kind() == std::io::ErrorKind::AlreadyExists => {
            "Выберите свободное имя. Исходный файл сохранён.".into()
        }
        Err(e) => format!("Не удалось сохранить файл — {e}"),
    };
}

fn write_new(path: &Path, text: &str) -> std::io::Result<()> {
    let mut file = fs::File::create_new(path)?;
    file.write_all(text.as_bytes())?;
    file.sync_all()
}

pub(super) fn attachments(ui: &mut Ui, files: &mut Vec<PathBuf>, status: &mut String) {
    if ui
        .small_button("Прикрепить файлы…")
        .on_hover_text("Сохранить ссылки на выбранные файлы")
        .clicked()
        && let Some(paths) = rfd::FileDialog::new().pick_files()
    {
        for path in paths {
            if !files.contains(&path) {
                files.push(path);
            }
        }
    }
    let mut remove = None;
    for (i, path) in files.iter().enumerate() {
        ui.horizontal(|ui| {
            if ui
                .small_button("×")
                .on_hover_text("Убрать ссылку. Файл останется на диске.")
                .clicked()
            {
                remove = Some(i);
            }
            let label = path.file_name().unwrap_or_default().to_string_lossy();
            if ui
                .add(
                    Label::new(RichText::new(label).color(accent(ui)))
                        .truncate()
                        .sense(Sense::click()),
                )
                .on_hover_text(format!("Показать в Проводнике\n{}", path.display()))
                .clicked()
                && !isolated()
                && let Err(e) = crate::shell::reveal(path)
            {
                *status = e;
            }
        });
    }
    if let Some(index) = remove {
        files.remove(index);
    }
}

fn markdown(ui: &mut Ui, text: &str) {
    use egui::text::{LayoutJob, TextFormat};
    let mut job = LayoutJob::default();
    let mut style = TextFormat {
        font_id: FontId::proportional(14.),
        color: ui.visuals().text_color(),
        ..Default::default()
    };
    let mut stack = Vec::new();
    let mut indent = 0;
    for event in Parser::new_ext(
        text,
        Options::ENABLE_TASKLISTS | Options::ENABLE_STRIKETHROUGH,
    ) {
        match event {
            Event::Start(tag) => {
                stack.push(style.clone());
                match tag {
                    Tag::Heading { level, .. } => {
                        style.font_id = bold((24. - level as u8 as f32 * 2.).max(15.))
                    }
                    Tag::Strong => style.font_id = bold(style.font_id.size),
                    Tag::Emphasis => style.italics = true,
                    Tag::Strikethrough => style.strikethrough = egui::Stroke::new(1., style.color),
                    Tag::CodeBlock(_) => {
                        style.font_id = FontId::monospace(13.);
                        style.background = well(ui);
                    }
                    Tag::Link { .. } | Tag::Image { .. } => style.color = accent(ui),
                    Tag::BlockQuote(_) => {
                        style.color = quiet(ui);
                        job.append("│  ", 0., style.clone());
                    }
                    Tag::List(_) => indent += 1,
                    Tag::Item => job.append("•  ", (indent - 1).max(0) as f32 * 12., style.clone()),
                    _ => {}
                }
            }
            Event::End(tag) => {
                if let Some(prev) = stack.pop() {
                    style = prev;
                }
                if matches!(tag, TagEnd::List(_)) {
                    indent -= 1;
                }
                if matches!(
                    tag,
                    TagEnd::Paragraph | TagEnd::Heading(_) | TagEnd::Item | TagEnd::CodeBlock
                ) && !job.text.ends_with('\n')
                {
                    job.append("\n", 0., style.clone());
                }
            }
            Event::Text(s) | Event::Html(s) | Event::InlineHtml(s) => {
                job.append(&s, 0., style.clone())
            }
            Event::Code(s) => job.append(
                &s,
                0.,
                TextFormat {
                    font_id: FontId::monospace(13.),
                    background: well(ui),
                    ..style.clone()
                },
            ),
            Event::SoftBreak | Event::HardBreak => job.append("\n", 0., style.clone()),
            Event::TaskListMarker(done) => {
                job.append(if done { "[x] " } else { "[  ] " }, 0., style.clone())
            }
            Event::Rule => job.append("\n──────────\n", 0., style.clone()),
            _ => {}
        }
    }
    ui.add(Label::new(job).wrap().selectable(true));
}

fn read_markdown(path: &Path) -> Result<String, String> {
    let mut text = String::new();
    let limit = 512 * 1024;
    let file = fs::File::open(path).map_err(|e| e.to_string())?;
    file.take(limit + 1)
        .read_to_string(&mut text)
        .map_err(|_| "Нужен файл в UTF-8".to_owned())?;
    if text.len() > limit as usize {
        return Err("Размер файла больше 512 КБ".into());
    }
    Ok(text.trim_start_matches('\u{feff}').to_owned())
}

#[derive(Default)]
pub(super) struct NoteUi {
    filter: String,
    focus: bool,
    preview: bool,
    archive: bool,
    merge: BTreeSet<usize>,
    status: String,
    undo: Option<(usize, Note)>,
    // Folder access is granted for this process only. A restored backup cannot
    // make the app read from an arbitrary local or remote path.
    folder: Option<PathBuf>,
    seen: BTreeMap<PathBuf, (Option<usize>, String)>,
    checked: Option<Instant>,
}

impl NoteUi {
    pub fn reset(&mut self) {
        self.filter.clear();
        self.preview = false;
    }
    fn combine(&mut self, journal: &mut Journal) {
        let mut merged = Note::default();
        for &index in &self.merge {
            if let Some(n) = journal.notes.get(index) {
                if !merged.body.is_empty() {
                    merged.body.push_str("\n\n---\n\n");
                }
                merged.body.push_str(&n.body);
                for path in &n.files {
                    if !merged.files.contains(path) {
                        merged.files.push(path.clone());
                    }
                }
            }
        }
        if !merged.body.is_empty() {
            journal.selected = journal.notes.len();
            journal.notes.push(merged);
        }
        self.merge.clear();
        self.reset();
        self.status = "Готово. Исходные заметки сохранены.".into();
    }

    pub fn refresh(&mut self, j: &mut Journal) {
        let Some(folder) = &self.folder else {
            return;
        };
        if self
            .checked
            .is_some_and(|t| t.elapsed() < Duration::from_secs(10))
        {
            return;
        }
        self.checked = Some(Instant::now());
        let Ok(items) = fs::read_dir(folder) else {
            self.status = "Нет доступа к папке заметок".into();
            return;
        };
        let mut changed = 0;
        let mut total = 0;
        let mut skipped = 0;
        for entry in items.flatten().take(1000) {
            let path = entry.path();
            if !path
                .extension()
                .is_some_and(|e| e.eq_ignore_ascii_case("md"))
                || !entry.file_type().is_ok_and(|t| t.is_file())
            {
                continue;
            }
            if total > 4 * 1024 * 1024 || self.seen.len() >= 100 && !self.seen.contains_key(&path) {
                skipped += 1;
                continue;
            }
            let Ok(text) = read_markdown(&path) else {
                skipped += 1;
                continue;
            };
            total += text.len();
            if text.trim().is_empty() {
                continue;
            }
            let target = match self.seen.get(&path) {
                Some((_, old)) if old == &text => continue,
                Some((Some(i), old)) if j.notes.get(*i).is_some_and(|n| n.body == *old) => Some(*i),
                _ => None,
            };
            let index = if let Some(i) = target {
                if j.notes[i].body != text {
                    j.notes[i].body = text.clone();
                    changed += 1;
                }
                Some(i)
            } else if j.notes.iter().any(|n| n.body == text) {
                // An author-owned note can have identical text. Never claim it
                // as a mirror, even temporarily, when a folder is attached.
                None
            } else {
                j.notes.push(text.clone().into());
                changed += 1;
                Some(j.notes.len() - 1)
            };
            self.seen.insert(path, (index, text));
        }
        if changed != 0 || skipped != 0 {
            self.status = format!("Обновлено {changed} · пропущено {skipped}");
        }
    }

    fn picker(&mut self, ui: &mut Ui, j: &mut Journal) {
        ui.add(
            TextEdit::singleline(&mut self.filter)
                .desired_width(190.)
                .hint_text("Поиск по тексту и #тегам"),
        );
        ui.checkbox(&mut self.archive, "Показать архив");
        let mut ids: Vec<_> = j
            .notes
            .iter()
            .enumerate()
            .filter(|(_, n)| {
                n.archived == self.archive
                    && n.body.to_lowercase().contains(&self.filter.to_lowercase())
            })
            .map(|(i, _)| i)
            .collect();
        ids.sort_by_key(|&i| !j.notes[i].pinned);
        ScrollArea::vertical()
            .id_salt("notes-list")
            .max_height(200.)
            .show(ui, |ui| {
                for i in ids {
                    ui.horizontal(|ui| {
                        let mut selected = self.merge.contains(&i);
                        if ui
                            .checkbox(&mut selected, "")
                            .on_hover_text("Выбрать для объединения")
                            .changed()
                        {
                            if selected {
                                self.merge.insert(i);
                            } else {
                                self.merge.remove(&i);
                            }
                        }
                        let name = format!(
                            "{}{}",
                            if j.notes[i].pinned { "• " } else { "" },
                            title(&j.notes[i].body)
                        );
                        let name = crate::style::ellipsis(ui, &name, bold(13.), 180.);
                        if ui.selectable_value(&mut j.selected, i, name).clicked() {
                            self.preview = false;
                            ui.close();
                        }
                    });
                }
            });
        if ui
            .add_enabled(
                self.merge.len() > 1,
                Button::new(format!("Объединить ({})", self.merge.len())),
            )
            .clicked()
        {
            self.combine(j);
            ui.close();
        }
    }
}

impl Extras {
    pub fn capture(&mut self) {
        let j = &mut self.journal;
        j.selected = j
            .notes
            .iter()
            .position(|n| !n.archived && n.body.trim().is_empty() && n.files.is_empty())
            .unwrap_or_else(|| {
                j.notes.push(Note::default());
                j.notes.len() - 1
            });
        self.note_ui.reset();
        self.note_ui.focus = true;
    }
    pub(super) fn notes(&mut self, ui: &mut Ui) {
        let j = &mut self.journal;
        let state = &mut self.note_ui;
        if j.notes.is_empty() {
            j.notes.push(Note::default());
        }
        j.selected = j.selected.min(j.notes.len() - 1);
        let mut focus = if ui.ctx().viewport_id() == egui::ViewportId::ROOT {
            std::mem::take(&mut state.focus)
        } else {
            false
        };
        ui.horizontal(|ui| {
            let width = (ui.available_width() - 135.).max(40.);
            let name = crate::style::ellipsis(
                ui,
                &title(&j.notes[j.selected].body),
                bold(13.),
                width - 20.,
            );
            ui.menu_button(dropdown(ui, &name), |ui| state.picker(ui, j));
            if ui
                .add(primary(ui, "+"))
                .on_hover_text("Новая заметка")
                .clicked()
            {
                j.selected = j.notes.len();
                j.notes.push(Note::default());
                state.reset();
                focus = true;
            }
            if ui
                .add(symbol_button(
                    ui,
                    if state.preview {
                        "\u{e70f}"
                    } else {
                        "\u{e7b3}"
                    },
                ))
                .on_hover_text(if state.preview {
                    "Править"
                } else {
                    "Предпросмотр Markdown"
                })
                .clicked()
            {
                state.preview = !state.preview;
            }
            ui.menu_button("···", |ui| {
                let note = &mut j.notes[j.selected];
                ui.checkbox(&mut note.pinned, "Закрепить в списке");
                ui.checkbox(&mut note.archived, "В архиве");
                if ui.button("Создать задачу").clicked() && !note.body.trim().is_empty()
                {
                    let mut lines = note.body.trim().lines();
                    let line = lines
                        .next()
                        .unwrap_or_default()
                        .trim_start_matches('#')
                        .trim()
                        .trim_start_matches("- [ ] ")
                        .trim_start_matches("- [x] ");
                    let mut task = Task::parse(line, None, Local::now().naive_local());
                    task.notes = lines.collect::<Vec<_>>().join("\n");
                    task.files = note.files.clone();
                    j.tasks.insert(0, task);
                    self.task_ui.editing = None;
                    self.task_epoch += 1;
                    state.status = "Задача создана. Заметка сохранена.".into();
                    ui.close();
                }
                if ui.button("Скопировать текст").clicked() && !isolated() {
                    ui.ctx().copy_text(note.body.clone());
                    ui.close();
                }
                if ui.button("Сохранить в Markdown…").clicked() {
                    save_markdown(&note.body, &mut state.status);
                    ui.close();
                }
                if ui.button("Открыть Markdown…").clicked()
                    && let Some(path) = rfd::FileDialog::new()
                        .add_filter("Markdown", &["md", "markdown", "txt"])
                        .pick_file()
                {
                    match read_markdown(&path) {
                        Ok(text) => {
                            j.selected = j.notes.len();
                            j.notes.push(text.into());
                            state.reset();
                        }
                        Err(e) => state.status = e,
                    }
                    ui.close();
                }
                if state.folder.is_some() {
                    if ui.button("Отключить папку").clicked() {
                        state.folder = None;
                        state.seen.clear();
                        state.status.clear();
                        ui.close();
                    }
                } else if ui
                    .button("Читать папку Markdown…")
                    .on_hover_text("До 100 файлов UTF-8. Чтение каждые 10 секунд до выхода.")
                    .clicked()
                    && !isolated()
                    && let Some(folder) = rfd::FileDialog::new().pick_folder()
                {
                    state.folder = Some(folder);
                    state.checked = None;
                    state.refresh(j);
                    ui.close();
                }
                if ui.button("Удалить заметку").clicked() {
                    state.undo = Some((j.selected, j.notes.remove(j.selected)));
                    state.merge.clear();
                    for (index, _) in state.seen.values_mut() {
                        *index = index.and_then(|i| {
                            if i == j.selected {
                                None
                            } else {
                                Some(i - usize::from(i > j.selected))
                            }
                        });
                    }
                    if j.notes.is_empty() {
                        j.notes.push(Note::default());
                    }
                    j.selected = j.selected.min(j.notes.len() - 1);
                    self.note_epoch += 1;
                    state.reset();
                    ui.close();
                }
            });
        });
        if state.undo.is_some()
            && ui.small_button("Вернуть удалённую заметку").clicked()
            && let Some((i, note)) = state.undo.take()
        {
            j.selected = i.min(j.notes.len());
            j.notes.insert(j.selected, note);
            state.merge.clear();
            for (index, _) in state.seen.values_mut() {
                *index = index.map(|i| i + usize::from(i >= j.selected));
            }
            self.note_epoch += 1;
        }
        if !state.status.is_empty() {
            ui.horizontal_wrapped(|ui| {
                if ui.small_button("×").clicked() {
                    state.status.clear();
                }
                ui.weak(&state.status);
            });
        }
        let key = (self.note_epoch, j.selected);
        let note = &mut j.notes[j.selected];
        ScrollArea::vertical().id_salt(key).show(ui, |ui| {
            let width = ui.available_width();
            if state.preview {
                markdown(ui, &note.body);
            } else {
                let edit = ui.add(
                    TextEdit::multiline(&mut note.body)
                        .id_salt(key)
                        .frame(egui::Frame::NONE)
                        .desired_width(width)
                        .desired_rows(6)
                        .hint_text("Первая строка станет заголовком…"),
                );
                if focus {
                    edit.request_focus();
                }
            }
            ui.separator();
            attachments(ui, &mut note.files, &mut state.status);
        });
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn capture_prefers_an_empty_note() {
        let mut e =
            Extras::new(&serde_json::json!({"notes":["видно",{"body":"","archived":true}]}));
        e.capture();
        e.capture();
        assert_eq!(e.journal.selected, 2);
        assert_eq!(e.journal.notes.len(), 3);
        assert!(e.note_ui.focus);
    }
    #[test]
    fn markdown_folder_preserves_local_edits_and_never_writes_back() {
        let dir = tempfile::tempdir().unwrap();
        let file = dir.path().join("пример.md");
        write_new(&file, "# Одна").unwrap();
        assert!(write_new(&file, "Две").is_err());
        let mut state = NoteUi {
            folder: Some(dir.path().to_owned()),
            ..Default::default()
        };
        let mut j = Journal::default();
        state.refresh(&mut j);
        assert_eq!(j.notes.len(), 1);
        j.notes[0].body.push_str(" локальная");
        fs::write(&file, "Обновлено").unwrap();
        state.checked = None;
        state.refresh(&mut j);
        assert_eq!(j.notes.len(), 2);
        state.merge.extend([0, 1]);
        state.combine(&mut j);
        assert_eq!(j.notes.len(), 3);
        assert_eq!(j.notes[2].body, "# Одна локальная\n\n---\n\nОбновлено");
        assert_eq!(fs::read_to_string(&file).unwrap(), "Обновлено");
    }
}
