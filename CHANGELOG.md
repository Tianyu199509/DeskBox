# Changelog

## 1.6.3 - Unreleased

### English

#### Widget Studio & Custom Widgets

- **Discuss, compare, and remix before editing.** Ask Studio to explain a widget or compare design options without changing your current draft. You can also preview card, two-column, and paged layouts side by side, combine widgets, or three-way merge official template updates.
- **Reference images and longer sessions.** Attach reference images when using vision-capable models to guide styling and layout, with automatic capability detection and manual overrides. Longer conversations automatically compact older context with paginated history, Markdown tables and lists, and recent-draft resumption.
- **Inline manual editing and verified previews.** Click elements directly in the preview to edit text, styles, bindings, and order without spending tokens, or send the selection back to chat. Studio inspects drafts across sizes and themes, replays interactions in an isolated preview, and repairs layout or script issues automatically.
- **Editable tables, local JSON sources, and MCP Todo sync.** Custom Widgets now support responsive editable tables with search, sorting, totals, and Excel/CSV/JSON paste import, alongside local JSON file or command data sources (command sources in the Direct edition) that retain the last valid reading on transient failures. External MCP agents can refine staged previews and sync tasks with your Todo widget under per-request or 15-minute session approval.

#### Weather & Built-in Widgets

- **Adaptive Weather layouts and Cirrus artwork.** Weather adds Auto, Mini, Compact, Wide, and Expanded layouts with a unified header, hourly precipitation outlook, scrollable 7-day forecasts, and hover advice. A new Cirrus icon style joins the widget's look options.
- **Saved places and offline-first city search.** Save up to 10 locations with custom aliases, switch locations independently per Weather widget, and search cities offline-first across multiple languages. Added an explicit IP-location consent toggle and improved provider fallback and refresh reliability.
- **Music, Glance, Search, and Clipboard upgrades.** Music adds one-click auto-detection for QQ Music, KuGou, and NetEase Cloud Music local lyrics caches, plus an opt-in switch for live WASAPI audio-loopback spectrum analysis. Glance adds adaptive or fixed text color, Global Search supports Lertaro (Everything-compatible IPC), and Clipboard clarifies independent recording state when toggling the widget.

#### Files, Context Menus & Explorer Integration

