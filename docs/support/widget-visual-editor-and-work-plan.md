# 格子工坊的可视化编辑与任务计划

## 可视化编辑

在首页描述需求、选用模板或导入组件包，看到预览后点击“手动编辑”。左侧显示预览，右侧可切换“内容”“添加组件”和“外观”。在“内容”中选择一个控件，即可调整它的属性。

只想让 AI 修改某一处时，点击预览左上角的“点选”。将指针移到目标上，稍停即可查看控件名称。点击后，确认对话框上方的选中内容，再输入修改要求。点击选中内容旁的关闭按钮可取消选择，按 Esc 可退出点选。对于列表中的重复卡片，选中框只标出当前一项。修改共享布局时，同类卡片也会随之改变。

### 在已有格子中添加计数器

1. 进入“手动编辑”，选中要放置计数器的容器。在“添加组件”中依次添加文本和按钮。
2. 选择按钮，在“数据与交互”中新建状态变量 `count`，初始值填 `0`，点击“应用设置”。
3. 选择“点击动作 → 增加或减少”，选 `count`，值为 `1`，应用设置。要递减可填负数。
4. 在“内容”中选中文本，选择“绑定数据 → 状态变量 → count”。按需填写前后缀，应用设置。
5. 点击“试用”，按按钮确认数字递增。退出试用后点击“完成”，再决定是否放到桌面。

### 移动与复制

可以拖动布局树中的行，移动到另一个 Stack、Card、Grid 或 Wrap 容器。复制会创建拥有独立控件 ID 的子树，保留原有状态与集合引用。需要两个独立计数器时，给副本新建变量并重新绑定。删除不会清空桌面存储或自动移除集合声明。根节点、被多个父级共享的节点和固定插槽需要保留原结构。编辑器顶部可以撤销和重做。

### 数据与交互

状态变量支持数字、布尔值和短文本。可以用内置的 clock、calendar、deviceState 字段显示时间、日期和设备信息。列表和表格可以连接本地集合。输入控件与本地状态双向绑定。公式支持 `state.count * 2`、`count(rows)`、`sum(rows,'amount')` 等现有表达式。按钮支持增减、赋值、切换、追加集合记录和触发已声明事件。复杂动作链和条件动作请在工坊中交给 Agent 处理。

[阅读打卡示例清单](widget-builder-reading.json)包含进度卡片、公式、响应式网格、递增和清零动作。

- 在预览或“内容”中选择控件。不同类型显示不同的文字、图标、颜色、按钮样式、尺寸、方向、间距、对齐和折行宽度选项。数据绑定的文字和表达式不会被普通文本框覆盖。对于本地化文字，原有快速属性栏可以编辑当前语言的译文。
- 调整同级控件的顺序时可使用上移、下移，跨容器移动请使用布局树。Grid 交换内容所在的行列位置，保留原控件 ID、绑定及动作。
- 点击“完成”后写入一条本地草稿修订，可使用撤销退回。取消、草稿过期或解析失败时不覆盖原稿。主窗口的保存按钮仍负责写入桌面。
- 直接编辑由用户决定，设计简报中的锁继续限制 Agent 和 MCP 的自动修改。组件的内部节点会定位到源实例，不直接修改运行时展开的内容。

## 设计参数

| 预设 | 排版与图标 | 卡片和强调色 |
| --- | --- | --- |
| 专注 focus | 突出主数字，醒目图标 | 靛蓝、浅色调、柔和圆角 |
| 阅读 reading | 增大正文和注释，减少动画 | 青绿、实色、舒适间距 |
| 数据 data | 加强数字层级，紧凑图标 | 玫红、描边、紧凑间距 |

清单的 `design` 对象支持 `density`、`accent`、`surface`、`corners`、`motion`、`typography`、`icons` 和 `material`。预设写入这些具体值。显式字号和控件指定的卡片色调优先。材质只影响默认卡片表面，窗口背景仍由 DeskBox 控制。动效遵从系统动画开关，高对比度优先。

## 任务计划

从输入框的更多菜单，或“方案与二创 → 任务计划”进入。可粘贴清单、按换行和常见顺序词拆分，也可让内置 Agent 先拟计划，再确认。单份计划最多 8 步，每步最多 600 字。可以从一份阅读记录计划开始。

