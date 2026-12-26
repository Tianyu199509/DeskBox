//! Scoped WebDAV history. The directory is always derived from the typed
//! HTTPS target. Server-supplied hrefs never become request destinations.
//! Adapted from DeskBox 1.6.5 CloudBackupService and WebDavBackupTransport,
//! © 2026 Tianyu Zhu. GPL-3.0-only.
use crate::backup::{Restore, Scope, checked_url};
use chrono::{DateTime, NaiveDateTime};
use eframe::egui::{self, Ui};
use roxmltree::{Document, Node};
use std::collections::BTreeSet;
use std::sync::mpsc::{self, Receiver};
use url::Url;

type Result<T> = std::result::Result<T, String>;
const PRESETS: [usize; 5] = [3, 5, 7, 10, 14];
const INVALID: &str = "Не удалось проверить список копий WebDAV.";
const STALE: &str = "Состав или версия копий изменились. Обновите список.";
const XML:&[u8]=br#"<?xml version="1.0" encoding="utf-8"?><d:propfind xmlns:d="DAV:"><d:prop><d:resourcetype/><d:getlastmodified/><d:getcontentlength/><d:getetag/></d:prop></d:propfind>"#;
#[derive(Clone, Debug, Eq, PartialEq)]
struct Row {
    url: Url,
    etag: Option<String>,
    len: Option<u64>,
    modified: i64,
    created: NaiveDateTime,
}

pub(crate) fn strong(s: &str) -> bool {
    (3..=128).contains(&s.len())
        && s.starts_with('"')
        && s.ends_with('"')
        && s.as_bytes()[1..s.len() - 1]
            .iter()
            .all(|c| c.is_ascii_graphic() && !matches!(c, b'"' | b'\\'))
}

fn belongs(base: &Url, href: &str) -> Option<(Url, NaiveDateTime)> {
    let suffix = href.strip_suffix(".json")?;
    let stamp = suffix.get(suffix.len().checked_sub(15)?..)?;
    let dt = NaiveDateTime::parse_from_str(stamp, "%Y%m%d-%H%M%S").ok()?;
    if dt.format("%Y%m%d-%H%M%S").to_string() != stamp {
        return None;
    }
    let target = super::dated(base, stamp).ok()?;
    if href != target.as_str()
        && href != target.path()
        && href != target.path().rsplit('/').next()?
    {
        return None;
    }
    Some((target, dt))
}

fn tag<'a, 'b>(node: Node<'a, 'b>, key: &str) -> Option<Node<'a, 'b>> {
    let mut found = node.children().filter(|n| n.has_tag_name(("DAV:", key)));
    let field = found.next()?;
    found.next().is_none().then_some(field)
}
fn simple<'a, 'b>(node: Node<'a, 'b>) -> Option<&'a str> {
    let mut children = node.children();
    let first = children.next()?;
    if !first.is_text() || children.next().is_some() {
        return None;
    }
    first.text()
}
fn history(base: &Url, bytes: &[u8]) -> Result<Vec<Row>> {
    if bytes.len() > 4 * 1024 * 1024 || checked_url(base.as_str())? != *base {
        return Err(INVALID.into());
    }
    let xml = std::str::from_utf8(bytes).map_err(|_| INVALID)?;
    let doc = Document::parse_with_options(
        xml,
        roxmltree::ParsingOptions {
            nodes_limit: 80000,
            ..Default::default()
        },
    )
    .map_err(|_| INVALID)?;
    let root = doc.root_element();
    if !root.has_tag_name(("DAV:", "multistatus")) {
        return Err(INVALID.into());
    }
    let mut rows = Vec::new();
    let mut seen = BTreeSet::new();
    for (i, response) in root
        .children()
        .filter(|n| n.has_tag_name(("DAV:", "response")))
        .enumerate()
    {
        if i >= 4096 {
            return Err(INVALID.into());
        }
        let Some((url, created)) = tag(response, "href")
            .and_then(simple)
            .and_then(|v| belongs(base, v))
        else {
            continue;
        };
        if !seen.insert(url.as_str().to_owned()) {
            return Err(INVALID.into());
        }
        let mut props = response
            .children()
            .filter(|n| {
                n.has_tag_name(("DAV:", "propstat"))
                    && tag(*n, "status").and_then(simple).is_some_and(|s| {
                        matches!(
                            s.split_ascii_whitespace()
                                .take(2)
                                .collect::<Vec<_>>()
                                .as_slice(),
                            ["HTTP/1.1" | "HTTP/1.0" | "HTTP/2", "200"]
                        )
                    })
            })
            .filter_map(|s| tag(s, "prop"));
        let Some(prop) = props.next() else { continue };
        if props.next().is_some()
            || !tag(prop, "resourcetype").is_some_and(|n| !n.children().any(|c| c.is_element()))
        {
            continue;
        }
        let etag = tag(prop, "getetag")
            .and_then(simple)
            .filter(|v| strong(v))
            .map(str::to_owned);
        let len = tag(prop, "getcontentlength").and_then(|n| simple(n)?.parse::<u64>().ok());
        let modified = tag(prop, "getlastmodified")
            .and_then(|n| DateTime::parse_from_rfc2822(simple(n)?).ok())
            .map_or_else(|| created.and_utc().timestamp(), |d| d.timestamp());
        rows.push(Row {
            url,
            etag,
            len,
            modified,
            created,
        });
    }
    rows.sort_by_key(|r| std::cmp::Reverse((r.modified, r.created)));
    Ok(rows)
}

