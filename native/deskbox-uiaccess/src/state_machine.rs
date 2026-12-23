use crate::protocol::ReservedHotkeyWireMode;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum ReservedHotkeyDisposition {
    PassThrough,
    Suppress,
    TriggerAndSuppress,
    TriggerAndPassThrough,
    PrepareMaskAndPassThrough,
}

const VK_SHIFT: u32 = 0x10;
const VK_CONTROL: u32 = 0x11;
const VK_MENU: u32 = 0x12;
const VK_SPACE: u32 = 0x20;
const VK_LWIN: u32 = 0x5B;
const VK_RWIN: u32 = 0x5C;
const VK_LSHIFT: u32 = 0xA0;
const VK_RSHIFT: u32 = 0xA1;
const VK_LCONTROL: u32 = 0xA2;
const VK_RCONTROL: u32 = 0xA3;
const VK_LMENU: u32 = 0xA4;
const VK_RMENU: u32 = 0xA5;

const MOD_LWIN: u16 = 1 << 0;
const MOD_RWIN: u16 = 1 << 1;
const MOD_CTRL: u16 = 1 << 2;
const MOD_LCTRL: u16 = 1 << 3;
const MOD_RCTRL: u16 = 1 << 4;
const MOD_ALT: u16 = 1 << 5;
const MOD_LALT: u16 = 1 << 6;
const MOD_RALT: u16 = 1 << 7;
const MOD_SHIFT: u16 = 1 << 8;
const MOD_LSHIFT: u16 = 1 << 9;
const MOD_RSHIFT: u16 = 1 << 10;

const WINDOWS_MODS: u16 = MOD_LWIN | MOD_RWIN;
const ALT_MODS: u16 = MOD_ALT | MOD_LALT | MOD_RALT;
const NON_WINDOWS_MODS: u16 =
    MOD_CTRL | MOD_LCTRL | MOD_RCTRL | ALT_MODS | MOD_SHIFT | MOD_LSHIFT | MOD_RSHIFT;
const NON_ALT_MODS: u16 =
    WINDOWS_MODS | MOD_CTRL | MOD_LCTRL | MOD_RCTRL | MOD_SHIFT | MOD_LSHIFT | MOD_RSHIFT;

fn classify_modifier_flag(vk: u32) -> Option<u16> {
    match vk {
        VK_LWIN => Some(MOD_LWIN),
        VK_RWIN => Some(MOD_RWIN),
        VK_CONTROL => Some(MOD_CTRL),
        VK_LCONTROL => Some(MOD_LCTRL),
        VK_RCONTROL => Some(MOD_RCTRL),
        VK_MENU => Some(MOD_ALT),
        VK_LMENU => Some(MOD_LALT),
        VK_RMENU => Some(MOD_RALT),
        VK_SHIFT => Some(MOD_SHIFT),
        VK_LSHIFT => Some(MOD_LSHIFT),
        VK_RSHIFT => Some(MOD_RSHIFT),
        _ => None,
    }
}

#[derive(Clone, Copy, Debug)]
pub struct ModifierSpaceStateMachine {
    is_alt_space: bool,
    pressed_modifiers: u16,
    space_down: bool,
    suppress_space_up: bool,
}

impl ModifierSpaceStateMachine {
    pub fn new(is_alt_space: bool) -> Self {
        Self {
            is_alt_space,
            pressed_modifiers: 0,
            space_down: false,
            suppress_space_up: false,
        }
    }

    pub fn process(&mut self, vk: u32, is_key_down: bool) -> ReservedHotkeyDisposition {
        if let Some(mod_flag) = classify_modifier_flag(vk) {
            if is_key_down {
                self.pressed_modifiers |= mod_flag;
            } else {
                self.pressed_modifiers &= !mod_flag;
            }
            return ReservedHotkeyDisposition::PassThrough;
        }

        if vk != VK_SPACE {
            return ReservedHotkeyDisposition::PassThrough;
        }

        if is_key_down {
            if self.space_down {
                return if self.suppress_space_up {
                    ReservedHotkeyDisposition::Suppress
                } else {
                    ReservedHotkeyDisposition::PassThrough
                };
            }

            self.space_down = true;
            if !self.is_exact_modifier_space() {
                return ReservedHotkeyDisposition::PassThrough;
            }

            self.suppress_space_up = true;
            return ReservedHotkeyDisposition::TriggerAndSuppress;
        }

        self.space_down = false;
        if !self.suppress_space_up {
            return ReservedHotkeyDisposition::PassThrough;
        }

        self.suppress_space_up = false;
        ReservedHotkeyDisposition::Suppress
    }

