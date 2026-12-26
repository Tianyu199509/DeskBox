//! Hotkey changes are transactions on the registering thread. Acquire new
//! combinations first and only then release the old ones. A conflict leaves
//! the whole previous assignment usable. No global keyboard hook or key log.
use crate::{platform::Command, settings::Options};
use eframe::egui::{self, Context, Ui};
use serde::{Deserialize, Serialize};
use std::{
    ptr,
    sync::mpsc::{self, Sender},
    time::{Duration, Instant},
};
use windows_sys::Win32::UI::{Input::KeyboardAndMouse::*, WindowsAndMessaging::*};

pub(crate) const COUNT: usize = 4;
pub(crate) type Set = [Binding; COUNT];
const ACTIONS: [Command; COUNT] = [
    Command::Reveal,
    Command::Search,
    Command::Clipboard,
    Command::Capture,
];
pub(crate) const NAMES: [&str; COUNT] = [
    "Поверх окон",
    "Открыть поиск",
    "Буфер обмена",
    "Быстрая запись",
];
const VIRTUAL: &[(u16, &str)] = &[
    (VK_SPACE, "Пробел"),
    (VK_RETURN, "Enter"),
    (VK_BACK, "Backspace"),
    (VK_TAB, "Tab"),
    (VK_INSERT, "Insert"),
    (VK_DELETE, "Delete"),
    (VK_HOME, "Home"),
    (VK_END, "End"),
    (VK_PRIOR, "Page Up"),
    (VK_NEXT, "Page Down"),
    (VK_LEFT, "←"),
    (VK_RIGHT, "→"),
    (VK_UP, "↑"),
    (VK_DOWN, "↓"),
    (VK_OEM_COMMA, ","),
    (VK_OEM_PERIOD, "."),
    (VK_OEM_2, "/"),
    (VK_OEM_3, "~"),
    (VK_OEM_MINUS, "-"),
    (VK_OEM_PLUS, "="),
];
#[derive(Default, Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default)]
pub(crate) struct Binding {
    key: u16,
    mods: u32,
    twice: bool,
}
impl Binding {
    fn old(n: u8) -> Self {
        if (1..=12).contains(&n) {
            Self {
                key: VK_F1 + u16::from(n) - 1,
                mods: MOD_CONTROL | MOD_ALT,
                twice: false,
            }
        } else {
            Self::default()
        }
    }
    fn legacy(self) -> u8 {
        if self.mods == (MOD_CONTROL | MOD_ALT)
            && !self.twice
            && (VK_F1..=VK_F12).contains(&self.key)
        {
            (self.key - VK_F1 + 1) as u8
        } else {
            0
        }
    }
    fn enabled(self) -> bool {
        self.key != 0
    }
    fn same(self, r: Self) -> bool {
        self.key == r.key && self.mods == r.mods
    }
    fn code(self) -> Option<String> {
        if (VK_F1..=VK_F24).contains(&self.key) {
            return Some(format!("F{}", self.key + 1 - VK_F1));
        }
        if (VK_A..=VK_Z).contains(&self.key) || (VK_0..=VK_9).contains(&self.key) {
            return Some((self.key as u8 as char).to_string());
        }
        VIRTUAL
            .iter()
            .find(|&&(k, _)| k == self.key)
            .map(|(_, s)| s.to_string())
    }
    fn valid(self) -> bool {
        if !self.enabled() {
            return self == Self::default();
        }
        if self.mods & !(MOD_ALT | MOD_SHIFT | MOD_CONTROL | MOD_WIN) != 0 || self.code().is_none()
        {
            return false;
        }
        if self.mods & (MOD_CONTROL | MOD_WIN | MOD_ALT) == 0
            && !(VK_F1..=VK_F24).contains(&self.key)
        {
            return false;
        }
        !matches!(
            (self.mods, self.key),
            (MOD_WIN, VK_L) | (MOD_ALT, VK_TAB) | (MOD_ALT, VK_F4)
        ) && !(self.key == VK_DELETE && self.mods == (MOD_CONTROL | MOD_ALT))
    }
    pub fn label(self) -> String {
        let Some(key) = self.code() else {
            return "Выкл.".into();
        };
        let parts = [
            (MOD_CONTROL, "Ctrl"),
            (MOD_ALT, "Alt"),
            (MOD_SHIFT, "Shift"),
            (MOD_WIN, "Win"),
        ];
        let mut names: Vec<_> = parts
            .iter()
            .filter(|(m, _)| self.mods & *m != 0)
            .map(|(_, s)| *s)
            .collect();
        names.push(&key);
        let text = names.join("+");
        if self.twice {
            format!("{text} ×2")
        } else {
            text
        }
    }
    fn reserved(self) -> bool {
        self.mods & MOD_WIN != 0
            || matches!(
                (self.mods, self.key),
                (MOD_ALT, VK_SPACE) | (MOD_CONTROL, VK_SPACE)
            )
            || self.mods == MOD_CONTROL
                && matches!(
                    self.key,
                    VK_C | VK_V | VK_A | VK_X | VK_Z | VK_Y | VK_S | VK_W | VK_P | VK_F | VK_T
                )
    }
}
pub fn selected(opt: &Options) -> Set {
    opt.chords.unwrap_or_else(|| opt.keys.map(Binding::old))
}
pub fn store(opt: &mut Options, bindings: Set) {
    opt.keys = bindings.map(Binding::legacy);
    opt.chords = Some(bindings);
}
pub fn clean(opt: &mut Options) {
    let mut set = selected(opt);
    for i in 0..COUNT {
        if !set[i].valid() || set[i].enabled() && set[..i].iter().any(|b| b.same(set[i])) {
            set[i] = Binding::default();
        }
    }
    if opt.chords.is_some() {
        store(opt, set)
    } else {
        opt.keys = set.map(Binding::legacy)
    }
}

