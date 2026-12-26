//! Plain GET to the concrete, reviewed public HTTPS address. Resolve once,
//! connect to the checked address itself and verify TLS against its DNS name.
//! No redirect, account credentials, proxy fallback, cookies or interpolation.
use super::{
    Result, field, kind,
    mapping::{self, Data},
};
use schannel::{
    schannel_cred::{Builder as Credentials, Direction, Protocol},
    tls_stream::Builder as Tls,
};
use serde_json::Value;
use std::{
    io::{self, BufRead, BufReader, Read, Write},
    net::{IpAddr, TcpStream, ToSocketAddrs},
    time::{Duration, Instant},
};
use url::{Position, Url};

const MAX: usize = 1 << 20;
const HOST: &str = "Нужен публичный HTTPS-адрес без ключей доступа и подстановок.";
const FAILED: &str = "Не удалось прочитать ответ сервера.";
const SIZE: &str = "Ответ сервера превышает 1 МБ.";
const CONNECT: &str = "Сервер недоступен или не прошёл проверку TLS.";

fn public(ip: IpAddr) -> bool {
    match ip {
        IpAddr::V4(ip) => {
            let [a, b, c, _] = ip.octets();
            a > 0
                && a < 224
                && a != 10
                && a != 127
                && !ip.is_documentation()
                && !ip.is_private()
                && !ip.is_link_local()
                && !(a == 100 && (64..128).contains(&b))
                && !(a == 192 && ((b == 0 && c == 0) || (b == 88 && c == 99)))
                && !(a == 198 && (b == 18 || b == 19))
        }
        IpAddr::V6(ip) => {
            let [a, b, ..] = ip.segments();
            (0x2000..=0x3fff).contains(&a)
                && a != 0x2002
                && !(a == 0x2001 && (b <= 0x1ff || b == 0xdb8))
                && !(a == 0x3fff && b < 0x1000)
        }
    }
}
#[derive(Clone, Debug)]
pub(super) struct Address(Url);
impl Address {
    pub fn parse(spec: &Value) -> Result<Self> {
        let raw = field(spec, "url");
        if raw.is_empty()
            || raw.len() > 4096
            || raw
                .chars()
                .any(|c| c.is_control() || c.is_whitespace() || matches!(c, '\\' | '{' | '}'))
            || !spec["headers"].is_null()
                && !spec["headers"].as_object().is_some_and(|o| o.is_empty())
        {
            return Err(HOST.into());
        }
        let url = Url::parse(raw).map_err(|_| HOST)?;
        let domain = url.domain().ok_or(HOST)?;
        if url.scheme() != "https"
            || url.port().is_some()
            || url.fragment().is_some()
            || !url.username().is_empty()
            || url.password().is_some()
            || !domain.contains('.')
            || domain.len() > 253
            || domain.split('.').any(|x| {
                x.is_empty()
                    || x.len() > 63
                    || x.starts_with('-')
                    || x.ends_with('-')
                    || !x.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'-')
            })
            || [
                "localhost",
                "home",
                "home.arpa",
                "lan",
                "local",
                "internal",
                "test",
                "invalid",
                "onion",
                "deskbox.fun",
            ]
            .iter()
            .any(|name| domain == *name || domain.ends_with(&format!(".{name}")))
            || url.query_pairs().any(|(key, _)| {
                let key = key.to_ascii_lowercase();
                key == "key"
                    || [
                        "secret",
                        "password",
                        "authorization",
                        "token",
                        "api_key",
                        "apikey",
                        "signature",
                        "credential",
                    ]
                    .iter()
                    .any(|k| key.contains(k))
            })
        {
            return Err(HOST.into());
        }
        Ok(Self(url))
    }
    pub fn display(&self) -> &str {
        self.0.as_str()
    }
    fn fetch(&self) -> Result<String> {
        if crate::testing() {
            return Err("Сеть отключена в тестовом режиме".into());
        }
        let name = self.0.domain().ok_or(HOST)?;
        let peers: Vec<_> = (name, 443)
            .to_socket_addrs()
            .map_err(|_| CONNECT)?
            .take(32)
            .collect();
        if peers.is_empty() || peers.iter().any(|p| !public(p.ip())) {
            return Err(HOST.into());
        }
        let started = Instant::now();
        let socket = peers
            .iter()
            .take(4)
            .find_map(|addr| TcpStream::connect_timeout(addr, Duration::from_secs(4)).ok())
            .ok_or(CONNECT)?;
        socket
            .set_read_timeout(Some(Duration::from_secs(10)))
            .map_err(|_| CONNECT)?;
        socket
            .set_write_timeout(Some(Duration::from_secs(6)))
            .map_err(|_| CONNECT)?;
        let credentials = Credentials::new()
            .enabled_protocols(&[Protocol::Tls12, Protocol::Tls13])
            .acquire(Direction::Outbound)
            .map_err(|_| CONNECT)?;
        let mut stream = Tls::new()
            .domain(name)
            .connect(credentials, socket)
            .map_err(|_| CONNECT)?;
        let path = &self.0[Position::BeforePath..];
        write!(stream,"GET {path} HTTP/1.1\r\nHost: {name}\r\nUser-Agent: GlideRust/0.4\r\nAccept: application/json, application/rss+xml, application/atom+xml, application/xml, text/xml\r\nAccept-Encoding: identity\r\nConnection: close\r\n\r\n").map_err(|_|FAILED)?;
        stream.flush().map_err(|_| FAILED)?;
        read_response(Timed { stream, started })
    }
    pub fn read(&self, spec: &Value) -> Result<Data> {
        let text = self.fetch()?;
        if kind(spec) == "rss" {
            super::feed::parse(spec, &self.0, &text)
        } else {
            mapping::project(spec, &text)
        }
    }
}
struct Timed<R> {
    stream: R,
    started: Instant,
}
impl<R: Read> Read for Timed<R> {
    fn read(&mut self, buf: &mut [u8]) -> io::Result<usize> {
        if self.started.elapsed() > Duration::from_secs(35) {
            return Err(io::ErrorKind::TimedOut.into());
        }
        self.stream.read(buf)
    }
}

