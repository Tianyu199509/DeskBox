# 工坊与 MCP 的原生预览测试

适用于 MCP contract 4。通过 `deskbox_get_widget_spec` 核对本地服务与桌面宿主版本。工坊内置工具为 `test_widget`，外部 MCP 使用 `deskbox_test_widget`。两者共用 WinUI 预览、动作分发、诊断和断言逻辑。

参考图布局分析、按区域锁定和性能数据的使用方式见[参考图、创作保护与性能诊断](widget-reference-locks-performance.md)。

[官方模板和自动验收](widget-market-and-acceptance.md)介绍自动推导断言、表格编辑、多个布局方案比较和发布检查。

[格子工坊的创作、历史记录与自动验证](widget-visual-editor-and-work-plan.md)介绍如何试用预览、点选修改和恢复历史版本。

## 使用方式

1. 在工坊写入一份草稿。外部客户端调用 `deskbox_upsert_widget` 暂存时可用 `request` 传入原始需求，保存返回的 `stageId`。
2. 在测试中指定尺寸与可选样本。省略 `steps`、`request` 和 `autoTest` 时只检查布局。使用控件的清单 ID 定位，避免依赖翻译后的按钮文案或屏幕坐标。
3. 添加动作和断言，覆盖用户最关心的操作。读取失败步骤、节点、父容器、可见区域和动作轨迹。未测量、被阻止、部分覆盖或只有截图都不足以说明交互通过。
4. 只修改相关节点，重新运行相同的断言，最后用 `deskbox_capture_widget_preview` 查看不同尺寸和主题的静态截图。截图从一份新预览开始，不保留测试步骤产生的临时状态。
5. 外部编辑使用 `baseStageId` 和必要时的 `baseRevision` 继续暂存，保留用户在工坊的修改。检查并确认后才能提交到桌面。

### 先预览，再连续修改

新建格子时，如果暂存请求附带 `request`，宿主会尝试在独立 WinUI 预览中比较适用的纯本地布局。带脚本、数据源、明确要求保留外观的草稿不会自动调整。只有通过原始交互、尺寸、主题和修订检查的改善才会写入暂存稿。返回值的 `presentationRefined` 表示是否采用了调整，`presentationReview` 说明采用或保留的原因。检查超时会保留提交的草稿。外部客户端仍应单独验证结果。

用户明确只想改外观时，给出原话及当前 `baseStageId` 或已安装格子的 `widgetId`。若工坊内还有手动修改，先读取上下文并传递最新 `baseRevision`。这一轮应只提交外观字段，例如下面的间距修改。

```json
{
  "baseStageId": "<上一次暂存返回的 ID>",
  "request": "只改间距，保留原来的数据和按钮功能",
  "upsertElements": { "body": { "spacing": "lg" } }
}
```

当返回 `appearanceOnly=true` 时，宿主以原图为基础，按相同的控件 ID 和类型接收外观变化。状态、集合、动态文案、事件、尺寸和脚本沿用原版，固定约束照常生效。不得在该轮附加脚本、翻译或窗口缩放。用新的 `stageId` 复验原始交互。后续明确更改功能时按新需求正常编辑。提交到桌面仍须用户确认，提交请求只使用确认过的暂存批次，不带 `request`。

## 示例

一个阅读计数器的清单如下。容器可用宽度小于 320 DIP 时，标题和操作按钮按声明顺序改为上下排列。宽度恢复时保留原控件和绑定。

```json
{
  "schemaVersion": 1,
  "id": "custom.reader",
  "name": "阅读进度",
  "defaultSize": { "width": 480, "height": 240 },
  "state": { "count": "0" },
  "root": "body",
  "elements": {
    "body": { "type": "Stack", "children": ["band", "summary"] },
    "band": { "type": "Stack", "orientation": "horizontal", "spacing": 10, "collapseBelow": 320, "children": ["caption", "add"] },
    "caption": { "type": "Text", "text": "今日阅读目标 20 页", "width": 196 },
    "add": { "type": "Button", "text": "再读一页", "width": 108,
      "onClick": { "type": "state.increment", "key": "count", "value": "1" } },
    "summary": { "type": "Text", "text": "已读 ${state.count} 页" }
  }
}
```

下面是调用 `deskbox_test_widget` 的 arguments。工坊的 `test_widget` 使用当前工作区，省略 stageId。

```json
{
  "stageId": "<暂存返回的 ID>",
  "width": 480,
  "height": 240,
  "theme": "light",
  "repair": true,
  "steps": [
    { "op": "click", "id": "add" },
    { "op": "assert", "state": "count", "value": 1 },
    { "op": "assert", "id": "summary", "text": "已读 1 页" },
    { "op": "resize", "width": 280 },
    { "op": "assert", "id": "add", "visible": true },
    { "op": "click", "id": "add" },
    { "op": "reload" },
    { "op": "assert", "state": "count", "value": 2 },
    { "op": "resize", "width": 480 },
    { "op": "assert", "id": "summary", "text": "已读 2 页" }
  ]
}
```

