//! Keep independent window rectangles per physical display arrangement.
mod placement;
use crate::{instances::Instance, model::Layout, widgets::Pin};
use placement::{Placement, Placements, Screen, capture, visible};
use serde::Deserialize;
use serde_json::Value;
use std::{
    collections::BTreeMap,
    hash::{DefaultHasher, Hash, Hasher},
    ptr,
};
use windows_sys::Win32::{Foundation::*, Graphics::Gdi::*, UI::HiDpi::*};
type Place = [f32; 4];
type Memory = BTreeMap<String, Place>;
type Profiles = BTreeMap<String, Memory>;

fn valid_rect(rect: &Place) -> bool {
    rect.iter().all(|v| v.is_finite()) && rect[2] > 0. && rect[3] > 0.
}

#[derive(Default)]
pub struct Displays {
    layouts: Profiles,
    panels: Placements,
    screens: Vec<Screen>,
    current: String,
    pending: Option<String>,
    previous: Memory,
}
fn snapshot(layout: &Layout, pins: &[Pin], copies: &[Instance], bar: [f32; 2]) -> Memory {
    layout
        .panels
        .iter()
        .map(|p| (p.id.to_string(), [p.x, p.y, p.w, p.h]))
        .chain(
            pins.iter()
                .map(|p| (format!("{:?}", p.tool), [p.x, p.y, p.w, p.h])),
        )
        .chain(copies.iter().map(|r| {
            let p = &r.pin;
            (format!("instance-{}", r.id), [p.x, p.y, p.w, p.h])
        }))
        .chain([("bar".into(), [bar[0], bar[1], 220., 130.])])
        .collect()
}
impl Displays {
    pub fn new(v: &Value) -> Self {
        // Older releases stored the profile map directly in extras.screens.
        let layouts = v
            .get("layouts")
            .unwrap_or(v)
            .as_object()
            .into_iter()
            .flatten()
            .filter_map(|(key, data)| {
                let mut memory = Memory::deserialize(data).ok()?;
                memory.retain(|_, place| valid_rect(place));
                Some((key.clone(), memory))
            })
            .collect();
        let panels = v
            .get("panels")
            .and_then(Value::as_object)
            .into_iter()
            .flatten()
            .filter_map(|(id, p)| {
                let state = Placement::deserialize(p).ok()?;
                let id = id.parse().ok()?;
                state.valid().then_some((id, state))
            })
            .collect();
        Self {
            panels,
            layouts,
            ..Default::default()
        }
    }
    pub fn value(&self, l: &Layout, pins: &[Pin], copies: &[Instance], bar: [f32; 2]) -> Value {
        let mut saved = self.layouts.clone();
        let mut panels = self.panels.clone();
        if !self.current.is_empty() {
            let last = if self.pending.is_none() {
                capture(&mut panels, l, &self.screens);
                snapshot(l, pins, copies, bar)
            } else {
                self.previous.clone()
            };
            saved.insert(self.current.clone(), last);
        }
        panels.retain(|id, _| l.panels.iter().any(|p| p.id == *id));
        if panels.is_empty() {
            serde_json::json!(saved)
        } else {
            serde_json::json!({"layouts":saved,"panels":panels})
        }
    }
    pub fn poll(
        &mut self,
        layout: &mut Layout,
        pins: &mut [Pin],
        copies: &mut [Instance],
        bar: &mut [f32; 2],
    ) {
        let (key, screens) = monitors();
        self.transition(key, &screens, layout, pins, copies, bar);
    }
    fn transition(
        &mut self,
        key: String,
        screens: &[Screen],
        layout: &mut Layout,
        pins: &mut [Pin],
        copies: &mut [Instance],
        bar: &mut [f32; 2],
    ) {
        if screens.is_empty() {
            // No reliable geometry during sleep, lock or mode negotiation.
            self.pending = Some(key);
            return;
        }
        if key == self.current && self.pending.is_none() {
            screens.clone_into(&mut self.screens);
            for p in &mut layout.panels {
                self.enforce(p, screens);
            }
            capture(&mut self.panels, layout, screens);
            self.previous = snapshot(layout, pins, copies, *bar);
            return;
        }
        // Require two matching polls for a new configuration. If the old one
        // returns first, reapply its last snapshot, ignoring transient moves.
        if !self.current.is_empty() && self.current != key && self.pending.as_ref() != Some(&key) {
            self.pending = Some(key);
            return;
        }
        if !self.current.is_empty() {
            self.layouts
                .insert(self.current.clone(), std::mem::take(&mut self.previous));
        }
        self.screens = screens.to_vec();
        self.current = key;
        self.pending = None;
        let memory = self.layouts.get(&self.current);
        let project = |id: String, place| {
            visible(
                memory.and_then(|m| m.get(&id)).copied().unwrap_or(place),
                screens,
            )
        };
        for p in &mut layout.panels {
            let id = p.id.to_string();
            let exact = memory.and_then(|m| m.get(&id)).copied();
            [p.x, p.y, p.w, p.h] = if let Some(state) = self.panels.get(&p.id) {
                state.restore(exact, screens)
            } else {
                visible(exact.unwrap_or([p.x, p.y, p.w, p.h]), screens)
            };
        }
        capture(&mut self.panels, layout, screens);
        for p in pins.iter_mut() {
            [p.x, p.y, p.w, p.h] = project(format!("{:?}", p.tool), [p.x, p.y, p.w, p.h]);
        }
        for r in copies.iter_mut() {
            let p = &mut r.pin;
            [p.x, p.y, p.w, p.h] = project(format!("instance-{}", r.id), [p.x, p.y, p.w, p.h]);
        }
        let [x, y, _, _] = project("bar".into(), [bar[0], bar[1], 220., 130.]);
        *bar = [x, y];
        self.previous = snapshot(layout, pins, copies, *bar);
    }
}
pub(crate) fn on_screen(p: Place) -> Place {
    visible(p, &monitors().1)
}
pub(crate) fn bounds() -> Vec<[f32; 4]> {
    monitors().1.into_iter().map(|s| s.area).collect()
}
fn name(chars: &[u16]) -> String {
    let len = chars.iter().position(|c| *c == 0).unwrap_or(chars.len());
    String::from_utf16_lossy(&chars[..len])
}

