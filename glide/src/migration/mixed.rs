//! Additive DeskBox 1.6.5 import. A preview owns only converted, inert data.
//! © 2026 Tianyu Zhu, GPL-3.0-only. See LICENSING.md.
use super::*;
use crate::{
    files::operations::valid_name,
    model::{Panel, Sort, Tab},
    widgets::{Key, Pin, Tool},
};
use std::collections::HashMap;

#[path = "mixed_stores.rs"]
mod stores;
use stores::Source;

const MAX_INSTANCES: usize = 24;
const KINDS: &[&str] = &[
    "File",
    "QuickCapture",
    "Weather",
    "Todo",
    "Tags",
    "Music",
    "SystemMonitor",
    "Search",
    "Productivity",
    "Glance",
    "Custom",
    "Clipboard",
];

// Missing fields use the first source enum value. Never coerce a future
// enum to File, even when the object also contains a mappedFolderPath.
fn variant<'a>(value: &Value, names: &[&'a str]) -> Option<&'a str> {
    let index = match value {
        Value::Null => 0,
        Value::String(s) => {
            let s = s.trim();
            s.parse::<usize>()
                .ok()
                .or_else(|| names.iter().position(|name| name.eq_ignore_ascii_case(s)))?
        }
        _ => usize::try_from(value.as_u64()?).ok()?,
    };
    names.get(index).copied()
}
fn clean(name: &str) -> String {
    name.chars()
        .filter(|c| {
            !c.is_control() && !matches!(*c, '\u{2028}'..='\u{202e}'|'\u{2066}'..='\u{2069}')
        })
        .take(52)
        .collect::<String>()
        .trim()
        .to_owned()
}
fn label(w: &Value) -> String {
    let title = clean(text(w, "name"));
    if !title.is_empty() && !title.eq_ignore_ascii_case("DeskBox") {
        return title;
    }
    match variant(&w["widgetKind"], KINDS) {
        Some("Todo") => "Задачи",
        Some("QuickCapture") => "Заметки",
        Some("Glance") => "Сегодня",
        Some("Weather") => "Погода",
        Some("Search") => "Поиск",
        Some("Clipboard") => "Буфер обмена",
        Some("Custom") => "Свой виджет",
        Some("File") if w.get("memberIds").is_some() => "Без имени",
        Some("File") => "Папка",
        _ => "Без имени",
    }
    .to_owned()
}
fn rows<'a>(owner: &'a Value, field: &str) -> Result<&'a [Value], String> {
    match owner.get(field) {
        None | Some(Value::Null) => Ok(&[]),
        Some(Value::Array(list)) => Ok(list),
        _ => Err(format!("Неверный список {field}")),
    }
}

#[derive(Default)]
struct Report {
    context: String,
    added: Vec<String>,
    skipped: Vec<String>,
    tasks: usize,
    order_bytes: usize,
}
impl Report {
    fn skip(&mut self, why: impl AsRef<str>) {
        self.skipped
            .push(format!("{} — {}", self.context, why.as_ref()));
    }
    fn add(&mut self, what: impl AsRef<str>) {
        self.added
            .push(format!("{} — {}", self.context, what.as_ref()));
    }
    fn render(self, d: &Delta) -> String {
        let mut info = format!(
            "Будет добавлено\nПанели — {}, папки — {}, отдельные окна — {}, закрепления — {}, смешанные группы — {}, задачи — {}, заметки — {}.\n",
            d.panels.len(),
            d.tabs(),
            d.instances.len(),
            d.pins.len(),
            d.groups.len(),
            self.tasks,
            d.notes.len()
        );
        info.push_str(&self.added.join("\n"));
        info.push_str("\n\nПропуски и ограничения\n");
        if !self.skipped.is_empty() {
            info.push_str(&self.skipped.join("\n"));
            info.push('\n');
        }
        info.push_str("Существующие окна и записи сохранятся. При повторе создаются новые окна. Проверьте указанные папки перед подключением.\nПереносятся только указанные в раскладке журналы. Вложения, буфер обмена, недавние записи, внешние связи, мониторинг, команды, разрешения, фоновые изображения и сетевые источники исключены. Стили панелей и привязки экранов остаются местными.");
        info
    }
}

