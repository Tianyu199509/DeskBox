//! Edit a stable history item without moving it or writing to Windows.
//! Reclassify text on commit and reject concurrent changes to the row.
use super::*;
pub(super) struct Draft {
    uid: u64,
    note: String,
    original: Option<String>,
    text: Option<String>,
}
impl Draft {
    pub fn from_entry(item: &Entry) -> Self {
        let original = item.text().map(str::to_owned);
        Self {
            uid: item.uid,
            note: item.note.clone(),
            text: original.clone(),
            original,
        }
    }
}
impl Clips {
    fn commit_edit(&mut self, draft: &Draft) -> Result<(), &'static str> {
        let index = self
            .history
            .iter()
            .position(|e| e.uid == draft.uid)
            .ok_or("Записи уже нет в истории.")?;
        if draft.original.as_deref() != self.history[index].text() {
            return Err("Текст изменился. Откройте запись заново.");
        }
        let note = draft.note.trim().chars().take(120).collect::<String>();
        if sensitive(&note) {
            return Err("Не указывайте пароль или код в примечании.");
        }
        if draft.text != draft.original
            && let Some(text) = draft.text.as_deref().map(str::trim)
        {
            if text.is_empty() || text.len() > MAX_TEXT || text.contains('\0') {
                return Err("Нужен непустой текст допустимого размера.");
            }
            if self
                .history
                .iter()
                .any(|e| e.uid != draft.uid && e.text() == Some(text))
            {
                return Err("В истории уже есть такой текст.");
            }
            let content = if sensitive(text) {
                Content::Secret(
                    dpapi(text.as_bytes(), true).ok_or("Windows не смогла защитить текст.")?,
                )
            } else {
                Content::Text(text.into(), None)
            };
            let item = &mut self.history[index];
            item.value = content;
            item.rtf = None;
            // Invalidate prior selections and queued actions for edited text.
            item.uid = next_transient_id();
            self.queue.trim(&self.history);
        }
        self.history[index].note = note;
        self.generation = self.generation.wrapping_add(1);
        self.cursor = 0;
        Ok(())
    }
    pub(super) fn edit_ui(&mut self, ui: &mut Ui) {
        let Some(mut draft) = self.edit.take() else {
            return;
        };
        if !self.history.iter().any(|e| e.uid == draft.uid) {
            self.message = Some("Записи уже нет в истории.");
            return;
        }
        ui.label("Изменить запись");
        ui.add(
            TextEdit::singleline(&mut draft.note)
                .hint_text("Примечание для поиска · до 120 знаков")
                .char_limit(120)
                .desired_width(f32::INFINITY),
        );
        if let Some(text) = &mut draft.text {
            ScrollArea::vertical()
                .id_salt("clip-edit")
                .max_height(155.)
                .show(ui, |ui| {
                    let response = ui.add(
                        TextEdit::multiline(text)
                            .id_salt(("text", draft.uid))
                            .desired_rows(4)
                            .desired_width(f32::INFINITY),
                    );
                    if let Some(mut state) = TextEdit::load_state(ui.ctx(), response.id) {
                        state.clear_undoer();
                        TextEdit::store_state(ui.ctx(), response.id, state);
                    }
                });
            ui.weak("При правке текста форматирование и место в очереди сбросятся.");
        }
        let mut close = false;
        ui.horizontal_wrapped(|ui| {
            if ui.button("Сохранить").clicked() {
                match self.commit_edit(&draft) {
                    Ok(()) => {
                        close = true;
                        self.message = Some("Запись обновлена.");
                        self.flush(false);
                    }
                    Err(message) => self.message = Some(message),
                }
            }
            if ui.button("Отмена").clicked() {
                close = true;
                self.message = None;
            }
        });
        if !close {
            self.edit = Some(draft);
            if let Some(message) = self.message {
                ui.weak(message);
            }
        }
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn parity05_edit_discards_rich_payload_and_preserves_note_on_duplicate() {
        let mut c = Clips::new(&Value::Null);
        c.insert(Content::Text("Строка".into(), Some("<b>Строка</b>".into())));
        c.history[0].rtf = Some(br"{\rtf1}".to_vec());
        c.history[0].pinned = true;
        let mut draft = Draft::from_entry(&c.history[0]);
        draft.note = "Шаблон".into();
        draft.text = Some("[1,2,3]".into());
        c.remember("Другая строка".into());
        c.commit_edit(&draft).unwrap();
        assert_eq!(c.history[1].text(), Some("[1,2,3]"));
        assert!(c.history[1].rtf.is_none() && c.history[1].pinned);
        assert!(matches!(c.history[1].value, Content::Text(_, None)));
        assert!(c.commit_edit(&draft).is_err());
        c.remember("[1,2,3]".into());
        assert_eq!(c.history[0].note, "Шаблон");
        c.query = "тип:код шаблон".into();
        assert_eq!(c.ids(), vec![0]);
        let mut draft = Draft::from_entry(&c.history[0]);
        draft.text = Some("код подтверждения 123456".into());
        c.commit_edit(&draft).unwrap();
        assert!(c.history[0].text().is_none());
        assert!(c.history[0].paste_text().is_none());
    }
}
