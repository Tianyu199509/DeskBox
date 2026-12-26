//! Keep independent window rectangles per physical display arrangement.
use crate::{model::Layout, widgets::Pin};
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

#[derive(Default)]
pub struct Displays {
    layouts: Profiles,
    current: String,
    pending: String,
    previous: Memory,
}
fn snapshot(layout: &Layout, pins: &[Pin]) -> Memory {
    layout
        .panels
        .iter()
        .map(|p| (p.id.to_string(), [p.x, p.y, p.w, p.h]))
        .chain(
            pins.iter()
                .map(|p| (format!("{:?}", p.tool), [p.x, p.y, p.w, p.h])),
        )
        .collect()
}
fn visible(mut p: Place, screens: &[Place]) -> Place {
    if screens.is_empty() {
        return p;
    }
    let [x, y, w, h] = p;
    let contains = |r: &Place| {
        x + w.min(100.) > r[0] && x < r[0] + r[2] - 60. && y >= r[1] - 8. && y < r[1] + r[3] - 34.
    };
    let screen = screens.iter().find(|r| contains(r)).unwrap_or(&screens[0]);
    let [sx, sy, sw, sh] = *screen;
    p[2] = w.clamp(220., sw.max(220.));
    p[3] = h.clamp(130., sh.max(130.));
    p[0] = x.clamp(sx, (sx + sw - p[2]).max(sx));
    p[1] = y.clamp(sy, (sy + sh - p[3]).max(sy));
    p
}
impl Displays {
    pub fn new(v: &Value) -> Self {
        Self {
            layouts: serde_json::from_value(v.clone()).unwrap_or_default(),
            ..Default::default()
        }
    }
    pub fn value(&self, l: &Layout, pins: &[Pin]) -> Value {
        let mut saved = self.layouts.clone();
        if !self.current.is_empty() && self.pending.is_empty() {
            saved.insert(self.current.clone(), snapshot(l, pins));
        }
        serde_json::json!(saved)
    }
    pub fn poll(&mut self, layout: &mut Layout, pins: &mut [Pin]) {
        let (key, screens) = monitors();
        if !screens.is_empty() {
            self.transition(key, &screens, layout, pins);
        }
    }
    fn transition(
        &mut self,
        key: String,
        screens: &[Place],
        layout: &mut Layout,
        pins: &mut [Pin],
    ) {
        if key == self.current {
            self.pending.clear();
            self.previous = snapshot(layout, pins);
            return;
        }
        // Reject a one-tick mode change, e.g. during wake-up or a game launch.
        if !self.current.is_empty() && self.pending != key {
            self.pending = key;
            return;
        }
        if !self.current.is_empty() {
            self.layouts
                .insert(self.current.clone(), std::mem::take(&mut self.previous));
        }
        self.current = key;
        self.pending.clear();
        let memory = self.layouts.get(&self.current);
        let project = |id: String, place| {
            visible(
                memory.and_then(|m| m.get(&id)).copied().unwrap_or(place),
                screens,
            )
        };
        for p in &mut layout.panels {
            [p.x, p.y, p.w, p.h] = project(p.id.to_string(), [p.x, p.y, p.w, p.h]);
        }
        for p in pins.iter_mut() {
            [p.x, p.y, p.w, p.h] = project(format!("{:?}", p.tool), [p.x, p.y, p.w, p.h]);
        }
        self.previous = snapshot(layout, pins);
    }
}
fn monitors() -> (String, Vec<Place>) {
    type Screen = (bool, u64, Place);
    unsafe extern "system" fn visit(m: HMONITOR, _: HDC, _: *mut RECT, ctx: LPARAM) -> i32 {
        // All structures and the context are caller-owned; EnumDisplayMonitors is synchronous.
        unsafe {
            let mut info = MONITORINFOEXW::default();
            info.monitorInfo.cbSize = size_of::<MONITORINFOEXW>() as u32;
            if GetMonitorInfoW(m, &mut info.monitorInfo) == 0 {
                return 1;
            }
            let mut device = DISPLAY_DEVICEW {
                cb: size_of::<DISPLAY_DEVICEW>() as u32,
                ..Default::default()
            };
            let mut id = DefaultHasher::new();
            if EnumDisplayDevicesW(info.szDevice.as_ptr(), 0, &mut device, 1) != 0 {
                device.DeviceID.hash(&mut id);
            } else {
                info.szDevice.hash(&mut id);
            }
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
                (*(ctx as *mut Vec<Screen>)).push((
                    info.monitorInfo.dwFlags & 1 == 0,
                    id.finish(),
                    area,
                ));
            }
            1
        }
    }
    let mut screens = Vec::<Screen>::new();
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
        let two = [[0., 0., 1200., 850.], [1200., 0., 1700., 1050.]];
        let mut d = Displays::default();
        for key in ["AB", "A"] {
            d.transition(key.into(), &two[..key.len()], &mut l, &mut []);
        }
        assert_eq!(l.panels[0].x, 1300.);
        d.transition("A".into(), &two[..1], &mut l, &mut []);
        assert!(l.panels[0].x < 1200.);
        let mut after = Displays::new(&d.value(&l, &[]));
        after.transition("AB".into(), &two, &mut l, &mut []);
        assert_eq!(l.panels[0].x, 1300.);
    }
}