fn list(url: &Url, auth: &str) -> Result<Vec<Row>> {
    super::dated(url, "20000101-000000")?;
    let folder = url.join(".").map_err(|_| INVALID)?;
    let data = crate::backup::dav(
        &folder,
        "PROPFIND",
        &format!("{auth}Depth: 1\r\nContent-Type: application/xml; charset=utf-8\r\n"),
        XML,
    )?;
    history(url, &data)
}
fn excess(list: &[Row], keep: usize) -> &[Row] {
    if !PRESETS.contains(&keep)
        || list.len() <= keep
        || list.iter().any(|r| {
            r.etag.as_deref().is_none_or(|t| !strong(t))
                || !r.len.is_some_and(|n| (1..=24 * 1024 * 1024).contains(&n))
        })
    {
        return &[];
    }
    &list[keep..]
}
fn checked_version(base: &Url, row: &Row) -> Result<String> {
    if belongs(base, row.url.as_str()).is_none()
        || !row.len.is_some_and(|n| (1..=24 * 1024 * 1024).contains(&n))
    {
        return Err(STALE.into());
    }
    let tag = row.etag.as_deref().filter(|s| strong(s)).ok_or(STALE)?;
    Ok(format!("If-Match: {tag}\r\nCache-Control: no-cache\r\n"))
}
fn verify_copy(
    base: &Url,
    row: &Row,
    request: &mut impl FnMut(&Url, &str, &str) -> Result<Vec<u8>>,
) -> Result<String> {
    let headers = checked_version(base, row)?;
    let raw = request(&row.url, "GET", &headers)?;
    if Some(raw.len() as u64) != row.len {
        return Err(STALE.into());
    }
    let layout = crate::model::decode(&raw)?;
    let scope: Scope =
        serde_json::from_value(layout.extras["glideCloud"].clone()).map_err(|_| STALE)?;
    // The upload mask omits empty domains even when the user selected them.
    // Reconstruct selection from the actual shape, then require byte equality.
    let requested = Scope {
        tasks: layout.extras["tasks"].is_array(),
        notes: layout.extras["notes"].is_array(),
        widgets: layout.extras["studio"]["library"].is_array(),
        style: scope.style,
    };
    if scope == Scope::default() || requested.encode(&layout)? != raw {
        return Err("Формат изменён. Копия оставлена на месте.".into());
    }
    Restore::remote(layout)?;
    Ok(headers)
}
fn remove_one(
    base: &Url,
    row: &Row,
    mut request: impl FnMut(&Url, &str, &str) -> Result<Vec<u8>>,
) -> Result<()> {
    let headers = verify_copy(base, row, &mut request)?;
    request(&row.url, "DELETE", &headers)?;
    Ok(())
}

#[derive(Default)]
pub(crate) struct History {
    rows: Vec<Row>,
    limit: usize,
    page: usize,
    pending: Option<Job>,
    confirm: Option<Plan>,
    status: String,
}
use std::sync::{
    Arc,
    atomic::{AtomicBool, Ordering},
};
struct Job {
    rx: Receiver<Result<(Vec<Row>, String)>>,
    active: Arc<AtomicBool>,
}
impl Drop for Job {
    fn drop(&mut self) {
        self.active.store(false, Ordering::Release);
    }
}
fn check(active: &AtomicBool) -> Result<()> {
    active
        .load(Ordering::Acquire)
        .then_some(())
        .ok_or_else(|| "Операция отменена".to_owned())
}
#[derive(Clone)]
struct Plan {
    base: Url,
    login: String,
    original: Vec<Row>,
    keep: Option<usize>,
    targets: Vec<Row>,
}
impl Plan {
    fn confirmed(&self, base: &Url, login: &str, now: &[Row]) -> bool {
        if self.base != *base
            || self.login != login
            || now != self.original
            || self.targets.is_empty()
            || self.targets.len() > 20
            || self
                .targets
                .iter()
                .any(|r| checked_version(base, r).is_err())
        {
            return false;
        }
        match self.keep {
            Some(n) => {
                self.targets
                    == excess(now, n)
                        .iter()
                        .rev()
                        .take(20)
                        .cloned()
                        .collect::<Vec<_>>()
            }
            None => self.targets.len() == 1 && now.contains(&self.targets[0]),
        }
    }
}
fn run(
    base: Url,
    login: String,
    auth: String,
    plan: Option<Plan>,
    active: &AtomicBool,
) -> Result<(Vec<Row>, String)> {
    process(
        &base,
        &login,
        plan,
        active,
        || list(&base, &auth),
        |url, method, headers| crate::backup::dav(url, method, &format!("{auth}{headers}"), &[]),
    )
}