1. 创建阅读记录格子，显示累计页数，添加按钮 ID 为 add。
2. 点击 add 后增加 5 页并显示目标进度。
3. 保留现有动作，套用专注风格并检查深浅主题。

“保存修改”只保存计划。“执行一步”处理第一个未通过的步骤。“连续执行”使用共用的 8 次模型请求预算，每个失败步骤最多自动重试一次。模型可能在同一步中多次调用工具和服务，预算用尽后暂停。在当前会话中只输入“继续”可推进一个待处理步骤。MCP 模式逐步交给外部客户端，不代替用户确认桌面写入。

通过当前版本的原生检查后才推进任务。每步记录起始和验收修订、尝试次数、断言数以及失败信息。明确要求的控件 ID 也会检查。未生成修改、检查不完整、取消或版本改变时暂停或标记失败。已通过的前缀保持不变，改写计划时从首个变化的步骤重新开始。恢复未完成的草稿后可以先复验手动修复的版本，再决定是否继续生成。

通过表示完成了可执行检查，不保证所有自然语言要求都已实现。没有可安全推导的操作时，可能只有布局检查。网络、权限、用户偏好和复杂流程需单独验收。

## MCP 调用示例

先调用 `deskbox_get_studio_context`，读取当前 `revision`、`locked`、`selectedNode.parent`、`selectedNode.siblingOrder` 和 `workPlan`。计划里有 `verifiedSteps` 和各步的 `status`、`attempts`、`revision`、`assertions` 及 `reason`。只处理尚未通过的当前步骤。

用 `deskbox_test_widget` 对已有暂存稿试改。工坊的 `test_widget` 使用相同编辑请求，不需要 stageId。

```json
{
  "stageId": "当前暂存 ID",
  "width": 348,
  "height": 300,
  "editor": {
    "id": "body",
    "order": ["book", "card", "add"],
    "properties": { "spacing": "md" },
    "preset": "focus"
  },
  "steps": [
    { "op": "click", "id": "add" },
    { "op": "assert", "state": "n", "value": 17 }
  ]
}
```

也可以用 `editor.operations` 在一次试验中提交最多 24 个有序操作。下面假设已有一个 ID 为 body 的 Stack。

```json
{
  "stageId": "当前暂存 ID",
  "editor": {
    "operations": [
      {"op":"add","parent":"body","type":"Card","id":"summary"},
      {"op":"add","parent":"summary","type":"Text","id":"value"},
      {"op":"add","parent":"body","type":"Button","id":"inc","text":"加一"},
      {"op":"state","key":"n","value":0},
      {"op":"formula","key":"twice","expression":"state.n * 2"},
      {"op":"bind","id":"value","kind":"computed","key":"twice"},
      {"op":"action","id":"inc","kind":"state.increment","key":"n","value":1},
      {"op":"move","id":"inc","parent":"summary"}
    ]
  },
  "steps":[{"op":"click","id":"inc"},{"op":"assert","id":"value","text":"2"}]
}
```

`copy` 可接受 `newId`，`remove` 按 ID 删除，`move` 可附带从 0 起算的目标索引。`collection` 声明集合。`collection.append` 可用 `from` 指定状态字段，用 `field` 指定记录列。试验成功后，将返回的 `upsertElements`、`removeElements` 和 `patchRoot` 一起传给重新暂存请求。任何一步失败都不会改写暂存稿。

阅读示例假设当前值为 12，点击增加 5。省略操作步骤时会尝试推导本地检查。`order` 必须列出直接子项的完整 ID 集合。也可以传 `editor.design` 指定个别令牌。一次调用只试改，不提交，不能与 `designs=true` 同时使用。

检查 `sourceRevision`、`visualMatrix`、`assertions` 和 `editorEdit`。只有预览验证通过时才返回待应用变更。通过 `deskbox_upsert_widget` 携带 `baseStageId`、必要的 `baseRevision` 和返回的 `upsertElements`、`patchRoot` 重新暂存，再回放同一验收用例。更多细节见[预览测试](widget-preview-testing.md)、[设计锁](widget-reference-locks-performance.md)及[市场和二创](widget-market-v2-and-remix.md)。
