//! Detached settings window hosted by the same executable. The child has
//! no profile handle and starts no desktop services. Anonymous stdin/stdout
//! pipes carry a bounded allowlist, never a copy of the user's layout.
use super::*;
use crate::{hotkeys, workspace::Page};
use eframe::egui;
use std::{
    io::{self, Read, Write},
    os::windows::process::CommandExt,
    process::{Child, Command, Stdio},
    time::{Duration, Instant, SystemTime},
};
const TITLE: &str = "Настройки Glide Rust";
const LIMIT: usize = 32 * 1024;

#[derive(Clone, Serialize, Deserialize, PartialEq, Debug)]
#[serde(deny_unknown_fields)]
struct State {
    dark: bool,
    single_click: bool,
    icon_size: f32,
    shortcuts: hotkeys::Set,
    surface: u8,
    dim: u8,
    tone: f32,
    color: usize,
    animation: usize,
    vertical: bool,
    reverse: bool,
    compact: bool,
    previews: bool,
    double_ctrl: bool,
    desktop_click: bool,
    everything: bool,
    hover: bool,
    mask: bool,
    unified: bool,
    screen_memory: bool,
    auto_backup: bool,
    menu: bool,
    store: bool,
    personal: bool,
    web: bool,
}
impl State {
    fn get(d: &Desk) -> Self {
        Self::capture(
            &d.options,
            d.layout.dark,
            d.layout.single_click,
            d.layout.icon_size,
        )
    }
    fn capture(p: &Options, dark: bool, single_click: bool, icon_size: f32) -> Self {
        Self {
            dark,
            single_click,
            icon_size,
            shortcuts: hotkeys::selected(p),
            surface: p.surface,
            dim: p.dim,
            tone: p.tone,
            color: p.color,
            animation: p.animation,
            vertical: p.vertical,
            reverse: p.reverse,
            compact: p.compact,
            previews: p.previews,
            double_ctrl: p.double_ctrl,
            desktop_click: p.desktop_click,
            everything: p.everything,
            hover: p.hover,
            mask: p.mask,
            unified: p.unified,
            screen_memory: p.screen_memory,
            auto_backup: p.auto_backup,
            menu: p.discover.menu,
            store: p.discover.store,
            personal: p.discover.personal,
            web: p.discover.web,
        }
    }
    fn write(&self, p: &mut Options) {
        p.surface = self.surface;
        p.dim = self.dim;
        p.tone = self.tone;
        p.color = self.color;
        p.animation = self.animation;
        p.vertical = self.vertical;
        p.reverse = self.reverse;
        p.compact = self.compact;
        p.previews = self.previews;
        p.double_ctrl = self.double_ctrl;
        p.desktop_click = self.desktop_click;
        p.everything = self.everything;
        p.hover = self.hover;
        p.mask = self.mask;
        p.unified = self.unified;
        p.screen_memory = self.screen_memory;
        p.auto_backup = self.auto_backup;
        p.discover.menu = self.menu;
        p.discover.store = self.store;
        p.discover.personal = self.personal;
        p.discover.web = self.web;
        if self.shortcuts != hotkeys::selected(p) {
            hotkeys::store(p, self.shortcuts);
        }
    }
    fn valid(&self) -> bool {
        let mut p = Options::default();
        self.write(&mut p);
        hotkeys::clean(&mut p);
        self.shortcuts == hotkeys::selected(&p)
            && (12.0..=256.0).contains(&self.icon_size)
            && self.surface <= 3
            && (20..=95).contains(&self.dim)
            && (0.0..=1.0).contains(&self.tone)
            && self.color < 8
            && self.animation < 3
    }
    fn apply(&self, ctx: &Context, d: &mut Desk) {
        d.layout.dark = self.dark;
        d.layout.icon_size = self.icon_size;
        d.layout.single_click = self.single_click;
        self.write(&mut d.options);
        d.options.apply(ctx, self.dark);
    }
}
/// Only fields actually edited in the child are candidates for replacement.
/// Competing edits of one field require the user to refresh before retrying.
fn merge(original: &State, changed: &State, now: &State) -> Result<State, &'static str> {
    if !changed.valid() {
        return Err("В настройках есть неподдерживаемые значения.");
    }
    let base = serde_json::json!(original);
    let patch = serde_json::json!(changed);
    let mut current = serde_json::json!(now);
    for (field, value) in patch.as_object().unwrap() {
        if value == &base[field] {
            continue;
        }
        if current[field] != base[field] && current[field] != *value {
            return Err("Это поле уже изменено в основном окне. Обновите параметры и повторите.");
        }
        current[field] = value.clone();
    }
    let merged: State =
        serde_json::from_value(current).map_err(|_| "Ошибка получения настроек.")?;
    if merged.valid() {
        Ok(merged)
    } else {
        Err("Проверьте значения параметров.")
    }
}
#[derive(Deserialize, Serialize)]
enum Reply {
    Show { state: State, tab: usize },
    Applied(State),
    Error(String),
    Focus,
    Managed(usize),
}
#[derive(Serialize, Deserialize)]
enum Action {
    Apply { base: State, edited: State },
    Reload,
    Manage(usize),
    Ack,
}
fn write_packet(w: &mut impl Write, msg: &impl Serialize) -> io::Result<()> {
    let data = serde_json::to_vec(msg)?;
    if data.len() > LIMIT {
        return Err(io::ErrorKind::InvalidData.into());
    }
    w.write_all(&(data.len() as u32).to_le_bytes())?;
    w.write_all(&data)?;
    w.flush()
}
fn read_packet<T: serde::de::DeserializeOwned>(reader: &mut impl Read) -> io::Result<T> {
    let mut n = [0u8; 4];
    reader.read_exact(&mut n)?;
    let len = u32::from_le_bytes(n) as usize;
    if !(1..=LIMIT).contains(&len) {
        return Err(io::ErrorKind::InvalidData.into());
    }
    let mut data = vec![0; len];
    reader.read_exact(&mut data)?;
    Ok(serde_json::from_slice(&data)?)
}
mod pipe;
#[cfg(test)]
mod window_tests;
use pipe::{Inbox, Outbox, incoming};