fn process(
    base: &Url,
    login: &str,
    plan: Option<Plan>,
    active: &AtomicBool,
    mut listing: impl FnMut() -> Result<Vec<Row>>,
    mut transport: impl FnMut(&Url, &str, &str) -> Result<Vec<u8>>,
) -> Result<(Vec<Row>, String)> {
    check(active)?;
    let rows = listing()?;
    let Some(plan) = plan else {
        return Ok((rows, "Список получен".to_owned()));
    };
    if !plan.confirmed(base, login, &rows) {
        return Err(STALE.to_owned());
    }
    let mut request = |url: &Url, method: &str, headers: &str| {
        check(active)?;
        transport(url, method, headers)
    };
    if let Some(n) = plan.keep {
        // A failed, corrupt or missing newer upload can never displace a backup.
        for row in &rows[..n] {
            verify_copy(base, row, &mut request)?;
        }
    }
    for (i, row) in plan.targets.iter().enumerate() {
        remove_one(base, row, &mut request)
            .map_err(|why| format!("Подтверждено удалений — {i}. Обновите список. {why}"))?;
    }
    check(active)?;
    let fresh = listing().map_err(
        |_| "Запросы выполнены. Не удалось повторно прочитать список. Обновите его вручную.",
    )?;
    if fresh
        .iter()
        .any(|r| plan.targets.iter().any(|t| t.url == r.url))
    {
        return Err("Сервер ещё показывает выбранные копии. Проверьте список позже.".to_owned());
    }
    Ok((
        fresh,
        format!("Удалено копий с сервера — {}", plan.targets.len()),
    ))
}