可以移除清单里的 `collapseBelow` 再运行，观察窄版裁切和建议修改。断点作用于当前容器的可用宽度。Grid 在窄版采用单列，恢复时还原列宽、行高、跨行与跨列设置。横向 Stack 包括使用 flex 的布局。未声明断点的旧格子沿用原布局。

## 保护连续修改

在当前草稿上追加功能、修改文案或只改外观时，内置 Agent 会从上一修订提取原有的输入绑定、读数、按钮效果和表格操作。外部 MCP 客户端可通过 `deskbox_get_studio_context` 请求当前内容，查看 `priorInteractions`。将当前的 `baseStageId`、必要时的 `baseRevision` 及原始 `request` 交给暂存工具。每次以最近的实际修订为准。明确要求替换或删除既有功能时按用户当轮意图编辑。

对支持的纯本地草稿，宿主先验证旧版能执行的操作，再对新稿回放相同断言。不相干的动作变更或已验证交互的回退会阻止该稿替换原稿。外部调用返回的 `priorBehavior=passed` 与 `priorAssertions` 反映这组检查。仅结构检查、无法测量或超时均不能宣称行为通过。需要手动添加的业务断言仍应通过 `deskbox_test_widget` 单独验证。

`Button` 和 `IconButton` 可通过 `enabled` 设置布尔值或依赖状态的条件表达式。可以在脚本中交替检查按钮启用与禁用，例如在余额不足时禁用兑换按钮，在补足余额后重新启用。

## 脚本事件与结果

`script.run` 调用 `export function press(ctx, event)`。第二个参数是事件对象。按钮写 `"arg":"7"` 时读取 `ctx.event.arg`，写 `"args":{"key":"7"}` 时读取 `ctx.args.key`。输入框的变更值来自 `ctx.event.value`，空字符串也有意义。没有实际输入值和命名参数的标量点击兼容旧稿的 `event.value` 读取方式。需要跨点击保留的状态使用 `ctx.state`。不要把运算过程仅保存在模块级变量里。

`effectVerified` 要求先执行交互，再验证关联的读数、文本、状态或集合等结果。只测量布局、只点击、仅检查可见性或未能验证目标时，不应对用户宣称交互成功。整体需求还需核对 `goalReview`、具体步骤和未验证项。数值键盘依据独立的可见按键标签与动态读数来识别，自动测试输入、运算、输出及可用的清零操作。其他脚本可显式传入 `steps`。对于没有唯一目标或不能安全执行的操作，报告会保留未验证状态。

可以使用 `{"op":"assert","id":"display","visibleNumber":3}` 检查屏幕上唯一的数字，或用 `containsText` 检查文案片段。数值不符的步骤会返回期望数字，以及能解析时的实际数字。修改后重放原有断言。对于密集的操作按钮网格，`refine=true` 会尝试铺满列宽、按可见高度调整行距及按钮高度。只有在多尺寸、多主题和原操作检查通过且指标改善时，才返回建议改动。

## 按原始需求检查交互

调用 `deskbox_test_widget` 时，把用户的原话放在 `request` 中。例如，`{"stageId":"<暂存 ID>","request":"点一下加 5 页，还能清零"}`。测试从草稿定位按钮、读数和状态字段，按用户指定的增量检查点击后的值、显示、重载与清零。即使显式 `steps` 已通过，原始需求仍会在独立预览里验证。原生开关可检查来回切换，可编辑表格可检查新增、纠错和合计。

报告的 `goalReview.checked` 列出已验证的效果，`attempted` 列出安排的检查，`unverified` 标记没有证据的部分。目标不唯一、逻辑依赖真实时间或需要既有用户数据时，不能据此宣称功能已验证。没有找到安全的操作时，单纯渲染成功也不能证明交互正确。

## 测试参数

- 可选的 `revision` 用于防止验证旧草稿。收到冲突时用 `deskbox_get_studio_context` 读取最新内容。每次请求开始时创建独立副本，结束后释放。
- `width` 为 200–1200 DIP，`height` 为 80–1200 DIP，省略时采用清单默认尺寸。主题为 `light` 或 `dark`。预览截图工具有自己的尺寸范围。
- `sampleData` 可以提供 state 和 collections。用样本模拟空结果、加载中、失败、长标题、权限拒绝等界面状态。仅在格子的声明与逻辑使用这些状态时生效。
- `focusId` 仅返回目标、父项和直接子项的节点详情。报告最多列出 96 个节点、24 条问题。检查范围限于当前已渲染的界面，未打开的页签与未实例化的列表项不在其中。
- 最多 24 步，失败即停。总执行时间有 12 秒的取消预算。交互式创作从 8 次模型请求开始，根据控件结构、脚本、数据源、多步操作和修复进展动态调整，最多 18 次。显式设置的请求上限仍会生效。修复循环和请求回退共用预算，未用满时也可以结束。模型可用同一种操作格式在写入和完成时提交 `checks`。候选版本会重放操作，并单独执行宿主能推导的检查。

