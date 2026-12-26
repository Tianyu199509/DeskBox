//! Subset of the DeskBox 1.6.5 capability registry supported by the Rust host.
//! Original IDs © 2026 Tianyu Zhu. GPL-3.0-only. No permissions are derived from this table.
use serde_json::{Value, json};
type Group = (&'static str, &'static str, &'static str, &'static str);
const GROUPS: &[Group] = &[
    ("weather", "Погода и прогноз", "weather", ""),
    (
        "system-metrics",
        "Процессор, память, батарея",
        "systemMetrics StatCard",
        "",
    ),
    (
        "storage-drives",
        "Диски и свободное место",
        "storageDrives",
        "",
    ),
    (
        "world-clock",
        "Часы и часовые пояса",
        "clock tz tzWorkState",
        "",
    ),
    ("ai-monitor", "Расходы ИИ", "aiMonitor ai.refresh", ""),
    ("calendar", "Календарь", "calendar", ""),
    (
        "countdown",
        "События и обратный отсчёт",
        "countdown countdown.upsert countdown.pin countdown.delete",
        "",
    ),
    ("pomodoro", "Фокус и перерывы", "pomodoro pomodoro.*", ""),
    (
        "device-state",
        "Состояние компьютера",
        "deviceState RecycleBin",
        "",
    ),
    (
        "http-and-rss-feeds",
        "Публичный HTTPS и ленты",
        "httpJson rss source.refresh",
        "",
    ),
    (
        "visual-containers",
        "Размещение и вкладки",
        "Tabs RingGauge BarList Grid Stack Scroll AdaptiveRow Card",
        "",
    ),
    (
        "calendar-grid",
        "Сетка календаря",
        "CalendarGrid",
        "calendar",
    ),
    (
        "control-tile",
        "Плитка управления",
        "ControlTile",
        "device-state",
    ),
    (
        "micro-charts",
        "Графики и индикаторы",
        "Sparkline HeatmapGrid ProgressBar ProgressRing ProgressRow",
        "",
    ),
    (
        "forms-inputs",
        "Формы и ввод",
        "Input TextArea Select Segmented CheckBox Toggle Slider NumberBox IconButton state.*",
        "",
    ),
    (
        "collections-lists",
        "Списки и коллекции",
        "List EmptyState collection.*",
        "",
    ),
    (
        "clipboard-workspace",
        "Буфер и преобразование текста",
        "clipboard text.transform clipboard.copy",
        "",
    ),
    (
        "ai-run",
        "Запрос к модели с подтверждением",
        "ai.run job.cancel",
        "",
    ),
    (
        "script-sandbox",
        "Изолированные сценарии",
        "script.run job.cancel",
        "",
    ),
    (
        "widget-settings",
        "Настройки виджета",
        "ModuleStack settings.set",
        "",
    ),
    (
        "music-now-playing",
        "Данные текущего воспроизведения",
        "music",
        "",
    ),
    (
        "todo-progress-summary",
        "Задачи и прогресс",
        "todo todo.*",
        "",
    ),
    ("vector-canvas", "Графика", "Canvas", ""),
    (
        "data-charts-and-tables",
        "Таблицы и диаграммы",
        "Table Chart",
        "collections-lists",
    ),
    (
        "popover-and-markdown",
        "Всплывающие панели",
        "popover.*",
        "",
    ),
    (
        "advanced-inputs-and-styling",
        "Выбор даты и вариантов",
        "DatePicker RadioGroup",
        "",
    ),
    (
        "local-files-and-commands",
        "Чтение выбранных локальных файлов",
        "fileText localFolder file.pick",
        "",
    ),
    (
        "rich-controls-and-shells",
        "Слои, сетки, разметка",
        "ZStack ItemsGrid ItemsWrap DropDownButton InfoBadge InfoBar RichText CodeBlock",
        "",
    ),
];
pub(crate) fn ids() -> impl Iterator<Item = &'static str> {
    GROUPS.iter().map(|g| g.0)
}
fn contains(members: &str, name: &str) -> bool {
    members.split_whitespace().any(|m| {
        m.strip_suffix('*')
            .map_or(m == name, |prefix| name.starts_with(prefix))
    })
}
pub(super) fn select(args: &Value, mut entries: Vec<Value>, query: &str) -> Value {
    let all = args["includeFullReference"] == true;
    let id = args["capabilityId"].as_str().filter(|_| !all);
    let query = if all || id.is_some() {
        ""
    } else {
        query.trim()
    };
    let mut keys = std::collections::BTreeSet::new();
    let mut visible = vec![false; entries.len()];
    for (row, entry) in entries.iter_mut().enumerate() {
        let name = entry["name"].as_str().unwrap_or_default();
        let direct = id.is_none()
            && (query.is_empty()
                || ["kind", "name", "contract"].iter().any(|k| {
                    entry[k]
                        .as_str()
                        .is_some_and(|s| s.to_lowercase().contains(query))
                }));
        let mut tags = vec![];
        visible[row] = direct;
        for &(key, title, members, _) in GROUPS {
            if !contains(members, name) {
                continue;
            }
            tags.push(key);
            if direct
                || id.map_or_else(
                    || key.contains(query) || title.to_lowercase().contains(query),
                    |i| i == key,
                )
            {
                keys.insert(key);
                visible[row] = true;
            }
        }
        entry["capabilities"] = json!(tags);
    }
    // Keep siblings out of a narrow text result, but include each dependency's full contract.
    let mut required = std::collections::BTreeSet::new();
    loop {
        let n = keys.len();
        for &(key, _, _, need) in GROUPS {
            if keys.contains(key) && !need.is_empty() {
                keys.insert(need);
                required.insert(need);
            }
        }
        if n == keys.len() {
            break;
        }
    }
    let entries = entries
        .into_iter()
        .zip(visible)
        .filter_map(|(e, hit)| {
            let needed = e["capabilities"].as_array().is_some_and(|tags| {
                tags.iter()
                    .filter_map(Value::as_str)
                    .any(|key| required.contains(key))
            });
            (hit || needed).then_some(e)
        })
        .collect::<Vec<_>>();
    let groups = GROUPS
        .iter()
        .filter(|g| keys.contains(g.0))
        .map(|&(key, title, _, need)| {
            let members = entries
                .iter()
                .filter(|e| {
                    e["capabilities"]
                        .as_array()
                        .is_some_and(|a| a.iter().any(|tag| tag == key))
                })
                .map(|e| &e["name"])
                .collect::<Vec<_>>();
            let mut row = json!({"id":key,"name":title,"members":members});
            if !need.is_empty() {
                row["requiredCapabilityIds"] = json!([need]);
            }
            row
        })
        .collect::<Vec<_>>();
    let mut result = json!({"matches":entries,"capabilities":groups,"network":false,"optionalPublicGet":"explicit per-source session grant only","shell":false,"autoCommit":false});
    if all {
        result["schema"] = super::schema();
    }
    result
}
