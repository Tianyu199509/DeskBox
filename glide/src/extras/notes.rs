use super::*;
mod conversion;
mod markup;
mod mirror;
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
    #[serde(default, skip_serializing_if = "Value::is_null")]
    pub mcp: Value,
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub(super) mirror_id: String,
    #[serde(skip)]
    pub(super) window: Option<Popout>,
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub appearance: String,
    pub body: String,
    pub pinned: bool,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub pin_order: Option<usize>,
    pub archived: bool,
    pub files: Vec<PathBuf>,
}

const PALETTE: [(&str, &str, [u8; 3]); 6] = [
    ("", "По теме", [145, 150, 160]),
    ("stickyYellow", "Лимонный", [240, 184, 45]),
    ("mint", "Мятный", [26, 176, 131]),
    ("rose", "Розовый", [230, 97, 146]),
    ("mistBlue", "Туманно-голубой", [68, 157, 229]),
    ("paper", "Бумага", [186, 155, 108]),
];
fn note_color(key: &str) -> Option<egui::Color32> {
    let [r, g, b] = PALETTE.iter().skip(1).find(|(id, _, _)| *id == key)?.2;
    Some(egui::Color32::from_rgb(r, g, b))
}
fn note_tint(ui: &mut Ui, key: &str) {
    if let Some(color) = note_color(key) {
        ui.painter().rect_filled(
            ui.available_rect_before_wrap(),
            10,
            color.gamma_multiply(0.12),
        );
    }
}
fn copy_view(notes: &[&Note], paths: bool) -> String {
    let mut records = Vec::new();
    for (i, note) in notes.iter().enumerate() {
        let mut body = note.body.clone();
        if paths && !note.files.is_empty() {
            body = format!("Текст\n{body}\n\nВложения ({})", note.files.len());
            for path in &note.files {
                body.push_str(&format!("\nПуть — {}", path.display()));
            }
        }
        if notes.len() > 1 {
            body = format!("Заметка {}\n{body}", i + 1);
        }
        records.push(body);
    }
    records.join("\n\n---\n\n")
}

fn palette(ui: &mut Ui, current: &str) -> Option<String> {
    let mut picked = None;
    ui.menu_button("Цвет заметки", |ui| {
        for (id, label, _) in PALETTE {
            ui.horizontal(|ui| {
                let (rect, _) = ui.allocate_exact_size(vec2(10., 10.), Sense::hover());
                ui.painter().circle_filled(
                    rect.center(),
                    4.,
                    note_color(id).unwrap_or_else(|| quiet(ui)),
                );
                if ui.selectable_label(id == current, label).clicked() {
                    picked = Some(id.to_owned());
                    ui.close();
                }
            });
        }
    });
    picked
}

#[derive(Clone)]
pub(super) struct Popout {
    id: u64,
    topmost: bool,
}

impl Journal {
    pub(super) fn convert_task(&mut self, index: usize) -> Result<(), &'static str> {
        let task = self.tasks.get(index).ok_or("Задача не найдена.")?;
        let body = conversion::markdown(&task.text, &task.steps, &task.notes)?;
        self.notes.push(Note {
            body,
            files: task.files.clone(),
            ..Default::default()
        });
        self.selected = self.notes.len() - 1;
        if task.important {
            NoteUi::set_pinned(&mut self.notes, &BTreeSet::from([self.selected]), true);
        }
        Ok(())
    }
}

