//! Downgrade guard, following SettingsService.SaveToFileOnlyAsync,
//! WidgetLayoutStore.CanWrite and ResilientJsonStore.TryReadSchemaVersion
//! from DeskBox 1.6.5 (© 2026 Tianyu Zhu, GPL-3.0-only).
use serde::de::{Deserializer, IgnoredAny, MapAccess, Visitor};

// Glide's original flat layout has no marker. Keep writing that same shape.
// The DeskBox widget-layout import has an independent version range.
const CURRENT: u64 = 1;

#[derive(Default)]
struct Header {
    refusal: Option<String>,
}

impl<'de> Visitor<'de> for &mut Header {
    type Value = ();

    fn expecting(&self, out: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        out.write_str("объект раскладки Glide Rust")
    }

    fn visit_map<A: MapAccess<'de>>(self, mut map: A) -> Result<(), A::Error> {
        // Inspect only root keys, including escaped and repeated keys. Turning
        // the document into Value here would silently drop a previous marker.
        while let Some(key) = map.next_key::<String>()? {
            if !key.eq_ignore_ascii_case("schemaVersion") && !key.eq_ignore_ascii_case("version") {
                map.next_value::<IgnoredAny>()?;
                continue;
            }
            self.refusal = Some(match map.next_value::<u64>() {
                Ok(version) if version <= CURRENT => continue,
                Ok(version) => format!(
                    "Версия раскладки {version} новее поддерживаемой. Откройте её в новой версии Glide Rust. Файл оставлен без изменений"
                ),
                Err(_) => {
                    "Не удалось определить версию раскладки. Файл оставлен без изменений".to_owned()
                }
            });
            break;
        }
        Ok(())
    }
}

pub(super) fn check(raw: &[u8]) -> Result<(), String> {
    let mut header = Header::default();
    // The full decoder below remains responsible for ordinary JSON errors.
    // A seen future stamp takes priority even when the new payload is no
    // longer representable by our typed Layout.
    let _ =
        serde_json::Deserializer::from_slice(super::json_bytes(raw)).deserialize_map(&mut header);
    match header.refusal {
        Some(message) => Err(message),
        None => Ok(()),
    }
}