#[derive(Default)]
struct Delta {
    panels: Vec<Panel>,
    instances: Vec<Value>,
    pins: Vec<Pin>,
    groups: Vec<Value>,
    notes: Vec<Value>,
    note_counts: Vec<usize>,
}
impl Delta {
    fn tabs(&self) -> usize {
        self.panels.iter().map(|p| p.tabs.len()).sum()
    }
    fn nonempty(&self) -> bool {
        !(self.panels.is_empty()
            && self.instances.is_empty()
            && self.pins.is_empty()
            && self.notes.is_empty())
    }
}
pub(crate) struct Preview {
    pub report: String,
    pub can_apply: bool,
    delta: Delta,
}

fn note_identity(v: &Value) -> String {
    let body = v
        .as_str()
        .unwrap_or_else(|| text(v, "body"))
        .replace("\r\n", "\n");
    json!([
        body,
        v["archived"] == true,
        v["pinned"] == true,
        text(v, "appearance"),
        v["pin_order"]
    ])
    .to_string()
}
fn note_counts(local: &[Value]) -> HashMap<String, usize> {
    let mut counts = HashMap::<String, usize>::new();
    for item in local {
        *counts.entry(note_identity(item)).or_default() += 1;
    }
    counts
}
fn pending_counts(local: &[Value], pending: &[Value]) -> Vec<usize> {
    let counts = note_counts(local);
    pending
        .iter()
        .map(|item| {
            counts
                .get(&note_identity(item))
                .copied()
                .unwrap_or_default()
        })
        .collect()
}

fn validate_local(current: &Layout) -> Result<(), String> {
    if !current.extras.is_object() && !current.extras.is_null() {
        return Err("Повреждён текущий профиль".into());
    }
    for field in ["groups", "instances", "pins", "notes", "tasks"] {
        if current.extras.get(field).is_some_and(|v| !v.is_array()) {
            return Err(format!("Повреждён список {field} в текущей раскладке"));
        }
    }
    if let Some(instances) = current.extras.get("instances") {
        crate::instances::validate(instances)?;
    }
    if !current.extras.is_null() {
        crate::extras::validate_snapshot(&current.extras)?;
    }
    Ok(())
}

impl Preview {
    /// Call only after showing the whole report and obtaining explicit consent.
    /// Never reopen a journal or replace a local object just because its id matches.
    pub fn confirm(self, current: &Layout) -> Result<Layout, String> {
        let d = self.delta;
        if !self.can_apply || !d.nonempty() {
            return Err("Нет данных для переноса".into());
        }
        validate_local(current)?;
        let e = &current.extras;
        let stale = "Состав окон изменился. Повторите просмотр импорта";
        let pins = rows(e, "pins")?;
        if d.pins
            .iter()
            .any(|p| pins.iter().any(|q| q["tool"] == json!(p.tool)))
        {
            return Err(stale.into());
        }
        if !d.notes.is_empty() && pending_counts(rows(e, "notes")?, &d.notes) != d.note_counts {
            return Err(
                "За время просмотра изменились совпадающие заметки. Повторите просмотр".into(),
            );
        }
        if current.panels.len() + d.panels.len() > 256
            || current.panels.iter().map(|p| p.tabs.len()).sum::<usize>() + d.tabs() > 1024
        {
            return Err("После добавления будет больше 256 панелей или 1024 вкладок".into());
        }
        let mut ids = HashSet::new();
        for p in current.panels.iter().chain(&d.panels) {
            for id in std::iter::once(p.id).chain(p.tabs.iter().map(|t| t.id)) {
                if !ids.insert(id) {
                    return Err(stale.into());
                }
            }
        }
        for t in d.panels.iter().flat_map(|p| &p.tabs) {
            stores::check_local(&t.folder, true)
                .map_err(|e| format!("Папка «{}». {e}. Импорт не применён", t.folder.display()))?;
        }
        let mut result = current.clone();
        result.panels.extend(d.panels);
        for (name, data) in [
            ("instances", d.instances),
            ("groups", d.groups),
            ("pins", d.pins.into_iter().map(|pin| json!(pin)).collect()),
            ("notes", d.notes),
        ] {
            if data.is_empty() {
                continue;
            }
            if let Some(list) = result.extras[name].as_array_mut() {
                list.extend(data);
            } else {
                result.extras[name] = Value::Array(data);
            }
        }
        validate_local(&result)?;
        Ok(result)
    }
}