fn line(r: &mut impl BufRead, max: usize) -> Result<Vec<u8>> {
    let mut buf = Vec::new();
    r.take(max as u64 + 1)
        .read_until(b'\n', &mut buf)
        .map_err(|_| FAILED)?;
    if buf.len() > max || !buf.ends_with(b"\r\n") {
        return Err(FAILED.into());
    }
    Ok(buf)
}
fn append(reader: &mut impl Read, body: &mut Vec<u8>, n: usize) -> Result<()> {
    if n > MAX - body.len() {
        return Err(SIZE.into());
    }
    let start = body.len();
    body.resize(start + n, 0);
    reader
        .read_exact(&mut body[start..])
        .map_err(|_| FAILED.to_string())
}
pub(super) fn read_response(r: impl Read) -> Result<String> {
    let mut r = BufReader::new(r);
    let mut head = Vec::new();
    loop {
        let s = line(&mut r, 32768 - head.len())?;
        head.extend(&s);
        if s == b"\r\n" {
            break;
        }
    }
    let mut headers = [httparse::EMPTY_HEADER; 96];
    let mut response = httparse::Response::new(&mut headers);
    if !response.parse(&head).is_ok_and(|v| v.is_complete()) {
        return Err(FAILED.into());
    }
    match response.code {
        Some(200) => (),
        Some(300..=399) => return Err("Укажите конечный адрес. Перенаправления отключены.".into()),
        Some(429) => return Err("Сервер ограничил частоту запросов.".into()),
        _ => return Err(FAILED.into()),
    }
    let mut size = None;
    let mut chunked = false;
    for h in response.headers.iter() {
        if h.name.eq_ignore_ascii_case("content-length") {
            if size.is_some() {
                return Err(FAILED.into());
            }
            let n = std::str::from_utf8(h.value)
                .map_err(|_| FAILED)?
                .trim()
                .parse::<usize>()
                .map_err(|_| FAILED)?;
            size = Some(n);
        } else if h.name.eq_ignore_ascii_case("transfer-encoding") {
            if chunked || !h.value.eq_ignore_ascii_case(b"chunked") {
                return Err(FAILED.into());
            }
            chunked = true;
        } else if h.name.eq_ignore_ascii_case("content-encoding")
            && !h.value.eq_ignore_ascii_case(b"identity")
        {
            return Err("Сервер прислал неподдерживаемое сжатие.".into());
        }
    }
    let mut body = Vec::new();
    match (chunked, size) {
        (true, Some(_)) => return Err(FAILED.into()),
        (true, None) => {
            let mut chunks = 0;
            loop {
                let s = line(&mut r, 512)?;
                let Ok(httparse::Status::Complete((used, n))) = httparse::parse_chunk_size(&s)
                else {
                    return Err(FAILED.into());
                };
                if used != s.len() || chunks > 16_384 {
                    return Err(FAILED.into());
                }
                if n == 0 {
                    let mut left = 8192;
                    loop {
                        let footer = line(&mut r, left)?;
                        left -= footer.len();
                        if footer == b"\r\n" {
                            break;
                        }
                    }
                    break;
                }
                append(&mut r, &mut body, n.try_into().map_err(|_| SIZE)?)?;
                if line(&mut r, 2)? != b"\r\n" {
                    return Err(FAILED.into());
                }
                chunks += 1;
            }
        }
        (false, Some(n)) => append(&mut r, &mut body, n)?,
        (false, None) => {
            r.take(MAX as u64 + 1)
                .read_to_end(&mut body)
                .map_err(|_| FAILED)?;
            if body.len() > MAX {
                return Err(SIZE.into());
            }
        }
    }
    let text = String::from_utf8(body).map_err(|_| "Ожидается ответ в UTF-8")?;
    Ok(text.trim_start_matches('\u{feff}').to_string())
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;
    #[test]
    fn url_and_resolution_are_separate_checks() {
        let spec = json!({"url":"https://news.example.org/feed.xml?format=xml"});
        let ok = Address::parse(&spec).unwrap();
        assert!(ok.fetch().unwrap_err().contains("отключена"));
        for url in [
            "file:///doc",
            "http://example.org/a",
            "https://127.0.0.1/a",
            "https://user@example.org/a",
            "https://a.local/x",
            "https://a.deskbox.fun/feeds",
            "https://a.test./feed",
            "https://a.example.org/?access_token=x",
            "https://a.example.org/a{state.name}",
            "https://example.org:4430/x",
        ] {
            assert!(Address::parse(&json!({"url":url})).is_err(), "{url}");
        }
        for ip in [
            "192.168.1.1",
            "127.0.0.1",
            "10.40.0.5",
            "100.68.1.1",
            "169.254.1.1",
            "0.0.0.0",
            "::1",
            "::ffff:127.0.0.1",
            "fd00::2",
            "fe80::1",
            "2001:db8::1",
            "2002:c0a8:101::",
        ] {
            assert!(!public(ip.parse().unwrap()), "{ip}");
        }
        assert!(public("8.8.8.8".parse().unwrap()));
        assert!(public("2606:4700::1".parse().unwrap()));
    }
    #[test]
    fn bounded_frames_detect_partial_ambiguous_and_redirect_responses() {
        let good = "HTTP/1.1 200 OK\r\n";
        let parse = |s: &str| read_response(format!("{good}{s}").as_bytes());
        assert_eq!(parse("Content-Length: 2\r\n\r\n{}").unwrap(), "{}");
        assert_eq!(
            parse("Transfer-Encoding: chunked\r\n\r\n2\r\n[]\r\n0\r\n\r\n").unwrap(),
            "[]"
        );
        for bad in [
            "Content-Length: 9\r\n\r\n{}",
            "Content-Length: 2\r\nContent-Length: 2\r\n\r\n{}",
            "Transfer-Encoding: chunked\r\nContent-Length: 2\r\n\r\n{}",
            "Transfer-Encoding: chunked\r\n\r\n8\r\nshort",
            "Transfer-Encoding: chunked\r\n\r\n7fffffff\r\n",
            "Content-Length: 1048577\r\n\r\n",
            "Content-Encoding: gzip\r\n\r\nbad",
        ] {
            assert!(parse(bad).is_err(), "{bad}");
        }
        assert!(
            read_response(&b"HTTP/1.1 301 Redirect\r\nLocation: https://example.org/\r\n\r\n"[..])
                .is_err()
        );
    }
}