fn monitor_identity(
    alias: &[u16; 32],
    profile: &mut DefaultHasher,
    mut device: impl FnMut(u32) -> Option<(bool, [u16; 128])>,
) -> String {
    // Windows may still list an inactive monitor first after a dock switch.
    // Retain the old fixed-width array hash for ordinary configurations.
    for index in 0..16 {
        let Some((active, raw)) = device(index) else {
            break;
        };
        if active {
            let path = name(&raw);
            if placement::usable_identity(&path) {
                raw.hash(profile);
                return path;
            }
        }
    }
    alias.hash(profile);
    String::new()
}

fn monitors() -> (String, Vec<Screen>) {
    type Entry = (bool, u64, Screen);
    unsafe extern "system" fn visit(m: HMONITOR, _: HDC, _: *mut RECT, ctx: LPARAM) -> i32 {
        // All structures and the context are caller-owned; EnumDisplayMonitors is synchronous.
        unsafe {
            let mut info = MONITORINFOEXW::default();
            info.monitorInfo.cbSize = size_of::<MONITORINFOEXW>() as u32;
            if GetMonitorInfoW(m, &mut info.monitorInfo) == 0 {
                return 1;
            }
            let mut id = DefaultHasher::new();
            let identity = monitor_identity(&info.szDevice, &mut id, |index| {
                let mut device = DISPLAY_DEVICEW {
                    cb: size_of::<DISPLAY_DEVICEW>() as u32,
                    ..Default::default()
                };
                (EnumDisplayDevicesW(info.szDevice.as_ptr(), index, &mut device, 1) != 0).then_some(
                    (
                        device.StateFlags & DISPLAY_DEVICE_ACTIVE != 0,
                        device.DeviceID,
                    ),
                )
            });
            let (mut dx, mut dy) = (96, 96);
            GetDpiForMonitor(m, MDT_EFFECTIVE_DPI, &mut dx, &mut dy);
            let scale = (dx as f32 / 96.).max(0.5);
            let r = info.monitorInfo.rcWork;
            let area = [
                r.left as f32 / scale,
                r.top as f32 / scale,
                (r.right - r.left) as f32 / scale,
                (r.bottom - r.top) as f32 / scale,
            ];
            for v in [r.left, r.top, r.right, r.bottom, dx as i32] {
                v.hash(&mut id);
            }
            if area[2] > 240. && area[3] > 160. {
                let primary = info.monitorInfo.dwFlags & 1 != 0;
                let screen = Screen::new(&identity, name(&info.szDevice), area, primary);
                (*(ctx as *mut Vec<Entry>)).push((!primary, id.finish(), screen));
            }
            1
        }
    }
    let mut screens = Vec::<Entry>::new();
    unsafe {
        EnumDisplayMonitors(
            ptr::null_mut(),
            ptr::null(),
            Some(visit),
            ptr::from_mut(&mut screens) as isize,
        );
    }
    screens.sort_by_key(|s| (s.0, s.1));
    (
        screens.iter().map(|s| format!("{:016x}", s.1)).collect(),
        screens.into_iter().map(|s| s.2).collect(),
    )
}
#[cfg(test)]
mod tests {
    use super::*;
    use crate::model::{Panel, Tab};
    #[test]
    fn disconnect_and_return() {
        let mut l = Layout::default();
        l.panels.push(Panel::new(Tab::new("C:\\sample".into())));
        l.panels[0].x = 1300.;
        let two = [
            Screen::new("A", "a".into(), [0., 0., 1200., 850.], true),
            Screen::new("B", "b".into(), [1200., 0., 1700., 1050.], false),
        ];
        let mut d = Displays::default();
        let mut bar = [1340., 44.];
        let mut copies = Instance::read(
            &serde_json::json!([{"id":3,"pin":Pin::new(crate::widgets::Tool::Glance,0)}]),
            std::path::Path::new("layout.json"),
        );
        copies[0].pin.x = 1500.;
        for key in ["AB", "A"] {
            d.transition(
                key.into(),
                &two[..key.len()],
                &mut l,
                &mut [],
                &mut copies,
                &mut bar,
            );
        }
        assert_eq!(l.panels[0].x, 1300.);
        d.transition(
            "A".into(),
            &two[..1],
            &mut l,
            &mut [],
            &mut copies,
            &mut bar,
        );
        assert!(l.panels[0].x < 1200.);
        assert!(bar[0] < 1200.);
        assert!(copies[0].pin.x < 1200.);
        let mut after = Displays::new(&d.value(&l, &[], &copies, bar));
        after.transition("AB".into(), &two, &mut l, &mut [], &mut copies, &mut bar);
        assert_eq!(bar, [1340., 44.]);
        assert_eq!(copies[0].pin.x, 1500.);
        assert_eq!(l.panels[0].x, 1300.);
    }
}

#[cfg(test)]
mod binding_tests;
