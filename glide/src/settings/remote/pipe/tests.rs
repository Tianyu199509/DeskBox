use super::*;
use std::{sync::mpsc, thread};

struct Gate {
    started: mpsc::Sender<thread::ThreadId>,
    release: mpsc::Receiver<()>,
    dropped: mpsc::Sender<()>,
}
impl Write for Gate {
    fn write(&mut self, b: &[u8]) -> io::Result<usize> {
        self.started.send(thread::current().id()).unwrap();
        self.release
            .recv_timeout(Duration::from_secs(2))
            .map_err(|_| io::ErrorKind::TimedOut)?;
        Ok(b.len())
    }
    fn flush(&mut self) -> io::Result<()> {
        Ok(())
    }
}
impl Drop for Gate {
    fn drop(&mut self) {
        let _ = self.dropped.send(());
    }
}
#[test]
fn blocked_pipe_never_runs_on_the_ui_thread_and_only_four_packets_can_wait() {
    let (started, rx) = mpsc::channel();
    let (unblock, release) = mpsc::channel();
    let (dropped, end) = mpsc::channel();
    let mut sender = Outbox::<u8>::start(
        Gate {
            started,
            release,
            dropped,
        },
        Context::default(),
    )
    .unwrap();
    let now = Instant::now();
    sender.send(1, now).unwrap();
    assert_ne!(
        rx.recv_timeout(Duration::from_secs(1)).unwrap(),
        thread::current().id()
    );
    for n in 2..=4 {
        sender.send(n, now).unwrap()
    }
    assert!(sender.send(5, now).is_err());
    assert!(sender.check(now + WRITE_LIMIT).is_err());
    drop(sender);
    drop(unblock);
    end.recv_timeout(Duration::from_secs(1)).unwrap();
}
struct Flood(io::Cursor<Vec<u8>>, mpsc::Sender<()>);
impl Read for Flood {
    fn read(&mut self, b: &mut [u8]) -> io::Result<usize> {
        self.0.read(b)
    }
}
impl Drop for Flood {
    fn drop(&mut self) {
        let _ = self.1.send(());
    }
}
#[test]
fn reader_never_blocks_on_a_full_queue() {
    let mut data = Vec::new();
    for n in 0u8..5 {
        write_packet(&mut data, &n).unwrap()
    }
    let (tx, rx) = mpsc::channel();
    let stream = Flood(io::Cursor::new(data), tx);
    let inbox = incoming::<u8>(stream, Context::default()).unwrap();
    rx.recv_timeout(Duration::from_secs(1)).unwrap();
    assert_eq!(
        inbox.check().unwrap_err().kind(),
        io::ErrorKind::InvalidData
    );
}
#[test]
fn clean_shutdown_and_a_malformed_packet_are_distinct() {
    for (bytes, kind) in [
        (vec![], io::ErrorKind::BrokenPipe),
        (vec![0, 0, 0, 0], io::ErrorKind::InvalidData),
    ] {
        let (tx, rx) = mpsc::channel();
        let inbox = incoming::<u8>(Flood(io::Cursor::new(bytes), tx), Context::default()).unwrap();
        rx.recv_timeout(Duration::from_secs(2)).unwrap();
        assert_eq!(inbox.check().unwrap_err().kind(), kind);
    }
}
#[test]
fn broken_writer_is_reported_and_will_not_accept_another_packet() {
    let (started, rx) = mpsc::channel();
    let (unblock, release) = mpsc::channel();
    let (dropped, end) = mpsc::channel();
    drop(unblock);
    let mut sender = Outbox::<u8>::start(
        Gate {
            started,
            release,
            dropped,
        },
        Context::default(),
    )
    .unwrap();
    let now = Instant::now();
    sender.send(1, now).unwrap();
    rx.recv_timeout(Duration::from_secs(1)).unwrap();
    end.recv_timeout(Duration::from_secs(1)).unwrap();
    assert!(sender.check(now).is_err());
    assert!(sender.send(2, now).is_err());
}