    pub fn cancel_suppression(&mut self) {
        self.suppress_space_up = false;
    }

    pub fn reset(&mut self) {
        self.pressed_modifiers = 0;
        self.space_down = false;
        self.suppress_space_up = false;
    }

    fn is_exact_modifier_space(&self) -> bool {
        if self.is_alt_space {
            (self.pressed_modifiers & ALT_MODS) != 0
                && (self.pressed_modifiers & NON_ALT_MODS) == 0
        } else {
            (self.pressed_modifiers & WINDOWS_MODS) != 0
                && (self.pressed_modifiers & NON_WINDOWS_MODS) == 0
        }
    }
}

#[derive(Clone, Copy, Debug, Default)]
pub struct WindowsTapStateMachine {
    left_win_down: bool,
    right_win_down: bool,
    chord_observed: bool,
}

impl WindowsTapStateMachine {
    pub fn process(&mut self, vk: u32, is_key_down: bool) -> ReservedHotkeyDisposition {
        if vk == VK_LWIN || vk == VK_RWIN {
            return self.process_windows_key(vk, is_key_down);
        }

        if is_key_down && self.has_windows_key_down() {
            self.chord_observed = true;
        }

        ReservedHotkeyDisposition::PassThrough
    }

    pub fn reset(&mut self) {
        self.left_win_down = false;
        self.right_win_down = false;
        self.chord_observed = false;
    }

    fn has_windows_key_down(&self) -> bool {
        self.left_win_down || self.right_win_down
    }

