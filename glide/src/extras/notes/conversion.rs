//! Markdown conversion shared between the two journal editors.
#[derive(Default)]
pub(super) struct Draft {
    pub text: String,
    pub steps: Vec<(bool, String)>,
    pub notes: String,
    pub done: bool,
}

const BODY: usize = 512 * 1024;
const TITLE: usize = 65_536;
const MAX_STEPS: usize = 1000;
const INVALID: &str = "Проверьте текст. Допустимо до 512 КБ без нулевых символов.";
const TOO_MANY: &str = "За один раз можно преобразовать до 1000 пунктов.";
const UNTITLED: &str = "Без названия";

fn checklist(line: &str) -> Option<(bool, &str)> {
    let (prefix, rest) = line.split_once(char::is_whitespace)?;
    if !matches!(prefix, "-" | "+" | "*") {
        let digits = prefix.strip_suffix(['.', ')'])?;
        if digits.is_empty() || !digits.bytes().all(|b| b.is_ascii_digit()) {
            return None;
        }
    }
    let (state, text) = rest.trim_start().split_at_checked(3)?;
    let checked = match state {
        "[x]" | "[X]" => true,
        "[ ]" => false,
        _ => return None,
    };
    (text.is_empty() || text.starts_with(char::is_whitespace)).then_some((checked, text.trim()))
}

fn fence(line: &str) -> Option<(char, usize)> {
    let mark = line.chars().next()?;
    if !matches!(mark, '~' | '`') {
        return None;
    }
    let count = line.bytes().take_while(|&b| b == mark as u8).count();
    (count >= 3).then_some((mark, count))
}

pub(super) fn split(
    body: &str,
    heading: Option<&str>,
    files: bool,
) -> Result<Vec<Draft>, &'static str> {
    let explicit = heading.map(str::trim).filter(|s| !s.is_empty());
    if body.len() > BODY
        || body.contains('\0')
        || explicit.is_some_and(|s| s.len() > TITLE || s.contains(['\r', '\n', '\0']))
    {
        return Err(INVALID);
    }
    let mut draft = Draft::default();
    if let Some(title) = explicit {
        draft.text = title.to_owned();
    }
    let mut in_code = None;
    let mut prose = String::new();
    for raw in body.replace("\r\n", "\n").replace('\r', "\n").lines() {
        let line = raw.trim_start();
        if let Some((mark, size)) = fence(line) {
            match in_code {
                None => in_code = Some((mark, size)),
                Some((start, length))
                    if mark == start && size >= length && line[size..].trim().is_empty() =>
                {
                    in_code = None
                }
                _ => {}
            }
        } else if in_code.is_none() && !line.is_empty() {
            if let Some((done, text)) = checklist(line) {
                if text.len() > TITLE {
                    return Err("Отдельный пункт не должен превышать 64 КБ.");
                }
                if !text.is_empty() {
                    if draft.steps.len() >= MAX_STEPS {
                        return Err(TOO_MANY);
                    }
                    draft.steps.push((done, text.to_owned()));
                }
                continue;
            }
            if draft.text.is_empty() {
                let trimmed = line.trim_start_matches('#');
                let title = if (1..=6).contains(&(line.len() - trimmed.len()))
                    && trimmed.starts_with(char::is_whitespace)
                {
                    trimmed.trim()
                } else {
                    line.trim()
                };
                if !title.is_empty() {
                    // Keep the complete paragraph in notes when the inferred title is shortened.
                    draft.text = title
                        .chars()
                        .take(120)
                        .collect::<String>()
                        .trim_end()
                        .into();
                    if draft.text == title {
                        continue;
                    }
                }
            }
        }
        prose.push_str(raw);
        prose.push('\n');
    }
    draft.notes = prose.trim().into();
    if draft.text.is_empty() {
        if draft.steps.len() == 1 {
            (draft.done, draft.text) = draft.steps.pop().unwrap();
        } else if !files && draft.notes.is_empty() {
            if draft.steps.is_empty() {
                return Err("В заметке нет текста для задачи.");
            }
            return Ok(draft
                .steps
                .into_iter()
                .map(|(done, text)| Draft {
                    text,
                    done,
                    ..Default::default()
                })
                .collect());
        } else {
            draft.text = UNTITLED.into();
        }
    }
    Ok(vec![draft])
}