#[derive(Clone, Copy)]
struct Bounds {
    x: f32,
    y: f32,
    w: f32,
    h: f32,
    visible: bool,
    collapsed: bool,
    locked: bool,
}
impl Bounds {
    fn from(v: &Value, info: &mut Report) -> Self {
        let mut adjusted = false;
        let mut number = |key: &str, default: f32, min: f32, max: f32| {
            let Some(n) = v.get(key) else { return default };
            let x = n.as_f64().map(|x| x as f32).filter(|x| x.is_finite());
            if x.is_none_or(|x| !(min..=max).contains(&x)) {
                adjusted = true;
            }
            x.unwrap_or(default).clamp(min, max)
        };
        let b = Self {
            x: number("x", 100., -100000., 100000.),
            y: number("y", 100., -100000., 100000.),
            w: number("width", 300., 200., 16384.),
            h: number("height", 400., 100., 16384.),
            visible: v.get("isVisible").is_none_or(|v| *v == true),
            collapsed: v["isCollapsed"] == true,
            locked: v["isPositionLocked"] == true || v["isSizeLocked"] == true,
        };
        if adjusted {
            info.skip("Исправлены недопустимые размеры или координаты");
        }
        if v.get("isVisible").is_some_and(|v| !v.is_boolean()) {
            info.skip("Неизвестное состояние видимости, окно скрыто");
        }
        b
    }
    fn pin(self, tool: Tool) -> Pin {
        Pin {
            tool,
            x: self.x,
            y: self.y,
            w: self.w.min(8191.),
            h: self.h.min(8191.),
            collapsed: self.collapsed,
        }
    }
}

pub(crate) fn read_layout(path: &Path) -> Result<Value, String> {
    stores::Source::open(path).map(|(_, v)| v)
}
pub(crate) fn verify_panel_folder(folder: &Path) -> Result<(), String> {
    stores::check_local(folder, true)
}
pub(crate) fn mapped_path(w: &Value) -> Option<PathBuf> {
    let raw = text(w, "mappedFolderPath");
    let folder = PathBuf::from(raw);
    (raw.encode_utf16().count() < 32767
        && stores::drive_path(&folder, false)
        && !raw
            .chars()
            .any(|c| matches!(c,'\u{2028}'..='\u{202e}'|'\u{2066}'..='\u{2069}')))
    .then_some(folder)
}
fn folder(w: &Value, info: &mut Report) -> Option<Tab> {
    let Some(folder) = mapped_path(w) else {
        info.skip("Нужен обычный абсолютный путь к локальной папке");
        return None;
    };
    let mut tab = Tab::new(folder);
    if !text(w, "name").trim().is_empty() {
        tab.name = label(w);
    }
    tab.sort = match variant(
        &w["sortMode"],
        &["Name", "Size", "Type", "DateModified", "Manual"],
    ) {
        Some("Size") => Sort::Size,
        Some("Type") => Sort::Type,
        Some("DateModified") => Sort::Modified,
        Some("Manual") => Sort::Manual,
        Some("Name") => Sort::Name,
        _ => {
            info.skip("Неизвестный порядок, выбрана сортировка по имени");
            Sort::Name
        }
    };
    tab.descending = tab.sort != Sort::Manual && w["sortDescending"] == true;
    tab.list = variant(&w["viewMode"], &["Icon", "List"]) == Some("List");
    let mut order = Vec::new();
    if let Some(items) = w["items"].as_array() {
        let root = crate::model::path_key(&tab.folder);
        for item in items {
            let raw = text(item, "path");
            let path = Path::new(raw);
            let relative = valid_name(raw);
            let direct_child = stores::drive_path(path, false)
                && path.parent().is_some_and(|parent| {
                    crate::model::path_key(parent).trim_end_matches('\\')
                        == root.trim_end_matches('\\')
                });
            if !relative && !direct_child {
                continue;
            }
            // A short relative name can expand to a very long absolute path.
            // Bound the combined output, including across different panels.
            let cost = raw.len() + if relative { root.len() + 1 } else { 0 };
            if info.order_bytes + cost > PER_STORE as usize {
                info.skip("Список порядка файлов превысил 16 МБ, часть порядка исключена");
                break;
            }
            info.order_bytes += cost;
            let p = if relative {
                tab.folder.join(path)
            } else {
                path.to_owned()
            };
            order.push((item["sortOrder"].as_i64().unwrap_or(0), p));
        }
        if order.len() != items.len() {
            info.skip(format!(
                "Пропущено элементов порядка файлов — {}",
                items.len() - order.len()
            ));
        }
    } else if !w["items"].is_null() {
        info.skip("Повреждён порядок элементов");
    }
    order.sort_by_key(|item| item.0);
    tab.order = order.into_iter().map(|item| item.1).collect();
    info.add(format!("папка «{}»", tab.folder.display()));
    Some(tab)
}