    fn process_windows_key(&mut self, vk: u32, is_key_down: bool) -> ReservedHotkeyDisposition {
        let other_down = if vk == VK_LWIN {
            self.right_win_down
        } else {
            self.left_win_down
        };
        let key_down = if vk == VK_LWIN {
            &mut self.left_win_down
        } else {
            &mut self.right_win_down
        };

        if is_key_down {
            let is_down_transition = !*key_down;
            if !*key_down && other_down {
                self.chord_observed = true;
            }

            *key_down = true;
            if !is_down_transition {
                return ReservedHotkeyDisposition::PassThrough;
            }

            return ReservedHotkeyDisposition::PrepareMaskAndPassThrough;
        }

        if !*key_down {
            return ReservedHotkeyDisposition::PassThrough;
        }

        *key_down = false;
        if self.has_windows_key_down() {
            return ReservedHotkeyDisposition::PassThrough;
        }

        let should_trigger = !self.chord_observed;
        self.chord_observed = false;
        if should_trigger {
            ReservedHotkeyDisposition::TriggerAndPassThrough
        } else {
            ReservedHotkeyDisposition::PassThrough
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum TargetModifierKind {
    Control,
    Shift,
    Alt,
    Windows,
}

#[derive(Clone, Copy, Debug)]
pub struct DoubleModifierStateMachine {
    target: TargetModifierKind,
    max_interval_ms: u32,
    pressed_slots: u8,
    current_press_used_as_chord: bool,
    last_standalone_release_time: u32,
    has_pending_tap: bool,
}

impl DoubleModifierStateMachine {
    pub const DEFAULT_MAX_INTERVAL_MS: u32 = 320;

    const SLOT_GENERIC: u8 = 1;
    const SLOT_LEFT: u8 = 2;
    const SLOT_RIGHT: u8 = 4;

    pub fn new(target: TargetModifierKind) -> Self {
        Self {
            target,
            max_interval_ms: Self::DEFAULT_MAX_INTERVAL_MS,
            pressed_slots: 0,
            current_press_used_as_chord: false,
            last_standalone_release_time: 0,
            has_pending_tap: false,
        }
    }

    pub fn process(&mut self, vk: u32, is_key_down: bool, event_time: u32) -> ReservedHotkeyDisposition {
        let Some(slot) = self.target_slot(vk) else {
            if is_key_down {
                if self.pressed_slots != 0 {
                    self.current_press_used_as_chord = true;
                }
                self.has_pending_tap = false;
            }
            return ReservedHotkeyDisposition::PassThrough;
        };

        if is_key_down {
            if (self.pressed_slots & slot) == 0 && self.pressed_slots != 0 {
                self.current_press_used_as_chord = true;
            }
            self.pressed_slots |= slot;
            return ReservedHotkeyDisposition::PassThrough;
        }

        if (self.pressed_slots & slot) == 0 {
            return ReservedHotkeyDisposition::PassThrough;
        }

        self.pressed_slots &= !slot;
        if self.pressed_slots != 0 {
            return ReservedHotkeyDisposition::PassThrough;
        }

        if self.current_press_used_as_chord {
            self.current_press_used_as_chord = false;
            self.has_pending_tap = false;
            return ReservedHotkeyDisposition::PassThrough;
        }

        if self.has_pending_tap
            && event_time.wrapping_sub(self.last_standalone_release_time) <= self.max_interval_ms
        {
            self.has_pending_tap = false;
            return ReservedHotkeyDisposition::TriggerAndPassThrough;
        }

        self.last_standalone_release_time = event_time;
        self.has_pending_tap = true;
        ReservedHotkeyDisposition::PassThrough
    }

    pub fn reset(&mut self) {
        self.pressed_slots = 0;
        self.current_press_used_as_chord = false;
        self.last_standalone_release_time = 0;
        self.has_pending_tap = false;
    }

    fn target_slot(&self, vk: u32) -> Option<u8> {
        match self.target {
            TargetModifierKind::Control => match vk {
                VK_CONTROL => Some(Self::SLOT_GENERIC),
                VK_LCONTROL => Some(Self::SLOT_LEFT),
                VK_RCONTROL => Some(Self::SLOT_RIGHT),
                _ => None,
            },
            TargetModifierKind::Shift => match vk {
                VK_SHIFT => Some(Self::SLOT_GENERIC),
                VK_LSHIFT => Some(Self::SLOT_LEFT),
                VK_RSHIFT => Some(Self::SLOT_RIGHT),
                _ => None,
            },
            TargetModifierKind::Alt => match vk {
                VK_MENU => Some(Self::SLOT_GENERIC),
                VK_LMENU => Some(Self::SLOT_LEFT),
                VK_RMENU => Some(Self::SLOT_RIGHT),
                _ => None,
            },
            TargetModifierKind::Windows => match vk {
                VK_LWIN => Some(Self::SLOT_LEFT),
                VK_RWIN => Some(Self::SLOT_RIGHT),
                _ => None,
            },
        }
    }
}

#[derive(Clone, Copy, Debug)]
pub struct DoubleSpaceStateMachine {
    max_interval_ms: u32,
    max_hold_ms: u32,
    pressed_modifiers: u16,
    space_down: bool,
    space_down_time: u32,
    current_press_invalidated: bool,
    has_pending_tap: bool,
    last_standalone_release_time: u32,
    suppress_space_up: bool,
}

impl Default for DoubleSpaceStateMachine {
    fn default() -> Self {
        Self::new()
    }
}

impl DoubleSpaceStateMachine {
    pub const DEFAULT_MAX_INTERVAL_MS: u32 = 300;
    pub const DEFAULT_MAX_HOLD_MS: u32 = 220;

    pub fn new() -> Self {
        Self {
            max_interval_ms: Self::DEFAULT_MAX_INTERVAL_MS,
            max_hold_ms: Self::DEFAULT_MAX_HOLD_MS,
            pressed_modifiers: 0,
            space_down: false,
            space_down_time: 0,
            current_press_invalidated: false,
            has_pending_tap: false,
            last_standalone_release_time: 0,
            suppress_space_up: false,
        }
    }

    pub fn process(&mut self, vk: u32, is_key_down: bool, event_time: u32) -> ReservedHotkeyDisposition {
        if let Some(mod_flag) = classify_modifier_flag(vk) {
            if is_key_down {
                self.pressed_modifiers |= mod_flag;
                self.current_press_invalidated = true;
                self.has_pending_tap = false;
            } else {
                self.pressed_modifiers &= !mod_flag;
                if self.space_down {
                    self.current_press_invalidated = true;
                }
                self.has_pending_tap = false;
            }
            return ReservedHotkeyDisposition::PassThrough;
        }

        if vk != VK_SPACE {
            if is_key_down || self.space_down {
                self.current_press_invalidated = true;
            }
            self.has_pending_tap = false;
            return ReservedHotkeyDisposition::PassThrough;
        }

        if is_key_down {
            if self.space_down {
                if self.suppress_space_up {
                    return ReservedHotkeyDisposition::Suppress;
                }
                self.current_press_invalidated = true;
                self.has_pending_tap = false;
                return ReservedHotkeyDisposition::PassThrough;
            }

            self.space_down = true;
            self.space_down_time = event_time;
            if self.pressed_modifiers != 0 {
                self.current_press_invalidated = true;
                self.has_pending_tap = false;
                return ReservedHotkeyDisposition::PassThrough;
            }

            self.current_press_invalidated = false;
            if self.has_pending_tap
                && event_time.wrapping_sub(self.last_standalone_release_time) <= self.max_interval_ms
            {
                self.has_pending_tap = false;
                self.suppress_space_up = true;
                return ReservedHotkeyDisposition::TriggerAndSuppress;
            }

            self.has_pending_tap = false;
            return ReservedHotkeyDisposition::PassThrough;
        }

        self.space_down = false;
        if self.suppress_space_up {
            self.suppress_space_up = false;
            return ReservedHotkeyDisposition::Suppress;
        }

        if self.current_press_invalidated
            || self.pressed_modifiers != 0
            || event_time.wrapping_sub(self.space_down_time) > self.max_hold_ms
        {
            self.current_press_invalidated = false;
            self.has_pending_tap = false;
            return ReservedHotkeyDisposition::PassThrough;
        }

        self.last_standalone_release_time = event_time;
        self.has_pending_tap = true;
        ReservedHotkeyDisposition::PassThrough
    }

    pub fn cancel_suppression(&mut self) {
        self.suppress_space_up = false;
    }

    pub fn reset(&mut self) {
        self.pressed_modifiers = 0;
        self.space_down = false;
        self.space_down_time = 0;
        self.current_press_invalidated = false;
        self.has_pending_tap = false;
        self.last_standalone_release_time = 0;
        self.suppress_space_up = false;
    }
}

#[derive(Clone, Copy, Debug)]
pub struct ReservedSlotEngine {
    mode: ReservedHotkeyWireMode,
    win_space: ModifierSpaceStateMachine,
    alt_space: ModifierSpaceStateMachine,
    windows_tap: WindowsTapStateMachine,
    double_ctrl: DoubleModifierStateMachine,
    double_shift: DoubleModifierStateMachine,
    double_alt: DoubleModifierStateMachine,
    double_win: DoubleModifierStateMachine,
    double_space: DoubleSpaceStateMachine,
}

impl Default for ReservedSlotEngine {
    fn default() -> Self {
        Self::new()
    }
}

impl ReservedSlotEngine {
    pub fn new() -> Self {
        Self {
            mode: ReservedHotkeyWireMode::None,
            win_space: ModifierSpaceStateMachine::new(false),
            alt_space: ModifierSpaceStateMachine::new(true),
            windows_tap: WindowsTapStateMachine::default(),
            double_ctrl: DoubleModifierStateMachine::new(TargetModifierKind::Control),
            double_shift: DoubleModifierStateMachine::new(TargetModifierKind::Shift),
            double_alt: DoubleModifierStateMachine::new(TargetModifierKind::Alt),
            double_win: DoubleModifierStateMachine::new(TargetModifierKind::Windows),
            double_space: DoubleSpaceStateMachine::new(),
        }
    }

    pub fn is_active(&self) -> bool {
        self.mode != ReservedHotkeyWireMode::None
    }

    pub fn requires_system_mask(&self) -> bool {
        matches!(
            self.mode,
            ReservedHotkeyWireMode::WinSpace
                | ReservedHotkeyWireMode::AltSpace
                | ReservedHotkeyWireMode::WindowsTap
        )
    }

    pub fn configure(&mut self, mode: ReservedHotkeyWireMode) {
        self.mode = mode;
        self.reset();
    }

    pub fn reset(&mut self) {
        self.win_space.reset();
        self.alt_space.reset();
        self.windows_tap.reset();
        self.double_ctrl.reset();
        self.double_shift.reset();
        self.double_alt.reset();
        self.double_win.reset();
        self.double_space.reset();
    }

    pub fn cancel_suppression(&mut self) {
        match self.mode {
            ReservedHotkeyWireMode::WinSpace => self.win_space.cancel_suppression(),
            ReservedHotkeyWireMode::AltSpace => self.alt_space.cancel_suppression(),
            ReservedHotkeyWireMode::DoubleSpace => self.double_space.cancel_suppression(),
            _ => {}
        }
    }

    pub fn process_hook(
        &mut self,
        vk: u32,
        is_key_down: bool,
        event_time: u32,
        alt_down: bool,
    ) -> ReservedHotkeyDisposition {
        if self.mode == ReservedHotkeyWireMode::AltSpace
            && vk == VK_SPACE
            && is_key_down
            && !alt_down
        {
            self.alt_space.pressed_modifiers &= !ALT_MODS;
            self.alt_space.suppress_space_up = false;
        }
        self.process(vk, is_key_down, event_time)
    }

    pub fn process(&mut self, vk: u32, is_key_down: bool, event_time: u32) -> ReservedHotkeyDisposition {
        match self.mode {
            ReservedHotkeyWireMode::None => ReservedHotkeyDisposition::PassThrough,
            ReservedHotkeyWireMode::WinSpace => self.win_space.process(vk, is_key_down),
            ReservedHotkeyWireMode::AltSpace => self.alt_space.process(vk, is_key_down),
            ReservedHotkeyWireMode::WindowsTap => self.windows_tap.process(vk, is_key_down),
            ReservedHotkeyWireMode::DoubleCtrl => self.double_ctrl.process(vk, is_key_down, event_time),
            ReservedHotkeyWireMode::DoubleShift => self.double_shift.process(vk, is_key_down, event_time),
            ReservedHotkeyWireMode::DoubleAlt => self.double_alt.process(vk, is_key_down, event_time),
            ReservedHotkeyWireMode::DoubleWin => self.double_win.process(vk, is_key_down, event_time),
            ReservedHotkeyWireMode::DoubleSpace => self.double_space.process(vk, is_key_down, event_time),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn lost_alt_up_does_not_swallow_plain_space() {
        let mut engine = ReservedSlotEngine::new();
        engine.configure(ReservedHotkeyWireMode::AltSpace);
        engine.process_hook(0xa4, true, 10, false);
        assert_eq!(
            engine.process_hook(VK_SPACE, true, 20, true),
            ReservedHotkeyDisposition::TriggerAndSuppress
        );
        engine.process_hook(VK_SPACE, false, 30, true);
        assert_eq!(
            engine.process_hook(VK_SPACE, true, 40, false),
            ReservedHotkeyDisposition::PassThrough
        );
    }

    #[test]
    fn win_space_triggers_and_suppresses_space_chord_only() {
        let mut engine = ReservedSlotEngine::new();
        engine.configure(ReservedHotkeyWireMode::WinSpace);

        assert_eq!(
            engine.process(VK_LWIN, true, 100),
            ReservedHotkeyDisposition::PassThrough
        );
        assert_eq!(
            engine.process(VK_SPACE, true, 120),
            ReservedHotkeyDisposition::TriggerAndSuppress
        );
        // Auto-repeat while Space is held stays suppressed without re-triggering.
        assert_eq!(
            engine.process(VK_SPACE, true, 150),
            ReservedHotkeyDisposition::Suppress
        );
        assert_eq!(
            engine.process(VK_SPACE, false, 180),
            ReservedHotkeyDisposition::Suppress
        );
        assert_eq!(
            engine.process(VK_LWIN, false, 200),
            ReservedHotkeyDisposition::PassThrough
        );

        // Win + Shift + Space must NOT trigger Win+Space.
        assert_eq!(engine.process(VK_LWIN, true, 300), ReservedHotkeyDisposition::PassThrough);
        assert_eq!(engine.process(VK_LSHIFT, true, 310), ReservedHotkeyDisposition::PassThrough);
        assert_eq!(engine.process(VK_SPACE, true, 320), ReservedHotkeyDisposition::PassThrough);
        assert_eq!(engine.process(VK_SPACE, false, 330), ReservedHotkeyDisposition::PassThrough);
    }

    #[test]
    fn windows_tap_prepares_mask_on_press_and_cancels_on_chord() {
        let mut engine = ReservedSlotEngine::new();
        engine.configure(ReservedHotkeyWireMode::WindowsTap);

        // Isolated tap triggers on release.
        assert_eq!(
            engine.process(VK_LWIN, true, 100),
            ReservedHotkeyDisposition::PrepareMaskAndPassThrough
        );
        assert_eq!(
            engine.process(VK_LWIN, false, 160),
            ReservedHotkeyDisposition::TriggerAndPassThrough
        );

        // Win+D chord must pass through without triggering DeskBox.
        assert_eq!(
            engine.process(VK_LWIN, true, 300),
            ReservedHotkeyDisposition::PrepareMaskAndPassThrough
        );
        assert_eq!(
            engine.process(0x44, true, 340), // 'D'
            ReservedHotkeyDisposition::PassThrough
        );
        assert_eq!(
            engine.process(0x44, false, 380),
            ReservedHotkeyDisposition::PassThrough
        );
        assert_eq!(
            engine.process(VK_LWIN, false, 410),
            ReservedHotkeyDisposition::PassThrough
        );
    }

    #[test]
    fn double_ctrl_triggers_within_interval_and_ignores_ctrl_c() {
        let mut engine = ReservedSlotEngine::new();
        engine.configure(ReservedHotkeyWireMode::DoubleCtrl);

        // Ctrl+C followed by Ctrl tap must NOT trigger.
        assert_eq!(engine.process(VK_LCONTROL, true, 100), ReservedHotkeyDisposition::PassThrough);
        assert_eq!(engine.process(0x43, true, 120), ReservedHotkeyDisposition::PassThrough);
        assert_eq!(engine.process(0x43, false, 140), ReservedHotkeyDisposition::PassThrough);
        assert_eq!(engine.process(VK_LCONTROL, false, 160), ReservedHotkeyDisposition::PassThrough);
        assert_eq!(engine.process(VK_LCONTROL, true, 250), ReservedHotkeyDisposition::PassThrough);
        assert_eq!(engine.process(VK_LCONTROL, false, 300), ReservedHotkeyDisposition::PassThrough);

        // Clean second Ctrl tap within 320ms DOES trigger (300ms -> 520ms = 220ms).
        assert_eq!(engine.process(VK_LCONTROL, true, 480), ReservedHotkeyDisposition::PassThrough);
        assert_eq!(
            engine.process(VK_LCONTROL, false, 520),
            ReservedHotkeyDisposition::TriggerAndPassThrough
        );
    }

    #[test]
    fn double_space_suppresses_second_tap_and_rejects_long_hold() {
        let mut engine = ReservedSlotEngine::new();
        engine.configure(ReservedHotkeyWireMode::DoubleSpace);

        // Long hold (>220ms) does not arm pending tap.
        assert_eq!(engine.process(VK_SPACE, true, 100), ReservedHotkeyDisposition::PassThrough);
        assert_eq!(engine.process(VK_SPACE, false, 350), ReservedHotkeyDisposition::PassThrough);
        assert_eq!(engine.process(VK_SPACE, true, 450), ReservedHotkeyDisposition::PassThrough);
        assert_eq!(engine.process(VK_SPACE, false, 500), ReservedHotkeyDisposition::PassThrough);

        // That short tap at 450..500 armed pending tap; another quick tap at 650 triggers & suppresses!
        assert_eq!(
            engine.process(VK_SPACE, true, 650),
            ReservedHotkeyDisposition::TriggerAndSuppress
        );
        assert_eq!(
            engine.process(VK_SPACE, false, 700),
            ReservedHotkeyDisposition::Suppress
        );
    }
}
