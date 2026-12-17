# WinUI 格子设计、视觉审查与模型基准

工坊和 MCP 共用一套清单属性、原生渲染器和视觉审查规则。在工坊中通过 `inspect_capabilities(query="design")` 查询设计规范，MCP 客户端可以调用 `deskbox_get_widget_spec` 并传入 `{"detail":"design"}`，或通过 `deskbox_get_capability_spec` 查询“设计系统”。使用本页功能前请确认桌面宿主和 MCP 来自相同构建。

## 用一套属性统一外观

设计选择放在清单顶层的 `design` 中。未声明时沿用原有宿主样式。声明设计配置不会替换系统材质、窗口设置或用户的无障碍首选项。

| 属性 | 可用值 | 作用 |
| --- | --- | --- |
| density | standard、compact、comfortable | 调整容器默认间距和默认内边距，保留用户的字号 |
| accent | system、violet、emerald、cyan、coral、amber | 强调文字、主操作和使用语义强调色的控件。保留成功、警告和危险色的语义 |
| surface | default、subtle、clear | 默认卡片表面。需要突出某个分组时可另指定 Card.tone |
| corners | system、square、soft | 控件的语义圆角。宿主明确要求直角时优先保留直角 |
| motion | system、reduced | 减少格子内的重排、数字变化、仪表和部分图标动效。系统关闭动画时不会强制开启 |

`spacing`、`padding`、`margin` 接受 none、xs、sm、md、lg、xl，依次为 0、4、8、12、16、24 DIP。显式长度优先于默认密度。保留原有数字和四边厚度写法。布局属性 `gap` 可作为 spacing 的别名。

局部修改可以使用 `patchRoot.design`，未指定的属性保留原值，传入 null 的字段恢复默认值。

文字使用 `style` 表达角色。主数值用 hero，辅助数值用 metric，标题用 title 或 subtitle，字段标签用 bodyStrong，内容用 body，辅助说明用 caption。每组尽量保留一个 `variant: "accent"` 的主要按钮。数值变化、空内容与加载失败都需要可读的文本。

```json
{
  "schemaVersion": 1,
  "id": "custom.focus",
  "name": "专注计划",
  "design": { "density": "compact", "accent": "violet", "surface": "subtle", "corners": "soft", "motion": "reduced" },
  "defaultSize": { "width": 314, "height": 278 },
  "state": { "n": 3 },
  "root": "body",
  "elements": {
    "body": { "type": "Stack", "spacing": "md", "children": ["heading", "group", "done", "reset"] },
    "heading": { "type": "Text", "style": "subtitle", "text": "本周目标" },
    "group": { "type": "Card", "children": ["title", "value", "progress", "hint"] },
    "title": { "type": "Text", "style": "bodyStrong", "text": "已完成的专注任务" },
    "value": { "type": "Text", "style": "hero", "color": "accent", "text": "${state.n} / 8" },
    "progress": { "type": "ProgressBar", "max": 8, "value": "${state.n}", "color": "accent" },
    "hint": { "type": "Text", "style": "caption", "color": "secondary", "text": "每完成一次专注，记一次进度" },
    "done": { "type": "Button", "text": "完成一次", "horizontalAlignment": "stretch", "variant": "accent", "onClick": { "type": "state.increment", "key": "n", "value": 1 } },
    "reset": { "type": "Button", "text": "重置进度", "horizontalAlignment": "stretch", "onClick": { "type": "state.set", "key": "n", "value": 0 } }
  }
}
```

## 视觉复核

可以向 `deskbox_validate_manifest` 传入 `requiredIds` 字符串数组，检查用户要求或自动化依赖的节点是否可达。工坊对明确指定的节点 ID 进行校验。对于新建且没有脚本的格子，如果只有一个明确带类型前缀的对应项，且所有引用都可以安全更新，工坊可以恢复原名。编辑已有格子、含脚本或引用有歧义时不做这种改名。

使用 `deskbox_upsert_widget` 暂存，再将返回的 stageId 用于下列 `deskbox_test_widget` 调用。内置工坊用 `test_widget`，无需 stageId。

