//! Local place data from DeskBox / GeoNames. See assets/places/NOTICE.txt.
//! Normalize aliases independently from the Russian display name, then ask the
//! user to choose a place. Queries never leave the device in local mode.
use super::*;
use std::sync::LazyLock;
use windows::Devices::Geolocation::{GeolocationAccessStatus, Geolocator};
use windows_sys::Win32::Globalization::{NormalizationKD, NormalizeString};

#[derive(Deserialize)]
struct Legacy {
    en: String,
    zh: String,
    lat: f64,
    lon: f64,
    pinyin: String,
    admin1_zh: String,
    admin1_en: String,
    country_en: String,
}
struct Place {
    city: City,
    keys: Vec<String>,
    priority: u8,
}
fn normalize(name: &str) -> String {
    let raw = name.trim();
    if raw.is_ascii() {
        return raw
            .bytes()
            .filter(u8::is_ascii_alphanumeric)
            .map(|c| c.to_ascii_lowercase() as char)
            .collect();
    }
    let utf: Vec<_> = raw.encode_utf16().take(512).collect();
    let mut out = vec![0u16; utf.len() * 4 + 12];
    // SAFETY: both buffers are sized in UTF-16 code units and stay valid.
    let n = unsafe {
        NormalizeString(
            NormalizationKD,
            utf.as_ptr(),
            utf.len() as i32,
            out.as_mut_ptr(),
            out.len() as i32,
        )
    };
    let s = if n > 0 {
        String::from_utf16_lossy(&out[..n as usize])
    } else {
        raw.into()
    };
    s.to_lowercase()
        .chars()
        .filter(|c| c.is_alphanumeric())
        .collect()
}
fn load() -> Vec<Place> {
    let data: Vec<Legacy> =
        serde_json::from_str(include_str!("../../assets/places/cities.json")).unwrap_or_default();
    // GeoNames aliases follow the city table in order. A display name may
    // legitimately occur more than once, including in distant regions.
    let mut groups = data.into_iter();
    let mut result = vec![];
    for line in include_str!("../../assets/places/places.tsv").lines() {
        let mut a: Vec<_> = line.split('\t').collect();
        a.resize(16, "");
        let (country, region, lat, lon, pinyin, area) = if a[0] == "L" {
            let Some(base) = groups.next().filter(|r| r.en == a[2] && r.zh == a[1]) else {
                continue;
            };
            let region = if base.zh == base.admin1_zh.trim_end_matches('市') {
                String::new()
            } else {
                base.admin1_en
            };
            (
                base.country_en,
                region,
                base.lat,
                base.lon,
                base.pinyin,
                base.admin1_zh,
            )
        } else {
            let (Ok(lat), Ok(lon)) = (a[9].parse::<f64>(), a[10].parse::<f64>()) else {
                continue;
            };
            let country = if a[0] == "G" { a[13] } else { "Китай" };
            let region = if a[0] == "G" {
                String::new()
            } else if a[15].is_empty() {
                a[13].to_string()
            } else {
                format!("{}, {}", a[15], a[13])
            };
            (
                country.to_string(),
                region,
                lat,
                lon,
                a[11].into(),
                a[12].into(),
            )
        };
        let ru = a[7]
            .split('|')
            .find_map(|n| n.strip_prefix("ru="))
            .unwrap_or(a[2]);
        let country = match country.as_str() {
            "China" => "Китай",
            "Russia" => "Россия",
            "Germany" => "Германия",
            "Japan" => "Япония",
            "United States" => "США",
            "South Korea" => "Республика Корея",
            _ => &country,
        };
        let city = City {
            name: ru.into(),
            country: country.into(),
            admin1: region,
            latitude: lat,
            longitude: lon,
            alias: String::new(),
        };
        if !city.valid() {
            continue;
        }
        let mut keys = vec![];
        let mut add = |v: &str| {
            let k = normalize(v);
            if !k.is_empty() && !keys.contains(&k) {
                keys.push(k);
            }
        };
        for n in [a[1], a[2], a[6], &pinyin] {
            add(n);
        }
        for n in a[7]
            .split('|')
            .filter_map(|n| n.split_once('=').map(|(_, v)| v))
            .chain(a[8].split('|'))
        {
            add(n);
        }
        let cityname = a[1].trim_end_matches(['市', '县']);
        add(cityname);
        if a[4] == "CN" {
            add(&format!("{cityname}市"));
            for prefix in [area.as_str(), a[14]].into_iter().filter(|s| !s.is_empty()) {
                let prefix = prefix.trim_end_matches(['省', '市']);
                for term in [
                    format!("{prefix}{cityname}"),
                    format!("{cityname}{prefix}"),
                    format!("{prefix}市{cityname}"),
                    format!("{prefix}省{cityname}市"),
                ] {
                    add(&term);
                }
            }
        }
        result.push(Place {
            city,
            keys,
            priority: u8::from(a[0] == "D"),
        });
    }
    result
}
static INDEX: LazyLock<Vec<Place>> = LazyLock::new(load);
fn lookup(query: &str) -> Vec<City> {
    let q = normalize(query);
    if q.chars().count() < 2 {
        return vec![];
    }
    let mut matches: Vec<_> = INDEX
        .iter()
        .filter_map(|p| {
            let rank = p
                .keys
                .iter()
                .map(|key| {
                    if key == &q {
                        0
                    } else if key.starts_with(&q) {
                        2
                    } else {
                        9
                    }
                })
                .min()?;
            (rank < 9).then_some((rank + p.priority, &p.city))
        })
        .collect();
    matches.sort_by_key(|(score, _)| *score);
    let mut output: Vec<City> = vec![];
    for (_, city) in matches {
        if !output.iter().any(|c| c.same(city)) {
            output.push(city.clone());
        }
        if output.len() == 10 {
            break;
        }
    }
    output
}
fn location(lat: f64, lon: f64) -> Result<Reply> {
    let latitude = (lat * 100.).round() / 100.;
    let longitude = (lon * 100.).round() / 100.;
    let name = format!("Моё место · {latitude:.2}, {longitude:.2}");
    let c = City {
        name,
        latitude,
        longitude,
        country: String::new(),
        admin1: String::new(),
        alias: String::new(),
    };
    if !c.valid() {
        return Err("Недопустимые координаты.");
    }
    Ok(Reply::Cities(vec![c]))
}
impl Weather {
    pub(super) fn local_query(&mut self) {
        let input = self.query.trim().to_owned();
        let mut found = self
            .saved
            .iter()
            .map(|s| &s.city)
            .chain(self.others.iter().map(|s| &s.city))
            .filter(|c| normalize(&c.label()).contains(&normalize(&input)))
            .cloned()
            .collect::<Vec<_>>();
        self.request(move || {
            for c in lookup(&input) {
                if !found.iter().any(|old| old.same(&c)) {
                    found.push(c);
                }
            }
            if found.is_empty() {
                return Err("Город не найден в локальном справочнике. Доступен поиск в интернете.");
            }
            Ok(Reply::Cities(found))
        });
    }
    pub(super) fn locate(&mut self) {
        if crate::testing() || self.pending.is_some() {
            return;
        }
        let Ok(access) = Geolocator::RequestAccessAsync() else {
            self.error = Some("Геолокация Windows недоступна.");
            return;
        };
        self.request(move || {
            const ERR: &str = "Место не определено. Можно выбрать город вручную.";
            if access.join().ok() != Some(GeolocationAccessStatus::Allowed) {
                return Err("Windows не предоставила доступ к местоположению.");
            }
            let coords = Geolocator::new()
                .and_then(|g| g.GetGeopositionAsync())
                .and_then(|op| op.join())
                .and_then(|p| p.Coordinate())
                .map_err(|_| ERR)?;
            location(
                coords.Latitude().map_err(|_| ERR)?,
                coords.Longitude().map_err(|_| ERR)?,
            )
        });
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn all_indexed_places_are_available_and_native_aliases_resolve() {
        assert_eq!(
            INDEX.len(),
            include_str!("../../assets/places/places.tsv")
                .lines()
                .count()
        );
        for (q, expected) in [
            ("Москва", "Москва"),
            ("Moscow", "Москва"),
            ("武漢", "Ухань"),
            ("武汉市", "Ухань"),
            ("湖北武汉", "Ухань"),
            ("武汉，湖北", "Ухань"),
            ("ｗǔ ｈàｎ", "Ухань"),
            ("武汉市江夏区", "Jiangxia District"),
            ("München", "Мюнхен"),
            ("Munich", "Мюнхен"),
        ] {
            let found = lookup(q);
            assert_eq!(
                found.first().map(|c| c.name.as_str()),
                Some(expected),
                "{q}"
            );
        }
    }
    #[test]
    fn duplicate_names_and_location_never_autoselect_a_result() {
        let places = lookup("朝阳区");
        assert!(places.len() >= 2);
        assert_ne!(places[0].admin1, places[1].admin1);
        let Reply::Cities(found) = location(51.234567, -0.32109).unwrap() else {
            panic!()
        };
        assert_eq!(found[0].latitude, 51.23);
        assert_eq!(found[0].longitude, -0.32);
        assert!(location(f64::INFINITY, 0.).is_err());
        let mut weather = Weather::default();
        weather.locate();
        assert!(weather.pending.is_none());
    }
}