pub(super) fn markdown(
    title: &str,
    steps: &[(bool, String)],
    notes: &str,
) -> Result<String, &'static str> {
    if steps.len() > MAX_STEPS {
        return Err(TOO_MANY);
    }
    if title.len() > TITLE
        || title.contains(['\r', '\n', '\0'])
        || notes.len() > BODY
        || notes.contains('\0')
    {
        return Err(INVALID);
    }
    let title = title.trim();
    let mut output = format!("# {}", if title.is_empty() { UNTITLED } else { title });
    let mut first = true;
    for (done, step) in steps {
        if step.len() > TITLE || step.contains(['\r', '\n', '\0']) {
            return Err(INVALID);
        }
        let text = step.trim();
        if text.is_empty() {
            continue;
        }
        if first {
            output.push('\n');
            first = false;
        }
        output.push_str(if *done { "\n- [x] " } else { "\n- [ ] " });
        output.push_str(text);
        if output.len() > BODY {
            return Err(INVALID);
        }
    }
    if !notes.trim().is_empty() {
        output.push_str("\n\n");
        output.push_str(notes.trim());
    }
    if output.len() > BODY {
        return Err(INVALID);
    }
    Ok(output)
}
#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn pure_list_splits_with_done_flags_and_order() {
        let rows = split("- [ ] Первая\r\n1) [X] Вторая\r\n+ [ ] Третья", None, false).unwrap();
        assert_eq!(
            rows.iter()
                .map(|d| (d.text.as_str(), d.done))
                .collect::<Vec<_>>(),
            [("Первая", false), ("Вторая", true), ("Третья", false)]
        );
        assert!(
            rows.iter()
                .all(|d| d.notes.is_empty() && d.steps.is_empty())
        );
        assert!(split("* [x] Финиш", None, false).unwrap()[0].done);
    }

    #[test]
    fn explicit_title_and_attachment_keep_one_task_with_steps() {
        let rows = split("- [ ] План\n- [x] Код\nКонтекст", Some("Спринт"), false).unwrap();
        assert_eq!(rows.len(), 1);
        assert_eq!(rows[0].text, "Спринт");
        assert_eq!(
            rows[0].steps,
            [(false, "План".into()), (true, "Код".into())]
        );
        assert_eq!(rows[0].notes, "Контекст");
        let attached = split("- [ ] Раз\n- [x] Два", None, true).unwrap();
        assert_eq!(attached.len(), 1);
        assert_eq!(attached[0].steps.len(), 2);
    }

    #[test]
    fn fenced_examples_remain_notes_and_tags_are_not_headings() {
        let body = "#план\n~~~~md\n- [x] пример\n~~~\n- [ ] ещё пример\n~~~~\n* [ ] шаг";
        let rows = split(body, None, false).unwrap();
        assert_eq!(rows[0].text, "#план");
        assert_eq!(rows[0].steps, [(false, "шаг".into())]);
        assert_eq!(
            rows[0].notes,
            "~~~~md\n- [x] пример\n~~~\n- [ ] ещё пример\n~~~~"
        );
    }

    #[test]
    fn task_markdown_round_trips_title_steps_and_notes() {
        let steps = vec![(true, "Запуск".into()), (false, "Проверка".into())];
        let text = markdown("Проект", &steps, "Контекст").unwrap();
        assert_eq!(text, "# Проект\n\n- [x] Запуск\n- [ ] Проверка\n\nКонтекст");
        let rows = split(&text, None, false).unwrap();
        assert_eq!(rows[0].text, "Проект");
        assert_eq!(rows[0].steps, steps);
        assert_eq!(rows[0].notes, "Контекст");
    }

    #[test]
    fn oversized_or_invalid_content_is_refused_without_partial_output() {
        assert!(split(&"- [ ] пункт\n".repeat(1001), None, false).is_err());
        assert!(split("Название\0", None, false).is_err());
        assert!(split(&"я".repeat(262145), None, false).is_err());
        assert!(markdown("Название", &[], &"я".repeat(262144)).is_err());
    }
}