fn page_range(page: usize, len: usize) -> std::ops::Range<usize> {
    const PAGE: usize = 5;
    let start = page.min(len.saturating_sub(1) / PAGE) * PAGE;
    start..start.saturating_add(PAGE).min(len)
}
fn label(row: &Row) -> String {
    let total = row.len.map_or("Размер неизвестен".to_owned(), |size| {
        format!("{} КБ", size.div_ceil(1024))
    });
    format!(
        "{} UTC  ·  {total}",
        row.created.format("%d.%m.%Y %H:%M:%S")
    )
}
impl History {
    pub(crate) fn busy(&self) -> bool {
        self.pending.is_some()
    }
    pub(crate) fn confirming(&self) -> bool {
        self.confirm.is_some()
    }
    pub(crate) fn poll(&mut self) {
        let Some(job) = &self.pending else { return };
        let reply = match job.rx.try_recv() {
            Ok(reply) => reply,
            Err(mpsc::TryRecvError::Empty) => return,
            Err(_) => Err("Получение списка прервано.".into()),
        };
        self.pending = None;
        match reply {
            Ok((rows, summary)) => {
                self.status = format!("{summary}. Копий в этой серии — {}.", rows.len());
                self.rows = rows;
                self.page = 0;
            }
            Err(e) => {
                self.rows.clear();
                self.status = e;
            }
        }
    }
    fn begin(&mut self, raw: &str, login: &str, pass: &str, plan: Option<Plan>) {
        if crate::testing() || self.busy() {
            return;
        }
        let base = match checked_url(raw) {
            Ok(v) => v,
            Err(e) => {
                self.status = e;
                return;
            }
        };
        let login = login.to_owned();
        let auth = crate::backup::basic(&login, pass);
        let (tx, rx) = mpsc::channel();
        let active = Arc::new(AtomicBool::new(true));
        self.pending = Some(Job {
            rx,
            active: active.clone(),
        });
        self.confirm = None;
        self.status = if plan.is_some() {
            "Проверка выбранных версий…"
        } else {
            "Запрос списка копий…"
        }
        .to_owned();
        std::thread::spawn(move || {
            let _ = tx.send(run(base, login, auth, plan, &active));
        });
    }
    pub(crate) fn fixture(&mut self, base: &Url) {
        if !crate::testing() {
            return;
        }
        self.limit = 5;
        self.status = "В этой серии 7 копий".into();
        self.rows = (1..=7)
            .rev()
            .map(|n| {
                let stamp = format!("202612{n:02}-123000");
                let dt = NaiveDateTime::parse_from_str(&stamp, "%Y%m%d-%H%M%S").unwrap();
                Row {
                    url: super::dated(base, &stamp).unwrap(),
                    len: Some(8192 + n * 512),
                    etag: Some(format!("\"example{n}\"")),
                    created: dt,
                    modified: dt.and_utc().timestamp(),
                }
            })
            .collect()
    }
    pub(crate) fn ui(
        &mut self,
        ui: &mut Ui,
        raw: &str,
        login: &str,
        pass: &str,
        enabled: bool,
    ) -> Option<(Url, Option<String>)> {
        ui.separator();
        let mut download = None;
        ui.horizontal_wrapped(|ui| {
            ui.strong("Копии по расписанию");
            if ui
                .add_enabled(
                    enabled && !crate::testing() && !self.confirming(),
                    egui::Button::new("Обновить список"),
                )
                .clicked()
            {
                self.begin(raw, login, pass, None);
            }
            if self.busy() {
                ui.spinner();
            }
        });
        if !self.status.is_empty() {
            ui.label(&self.status);
        }
        if self.rows.is_empty() {
            ui.weak("В адресе укажите основное имя файла .json. В списке появятся копии с датой и временем из той же папки.");
            return None;
        }
        let base = checked_url(raw).ok()?;
        if self
            .rows
            .iter()
            .any(|r| belongs(&base, r.url.as_str()).is_none())
        {
            self.rows.clear();
            self.confirm = None;
            self.status = STALE.into();
            return None;
        }
        if let Some(plan) = &self.confirm {
            ui.strong(format!(
                "Удалить с сервера без возможности отмены — {}?",
                plan.targets.len()
            ));
            ui.label(format!("Серия — {base}"));
            for row in &plan.targets {
                ui.label(label(row));
            }
            ui.horizontal_wrapped(|ui| {
                if ui.button("Отмена").clicked() {
                    self.confirm = None;
                } else if ui
                    .add_enabled(
                        enabled && !crate::testing(),
                        egui::Button::new("Подтвердить удаление"),
                    )
                    .clicked()
                {
                    let plan = self.confirm.take();
                    self.begin(raw, login, pass, plan);
                }
            });
            return None;
        }
        let mut selection = None;
        let mut keep = None;
        ui.add_enabled_ui(enabled && !self.busy(),|ui|{
            let range=page_range(self.page,self.rows.len());
            if range.start>0 || range.end<self.rows.len(){
                ui.horizontal_wrapped(|ui|{
                    if ui.add_enabled(range.start>0,egui::Button::new("Новее")).clicked(){self.page=self.page.saturating_sub(1);}
                    ui.label(format!("{}–{} из {}",range.start+1,range.end,self.rows.len()));
                    if ui.add_enabled(range.end<self.rows.len(),egui::Button::new("Старее")).clicked(){self.page+=1;}
                });
            }
            for row in &self.rows[range]{
                ui.push_id(row.created,|ui|{
                    ui.horizontal_wrapped(|ui|{
                        ui.label(label(row)).on_hover_text(row.url.as_str());
                        if ui.add_enabled(!crate::testing(),egui::Button::new("Загрузить…")).clicked(){
                            download=Some((row.url.clone(),row.etag.clone()));
                        }
                        let allowed=!crate::testing() && checked_version(&base,row).is_ok();
                        if ui.add_enabled(allowed,egui::Button::new("Удалить…")).on_disabled_hover_text("Нужны размер и сильный ETag файла от сервера.").clicked(){
                            selection=Some(vec![row.clone()]);
                        }
                    })
                });
            }
            if !PRESETS.contains(&self.limit){self.limit=5;}
            ui.horizontal_wrapped(|ui|{
                ui.label("Оставить последних");
                for n in PRESETS{ui.selectable_value(&mut self.limit,n,n.to_string());}
                let stale=excess(&self.rows,self.limit);
                if ui.add_enabled(!stale.is_empty()&&!crate::testing(),egui::Button::new("Проверить лишние…")).clicked(){
                    keep=Some(self.limit);
                    selection=Some(stale.iter().rev().take(20).cloned().collect());
                }
            });
            ui.weak("Сначала новые по дате сервера. Удаление — только с подтверждением и проверкой версии файла, до 20 копий за раз.");
        });
        if let Some(targets) = selection {
            self.confirm = Some(Plan {
                base,
                login: login.to_string(),
                original: self.rows.clone(),
                targets,
                keep,
            });
        }
        download
    }
}

#[cfg(test)]
mod tests;
