# 复用组件、计算属性和视觉精修

工坊和外部 MCP 共用这套声明式能力。下面的示例把阅读和练习放进同一个格子。两张卡片共享外观和操作逻辑，各自保存次数，顶部进度条根据总时长自动更新。整个示例无需 `logic.js`。

## 一份可以直接使用的清单

```json
{
  "schemaVersion": 1,
  "id": "custom.focus-log",
  "name": "专注记录",
  "defaultSize": { "width": 420, "height": 248 },
  "design": { "accent": "violet", "density": "compact", "surface": "subtle", "corners": "soft" },
  "state": { "lastTotal": 0 },
  "collections": { "records": { "maxItems": 1000 } },
  "computed": {
    "progress": "round(computed.minutes * 100 / 60, 1)",
    "minutes": "sum(records, 'minutes')",
    "times": "count(records)"
  },
  "events": {
    "logged": [
      { "type": "state.set", "key": "lastTotal", "value": "${computed.minutes}" }
    ]
  },
  "components": {
    "tracker": {
      "params": { "label": null, "minutes": 10 },
      "state": { "n": 0 },
      "root": "card",
      "elements": {
        "card": { "type": "Card", "children": ["label", "num", "add"] },
        "label": { "type": "Text", "style": "bodyStrong", "text": "${$props.label}" },
        "num": { "type": "Text", "style": "hero", "color": "accent", "text": "${$local.n} 次" },
        "add": {
          "type": "Button",
          "horizontalAlignment": "stretch",
          "text": "记录 ${$props.minutes} 分钟",
          "onClick": [
            { "type": "state.increment", "key": "$local.n", "value": 1 },
            { "type": "collection.append", "collection": "records", "fields": { "minutes": "${$props.minutes}" } },
            { "type": "event.emit", "name": "logged" }
          ]
        }
      }
    }
  },
  "root": "body",
  "elements": {
    "body": { "type": "Stack", "children": ["summary", "bar", "items", "foot"] },
    "summary": { "type": "Text", "style": "title", "text": "已专注 ${computed.minutes} / 60 分钟" },
    "bar": { "type": "ProgressBar", "max": 100, "value": "${computed.progress}" },
    "items": { "type": "Grid", "columns": "*,*", "collapseBelow": 330, "children": ["read", "study"] },
    "read": { "type": "Component", "component": "tracker", "props": { "label": "阅读" } },
    "study": { "type": "Component", "component": "tracker", "props": { "label": "练习", "minutes": 20 } },
    "foot": { "type": "Text", "style": "caption", "color": "secondary", "text": "共 ${computed.times} 次 · 最近记录后累计 ${state.lastTotal} 分钟" }
  }
}
```

## 组件实例与状态

- `components` 中每个定义有独立的 root 和 elements。参数在 params 中声明，null 表示必须由实例提供，其他标量是默认值。props 可以传字符串、数字、布尔值，也可以用包含绑定表达式的字符串。整个属性只有一个占位符时会保留原始标量类型。
- `$local.n` 表示实例自己的状态。示例中存储键为 `read__n` 与 `study__n`。保持实例 ID 稳定可避免修改外观后找不到原有计数。要共享数据，直接绑定清单顶层的 `state` 和 `collections`。
- 组件和局部名称使用英文字母、数字和下划线，首字符不能是数字。避免手工创建与实例展开结果相同的 ID。嵌套有深度、数量和体积限制，递归引用和冲突会被拒绝。
- 渲染时实例根节点沿用实例 ID，子节点 ID 是 `实例__局部ID`。测试可以点击 `read__add`。原始清单保留模板，测试报告的 componentSource 给出实例、组件名及局部 ID。
- 单独改练习时长，用 `upsertElements` 更新 `study.props.minutes`，其他参数保持不变。改所有实例的内部样式时，先读取并修改 `components.tracker` 的完整定义，再用 `patchRoot.components` 提交该定义。组件、计算属性与事件按名字合并，传 null 可删除对应条目。

## 计算与事件

