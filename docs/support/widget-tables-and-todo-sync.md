# 数据表格与待办同步

此页对应 Agent 接口版本 3。通过 `DeskBox.exe --mcp` 的 `tools/list` 或本地管道的 `ping` 确认宿主版本。旧版本没有下列待办工具，也可能忽略表格的新属性。

## 从工坊创建数据格子

工坊工具分类有项目进度表、记账本和课表示例。项目表和记账本从空集合开始。点加号添加记录，点导入按钮选择文件或粘贴数据。确认表头、首行和条数后再追加。点搜索框旁的筛选按钮，可同时按文字、状态、勾选值和日期或数字区间筛选。表格搜索、排序和分页不会更改集合顺序。课表示例展示按行填充的五天矩阵，使用 `ItemsGrid` 的静态模板。

下列清单创建一个本地记账表。导入时可用列名或字段名作为首行。

```json
{
  "schemaVersion": 1,
  "id": "custom.ledger",
  "name": "记账明细",
  "defaultSize": { "width": 360, "height": 380 },
  "collections": { "bills": { "maxItems": 1000 } },
  "root": "ledger",
  "elements": {
    "ledger": {
      "type": "Table",
      "collection": "bills",
      "searchable": true,
      "allowAdd": true,
      "allowImport": true,
      "pageSize": 5,
      "columns": [
        { "key": "name", "header": "项目", "width": "2*", "editable": true, "priority": 10 },
        { "key": "day", "header": "日期", "type": "date", "editable": true, "priority": 1 },
        { "key": "amount", "header": "金额", "type": "currency", "align": "right", "editable": true, "priority": 9, "aggregate": "sum" }
      ]
    }
  }
}
```

可用这些数据试导入。

```csv
项目,日期,金额
早餐,2026-12-13,15.50
午餐,2026-12-13,32
```

- 支持 CSV、TSV、Excel 复制的带标题选区、由扁平对象组成的 JSON 数组。文件最大 512 KiB，推荐 UTF-8。每次最多 1000 行，不能超过集合剩余容量。同一批次中如有未知列、重复映射或无效数据，整批拒绝。直接读取 .xlsx 工作簿、公式和合并单元格不在此接口内。
- 列类型支持 `text`、`number`、`currency`、`date`、`percent`、`progress`、`checkbox`、`status`。数字输入用小数点，金额按当前语言格式显示，日期输入为 `yyyy-MM-dd`。百分比和进度范围为 0 到 100。勾选值使用 true、false、1 或 0。可编辑状态列提供字符串数组 `options`。编号用文本保留前导零。
- 可用宽度不足时优先显示 `priority` 较高的列，其他字段进入副标题，行详情可以查看完整内容。按原始字段排序。列的 `aggregate` 可选 `sum`、`avg`、`count`、`min`、`max`，针对过滤和搜索后全部匹配行计算。count 计行，其他操作跳过非数字值。页大小是上限。
- 写入只对清单声明的本地集合开放。给可写列单独声明 `editable: true`。勾选、状态可直接修改，其他字段在行详情中编辑。表格提供一次撤销，其他集合更新可能使撤销失效。远程数据、原生待办及计算结果只能展示，另配 `onRowClick` 等显式动作处理写回。
- 工坊或 MCP 创作时，查询 `deskbox_get_capability_spec` 的 `query` 可填“项目进度表”“账单明细”“课表”。用 `deskbox_validate_manifest` 校验清单，可提供 `sampleData` 检查字段。使用 `deskbox_upsert_widget` 得到暂存 ID 后，可给 `deskbox_capture_widget_preview` 传 `stageId`、`mode: "expanded"`、`width`（200–640 DIP）、`height`（64–900 DIP）、`theme` 和 `sampleData`。尺寸和样本只用于本次预览。提交仍需用户确认。

## 接入第三方待办同步

每条任务属于一个已启用的原生待办格子。同步程序通过 DeskBox 宿主完成读写，避免绕过正在编辑的任务、提醒、重复任务和删除记录。不要直接编辑 `todo.json`。下列操作和自定义格子的 `deskbox_push_widget_data` 相互独立。

