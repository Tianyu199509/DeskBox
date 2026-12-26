//! Explicit HTTPS title lookup. The browser's cookies and browser history are never read.
use std::{
    collections::BTreeMap,
    sync::mpsc::{self, Receiver},
};
use url::Url;
type Result<T> = std::result::Result<T, &'static str>;
fn check(s: &str) -> Option<Url> {
    if s.len() > 2048 || s.chars().any(char::is_whitespace) || !s.starts_with("https://") {
        return None;
    }
    let u = Url::parse(s).ok()?;
    let host = u.domain()?.trim_end_matches('.');
    if u.port().is_some()
        || u.password().is_some()
        || !u.username().is_empty()
        || u.query().is_some()
        || u.fragment().is_some()
        || !host.contains('.')
        || ["local", "localhost", "internal", "deskbox.fun"]
            .iter()
            .any(|s| host == *s || host.ends_with(&format!(".{s}")))
    {
        None
    } else {
        Some(u)
    }
}
fn title(bytes: &[u8]) -> Result<String> {
    let text = String::from_utf8_lossy(bytes);
    let lower = text.to_ascii_lowercase();
    let tag = lower
        .match_indices("<title")
        .find(|(n, _)| {
            lower
                .as_bytes()
                .get(n + 6)
                .is_some_and(|b| b.is_ascii_whitespace() || *b == b'>')
        })
        .ok_or("Нет заголовка")?
        .0;
    let begin = tag + lower[tag..].find('>').ok_or("Нет заголовка")? + 1;
    let end = begin + lower[begin..].find("</title>").ok_or("Нет заголовка")?;
    let name = text[begin..end]
        .split_whitespace()
        .collect::<Vec<_>>()
        .join(" ");
    let name: String = name
        .chars()
        .filter(|ch| !ch.is_control() && !('\u{202a}'..='\u{202e}').contains(ch))
        .take(160)
        .collect();
    if name.is_empty() || name.contains('<') {
        return Err("Пустой заголовок");
    }
    Ok(name
        .replace("&quot;", "\"")
        .replace("&#39;", "'")
        .replace("&lt;", "<")
        .replace("&gt;", ">")
        .replace("&amp;", "&"))
}
#[derive(Default)]
pub(super) struct Titles {
    items: BTreeMap<String, String>,
    rx: Option<Receiver<(String, Result<String>)>>,
}
impl Titles {
    pub fn label(&self, url: Option<&str>) -> Option<&str> {
        self.items.get(url?).map(String::as_str)
    }
    pub fn poll(&mut self) {
        if let Some(rx) = &self.rx {
            match rx.try_recv() {
                Ok((url, value)) => {
                    self.rx = None;
                    if self.items.len() >= 128 {
                        self.items.pop_first();
                    }
                    self.items.insert(url, value.unwrap_or_else(String::from));
                }
                Err(mpsc::TryRecvError::Disconnected) => self.rx = None,
                _ => {}
            }
        }
    }
    pub fn button(&mut self, ui: &mut eframe::egui::Ui, text: &str) {
        let Some(u) = check(text) else { return };
        let name = u.host_str().unwrap().to_owned();
        if ui
            .add_enabled(
                self.rx.is_none() && !crate::testing(),
                eframe::egui::Button::new(format!("Запросить заголовок у {name}")),
            )
            .on_hover_text("Один HTTPS-запрос по этой ссылке. Без перехода на другие адреса.")
            .clicked()
        {
            let addr = text.to_owned();
            let (tx, rx) = mpsc::channel();
            self.rx = Some(rx);
            std::thread::spawn(move || {
                use windows::core::{HSTRING, PCWSTR};
                let domain = HSTRING::from(name);
                let response = crate::http::request(
                    PCWSTR(domain.as_ptr()),
                    443,
                    u.path(),
                    "GET",
                    "Range: bytes=0-262143\r\nAccept: text/html\r\n",
                    &[],
                    1024 * 1024,
                )
                .and_then(|data| title(&data));
                let _ = tx.send((addr, response));
            });
            ui.close();
        }
    }
    pub fn retain(&mut self, history: &[super::Entry]) {
        self.items
            .retain(|k, _| history.iter().any(|e| e.text() == Some(k)));
    }
}
#[test]
fn user_requested_only() {
    assert_eq!(
        title("<TITLE lang='ru'>  Новая   книга &amp; музыка </Title>".as_bytes()).unwrap(),
        "Новая книга & музыка"
    );
    assert!(title("<title>🐈".as_bytes()).is_err());
    assert!(check("https://example.org/info").is_some());
    for s in [
        "http://example.org",
        "https://api.deskbox.fun/path",
        "https://127.1/a",
        "https://user@example.org",
        "https://test.local",
        "https://example.net/?session=secret",
    ] {
        assert!(check(s).is_none())
    }
}
