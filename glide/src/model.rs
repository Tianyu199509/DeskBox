//! File panels, adapted from DeskBox 1.6.5 (Tianyu Zhu, GPL-3.0-only).
//! DeskBox files are only read. Glide has a separate, deliberately small schema.
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::{
    cmp::Ordering,
    collections::{HashMap, HashSet},
    env, fs,
    io::{self, Write},
    path::{Path, PathBuf},
    sync::atomic::{AtomicU64, Ordering::Relaxed},
    time::UNIX_EPOCH,
};

static NEXT_ID: AtomicU64 = AtomicU64::new(1);

#[derive(Clone, Debug, Serialize, Deserialize)]
pub struct Layout {
    pub panels: Vec<Panel>,
    pub dark: bool,
    pub single_click: bool,
    pub icon_size: f32,
    #[serde(default)]
    pub extras: Value,
}

impl Default for Layout {
    fn default() -> Self {
        Self {
            panels: vec![],
            dark: true,
            single_click: false,
            icon_size: 40.,
            extras: serde_json::json!({}),
        }
    }
}

#[derive(Clone, Debug, Serialize, Deserialize)]
pub struct Panel {
    pub id: u64,
    pub tabs: Vec<Tab>,
    pub active: usize,
    pub x: f32,
    pub y: f32,
    pub w: f32,
    pub h: f32,
    pub collapsed: bool,
    pub locked: bool,
    pub visible: bool,
}

impl Panel {
    pub fn new(tab: Tab) -> Self {
        Self {
            id: NEXT_ID.fetch_add(1, Relaxed),
            tabs: vec![tab],
            active: 0,
            x: 60.,
            y: 60.,
            w: 490.,
            h: 313.,
            collapsed: false,
            locked: false,
            visible: true,
        }
    }
}

#[derive(Clone, Debug, Serialize, Deserialize)]
pub struct Tab {
    pub id: u64,
    pub name: String,
    pub folder: PathBuf,
    pub sort: Sort,
    pub descending: bool,
    pub list: bool,
    pub order: Vec<PathBuf>,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub enum Sort {
    Manual,
    Name,
    Modified,
    Type,
    Size,
}

#[derive(Clone, Debug)]
pub struct Entry {
    pub path: PathBuf,
    pub name: String,
    pub is_dir: bool,
    pub modified: u64,
    pub created: u64,
    pub size: u64,
}

pub fn matches(haystack: &str, query: &str) -> bool {
    if query.trim().is_empty() {
        return true;
    }
    let normalize = |s: &str| s.to_lowercase().replace('ё', "е");
    let text = normalize(haystack);
    normalize(query)
        .split_whitespace()
        .all(|word| text.contains(word))
}

fn path_key(path: &Path) -> String {
    path.to_string_lossy().replace('/', "\\").to_lowercase()
}

fn extension(path: &Path) -> String {
    path.extension()
        .unwrap_or_default()
        .to_string_lossy()
        .to_lowercase()
}

fn logical_cmp(a: &[u16], b: &[u16]) -> Ordering {
    #[cfg(windows)]
    {
        use windows_sys::Win32::UI::Shell::StrCmpLogicalW;
        if a.last() != Some(&0) || b.last() != Some(&0) {
            return a.cmp(b);
        }
        // SAFETY: both slices end with a NUL and live across this read-only call.
        unsafe { StrCmpLogicalW(a.as_ptr(), b.as_ptr()).cmp(&0) }
    }
    #[cfg(not(windows))]
    a.cmp(b)
}

impl Tab {
    pub fn new(folder: PathBuf) -> Self {
        let name = folder
            .file_name()
            .unwrap_or(folder.as_os_str())
            .to_string_lossy()
            .into_owned();
        Self {
            id: NEXT_ID.fetch_add(1, Relaxed),
            name,
            folder,
            sort: Sort::Name,
            descending: false,
            list: false,
            order: vec![],
        }
    }