type Slot = Option<(Binding, i32)>;
trait Register {
    fn bind(&mut self, id: i32, key: Binding) -> bool;
    fn free(&mut self, id: i32);
}
struct System;
impl Register for System {
    fn bind(&mut self, id: i32, key: Binding) -> bool {
        !crate::testing()
            && unsafe {
                RegisterHotKey(
                    ptr::null_mut(),
                    id,
                    key.mods | MOD_NOREPEAT,
                    u32::from(key.key),
                ) != 0
            }
    }
    fn free(&mut self, id: i32) {
        if !crate::testing() {
            unsafe {
                UnregisterHotKey(ptr::null_mut(), id);
            }
        }
    }
}
#[derive(Default)]
struct Owner {
    slots: [Slot; COUNT],
    first: [Option<Instant>; COUNT],
}
impl Owner {
    fn apply(&mut self, r: &mut impl Register, wanted: Set) -> Result<(), usize> {
        let mut next = [None; COUNT];
        let mut acquired = Vec::new();
        for (i, b) in wanted.into_iter().enumerate() {
            if !b.enabled() {
                continue;
            }
            if b.valid() && !wanted[..i].iter().any(|other| other.same(b)) {
                if let Some((_, id)) = self
                    .slots
                    .iter()
                    .flatten()
                    .find(|(current, _)| current.same(b))
                {
                    next[i] = Some((b, *id));
                    continue;
                }
                let id = (1..=2 * COUNT as i32)
                    .find(|k| {
                        !self.slots.iter().flatten().any(|(_, j)| k == j) && !acquired.contains(k)
                    })
                    .unwrap();
                if r.bind(id, b) {
                    acquired.push(id);
                    next[i] = Some((b, id));
                    continue;
                }
            }
            for id in acquired {
                r.free(id);
            }
            return Err(i);
        }
        for (_, id) in self.slots.iter().flatten() {
            if !next.iter().flatten().any(|(_, other)| id == other) {
                r.free(*id);
            }
        }
        self.slots = next;
        self.first.fill(None);
        Ok(())
    }
    fn fire(&mut self, id: i32, now: Instant) -> Option<Command> {
        let i = self
            .slots
            .iter()
            .position(|s| s.is_some_and(|(_, j)| j == id))?;
        if self.slots[i]?.0.twice
            && self.first[i]
                .take()
                .is_none_or(|t| now.saturating_duration_since(t) > Duration::from_millis(420))
        {
            self.first[i] = Some(now);
            return None;
        }
        Some(ACTIONS[i])
    }
}
#[derive(Clone, Copy)]
pub(crate) struct Report {
    pub active: Set,
    pub conflict: u8,
    pub attempted: Set,
    pub initial: bool,
}
pub(crate) struct Manager {
    tx: Sender<Set>,
    requested: Set,
    confirmed: Set,
    pending: bool,
    proposal: Option<u64>,
    rollback: bool,
}
impl Manager {
    pub fn new(ctx: Context, tx: Sender<Command>, keys: Set) -> Self {
        let (requests, rx) = mpsc::channel::<Set>();
        std::thread::spawn(move || {
            let mut reg = System;
            let mut owner = Owner::default();
            let mut active = Set::default();
            let mut conflict = 0;
            let send = |command| {
                if tx.send(command).is_ok() {
                    ctx.request_repaint_of(egui::ViewportId::ROOT);
                }
            };
            for i in 0..COUNT {
                let mut requested = active;
                requested[i] = keys[i];
                if owner.apply(&mut reg, requested).is_ok() {
                    active = requested;
                } else {
                    conflict |= 1 << i;
                }
            }
            send(Command::Registered(Report {
                active,
                conflict,
                attempted: keys,
                initial: true,
            }));
            let mut retry = Instant::now();
            let mut pending_startup = conflict != 0;
            loop {
                match rx.try_recv() {
                    Ok(set) => {
                        let conflict = match owner.apply(&mut reg, set) {
                            Ok(()) => {
                                active = set;
                                0
                            }
                            Err(i) => 1 << i,
                        };
                        pending_startup = false;
                        send(Command::Registered(Report {
                            active,
                            conflict,
                            attempted: set,
                            initial: false,
                        }));
                    }
                    Err(mpsc::TryRecvError::Disconnected) => break,
                    Err(mpsc::TryRecvError::Empty) => {}
                }
                if pending_startup && retry.elapsed() > Duration::from_secs(30) {
                    retry = Instant::now();
                    if owner.apply(&mut reg, keys).is_ok() {
                        active = keys;
                        pending_startup = false;
                        send(Command::Registered(Report {
                            active,
                            conflict: 0,
                            attempted: keys,
                            initial: true,
                        }));
                    }
                }
                let mut msg = MSG::default();
                // SAFETY: only this thread owns the message queue and registrations.
                unsafe {
                    MsgWaitForMultipleObjects(0, ptr::null(), 0, 180, QS_ALLINPUT);
                    while PeekMessageW(&mut msg, ptr::null_mut(), 0, 0, PM_REMOVE) != 0 {
                        if msg.message == WM_HOTKEY
                            && let Some(cmd) = owner.fire(msg.wParam as i32, Instant::now())
                        {
                            send(cmd);
                        }
                    }
                }
            }
            let _ = owner.apply(&mut reg, Set::default());
        });
        Self {
            tx: requests,
            requested: keys,
            confirmed: Set::default(),
            pending: true,
            proposal: None,
            rollback: false,
        }
    }
    pub fn update(&mut self, options: &Options, editor: &mut Editor) {
        editor.expire();
        if self.pending {
            return;
        }
        if self.rollback {
            // A late success changed Windows after the detached request was
            // cancelled. Reconcile before accepting even an identical retry.
            let saved = selected(options);
            if saved != self.confirmed {
                if self.tx.send(saved).is_ok() {
                    self.requested = saved;
                    self.pending = true;
                }
                return;
            }
            self.rollback = false;
        }
        let requested = editor.proposed.unwrap_or_else(|| selected(options));
        if requested == self.requested && editor.proposed.is_some() && requested == self.confirmed {
            editor.proposed = None;
        }
        if (requested != self.requested || editor.proposed.is_some())
            && self.tx.send(requested).is_ok()
        {
            self.proposal = editor.proposed.map(|_| editor.sequence);
            self.pending = true;
            self.requested = requested;
        }
    }
    pub fn report(&mut self, opt: &mut Options, editor: &mut Editor, result: Report) -> bool {
        // Startup retries can race an outstanding explicit registration.
        if result.initial && self.pending && (self.proposal.is_some() || self.rollback) {
            return false;
        }
        self.pending = false;
        let changed = self.confirmed != result.active;
        self.confirmed = result.active;
        editor.expire();
        if !result.initial && self.rollback {
            self.rollback = false;
            editor.errors = result.conflict;
            // Restore errors must never save the cancelled assignment or loop.
            self.requested = result.attempted;
            return changed;
        }
        let sequence = self.proposal.take();
        let user_change =
            sequence == Some(editor.sequence) && editor.proposed == Some(result.attempted);
        if sequence.is_some() && !user_change {
            self.requested = selected(opt);
            self.rollback = result.conflict == 0 && self.confirmed != self.requested;
            return changed;
        }
        editor.errors = result.conflict;
        if !result.initial {
            if user_change {
                editor.proposed = None;
            }
            if (user_change && result.conflict == 0)
                || (result.conflict != 0 && selected(opt) == result.attempted)
            {
                store(opt, result.active);
            }
            self.requested = selected(opt);
        }
        changed
    }
}

