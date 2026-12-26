//! Markdown operations inspired by DeskBox MarkdownEditCommandEngine.
//! egui cursors use Unicode scalar offsets. Edit boundaries never split a UTF-8 code point.
use super::*;
use egui::text::{CCursor, CCursorRange};
use egui::{Id, Key, Modifiers, text_edit::TextEditState};
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Op {
    Bold,
    Italic,
    Strike,
    Code,
    Link,
    Heading,
    List,
    Task,
    Quote,
    Table,
    Indent,
    Outdent,
    Continue,
}
const COMMANDS: [(Op, &str, &str); 12] = [
    (Op::Bold, "B", "Жирный · Ctrl+B"),
    (Op::Italic, "I", "Курсив · Ctrl+I"),
    (Op::Strike, "S", "Зачёркнутый"),
    (Op::Heading, "H", "Заголовок"),
    (Op::List, "•", "Список"),
    (Op::Task, "☑", "Чек-лист"),
    (Op::Link, "Ссылка", "Ссылка · Ctrl+K"),
    (Op::Code, "Код", "Код"),
    (Op::Quote, "Цитата", "Цитата"),
    (Op::Table, "Таблица", "Таблица"),
    (Op::Indent, "→", "Увеличить отступ"),
    (Op::Outdent, "←", "Уменьшить отступ"),
];
fn byte(text: &str, index: usize) -> usize {
    text.char_indices().nth(index).map_or(text.len(), |v| v.0)
}
fn line_start(text: &str, at: usize) -> usize {
    text[..at].rfind(['\n', '\r']).map_or(0, |i| i + 1)
}
fn newline(text: &str) -> &'static str {
    if text.contains("\r\n") {
        "\r\n"
    } else if text.contains('\r') {
        "\r"
    } else {
        "\n"
    }
}
fn marker(line: &str) -> (Option<Op>, usize) {
    let head = line.split_whitespace().next().unwrap_or_default();
    if matches!(head, "-" | "+" | "*") && line.starts_with(&format!("{head} ")) {
        if ["[ ] ", "[x] ", "[X] "]
            .iter()
            .any(|s| line[2..].starts_with(s))
        {
            return (Some(Op::Task), 6);
        }
        return (Some(Op::List), 2);
    }
    if !head.is_empty() && line[head.len()..].starts_with(' ') {
        if head == ">" {
            return (Some(Op::Quote), 2);
        }
        if head.len() <= 6 && head.chars().all(|c| c == '#') {
            return (Some(Op::Heading), head.len() + 1);
        }
        if head
            .strip_suffix(['.', ')'])
            .is_some_and(|n| n.parse::<u32>().is_ok())
        {
            return (Some(Op::List), head.len() + 1);
        }
    }
    (None, 0)
}
fn transform(text: &str, a: usize, b: usize, op: Op) -> Option<(String, usize, usize)> {
    let (start, end) = (byte(text, a.min(b)), byte(text, a.max(b)));
    let (left, body, right) = (&text[..start], &text[start..end], &text[end..]);
    let nl = newline(text);
    let pair = match op {
        Op::Bold => Some(("**".into(), "**".into())),
        Op::Italic => Some(("*".into(), "*".into())),
        Op::Strike => Some(("~~".into(), "~~".into())),
        Op::Link => Some(("[".into(), "](https://)".into())),
        Op::Code if body.contains(['\n', '\r']) => {
            Some((format!("{}{}", "```", nl), format!("{}{}", nl, "```")))
        }
        Op::Code => Some(("`".into(), "`".into())),
        _ => None::<(String, String)>,
    };
    if let Some((open, close)) = pair {
        let index = left.chars().count();
        let (out, at) =
            if let (Some(l), Some(r)) = (left.strip_suffix(&open), right.strip_prefix(&close)) {
                (format!("{l}{body}{r}"), index - open.chars().count())
            } else {
                (
                    format!("{left}{open}{body}{close}{right}"),
                    index + open.chars().count(),
                )
            };
        return Some((out, at, at + body.chars().count()));
    }
    let first = line_start(text, start);
    if op == Op::Table {
        let label = "Столбец 1";
        let insert = format!("| {label} | Столбец 2 |{nl}| --- | --- |{nl}| Текст | Текст |{nl}");
        let mut result = text.to_owned();
        result.insert_str(first, &insert);
        let from = text[..first].chars().count() + 2;
        return Some((result, from, from + label.chars().count()));
    }
    if op == Op::Continue {
        if start != end {
            return None;
        }
        let raw = &text[first..start];
        let stripped = raw.trim_start_matches([' ', '\t']);
        let padding = &raw[..raw.len() - stripped.len()];
        let (kind, count) = marker(stripped);
        let mut out = text.to_owned();
        let at = if stripped.len() == count && count > 0 {
            out.replace_range(first..start, "");
            text[..first].chars().count()
        } else {
            let prefix = match kind? {
                Op::Task => "- [ ] ".to_owned(),
                Op::List if stripped.starts_with(|c: char| c.is_ascii_digit()) => {
                    let n = stripped[..count - 2].parse::<u32>().ok()?.checked_add(1)?;
                    format!("{n}{}", &stripped[count - 2..count])
                }
                Op::List | Op::Quote => stripped[..count].into(),
                _ => return None,
            };
            let insert = format!("{nl}{padding}{prefix}");
            out.insert_str(start, &insert);
            a + insert.chars().count()
        };
        return Some((out, at, at));
    }
    let mut changes = vec![];
    let mut row = first;
    loop {
        let endline = row + text[row..].find(['\r', '\n']).unwrap_or(text.len() - row);
        let line = &text[row..endline];
        let content = line.trim_start_matches([' ', '\t']);
        let offset = line.len() - content.len();
        if !content.is_empty() || start == end {
            let (kind, count) = marker(content);
            if op == Op::Indent {
                changes.push((row, 0, "    "));
            } else if op == Op::Outdent {
                let shift = if line.starts_with('\t') {
                    1
                } else {
                    line.bytes().take(4).take_while(|&b| b == b' ').count()
                };
                changes.push((row, shift, ""));
            } else {
                let prefix = match (op, kind) {
                    (Op::Task, Some(Op::Task)) => "- ",
                    (k, Some(old)) if k == old => "",
                    (Op::Heading, _) => "## ",
                    (Op::Task, _) => "- [ ] ",
                    (Op::List, _) => "- ",
                    (Op::Quote, _) => "> ",
                    _ => return None,
                };
                changes.push((row + offset, count, prefix));
            }
        }
        if endline >= end || endline == text.len() {
            break;
        }
        row = endline
            + if text[endline..].starts_with("\r\n") {
                2
            } else {
                1
            };
        if row >= end {
            break;
        }
    }
    let mut out = text.to_owned();
    let (mut x, mut y) = (start, end);
    for (offset, count, prefix) in changes.into_iter().rev() {
        let adjust = |v: usize| {
            if v < offset {
                v
            } else {
                offset + prefix.len() + v.saturating_sub(offset + count)
            }
        };
        x = adjust(x);
        y = adjust(y);
        out.replace_range(offset..offset + count, prefix);
    }
    let from = out[..x].chars().count();
    let to = out[..y].chars().count();
    Some((out, from, to))
}