| op | 参数 | 验证内容 |
| --- | --- | --- |
| click | id | 分发控件 onClick |
| input | id、value | 修改本地输入绑定并执行 onChange |
| submit | id | 提交当前绑定内容给 onSubmit |
| table_edit | id、index、field、value | 修改副本的已有行，index 从 0 开始，列须可编辑 |
| table_add | id、field、value | 向可新增的本地表格添加一行 |
| dismiss | 无 | 返回主页面。先通过真实入口打开弹窗，再检查内部控件 |
| toggle | id、可选布尔 value | 设置或切换开关 |
| select | id、value | 选择已声明的选项 |
| drag | id、from、to | 按集合索引重排允许排序的 List |
| scroll | id、offset | 移动原生滚动区域，纵向偏移单位为 DIP |
| resize | width 或 height | 在当前窗口中重排 |
| advance_time | ms | 推进隔离预览时钟，按脚本的有效周期触发 onTick，保留不足一周期的余量。一个预览最多执行 60 次定时回调，超限时该步不部分执行。系统时钟不变 |
| reload | 无 | 以当前内存数据重新加载清单，验证状态恢复逻辑 |
| assert | id 加 text、visible、enabled 或 trimmed | 对已渲染节点检查文本和可见状态 |
| assert | id 和 `changed: true` | 检查原先隐藏的控件是否出现，或可见文字、可用状态是否相对初始画面改变。能确定预期值时优先用精确断言 |
| assert | state 或 computed 加 value | 核对状态或计算值，字段名直接写在 state 或 computed 中 |
| assert | collection 加 count，或 collection、index、field、value | 检查记录数量或指定行的字段 |

`visualReview` 对排版、对齐、留白、强调层级与对比度另行检查。配合 `reviewMatrix: true` 可以一次比较深浅色和宽窄预览，详见[设计与视觉审查](widget-design-and-benchmark.md)。

## 如何阅读交互结果

`status` 表示这一组步骤的执行结果。`effectVerified` 还要求先操作，再观察到变化，且该组检查执行完整。静态布局、初始就成立的断言或孤立点击都不能证明功能有效。模型预期与实际不符时，`proposedFailure` 保留差异。宿主独立检查和模型方案分别记录，不能用其中一组替代另一组的失败结果。

`authority` 标明操作序列由谁提供。模型提交的断言可用于定位问题，但单独通过不能作为独立验收。宿主在新的隔离副本上根据当前控件和可用动作独立推导另一组操作，`independentCheck` 返回其结果。复核时只使用同一版本的有效证据。模型预期不符可以触发修正，但不会单独抵消真实的编译诊断修复。

工坊用最终清单、脚本、语言包、测试样本和视图核对结果。输入改变后复用操作指令，重新测量。对话中的“已验证部分操作”仅覆盖实际核对过的路径。旧版草稿缺少这些记录时仍可打开，原有数据不会被当作测试样本写回。

`sources` 记录模拟来源或隔离状态。`sampleUpdates` 记录虚拟时间内的模拟采样次数。`verificationNotes` 会提示采样频率限制、未找到的弹窗入口等。没有可推导入口不一定表示弹窗无法打开，需要结合动态脚本复查。胶囊主操作与展开视图分别测试。隔离的脚本预览会在 `suppressedEffects` 中记录未实际发出的独立提醒、消息或提示音。可以继续检查本地状态，但不能据此确认通知送达或音频播放。外部动作一律受预览隔离限制，系统指标的真实采样频率与动画帧率分开计算。

## 在 Windows 上重复验收

在交互式 Windows 桌面编译 x64 Debug 后，从仓库根目录使用 PowerShell 7.2 以上版本运行下列脚本。

```powershell
./scripts/test-widget-preview-agent.ps1
```

脚本先确认 Debug 独立数据根生效，再创建单独的宿主进程。它暂存一份故意超宽的清单，通过 MCP 取得修复建议，重新暂存并检查窄版、宽版、重载和状态隔离。脚本不提交格子，只关闭自己启动的测试实例，报告保存在 `.artifacts/preview-smoke-*`。

## 解读报告

- `passed` 表示已测量、执行了断言，且本次检查未发现问题。`measured` 表示只有测量或操作，没有行为断言。
- `review` 表示存在裁切、重叠、控件中心被覆盖等需判断的问题。故意设计的省略号也可能出现在提示中。
- `partial` 表示部分树未检查或使用了占位控件。`blocked` 表示触及隔离边界。`failed` 表示步骤或脚本失败。`unmeasured` 表示没有取得有效的原生测量结果。
- `nodes` 是最后一步的节点数据，坐标相对内容区。报告保留执行中发现的问题。查看 `steps` 可定位在哪个尺寸和动作之后出现问题。命中检测覆盖控件中心点，无法证明整个区域都可点击。
- `repair: true` 会尝试修复文本换行或父容器断点。只有隔离副本重放后问题减少且没有新增问题、断言通过时才可能返回 `suggestedEdit`。先核对 `repairCheck`，再按需应用并验证。原草稿保持不变。

测试使用原生布局和应用内的语义动作。它不向真实桌面注入鼠标键盘事件，不验证系统输入法、磁盘持久化或服务端写回。外部链接、文件、剪贴板、系统控制、待办写入、网络和其他未许可动作会被阻止。图片、媒体播放器和回收站使用占位控件，需要另外检查这些控件的真实显示。