const START_LIMIT: Duration = Duration::from_secs(30);
const HOTKEY_LIMIT: Duration = Duration::from_secs(12);
const REPLY_LIMIT: Duration = Duration::from_secs(30);
const REQUEST_LIMIT: Duration = Duration::from_secs(15);
const LOST: &str = "Нет ответа от окна настроек. Проверьте применённые значения в основном окне и заново откройте настройки.";
const DATA_LINKS: [(&str, usize); 2] = [("Импорт DeskBox и папки", 1), ("Резервные копии", 3)];

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Request {
    sent: SystemTime,
    action: Action,
}
impl Request {
    fn new(action: Action) -> Self {
        Self {
            action,
            sent: SystemTime::now(),
        }
    }
    fn fresh(&self, now: SystemTime) -> bool {
        now.duration_since(self.sent)
            .is_ok_and(|age| age < REQUEST_LIMIT)
    }
}

// The child has no profile handle or persistence. Closing our process handle
// alone would leave a wedged worker and both blocked OS pipe handles alive.
struct Worker(Child);
impl Drop for Worker {
    fn drop(&mut self) {
        if !matches!(self.0.try_wait(), Ok(Some(_))) {
            let _ = self.0.kill();
        }
    }
}
struct PendingKeys {
    base: State,
    new: State,
    until: Instant,
}
struct Process {
    worker: Worker,
    writer: Outbox<Reply>,
    requests: Inbox<Request>,
    waiting: Option<PendingKeys>,
    // The initial Show and subsequent Focus requests require a UI round trip.
    ping: Option<Instant>,
}
impl Process {
    fn exchange(
        &mut self,
        ctx: &Context,
        d: &mut Desk,
        writable: bool,
        focus: bool,
    ) -> io::Result<()> {
        let now = Instant::now();
        self.writer.check(now)?;
        self.requests.check()?;
        if self.ping.is_some_and(|until| now >= until) {
            return Err(io::ErrorKind::TimedOut.into());
        }
        if focus && self.ping.is_none() {
            self.writer.send(Reply::Focus, now)?;
            self.ping = Some(now + REPLY_LIMIT);
        }
        if self.waiting.is_some() || self.ping.is_some() {
            ctx.request_repaint_after(Duration::from_millis(200));
        }
        let reply = if let Some(keys) = self.waiting.take() {
            if now >= keys.until || !writable {
                d.key_editor.cancel_proposal(keys.new.shortcuts);
                Reply::Error(
                    "Проверку сочетаний остановили. Сверьте клавиши в основном окне.".into(),
                )
            } else if d.key_editor.busy() {
                self.waiting = Some(keys);
                return Ok(());
            } else if hotkeys::selected(&d.options) != keys.new.shortcuts {
                Reply::Error("Сочетание уже занято. Выберите другое.".into())
            } else {
                commit(ctx, d, &keys.base, &keys.new)
            }
        } else {
            let Some(request) = self.requests.next()? else {
                return Ok(());
            };
            if !request.fresh(SystemTime::now()) {
                return Err(io::ErrorKind::TimedOut.into());
            }
            match request.action {
                Action::Ack => {
                    if self.ping.take().is_none() {
                        return Err(io::ErrorKind::InvalidData.into());
                    }
                    return Ok(());
                }
                Action::Reload => Reply::Show {
                    state: State::get(d),
                    tab: usize::MAX,
                },
                Action::Manage(page) if page <= 5 => {
                    d.show_manager(ctx);
                    d.go(Page::Settings);
                    d.settings_page = page;
                    Reply::Managed(page)
                }
                Action::Manage(_) => Reply::Error("Такого раздела настроек нет.".into()),
                Action::Apply { base, edited } => {
                    if !writable {
                        Reply::Error("Режим чтения. Восстановите профиль в основном окне.".into())
                    } else if !base.valid() {
                        Reply::Error("Параметры окна устарели. Обновите их.".into())
                    } else if d.key_editor.busy() {
                        Reply::Error("Завершите изменение горячих клавиш.".into())
                    } else {
                        let current = State::get(d);
                        match merge(&base, &edited, &current) {
                            Err(e) => Reply::Error(e.into()),
                            Ok(new) if current.shortcuts != new.shortcuts && !crate::testing() => {
                                let until = now + HOTKEY_LIMIT;
                                d.key_editor.propose_until(new.shortcuts, until);
                                self.waiting = Some(PendingKeys {
                                    base: current,
                                    new,
                                    until,
                                });
                                ctx.request_repaint_after(Duration::from_millis(200));
                                return Ok(());
                            }
                            Ok(new) => commit(ctx, d, &current, &new),
                        }
                    }
                }
            }
        };
        self.writer.send(reply, now)
    }
}
#[derive(Default)]
pub(crate) struct Host {
    child: Option<Process>,
}
impl Host {
    fn start(ctx: &Context, d: &Desk) -> io::Result<Process> {
        let mut command = Command::new(std::env::current_exe()?);
        command
            .arg("--preferences-worker")
            .creation_flags(0x08000000)
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::null());
        if crate::testing() {
            command.arg("--preview");
        }
        let mut worker = Worker(command.spawn()?);
        let mut writer = Outbox::start(
            worker.0.stdin.take().ok_or(io::ErrorKind::BrokenPipe)?,
            ctx.clone(),
        )?;
        let requests = incoming(
            worker.0.stdout.take().ok_or(io::ErrorKind::BrokenPipe)?,
            ctx.clone(),
        )?;
        let now = Instant::now();
        writer.send(
            Reply::Show {
                state: State::get(d),
                tab: d.settings_page,
            },
            now,
        )?;
        Ok(Process {
            worker,
            writer,
            requests,
            waiting: None,
            ping: Some(now + START_LIMIT),
        })
    }
    fn stop(&mut self, d: &mut Desk) {
        if let Some(p) = self.child.take() {
            if let Some(keys) = p.waiting {
                d.key_editor.cancel_proposal(keys.new.shortcuts);
            }
            d.health.event(crate::diagnostics::Code::SettingsClosed);
        }
    }
    pub fn tick(&mut self, ctx: &Context, d: &mut Desk, writable: bool) {
        let open = std::mem::take(&mut d.open_preferences);
        if self
            .child
            .as_mut()
            .is_some_and(|p| !matches!(p.worker.0.try_wait(), Ok(None)))
        {
            self.stop(d);
        }
        if let Some(p) = &mut self.child {
            if let Err(e) = p.exchange(ctx, d, writable, open) {
                let notify = e.kind() != io::ErrorKind::BrokenPipe
                    || p.waiting.is_some()
                    || p.ping.is_some()
                    || open;
                self.stop(d);
                if notify {
                    d.files.notice.set(LOST.to_owned());
                    d.show_manager(ctx);
                    d.go(Page::Settings);
                }
            }
        } else if open {
            match Self::start(ctx, d) {
                Ok(p) => {
                    d.health.event(crate::diagnostics::Code::SettingsOpened);
                    self.child = Some(p);
                }
                Err(_) => {
                    d.files
                        .notice
                        .set("Не удалось запустить окно настроек.".to_string());
                    d.show_manager(ctx);
                    d.go(Page::Settings);
                }
            }
        }
        if self.child.is_some() {
            ctx.request_repaint_after(Duration::from_millis(550));
        }
    }
}
fn commit(ctx: &Context, d: &mut Desk, base: &State, new: &State) -> Reply {
    match merge(base, new, &State::get(d)) {
        Ok(updated) => {
            updated.apply(ctx, d);
            Reply::Applied(updated)
        }
        Err(e) => Reply::Error(e.into()),
    }
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum Expect {
    Apply,
    Reload,
    Manage(usize),
}
struct Window {
    channel: Inbox<Reply>,
    writer: Outbox<Request>,
    baseline: State,
    options: Options,
    dark: bool,
    single: bool,
    size: f32,
    tab: usize,
    editor: hotkeys::Editor,
    pending: Option<(Expect, Instant)>,
    lost: Option<Instant>,
    message: String,
    preview: Option<PathBuf>,
    frames: usize,
    preview_request: Option<Instant>,
    close_check: bool,
    closing: bool,
}
impl Window {
    fn new(
        ctx: &Context,
        state: State,
        tab: usize,
        preview: Option<PathBuf>,
        channel: Inbox<Reply>,
        mut writer: Outbox<Request>,
    ) -> io::Result<Self> {
        crate::style::fonts(ctx);
        let mut options = Options::default();
        state.write(&mut options);
        options.apply(ctx, state.dark);
        channel.attach(ctx);
        writer.send(Request::new(Action::Ack), Instant::now())?;
        Ok(Self {
            channel,
            writer,
            dark: state.dark,
            single: state.single_click,
            size: state.icon_size,
            baseline: state,
            options,
            tab: tab.min(5),
            editor: hotkeys::Editor::local(),
            pending: None,
            lost: None,
            message: String::new(),
            preview,
            frames: 0,
            preview_request: None,
            close_check: false,
            closing: false,
        })
    }
    fn edit(&self) -> State {
        State::capture(&self.options, self.dark, self.single, self.size)
    }
    fn working(&self) -> bool {
        self.pending.is_some()
    }
    fn available(&self) -> bool {
        !self.working() && self.lost.is_none() && !self.closing
    }
    fn fail(&mut self, now: Instant) {
        self.pending = None;
        self.lost = Some(now);
        self.close_check = false;
        self.message =
            "Главное окно не отвечает. Проверьте изменения там и откройте настройки заново.".into();
    }
    fn send(&mut self, msg: Action) {
        if !self.available() {
            return;
        }
        let expected = match msg {
            Action::Apply { .. } => Expect::Apply,
            Action::Manage(page) => Expect::Manage(page),
            Action::Reload => Expect::Reload,
            Action::Ack => return,
        };
        let now = Instant::now();
        if self.writer.send(Request::new(msg), now).is_err() {
            self.fail(now);
            return;
        }
        self.message.clear();
        self.pending = Some((expected, now + REPLY_LIMIT));
    }
    fn receive(&mut self, ctx: &Context, reply: Reply, now: Instant) -> io::Result<()> {
        if matches!(reply, Reply::Focus) {
            ctx.send_viewport_cmd(ViewportCommand::Minimized(false));
            ctx.send_viewport_cmd(ViewportCommand::Focus);
            return self.writer.send(Request::new(Action::Ack), now);
        }
        let Some((expected, until)) = self.pending else {
            return Err(io::ErrorKind::InvalidData.into());
        };
        if now >= until {
            return Err(io::ErrorKind::TimedOut.into());
        }
        let state = match (expected, reply) {
            (_, Reply::Error(message)) => {
                self.message = message;
                None
            }
            (Expect::Manage(expected), Reply::Managed(actual))
                if actual == expected && actual <= 5 =>
            {
                self.message = "Раздел открыт в основном окне.".into();
                None
            }
            (
                Expect::Reload,
                Reply::Show {
                    state,
                    tab: usize::MAX,
                },
            ) if state.valid() => {
                self.message.clear();
                Some(state)
            }
            (Expect::Apply, Reply::Applied(state)) if state.valid() => {
                self.message = "Изменения применены".into();
                Some(state)
            }
            _ => return Err(io::ErrorKind::InvalidData.into()),
        };
        self.pending = None;
        if let Some(state) = state {
            state.write(&mut self.options);
            self.dark = state.dark;
            self.single = state.single_click;
            self.size = state.icon_size;
            self.baseline = state;
            self.editor = hotkeys::Editor::local();
            self.options.apply(ctx, self.dark);
        }
        Ok(())
    }
    fn poll_at(&mut self, ctx: &Context, now: Instant) -> io::Result<()> {
        self.writer.check(now)?;
        if self.pending.is_some_and(|(_, until)| now >= until) {
            return Err(io::ErrorKind::TimedOut.into());
        }
        for _ in 0..pipe::CAPACITY {
            let Some(reply) = self.channel.next()? else {
                break;
            };
            self.receive(ctx, reply, now)?;
        }
        Ok(())
    }
    fn poll(&mut self, ctx: &Context) {
        let now = Instant::now();
        if let Some(lost) = self.lost {
            self.closing |= now.saturating_duration_since(lost) >= Duration::from_secs(7);
        } else if let Err(e) = self.poll_at(ctx, now) {
            if !self.working() && e.kind() == io::ErrorKind::BrokenPipe {
                self.closing = true;
            } else {
                self.fail(now);
            }
        }
    }
    fn basic(&mut self, ui: &mut Ui) {
        let p = &mut self.options;
        let before = (self.dark, p.tone, p.color, p.animation);
        caption(ui, "ОФОРМЛЕНИЕ");
        card(ui, "Тема", |ui| {
            ui.selectable_value(&mut self.dark, false, "Светлая");
            ui.selectable_value(&mut self.dark, true, "Тёмная");
        });
        card(ui, "Акцент", |ui| {
            for i in (0..8).rev() {
                let (r, click) = ui.allocate_exact_size(vec2(22., 23.), Sense::click());
                ui.painter()
                    .circle_filled(r.center(), 8., swatch(i, self.dark));
                if p.color == i {
                    ui.painter().circle_stroke(
                        r.center(),
                        10.,
                        Stroke::new(1.4, ui.visuals().text_color()),
                    );
                }
                if click.clicked() {
                    p.color = i;
                }
            }
        });
        card(ui, "Сила оттенка", |ui| {
            ui.add(Slider::new(&mut p.tone, 0.0..=1.0).show_value(false));
        });
        card(ui, "Анимация", |ui| {
            for (i, n) in ["Плавная", "Обычная", "Выкл."]
                .into_iter()
                .enumerate()
                .rev()
            {
                ui.selectable_value(&mut p.animation, i, n);
            }
        });
        card(ui, "Материал", |ui| {
            ComboBox::from_id_salt("background")
                .selected_text(
                    ["Smooth", "Mica", "Acrylic", "Панорама"][usize::from(p.surface.min(3))],
                )
                .show_ui(ui, |ui| {
                    for (i, n) in ["Smooth", "Mica", "Acrylic", "Панорама"]
                        .into_iter()
                        .enumerate()
                    {
                        ui.selectable_value(&mut p.surface, i as u8, n);
                    }
                });
        });
        if p.surface == 3 {
            card(ui, "Затемнение", |ui| {
                ui.add(Slider::new(&mut p.dim, 20..=95).suffix("%"));
            });
        }
        ui.add_space(6.);
        caption(ui, "ФАЙЛЫ");
        card(ui, "Размер значков", |ui| {
            ui.add(
                Slider::new(&mut self.size, 24.0..=68.0)
                    .step_by(2.)
                    .suffix(" пт"),
            );
        });
        toggle(ui, "Открывать одним щелчком", &mut self.single);
        toggle(ui, "Миниатюры изображений", &mut p.previews);
        if before != (self.dark, p.tone, p.color, p.animation) {
            p.apply(ui.ctx(), self.dark);
        }
    }
    fn controls(&mut self, ui: &mut Ui) {
        let p = &mut self.options;
        match self.tab {
            0 => self.basic(ui),
            1 => {
                caption(ui, "ПАНЕЛИ И КАПСУЛЫ");
                toggle(ui, "Общая полоска для свёрнутых панелей", &mut p.unified);
                if p.unified {
                    toggle(ui, "Вертикальное расположение", &mut p.vertical);
                    toggle(ui, "Обратный порядок", &mut p.reverse);
                    toggle(ui, "Только значки", &mut p.compact);
                }
                toggle(ui, "Разворачивать при наведении", &mut p.hover);
                toggle(ui, "Скрыть названия в капсулах", &mut p.mask);
                toggle(
                    ui,
                    "Запоминать положение на мониторах",
                    &mut p.screen_memory,
                );
            }
            2 => {
                caption(ui, "ГОРЯЧИЕ КЛАВИШИ");
                self.editor.ui(ui, p);
                toggle(ui, "Дважды Ctrl для поиска", &mut p.double_ctrl);
                toggle(
                    ui,
                    "Двойной щелчок по рабочему столу для панелей",
                    &mut p.desktop_click,
                );
            }
            3 => {
                caption(ui, "СОХРАНЕНИЕ");
                toggle(ui, "Автоматические локальные копии", &mut p.auto_backup);
                ui.weak("Выбор папки, импорт и восстановление выполняются в основном окне.");
                ui.horizontal_wrapped(|ui| {
                    for (name, page) in DATA_LINKS {
                        if ui.button(name).clicked() {
                            self.send(Action::Manage(page));
                        }
                    }
                });
            }
            4 => {
                caption(ui, "ИСТОЧНИКИ ПОИСКА");
                toggle(ui, "Программы из меню «Пуск»", &mut p.discover.menu);
                toggle(ui, "Приложения Microsoft Store", &mut p.discover.store);
                toggle(ui, "Задачи и заметки", &mut p.discover.personal);
                toggle(ui, "Показывать веб-поиск", &mut p.discover.web);
                toggle(ui, "Поиск в Everything", &mut p.everything);
            }
            _ => {
                ui.heading(format!("Glide Rust {}", env!("CARGO_PKG_VERSION")));
                ui.label("Неофициальная версия DeskBox 1.6.5 на Rust. Оригинал © 2026 Tianyu Zhu.");
                ui.weak("GPL-3.0-only  ·  Оформление по Smooth");
            }
        }
        ui.add_space(9.);
        if self.tab != 3 && ui.button("Ещё параметры в основном окне").clicked()
        {
            self.send(Action::Manage(self.tab));
        }
    }
}

impl eframe::App for Window {
    fn logic(&mut self, ctx: &Context, _: &mut eframe::Frame) {
        self.poll(ctx);
        if self.closing {
            ctx.send_viewport_cmd(ViewportCommand::Close);
            return;
        }
        if ctx.input(|i| i.viewport().close_requested())
            && self.lost.is_none()
            && (self.working() || self.baseline != self.edit())
        {
            ctx.send_viewport_cmd(ViewportCommand::CancelClose);
            self.close_check = true;
        }
        ctx.request_repaint_after(Duration::from_millis(550));
    }
    fn ui(&mut self, ui: &mut Ui, _: &mut eframe::Frame) {
        let ctx = ui.ctx().clone();
        if let Some(dir) = &self.preview {
            let dir = dir.clone();
            if self.frames == 0 {
                self.tab = 0;
            }
            if self.frames == 3 {
                crate::checks::capture(&ctx, dir.join("preferences.png"));
            }
            if self.frames == 6 {
                self.tab = 2;
            }
            if self.frames == 9 {
                crate::checks::capture(&ctx, dir.join("preferences-keys.png"));
            }
            if self.frames == 12 {
                self.preview_request = Some(std::time::Instant::now());
                let mut edited = self.edit();
                edited.tone = 0.83;
                self.send(Action::Apply {
                    base: self.baseline.clone(),
                    edited,
                });
            }
            if self.frames > 14 && !self.working() && self.baseline.tone == 0.83 {
                let path = dir.join("preferences-applied.png");
                if path.exists() {
                    self.closing = true;
                } else {
                    crate::checks::capture(&ctx, path);
                }
            }
            // Rendering speed is independent from parent IPC and PNG encoding.
            // Give the parent time to reply even when this child repaints rapidly.
            if self
                .preview_request
                .is_some_and(|t| t.elapsed() >= Duration::from_secs(30))
            {
                self.closing = true;
            }
            self.frames += 1;
            ctx.request_repaint_after(Duration::from_millis(55));
        }
        crate::style::backdrop(ui);
        egui::Frame::new().inner_margin(21).show(ui, |ui| {
            ui.set_width(ui.available_width());
            ui.horizontal_wrapped(|ui| {
                ui.label(RichText::new("Настройки").font(bold(24.)));
                ui.add_space(11.);
                ui.weak("Glide Rust");
            });
            ui.add_space(8.);
            ui.horizontal_wrapped(|ui| {
                for (i, title) in [
                    "Оформление",
                    "Панели",
                    "Управление",
                    "Данные",
                    "Поиск",
                    "О программе",
                ]
                .into_iter()
                .enumerate()
                {
                    ui.selectable_value(&mut self.tab, i, title);
                }
            });
            ui.add_space(10.);
            let space = (ui.available_height() - 73.).max(105.);
            ui.add_enabled_ui(self.available(), |ui| {
                ScrollArea::vertical()
                    .id_salt(("detached", self.tab))
                    .min_scrolled_height(space)
                    .max_height(space)
                    .auto_shrink([false, false])
                    .show(ui, |ui| self.controls(ui));
            });
            ui.add_space(8.);
            let edited = self.edit();
            let dirty = self.baseline != edited;
            ui.horizontal_wrapped(|ui| {
                if ui
                    .add_enabled_ui(dirty && self.available(), |ui| {
                        crate::style::primary(ui, "Применить")
                    })
                    .inner
                    .clicked()
                {
                    self.send(Action::Apply {
                        base: self.baseline.clone(),
                        edited,
                    });
                }
                if ui
                    .add_enabled(
                        self.available(),
                        Button::new(if dirty {
                            "Отменить правки"
                        } else {
                            "Обновить"
                        }),
                    )
                    .clicked()
                {
                    self.send(Action::Reload);
                }
                if self.working() {
                    ui.spinner();
                }
                if dirty {
                    ui.weak("Есть несохранённые изменения");
                }
            });
            if self.close_check {
                ui.horizontal_wrapped(|ui| {
                    ui.weak("Выйти без сохранения?");
                    if ui.button("Продолжить правку").clicked() {
                        self.close_check = false;
                    }
                    if ui.button("Закрыть").clicked() {
                        self.closing = true;
                    }
                });
            } else if !self.message.is_empty() {
                ui.weak(&self.message);
            }
        });
    }
}
pub fn run(test: Option<PathBuf>) -> Result<(), ()> {
    let channel = incoming::<Reply>(io::stdin(), None).map_err(|_| ())?;
    let Reply::Show { state, tab } = channel.first(START_LIMIT).map_err(|_| ())? else {
        return Err(());
    };
    if tab > 5 || !state.valid() {
        return Err(());
    }
    let preview = test
        .filter(|_| std::env::args_os().nth(2).is_some_and(|s| s == "--preview"))
        .map(|dir| dir.join("frames"))
        .filter(|dir| dir.is_dir());
    let opts = eframe::NativeOptions {
        viewport: egui::ViewportBuilder::default()
            .with_title(TITLE)
            .with_icon(crate::platform::logo())
            .with_inner_size([786., 654.])
            .with_min_inner_size([650., 500.])
            .with_active(preview.is_none()),
        centered: true,
        persist_window: false,
        ..Default::default()
    };
    eframe::run_native(
        TITLE,
        opts,
        Box::new(move |cc| {
            let writer = Outbox::start(io::stdout(), cc.egui_ctx.clone())?;
            Ok(Box::new(Window::new(
                &cc.egui_ctx,
                state,
                tab,
                preview,
                channel,
                writer,
            )?))
        }),
    )
    .map_err(|_| ())
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn narrow_transfer_and_merge_preserve_private_data_and_concurrent_edits() {
        let mut p = Options::default();
        p.discover.history = vec!["личный запрос".into()];
        p.discover.recent = vec!["Личный файл.txt".into()];
        let before = State::capture(&p, true, false, 40.);
        let mut stream = vec![];
        write_packet(&mut stream, &Reply::Applied(before.clone())).unwrap();
        assert!(!String::from_utf8_lossy(&stream).contains("личный запрос"));
        assert!(!String::from_utf8_lossy(&stream).contains("Личный файл.txt"));
        assert!(matches!(
            read_packet::<Reply>(&mut stream.as_slice()),
            Ok(Reply::Applied(_))
        ));
        let mut now = before.clone();
        now.color = 2;
        let mut changed = before.clone();
        changed.tone = 0.62;
        let merged = merge(&before, &changed, &now).unwrap();
        merged.write(&mut p);
        assert_eq!(p.discover.history, ["личный запрос"]);
        assert_eq!(p.color, 2);
        assert_eq!(p.tone, 0.62);
        changed.color = 1;
        assert!(merge(&before, &changed, &now).is_err());
    }
    #[test]
    fn reject_oversized_incomplete_and_out_of_range_packets() {
        let mut bad = u32::MAX.to_le_bytes().to_vec();
        assert!(read_packet::<Action>(&mut bad.as_slice()).is_err());
        bad = vec![8, 0, 0, 0, 1];
        assert!(read_packet::<Action>(&mut bad.as_slice()).is_err());
        let original = State::capture(&Options::default(), true, false, 40.);
        let mut altered = original.clone();
        altered.surface = 100;
        assert!(merge(&original, &altered, &original).is_err());
        altered = original.clone();
        altered.shortcuts[1] = altered.shortcuts[0];
        assert!(merge(&original, &altered, &original).is_err());
    }
}
