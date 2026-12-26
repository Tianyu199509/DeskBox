//! Restart-safe notification buttons adapted from DeskBox 1.6.5
//! TodoNotificationActivationRouter and NativeNotificationActivationEnvelopeStore.
//! © 2026 Tianyu Zhu, GPL-3.0-only. One outstanding alert per Glide profile.
use super::{
    Action, DateTime, Delay, Desk, Outcome, TimeZone, URI_PREFIX, apply_action, current, journal,
    router,
};
use crate::files::journal::Journal;
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::{
    fmt::Write as _,
    fs::File,
    io::{Read, Seek, Write},
    os::windows::{
        fs::{MetadataExt, OpenOptionsExt},
        io::AsRawHandle,
    },
    path::{Path, PathBuf},
};
use windows::Win32::{
    Foundation::HANDLE,
    Storage::FileSystem::{
        BY_HANDLE_FILE_INFORMATION, FILE_ATTRIBUTE_DIRECTORY, FILE_ATTRIBUTE_OFFLINE,
        FILE_ATTRIBUTE_REPARSE_POINT, FILE_FLAG_OPEN_REPARSE_POINT, GetFileInformationByHandle,
    },
};

const FILE: &str = "reminder-action.dpapi";
const LIMIT: u64 = 16 * 1024;
const TTL: i64 = 10 * 60;
type Keys = [[u8; 32]; 6];

pub(super) fn random_keys() -> Option<Keys> {
    use windows_sys::Win32::Security::Cryptography::{
        BCRYPT_USE_SYSTEM_PREFERRED_RNG, BCryptGenRandom,
    };
    if crate::testing() {
        return None;
    }
    let mut keys = [[0u8; 32]; 6];
    let bytes = keys.as_flattened_mut();
    // SAFETY: the freshly allocated output slice remains live for this call.
    let status = unsafe {
        BCryptGenRandom(
            std::ptr::null_mut(),
            bytes.as_mut_ptr(),
            bytes.len() as u32,
            BCRYPT_USE_SYSTEM_PREFERRED_RNG,
        )
    };
    (status == 0).then_some(keys)
}

#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub(super) struct Receipt {
    issued: i64,
    owner: Option<u64>,
    seal: [u8; 32],
    today: bool,
    // Store only independent token digests, never their command-line values.
    hashes: Vec<[u8; 32]>,
}

pub(super) struct Grant {
    pub(super) owner: Option<u64>,
    seal: [u8; 32],
    action: Action,
    summary: bool,
}

impl Receipt {
    fn verify(&self, key: [u8; 32], now: i64) -> Option<Grant> {
        if !(0..TTL).contains(&now.checked_sub(self.issued)?)
            || self.owner == Some(0)
            || !matches!(self.hashes.len(), 1 | 6)
        {
            return None;
        }
        let hash: [u8; 32] = Sha256::digest(key).into();
        let mut matches = self.hashes.iter().enumerate().filter(|(_, h)| **h == hash);
        let index = matches.next()?.0;
        if matches.next().is_some() {
            return None;
        }
        let action = match index {
            0 => Action::Open { today: self.today },
            1 => Action::Complete,
            2 => Action::Snooze(Delay::Ten),
            3 => Action::Snooze(Delay::Thirty),
            4 => Action::Snooze(Delay::Hour),
            5 => Action::Snooze(Delay::Tomorrow),
            _ => return None,
        };
        Some(Grant {
            owner: self.owner,
            seal: self.seal,
            action,
            summary: self.hashes.len() == 1,
        })
    }
}

fn uri(key: [u8; 32]) -> String {
    let mut s = String::with_capacity(URI_PREFIX.len() + 64);
    s.push_str(URI_PREFIX);
    for byte in key {
        let _ = write!(s, "{byte:02x}");
    }
    s
}

