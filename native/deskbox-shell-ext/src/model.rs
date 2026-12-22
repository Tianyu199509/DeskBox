use crate::json::{JsonValue, escape_json_string, parse_json};

pub const MAX_DIRECT_WIDGET_SUBCOMMANDS: usize = 12;
pub const MAX_MAP_FOLDER_SELECTION: u32 = 10;
pub const PRODUCTION_INSTANCE_SCOPE: &str = "7F3A9B2E";

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum DistributionChannel {
    Direct,
    Store,
}

impl DistributionChannel {
    pub fn as_str(self) -> &'static str {
        match self {
            DistributionChannel::Direct => "Direct",
            DistributionChannel::Store => "Store",
        }
    }

    pub fn from_label(raw: &str) -> Option<Self> {
        if raw.eq_ignore_ascii_case("Store") || raw.eq_ignore_ascii_case("MicrosoftStore") {
            Some(DistributionChannel::Store)
        } else if raw.eq_ignore_ascii_case("Direct") {
            Some(DistributionChannel::Direct)
        } else {
            None
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct FileWidgetTarget {
    pub id: String,
    pub name: String,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct MenuStrings {
    pub root_send_to_deskbox: String,
    pub root_background: String,
    pub more_widgets: String,
    pub create_widget_and_import: String,
    pub map_folder_as_widget: String,
    pub organize_desktop_now: String,
    pub create_managed_widget: String,
    pub toggle_all_widgets: String,
    pub map_current_folder_as_widget: String,
    pub open_settings: String,
}

impl MenuStrings {
    pub fn fallback_for_lang_id(lang_id: u16) -> Self {
        let primary_lang = lang_id & 0x03ff;
        let sub_lang = (lang_id >> 10) & 0x003f;
        // LANG_CHINESE = 0x04; SUBLANG_CHINESE_TRADITIONAL (0x01), HONGKONG (0x03), MACAU (0x05)
        if primary_lang == 0x04 {
            if matches!(sub_lang, 0x01 | 0x03 | 0x05) {
                return Self {
                    root_send_to_deskbox: "傳送到 DeskBox".to_string(),
                    root_background: "DeskBox".to_string(),
                    more_widgets: "更多格子…".to_string(),
                    create_widget_and_import: "新增格子並匯入".to_string(),
                    map_folder_as_widget: "映射為格子".to_string(),
                    organize_desktop_now: "桌面整理".to_string(),
                    create_managed_widget: "新增格子".to_string(),
                    toggle_all_widgets: "顯隱格子".to_string(),
                    map_current_folder_as_widget: "映射為格子".to_string(),
                    open_settings: "設定".to_string(),
                };
            }
            return Self {
                root_send_to_deskbox: "发送到 DeskBox".to_string(),
                root_background: "DeskBox".to_string(),
                more_widgets: "更多格子…".to_string(),
                create_widget_and_import: "新建格子并导入".to_string(),
                map_folder_as_widget: "映射为格子".to_string(),
                organize_desktop_now: "桌面整理".to_string(),
                create_managed_widget: "新建格子".to_string(),
                toggle_all_widgets: "显隐格子".to_string(),
                map_current_folder_as_widget: "映射为格子".to_string(),
                open_settings: "设置".to_string(),
            };
        }

        Self {
            root_send_to_deskbox: "Send to DeskBox".to_string(),
            root_background: "DeskBox".to_string(),
            more_widgets: "More widgets…".to_string(),
            create_widget_and_import: "New widget & import".to_string(),
            map_folder_as_widget: "Map as widget".to_string(),
            organize_desktop_now: "Organize desktop".to_string(),
            create_managed_widget: "New widget".to_string(),
            toggle_all_widgets: "Show / hide widgets".to_string(),
            map_current_folder_as_widget: "Map as widget".to_string(),
            open_settings: "Settings".to_string(),
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ShellMenuState {
    pub channel: Option<DistributionChannel>,
    pub enabled: bool,
    /// UX hint only: the host process is elevated above the desktop shell and will
    /// refuse the file-moving commands, so do not offer them. Never a security
    /// boundary — the state file is user-writable and the host re-checks every
    /// command it receives.
    pub suppress_file_operations: bool,
    pub hidden_display_widgets: Option<String>,
    pub instance_scope: String,
    pub pipe_name: Option<String>,
    pub activation_event_name: Option<String>,
    pub pending_imports_dir: Option<String>,
    pub exe_path: Option<String>,
    pub mru_widget_id: Option<String>,
    pub widgets: Vec<FileWidgetTarget>,
    pub strings: MenuStrings,
}

impl ShellMenuState {
    pub fn default_for_lang(lang_id: u16) -> Self {
        Self {
            channel: None,
            enabled: true,
            suppress_file_operations: false,
            hidden_display_widgets: None,
            instance_scope: PRODUCTION_INSTANCE_SCOPE.to_string(),
            pipe_name: None,
            activation_event_name: None,
            pending_imports_dir: None,
            exe_path: None,
            mru_widget_id: None,
            widgets: Vec::new(),
            strings: MenuStrings::fallback_for_lang_id(lang_id),
        }
    }

    pub fn from_json_str(raw: &str, fallback_lang_id: u16) -> Option<Self> {
        let root = parse_json(raw)?;
        let fallback = MenuStrings::fallback_for_lang_id(fallback_lang_id);

        let channel = root
            .get("channel")
            .and_then(JsonValue::as_str)
            .and_then(DistributionChannel::from_label);
        let enabled = root
            .get("enabled")
            .and_then(JsonValue::as_bool)
            .unwrap_or(channel != Some(DistributionChannel::Store));
        // Absent or malformed means "show": an older host that never writes the field
        // gets the pre-field behaviour.
        let suppress_file_operations = root
            .get("suppressFileOperations")
            .and_then(JsonValue::as_bool)
            .unwrap_or(false);
        let instance_scope = root
            .get("instanceScope")
            .and_then(JsonValue::as_str)
            .filter(|s| is_safe_scope_token(s))
            .unwrap_or(PRODUCTION_INSTANCE_SCOPE)
            .to_string();
        let pipe_name = root
            .get("pipeName")
            .and_then(JsonValue::as_str)
            .filter(|s| is_safe_pipe_name(s))
            .map(str::to_string);
        let activation_event_name = root
            .get("activationEventName")
            .and_then(JsonValue::as_str)
            .filter(|s| is_safe_kernel_name(s, "DeskBox_Activate_Event_"))
            .map(str::to_string);
        let pending_imports_dir = root
            .get("pendingImportsDir")
            .and_then(JsonValue::as_str)
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .map(str::to_string);
        let exe_path = root
            .get("exePath")
            .and_then(JsonValue::as_str)
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .map(str::to_string);
        let mru_widget_id = root
            .get("mruWidgetId")
            .and_then(JsonValue::as_str)
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .map(str::to_string);

        let mut widgets = Vec::new();
        if let Some(arr) = root.get("widgets").and_then(JsonValue::as_array) {
            for entry in arr {
                let Some(id) = entry
                    .get("id")
                    .and_then(JsonValue::as_str)
                    .map(str::trim)
                    .filter(|s| !s.is_empty())
                else {
                    continue;
                };
                let Some(name) = entry
                    .get("name")
                    .and_then(JsonValue::as_str)
                    .map(str::trim)
                    .filter(|s| !s.is_empty())
                else {
                    continue;
                };
                widgets.push(FileWidgetTarget {
                    id: id.to_string(),
                    name: name.to_string(),
                });
            }
        }

        let str_field = |key: &str, default_val: String| -> String {
            root.get("strings")
                .and_then(|s| s.get(key))
                .and_then(JsonValue::as_str)
                .map(str::trim)
                .filter(|s| !s.is_empty())
                .map(str::to_string)
                .unwrap_or(default_val)
        };

        let strings = MenuStrings {
            root_send_to_deskbox: str_field("rootSendToDeskBox", fallback.root_send_to_deskbox),
            root_background: str_field("rootBackground", fallback.root_background),
            more_widgets: str_field("moreWidgets", fallback.more_widgets),
            create_widget_and_import: str_field(
                "createWidgetAndImport",
                fallback.create_widget_and_import,
            ),
            map_folder_as_widget: str_field("mapFolderAsWidget", fallback.map_folder_as_widget),
            organize_desktop_now: str_field("organizeDesktopNow", fallback.organize_desktop_now),
            create_managed_widget: str_field("createManagedWidget", fallback.create_managed_widget),
            toggle_all_widgets: str_field("toggleAllWidgets", fallback.toggle_all_widgets),
            map_current_folder_as_widget: str_field(
                "mapCurrentFolderAsWidget",
                fallback.map_current_folder_as_widget,
            ),
            open_settings: str_field("openSettings", fallback.open_settings),
        };

        Some(Self {
            channel,
            enabled,
            suppress_file_operations,
            hidden_display_widgets: root
                .get("hiddenDisplayWidgets")
                .and_then(JsonValue::as_str)
                .filter(|text| !text.trim().is_empty() && text.len() < 512)
                .map(str::to_owned),
            instance_scope,
            pipe_name,
            activation_event_name,
            pending_imports_dir,
            exe_path,
            mru_widget_id,
            widgets,
            strings,
        })
    }

    pub fn ordered_widgets(&self) -> Vec<FileWidgetTarget> {
        let mut ordered = Vec::with_capacity(self.widgets.len());
        if let Some(mru_id) = self.mru_widget_id.as_deref()
            && let Some(mru) = self.widgets.iter().find(|w| w.id == mru_id)
        {
            ordered.push(mru.clone());
            for w in &self.widgets {
                if w.id != mru_id {
                    ordered.push(w.clone());
                }
            }
            return ordered;
        }
        ordered.extend(self.widgets.iter().cloned());
        ordered
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum ItemSubCommandSpec {
    SendToWidget { widget_id: String, title: String },
    MoreWidgets { title: String },
    Separator,
    CreateWidgetAndImport { title: String },
    MapFoldersAsWidgets { title: String },
}

pub fn escape_shell_menu_mnemonic(title: &str) -> String {
    if !title.contains('&') {
        return title.to_string();
    }
    title.replace('&', "&&")
}

pub fn build_item_subcommand_specs(state: &ShellMenuState) -> Vec<ItemSubCommandSpec> {
    let ordered = state.ordered_widgets();
    let mut specs = Vec::new();
    if ordered.len() > MAX_DIRECT_WIDGET_SUBCOMMANDS {
        for widget in ordered.iter().take(MAX_DIRECT_WIDGET_SUBCOMMANDS) {
            specs.push(ItemSubCommandSpec::SendToWidget {
                widget_id: widget.id.clone(),
                title: escape_shell_menu_mnemonic(&widget.name),
            });
        }
        specs.push(ItemSubCommandSpec::MoreWidgets {
            title: state.strings.more_widgets.clone(),
        });
    } else {
        for widget in &ordered {
            specs.push(ItemSubCommandSpec::SendToWidget {
                widget_id: widget.id.clone(),
                title: escape_shell_menu_mnemonic(&widget.name),
            });
        }
    }

    if !ordered.is_empty() {
        specs.push(ItemSubCommandSpec::Separator);
    }

    specs.push(ItemSubCommandSpec::CreateWidgetAndImport {
        title: state.strings.create_widget_and_import.clone(),
    });
    specs.push(ItemSubCommandSpec::MapFoldersAsWidgets {
        title: state.strings.map_folder_as_widget.clone(),
    });
    specs
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum BackgroundLocation {
    Desktop,
    Folder(String),
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum BackgroundSubCommandSpec {
    OrganizeDesktopNow { title: String },
    CreateManagedWidget { title: String },
    ToggleAllWidgets { title: String },
    DisplayRecovery { title: String },
    Separator,
    MapCurrentFolderAsWidget { folder_path: String, title: String },
    OpenSettings { title: String },
}

pub fn build_background_subcommand_specs(
    state: &ShellMenuState,
    location: &BackgroundLocation,
) -> Vec<BackgroundSubCommandSpec> {
    match location {
        BackgroundLocation::Desktop => {
            let mut entries = vec![
                BackgroundSubCommandSpec::CreateManagedWidget {
                    title: state.strings.create_managed_widget.clone(),
                },
                BackgroundSubCommandSpec::OrganizeDesktopNow {
                    title: state.strings.organize_desktop_now.clone(),
                },
                BackgroundSubCommandSpec::ToggleAllWidgets {
                    title: state.strings.toggle_all_widgets.clone(),
                },
            ];
            if let Some(title) = &state.hidden_display_widgets {
                entries.push(BackgroundSubCommandSpec::DisplayRecovery {
                    title: title.clone(),
                });
            }
            entries.push(BackgroundSubCommandSpec::Separator);
            entries.push(BackgroundSubCommandSpec::OpenSettings {
                title: state.strings.open_settings.clone(),
            });
            entries
        }
        BackgroundLocation::Folder(folder_path) => {
            let mut specs = Vec::with_capacity(2);
            if !state.suppress_file_operations {
                specs.push(BackgroundSubCommandSpec::MapCurrentFolderAsWidget {
                    folder_path: folder_path.clone(),
                    title: state.strings.map_current_folder_as_widget.clone(),
                });
            }
            specs.push(BackgroundSubCommandSpec::OpenSettings {
                title: state.strings.open_settings.clone(),
            });
            specs
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct PrimaryOwnerRecord {
    pub channel: DistributionChannel,
    pub pid: u32,
}

pub fn parse_primary_owner_payload(payload: &str) -> Option<PrimaryOwnerRecord> {
    let mut channel = None;
    let mut pid = 0u32;
    for raw_line in payload.split('\n') {
        let line = raw_line.trim_end_matches('\r');
        let Some((k, v)) = line.split_once('=') else {
            continue;
        };
        let key = k.trim();
        let val = v.trim();
        match key {
            "channel" => channel = DistributionChannel::from_label(val),
            "pid" => {
                if let Ok(parsed) = val.parse::<u32>() {
                    pid = parsed;
                }
            }
            _ => {}
        }
    }
    let ch = channel?;
    if pid == 0 {
        return None;
    }
    Some(PrimaryOwnerRecord { channel: ch, pid })
}

pub fn serialize_shell_ipc_command(
    request_id: Option<&str>,
    action: &str,
    target_widget_id: Option<&str>,
    paths: &[String],
) -> String {
    let mut json = String::with_capacity(128 + paths.len() * 64);
    json.push_str("{\"schemaVersion\":1,\"action\":");
    json.push_str(&escape_json_string(action));
    if let Some(id) = request_id {
        json.push_str(",\"requestId\":");
        json.push_str(&escape_json_string(id));
    }
    json.push_str(",\"targetWidgetId\":");
    match target_widget_id {
        Some(id) if !id.is_empty() => json.push_str(&escape_json_string(id)),
        _ => json.push_str("null"),
    }
    json.push_str(",\"paths\":[");
    for (idx, path) in paths.iter().enumerate() {
        if idx > 0 {
            json.push(',');
        }
        json.push_str(&escape_json_string(path));
    }
    json.push_str("]}");
    json
}

/// Pure filesystem folder check: `SFGAO_FILESYSTEM` (0x40000000) + `SFGAO_FOLDER` (0x20000000)
/// and NOT `SFGAO_STREAM` (0x00400000, which marks `.zip` / `.cab` archive folders).
pub const ATTR_FILESYSTEM: u32 = 0x4000_0000;
pub const ATTR_FOLDER: u32 = 0x2000_0000;
pub const ATTR_STREAM: u32 = 0x0040_0000;

pub fn is_pure_filesystem_folder_attrs(attrs: u32) -> bool {
    (attrs & (ATTR_FILESYSTEM | ATTR_FOLDER)) == (ATTR_FILESYSTEM | ATTR_FOLDER)
        && (attrs & ATTR_STREAM) == 0
}

pub fn normalize_fs_path_for_compare(path: &str) -> String {
    let mut normalized = path.trim().replace('/', "\\");
    while normalized.len() > 3 && normalized.ends_with('\\') {
        normalized.pop();
    }
    normalized
}

pub fn paths_equal_ci(left: &str, right: &str) -> bool {
    let a = normalize_fs_path_for_compare(left);
    let b = normalize_fs_path_for_compare(right);
    a.eq_ignore_ascii_case(&b) || a.to_lowercase() == b.to_lowercase()
}

pub fn is_safe_scope_token(value: &str) -> bool {
    !value.is_empty() && value.len() <= 32 && value.bytes().all(|b| b.is_ascii_hexdigit())
}

pub fn is_safe_pipe_name(value: &str) -> bool {
    is_safe_kernel_name(value, "DeskBox_Shell_Ipc_")
}

pub fn is_safe_kernel_name(value: &str, required_prefix: &str) -> bool {
    value.starts_with(required_prefix)
        && value.len() <= 128
        && value
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || b == b'_' || b == b'-')
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn orders_mru_first_and_truncates_beyond_twelve_with_more_entry() {
        let mut widgets = Vec::new();
        for idx in 1..=14 {
            widgets.push(FileWidgetTarget {
                id: format!("w-{idx}"),
                name: format!("格子 {idx}"),
            });
        }
        let mut state = ShellMenuState::default_for_lang(0x0804);
        state.widgets = widgets;
        state.mru_widget_id = Some("w-9".to_string());

        let specs = build_item_subcommand_specs(&state);
        // 12 direct widgets + 1 More + 1 Separator + 1 Create + 1 Map = 16
        assert_eq!(specs.len(), 16);
        assert_eq!(
            specs[0],
            ItemSubCommandSpec::SendToWidget {
                widget_id: "w-9".to_string(),
                title: "格子 9".to_string(),
            }
        );
        assert_eq!(
            specs[1],
            ItemSubCommandSpec::SendToWidget {
                widget_id: "w-1".to_string(),
                title: "格子 1".to_string(),
            }
        );
        assert_eq!(
            specs[12],
            ItemSubCommandSpec::MoreWidgets {
                title: "更多格子…".to_string(),
            }
        );
        assert_eq!(specs[13], ItemSubCommandSpec::Separator);
    }

    #[test]
    fn omits_separator_when_no_active_widgets_exist() {
        let state = ShellMenuState::default_for_lang(0x0409);
        let specs = build_item_subcommand_specs(&state);
        assert_eq!(
            specs,
            vec![
                ItemSubCommandSpec::CreateWidgetAndImport {
                    title: "New widget & import".to_string(),
                },
                ItemSubCommandSpec::MapFoldersAsWidgets {
                    title: "Map as widget".to_string(),
                },
            ]
        );
    }

    #[test]
    fn builds_desktop_and_folder_background_menus() {
        let state = ShellMenuState::default_for_lang(0x0804);
        let desktop_specs = build_background_subcommand_specs(&state, &BackgroundLocation::Desktop);
        assert_eq!(desktop_specs.len(), 5);
        assert_eq!(
            desktop_specs[0],
            BackgroundSubCommandSpec::CreateManagedWidget {
                title: "新建格子".to_string(),
            }
        );
        assert_eq!(
            desktop_specs[1],
            BackgroundSubCommandSpec::OrganizeDesktopNow {
                title: "桌面整理".to_string(),
            }
        );
        assert_eq!(desktop_specs[3], BackgroundSubCommandSpec::Separator);

        let folder_specs = build_background_subcommand_specs(
            &state,
            &BackgroundLocation::Folder("D:\\Projects\\Demo".to_string()),
        );
        assert_eq!(folder_specs.len(), 2);
        assert_eq!(
            folder_specs[0],
            BackgroundSubCommandSpec::MapCurrentFolderAsWidget {
                folder_path: "D:\\Projects\\Demo".to_string(),
                title: "映射为格子".to_string(),
            }
        );
    }

    #[test]
    fn suppress_file_operations_defaults_false_and_accepts_only_booleans() {
        let absent =
            ShellMenuState::from_json_str(r#"{"channel":"Direct","enabled":true}"#, 0x0409)
                .expect("state without the field");
        assert!(!absent.suppress_file_operations);

        let suppressed = ShellMenuState::from_json_str(
            r#"{"channel":"Direct","enabled":true,"suppressFileOperations":true}"#,
            0x0409,
        )
        .expect("state with the field");
        assert!(suppressed.suppress_file_operations);

        // A malformed value must not hide the menu on its own.
        let malformed = ShellMenuState::from_json_str(
            r#"{"channel":"Direct","enabled":true,"suppressFileOperations":"yes"}"#,
            0x0409,
        )
        .expect("state with a malformed field");
        assert!(!malformed.suppress_file_operations);
    }

    #[test]
    fn suppressed_host_drops_map_current_folder_and_keeps_the_rest() {
        let mut state = ShellMenuState::default_for_lang(0x0804);
        state.suppress_file_operations = true;

        let folder_specs = build_background_subcommand_specs(
            &state,
            &BackgroundLocation::Folder("D:\\Projects\\Demo".to_string()),
        );
        assert_eq!(
            folder_specs,
            vec![BackgroundSubCommandSpec::OpenSettings {
                title: "设置".to_string(),
            }]
        );

        // The desktop background menu has no file-moving entry, so it is unchanged.
        let desktop_specs = build_background_subcommand_specs(&state, &BackgroundLocation::Desktop);
        assert_eq!(desktop_specs.len(), 5);
    }

    #[test]
    fn parses_primary_owner_and_folder_attrs() {
        let payload = "channel=Store\r\npid=4321\r\nroot=C:\\Users\\demo\\.deskbox\r\n";
        assert_eq!(
            parse_primary_owner_payload(payload),
            Some(PrimaryOwnerRecord {
                channel: DistributionChannel::Store,
                pid: 4321,
            })
        );

        assert!(is_pure_filesystem_folder_attrs(
            ATTR_FILESYSTEM | ATTR_FOLDER
        ));
        assert!(!is_pure_filesystem_folder_attrs(
            ATTR_FILESYSTEM | ATTR_FOLDER | ATTR_STREAM
        ));
        assert!(!is_pure_filesystem_folder_attrs(ATTR_FILESYSTEM));
    }

    #[test]
    fn serializes_ipc_command_roundtrip() {
        let encoded = serialize_shell_ipc_command(
            Some("00000000-0000-0000-0000-000000000001"),
            "send_to_widget",
            Some("w-42"),
            &["C:\\Users\\Alice\\Desktop\\Report.pdf".to_string()],
        );
        let parsed = parse_json(&encoded).expect("valid command json");
        assert_eq!(
            parsed.get("requestId").and_then(JsonValue::as_str),
            Some("00000000-0000-0000-0000-000000000001")
        );
        assert_eq!(
            parsed.get("action").and_then(JsonValue::as_str),
            Some("send_to_widget")
        );
        assert_eq!(
            parsed.get("targetWidgetId").and_then(JsonValue::as_str),
            Some("w-42")
        );
        let paths = parsed.get("paths").and_then(JsonValue::as_array).unwrap();
        assert_eq!(
            paths[0].as_str(),
            Some("C:\\Users\\Alice\\Desktop\\Report.pdf")
        );
    }

    #[test]
    fn escapes_ampersand_mnemonics_in_send_to_widget_titles() {
        let mut state = ShellMenuState::default_for_lang(0x0409);
        state.widgets = vec![
            FileWidgetTarget {
                id: "w-rd&1".to_string(),
                name: "R&D".to_string(),
            },
            FileWidgetTarget {
                id: "w-ops".to_string(),
                name: "Design & Docs & Specs".to_string(),
            },
        ];

        let specs = build_item_subcommand_specs(&state);
        assert_eq!(
            specs[0],
            ItemSubCommandSpec::SendToWidget {
                widget_id: "w-rd&1".to_string(),
                title: "R&&D".to_string(),
            }
        );
        assert_eq!(
            specs[1],
            ItemSubCommandSpec::SendToWidget {
                widget_id: "w-ops".to_string(),
                title: "Design && Docs && Specs".to_string(),
            }
        );
    }
    #[test]
    fn recovery_is_conditional_and_only_on_desktop() {
        let parse = |text: &str| ShellMenuState::from_json_str(text, 0x409).unwrap();
        let has = |state: &ShellMenuState, location: &BackgroundLocation| {
            build_background_subcommand_specs(state, location)
                .iter()
                .any(|e| matches!(e, BackgroundSubCommandSpec::DisplayRecovery { .. }))
        };
        let state = parse(r#"{"hiddenDisplayWidgets":"View hidden widgets (2)"}"#);
        assert!(has(&state, &BackgroundLocation::Desktop));
        assert!(!has(
            &state,
            &BackgroundLocation::Folder("sample".to_string())
        ));
        assert!(!has(&parse("{}"), &BackgroundLocation::Desktop));
        assert!(!has(
            &parse(r#"{"hiddenDisplayWidgets":false}"#),
            &BackgroundLocation::Desktop
        ));
    }
}