impl Note {
    fn as_tasks(&self) -> Result<Vec<Task>, &'static str> {
        let drafts = conversion::split(&self.body, self.heading(), !self.files.is_empty())?;
        let created = Local::now().naive_local().to_string();
        // Converting text must not create reminders, external IDs or sync bindings.
        let mut tasks: Vec<_> = drafts
            .into_iter()
            .map(|d| Task {
                text: d.text,
                steps: d.steps,
                notes: d.notes,
                done: d.done,
                important: self.pinned,
                created_at: Some(created.clone()),
                completed_at: d.done.then(|| created.clone()),
                ..Default::default()
            })
            .collect();
        if let Some(first) = tasks.first_mut() {
            first.files.clone_from(&self.files);
        }
        Ok(tasks)
    }

    pub(super) fn heading(&self) -> Option<&str> {
        self.mcp["title"]
            .as_str()
            .map(str::trim)
            .filter(|s| !s.is_empty())
    }
    pub(super) fn search_text(&self) -> String {
        match self.heading() {
            Some(heading) if !self.body.starts_with(heading) => format!("{heading}\n{}", self.body),
            _ => self.body.clone(),
        }
    }
    fn display_title(&self) -> String {
        title(self.heading().unwrap_or(&self.body))
    }
    pub(super) fn matches_query(&self, lower: &str) -> bool {
        self.body.to_lowercase().contains(lower)
            || self
                .heading()
                .is_some_and(|v| v.to_lowercase().contains(lower))
            || self.mcp["tags"].as_array().is_some_and(|tags| {
                tags.iter()
                    .filter_map(Value::as_str)
                    .any(|tag| tag.to_lowercase().contains(lower.trim_start_matches('#')))
            })
    }
    fn set_appearance(&mut self, key: &str) {
        if self.mcp.is_null() || self.mcp.is_object() {
            self.mcp["appearance"] = if key.is_empty() { "default" } else { key }.into();
        }
        self.appearance = key.into();
    }
    fn edit_title(&mut self, ui: &mut Ui) {
        if !(self.mcp.is_null() || self.mcp.is_object()) {
            return;
        }
        let mut title = self.mcp["title"].as_str().unwrap_or_default().to_owned();
        if ui
            .add(
                TextEdit::singleline(&mut title)
                    .char_limit(160)
                    .desired_width(215.)
                    .hint_text("Заголовок или первая строка"),
            )
            .changed()
        {
            if title.is_empty() {
                if let Some(m) = self.mcp.as_object_mut() {
                    m.remove("title");
                }
            } else {
                self.mcp["title"] = title.into();
            }
        }
    }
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
            Stored::Rich(mut n) => {
                if let Some(k) = n.mcp["appearance"].as_str() {
                    if k == "default" {
                        n.appearance.clear();
                    } else if note_color(k).is_some() {
                        n.appearance = k.into();
                    }
                }
                n
            }
        })
        .collect())
}
pub(super) fn write_notes<S: serde::Serializer>(notes: &[Note], s: S) -> Result<S::Ok, S::Error> {
    use serde::ser::SerializeSeq;
    let mut seq = s.serialize_seq(Some(notes.len()))?;
    for note in notes {
        if !note.pinned
            && !note.archived
            && note.files.is_empty()
            && note.mcp.is_null()
            && note.mirror_id.is_empty()
            && note.appearance.is_empty()
        {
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
    if !crate::files::operations::local_meta(path)?.is_file() {
        return Err("Нужен обычный файл".into());
    }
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
    pub(super) export: mirror::Mirror,
    recursive: bool,
    folder_write: bool,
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
    if !crate::files::operations::local_meta(&backup).is_ok_and(|m| m.is_dir()) {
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
    pub fn remap(&mut self, old: &[Note], new: &mut [Note]) {
        let mut used = BTreeSet::new();
        let mut mapping = BTreeMap::new();
        for (i, note) in old.iter().enumerate() {
            let mut matches = new.iter().enumerate().filter(|(index, next)| {
                !used.contains(index)
                    && if let Some(id) = note.mcp["id"].as_str() {
                        next.mcp["id"].as_str() == Some(id)
                    } else {
                        note.body == next.body && note.files == next.files
                    }
            });
            if let Some((index, _)) = matches.next()
                && matches.next().is_none()
            {
                used.insert(index);
                mapping.insert(i, index);
                new[index].window = note.window.clone();
            }
        }
        for (path, (index, _)) in &mut self.seen {
            *index = index.and_then(|i| mapping.get(&i).copied());
            if index.is_none() {
                self.write_paths.remove(path);
            }
        }
        self.merge.clear();
    }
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
        let Ok((items, mut skipped)) = mirror::paths(folder, self.recursive) else {
            self.status = "Нет доступа к папке заметок".into();
            return;
        };
        let mut changed = 0;
        let mut total = 0;
        let mut conflicts = 0;
        for path in items {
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
            if self.folder_write && index.is_some() && !self.seen.contains_key(&path) {
                self.write_paths.insert(path.clone());
            }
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

    fn pin_order(notes: &[Note]) -> Vec<usize> {
        let mut ids = notes
            .iter()
            .enumerate()
            .filter_map(|(i, n)| n.pinned.then_some(i))
            .collect::<Vec<_>>();
        ids.sort_by_key(|&i| notes[i].pin_order.unwrap_or(usize::MAX));
        ids
    }
    fn set_pinned(notes: &mut [Note], ids: &BTreeSet<usize>, pinned: bool) {
        let mut order = Self::pin_order(notes);
        order.retain(|i| !ids.contains(i));
        let mut next = Vec::new();
        for &i in ids {
            if let Some(n) = notes.get_mut(i) {
                n.pinned = pinned;
                n.pin_order = None;
                if pinned {
                    next.push(i);
                }
            }
        }
        for (rank, i) in next.into_iter().chain(order).enumerate() {
            notes[i].pin_order = Some(rank);
        }
    }
    fn move_rows(&mut self, j: &mut Journal, ids: &[usize], m: reorder::Move) -> bool {
        let Some(note) = j.notes.get(m.source) else {
            return false;
        };
        let pinned = note.pinned;
        let visible = ids
            .iter()
            .copied()
            .filter(|&i| j.notes.get(i).is_some_and(|n| n.pinned == pinned))
            .collect::<Vec<_>>();
        if pinned {
            // Reorder only the independently persisted pin ranks. The original
            // journal rows and all open editors keep their physical positions.
            let mut ranks = vec![None; j.notes.len()];
            for (rank, index) in Self::pin_order(&j.notes).into_iter().enumerate() {
                ranks[index] = Some(rank);
            }
            let mut keys = (0..j.notes.len()).collect::<Vec<_>>();
            if reorder::apply(&mut keys, &visible, &self.merge, m).is_none() {
                return false;
            }
            for i in visible {
                j.notes[keys[i]].pin_order = ranks[i];
            }
            return true;
        }
        if let Some(map) = reorder::apply(&mut j.notes, &visible, &self.merge, m) {
            self.merge = self
                .merge
                .iter()
                .filter_map(|&i| map.get(i).copied())
                .collect();
            j.selected = map.get(j.selected).copied().unwrap_or_default();
            for (id, _) in self.seen.values_mut() {
                *id = id.and_then(|i| map.get(i).copied());
            }
            return true;
        }
        false
    }
    fn change_selected(&mut self, j: &mut Journal, mut apply: impl FnMut(&mut Note)) {
        for index in std::mem::take(&mut self.merge) {
            if let Some(note) = j.notes.get_mut(index) {
                apply(note);
            }
        }
    }

    fn selection_menu(&mut self, ui: &mut Ui, j: &mut Journal, ids: &[usize]) {
        self.merge.retain(|i| ids.contains(i));
        if self.merge.is_empty() {
            return;
        }
        ui.separator();
        let chosen = ids
            .iter()
            .filter(|i| self.merge.contains(i))
            .map(|&i| &j.notes[i])
            .collect::<Vec<_>>();
        let pinned = chosen.iter().all(|n| n.pinned);
        let with_files = chosen.iter().any(|n| !n.files.is_empty());
        if ui.button("Скопировать выбранные").clicked() && !isolated() {
            ui.ctx().copy_text(copy_view(&chosen, false));
            ui.close();
        }
        if with_files
            && ui
                .button("Копировать с путями вложений")
                .on_hover_text("Включить локальные пути к файлам в текст")
                .clicked()
            && !isolated()
        {
            ui.ctx().copy_text(copy_view(&chosen, true));
            ui.close();
        }
        if ui
            .button(if pinned {
                "Открепить выбранные"
            } else {
                "Закрепить выбранные"
            })
            .clicked()
        {
            Self::set_pinned(&mut j.notes, &std::mem::take(&mut self.merge), !pinned);
            ui.close();
        }
        if ui
            .button(if self.archive {
                "Вернуть из архива"
            } else {
                "В архив"
            })
            .clicked()
        {
            let archived = !self.archive;
            self.change_selected(j, |n| n.archived = archived);
            ui.close();
        }
        if let Some(color) = palette(ui, "-") {
            self.change_selected(j, |n| n.set_appearance(&color));
            ui.close();
        }
        if ui.small_button("Снять выделение").clicked() {
            self.merge.clear();
        }
    }

    fn picker(&mut self, ui: &mut Ui, j: &mut Journal, epoch: &mut u64) {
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
                n.archived == self.archive && n.matches_query(&self.filter.to_lowercase())
            })
            .map(|(i, _)| i)
            .collect();
        ids.sort_by_key(|&i| {
            let n = &j.notes[i];
            (
                !n.pinned,
                if n.pinned {
                    n.pin_order.unwrap_or(usize::MAX)
                } else {
                    0
                },
            )
        });
        let list = ui.make_persistent_id(("note-order", *epoch, j.notes.len(), self.archive));
        let mut requested = None;
        ScrollArea::vertical()
            .id_salt("notes-list")
            .max_height(200.)
            .show(ui, |ui| {
                for &i in &ids {
                    let row = ui.horizontal(|ui| {
                        reorder::grip(ui, list, i, &mut self.merge);
                        let mut selected = self.merge.contains(&i);
                        if ui
                            .checkbox(&mut selected, "")
                            .on_hover_text("Выбрать для объединения или переноса")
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
                            j.notes[i].display_title()
                        );
                        if let Some(color) = note_color(&j.notes[i].appearance) {
                            let (r, _) = ui.allocate_exact_size(vec2(9., 10.), Sense::hover());
                            ui.painter().circle_filled(r.center(), 4., color);
                        }
                        let name = crate::style::ellipsis(ui, &name, bold(13.), 166.);
                        if ui.selectable_value(&mut j.selected, i, name).clicked() {
                            self.preview = false;
                            ui.close();
                        }
                    });
                    if let Some(m) = reorder::target(ui, row.response, list, i) {
                        requested = Some(m);
                    }
                }
            });
        if let Some(m) = requested
            && self.move_rows(j, &ids, m)
        {
            *epoch += 1;
        }
        self.selection_menu(ui, j, &ids);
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
    pub(crate) fn open_journal_note(&mut self, index: usize, topmost: bool) -> Result<(), String> {
        let note = self
            .journal
            .notes
            .get_mut(index)
            .ok_or("Заметка не найдена")?;
        note.window
            .get_or_insert_with(|| Popout {
                id: next_transient_id(),
                topmost,
            })
            .topmost = topmost;
        self.journal.selected = index;
        Ok(())
    }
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
                note_tint(ui, &note.appearance);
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
                    if markup::editor(
                        ui,
                        &mut note.body,
                        ui.make_persistent_id(("popout", id)),
                        12,
                        false,
                    ) {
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
            .position(|n| {
                !n.archived
                    && n.heading().is_none()
                    && n.body.trim().is_empty()
                    && n.files.is_empty()
            })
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
                &j.notes[j.selected].display_title(),
                bold(13.),
                width - 20.,
            );
            ui.menu_button(dropdown(ui, &name), |ui| state.picker(ui, j,&mut self.note_epoch));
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
                let mut pinned=j.notes[j.selected].pinned;
                if ui.checkbox(&mut pinned, "Закрепить в списке").changed(){
                    NoteUi::set_pinned(&mut j.notes,&BTreeSet::from([j.selected]),pinned);
                }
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
                note.edit_title(ui);
                if let Some(key)=palette(ui,&note.appearance){note.set_appearance(&key);}
                ui.checkbox(&mut note.archived, "В архиве");
                if ui.button("Создать задачу").on_hover_text(
                    "Пункты списка без заголовка, пояснений и вложений станут отдельными задачами. В остальных случаях они станут шагами одной задачи."
                ).clicked() {
                    match note.as_tasks() {
                        Ok(tasks) => {
                            let count = tasks.len();
                            j.tasks.splice(..0, tasks);
                            self.task_ui.editing = None;
                            self.task_epoch += 1;
                            state.status = format!("Создано задач — {count}. Заметка сохранена.");
                        }
                        Err(e) => state.status = e.into(),
                    }
                    ui.close();
                }
                if !note.files.is_empty() && ui.button("Копировать с путями вложений").on_hover_text("Включить локальные пути к файлам в текст").clicked() && !isolated(){
                    ui.ctx().copy_text(copy_view(&[note],true));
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
                ui.menu_button("Зеркало всех заметок",|ui|state.export.menu(ui,&mut j.notes,&self.profile));
                if state.folder.is_some(){
                    if ui.checkbox(&mut state.recursive,"Включая вложенные папки").changed(){
                        state.checked=None;
                        if !state.recursive{state.write_paths.retain(|p|p.parent()==state.folder.as_deref());}
                    }
                    if ui.checkbox(&mut state.folder_write,"Обновлять все связанные файлы до выхода")
                        .on_hover_text("Изменения записываются только в связанные Markdown-файлы. В конфликте сохраняются обе версии.").changed(){
                        state.write_paths.clear();
                        if state.folder_write{
                            state.write_paths.extend(state.seen.iter().filter(|(_, (i,_))|i.is_some()).map(|(p,_)|p.clone()));
                        }
                        state.checked=None;
                    }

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
                        state.recursive=false; state.folder_write=false;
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
        state.export.status(ui);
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
        note_tint(ui, &note.appearance);
        ScrollArea::vertical().id_salt(key).show(ui, |ui| {
            if state.preview {
                markdown(ui, &note.body);
            } else {
                markup::editor(ui, &mut note.body, ui.make_persistent_id(key), 6, focus);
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
    fn conversion_keeps_attachments_and_priority_without_sync_identity() {
        let source = Note {
            body: "- [ ] Встреча\n- [x] Отчёт".into(),
            mcp: serde_json::json!({"id":"synthetic","title":"Завтра в 14:00"}),
            files: vec!["вымышленный-файл.txt".into()],
            pinned: true,
            ..Default::default()
        };
        let mut journal = Journal::default();
        journal.notes.push(source);
        journal.tasks = journal.notes[0].as_tasks().unwrap();
        assert_eq!(journal.tasks.len(), 1);
        let t = &journal.tasks[0];
        assert_eq!(t.text, "Завтра в 14:00");
        assert!(t.important && t.mcp.is_null() && t.date.is_none() && t.reminder.is_none());
        assert_eq!(t.files, journal.notes[0].files);
        journal.convert_task(0).unwrap();
        assert_eq!(journal.notes.len(), 2);
        assert_eq!(journal.selected, 1);
        let note = &journal.notes[1];
        assert_eq!(note.files, journal.notes[0].files);
        assert!(note.pinned && note.mcp.is_null());
        assert_eq!(NoteUi::pin_order(&journal.notes), [1, 0]);
        assert_eq!(note.body, "# Завтра в 14:00\n\n- [ ] Встреча\n- [x] Отчёт");
    }

    #[test]
    fn conversion_of_completed_rows_sets_timestamp_and_rejects_oversize_before_append() {
        let note = Note::from("- [X] Проверено\n- [ ] Ждёт");
        let mut j = Journal::default();
        j.tasks.extend(note.as_tasks().unwrap());
        assert!(j.tasks[0].completed_at.is_some());
        assert!(j.tasks[1].completed_at.is_none());
        assert_eq!(j.tasks[0].created_at, j.tasks[0].completed_at);
        j.tasks[0].notes = "н".repeat(262144);
        let before = j.notes.len();
        assert!(j.convert_task(0).is_err());
        assert_eq!(j.notes.len(), before);
        assert_eq!(j.tasks.len(), 2);
    }
    #[test]
    fn parity06_latest_pin_precedes_old_without_touching_open_rows() {
        let mut notes = ["Север", "Запад", "Юг", "Восток"].map(Note::from);
        NoteUi::set_pinned(&mut notes, &BTreeSet::from([0]), true);
        NoteUi::set_pinned(&mut notes, &BTreeSet::from([1, 3]), true);
        assert_eq!(NoteUi::pin_order(&notes), [1, 3, 0]);
        NoteUi::set_pinned(&mut notes, &BTreeSet::from([1]), false);
        assert_eq!(NoteUi::pin_order(&notes), [3, 0]);
        assert!(!notes[1].pinned && notes[1].pin_order.is_none());
    }
    #[test]
    fn parity06_pinned_drag_preserves_physical_order_and_selection() {
        let mut j = Journal {
            selected: 1,
            notes: ["Город", "Озеро", "Тропа"].map(Note::from).to_vec(),
            ..Default::default()
        };
        for n in &mut j.notes {
            n.pinned = true;
        }
        let mut picker = NoteUi::default();
        assert!(picker.move_rows(
            &mut j,
            &[0, 1, 2],
            reorder::Move {
                source: 2,
                target: 0,
                after: false
            }
        ));
        assert_eq!(j.notes[0].body, "Город");
        assert_eq!(j.selected, 1);
        let mut data: Journal = serde_json::from_value(serde_json::to_value(&j).unwrap()).unwrap();
        let labels = rendered_labels(|ui| {
            picker.picker(ui, &mut data, &mut 0);
        });
        assert!(labels.find("Тропа").unwrap() < labels.find("Город").unwrap());
        assert!(labels.find("Город").unwrap() < labels.find("Озеро").unwrap());
    }
    #[test]
    fn moves_duplicates_together_and_keeps_open_note_and_markdown_binding() {
        let mut j = Journal {
            selected: 2,
            notes: ["a", "pinned", "a", "hidden", "last"]
                .map(Note::from)
                .to_vec(),
            ..Default::default()
        };
        j.notes[1].pinned = true;
        j.notes[2].window = Some(Popout {
            id: 33,
            topmost: true,
        });
        let mut ui = NoteUi {
            merge: BTreeSet::from([0, 2]),
            ..Default::default()
        };
        ui.seen.insert("note.md".into(), (Some(2), "a".into()));
        let rows = [1, 0, 2, 4];
        assert!(!ui.move_rows(
            &mut j,
            &rows,
            reorder::Move {
                source: 2,
                target: 1,
                after: false
            }
        ));
        assert!(ui.move_rows(
            &mut j,
            &rows,
            reorder::Move {
                source: 2,
                target: 4,
                after: true
            }
        ));
        assert_eq!(
            j.notes.iter().map(|n| n.body.as_str()).collect::<Vec<_>>(),
            ["last", "pinned", "a", "hidden", "a"]
        );
        assert_eq!(j.selected, 4);
        assert_eq!(j.notes[4].window.as_ref().unwrap().id, 33);
        assert_eq!(ui.seen[Path::new("note.md")].0, Some(4));
        assert_eq!(ui.merge, BTreeSet::from([2, 4]));
    }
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
    fn parity04_note_appearance_survives_roundtrip() {
        let source =
            serde_json::json!({"notes":[{"body":"Проверка","appearance":"mint"},"Обычная запись"]});
        let value = Extras::new(&source).value();
        assert_eq!(value["notes"][0]["appearance"], "mint");
        assert_eq!(value["notes"][1], "Обычная запись");
    }

    #[test]
    fn parity04_multiple_notes_offer_pin_and_batch_copy() {
        let mut j = Journal::default();
        j.notes.extend(["Первая", "Вторая"].map(Note::from));
        let mut state = NoteUi::default();
        state.merge.extend([0, 1]);
        let mut epoch = 0;
        let labels = rendered_labels(|ui| state.picker(ui, &mut j, &mut epoch));
        assert!(
            labels.contains("Скопировать выбранные") && labels.contains("Закрепить выбранные"),
            "{labels}"
        );
    }

    #[test]
    fn parity04_selection_keeps_unmarked_notes_and_paths_private() {
        let mut j = Journal {
            notes: ["Первая", "Вторая", "Третья"].map(Note::from).to_vec(),
            ..Default::default()
        };
        j.notes[2].files.push("пример.png".into());
        let mut state = NoteUi::default();
        state.merge.extend([0, 2]);
        state.change_selected(&mut j, |n| {
            n.pinned = true;
            n.appearance = "mint".into();
        });
        assert!(!j.notes[1].pinned && j.notes[1].appearance.is_empty());
        assert!(j.notes[2].pinned && j.notes[0].appearance == "mint");
        let selection = [&j.notes[0], &j.notes[2]];
        assert_eq!(
            copy_view(&selection, false),
            "Заметка 1\nПервая\n\n---\n\nЗаметка 2\nТретья"
        );
        assert!(copy_view(&selection, true).contains("Путь — пример.png"));
        assert_eq!(copy_view(&[&j.notes[0]], true), "Первая");
    }
    #[test]
    fn parity05_mcp_title_and_palette_are_visible() {
        let mut extras = Extras::new(
            &serde_json::json!({"notes":[{"body":"Текст","mcp":{"title":"Путевые записи","appearance":"mint"}}]}),
        );
        assert_eq!(extras.search("Путевые").len(), 1);
        let state = &mut extras.note_ui;
        state.filter = "Путевые".into();
        let labels =
            rendered_labels(|ui| state.picker(ui, &mut extras.journal, &mut extras.note_epoch));
        assert!(labels.contains("Путевые записи"), "{labels}");
        assert_eq!(extras.value()["notes"][0]["appearance"], "mint");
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
