//! Selections, FIFO and live capture use stable per-session IDs. No extra
//! copies of clipboard payloads are retained when a row expires.
use super::*;
use std::collections::VecDeque;

const TYPES: [(&str, &str); 11] = [
    ("", "Все записи"),
    ("закреплено", "Закреплённые"),
    ("текст", "Текст"),
    ("ссылки", "Ссылки"),
    ("почта", "Электронная почта"),
    ("цвета", "Цвета"),
    ("код", "Код и JSON"),
    ("формат", "HTML и RTF"),
    ("файлы", "Файлы и пути"),
    ("картинки", "Изображения"),
    ("скрыто", "Скрытые"),
];
fn code(t: &str) -> bool {
    let s = t.trim();
    (s.starts_with(['{', '['])
        && serde_json::from_str::<Value>(s).is_ok_and(|v| v.is_array() || v.is_object()))
        || (s.contains('\n')
            && [
                "fn ",
                "pub ",
                "function ",
                "class ",
                "def ",
                "SELECT ",
                "import ",
                "const ",
                "let ",
                "#include ",
            ]
            .iter()
            .any(|v| s.starts_with(v)))
}
pub(super) fn matches(e: &Entry, query: &str) -> bool {
    let text = e.text().unwrap_or_default().trim();
    let (first, tail) = query.split_once(char::is_whitespace).unwrap_or((query, ""));
    let category = first
        .strip_prefix("тип:")
        .filter(|name| TYPES.iter().any(|(key, _)| key == name));
    let yes = match category {
        Some("закреплено") => e.pinned,
        Some("текст") => e.text().is_some(),
        Some("цвета") => swatch(text).is_some(),
        Some("ссылки") => {
            !text.contains(char::is_whitespace)
                && url::Url::parse(text)
                    .is_ok_and(|u| matches!(u.scheme(), "http" | "https") && u.has_host())
        }
        Some("почта") => {
            !text.contains(char::is_whitespace)
                && text.split_once('@').is_some_and(|(user, domain)| {
                    !user.is_empty() && !domain.contains('@') && domain.contains('.')
                })
        }
        Some("код") => code(text),
        Some("формат") => e.rtf.is_some() || matches!(e.value, Content::Text(_, Some(_))),
        Some("файлы") => {
            matches!(e.value, Content::Files(_)) || std::path::Path::new(text).is_absolute()
        }
        Some("картинки") => matches!(e.value, Content::Image(_)),
        Some("скрыто") => matches!(e.value, Content::Secret(_)),
        _ => true,
    };
    let search = if category.is_some() {
        tail.trim()
    } else {
        query
    };
    yes && (search.is_empty()
        || text.to_lowercase().contains(search)
        || e.note.to_lowercase().contains(search)
        || e.recognized
            .as_ref()
            .is_some_and(|text| text.to_lowercase().contains(search))
        || e.label().to_lowercase().contains(search))
}
#[derive(Default)]
pub(super) struct Queue {
    marked: Vec<u64>,
    ids: VecDeque<u64>,
    selecting: bool,
    live: bool,
}
#[derive(Default)]
pub(super) struct Request {
    pub copy: Option<usize>,
    pub paste: Option<usize>,
    pub text: Option<String>,
}
impl Queue {
    fn enqueue(&mut self, entry: &Entry) {
        // Do not stage a credential, rich object, or command with line breaks
        // for automated delivery. Other records remain manually copyable.
        if entry.paste_text().is_some() && !self.ids.contains(&entry.uid) {
            self.ids.push_back(entry.uid);
        }
    }
    pub fn inserted(&mut self, history: &[Entry]) {
        self.trim(history);
        if self.live
            && let Some(item) = history.first()
        {
            self.enqueue(item);
        }
    }
    pub fn trim(&mut self, history: &[Entry]) {
        self.marked
            .retain(|id| history.iter().any(|e| e.uid == *id));
        self.ids.retain(|id| history.iter().any(|e| e.uid == *id));
    }
    pub fn toggle(&mut self, id: u64) {
        if let Some(i) = self.marked.iter().position(|k| *k == id) {
            self.marked.remove(i);
        } else {
            self.marked.push(id);
        }
    }
    pub fn selecting(&self) -> bool {
        self.selecting
    }
    pub fn badge(&self, id: u64) -> Option<String> {
        self.marked
            .iter()
            .position(|k| *k == id)
            .map(|i| format!("{}", i + 1))
            .or_else(|| {
                self.ids
                    .iter()
                    .position(|k| *k == id)
                    .map(|i| format!("#{}", i + 1))
            })
    }
    fn merge(&self, history: &[Entry], separator: &str) -> Option<String> {
        if self.marked.is_empty() {
            return None;
        }
        let mut result = String::new();
        for id in &self.marked {
            let entry = history.iter().find(|e| e.uid == *id)?;
            let files;
            let text = match &entry.value {
                Content::Text(text, _) => text.trim_end_matches(['\r', '\n']),
                Content::Secret(_) => return None,
                Content::Image(_) => entry.recognized.as_deref().unwrap_or_default().trim(),
                Content::Files(paths) => {
                    files = paths
                        .iter()
                        .map(|path| path.to_string_lossy())
                        .collect::<Vec<_>>()
                        .join("\r\n");
                    &files
                }
            };
            if text.trim().is_empty() {
                continue;
            }
            if !result.is_empty() {
                result.push_str(separator);
            }
            result.push_str(text);
            if result.len() > MAX_TEXT {
                return None;
            }
        }
        (!result.is_empty()).then_some(result)
    }
    pub fn options(&mut self, ui: &mut Ui) {
        ui.menu_button("Очередь вставки",|ui|{
            ui.set_width(235.);
            ui.weak("Ctrl + щелчок задаёт порядок выбора. Добавляются обычные строки до 4 КБ. Передача только по кнопке.");
            ui.checkbox(&mut self.live,"Добавлять новые строки");
            if ui.button("Остановить и очистить очередь").clicked(){self.live=false;self.ids.clear();ui.close();}
        });
    }
}
impl Clips {
    pub(super) fn toolbar(&mut self, ui: &mut Ui, quick: bool, stable: bool) -> Request {
        self.queue.trim(&self.history);
        let mut result = Request::default();
        ui.horizontal_wrapped(|ui| {
            ui.menu_button("Тип", |ui| {
                for (token, title) in TYPES {
                    if ui.button(title).clicked() {
                        self.query = if token.is_empty() {
                            String::new()
                        } else {
                            format!("тип:{token} ")
                        };
                        self.cursor = 0;
                        self.focus = true;
                        ui.close();
                    }
                }
            });
            ui.checkbox(&mut self.queue.selecting, "Выбрать")
                .on_hover_text("Ctrl + щелчок отмечает записи в нужном порядке");
            if !self.queue.marked.is_empty() {
                let marked = self.queue.marked.clone();
                ui.menu_button(format!("Выбрано {}", marked.len()), |ui| {
                    if ui.button("В очередь вставки").clicked() {
                        let before = self.queue.ids.len();
                        for id in &marked {
                            if let Some(item) = self.history.iter().find(|e| e.uid == *id) {
                                self.queue.enqueue(item);
                            }
                        }
                        if self.queue.ids.len() - before < marked.len() {
                            self.message = Some("Пропущены повторы и записи без быстрой вставки.");
                        }
                        self.queue.marked.clear();
                        self.queue.selecting = false;
                        ui.close();
                    }
                    let has_files=self.history.iter().any(|e|marked.contains(&e.uid)&&matches!(e.value,Content::Files(_)));
                    let action=if has_files {"Копировать текст с путями файлов"}else{"Объединить и скопировать"};
                    ui.menu_button(action, |ui| {
                        if has_files{
                            ui.weak("В текст войдут полные пути к выбранным файлам.");
                        }
                        for (title, separator) in [
                            ("Строками", "\n"),
                            ("Абзацами", "\n\n"),
                            ("Через запятую", ", "),
                            ("Через пробел", " "),
                            ("Через черту", " | "),
                        ] {
                            if ui.button(title).clicked() {
                                result.text = self.queue.merge(&self.history, separator);
                                if result.text.is_none() {
                                    self.message =
                                        Some("Нужен открытый текст, список файлов или картинка с распознанным текстом.");
                                }
                                ui.close();
                            }
                        }
                    });
                    for (title, pin) in [
                        ("Закрепить выбранные", true),
                        ("Открепить выбранные", false),
                    ] {
                        if ui.button(title).clicked() {
                            if pin
                                && self
                                    .history
                                    .iter()
                                    .filter(|e| e.pinned || marked.contains(&e.uid))
                                    .count()
                                    > MAX_PINS
                            {
                                self.message = Some("Превышен предел закреплений.");
                            } else {
                                for e in &mut self.history {
                                    if marked.contains(&e.uid) {
                                        e.pinned = pin;
                                    }
                                }
                                self.generation = self.generation.wrapping_add(1);
                            }
                            ui.close();
                        }
                    }
                    if ui.button("Снять выделение").clicked() {
                        self.queue.marked.clear();
                        self.queue.selecting = false;
                        ui.close();
                    }
                });
            }
        });
        if let Some(&head) = self.queue.ids.front()
            && let Some(i) = self.history.iter().position(|e| e.uid == head)
        {
            ui.add(
                Label::new(format!(
                    "Очередь ({}) · {}",
                    self.queue.ids.len(),
                    self.history[i].label()
                ))
                .truncate(),
            );
            ui.horizontal_wrapped(|ui| {
                if ui.small_button("Копировать и дальше").clicked() {
                    result.copy = Some(i);
                }
                if quick && ui.add_enabled(stable, Button::new("Вставить")).clicked() {
                    result.paste = Some(i);
                }
                if ui.small_button("Пропустить").clicked() {
                    self.queue.ids.pop_front();
                }
                if ui.small_button("Стоп").clicked() {
                    self.queue.live = false;
                    self.queue.ids.clear();
                }
            });
        } else if self.queue.live {
            ui.horizontal_wrapped(|ui| {
                ui.weak("Новые строки попадут в очередь");
                if ui.small_button("Стоп").clicked() {
                    self.queue.live = false;
                }
            });
        }
        result
    }
    pub(super) fn queue_delivered(&mut self, index: usize) {
        if self
            .queue
            .ids
            .front()
            .is_some_and(|head| *head == self.history[index].uid)
        {
            self.queue.ids.pop_front();
        }
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn parity07_skip_empty_items_but_never_include_a_secret() {
        let row = |uid, value| Entry {
            uid,
            value,
            note: String::new(),
            recognized: None,
            pinned: false,
            rtf: None,
            thumb: None,
        };
        let rows = [
            row(1, Content::Text("Первая\n".into(), None)),
            row(
                2,
                Content::Image(arboard::ImageData {
                    width: 1,
                    height: 1,
                    bytes: vec![0, 0, 0, 255].into(),
                }),
            ),
            row(3, Content::Text(" \r\n".into(), None)),
            row(4, Content::Text("Следующая".into(), None)),
            row(5, Content::Secret(vec![1, 2, 3])),
        ];
        let mut q = Queue {
            marked: vec![1, 2, 3, 4],
            ..Default::default()
        };
        assert_eq!(q.merge(&rows, "\n").as_deref(), Some("Первая\nСледующая"));
        q.marked = vec![2, 3];
        assert!(q.merge(&rows, "\n").is_none());
        q.marked = vec![4, 5];
        assert!(q.merge(&rows, "\n").is_none());
    }
    #[test]
    fn parity06_ocr_follows_image_and_skips_private_or_expired_content() {
        let mut c = Clips::new(&Value::Null);
        c.insert(Content::Image(arboard::ImageData {
            width: 1,
            height: 1,
            bytes: vec![0, 0, 0, 255].into(),
        }));
        let id = c.history[0].uid;
        c.queue.toggle(id);
        c.remember("Другая запись".into());
        c.finish_ocr(id, " Река и луг ".into());
        c.query = "тип:картинки река".into();
        assert_eq!(c.ids(), [2]);
        assert_eq!(
            c.queue.merge(&c.history, " ").as_deref(),
            Some("Река и луг")
        );
        c.finish_ocr(id, "код подтверждения 123456".into());
        assert!(c.queue.merge(&c.history, " ").is_none());
        assert!(c.history[0].text().is_none());
        let count = c.history.len();
        c.finish_ocr(id + 500, "Неизвестная картинка".into());
        assert_eq!(c.history.len(), count);
    }
    #[test]
    fn parity06_merge_trims_line_endings_and_includes_selected_file_paths() {
        let mut c = Clips::new(&Value::Null);
        c.remember("Первый текст\r\n".into());
        c.insert(Content::Files(vec![
            PathBuf::from("Ромашка.txt"),
            PathBuf::from("Клевер.txt"),
        ]));
        c.remember("Второй текст\n".into());
        for i in [2, 1, 0] {
            c.queue.toggle(c.history[i].uid);
        }
        assert_eq!(
            c.queue.merge(&c.history, " | ").as_deref(),
            Some("Первый текст | Ромашка.txt\r\nКлевер.txt | Второй текст")
        );
        c.insert(Content::Secret(vec![1, 2, 3]));
        c.queue.toggle(c.history[0].uid);
        assert!(c.queue.merge(&c.history, " | ").is_none());
    }
    #[test]
    fn parity04_merge_and_fifo_survive_dedup_and_reject_private_lines() {
        let mut clips = Clips::new(&Value::Null);
        for text in ["Первая", "Вторая", "Третья"] {
            clips.remember(text.into());
        }
        for i in [1, 0] {
            let entry = &clips.history[i];
            clips.queue.toggle(entry.uid);
            clips.queue.enqueue(entry);
        }
        assert_eq!(
            clips.queue.merge(&clips.history, " | ").as_deref(),
            Some("Вторая | Третья")
        );
        clips.queue.live = true;
        clips.remember("Вторая".into());
        clips.remember("Без\nвставки".into());
        clips.remember("Четвёртая".into());
        assert_eq!(clips.queue.ids.len(), 3);
        assert_eq!(clips.queue.ids.front(), Some(&clips.history[2].uid));
        clips.queue_delivered(2);
        assert_eq!(clips.queue.ids.front(), Some(&clips.history[3].uid));
        clips.queue.ids.pop_front();
        assert_eq!(clips.queue.ids.front(), Some(&clips.history[0].uid));
        for i in 0..LIMIT {
            clips.remember(format!("Запись {i}"));
        }
        assert!(clips.queue.marked.is_empty());
        assert_eq!(clips.queue.ids.len(), LIMIT);
    }
}
