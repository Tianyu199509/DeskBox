# 格子工坊的创作、历史记录与自动验证

## 生成和试用

在首页说说你希望格子帮你做什么，也可以选一个模板，或从右上角的更多菜单导入组件包。需要参考某个样式时，可以附上参考图。预览出现后，直接试用左侧的按钮和输入框，在右侧继续说想怎么改。预览中的测试操作和正式保存到桌面是分开的。

例如，输入“做一个阅读打卡格子，显示今天读了多少页，每次点按钮增加 5 页”。试着点两次按钮，检查数字是否增加了 10。接着可以输入“再加一个归零按钮，保留现在的计数方式”。

输入框旁的“＋”可以添加参考图或引用其他格子。用“发送”提交需求，生成中可点“停止”。默认按 Enter 发送，Shift+Enter 换行。用发送按钮旁的箭头可以改成 Ctrl+Enter 发送。使用中文输入法时，先选定文字，再按发送快捷键。

## 点选后修改

点击预览上方的“点选”，再点具体的文字、按钮或卡片。输入框上方会显示选中内容。接下来可以直接输入“字号大一点”或“点击后再显示本周记录”。点选不会自动发消息。按 Esc 或关闭选中项，回到正常试用。

- **改文字**适用于标题、按钮文案和输入提示等固定内容。修改译文时只更新当前预览语言。取消或关闭弹窗不会改动草稿。
- **调设置**适用于直接引用单个可调参数的内容。例如选中饮水格子的“+250”后，可以调整小杯容量，显示和实际记录量会一起变化。预览上方的“格子设置”可查看全部参数。
- **用对话修改**适用于计算结果、列表中的重复行、多个位置共用的译文，以及布局和交互。修改共享布局会影响同类卡片。要改一条实际记录，请使用格子自身提供的操作。

改文字和调整普通设置不需要调用模型。小幅调整字号、对齐和紧凑程度等明确指令也可以在本地完成。用撤销、重做或版本菜单回到之前的草稿。密钥不进入版本历史。确认结果后再放到桌面或保存修改。

## 给模板作者

为用户经常调整的目标、时长等提供设置项，让显示和行为使用同一个设置值。保留稳定的控件 ID 和数据字段，方便继续使用 AI 或 MCP 修改。直接编辑文案时不会把数据表达式覆盖成固定文字。

[阅读打卡示例清单](widget-builder-reading.json)包含进度卡片、公式、响应式网格、递增和清零动作。

## 设计参数

| 预设 | 排版与图标 | 卡片和强调色 |
| --- | --- | --- |
| 专注 focus | 突出主数字，醒目图标 | 靛蓝、浅色调、柔和圆角 |
| 阅读 reading | 增大正文和注释，减少动画 | 青绿、实色、舒适间距 |
| 数据 data | 加强数字层级，紧凑图标 | 玫红、描边、紧凑间距 |

清单的 `design` 对象支持 `density`、`accent`、`surface`、`corners`、`motion`、`typography`、`icons` 和 `material`。预设写入这些具体值。显式字号和控件指定的卡片色调优先。材质只影响默认卡片表面，窗口背景仍由 DeskBox 控制。动效遵从系统动画开关，高对比度优先。

有弹窗的格子可以从预览区的弹窗菜单切换视图。菜单优先显示弹窗标题、内容标题或打开它的按钮名称。没有可用名称时按顺序编号。选“主视图”即可返回。

## 历史记录与偏好

“历史记录”按版本列出格子的实际变化。长摘要会省略显示，悬停查看完整摘要。选择版本可恢复当时的草稿。需要清理时，在历史记录底部选择“清除此格子的创作记录”，确认后清除对话、版本和偏好。桌面上的格子和已保存的数据不受影响。

工坊记住需求或风格时，可以从“已记住的偏好”查看并移除某一条。在右上角的更多菜单可直接导出格子、适配多语言、查看源码、查阅 API 参考或连接 MCP。

## 复杂需求和自动验证

直接描述用途、希望的操作和需要保留的内容。AI 会根据需要查阅原生能力，拆分工作，验证预览并尝试修正。想先比较设计时，可以在对话里提出。需要你选择时，在对话里确认即可。

对话先显示本次修改，展开详情可以查看检查范围。遇到预期不符时，AI 可以根据实际结果修正并复测。使用一键修复时，技术诊断交给模型处理。自动检查只覆盖实际执行过的操作。涉及网络、权限或个人习惯的流程，建议在预览里再试一次。最后由你决定是否放到桌面或保存修改。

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
