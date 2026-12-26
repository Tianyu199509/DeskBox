//! Optional, read-only photo feeds. Resolve references only on the provider's
//! declared hosts. No redirects, user filenames, GPS, credentials or API keys.
use super::*;
use serde_json::Value;
use url::Url;
use windows::core::w;
const BING: &str = "www.bing.com";
const WIKI: &str = "commons.wikimedia.org";
const UPLOAD: &str = "upload.wikimedia.org";
const MAX: usize = 16 * 1024 * 1024;
pub(super) type PhotoResult<T> = Result<T, &'static str>;

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
pub(super) enum Provider {
    #[default]
    Local,
    Bing,
    Commons(u8),
}
pub(super) const THEMES: [&str; 8] = [
    "Фото дня",
    "Пейзажи",
    "Города",
    "Архитектура",
    "Животные",
    "Растения",
    "Космос",
    "Люди",
];
#[derive(Clone, Debug, PartialEq, Eq)]
pub(super) struct Entry {
    pub path: PathBuf,
    pub remote: String,
    pub title: String,
    pub credit: String,
    pub source: Option<String>,
    pub license: Option<String>,
}
impl Entry {
    pub fn local(path: PathBuf) -> Self {
        let title = path
            .file_name()
            .unwrap_or_default()
            .to_string_lossy()
            .into_owned();
        Self {
            path,
            remote: String::new(),
            title,
            credit: String::new(),
            source: None,
            license: None,
        }
    }
}
fn allowed(s: &str, hosts: &[&str]) -> Option<Url> {
    if s.len() > 4096 || s.contains(['\r', '\n', '\0', '\\']) {
        return None;
    }
    let u = Url::parse(s).ok()?;
    (u.scheme() == "https"
        && hosts.contains(&u.host_str()?)
        && u.port().is_none()
        && u.username().is_empty()
        && u.password().is_none()
        && u.fragment().is_none())
    .then_some(u)
}
fn get(u: &Url, limit: usize) -> PhotoResult<Vec<u8>> {
    let host = match u.host_str() {
        Some(BING) => w!("www.bing.com"),
        Some(WIKI) => w!("commons.wikimedia.org"),
        Some(UPLOAD) => w!("upload.wikimedia.org"),
        _ => return Err("Неподдерживаемый источник фотографии"),
    };
    crate::http::request(
        host,
        443,
        &u[url::Position::BeforePath..],
        "GET",
        "",
        &[],
        limit,
    )
}
pub(super) fn download(entry: &Entry) -> PhotoResult<Vec<u8>> {
    let url = allowed(&entry.remote, &[BING, UPLOAD]).ok_or("Некорректный адрес фотографии")?;
    if !matches!(
        (url.host_str(), url.path()),
        (Some(BING), "/th") | (Some(UPLOAD), _)
    ) {
        return Err("Неподдерживаемая ссылка источника");
    }
    get(&url, MAX)
}
fn text(t: &Value) -> String {
    let mut tag = false;
    let raw: String = t
        .as_str()
        .unwrap_or_default()
        .chars()
        .take(4000)
        .filter(|c| match c {
            '<' => {
                tag = true;
                false
            }
            '>' => {
                tag = false;
                false
            }
            _ => !tag && !c.is_control(),
        })
        .take(240)
        .collect();
    raw.replace("&amp;", "&")
        .replace("&#39;", "'")
        .replace("&quot;", "\"")
        .split_whitespace()
        .collect::<Vec<_>>()
        .join(" ")
}
fn bing(v: &Value) -> Vec<Entry> {
    let base = Url::parse("https://www.bing.com/").unwrap();
    let link = |v: &Value| {
        let s = v.as_str()?;
        if s.is_empty() {
            return None;
        }
        let u = base.join(s).ok()?;
        allowed(u.as_str(), &[BING]).map(String::from)
    };
    v["images"]
        .as_array()
        .into_iter()
        .flatten()
        .take(8)
        .filter_map(|i| {
            let remote = link(&i["url"])?;
            if !remote.starts_with("https://www.bing.com/th?") {
                return None;
            }
            Some(Entry {
                remote,
                path: PathBuf::new(),
                title: text(&i["title"]),
                credit: format!("Bing  ·  {}", text(&i["copyright"])),
                source: link(&i["copyrightlink"]),
                license: Some("https://www.microsoft.com/bing/bing-wallpaper".into()),
            })
        })
        .collect()
}
fn commons(v: &Value) -> Vec<Entry> {
    v["query"]["pages"]
        .as_array()
        .into_iter()
        .flatten()
        .take(24)
        .filter_map(|p| {
            let info = &p["imageinfo"][0];
            let metadata = &info["extmetadata"];
            let field = |key: &str| text(&metadata[key]["value"]);
            if !matches!(
                info["mime"].as_str()?,
                "image/jpeg" | "image/png" | "image/webp"
            ) {
                return None;
            }
            let u = allowed(
                info["thumburl"].as_str().or_else(|| info["url"].as_str())?,
                &[UPLOAD],
            )?;
            if !u.path().starts_with("/wikipedia/commons/") {
                return None;
            }
            let source = allowed(info["descriptionurl"].as_str()?, &[WIKI])?;
            let title = field("ObjectName");
            let mut artist = field("Artist");
            if artist.is_empty() {
                artist = field("Attribution")
            }
            let license = field("LicenseShortName");
            if artist.is_empty() || license.is_empty() {
                return None;
            }
            Some(Entry {
                remote: u.into(),
                path: PathBuf::new(),
                title: if title.is_empty() {
                    text(&p["title"]).trim_start_matches("File:").into()
                } else {
                    title
                },
                credit: format!("{artist}  ·  {license}  ·  Wikimedia Commons"),
                source: Some(source.into()),
                license: allowed(
                    &field("LicenseUrl"),
                    &["creativecommons.org", "www.gnu.org", WIKI],
                )
                .map(String::from),
            })
        })
        .collect()
}
pub(super) fn fetch(source: &Provider) -> PhotoResult<Vec<Entry>> {
    let url = match *source {
        Provider::Local => return Err("Выберите фотографии"),
        Provider::Bing => {
            Url::parse("https://www.bing.com/HPImageArchive.aspx?format=js&idx=0&n=8&mkt=ru-RU")
                .unwrap()
        }
        Provider::Commons(theme) => {
            let year = chrono::Utc::now().year();
            let category = match theme {
                1 => "Featured pictures of landscapes".into(),
                2 => "Quality images of cityscapes".into(),
                3 => "Featured pictures of architecture".into(),
                4 => "Wildlife photography".into(),
                5 => "Featured pictures of plants".into(),
                6 => "Featured pictures of astronomy".into(),
                7 => "Featured pictures of people".into(),
                _ => format!("Pictures of the day ({year})"),
            };
            let mut u = Url::parse("https://commons.wikimedia.org/w/api.php").unwrap();
            u.query_pairs_mut().extend_pairs([
                ("format", "json"),
                ("formatversion", "2"),
                ("action", "query"),
                ("generator", "categorymembers"),
                ("gcmtype", "file"),
                ("gcmnamespace", "6"),
                ("gcmtitle", &format!("Category:{category}")),
                ("gcmlimit", "24"),
                ("prop", "imageinfo"),
                ("iiprop", "url|size|mime|extmetadata"),
                (
                    "iiextmetadatafilter",
                    "ObjectName|Artist|Attribution|LicenseShortName|LicenseUrl",
                ),
                ("iiurlwidth", "1600"),
            ]);
            u
        }
    };
    let bytes = get(&url, 2 << 20)?;
    let v: Value =
        serde_json::from_slice(&bytes).map_err(|_| "Не удалось прочитать описание альбома")?;
    let entries = if *source == Provider::Bing {
        bing(&v)
    } else {
        commons(&v)
    };
    if entries.is_empty() {
        Err("Источник не вернул подходящих фотографий")
    } else {
        Ok(entries)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;
    #[test]
    fn feeds_keep_attribution_and_refuse_foreign_images_and_links() {
        let mut sample = json!({"query":{"pages":[{"title":"File:Forest.jpg","imageinfo":[{
            "mime":"image/jpeg","thumburl":"https://upload.wikimedia.org/wikipedia/commons/thumb/img.jpg",
            "descriptionurl":"https://commons.wikimedia.org/wiki/File:Forest.jpg",
            "extmetadata":{"Artist":{"value":"<a href=\"#\">Helen &amp; Martin</a>"},"LicenseShortName":{"value":"CC BY 4.0"},
                           "LicenseUrl":{"value":"https://creativecommons.org/licenses/by/4.0/"}}
        }]}]}});
        let parsed = commons(&sample);
        assert_eq!(parsed.len(), 1);
        assert_eq!(parsed[0].title, "Forest.jpg");
        assert_eq!(
            parsed[0].credit,
            "Helen & Martin  ·  CC BY 4.0  ·  Wikimedia Commons"
        );
        for url in [
            "http://upload.wikimedia.org/wikipedia/commons/x.jpg",
            "https://upload.wikimedia.org@127.0.0.1/wikipedia/commons/x.jpg",
            "file:///x.jpg",
            "https://upload.wikimedia.org:9090/wikipedia/commons/x.jpg",
        ] {
            sample["query"]["pages"][0]["imageinfo"][0]["thumburl"] = url.into();
            assert!(commons(&sample).is_empty());
        }
        let parsed = bing(
            &json!({"images":[{"title":"Фото","url":"/th?id=sample.jpg","copyright":"Автор","copyrightlink":"//example.com/path"},{"url":"//example.com/th?id=x"}]}),
        );
        assert_eq!(parsed.len(), 1);
        assert!(parsed[0].source.is_none());
        assert!(fetch(&Provider::Bing).is_err()); // offline test profile
    }
}