/// Protocol activation has no trustworthy combo-box return value. Windows
/// allows five buttons, so bind one distinct capability to each fixed action.
pub(super) fn prepare<T: TimeZone>(
    d: &mut Desk,
    now: &DateTime<T>,
    keys: Keys,
) -> Option<(Receipt, String)> {
    if keys
        .iter()
        .enumerate()
        .any(|(i, k)| *k == [0; 32] || keys[..i].contains(k))
    {
        return None;
    }
    let offer = current(d, now.naive_local())?;
    let target = offer.target;
    let today = offer.today;
    let launch = uri(keys[0]);
    let summary = offer
        .summary
        .map(|s| s.xml(offer.title, "protocol", &launch));
    let title = router::escape_title(offer.title);
    let allowed = if summary.is_some() { 1 } else { keys.len() };
    let receipt = Receipt {
        issued: now.timestamp(),
        owner: target.owner,
        seal: journal(d, target.owner)?.notification_seal(target.item)?,
        today,
        hashes: keys[..allowed]
            .iter()
            .map(|k| Sha256::digest(k).into())
            .collect(),
    };
    // A group has only an open capability. The remaining random bytes never
    // enter its packet, so no URI can turn the summary into a mutation.
    if let Some(xml) = summary {
        return Some((receipt, xml));
    }
    let mut xml = format!(
        r#"<toast scenario="reminder" activationType="protocol" launch="{launch}">
<visual><binding template="ToastGeneric"><text>Glide Rust · Задачи</text><text>{title}</text></binding></visual>
<actions>"#
    );
    for (label, key) in [
        "Отметить выполненной",
        "На 10 минут",
        "На 30 минут",
        "На час",
        "До завтра, 09:00",
    ]
    .into_iter()
    .zip(&keys[1..])
    {
        let link = uri(*key);
        write!(
            &mut xml,
            r#"<action content="{label}" activationType="protocol" arguments="{link}"/>"#
        )
        .ok()?;
    }
    xml.push_str("</actions></toast>");
    Some((receipt, xml))
}

pub(super) fn apply_saved<T: TimeZone>(
    d: &mut Desk,
    grant: Grant,
    now: &DateTime<T>,
) -> Option<Outcome> {
    let same_list = d.alert.is_some() && d.alert_owner == grant.owner && d.timer_notice.is_none();
    if same_list && d.task_summary.is_some() != grant.summary {
        return None;
    }
    let tasks = journal(d, grant.owner)?;
    if same_list {
        let token = tasks.notification_target(now.naive_local())?.0;
        if tasks.notification_seal(token)? != grant.seal {
            return None;
        }
    }
    let result = tasks.with_saved_notification(grant.seal, |tasks, token| {
        apply_action(tasks, token, grant.action, now)
    })?;
    if same_list {
        d.alert = None;
        d.alert_owner = None;
        d.task_summary = None;
    }
    Some(result)
}

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Packet {
    version: u8,
    profile: [u8; 32],
    issuer: [u8; 32],
    receipt: Option<Receipt>,
}

/// The application supplies the only allowed layout. The URI never supplies
/// a path, owner, user, timestamp or action. DPAPI binds the envelope to
/// the current user and filename. Bind the executable and profile too.
pub(super) struct Store {
    path: PathBuf,
    codec: Journal,
    profile: [u8; 32],
    issuer: [u8; 32],
}
impl Store {
    fn new(layout: &Path, entry: &Path, exe: &Path) -> Self {
        let mut h = Sha256::new();
        h.update(b"Glide.Rust/notification/v1\0");
        h.update(layout.as_os_str().as_encoded_bytes());
        h.update([0]);
        // A managed update keeps the registered entry point but changes
        // the running binary. It may publish a fresh grant in its own slot,
        // never redeem one addressed to a different executable.
        h.update(entry.as_os_str().as_encoded_bytes());
        Self {
            path: layout.with_file_name(FILE),
            codec: Journal::new(layout, FILE),
            profile: h.finalize().into(),
            issuer: Sha256::digest(exe.as_os_str().as_encoded_bytes()).into(),
        }
    }

    pub(super) fn live(layout: &Path) -> Option<Self> {
        if crate::testing() || !layout.is_absolute() || layout.file_name().is_none() {
            return None;
        }
        let folder = layout.parent()?.symlink_metadata().ok()?;
        if !folder.is_dir() || folder.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT.0 != 0 {
            return None;
        }
        Some(Self::new(
            layout,
            &crate::maintenance::entry_path().ok()?,
            &std::env::current_exe().ok()?,
        ))
    }