fn virtual_key(k: egui::Key) -> Option<u16> {
    use egui::Key as K;
    Some(match k {
        K::Space => VK_SPACE,
        K::Enter => VK_RETURN,
        K::Backspace => VK_BACK,
        K::Tab => VK_TAB,
        K::Insert => VK_INSERT,
        K::Delete => VK_DELETE,
        K::ArrowLeft => VK_LEFT,
        K::ArrowRight => VK_RIGHT,
        K::ArrowUp => VK_UP,
        K::ArrowDown => VK_DOWN,
        K::Home => VK_HOME,
        K::End => VK_END,
        K::PageUp => VK_PRIOR,
        K::PageDown => VK_NEXT,
        K::Minus => VK_OEM_MINUS,
        K::Equals => VK_OEM_PLUS,
        K::Period => VK_OEM_PERIOD,
        K::Comma => VK_OEM_COMMA,
        K::Slash => VK_OEM_2,
        _ => {
            let name = k.name();
            if let Some(n) = name
                .strip_prefix('F')
                .and_then(|s| s.parse::<u16>().ok())
                .filter(|&n| (1..=24).contains(&n))
            {
                return Some(VK_F1 + n - 1);
            }
            if name.len() != 1 || !name.as_bytes()[0].is_ascii_alphanumeric() {
                return None;
            }
            name.as_bytes()[0].to_ascii_uppercase() as u16
        }
    })
}
fn chord(key: egui::Key, m: egui::Modifiers, twice: bool) -> Option<Binding> {
    let mut mods = 0;
    if m.ctrl {
        mods |= MOD_CONTROL
    }
    if m.alt {
        mods |= MOD_ALT
    }
    if m.shift {
        mods |= MOD_SHIFT
    }
    if m.mac_cmd {
        mods |= MOD_WIN
    }
    Some(Binding {
        key: virtual_key(key)?,
        mods,
        twice,
    })
}
#[derive(Default)]
pub(crate) struct Editor {
    editing: Option<usize>,
    draft: Binding,
    proposed: Option<Set>,
    sequence: u64,
    deadline: Option<Instant>,
    capture: bool,
    pub errors: u8,
    local: bool,
}
impl Editor {
    pub fn local() -> Self {
        Self {
            local: true,
            ..Default::default()
        }
    }
    pub fn busy(&self) -> bool {
        self.proposed.is_some()
    }
    pub fn propose(&mut self, keys: Set) {
        self.sequence = self.sequence.wrapping_add(1);
        self.deadline = None;
        self.proposed = Some(keys);
    }
    pub fn propose_until(&mut self, keys: Set, deadline: Instant) {
        self.propose(keys);
        self.deadline = Some(deadline);
    }
    pub fn cancel_proposal(&mut self, expected: Set) {
        if self.proposed == Some(expected) {
            self.proposed = None;
            self.deadline = None;
        }
    }
    fn expire(&mut self) {
        if self.deadline.is_some_and(|d| Instant::now() >= d) {
            self.proposed = None;
            self.deadline = None;
        }
    }