struct Builder<'a> {
    current: &'a Layout,
    source: Source,
    delta: Delta,
    info: Report,
    used: HashSet<u64>,
    notes_seen: bool,
}
impl Builder<'_> {
    fn instance(&mut self, w: &Value, kind: &str, b: Bounds) -> Option<Key> {
        let id = text(w, "id");
        let slot = (1..=MAX_INSTANCES as u64).find(|n| !self.used.contains(n));
        let Some(slot) = slot.filter(|_| self.used.len() < MAX_INSTANCES) else {
            self.info
                .skip("Лимит в 24 отдельных окна. Виджет и его журнал пропущены");
            return None;
        };
        let (tool, data, caption) = match kind {
            "Todo" => {
                let tasks = match self.source.records(id, false, &mut self.info) {
                    Ok(v) => v,
                    Err(e) => {
                        self.info.skip(format!("Пропущен список задач. {e}"));
                        return None;
                    }
                };
                let count = tasks.len();
                self.info.tasks += count;
                let mut data = json!({"notes":[],"manual_task_order":true});
                data["tasks"] = Value::Array(tasks);
                (
                    Tool::Tasks,
                    data,
                    format!("список задач, записей — {count}"),
                )
            }
            "Glance" => {
                let data = match self.source.glance(id, &mut self.info) {
                    Ok(data) => data,
                    Err(e) => {
                        self.info.skip(format!("Настройки часов исключены. {e}"));
                        json!({})
                    }
                };
                (Tool::Glance, data, "часы и календарь".to_owned())
            }
            "Weather" => {
                self.info
                    .skip("Погода без местоположений, разрешений и запросов к поставщикам");
                (
                    Tool::Weather,
                    Value::Null,
                    "пустая карточка погоды".to_owned(),
                )
            }
            _ => return None,
        };
        self.used.insert(slot);
        let pin = b.pin(tool);
        if b.w != pin.w || b.h != pin.h {
            self.info.skip("Размер окна ограничен до 8191");
        }
        let shown = if b.visible { "" } else { " (скрыто)" };
        self.info.add(format!("{caption}{shown}"));
        let mut instance = json!({"id":slot,"label":label(w),"shown":b.visible,"pin":pin});
        instance["data"] = data;
        self.delta.instances.push(instance);
        Some(Key::Instance(slot))
    }

    fn singleton(&mut self, tool: Tool, b: Bounds) -> Option<Key> {
        if tool == Tool::Notes {
            if self.notes_seen {
                self.info.skip("Повтор общего журнала заметок");
                return None;
            }
            self.notes_seen = true;
            match self.source.records("", true, &mut self.info) {
                Ok(mut entries) => {
                    let count = entries.len();
                    let local = self.current.extras["notes"]
                        .as_array()
                        .map_or(&[][..], Vec::as_slice);
                    let mut counts = note_counts(local);
                    entries.retain(|item| {
                        let remaining = counts.entry(note_identity(item)).or_default();
                        if *remaining == 0 {
                            true
                        } else {
                            *remaining -= 1;
                            false
                        }
                    });
                    self.delta.note_counts = pending_counts(local, &entries);
                    self.delta.notes = entries;
                    let added = self.delta.notes.len();
                    self.info.add(format!("новых заметок — {added}"));
                    if count > added {
                        self.info.skip(format!(
                            "совпадений с местными заметками — {}",
                            count - added
                        ));
                    }
                }
                Err(e) => self.info.skip(format!("Журнал заметок пропущен. {e}")),
            }
        }
        let existing = self.current.extras["pins"]
            .as_array()
            .into_iter()
            .flatten()
            .any(|p| p["tool"] == json!(tool))
            || self.delta.pins.iter().any(|pin| pin.tool == tool);
        if existing || !b.visible {
            self.info.skip(if existing {
                "Уже закреплено, сохранено текущее положение"
            } else {
                "Скрытый виджет не закрепляется"
            });
            return None;
        }
        self.info.add(if tool == Tool::Notes {
            "закрепление общего журнала заметок"
        } else {
            "закрепление поиска с местными параметрами"
        });
        self.delta.pins.push(b.pin(tool));
        Some(Key::Tool(tool))
    }

    fn surface(&mut self, config: &Value, members: &[(usize, &Value)], group: Option<usize>) {
        let grouped = group.is_some();
        let surface = if let Some(number) = group {
            format!("Группа №{number} «{}»", label(config))
        } else {
            format!("№{} «{}»", members[0].0, label(config))
        };
        self.info.context = surface.clone();
        let b = Bounds::from(config, &mut self.info);
        let mut panel: Option<Panel> = None;
        let mut order = Vec::new();
        let mut selected = None;
        let current = text(config, "activeMemberId").to_lowercase();
        let grouped_with_folder = members.iter().any(|(_, w)| {
            variant(&w["widgetKind"], KINDS) == Some("File") && mapped_path(w).is_some()
        });
        let mut member_bounds = b;
        // Groups normalize hidden instances away. A hidden folder host hides all
        // its attached tools, while keeping them addressable as group children.
        if grouped && grouped_with_folder {
            member_bounds.visible = true;
        }
        for &(number, w) in members {
            self.info.context = if grouped {
                format!("{surface} · №{number} «{}»", label(w))
            } else {
                surface.clone()
            };
            let id = text(w, "id");
            let key = match variant(&w["widgetKind"], KINDS) {
                Some("File") => {
                    let Some(tab) = folder(w, &mut self.info) else {
                        continue;
                    };
                    let key = Key::Folder(tab.id);
                    if let Some(p) = &mut panel {
                        p.tabs.push(tab);
                    } else {
                        let mut p = Panel::new(tab);
                        p.x = b.x;
                        p.y = b.y;
                        p.w = b.w;
                        p.h = b.h;
                        p.visible = b.visible;
                        p.collapsed = b.collapsed;
                        p.locked = b.locked;
                        panel = Some(p);
                    }
                    Some(key)
                }
                Some("QuickCapture") => self.singleton(Tool::Notes, member_bounds),
                Some("Search") => self.singleton(Tool::Search, member_bounds),
                Some(k @ ("Todo" | "Glance" | "Weather")) => self.instance(w, k, member_bounds),
                other => {
                    self.info.skip(match other {
                        Some("Custom") => {
                            "Пользовательский виджет и его код не запускаются и не переносятся"
                        }
                        Some("Clipboard") => "История буфера обмена исключена",
                        Some("Music") => "Управление медиасеансами не подключается",
                        Some("SystemMonitor") => "Доступ к системным показателям не подключается",
                        Some("Tags") => "Нет отдельного окна тегов",
                        Some("Productivity") => "Нет прямого соответствия виджету продуктивности",
                        _ => "Неизвестный тип виджета",
                    });
                    None
                }
            };
            if let Some(key) = key {
                order.push(key);
                if id.to_lowercase() == current {
                    selected = Some(key);
                }
            }
        }
        self.info.context = surface;
        let Some(&first) = order.first() else { return };
        if grouped && selected.is_none() && !current.is_empty() {
            self.info
                .skip("Активная вкладка недоступна, выбрана первая");
        }
        let active = selected.unwrap_or(first);
        let host = if let Some(mut p) = panel {
            if let Key::Folder(id) = active {
                p.active = p.tabs.iter().position(|t| t.id == id).unwrap_or(0);
            }
            let key = Key::Panel(p.id);
            self.delta.panels.push(p);
            key
        } else {
            if b.locked {
                self.info
                    .skip("Фиксация размеров и положения доступна только панели папок");
            }
            if !b.visible && order.len() > 1 {
                self.info
                    .skip("Скрытые окна без панели останутся раздельными");
                return;
            }
            first
        };
        if grouped && order.len() > 1 {
            self.info.add(format!(
                "вкладок — {}, активная — {}",
                order.len(),
                order.iter().position(|&k| k == active).unwrap_or(0) + 1
            ));
            if order.iter().any(|k| !matches!(k, Key::Folder(_))) {
                let current =
                    (!matches!(active, Key::Folder(_)) && active != host).then_some(active);
                self.delta
                    .groups
                    .push(json!({"host":host,"order":order,"current":current}));
            }
        }
    }
}

