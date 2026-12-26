//! The desktop widget shares search providers but never an editor, answer or selection.
use super::*;
use inline::{Flow, Request, Tier};
pub(super) const SLOT: usize = 2;
#[derive(Default)]
pub(super) struct Desktop {
    pub(super) query: String,
    pub(super) answer: Option<f64>,
    pub(super) focus: bool,
    pub(super) mode: Option<inline::Mode>,
    waiting: Option<(Id, ViewportId)>,
}
impl Desktop {
    fn compose(&self) -> String {
        use inline::Mode;
        let text = self.query.trim_start();
        match self.mode {
            Some(Mode::Task) if text.is_empty() => "+ ".into(),
            Some(Mode::Note) if text.is_empty() => "; ".into(),
            Some(Mode::Task) => format!("задача {text}"),
            Some(Mode::Note) => format!("заметка {text}"),
            Some(Mode::Command) => format!("> {text}"),
            None => text.into(),
        }
    }
}

impl Search {
    fn cancel_desktop_results(&mut self) {
        self.views[SLOT] = ResultView::default();
        self.desktop.waiting = None;
    }
}

fn suggestions(pref: &crate::find::Preferences, folders: &SavedFolders) -> Vec<Row> {
    let mut out = Vec::new();
    let mut seen = HashSet::new();
    for (queries, title, limit) in [
        (&pref.favorites, "Избранное", 10),
        (
            &pref.history,
            "История",
            if pref.remember && pref.desktop.history {
                8
            } else {
                0
            },
        ),
    ] {
        for q in queries
            .iter()
            .filter(|s| seen.insert(s.to_lowercase()))
            .take(limit)
        {
            out.push(Row::new(q, SEARCH, title, Target::Query(q.clone())));
        }
    }
    let mut files = HashSet::new();
    for (paths, title, n) in [
        (&pref.pinned, "Закреплено", 10),
        (
            &pref.recent,
            "Недавние",
            if pref.remember && pref.desktop.recent {
                6
            } else {
                0
            },
        ),
    ] {
        for mut row in paths
            .iter()
            .filter_map(|path| folders.row(pref, path, title))
            .filter(|row| files.insert(row.identity()))
            .take(n)
        {
            if let Target::File(e) = &row.target
                && !e.is_dir
                && e.path
                    .extension()
                    .is_some_and(|e| e.eq_ignore_ascii_case("lnk") || e.eq_ignore_ascii_case("url"))
                && let Some(stem) = e.path.file_stem()
            {
                row.name = stem.to_string_lossy().into_owned();
            }
            out.push(row);
        }
    }
    out
}

fn quick_row(query: &str, answer: Option<f64>) -> Option<Row> {
    if let Some((value, text)) = calculator::evaluate(query, answer) {
        return Some(Row::new(
            text,
            "\u{e8ef}",
            "Калькулятор",
            Target::Calculator(value),
        ));
    }
    let input = query.trim_start();
    let filter = crate::find::Filter::from(input);
    let (kind, text) = if let Some(kind) = filter.create {
        (kind, filter.text)
    } else if let Some(body) = input.strip_prefix([';', '；']) {
        (Kind::Notes, body.trim().to_owned())
    } else {
        let body = input.strip_prefix(['+', '＋'])?;
        (Kind::Tasks, body.trim().to_owned())
    };
    let (label, hint) = if kind == Kind::Tasks {
        ("Добавить задачу", "Введите задачу")
    } else {
        ("Создать заметку", "Введите заметку")
    };
    let name = if text.is_empty() { hint } else { label };
    Some(Row::new(
        name,
        journal_tool(kind).icon(),
        label,
        Target::Create(kind, text),
    ))
}