公式写在顶层 computed 中，通过 `${computed.name}` 或 `${$computed.name}` 读取。公式按依赖排序，与声明顺序无关。支持状态、设置、集合及现有表达式中的算术、比较和条件运算。值在读取界面或执行动作时求出，不单独写入存储。既有脚本计算字段仍然可用，建议避免两边使用相同名称。声明式计算面向界面和声明式动作，脚本的 ctx.computed 仍由脚本维护。

| 函数 | 行为 |
| --- | --- |
| count(rows) | 统计未删除的记录 |
| countIf(rows, 'done') | 统计字段为真的记录 |
| countIf(rows, 'status', 'done') | 按字段值统计，忽略大小写 |
| sum(rows, 'amount') | 求和，空集合返回 0 |
| avg、min、max | 忽略非数字和删除项，没有有效数字时返回空值 |
| round(value, 1) | 四舍五入到指定小数位，支持 0 到 12 位 |

每份清单最多 48 个公式，每个最多 1024 个字符。公式不能循环依赖，也不能直接引用密钥、行上下文或事件临时值。需要把行或输入的值带入后续计算时，先用动作写入状态或集合。

`event.emit` 接受静态事件名，执行当前格子内对应的动作数组，按顺序继承原操作的上下文和已有权限检查。多个按钮、选择器或输入框可以调用同一组动作。后续动作可以读取前面操作已经修改的计算值。它不会跨格子广播，也不会自动响应每次数据变化。

## 先规划，再比较

1. 外部 Agent 调用 `deskbox_get_widget_spec`，传 `{"detail":"plan","request":"两张卡片并排，点击按钮记录时长","width":420,"height":300}`。返回视觉重点、阅读顺序、主操作、复用建议和验收要点。用 `detail: "composition"` 获取完整组件示例。内置工坊可以调用 `inspect_capabilities` 查询 `composition`。
2. 按计划构建清单。外部 Agent 使用 `deskbox_upsert_widget` 暂存。工坊在新建过程中可以自动复核并采用已经验证的外观调整。已有格子、明确锁定布局的请求、带参考图或指定区域的编辑保留用户决定权。
3. 使用 `deskbox_test_widget`，传 `refine: true` 比较原版、强调信息层次和调整间距两种候选。工坊内部使用 `test_widget`，不传 stageId。用 focusId 限制允许改动的单个节点。没有安全的改进时保留原版。
4. 查看 `refinement.variants` 的断言数、通过的视图数和拒绝原因。入选的修改位于 `refinement.edit.upsertElements`。外部工具还需在当前版本上重新暂存、复测，再由用户确认。不要同时套用基于同一原稿的其他修复建议。

比较时会在同一初始数据和测试时钟下重跑原操作与断言，额外检查 280 和 480 DIP 两种宽度各自的深浅色初始布局。出现新裁切、遮挡、原来可见的节点消失、行为失败或检查不完整，都不会选为改进方案。视觉启发式不能替代用户审美，也不保证未测试的交互一定正确。

下列参数可用于检查上面的例子。它先分别点击两张卡片，再缩窄并重载。

```json
{
  "stageId": "<暂存 ID>",
  "height": 370,
  "refine": true,
  "steps": [
    { "op": "click", "id": "read__add" },
    { "op": "assert", "state": "read__n", "value": 1 },
    { "op": "assert", "state": "study__n", "value": 0 },
    { "op": "assert", "state": "lastTotal", "value": 10 },
    { "op": "click", "id": "study__add" },
    { "op": "assert", "computed": "minutes", "value": 30 },
    { "op": "assert", "computed": "progress", "value": 50 },
    { "op": "assert", "state": "lastTotal", "value": 30 },
    { "op": "resize", "width": 280 },
    { "op": "reload" },
    { "op": "assert", "computed": "times", "value": 2 },
    { "op": "assert", "state": "study__n", "value": 1 }
  ]
}
```

参见[原生预览测试](widget-preview-testing.md)和[设计系统与视觉审查](widget-design-and-benchmark.md)。
