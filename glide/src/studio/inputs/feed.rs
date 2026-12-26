//! RSS 2.0/RDF and Atom share one read-only row contract. Parse XML without
//! DTD, scripts, embedded media downloads or nested document loading.
use super::{
    Result,
    mapping::{Data, max_items},
    target,
};
use chrono::{DateTime, Local};
use roxmltree::{Document, Node, ParsingOptions};
use serde_json::{Value, json};
use sha2::{Digest, Sha256};
use std::collections::HashSet;
use url::Url;

fn tag(n: Node<'_, '_>, s: &str) -> bool {
    n.is_element() && n.tag_name().name().eq_ignore_ascii_case(s)
}
fn plain(s: &str, limit: usize) -> String {
    let mut inside = false;
    let mut prev = false;
    let mut v = String::new();
    for c in s.chars().take(limit * 5) {
        match c {
            '<' => inside = true,
            '>' => {
                inside = false;
                prev = true;
            }
            _ if inside => (),
            _ if c.is_control() || c.is_whitespace() => prev = true,
            _ => {
                if prev && !v.is_empty() {
                    v.push(' ')
                }
                prev = false;
                v.push(c);
            }
        }
    }
    v.replace("&nbsp;", " ")
        .replace("&lt;", "<")
        .replace("&gt;", ">")
        .replace("&quot;", "\"")
        .replace("&#39;", "'")
        .replace("&amp;", "&")
        .chars()
        .take(limit)
        .collect()
}
fn value(node: Node<'_, '_>, names: &[&str], limit: usize) -> String {
    for name in names {
        if let Some(child) = node.children().find(|c| tag(*c, name)) {
            let mut s = String::new();
            for part in child
                .descendants()
                .filter(|n| n.is_text())
                .filter_map(|n| n.text())
            {
                if s.len() > limit * 6 {
                    break;
                }
                if !s.is_empty() {
                    s.push(' ')
                }
                s.extend(part.chars().take(limit * 5));
            }
            if s.trim().is_empty() {
                s.push_str(child.attribute("term").unwrap_or(""))
            }
            let rendered = plain(&s, limit);
            if !rendered.is_empty() {
                return rendered;
            }
        }
    }
    String::new()
}
fn address(entry: Node<'_, '_>, url: &Url) -> String {
    entry
        .children()
        .filter(|n| tag(*n, "link") && n.attribute("rel").is_none_or(|rel| rel == "alternate"))
        .filter_map(|n| n.attribute("href").or_else(|| n.text()))
        .filter_map(|s| url.join(s.trim()).ok())
        .find(|v| {
            v.scheme() == "https"
                && v.host_str().is_some()
                && v.username().is_empty()
                && v.password().is_none()
                && v.as_str().len() <= 4096
        })
        .map_or_else(String::new, Into::into)
}
fn date(s: String) -> String {
    DateTime::parse_from_rfc3339(&s)
        .or_else(|_| DateTime::parse_from_rfc2822(&s))
        .map(|t| t.with_timezone(&Local).format("%d.%m.%Y %H:%M").to_string())
        .unwrap_or(s)
}
pub(super) fn parse(spec: &Value, base: &Url, body: &str) -> Result<Data> {
    let doc = Document::parse_with_options(
        body,
        ParsingOptions {
            allow_dtd: false,
            nodes_limit: 50_000,
            ..Default::default()
        },
    )
    .map_err(|_| "Ошибка XML в ленте")?;
    let root = doc.root_element();
    if !["feed", "rss", "rdf"].iter().any(|name| tag(root, name)) {
        return Err("Нужна лента RSS или Atom".into());
    }
    let mut ids = HashSet::new();
    let mut rows = Vec::new();
    for item in root
        .descendants()
        .filter(|n| tag(*n, "entry") || tag(*n, "item"))
        .take(2048)
    {
        let title = value(item, &["title"], 512);
        let summary = value(
            item,
            &["summary", "description", "content", "encoded"],
            2048,
        );
        if title.is_empty() && summary.is_empty() {
            continue;
        }
        let link = address(item, base);
        let author = item
            .children()
            .find(|n| tag(*n, "author"))
            .map(|n| value(n, &["name"], 180))
            .filter(|s| !s.is_empty())
            .unwrap_or_else(|| value(item, &["creator", "author"], 180));
        let published = date(value(
            item,
            &["published", "pubDate", "date", "updated"],
            80,
        ));
        let title = if title.is_empty() { &summary } else { &title };
        let guid = value(item, &["guid", "id"], 512);
        let seed = if guid.is_empty() {
            if link.is_empty() { title } else { &link }
        } else {
            &guid
        };
        let hash = format!("{:x}", Sha256::digest(seed.as_bytes()));
        let id = &hash[..12];
        if !ids.insert(id.to_string()) {
            continue;
        }
        let subtitle = if summary.is_empty() {
            &published
        } else {
            &summary
        };
        rows.push(json!({"id":id,"title":title,"text":title,"link":link,"url":link,"author":author,
            "summary":summary,"subtitle":subtitle,"publishedAt":published,"category":value(item,&["category"],100)}));
        if rows.len() >= max_items(spec).min(100) {
            break;
        }
    }
    Data {
        state: Default::default(),
        collection: Some((target(spec).unwrap_or("items").to_string(), rows)),
    }
    .bounded()
}

#[cfg(test)]
mod tests {
    use super::*;
    fn rows(xml: &str) -> Vec<Value> {
        parse(
            &json!({"type":"rss"}),
            &Url::parse("https://news.example.org/posts/").unwrap(),
            xml,
        )
        .unwrap()
        .collection
        .unwrap()
        .1
    }
    #[test]
    fn rss_atom_namespaces_encoding_duplicate_entries_and_relative_links() {
        let rss = r#"<rss><channel><item><title>Ветер &amp; море</title><guid>1</guid>
        <description><![CDATA[<p>Одна&nbsp;строка.</p>]]></description><link>/post</link>
        </item><item><guid>1</guid><title>Повтор</title></item></channel></rss>"#;
        let a = rows(rss);
        assert_eq!(a.len(), 1);
        assert_eq!(a[0]["summary"], "Одна строка.");
        assert_eq!(a[0]["url"], "https://news.example.org/post");
        assert_eq!(a[0]["title"], "Ветер & море");
        let atom = r#"<feed xmlns="http://www.w3.org/2005/Atom"><entry><title>Новость</title><author><name>Анна</name><uri>hidden</uri></author>
            <link href="item"/><category term="Погода"/></entry><entry><title>Другой</title><link href="file:///private"/></entry></feed>"#;
        let b = rows(atom);
        assert_eq!(b[0]["author"], "Анна");
        assert_eq!(b[0]["link"], "https://news.example.org/posts/item");
        assert_eq!(b[0]["category"], "Погода");
        assert_eq!(b[1]["link"], "");
    }
    #[test]
    fn no_dtd_entities_or_html() {
        for bad in [
            "<html/>",
            "<rss>",
            "<!DOCTYPE rss [<!ENTITY x 'Hello'>]><rss><item><title>&x;</title></item></rss>",
        ] {
            assert!(
                parse(
                    &Value::Null,
                    &Url::parse("https://news.example.org/feed").unwrap(),
                    bad
                )
                .is_err()
            );
        }
    }
}
