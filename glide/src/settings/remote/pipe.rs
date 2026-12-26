//! The eframe threads never read, write, flush or join pipe workers.
//! Four packets total (including an active write) is the hard outbound limit.
//! A flood on either side tears down the session rather than dropping actions.
use super::{read_packet, write_packet};
use eframe::egui::Context;
use serde::{Serialize, de::DeserializeOwned};
use std::{
    collections::VecDeque,
    io::{self, Read, Write},
    sync::{
        Arc, OnceLock,
        atomic::{AtomicBool, Ordering},
        mpsc::{self, Receiver, SyncSender, TryRecvError},
    },
    thread,
    time::{Duration, Instant},
};

#[cfg(test)]
mod tests;

pub(super) const CAPACITY: usize = 4;
const WRITE_LIMIT: Duration = Duration::from_secs(10);

pub(super) struct Outbox<T> {
    tx: SyncSender<T>,
    sent: Receiver<Instant>,
    deadlines: VecDeque<Instant>,
    closed: Arc<AtomicBool>,
}
impl<T: Serialize + Send + 'static> Outbox<T> {
    #[cfg(test)]
    pub(super) fn expect_written(&mut self) {
        // Synchronize the mock writer before the test advances the UI clock.
        let at = self.sent.recv_timeout(Duration::from_secs(2)).unwrap();
        assert!(at < self.deadlines.pop_front().unwrap());
    }
    pub(super) fn start(mut stream: impl Write + Send + 'static, ctx: Context) -> io::Result<Self> {
        let (tx, rx) = mpsc::sync_channel::<T>(CAPACITY);
        let (ack, sent) = mpsc::sync_channel(CAPACITY);
        let closed = Arc::new(AtomicBool::new(false));
        let stop = closed.clone();
        thread::Builder::new()
            .name("settings-write".into())
            .spawn(move || {
                while let Ok(msg) = rx.recv() {
                    if stop.load(Ordering::Acquire)
                        || write_packet(&mut stream, &msg).is_err()
                        || ack.try_send(Instant::now()).is_err()
                    {
                        break;
                    }
                    ctx.request_repaint();
                }
                stop.store(true, Ordering::Release);
                ctx.request_repaint();
            })?;
        Ok(Self {
            tx,
            sent,
            closed,
            deadlines: VecDeque::with_capacity(CAPACITY),
        })
    }
    pub(super) fn check(&mut self, now: Instant) -> io::Result<()> {
        if self.closed.load(Ordering::Acquire) {
            return Err(io::ErrorKind::BrokenPipe.into());
        }
        while let Some(&deadline) = self.deadlines.front() {
            match self.sent.try_recv() {
                Ok(at) if at < deadline => {
                    self.deadlines.pop_front();
                }
                Err(TryRecvError::Empty) if now < deadline => break,
                Err(TryRecvError::Disconnected) => return Err(io::ErrorKind::BrokenPipe.into()),
                _ => return Err(io::ErrorKind::TimedOut.into()),
            }
        }
        Ok(())
    }
    pub(super) fn send(&mut self, msg: T, now: Instant) -> io::Result<()> {
        self.check(now)?;
        if self.deadlines.len() >= CAPACITY {
            return Err(io::ErrorKind::WouldBlock.into());
        }
        self.tx
            .try_send(msg)
            .map_err(|_| io::ErrorKind::BrokenPipe)?;
        self.deadlines.push_back(now + WRITE_LIMIT);
        Ok(())
    }
}
impl<T> Drop for Outbox<T> {
    fn drop(&mut self) {
        self.closed.store(true, Ordering::Release);
    }
}

pub(super) struct Inbox<T> {
    rx: Receiver<T>,
    closed: Arc<AtomicBool>,
    invalid: Arc<AtomicBool>,
    context: Arc<OnceLock<Context>>,
}
impl<T> Inbox<T> {
    #[cfg(test)]
    pub(super) fn fixture() -> (SyncSender<T>, Self) {
        let (tx, rx) = mpsc::sync_channel(CAPACITY);
        (
            tx,
            Self {
                rx,
                closed: Arc::new(AtomicBool::new(false)),
                invalid: Arc::new(AtomicBool::new(false)),
                context: Arc::new(OnceLock::new()),
            },
        )
    }
    pub(super) fn check(&self) -> io::Result<()> {
        if self.closed.load(Ordering::Acquire) {
            if self.invalid.load(Ordering::Acquire) {
                return Err(io::ErrorKind::InvalidData.into());
            }
            Err(io::ErrorKind::BrokenPipe.into())
        } else {
            Ok(())
        }
    }
    // Used only during worker startup, before there is a viewport or event loop.
    pub(super) fn first(&self, timeout: Duration) -> io::Result<T> {
        self.rx
            .recv_timeout(timeout)
            .map_err(|_| io::ErrorKind::TimedOut.into())
    }
    pub(super) fn attach(&self, ctx: &Context) {
        let _ = self.context.set(ctx.clone());
    }
    pub(super) fn next(&self) -> io::Result<Option<T>> {
        self.check()?;
        match self.rx.try_recv() {
            Ok(msg) => Ok(Some(msg)),
            Err(TryRecvError::Empty) => Ok(None),
            Err(TryRecvError::Disconnected) => Err(io::ErrorKind::BrokenPipe.into()),
        }
    }
}
impl<T> Drop for Inbox<T> {
    fn drop(&mut self) {
        self.closed.store(true, Ordering::Release);
    }
}
pub(super) fn incoming<T: Send + DeserializeOwned + 'static>(
    mut stream: impl Read + Send + 'static,
    ctx: impl Into<Option<Context>>,
) -> io::Result<Inbox<T>> {
    let (tx, rx) = mpsc::sync_channel(CAPACITY);
    let closed = Arc::new(AtomicBool::new(false));
    let stop = closed.clone();
    let context = Arc::new(OnceLock::new());
    if let Some(ctx) = ctx.into() {
        let _ = context.set(ctx);
    }
    let attached = context.clone();
    let invalid = Arc::new(AtomicBool::new(false));
    let fault = invalid.clone();
    thread::Builder::new()
        .name("settings-read".into())
        .spawn(move || {
            let wake = || {
                if let Some(ctx) = attached.get() {
                    ctx.request_repaint()
                }
            };
            while !stop.load(Ordering::Acquire) {
                let msg = match read_packet(&mut stream) {
                    Ok(msg) => msg,
                    Err(e) => {
                        if !matches!(
                            e.kind(),
                            io::ErrorKind::UnexpectedEof | io::ErrorKind::BrokenPipe
                        ) {
                            fault.store(true, Ordering::Release);
                        }
                        break;
                    }
                };
                if let Err(e) = tx.try_send(msg) {
                    if matches!(e, mpsc::TrySendError::Full(_)) {
                        fault.store(true, Ordering::Release);
                    }
                    break;
                }
                wake();
            }
            stop.store(true, Ordering::Release);
            wake();
        })?;
    Ok(Inbox {
        rx,
        closed,
        invalid,
        context,
    })
}
