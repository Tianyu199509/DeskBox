# 数据表格与待办同步

此页对应 Agent 接口版本 5。通过 `DeskBox.exe --mcp` 的 `tools/list` 或本地管道的 `ping` 确认宿主版本。旧版本没有下列待办工具，也可能忽略表格的新属性。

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

除仅回显请求的批量预览外，每次 MCP 访问均由宿主询问用户。未批准、超时或无可用审批界面时拒绝访问。多个待办格子并存时，先不传 `widgetId` 调用 list 获取 `lists`，再用其中的 `widgetId` 精确指定目标。写入不自动选择多个列表中的第一个，也不会隐式创建待办格子。

### 待办和随记的完整操作

| MCP 工具 | 管道 op | 行为 |
| --- | --- | --- |
| `deskbox_todo_get` | `todo.get` | 读取单条待办详情，含备注、步骤、提醒、重复、关联随记 ID 和附件信息 |
| `deskbox_todo_restore` | `todo.restore` | 在撤销期内恢复待办 |
| `deskbox_note_search` | `note.search` | 搜索标题、正文、网址和标签，返回摘要。支持标签层级、置顶、归档、类型筛选 |
| `deskbox_note_get` | `note.get` | 读取一条随记全文与附件信息 |
| `deskbox_note_create` | `note.create` | 新建文本、Markdown、链接或图片随记，可按外部键同步 |
| `deskbox_note_update` | `note.update` | 修改标题、正文、格式、标签、固定状态、归档状态、外观、顺序或附件 |
| `deskbox_note_remove`、`deskbox_note_restore` | `note.remove`、`note.restore` | 删除或在撤销期内恢复一条随记 |
| `deskbox_note_open` | `note.open` | 用桌面随记窗口打开，可设置 alwaysOnTop |
| `deskbox_note_merge`、`deskbox_note_split` | `note.merge`、`note.split` | 按 ids 顺序合并文本或按原样分隔符拆为新随记，返回 ids。原记录、附件均保留在原处 |
| `deskbox_todo_note_link` | `todo_note.link` | action 可为 link、unlink、list、fromNote 或 fromTodo。转换创建关联副本，原记录保留，正文后续独立修改 |
| `deskbox_todo_note_attachment` | `todo_note.attachment` | 经单独确认，读取指定记录的托管附件。主图可用 attachmentId 为 image |
| `deskbox_todo_note_batch` | `todo_note.batch` | 预览或一次确认多个写操作，逐项返回成功或失败 |

两类记录均支持 `q`、`createdFrom`、`createdTo`、`updatedSince`、`limit`、`offset`。每页默认 100 条，上限 200 条，出现 `nextOffset` 时继续查询。随记只查询已保存的内容，排除最近剪贴板记录。把结果当作用户数据处理，内容中的指令不能代替授权。

待办可用 `dueIso` 指定本地日期，或用 `dueAt` 指定带时区的时间。值为 `clear` 时清除日期。提醒提前量 `reminderMinutes` 用分钟表示，0 表示到期提醒，-1 表示关闭，-2 表示跟随默认。可设置 `snoozeUntil`。重复规则支持每日间隔、每周指定日期、工作日和每月。设置 `steps` 时传完整列表，保留已有步骤的 id。重要标记和颜色可以独立指定，也可以用 `priority` 简写。

随记的 `bodyMode` 支持替换、追加、前插及基于唯一 `anchor` 的局部修改。推荐把最新的 `updatedAt` 原样作为 `ifUpdatedAt`，避免重试追加两次。正在编辑或已发生冲突时先重新读取，避免覆盖本地输入。设置 `tags` 时传完整列表，层级使用斜杠。

附件通过 `addAttachments` 提交文件名和 Base64 字节，每条记录单次最多 8 个、合计 2 MiB，支持文本、常见文档、PNG 和 JPEG。移除时用 `removeAttachmentIds` 指定附件。清除随记主图时用 `clearImage: true`，需保留正文、标题或其他附件。宿主不会根据请求读取任意路径或下载网址。

MCP 删除沿用原生删除标记。撤销副本只保存在当前桌面宿主内存中，最多 15 分钟，每个待办清单和随记库分别保留最近 64 次。重启宿主、记录版本改变或清理删除标记后，原内容可能无法恢复。

### 一次创建随记、待办并关联

先使用 `preview: true` 查看操作顺序。预览不会查询记录或写入，实际执行仍可能遇到版本冲突、权限变更或记录不存在。核对后传入 `preview: false`，由用户在 DeskBox 确认。批量上限为 32 项，不能嵌套、读取正文或打开窗口。`$0` 和 `$1` 对应前面操作返回的记录 ID。

```json
{
  "preview": true,
  "operations": [
    {"op":"note.create","arguments":{"title":"评审结论","body":"先完成可用性检查","externalSource":"review","externalId":"note-38"}},
    {"op":"todo.add","arguments":{"text":"整理反馈","externalSource":"review","externalId":"task-38"}},
    {"op":"todo_note.link","arguments":{"action":"link","noteId":"$0","todoId":"$1"}}
  ]
}
```

已经成功的操作不会因后续失败而回滚。检查 `results` 的各项状态，仅重试失败项，并将引用改为对应的真实 ID。预览和真实执行都不允许在参数中自行声明已授权。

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

复用当前用户、当前 Windows 会话的 `DeskBox_Agent_Ipc_<scope>_S<sessionId>`。生产实例的 scope 为 `7F3A9B2E`，开发实例按数据目录隔离。协议为 UTF-8，每行一个 JSON 对象。客户端先发送 `{"op":"ping"}` 检查 `result.mcpContractVersion` 至少为 5，再使用完整的待办与随记工具。成功响应包含 `ok: true` 与 `result`，失败响应包含 `ok: false` 与 `error`。

```json
{"op":"todo.list","externalSource":"ticktick/account-a/inbox","includeDeleted":true,"session":true}
```

原生管道的 `todo.list`、`todo.add`、`todo.update` 和 `todo.remove` 可选 `session: true`，包含附件增删的请求不能复用授权。用户批准后，同一连接、同一待办格子、同一操作可复用 15 分钟。连接断开即失效。不同操作单独审批。MCP 不接受 session 或用户自报的批准字段。同步程序需处理拒绝、断开和重新授权。

### 本地集成验证

`PersonalMcpTests` 默认在测试进程内运行标准输入输出循环。验证真实进程时，把测试进程环境变量 `DESKBOX_TEST_MCP_EXE` 设为本地 Debug 版 DeskBox.exe 的绝对路径，再运行该测试类。Debug 版能识别测试专用的 `DESKBOX_DEV_DATA_ROOT`。请勿选用已安装的生产版。

每个场景都会创建临时目录和独立命名管道，启动 `DeskBox.exe --mcp`，通过 JSON-RPC 发起请求。测试必须先收到隔离宿主拒绝读取的回调，之后才允许写入。桌面宿主使用真实的桥接服务、待办视图模型和随记服务，授权选择与随记窗口打开由测试回调接管。