| MCP 工具 | 管道 op | 行为 |
| --- | --- | --- |
| `deskbox_todo_list` | `todo.list` | 读取任务。可选 completed、id、externalSource、externalId 和 includeDeleted |
| `deskbox_todo_add` | `todo.add` | 新增任务，text 必填。提供外部键时存在则局部更新 |
| `deskbox_todo_update` | `todo.update` | 用 id 或一对外部键定位任务，只修改提供的字段 |
| `deskbox_todo_remove` | `todo.remove` | 按同一定位规则删除任务，使用宿主的删除和关联内容清理逻辑 |

每次 MCP 请求均由宿主询问用户。未批准、超时或无可用审批界面时拒绝访问。多个待办格子并存时，先不传 `widgetId` 调用 list 获取 `lists`，再用其中的 `widgetId` 精确指定目标。写入不自动选择多个列表中的第一个，也不会隐式创建待办格子。

### 用滴答清单作为外部数据源的示例

下列为 MCP 的 arguments。提供者 ID 由同步程序传入，DeskBox 不直接登录外部服务。

1. 先调用 `deskbox_todo_add`。在同一格子里，`externalSource` 与 `externalId` 为区分大小写的稳定组合键。将账号和任务列表标识纳入来源，避免不同账号碰撞。不要用标题匹配。首次导入之外，建议先读取现有进度，避免旧快照覆盖本地勾选。

```json
{"externalSource":"ticktick/account-a/inbox","externalId":"task-47","text":"寄出样品","dueIso":"2026-12-15","priority":"high"}
```

2. 用 `deskbox_todo_list` 读取该来源的任务，比较 `id`、`completed`、`deleted` 和 `updatedAt`。需要删除记录时不传 completed 筛选。返回数据不包含笔记、附件路径和子步骤。

```json
{"externalSource":"ticktick/account-a/inbox","includeDeleted":true}
```

3. 通过外部接口写回桌面的变化。反向同步时，用 `deskbox_todo_update` 明确指定完成状态，重试不会再次反转。建议把刚读到的 `updatedAt` 原样作为 `ifUpdatedAt` 传回。遇到 `todo.conflict` 时重新读取并按业务规则合并。

```json
{"externalSource":"ticktick/account-a/inbox","externalId":"task-47","completed":true}
```

4. 外部任务确实删除时调用 `deskbox_todo_remove`。不能用单次查询中缺少一条记录推断删除。

```json
{"externalSource":"ticktick/account-a/inbox","externalId":"task-47"}
```

`text` 为 1–2048 字符单行文本。优先级为 `normal`、`medium`、`high`。写入 `dueIso` 使用本地全天日期或 `clear`，省略会保留现有时间。若读取到有时间的到期项，`dueAt` 返回时间。写操作成功时返回 `changed` 和 `item`。删除记录保留外部键，在宿主保留期内重复删除返回未变化，重复新增同键返回 `todo.deleted`。本地只保留最近 500 条删除标记，长时间离线的同步程序仍需要做全量核对。重复任务自动生成的下一项有独立身份。

### Windows 命名管道

复用当前用户、当前 Windows 会话的 `DeskBox_Agent_Ipc_<scope>_S<sessionId>`。生产实例的 scope 为 `7F3A9B2E`，开发实例按数据目录隔离。协议为 UTF-8，每行一个 JSON 对象。客户端先发送 `{"op":"ping"}` 检查 `result.mcpContractVersion` 至少为 3。成功响应包含 `ok: true` 与 `result`，失败响应包含 `ok: false` 与 `error`。

```json
{"op":"todo.list","externalSource":"ticktick/account-a/inbox","includeDeleted":true,"session":true}
```

原生管道可选 `session: true`。用户批准后，同一连接、同一待办格子、同一操作可复用 15 分钟。连接断开即失效。不同操作单独审批。MCP 不接受 session 或用户自报的批准字段。同步程序需处理拒绝、断开和重新授权。
