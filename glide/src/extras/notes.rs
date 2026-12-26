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
    #[serde(skip)]
    pub(super) window: Option<Popout>,
    pub body: String,
    pub pinned: bool,
    pub archived: bool,
    pub files: Vec<PathBuf>,
}

#[derive(Clone)]
pub(super) struct Popout {
    id: u64,
    topmost: bool,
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

fn copy_attachment(profile: &Path, src: &Path) -> std::io::Result<PathBuf> {
    const MAX: u64 = 64 << 20;
    let meta = src.symlink_metadata()?;
    if !profile.is_absolute() || !meta.is_file() || meta.len() > MAX {
        return Err(std::io::Error::other("Нужен обычный файл до 64 МБ"));
    }
    let name = src
        .file_name()
        .ok_or_else(|| std::io::Error::other("Нет имени файла"))?;
    let root = profile.with_file_name("attachments");
    fs::create_dir_all(&root)?;
    if !root.symlink_metadata()?.is_dir() {
        return Err(std::io::Error::other("Недоступна папка вложений"));
    }
    let mut input = fs::File::open(src)?.take(MAX + 1);
    let dir = tempfile::Builder::new().prefix("item-").tempdir_in(root)?;
    let dest = dir.path().join(name);
    let mut output = fs::File::create_new(&dest)?;
    if std::io::copy(&mut input, &mut output)? > MAX {
        return Err(std::io::Error::other("Вложение больше 64 МБ"));
    }
    output.sync_all()?;
    let _ = dir.keep();
    Ok(dest)
}

pub(super) fn attachments(
    ui: &mut Ui,
    files: &mut Vec<PathBuf>,
    status: &mut String,
    profile: &Path,
) {
    ui.horizontal_wrapped(|ui| {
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
        if profile.is_absolute()
            && ui
                .small_button("Добавить копию…")
                .on_hover_text(
                    "Копия до 64 МБ в папке профиля. При удалении ссылки файл сохранится.",
                )
                .clicked()
            && !isolated()
            && let Some(src) = rfd::FileDialog::new().pick_file()
        {
            match copy_attachment(profile, &src) {
                Ok(path) => files.push(path),
                Err(e) => *status = format!("Не удалось скопировать вложение — {e}"),
            }
        }
    });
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
    write_paths: BTreeSet<PathBuf>,
    checked: Option<Instant>,
}

fn store_markdown(folder: &Path, body: &str, name: &str) -> Result<PathBuf, String> {
    if body.trim().is_empty() || body.len() > 512 * 1024 {
        return Err("Нужна непустая заметка до 512 КБ".into());
    }
    let mut out = tempfile::Builder::new()
        .prefix(name)
        .suffix(".md")
        .tempfile_in(folder)
        .map_err(|e| e.to_string())?;
    out.write_all(body.as_bytes())
        .and_then(|_| out.as_file().sync_all())
        .map_err(|e| e.to_string())?;
    out.keep().map(|(_, path)| path).map_err(|e| e.to_string())
}

// Keep a recoverable version before replacing a mirrored file. Read the
// original a second time immediately before the atomic rename.
fn replace_markdown(path: &Path, old: &str, text: &str) -> Result<(), String> {
    let folder = path.parent().ok_or("Нет папки")?;
    if text.trim().is_empty()
        || text.len() > 512 * 1024
        || !path
            .symlink_metadata()
            .is_ok_and(|m| m.is_file() && !m.permissions().readonly())
    {
        return Err("Нельзя сохранить заметку в файл".into());
    }
    let mut tmp = tempfile::NamedTempFile::new_in(folder).map_err(|e| e.to_string())?;
    tmp.write_all(text.as_bytes())
        .and_then(|_| tmp.as_file().sync_all())
        .map_err(|e| e.to_string())?;
    let backup = folder.join(".glide-history");
    fs::create_dir_all(&backup).map_err(|e| e.to_string())?;
    if !backup.symlink_metadata().is_ok_and(|m| m.is_dir()) {
        return Err("Нельзя создать резервную копию".into());
    }
    store_markdown(&backup, old, "before-")?;
    if read_markdown(path)? != old {
        return Err("Файл изменился, повторите синхронизацию".into());
    }
    tmp.persist(path).map_err(|e| e.to_string())?;
    Ok(())
}

impl NoteUi {
    fn set_write(&mut self, j: &Journal, enabled: bool) -> Result<(), String> {
        let folder = self.folder.as_deref().ok_or("Нет папки")?;
        let i = j.selected;
        let file = self
            .seen
            .iter()
            .find(|(_, (index, _))| *index == Some(i))
            .map(|(p, _)| p.clone());
        if !enabled {
            if let Some(path) = file {
                self.write_paths.remove(&path);
            }
            return Ok(());
        }
        let path = if let Some(path) = file {
            path
        } else {
            if self.seen.len() >= 100 {
                return Err("Достигнут предел в 100 файлов".into());
            }
            let body = &j.notes[i].body;
            let path = store_markdown(folder, body, "Glide-")?;
            self.seen.insert(path.clone(), (Some(i), body.clone()));
            path
        };
        self.write_paths.insert(path);
        self.checked = None;
        Ok(())
    }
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
        let mut conflicts = 0;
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
            if let Some((Some(i), old)) = self.seen.get(&path)
                && self.write_paths.contains(&path)
                && let Some(local) = j.notes.get(*i).map(|n| &n.body)
                && local != old
            {
                let index = *i;
                if local == &text {
                    self.seen.insert(path, (Some(index), text));
                    continue;
                }
                if old == &text {
                    if replace_markdown(&path, old, local).is_ok() {
                        self.seen.insert(path, (Some(index), local.clone()));
                        changed += 1;
                    } else {
                        // Do not create repeated backups while a file is locked.
                        self.write_paths.remove(&path);
                        skipped += 1;
                        self.status =
                            "Не удалось записать файл. Включите синхронизацию повторно.".into();
                    }
                    continue;
                }
                // Both sides changed. Keep the remote path untouched and
                // continue writing this note only into a new, unique file.
                conflicts += 1;
                self.write_paths.remove(&path);
                if self.seen.len() < 100
                    && let Ok(copy) = store_markdown(folder, local, "Glide-conflict-")
                {
                    self.write_paths.insert(copy.clone());
                    self.seen.insert(copy, (Some(index), local.clone()));
                } else {
                    skipped += 1;
                }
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
        if changed != 0 || skipped != 0 || conflicts != 0 {
            self.status = format!("Обновлено {changed} · пропущено {skipped}");
            if conflicts != 0 {
                self.status.push_str(&format!(
                    " · конфликтов {conflicts}, обе версии сохранены в заметках"
                ));
            }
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
    pub fn note_windows(&self) -> Vec<(u64, egui::ViewportBuilder)> {
        self.journal
            .notes
            .iter()
            .filter_map(|n| {
                let state = n.window.as_ref()?;
                let offset = 24. * ((state.id % 9) as f32);
                let mut builder = egui::ViewportBuilder::default()
                    .with_title("Glide Rust · Заметка")
                    .with_position([170. + offset, 115. + offset])
                    .with_inner_size([420., 340.])
                    .with_min_inner_size([280., 175.])
                    .with_resizable(true)
                    .with_active(!isolated());
                if state.topmost {
                    builder = builder.with_always_on_top();
                }
                Some((state.id, builder))
            })
            .collect()
    }

    pub fn note_popup(&mut self, ui: &mut Ui, id: u64) {
        let Some(i) = self
            .journal
            .notes
            .iter()
            .position(|n| n.window.as_ref().is_some_and(|w| w.id == id))
        else {
            return;
        };
        let note = &mut self.journal.notes[i];
        if ui.input(|inp| inp.viewport().close_requested()) {
            note.window = None;
            ui.ctx().request_repaint_of(egui::ViewportId::ROOT);
            return;
        }
        crate::style::backdrop(ui);
        egui::CentralPanel::default()
            .frame(egui::Frame::new().inner_margin(14))
            .show(ui, |ui| {
                let Some(state) = &mut note.window else {
                    return;
                };
                let mut close = false;
                ui.horizontal_wrapped(|ui| {
                    if ui.checkbox(&mut state.topmost, "Поверх окон").changed() {
                        let lvl = if state.topmost {
                            egui::WindowLevel::AlwaysOnTop
                        } else {
                            egui::WindowLevel::Normal
                        };
                        ui.ctx()
                            .send_viewport_cmd(egui::ViewportCommand::WindowLevel(lvl));
                        ui.ctx().request_repaint_of(egui::ViewportId::ROOT);
                    }
                    if ui.small_button("Закрыть").clicked() {
                        close = true;
                        ui.ctx().request_repaint_of(egui::ViewportId::ROOT);
                    }
                });
                if close {
                    note.window = None;
                }
                ui.separator();
                ScrollArea::vertical().show(ui, |ui| {
                    if ui
                        .add(
                            TextEdit::multiline(&mut note.body)
                                .id_salt(("popout", id))
                                .desired_rows(12)
                                .desired_width(f32::INFINITY)
                                .hint_text("Текст заметки…")
                                .frame(egui::Frame::NONE),
                        )
                        .changed()
                    {
                        ui.ctx().request_repaint_of(egui::ViewportId::ROOT);
                    }
                });
            });
        ui.ctx().request_repaint_after(Duration::from_secs(1));
    }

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
                if ui
                    .button(if note.window.is_some() {
                        "Закрыть отдельное окно"
                    } else {
                        "Открыть отдельно"
                    })
                    .clicked()
                {
                    note.window = if note.window.is_some() {
                        None
                    } else {
                        Some(Popout {
                            id: next_transient_id(),
                            topmost: true,
                        })
                    };
                    ui.ctx().request_repaint_of(egui::ViewportId::ROOT);
                    ui.close();
                }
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
                    let path=state.seen.iter().find(|(_, (i,_))|*i==Some(j.selected)).map(|(p,_)|p);
                    let writing=path.is_some_and(|p|state.write_paths.contains(p));
                    if let Some(p)=path {ui.weak(p.file_name().unwrap_or_default().to_string_lossy());}
                    if ui.button(if writing {"Отключить запись этой заметки"} else {"Синхронизировать эту заметку"})
                        .on_hover_text("Двусторонний обмен до выхода. Предыдущие версии сохраняются в .glide-history, конфликтующие правки — отдельно.")
                        .clicked() && !isolated() {
                        state.status=match state.set_write(j,!writing) {
                            Ok(()) if writing=>"Осталось только чтение".into(),
                            Ok(())=>"Синхронизация каждые 10 секунд до выхода".into(),
                            Err(e)=>e,
                        };
                        ui.close();
                    }
                    if ui.button("Обновить сейчас").clicked(){state.checked=None; state.refresh(j); ui.close();}
                    if ui.button("Отключить папку").clicked() {
                        state.folder = None;
                        state.seen.clear();
                        state.write_paths.clear();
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
                    for (path,(index, _)) in &mut state.seen {
                        if *index==Some(j.selected) {state.write_paths.remove(path);}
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
            attachments(ui, &mut note.files, &mut state.status, &self.profile);
        });
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn copies_are_unique_and_sync_keeps_both_revisions() {
        let dir = tempfile::tempdir().unwrap();
        let profile = dir.path().join("layout.json");
        let file = dir.path().join("пример.md");
        write_new(&file, "начало").unwrap();
        let a = copy_attachment(&profile, &file).unwrap();
        let b = copy_attachment(&profile, &file).unwrap();
        assert_ne!(a, b);
        let mut state = NoteUi {
            folder: Some(dir.path().to_owned()),
            ..Default::default()
        };
        let mut journal = Journal::default();
        state.refresh(&mut journal);
        state.set_write(&journal, true).unwrap();
        journal.notes[0].body = "первая правка".into();
        state.refresh(&mut journal);
        assert_eq!(read_markdown(&file).unwrap(), "первая правка");
        assert_eq!(read_markdown(&a).unwrap(), "начало");
        assert_eq!(
            fs::read_dir(dir.path().join(".glide-history"))
                .unwrap()
                .count(),
            1
        );
        journal.notes[0].body = "вторая правка".into();
        fs::write(&file, "внешняя правка").unwrap();
        state.checked = None;
        state.refresh(&mut journal);
        assert_eq!(read_markdown(&file).unwrap(), "внешняя правка");
        assert_eq!(journal.notes.len(), 2);
        assert_eq!(journal.notes[1].body, "внешняя правка");
        assert_eq!(
            read_markdown(state.write_paths.first().unwrap()).unwrap(),
            "вторая правка"
        );
        assert!(state.status.contains("конфликтов 1"));
    }
    #[test]
    fn note_windows_are_independent_and_never_autostart_from_import() {
        let mut app = Extras::new(&serde_json::json!({"notes":["A","B"]}));
        for n in &mut app.journal.notes {
            n.window = Some(Popout {
                id: next_transient_id(),
                topmost: true,
            });
        }
        let windows = app.note_windows();
        assert_eq!(windows.len(), 2);
        assert_ne!(windows[0].0, windows[1].0);
        assert!(Extras::new(&app.value()).note_windows().is_empty());
    }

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
