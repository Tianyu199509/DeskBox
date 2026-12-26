//! Opt-in Windows toast for the local Glide Rust profile. GPL-3.0-only.
//! Use only the application's existing notification identity. No registration,
//! activation server, shell commands, shortcuts or persistent listener.
use super::router::{Action, INPUT, Target};
use eframe::egui::{Context, Id, ViewportCommand, ViewportId};
use std::{
    sync::mpsc::{self, Receiver, RecvTimeoutError, Sender, SyncSender, TryRecvError},
    time::{Duration, SystemTime, UNIX_EPOCH},
};
use windows::{
    Data::Xml::Dom::XmlDocument,
    Foundation::{DateTime, IPropertyValue, IReference, PropertyValue, TypedEventHandler},
    UI::Notifications::{
        NotificationMirroring, NotificationSetting, ToastActivatedEventArgs, ToastFailedEventArgs,
        ToastNotification, ToastNotificationManager,
    },
    Win32::System::WinRT::{RO_INIT_MULTITHREADED, RoInitialize, RoUninitialize},
    core::{HSTRING, IInspectable, Interface, Result},
};

const LIFETIME: Duration = Duration::from_secs(10 * 60);

pub(super) enum Reply {
    Action(Action),
    Invalid,
    Unavailable,
    Expired,
}

pub(super) struct Delivery {
    pub target: Target,
    pub stamp: Id,
    replies: Receiver<Reply>,
    // Dropping the sender stops this notification's worker. Late callbacks
    // have no path to the next delivery, even if it is in the same journal.
    stop: Sender<()>,
    expires: SystemTime,
}

impl Delivery {
    pub fn dismiss(self) {
        let _ = self.stop.send(());
    }

    pub fn poll(&self) -> Option<Reply> {
        if SystemTime::now() >= self.expires {
            return Some(Reply::Expired);
        }
        match self.replies.try_recv() {
            Ok(reply) => Some(reply),
            Err(TryRecvError::Disconnected) => Some(Reply::Unavailable),
            Err(TryRecvError::Empty) => None,
        }
    }
}

#[derive(Clone)]
struct Sink {
    tx: SyncSender<Reply>,
    ctx: Context,
}
impl Sink {
    fn send(&self, event: Reply) {
        if self.tx.try_send(event).is_ok() {
            self.ctx
                .send_viewport_cmd_to(ViewportId::ROOT, ViewportCommand::RequestPaintWhileHidden);
            self.ctx.request_repaint_of(ViewportId::ROOT);
        }
    }
}

pub(super) fn start(
    ctx: &Context,
    target: Target,
    stamp: Id,
    xml: String,
    protocol: bool,
) -> Option<Delivery> {
    if crate::testing() {
        return None;
    }
    let expires = SystemTime::now().checked_add(LIFETIME)?;
    // Windows.Foundation.DateTime is expressed in 100 ns units since 1601.
    let ticks = expires.duration_since(UNIX_EPOCH).ok()?.as_nanos() / 100;
    let deadline = DateTime {
        UniversalTime: i64::try_from(ticks)
            .ok()?
            .checked_add(116_444_736_000_000_000)?,
    };
    let (tx, replies) = mpsc::sync_channel(1);
    let (hold, stop) = mpsc::channel();
    let sink = Sink {
        tx,
        ctx: ctx.clone(),
    };
    std::thread::Builder::new()
        .name("glide-reminder".into())
        .spawn(move || {
            // SAFETY: this new thread owns the MTA and drops all WinRT objects
            // inside show before the matching RoUninitialize on the same thread.
            if unsafe { RoInitialize(RO_INIT_MULTITHREADED) }.is_err() {
                sink.send(Reply::Unavailable);
                return;
            }
            let result = show(target, &xml, deadline, &sink, &stop, protocol);
            unsafe { RoUninitialize() };
            if result.is_err() {
                sink.send(Reply::Unavailable);
            }
        })
        .ok()?;
    Some(Delivery {
        target,
        stamp,
        replies,
        stop: hold,
        expires,
    })
}

fn decode(target: Target, details: &IInspectable) -> Option<Action> {
    let args = details.cast::<ToastActivatedEventArgs>().ok()?;
    let raw = args.Arguments().ok()?;
    if raw.len() > 512 {
        return None;
    }
    let choice = args
        .UserInput()
        .ok()
        .and_then(|values| values.Lookup(&HSTRING::from(INPUT)).ok())
        .and_then(|value| value.cast::<IPropertyValue>().ok())
        .and_then(|value| value.GetString().ok())
        .filter(|s| s.len() <= 32)
        .map(|s| s.to_string());
    target.route(&raw.to_string(), choice.as_deref()).ok()
}

fn show(
    target: Target,
    xml: &str,
    deadline: DateTime,
    sink: &Sink,
    stop: &Receiver<()>,
    protocol: bool,
) -> Result<()> {
    if !matches!(stop.try_recv(), Err(TryRecvError::Empty)) {
        return Ok(());
    }
    let notifier =
        ToastNotificationManager::CreateToastNotifierWithId(&HSTRING::from(crate::links::APP_ID))?;
    if notifier.Setting()? != NotificationSetting::Enabled {
        sink.send(Reply::Unavailable);
        return Ok(());
    }
    let doc = XmlDocument::new()?;
    doc.LoadXml(&HSTRING::from(xml))?;
    let toast = ToastNotification::CreateToastNotification(&doc)?;
    toast.SetNotificationMirroring(NotificationMirroring::Disabled)?;
    toast.SetExpiresOnReboot(true)?;
    let expiration = PropertyValue::CreateDateTime(deadline)?.cast::<IReference<DateTime>>()?;
    toast.SetExpirationTime(&expiration)?;
    let activated = sink.clone();
    let on_click = TypedEventHandler::<ToastNotification, IInspectable>::new(move |_, details| {
        let action = details.as_ref().and_then(|value| decode(target, value));
        activated.send(action.map_or(Reply::Invalid, Reply::Action));
        Ok(())
    });
    let failed = sink.clone();
    let on_failure =
        TypedEventHandler::<ToastNotification, ToastFailedEventArgs>::new(move |_, _| {
            failed.send(Reply::Unavailable);
            Ok(())
        });
    // A protocol button is resolved by Windows. Never also treat its URI
    // as an in-process foreground action.
    let click = if protocol {
        None
    } else {
        Some(toast.Activated(&on_click)?)
    };
    let result = (|| -> Result<()> {
        let failure = toast.Failed(&on_failure)?;
        let result = if matches!(stop.try_recv(), Err(TryRecvError::Empty)) {
            let shown = notifier.Show(&toast);
            if shown.is_ok() {
                let signal = stop.recv_timeout(LIFETIME);
                if matches!(signal, Err(RecvTimeoutError::Timeout)) {
                    sink.send(Reply::Expired);
                }
                if !protocol || !matches!(signal, Err(RecvTimeoutError::Disconnected)) {
                    let _ = notifier.Hide(&toast);
                }
            }
            shown
        } else {
            Ok(())
        };
        let _ = toast.RemoveFailed(failure);
        result
    })();
    if let Some(click) = click {
        let _ = toast.RemoveActivated(click);
    }
    result
}