    pub fn ui(&mut self, ui: &mut Ui, options: &mut Options) {
        let keys = selected(options);
        for (i, label) in NAMES.iter().enumerate() {
            crate::settings::card(ui, label, |ui| {
                if ui
                    .add_enabled(
                        self.proposed.is_none(),
                        egui::Button::new(keys[i].label()).min_size(egui::vec2(139., 24.)),
                    )
                    .clicked()
                {
                    self.editing = Some(i);
                    self.draft = keys[i];
                    self.capture = false;
                }
            });
            if self.errors & (1 << i) != 0 {
                ui.colored_label(
                    ui.visuals().warn_fg_color,
                    format!(
                        "«{label}» · Windows отклонила сочетание. Проверьте, не занято ли оно."
                    ),
                );
            }
            if self.editing == Some(i) {
                egui::Frame::group(ui.style()).show(ui,|ui|{
                    ui.set_width(ui.available_width());
                    if self.capture{
                        ui.strong("Нажмите сочетание в этом окне. Esc отменяет запись.");
                        let event=ui.input(|state|state.focused.then(||state.events.iter().find_map(|e|{
                            if let egui::Event::Key{key,physical_key,modifiers,pressed:true,repeat:false,..}=e{
                                Some((physical_key.unwrap_or(*key),*modifiers))
                            }else{None}
                        })).flatten());
                        if let Some((k,m))=event{
                            if k!=egui::Key::Escape && let Some(b)=chord(k,m,self.draft.twice){self.draft=b;}
                            self.capture=false;
                        }
                        if !ui.input(|i|i.focused){self.capture=false;}
                    }
                    ui.horizontal_wrapped(|ui|{
                        if ui.button(if self.capture{"Отменить запись"}else{"Записать"}).clicked(){self.capture = !self.capture;}
                        if ui.button("Отключить").clicked(){self.draft=Binding::default();self.capture=false;}
                        if ui.button("По умолчанию").clicked(){self.draft=Binding::old(Options::default().keys[i]);self.capture=false;}
                        ui.strong(self.draft.label());
                    });
                    ui.horizontal_wrapped(|ui|{
                        for (modifier,text) in [(MOD_CONTROL,"Ctrl"),(MOD_ALT,"Alt"),(MOD_SHIFT,"Shift"),(MOD_WIN,"Win")]{
                            let mut enabled=self.draft.mods&modifier!=0;
                            if ui.checkbox(&mut enabled,text).changed(){self.draft.mods^=modifier;}
                        }
                        ui.menu_button(self.draft.code().unwrap_or_else(||"Клавиша".into()),|ui|{
                            egui::ScrollArea::vertical().max_height(245.).show(ui,|ui|{
                                for key in (VK_F1..=VK_F24).chain(VK_A..=VK_Z).chain(VK_0..=VK_9).chain(VIRTUAL.iter().map(|v|v.0)){
                                    let label=Binding{key,..Default::default()}.code().unwrap_or_default();
                                    if ui.selectable_value(&mut self.draft.key,key,label).clicked(){self.capture=false;ui.close();}
                                }
                            });
                        });
                        ui.checkbox(&mut self.draft.twice,"Дважды");
                    });
                    let duplicate=keys.iter().enumerate().find(|(j,b)|i!=*j&&b.same(self.draft)&&self.draft.enabled());
                    if let Some((other,_))=duplicate{
                        ui.colored_label(ui.visuals().warn_fg_color,format!("Уже назначено для «{}».",NAMES[other]));
                    }else if !self.draft.valid(){
                        ui.weak("Выберите свободное сочетание с Ctrl, Alt или Win, либо функциональную клавишу.");
                    }else if self.draft.reserved(){
                        ui.weak("Системное сочетание. Регистрация в Windows может изменить привычное действие или оказаться недоступной.");
                    }
                    ui.horizontal(|ui|{
                        if ui.add_enabled(!self.capture && self.draft.valid()&&duplicate.is_none(),egui::Button::new(if self.local {"В черновик"} else {"Применить"})).clicked(){
                            let mut next=keys;next[i]=self.draft;
                            if crate::testing() || self.local{ store(options,next); } else{ self.propose(next); }
                            self.editing=None;self.errors=0;
                        }
                        if ui.button("Отмена").clicked(){self.editing=None;self.capture=false;}
                    });
                });
            }
        }
        if self.proposed.is_some() {
            ui.weak("Проверяю сочетание в Windows…");
        } else if self.local {
            ui.weak("Сочетания сохраняются в черновике. Нажмите «Применить» внизу окна для проверки и включения.");
        } else {
            ui.weak("Сочетания применяются сразу. Если клавиша занята, остаётся прежняя привязка.");
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn late_conflict_cannot_consume_a_second_submission_of_the_same_keys() {
        let (mut manager, rx, mut editor, mut options, saved, draft) = pending_manager();
        editor.cancel_proposal(draft);
        editor.propose(draft);
        manager.report(&mut options, &mut editor, reported(draft, saved, 1));
        assert!(editor.busy());
        assert_eq!(editor.errors, 0);
        manager.update(&options, &mut editor);
        assert_eq!(rx.try_recv(), Ok(draft));
        manager.report(&mut options, &mut editor, reported(draft, draft, 0));
        assert!(!editor.busy());
        assert_eq!(selected(&options), draft);
    }
    #[test]
    fn cancelled_application_preserves_a_newer_proposal_while_rolling_back() {
        let (mut manager, rx, mut editor, mut options, saved, draft) = pending_manager();
        let mut later = saved;
        later.swap(1, 2);
        editor.cancel_proposal(draft);
        editor.propose(later);
        manager.report(&mut options, &mut editor, reported(draft, draft, 0));
        manager.update(&options, &mut editor);
        assert_eq!(rx.try_recv(), Ok(saved));
        manager.report(&mut options, &mut editor, reported(saved, saved, 0));
        assert!(editor.busy());
        manager.update(&options, &mut editor);
        assert_eq!(rx.try_recv(), Ok(later));
        manager.report(&mut options, &mut editor, reported(later, later, 0));
        assert_eq!(selected(&options), later);
    }
    fn pending_manager() -> (Manager, mpsc::Receiver<Set>, Editor, Options, Set, Set) {
        let options = Options::default();
        let saved = selected(&options);
        let mut draft = saved;
        draft.swap(0, 1);
        let (tx, rx) = mpsc::channel();
        let mut manager = Manager {
            tx,
            requested: saved,
            confirmed: saved,
            pending: false,
            proposal: None,
            rollback: false,
        };
        let mut editor = Editor::default();
        editor.propose(draft);
        manager.update(&options, &mut editor);
        assert_eq!(rx.try_recv(), Ok(draft));
        (manager, rx, editor, options, saved, draft)
    }
    fn reported(attempted: Set, active: Set, conflict: u8) -> Report {
        Report {
            attempted,
            active,
            conflict,
            initial: false,
        }
    }
    #[test]
    fn cancelled_registration_restores_the_previously_active_shortcuts() {
        let (mut manager, rx, mut editor, mut options, saved, draft) = pending_manager();
        editor.cancel_proposal(draft);
        manager.report(&mut options, &mut editor, reported(draft, draft, 0));
        assert_eq!(selected(&options), saved);
        manager.update(&options, &mut editor);
        assert_eq!(rx.try_recv(), Ok(saved));
        manager.report(&mut options, &mut editor, reported(saved, saved, 0));
        manager.update(&options, &mut editor);
        assert!(rx.try_recv().is_err());
        assert_eq!(manager.confirmed, saved);
        assert_eq!(selected(&options), saved);
    }
    #[test]
    fn cancelled_registration_is_not_saved_if_rollback_conflicts() {
        let (mut manager, rx, mut editor, mut options, saved, draft) = pending_manager();
        editor.cancel_proposal(draft);
        manager.report(&mut options, &mut editor, reported(draft, draft, 0));
        manager.update(&options, &mut editor);
        assert_eq!(rx.try_recv(), Ok(saved));
        manager.report(&mut options, &mut editor, reported(saved, draft, 1));
        assert_eq!(editor.errors, 1);
        assert_eq!(selected(&options), saved);
        manager.update(&options, &mut editor);
        assert!(rx.try_recv().is_err());
    }
    #[derive(Default)]
    struct Fake {
        keys: Vec<(Binding, i32)>,
        blocked: Option<Binding>,
    }
    impl Register for Fake {
        fn bind(&mut self, id: i32, key: Binding) -> bool {
            if self.blocked.is_some_and(|b| b.same(key))
                || self.keys.iter().any(|(k, i)| *i == id || key.same(*k))
            {
                return false;
            }
            self.keys.push((key, id));
            true
        }
        fn free(&mut self, id: i32) {
            self.keys.retain(|(_, k)| *k != id);
        }
    }
    #[test]
    fn transaction_reassigns_swaps_and_preserves_old_keys_on_failure() {
        let mut owner = Owner::default();
        let mut r = Fake::default();
        let initial = selected(&Options::default());
        owner.apply(&mut r, initial).unwrap();
        let active = r.keys.clone();
        let mut new = initial;
        new[0] = Binding::old(4);
        new[1] = Binding::old(5);
        r.blocked = Some(new[1]);
        assert_eq!(owner.apply(&mut r, new), Err(1));
        assert_eq!(active, r.keys);
        r.blocked = None;
        new[2] = new[1];
        new[2].twice = true;
        assert_eq!(owner.apply(&mut r, new), Err(2));
        assert_eq!(active, r.keys);
        let mut swap = initial;
        swap.swap(0, 2);
        owner.apply(&mut r, swap).unwrap();
        assert_eq!(r.keys, active);
        assert!(matches!(
            owner.fire(active[0].1, Instant::now()),
            Some(Command::Clipboard)
        ));
        owner.apply(&mut r, Set::default()).unwrap();
        assert!(r.keys.is_empty());
    }
    #[test]
    fn double_chord_requires_a_second_press_before_the_deadline() {
        let mut owner = Owner::default();
        let mut r = Fake::default();
        let mut keys = Set::default();
        keys[1] = Binding {
            key: VK_F7,
            mods: MOD_WIN,
            twice: true,
        };
        owner.apply(&mut r, keys).unwrap();
        let now = Instant::now();
        assert!(owner.fire(1, now).is_none());
        assert!(owner.fire(1, now + Duration::from_secs(2)).is_none());
        assert!(matches!(
            owner.fire(1, now + Duration::from_millis(2300)),
            Some(Command::Search)
        ));
        assert!(owner.fire(1, now + Duration::from_millis(2340)).is_none());
    }
    #[test]
    fn legacy_roundtrip_and_recorder_rejects_unmodified_letters() {
        let mut o = Options::default();
        let keys = selected(&o);
        assert_eq!(keys.map(Binding::legacy), [9, 10, 11, 6]);
        assert!(
            !chord(egui::Key::A, egui::Modifiers::NONE, false)
                .unwrap()
                .valid()
        );
        assert!(
            chord(egui::Key::F7, egui::Modifiers::CTRL, false)
                .unwrap()
                .valid()
        );
        let mut keys = keys;
        keys[2] = Binding {
            mods: MOD_WIN | MOD_SHIFT,
            key: VK_F23,
            twice: true,
        };
        assert_eq!(keys[2].label(), "Shift+Win+F23 ×2");
        store(&mut o, keys);
        assert_eq!(o.keys[2], 0);
        let mut read: Options = serde_json::from_value(serde_json::json!(o)).unwrap();
        clean(&mut read);
        assert_eq!(selected(&read), keys);
        let mut invalid = keys;
        invalid[0] = keys[2];
        invalid[1].mods = u32::MAX;
        store(&mut read, invalid);
        clean(&mut read);
        assert!(!selected(&read)[1].enabled() && !selected(&read)[2].enabled());
    }
}