```json
{
  "stageId": "<暂存 ID>",
  "reviewMatrix": true,
  "repair": true,
  "steps": [
    { "op": "click", "id": "done" },
    { "op": "assert", "state": "n", "value": 4 },
    { "op": "click", "id": "reset" },
    { "op": "assert", "state": "n", "value": 0 }
  ]
}
```

- `visualReview` 报告文字角色、字号、字重、对比度来源与问题节点。无法读取背景或缺少可测文字时查看 unavailable 或 unmeasured。记录的样本只包含属性，不回传屏幕文本。
- `visualMatrix` 仅在设置 reviewMatrix 后返回。它在相同初始数据上另外检查 280 和 480 DIP 的浅色、深色布局。额外四个视图不执行动作。要验证每个视图的交互，可以分别发起测试。
- 主报告 status 主要反映布局与行为。通过交互断言后仍可能有视觉建议。文字过小、操作区域小于 24 DIP、实色背景下的低对比度会给工坊提供修复反馈。普通文字和大字的内部参考阈值分别为 4.5 和 3。
- 对比度由实际前景与背景画刷合成估算。solid-brush 表示可以取得不透明底色，theme-estimate 表示背景依赖桌面材质，以主题参考色估算。两者都不等同于桌面壁纸上的像素测量。渐变与高对比度主题不作强制判断。
- 对齐、留白、文字层级和多个主操作属于启发式检查。根据用户的设计要求决定是否采纳。repair 会对可处理的具体问题尝试局部修改并重放，只有改进且没有引入新问题时才建议应用。仍需在其他尺寸复核并由用户确认提交。

## 运行模型基准

需要交互式 Windows 桌面、PowerShell 7.2 及以上版本、已经编译的 x64 Debug 程序和测试。普通测试不会发起模型请求。实时运行会消耗指定提供商的额度，当前仅允许 DeskBox 已配置的内置 HTTPS 端点，关闭自动重定向。测试从应用的凭据服务读取配置，不输出密钥。

```powershell
dotnet build tests/DeskBox.Tests/DeskBox.Tests.csproj -p:Platform=x64
./scripts/benchmark-widget-agent.ps1 -Live -Provider deepseek -Repeats 1 -RequestLimit 17 -IncludeDesign
```

基础集覆盖计数与重载、开关与文字联动、双卡响应式布局、局部修复保留数据和行为。IncludeDesign 另测按风格要求创建和只调整外观的编辑。每项通过两条路径生成候选，使用相同的验收条件。

- studio 调用内置 RunStudioTurnAsync，使用真实工坊编排与本地工具，最多两次模型请求。测试进程中没有 WinUI 的部分统一放在生成后进行原生测试。
- mcp 通过本地 MCP 接口获取规范和具体能力，再用同一个模型生成清单。由基准客户端执行暂存、原生检查和断言。这条路径衡量规范辅助下的生成效果，不代表 Codex、Claude Code 等客户端自主选工具的成功率。

测试用独立的数据目录，不提交格子。只发送固定的合成任务和必要的公共规范。基准结果保存在 `.artifacts/widget-benchmark-*`。generation.json 记录生成耗时、模型报告的用量、错误和输出文件。report.json 按任务记录四个视图的行为、布局及视觉结果，summary.json 汇总实际运行数和请求数。达到预算、无可用网络或提供商拒绝时，确认实际覆盖数再比较。

通过要求四个视图均满足断言与布局检查，指定的样式也必须生效。视觉建议、额外请求次数、确定性修复是否改进另外统计。使用同一模型、相同任务和预算重复运行后再评价趋势。小样本不足以预测真实用户成功率。

单独复测某个失败任务时，可使用 `-Live -Provider deepseek -Single edit-studio -RequestLimit 2`。Single 的取值由任务名（read、timer、responsive、repair、style、edit）和路径名（studio、mcp）组成。请将单项复测与原始批次分开记录。

已有结果可以重新通过当前宿主检查，不再发起模型请求。回放保留原始生成阶段的编译结论，仅重测当时可用的候选。

```powershell
./scripts/benchmark-widget-agent.ps1 -Replay ".artifacts/widget-benchmark-<已有结果目录>"
```

## 用日常说法评估创作成功率