impl Desk {
    fn desktop_popup(&mut self, ctx: &Context) {
        let draft = &self.search.desktop;
        let q = draft.compose();
        self.quick_query = inline::handoff(&q, calculator::evaluate(&q, draft.answer).is_some());
        self.search.desktop.query.clear();
        self.search.desktop.mode = None;
        self.search.cancel_desktop_results();
        self.search.views[1] = ResultView::default();
        self.quick = Some(false);
        self.quick_focus = true;
        let target = crate::widgets::Key::Quick(false).id();
        if !crate::testing() {
            ctx.send_viewport_cmd_to(target, ViewportCommand::Focus);
        }
        ctx.request_repaint_of(target);
        ctx.request_repaint_of(ViewportId::ROOT);
    }
    fn desktop_suggestions(&mut self, ui: &mut Ui) {
        self.search
            .folders
            .refresh(ui.ctx(), &self.options.discover);
        let rows = suggestions(&self.options.discover, &self.search.folders);
        if rows.is_empty() {
            ui.add_space(6.);
            ui.weak("Начните вводить название файла или приложения.");
            ui.weak("Для вычисления введите, например, 28 × 4.");
            return;
        }
        let mut chosen = None;
        let mut favorite = None;
        ScrollArea::vertical()
            .id_salt("recommendations")
            .show(ui, |ui| {
                let mut section = "";
                for (i, row) in rows.iter().enumerate() {
                    if row.source != section {
                        section = &row.source;
                        caption(ui, section);
                    }
                    let button = nav(ui, &row.name, row.icon, "", false);
                    if button.clicked() {
                        chosen = Some(i);
                    }
                    if let Target::Query(text) = &row.target {
                        button.context_menu(|ui| {
                            if ui
                                .button(if self.options.discover.favorites.contains(text) {
                                    "Убрать из избранного"
                                } else {
                                    "В избранное"
                                })
                                .clicked()
                            {
                                favorite = Some(text.clone());
                                ui.close();
                            }
                        });
                    }
                }
            });
        if let Some(text) = favorite {
            self.options.discover.toggle_favorite(&text);
        }
        if let Some(i) = chosen {
            let row = &rows[i];
            self.activate_search(ui, row, "", Source::Desktop);
            if matches!(row.target, Target::Query(_))
                && self.options.discover.desktop.mode != "inline"
            {
                self.desktop_popup(ui.ctx());
            }
        }
    }
}
impl Desk {
    pub fn pinned_search(&mut self, ui: &mut Ui) {
        ui.push_id("desktop-search", |ui| self.desktop_body(ui));
    }
    fn desktop_body(&mut self, ui: &mut Ui) {
        let bounds = ui.available_rect_before_wrap().intersect(ui.clip_rect());
        let tier = inline::tier(bounds.width(), bounds.height());
        let hover = ui.input(|i| i.pointer.hover_pos().is_some_and(|p| bounds.contains(p)));
        let masked = self.options.discover.desktop.mask && !hover;
        let room = matches!(tier, Tier::Card | Tier::Hub);
        if masked {
            self.search.cancel_desktop_results();
            ui.horizontal(|ui| {
                ui.label(RichText::new(EYE).font(symbols(16.)).color(quiet(ui)));
                ui.add(Label::new("Наведите для поиска").truncate());
            });
            return;
        }
        if tier == Tier::Micro {
            self.search.cancel_desktop_results();
            ui.vertical_centered(|ui| {
                if glyph(ui, SEARCH, "Открыть поиск").clicked() {
                    self.desktop_popup(ui.ctx());
                }
            });
            return;
        }
        let edit_id = ui.make_persistent_id("query");
        let keyboard = ui.memory(|m| m.has_focus(edit_id)) && ui.input(|i| i.focused);
        // egui clears keyboard focus on Escape at the start of the pass.
        // Only that key can be handled on behalf of the previous editor.
        let escape = ui.input(|i| i.focused && i.key_pressed(Key::Escape) && !i.modifiers.any())
            && !Popup::is_any_open(ui.ctx())
            && ui.memory(|m| {
                m.has_focus(edit_id) || (m.focused().is_none() && m.had_focus_last_frame(edit_id))
            });
        let (enter, delta, expand) = if keyboard {
            ui.input(|i| {
                (
                    i.key_pressed(Key::Enter),
                    isize::from(i.key_pressed(Key::ArrowDown))
                        - isize::from(i.key_pressed(Key::ArrowUp)),
                    i.modifiers.ctrl && i.key_pressed(Key::Enter),
                )
            })
        } else {
            (false, 0, false)
        };
        let mut clear = escape;
        let mut open = expand;
        let mut edited = false;
        let wide = bounds.width() >= 280.;
        let desktop = &mut self.search.desktop;
        let backspace =
            keyboard && desktop.query.is_empty() && ui.input(|i| i.key_pressed(Key::Backspace));
        ui.horizontal(|ui| {
            ui.spacing_mut().item_spacing.x = 4.;
            if glyph(ui, SEARCH, "Открыть полную палитру · Ctrl + Enter").clicked()
            {
                open = true;
            }
            if let Some(active) = desktop.mode {
                let (glyph, name) = match active {
                    inline::Mode::Task => ("+", "Задача"),
                    inline::Mode::Note => (";", "Заметка"),
                    inline::Mode::Command => (">", "Команда"),
                };
                clear |= ui
                    .small_button(if bounds.width() >= 350. { name } else { glyph })
                    .on_hover_text("Выйти из режима и очистить")
                    .clicked();
            }
            let reserve = if wide { 68. } else { 34. };
            let width = (ui.available_width() - reserve).max(54.);
            let r = ui.add_sized(
                [width, 30.],
                TextEdit::singleline(&mut desktop.query)
                    .id(edit_id)
                    .char_limit(2048)
                    .hint_text(match desktop.mode {
                        Some(inline::Mode::Task) => "Что сделать?",
                        Some(inline::Mode::Note) => "Текст заметки",
                        Some(inline::Mode::Command) => "Команда",
                        None if wide => "Найти или вычислить",
                        None => "Поиск",
                    }),
            );
            edited = r.changed();
            if std::mem::take(&mut desktop.focus) || enter || delta != 0 {
                r.request_focus();
            }
            if !desktop.query.is_empty() || desktop.mode.is_some() {
                clear |= glyph(ui, CLOSED, "Очистить · Esc").clicked();
            }
            if wide {
                ui.menu_button(RichText::new(PREFS).font(symbols(14.)), |ui| {
                    ui.set_max_width(315.);
                    self.options.discover.desktop.ui(ui);
                })
                .response
                .on_hover_text("Настроить виджет поиска");
            }
        });
        if clear {
            desktop.query.clear();
            desktop.mode = None;
            desktop.focus = true;
            self.search.cancel_desktop_results();
            ui.ctx().request_repaint();
            return;
        }
        let old_mode = desktop.mode;
        inline::latch(&mut desktop.mode, &mut desktop.query, backspace);
        if desktop.mode != old_mode {
            ui.ctx().request_repaint();
        }
        if open {
            self.desktop_popup(ui.ctx());
            return;
        }
        let q = desktop.compose();
        let quick = quick_row(&q, desktop.answer);
        let flow = inline::flow(Request {
            query: &q,
            mode: &self.options.discover.desktop.mode,
            masked,
            local: quick.is_some(),
            room,
            edited,
            enter,
        });
        if flow != Flow::Inline {
            self.search.cancel_desktop_results();
        }
        match flow {
            Flow::Masked => (),
            Flow::Popup => self.desktop_popup(ui.ctx()),
            Flow::Wait => {
                if !matches!(tier, Tier::Compact) {
                    ui.weak("Enter · открыть полную палитру");
                }
            }
            Flow::Empty => {
                if enter {
                    self.desktop_popup(ui.ctx());
                    return;
                }
                if tier != Tier::Compact {
                    ui.horizontal_wrapped(|ui| {
                        for (label, prefix) in [
                            ("Задача", "+ "),
                            ("Заметка", "; "),
                            ("Команда", "> "),
                            ("Счёт", "= "),
                        ] {
                            if ui.small_button(label).clicked() {
                                self.search.desktop.query = prefix.to_owned();
                                self.search.desktop.focus = true;
                                ui.ctx().request_repaint();
                            }
                        }
                    });
                }
                if room {
                    self.desktop_suggestions(ui);
                }
            }
            Flow::Local => {
                let Some(row) = quick else { return };
                let disabled = matches!(&row.target,Target::Create(_,s) if s.trim().is_empty());
                let clicked =
                    tier != Tier::Compact && nav(ui, &row.name, row.icon, "", false).clicked();
                if !disabled && (clicked || enter) {
                    self.activate_search(ui, &row, &q, Source::Desktop);
                }
                if room {
                    ui.weak(if matches!(row.target, Target::Calculator(_)) {
                        "Enter · скопировать результат"
                    } else {
                        "Enter · сохранить в Glide"
                    });
                }
            }
            Flow::Inline => self.desktop_results(ui, &q, enter, delta),
        }
    }
    fn desktop_index(&self, filter: &crate::find::Filter) -> bool {
        filter.use_index(
            &self.options.discover,
            self.options.everything,
            self.search.desktop.answer,
        )
    }

