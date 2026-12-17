# 格子市场、二次创作和多方案预览

## 在工坊里使用

打开官方模板或已有格子后，从预览工具栏的“…”选择比较、组合或合并更新。只有找到更高版本的兼容模板时才会显示合并入口。

- **比较设计方案**。使用同一份数据定义和动作生成重点卡片、自适应双栏和分页布局。双栏在可用宽度不足 384 DIP 时折行。可以切换 280 和 480 DIP，在预览中试用按钮、输入和分页。只有符合原始结构、设计锁和原生校验要求的布局才可采用。内容较少、结构复杂或存在设计锁时，候选数量可能少于三个。
- **组合其他格子**。保留当前草稿，选择另一个桌面格子或官方模板作为附加区域。支持有本地状态、设置、集合、公式及事件的声明式格子。附加区域的全局标识符会加前缀，防止同名控件和状态相互覆盖。已有用户记录不复制。附加格子含脚本、外部源、权限或不支持的主机动作时，不执行自动组合。
- **合并官方更新**。比较原始模板、当前草稿和新版模板。未冲突的独立字段和译文可以一起保留。同一个字段被两边修改、设计锁被触碰、数据定义不兼容时保留原稿并显示冲突位置。列表顺序和脚本整体比较。缺少原始版本时不会猜测用户改动。

选择“采用方案”只产生一条可撤销的草稿修订。点击取消、关闭窗口、检测到过期修订时不替换当前草稿。交互产生的临时数据不会保存。对于明确要求多套设计的创作请求，内置 Agent 会先生成可工作的格子，工坊随后提供结构变体。方案复用工作清单，无需分别发起三次模型请求。

## Agent 和 MCP

内置 Agent 使用 `inspect_capabilities(query="market")` 查看目录，使用 `market/sys-pulse` 等查询读取模板结构。

外部客户端使用 `deskbox_get_widget_spec` 的以下参数组合。

| 目的 | 参数 |
| --- | --- |
| 浏览市场 | `{"detail":"market"}` |
| 分类和搜索 | `{"detail":"market","category":"tools","query":"world-clock"}` |
| 取得可编辑的模板副本 | `{"detail":"market","templateId":"sys-pulse"}` |
| 基于已有格子二创 | `{"detail":"remix","widgetId":"A"}` |
| 组合两个格子 | `{"detail":"remix","widgetId":"A","extraWidgetId":"B"}` |
| 组合可嵌入的纯声明式模板 | `{"detail":"remix","widgetId":"A","templateId":"<兼容模板的短 ID>"}` |
| 尝试合并官方更新 | `{"detail":"remix","widgetId":"A","mergeUpdate":true}` |

二创返回清单和可用的脚本及语言包。保留这些配套文件，核对 `sourceRevision`，然后通过 `deskbox_upsert_widget` 暂存。副本应作为新格子暂存。将组合结果或更新写回原格子前需确认用户意图。使用 `deskbox_test_widget`，传入 `{"stageId":"当前暂存 ID","designs":true}`，可再提供明确的 `steps`。在 `designOptions` 检查各方案的状态、断言数及问题，只有通过检查的方案提供可使用的清单。对照 `designRevision` 并使用原脚本和语言包重新暂存。分页方案会在原有动作前切到目标页，并检查目标页是否可见。其他宽度和主题的矩阵只检查布局。

## 准备轻量目录

旧版目录继续服务原客户端。新版客户端读取旧目录的可选字段 `marketIndex: true` 后会检查新版索引。未部署新索引时不要开启该字段。该字段只控制发现，关闭后仍可使用已验证的缓存。需要下架时应在新版索引中保留签名的退役记录。旧目录仍保留内置模板和兼容更新。不要在旧目录中重复内联新版独有的 .dbxwidget 包。

在仓库根目录运行以下命令。第一条检查三个内置模板，第二条根据[完整市场配置](../../catalog/widget-market.source.json)准备 14 个独立包和未签名索引。第三条直接读取生成的压缩包，在隔离宿主中验证四个视图。每次打包使用新的输出目录。

```powershell
./scripts/Test-WidgetCatalog.ps1 -BuiltIn sys-pulse,hydration,world-clock
./scripts/New-WidgetMarket.ps1 -Source ./catalog/widget-market.source.json -OutputDirectory .artifacts/market-candidate
./scripts/Test-WidgetCatalog.ps1 -MarketIndex .artifacts/market-candidate/payload.json -Draft -AssertionsFile ./catalog/widget-market.assertions.json
```

只验证部分模板时可改用[三个模板的示例配置](widget-market-example.json)。每条记录默认从内置目录读取文件，也可以指定相对于配置文件的 `folder`。脚本只打包清单、可选脚本和语言文件，不包含真实存储、聊天记录和附件。

- `revision` 是单调递增的目录修订号。不可用同一版本号替换已上架的包。需要回退时以更高版本重新签发经过验证的内容。
- 同一短 ID 可声明多条版本记录。客户端在 `minAppVersion` 和可选的 `maxAppVersion` 范围内选择最高可用版本。下架使用单独的 `deprecated: true` 记录。已安装实例不删除。客户端会记录已见版本的包摘要，下架后重新上架同一版本也必须使用原包。
- `category` 支持 tools、habits、live、ai。精选模板优先，组内按 `sortOrder` 升序。可通过 `tags` 补充搜索词。
- 发布前对生成的 `index.signing-input` 进行独立离线签发。将 DER 格式的签名交回 `./scripts/New-WidgetMarket.ps1 -OutputDirectory .artifacts/market-candidate -SignatureFile <签名路径>`。客户端用生产公钥复验签名和所有包，然后按包摘要在隔离宿主复测四个视图，通过后才生成本地发布副本。使用上述 14 个模板签发时，同样传入 `-AssertionsFile ./catalog/widget-market.assertions.json` 验证喝水添加与撤销、计时预设、分组切换、图表样式和 Agent 进度等关键动作，报告中断言数为零的视图只代表完成了布局检查。准备工具本身不签名、不上传。
- 官网资源位于 `/widgets/catalog.v2.json`，镜像资源位于 `catalog/widgets.v2.json`。两者使用同一份签名内容。先在各自索引目录下准备 `packages/<短 ID>/<版本>.dbxwidget`，再部署索引并开启旧目录的发现字段。
- 索引内部使用 schema 3，签名覆盖域前缀和原始 UTF-8 对象，签发后不可重新格式化。索引上限 512 KiB，单包上限 4 MiB。包体按需下载，按摘要缓存。客户端以另一来源回退，校验摘要后读取清单、版本、必需功能和语言包。

[原生预览、兼容版本与官方更新保护](widget-market-and-acceptance.md)