    /// Only paths returned by the live folder are shown. Persisted paths can
    /// influence ordering, never add arbitrary launch targets to a panel.
    pub fn entries(&self) -> Result<Vec<Entry>, String> {
        let read_error =
            |e: io::Error| format!("Не удалось прочитать «{}» — {e}", self.folder.display());
        let files = fs::read_dir(&self.folder).map_err(read_error)?;
        let mut rank = HashMap::new();
        if self.sort == Sort::Manual {
            for (i, path) in self.order.iter().enumerate() {
                rank.entry(path_key(path)).or_insert(i);
            }
        }
        let mut rows = Vec::new();
        for item in files {
            let item = item.map_err(read_error)?;
            let path = item.path();
            let filename = item.file_name();
            if filename
                .to_string_lossy()
                .eq_ignore_ascii_case("desktop.ini")
                || filename
                    .to_string_lossy()
                    .eq_ignore_ascii_case(".deskbox-managed-folders.manifest")
            {
                continue;
            }
            let meta = match item.metadata() {
                Ok(meta) => meta,
                Err(e) if e.kind() == io::ErrorKind::NotFound => continue, // changed during scan
                Err(e) => return Err(read_error(e)),
            };
            #[cfg(windows)]
            {
                use std::os::windows::fs::MetadataExt;
                use windows_sys::Win32::Storage::FileSystem::FILE_ATTRIBUTE_HIDDEN;
                if meta.file_attributes() & FILE_ATTRIBUTE_HIDDEN != 0 {
                    continue;
                }
            }
            let is_dir = meta.is_dir();
            let ext = extension(&path);
            let name = if !is_dir && matches!(ext.as_str(), "lnk" | "url") {
                path.file_stem().unwrap_or(&filename)
            } else {
                &filename
            }
            .to_string_lossy()
            .into_owned();
            let wide_name: Vec<_> = name.encode_utf16().chain([0]).collect();
            let index = if rank.is_empty() {
                usize::MAX
            } else {
                rank.get(&path_key(&path)).copied().unwrap_or(usize::MAX)
            };
            // Retain subsecond precision in the sort key even though the
            // visible timestamp only needs whole seconds.
            let timestamp = meta.modified().unwrap_or(UNIX_EPOCH);
            let modified = timestamp
                .duration_since(UNIX_EPOCH)
                .map_or(0, |d| d.as_secs());
            let entry = Entry {
                path,
                name,
                is_dir,
                modified,
                created: meta
                    .created()
                    .ok()
                    .and_then(|t| t.duration_since(UNIX_EPOCH).ok())
                    .map_or(modified, |d| d.as_secs()),
                size: if is_dir { 0 } else { meta.len() },
            };
            rows.push((entry, wide_name, ext, index, timestamp));
        }
        // Match WidgetViewModel.CompareItems: directories first even when
        // descending, then the selected key, display name and actual path.
        rows.sort_unstable_by(|(a, an, ae, ai, at), (b, bn, be, bi, bt)| {
            if self.sort != Sort::Manual && a.is_dir != b.is_dir {
                return b.is_dir.cmp(&a.is_dir);
            }
            let cmp = match self.sort {
                Sort::Manual => ai.cmp(bi),
                Sort::Name => Ordering::Equal,
                Sort::Modified => at.cmp(bt),
                Sort::Type => ae.cmp(be),
                Sort::Size => a.size.cmp(&b.size),
            }
            .then_with(|| logical_cmp(an, bn))
            .then_with(|| a.path.cmp(&b.path));
            if self.descending && self.sort != Sort::Manual {
                cmp.reverse()
            } else {
                cmp
            }
        });
        Ok(rows.into_iter().map(|row| row.0).collect())
    }
}

pub fn upstream_path() -> Option<PathBuf> {
    [
        ("LOCALAPPDATA", "DeskBox/data/widget-layout.json"),
        ("USERPROFILE", "DeskBox/.appdata/widget-layout.json"),
    ]
    .into_iter()
    .filter_map(|(var, tail)| env::var_os(var).map(|v| PathBuf::from(v).join(tail)))
    .find(|path| path.is_file())
}

fn json_bytes(bytes: &[u8]) -> &[u8] {
    bytes.strip_prefix(&[0xef, 0xbb, 0xbf]).unwrap_or(bytes)
}

fn import_tab(widget: &Value) -> Option<Tab> {
    if widget["isDisabled"] == true
        || !widget["widgetKind"].is_null()
            && widget["widgetKind"] != "File"
            && widget["widgetKind"] != 0
    {
        return None;
    }
    let folder = PathBuf::from(widget["mappedFolderPath"].as_str()?);
    if !folder.is_absolute() {
        return None;
    }
    let mut tab = Tab::new(folder);
    if let Some(title) = widget["name"].as_str().filter(|n| !n.trim().is_empty()) {
        tab.name = title.to_owned();
    }
    let mode = &widget["sortMode"];
    tab.sort = match (mode.as_str(), mode.as_u64()) {
        (Some("Size"), _) | (_, Some(1)) => Sort::Size,
        (Some("Type"), _) | (_, Some(2)) => Sort::Type,
        (Some("DateModified"), _) | (_, Some(3)) => Sort::Modified,
        (Some("Manual"), _) | (_, Some(4)) => Sort::Manual,
        _ => Sort::Name,
    };
    tab.descending = tab.sort != Sort::Manual && widget["sortDescending"] == true;
    tab.list = widget["viewMode"] == "List" || widget["viewMode"] == 1;
    if let Some(items) = widget["items"].as_array() {
        let mut order: Vec<_> = items
            .iter()
            .filter_map(|item| {
                Some((
                    item["sortOrder"].as_i64().unwrap_or_default(),
                    PathBuf::from(item["path"].as_str()?),
                ))
            })
            .collect();
        order.sort_by_key(|row| row.0);
        tab.order = order.into_iter().map(|row| row.1).collect();
    }
    Some(tab)
}

fn import_panel(config: &Value, first: Tab) -> Panel {
    let mut panel = Panel::new(first);
    let number = |key: &str, fallback: f32| {
        config[key]
            .as_f64()
            .map(|n| n as f32)
            .filter(|n| n.is_finite())
            .unwrap_or(fallback)
    };
    panel.x = number("x", panel.x);
    panel.y = number("y", panel.y);
    panel.w = number("width", panel.w).clamp(200., 16384.);
    panel.h = number("height", panel.h).clamp(100., 16384.);
    panel.visible = config["isVisible"] != false;
    panel.locked = config["isPositionLocked"] == true || config["isSizeLocked"] == true;
    panel.collapsed = config["isCollapsed"] == true;
    panel
}

pub fn import(path: &Path) -> Result<Layout, String> {
    let bytes =
        fs::read(path).map_err(|e| format!("Не удалось открыть «{}» — {e}", path.display()))?;
    let root: Value =
        serde_json::from_slice(json_bytes(&bytes)).map_err(|e| format!("Ошибка в JSON — {e}"))?;
    let source = root.get("layout").unwrap_or(&root);
    let widgets = source["widgets"]
        .as_array()
        .ok_or("В этом файле нет раскладки DeskBox")?;
    let mut layout = Layout::default();
    let mut tabs = Vec::new();
    let mut index = HashMap::new();
    for w in widgets {
        if let Some(tab) = import_tab(w) {
            if let Some(id) = w["id"].as_str() {
                index.entry(id).or_insert(tabs.len());
            }
            tabs.push((w, Some(tab)));
        }
    }
    // Group order and active member are independent of the widget list.
    // Consume members once to tolerate dangling or duplicate references.
    for group in source["widgetGroups"].as_array().into_iter().flatten() {
        let mut panel: Option<Panel> = None;
        for id in group["memberIds"].as_array().into_iter().flatten() {
            let Some(&i) = id.as_str().and_then(|key| index.get(key)) else {
                continue;
            };
            let Some(tab) = tabs[i].1.take() else {
                continue;
            };
            if let Some(p) = &mut panel {
                if id == &group["activeMemberId"] {
                    p.active = p.tabs.len();
                }
                p.tabs.push(tab);
            } else {
                panel = Some(import_panel(group, tab));
            }
        }
        layout.panels.extend(panel);
    }
    for (widget, tab) in tabs {
        if let Some(tab) = tab {
            layout.panels.push(import_panel(widget, tab));
        }
    }
    if layout.panels.is_empty() {
        return Err("В раскладке нет подключённых папок".into());
    }
    validate(&layout)?;
    Ok(layout)
}

fn validate(layout: &Layout) -> Result<(), String> {
    if !layout.extras.is_object() && !layout.extras.is_null() {
        return Err("Неверный формат параметров виджетов".into());
    }
    if !layout.icon_size.is_finite() || !(12.0..=256.0).contains(&layout.icon_size) {
        return Err("Некорректный размер значков".into());
    }
    if layout.panels.len() > 256 || layout.panels.iter().map(|p| p.tabs.len()).sum::<usize>() > 1024
    {
        return Err("В раскладке слишком много окон или вкладок".into());
    }
    if let Some(studio) = layout.extras.get("studio")
        && !studio.is_null()
        && !studio["library"].is_array()
    {
        return Err("Неизвестный формат библиотеки виджетов".into());
    }
    let mut ids = HashSet::new();
    for panel in &layout.panels {
        if panel.active >= panel.tabs.len()
            || ![panel.x, panel.y, panel.w, panel.h]
                .iter()
                .all(|x| x.is_finite())
            || panel.w > 16384.
            || panel.h > 16384.
            || panel.x.abs() > 100000.
            || panel.y.abs() > 100000.
            || panel.w <= 0.
            || panel.h <= 0.
        {
            return Err("Некорректная активная вкладка или размер панели".into());
        }
        for id in std::iter::once(panel.id).chain(panel.tabs.iter().map(|tab| tab.id)) {
            if id >= u64::MAX / 2 || !ids.insert(id) {
                return Err("Повторяющийся или слишком большой номер панели или вкладки".into());
            }
        }
    }
    Ok(())
}

pub fn decode(bytes: &[u8]) -> Result<Layout, String> {
    let layout: Layout = serde_json::from_slice(json_bytes(bytes)).map_err(|e| e.to_string())?;
    validate(&layout)?;
    register_ids(&layout);
    Ok(layout)
}

pub fn load(path: &Path) -> Result<Layout, String> {
    let read = |p: &Path| {
        fs::read(p)
            .map_err(|e| format!("{} — {e}", p.display()))
            .and_then(|bytes| decode(&bytes))
    };
    let layout = read(path).or_else(|original| {
        read(&path.with_added_extension("bak")).map_err(|backup| {
            format!("Не удалось прочитать раскладку — {original}. Резервная копия — {backup}")
        })
    })?;
    Ok(layout)
}
fn register_ids(layout: &Layout) {
    for panel in &layout.panels {
        NEXT_ID.fetch_max(panel.id + 1, Relaxed);
        for tab in &panel.tabs {
            NEXT_ID.fetch_max(tab.id + 1, Relaxed);
        }
    }
}

// Write and flush on the same volume before replacing the destination.
// Failure leaves the previous file intact. Do not truncate an existing temp file.
fn atomic_write(path: &Path, data: &[u8]) -> io::Result<()> {
    static SEQ: AtomicU64 = AtomicU64::new(0);
    let (temp, mut file) = loop {
        let temp = path.with_added_extension(format!(
            "{}.{}.tmp",
            std::process::id(),
            SEQ.fetch_add(1, Relaxed)
        ));
        match fs::File::create_new(&temp) {
            Ok(file) => break (temp, file),
            Err(e) if e.kind() == io::ErrorKind::AlreadyExists => continue,
            Err(e) => return Err(e),
        }
    };
    let result = file.write_all(data).and_then(|_| file.sync_all());
    drop(file);
    let result = result.and_then(|_| fs::rename(&temp, path));
    if result.is_err() {
        let _ = fs::remove_file(temp);
    }
    result
}

fn quarantine(path: &Path, bytes: &[u8]) -> Result<(), String> {
    let dir = path.with_file_name("recovery");
    fs::create_dir_all(&dir).map_err(|e| e.to_string())?;
    let mut file = tempfile::Builder::new()
        .prefix("layout-")
        .suffix(".damaged")
        .tempfile_in(&dir)
        .map_err(|e| e.to_string())?;
    file.write_all(bytes)
        .and_then(|_| file.as_file().sync_all())
        .map_err(|e| e.to_string())?;
    file.keep().map_err(|e| e.to_string())?;
    Ok(())
}

pub fn save(path: &Path, layout: &Layout) -> Result<(), String> {
    validate(layout)?;
    let data = serde_json::to_vec_pretty(layout).map_err(|e| e.to_string())?;
    let save_error = |e: io::Error| format!("Не удалось сохранить «{}» — {e}", path.display());
    if let Some(dir) = path.parent() {
        fs::create_dir_all(dir).map_err(save_error)?;
    }
    match fs::read(path) {
        Ok(old) => {
            if old == data {
                return Ok(());
            }
            // Never rotate a corrupt primary into the last known good backup.
            if decode(&old).is_ok() {
                let backup = path.with_added_extension("bak");
                if let Ok(previous) = fs::read(&backup)
                    && decode(&previous).is_err()
                {
                    quarantine(path, &previous)?;
                }
                atomic_write(&backup, &old).map_err(save_error)?;
            } else {
                quarantine(path, &old)?;
            }
        }
        Err(e) if e.kind() == io::ErrorKind::NotFound => {}
        Err(e) => return Err(save_error(e)),
    }
    atomic_write(path, &data).map_err(save_error)
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;
    use tempfile::tempdir;

    #[test]
    fn preserves_both_invalid_layouts_after_restore() {
        let dir = tempdir().unwrap();
        let path = dir.path().join("layout.json");
        fs::write(&path, b"invalid primary").unwrap();
        fs::write(path.with_added_extension("bak"), b"invalid backup").unwrap();
        assert!(!crate::initial(&path, true).2);
        let mut layout = Layout::default();
        save(&path, &layout).unwrap();
        layout.dark = false;
        save(&path, &layout).unwrap();
        assert!(!load(&path).unwrap().dark);
        let mut copies = dir
            .path()
            .join("recovery")
            .read_dir()
            .unwrap()
            .map(|e| fs::read_to_string(e.unwrap().path()).unwrap())
            .collect::<Vec<_>>();
        copies.sort();
        assert_eq!(copies, ["invalid backup", "invalid primary"]);
    }
    #[test]
    fn search_cyrillic_words() {
        assert!(matches("Папка с отчётами", "ОТЧЕ  паП"));
        assert!(matches("", "  "));
        assert!(!matches("Папка с отчётами", "отчёты код"));
    }

    #[test]
    fn import_groups_and_active_member() {
        let dir = tempdir().unwrap();
        let path = dir.path().join("fixture.json");
        let source = json!({"schemaVersion":3, "layout":{
            "widgets":[
                {"id":"a","name":"Файлы","mappedFolderPath":dir.path(),"widgetKind":"File",
                 "sortMode":"Manual","items":[{"path":"two","sortOrder":1},{"path":"one","sortOrder":0}]},
                {"id":"b","mappedFolderPath":dir.path(),"sortMode":"DateModified","viewMode":"List","sortDescending":true},
                {"id":"c","mappedFolderPath":dir.path(),"widgetKind":"Weather"},
                {"id":"d","mappedFolderPath":dir.path(),"isDisabled":true},
                {"id":"e","mappedFolderPath":dir.path(),"isVisible":false,"isCollapsed":true}
            ],
            "widgetGroups":[
                {"memberIds":["missing","b","b","c","a"],"activeMemberId":"a","x":-80,"width":490,"isSizeLocked":true},
                {"memberIds":["a","d"]}
            ]
        }});
        let data = format!("\u{feff}{source}");
        fs::write(&path, &data).unwrap();
        let layout = import(&path).unwrap();
        assert_eq!(fs::read_to_string(&path).unwrap(), data);
        assert_eq!(layout.panels.len(), 2);
        let group = &layout.panels[0];
        assert!(group.locked && group.visible);
        assert_eq!(
            (group.active, group.tabs.len(), group.x, group.w),
            (1, 2, -80., 490.)
        );
        assert_eq!(group.tabs[0].sort, Sort::Modified);
        assert!(group.tabs[0].list && group.tabs[0].descending);
        assert_eq!(
            group.tabs[1].order,
            [PathBuf::from("one"), PathBuf::from("two")]
        );
        assert!(!layout.panels[1].visible && layout.panels[1].collapsed);
    }

    #[test]
    fn manual_order_and_live_changes() {
        let dir = tempdir().unwrap();
        let p = dir.path();
        for name in ["desktop.ini", "Start.LNK", "Web.url", "Test.txt"] {
            fs::write(p.join(name), name).unwrap();
        }
        let mut tab = Tab::new(p.to_owned());
        tab.sort = Sort::Manual;
        tab.order = vec![p.join("web.url"), p.join("absent"), p.join("Start.LNK")];
        let names = |t: &Tab| {
            t.entries()
                .unwrap()
                .into_iter()
                .map(|item| item.name)
                .collect::<Vec<_>>()
        };
        assert_eq!(names(&tab), ["Web", "Start", "Test.txt"]);
        fs::create_dir(p.join("Folder")).unwrap();
        assert_eq!(names(&tab), ["Web", "Start", "Folder", "Test.txt"]);
        tab.sort = Sort::Name;
        tab.descending = true;
        assert_eq!(names(&tab), ["Folder", "Web", "Test.txt", "Start"]);
        tab.sort = Sort::Size;
        assert_eq!(names(&tab), ["Folder", "Start", "Test.txt", "Web"]);
        tab.sort = Sort::Type;
        tab.descending = false;
        assert_eq!(names(&tab), ["Folder", "Start", "Test.txt", "Web"]);
        for (index, name) in ["Web.url", "Test.txt", "Start.LNK"].iter().enumerate() {
            fs::OpenOptions::new()
                .write(true)
                .open(p.join(name))
                .unwrap()
                .set_modified(
                    UNIX_EPOCH + std::time::Duration::from_secs(1700000000 + index as u64 * 10),
                )
                .unwrap();
        }
        tab.sort = Sort::Modified;
        assert_eq!(names(&tab), ["Folder", "Web", "Test.txt", "Start"]);
        assert!(Tab::new(p.join("missing")).entries().is_err());
    }

    #[test]
    fn save_load_and_recover_corrupted_primary() {
        let dir = tempdir().unwrap();
        let path = dir.path().join("тест").join("layout.json");
        let mut layout = Layout::default();
        layout
            .panels
            .push(Panel::new(Tab::new(dir.path().to_owned())));
        layout.extras = json!({"text":"Привет"});
        save(&path, &layout).unwrap();
        layout.dark = false;
        save(&path, &layout).unwrap();
        save(&path, &layout).unwrap();
        assert!(!load(&path).unwrap().dark);
        fs::write(&path, b"{").unwrap();
        let restored = load(&path).unwrap();
        assert!(restored.dark);
        assert_eq!(restored.extras["text"], "Привет");
        save(&path, &restored).unwrap();
        assert!(load(&path.with_added_extension("bak")).unwrap().dark);
        layout.panels[0].active = 2;
        assert!(save(&path, &layout).is_err());
        assert!(load(&path).unwrap().dark);
    }

    #[test]
    #[ignore = "Read-only smoke check against the installed DeskBox profile"]
    fn installed_profile() {
        let path = upstream_path().expect("DeskBox profile");
        let layout = import(&path).unwrap();
        let mut tabs = 0;
        let mut files = 0;
        for panel in &layout.panels {
            for tab in &panel.tabs {
                tabs += 1;
                files += tab.entries().unwrap().len();
            }
        }
        println!(
            "Панелей {} • вкладок {tabs} • объектов {files}",
            layout.panels.len()
        );
    }
}