pub(super) fn editor(ui: &mut Ui, text: &mut String, id: Id, lines: usize, focus: bool) -> bool {
    let mut op = None;
    let mut state = TextEditState::load(ui.ctx(), id).unwrap_or_default();
    let range = state
        .cursor
        .char_range()
        .map(|r| {
            let ran = r.as_sorted_char_range();
            ran.start.0..ran.end.0
        })
        .unwrap_or_else(|| {
            let end = text.chars().count();
            end..end
        });
    let mut change = None;
    if ui.memory(|m| m.has_focus(id)) {
        ui.input_mut(|i| {
            for (key, action) in [(Key::B, Op::Bold), (Key::I, Op::Italic), (Key::K, Op::Link)] {
                if i.consume_key(Modifiers::COMMAND, key) {
                    op = Some(action);
                }
            }
            if i.key_pressed(Key::Enter) && i.modifiers.is_none() {
                change = transform(text, range.start, range.end, Op::Continue);
                if change.is_some() {
                    i.consume_key(Modifiers::NONE, Key::Enter);
                }
            }
        });
    }
    ui.horizontal_wrapped(|ui| {
        let shown = if ui.available_width() < 210. { 3 } else { 6 };
        ui.spacing_mut().item_spacing.x = 3.;
        for &(action, label, hint) in &COMMANDS[..shown] {
            if ui.small_button(label).on_hover_text(hint).clicked() {
                op = Some(action);
            }
        }
        ui.menu_button("Ещё", |ui| {
            for &(action, _, hint) in &COMMANDS[shown..] {
                if ui.button(hint).clicked() {
                    op = Some(action);
                    ui.close();
                }
            }
        });
    });
    if let Some(kind) = op {
        change = transform(text, range.start, range.end, kind);
    }
    let changed = change.is_some();
    if let Some((next, start, end)) = change {
        *text = next;
        state.cursor.set_char_range(Some(CCursorRange::two(
            CCursor::new(start),
            CCursor::new(end),
        )));
        state.store(ui.ctx(), id);
    }
    let response = ui.add(
        TextEdit::multiline(text)
            .id(id)
            .frame(egui::Frame::NONE)
            .desired_rows(lines)
            .desired_width(ui.available_width())
            .hint_text("Первая строка станет заголовком…"),
    );
    if focus || changed {
        response.request_focus();
    }
    changed || response.changed()
}
#[test]
fn toggles_and_unicode_selection_survive_multiline_edits() {
    for op in [Op::Bold, Op::Italic, Op::Strike, Op::Link, Op::Code] {
        for source in ["中文 текст", "1\r\n💡вторая", "1\rтри\nстроки"] {
            let len = source.chars().count();
            let (marked, start, end) = transform(source, 1, len, op).unwrap();
            assert_eq!(
                transform(&marked, start, end, op).unwrap(),
                (source.to_owned(), 1, len)
            );
            let (empty, start, end) = transform(source, 1, 1, op).unwrap();
            assert_eq!(
                transform(&empty, start, end, op).unwrap(),
                (source.to_owned(), 1, 1)
            );
        }
    }
    let (s, a, b) = transform("Один\r\n\r\nДва", 0, 11, Op::Task).unwrap();
    assert_eq!(s, "- [ ] Один\r\n\r\n- [ ] Два");
    assert_eq!(&s[byte(&s, a)..byte(&s, b)], "Один\r\n\r\n- [ ] Два");
    assert_eq!(transform("  - [x] Да", 4, 4, Op::Task).unwrap().0, "  - Да");
    assert_eq!(
        transform("a\rb\r1. c", 7, 7, Op::Quote).unwrap().0,
        "a\rb\r> c"
    );
    let (s, a, b) = transform("a\nb", 0, 3, Op::Indent).unwrap();
    assert_eq!(transform(&s, a, b, Op::Outdent).unwrap().0, "a\nb");
}
#[test]
fn table_keeps_selected_text_and_enter_continues_numbers_and_tasks() {
    let (t, a, b) = transform("a\rкофе", 3, 5, Op::Table).unwrap();
    assert_eq!(&t[byte(&t, a)..byte(&t, b)], "Столбец 1");
    assert!(t.ends_with("\rкофе") && !t.contains('\n'));
    for (line, result) in [
        ("  9. x", "  9. x\n  10. "),
        ("- [x] a", "- [x] a\n- [ ] "),
        ("- [ ] ", ""),
        ("- ", ""),
    ] {
        let n = line.chars().count();
        assert_eq!(transform(line, n, n, Op::Continue).unwrap().0, result);
    }
}
