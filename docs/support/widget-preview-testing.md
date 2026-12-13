# 工坊与 MCP 的原生预览测试

适用于 MCP contract 4。通过 `deskbox_get_widget_spec` 核对本地服务与桌面宿主版本。工坊内置工具为 `test_widget`，外部 MCP 使用 `deskbox_test_widget`。两者共用 WinUI 预览、动作分发、诊断和断言逻辑。

参考图布局分析、按区域锁定和性能数据的使用方式见[参考图、创作保护与性能诊断](widget-reference-locks-performance.md)。

[官方模板和自动验收](widget-market-and-acceptance.md)介绍自动推导断言、表格编辑、多个布局方案比较和发布检查。

[可视化编辑与任务计划](widget-visual-editor-and-work-plan.md)介绍编辑副本、调整顺序、查看工坊计划和复验当前修订。

## 使用方式

1. 在工坊写入一份草稿。外部客户端先调用 `deskbox_upsert_widget` 暂存，保存返回的 `stageId`。
2. 在测试中指定尺寸与可选样本。省略 steps 时只检查布局。使用控件的清单 ID 定位，避免依赖翻译后的按钮文案或屏幕坐标。
3. 添加动作和断言，覆盖用户最关心的操作。读取失败步骤、节点、父容器、可见区域和动作轨迹。未测量、被阻止、部分覆盖或只有截图都不足以说明交互通过。
4. 只修改相关节点，重新运行相同的断言，最后用 `deskbox_capture_widget_preview` 查看不同尺寸和主题的静态截图。截图从一份新预览开始，不保留测试步骤产生的临时状态。
5. 外部编辑使用 `baseStageId` 和必要时的 `baseRevision` 继续暂存，保留用户在工坊的修改。检查并确认后才能提交到桌面。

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

## 按原始需求检查交互

调用 `deskbox_test_widget` 时，把用户的原话放在 `request` 中。例如，`{"stageId":"<暂存 ID>","request":"点一下加 5 页，还能清零"}`。测试从草稿定位按钮、读数和状态字段，按用户指定的增量检查点击后的值、显示、重载与清零。即使显式 `steps` 已通过，原始需求仍会在独立预览里验证。原生开关可检查来回切换，可编辑表格可检查新增、纠错和合计。

报告的 `goalReview.checked` 列出已验证的效果，`attempted` 列出安排的检查，`unverified` 标记没有证据的部分。目标不唯一、逻辑依赖真实时间或需要既有用户数据时，不能据此宣称功能已验证。没有找到安全的操作时，单纯渲染成功也不能证明交互正确。

## 测试参数

- 可选的 `revision` 用于防止验证旧草稿。收到冲突时用 `deskbox_get_studio_context` 读取最新内容。每次请求开始时创建独立副本，结束后释放。
- `width` 为 200–1200 DIP，`height` 为 80–1200 DIP，省略时采用清单默认尺寸。主题为 `light` 或 `dark`。预览截图工具有自己的尺寸范围。
- `sampleData` 可以提供 state 和 collections。用样本模拟空结果、加载中、失败、长标题、权限拒绝等界面状态。仅在格子的声明与逻辑使用这些状态时生效。
- `focusId` 仅返回目标、父项和直接子项的节点详情。报告最多列出 96 个节点、24 条问题。检查范围限于当前已渲染的界面，未打开的页签与未实例化的列表项不在其中。
- 最多 24 步，失败即停。总执行时间有 12 秒的取消预算。工坊每个创作回合最多主动调用四次测试。模型最后提交的带断言方案可在候选版本复核时重放。

| op | 参数 | 验证内容 |
| --- | --- | --- |
| click | id | 分发控件 onClick |
| input | id、value | 修改本地输入绑定并执行 onChange |
| submit | id | 提交当前绑定内容给 onSubmit |
| toggle | id、可选布尔 value | 设置或切换开关 |
| select | id、value | 选择已声明的选项 |
| drag | id、from、to | 按集合索引重排允许排序的 List |
| scroll | id、offset | 移动原生滚动区域，纵向偏移单位为 DIP |
| resize | width 或 height | 在当前窗口中重排 |
| advance_time | ms | 推进预览时钟，触发一次 onTick。脚本使用 ctx.env.nowMs，系统时钟不变 |
| reload | 无 | 以当前内存数据重新加载清单，验证状态恢复逻辑 |
| assert | id 加 text、visible、enabled 或 trimmed | 对已渲染节点检查文本和可见状态 |
| assert | state 或 computed 加 value | 核对状态或计算值 |
| assert | collection 加 count，或 collection、index、field、value | 检查记录数量或指定行的字段 |

`visualReview` 对排版、对齐、留白、强调层级与对比度另行检查。配合 `reviewMatrix: true` 可以一次比较深浅色和宽窄预览，详见[设计与视觉审查](widget-design-and-benchmark.md)。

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