    #[cfg(test)]
    pub(super) fn synthetic(layout: &Path) -> Self {
        let exe = Path::new("synthetic.exe");
        Self::new(layout, exe, exe)
    }

    #[cfg(test)]
    pub(super) fn synthetic_build(layout: &Path, entry: &Path, exe: &Path) -> Self {
        Self::new(layout, entry, exe)
    }

    #[cfg(test)]
    pub(super) fn path(&self) -> &Path {
        &self.path
    }

    fn encode(&self, receipt: Option<&Receipt>) -> Option<Vec<u8>> {
        let packet = Packet {
            version: 1,
            profile: self.profile,
            issuer: self.issuer,
            receipt: receipt.cloned(),
        };
        let encoded = if cfg!(test) {
            serde_json::to_vec(&packet).ok()
        } else {
            self.codec.encode(&packet).ok()
        };
        encoded.filter(|data| data.len() <= LIMIT as usize)
    }

    pub(super) fn save(&self, receipt: &Receipt) -> bool {
        let Some(data) = self.encode(Some(receipt)) else {
            return false;
        };
        if let Some((file, _)) = self.open() {
            // Write via the very handle that authenticated this slot. A path
            // check followed by a replacing rename could clobber another file.
            return Self::rewrite(file, &data);
        }
        // A missing file and a foreign, damaged or locked file all arrive here.
        // Only a new name may be published. Never replace an existing object.
        crate::backup::write_new(&self.path, &data).is_ok()
    }

    fn open(&self) -> Option<(File, Packet)> {
        // Exclusive, no reparse traversal, no alternate hard link. Read and
        // consume via the same handle. Failed authentication never consumes.
        let mut f = File::options()
            .read(true)
            .write(true)
            .share_mode(0)
            .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT.0)
            .open(&self.path)
            .ok()?;
        let mut info = BY_HANDLE_FILE_INFORMATION::default();
        // SAFETY: f owns the live handle throughout this synchronous call.
        unsafe { GetFileInformationByHandle(HANDLE(f.as_raw_handle()), &mut info) }.ok()?;
        let reject =
            FILE_ATTRIBUTE_REPARSE_POINT.0 | FILE_ATTRIBUTE_DIRECTORY.0 | FILE_ATTRIBUTE_OFFLINE.0;
        if info.dwFileAttributes & reject != 0
            || info.nNumberOfLinks != 1
            || !(1..=LIMIT).contains(&f.metadata().ok()?.len())
        {
            return None;
        }
        let mut data = Vec::new();
        (&mut f).take(LIMIT + 1).read_to_end(&mut data).ok()?;
        if data.len() > LIMIT as usize {
            return None;
        }
        let packet: Packet = if cfg!(test) {
            serde_json::from_slice(&data).ok()?
        } else {
            self.codec.decode(&data).ok()?
        };
        (packet.version == 1 && packet.profile == self.profile).then_some((f, packet))
    }

    fn rewrite(mut file: File, data: &[u8]) -> bool {
        file.rewind().is_ok()
            && file.write_all(data).is_ok()
            && file.set_len(data.len() as u64).is_ok()
            && file.sync_all().is_ok()
    }

    fn spend(&self, file: File) -> bool {
        // Even a spent slot remains authenticated. An unrelated empty file
        // must never be treated as evidence of ownership on the next alert.
        self.encode(None)
            .is_some_and(|data| Self::rewrite(file, &data))
    }
    pub(super) fn claim(&self, key: [u8; 32], now: i64) -> Option<Grant> {
        let (f, packet) = self.open()?;
        if packet.issuer != self.issuer {
            return None;
        }
        let grant = packet.receipt?.verify(key, now)?;
        self.spend(f).then_some(grant)
    }
    pub(super) fn revoke(&self) -> bool {
        self.open()
            .is_some_and(|(f, previous)| previous.receipt.is_none() || self.spend(f))
    }
}