- **Windows 11-style file context menus.** File widgets now offer a modernized Windows 11-style context menu with a quick-action toolbar (icons, labels, or list) and discovered app extensions. You can reorder, hide, and preview menu items directly in Settings.
- **Third-party archive tools and legacy ZIP encoding.** Compress and extract directly with installed Bandizip, 7-Zip, WinRAR, or NanaZip (falling back to DeskBox's built-in handler) from a new preference in Settings. Legacy non-UTF-8 ZIP archives now decode filenames properly using the system ANSI code page.
- **File Explorer and desktop right-click menu.** Use the DeskBox context menu in File Explorer to send selected files to a widget, import them into a new widget, or map a folder as a widget. Desktop background commands are also available directly from the menu.
- **Automatic shortcut updates.** When app updates leave new shortcuts on the desktop, DeskBox can automatically update matching shortcuts inside your file widgets and clean up the desktop duplicates.

#### Personalization, Settings & Storage

- **Widget style presets and cleaner Settings.** Personalization adds quick widget style presets (Solid, Mica, Frosted glass, and Transparent) previewed over your real desktop wallpaper, with save and undo support. A global "Show advanced settings" toggle keeps everyday pages uncluttered while keeping customized options active.
- **Interactive Displays preview and custom widget cards.** The Displays page now shows an interactive monitor layout with optional widget position overlays, display identification, and a shortcut to Windows display settings. Custom widgets in Settings appear as responsive preview cards with confirmed quick delete.
- **Unified Storage Overview and data migration.** Manage all four storage locations (file widgets, app and feature data, automatic backups, and exports) in one place with path-overlap and cloud-sync safeguards. You can migrate app and feature data to another local drive with verification, safe legacy-copy cleanup, and offline-drive prompts.
- **Turkish language support.** DeskBox's interface, installer, onboarding, and all 14 official widget templates are now localized into Turkish, bringing total supported languages to 14.

#### Direct Edition, Startup & Performance

- **Signed installers and elevated-window hotkeys.** Direct installers and DeskBox binaries now ship with Authenticode signatures and publisher verification. When installed under `Program Files`, global hotkeys and `Alt+V` Quick Paste continue working even while an administrator window has focus.
- **Flexible auto-start modes and update routes.** Choose Automatic, Fast (Scheduled Task), or Compatible (Windows Startup Apps) auto-start with startup timing diagnostics and one-click repair. Direct updates now support automatic and manual download route switching when a route slows down.
- **Unified idle memory reclaim controls.** Idle working-set compaction and idle cache cleanup now share the same delay options (Off, 10 seconds to 15 minutes), defaulting to 10 seconds and 15 minutes respectively. Immediate reclaims now wait when you are actively interacting with widgets.

#### Fixes & Stability

- **Drag-and-drop and file widget reliability.** Unified file drag sessions and fixed Windows 10 inbound/outbound drag visuals, incomplete multi-select drops, stack exit animations, Quick Capture virtual-file drops, and tab-strip overflow hit-testing. Added safer file-widget deletion/hiding guards, optional file scrollbars, optional mapped-folder shortcut syncing, and better long-path shortcut handling.
- **Multi-display, Show Desktop, and window layering.** Improved hardware-based monitor identification so layouts and bindings recover cleanly after display re-enumeration or wake. Fixed Show Desktop layer restoration, added per-display vs. all-display click-to-raise options, preserved compact hover anchoring, and strengthened tray icon recovery after Explorer restarts.
- **Backup, cloud sync, and data safety.** Kept newer-schema Todo and Clipboard stores read-only to prevent downgrade overwrites, switched scoped restore replace mode to copy-before-delete, and ensured failed WebDAV uploads remove partial remote files without logging passwords. Hardened recovery snapshot scanning, atomic legacy settings migration, and Excel cell-length clamping for Todo `.xlsx` exports.
- **Runtime, media, and startup hardening.** Isolated external app launches from DeskBox's process environment to avoid inherited environment conflicts, and fixed Music playback/cover state, Glance transitions, and System Monitor's `topProcessCount` and sparkline history. Improved shutdown guards, notification callbacks, and settings IPC disconnect handling.

### 中文

#### 组件工坊与自定义组件

- **先讨论、比方案再修改。** 可以先让工坊解释当前格子或给出多套设计思路，讨论期间不改动现有版本。支持同屏对比重点卡片、自适应双栏与分页方案，也支持组合其他格子或三方合并官方模板更新。
- **参考图辅助创作与长对话续编。** 使用支持视觉理解的模型时可直接附上参考图辅助排版与配色，支持自动识别或手动开关模型看图能力。长对话会自动压缩早期上下文，支持分页查看历史、Markdown 表格与列表渲染及继续未完成草稿。
- **预览内直接手动编辑与自动核验。** 可在预览中直接点选元素修改内容、样式、数据绑定与顺序，无需消耗 Token，也能带着选中项回到对话继续调整。工坊会在多尺寸与深浅主题下自动检查布局并在隔离预览中验证交互，发现问题时自动修复。
- **可编辑表格、本地 JSON 数据源与 MCP 待办同步。** 自定义组件新增响应式可编辑表格（支持搜索、排序、合计及 Excel/CSV/JSON 粘贴导入），以及支持短暂读取失败时保留上次有效数据的本地 JSON 文件/命令来源（命令来源适用于直装版）。外部 MCP Agent 可接着暂存预览继续微调，并经单次或 15 分钟会话授权同步待办任务。

#### 天气与功能组件

- **全新自适应天气布局与「云光」风格。** 天气组件新增自动、迷你、紧凑、横向精简与综合预报五种布局，统一顶部信息栏，补齐逐小时降水概率、可滚动七天预报与悬停生活建议。同时新增「云光」图标样式。
- **常用地点管理与本地优先多语搜索。** 支持最多保存 10 个常用地点与自定义别名，各天气格子可独立切换地点，并采用本地优先的多语言城市搜索。新增 IP 粗略定位显式授权开关，同时优化多数据源回退与刷新稳定性。
- **音乐、时光、搜索与剪贴板增强。** 音乐组件支持一键自动识别 QQ 音乐、酷狗与网易云音乐的本地歌词缓存目录，并新增 WASAPI 实时音频频谱分析开关。时光组件新增自适应或固定文字颜色，全局搜索支持接入 Lertaro（兼容 Everything IPC），剪贴板开关与独立记录状态提示更清晰。

#### 文件格子、右键菜单与资源管理器集成

- **Windows 11 风格右键菜单与自定义。** 文件格子升级为 Windows 11 风格现代右键菜单，支持快捷操作栏（仅图标、图标和文字或纵向列表）及已发现的应用扩展。可在设置中自由调整命令顺序、隐藏项目并实时预览效果。
- **集成第三方压缩工具与旧版 ZIP 编码修复。** 可在设置中优先调用本机已安装的 Bandizip、7-Zip、WinRAR 或 NanaZip 完成压缩与解压，不可用时自动回退内置引擎。旧版非 UTF-8 编码的 ZIP 文件名现会按系统 ANSI 代码页正确解码。
- **资源管理器与桌面右键菜单。** 在文件资源管理器右键文件或文件夹即可「发送到 DeskBox」、新建格子并导入或将文件夹直接映射为格子。桌面空白处右键同样提供显隐格子、新建格子与桌面整理快捷入口。
- **快捷方式自动更新。** 当应用升级在桌面或公共桌面残留新快捷方式时，可自动原位更新文件格子内已有快捷方式并清理桌面残留。

#### 个性化、设置中心与存储管理

- **格子样式预设与渐进式设置。** 「个性化」新增纯色、云母、磨砂玻璃与全透明四组快捷样式预设，支持叠合当前真实桌面壁纸预览，并可一键保存个人样式或撤销。新增全局「显示高级设置」开关，让日常页面更清爽，关闭后已修改的高级项仍继续生效。
- **交互式显示器预览与自定义组件卡片。** 「显示器」页面新增交互式屏幕排列预览，支持叠加显示格子位置、标识屏幕及快速跳转 Windows 显示设置。设置中的自定义组件改以响应式预览卡片展示，并支持带二次确认的快速删除。
- **统一存储总览与软件数据迁移。** 集中管理文件收纳、软件与功能数据、自动备份及导出四处路径，内置路径重合与网盘同步冲突校验。支持将软件与功能数据校验迁移至其他本地磁盘，保留临时旧副本供确认后一键清理，并在目标盘离线时提供恢复提示。
- **新增土耳其语支持。** 应用界面、安装程序、首次引导及全部 14 款官方组件模板现已完整支持土耳其语，累计支持语言增至 14 种。

#### 直装版签名、启动与性能优化

- **安装包代码签名与管理员窗口快捷键。** 官网直装版安装包及 DeskBox 自有程序全面加入 Authenticode 发布者签名验证。安装至 `Program Files` 后，即使管理员权限窗口处于前台，全局快捷键与 `Alt+V` 快捷粘贴仍可正常生效。
- **多模式自启诊断与更新线路切换。** 自启设置支持自动、快速启动（计划任务）与兼容启动（Windows 启动应用），附带自启耗时诊断与一键修复。直装版更新下载缓慢时支持自动或手动切换下载线路。
- **统一空闲内存回收时机。** 「空闲时压缩内存占用」与「空闲缓存回收」统一使用同一组时长选项（关闭、10 秒至 15 分钟），分别默认 10 秒与 15 分钟，且在用户操作或动画播放期间自动避让。

#### 修复与稳定性提升

- **拖拽与文件格子稳定性。** 统一文件拖拽会话，修复 Windows 10 拖入/拖出预览图异常、多选缺项误拖、叠放退出动画残留、随记拖入虚拟文件丢失及分组标签栏溢出区命中偏差。新增文件格子删除/隐藏防误触保护、可选文件滚动条、可选外部映射快捷方式同步与长路径快捷方式处理优化。
- **多显示器、显示桌面与窗口层级。** 改用硬件级显示器标识，屏幕重新枚举或唤醒后可完整恢复布局与绑定关系。修复「显示桌面」后的窗口层级恢复，新增点击抬升当前屏幕或所有屏幕格子的选项，修正紧凑模式悬停锚点并增强资源管理器重启后的托盘图标自愈。
- **备份、云同步与数据安全。** 为高版本待办与剪贴板数据增加只读保护防止降级覆盖，分域替换恢复改为先复制后删除，WebDAV 上传失败时自动清理半成品文件且日志不输出密码。加固恢复快照扫描、原子化配置迁移及待办导出 `.xlsx` 时的单元格长度限制。
- **运行时、媒体与启动加固。** 外部应用启动改为隔离纯净用户环境，修复音乐播放/封面状态、时光过渡动画及系统监控 `topProcessCount` 与趋势图历史保留问题。同时加固提前退出保护、通知回调与设置伴侣进程断连处理。

## 1.6.2 - 2026-11-25

### English

#### New features

- **Desktop Search widget returns.** A redesigned desktop Search widget with adaptive Micro, Compact Bar, Medium, and Large layouts. Type `+ ` to add a todo, `; ` to capture a quick note, `> ` to run a command, or enter an expression to calculate directly; optionally display pinned/recent searches and recently opened items with an auto-blur privacy mask on pointer exit.
- **Standalone Quick Paste (`Alt+V`).** Global clipboard capture and the `Alt+V` Quick Paste popup can now run independently without keeping a Clipboard widget on the desktop.
- **Refined menu acrylic & text contrast.** Context menus and transient flyouts adopt theme-aware acrylic surfaces and cleaner text shadows for better legibility across light and dark wallpapers.

#### Fixes & Performance

- **Instant `F7` icon reveal, zero-flash wake & gentler memory trimming.** Preserves visible first-screen file icons and warm compressed icon bytes across hidden states so `F7` / double-click wake displays icons immediately instead of reloading row by row; relaxes working-set trim thresholds to eliminate hover and short-hide page-fault stalls, pre-applies wipe clips and extends DWM commit grace to prevent first-frame wake flashes, restores custom/panoramic backgrounds on wake, stops Glance photo blink on desktop refresh, and narrows fullscreen occlusion checks to exclusive fullscreen and presentation mode.
- **Capsule Z-order, stack popovers & zero-ghost batch hide.** Keeps expanded capsules above lower-row collapsed capsules across desktop clicks and group restacks while blocking pointer-through hover activation from occluded widgets; cancels deferred layer-restore timers and suppresses `SWP_SHOWWINDOW` during layer demotion so hidden capsules never reappear on the desktop; fixes unactivated stack popover outside-click light-dismiss, post-context-menu rename focus grace, and close-button interaction-lease leaks.
- **Reliable rename, Custom Widget `<input>` focus & Todo `All`-view reordering.** Fixed unresponsive Rename/Edit actions and IME composition interruptions across files, folders, stacks, stack popovers, widget titles, Todo items, and Quick Capture notes in desktop-pinned mode; added host keyboard activation, smart-capsule collapse protection, and live retained-patch updates while typing or composing CJK IME in Custom Widget `<input>` / `<textarea>` controls; fixed Todo drag-to-reorder in the `All` filter so active and completed partitions reorder independently without snapping back.
- **Clipboard image copy, non-ASCII / `.lnk` / Store launch & Windows 10 stability.** Fixed NativeAOT WinRT marshaling failures when copying Clipboard History images, probing `System.Kind`, and formatting system traditional calendars; fixed "The directory name is invalid" errors when invoking Shell context-menu commands in non-ASCII/CJK folders, opening `.lnk` shortcuts with quoted working directories, or launching Microsoft Store virtualized `LocalCache` files (while preserving NTFS symlinks and junctions); resolved Windows 10 `DesktopAcrylicController` cross-compositor crashes, Windows 10 solid-backdrop theme contrast, Quick Capture popout/double-tap crashes, companion IPC UI-thread shutdown hangs (`0x8001010E`) and false restore failure prompts, manual-launch startup settling waits, UIPI-elevated foreground hook false alarms, 65-second AI co-creation keep-alive drops, and Smart App Control / policy-block installer diagnostics.
- **Out-of-process pickers & resilient diagnostics.** Moved folder and file open pickers into the isolated out-of-process native proxy (with dark-theme sync and automatic cleanup on host exit) so slow network drives or Shell extensions never freeze DeskBox; fixed desktop-floor Z-order restacking storms above wallpaper helpers, Recycle Bin probe stalls, Workshop desktop-placement animation races, capsule drag/cancel-merge jumps, and added a 15-second standalone emergency fallback when exporting diagnostics bundles.

### 中文

#### 新功能

- **桌面搜索组件回归。** 全新设计自适应微尺寸图标、紧凑横条、中等卡片与大尺寸面板布局；支持输入 `+ ` 快速新建待办、`; ` 快速记录随记、`> ` 执行快捷指令或直接输入算式求值，可选展示搜索历史与最近打开项目，并支持指针离开自动模糊的桌面隐私遮罩。
- **快捷粘贴弹窗（`Alt+V`）支持独立运行。** 无需在桌面常驻剪贴板格子，即可单独开启全局剪贴板采集与 `Alt+V` 快捷粘贴弹窗。
- **菜单亚克力质感与文字可读性优化。** 应用内右键菜单与弹出浮层升级主题自适应亚克力背景与清晰文字阴影，深浅色壁纸下阅读更舒适。

#### 修复与性能优化

- **`F7` 唤起图标秒显、零闪烁唤醒与内存回收调优。** 隐藏期间保留展开态文件格子首屏可见图标与热区压缩缓存，按 `F7` 或双击桌面唤起时第 0 帧即带齐图标不再逐排蹦出；回调工作集裁剪静默阈值以消除日常悬停与短时切换的缺页卡顿，修复唤起首帧闪烁、自定义/全景背景丢失与桌面右键刷新时时光格子照片闪白，并将全屏遮挡判定收窄至独占全屏与演示模式。
- **胶囊展开层级、叠放弹窗外点收起与批量隐藏零残留。** 多排胶囊上下排列时展开面板始终压住下方未展开胶囊且点击桌面不掉层，阻断被遮挡胶囊悬停穿透串点；批量隐藏时取消延迟层恢复定时器并禁止隐藏态层降级重新点亮窗口，彻底根除隐藏后个别胶囊残留桌面；修复叠放弹窗点击外部不自动收起、右键菜单重命名瞬态误关及关闭按钮交互锁泄漏。
- **重命名、自定义组件 `<input>` 焦点与待办「全部」拖拽全面修复。** 修复桌面钉住模式下文件、文件夹、叠放标题、叠放弹窗内项目、盒子标题、待办事项及随记点击「重命名 / 编辑」无反应或输入法选词中断的问题；补齐自定义组件输入框点击获焦、打字期智能胶囊防自动收起与输入法组词期原地局部刷新保护；修复待办「全部」视图下无法上下拖拽调整顺序及已完成分区排序回弹的问题。
- **剪贴板图片复制、中文目录右键打开与 Windows 10 / 商店版稳定性加固。** 修复 NativeAOT 下剪贴板历史点击图片复制失效、`System.Kind` 探测异常及和历/伊斯兰历等系统传统历法空白；修复含中文路径的系统右键菜单、带双引号起始目录的 `.lnk` 快捷方式及微软商店版 `LocalCache` 虚拟化路径打开时报「目录名称无效」（同时完整保留用户 NTFS 符号链接与目录联接）；根治 Windows 10 点击开始菜单收起胶囊触发的跨 `Compositor` 闪退、Windows 10 纯色回退深浅色错位、随记双击与独立小窗关闭闪退、设置伴侣进程触发重启/更新时的 `0x8001010E` 5 秒卡死与误报恢复失败、手动启动白等 5 秒、管理员前台窗口触发的钩子误重绑、工坊 AI 二创 65 秒断流，以及 Windows 安全策略拦截更新安装器时的明确指引。
- **彻底解决选目录/选文件假死与应急诊断加固。** 将文件夹与文件打开选择器迁入独立原生代理进程（同步深色主题并在宿主退出时自动清理），避免第三方外壳扩展或慢速网络盘卡死主界面；修复特定壁纸辅助窗口下的桌面底层反复重排、回收站状态探测卡顿、工坊新建组件放置桌面动画闪退、智能胶囊拖拽/取消合并跳变，并为一键导出诊断包增加 15 秒独立应急导出兜底。

## 1.6.0 - 2026-11-23

### English

#### New features

- **Declarative Custom Widgets, QuickJS Script Sandbox & Widget Studio.** Build, customize, and share native WinUI 3 desktop widgets with zero WebView overhead. Interactive widgets pair declarative UI (`manifest.json`) with an air-gapped QuickJS script sandbox (`logic.js`) enforced by strict instruction-count, wall-clock, and memory quotas plus per-widget capability gates (Internet, LAN/localhost, clipboard/system, local files, command execution). Widget Studio supports three authoring channels — **Direct API (BYOK)**, **External Coding Agents** (`--mcp` stdio bridge & CLI skills with native **host approval and stage-and-preview confirmation** before applying changes), and **zero-setup Web AI prompt handoff** — alongside **14 localized official templates across 13 languages** (System Monitor with CPU/RAM/GPU/VRAM/Top Processes/Drives plus Recycle Bin drop target and Search launcher, AI Usage Monitor, Pomodoro & Sedentary Posture Guardian, Statutory Holiday & Payday Countdown, World Clock with 24-hour meeting scrubber, Ambient Focus noise mixer, Dev Toolbox, Quick Actions Hub, Weather Desk, Todo Agenda, and more), ECDSA P-256 signed remote catalog/prompt updates, `.dbxwidget` import/export, and `deskbox://` deep links.
- **Clipboard History widget, global Quick Paste popup (`Alt+V`) & offline image OCR.** Capture text, HTML/RTF, images, files, and color swatches with instant search, a keyboard-first `Alt+V` Quick Paste popup that pastes directly back into the active window, on-device offline image OCR for indexing and extracting text from screenshots, built-in text transforms, optional webpage URL title fetching (off by default, skipping one-time auth and internal links), pinning, and per-app exclusion rules. Uses keyed HMAC-SHA256 deduplication, content-addressed externalization for large entries, automatic local DPAPI encryption and UI masking for sensitive secrets, and optional decrypted portable export for cross-PC migration.
- **Unified Global Search popup (`Alt+D`) & standalone Search widget retirement.** Adds a built-in instant calculator, quick command palette, one-keystroke web search fallback, and Recommendation Edit Mode with custom app folders, multi-select drag-to-reorder, and batch hide/unhide. The standalone desktop Search widget smoothly retires in favor of the unified global search popup.
- **Widget Groups, Desktop Organization workbench & window layering.** Combine any widget types into tabbed groups with connected Windows 11 tabs or equal-width tabs, overflow scroll arrows and `Ctrl+Wheel` pan, spring-animated tab reordering, native acrylic merge/detach placement previews, and reliable inactive-tab detaching and merge-undo. Reworked Desktop Organization around a dedicated preview-and-routing workbench with per-widget file rules, custom extension/exclusion filters, automatic background filing for newly settled desktop files, and history review, plus a choice between desktop-pinned bottom layering and normal window layering.
- **Todo, QuickCapture, Music & Glance upgrades.** Todo adds natural-language date/time/recurrence input (English & Chinese), full-text search, an overdue bar with one-click reschedule and undo, batch checklist paste, bidirectional Todo ↔ QuickCapture conversion, and task export. QuickCapture adds an independent popout pinned note window, multi-note merge with undo, IME-safe inline composer shortcuts (`Enter` to save, `Ctrl+Enter` / `Shift+Enter` for newline), Markdown list continuation, and live folder mirror sync. Music adds real-time audio spectrum visualization and synchronized scrolling lyrics via LRCLIB and local `.lrc` files; Glance adds multiple face styles and holiday/agenda integration.
- **Unified file drag-and-drop & elevated-session outbound drag.** Streamlined file drag behavior under a single unified setting with a master drag-and-drop result hint toggle covering inbound and outbound drops (including Explorer optimized moves) and a Windows 10 Move-mode `Ctrl`-to-copy modifier hint. When DeskBox runs elevated above a standard Explorer shell, dragging files out of widgets automatically switches to a cursor-tracked pointer drag engine with lexical cycle protection.

#### Fixes & Architecture

- **Isolated companion processes & native host services.** Settings (`--settings`) and Widget Studio (`--studio`) run in short-lived companion processes over current-user authenticated named-pipe IPC so all UI memory is reclaimed immediately on close, paired with out-of-process `DeskBox.ThumbnailProxy.exe` Shell thumbnail extraction and resilient media session proxy recovery. Replaced `EverythingSdk.dll` and `H.NotifyIcon` with a zero-dependency native IPC client and self-drawn Win32 tray host, and included the statically linked `deskbox_qjs.dll` QuickJS sandbox module in Direct and Store Native AOT audits.
- **Windows 10 motion smoothness & Z-order hardening.** Preserves frosted acrylic during widget drag, resize, and hover-expand on physical GPUs while automatically simplifying controller acrylic during motion on software/remote sessions (Hyper-V, RDP, WARP) or sustained frame overruns; eliminates `F7` quick-reveal band-split delays and callback-reentrant window activation races.
- **Resilient Store persistence, backup safety & diagnostics.** Microsoft Store builds store settings and widget data under `%UserProfile%\DeskBox\.appdata` so MSIX package resets or reinstalls never wipe user data. Portable backup restores from untrusted foreign archives automatically strip machine-bound credentials and high-risk custom widget permissions, unknown future schema fields are preserved non-destructively on load/save, and privacy-filtered diagnostics bundles preserve valid Studio archive JSON/JS structure while redacting personal paths and secrets.
- **Dual licensing.** Adopted a Dual-Licensing model starting in 1.6.0 (`GPL-3.0-only` + Commercial License, see `LICENSING.md`) with an explicit copyleft exemption for independent `.dbxwidget` custom widgets and trademark reservation.
- **Upgrade note:** Profiles that create Custom Widgets or Clipboard History widgets in 1.6.0 should not be downgraded to 1.5.9 or earlier, as older builds do not recognize these widget types and would omit them on save. Back up your configuration before testing older versions.

### 中文

#### 新功能

- **声明式自定义组件、QuickJS 隔离脚本沙箱与组件工坊（Widget Studio）。** 基于原生 WinUI 3 渲染引擎打造桌面组件（零 WebView 常驻开销）；交互式组件可通过隔离的 QuickJS 脚本沙箱（`logic.js`）编写状态逻辑，受单次执行时长、指令步数与内存配额硬限保护，并配套按组件独立授权的能力门禁（公网、局域网/本机、剪贴板与系统控制、本地文件读写、终端命令执行）。组件工坊提供**自有 API 直连**、**外部编程智能体接入**（`--mcp` 标准输入输出桥接与 CLI Skill，外部提交变更须经**原生宿主授权与暂存预览确认**后方才应用到桌面）与**零配置网页 AI 提示词协同**三大通道；内置覆盖 13 种语言的 **14 款官方精选模板**（含集成 CPU/内存/显卡/显存/高占用进程/磁盘卡片及回收站投放与快捷搜索入口的系统监控、AI 用量监控、番茄钟与久坐微动作守护、法定节假日与发薪日倒数、带 24 小时会议推演滑杆的世界时钟、专注白噪音混音台、文本与开发工具箱、快捷动作面板、桌面天气、待办日程等），支持 ECDSA P-256 签名远程目录/提示词热更新、`.dbxwidget` 导入导出与 `deskbox://` 协议深链。
- **剪贴板历史组件、全局快捷粘贴弹窗（`Alt+V`）与离线图片 OCR。** 自动采集文本、富文本（HTML/RTF）、图片、文件列表与颜色值，支持即时检索、`Alt+V` 全局快捷粘贴弹窗（选中即回填当前焦点窗口）、本机离线图片 OCR 识图与文字检索、内置文本快捷转换、可选网页链接标题自动抓取（默认关闭，自动跳过一次性登录鉴权与内网链接）、置顶与来源应用排除规则；底层采用带密钥 HMAC-SHA256 去重、大体积条目自动外置落盘、敏感凭据本机 DPAPI 静态加密与界面脱敏展示，并支持可选导出解密快照以便跨电脑迁移。
- **统一全局搜索弹窗（`Alt+D`）增强与独立搜索组件退场。** 全局搜索弹窗新增内置即时计算器、命令面板快捷指令、一键网页搜索兜底跳转，以及推荐区编辑模式（支持应用文件夹分组、单选/多选拖拽排序与批量隐藏/恢复）；原独立桌面「搜索」格子平滑退场并统一收敛至全局搜索弹窗。
- **全类型格子分组、桌面整理工作台与窗口层级模式。** 支持将任意类型格子合并为标签组（提供 Windows 11 联通标签与等宽并列标签、溢出滚动箭头与 `Ctrl+滚轮` 平移、弹簧动画拖拽重排、原生亚克力合并/拆出落点预览，以及稳健的非激活标签拆出与合并撤销）；重构桌面整理预览与分流工作台，支持按文件格子绑定整理规则、自定义扩展名与排除项、新落盘桌面文件的自动后台归档与整理记录回溯，并新增桌面底层钉住与普通窗口层级切换。
- **待办、随记、音乐与时光组件全面升级。** 待办新增中英文自然语言日期/时间/重复规则解析、全文检索、逾期汇总栏一键顺延与撤销、多行清单批量粘贴拆分、待办与随记双向互转及任务导出；随记支持独立置顶小窗、多条笔记合并与撤销、输入法友好的行内快捷输入（`Enter` 保存、`Ctrl+Enter` / `Shift+Enter` 换行）、Markdown 列表自动续行与本地目录镜像同步；音乐组件新增实时音频频谱动效及基于 LRCLIB 与本地 `.lrc` 的同步滚动歌词；时光组件新增多款表盘样式并联动节假日与今日日程。
- **文件拖放体验统一与提权会话安全拖出。** 收敛统一文件拖放行为设置，整合「拖放结果提示」总开关（完整覆盖拖入、拖出及资源管理器同盘优化移动提示）与 Windows 10 移动模式下起拖按住 `Ctrl` 临时复制提示；当 DeskBox 高于资源管理器权限运行时，向外拖出文件自动切换至带目录环路防护的指针跟踪安全拖拽链路。

#### 修复与架构优化

- **伴侣宿主进程隔离与原生底座升级。** 设置中心（`--settings`）与组件工坊（`--studio`）以同源 `DeskBox.exe` 短生命周期伴侣进程承载并通过当前用户鉴权命名管道通信，关闭窗口即刻彻底释放对应界面内存；搭配独立 `DeskBox.ThumbnailProxy.exe` 缩略图隔离提取与系统媒体会话代理容错恢复。移除外部 `EverythingSdk.dll` 与 `H.NotifyIcon` 依赖，全面切换至零外部依赖原生 IPC 客户端与自绘 Win32 托盘宿主，并将静态链接的 `deskbox_qjs.dll` QuickJS 沙箱模块纳入直装版与商店版 Native AOT 符号及产物审计。
- **Windows 10 动画帧率自适应与窗口层级稳定性加固。** 在物理显卡环境下全程保留拖拽、缩放与胶囊悬停展开时的亚克力磨砂质感，在虚拟化/远程桌面会话（Hyper-V、RDP、WARP）或连续帧超时场景下自动平滑降级交互期背景采样以消除掉帧，并修复 `F7` 快捷唤起时的同组窗口分层延迟与系统回调重入竞态。
- **商店持久化目录、备份安全边界与诊断脱敏加固。** 微软商店版将数据根目录迁至 `%UserProfile%\DeskBox\.appdata` 持久化路径，避免应用重置或重装清空用户数据；导入非本机外源备份包时自动剥离设备绑定凭据与高风险自定义组件权限，读写设置时无损保留未知高版本字段，并升级诊断包结构化脱敏器以在抹除个人路径与密钥的同时完整保留工坊归档 JSON 与脚本语法结构。
- **双轨开源与商业授权。** 自 1.6.0 起实行「`GPL-3.0-only` + 商业授权」双轨发布（详见 `LICENSING.md`），明确独立 `.dbxwidget` 自定义组件免传染豁免与品牌标识保留边界。
- **升级提示：** 在 1.6.0 中创建「自定义组件」或「剪贴板」格子后，请勿直接降级覆盖安装 1.5.9 及更早版本（旧版无法识别新增组件类型并在保存配置时将其忽略）；如需回退旧版请先导出备份。

## 1.5.9 - 2026-10-23

### English

#### New features

- **A recovery offer when your configuration gets wiped.** If DeskBox starts with missing or corrupted settings and a valid automatic backup survived, a one-time prompt shows the backup's date and widget count and offers to restore it or start fresh; closing the prompt also counts as starting fresh, and the question never returns. Until you choose, scheduled automatic backups stay paused (manual "back up now" keeps working, and the pending backup cannot be pushed out of retention) with a reminder at most once per app run, and the settings page now discloses that snapshots in a custom backup folder must be restored manually after a wipe.
- **Windows 11-native right-click menus for files.** A single-column menu whose rows each carry an inline icon, laid out in Explorer's classic order and rendered directly on acrylic (the tray menu shares the material); an "Open with" submenu lists real associated apps — including UWP ones — with their icons and a "Choose another app" fallback; the blank-area menu gains a "New" submenu (folder plus ShellNew-registered types) and separate "View"/"Sort by" submenus; in list view only the icon-and-name block of a row right-clicks into the file's menu — the rest of the row opens the blank-area menu (and clears the selection) exactly like Explorer, so "View → Icons" is always reachable; a right-button drag on blank space runs Explorer's marquee selection, opening the context menu for whatever it swept — and the marquee starts from a list row's blank remainder with either button, never stealing the item drag from the icon-and-name block; the New list itself now mirrors Explorer exactly: every registration layout Windows and installers use (including the Office one), one row per file type sorted by extension, OS-localized labels, ready-made "新建…" file names, valid empty ZIPs, and each row carrying its file type's application icon — plus a "Shortcut" row that creates the placeholder and opens its properties to finish it. Native ZIP support covers compress (with tar variants and multi-select) and extract-all. Namespace shortcuts (This PC, Recycle Bin, Control Panel) inherit their target's verbs — the Recycle Bin shortcut can be emptied right from its menu (greyed out when already empty), every item gains "Create shortcut", and options Windows never offered there (Open file location, Compress) are hidden.
- **The Recycle Bin shortcut in a box accepts drops as deletes.** Drag files onto it — from the desktop, Explorer, or another box — and they go to the Recycle Bin with the same confirmation Windows itself would show; the shortcut's empty/full icon updates right after you empty the bin or drop something in.
- **Drag Shell locations into boxes to create shortcuts.** Dropping Recycle Bin, This PC, and similar Explorer locations onto a box now creates a working shortcut, with toast feedback when the source has nothing to offer or is busy.
- **A redesigned first-run experience.** The onboarding opens with a three-piece logo assembly animation and a file-drop scene, and shows the real managed storage path with move/paste hints.
- **Expanded widgets can shrink twice as small** — the minimum size drops from 50 to 25 DIP.
- **Selected file names expand like the desktop.** In double-click-to-open mode, the trimmed name of the one selected file grows downward right where it is — no tile moves, and the expanded label is what stays selected. One more click on that expanded name starts an inline rename, just like a slow click on the Windows desktop.
- **Korean language support.** The interface, installer, and first-run experience now ship in Korean alongside the existing 12 languages; the system locale is honored automatically.
- **A calmer, more capable updater.** Update checks run once a day on a wall-clock anchor that survives sleep, and back off for two hours after a failure. The update toast's buttons now act: "Update now" goes straight into the one-click flow and "What's new" opens the release notes, which also open automatically after an update (inline release copy first, the GitHub tag as fallback). Updates can download in the background — metered connections are skipped — with a ready toast when the package is local, a status badge that follows each stage, version navigation across the full published history in the update log (identical on every machine, offline-readable once viewed), and an activity card in the corner of the settings window while anything is in flight; background download and update notifications each get their own switch (on by default).
- **A clear notice on fully elevated desktops.** When the whole desktop runs with administrator privileges — UAC disabled, the built-in Administrator account, or a company-managed machine — a one-time startup notice explains that dragging files out of widgets is a Windows-level limitation in that state (dragging in works) and shows the exact way back: the secpol.msc policy on Pro, the FilterAdministratorToken registry value on Home, or signing in with a standard account, with a copyable command and a toast fallback. The drag-drop diagnostics in settings attribute the same situation, and an acknowledged notice never returns.
- **The tray icon can be hidden.** A "Hidden" style joins the tray icon options: no icon is created at startup, a runtime switch takes effect immediately, and the icon stays gone through taskbar recreation.

#### Fixes

- Drags no longer freeze the app in callback-heavy moments — tray commands, virtual-file drops, shortcut launch drags; the right-click drag chooser no longer loses its "Open with" entry, and drag-launched shortcuts only accept command lines that point to files on disk.
- A short widget docked to the screen edge no longer jumps to a corner on every reveal: the "wildly offscreen" test now measures the work-area overlap, so edge-docked bars and strips are not mistaken for lost windows.
- Widget positions survive display-topology changes: a stale layout snapshot can no longer overwrite the user's latest placement, and fallback "shelter" geometry is never promoted to authoritative intent.
- Switching group tabs no longer leaves the capsule slow to expand on re-entry: the swapped-in member's expansion layout is warmed at urgent priority while the capsule settles, and the hover-expand wait has a real hard cap again.
- Hover-revealed buttons are removed from the Tab order — an invisible focus ring can no longer trigger them with the spacebar.
- Shortcut "Open file location" now opens the target's location; executables no longer offer an "Open with" the system would reject; the "Choose another app" dialog actually opens, and the app-enumeration crash behind it is fixed.
- Right-click menu positioning lands on the cursor across edge, lower-screen, and centered scenarios without drifting or covering the icon.
- Revealing a widget shortly after hiding it no longer stutters: the memory trim that follows a hide now waits 30 seconds instead of 3 and skips small gains, so a quick hide-and-show round trip stops paying the quarter-second page-in.
- Idle memory reclaim behaves again: the first trim of each idle stretch lands seconds after you stop interacting, and repeat trims inside the same stretch back off to a five-minute safety cadence — ending the twenty-second trim-and-refault churn that could sit on a noticeable slice of a CPU core with widgets on screen.
- Right-clicking a todo item and hovering into the color submenu no longer terminates the app on Windows 11 25H2: the unselected color dot is now drawn as pure geometry instead of a glyph pinned to a font whose file 25H2 removed while leaving its registration behind — the first measure of that menu failed fatally.
- Menus opened from a stack popover no longer render beneath it: while such a flyout is open, its bridge window is lifted into the topmost band alongside the popover, so the menu stays clickable.
- Per-widget backgrounds and title icons no longer keep showing the previous image after being changed: assets now load through a stream backed by a source-keyed cache, sidestepping the framework's URI-keyed image cache that has no eviction.
- Running the x64 setup over a native ARM64 install is now refused with an explanation instead of silently replacing it with the emulated build (which would strand every future update on the x64 channel); deliberately switching to the native ARM64 build in the other direction keeps working.

### 中文

#### 新功能

- **配置被清空后的恢复提议。** DeskBox 启动时若发现设置缺失或损坏、且有一份有效的自动备份幸存，会弹出一次性询问窗（列明备份时间与格子数量）：可从备份恢复，也可全新开始；直接关窗同样视为全新开始，此后不再追问。做出选择前定时自动备份保持暂停（手动“立即备份”不受影响，待决议的备份也不会被保留策略挤出），每次运行至多提醒一次；设置页同时披露：自定义备份目录中的快照不会被自动提议，需手动从“备份与还原 > 本机快照”恢复。
- **文件右键菜单换装 Windows 11 原生形态。** 单竖列菜单、每行行内图标，按资源管理器经典序排列，直出毛玻璃材质（托盘菜单同享）；「打开方式」子菜单列出真实关联应用（含 UWP）并带图标，尾部「选择其他应用」兜底；空白处菜单新增「新建」子菜单（文件夹 + ShellNew 注册表同源项），「查看」「排序」拆分独立子菜单；列表视图下仅行内「图标+名称」区块右键弹出文件菜单，行的其余部分右键打开空白处菜单（并清除选中）——与资源管理器一致，「查看 → 图标」随时可点；空白处右键拖动即资源管理器式跑马圈选，松开弹出作用于圈选结果的菜单；圈选从列表行的空白部分即可起手（左右键皆可，且不会抢走图标+名称区的文件拖拽）；新建列表本身与资源管理器完全同源：覆盖 Windows 与安装器实际使用的全部注册布局（含 Office 布局）、每类型一行并按扩展名排序、标签取系统本地化文案、新建文件直接用注册的「新建…」现成名（新建的 ZIP 是合法空档）、每行带该文件类型的应用图标——另增「快捷方式」行：创建占位链接并打开其属性页完成目标填写。原生 ZIP 支持压缩（含 tar 变体与多选打包）与全部解压缩。命名空间快捷方式（此电脑/回收站/控制面板）继承目标动词——回收站快捷方式可直接「清空回收站」（已空时置灰），全部条目新增「创建快捷方式」，Windows 本就不提供的目标选项（打开文件位置、压缩）相应隐藏。
- **格子内的回收站快捷方式成为删除投放目标。** 从桌面、资源管理器或其它格子把文件拖到回收站快捷方式上即移入回收站（确认框与 Windows 一致）；清空回收站或投放后，快捷方式的空/满图标即时刷新。
- **Shell 位置拖入格子即建快捷方式。** 回收站、此电脑等资源管理器位置拖到格子上直接创建可用快捷方式；来源无内容或正忙时给出 toast 提示。
- **开屏引导全新改版。** 三块拼片 logo 组装动画开场，文件投放场景演示，展示真实托管存储路径及移动/粘贴提示。
- **展开格子可缩得更小**——最小尺寸从 50 降至 25 DIP。
- **选中文件名像桌面一样展开。** 双击打开模式下，唯一选中文件的截断名称就地向下展开——格子布局纹丝不动，展开层即选中区；再点击一次展开的名称即进入就地重命名，与 Windows 桌面上的慢双击重命名一致。
- **新增韩语界面。** 界面、安装器与开屏引导新增韩语，与既有 12 种语言并列；系统区域设置为韩语时自动跟随。
- **更从容的更新体验。** 更新检查以墙钟锚点每天一次（睡眠后不漂移），失败后退避两小时；更新 Toast 的按钮真正可点——「立即更新」直达一键流程、「查看更新内容」直开更新日志，更新完成后下次启动自动弹出更新内容（官网内联优先、GitHub tag 兜底）。更新支持后台下载（计费网络自动跳过），下载完成弹就绪 Toast，状态徽章全程跟随，更新日志窗可按版本浏览完整发布历史（所有机器一致，看过的版本离线可读），设置窗右下角在更新进行时显示活动浮层；后台下载与更新通知各有独立开关（默认开启）。
- **全提权桌面的清晰告知。** 当整个桌面以管理员权限运行——UAC 关闭、内置 Administrator 账户或公司管理的电脑——启动时一次性弹窗说明此状态下「拖出格子」是 Windows 层限制（拖入不受影响），并给出确切恢复路径：专业版的 secpol.msc 策略、家庭版的 FilterAdministratorToken 注册表值或改用标准账户登录，附可复制的命令与 toast 兜底；设置里的拖放诊断同步给出同类归因，已确认的通知不再打扰。
- **托盘图标可以隐藏。** 托盘图标样式新增「隐藏」：启动即不创建图标，运行时切换立即生效，任务栏重建后也不会复活。

#### 修复

- 拖拽不再在回调密集场景卡死（托盘命令、虚拟文件投放、快捷方式拖启动）；右键拖放选择菜单不再丢失「打开方式」选项；拖启动的快捷方式只接受指向磁盘真实存在文件的命令行。
- 贴屏幕边缘的矮格子不再每次唤出跳到角落：「严重离屏」判定改为按工作区交集测量，贴边的长条/窄条不再被误认成丢失窗口。
- 格子位置扛得住显示器拓扑变化：过期布局快照无法再覆盖用户最近一次手动摆放，兜底"避难"几何也永不冒充用户意图。
- 切换分组标签后胶囊不再迟迟不展开：换入成员的展开布局在胶囊落定期间以紧急优先级预热，悬停展开的等待重新有了真正的硬上限。
- 悬停才显现的按钮移出 Tab 键序——不可见的焦点环不再能凭空格误触发。
- 快捷方式「打开文件位置」改为打开目标所在位置；可执行文件不再展示注定被系统拒绝的「打开方式」；「选择其他应用」切实可用，其背后的枚举硬崩溃一并修复。
- 右键菜单定位在贴边、下屏、居中等场景都落在光标处，不再漂移或遮盖图标。
- 隐藏后马上唤出不再卡顿：隐藏后的内存修剪宽限从 3 秒放宽到 30 秒并跳过小额修剪，快速隐藏/唤出的来回不再付出约四分之一秒的内存回迁。
- 闲置内存回收回到“停手几秒就降”：每个闲置时段的首次修剪在安静期后立刻执行，同时段内的后续修剪退为 5 分钟兜底节律——终结此前约 20 秒一次“修剪—回迁”空转（常驻格子时可吃掉可观的 CPU）。
- 待办格子右键「颜色标记」子菜单不再在 Windows 11 25H2 上闪退：未选中的颜色圆点改为纯几何绘制，不再钉在 25H2 已删除文件却残留注册表项的字体上——该菜单首次度量即致命失败并终止进程。
- 叠放弹窗上打开的菜单不再被压在弹窗下面：弹窗内菜单打开期间，其桥接窗口被抬入置顶带与弹窗同层，菜单始终可点。
- 每格背景与标题图标换图后不再残留旧图：资产图片改为经流式加载并按来源键缓存，绕开框架按键缓存且无法逐出的 URI 图像缓存。
- 在原生 ARM64 安装上运行 x64 安装包现在会被拒绝并说明原因，而不是静默替换成模拟运行的 x64 版本（那会让后续所有更新都停留在 x64 通道）；反向刻意切换到原生 ARM64 版本不受影响。

## 1.5.8 - 2026-10-14

### English

#### Fixes

- More accurate administrator notices. The "running as administrator" notice now appears only when DeskBox runs above the shell, so fully elevated desktops — for example company-managed computers — no longer see it. When it appears, it closes the elevated instance in one click and provides the steps to restart with normal privileges, including how to clear a shortcut's "Run as administrator" checkbox. Autostart continues to restart itself with normal privileges silently. Available in all 12 languages.
- One-click updates no longer bring DeskBox back as administrator: the updater restarts the app at the shell's own level whenever the shell offers a standard-user context, so the app no longer restarts as administrator after an update on machines where it ran elevated.
- When Explorer itself runs elevated above DeskBox, the app stays usable: the reveal hotkey and settings keep working, an explanatory notice replaces the untranslated failure box, and the rare fatal-startup dialog is localized and lists the diagnosed environment causes (elevated Explorer, compatibility layers, shortcut run-as).
- Maintenance-wave drag and startup fixes: dragging Todo items no longer crashes; switching groups no longer loses stacked-member icons; cutting a subfolder and pasting it into the parent folder no longer hangs; auto-organization rules stay enabled across restarts instead of being silently switched off.
- When the desktop repeatedly crashes, DeskBox no longer restarts in a loop at sign-in: a startup ledger breaks the cycle, and diagnostics now include recent DeskBox and Explorer crash events for support.
- Settings: an update-download failure no longer raises an error when another dialog happens to be open at the same time.
- The drag-and-drop diagnostic detects a shortcut-level "Run as administrator" flag — an elevation source invisible to the compatibility-layer scan — and explains exactly how to clear it.
- An instance relaunched with normal privileges can be ended again by an unelevated Task Manager.

### 中文

#### 修复

- 更准确的管理员运行提示。「以管理员身份运行」提示现在只在 DeskBox 以高于资源管理器的权限运行时出现，因此整台电脑都以管理员权限运行的环境（例如公司统一管理的电脑）不再显示该提示。提示出现时，可一键退出当前实例，并按照步骤以普通权限重新打开，其中包含取消快捷方式"以管理员身份运行"勾选的方法；开机自启仍会自动以普通权限重启。全部 12 种语言同步。
- 一键更新不再把 DeskBox 以管理员身份带回来：只要资源管理器提供标准用户环境，更新器就按其权限级别重启应用，此前以管理员运行的电脑，更新后不会再以管理员身份重新启动。
- 资源管理器以管理员运行（高于 DeskBox）时，应用保持可用：唤出热键和设置继续工作，说明弹窗替代原先未本地化的错误提示；极少出现的启动失败提示已本地化，并列出诊断到的环境成因（资源管理器提权、兼容层、快捷方式管理员勾选）。
- 维护波次的拖拽与启动修复：拖动待办不再崩溃；切换分组不再丢失叠放成员图标；剪切子文件夹后粘贴回主目录不再卡死；自动整理规则跨重启保持开启，不再被悄悄关闭。
- 桌面反复崩溃时，DeskBox 不再在登录时反复重启：启动账本切断循环，诊断包新增近期的 DeskBox 与资源管理器崩溃事件，便于支持排查。
- 设置：更新下载失败时若恰好有其它对话框打开，不再报错。
- 拖拽诊断可识别快捷方式级"以管理员身份运行"勾选——这是兼容层扫描看不到的提权来源——并给出精确的取消方法。
- 以普通权限重启的实例重新可以被未提权的任务管理器结束。

## 1.5.7 - 2026-10-13

### English

#### Fixes

- Exiting from the tray now reliably ends the process. On machines where the system's application-exit handshake stalls — typically Windows with UAC fully disabled and an elevated Explorer — a background DeskBox process could stay resident after "exit": the tray vanished and a restart worked, but the leftover process slowly ate memory and kept the right-click menu proxy alive beside it. Every shutdown path now carries a delayed hard-exit backstop, and the elevation notice and search popup close along with shutdown.
- Windows 10: the "drag out" card under File widgets → drag-and-drop behavior shows its title and question-mark tip again, and the Windows 10 explanation renders in the description area under the title instead of stretching the card out of shape or spilling outside it on scaled, narrower windows.
- Long auxiliary texts in settings cards (the cloud-backup remote-path hint, runtime-health detail, and backup snapshot summaries) are width-capped so they can no longer push a card's title aside.
- Dialogs and preview cards — the desktop-organization abandon dialog, its preview cards, and the hotkey recorder — follow the app's theme override again instead of the raw system theme, and desktop-organization rule rows rebuild when the applied theme flips.
- Desktop-organization rule rows are clickable again; a leftover chevron (double arrows) and a click guard that swallowed every row click shipped together in 1.5.6.
- Store packaging: the display-name resource consistently resolves to the reserved store name ("DeskBox Widgets"), completing the 1.5.6 packaging follow-up.

### 中文

#### 修复

- 从托盘退出后进程必定结束。在系统"应用退出"握手机制失灵的机器上（典型为 UAC 完全关闭且资源管理器以管理员运行），退出后可能残留一个后台进程：托盘消失、再次启动也正常，但残留进程会慢慢吃内存，还带着右键菜单代理一起驻留。现在所有退出路径都带延迟强制结束的保底，提权提示窗和搜索弹窗也会随退出关闭。
- Windows 10：「文件格子 → 文件拖放行为 → 拖出格子时」卡片的标题和问号提示恢复显示；Windows 10 说明文字改在标题下方的描述区渲染，不再把卡片撑变形，也不再有文字溢出卡片（高缩放、较窄窗口下同样安全）。
- 设置卡片里的长辅助文字（云备份远端路径提示、运行时健康详情、备份快照摘要）限宽显示，不会再把卡片标题挤开。
- 对话框与预览卡——桌面整理的放弃确认、预览卡、热键录制弹窗——重新跟随应用主题覆盖而非系统主题；应用主题切换时桌面整理规则行同步重建配色。
- 桌面整理规则行恢复可点击；1.5.6 曾同时带入残留箭头（双箭头）和吞掉整行点击的守卫。
- 商店包：显示名资源统一回退到保留名（DeskBox Widgets），完成 1.5.6 打包收尾。

## 1.5.6 - 2026-10-12

### English

#### New features

- Widgets belong to their display, and every display combination remembers its own layout. Drag a widget to a screen and that screen becomes its home; unplug the display and, after a short grace period, its widgets reflow onto a remaining screen (or collapse into capsules, if you set it so); plug back in and every widget returns to its exact spot. Combinations seen for the first time seed sensibly instead of piling onto the primary.
- Layouts reflow elastically across scales. Topology profiles record sizes and anchors per display instead of raw pixels, so 1080p ↔ 4K switches, remote sessions, and DPI round-trips reflow the arrangement instead of stretching widgets or leaving whitespace gaps; existing profiles migrate once, in place.
- Backup restores adapt to the machine they land on. A full restore onto a different PC or account re-registers startup per the backup's state (deliberate Windows-level disables are never overridden) and rebases account-local paths — storage root, snapshot folder, default-storage widgets — into the current profile; the completion notice reports what was adapted.
- Windows-side display changes no longer shuffle widgets: primary-display switches, resolution and scale changes, monitor rearrangement, lock-screen re-enumeration, and full-screen games that change the resolution all leave placements alone, and late-arriving dock or DisplayLink screens no longer trigger the crowd-then-scatter dance.
- Elevated launches explain themselves. Running as administrator blocks Explorer drag and drop (a Windows security boundary), so an elevated launch now offers a one-click restart with normal privileges; autostart instances restart themselves and the compatibility flag that kept relaunching elevated is cleared.
- Pin widgets to a display. A new Displays page shows an arrangement preview with per-screen widget lists, flashes a number on each screen to identify it, pins everything to the current layout in one click, and sets the default display for new widgets; per-widget and per-group bindings from the context menu follow the display's hardware identity and survive renumbering.
- Record your own hotkeys. Press-to-record editors capture any Win / Ctrl / Alt / Shift combination or a lone F1–F24 key — including chords Windows reserves for itself, like Win+V or Alt+Space; conflicts with the other hotkey are rejected with a clear message and risky combinations warn before saving.
- Dress up your widgets: per-widget emoji or image icons, per-widget background images with fit and dim controls, border styles, three global background modes (follow material, unified image, or a panorama where each widget frames its slice), and a text-shadow toggle in Appearance.
- Safer storage migration. Moving files into managed storage is copy-verified with a preview, per-phase progress, and resumable retry; every file is hash-checked on both sides before the path switches, and originals are never deleted.
- Start silently: a new option launches DeskBox hidden alongside Windows, brought back by the first tray click, hotkey, or activation.
- Weather widgets gain an icon-style picker (Fluent, DeskBox line-art, Meteocons Flat and Line) rendered identically on Windows 10 and 11, independent of the system emoji font.
- More reveal animations: three new show/hide effects (Edge scale, Tilt, Wipe), a Spring easing, and staggered timing that slides a group's widgets in one after another.
- Desktop files wait a configurable dwell — real-time to 12 hours — before auto-organization ingests them; managed-path choices that would misbehave (network, removable, system drive, desktop-overlapping) warn or are rejected up front.

#### Platform

- Updated the Windows App Runtime to 2.5.1 and the .NET runtime to 10.0.12, and lowered the minimum supported Windows 10 build to 19041 (version 2004).

#### Fixes

- Changing the primary display keeps every placed widget exactly where it is; only widgets set to always follow the main display move.
- Round-tripping a resolution or scale change reproduces the exact previous layout; moves made in between are kept.
- Brief display dropouts (a DP monitor powering down, a KVM switch, input flipping back within seconds) no longer trigger any reflow.
- "Move all widgets to a display" is undoable: the info bar restores every widget's previous home, mode, and position, even if a display is unplugged before you undo.
- Restoring a settings file on a different PC re-homes widgets by fallback heuristics without errors or lost widgets.
- Store edition: backup restores no longer abort at the relaunch step — the restart goes through the packaged-app restart agent — and the update notice now also speaks Japanese, German, and Portuguese.
- Traditional Chinese: the auto-organize success toast no longer ends with a stray character.
- The settings search box keeps its rounded shape and icon inside the box when the window is widened.
- Dragging files out of a widget on Windows 10 no longer pops Explorer's Copy / Move / Cancel picker, and the drag-out settings dropdown shows its options again on Native AOT builds.
- The drag-out result hint knows whether modifiers could have flipped the outcome instead of always claiming "no modifiers".
- Tray double-clicks no longer replay the toggle queue — a second click inside the double-click window completes quietly (feedback 237) — and an early-logon tray flyout retries its assignment on the tray cadence instead of failing startup (feedback 343).
- The "new folder mapping" picker no longer comes up invisible after switching virtual desktops (issue 489); the "add file" picker no longer follows shortcuts — adding a desktop shortcut adds the .lnk itself (issue 458).
- Memory and CPU housekeeping: the organization suppression ledger is capped and loads lazily; quarantined backups rotate; todo and quick-capture stores stream saves; the todo reminder scan stops re-reading unchanged stores; glance images decode with less headroom and rotation sets stream from disk so the framework cache cannot pin every frame; collapsed-widget ambient animations moved to compositor key-frames; a never-instantiated window was removed.
- Hidden or docked widgets release the icons outside the rendering window, so they no longer pin bitmaps the cache already evicted (long-hide memory growth).
- A compact capsule no longer stays expanded after the widget color picker is dismissed another way (issue 437); it also no longer collapses while a native context menu is open, and no longer snaps to the panel's bottom edge when collapsed after resizing the widget in expanded state.
- Feedback submissions only count toward the cooldown on real success, and a stale server-side rate limit heals by rotating the anonymous client id (issue 449).
- Search explains an all-empty file list when Everything is not connected instead of showing a blank state (feedback 291).
- Quick Capture picks up clipboard images from WeChat, QQ, and browsers via raw PNG / CF_DIB fallback (feedback 335), and widgets following the global text size refresh the moment it changes.
- Renaming a managed widget folder retries transient locks (antivirus, indexer) and reports clearly when a long-lived lock persists (feedback 240).
- Cross-volume imports end with the truth: when the copy completed but a source file is still held open, the import completes with a warning instead of reading as total failure and inviting duplicate retries (feedback 236/316).
- A managed-storage root on the desktop (or a subfolder) is rejected up front — the organizer would re-ingest its own folders.
- Native AOT builds: the cloud-backup password box, weather error overlay, resize/move cursors, and the "transparency effects off" advisory all work again — each was a retail-only trim/manifest gap (Debug was unaffected); the weather binding surface is now guarded by a contract test.
- The music widget no longer throws on stale session reads when a player exits mid-refresh — the recurring timeline exception noise in diagnostics is gone.
- Diagnostics exports keep HRESULT hex codes readable instead of redacting them.
- Mouse clicks on file tiles no longer paint a thick keyboard-style focus border.
- Installers close a lingering thumbnail-proxy process during upgrades so an orphaned proxy cannot lock files.
- A pending full restore can no longer apply without your answer: if the app exits while the confirmation dialog is open, the next launch discards it.
- Deleting search results and network-drive widget folders always honors the Recycle Bin promise — volumes without one get the interactive Windows confirmation instead of a silent permanent delete.
- Removing a todo / Quick Capture attachment can only delete copies that provably live in the managed attachment store, and they go to the Recycle Bin.
- Closing a widget whose "move files back to the desktop" fails midway keeps the widget and explains what happened.
- Files dragged out of a widget and dropped back shortly afterwards are no longer silently ignored when a previous drag's completion event was lost.
- The restore launch skips its scheduled snapshot (the pre-restore archive already covers that state), and the completion notice only claims what actually happened.
- The storage-migration dialog closes on Esc and places its primary action consistently; the feedback-submitted notice renders its border correctly in both themes.

#### Interface

- The settings window got an information-architecture pass: low-frequency settings fold into accordions, pages put fundamentals first, sections slide in and out like Windows' own Settings, entry cards are clickable across the whole row, and notices render as native info bars.
- The file-stacking page is reorganized into two accordions — reveal mode first (with popover-only layout and visual-style options that freeze for inline reveal), then automatic stacking with its grouping rules; the master switch is gone and manual stacks are always available. The file-widgets overview shows the reveal mode inline, and the desktop storage-entry card moved to the bottom of the page.
- Destructive actions ask before they act: dissolving a group confirms through a small flyout, dangerous buttons wear a consistent red style, restore confirmations default to the safe button, and folder-delete confirmations show the parent path.
- Notifications deep-link to what they concern: update toasts open the About page, maintenance and folder-mapping notices route to their settings section, todo reminders carry reminder priority.
- The first-run walkthrough was redrawn with system-managed transitions that respect the "disable animations" setting; jump-list entries group under the system-localized Tasks section.
- Hiding widgets slides them fully out with a per-window fade at the screen edge; dragging and resizing read pointer positions from the input message, staying accurate across mixed-DPI setups.
- Dragging files out of a widget shows a modifier-key hint (Shift moves, Ctrl copies) and a post-drop receipt of what actually ran; both are dismissible on the spot or from Settings.
- Music widgets can hide the progress bar and times when the player provides no progress info, instead of showing a blank placeholder.
- File lists respond across the whole row (list) or tile (icon view); empty widgets explain themselves with causes and fixes.
- The remaining file pickers (attachments, widget images, backup restore, Everything browse) moved to the modern picker; all legacy dialogs are retired.
- "Move to display" maps positions proportionally; menus and settings use Windows' friendly device names instead of display indexes. The Displays page refreshes live on plug/unplug, and the identify overlay closes on topology changes.
- New widgets appear on the mouse's display by default or on a pinned one, falling back gracefully while it is offline.


### 中文

#### 新功能

- 格子放在哪块显示器上，就属于哪块显示器；每种显示器组合各自记住布局。把格子拖到另一块屏，那块屏就成了它的归属；拔掉显示器后，经过短暂宽限，上面的格子会弹性重排后移到剩余屏（也可按设置收起为胶囊）；重新接上时每个格子分毫不差回到原位。首次出现的新组合会合理播种，不会全堆到主屏。
- 布局随缩放弹性重排。拓扑档案改为按每屏参考系记录尺寸与锚点而非原始像素——1080p 与 4K 互切、远程会话、DPI 往返都按弹性规则重排，不再把格子拉得过大或留出大片空白；存量档案一次性就地迁移。
- 备份还原适配落地的机器。整包还原到另一台电脑或账户时，开机自启按备份记录的状态重新注册（Windows 层面的主动禁用永不覆盖），账户本地路径（收纳根、快照目录、默认存储格子）迁入当前用户；完成通知说明做了哪些适配。
- Windows 侧的显示器变化不再打乱格子：切主显示器、改分辨率缩放、重排显示器、锁屏重枚举、全屏游戏改分辨率都不挪格子；启动时晚到的扩展坞屏也不再触发”先挤到笔记本再散开”。
- 管理员身份运行自我说明。提权启动无法与资源管理器拖拽（Windows 安全边界），会弹窗并提供一键”以普通权限重启”；开机自启实例自动降权重启，兼容性标记一并清除。
- 把格子钉在指定显示器上。设置新增「显示器」页：排列预览、各屏格子清单、一键识别、一键固定到当前布局、新格子默认屏；格子与组也能右键绑定，绑定跟随硬件身份、不受重编号影响。
- 自定义快捷键录制。全局与搜索快捷键支持按住即录——Win/Ctrl/Alt/Shift 任意组合或单独 F1–F24 都行，Win+V、Alt+Space 等系统保留组合也能录到；被另一快捷键占用的组合明确拒绝，高风险组合保存前先提示。
- 装扮你的格子：表情或图片图标、每格背景图（契合度+明暗）、边框样式、三种全局背景模式（跟随材质/统一图片/按位置取景的全景），以及文字阴影开关。
- 更安全的收纳迁移：预览、分阶段进度、可恢复重试，双侧哈希校验通过才切换路径，源文件绝不自动删除。
- 静默启动：随 Windows 在后台启动，托盘点击、热键或激活即全部唤回。
- 天气格子新增图标风格（Fluent/DeskBox 简笔/Meteocons 扁平/线框），Win10 与 11 观感一致，不再依赖系统 emoji 字体。
- 更多显示动画：边缘缩放、倾斜、擦除三个新效果，弹簧缓动，以及一组格子逐个滑入的错峰时序。
- 桌面整理可配置停留时间（实时到 12 小时）；收纳根选在网络/可移动/系统盘/桌面重叠路径会提前警告或直接拒绝。

#### 平台

- Windows App Runtime 升级到 2.5.1、.NET 运行时升级到 10.0.12；支持的 Windows 10 最低版本降到 19041（2004）。

#### 修复

- 在 Windows 里更换主显示器，已放置的格子纹丝不动；只有设为”始终在主显示器”的格子跟着走。分辨率缩放改回后布局与之前完全一致，期间手动挪过的保留新位置。
- 显示器短暂掉线（DP 休眠、KVM 切换、输入源切走又切回）不再触发任何重排。
- 设置页”全部移到此显示器”支持撤销：信息条恢复每个格子的归属、模式与位置，即使撤销前拔掉了目标屏也有效。
- 在另一台电脑恢复设置文件时按回退启发式重新安置格子，不报错、不丢格子。
- 商店版：备份还原不再在重启环节必败——改走打包应用重启代理；更新提示补齐日语、德语、葡萄牙语。
- 繁体中文：自动整理成功提示不再带出多余乱码字符。
- 设置窗口拉宽后，搜索框保持圆角造型、图标不跑出框外。
- Windows 10 上从格子拖出文件不再弹出 Explorer 的”复制/移动/取消”选择框；Native AOT 版的”拖出格子时”下拉恢复显示选项。
- 拖出结果提示能正确判断修饰键是否可翻转结果，不再永远提示”无修饰键”。
- 托盘双击不再重放切换队列——双击窗口内的第二次点击静默完成（反馈 237）；早期登录的托盘右键菜单赋值被拒时按节奏重试并回退原生菜单，不再拖死启动（反馈 343）。
- 「新建映射文件夹」选择框不再在切换虚拟桌面后隐身（issue 489）；「添加文件」不再跟随快捷方式——添加桌面快捷方式加入的是 .lnk 本身（issue 458）。
- 内存与 CPU 治理一批：整理抑制账本加上限并懒加载；隔离备份轮转保留；待办/随记存储流式落盘；提醒扫描不再反复重读未变存储；一览图片降解码余量、轮换图集流式加载，框架缓存不再钉住每帧；胶囊环境动画改合成器关键帧；删除从未实例化的死窗口。
- 长时间隐藏或停靠后，格子释放渲染窗口外的图标，不再钉住缓存已逐出的位图（长隐藏内存增长）。
- 胶囊三连修：取色器经其他路径关闭后不再永久保持展开（issue 437）；系统右键菜单打开期间不再误收起；展开态调高度后收起不再跳到面板底边。
- 反馈提交只有真正成功才计入冷却；服务端残留限流通过轮换匿名客户端 ID 自愈（issue 449）。
- Everything 未连接时空结果列表给出说明，不再是无解释空白（反馈 291）。
- 随记可接收微信、QQ、浏览器剪贴板里标准通道解不出的图片（PNG / CF_DIB 回退，反馈 335）；跟随全局字号的随记格子立即刷新。
- 重命名受管文件夹对瞬时占用短暂重试，长驻占用给出明确提示（反馈 240）。
- 跨盘拖入以真实结果收尾：复制完成仅个别源文件被占用时按”已完成”收尾并警告，不再读作整体失败诱导重复拖入（反馈 236/316）。
- 桌面（或子文件夹）作为收纳根会被前端直接拒绝——桌面整理会把受管文件夹重新吞回自身。
- Native AOT 版一批恢复：云备份密码框、天气错误遮罩、缩放/移动光标、透明效果提示——均为零售裁剪/清单缺口（Debug 不受影响）；天气绑定面已由契约测试守护。
- 音乐格子不再在播放器退出瞬间因陈旧会话读取抛异常——诊断里的时间轴异常噪音消除。
- 诊断导出保留 HRESULT 十六进制错误码可读性。
- 鼠标点击文件瓦片不再出现键盘式粗焦点框。
- 升级安装会关闭残留的缩略图代理进程，孤儿代理不再锁文件卡安装。
- 待定全量还原不再会在无人确认下自动执行：确认框开着时应用退出，下次启动直接丢弃。
- 删除搜索结果与网络盘格子文件夹始终兑现”回收站”承诺——无回收站的卷改走系统交互确认，不再静默永久删除。
- 移除待办/随记附件只可能删除确凿位于托管附件目录内的副本，且走回收站。
- 关闭格子时”移回桌面”中途失败会保留格子并说明原因。
- 拖出后短时间内拖回原处的文件，不再因上一次拖动完成事件丢失被静默忽略。
- 应用还原的那次启动跳过计划快照（pre-restore 档案已覆盖）；完成通知只陈述实际发生的事。
- 收纳迁移对话框支持 Esc、主操作位置统一；反馈提交通知边框双主题正确渲染。

#### 界面

- 设置窗口做了一轮信息架构梳理：低频设置收进风琴卡、页面基础项靠前、分区切换带 Windows 设置式滑入滑出、入口卡整行可点、说明卡改用原生信息条。
- 文件叠放页重组为两个风琴——展开方式在前（弹窗布局与视觉样式仅弹出式可配、布局内展开时冻结），自动叠放与归组规则在后；主开关移除、手动叠放恒可用。文件格子总览行内联展开方式，”桌面上的收纳文件入口”卡移到页面最底部。
- 危险操作先确认再执行：解散组经飞出层确认、危险按钮统一红色、还原确认默认安全按钮、删除确认显示父路径。
- 通知直达所关心处：更新 toast 直开”关于”页，维护与映射通知路由到对应分区，待办提醒带正确优先级。
- 首次运行引导重绘，换页动画改系统托管并尊重”关闭动画”设置；跳转列表归入系统本地化”任务”分组。
- 隐藏格子完整滑出并在屏幕边缘逐个渐隐；拖动与调整大小直接读取输入消息指针位置，混合 DPI 多屏下精确。
- 从格子拖出文件时显示修饰键提示（Shift 移动、Ctrl 复制）与实际操作回执；均可当场 ✕ 关闭或在设置里关闭。
- 音乐格子可在播放器不提供进度信息时隐藏进度条与时间，不再显示空白占位。
- 文件列表整行/整瓦片响应悬停、选中与拖放；空格子自我解释原因与处理办法。
- 剩余文件选择入口（附件、格子图片、备份还原、Everything 浏览）统一改用现代选择器，旧对话框全部退役。
- “移到显示器”按比例映射位置，菜单与设置改用设备友好名替代序号；「显示器」页拔插实时刷新，识别浮层随拓扑变化即关。
- 新格子默认出现在鼠标所在屏，也可固定到指定屏；固定的屏离线时优雅回落并保留选择。


## 1.5.5 - 2026-09-22

### English

#### New features

- Cloud backup to your own server. Settings → Maintenance gains a cloud-backup page supporting WebDAV: pick the data domains to back up (todo, quick capture, widget style), set the interval and retention count, and store the password in Windows Credential Manager. "Test connection" validates the credentials you just typed, backups can run on demand, and remote snapshots are listed for browsing and restoring.
- Scoped restore. Pick which data domains come back and choose merge — newer entries win, nothing on this device is deleted — or a full snapshot-faithful restore. The confirmation dialog shows per-domain item counts; restores stage and validate first, then apply on the next launch with a pre-restore safety archive pinned.
- Hotkeys now self-heal. Windows can silently strip low-level hooks under memory pressure or timeouts, leaving the global hotkey, search hotkey, or desktop double-click activation dead until restart. A health watchdog now detects this and re-registers the hook automatically.
- New "Trim memory when idle" performance option returns memory after a few seconds of true quiet, not only when everything is hidden — guarded by working-set floors and ambient-animation awareness.
- New window-shadow toggle in Appearance settings, applied system-wide with write-back verification and searchable in settings.
- Storage-root migration is now interactive: a progress dialog you can cancel, with per-file retry / skip / apply-to-all when something fails, and skipped files can be migrated later.
- Compact widgets can override the expansion direction per widget (auto / down / up) from the collapse menu, and capsule bars can be reordered by dragging — including across monitors.

#### Drag and drop

- Drags out of widgets now carry the same native Shell data object Explorer uses. Copy-only drop targets that used to reject DeskBox drags — Chromium/Electron apps such as VS Code and browsers, WM_DROPFILES-era programs, and WinForms — now accept them. Same-volume drops default to move, cross-volume to copy, and Ctrl/Shift/Alt modifiers behave as expected on Windows 11; Windows 10 keeps the single-move behavior without prompting.
- Cross-volume transfers now go through the system file-operation engine with native progress, cancellation, and conflict dialogs, fixing the cross-volume import that completed with "0 items" on Native AOT builds. Same-volume moves keep the existing fast path.
- Aborted transfers clean up only the objects the operation itself created, so files that appeared in the destination mid-copy or pre-existing folders are never swept away; transfer errors now distinguish "file in use" from "access denied".

#### Interface

- Snap alignment feedback while resizing or dragging widgets is now a crisp accent edge band that settles once — the old looping breathing glow is gone, and the band dissolves cleanly around rounded corners.
- New widget groups now default to the tab navigation style.
- A one-time hint now explains when Mica/Acrylic materials fall back to a solid color because Windows transparency effects or battery saver turned them off — including the moment they are switched off mid-session.
- The settings window no longer freezes on the theme it had when it was closed: after being closed (hidden) and reopened it follows the system light/dark switch again.
- The in-app feedback dialog no longer gets stuck on "Submitting…" after a network timeout, keeps error text visible after a success, and disables the submit button properly while rate-limited; a "send another" button follows a successful submission.
- Widget folder-conflict messages now say exactly how two folders conflict (identical, nested inside, or containing) and name the other widget with its full path.

#### Performance and memory

- Idle z-order normalization now reorders widgets as a peer group instead of flattening them to the desktop bottom, reducing visible reordering flicker.
- Memory cleanup is better coordinated: immediate-hidden and idle trims no longer race each other.
- Entering a widget with a foreign drag skips a cross-process format query that could never succeed, so drag-over feels snappier.

#### Fixes

- Native AOT builds: the cloud-backup page no longer crashes with "Specified cast is not valid" when reading the password box (real WebDAV user report).
- Shortcut icons: shortcuts created by alt-dragging keep the target's own icon instead of DeskBox's, and arrow-overlaid shortcut icons render through a high-resolution compositing channel instead of pre-scaled 32/48 px bitmaps — blurry shortcut arrows at large sizes are fixed.
- Creating or renaming a widget is no longer blocked by a folder left behind by a closed same-named widget: the empty widget adopts the leftover folder and its contents.
- Migration rollback failures are no longer silent: a dedicated dialog lists the stranded folders with their widget names and offers retry, and partial cleanups keep their remaining list instead of claiming success.
- The migration dialog no longer loops forever when "apply to all" meets a locked file, and no longer waits forever for a decision after the dialog has been closed.
- Files without an association open through DeskBox's own picker, which reports honestly — the shell picker reported success even when it was cancelled — and a "recommended" handler is no longer mistaken for the default association.
- Cloud backups no longer include todo and quick-capture attachments (a single large attachment used to inflate the whole upload), and restores never delete local attachments.
- Merge restores no longer resurrect entries you deleted on this device: quick capture and todo deletions now leave tombstones that keep cloud snapshots from bringing them back.
- A backup the server accepted but never listed is no longer mistaken for a plain success or a failure — it is stamped "awaiting server confirmation" in the backup status and notified once, so a laggy WebDAV listing cannot hide a silently-dropped snapshot.
- Restored todo widgets adopt their orphaned on-disk store instead of starting empty, and manual widget ordering survives restore and rearrange flows more reliably.
- Restore packages are now validated against the bytes actually extracted — per-file and total caps enforced on the real stream — instead of trusting sizes declared inside the archive.

#### Reliability and upgrades

- The device-local widget layout moved into its own widget-layout.json file: it is adopted from settings.json on the first launch after updating, corrupt files are quarantined with .bak recovery instead of being treated as empty, and it stays out of cloud backups so restoring styles on another device never overwrites this device's layout.
- Layout files that parse but are not layout documents (an empty object or a null layout) are treated as corrupt instead of wiping the desktop.
- Layout and settings are now committed as a pair with rollback — a crash mid-save can no longer leave the two files describing different states. Widget-style restore became a journaled two-phase commit with crash recovery, and layout files written by a newer schema version fail honestly instead of pretending to save.
- Backup snapshots and settings saves share a write gate, so a backup can no longer capture a torn half-saved pair; pre-restore safety archives are pinned to their pending restore so retries don't stack or evict them, and pending-restore markers retry only a bounded number of times.
- Folder adoption resolves junctions and symbolic links before checking ownership, so aliased directories cannot bypass the takeover guards.

### 中文

#### 新功能

- 云备份上线：设置 → 维护新增云备份页，支持 WebDAV。可选要备份的数据域（待办、随记、格子样式），自定义备份频率与保留份数，密码保存在 Windows 凭据管理器中。"测试连接"会直接校验刚输入的凭据，支持立即备份，并可浏览远端快照清单进行还原。
- 域作用域还原：可选回哪些数据域，并选择"合并"（新者胜出、不删除本机数据）或"完全恢复"（严格按快照还原）。确认对话框会显示每个域的条目数；还原先暂存校验，下次启动时安全应用，且先固定一份还原前安全归档。
- 热键自愈。Windows 在内存压力或超时下会静默摘除低级钩子，让全局热键、搜索热键或桌面双击激活一直失灵到重启为止。现在有健康 watchdog 自动检测并重新注册钩子。
- 新增"空闲时修剪内存"性能选项：格子真正静默几秒后即可向系统归还内存，不再要求全部隐藏——带工作集下限与常驻动画感知保护。
- 外观设置新增窗口阴影开关：系统级写入并读回校验，可在设置中搜索到。
- 收纳根迁移改为交互式：带进度的对话框、可取消，单文件失败可逐项选择重试/跳过/应用到全部，跳过的文件事后可补迁移。
- 紧凑格子可在收起菜单中单独覆盖展开方向（自动/向下/向上），胶囊条支持拖拽重排——包括跨显示器。

#### 拖拽

- 从格子拖出文件现在携带与 Explorer 同源的原生 Shell 数据对象。此前拒绝 DeskBox 拖放的仅复制型目标——VS Code、浏览器等 Chromium/Electron 应用、WM_DROPFILES 时代的老程序、WinForms——现在都能接受。同盘默认移动、跨盘默认复制，Win11 上 Ctrl/Shift/Alt 修饰键符合预期；Win10 保持单一移动语义、不再弹选择框。
- 跨盘传输改走系统文件操作引擎，获得原生进度、取消与冲突对话框——修复了 Native AOT 版跨盘导入以"0 items"空完成的问题。同盘移动保留原有快速路径。
- 中止的传输只清理本次操作自己创建的对象——复制中途外部丢进目标树的文件、操作前就存在的文件夹不会被误删；传输报错区分"文件被占用"与"拒绝访问"。

#### 界面

- 调整或拖动格子时的对齐吸附反馈改为锐利的 accent 边缘光带，落定一次后稳定常亮——移除了旧的循环呼吸辉光，光带在圆角处自然消融。
- 新建格子组默认使用标签页导航样式。
- 当 Windows 透明效果或省电模式导致 Mica/亚克力材质降级为实色时，会给出一次性提示说明原因——包括会话中途被关掉的瞬间。
- 设置窗口不再冻结在关闭时的主题：关闭（实为隐藏）再重新打开后，恢复跟随系统明暗切换。
- 应用内反馈弹窗不再在网络超时后卡在"提交中…"，错误提示在成功提交后仍可见，限流期间正确禁用提交按钮；提交成功后新增"再提交一条"按钮。
- 格子文件夹冲突提示现在说清两个文件夹如何冲突（相同/包含于/包含对方），并显示对方格子名称与完整路径。

#### 性能与内存

- 空闲 Z 序归一化改为按同级窗口组重排，不再一股脑压到桌面底层，减少可见的重排闪烁。
- 内存清理协调性更好：隐藏立即修剪与静默修剪不再相互竞争。
- 外来拖入格子时跳过一次注定失败的跨进程格式查询，拖拽悬停响应更干脆。

#### 修复

- Native AOT 版：云备份页读取密码框不再崩溃（"Specified cast is not valid"，来自真实 WebDAV 用户反馈）。
- 快捷方式图标：Alt 拖拽创建的快捷方式保留目标自身的图标而不再错误使用 DeskBox 图标；带箭头的快捷方式图标改走高分辨率合成通道，不再是预缩放的 32/48px 位图——大尺寸下快捷方式箭头模糊的问题已修复。
- 新建或重命名格子不再被已关闭的同名格子残留的文件夹堵死：空格子会接管残留文件夹及其内容。
- 迁移回滚失败不再静默：专用对话框列出搁浅文件夹及其所属格子并提供重试；部分清理会保留剩余清单，不再谎报成功。
- 迁移对话框不再在"应用到全部"遇到被锁文件时无限循环，也不再在对话框关闭后永久等待用户决定。
- 无关联文件改用 DeskBox 自有的打开方式选择器并如实报告结果（系统选择器被取消也会伪装成成功），且不再把"推荐处理器"误判为默认关联。
- 云备份不再包含待办与随记的附件（单个大附件原先会撑大整包上传），还原也不会删除本机附件。
- 合并还原不再复活本机已删除的条目：随记和待办的删除现在会留下墓碑，云快照不会再把它们带回来。
- 服务器已接收但迟迟未列入目录的备份不再被误当作普通成功或失败——备份状态会标注"等待服务器确认"并通知一次，列表延迟的 WebDAV 无法掩盖悄悄丢失的快照。
- 还原的待办格子会收编磁盘上的孤儿数据存储，不再从空白开始；手动排序在还原和重排流程中更可靠地保留。
- 还原包校验改为按实际解出的字节数执行——单文件与总量上限作用于真实数据流——不再采信归档内部声明的大小。

#### 可靠性与升级

- 设备本地格子布局拆分为独立的 widget-layout.json：升级后首次启动自动从 settings.json 收养；损坏文件会被隔离取证并回退 .bak，不再被当作空布局；且不进云备份域——在另一台设备还原样式不会覆盖本机布局。
- 能解析但不是布局文档的文件（空对象或 null 布局）按损坏处理，不再清空桌面。
- 布局与设置成对提交、任一失败即回滚——保存中途崩溃不再留下两个文件指向不同状态的半提交对。格子样式还原改为日志化两段提交并支持崩溃恢复；更新版本写入的布局文件会如实保存失败，不再假报成功。
- 备份快照与设置保存共用写入门，备份不再拍到撕裂的半保存对；还原前安全归档固定到其待还原事务，重试不会叠加或挤掉它；待还原标记的重试次数有上限。
- 文件夹接管前先解析 junction 与符号链接，别名目录无法绕过接管守卫。

## 1.5.4 - 2026-09-18

### English

#### Fixes

- Fix memory climbing and staying high after large batch operations in file widgets (importing, organizing, or cutting thousands of files could leave private memory near 1 GB with no recovery until restart). Settings persistence now streams to disk instead of materializing multi-megabyte buffers, and move-out batches no longer trigger thousands of redundant saves.
- Stop the visible freeze when cutting a large selection out of a widget: the cut-state sweep now runs once per batch instead of once per collection event.
- Bound the undo history retained inside settings.json. Batches beyond the receipt limits keep their history entry as a summary (real item count, no partial undo), so settings.json can no longer grow unboundedly after repeated large operations; existing bloated profiles shrink automatically on the first launch after updating.
- Speed up large widget operations by replacing per-file list scans with a scoped path index and binary insertion during imports and watcher reloads.

### 中文

#### 修复

- 修复文件格子大批量操作（导入、整理、剪切数千文件）后内存攀升且高居不下、需重启才能恢复的问题。设置持久化改为流式写盘，不再生成数 MB 的临时缓冲；移出批处理不再触发数千次冗余保存。
- 修复从格子剪切大量文件时的可见卡顿：剪切状态清扫从每个集合事件一次合并为每批一次。
- 为 settings.json 中的撤销历史设置上限。超出限额的批次保留为摘要条目（真实数量、不做部分撤销），settings.json 不再因反复大批量操作无限膨胀；已膨胀的配置在升级后首次启动时自动瘦身。
- 导入与监视器重载期间用批内路径索引和二分插入替代逐文件列表扫描，大批量操作更快。

## 1.5.3 - 2026-09-16

### English

#### New features

- Add standard startup and an optional scheduled-task method to direct installations. New users default to standard startup; existing installations keep their active method. Failed task registration can fall back to verified standard startup, failed switches preserve the previous entry, and Windows disable choices are respected.

#### Fixes

- Read scheduled-task definitions and rollback snapshots directly as Unicode so non-ASCII account names and installation paths pass registration verification.
- Register notifications before decoding activation arguments, preventing the uninitialized notification-deserializer path during notification launches. Queue early notification input until the main instance is ready, and keep ordinary startup available when notifications are unsupported or cannot register.
- Retry tray creation while the desktop shell starts and terminate fatal initialization failures instead of leaving a headless process holding the instance lock. Extend the watchdog to constructor initialization.
- Retry failed first-time autostart registration on a later launch without consuming the one-time default marker.
- Preserve boolean verification results in diagnostic exports while continuing to hide actual paths and account identifiers.

### 中文

#### 新功能

- 为直装版增加标准自启和可选计划任务。新用户默认标准方式，已有安装保留实际生效的方式；任务注册失败时可回退到验证成功的标准自启，切换失败保留旧入口，并尊重 Windows 禁用选择。

#### 修复

- 直接按 Unicode 读取计划任务定义和回滚快照，避免非 ASCII 账户名及安装路径在注册校验时被读错。
- 先注册通知再解码激活参数，修复通知拉起应用时进入未初始化反序列化路径的问题；初始化期间的通知先排队，等主实例就绪后处理，通知不受支持或注册失败时仍保留普通启动。
- 在桌面外壳启动期间重试托盘创建，不可恢复的初始化失败会退出，避免留下占用实例锁的无界面进程；看门狗同时覆盖构造阶段。
- 首次自动开启自启失败后允许后续启动重试，不再提前消耗一次性默认标记。
- 在诊断导出中保留布尔校验结果，同时继续隐藏实际路径和账户标识。

## 1.5.2 - 2026-09-15

### English

#### Fixes

- File widgets no longer cap their contents at the first 30 items. Folders up to the render threshold show every item again, and larger folders extend the rendered window whenever the visible area is not yet filled (1.5.1 could leave tall widgets stuck at 30 items with no way to reach the rest — reported through the in-app feedback channel).

### 中文

#### 修复

- 修复文件格子最多只显示前 30 个项目的问题。不高于渲染阈值的文件夹恢复显示全部条目，更大的文件夹在可视区域尚未填满时自动扩展渲染窗口（1.5.1 中较高的格子可能停在 30 项且无法查看其余内容——经应用内反馈渠道报告）。

## 1.5.1 - 2026-09-15

### English

#### New features

- Dropping files onto an application shortcut tile now opens them with that application, both for drops from the desktop and drags between widgets; non-executable or unverifiable targets keep the default system behavior.
- Hovering a file you are dragging over a widget-group tab for a short dwell now switches to that member, so multi-widget groups can be reached without dropping the file first.
- Added a sixth global hotkey preset for the hardware Copilot key (delivered as Win+Shift+F23 by most keyboards), including the show-desktop special case.
- In click-collapse mode, clicking a widget's title bar now collapses it directly; the identity area keeps its double-click meaning through a short delayed window.
- The search popup gains Images and Documents result tabs; switching tabs scrolls back to the top, and the category filter resets for each new query.
- Added an in-app feedback entry point in Settings that opens the feedback dialog with diagnostics context (delivery depends on the feedback service backend).
- Direct-install autostart now registers a least-privilege logon task as the single startup entry; the legacy Run key is treated only as a migration source, and a task disabled by the user is never bypassed.

#### Fixes

- Changing the default storage location no longer fails when a widget folder contains read-only files (a common trait of files received over chat apps, cloud drives, or attachment bundles): source cleanup now clears the read-only attribute before deleting and restores it if the delete is blocked.
- Source cleanup only deletes files that were verifiably copied and unchanged; a file that appears or changes inside the folder during the move is kept in both places instead of being deleted.
- When the old folder cannot be cleaned up after a complete copy, the migration finishes and offers to move the leftover folders to the recycle bin instead of failing and rolling back; retrying into a folder that still holds a previous attempt's copy offers to clear it first instead of creating "name (2)" duplicates. Dropping folders into widgets, organizing desktop files, and moving a deleted widget's contents back to the desktop share the same fixes.
- The recommended-apps grid in the search popup now responds to the mouse: single-click selects, double-click opens, and arrow keys plus Enter launch the highlighted card (mouse handling had silently never worked since the grid was introduced), and icons now resolve on the very first open instead of appearing only after reopening the popup.
- Opening a file with no shell association now raises the system Open With picker instead of appearing dead, success toasts for opens were removed, and the selection ghost after clicking an item is suppressed.
- Opening a shortcut whose stored target is gone now reports the lost target instead of claiming the request was handed to Windows.
- Dropping hidden or otherwise undisplayable shortcuts no longer swallows them silently — the drop is rejected as a whole with feedback, so files never land in the folder without a tile.
- Renaming a widget no longer leaves an empty tile when the on-disk rename lands inside the one-second save debounce window.
- Capsule transitions are fully repaired: collapsing a widget no longer leaves a residual 4-DIP upward offset on the title bar of the next expansion, and the first expansion after a fresh launch no longer leaves capsule icon and title ghosts floating over the expanded body (both were Composition properties left at their last animation frame or aborted mid-completion).
- Clicking an item in the native Windows context menu no longer stalls the whole system for one to two seconds: the low-level mouse hook moved off the UI thread onto a dedicated pump thread and unloads as soon as the menu closes.
- Associated icons whose artwork sits inside a larger transparent canvas no longer shrink inside file tiles; the significant-alpha boundary check re-issues the icon at its native frame size.
- Organize Desktop recovery is hardened: abandoning an unrecoverable restore has an explicit confirmation and diagnostics path, orphaned recovery journals are cleared, same-volume frees are exempt from the space check, failure messages are specific, and widget-mapping conflicts auto-resolve or reveal the conflicting tiles instead of failing silently.
- The recycle-bin third-level confirmation can no longer fail to appear in Smart mode because of a missing lease, and deleting a widget whose managed folder is empty now removes the empty folder outright.
- Search, notes, and other popup windows opened during a quick-reveal (tray or hotkey) session no longer sink below the raised widget layer while it stays on top.
- Switching the active member of a stack no longer flashes the previous member's tiles; the popover clears and refills its containers on switch.
- Search-row selection indicators align with the text center, and row heights are cached with a highlight retry after lazy metadata loads.
- Widget-local failure dialogs (delete and rename failures, the color picker) became in-widget feedback bars and flyouts instead of ContentDialogs that small widget windows clipped.
- Orphaned todo widget data is cleaned up, and cache directories are excluded from automatic backups.

#### Performance and memory

- File widgets now render a windowed slice of very large folders and hydrate more rows as you scroll, so opening a folder with thousands of files no longer freezes the interface.
- First launch after a fresh install is faster: shell icon extraction runs as one batched request through the thumbnail proxy instead of per-item broker round trips.
- New installations now default to the Resource saver performance preset: visible-idle maintenance after 5 minutes, hidden cache release after 30 seconds with full recreatable-cache scope, and the small cache budget. The experimental immediate hidden working-set trim waits 3 seconds after hiding, and quick hide/show round trips trim at most once. Existing settings are never rewritten on upgrade.
- Marquee selection applies incrementally instead of clearing and refilling the list, display-topology changes (plug, unplug, resolution) are event-driven instead of a two-second poll, and the retired smart animation adapter stack plus throttled text-shadow reconciliation remove idle animation overhead.
- Capsule expansion animations only animate the properties the transition actually changes, and window bounds commits during animations are batched, removing start/stop cost from opening frames.

#### Interface

- Interaction chrome — the group drop-preview outline, capsule position-rail dots, and title wheel feedback — now draws the neutral interaction tone instead of the accent color and re-resolves correctly on light/dark flips.
- Corner radii across tiles, search rows, note cards, and todo rows converge to a tighter scale, and the immediate-trim setting documents its 3-second grace window in all 12 languages.

### 中文

#### 新功能

- 拖放文件到应用快捷方式格子上，现在会用该应用打开文件；桌面拖入与格间互拖均支持，非可执行或无法验证的目标仍按系统默认行为处理。
- 拖动文件时在分组标签上悬停片刻即切换到对应格子，多格组内拖拽不再需要先放下文件。
- 新增第 6 个全局热键预设：Copilot 实体键（多数键盘以 Win+Shift+F23 上报），并处理了系统显示桌面的特判。
- 点击收起模式下，点击格子标题栏即直接收起；身份区通过短暂的延迟双击窗口保留原有双击语义。
- 搜索弹窗新增图片与文档结果 Tab；切换 Tab 滚动回到顶部，分类筛选随新查询自动重置。
- 设置中新增应用内一键反馈入口，带诊断上下文打开反馈弹窗（实际送达依赖反馈服务后端）。
- 直装版自启动改为注册最小权限登录任务作为唯一启动入口；旧 Run 键仅作为迁移来源，用户禁用的任务不会被绕过。

#### 修复

- 修改默认收纳路径不再因格子文件夹里有只读文件而失败（聊天工具、网盘、附件包收到的文件常带只读属性）：清理源目录前会先清除只读属性，删除受阻时恢复原属性。
- 源目录清理只删除已确认复制且未发生变化的文件；搬移期间在文件夹里新出现或被修改的文件会在两边同时保留，绝不会被误删。
- 复制完成后旧文件夹清不掉时，迁移正常完成并提供把残留文件夹移入回收站的选项，而不是判为失败并回滚；重试的目标里还有上次留下的副本时，会先提示清理而不是复制出一堆「名称 (2)」。拖文件夹进格子、整理桌面文件、删除格子时把内容移回桌面走同一套修复。
- 搜索弹窗推荐区的应用图标现在响应鼠标：单击选中、双击打开、方向键加 Enter 启动高亮卡片（该区域自上线以来鼠标操作一直静默无效），并且图标在首次打开时即可解析显示，不再需要第二次打开。
- 双击无文件关联的文件现在弹出系统「打开方式」选择器而不是毫无反应；打开成功的 toast 提示已移除，点击后的选中残留也被抑制。
- 打开目标已丢失的快捷方式现在明确提示目标丢失，不再谎报"已交给系统打开"。
- 拖入隐藏属性或无法显示的快捷方式不再被静默吞掉——整笔拒绝并给出反馈，文件不会进目录后凭空没有格子。
- 重命名格子不再因磁盘改名落在一秒保存防抖窗口内而留下空格子。
- 胶囊过渡彻底修复：收起格子后再次展开，标题栏不再残留 4 DIP 的上移偏移；全新安装后首次展开胶囊，展开区域中间不再残留胶囊图标与标题（两者分别是合成动画属性停在最后一帧、以及完成链被异常中断所致）。
- 点击 Windows 原生右键菜单项不再令整机卡顿 1-2 秒：底层鼠标钩子从 UI 线程移到专职泵线程，菜单关闭即卸载。
- 关联图标画布带大透明边距时不再在文件格子内缩水；显著 alpha 边界检测会按原始帧尺寸重新取图。
- 整理桌面恢复强化：不可恢复的放弃有明确确认与诊断出口、孤儿恢复日志被清理、同卷释放豁免空间检查、报错信息具体化、格子映射冲突自动解决或揭示冲突格子，不再静默失败。
- 回收站第三级确认不再因缺少租约而在 Smart 模式下弹不出；删除管理文件夹已空的格子时直接删除空文件夹。
- 快捷唤起（托盘或热键）期间打开的搜索、随记等弹窗不再沉到置顶的格子层下面。
- 切换叠放活动成员不再闪现前一成员的瓦片；弹层在切换时清空并重填容器。
- 搜索行选中指示条与文字中心对齐；行高缓存并在懒加载元数据后重试高亮。
- 格子内的失败弹窗（删除、重命名失败与取色器）改为应用内反馈条与 Flyout，不再被小窗口裁剪。
- 清理孤儿待办数据，自动备份不再包含缓存目录。

#### 性能与内存

- 文件格子对超大文件夹改为窗口化渲染，滚动时按需水合更多行，打开上千文件的文件夹不再卡死界面。
- 全新安装后的首次启动更快：Shell 图标提取改为通过缩略图代理单次批量请求，不再逐项往返。
- 全新安装的默认性能预设改为「节省资源」：可见空闲维护 5 分钟、隐藏后 30 秒释放全部可重建缓存、较小缓存预算。实验性的「隐藏后立即裁剪工作集」改为隐藏 3 秒后执行，连续隐藏/显示最多裁剪一次。升级安装绝不改写既有设置。
- 框选改为增量应用不再清空重填；显示器拓扑变化（插拔、分辨率）改为事件驱动不再 2 秒轮询；退役智能动画适配栈并节流文本阴影对账，消除空闲动画开销。
- 胶囊展开动画只动画该过渡实际变化的属性，动画期间的窗口边界提交改为批量合并，消除起始帧的启停开销。

#### 界面

- 交互元素——组拖放预览描边、胶囊位置指示点、标题滚轮反馈——改用中性交互色，不再跟随强调色，亮暗主题切换即时正确刷新。
- 瓦片、搜索行、随记卡片与待办条目的圆角收敛到更紧凑的档位；「隐藏后立即裁剪」设置在全部 12 种语言中说明了 3 秒宽限窗口。

## 1.5.0 - 2026-09-06

### English

#### New features

- Added automatic data snapshots with a configurable schedule: enable or disable backups (on by default), choose the interval from every 5 minutes to every 5 days (daily by default), keep between 3 and 30 snapshots (7 by default), and optionally store them in a custom directory. Invalid values hand-edited into the configuration file are normalized to the nearest preset, and a custom directory that becomes unavailable falls back to the default recovery folder with a single notification per degradation cycle.
- Redesigned Organize Desktop around a desktop preview card: tile selection is expressed through clear selected/unselected opacity, re-scanning keeps your previous selections (newly appearing files start unchecked), and the entry action is now "Preview organize". The source picker can optionally include the shared Public Desktop; moving its files may request administrator approval, a canceled approval keeps the completed personal-desktop work, and interrupted operations can be resumed or recovered at the next startup.
- Folder shortcuts (`.lnk`) that point inside the widget's own managed tree now open the folder inside the file widget instead of File Explorer; external, broken, or unverifiable shortcuts keep the default system behavior.
- Quick Capture and Todo each gained independent list and content text-size sliders in Settings; when left unset they keep following the global appearance text size.
- Added a Glance clock time-format setting: follow system (default, without AM/PM markers), 24-hour, or 12-hour.
- Added an optional setting to show the native Windows context menu when right-clicking a single file tile (off by default); stacks and multi-selection keep the built-in menu.
- File, folder, and `desktop.ini` custom icons are now fetched as 256-px high-resolution Shell icons with shortcut overlays preserved, and internet shortcuts (`.url`) resolve their icons through the Shell, so covers and per-user associations (for example Steam) display correctly.
- Added an experimental performance setting that trims the working set immediately after all widgets finish their hide animation (pairs with "Compress memory when idle").

#### Fixes

- Stabilized internal drag completion: a pointer release no longer rebuilds the file list before the Shell drop completes, and entering a drop revokes any provisional Move acceptance, so internal reorders can no longer trigger Shell shortcut cleanup.
- Inline rename fields now reliably receive keyboard focus across every entry point (group title, file item, stack popover, Quick Capture item), and a popup stealing focus within 300 ms is reclaimed instead of treated as a commit.
- Steam shortcuts are no longer treated as uninstalled when the Steam library sits on an unavailable removable or network drive; the probe reports "unknown" and keeps the item visible.
- Dropping files into the directory they already occupy — including junction- and symlink-resolved paths, the grid root, and stack popovers — is rejected up front with clear feedback instead of performing a duplicate transfer.
- Recursive folder copies now detect junction and symbolic-link cycles, and moving a folder into itself (including through a link) is refused.
- Shortcut health checks no longer mark network-share roots or environment-variable targets as broken; only a locally missing target is reported.
- Opening a file no longer leaves press or hover highlight on the item, and returning to the parent folder no longer reselects the folder you just exited.
- File icons refresh correctly after a file is moved out and back into a managed path, because watcher events now clear every cached icon variant, including failed lookups.
- File-widget mapping validation rejects paths that overlap the managed storage root or another widget's mapped directory.
- Settings and data files save more robustly: when atomic replacement fails, a verified in-place write is used, and a corrupt primary file can be recovered from the automatic backup.
- Group-tab drag reordering rolls back to the previous order when saving fails, and no longer writes when nothing changed.
- The in-app updater's official-download action opens the website instead of a mirror direct link, and update notes render as plain text.
- Fixed visual residue that could remain after a widget finished its compact-transition animation.
- Dragging files into a grid across volumes now posts Shell change notifications (per-item rename plus a forced directory refresh), so Explorer views — including OneDrive-backed desktops — no longer keep stale icons of moved files until a manual refresh.
- Quick Capture and Todo compact capsules show a static, ellipsized preview instead of a scrolling marquee, which previously displayed only a truncated fragment of long content.

#### Performance and memory

- Settings sections are now created on demand when first navigated to, so the Settings window opens faster and keeps a smaller resident tree; the settings search index is generated from localization keys, so search finds settings in sections that have not been created yet.
- Thumbnail and icon proxy payloads are read directly into their final buffer without growth-buffer copies.
- File items instantiate only the active layout (icon or list) instead of both, and widget title icons load their geometry lazily.
- High-resolution Shell icon requests are throttled through a bounded queue, keeping the icon proxy responsive while many icons load at once.

#### Interface

- Widget title bars are more compact (40-px minimum row with tightened padding).
- Group tabs use a native TabView appearance with a translucent selected background and content-sized labels.
- The Settings update section was rebuilt as a detail flow with clearer progress and action layout.

### 中文

#### 新功能

- 新增数据自动快照备份：可开关（默认开启）、可选备份间隔（5 分钟到 5 天共 6 档，默认每天）、保留份数（3~30 份，默认 7 份），并支持自定义备份目录。手工编辑配置文件写出的非法值会自动归一化到最接近的预设；自定义目录不可用时自动降级到默认恢复目录，并在每轮降级中只提醒一次。
- 整理桌面围绕桌面预览卡重新设计：瓦片选中状态用明确的透明度区分，重新扫描会保留之前的选择（新出现的文件默认不勾选），入口动作改为「预览整理」。来源选择可选择纳入公共桌面；移动公共桌面文件可能弹出管理员授权，取消授权时个人桌面已完成的部分保留，被中断的操作可继续恢复，下次启动也会提示处理挂起的恢复。
- 指向格子自身收纳目录内的文件夹快捷方式（`.lnk`）现在直接在文件格子内展开，不再跳转资源管理器；指向外部、损坏或无法验证目标的快捷方式仍按系统默认方式打开。
- 快捷捕捉和待办各自新增「列表文字大小」「内容文字大小」滑杆设置；未设置时继续跟随全局外观字号。
- 时光时钟新增时间格式设置：跟随系统（默认，不带上午/下午标记）、24 小时制或 12 小时制。
- 新增可选设置：右键单个文件格子时弹出 Windows 原生菜单（默认关闭）；叠放与多选仍使用内置菜单。
- 文件、文件夹及 `desktop.ini` 自定义图标改用 256px 高分辨率 Shell 图标，快捷方式小箭头等叠加层保持正确；网址快捷方式（`.url`）图标改由 Shell 解析，Steam 封面和按用户关联的图标可正确显示。
- 新增实验性性能设置：全部格子隐藏动画结束后立即裁剪工作集（需与「空闲时压缩内存占用」配合使用）。

#### 修复

- 稳定内部拖拽的完成顺序：鼠标释放不再在系统 Drop 完成前重建文件列表，进入放置时会先撤销临时接受的移动操作，内部排序不会再触发 Shell 对快捷方式的清理。
- 内联重命名框在所有入口（小组标题、文件项、叠放弹窗、快捷捕捉条目）都能可靠获得键盘焦点；打开后 300 毫秒内被弹窗抢走的焦点会自动夺回，不再被误判为提交。
- Steam 库位于不可用的可移动盘或网络盘时，Steam 快捷方式不再被判定为「已卸载」而隐藏；探测结果归为「未知」并保留条目。
- 把文件放到它已经所在的目录——包括经过 junction/符号链接解析的路径、格子根目录和叠放弹窗——会提前拒绝并给出明确反馈，不再执行无意义的重复传输。
- 递归复制文件夹时检测 junction 与符号链接循环；把文件夹移动进自身（含经链接）会被拒绝。
- 快捷方式健康检查不再把网络共享根目录或含环境变量的目标误标为损坏；只有本地目标确实缺失才报告。
- 打开文件后不再残留按压或悬停高亮；返回上级文件夹不再重新选中刚退出的文件夹。
- 文件移出又移回收纳路径后图标正确刷新：目录监视事件现在清除全部图标缓存变体，包括失败的记录。
- 文件格子的路径校验会拒绝与收纳存储根或其他格子映射目录重叠的路径。
- 设置与数据文件保存更健壮：原子替换失败时改用经过验证的就地写入；主文件损坏时可从自动备份恢复。
- 小组标签拖拽排序在保存失败时回滚到原顺序，顺序没有变化时不再写设置。
- 应用内更新的「官方下载」改为跳转官网而非云盘直链，更新说明以纯文本呈现。
- 修复格子完成收纳（压缩）过渡动画后可能残留的视觉残影。
- 跨盘把文件拖入格子后，资源管理器视图（包括 OneDrive 同步的桌面）不再残留已移走文件的图标：托管移动现在补发 Shell 变更通知（逐项改名加强制目录刷新），无需手动刷新。
- 快捷捕捉与待办的胶囊改为静态省略号预览，不再滚动长文本——此前跑马灯只能显示被截断的片段。

#### 性能与内存

- 设置分区改为导航到时才创建，设置窗口打开更快、常驻界面树更小；设置搜索索引由本地化键生成，未创建的分区里的设置项也能被搜到。
- 缩略图与图标代理的载荷直接读入最终缓冲区，去除增长缓冲的整块拷贝。
- 文件项只实例化当前使用的布局（图标或列表二者其一），小组件标题图标按需加载几何。
- 高分辨率 Shell 图标请求经有界队列限流，大量图标同时加载时代理仍保持响应。

#### 界面

- 小组件标题栏更紧凑（最小行高 40，内边距收紧）。
- 小组标签改用原生 TabView 外观，选中背景半透明、标签宽度按内容自适应。
- 设置的更新分区重构为详情流，进度与操作按钮排版更清晰。

## 1.4.9 - 2026-09-01

### English

- Fixed unbounded memory growth from repeatedly opening and closing the Settings window: each cycle used to leak a full native XAML tree (~10 MB) due to a known WinUI 3 window-close defect. The settings window is now reused — closing hides it and the same instance is reshown, with state refreshed on reopen.
- The idle deep memory collection no longer gives up when vetoed by its 120-second cooldown: it retries with backoff until the finalizer collection actually runs.
- Switching widget materials no longer destroys and recreates system backdrop controllers (their kind is mutable), eliminating per-switch native handle accumulation; DWM theme attributes are only re-issued when the theme actually changes.
- Restored the pre-1.4.5 idle memory compression behind a new setting, "Compress memory when idle" (on by default, in Performance settings): after the hidden-idle deep cleanup completes, the working set is paged out (e.g. 350 MB down to under 10 MB); while widgets are visible it only runs when the user is fully away and the footprint exceeds the original bloat thresholds.
- Hardened file-open interactions: opening is gated and traced, runs on a bounded STA runner, and file items get opening animations and text scaling.
- Renaming a file to a different extension now asks for confirmation using the Windows extension-change warning; the stack popover supports in-place rename.
- Stabilized the complete file drag protocol across Windows 10 and Windows 11: normal left-button drag-out no longer opens an operation chooser, internal sorting and stack membership never authorize Shell source deletion, and files can again move between the surface and stacks in both inline and popover modes. Session-scoped payload caching and guarded pointer-release recovery prevent stale targets and insertion lines that do not commit.
- File-widget empty states now follow the underlying source collection, so importing the first item hides the empty view immediately and moving out the final item restores it immediately.
- Full Native AOT Direct packages now include and architecture-audit the restore-locked Windows App Runtime Insights resource required by Windows 10 notification initialization.
- Startup registration was refactored into direct and store services with contract tests.
- Release validation: x64 test suite 3118/3118 passed; Debug and Release Native AOT builds verified (Release AOT steady state: ~115 MB private / ~171 MB working set).

### 中文

- 修复反复打开/关闭设置窗口导致的内存无上限增长：每次开关都会因 WinUI 3 已知的窗口关闭缺陷泄漏一整棵原生界面树（约 10 MB）。设置窗口改为复用——关闭即隐藏，再次打开时复用同一实例并刷新状态。
- 空闲深度内存回收被 120 秒冷却否决后不再放弃，改为退避重试，直到终结器回收真正执行。
- 切换格子材质不再销毁重建系统背景控制器（材质类型本身可变），消除了每次切换的原生句柄累积；DWM 主题属性仅在主题实际变化时重新下发。
- 以新设置项「空闲时压缩内存占用」恢复了 1.4.5 之前的空闲内存压缩（默认开启，位于性能设置）：隐藏后的深度清理完成时把工作集换出（例如 350 MB 压到 10 MB 以内）；格子可见时仅在用户完全离开且占用超过原有膨胀阈值时才执行。
- 加固文件打开交互：打开操作加闸与追踪，运行在有界的 STA 执行器上，文件项增加打开动画与文字缩放。
- 重命名为不同扩展名时使用 Windows 扩展名变更警告进行确认；叠放弹窗支持就地重命名。
- 稳定了 Windows 10/11 的完整文件拖拽协议：普通左键拖出不再弹出操作选择菜单，内部排序和叠放关系调整不再授权 Shell 删除源文件，弹窗与非弹窗模式均可在格子和叠放之间正常移入、移出。按拖拽会话隔离的载荷缓存和受边界保护的鼠标释放恢复，避免复用旧目标以及“有插入线但未提交”的问题。
- 文件格子的空状态改为跟随底层源集合，拖入第一个项目后立即隐藏，移出最后一个项目后立即恢复。
- Full Native AOT 直发包现在会补入并校验 Windows 10 通知初始化所需、由还原版本锁定的 Windows App Runtime Insights 资源及其架构。
- 启动注册重构为直连与商店两个服务，并补充契约测试。
- 发布验证：x64 测试套件 3118/3118 通过；Debug 与 Release Native AOT 构建均已验证（Release AOT 稳态：私有约 115 MB / 工作集约 171 MB）。

## 1.4.8 - 2026-08-29

### English

- Unified Direct releases on standard-named Full Native AOT installers that bundle the matching Windows App Runtime. In-place upgrades now remove only files owned by an older DeskBox payload, preventing obsolete private runtime DLLs from surviving across installer variants (issue #137).
- Resolved mapped folder junctions and symbolic links to their physical traversal paths at runtime while preserving the configured logical path, avoiding Windows RedirectionGuard failures and following junction retargets during refresh and watcher reconnects.
- Interactive file deletions now delegate confirmation to the Windows Shell, following each user's Explorer settings instead of a DeskBox dialog (issue #86). Permanent deletes use the native prompt, and Native AOT moves surface the system name-conflict dialog instead of silently overwriting. Background cleanup and rollback remain silent.
- Folder watchers that hit a persistent access-denied subtree (broken ACLs on a nested folder) now back off on a long interval with a single warning in the log, instead of restarting and erroring every few seconds. Recovery after fixing permissions or reconnecting a drive still happens automatically.
- A failing icon-only desktop.ini watcher no longer marks the whole folder as degraded; the listing and the main watcher keep working.
- Widgets created while no usable display work area existed (for example with a cloud-gaming virtual adapter as the primary display) are re-placed automatically once a usable display appears, instead of permanently stacking at default coordinates.
- DeskBox shows a one-time informational toast when the primary monitor is backed by a virtual display adapter; certain virtual GPU drivers are known to break WinUI 3 rendering and layout.
- Stack popovers keep their requested column count at fractional DPI scales (125%, 150%, …): the viewport reserve now scales with the grid shape, because per-item physical-pixel rounding adds up to one DIP per column and a fixed one-DIP reserve still wrapped 3-column grids into 2+1 rows.
- DeskBox maintains an independent `DeskBox Files.lnk` entry for the managed storage folder. Existing users keep the default-on behavior, the path follows a storage migration, and uninstall offers to create a collision-safe shortcut when managed files remain.
- Windows 10 now forces square widget and capsule-media corners at render time while preserving the user's saved preference for a later Windows 11 upgrade. Windows 11 continues to apply the selected corner mode to the outer window and embedded media surfaces.
- New installations and restored defaults now use the Standard weather skin, while the Rich skin remains available as an explicit choice.
- Search keyboard navigation now keeps the selected row and highlight synchronized after arrow-key movement and Ctrl+Tab tab cycling. Search tabs are text-only, content-sized, and use a taller, better-spaced selection indicator.

### 中文

- 直发版统一采用标准文件名的 Full Native AOT 安装包，并内置匹配架构的 Windows App Runtime。覆盖升级只清理由旧版 DeskBox 载荷拥有、且新版不再包含的文件，避免不同安装包形态切换后残留旧的专用运行时 DLL（issue #137）。
- 文件夹映射在运行时会将目录联接和符号链接解析到物理访问路径，同时保留用户配置的逻辑路径，避免 Windows RedirectionGuard 拒绝访问，并在刷新或监视器重连时跟随联接目标变化。
- 交互文件删除的确认交由 Windows Shell 原生对话框承担（issue #86），并跟随用户的资源管理器设置；永久删除使用系统提示，Native AOT 移动遇到同名冲突时显示系统处理界面而不再静默覆盖。后台清理和回滚仍保持静默。
- 文件夹监视器命中持久性拒绝访问的子目录（嵌套文件夹 ACL 损坏）时，按较长间隔退避并只记录一次警告，不再每几秒重启报错。修复权限或重新连接磁盘后仍会自动恢复。
- 仅用于刷新图标的 desktop.ini 监视器失败不再把整个文件夹标记为降级；列表和主监视器照常工作。
- 在没有可用显示器工作区时创建的格子（例如云游戏虚拟显卡作为主显示器），会在可用显示器出现后自动重新放置，不再永久堆叠在默认坐标。
- 当主显示器由虚拟显卡提供时，DeskBox 会给出一次性信息提示；已知部分虚拟 GPU 驱动会破坏 WinUI 3 的渲染与布局。
- 分数缩放（125%、150% 等）下叠放弹窗保持请求的列数：视口余量改为随网格形状伸缩——每列的逐项物理像素取整最多累积 1 DIP，固定的 1 DIP 余量仍会把 3 列网格挤成 2+1 换行。
- DeskBox 会维护一个独立的 `DeskBox Files.lnk` 快捷方式，指向当前收纳目录；老用户默认启用，收纳路径迁移后会跟随更新，卸载时发现仍有收纳文件则询问是否创建不会覆盖其他文件的快捷方式。
- Windows 10 在实际渲染时强制使用直角外框和胶囊媒体内图，同时保留用户保存的圆角偏好，之后升级到 Windows 11 可继续使用；Windows 11 会按所选圆角设置应用到窗口和媒体内图。
- 新安装和恢复默认设置时，天气默认使用简洁的标准样式，丰富样式仍可手动选择。
- 搜索上下键移动和 Ctrl+Tab 切换 Tab 后，选中文件与高亮保持同步；搜索 Tab 只保留文字，宽度按内容适配，指示条更高且与文字留有更舒适的间距。

## 1.4.7 - 2026-08-29

### English

- Moved extended Windows Shell context menus into an isolated helper process, so a faulty third-party Shell extension can no longer terminate the DeskBox process.
- Fixed 3x3 stack popovers wrapping five items as 2+2+1 at fractional DPI scales; the layout now reserves a physical-pixel-safe viewport and pins the requested row/column geometry explicitly.
- Kept hidden desktop-layer widgets hidden during Explorer drag and activation transitions, while preserving the expected peer order for expanded capsules.
- Restored Native AOT binding metadata for Glance calendar day decorations.

### 中文

- 将“更多系统操作”菜单移入独立辅助进程，第三方 Shell 扩展异常时不再连带结束 DeskBox 主进程。
- 修复 3x3 叠放弹窗在部分 2K、高 DPI 电脑上将五个项目错误排成 2+2+1 的问题；布局会预留覆盖物理像素舍入的视口空间，并明确固定行列尺寸。
- 修复在资源管理器桌面拖拽与激活状态切换期间，隐藏的桌面层格子偶发重新显示的问题，同时保持展开胶囊之间的正确层级。
- 补齐时光日历日期装饰数据的 Native AOT 绑定元数据。

## 1.4.6 - 2026-08-28

紧急修复了部分系统下，格子间拖动 `.lnk` 快捷方式会被误删除并进入回收站的严重问题。

### English

DeskBox 1.4.6 is a major feature, performance, and runtime update. The notes below cover everything added or changed since 1.4.3.

#### Important before updating

- DeskBox now uses Windows App SDK and Windows App Runtime 2.4 instead of 2.2. A PC that only has the 2.2 runtime will download and install 2.4 once during a Direct-installer update; this is expected and does not remove the older shared runtime used by other applications.
- The installer downloads Windows App Runtime 2.4 only when it is missing. A restart may be requested after runtime installation. For a fully offline update, install the matching x64 or ARM64 Windows App Runtime 2.4 first.
- GitHub Direct builds now use Native AOT and no longer download or require a separate .NET 10 runtime.
- Normal in-place updates keep the existing DeskBox settings, widget layouts, Todo, Quick Capture, and managed files. The updater also pins the current-user or all-users install scope so a silent update cannot switch scope unexpectedly.
- The minimum supported system remains Windows 10 21H2 (build 19044), and the Direct installer now enforces that requirement.

#### Performance and resource use

- Added Balanced, Resource saver, and Custom performance modes under Settings > General > Performance and resources.
- Custom mode can control hidden-widget cache cleanup, visible-idle cleanup, transient-window release, icon/thumbnail/image cache budget, and individual continuous animations such as text marquee, vinyl rotation, Glance image rotation, and capsule effects.
- Hidden and inactive widgets now release recreatable UI surfaces, decoded images, icons, and thumbnails according to the selected policy. Search and other temporary windows can also release their visual trees after remaining hidden.
- Reused process-wide WinRT settings objects, shared brushes, cached window factories, batched background work, and targeted stack updates reduce repeated allocations, redundant settings fan-out, and full list rebuilds.
- File widgets, Music, and other surfaces avoid unnecessary refreshes when their data is still current, reducing idle CPU and background work without delaying real changes.
- Window animation pacing adapts to the refresh rate of the current display, with additional frame-pacing and backdrop safeguards for Windows 10.

#### Multi-display layouts, movement, and reveal

- DeskBox now stores a separate widget layout for each known monitor topology. Reconnecting a previous display arrangement restores the positions, sizes, group surfaces, and capsule placement saved for that arrangement.
- Display hot-plug, work-area, and DPI changes are stabilized before restore, and layout writes are paused during the transition so temporary coordinates do not overwrite a known layout.
- A replacement or differently scaled monitor receives a proportional in-bounds layout instead of leaving widgets off-screen.
- Hold Ctrl while dragging a widget title to move all eligible widgets on the current display as one bounded group.
- Widget snapping now works while moving as well as resizing, supports a configurable gap, and keeps screen-edge placement inside the usable work area.
- Added a Quick Reveal layer for temporarily showing widgets above other windows without permanently changing their desktop-layer behavior.

#### Hotkeys and desktop activation

- Global activation now provides ready-made choices for F7 (default), double Ctrl, Alt+Space, Win+Space, and a standalone Win-key tap, while retaining custom shortcut recording.
- Reserved Windows combinations show their system-side effects before they are enabled; modifier chords and incomplete taps are rejected so they do not trigger DeskBox accidentally.
- Added an optional double-click on a blank desktop area to show or hide all widgets. Icon clicks and distant or slow clicks are excluded.
- Quick Reveal preserves the first activating click and dismisses only for the matching desktop action, reducing lost clicks and unexpected hides.

#### File stacking 2.0 and capsule interaction

- File stacking now separates the master switch from automatic grouping. Manual stacks remain available when automatic grouping is off, and automatic stacking is off by default for new users.
- A stack can open inline or in a separate popover. Popovers support Adaptive, 3×3, and 5×5 layouts, vertical overflow scrolling, and either the widget material or a neutral acrylic style.
- Popover placement follows the source stack and current work area, adapts to item count and file-widget layout, and stays within screen edges.
- Stack popovers now share the file grid's icon size, density, filename, selection, and Ctrl+mouse-wheel sizing behavior.
- Interacting with a popover, context menu, drag operation, title editor, or close confirmation keeps a hover-expand capsule or widget group open until the interaction is finished and the pointer has left.
- Switching between stacks no longer reveals the previous stack on the first frame. Reused popover windows bind and compose the new content while hidden before being shown.
- Fixed Native AOT popovers collapsing into one clipped column, repeated opening/closing retaining excess memory, duplicate item activation, and stale first-frame content.
- Capsule settings now use the expansion behavior as the main control. New widgets expand downward by default, the Sensitive hover preset uses 100 ms expand / 200 ms collapse delays, and the Relaxed animation preset consistently uses 360 ms.
- Fixed collapsed-capsule width changes reverting after pointer release on Windows 10, and kept group close confirmations operable while a group is collapsed or hover-expanded.

#### File widgets and Windows integration

- File and stack-popover selection now follows the Windows desktop shape more closely: the highlight fills the available row or column width with a narrow horizontal gap and adapts vertically to the icon and filename.
- File names can now be hidden in icon view in addition to the existing one-line and two-line choices. Each file widget can also override the global icon size, and widgets can be resized down to 50×50.
- Dragging files can follow the Windows default copy/move decision, including cross-volume behavior and modifier-key shortcut creation. Native drop images and target descriptions are used for Explorer, folders, stacks, and file widgets.
- Shell copy and move operations show per-item progress badges while keeping source, destination, and receiving folders protected from conflicting mutations.
- Added Create shortcut, Permanently delete with confirmation and partial-result reporting, and Run as administrator for supported executable targets. DeskBox itself remains at normal user privilege.
- The More menu opens near the originating mouse pointer, with a stable button fallback for keyboard or touch. More system operations uses a Windows 10-compatible native Shell path and reports invocation failures instead of silently succeeding.
- Folder and case-only renames are committed atomically, shortcut icons resolve through Shell PIDLs, and the duplicate full-path tooltip line was removed.

#### Search powered by Everything

- File search now reads Everything's existing index over local IPC and merges file and folder results with DeskBox notes, todos, and settings in the same search window.
- Settings can detect or launch Everything, choose its executable, show connection and permission status, opt into advanced Everything syntax, and filter low-value system/cache paths.
- DeskBox includes the IPC integration component but does not bundle or install the Everything application. File search requires Everything to be installed, running, and explicitly allowed in DeskBox.
- The legacy DeskBox-maintained file index, USN tracking, Windows Index integration, and native search core were removed. DeskBox-owned leftover index data is cleaned automatically, eliminating a duplicate background index.

#### Appearance, media, and everyday details

- Widget foregrounds can follow the app theme or use light, dark, or custom text and monochrome-control colors, with an optional text edge treatment and per-widget overrides.
- Glance adds independent background-image transparency, while Music can switch between available media sessions or follow the system-selected source.
- Todo manual reordering, notification actions, Quick Capture attachments, Glance switching, and feature-widget settings were hardened for Native AOT builds.
- Desktop organization can optionally include retained folders, large files, and items beyond the quick batch, and now explains access-denied, in-use, changed, unavailable, or failed transfers separately.
- Onboarding can recommend a suitable internal non-system drive for managed files. If the selected storage drive is temporarily disconnected, widgets remain intact and recover after the drive returns.
- Weather startup uses fresh cached forecasts immediately, preserves manual locations, bounds automatic retries, and keeps refresh work off the interaction path.

#### Startup, persistence, and packaging reliability

- Startup no longer forces Explorer to create a desktop host while Windows is restoring desktop icon positions. Widget restoration proceeds immediately, while desktop-layer attachment waits for Explorer's existing icon host to stabilize.
- Auto-start now uses the per-user Run entry and appears in Windows Startup apps. Legacy task registrations are migrated when safe, and disabling DeskBox from Windows is reflected by the in-app switch.
- Fixed a Microsoft Store persistence failure that could restore settings and widget data from an older state after reopening DeskBox. Atomic replacement now retries and uses a verified backup/write-through fallback when Windows temporarily blocks destination removal.
- Native AOT compatibility fixes restore settings dropdowns, file stacks, Glance, Music, Todo, Quick Capture, image attachments, support QR images, and multiple-widget switching in Direct builds.
- Installer filenames remain `DeskBox_Setup_<version>_<arch>.exe`, preserving the update contract used by 1.4.3. Direct installers continue to be produced for x64 and ARM64.

### 中文

DeskBox 1.4.6 是一次大型功能、性能与运行环境更新。以下内容为相对 1.4.3 的全部主要变化。

#### 更新前必读

- DeskBox 使用的 Windows App SDK 与 Windows App Runtime 已从 2.2 升级到 2.4。如果电脑只有 2.2，使用官网下载的直发安装包更新时会额外下载并安装一次 2.4；这是正常升级流程，也不会删除其他应用仍在使用的旧版共享运行时。
- 安装器只在缺少 2.4 时下载。安装运行时后，少数电脑可能需要重启。完全离线更新时，请先手动安装与电脑架构一致的 x64 或 ARM64 Windows App Runtime 2.4。
- GitHub 直发版改为 Native AOT 构建，不再需要也不再下载单独的 .NET 10 运行时。
- 正常覆盖更新会沿用现有 DeskBox 设置、格子布局、待办、随记和收纳文件。更新器会固定当前用户或所有用户安装范围，避免静默更新时意外切换安装位置。
- 最低支持系统仍为 Windows 10 21H2（build 19044），直发安装器现在会明确执行这项检查。

#### 性能与资源占用

- 设置 > 常规新增“性能与资源”，提供“均衡”“节省资源”和“自定义”三种性能模式。
- 自定义模式可分别控制格子隐藏后的缓存回收、可见但闲置时的缓存回收、临时窗口释放、图标/缩略图/解码图片缓存容量，以及文字跑马灯、唱片旋转、时光图片切换、胶囊光效与粒子等持续动画。
- 隐藏和非活动格子会按所选策略释放可重建的界面、解码图片、图标和缩略图；搜索等临时窗口长期隐藏后也可释放界面树。
- 复用进程级 WinRT 设置对象、共享画刷、缓存窗口工厂、批处理后台任务，并让叠放只更新实际变化的条目，减少重复分配、设置广播和整表重建。
- 文件格子、音乐等界面会跳过数据仍然有效时的重复刷新，降低闲置 CPU 和后台工作，同时仍会及时响应真实变化。
- 窗口动画会按当前显示器刷新率调整节拍，并为 Windows 10 增加帧节奏和背景材质保护。

#### 多显示器、布局移动与快捷唤起

- DeskBox 会为不同的显示器拓扑分别保存格子布局。重新接入使用过的屏幕组合后，会恢复该组合对应的位置、尺寸、格子组表面和胶囊位置。
- 显示器热插拔、工作区变化和 DPI 变化会先等待状态稳定再恢复；切换期间暂停写入布局，避免临时坐标覆盖已经保存的布局。
- 更换显示器或缩放比例变化时，会按可用工作区比例映射布局，并把格子限制在屏幕范围内，减少格子跑到屏幕外。
- 按住 Ctrl 拖动格子标题，可以把当前显示器上的可移动格子作为一个整体移动，并确保整体不越出工作区。
- 格子吸附同时支持移动和调整尺寸，可设置相邻格子间距，并保证贴近屏幕边缘时仍在可用工作区内。
- 新增“快捷唤起层”，可临时把格子显示在其他窗口上方，不会永久改变其桌面层级行为。

#### 快捷键与桌面唤起

- 全局唤起新增 F7（默认）、双击 Ctrl、Alt+Space、Win+Space、单独按 Win 等预设，同时保留自定义快捷键录制。
- 启用会占用 Windows 行为的组合前会显示明确提示；修饰键组合、未完成按键和系统掩码会被正确排除，减少误触发。
- 新增可选的“双击桌面空白区域显示或隐藏全部格子”，点击桌面图标、间距过远或超时的两次点击不会触发。
- 快捷唤起会保留第一次用于操作格子的点击，只响应匹配的桌面动作进行收起，减少点击丢失和意外隐藏。

#### 文件叠放 2.0 与胶囊交互

- 文件叠放拆分为叠放总开关与自动叠放开关。关闭自动归组后仍可使用手动叠放；新用户默认保留叠放功能，但不会自动把文件归组。
- 点击叠放可选择“当前布局内展开”或“弹出式展开”。弹窗提供自适应、3×3、5×5 布局，内容超出后纵向滚动，并可选择跟随格子材质或使用中性亚克力样式。
- 叠放弹窗会根据来源位置、当前屏幕工作区、文件数量和格子布局自适应尺寸与位置，并保持在屏幕边缘以内。
- 叠放弹窗与文件格子共用图标大小、密度、文件名、选中状态和 Ctrl+鼠标滚轮缩放逻辑。
- 操作叠放弹窗、右键菜单、拖放、标题编辑或关闭确认时，悬停展开的胶囊和格子组会保持展开；交互结束且鼠标移出后才会收起。
- 在不同叠放间切换时，不再在首帧闪现上一次打开的内容。复用窗口会在隐藏状态下完成新内容绑定和合成后再显示。
- 修复 Native AOT 下叠放弹窗退化为单列并裁切内容、反复开关保留过多内存、同一项目重复触发以及复用窗口首帧残留等问题。
- 胶囊设置改为以“展开方式”为主控制项。新格子默认向下展开，“灵敏”悬停预设改为展开 100 ms / 收起 200 ms，“舒缓”动画统一为 360 ms。
- 修复 Windows 10 上收起状态调整胶囊宽度后松手回弹，以及格子组收起或悬停展开时无法操作关闭确认的问题。

#### 文件格子与 Windows 操作

- 文件格子和叠放弹窗的选中区域更接近 Windows 桌面：横向铺满可用列宽并保留窄间距，纵向根据图标和文件名高度自适应。
- 图标视图的文件名除了单行、双行外，还可选择隐藏。每个文件格子可以单独覆盖全局图标大小，格子最小可调整到 50×50。
- 拖入文件可选择“跟随 Windows 默认”，正确处理跨磁盘复制以及修饰键创建快捷方式；资源管理器、文件夹、叠放和文件格子使用原生拖放图像与目标说明。
- Windows Shell 复制和移动会显示逐项进度标记，并在传输期间保护来源、目标和接收文件夹，减少互相冲突的操作。
- 新增“创建快捷方式”“永久删除”和“使用管理员身份打开”。永久删除带二次确认和部分失败结果；管理员权限只用于所选目标，DeskBox 本身继续以普通用户权限运行。
- “更多”菜单会优先出现在本次点击位置附近，键盘或触控操作则回退到按钮锚点。“更多系统操作”改用兼容 Windows 10 的原生 Shell 路径，并在调用失败时报告错误。
- 文件夹重命名和仅修改大小写的重命名改为原子提交，快捷方式图标通过 Shell PIDL 解析，完整路径悬浮提示的重复行也已移除。

#### 搜索改用 Everything

- 文件搜索通过本机 IPC 读取 Everything 已有索引，并把文件、文件夹结果与 DeskBox 的随记、待办和设置合并在同一搜索窗口。
- 设置页可以检测或启动 Everything、手动选择程序、查看连接与权限状态、选择是否允许高级 Everything 语法，并过滤低价值系统与缓存路径。
- DeskBox 随包提供 IPC 集成组件，但不会捆绑或安装 Everything 应用。使用文件搜索需要自行安装并运行 Everything，并在 DeskBox 中明确授权。
- 旧的 DeskBox 自建文件索引、USN 跟踪、Windows 索引集成和原生搜索核心已移除；DeskBox 自己留下的旧索引数据会自动清理，不再维护第二份后台索引。

#### 外观、媒体与日常细节

- 格子文字和单色控件可跟随应用主题，也可选择浅色、深色或自定义颜色，并支持文字边缘效果和单个格子独立覆盖。
- 时光新增独立的背景图片透明度；音乐可在可用媒体会话之间切换，也可跟随系统当前选择的播放源。
- 待办手动排序与通知操作、随记附件、时光切换和功能格子设置在 Native AOT 版本下完成兼容加固。
- 桌面整理可自行选择是否包含文件夹、大文件和超出快速批次的项目，并分别说明无权限、占用中、预览后变化、暂不可用或传输失败等保留原因。
- 新手引导可以推荐合适的内部非系统磁盘存放收纳文件。所选存储盘临时断开时，格子保持原样，磁盘重新连接后自动恢复。
- 天气启动时优先使用仍有效的本地缓存，保留手动位置，并限制自动重试频率，刷新过程不会阻塞主要交互。

#### 启动、数据保存与安装可靠性

- 开机启动时不再强制 Explorer 创建桌面宿主，避免与 Windows 恢复桌面图标位置发生竞争。格子本身会正常恢复，桌面层挂接则等待 Explorer 已有的图标宿主稳定后再完成。
- 开机自启改用用户级 Run 项，并显示在 Windows“启动应用”中；旧计划任务会在安全时迁移，在系统中关闭 DeskBox 后应用内开关也会同步。
- 修复 Microsoft Store 版本可能在重启后恢复旧设置和旧格子数据的问题。原子替换遇到 Windows 暂时阻止删除目标文件时，会重试并使用经过校验的备份与原位写入兜底。
- Native AOT 兼容修复覆盖设置下拉框、文件叠放、时光、音乐、待办、随记、图片附件、支持二维码和多个功能格子切换。
- 安装包继续使用 `DeskBox_Setup_<版本>_<架构>.exe` 命名，保持 1.4.3 使用的更新契约；直发安装器继续提供 x64 与 ARM64 架构。

## 1.4.3 - 2026-08-19

### English

#### Windows 10 motion and materials

- Windows 10 startup now treats a rejected tray Efficiency Mode request as an optional optimization failure, so `WidgetManager` initialization and desktop organization can continue.
- Widget resize, capsule transitions, and full-widget expand or collapse keep moving the real widget windows while reducing redundant UI-thread work and repeated window-position updates.
- Resize guidance is updated more efficiently and restores the illuminated edge feedback without placing a placeholder over the widget.
- Windows 10 receives a dedicated material compatibility path. Unsupported Mica and system-corner choices are identified as Windows 11-only, while acrylic, solid, and fully transparent modes retain their Windows 10 behavior.
- Rapidly interrupted animations now hand off to the latest operation more cleanly, reducing delayed or sticky responses during repeated interaction.

#### Traditional Chinese

- Traditional Chinese (`zh-TW`) is available throughout the app and in both x64 and ARM64 installers.
- Language persistence, update notes, weather descriptions, city search, lunar calendar content, Todo, Quick Capture, and desktop organization now distinguish Simplified and Traditional Chinese.
- Traditional Chinese terminology and punctuation were reviewed for Taiwan usage, with complete resource-key and formatting-placeholder parity across all supported languages.

#### Release packages

- x64 and ARM64 are available as recommended framework-dependent installers and as larger `_Full` offline installers containing private .NET and Windows App Runtime components.

### 中文

#### Windows 10 动画与材质

- Windows 10 拒绝托盘效率模式请求时，会将其视为可选优化失败，继续完成 `WidgetManager` 初始化和桌面整理。
- 格子边缘调整、胶囊切换以及完整格子的展开和收起继续驱动真实窗口，同时减少 UI 线程上的重复计算和窗口位置更新。
- 调整尺寸时的辅助提示改为更轻量的更新方式，并恢复边缘发光反馈，不会用预占位替代真实格子。
- Windows 10 使用独立的材质兼容路径。设置会明确提示云母与系统圆角仅适用于 Windows 11，同时保留亚克力、纯色和全透明模式在 Windows 10 上的对应行为。
- 连续快速操作时，新动画会更顺畅地接替未完成的旧动画，减少延迟和粘滞感。

#### 繁體中文

- 應用程式與 x64、ARM64 安裝程式新增繁體中文（`zh-TW`）。
- 語言儲存、更新說明、天氣描述、城市搜尋、農曆內容、待辦、隨記與桌面整理均能區分簡體和繁體中文。
- 繁中詞彙與標點已按臺灣使用習慣複核，所有支援語言的資源鍵和格式化預留位置保持一致。

#### 发布包

- x64 与 ARM64 同时提供推荐的框架依赖安装包，以及内置专用 .NET 与 Windows App Runtime 的 `_Full` 离线完整包。

## 1.4.2 - 2026-08-16

### English

#### Todo and Quick Capture

- Todo checkmarks stay with the intended task under custom sorting and filtering. Unchecking an item in Completed removes only that task without clearing the next row's checkmark.
- Single-pane Todo detail now uses a clear back arrow and removes the duplicate completion control. Header actions use consistent spacing and a compact frosted surface.
- Clipboard images in Quick Capture show thumbnails in both list and detail views. Copying an image record writes the image itself back to Windows instead of a local path.
- Todo and Quick Capture share equal-size attachment tiles. Images show thumbnails, other files show file icons, and the horizontal strip reveals a remove button on hover.
- Records and Pinned keep their empty states after repeated tab changes. Pinned has its own add card and creates pinned content directly.
- Meaningful Quick Capture drafts are saved before switching records, while an empty draft no longer blocks navigation or creates a blank entry.
- Newly created Todo and Quick Capture widgets include editable localized guides. Resetting either feature restores its guide so the main functions remain easy to discover.
- Markdown tables, code, links, task lists, emphasis, and pasted images render more consistently. Text and semantic accent colors remain readable in both light and dark themes.
- Quick Capture search now opens in the tab row instead of adding another line. The field's clear button removes the query, while Cancel or Esc closes search and restores the tabs.

#### File widgets, stacks, and previews

- Manual stacks remain available when automatic stacking is turned off. Changing the members or order of an automatic stack converts it to a manual stack so later rule updates do not overwrite the change.
- Files can be dragged into a stack from File Explorer, a browser, or another file widget. Members can be removed individually, a stack can be dissolved, and a stack with one remaining member dissolves automatically.
- Dragging an item out of a widget no longer changes its sorting mode. Reordering inside a stack stays local to that stack instead of rearranging the entire file widget.
- Stack expand and collapse transitions use dedicated motion, keyboard handling, focus recovery, and clearer ownership cues. Drop highlights and pulsing borders are cleared as soon as a drag ends.
- File-type and custom stacking rules now follow the selected mode independently, avoiding unexpected groups produced by two rule sets at once.
- Files and applications opened from a file widget now launch through the Explorer desktop shell. They receive the same user environment as desktop-launched items, improving compatibility with local development tools, services, and globally installed integrations.
- When QuickLook reaches the edge of the current file widget, arrow-key navigation can continue into an adjacent visible file widget without closing the preview.

#### Capsule mode, widget groups, and desktop layer

- Capsule expansion direction can be set to Auto, Down, or Up. Fixed directions keep the title edge anchored, including after widgets are hidden and restored with F7.
- Hover auto-expand reconnects after mode changes, hiding, and restoring. Hiding a widget also clears stale hover state and the temporary drag mask.
- Widgets assigned to the desktop layer stay there when their title or empty area is clicked. Dynamic-layer widgets keep their existing temporary foreground behavior.
- Expanding, collapsing, and resizing widgets release interrupted animation work more reliably, making repeated compact-mode operations feel smoother.
- Group wheel navigation no longer stalls during rapid input or jumps two members from one effective step. One switch produces one background highlight instead of repeated flashing.
- First-to-last circular navigation remains available, so continuous wheel movement can keep cycling through the group.
- Newer navigation requests replace unfinished older ones without rolling back an already visible member. Collapsed groups also show a compact position indicator.
- Widgets recover their desktop position more reliably after interaction, display changes, or Win+D, reducing unexpected overlap above other applications.

#### Music and interface polish

- Music transport controls use filled Windows-style icons. Play, pause, previous, and next share one responsive size, while repeat and volume remain compact auxiliary controls.
- Cover mode uses a taller frosted control strip with left-aligned song information and a tighter single-line layout. Record and control modes receive matching spacing and hover treatment.
- Todo, Quick Capture, onboarding, desktop organization, and release notes use clearer frosted action surfaces with more consistent margins and compact controls.
- The floating search window's drag handle uses an opaque light or dark color, avoiding the visible center overlap caused by translucent layers.
- Feature-widget settings use the same colorful icons as widget title bars, with card spacing aligned to the rest of Settings. Several unclear settings descriptions are shorter and more direct.
- The title-bar add button opens the same widget-creation menu from file and feature widgets. Todo and Quick Capture keep their content-specific new-item actions inside their workspaces.

#### Onboarding, search, and smaller details

- The opening logo animation is slower and fades smoothly into the first onboarding step without shrinking toward the corner. The product message stays visible long enough to read.
- Onboarding moves through the main actions more directly and keeps feature-widget choices synchronized with Settings.
- Background search refreshes retain unchanged rows, selection, and resolved icons, reducing visible rebuilding and flicker.
- Weekly high and low temperatures use the same visual scale as their day labels, and several empty, hover, and compact states now follow one consistent style.

### 中文

#### 待办与随记

- 自定义排序和筛选时，待办勾选始终对应实际任务。在“已完成”中取消勾选只会移出当前任务，不会让下一项丢失勾选状态。
- 待办单列详情使用明确的返回箭头，并移除重复的完成按钮。标题与右侧操作获得更合理的空间，顶部加入紧凑磨砂背景。
- 随记剪贴板图片会在列表和详情中显示缩略图。复制图片记录时，写回 Windows 剪贴板的是图片本身，不再是本地路径。
- 待办与随记共用等尺寸附件方块。图片显示缩略图，其他文件显示文件图标，可横向滚动，鼠标移入后出现删除按钮。
- “随记”和“固定”反复切换后仍会显示正确空状态。固定页加入新增卡片，从这里创建的内容会直接固定。
- 切换到其他随记前会先保存有效草稿。空白草稿不会阻止切换，也不会产生空记录。
- 首次创建待办或随记格子时，会加入可编辑、可删除的本地化功能说明。重置数据后也会恢复对应说明。
- Markdown 表格、代码、链接、任务列表、强调文字和粘贴图片显示更加稳定。浅色与深色主题下的正文和语义色都保持清晰。
- 随记搜索会在标签栏原位置展开，不再额外占用一行。输入框内的清除按钮只清空关键词，点击“取消”或按 Esc 才会退出搜索并恢复标签栏。

#### 文件格子、叠放与预览

- 关闭自动叠放后，手动创建的叠放仍会保留。调整自动叠放的成员或顺序后，该组会转为手动叠放，后续规则更新不会覆盖用户操作。
- 支持从资源管理器、浏览器和其他文件格子直接拖入叠放。成员可以单独移出，也可以解散整个叠放，只剩一个成员时会自动解散。
- 将文件拖出格子不会意外切换排序方式。叠放内部的排序只影响当前叠放，不会改变整个文件格子的顺序。
- 叠放使用专门的展开与收起动画，并补齐键盘操作、焦点恢复和归属提示。拖放结束后，高亮和呼吸边框会立即清理。
- 文件类型与自定义叠放规则会按当前选中的模式分别生效，不再同时叠加并产生意外分组。
- 从文件格子打开文件或应用时，改由资源管理器桌面 Shell 执行。启动后的程序会获得与桌面启动一致的用户环境，本地开发工具、服务和全局扩展能够更可靠地读取已有配置。
- QuickLook 浏览到当前文件格子边界后，可以继续使用方向键切换到相邻的可见文件格子，无需关闭预览。

#### 胶囊模式、格子组与桌面层级

- 胶囊展开方向新增“自动”“向下”和“向上”三种选择。固定方向会保持标题边缘作为锚点，F7 隐藏再显示后也不会发生位置漂移。
- 切换模式、隐藏或重新显示格子后，悬停自动展开会重新挂接。隐藏格子时也会清理旧的悬停状态和临时拖动遮罩。
- 固定在桌面层的格子，点击标题或空白区域后仍会留在桌面层。动态层级继续保留原有的临时前置交互。
- 优化格子展开、收起和尺寸变化时的动画衔接，连续操作时更少出现卡顿、中断或残留动画。
- 格子组快速滚动不再出现切不动或一次跳过两个成员的情况。一次有效滚轮输入只切换一个格子，并只播放一次背景提示。
- 保留首尾循环，持续向同一方向滚动可以一直循环切换格子组成员。
- 新的切换请求会接替尚未完成的旧请求，不会把已经显示的成员切回去。收起后的格子组还会显示简洁的位置指示。
- 操作格子、切换显示器或按下 Win+D 后，格子会更可靠地回到正确桌面层级，减少意外压在其他窗口上方的情况。

#### 音乐与界面细节

- 音乐播放控件改用接近 Windows 媒体控制的面性图标。播放、暂停、上一首和下一首使用统一响应式尺寸，循环和音量继续保持较小规格。
- 封面模式采用更高的磨砂控制条、左对齐歌曲信息和紧凑单行布局。唱片与控制模式同步调整间距和悬浮效果。
- 待办、随记、新手引导、桌面整理和更新日志的操作区加入更清楚的磨砂层，并统一边距与紧凑控件尺寸。
- 悬浮搜索窗口顶部拖动手势条改为适配浅色与深色主题的纯色，避免半透明图层重叠造成中间发灰。
- 功能格子设置改用标题栏同款彩色图标，卡片间距与其他设置页保持一致，多项难以理解的说明也已缩短。
- 文件格子和全部功能格子的标题栏添加按钮统一打开格子创建菜单。待办与随记继续通过内容区内的入口新建任务或笔记。

#### 新手引导、搜索与其他细节

- 开场 Logo 动画放慢，并通过渐隐平滑进入第一步，不再向左上角缩小。产品说明会停留足够时间，方便用户读完。
- 新手引导更直接地介绍主要操作，功能格子开关会立即生效，并与设置页保持同步。
- 搜索结果后台刷新时会保留未变化的结果、选择状态和图标，减少列表重建与闪烁。
- 天气周视图的高低温与日期标签使用统一视觉比例，多处空状态、悬浮状态和紧凑控件也完成统一。

## 1.4.1 - 2026-08-12

### English

#### File widget polish

- File-widget scrollbars now appear during pointer, wheel, and keyboard activity, then hide after three seconds without interaction.
- Grid and list layouts share the same scrollbar activity tracking and release their timer when the surface is unloaded or disposed.

#### Visibility reliability

- Hide All now cancels pending automatic and topmost safety restoration before the hide animation begins.
- Desktop-layer restoration is rejected for hidden, actively hiding, or closing widgets, preventing stale callbacks from reopening windows after the user hides them.
- Application, package, x64 installer, and ARM64 installer versions are aligned on 1.4.1 / 1.4.1.0.

### 中文

#### 文件格子细节

- 文件格子的滚动条会在鼠标移动、滚轮和键盘操作时出现，连续 3 秒无操作后自动隐藏。
- 图标与列表布局共用滚动条活动跟踪；界面卸载或释放时会停止并解除对应定时器。

#### 显隐可靠性

- “全部收起”会在隐藏动画开始前取消尚未执行的自动恢复和置顶安全恢复。
- 已隐藏、正在收起或关闭中的格子会拒绝桌面层恢复，避免旧回调在用户主动隐藏后重新显示窗口。
- 应用、应用包、x64 安装器和 ARM64 安装器版本统一为 1.4.1 / 1.4.1.0。

## 1.4.0 - 2026-08-11

### English

#### Todo and Quick Capture workspaces

- Todo and Quick Capture now share a responsive master/detail foundation. Narrow widgets use a focused single-pane flow; wide widgets can keep the list and editor visible together with a persisted, adjustable splitter.
- Standalone and grouped Quick Capture hosts now use the same surface, layout policy, tab visibility, preview-line limit, material refresh, selection restore, and edit behavior.
- Todo notes and Quick Capture records gain native Markdown editing and safe preview, including formatting commands, task lists, tables, source-preserving edits, configurable Enter behavior, and compatibility with existing plain-text records.
- Quick Capture attachments can be removed directly while editing in the shared host. Pending files and persisted attachments follow the same empty-record safeguards as the standalone editor.

#### Settings and live application

- Todo and Quick Capture settings now use the same compact hierarchy: the feature switch comes first, wide-layout behavior follows it, related controls are grouped in native expanders, and related display choices use concise multi-selection menus.
- Quick Capture wide-open mode, tab visibility, list preview lines, Markdown defaults, and Enter behavior now update both active hosts instead of waiting for a reconstruction or affecting only the legacy window.
- Weather view selection is no longer overwritten by the segmented control's template default during initialization. Explicit Day or Week choices persist even when they match the global default.
- Quick Capture materials refresh correctly after recycled list containers, theme changes, view switches, and unsaved paper-style changes. Clipboard-history rows cannot inherit a saved note's paper color.

#### Capsule, groups, and desktop layer

- Smart hover expansion is rearmed after a Todo or Quick Capture member is switched into an existing group window. Real pointer movement can repair a missing routed entry event, and a deliberate dwell over title controls can expand without stealing an active click.
- Segmented tabs are realized against the final expanded width before the capsule animation starts, preventing Todo and Quick Capture tabs from appearing after the body.
- Rapid group-member wheel input is coalesced per surface, while completed live presenter swaps are protected from stale cancellation callbacks.
- Temporary title and interaction raises are tracked with generation-safe leases. The complete batch returns to the desktop layer after interaction, and stale delayed callbacks cannot release a newer raise.
- Desktop-layer ownership is reasserted during idle normalization so moving or interacting with a widget does not leave it above applications or break its Win+D desktop behavior.

#### Memory and reliability

- Hidden widgets now perform a soft cleanup after 30 seconds: dead localization targets, file metadata, icon and thumbnail caches, an unused search shell, eligible managed objects, and a high working set are released without waiting for the deep-cleanup timer.
- When widgets remain visible but DeskBox has had no foreground, pointer, settings, search, onboarding, or widget interaction for 30 seconds, visible-idle maintenance releases caches and performs allocation-aware managed collection. Any new activity restarts the idle window.
- The heavy-cleanup marker is always consumed, preventing a stale flag from permanently disabling visible-idle maintenance and compact-expansion warmup.
- Version metadata is aligned across the application, package manifest, x64 installer, and ARM64 installer at 1.4.0 / 1.4.0.0.

### 中文

#### 待办与随记工作区

- 待办与随记统一使用响应式列表/详情基础结构。窄格子采用聚焦单页流程，宽格子可以同时展示列表和编辑区，并保存可调整的分隔条位置。
- 独立随记和组内随记改为使用同一共享宿主，宽屏布局、顶部标签、列表预览行数、纸张材质、选择恢复和编辑行为保持一致。
- 待办备注与随记加入原生 Markdown 编辑和安全预览，支持格式命令、任务列表、表格、保留源文的编辑方式和可配置回车行为；已有纯文本记录继续兼容。
- 共享随记宿主补齐附件删除。未保存文件和已持久化附件都可以在编辑状态直接移除，并继续遵守空记录保护。

#### 设置与即时生效

- 待办与随记设置统一为紧凑层级：顶部先展示功能总开关，其后是宽屏布局；同类配置收进原生风琴，相关显示项使用简洁的多选菜单。
- 随记宽屏打开方式、顶部标签、列表预览行数、Markdown 默认格式和回车行为会同步更新当前共享宿主，不再只影响旧窗口或必须重建后才生效。
- 修复天气分段控件在初始化时用模板默认值覆盖真实设置的问题。用户明确选择的日视图或周视图会可靠保存，包括与全局默认相同的选择。
- 修复随记列表复用、主题变化、标签切换和未保存纸张样式下的材质刷新；剪贴板记录不会再继承其他随记的纸张颜色。

#### 胶囊、格子组与桌面层级

- 待办或随记切换进已有格子组窗口后，会重新挂接悬停自动展开。真实鼠标移动可以修复缺失的进入事件，鼠标停在标题控制区也可经过稳妥延迟后展开，同时不会抢走正在发生的点击。
- 胶囊展开前会按最终宽度预先准备顶部分段标签，避免待办和随记的标签晚于正文出现。
- 格子组的连续滚轮请求会按窗口合并，已经完成的真实内容切换也不会被旧的取消回调撤销。
- 标题点击和交互触发的临时前置改用带代次的租约管理。整批格子会在交互结束后回到桌面层，旧延迟回调无法释放后来的新状态。
- 空闲层级校正会重新确认桌面宿主关系，避免移动或操作格子后长期压在其他应用上方，或导致 Win+D 保留桌面格子的行为失效。

#### 内存与可靠性

- 全部格子隐藏 30 秒后执行轻量回收，释放无效本地化订阅、文件元数据、图标与缩略图缓存、闲置搜索壳、符合条件的托管对象和过高工作集，无需等待深度回收定时器。
- 格子仍显示时，若 DeskBox 连续 30 秒没有前台、鼠标、设置、搜索、新手引导或格子交互，也会释放缓存并按新增分配量执行托管回收；任何新操作都会重新计算空闲时间。
- 修复重度清理标记未被消费后长期阻止可见空闲回收和胶囊预热的问题。
- 应用、应用包、x64 安装器和 ARM64 安装器版本统一为 1.4.0 / 1.4.0.0。

## 1.3.9 - 2026-08-09

### English

#### Capsule mode and startup

- Smart auto-hide now synchronizes from the physical pointer when the mode is entered, retries collapses deferred by menus or interaction, and limits concurrent bounds animations during bulk state changes.
- The currently expanded capsule holds an explicit peer-layer lease so another DeskBox widget cannot cover it. Stale collapse callbacks cannot release the newer expanded widget.
- A new application session restores every enabled standalone widget and the active member of each widget group. Shutdown no longer persists process teardown as a user-requested hidden state.
- Group-title wheel navigation wraps and retains its pending member until preparation, persistence, and content switching finish.

#### Selection, drag, and keyboard parity

- Dragging from a multi-selection now preserves the full batch in file widgets, search results, standalone Quick Capture, and grouped Quick Capture.
- Internal drag payloads retain mixed file and folder paths instead of dropping folders when files are present.
- Quick Capture tab drops apply every dragged item, and Delete handles all selected Quick Capture or Todo rows.

#### Large transfers and cancellation

- Transfer UI appears during preparation, uses indeterminate progress while byte totals are unknown, and ignores stale callbacks from an earlier operation.
- Pressing Cancel immediately changes the card to an explicit canceling state with a progress indicator. The transfer pipeline reports canceling and canceled phases in order.
- Cross-volume moves use cancellable streamed copies. Same-volume moves keep their atomic path, read-only source files can be removed safely, progress callbacks are throttled for large batches, and canceled batches roll back completed work where possible.

#### First-run experience

- The onboarding flow is reduced to one introduction, two optional real exercises, and a final choice. Forced path confirmation and repeated explanation panels are removed.
- Managed file drops are explained as Move by default. File and visibility exercises complete only after their actual operation succeeds.
- The 2.5-second DeskBox logo sequence remains, while each step now pairs concise text with native icons, state diagrams, and icon-backed progress feedback.
- Application, package, x64 installer, and ARM64 installer versions are aligned on 1.3.9 / 1.3.9.0.

### 中文

#### 胶囊模式与启动恢复

- 进入悬停自动展开时会按真实鼠标位置同步状态。菜单或交互暂时阻止收起后会继续重试，批量切换时也会限制同时执行的尺寸动画。
- 当前展开的胶囊会持有独立的同级窗口层级。旧的收起回调无法清除后来展开的格子，其他 DeskBox 格子也不会盖住当前内容。
- 新的应用会话会恢复所有已启用的独立格子，以及每个格子组当前使用的成员。退出进程不再把窗口关闭误记为用户主动隐藏。
- 格子组标题滚轮支持循环切换，并会保留待切换目标，直到准备、保存和内容切换全部结束。

#### 多选拖拽与键盘操作

- 从文件格子、搜索结果、独立随记和组内随记拖出多选内容时，会保留完整选择。
- 内部拖拽同时包含文件与文件夹时，所有路径都会进入同一批载荷。
- 随记拖到标签页时会处理全部选中项。在随记或待办中按 Delete 也会处理当前全部选择。

#### 大文件进度与取消

- 准备传输时就会显示进度界面。总字节数尚未确定时使用不确定进度，也不会接收上一轮任务遗留的回调。
- 点击取消后，界面立即显示取消中和进度指示。传输层会依次报告取消中与已取消。
- 跨盘移动改为可取消的流式复制，同盘移动继续使用原子操作。只读源文件可以安全删除，大批小文件会限制进度回调频率，取消整批任务时会尽量撤回已经完成的内容。

#### 新手引导

- 引导调整为一屏介绍、两次可跳过的真实练习和结束选择，去掉强制路径确认与重复说明。
- 收纳格子的默认拖入行为明确为移动。文件练习和显隐练习只有在真实操作成功后才完成。
- DeskBox Logo 动画保留为 2.5 秒，每一步加入原生图标、状态示意和带图标的进度反馈。
- 应用、应用包、x64 安装器和 ARM64 安装器版本统一为 1.3.9 / 1.3.9.0。

## 1.3.8 - 2026-08-08

### English

#### Highlights

- Added Hindi, Spanish, French, Arabic, Bengali, and Russian language options. System-language detection, package resources, weather, update messages, onboarding, and core file-widget flows now recognize all six locales.
- Standardized product wording around file widgets, folder mapping, automatic stacks, widget groups, tray creation, and Move to Recycle Bin.
- The first file widget opens on the right, explains managed storage and folder mapping, and points users to the system tray when they need another widget.
- Fixed pasting from the desktop into a file widget, copying or cutting multiple selected files to Explorer, and stale cut-state visuals after a completed move.

#### Reliability and updates

- Startup activation, command-line fallback, and interactive launches now share one policy. Startup stays silent and tray-first, while a deliberate launch remains interactive.
- The initial file widget is created only for a genuinely new profile. Removing every file widget is respected, and settings recovery does not recreate one unexpectedly.
- Dynamic widgets remain on the desktop when using Win+D, while still raising above other applications when explicitly invoked.
- Uninstall now offers a safe choice between keeping application data for a later reinstall and permanently removing settings, widget layouts, notes, tasks, caches, logs, update files, and recovery snapshots. Files in the configured managed-storage location are always preserved.
- Localized installer, dependency, upgrade, and uninstall messages now substitute paths and item counts correctly; all six new installer languages also pass the matching locale to DeskBox on first launch.
- ARM64 updates now use their own installer URL, SHA-256, and size from the stable manifest.
- Application, package, x64 installer, and ARM64 installer versions are aligned on 1.3.8 / 1.3.8.0.

#### Localization scope

- The new language packs prioritize the main file-widget, onboarding, weather, and update experiences. Less-used detailed settings temporarily fall back to English rather than mixing in unrelated Chinese text.
- The x64 and ARM64 installers now offer the same eleven selectable interface languages as DeskBox, including localized dependency download and uninstall messages.

### 中文

#### 更新亮点

- 新增印地语、西班牙语、法语、阿拉伯语、孟加拉语和俄语。系统语言识别、应用包资源、天气、更新提示、新手流程和核心文件格子流程均已适配。
- 统一文件格子、文件夹映射、自动叠放、格子组、托盘创建和移入回收站等产品表述。
- 首个文件格子默认从屏幕右侧打开，先解释收纳存储与文件夹映射的区别，并提示用户可从系统托盘新建格子。
- 修复从桌面粘贴到格子、向资源管理器复制或剪切多个选中文件，以及剪切完成后残留错误剪切样式的问题。

#### 稳定性与更新

- 开机启动、命令行兼容参数和用户主动打开共用一套启动判断。开机启动继续静默驻留托盘，主动打开保持交互式体验。
- 默认文件格子只会为真正的新用户创建一次；用户主动删除全部文件格子后不会被再次补回，设置恢复也不会意外创建新格子。
- 使用 Win+D 时动态格子仍保留在桌面；用户主动唤起时依然可以临时显示在其他应用上方。
- 卸载时可选择保留应用数据以便日后重新安装，或彻底删除设置、格子布局、随记、待办、缓存、日志、更新文件和恢复快照；配置的收纳路径内的真实文件始终保留。
- 修复安装、依赖下载、升级和卸载提示中的路径与数量占位符；新增的 6 种安装器语言也会在首次启动时向 DeskBox 传递对应语言。
- ARM64 更新会读取独立的安装包地址、SHA-256 和大小。
- 应用、应用包、x64 安装器和 ARM64 安装器版本统一为 1.3.8 / 1.3.8.0。

#### 多语言范围

- 新增语言优先覆盖文件格子、新手流程、天气和更新等主要体验；少量不常用的详细设置暂时回退英文，避免出现中文混杂。
- x64 和 ARM64 安装器现已提供与 DeskBox 相同的 11 种可选界面语言，依赖下载和卸载提示也会随语言切换。

## 1.3.7 - 2026-08-05

### English

#### Unified File Widgets and Groups

- **One shared file surface:** standalone file widgets and grouped file widgets now run through the same `FileSurfaceContent` and unified content host. The legacy standalone file interaction tree and XAML have been removed, eliminating a major source of behavior drift.
- **Group and standalone settings stay aligned:** list details, path display, compact list spacing, title styles, context menus, QuickLook, sorting, auto stacks, and cyclic Ctrl+Tab switching now follow the same implementation.
- **File operations are more complete:** newly created folders scroll into view and enter inline naming, new and existing folders can be renamed, files can be moved or copied into a folder item, and manual ordering is restored reliably after a cold start.
- **Native drag behavior is more predictable:** shortcut drag-out uses a Shell-compatible virtual-file path and reconciles a completed move, while reorder insertion indicators use a softer transition and no longer block dropping onto a folder.

#### Hotkeys, State, and Recovery

- **Repeated global toggles are serialized:** rapid tray or hotkey presses are processed through one state transaction, preventing widget windows from being stranded off-screen or the global hotkey from becoming unresponsive after several toggles.
- **Lifecycle recovery is broader:** display topology, DPI, sleep and resume, remote-session changes, and Explorer restarts share window-state recovery and diagnostics.
- **Settings survive shutdown more reliably:** pending file-order and configuration changes are flushed before exit, recoverable snapshots protect against damaged settings, and save failures are recorded instead of silently reverting to defaults.
- **Weather view preference persists:** the selected Day or Week forecast mode is restored after an application restart.

#### Search and Interface

- **Search returns useful work sooner:** providers publish staged incremental results and failures are isolated so one unavailable source does not block the remaining search pipeline.
- **Selection and tables are clearer:** Ctrl/Shift multi-selection, rubber-band selection with edge auto-scroll, result rows, sortable columns, and header hover states have been refined for predictable batch work.
- **Windows-native visual states:** file hover and selection use theme-adaptive neutral colors with tighter corners; destructive Close actions use one softer red treatment across widgets, and file context menus have a consistent order.
- **Settings and support polish:** About uses space more efficiently, the unnecessary repository button was removed, a feedback email card was added, and diagnostics can be exported as a privacy-filtered package.

#### Installation and Updates

- **Upgrades keep one DeskBox installation:** stable installer identity and existing-path detection reuse and lock the current install directory, preventing a normal upgrade from creating a second copy.
- **The update handoff is visible:** after DeskBox closes, the downloaded installer opens normally so the user can see progress without choosing the installation path again.
- **Download failures are actionable:** the updater offers retry and official-site fallback, while long release notes open in a dedicated view instead of being clipped above the progress bar.
- **Dual-architecture distribution:** framework-dependent x64 and ARM64 installers reuse compatible .NET 10 and Windows App Runtime 2.2 installations and download only a missing architecture-matched dependency.

### 中文

#### 文件格子与格子组统一

- **共用同一套文件内容**：独立文件格子与格子组内文件格子统一由 `FileSurfaceContent` 和内容宿主承载，旧独立文件交互树与 XAML 已删除，从架构上消除两套实现逐渐不一致的问题。
- **组内与独立设置保持一致**：列表详细信息、路径显示、紧凑间距、标题样式、右键菜单、QuickLook、排序、自动叠放和可循环 Ctrl+Tab 均走同一套实现。
- **文件操作更完整**：新建文件夹会自动滚动到可见位置并进入名称输入，新旧文件夹均可重命名，文件可以移动或复制到格子内的文件夹，冷启动后也能可靠恢复手动排序。
- **原生拖放更可控**：快捷方式拖出使用兼容 Shell 的虚拟文件路径，并在移动完成后同步源状态；排序插入提示过渡更柔和，也不会再挡住拖入文件夹的操作。

#### 快捷键、状态与恢复

- **连续唤起串行处理**：短时间连续点击托盘或按全局快捷键时，所有显隐操作进入同一个状态事务，避免格子丢失到屏幕外，或多次切换后全局热键暂时失效。
- **生命周期恢复覆盖更完整**：显示器拓扑、DPI、睡眠唤醒、远程会话和资源管理器重启共用窗口状态恢复与诊断。
- **退出保存更可靠**：退出前刷新待保存的文件顺序与配置；损坏设置可以从快照恢复；保存失败会记录和提示，不再静默恢复默认值。
- **天气视图会记忆**：天气格子选择的日视图或周视图会在应用重启后恢复。

#### 搜索与界面

- **搜索更快返回可用结果**：不同来源分阶段增量发布结果，并隔离单个来源异常，某个数据源不可用时不会阻塞其余搜索流程。
- **多选与表格更清晰**：补齐 Ctrl/Shift 多选、带边缘自动滚动的框选，并优化结果行、可排序列和表头悬停状态，批量操作更可预测。
- **更接近 Windows 原生视觉**：文件悬停与选中改为明暗自适应的中性色并缩小圆角；所有格子的“关闭”使用统一且更柔和的红色，文件右键菜单顺序保持一致。
- **设置与支持细节**：关于页减少无效空白，移除不需要的开源仓库按钮，新增反馈邮箱卡片，并可导出经过隐私过滤的一键诊断包。

#### 安装与更新

- **升级只保留一个 DeskBox**：稳定的安装器标识与已有路径检测会复用并锁定当前安装目录，普通升级不会再生成第二份应用。
- **更新交接过程可见**：DeskBox 关闭后正常打开已下载的安装器，用户可以看到安装进度，同时无需重新选择路径。
- **下载失败可处理**：更新器提供重试与官网回退；较长的版本日志改在独立界面打开，不再挤在进度条上方被截断。
- **双架构发布**：x64 和 ARM64 均为框架依赖安装包，复用兼容的 .NET 10 与 Windows App Runtime 2.2，只在缺少时下载对应架构依赖。

## 1.3.6 - 2026-08-04

### English

#### Widget Group Reliability and Interaction

- **Fast tab switching is recoverable:** Ctrl+Tab is now handled once per physical key gesture, with a short cooldown for rapid separate presses. Repeated key-down messages can no longer queue a switch storm or leave the keyboard path waiting for a manual tab click to recover.
- **Faster grouped file surfaces:** inactive group members retain a bounded, reusable content cache. Rapid tab changes no longer repeatedly dispose and recreate file grids, watchers, and icon work.
- **Correct group layering:** grouped widgets now keep the same temporary foreground state as standalone widgets at startup and across merge, detach, dissolve, and member-switch transitions.
- **QuickLook works inside groups:** Space reaches the selected file surface in a group and opens the same QuickLook preview behavior as a standalone file widget.

#### File Import and Visual Polish

- **Browser and WeChat drops are reliable:** virtual browser files preserve their resolved extension when copied into a standalone widget, and the native drop bridge lets WeChat and other non-WinUI sources import into grouped file widgets.
- **Initial icon hydration is consistent:** grouped file surfaces no longer cancel their first background refresh merely because their desktop window is shown without activation. Placeholder icons are temporary, square rounded cards with a softer appearance.
- **Capsule and content transitions are smoother:** compact expansion warm-up follows the actual incoming group content, while expensive surface work is deferred during geometry transitions.

#### Desktop Organization and Release

- **Organization targets are clearer:** the preview reports the actual existing widget destination rather than misleadingly showing a new target, and placement can keep working when the visible desktop is crowded or widgets are hidden.
- **Framework-dependent installers:** x64 and ARM64 installers remain small and check the matching .NET 10 Runtime and Windows App Runtime 2.2. Missing dependencies are downloaded only when needed.

### 中文

#### 格子组可靠性与交互

- **高频 Tab 切换可恢复**：Ctrl+Tab 现在按一次物理按键手势只处理一次，并对连续独立按键做短暂冷却。重复 KeyDown 不会再堆积切换事务，也不会出现必须手动点一次 Tab 才能恢复的问题。
- **格子组文件页切换更快**：非活动成员会保留有容量上限、可复用的内容缓存；频繁切换时不再反复销毁和重建文件网格、监听器与图标加载。
- **格子组层级正确**：启动以及合并、拆分、解散、成员切换期间，格子组会与独立格子保持一致的临时前景层级。
- **组内空格预览生效**：空格可以传递到格子组内选中的文件区域，调用与独立文件格子相同的 QuickLook 预览行为。

#### 文件导入与视觉细节

- **浏览器和微信拖入更稳定**：浏览器虚拟文件复制到独立格子时会保留解析出的扩展名；微信等非 WinUI 拖放源也可以导入格子组内的文件格子。
- **首次图标加载一致**：格子组的文件页不会因桌面窗口以非激活方式显示而取消首次后台刷新。占位图标改为短暂展示的柔和正方形圆角卡片。
- **胶囊与内容切换更流畅**：胶囊展开预热会跟随实际切入的格子组内容，尺寸过渡期间会延后较重的表面工作。

#### 桌面整理与发布

- **整理目标更清晰**：预览会展示实际命中的已有格子，而不会误显示为新建目标；可见桌面拥挤或格子隐藏时也会继续寻找合适位置完成整理。
- **框架依赖安装包**：x64 与 ARM64 安装包继续保持轻量，按架构检测 .NET 10 Runtime 和 Windows App Runtime 2.2，仅在缺少时联网下载。

## 1.3.5 - 2026-08-03

> Scope note: Desktop organization, automatic organization, and widget groups were not part of 1.3.4. They are new in 1.3.5; the 1.3.4 section below remains the historical release record.

### English

#### New in 1.3.5

- **Desktop organization (new):** A responsive card preview shows the files to move, the selected destination, the items that stay on the Desktop, and the final storage location before anything runs.
- **Desktop organization controls (new):** Each card has its own organize checkbox and target selector, with readable icon previews, a destination explanation, a non-moving-items panel, and responsive window sizing.
- **Automatic organization (new):** Growing downloads, temporary/archive work, extraction, and same-path replacements wait for a stable terminal state; 100 MB is the large-file threshold and incomplete baselines are never committed.
- **Widget groups (new):** File widgets can be merged, scrolled with the title wheel, detached by dragging the title, dissolved, and normalized to the group’s standard or compact presentation with consistent z-order.
- **File dragging and sorting:** Cross-screen reorder uses a breathing insertion line and commits once on drop; standalone and grouped surfaces share the same virtualization-safe insertion calculation.
- **Folder widget synchronization:** Structured enumeration distinguishes empty, partial, unavailable, and access-denied folders; offline snapshots stay visible, refreshes preserve manual order, and watcher generations isolate stale mappings.
- **Search and USN reliability:** Root manifests, partial-scan protection, subtree cleanup, watcher recovery, and incremental USN create/delete/rename/hard-link updates prevent valid results from disappearing during outages or journal gaps.
- **Path and merge safety:** Junction, symlink, SUBST, UNC-alias, nested-mapping, merge, dissolve, and save-failure paths receive real-identity checks and rollback protection.
- **Windows compatibility and recovery:** Backdrop fallback, reduced-motion/high-contrast handling, sleep/unlock/RDP recovery, Explorer restart checks, display recovery, and startup z-order normalization improve Windows 10 and Windows 11 behavior.
- **Release notes, diagnostics, and localization:** Settings opens the latest bilingual Markdown notes in a separate window; watcher/index health is visible; five language resources and reliability tests are synchronized.

### 中文

> 范围说明：1.3.4 不包含桌面整理、自动整理和格子组；这些都是 1.3.5 新增内容。下面的 1.3.4 区域仍保留为历史版本记录。

#### 1.3.5 新增与改进

- **桌面整理（新增）**：使用响应式卡片预览要移动的文件、目标位置、不会移动的项目和最终收纳位置，执行前先看清结果。
- **整理控制（新增）**：每个卡片单独控制是否整理和目标格子，提供图标预览、收纳位置说明、不会移动项目面板和响应式窗口尺寸。
- **自动整理（新增）**：下载增长、临时/压缩包处理、解压和同路径替换会等待稳定终态；大文件限制为 100 MB，不完整 baseline 不会提交。
- **格子组（新增）**：文件格子可以合并、标题滚轮切换、长按标题拖出、解散，并统一采用组的标准/紧凑样式和临时层级。
- **文件拖动与排序**：跨屏排序使用呼吸式插入线，松开时一次提交；独立格子和组内格子共用虚拟化安全的位置计算。
- **文件夹格子同步**：结构化枚举区分空目录、部分结果、不可用和无权限；离线保留快照，刷新保留手动排序，watcher 代次隔离旧映射。
- **搜索与 USN 可靠性**：根目录清单、部分扫描保护、子树清理、watcher 恢复和 USN 创建/删除/重命名/硬链接增量，避免掉线或 journal 断档时误删结果。
- **路径与合并安全**：补充 junction、符号链接、SUBST、UNC 别名、嵌套映射以及合并/解散保存失败的真实身份检查和回滚保护。
- **Windows 兼容与恢复**：补齐背景回退、减少动态/高对比度、休眠解锁/RDP、Explorer 重启、显示器恢复和启动层级统一。
- **更新日志、诊断与多语言**：设置可在独立窗口查看最新双语 Markdown 内容，watcher/索引健康状态更可见，五种语言资源和稳定性测试同步完善。

## 1.3.4 - 2026-07-29

### English

#### Resource Lifecycle and Memory

- **Feature widgets now release their UI**: Disabling Todo, Quick Capture, Music, Weather, or Search closes the corresponding window and releases its content, view model, subscriptions, timers, and feature-owned services while preserving saved data.
- **Settings closes instead of hiding**: Closing Settings now destroys the window and releases its WinUI visual tree. Reopening Settings creates a fresh window.
- **Transient timer ownership fixed**: One-shot capsule timers now detach their handlers when they fire or are cancelled, and music timers, storyboards, and event subscriptions stop with their owning view instead of remaining rooted for the process lifetime.
- **Guarded idle maintenance**: DeskBox can compact managed/native heaps and trim resident pages after full background inactivity. A separate threshold-based maintenance pass can also run while widgets remain visible but DeskBox is not being used; foreground, pointer, resize, search, indexing, and other active work suppress collection.
- **Bounded caches**: File icons, decoded bitmaps, and metadata caches now have count and estimated-memory limits, with diagnostics for verifying their size.

#### Search Responsiveness and Index Residency

- **Search follows its feature switch**: Heavy search services are not initialized at startup when Search is disabled. Turning Search off releases its popup, hotkey registration, custom/USN indexes, history/action services, file metadata service, and icon cache.
- **Popup shell warm-up**: When Search is enabled, DeskBox prepares the empty popup shell during a low-priority idle slice so a desktop-widget click does not have to construct the full WinUI window first.
- **Open-only widget action**: Repeated search-widget clicks now open or refocus the popup and can no longer toggle it closed while queued pointer events are still arriving.
- **Window-first loading**: The native popup is shown and focused before recommendations, result icons, or an idle-unloaded index do work. Index restoration starts when the popup is invoked, not after the user types.
- **Idle index unload**: After five minutes without Search, the large resident custom index is saved and released while lightweight file-system watchers remain active. Changes are collected in a small delta map and reconciled when the popup restores the index.
- **Lower-cost indexing and ranking**: Persisted indexes are streamed instead of building a second full JSON copy; directory strings are pooled; stale scans are cancellable; fresh indexes can be reused; and searches retain only the highest-ranked candidates.
- **Visible result fallbacks**: File and folder results without a decoded Shell icon now display an appropriate fallback glyph instead of an empty icon column.

#### Capsule Mode and Window Layering

- **Idle expansion warm-up**: Collapsed widgets pre-measure their expanded layout during an idle UI slice, reducing the first hover expansion hitch without visibly opening every capsule.
- **First-hover recovery**: Smart hover expansion reads the native cursor position after startup, tray restore, and wake, so a capsule no longer needs an activating click before hover works.
- **No hover-through between capsules**: Smart expansion verifies the native pointer root window before opening. Moving inside an expanded widget can no longer trigger an overlapping collapsed capsule underneath it or let that capsule steal the foreground layer.
- **Foreground-safe hover expansion**: If a capsule is still physically above the desktop after a temporary tray/F7 raise has ended, hover expansion reorders it only among DeskBox windows and keeps the current external application in front.
- **Immediate title-bar collapse**: In click-to-toggle mode, clicking the expanded title bar collapses the widget on the next UI turn without the previous fixed 420 ms delay. Other expansion modes are unchanged.

#### Weather Redesign

- **Responsive information hierarchy**: Mini, compact, and expanded layouts were rebuilt around current conditions, compact metrics, hourly forecast, sunrise/sunset, and a scrollable Week view.
- **Standard and Rich skins**: Standard follows the selected app theme and capsule surface; Rich uses condition-aware gradients and matching compact presentation. Rich is now the default for new users and after reset.
- **Contrast across conditions**: Rich-skin text is selected from the weather backdrop rather than blindly following app light/dark mode, while interaction indicators and daylight details use palettes tuned separately for Standard and Rich surfaces.
- **Cleaner native selection**: Day/Week and current-hour selection use a small system-style bottom indicator without changing label weight or color, and labels no longer clip at compact heights.
- **Compact sunrise arc**: The previous tall divider was replaced by a lower sunrise/sunset arc with a daylight progress marker.
- **Reduced continuous effects**: Decorative perpetual weather animations were removed. Only short, state-driven feedback such as the active refresh rotation remains.
- **Forecast and symbol fixes**: Restored the multi-day forecast in the largest single-day layout and replaced the boxed fog emoji with a compatible cloud symbol.
- **Late-day hourly continuity**: MSN forecasts now continue into following days when the current day has no remaining hourly rows.
- **Reliable city selection**: City search ignores spacing, punctuation, and diacritics, ranks exact text matches before proximity, validates coordinates, and queues a fresh request when the previous city's refresh is still running.

#### Music Stability and Efficiency

- **Stable track handoff**: Bursts of media-property events are settled and generation-checked before display, keeping the previous complete track visible until the next complete title and artist are available.
- **Transient empty-state protection**: Brief empty metadata returned while changing tracks is retried instead of clearing the capsule and rebuilding its text several times.
- **Cover work is deduplicated**: Covers reload only when the session/track signature changes, decode at a bounded size, and discard stale asynchronous results.
- **Inactive animation work stops**: Title marquee and record rotation stop while the widget is hidden or collapsed and are restarted only when the expanded surface is visible. The marquee no longer leaves a flashing trailing clone while paused.
- **Lower-cost progress updates**: Expanded, collapsed, hidden, and non-seekable states use different refresh behavior instead of running the full timeline path continuously.
- **Control sizing polish**: Play is slightly larger in Controls, Record vertical, and Record horizontal layouts; previous/next, playback mode, and volume use a smaller consistent secondary size.
- **Empty-cover corners**: Fixed the soft upper corners around the empty album-art surface in Controls mode.

#### File Icons and Launching

- **Sharper large icons**: Executables and shortcuts request higher-resolution Windows Shell icon sources, fixing visibly blurred enlarged icons for apps such as packaged or custom launchers.
- **Cleaner small icons**: High-quality downsampling reduces the jagged look that appeared after improving large icon extraction.
- **Stack icon scaling**: Icons inside automatic stacks now follow the configured file-icon size.
- **Bounded thumbnail memory**: Decoded icon and thumbnail data is evicted by both item count and estimated bytes.
- **Shortcut launch compatibility**: `.lnk` files use the Windows Shell execution path, avoiding direct-resolution failures and reducing shortcut-specific crashes or long stalls.

#### Widgets and Context Menus

- **Blank-area menus**: Todo and Quick Capture blank content areas now expose the same widget menu as their title bars.
- **File-widget menu completion**: The file content menu includes Title style and Expansion mode, positioned below Auto stack and above Sort by.
- **Conditional Paste**: Paste is omitted when the clipboard does not contain content that the file widget can accept, instead of showing a disabled command.
- **Close from file content**: File and mapped-folder content menus now include the same Close widget command and second-step confirmation used by the title-bar menu, positioned above Refresh.

#### Hotkeys and Product Cleanup

- **Removed low-level keyboard hooks**: Global and Search hotkeys now use standard `RegisterHotKey`/`WM_HOTKEY` handling, avoiding intercepted D-key input, repeats, and latency.
- **RDP modifier recovery**: Modifier key-up recovery prevents Alt/Ctrl/Shift from remaining logically pressed after a Remote Desktop hotkey.
- **Correct Search hotkey lifecycle**: The Search hotkey switch refreshes registration correctly and cannot open Search while the Search widget feature is disabled.
- **Simplified hotkey settings**: Global and Search hotkeys share the top-level Shortcuts & Interaction page in compact expandable cards.
- **Opt-in first-run behavior**: New installations and reset defaults keep capsule mode and the global Search hotkey off until the user enables them.
- **Search widget title default**: Newly created Search widgets use floating title chrome by default, matching Weather and Music.
- **Image widget removed**: The legacy image-gallery widget and its associated services, settings, models, and views were removed.

#### Distribution

- **Version 1.3.4**: Application, file, assembly, MSIX, and installer versions are aligned to 1.3.4.
- **x64 and ARM64 installers**: Both packages are framework-dependent. Setup checks the matching .NET 10 Runtime and Windows App Runtime 2.2 architecture and downloads only a missing dependency.

### 中文

#### 资源生命周期与内存

- **功能格子关闭后释放界面**：关闭待办、随记、音乐、天气或搜索功能时，会关闭对应窗口并释放内容、ViewModel、订阅、定时器和功能专属服务，同时保留已保存数据。
- **设置窗口真正关闭**：关闭设置页时不再只隐藏窗口，而是销毁窗口并释放 WinUI 视觉树；下次打开时重新创建。
- **临时定时器正确释放**：胶囊一次性定时器在触发或取消时会解绑事件；音乐定时器、Storyboard 与订阅跟随所属视图停止，不再被意外保留到进程结束。
- **受保护的空闲整理**：应用完全进入后台后可整理托管堆、原生堆与工作集；即使格子仍显示，只要 DeskBox 未被操作且达到资源阈值，也可执行另一组保守维护。前台、鼠标、缩放、搜索、索引等活动会阻止回收。
- **缓存增加上限**：文件图标、解码位图和元数据缓存同时受条目数与估算内存限制，并增加可观测诊断数据。

#### 搜索响应与索引常驻

- **搜索资源与功能开关联动**：搜索未开启时，启动阶段不初始化重型搜索服务；关闭搜索会释放弹窗、快捷键注册、自定义/USN 索引、历史与操作服务、文件元数据服务和图标缓存。
- **空闲预热弹窗外壳**：搜索开启后，DeskBox 会在低优先级空闲切片中准备空弹窗，点击桌面搜索格子时无需先构造完整 WinUI 窗口。
- **搜索格子只负责打开**：连续点击搜索格子只会打开或重新聚焦弹窗，不会因为排队到达的指针事件把刚打开的窗口再次关闭。
- **窗口优先显示**：先显示并聚焦原生弹窗，再加载推荐内容、结果图标和已卸载索引；索引恢复在弹窗唤起时开始，不再等到用户输入文字。
- **索引空闲卸载**：搜索连续五分钟未使用时，保存并释放常驻的大型自定义索引，但保留轻量文件监听；期间变化进入小型增量表，下次弹窗恢复索引时再合并。
- **降低索引与排序成本**：索引改为流式写入，避免构造第二份完整 JSON；复用目录字符串；过期扫描可取消；可复用新鲜索引；搜索只保留最高排名候选。
- **结果图标占位修复**：无法解码 Shell 图标的文件和文件夹会显示对应的后备图标，不再留下空白图标列。

#### 胶囊模式与窗口层级

- **空闲预热展开布局**：收起的格子会在 UI 空闲切片中预先测量展开布局，改善第一次悬停展开的卡顿，不会在桌面上逐个可见展开。
- **首次悬停恢复**：应用启动、托盘恢复或唤醒后通过原生光标位置同步悬停状态，胶囊无需先点击即可自动展开。
- **相邻胶囊不再穿透误触**：智能展开前会核对原生指针所属窗口；在已展开格子内操作时，不会触发其下方重叠的收起胶囊，也不会让下方胶囊抢占前台层级。
- **悬停展开不越过前台应用**：托盘/F7 临时唤起结束后，如果胶囊仍在桌面上方，悬停展开只调整 DeskBox 格子之间的顺序，不会盖住当前外部前台应用。
- **标题栏立即收起**：点击切换模式下，点击展开格子的标题栏会在下一个 UI 调度立即收起，移除原来的固定 420 ms 延迟；其他展开模式不变。

#### 天气视觉重构

- **重建响应式信息层级**：迷你、紧凑和展开布局围绕当前天气、紧凑指标、逐小时预报、日出日落与可滚动周视图重新组织。
- **标准与高级皮肤**：标准皮肤跟随应用主题和标准胶囊表面；高级皮肤使用随天气变化的渐变，并同步高级胶囊样式。新用户与恢复默认后使用高级皮肤。
- **不同天气下保持对比度**：高级皮肤文字根据天气背景亮度选择，不再简单套用应用明暗模式；交互指示与日照细节也分别适配标准/高级表面。
- **原生化选中状态**：日/周和当前时段仅使用系统风格的底部小横条，不改变文字粗细与颜色，并修复紧凑高度下文字裁切。
- **收紧日出日落圆弧**：用更低的日照进度圆弧替换原先偏高的分隔视觉，并增加日照位置标记。
- **降低持续动效开销**：移除持续运行的装饰性天气动效，仅保留刷新中旋转等短时、状态驱动反馈。
- **预报与符号修复**：恢复最大单日布局中的多日预报，并用兼容性更好的云符号替换会显示成白块的雾 Emoji。
- **跨日小时预报连续显示**：MSN 当天已没有小时数据时，会继续读取后续预报日，避免日视图下方留白。
- **城市选择更可靠**：城市搜索忽略空格、标点和重音符号，精确文本优先于距离排序；同时校验坐标，并在旧城市刷新仍运行时排队刷新新城市。

#### 音乐稳定性与效率

- **切歌信息稳定交接**：媒体属性事件集中到达时先等待稳定并核对代次，在下一首完整歌曲名与歌手名可用前保留上一首完整内容。
- **保护瞬时空数据**：切歌时播放器短暂返回空信息会先重试，不再立刻清空胶囊并让文字重复重排。
- **封面工作去重**：只有媒体会话/歌曲签名变化时才重新加载封面；限制解码尺寸，并丢弃已经过期的异步结果。
- **非活跃时停止动画**：音乐格子隐藏或收起后停止跑马灯和唱片旋转，只在展开表面可见时恢复；暂停后跑马灯尾部副本也不再闪烁。
- **降低进度刷新成本**：展开、收起、隐藏和不可拖动状态使用不同刷新策略，不再持续执行完整时间轴刷新。
- **控制按钮尺寸统一**：控制、唱片竖排、唱片横排中的播放键略微放大；上一首、下一首、播放模式和音量统一使用更小的辅助尺寸。
- **空封面圆角修复**：修复控制模式空封面上方左右圆角发虚。

#### 文件图标与启动

- **大图标更清晰**：可执行文件和快捷方式会请求更高分辨率的 Windows Shell 图标源，改善放大后明显模糊的问题。
- **小图标更平滑**：改进高质量缩小采样，减少大图标优化后小尺寸出现的锯齿。
- **叠放图标同步缩放**：自动叠放中的图标会跟随文件图标尺寸设置。
- **缩略图内存有界**：图标和缩略图解码数据会按条目数与估算字节数淘汰。
- **快捷方式兼容启动**：`.lnk` 使用 Windows Shell 路径打开，避免直接解析启动带来的失败，并降低快捷方式特有的崩溃或长时间等待。

#### 格子与右键菜单

- **空白区域菜单**：待办和随记的空白内容区域现在显示与标题栏一致的格子菜单。
- **补全文件格子菜单**：文件内容区域新增“标题样式”和“展开方式”，位于“自动叠放”下方、“排序方式”上方。
- **按需显示粘贴**：剪贴板没有文件格子可接受的内容时，直接隐藏“粘贴”，不再显示置灰项。
- **内容区域可关闭格子**：文件格子和映射文件夹格子的内容菜单在“刷新”上方加入“关闭格子”，并保留与标题栏一致的二级确认。

#### 热键与功能精简

- **移除低级键盘钩子**：全局与搜索热键改为标准 `RegisterHotKey`/`WM_HOTKEY`，避免 D 键被拦截、重复输入和延迟。
- **远程桌面修饰键恢复**：热键触发后补充修饰键释放，避免 RDP 环境下 Alt/Ctrl/Shift 保持按下状态。
- **搜索热键生命周期修复**：搜索热键开关会正确刷新注册，搜索功能关闭时也无法再唤起搜索弹窗。
- **简化热键设置**：全局和搜索热键统一放到一级“快捷与交互”页面，并使用紧凑的可展开卡片。
- **首次使用按需开启**：新用户安装和恢复默认后，胶囊模式与搜索全局快捷键默认关闭，由用户主动开启。
- **搜索格子标题默认值**：新建搜索格子默认使用与天气、音乐一致的悬浮标题样式。
- **移除图片格子**：删除旧图片画廊格子以及相关服务、设置、模型和界面。

#### 发布

- **版本统一为 1.3.4**：应用、文件、程序集、MSIX 和安装器版本号保持一致。
- **x64 与 ARM64 安装包**：两个包均不内置运行时；安装器会检测匹配架构的 .NET 10 Runtime 与 Windows App Runtime 2.2，只在缺少时下载。

## 1.3.3 - 2026-07-24

### English

#### Drag & Drop Enhancements

- **WeChat file drag-drop**: Drag files and images directly from WeChat chat windows into grid items. A background polling thread reliably detects mouse release during OLE drags, bypassing WinUI 3's unreliable Drop event for non-Chromium drag sources.
- **Browser URL drag-drop**: Dragging images or file links from browsers (Chrome, Edge, Firefox) now downloads the URL to a temporary file and imports it automatically.
- **Folder drop support**: Files dragged onto a folder item within a grid are transferred into that folder.
- **Virtual file fix**: NativeDropTarget now tries `TYMED_ISTREAM` and `TYMED_HGLOBAL` separately for `FileContents`, fixing silent failures on browser virtual file drops.

#### Stack Group Management

- **Rename stacks**: Right-click a stack group header to rename it with an inline text box. Custom names persist across restarts.
- **Reorder stacks**: Move stack groups up or down via the right-click context menu.
- **Disable/restore stacks**: "Don't stack this group" dissolves a stack so its members display as loose items. Disabled groups can be restored from the same menu.

#### Weather Data Source

- **MSN Weather (default)**: Added MSN Weather API as the default data source — the same source used by the Windows weather widget. Provides current conditions, hourly and daily forecasts, sunrise/sunset, and UV index.
- **Open-Meteo fallback**: If the primary source fails, the app automatically falls back to Open-Meteo. Users can also manually select the data source in Settings → Weather.
- **Weather code mapping**: Added reverse mapping from MSN weather description text to WMO codes, so MSN-sourced data reuses the existing emoji/glyph/animation system.

#### F7 Z-Order Reliability Fix

- **Silent restore fix**: `ClearTopMostPreservingForeground` now unconditionally calls `BringWindowToFront(foreground)` instead of gating on `wasTopMost`. Previously, raised widgets used temporary TopMost (TOPMOST→NOTOPMOST), so the gate was always false — the restore state changed but the visual didn't, causing "flicker without collapse" on the next F7 press.
- **Cross-process click detection**: Replaced unreliable low-bit `GetAsyncKeyState` with a 50ms high-bit mouse sampler that detects up→down edges globally. The 200ms restore monitor now consumes an `_outsideMousePressObserved` flag, reliably detecting clicks on foreign windows — including clicks on an already-activated window.
- **Drag poll interference fix**: Reduced the drag-drop background polling timeout from 30s to 5s to minimize interference with `GetAsyncKeyState` low-bit consumption.

#### Search Widget Refinements

- **Clear history button**: Added a clear button in the search widget footer to wipe recent queries and result cards while preserving pinned favorites.
- **Live sync**: The search widget now auto-refreshes when search history changes in the popup.
- **Removed auto-generated recommendations**: The widget body shows only items the user actually opened. Auto-generated Start Menu app shortcuts are no longer shown in the widget body.
- **Simplified placeholder**: Search placeholder changed to "Search files..." for clarity.

#### UI / UX Polish

- **Tray icon label fix**: The "Black" and "White" tray icon labels were swapped — now correctly labeled.
- **Collapsed preview chevron**: Hidden the chevron icon in collapsed stack preview mode for a cleaner look.
- **Search popup**: Removed the "Recommended apps" section header; minor padding adjustment.

#### Localization

- Added new strings for weather data source, stack management, and search clear button across all five supported languages (zh-CN, en-US, ja-JP, de-DE, pt-BR).
- Fixed tray icon color labels in all languages.

### 中文

#### 拖拽增强

- **微信文件拖拽**：可直接从微信聊天窗口拖拽文件和图片到格子内。后台轮询线程可靠检测 OLE 拖拽时的鼠标释放，绕过 WinUI 3 对非 Chromium 拖拽源 Drop 事件不可靠的问题。
- **浏览器链接拖拽**：从浏览器拖拽图片或文件链接时，自动下载 URL 到临时文件并导入。
- **文件夹投放支持**：拖拽文件到格子内的文件夹项目上时，文件会直接传输到该文件夹中。
- **虚拟文件修复**：NativeDropTarget 现在分别尝试 `TYMED_ISTREAM` 和 `TYMED_HGLOBAL` 获取 `FileContents`，修复浏览器虚拟文件拖拽静默失败的问题。

#### 叠放组管理

- **重命名叠放组**：右键叠放组标题可使用内联文本框重命名，自定义名称跨重启保存。
- **叠放组排序**：通过右键菜单上移/下移叠放组。
- **取消/恢复折叠**：可选择"不再折叠此分组"，将叠放组成员显示为散列项目。已取消的分组可从同一菜单恢复。

#### 天气数据源

- **MSN 天气（默认）**：新增 MSN 天气 API 作为默认数据源，与 Windows 天气小组件同源。提供实时天气、逐小时和逐日预报、日出日落和 UV 指数。
- **Open-Meteo 备用源**：主源请求失败时自动切换到 Open-Meteo。用户也可在设置 → 天气中手动选择数据源。
- **天气代码映射**：新增 MSN 天气描述文本到 WMO 代码的反向映射，使 MSN 数据源可复用现有的 emoji/动画系统。

#### F7 层级可靠性修复

- **静默回落修复**：`ClearTopMostPreservingForeground` 现在无条件调用 `BringWindowToFront(foreground)`，不再以 `wasTopMost` 门控。此前唤起的格子使用瞬态置顶，门控恒为 false —— 回落状态变了但画面没变，导致下次按 F7 时"闪烁不收起"。
- **跨进程点击检测**：用 50ms 高位 `GetAsyncKeyState` 采样器（全局物理状态 + up→down 边沿检测）替代不可靠的低位检测。200ms 回落监视器现在消费采样器设置的 `_outsideMousePressObserved` 标志，可靠检测对外部窗口的点击 —— 包括点击已激活窗口这种 Windows 不做 Z-order 变化的情况。
- **拖拽轮询干扰修复**：拖拽后台轮询超时从 30s 缩短到 5s，减少对 `GetAsyncKeyState` 低位消费的干扰。

#### 搜索格子改进

- **清空历史按钮**：搜索格子底部新增清空按钮，可清除最近搜索和结果卡片，保留收藏项。
- **实时同步**：搜索弹窗中历史变化时，搜索格子自动刷新。
- **移除自动推荐**：格子主体现在只显示用户实际打开过的项目。自动生成的开始菜单应用快捷方式不再显示在格子主体中。
- **简化占位符**：搜索占位符改为"搜索文件..."。

#### 界面/体验打磨

- **托盘图标标签修复**："黑色"和"白色"托盘图标标签此前是反的，现已修正。
- **折叠预览箭头**：折叠叠放组预览中隐藏了箭头图标，更简洁。
- **搜索弹窗**：移除"推荐应用"分区标题；微调内边距。

#### 本地化

- 在全部五种语言（zh-CN、en-US、ja-JP、de-DE、pt-BR）中新增天气数据源、叠放组管理和搜索清空按钮的翻译字符串。
- 修复全部语言中托盘图标颜色标签颠倒的问题。

## 1.3.2 - 2026-07-23

### English

#### Search System (New)

- **Full-text desktop search**: Added a complete search infrastructure with a dedicated search popup window, global hotkey activation, and instant result display. Supports searching files, folders, applications, and settings from a single entry point.
- **USN Journal indexing**: Added `UsnJournalIndexService` that reads the NTFS USN change journal for fast, low-overhead file discovery without walking the directory tree.
- **Windows Index integration**: Added `WindowsIndexSearchService` that queries the Windows Indexing Service for content-searchable results including document metadata.
- **Search result ranking**: Added `SearchResultRanker` with a weighted scoring algorithm considering name match position, file type priority, recency, and path depth.
- **Search history**: Added `SearchHistoryService` with recent-search persistence, quick re-execution, and history clearing.
- **Recommended apps panel**: The search popup shows a recommended-apps panel with keyboard navigation (arrow keys + Enter to launch, Space to preview via QuickLook).
- **Type sort and filter**: Search results can be sorted and filtered by type (files, folders, apps, settings).
- **Search widget content**: Added `SearchWidgetContent` and `SearchWidgetContentAdapter` so search can be embedded as a widget content type.
- **Search settings section**: Added a dedicated Search settings page with hotkey configuration, index scope, result count, and recommendation toggles.

#### Multi-Language Expansion

- **Three new languages**: Added Japanese (ja-JP), German (de-DE), and Brazilian Portuguese (pt-BR) localization with 1500+ translated strings each, covering all widgets, settings, onboarding, search, tray menus, dialogs, and status messages.
- **Localization architecture rewrite**: Replaced the legacy `.resw` resource system with a JSON-based `LocalizationService` that loads embedded `Strings/{locale}.json` files at runtime, enabling easier community translation contributions and hot-reload during development.

#### Onboarding Redesign

- **Five-step focused flow**: Rebuilt the first-run guide from the previous multi-panel layout into a focused five-step flow: Welcome, Feature Overview, Storage Setup, Hotkey Configuration, and Completion.
- **Refined layout and animations**: Each step uses purpose-built entrance animations, consistent spacing, and localized content in all five supported languages.

#### Adaptive Tray Animation System

- **Hardware-adaptive controller**: Added `AdaptiveTrayAnimationController` and `HardwareAdaptiveAnimationService` that detect GPU capability and adjust animation complexity accordingly — full composition animations on discrete GPUs, simplified fallbacks on integrated graphics.
- **Batch animation driver**: Added `WidgetTrayBatchAnimationDriver` for synchronized multi-widget tray show/hide, eliminating per-widget timing drift.
- **Smart animation adapter**: Added `SmartAnimationAdapter` that bridges the adaptive controller with existing widget animation paths.
- **Synchronized scheduling**: Replaced fire-and-forget `DispatcherQueue.TryEnqueue` calls with synchronized scheduling, reducing animation tearing on rapid tray toggles.

#### Weather Improvements

- **City database expansion**: Expanded the offline `cities.json` database from ~500 to 5000+ entries covering significantly more small and medium cities worldwide.
- **Improved city search**: `CitySearchService` now uses prefix + fuzzy matching with CJK-aware tokenization for better results in Chinese, Japanese, and other non-Latin scripts.
- **Location service refinement**: Improved `WindowsLocationHelper` with better timeout handling, fallback to last-known position, and clearer error reporting.
- **Weather layout improvements**: Refined `WeatherWidgetContent` layouts for all four size modes with better spacing, icon alignment, and forecast list scrolling.

#### Installer and Updater

- **ARM64 installer**: Added `DeskBox.arm64.iss` and `DeskBox.Dependencies.arm64.iss` for native ARM64 Windows builds.
- **Reliable process kill**: Installer now uses a robust process-termination sequence before overwrite, avoiding file-lock failures.
- **Force-update enforcement**: `AppUpdateService` now enforces mandatory updates when the server flags a version as critical.
- **Helper cleanup**: Stale update-helper directories under `%LocalAppData%\DeskBox\update-helper` are cleaned up automatically.
- **Official download URLs**: Switched all download links to the official GitHub Releases channel.
- **Migration support**: Added `DeskBox.Migration.iss` for handling data migration during major version upgrades.
- **English installer language**: Added `Languages/English.isl` for proper English installer UI on non-Chinese systems.
- **Installer language selection**: The installer now shows a language-selection dialog (Chinese, English, Japanese, German, Brazilian Portuguese) pre-selected to the system locale. The chosen language is written to `HKCU\Software\DeskBox\InstallLanguage`, and DeskBox uses it as the default app language on first run (a manual in-app change still wins).
- **Search popup polish**: The result-list header now aligns with the data rows; the sort header carries a subtle background and shares the menu-bar margins.
- **Weather capsule fix**: Removed a duplicate title icon so capsule mode shows only the weather emoji.
- **Capsule hover mask**: Hidden the semi-transparent right-edge hover mask in capsule mode (interaction unchanged).

#### Architecture and Maintainability

- **App.Tray extraction**: Extracted `App.Tray.cs` (704 lines) from `App.xaml.cs`, consolidating all tray icon, menu, and lifecycle logic.
- **ServiceRegistry**: Added `ServiceRegistry` for centralized service location, reducing constructor parameter explosion.
- **SettingsMigrationService**: Added `SettingsMigrationService` for versioned settings schema migrations.
- **FileMetaService**: Added `FileMetaService` (332 lines) for unified file metadata extraction (icon, type name, size formatting).
- **AppDiagnosticsService**: Added `AppDiagnosticsService` for runtime diagnostics including handle counts, memory pressure, and UI thread responsiveness.
- **User guide**: Added a 10-chapter user guide under `docs/user-guide/` covering getting started, file widgets, todo, quick capture, capsule mode, stacks & QuickLook, appearance, backup, advanced workflows, and troubleshooting.

#### Fixes

- **QuickLook compatibility (critical)**: Fixed a critical issue where DeskBox could crash QuickLook's single-threaded named-pipe server by connecting without sending data (pipe probe in `CanPreview` and raw `CreateFile` fallback). Availability checks now use process enumeration only; the pipe is touched exclusively when sending a Toggle message.
- **Wallpaper loss**: Prevented desktop wallpaper loss caused by repeated `WorkerW` window spawns during widget layer operations in `WidgetLayerService`.
- **Capsule mode defaults**: Aligned `AppSettings` initial values with `ApplyDefaultPreferences` so new installs and global reset produce identical capsule behavior.
- **Tray menu height**: Fixed tray right-click menu height display issue.
- **Dead shortcut cleanup**: Added detection and removal of invalid `.lnk` and `.url` shortcuts (e.g. uninstalled Steam games) that previously showed broken icons in file widgets.
- **Weather code mapping**: Expanded `WeatherCodeMapper` with additional WMO weather codes for more accurate condition descriptions.

### 中文

#### 搜索系统（全新）

- **全文桌面搜索**：新增完整的搜索基础设施，包括专用搜索弹窗、全局快捷键唤起和即时结果展示。支持从单一入口搜索文件、文件夹、应用和设置。
- **USN 日志索引**：新增 `UsnJournalIndexService`，通过读取 NTFS USN 变更日志实现快速、低开销的文件发现，无需遍历目录树。
- **Windows 索引集成**：新增 `WindowsIndexSearchService`，查询 Windows 索引服务获取可内容搜索的结果（包括文档元数据）。
- **搜索结果排序**：新增 `SearchResultRanker`，使用加权评分算法，综合考虑名称匹配位置、文件类型优先级、时间新近度和路径深度。
- **搜索历史**：新增 `SearchHistoryService`，支持最近搜索持久化、快速重新执行和历史清除。
- **推荐应用面板**：搜索弹窗展示推荐应用面板，支持键盘导航（方向键 + Enter 启动，Space 通过 QuickLook 预览）。
- **类型排序和筛选**：搜索结果可按类型（文件、文件夹、应用、设置）排序和筛选。
- **搜索格子内容**：新增 `SearchWidgetContent` 和 `SearchWidgetContentAdapter`，搜索可作为格子内容类型嵌入。
- **搜索设置分区**：新增独立的搜索设置页，支持快捷键配置、索引范围、结果数量和推荐开关。

#### 多语言扩展

- **三种新语言**：新增日语（ja-JP）、德语（de-DE）和巴西葡萄牙语（pt-BR）本地化，每种语言 1500+ 翻译条目，覆盖所有格子、设置、引导、搜索、托盘菜单、对话框和状态消息。
- **本地化架构重写**：将旧的 `.resw` 资源系统替换为基于 JSON 的 `LocalizationService`，运行时加载嵌入的 `Strings/{locale}.json` 文件，便于社区翻译贡献和开发时热重载。

#### 新用户引导重构

- **五步聚焦流程**：将首次启动引导从之前的多面板布局重建为聚焦的五步流程：欢迎、功能概览、收纳设置、快捷键配置和完成。
- **精炼布局与动画**：每步使用专门的入场动画、一致的间距和全部五种支持语言的本地化内容。

#### 自适应托盘动画系统

- **硬件自适应控制器**：新增 `AdaptiveTrayAnimationController` 和 `HardwareAdaptiveAnimationService`，检测 GPU 能力并相应调整动画复杂度——独立显卡使用完整组合动画，集成显卡使用简化回退。
- **批量动画驱动器**：新增 `WidgetTrayBatchAnimationDriver`，用于同步多格子托盘显示/隐藏，消除单格子计时漂移。
- **智能动画适配器**：新增 `SmartAnimationAdapter`，将自适应控制器与现有格子动画路径桥接。
- **同步调度**：将即发即弃的 `DispatcherQueue.TryEnqueue` 调用替换为同步调度，减少快速切换托盘时的动画撕裂。

#### 天气改进

- **城市数据库扩展**：离线 `cities.json` 数据库从约 500 条扩展到 5000+ 条，覆盖更多中小城市。
- **改进城市搜索**：`CitySearchService` 现在使用前缀 + 模糊匹配，并支持 CJK 感知的分词，在中文、日文等非拉丁文字下搜索效果更好。
- **定位服务优化**：改进 `WindowsLocationHelper` 的超时处理、回退到上次已知位置，以及更清晰的错误报告。
- **天气布局改进**：优化 `WeatherWidgetContent` 四种尺寸模式的布局，改善间距、图标对齐和预报列表滚动。

#### 安装器与更新器

- **ARM64 安装器**：新增 `DeskBox.arm64.iss` 和 `DeskBox.Dependencies.arm64.iss`，支持原生 ARM64 Windows 构建。
- **可靠进程关闭**：安装器现在使用健壮的进程终止序列，避免覆盖安装时的文件锁定失败。
- **强制更新机制**：`AppUpdateService` 现在在服务器标记版本为关键时强制执行更新。
- **缓存清理**：自动清理 `%LocalAppData%\DeskBox\update-helper` 下的残留更新缓存目录。
- **正式下载地址**：所有下载链接切换到正式 GitHub Releases 渠道。
- **迁移支持**：新增 `DeskBox.Migration.iss` 处理大版本升级时的数据迁移。
- **英文安装器语言**：新增 `Languages/English.isl`，非中文系统显示英文安装界面。
- **安装器语言选择**：安装器现在提供语言选择对话框（中文、英文、日语、德语、巴西葡萄牙语），默认按系统区域预选。所选语言写入 `HKCU\Software\DeskBox\InstallLanguage`，DeskBox 首次启动会默认使用该语言（手动在应用内切换仍优先）。
- **搜索弹窗打磨**：结果列表表头与数据行现已左对齐；排序表头增加半透明底，并与上方菜单栏左右对齐。
- **天气胶囊修复**：移除了重复的标题图标，胶囊模式下只显示天气 emoji。
- **胶囊悬停遮罩**：隐藏胶囊右侧边缘的半透明悬停遮罩（交互行为不变）。

#### 架构与可维护性

- **App.Tray 提取**：从 `App.xaml.cs` 提取 `App.Tray.cs`（704 行），统一托盘图标、菜单和生命周期逻辑。
- **ServiceRegistry**：新增 `ServiceRegistry` 用于集中服务定位，减少构造函数参数爆炸。
- **SettingsMigrationService**：新增 `SettingsMigrationService` 用于版本化设置架构迁移。
- **FileMetaService**：新增 `FileMetaService`（332 行），统一文件元数据提取（图标、类型名称、大小格式化）。
- **AppDiagnosticsService**：新增 `AppDiagnosticsService` 用于运行时诊断，包括句柄数、内存压力和 UI 线程响应性。
- **用户指南**：在 `docs/user-guide/` 下新增 10 章用户指南，涵盖快速开始、文件格子、待办、随记、胶囊模式、叠放与 QuickLook、外观、备份、高级工作流和故障排除。

#### 修复

- **QuickLook 兼容性（严重）**：修复 DeskBox 可能因空连接（连接后不发送数据）导致 QuickLook 单线程命名管道服务器崩溃的严重问题（`CanPreview` 中的管道探测和 raw `CreateFile` 回退）。可用性检查现在仅使用进程枚举；管道仅在发送 Toggle 消息时才连接。
- **壁纸丢失**：防止 `WidgetLayerService` 格子层级操作期间反复生成 `WorkerW` 窗口导致桌面壁纸丢失。
- **胶囊模式默认值**：将 `AppSettings` 初始值与 `ApplyDefaultPreferences` 对齐，确保新安装和全局重置产生一致的胶囊行为。
- **托盘菜单高度**：修复托盘右键菜单高度显示问题。
- **死快捷方式清理**：新增检测和移除无效 `.lnk` 和 `.url` 快捷方式（如已卸载的 Steam 游戏），此前这些快捷方式会在文件格子中显示损坏图标。
- **天气代码映射**：扩展 `WeatherCodeMapper` 支持更多 WMO 天气代码，提供更准确的天气状况描述。

## 1.3.1 - 2026-07-20

### English

- **High-DPI icon clarity**: Replaced 32×32 `SHGFI_LARGEICON` extraction with `SHGetImageList` Jumbo (256×256) and Extra Large (48×48) fallback, plus `SHDefExtractIcon` for indexed icons. File and shortcut icons now match desktop icon clarity on high-DPI displays.
- **Steam shortcut icons**: Resolved `.url` shortcut icons not displaying by parsing comma-separated icon indices (e.g. `steam.exe,0`), searching for Steam via registry, and falling back to common install locations and system PATH.
- **Animation performance**: Replaced CPU-driven opacity/scale animations with GPU Composition KeyFrame animations. Added `DWMWA_TRANSITIONS_FORCEDISABLED` to prevent DWM interference. Replaced `AppWindow.Move` with direct `SetWindowPos` P/Invoke for lower latency.
- **Black screen transition fix**: Removed backdrop suppression during tray show/hide animations so Mica/Acrylic material remains consistent throughout the animation cycle.
- **Music artwork corner radius**: Fixed asymmetric corner radius on music widget album art in both empty and populated states by dynamically computing `CornerRadius` from widget settings.
- **Duplicate startup entries**: Unified startup registration to a single registry `Run` key. Removed redundant startup shortcut creation from the installer and drag-drop permission service. Added automatic cleanup of legacy startup shortcuts.
- **Capsule mode defaults**: New installs and global reset now default to hover auto-expand, sensitive hover response, and relaxed expand/collapse animation for a smoother first-run experience.
- **Freeze diagnostics**: Added a UI thread watchdog that detects and logs unresponsive periods with handle counts and GC generation. Fixed a sync-over-async deadlock in `StoreStartupService.RequestEnableAsync`.
- **Manual sort improvement**: Any drag-and-drop action in a file widget now automatically switches to manual sort mode. Subsequent sort mode clicks revert to automatic sorting. Removed the explicit "Manual Sort" menu option.

### 中文

- **高 DPI 图标清晰度**：将 32×32 的 `SHGFI_LARGEICON` 提取替换为 `SHGetImageList` Jumbo（256×256）和 Extra Large（48×48）回退，以及 `SHDefExtractIcon` 索引图标提取。文件和快捷方式图标在高 DPI 显示器上现在与桌面图标一样清晰。
- **Steam 快捷方式图标**：修复 `.url` 快捷方式图标不显示的问题，解析逗号分隔的图标索引（如 `steam.exe,0`），通过注册表搜索 Steam 安装路径，并回退到常见安装位置和系统 PATH。
- **动画性能**：将 CPU 驱动的透明度/缩放动画替换为 GPU Composition KeyFrame 动画。添加 `DWMWA_TRANSITIONS_FORCEDISABLED` 防止 DWM 干扰。将 `AppWindow.Move` 替换为直接 `SetWindowPos` P/Invoke 调用，降低延迟。
- **黑屏过渡修复**：移除托盘显示/隐藏动画期间的材质抑制，使 Mica/Acrylic 材质在整个动画周期内保持一致。
- **音乐封面圆角**：修复音乐格子封面在空状态和有值时圆角上下不对称的问题，通过动态计算 `CornerRadius` 解决。
- **重复启动项**：统一开机启动注册为单一注册表 `Run` 键。移除安装器和拖拽权限服务中多余的启动快捷方式创建。新增旧启动快捷方式自动清理。
- **胶囊模式默认值**：新安装和全局重置现在默认使用悬停自动展开、灵敏悬停响应和舒缓的展开/收起动画，提供更流畅的首次使用体验。
- **卡死诊断**：新增 UI 线程看门狗，检测并记录无响应时段的句柄数和 GC 代数。修复 `StoreStartupService.RequestEnableAsync` 中的 sync-over-async 死锁。
- **手动排序改进**：文件格子中任意拖拽操作现在自动切换到手动排序模式。后续排序模式点击恢复为自动排序。移除了显式的"手动排序"菜单选项。

## 1.3.0 - 2026-07-18

### English

- **Capsule mode**: Widgets can now collapse into compact desktop surfaces and expand by click or title-area hover. Compact content supports smart highlights, summaries or icon-and-title only, with an optional privacy mode for Todo and Quick Capture text.
- **Stable compact geometry**: Added aligned and independent width modes, anchored expansion toward the available screen area, separate compact and expanded bounds, resize guides, and per-widget overrides. Dragging content over a compact widget temporarily expands it without permanently moving or resizing either state.
- **Combined capsule layouts**: Compact widgets can remain independently positioned or form a movable combined bar. The bar supports user-defined order, floating or edge placement, automatic direction, adjustable spacing, and reliable restoration of free-layout positions.
- **Automatic file stacks**: File widgets can group related items by type or date without moving the underlying files. Custom extension rules support names, priority ordering, live match previews, thresholds, internal sorting and a configurable unmatched-file policy.
- **Stack interaction and QuickLook compatibility**: Stacks use an in-widget spread/collapse interaction with selection and path-copy commands. When QuickLook is already running, pressing Space on a selected file forwards the preview request without adding settings, startup work or a hard dependency.
- **Todo and Quick Capture workflows**: Added multiple file attachments with link-or-copy storage, attachment-aware clipboard formatting, configurable tab visibility, drag-to-tab actions, new Todo views for Active, This week and This month, adjustable list preview lines, and configurable Enter/Ctrl+Enter save behavior.
- **Appearance and responsive content**: Added Mica Alt and Base acrylic, material intensity, neutral/accent/hidden border colors, compact/standard/relaxed/custom density presets, and forced Cover or Controls layouts for Music. Solid material now remains fully opaque.
- **Windows-style Settings redesign**: Reorganized crowded pages into focused detail pages, moved global search into the title area, improved search matching and result navigation, surfaced important choices directly on entry cards, and made per-page hierarchy and reset behavior more consistent.
- **Backup, restore and attachment health**: Added integrity-checked ZIP export/restore, automatic and pre-restore snapshots, staged restart-safe restore, resilient JSON recovery, and attachment health scans for missing linked files, missing managed files and orphaned managed attachments.
- **Window and animation reliability**: Refined show/hide transitions, detail-page transitions, title-bar collapse actions, hover hit regions, Z-order, multi-monitor bounds restoration, resize alignment and tray menu sizing. Rapid capsule and stack interactions now use guarded state transitions to reduce flicker and stuck intermediate states.
- **Installer upgrades**: The installer now closes a running DeskBox process reliably before replacing application files, avoiding the intermittent Retry / Ignore / Cancel prompt during overwrite installs.
- **Maintainability and tests**: Split the largest window, widget, settings, Todo, Quick Capture, Music and Weather classes into focused modules. Expanded regression coverage across attachments, backup safety, settings migration/search, compact bounds and privacy, stacks, animation and positioning.

### 中文

- **胶囊模式**：格子现在可以收起为紧凑桌面形态，并通过点击或标题区域悬停展开。收起后可显示关键信息、简要摘要或仅图标和标题，也可隐藏待办与随记正文等敏感内容。
- **稳定的收起与展开几何逻辑**：新增保持同宽和独立调整两种宽度关系，并根据屏幕可用区域从胶囊锚点向合适方向展开。胶囊与展开状态分别保存位置和尺寸，支持参考线与单格覆盖；内容拖入时会临时展开，操作结束后不会永久改变两种状态。
- **胶囊组合排列**：胶囊可独立摆放，也可组成能够整体移动的组合栏。组合栏支持自定义顺序、悬浮或贴边位置、自动排列方向、间距调整，并能稳定恢复原来的自由布局位置。
- **文件自动叠放**：文件格子可按文件类型或日期自动分组，不移动真实文件。自定义格式规则支持叠放名称、优先级、实时命中预览、形成数量、内部排序，以及未匹配文件保持散开或收入“其他”。
- **叠放交互与 QuickLook 兼容**：叠放在格子内部散开展开和收回，并支持全选内容与复制路径。若 QuickLook 已经运行，在文件上按空格即可转交预览请求，不增加设置项、启动扫描或强制依赖。
- **待办与随记工作流**：支持一条内容关联多个文件，可选择关联原路径或复制到 DeskBox；复制文本时会按中英文格式附带附件路径。新增标签页显示配置、拖到标签页直接改变状态、待办“进行中/本周/本月”视图、列表预览行数，以及 Enter 与 Ctrl+Enter 保存行为互换。
- **外观与自适应内容**：新增云母 Alt、标准亚克力、材质浓度、中性/主题色/无边框颜色，显示密度支持紧凑、标准、宽松和自定义。音乐可强制使用封面或控制布局，纯色材质固定保持完全不透明。
- **Windows 风格设置重构**：将拥挤页面拆为聚焦的三级页面，把全局搜索移入标题栏并改进匹配与结果跳转；三级入口卡片直接提供最重要的选项，页面层级、前置控制和重置语义更加一致。
- **备份、恢复与附件健康检查**：新增带完整性校验的 ZIP 导出/恢复、自动快照、恢复前快照、重启后安全应用恢复、JSON 损坏回退，以及缺失关联文件、缺失托管附件和孤立附件扫描。
- **窗口与动画稳定性**：优化全局显示/隐藏、详情页进出、标题栏收起操作、悬停命中区域、窗口层级、多显示器位置恢复、调整大小参考线和托盘菜单高度。快速操作胶囊与叠放时使用受控状态切换，减少闪烁和卡在中间状态的问题。
- **覆盖安装体验**：安装器现在会在替换应用文件前可靠关闭正在运行的 DeskBox，避免覆盖安装时偶发弹出“重试 / 忽略 / 取消”提示。
- **可维护性与测试**：拆分体积过大的窗口、格子、设置、待办、随记、音乐和天气类，并扩展附件、备份安全、设置迁移与搜索、胶囊边界与隐私、叠放、动画和窗口定位的回归测试。

## 1.2.9 - 2026-07-13

### English

- **Todo experience rebuilt**: Replaced the dense single-page workflow with a card-based task list and a dedicated full-widget detail view. The detail title is a resizable multiline field, metadata actions use a compact horizontal toolbar, and task cards display up to ten lines.
- **Todo scheduling and organization**: Added eight color markers and filters, due date, reminder, recurrence and attachment workflows, recurring-task history handling, and context-menu shortcuts. Reminder and recurrence stay disabled until a due date exists.
- **Todo selection and batch actions**: Added box selection and batch copy, delete, color, reminder, due-date and recurrence commands. Removed native ListView selection residue after opening or returning from details, including the add-task card focus state.
- **Quick Capture redesign**: Reworked notes into a spacious card list and body-only full-widget editor. Added paper/material styles, image add and replace actions, thumbnails, image-specific copy controls, pin state feedback, and optional creation-time display.
- **Quick Capture sorting and batch actions**: Added animated drag sorting for regular and pinned notes while preserving drag-out copy behavior. Added batch copy, delete, pin and paper commands, and fixed stale image previews after returning from details.
- **Responsive widgets**: Reduced the minimum widget size from 200 x 200 to 150 x 150. Refined Weather layouts for small and medium sizes. Music now switches to an artwork-first layout below 180 px, keeps controls and the title readable, centers artwork cropping, reuses title marquee behavior, and applies a slower nonblank artwork transition.
- **Music simplification**: Removed all spectrum/rhythm visuals, settings, ViewModel state and related code. Unified solid playback icons, button sizing and rounded-rectangle hover surfaces across minimal and medium layouts.
- **File and context-menu improvements**: Simplified the native-style vertical menu order, kept Open and Extract text from image, renamed the Explorer command to Open file location, removed Show more options, and placed Delete last. Added file multi-selection actions and ensured commands close their flyouts immediately.
- **Widget title editing**: Rename commands now enter a focused editor immediately. Double-clicking any widget title starts editing, while clicking the remaining title area commits and exits.
- **Dynamic Z-order fixes**: Reworked tray and hotkey activation so all widgets raise together without a one-second flash, repeated activation hides them consistently, and subsequent foreground changes are managed naturally by Windows. Clicking a title raises all widgets; clicking content raises the current widget.
- **Settings and reset behavior**: Global reset now preserves language, startup and feature-widget switches, resets Quick Capture creation-time visibility and resize snapping correctly, clears per-widget title-style overrides, and uses confirmation dialogs for destructive feature-widget resets. Feature-widget menu wording now represents enable/disable rather than deletion.
- **Default settings updated**: New installs and global reset use Comfortable density, Mica material, Thin border, Round corners, segmented Todo and Quick Capture tabs, and hidden Todo footer counts.
- **Performance and memory**: Reduced unrelated Todo refreshes caused by organizer history writes, suppressed redundant settings broadcasts for file operations, tightened cancellation-token and event cleanup, removed music spectrum allocation paths, and improved repeated language/material/theme change behavior.
- **Reliability fixes**: Fixed Quick Capture clearing removing the add-note entry, image-plus-text copy behavior, created-time visibility, image persistence between list and detail views, completed Todo checkmark contrast, overlapping Todo cards, feature-widget reset completeness, and several tray/hotkey layer edge cases.
- **Tests**: Expanded coverage for Todo recurrence, persistence and batch changes; Quick Capture image, ordering and reset behavior; settings defaults; organizer notification suppression; responsive Music layout; and Weather layout thresholds.

### 中文

- **待办体验重构**：将拥挤的单页操作改为卡片任务列表和格子内完整详情页。详情标题支持多行输入并可拖动调整高度，提醒等元数据改为紧凑横排工具栏，任务卡片最多展示 10 行。
- **待办时间与整理能力**：增加 8 种颜色标记和筛选、截止日期、提醒、重复、附件、重复任务历史及右键快捷操作。未设置截止日期时，提醒和重复保持禁用。
- **待办多选与批量操作**：支持拉框多选，以及批量复制、删除、颜色、提醒、截止日期和重复。修复进入详情再返回后的 ListView 选中残留，以及添加任务卡片误显示选中状态。
- **随记重新设计**：改为更舒展的记录列表和仅保留正文的格子内详情编辑。支持纸张材质、添加/替换图片、缩略图、图片独立复制、固定状态反馈和创建时间显示开关。
- **随记排序与批量操作**：普通与固定列表均支持带动效的拖动排序，同时保留拖出复制。新增批量复制、删除、固定和纸张操作，修复详情返回后图片列表不及时刷新的问题。
- **格子自适应布局**：最小尺寸由 200 x 200 降至 150 x 150。优化天气小尺寸和中等尺寸排版。音乐在小于 180 px 时切换为封面优先布局，保留歌名与播放控制，封面始终居中裁剪，复用跑马灯，并使用更慢且不展示空状态的封面过渡。
- **音乐功能精简**：完整移除频谱/节奏视觉、设置、ViewModel 状态和相关代码。统一最小与中等布局的实心播放图标、按钮尺寸及圆角矩形悬浮背景。
- **文件与右键菜单**：恢复流畅的竖排菜单并重新整理顺序，保留“打开”和“提取图片文字”，资源管理器命令改为“打开文件路径”，删除“显示更多选项”，删除命令固定在底部。文件格子增加多选操作，菜单命令执行后立即关闭。
- **格子标题编辑**：点击重命名后立即聚焦编辑；所有格子支持双击标题进入编辑；点击标题剩余空白区域提交并退出。
- **动态层级修复**：重新整理托盘与快捷键唤起逻辑，确保全部格子同时前置、不再闪烁一秒后置底，再次触发可一致隐藏，之后的前后台层级交还 Windows 管理。点击标题唤起全部格子，点击内容只唤起当前格子。
- **设置与重置行为**：全局重置保留语言、开机启动和功能格子开关，正确重置随记创建时间显示与调整大小吸附，清除格子标题栏独立覆盖值。功能格子完整重置增加二次确认，标题菜单文案改为开关而非删除。
- **默认设置调整**：新安装与全局重置默认使用舒适密度、云母材质、细边框、大圆角、待办/随记分段按钮，并关闭待办底部数量。
- **性能与内存**：减少文件整理历史写入引起的无关待办刷新，文件操作不再广播多余设置变更，完善取消令牌和事件释放，删除音乐频谱分配路径，并优化反复切换语言、材质和明暗模式时的生命周期。
- **稳定性修复**：修复清空随记后添加入口消失、图文复制失败、创建时间开关不生效、列表与详情图片不同步、待办完成勾选对比度、待办内容偶发重叠、功能格子重置不完整，以及多项托盘/快捷键层级边界问题。
- **测试**：扩展待办重复与批量变更、随记图片/排序/重置、设置默认值、整理服务通知抑制、音乐响应式布局和天气布局阈值测试。

## 1.2.8 - 2026-07-11

### English

- **Weather widget**: Added a full-featured weather widget with four layout modes (Mini, Compact, Standard, Detailed), city search with offline `cities.json` database and Windows Location API, auto-location, hourly and weekly forecasts, sunrise/sunset times, UV index, precipitation probability, humidity, wind speed, atmospheric pressure, rich skin backgrounds, and configurable refresh interval. Standard view activates at 250×215 and above. Horizontal scrollbar and mouse wheel support for the hourly temperature list. Week forecast fills remaining space and is scrollable even on small widgets. Loading animation with rotating refresh icon and content hiding during refresh.
- **Resize snap guide**: Added `ResizeGuideOverlayService` that detects edge alignment (8px threshold) with other widgets and work area boundaries during widget resize, showing accent-colored highlight bars on matched edges. Integrated into `WidgetWindow`, `QuickCaptureWidgetWindow`, and `ContentWidgetWindow`.
- **Quick Capture fixes**: Widget reset now properly clears all internal data via `QuickCaptureService.ClearAsync()`. Fixed blank display on first tab switch — data now appears immediately instead of requiring multiple switches. Added `ScheduleTransitionSafetyFallback` to `PlayItemsViewTransition` for more reliable content transitions.
- **Settings defaults unified**: Default appearance changed to Mica material, Medium border, Round corners — consistent across new installs, reset-to-defaults, and `AppSettings` initial values. Global reset (`ApplyDefaultPreferences`) now restores `CustomAccentColor` to `#0078D4` and `FocusClickedWidgetOnRaise` to `false`. Todo widget single-widget reset now restores `TodoReminderEnabled` and `TodoDefaultReminderOffsetMinutes`. Weather widget single-widget reset now clears `WeatherLatitude` and `WeatherLongitude` to prevent inconsistent location behavior.
- **Widget title font size**: Content widget titles now dynamically compute `TitleTextSize` and `TitleIconSize` from user settings (`TextSize`/`IconSize`) instead of using fixed values. Added `RefreshMetrics()` method to update title metrics when settings change.
- **Memory leak fix**: `TodoWidgetViewModel` now implements `IDisposable`, and `TodoWidgetContentAdapter` properly disposes the ViewModel on widget disposal, preventing memory leaks.
- **Delete widget button**: Added delete widget option to the "more" menu for all widget types, not just file widgets. Fixed `ContentWidgetWindow` more flyout placement.
- **Settings UI expansion**: Added standalone material type selector (Mica / Acrylic / Solid) and border style selector (None / Thin / Medium) to the Appearance settings page.
- **Widget layer improvement**: Added `SetWindowToDesktopLevel` method in `WidgetLayerService` that pushes windows to desktop level without using `HWND_BOTTOM`, preventing widgets from being hidden by Win+D while staying at desktop level.
- **Localization simplification**: Shortened drag-and-drop diagnostics text across both Chinese and English for clearer, more concise messaging.
- **FolderWatcherService optimization**: Replaced `CancellationTokenSource`-based debounce with `DispatcherQueueTimer`, reducing thread-pool task creation for file system change notifications.
- **Code refactoring — WidgetWindowBase**: Extracted a new `WidgetWindowBase.cs` (1027 lines) consolidating window setup, backdrop management, layer/Z-order control, drag/resize logic, and display-change restoration. `ContentWidgetWindow` and `QuickCaptureWidgetWindow` now inherit from this shared base, eliminating duplicated window management code.
- **Code refactoring — WidgetWindow**: Split `WidgetWindow.xaml.cs` (~5000 lines) into 6 partial classes: `Rename` (335 lines), `Menus` (677), `ItemSurface` (364), `Clipboard` (249), `Selection` (397), `DragDrop` (806). Main file reduced to 2828 lines.
- **Code refactoring — WidgetManager**: Split `WidgetManager.cs` (3532 lines) into 4 partial classes: `WidgetManager.TrayAnimation.cs` (353 lines, tray show/hide animation), `WidgetManager.ZOrder.cs` (376 lines, Z-order/layer management/mouse hook), `WidgetManager.Storage.cs` (595 lines, managed storage/folder mapping/orphan cleanup), `WidgetManager.FeatureWidgets.cs` (889 lines, Music/Weather/Todo/QuickCapture feature widgets). Core file reduced to 1383 lines.
- **Log rotation**: Added `TryRotateLogFileIfNeeded` with a 5MB size threshold — automatically backs up to `.bak` and cleans up old logs.
- **Atomic settings writes**: `SettingsService.SaveToFileOnlyAsync` now writes to a `.tmp` file first, then moves it to the final path, preventing configuration corruption from interrupted writes.
- **Onboarding redesign**: Simplified onboarding animation API and refined the first-run experience.

### 中文

- **天气格子**：新增完整功能天气格子，支持四种布局模式（迷你、紧凑、标准、详细），城市搜索（离线 `cities.json` 数据库 + Windows Location API）、自动定位、逐小时和每周预报、日出日落时间、紫外线指数、降水概率、湿度、风速、大气压、丰富皮肤背景和可配置刷新频率。标准视图在 250×215 及以上尺寸激活。逐小时温度列表支持横向滚动条和鼠标滚轮。周预报填满剩余空间，小尺寸下也可滚动。刷新时显示旋转加载动画并隐藏内容。
- **调整大小参考线**：新增 `ResizeGuideOverlayService`，在调整格子大小时检测边缘对齐（8px 阈值），与其他格子边缘和工作区边界对齐时显示强调色高亮条。已集成到 `WidgetWindow`、`QuickCaptureWidgetWindow` 和 `ContentWidgetWindow`。
- **随记修复**：格子重置现在通过 `QuickCaptureService.ClearAsync()` 正确清理所有内部数据。修复首次切换 Tab 时空白显示的问题——数据现在立即显示，无需多次切换。为 `PlayItemsViewTransition` 添加 `ScheduleTransitionSafetyFallback` 安全兜底，提升内容切换可靠性。
- **默认设置统一**：默认外观改为云母材质、中等边框、大圆角——新安装、恢复默认和 `AppSettings` 初始值三处保持一致。全局重置（`ApplyDefaultPreferences`）现在恢复 `CustomAccentColor` 为 `#0078D4`、`FocusClickedWidgetOnRaise` 为 `false`。待办格子单格子重置现在恢复 `TodoReminderEnabled` 和 `TodoDefaultReminderOffsetMinutes`。天气格子单格子重置现在清除 `WeatherLatitude` 和 `WeatherLongitude`，避免定位行为不一致。
- **格子标题字号**：功能格子标题现在根据用户设置（`TextSize`/`IconSize`）动态计算 `TitleTextSize` 和 `TitleIconSize`，不再使用固定值。新增 `RefreshMetrics()` 方法在设置变化时更新标题度量。
- **内存泄漏修复**：`TodoWidgetViewModel` 实现 `IDisposable`，`TodoWidgetContentAdapter` 在格子销毁时正确释放 ViewModel，防止内存泄漏。
- **删除格子按钮**：所有类型格子的"更多"菜单中均可删除格子，不再限于文件格子。修复 `ContentWidgetWindow` 更多菜单弹出位置。
- **设置页扩展**：外观设置新增独立的材质类型选择（云母 / 亚克力 / 纯色）和边框样式选择（无边框 / 细 / 中）。
- **格子层级改进**：`WidgetLayerService` 新增 `SetWindowToDesktopLevel` 方法，不使用 `HWND_BOTTOM` 即可将窗口推至桌面层级，防止 Win+D 隐藏格子。
- **本地化文案精简**：精简拖拽诊断相关文案（中英文），表述更简洁明了。
- **FolderWatcherService 优化**：将基于 `CancellationTokenSource` 的防抖替换为 `DispatcherQueueTimer`，减少文件系统变更通知时的线程池任务创建。
- **代码重构 — WidgetWindowBase**：提取新的 `WidgetWindowBase.cs`（1027 行），统一窗口设置、背景管理、层级控制、拖拽/调整大小逻辑和显示器变化恢复。`ContentWidgetWindow` 和 `QuickCaptureWidgetWindow` 现在继承此共享基类，消除重复的窗口管理代码。
- **代码重构 — WidgetWindow**：将 `WidgetWindow.xaml.cs`（约 5000 行）拆分为 6 个 partial 类：`Rename`（335 行）、`Menus`（677）、`ItemSurface`（364）、`Clipboard`（249）、`Selection`（397）、`DragDrop`（806）。主文件降至 2828 行。
- **代码重构 — WidgetManager**：将 `WidgetManager.cs`（3532 行）拆分为 4 个 partial 类：`WidgetManager.TrayAnimation.cs`（353 行，托盘显示/隐藏动画）、`WidgetManager.ZOrder.cs`（376 行，层级管理/鼠标钩子）、`WidgetManager.Storage.cs`（595 行，收纳管理/文件夹映射/孤立清理）、`WidgetManager.FeatureWidgets.cs`（889 行，音乐/天气/待办/随记功能格子）。核心文件降至 1383 行。
- **日志轮转**：新增 `TryRotateLogFileIfNeeded`，基于 5MB 大小阈值自动备份到 `.bak` 并清理旧日志。
- **原子化设置写入**：`SettingsService.SaveToFileOnlyAsync` 改为先写入 `.tmp` 临时文件再移动到最终路径，防止写入中断导致配置损坏。
- **新用户引导优化**：简化引导动画 API，优化首次启动体验。

## 1.2.7 - 2026-07-09

### English

- Replaced the fixed 16ms `DispatcherQueueTimer` in widget tray animation with `CompositionTarget.Rendering`, which is driven by the system VSync. Animations now run at the native display refresh rate — 60fps on 60Hz screens, 144fps on 144Hz screens — eliminating visible stutter on high-refresh-rate displays.
- Replaced the triple `Task.Delay` backdrop refresh pattern with a single staged `DispatcherQueueTimer` (80ms → 240ms → 580ms), reducing thread-pool scheduling overhead and keeping all refresh work on the UI thread.
- Removed an empty `PointerMoved` handler from widget item surfaces and added state guards to `PointerEntered`/`PointerExited` so hover surface updates are skipped while the window is closing, animating, or hidden.
- Stopped the music widget's progress, visualizer, and transition timers when the widget is deactivated, and restarted them on activation, eliminating unnecessary CPU usage when the widget is not visible.
- Added a 200ms debounce to `UISettings.ColorValuesChanged` in `ThemeService` so system accent color and theme changes no longer trigger redundant `RefreshAppearance` calls.
- Reduced the icon cache limit from 500 to 200 entries and set `DecodePixelWidth` before `SetSourceAsync` for both icons (48px) and image thumbnails (80px), lowering memory usage from decoded bitmaps.

### 中文

- 将格子托盘动画的固定 16ms `DispatcherQueueTimer` 替换为系统 VSync 驱动的 `CompositionTarget.Rendering`，动画帧率自动跟随显示器刷新率——60Hz 屏 60fps、144Hz 屏 144fps，消除高刷屏上的可见卡顿。
- 将毛玻璃背景的三次 `Task.Delay` 刷新替换为单个分阶段 `DispatcherQueueTimer`（80ms → 240ms → 580ms），减少线程池调度开销，所有刷新工作在 UI 线程定时器内完成。
- 移除格子项目表面的空 `PointerMoved` 事件处理器，并为 `PointerEntered`/`PointerExited` 增加状态守卫，窗口关闭、动画运行或隐藏时跳过无意义的悬停状态计算。
- 音乐格子失焦时停止进度、频谱和过渡定时器，激活时重新启动，消除不可见时的无效 CPU 占用。
- 为 `ThemeService` 的 `UISettings.ColorValuesChanged` 增加 200ms 防抖，系统强调色和主题变化不再触发多次冗余的 `RefreshAppearance` 调用。
- 图标缓存上限从 500 降至 200，并在 `SetSourceAsync` 之前设置 `DecodePixelWidth`（图标 48px、缩略图 80px），降低解码位图的内存占用。

## 1.2.6 - 2026-07-08

### English

- Improved Todo reminder reliability with per-task reminder offsets, snooze state persistence after app restart, and safer reminder grace handling for overdue tasks.
- Added native notification actions for Todo reminders, including completing a task directly from the notification and choosing snooze options from the reminder surface.
- Refined recurring Todo behavior so completed recurrence history can be folded under the active recurring task instead of filling the main list with repeated completed rows.
- Improved Todo and Quick Capture multi-select workflows, including rectangle selection from blank list space, formatted copy, drag-out text packages, and Escape-to-clear behavior.
- Improved Quick Capture tab switching responsiveness by delaying heavier list refresh work, reducing UI-thread churn, stabilizing empty-state layout, and using a softer content transition.
- Updated Quick Capture clipboard defaults so automatic clipboard capture starts disabled by default, and disabling Quick Capture also disables automatic clipboard and image capture.
- Expanded automated coverage for Todo reminders, recurring tasks, Quick Capture clipboard settings, multi-select behavior, and settings defaults.

### 中文

- 优化待办提醒可靠性：支持每条任务独立提醒偏移，应用重启后可以恢复稍后提醒状态，并改进逾期待办的提醒宽限逻辑。
- 系统通知增加待办操作能力，可直接在通知中标记完成，也可以从提醒界面选择稍后提醒。
- 优化重复待办体验：完成后的重复历史可以折叠在当前重复任务下方，避免主列表被大量已完成记录撑满。
- 补齐待办和随记的多选流程，包括从空白区域框选、格式化复制、拖拽导出文本，以及按 Esc 取消选择。
- 优化随记 Tab 切换性能：延迟较重的列表刷新，减少 UI 线程压力，稳定空状态布局，并使用更自然的内容过渡动画。
- 调整随记剪贴板默认策略：自动复制默认关闭，关闭随记功能时会联动关闭自动复制和图片复制。
- 扩展自动化测试，覆盖待办提醒、重复任务、随记剪贴板设置、多选行为和设置默认值。

## 1.2.5 - 2026-07-08

### English

- Improved the Todo widget with due times that keep hour/minute/second precision, native Windows reminder notifications, overdue suffix labels, completed-item sorting, click-to-copy, multi-select copying, and formatted clipboard output.
- Added Todo and Quick Capture drag/drop conversion so text can be moved between the two feature widgets more naturally.
- Added configurable Todo and Quick Capture tab styles, allowing each widget to use either the indicator-style tab bar or the segmented-button style.
- Added configurable top-right widget hover actions under Appearance -> Window appearance details. Users can choose 1 to 3 actions from lock position, lock size, add, more, and delete.
- Refined widget action icons with Fluent icon shapes, better lock-state icons, compact-title sizing, and clearer rendering. Resetting title styles now clears per-widget overrides so widgets follow the global title style again.
- Improved Music widget details, including a horizontal system-volume flyout, light-theme styling fixes, click-away closing, wider slider behavior, and album-ambience corner alignment with the widget corner setting.
- Added an optional file path tooltip switch under File widgets -> File display.
- Improved Direct and Microsoft Store update-channel behavior and wording, including Store-aware manual checks and clearer Direct fallback guidance.
- Expanded tests for Todo reminders, clipboard formatting, settings defaults, update behavior, and title-style reset behavior.

### 中文

- 优化待办格子：截止时间保留时分秒精度，支持 Windows 原生提醒通知、逾期标识、已完成排序、单击复制、多选复制，以及更适合粘贴到聊天和 Markdown 的复制格式。
- 支持待办和随记之间拖拽转换文本，随记文本可以拖到待办生成任务，待办也可以拖到随记保存为记录。
- 待办和随记新增可配置的顶部切换样式，可以分别选择指示条样式或分段按钮样式。
- 在「外观 -> 窗口外观细节」新增右上角悬浮按钮内容配置，可从锁定位置、锁定尺寸、新增、更多、删除中选择 1 到 3 个操作。
- 继续优化格子操作图标：替换为 Fluent 图标形态，锁定状态有独立图标，紧凑标题下图标更小更清晰；重置标题样式时会清除单个格子的覆盖值，让格子重新跟随全局标题样式。
- 优化音乐格子细节：系统音量浮窗改为横向，补齐浅色模式样式，支持点击空白区域关闭，滑杆更宽，封面氛围背景圆角会跟随格子圆角设置。
- 在「文件格子 -> 文件显示」中新增文件路径提示开关，可关闭鼠标移入文件时的完整路径提示。
- 优化 Direct 和 Microsoft Store 两个更新渠道的文案与行为，商店版使用商店更新语义，Direct 版保留更清楚的备用下载引导。
- 扩展自动化测试，覆盖待办提醒、复制格式、设置默认值、更新逻辑和标题样式重置行为。

## 1.2.4 - 2026-07-06

### English

- Fixed the in-app update installation handoff after an update has been downloaded.
- Runs `DeskBox.Updater.exe` from a detached local update-helper directory before starting the installer, so the installer can safely overwrite the DeskBox install directory.
- Updated installer packaging so old versions can update without the running updater locking `DeskBox.Updater.*`.

### 中文

- 修复应用内更新下载完成后，点击安装、确认弹窗后 DeskBox 退出但安装器没有继续执行的问题。
- 安装更新前会先把 `DeskBox.Updater.exe` 复制到本地更新缓存目录，再从缓存目录启动，避免更新助手锁住 DeskBox 安装目录。
- 调整安装包规则，旧版本通过应用内更新安装新版时，不再覆盖正在运行的 `DeskBox.Updater.*` 文件。

## 1.2.3 - 2026-07-06

### English

- Added a configurable desktop widget layer mode under Settings -> General. Users can keep the existing Dynamic behavior or switch to Desktop pinned mode.
- Improved Desktop pinned behavior so visible widgets are reattached to the desktop layer after Show Desktop / Win+D and display-topology refreshes.
- Updated Settings navigation icons to Fluent color icons and refined several Settings layouts for more consistent spacing and card hierarchy.
- Removed redundant ToggleSwitch on/off text while preserving the native WinUI switch visual style.
- Removed extra decorative icons from the widget title icon setting and update-status rows.

### 中文

- 在「设置 -> 常规」新增桌面格子层级模式，用户可以保留现有动态层级，也可以切换到桌面固定层。
- 优化桌面固定层行为，让已显示的格子在“显示桌面”/ Win+D 和显示环境刷新后继续回到桌面层。
- 设置左侧导航图标换成 Fluent 彩色图标，并继续调整设置页卡片间距和层级。
- 删除 ToggleSwitch 多余的开关文字，同时保留原生 WinUI 开关样式。
- 删除“格子标题图标”和“更新状态”行里多余的装饰图标。

## 1.2.2 - 2026-07-06

### English

- Upgraded the Direct/Inno build baseline to .NET 10 and Windows App SDK 2.2.
- Updated installer runtime dependency detection to .NET 10 Runtime x64 and Windows App Runtime 2.2 x64.

### 中文

- 将 Direct/Inno 版本的底层构建基线升级到 .NET 10 和 Windows App SDK 2.2。
- 安装器运行时依赖检测升级为 .NET 10 Runtime x64 和 Windows App Runtime 2.2 x64。

## 1.2.1 - 2026-07-05

### English

- Improved monitor-aware widget positioning for display topology changes, DPI changes, external display plug/unplug, and 1080p-to-4K display swaps. Visible widgets now restore against the current monitor work area, while hidden widgets are rechecked before being shown.
- Added configurable desktop widget title icons with color, filled mono, line mono, hidden, and localized text-label modes. Color icons are now the default for both new installs and restored default preferences.
- Added title-style selection to the file widget blank-area context menu, matching the existing title-bar menu behavior.
- Refined Settings organization by moving the widget title icon preference under Appearance -> Window appearance details.
- Aligned new-user defaults, reset defaults, and invalid-value fallbacks for animation and title-icon preferences. The default widget animation is now consistently `SlideFade`.
- Moved Quick Capture default-view normalization into the Quick Capture settings normalization path.
- Expanded automated coverage for settings defaults, widget title icon defaults, Quick Capture default-view normalization, and monitor-aware widget positioning.

### 中文

- 优化多屏和 DPI 场景下的格子定位：显示器拓扑变化、缩放变化、外接屏插拔、1080p 更换 4K 显示器时，格子会基于当前屏幕工作区重新恢复；隐藏格子在重新显示前也会重新校验位置。
- 新增桌面格子标题图标配置，支持彩色、面性单色、线性单色、隐藏和多语言文字标签模式。新安装和恢复默认设置都默认使用彩色图标。
- 文件格子空白区域右键菜单新增标题样式选择，和标题栏菜单使用同一套行为。
- 设置页继续整理：将格子标题图标偏好收进「外观 -> 窗口外观细节」。
- 对齐新用户默认值、恢复默认值和无效值兜底逻辑：动效和标题图标默认值保持一致，默认格子动效统一为 `SlideFade`。
- 将随记默认视图归一化逻辑挪回随记设置归一化路径，避免后续维护混淆。
- 扩展自动化测试覆盖：设置默认值、格子标题图标默认值、随记默认视图归一化，以及多屏感知的格子定位。

## 1.2.0 - 2026-07-02

### English

- Changed the project license from MIT to GPL-3.0-only for future source code and releases. Previously published MIT-licensed DeskBox versions remain under the MIT License.
- Completed the first large widget architecture refactor after 1.1.10: widgets now share a `WidgetShell`, content host, content factory, registry, session manager, window factory, and diagnostic path instead of keeping each widget type as a separate window implementation.
- Introduced the feature-widget foundation used by Todo, Quick Capture, Music, and future content widgets, including content providers, persisted widget kinds, lifecycle handling, positioning, z-order/session behavior, and settings integration.
- Added the Todo widget as a first-class desktop widget with local storage, task completion, filtering, inline editing, full-screen editing, custom due times, and coverage for store/view-model/content-adapter behavior.
- Added the Music widget with Windows media session integration, playback controls, playback mode switching, system volume control, responsive waveform styles, compact-card layout, long-title marquee behavior, and optional album-color ambience.
- Reworked Quick Capture on top of the newer content/widget infrastructure, with more consistent input and editing surfaces, safer recent-content refresh behavior, cached thumbnails for recent image previews, and reduced duplicate preview loading.
- Unified widget chrome and editing details across file and feature widgets: title bar metrics, title styles, inline editors, full-screen editor surfaces, hover/pressed states, empty states, tooltips, action buttons, segmented controls, and light/dark icon behavior.
- Reorganized Settings around the new architecture: feature-widget controls, appearance groups, file-widget display options, interaction/global hotkey controls, music rhythm options, Quick Capture preferences, and clearer localized labels.
- Improved managed-storage and widget lifecycle maintenance, including safer cleanup/restore paths, default managed storage handling, session persistence, and diagnostics around widget windows.
- Expanded automated coverage for the refactor with tests for content factories, widget registry/session/positioning, content window factory, Todo storage/view models, chrome mode resolution, feature-widget settings, storage cleanup, and Quick Capture thumbnail behavior.
- Updated release metadata, installer versioning, documentation, and dependency notes for the 1.2.0 build. The installer continues to check for .NET 8 Runtime x64 and Windows App Runtime 2.1.3 x64.

### 中文

- 项目授权协议从 MIT 调整为 GPL-3.0-only，适用于后续源码和版本；此前已经按 MIT 发布的 DeskBox 旧版本仍保持 MIT 授权。
- 完成 1.1.10 之后第一轮大规模格子架构重构：文件格子和功能格子开始共享 `WidgetShell`、内容宿主、内容工厂、注册表、会话管理、窗口工厂和诊断路径，不再让每类格子都维护一套孤立窗口实现。
- 建立功能格子基础设施，用于承载待办、随记、音乐以及后续内容格子：包括内容 Provider、格子类型持久化、生命周期处理、位置管理、层级/会话行为和设置页集成。
- 新增待办格子作为一等桌面格子：支持本地存储、完成状态、筛选、行内编辑、全屏编辑、自定义结束时间，并补充存储、ViewModel 和内容适配层测试。
- 新增音乐格子：接入 Windows 媒体会话，支持播放控制、播放模式切换、系统音量控制、自适应频谱、紧凑卡片布局、长歌名循环滚动和可选封面氛围取色。
- 将随记迁移到新的内容/格子基础上，统一输入和编辑体验，优化最近内容刷新，给最近图片生成缩略图缓存，并减少重复预览加载。
- 统一文件格子和功能格子的外壳与编辑细节：标题栏尺寸、标题样式、行内编辑、全屏编辑层、悬停/按下状态、空状态、tooltip、操作按钮、分段控件以及浅色/深色图标行为。
- 按新架构重新整理设置页：功能格子开关、外观分组、文件格子显示、交互/全局快捷键、音乐频谱、随记偏好和本地化标签都做了重新归类和清理。
- 强化收纳目录与格子生命周期维护：包括更安全的清理/恢复路径、默认收纳路径处理、格子会话持久化，以及窗口诊断能力。
- 扩展自动化测试覆盖：新增内容工厂、格子注册/会话/定位、内容窗口工厂、待办存储和 ViewModel、标题栏模式解析、功能格子设置、收纳清理和随记缩略图相关测试。
- 更新 1.2.0 发布元数据、安装器版本、文档和依赖说明。安装器继续检测 .NET 8 Runtime x64 和 Windows App Runtime 2.1.3 x64，缺少时可引导安装。

## 1.1.10 - 2026-06-29

### English

- Fixed Quick Capture recent clipboard monitoring after restart: clipboard event listening now initializes on the UI thread and `Refresh()` safely marshals back to the UI dispatcher when needed.
- Fixed Quick Capture list scrolling when recent content grows beyond the widget height by constraining the list area to the remaining widget space.
- Added the phase-1 widget architecture refactoring plan to document the next stable refactor path before starting the architecture work.

### 中文

- 修复随记最近复制内容在重启后偶发不自动记录的问题：剪贴板事件监听现在在 UI 线程初始化，`Refresh()` 在需要时会安全切回 UI 调度线程。
- 修复随记最近内容过多时列表无法上下滚动的问题：列表区域现在会被限制在格子剩余空间内，内部滚动可以正常工作。
- 新增第一阶段格子架构重构路线文档，作为后续正式重构前的稳定基线。

## 1.1.9 - 2026-06-29

### English

- Fixed clipboard monitoring not persisting after restart: `QuickCaptureEnabled` now defaults to `true`.
- Fixed widget z-order: widgets now follow natural Windows z-order instead of being pushed to bottom. Added 2s safety auto-restore timer.
- Fixed QuickCapture z-order consistency with WidgetWindow: both now use `ClearTopMostOnly`, `BringAllVisibleWidgetsToFront`, and 300ms deactivation guard.
- Improved QuickCapture UI: Sticky Notes style input, search moved to tab bar, expand button for full-screen editing, input only visible on Records tab.
- Fixed toggle switch text localization: deferred to `SettingsRoot.Loaded` for proper control resolution.
- Fixed tray menu font: explicit `FontFamily` fallback when `DefaultMenuFlyoutItemStyle` not found.
- Fixed widget animation: removed scale effect from SlideFade and ScaleSlide effects for pure slide-in.
- Fixed global hotkey (F7) not working after packaged install.
- Fixed delete widget crash: added `_isClosing` guard to `ApplyBackdropPreference`.
- Fixed hotkey toggle: `ShouldHideWidgetsForTrayToggle` now hides when widgets are visible.

### 中文

- 修复剪贴板监控重启后不生效：`QuickCaptureEnabled` 默认值改为 `true`。
- 修复格子 z-order：格子现在跟随 Windows 自然层级，不再被推到底层。新增 2 秒安全自动恢复定时器。
- 修复随记 z-order 与文件格子的一致性：两者都使用 `ClearTopMostOnly`、`BringAllVisibleWidgetsToFront` 和 300ms 失焦守卫。
- 优化随记 UI：便签风格输入框，搜索移到 Tab 栏，展开按钮全屏编辑，输入框仅在记录 Tab 显示。
- 修复开关文字本地化：延迟到 `SettingsRoot.Loaded` 后设置，确保控件已渲染。
- 修复托盘菜单字体：当 `DefaultMenuFlyoutItemStyle` 找不到时，显式设置 `FontFamily` 兜底。
- 修复格子动画：移除 SlideFade 和 ScaleSlide 效果的缩放，纯滑入。
- 修复全局快捷键（F7）打包后不工作。
- 修复删除格子崩溃：`ApplyBackdropPreference` 加 `_isClosing` 守卫。
- 修复快捷键切换：`ShouldHideWidgetsForTrayToggle` 在格子可见时返回隐藏。

## 1.1.8 - 2026-06-29

### English

- Fixed app not launching and tray menu losing WinUI styling on other computers: caused by `EnableMsixTooling` being disabled. Restored to `true` for proper WinUI resource resolution.
- Fixed global hotkey (F7) not working: `OnLaunched` was called multiple times, creating a new `GlobalHotkeyService` that overwrote the already-attached instance. Now reuses existing instance and adds late-attach fallback.
- Fixed toggle switch style consistency: all toggles now use `SettingToggleSwitchStyle`.
- Fixed settings window staying on top when opened from tray right-click.

### 中文

- 修复其他电脑上应用无法启动、托盘菜单丢失样式的问题：`EnableMsixTooling` 被关闭导致 WinUI 资源解析失败，恢复为 `true`。
- 修复全局快捷键（F7）不工作：`OnLaunched` 被多次调用，新创建的 `GlobalHotkeyService` 覆盖了已 attach 的实例。现在复用已有实例并添加延迟 attach 兜底。
- 修复开关样式一致性：所有开关统一使用 `SettingToggleSwitchStyle`。
- 修复从托盘右键打开设置页面后一直置顶的问题。

## 1.1.6 - 2026-06-29

### English

- Fixed settings window staying on top when opened from tray right-click menu. Removed always-on-top logic and let Windows handle z-order naturally.
- Improved widget z-order reliability: reduced safety auto-restore timer from 5s to 2s.

### 中文

- 修复从托盘右键打开设置页面后，设置页面一直置顶挡住其他窗口的问题。移除强制置顶逻辑，让 Windows 自然处理窗口层级。
- 优化格子 z-order 可靠性：安全自动恢复定时器从 5 秒缩短到 2 秒。

## 1.1.5 - 2026-06-29

### English

- Fixed clipboard monitoring not persisting after restart: changed QuickCaptureEnabled default to true so clipboard monitoring starts automatically on first install.
- Fixed widget z-order issue where widgets could get stuck on top after interaction: added 5-second safety timer that auto-restores widgets to desktop layer if they remain topmost without user interaction.
- Improved toggle switch style consistency across all settings: removed visual padding and aligned all toggles to the right edge.
- Simplified corner radius options: removed "System default" option, keeping only Small radius, Round, and Square corners. Default remains Small radius.

### 中文

- 修复剪贴板监控重启后不生效的问题：将 QuickCaptureEnabled 默认值改为 true，首次安装后自动启用剪贴板监控。
- 修复格子交互后可能卡在顶部的 z-order 问题：新增 5 秒安全定时器，如果格子在无用户交互的情况下保持顶部状态，自动恢复到桌面层。
- 统一设置界面所有开关样式：移除视觉内边距，所有开关右对齐。
- 精简圆角选项：移除"系统默认"选项，保留小圆角、圆角、直角三个选项。默认值仍为小圆角。

## 1.1.4 - 2026-06-28

### English

- Fixed widget z-order issue where widgets would stay above fullscreen browser after batch raise. Widgets now properly hide behind other windows when clicking outside.
- Optimized startup initialization: theme refresh and clipboard service now initialize in parallel, reducing launch time by 2-3 seconds.
- Added error handling to critical async event handlers (file drop, drag completion) to prevent unhandled exceptions from crashing the app.
- Added `SafeFireAndForget` helper method for safe async execution in event handlers.

### 中文

- 修复批量唤起格子后点击外部窗口时，部分格子仍留在浏览器上方的层级问题。
- 优化启动初始化：主题刷新和剪贴板服务并行初始化，启动速度提升 2-3 秒。
- 为关键异步事件处理器（文件拖放、拖拽完成）添加错误处理，防止未处理异常导致崩溃。
- 新增 `SafeFireAndForget` 辅助方法，用于事件处理器中的安全异步执行。

## 1.1.3 - 2026-06-27

### English

- Optimized widget animation performance: replaced per-frame Win32 P/Invoke opacity calls with GPU-accelerated Visual.Opacity, cached Composition Visual, and enabled Windows-native cubic bezier easing curves.
- Simplified animation settings: removed redundant direction-specific effects, added a single "Slide direction" dropdown and "Easing intensity" control with None/Light/Standard/Strong options. Direction dropdown is disabled for effects that have no slide component.
- Fixed animation effect inconsistency between file widgets and Quick Capture widgets: both now support the same set of effects with identical parameters.
- Added image thumbnail previews for image files in widgets instead of generic file type icons.
- Fixed single-click file open not working when "Double-click to open" is disabled.
- Fixed right-click triggering single-click open instead of showing the context menu.
- Fixed widget click events being consumed by box selection logic, preventing ItemClick from firing.
- Removed "Focus clicked widget only" setting due to unreliable z-order behavior across different widget types. All widgets now always show and hide together.
- Improved default settings: animation effect defaults to Fade, speed defaults to Standard.

### 中文

- 优化格子动画性能：将每帧的 Win32 P/Invoke 透明度调用替换为 GPU 加速的 Visual.Opacity，缓存 Composition Visual，启用 Windows 原生贝塞尔缓动曲线。
- 精简动画设置：移除重复的方向特定效果，新增统一的"滑动方向"下拉框和"缓动强度"控制（无/轻微/标准/强烈）。方向下拉框在无滑动成分的效果下自动禁用。
- 修复文件格子和随记格子动画效果不一致的问题，两种格子现在支持完全相同的效果和参数。
- 新增图片文件缩略图预览，替代原来的通用文件类型图标。
- 修复关闭"双击打开"后单击无法打开文件的问题。
- 修复右键点击文件时误触发单击打开而非弹出菜单的问题。
- 修复格子框选逻辑吞掉 ItemClick 事件导致点击失效的问题。
- 移除"唤起后仅保留点击的格子"设置，因不同格子类型间 z-order 行为不一致。所有格子现在统一显示和隐藏。
- 优化默认设置：动画效果默认为淡入淡出，速度默认为标准。

## 1.1.2 - 2026-06-26

### English

- Optimized Quick Capture tab switching performance: added equality guards to item view model updates, replaced O(n²) collection diffing with dictionary-based O(n) lookup, and cached tab/item action button brushes to eliminate per-switch allocations.
- Added a new setting "Focus clicked widget only" for batch widget raise behavior. When enabled, clicking one widget hides all others; when disabled (default), all widgets stay visible together.
- Fixed Z-order inconsistency during batch raise from tray: widgets no longer fall behind fullscreen applications when clicking one widget, and the previously-clicked widget no longer stays on top unexpectedly.
- Unified Z-order behavior between file widgets and Quick Capture widgets to prevent asymmetric deactivation handling.

### 中文

- 优化随记格子 Tab 切换性能：为 item ViewModel 更新添加等值守卫，将 O(n²) 的集合同步替换为基于字典的 O(n) 查找，并缓存 Tab 和操作按钮的 Brush 以消除每次切换的对象分配。
- 新增"唤起后仅保留点击的格子"设置。开启后点击一个格子，其他格子自动隐藏；关闭时（默认）所有格子保持可见。
- 修复批量唤起格子时的层级不一致问题：点击格子时其他格子不再跑到全屏应用后面，之前点过的格子也不会意外留在前台。
- 统一文件格子和随记格子的层级处理逻辑，避免两者行为不一致。

## 1.1.1 - 2026-06-26

### English

- Fixed internal dragging for shortcut files (`.lnk`) in managed widgets. DeskBox now keeps its own path-based drag metadata even when Windows cannot convert a shortcut into a `StorageItem`.

### 中文

- 修复收纳格子内快捷方式（`.lnk`）无法长按拖动的问题。即使 Windows 无法把快捷方式转换为 `StorageItem`，DeskBox 也会使用自身的路径数据继续完成格子内拖拽。

## 1.1.0 - 2026-06-26

### English

- Added drag-and-drop diagnostics in Settings with one-click repair for DeskBox compatibility flags, startup entries, and shortcuts. If Windows 10/11 cannot drag files into widgets, run this repair first.
- Improved Explorer drag/drop compatibility for managed and mapped widgets, including native shell message allowance, legacy shell format fallback, and more useful drop diagnostics.
- Fixed widget sorting stability with natural name ordering, deterministic tie-breakers, and correct insertion when new files are added while a sort mode is active.
- Improved Quick Capture text editing: saved text now opens the inline editor on double-click, while the context menu can edit text in Notepad and sync changes back.
- Changed the default tray icon style to colorful for new installs and restored defaults.
- Improved first-run onboarding so it is marked complete after the first install launch and no longer reappears just because widgets are empty.
- Improved installer and uninstall behavior: current-user install remains the default, the install folder can be changed, startup can be selected during setup, and uninstall can optionally keep or remove local DeskBox app data.

### 中文

- 新增设置内的拖拽异常诊断和一键修复，可清理 DeskBox 的兼容性标记、启动项和快捷方式。如果 Win10/Win11 遇到文件拖不进格子的问题，请先运行此修复。
- 优化资源管理器拖拽兼容，收纳格子和映射格子支持更多原生 shell 拖拽消息和旧格式兜底，并输出更完整的拖拽诊断日志。
- 修复格子内排序稳定性，使用更接近 Windows 的自然名称排序，补充稳定兜底，并确保新加入文件按当前排序方式插入。
- 优化随记文本编辑：已保存文本双击进入随记内编辑；右键可选择“在记事本中编辑”，保存关闭后会同步回随记。
- 新安装和恢复默认设置时，托盘图标默认改为彩色。
- 优化新用户引导，首次安装启动后即标记为已完成，不会因为格子为空而每次启动重复弹出；仍可在设置中手动打开。
- 优化安装和卸载体验：继续默认按当前用户安装，支持选择安装目录，安装时可选择开机自启，卸载时可选择保留或删除本地 DeskBox 应用数据。

## 1.0.9 - 2026-06-25

### English

- Reworked Settings into a cleaner Windows-style structure with fewer top-level categories, native ComboBox/NumberBox controls, toggle on/off labels, drill-in rows, and a clearer Quick Capture settings entry.
- Added widget item sorting by name, size, item type, and date modified, with per-widget persistence and repeat-click ascending/descending behavior.
- Improved widget menus by separating title-bar widget management from content-area file actions, including view switching, sorting, paste, refresh, and mapped-folder actions.
- Improved Quick Capture tabs, title buttons, hover actions, copy feedback, and shared show/restore behavior with regular widgets.
- Improved drag/drop compatibility, empty-widget drop handling, managed-vs-mapped drag captions, z-order restoration, icon hydration retries, and Chinese IME support during file/folder rename.
- Changed the installer to current-user installation by default and added automatic migration from older Program Files administrator installs to reduce Explorer drag/drop permission conflicts.
- Added clearer guidance for Explorer drag/drop failures: DeskBox should not be run as administrator, because Windows can block file drops from non-elevated Explorer windows into elevated DeskBox windows.
- Refined first-run onboarding with shorter Windows-style copy and simpler setup choices.

### 中文

- 重构设置页面结构，减少顶层分类，并统一使用原生 ComboBox、NumberBox、带“开 / 关”文字的开关、钻入式设置项和更清晰的随记设置入口。
- 新增格子内排序方式：名称、大小、项目类型、修改日期，并支持按格子保存排序状态和重复点击切换升序 / 降序。
- 优化格子菜单，将标题栏的格子管理操作和内容区的文件操作拆分得更清晰，包括视图切换、排序、粘贴、刷新和映射文件夹操作。
- 优化随记 Tab、标题栏按钮、悬浮按钮、复制反馈，以及与普通格子一致的显示 / 恢复层级行为。
- 增强拖拽兼容、空格子拖放、收纳 / 映射拖拽提示、层级恢复、图标加载重试和文件 / 文件夹重命名时的中文输入法支持。
- 补充拖拽异常排查说明：DeskBox 日常使用不应以管理员权限运行，否则 Windows 可能会阻止普通权限资源管理器向 DeskBox 拖入文件。
- 精简新用户引导文案和设置选项，更贴近 Windows 风格。

## 1.0.8 - 2026-06-24

### English

- Improved Windows 11 23H2 drag/drop compatibility by launching DeskBox after install as the original user instead of inheriting the installer elevation level.
- Improved Explorer drag/drop handling for file widgets by accepting link-style requested operations when the widget can safely resolve them into the configured managed action.
- Improved drag hover captions so managed storage widgets show "managed widget" and mapped-folder widgets show "mapped folder" as distinct targets.
- Improved Quick Capture copy feedback by replacing per-row copy bubbles with a stable bottom-centered toast.
- Improved Quick Capture clipboard writes with short automatic retries when Windows temporarily locks the clipboard, reducing first-click copy failures.
- Tightened Quick Capture title button sizing and hover action styling so More, Delete, and item actions match the regular widget controls more closely.
- Fixed Quick Capture click-to-copy feedback, copy failure messaging, and several post-1.0.7 polish issues around mapped widgets and drag prompts.

### 中文

- 优化 Windows 11 23H2 拖拽兼容性，安装完成后启动 DeskBox 时不再继承安装器管理员层级，而是回到原始用户权限。
- 优化资源管理器拖拽处理，文件格子可兼容部分 link-style 拖拽操作，并按设置中的收纳动作安全处理。
- 优化拖拽悬浮提示，收纳格子显示“收纳组件”，映射文件夹显示“映射文件夹”，目标更清楚。
- 优化随记复制反馈，移除每行内部气泡，统一改为底部居中的稳定 toast。
- 优化随记剪贴板写入，在 Windows 剪贴板被短暂占用时自动短间隔重试，减少第一次单击复制失败。
- 调整随记右上角按钮和记录悬浮按钮尺寸/样式，让更多、删除和记录操作更接近普通格子控件。
- 修复 1.0.7 后发现的随记单击复制反馈、复制失败提示、映射格子拖拽提示等细节问题。

## 1.0.7 - 2026-06-23

### English

- Improved tray and global-hotkey behavior so file widgets and Quick Capture are raised, hidden, and restored as one group.
- Added a light WidgetManager restore path that keeps DeskBox widgets together after menu interactions and restores the group only after the user moves back to another app.
- Improved full-screen app behavior: F7 can raise widgets again when they are visible but covered, and a keyboard-hook fallback prevents apps such as Axure from consuming the configured hotkey first.
- Improved widget show/hide animation with linear timing, shorter default duration, and group-aware off-screen slide distances so adjacent widgets move out consistently.
- Improved Quick Capture layout, hover actions, tab switching, copy/open behavior, image previews, and inline editing for long text.
- Added system-open behavior for Quick Capture items: single click copies with feedback, double click opens text, links, or images in the user's default app.
- Added orphan managed-storage folder management so removed widget folders can be restored, opened, moved back to Desktop, or deleted from Settings.
- Improved managed and mapped widget safety with duplicate-name guards, folder recovery handling, mapped-folder rename sync, icon refresh stability, and file-name display fixes.
- Improved performance and responsiveness around directory refresh, clipboard capture, tab switching, list rendering, and temporary topmost confirmation.

### 中文

- 优化托盘和全局快捷键行为，让文件格子和随记按同一组逻辑统一置顶、隐藏和恢复。
- 新增轻量级 WidgetManager 层级恢复入口，菜单交互后不再由单个窗口自行置底，而是由管理器统一判断整组层级。
- 优化全屏应用场景：格子可见但被外部应用遮挡时，F7 会重新置顶；同时增加快捷键钩子兜底，避免 Axure 等应用先消费快捷键。
- 优化格子显示/隐藏动画，改为线性节奏、更短默认时长，并按整组相对屏幕位置计算滑出距离，减少遮挡和割裂感。
- 优化随记布局、悬浮按钮、Tab 切换、复制/打开行为、图片预览和长文本内联编辑体验。
- 随记支持单击复制并提示成功，双击按系统默认应用打开文本、链接或图片，不再用内部编辑弹框作为双击入口。
- 新增孤立收纳文件夹管理页，已移除格子留下的收纳目录可在设置中恢复、打开、移回桌面或删除。
- 增强收纳格子和映射格子的稳定性，包括重名保护、异常文件夹恢复、映射文件夹改名同步、图标刷新稳定性和文件名显示修复。
- 优化目录刷新、剪贴板记录、Tab 切换、列表渲染和临时置顶确认等性能与响应细节。

## 1.0.6 - 2026-06-21

### English

- Added Quick Capture as an optional feature widget for local text, link, screenshot, and recent clipboard capture workflows.
- Added Quick Capture Records, Pinned, and Recent views with hover actions, compact search, drag-out support, image thumbnails, and save-to-file-widget actions.
- Added upload-friendly storage access: managed storage can be pinned to Quick Access, opened from the tray, and mirrored with folder shortcuts for file pickers.
- Improved drag/drop and clipboard behavior so file drags stay file-first, path copying is explicit, and DeskBox's own clipboard writes are ignored by Recent capture.
- Improved file widgets with custom Explorer icon refresh, filename extension display controls, shortcut-arrow settings placement, and clearer migration progress/result feedback.
- Improved tray/global-hotkey layering so widgets stay temporarily raised until the user clicks another app, and Settings can join the temporary topmost layer when opened during that state.
- Improved Quick Capture polish with scoped-search messaging, target-widget refresh/highlight after saving, compact edit dialogs, tighter tab/action layout, and theme-aligned styling.
- Improved first-run onboarding scaling for high-DPI setups and fixed several small layout, acrylic, and refresh edge cases.

### 中文

- 新增随记功能格子，用于本地保存文本、链接、截图和最近复制内容，功能可在设置中关闭。
- 随记支持记录、固定、最近三个视图，并加入悬停操作、紧凑搜索、拖出内容、图片缩略图和保存到文件格子。
- 增强上传友好入口：收纳路径可固定到快速访问，可从托盘打开，并为文件选择器保留格子文件夹快捷方式。
- 优化拖拽和剪贴板行为：文件拖拽优先保持文件格式，复制路径改为显式操作，并忽略 DeskBox 自己写入剪贴板造成的最近记录污染。
- 优化文件格子：支持资源管理器自定义图标刷新、文件后缀显示控制、快捷方式箭头设置归位，并补充迁移进度和结果反馈。
- 优化托盘和全局快捷键层级：格子临时置顶后，只有点击其他应用才恢复；此状态下打开设置页也会临时置顶。
- 优化随记细节：增加当前视图搜索提示，保存到文件格子后刷新并高亮目标文件，编辑弹窗适配小窗口，tab 和操作按钮布局更紧凑，并跟随 DeskBox 主题色。
- 优化新手引导在高 DPI 缩放下的布局，并修复若干毛玻璃、刷新和界面边界问题。

## 1.0.5 - 2026-06-18

### English

- Rebuilt first-run onboarding with a DeskBox logo intro, a five-step guide, looping right-side feature scenes, and Chinese, English, light-mode, and dark-mode support.
- Added an optional global hotkey that triggers the same show, hide, and temporary-raise flow as the tray left-click action.
- Improved Settings and tray access with managed-storage opening, Quick Access pinning, download-link actions, and maintenance controls.
- Improved storage and mapping workflows, including default storage migration, mapped shortcut sync, orphan managed-folder cleanup, and steadier drag/drop behavior.
- Removed remaining stale blur-toggle plumbing and release animation/window references more promptly after Settings or onboarding closes.

### 中文

- 重构新用户引导：加入前置 DeskBox logo 动效、五步引导、右侧循环演示场景，并适配中文、英文、浅色和深色模式。
- 新增全局快捷键，可在设置中启用，用键盘触发与托盘左键一致的显示、隐藏和临时置顶流程。
- 优化设置和托盘入口，补充打开默认收纳目录、固定到快速访问、下载链接和维护操作。
- 优化文件收纳与映射流程，包括默认收纳路径迁移、映射快捷方式同步、孤立收纳目录清理和拖拽稳定性。
- 清理旧的模糊开关残留，并在设置窗口、新用户引导关闭后更及时释放动画和窗口引用。

## 1.0.4 - 2026-06-16

### English

- Improved tray left-click behavior so raised widgets stay on top while the pointer moves, then return to desktop level only after the user clicks another non-DeskBox window.
- Added follow-up topmost confirmation when raising multiple widgets from the tray so every visible widget is brought forward consistently.
- Improved tray right-click menu positioning by anchoring the WinUI menu from the actual tray icon rectangle and keeping it out of the tray icon hit area.
- Added automatic backdrop refresh retries after widget show, tray reveal, theme, and appearance changes to recover acrylic surfaces that occasionally render as flat gray.
- Reworked Settings into a left-side navigation layout with dedicated General, Appearance, Widget layout, Animation, Storage, Interaction, Maintenance, and About sections.

### 中文

- 优化托盘左键逻辑：格子临时置顶后，移动鼠标不会触发层级恢复，只有点击其他非 DeskBox 窗口才会回到桌面层级。
- 增加多格子托盘置顶后的二次确认，确保可见格子能更稳定地被一起唤起。
- 优化托盘右键菜单定位，菜单会基于真实托盘图标位置弹出，并避开托盘图标点击区域。
- 增加毛玻璃背景自动刷新重试，在显示格子、托盘唤起、主题和外观变化后恢复偶发的灰底问题。
- 重构设置窗口为左侧导航布局，将常规、外观、格子布局、动画、文件与收纳、操作、重置与维护和关于分区展示。

## 1.0.3 - 2026-06-16

### English

- Added configurable widget show/hide animation effects and speed presets in Settings, with Chinese and English labels.
- Reworked tray animation execution to use smoother frame pacing, real window movement for slide effects, and composition-driven opacity/scale transitions.
- Reduced widget animation flicker by avoiding duplicate item transitions during mapped-folder reveal and by restoring the final visual state consistently.
- Improved tray left-click behavior so visible desktop-layer widgets hidden behind other apps are raised temporarily instead of being hidden immediately.
- Improved tray-launched Settings behavior so the Settings window opens temporarily on top and clears topmost state after focus leaves.
- Improved temporary foreground behavior for newly created widgets, widget dragging, and folder picker ownership.
- Added performance logging support and coverage for the performance logger.

### 中文

- 在设置中新增可配置的格子显示、隐藏动画效果和速度预设，并提供中文、英文标签。
- 重构托盘动画执行方式，使用更平滑的帧节奏、真实窗口移动和基于组合层的透明度、缩放过渡。
- 减少映射文件夹唤起时的格子动画闪烁，并更稳定地恢复最终视觉状态。
- 优化托盘左键逻辑：被其他应用遮挡的桌面层级格子会先被临时置顶，而不是立即隐藏。
- 优化托盘打开设置窗口时的临时置顶行为，设置窗口失焦后会清除置顶状态。
- 改进新建格子、拖动格子和文件夹选择器的前台窗口体验。
- 增加性能日志支持，并补充性能日志测试覆盖。

## 1.0.2 - 2026-06-16

### English

- Added Chinese and English localization across widgets, settings, tray menus, onboarding, dialogs, notes, empty states, and status messages.
- Added a language selector in Settings and refreshed localized text dynamically when the user changes languages.
- Reworked onboarding to expose important setup choices directly in the flow, including managed-drop behavior, the default storage path, folder mapping, and startup launch.
- Improved onboarding visuals, right-side step animations, and repeated scene playback so each step better matches the feature being introduced.
- Fixed startup-launch behavior so DeskBox starts silently to the tray after reboot instead of opening Settings.
- Improved tray behavior so right-click "Show all widgets" temporarily raises widgets just like left-clicking the tray icon.
- Improved widget show/hide animation with a unified right-to-left motion, removed per-widget cascade timing, and reduced mapped-widget flicker.
- Improved mapped-folder reveal behavior by suppressing duplicate item transitions during window animation.
- Improved light-mode styling in onboarding and settings, including text contrast, surface colors, and the active-step indicator shape.
- Improved widget selection behavior so selecting an item in one widget clears selections in other widgets.
- Improved drag-selection responsiveness and reduced repeated visual work during rectangle selection.
- Improved shortcut handling so broken `.lnk` files use the native Windows resolve/delete prompt when opened.
- Improved file operations around cut/copy, mapped folders, desktop drag-out refresh, and shell clipboard data.
- Updated README to Chinese by default, added an English README switch, and refreshed release documentation.

### 中文

- 增加中文和英文本地化，覆盖格子、设置、托盘菜单、新用户引导、对话框、提示、空状态和状态消息。
- 在设置中增加语言选择器，切换语言后动态刷新本地化文本。
- 重构新用户引导，在流程中直接暴露拖入处理方式、默认收纳路径、文件夹映射和开机自启等关键设置。
- 优化新用户引导视觉、右侧步骤动效和重复播放，让每一步更贴合对应功能。
- 修复开机自启行为，重启后 DeskBox 会静默启动到托盘，而不是打开设置窗口。
- 优化托盘行为，右键“显示全部格子”会像左键点击托盘图标一样临时置顶格子。
- 优化格子显示、隐藏动画，统一为从右向左的动作，移除每个格子的级联延迟，并减少映射格子闪烁。
- 优化映射文件夹唤起行为，在窗口动画期间抑制重复的项目过渡。
- 优化浅色模式下的新用户引导和设置样式，包括文字对比度、界面颜色和当前步骤指示器形状。
- 优化格子选中行为，在一个格子中选择项目时会清除其他格子的选择。
- 提升框选响应速度，并减少矩形选择过程中的重复视觉工作。
- 优化快捷方式处理，打开损坏的 `.lnk` 文件时使用 Windows 原生解析或删除提示。
- 优化剪切、复制、映射文件夹、拖出到桌面刷新和 Shell 剪贴板相关文件操作。
- 将 README 改为中文默认入口，增加英文 README 切换，并刷新发布文档。

## 1.0.1 - 2026-06-12

### English

- Added a Windows-native onboarding guide, with an entry in Settings for replaying it.
- Improved tray reveal behavior, widget show/hide animations, and temporary foreground behavior.
- Improved default settings, reset-to-defaults, live appearance preview, and display density controls.
- Improved widget file interactions including drag and drop, cut, rename, delete confirmation, and keyboard shortcuts.
- Fixed installer dependency detection for .NET 8 Runtime x64 and Windows App Runtime 2.1.3 x64.
- Improved installer shortcut icons and overwrite-install behavior while preserving user settings and managed files.

### 中文

- 增加 Windows 原生风格的新用户引导，并在设置中提供重新打开入口。
- 优化托盘唤起行为、格子显示隐藏动画和临时前台行为。
- 优化默认设置、恢复默认值、外观实时预览和显示密度控制。
- 优化格子文件交互，包括拖拽、剪切、重命名、删除确认和键盘快捷键。
- 修复安装器对 .NET 8 Runtime x64 和 Windows App Runtime 2.1.3 x64 的依赖检测。
- 优化安装器快捷方式图标和覆盖安装行为，并保留用户设置与收纳文件。

## 1.0.0 - 2026-06-11

### English

- Initial public test release.

### 中文

- 首个公开测试版本。