    fn desktop_results(&mut self, ui: &mut Ui, q: &str, enter: bool, delta: isize) {
        let pref = &self.options.discover;
        let answer = self.search.desktop.answer;
        let mut filter = crate::find::Filter::from(q);
        if filter.bad {
            self.search.cancel_desktop_results();
            ui.weak("Проверьте тип, дату или размер файла.");
            return;
        }
        filter.apply_tab(pref, None);
        let index = !crate::testing() && self.desktop_index(&filter);
        let key = Id::unique((q, filter.only, index));
        if self.search.views[SLOT].query != Some(key) {
            self.search.cancel_desktop_results();
            self.search.views[SLOT].query = Some(key);
        }
        self.search.update(ui.ctx(), &filter, index, SLOT, pref);
        if index && self.search.views[SLOT].pager(ui) {
            self.search.desktop.waiting = None;
            self.search.desktop.focus = true;
            return;
        }
        let view = &self.search.views[SLOT];
        let pending = index && view.results.is_none();
        let indexed = match &view.results {
            Some(Ok((entries, _))) => entries.as_slice(),
            Some(Err(err)) => {
                let retry = ui
                    .horizontal_wrapped(|ui| {
                        ui.weak(*err);
                        ui.small_button("Повторить").clicked()
                    })
                    .inner;
                if retry || enter {
                    self.search.views[SLOT].results = None;
                    self.search.desktop.waiting = None;
                    ui.ctx().request_repaint();
                    return;
                }
                &[]
            }
            None => &[],
        };
        let more = view.offset() > 0;
        let mut rows = if more {
            self.more_index_rows(&filter, indexed)
        } else {
            self.rows_with_answer(&filter, indexed, answer)
        };
        let total = rows.len();
        let n = if more { total } else { inline::limit(total) };
        rows.truncate(n);
        ui.horizontal(|ui| {
            if pending {
                ui.spinner();
            }
            if total > n {
                if ui.small_button(format!("Показать все · {total}")).clicked() {
                    self.desktop_popup(ui.ctx());
                }
            } else if pending {
                ui.weak("Поиск в Everything…");
            } else if n == 0 {
                ui.weak("Нет совпадений");
            } else {
                ui.weak(format!("Найдено · {n}"));
            }
            if crate::find::savable(q)
                && ui
                    .small_button(if self.options.discover.favorites.iter().any(|v| v == q) {
                        "Открепить"
                    } else {
                        "Закрепить"
                    })
                    .clicked()
            {
                self.options.discover.toggle_favorite(q);
            }
        });
        let view = &mut self.search.views[SLOT];
        if view.query != Some(key) {
            return;
        }
        let mut selected = view.locate(&rows);
        let lost = view.selected.is_some() && selected.is_none();
        let fallback = rows.first().is_some_and(|r| {
            matches!(r.target, Target::Web(_) | Target::Create(..)) && filter.explicit_web.is_none()
        });
        if !fallback && selected.is_none() && n > 0 && !lost {
            selected = Some(0);
        }
        if delta != 0 {
            selected = inline::move_selection(selected, delta, n);
        }
        let mut chosen = None;
        let pending_enter = &mut self.search.desktop.waiting;
        let owner = ui.ctx().viewport_id();
        if enter && pending {
            *pending_enter = Some((key, owner));
        } else if !pending {
            let resumed = pending_enter.take() == Some((key, owner)) && ui.input(|i| i.focused);
            if (enter || resumed) && !lost && !matches!(view.results, Some(Err(_))) {
                let (next, activate) = inline::submit(selected, n, fallback);
                selected = next;
                if activate {
                    chosen = next;
                }
            }
        }
        view.selected = selected.map(|i| rows[i].identity());
        ScrollArea::vertical()
            .id_salt(("desktop-results", key))
            .show(ui, |ui| {
                for (i, row) in rows.iter().enumerate() {
                    let response = nav(ui, &row.name, row.icon, "", selected == Some(i))
                        .on_hover_text(&row.source);
                    if response.clicked() {
                        chosen = Some(i);
                    }
                    if delta != 0 && selected == Some(i) {
                        response.scroll_to_me(None);
                    }
                }
            });
        if let Some(i) = chosen {
            self.search.desktop.waiting = None;
            self.activate_search(ui, &rows[i], q, Source::Desktop);
        }
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    fn suggestions(pref: &crate::find::Preferences) -> Vec<Row> {
        super::suggestions(pref, &SavedFolders::default())
    }
    #[test]
    fn desktop_index_decision_uses_only_its_own_answer() {
        with_desk(|_, d| {
            let filter = crate::find::Filter::from("ans-5");
            d.options.everything = true;
            d.search.answer = Some(8.);
            d.search.desktop.answer = None;
            assert!(d.desktop_index(&filter));
            d.search.answer = None;
            d.search.desktop.answer = Some(3.);
            assert!(!d.desktop_index(&filter));
            d.options.everything = false;
            assert!(!d.desktop_index(&crate::find::Filter::from("doc:я")));
        });
    }
    #[test]
    fn desktop_folder_suggestions_obey_category_and_keep_dotted_names() {
        use crate::find::results::Categories;
        let mut pref = crate::find::Preferences {
            remember: true,
            pinned: vec![r"D:\Atlas.url\".into(), r"D:\Atlas.txt".into()],
            recent: vec![r"\\example.invalid\test\Atlas\".into()],
            categories: Categories::parse("folder:off"),
            ..Default::default()
        };
        let rows = suggestions(&pref);
        assert_eq!(rows.len(), 1);
        assert_eq!(rows[0].name, "Atlas.txt");
        pref.categories = Categories::parse("app:off,file:off,doc:off,folder:search");
        let rows = suggestions(&pref);
        assert_eq!(rows.len(), 2);
        assert_eq!(rows[0].name, "Atlas.url");
        assert!(rows.iter().all(|r| r.kind() == "Папка"));
    }
    #[test]
    fn desktop_settings_persist_filters_without_storing_a_query() {
        let mut pref: crate::find::Preferences = serde_json::from_str("{}").unwrap();
        assert_eq!(pref.desktop.mode, "inline");
        assert!(pref.desktop.history && pref.desktop.recent && !pref.desktop.mask);
        pref.desktop.mode = "invalid".into();
        pref.validate();
        assert_eq!(pref.desktop.mode, "inline");
        pref.desktop.mode = "instant".into();
        pref.desktop.mask = true;
        pref.desktop.recent = false;
        let copy: crate::find::Preferences =
            serde_json::from_value(serde_json::to_value(&pref).unwrap()).unwrap();
        assert!(copy.desktop.mask && !copy.desktop.recent && copy.desktop.history);
        assert_eq!(copy.desktop.mode, "instant");
    }
    #[test]
    fn desktop_recommendations_are_bounded_deduplicated_and_can_be_hidden() {
        let mut pref = crate::find::Preferences::default();
        let dir = tempfile::tempdir().unwrap();
        for i in 1..=20 {
            pref.favorites.push(format!("Важное {i}"));
            pref.history.push(format!("Запрос {i}"));
            pref.recent.push(dir.path().join(format!("Файл {i}.lnk")));
        }
        pref.history.insert(0, "важное 1".to_owned());
        assert_eq!(suggestions(&pref).len(), 10);
        pref.remember = true;
        let rows = suggestions(&pref);
        assert_eq!(rows.len(), 24);
        assert_eq!(rows[10].name, "Запрос 1");
        assert_eq!(rows[18].name, "Файл 1");
        pref.desktop.recent = false;
        assert_eq!(suggestions(&pref).len(), 18);
        pref.desktop.history = false;
        assert_eq!(suggestions(&pref).len(), 10);
    }
    #[test]
    fn desktop_changing_query_drops_old_answer_and_delayed_enter() {
        with_desk(|ctx, d| {
            d.search.desktop.query = "старый".into();
            d.search.desktop.focus = true;
            frame(ctx, d, None, true);
            let old = d.search.views[SLOT].query.unwrap();
            let (tx, rx) = mpsc::channel();
            d.search.views[SLOT].pending = Some(rx);
            d.search.desktop.waiting = Some((old, ctx.viewport_id()));
            d.search.desktop.query = "новый".into();
            frame(ctx, d, None, true);
            assert_ne!(d.search.views[SLOT].query, Some(old));
            assert!(d.search.desktop.waiting.is_none());
            assert!(tx.send(("старый".into(), Ok((vec![], None)))).is_err());
            assert!(d.quick.is_none());
        })
    }
    fn with_desk(check: impl FnOnce(&Context, &mut Desk)) {
        let dir = tempfile::tempdir().unwrap();
        let ctx = Context::default();
        crate::style::fonts(&ctx);
        crate::style::theme(&ctx, true);
        let mut desk = Desk::new(
            &ctx,
            crate::model::Layout::default(),
            dir.path().join("layout.json"),
        );
        desk.options.discover.menu = false;
        desk.options.discover.store = false;
        desk.options.everything = false;
        desk.query = "основной запрос".into();
        desk.quick_query = "быстрый запрос".into();
        check(&ctx, &mut desk);
    }
    fn frame(ctx: &Context, d: &mut Desk, key: Option<Key>, hover: bool) {
        let mut raw = RawInput {
            screen_rect: Some(Rect::from_min_size(Pos2::ZERO, vec2(440., 340.))),
            focused: true,
            ..Default::default()
        };
        raw.events.push(if hover {
            Event::PointerMoved(pos2(32., 32.))
        } else {
            Event::PointerGone
        });
        if let Some(key) = key {
            for pressed in [true, false] {
                raw.events.push(Event::Key {
                    key,
                    physical_key: None,
                    pressed,
                    repeat: false,
                    modifiers: Modifiers::NONE,
                });
            }
        }
        ctx.run_ui(raw, |ui| d.pinned_search(ui))
            .drop_without_applying_deltas();
    }
    #[test]
    fn desktop_headless_independent_focus_selection_and_mask() {
        with_desk(|ctx, d| {
            d.search.desktop.query = "настройки:".into();
            d.search.desktop.focus = true;
            d.options.discover.desktop.mask = true;
            frame(ctx, d, None, false);
            assert!(d.search.views[SLOT].query.is_none());
            frame(ctx, d, None, true);
            assert!(d.search.views[SLOT].query.is_some());
            frame(ctx, d, Some(Key::ArrowDown), true);
            let rows = d.rows(&crate::find::Filter::from("настройки:"), &[]);
            assert_eq!(d.search.views[SLOT].locate(&rows), Some(1));
            assert!(d.search.views[0].selected.is_none());
            assert!(d.search.views[1].selected.is_none());
            frame(ctx, d, None, false);
            assert!(d.search.views[SLOT].selected.is_none());
            assert_eq!(d.search.desktop.query, "настройки:");
            assert_eq!(d.query, "основной запрос");
            assert_eq!(d.quick_query, "быстрый запрос");
            assert!(
                !serde_json::to_string(&d.options.discover)
                    .unwrap()
                    .contains("настройки:")
            );
        })
    }
    #[test]
    fn desktop_headless_explicit_handoff_leaves_manager_unchanged() {
        with_desk(|ctx, d| {
            d.options.discover.desktop.mode = "enter".into();
            d.search.desktop.query = "  проверка  ".into();
            d.search.desktop.focus = true;
            frame(ctx, d, None, true);
            assert!(d.quick.is_none());
            frame(ctx, d, Some(Key::Enter), true);
            assert_eq!(d.quick, Some(false));
            assert_eq!(d.quick_query, "проверка");
            assert!(d.quick_focus);
            assert!(d.search.desktop.query.is_empty());
            assert_eq!(d.query, "основной запрос");
        })
    }
    #[test]
    fn desktop_escape_does_not_clear_a_draft_while_another_editor_owns_focus() {
        with_desk(|ctx, d| {
            d.search.desktop.query = "; личный черновик".into();
            frame(ctx, d, None, true);
            ctx.memory_mut(|m| m.request_focus(Id::unique("another-editor")));
            frame(ctx, d, Some(Key::Escape), true);
            assert_eq!(d.search.desktop.query, "; личный черновик");
            assert_eq!(d.quick_query, "быстрый запрос");
            assert_eq!(d.query, "основной запрос");
        });
    }
    #[test]
    fn desktop_headless_drafts_and_calculator_never_reach_provider() {
        with_desk(|ctx, d| {
            d.options.discover.desktop.mode = "instant".into();
            for value in ["+ задача", "; заметка", "2+3"] {
                d.search.desktop.query = value.into();
                d.search.desktop.focus = true;
                frame(ctx, d, None, true);
                assert!(d.quick.is_none());
                assert!(d.search.views[SLOT].pending.is_none());
                assert!(d.search.views[SLOT].last.is_empty());
                assert!(d.options.discover.history.is_empty());
            }
            frame(ctx, d, Some(Key::Escape), true);
            assert!(d.search.desktop.query.is_empty());
            assert_eq!(d.quick_query, "быстрый запрос");
        })
    }
}