pub(crate) fn preview(path: &Path, current: &Layout) -> Result<Preview, String> {
    validate_local(current)?;
    let (source, doc) = Source::open(path)?;
    if doc
        .get("schemaVersion")
        .is_some_and(|v| !matches!(v.as_u64(), Some(1..=3)))
    {
        return Err("Версия раскладки не поддерживается. Допустимы версии 1–3".into());
    }
    let layout = doc
        .get("layout")
        .filter(|l| l.is_object())
        .ok_or("В файле нет раздела layout")?;
    let widgets = layout["widgets"].as_array().ok_or("Нет списка виджетов")?;
    let groups = rows(layout, "widgetGroups")?;
    let tombstones = rows(layout, "deletedWidgetIds")?;
    if widgets.len() > 4096 || groups.len() > 4096 || tombstones.len() > MAX_RECORDS {
        return Err("Превышено допустимое количество объектов раскладки".into());
    }
    let deleted = tombstones
        .iter()
        .map(|v| {
            v.as_str()
                .map(str::to_lowercase)
                .ok_or("Повреждён список удалённых виджетов")
        })
        .collect::<Result<HashSet<_>, _>>()?;
    let mut b = Builder {
        current,
        source,
        delta: Delta::default(),
        info: Report::default(),
        notes_seen: false,
        used: rows(&current.extras, "instances")?
            .iter()
            .filter_map(|v| v["id"].as_u64())
            .collect(),
    };
    if layout["widgetTopologyLayouts"]
        .as_object()
        .is_some_and(|m| !m.is_empty())
    {
        b.info.context = "Экраны".into();
        b.info
            .skip("Переносится только текущая раскладка, профили мониторов исключены");
    }
    let states = &layout["featureWidgetEnabledStates"];
    if !states.is_null() && !states.is_object() {
        return Err("Неверный список состояний виджетов".into());
    }
    let disabled: HashSet<_> = KINDS
        .iter()
        .copied()
        .filter(|kind| {
            !matches!(*kind, "File" | "Tags" | "SystemMonitor" | "Productivity")
                && states
                    .get(*kind)
                    .or_else(|| {
                        states
                            .as_object()?
                            .iter()
                            .find(|(k, _)| k.eq_ignore_ascii_case(kind))
                            .map(|(_, v)| v)
                    })
                    .is_some_and(|v| *v != true)
        })
        .collect();
    let mut index = HashMap::new();
    let mut seen = HashSet::new();
    for (i, w) in widgets.iter().enumerate() {
        b.info.context = format!("№{} «{}»", i + 1, label(w));
        let id = text(w, "id");
        let key = id.to_lowercase();
        if id.trim() != id || !valid_name(id) {
            b.info.skip("Неверный идентификатор виджета");
        } else if !seen.insert(key.clone()) {
            b.info.skip("Повтор идентификатора");
        } else if deleted.contains(&key) {
            b.info.skip("Виджет удалён");
        } else if w.get("isDisabled").is_some_and(|v| *v != false)
            || variant(&w["widgetKind"], KINDS).is_some_and(|kind| disabled.contains(kind))
        {
            b.info.skip("Виджет отключён");
        } else {
            index.insert(key, (i + 1, w));
        }
    }
    let mut refs = 0;
    for (i, group) in groups.iter().enumerate() {
        b.info.context = format!("Группа №{}", i + 1);
        let ids = rows(group, "memberIds")?;
        refs += ids.len();
        if refs > 8192 {
            return Err("Слишком много ссылок на вкладки".into());
        }
        let mut members = Vec::new();
        for (pos, id) in ids.iter().enumerate() {
            if let Some(w) = id.as_str().and_then(|s| index.remove(&s.to_lowercase())) {
                members.push(w);
            } else {
                b.info
                    .skip(format!("Вкладка №{} недоступна или повторяется", pos + 1));
            }
        }
        if members.is_empty() {
            b.info.skip("Нет доступных вкладок");
            continue;
        }
        b.surface(group, &members, Some(i + 1));
    }
    // Source order, with exactly one owner for every surviving widget.
    for w in widgets {
        if let Some(remaining) = index.remove(&text(w, "id").to_lowercase()) {
            b.surface(remaining.1, &[remaining], None);
        }
    }
    let mut can_apply = b.delta.nonempty();
    if current.panels.len() + b.delta.panels.len() > 256
        || current.panels.iter().map(|p| p.tabs.len()).sum::<usize>() + b.delta.tabs() > 1024
    {
        can_apply = false;
        b.info.context = "Импорт остановлен".into();
        b.info.skip("Предел раскладки — 256 панелей и 1024 вкладки");
    }
    Ok(Preview {
        report: b.info.render(&b.delta),
        can_apply,
        delta: b.delta,
    })
}
