//! Host work begins only after a separate review of a concrete, immutable request.
use super::{Env, Result, Runtime, Value, field, text};
use crate::studio::inputs::checked_url;
use std::{
    io::Write,
    path::Path,
    sync::{Arc, mpsc},
    time::{Duration, Instant},
};

#[derive(Clone)]
pub(super) enum Desktop {
    Link(String),
    Search,
    Capture,
    Power,
    Export(String, Arc<Vec<Value>>),
}
#[derive(Clone)]
pub(super) struct Wake {
    _hold: Arc<mpsc::Sender<()>>,
    since: Instant,
}
impl Wake {
    pub(super) fn valid(&self) -> bool {
        self.since.elapsed() < Duration::from_secs(7200)
    }
    fn start() -> Result<Self> {
        use windows_sys::Win32::System::Power::{
            ES_CONTINUOUS, ES_SYSTEM_REQUIRED, SetThreadExecutionState,
        };
        let (hold, drop_wait) = mpsc::channel::<()>();
        let (tx, rx) = mpsc::channel();
        std::thread::Builder::new()
            .name("glide-wake".into())
            .spawn(move || {
                // SAFETY: the request affects only this worker and ends on its exit.
                let ok =
                    unsafe { SetThreadExecutionState(ES_CONTINUOUS | ES_SYSTEM_REQUIRED) } != 0;
                let _ = tx.send(ok);
                if ok {
                    let _ = drop_wait.recv_timeout(Duration::from_secs(7200));
                    // SAFETY: clear the per-thread execution requirement.
                    unsafe {
                        SetThreadExecutionState(ES_CONTINUOUS);
                    }
                }
            })
            .map_err(|_| "Не удалось создать запрос питания")?;
        if rx.recv_timeout(Duration::from_secs(1)) != Ok(true) {
            return Err("Windows отклонила запрос питания".into());
        }
        Ok(Self {
            _hold: Arc::new(hold),
            since: Instant::now(),
        })
    }
}
pub(super) fn supported(k: &str) -> bool {
    matches!(
        k,
        "system.control"
            | "url.open"
            | "launcher.open"
            | "deskbox.search"
            | "collection.exportMarkdown"
            | "collection.exportmarkdown"
    )
}
impl Desktop {
    pub(super) fn parse(run: &Runtime, env: &Env<'_>, a: &Value) -> Result<Self> {
        let read = |k: &str| text(&run.resolve(env, &a[k]));
        match field(a, "type") {
            "deskbox.search" => Ok(Self::Search),
            "system.control" if read("targetId") == "power.keepAwakeToggle" => Ok(Self::Power),
            "url.open" => Ok(Self::Link(checked_url(&read("url"))?)),
            "launcher.open" => match read("targetId").as_str() {
                "ms-screenclip:" => Ok(Self::Capture),
                other => Ok(Self::Link(checked_url(other)?)),
            },
            "collection.exportMarkdown" | "collection.exportmarkdown" => {
                let key = field(a, "collection");
                if !env.doc["collections"][key].is_object() {
                    return Err("Нужна объявленная коллекция".into());
                }
                let values = run
                    .rows
                    .get(key)
                    .filter(|v| !v.is_empty())
                    .ok_or("Нет записей для экспорта")?;
                let name = read("title");
                Ok(Self::Export(
                    if name.is_empty() { key.into() } else { name },
                    Arc::new(values.clone()),
                ))
            }
            _ => Err("Эта команда Windows не поддерживается".into()),
        }
    }
    pub(super) fn question(&self, awake: bool) -> String {
        match self {
            Self::Search => "Открыть поиск Glide?".into(),
            Self::Capture => "Открыть «Ножницы» Windows для выбора области?".into(),
            Self::Power => if awake {
                "Вернуть обычный режим сна?"
            } else {
                "Не давать компьютеру уснуть до двух часов или закрытия виджета?"
            }
            .into(),
            Self::Export(title, rows) => format!(
                "Сохранить «{title}» как Markdown? Всего записей · {}",
                rows.len()
            ),
            Self::Link(s) => format!("Открыть в браузере?\n{s}"),
        }
    }
    pub(super) fn accept(
        self,
        search: &mut bool,
        wake: &mut Option<Wake>,
        ctx: &eframe::egui::Context,
    ) -> Result<&'static str> {
        match self {
            Self::Search => {
                *search = true;
                Ok("Открыт поиск.")
            }
            Self::Power => {
                if wake.take().is_some() {
                    Ok("Обычный режим сна восстановлен.")
                } else {
                    *wake = Some(Wake::start()?);
                    Ok("Сон отложен на срок до двух часов.")
                }
            }
            Self::Link(url) => {
                ctx.open_url(eframe::egui::OpenUrl::new_tab(url));
                Ok("Ссылка передана браузеру.")
            }
            Self::Capture => {
                crate::shell::open(Path::new("ms-screenclip:"))?;
                Ok("Открыты «Ножницы».")
            }
            Self::Export(title, rows) => {
                let Some(path) = rfd::FileDialog::new()
                    .set_file_name("records.md")
                    .add_filter("Markdown", &["md"])
                    .save_file()
                else {
                    return Ok("Сохранение отменено.");
                };
                if !path
                    .extension()
                    .is_some_and(|ext| ext.eq_ignore_ascii_case("md"))
                {
                    return Err("Выберите имя с расширением .md".into());
                }
                let mut file = std::fs::File::create_new(path)
                    .map_err(|_| "Не удалось создать файл. Выберите новое имя.")?;
                let body = markdown(&title, &rows);
                file.write_all(body.as_bytes())
                    .and_then(|_| file.sync_all())
                    .map_err(|_| "Не удалось записать все данные.")?;
                Ok("Список сохранён.")
            }
        }
    }
}
fn markdown(title: &str, rows: &[Value]) -> String {
    let esc = |s: &str| {
        s.replace('&', "&amp;")
            .replace('<', "&lt;")
            .replace('>', "&gt;")
            .replace('\\', "\\\\")
            .replace('[', "\\[")
            .replace(']', "\\]")
            .replace(['\r', '\n'], " ")
    };
    let mut out = format!("# {}\n", esc(title));
    for (i, v) in rows.iter().enumerate() {
        let Some(fields) = v.as_object() else {
            continue;
        };
        out.push_str(&format!("\n## {}\n\n", i + 1));
        for (key, cell) in fields {
            let val = if cell.is_array() || cell.is_object() {
                cell.to_string()
            } else {
                text(cell)
            };
            out.push_str(&format!("- **{}** · {}\n", esc(key), esc(&val)));
        }
    }
    out
}
