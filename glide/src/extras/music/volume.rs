//! Core Audio adapted from native/deskbox-native/src/music_volume.rs,
//! DeskBox 1.6.5 (C) 2026 Tianyu Zhu, GPL-3.0-only. No separate DLL or FFI bridge.
use super::{Command, Ui, egui};
use windows::{
    Win32::{
        Media::Audio::{Endpoints::IAudioEndpointVolume, *},
        System::Com::{CLSCTX_ALL, CoCreateInstance, CoTaskMemFree},
    },
    core::{GUID, Interface, PWSTR},
};

#[derive(Clone, Default)]
pub(super) struct Levels {
    endpoint: String,
    session: String,
    system: Option<f32>,
    app: Option<f32>,
}
pub(super) struct Change {
    provider: String,
    endpoint: String,
    session: Option<String>,
    level: f32,
}
fn label(input: &str) -> String {
    input
        .to_lowercase()
        .replace(".exe", "")
        .chars()
        .filter(|c| c.is_alphanumeric())
        .collect()
}
fn score(provider: &str, process: &str, display: &str, identifier: &str, system: bool) -> u8 {
    if system {
        return 0;
    }
    let app = label(provider);
    if app.len() < 3 {
        return 0;
    }
    let proc = label(process);
    let display = label(display);
    if app == proc {
        5
    } else if app == display {
        4
    } else if label(identifier).contains(&app) {
        3
    } else if proc.len() >= 4 && app.contains(&proc) {
        2
    } else if display.len() >= 4 && app.contains(&display) {
        1
    } else {
        0
    }
}
fn process_name(pid: u32) -> String {
    use windows_sys::Win32::{
        Foundation::CloseHandle,
        System::Threading::{
            OpenProcess, PROCESS_QUERY_LIMITED_INFORMATION, QueryFullProcessImageNameW,
        },
    };
    let mut path = vec![0; 32768];
    let mut n = path.len() as u32;
    // SAFETY: limited process rights; path buffer is writable through n UTF-16 code units.
    unsafe {
        let process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid);
        if process.is_null() {
            return String::new();
        }
        let ok = QueryFullProcessImageNameW(process, 0, path.as_mut_ptr(), &mut n);
        CloseHandle(process);
        if ok == 0 {
            return String::new();
        }
    }
    let full = String::from_utf16_lossy(&path[..n as usize]);
    std::path::Path::new(&full)
        .file_stem()
        .unwrap_or_default()
        .to_string_lossy()
        .into_owned()
}
unsafe fn string(value: windows::core::Result<PWSTR>) -> String {
    let Ok(ptr) = value else {
        return String::new();
    };
    if ptr.is_null() {
        return String::new();
    }
    // SAFETY: all callers pass a task-allocated string returned by Core Audio.
    unsafe {
        let text = ptr.to_string().unwrap_or_default();
        CoTaskMemFree(Some(ptr.as_ptr().cast()));
        text
    }
}
fn session(device: &IMMDevice, provider: &str) -> Option<(String, ISimpleAudioVolume)> {
    // SAFETY: the media worker has an initialized WinRT MTA and owns all COM objects.
    unsafe {
        let manager: IAudioSessionManager2 = device.Activate(CLSCTX_ALL, None).ok()?;
        let enumerator = manager.GetSessionEnumerator().ok()?;
        let mut matches = vec![];
        for i in 0..enumerator.GetCount().ok()?.min(512) {
            let Ok(base) = enumerator.GetSession(i) else {
                continue;
            };
            let Ok(control) = base.cast::<IAudioSessionControl2>() else {
                continue;
            };
            let Ok(volume) = base.cast::<ISimpleAudioVolume>() else {
                continue;
            };
            let pid = control.GetProcessId().unwrap_or(0);
            if pid == 0 || control.IsSystemSoundsSession().0 == 0 {
                continue;
            }
            let active = base.GetState().is_ok_and(|s| s == AudioSessionStateActive);
            let identifier = string(control.GetSessionIdentifier());
            let instance = string(control.GetSessionInstanceIdentifier());
            if instance.is_empty() {
                continue;
            }
            let weight = score(
                provider,
                &process_name(pid),
                &string(base.GetDisplayName()),
                &identifier,
                false,
            );
            if weight > 0 {
                matches.push(((weight, active), instance, volume));
            }
        }
        matches.sort_by_key(|s| s.0);
        let (score, id, volume) = matches.pop()?;
        if matches.last().is_some_and(|other| other.0 == score) {
            return None;
        }
        Some((id, volume))
    }
}
fn compatible(provider: &str, endpoint: &str, session: &str, c: &Change) -> bool {
    c.provider == provider
        && !endpoint.is_empty()
        && c.endpoint == endpoint
        && c.level.is_finite()
        && (0.0..=1.).contains(&c.level)
        && c.session
            .as_ref()
            .is_none_or(|v| !session.is_empty() && session == v)
}
pub(super) fn update(provider: &str, command: &Command) -> (Levels, bool) {
    let mut out = Levels::default();
    let mut failed = matches!(command, Command::Volume(_));
    if crate::testing() {
        return (out, failed);
    }
    // SAFETY: all endpoint and session interfaces stay on the initialized media worker.
    unsafe {
        let Ok(enumerator): windows::core::Result<IMMDeviceEnumerator> =
            CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_ALL)
        else {
            return (out, failed);
        };
        let Ok(device) = enumerator
            .GetDefaultAudioEndpoint(eRender, eMultimedia)
            .or_else(|_| enumerator.GetDefaultAudioEndpoint(eRender, eConsole))
        else {
            return (out, failed);
        };
        out.endpoint = string(device.GetId());
        let system: Option<IAudioEndpointVolume> = device.Activate(CLSCTX_ALL, None).ok();
        let app = session(&device, provider).map(|(id, volume)| {
            out.session = id;
            volume
        });
        if let Command::Volume(c) = command
            && compatible(provider, &out.endpoint, &out.session, c)
        {
            let ctx = GUID::zeroed();
            failed = if c.session.is_some() {
                !app.as_ref()
                    .is_some_and(|v| v.SetMasterVolume(c.level, &ctx).is_ok())
            } else {
                !system
                    .as_ref()
                    .is_some_and(|v| v.SetMasterVolumeLevelScalar(c.level, &ctx).is_ok())
            };
        }
        out.system = system.and_then(|v| v.GetMasterVolumeLevelScalar().ok());
        out.app = app.and_then(|v| v.GetMasterVolume().ok());
    }
    (out, failed)
}
impl Levels {
    pub fn show(&self, ui: &mut Ui, provider: &str, next: &mut Option<Command>) {
        for (app, title, current) in [(true, "Плеер", self.app), (false, "Windows", self.system)]
        {
            let Some(value) = current else {
                continue;
            };
            let key = ui
                .scope_id()
                .with(("volume", app, provider, &self.endpoint, &self.session));
            let mut level = ui.data(|d| d.get_temp::<f32>(key)).unwrap_or(value * 100.);
            let r = ui.add(
                egui::Slider::new(&mut level, 0.0..=100.)
                    .integer()
                    .suffix(" %")
                    .text(title),
            );
            if r.changed() {
                ui.data_mut(|d| d.insert_temp(key, level));
            }
            if r.drag_stopped() || r.changed() && !r.dragged() {
                ui.data_mut(|d| d.remove::<f32>(key));
                *next = Some(Command::Volume(Change {
                    provider: provider.into(),
                    endpoint: self.endpoint.clone(),
                    session: app.then(|| self.session.clone()),
                    level: level / 100.,
                }));
            }
        }
        if self.app.is_none() {
            ui.weak("Не удалось однозначно определить аудиосеанс плеера.");
        }
    }
}
#[test]
fn match_identity_and_refuse_stale_volume_targets() {
    assert_eq!(score("AUDIO.Player", "audio-player.exe", "", "", false), 5);
    assert_eq!(score("AUDIO.Player", "audio-player.exe", "", "", true), 0);
    assert_eq!(score("Audio", "unrelated", "", "", false), 0);
    let c = Change {
        provider: "p".into(),
        endpoint: "headphones".into(),
        session: Some("app".into()),
        level: 0.2,
    };
    assert!(compatible("p", "headphones", "app", &c));
    assert!(!compatible("p", "headphones", "different", &c));
    assert!(!compatible("p", "speaker", "app", &c));
    assert!(update("p", &Command::Volume(c)).1);
}