较完整的 50 场景版本见[自然语言创作基准](widget-field-benchmark.md)，包括五轮连续修改、独立回放与按失败路径复测。下文的五题套件适合快速检查。

```powershell
./scripts/benchmark-widget-agent.ps1 -Live -Natural -Provider deepseek -RequestLimit 12
```

单题复测可加 `-Single counter-mcp -RequestLimit 1`，对应路径可选 `studio` 或 `mcp`，题目标识可选 `reading`、`focus`、`expenses`、`counter`、`revise`。单题结果单独报告，不替换整轮得分。

五条合成需求覆盖读书打卡、开关、支出记录、计数和修改已有格子。每条分别走内置 Agent 和 MCP。用户输入不含实现步骤、控件名称或编号。MCP 路径由测试程序读取公开规范、按原话查询能力、请求模型返回草稿，再调用真实暂存和预览工具。它没有模拟第三方客户端自主选择工具的过程。两条路径均不提交到桌面。

结果保存在本次运行目录的 `natural.json`。按任务查看 `passed`、`visualClean`、`requests`、耗时与用量，内置路径另记是否追问。交互判定在生成前固定，要求 280 和 480 DIP 的深浅主题共四次原生预览均完成、没有阻塞问题且能提供所需证据。编辑任务检查初始分数、加分与清零，并要求有界面变化。视觉问题独立统计。脚本、外部数据源等超出本组纯本地测试范围时不回放。预算用完后跳过的任务单列。测试进程正常退出只表示评测完成，实际通过数看逐项结果。

为保证与早期结果可比，`-Natural` 沿用原始暂存方式，单独把用户需求送入验收，评估模型产出的第一份可用草稿。需要验证 MCP 附带原话暂存时的自动视觉调整、连续修改保护、主动修改功能和动态文字切换，运行 `./scripts/test-widget-preview-agent.ps1`。这组原生回放不调用模型，不计入真实模型的通过率。

## 脚本交互实测

在同一套 x64 Debug 构建环境下运行 `./scripts/test-widget-interaction-replay.ps1` 可离线检查无效果的脚本、标量事件参数、旧稿兼容、未验证结果与密集按钮布局。人工触发真实模型测试使用以下命令，会消耗本机已配置服务的额度。

```powershell
./scripts/benchmark-widget-agent.ps1 -Live -Interaction -Provider deepseek -RequestLimit 8
```

内置和外部路径使用同一句简短需求。外部路径将模型输出的清单与原始 JavaScript 分块读取，再通过 MCP 在隔离宿主内暂存和回放。不会将实际用户草稿或参考图发送给服务。最终在 280 和 480 DIP 的深浅色布局中分别检测数值输入和可见运算结果。仅复测 MCP 时可加 `-McpOnly` 并将请求上限设为 1 至 3。每次结果分开保存，不将单次复测计入原先的成功率。

## 多步骤真实模型基准

先编译匹配的 x64 Debug 客户端与测试。以下命令使用已配置的内置模型，产生实际请求和费用。仅使用测试生成的清单、固定任务和公开能力说明。脚本会验证独立宿主的数据目录，禁止提交桌面格子。

```powershell
./scripts/benchmark-widget-agent.ps1 -Live -Provider deepseek -Complex -RequestLimit 12
```

工坊路径使用内置编排。MCP 路径由测试客户端读取公开契约并请求模型返回清单。两条路径均实际调用本地 MCP 暂存和原生检查。测试依次创建阅读记录、插入人工编辑、要求模型增加公式和清零操作，然后注入错误和模拟中断，从持久化草稿恢复并请求局部修复。每个模型步骤分别在 280 和 480 DIP、深色和浅色下重放固定动作。

输出目录中的 complex.json 列出每个步骤的请求次数、模型、断言结果、耗时和错误。脚本进程成功仅代表基准运行完毕。检查是否有两条路径各三个已通过步骤。前一步未通过时，同一路径的后续步骤停止。需要复用之前的候选时，可以在相同命令中加 `-ResumeComplex <本地历史基准目录>`。只复用可信的合成测试输出。复用的清单可能作为下一步模型输入。复用步骤仍执行原生验收，标记 reused，不计作新生成。每次运行分别限制请求总数。
