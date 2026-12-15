# DeskBox 崩溃转储支持工具

这组脚本用于在明确需要排查崩溃时，临时启用 Windows Error Reporting（WER）的 LocalDumps。它不是 DeskBox 的常驻功能，也不会随应用或安装包自动运行。

## 安全边界

- 需要手动以管理员身份打开 64 位 PowerShell。按[微软 WER 文档](https://learn.microsoft.com/windows/win32/wer/collecting-user-mode-dumps)使用 HKLM 下的应用专用配置，影响设备上所有用户的同名程序。不会更改系统全局转储默认值或自动提权。
- 只允许配置 `DeskBox.exe` 和 `DeskBox.Updater.exe`；默认只配置 `DeskBox.exe`。
- 默认由 Windows 展开每个用户的 %LOCALAPPDATA%\DeskBox\CrashDumps。指定其他绝对路径时，需确认崩溃用户有写权限，且其他用户不能读取其转储。共享电脑建议保留默认路径。
- 默认生成 Mini dump，最多保留 5 份。Full dump 仅应在 Mini dump 信息不足时临时启用。
- 脚本不会自动上传、打包或发送转储，也不会把转储加入现有诊断包。
- 启用脚本不会覆盖已有的、并非由本工具管理的 per-exe LocalDumps 配置。
- 禁用脚本只处理带有本工具所有权记录的指定可执行文件。若某个值在启用后被外部修改，该值会保留并显示警告。
- 禁用不会删除已经生成的 `.dmp` 文件。完成支持排查后，应由用户确认并手动删除。

转储可能包含文件路径、窗口内容片段、内存中的文本或其他敏感数据。分享前应确认接收方和传输渠道；不再需要时应及时删除。Full dump 的敏感程度和磁盘占用通常显著高于 Mini dump。

## 对照异常退出记录

主程序成功启动后，独立的恢复进程会等待本次主进程退出。直装版使用同目录的
DeskBox.Updater.exe，商店版使用独立的 DeskBox.exe 进程。遇到可识别的致命异常时，
恢复进程会尝试重新启动应用。连续 5 分钟内最多自动恢复两次，达到上限后请手动启动。
退出应用、更新、注销、关机和手动结束进程不会触发常规崩溃恢复。

诊断包中的 **DeskBox.Crash-sanitized.log** 记录最近一次可识别的异常退出，包括 UTC 时间、
进程号、退出码、恢复结果和最多 16 条近期操作的步骤与错误码。记录不包含剪贴板内容。
最近的步骤只能帮助定位排查方向，确认具体调用仍需查看崩溃转储中的异常栈。

导出诊断包时，应用会检查 %LOCALAPPDATA%\DeskBox\CrashDumps 和 %LOCALAPPDATA%\CrashDumps。
如果找到最近 7 天的 DeskBox.exe 转储，**crash-dump-metadata.txt** 会列出最多 5 条文件时间、
进程号与大小。应用不读取或打包转储内容。使用自定义目录时，请自行按时间和进程号核对。
转储可能包含敏感信息，请勿将其直接附到公开的 GitHub 问题中。

## 启用

在仓库根目录运行：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\Enable-DeskBoxLocalDumps.ps1
```

指定保存位置和保留数量：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\Enable-DeskBoxLocalDumps.ps1 `
  -DumpFolder 'D:\DeskBoxSupport\CrashDumps' `
  -DumpCount 3
```

仅在支持人员明确要求时生成 Full dump：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\Enable-DeskBoxLocalDumps.ps1 -DumpType Full
```

同时诊断主程序和更新器：

```powershell
& .\scripts\Enable-DeskBoxLocalDumps.ps1 `
  -ExecutableName @('DeskBox.exe', 'DeskBox.Updater.exe')
```

重复执行启用命令会更新本工具已经管理的同一 per-exe 配置。如果检测到用户或其他工具已有配置，脚本会停止且不接管这些设置。

## 禁用

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\Disable-DeskBoxLocalDumps.ps1
```

如果启用时同时选择了更新器，禁用时也明确列出它：

```powershell
& .\scripts\Disable-DeskBoxLocalDumps.ps1 `
  -ExecutableName @('DeskBox.exe', 'DeskBox.Updater.exe')
```

禁用完成后，检查并手动清理转储目录。脚本有 `-WhatIf` 支持，可在实际修改前预览目标。

## 获取转储

启用脚本会回读注册表。配置写入成功不代表系统一定会生成转储。发生异常退出后，请在受影响用户的 64 位 PowerShell 中检查最近的文件。可按事件查看器中的十进制进程号筛选。

~~~powershell
.\scripts\Test-DeskBoxLocalDumps.ps1 -ProcessId 46836
~~~

DumpHeaderFound 为 True 表示发现时间和进程号匹配、带有效转储头和流目录范围的文件。脚本不会读取转储数据流，也不会自动分享文件。若返回 False，请检查系统报告策略、目录权限及对应的进程号。排查结束后请禁用转储。

旧支持工具使用的 HKCU 配置可以在原账号下用 .\scripts\Disable-DeskBoxLocalDumps.ps1 -LegacyCurrentUser 清理。该参数不会移除新版的机器级设置。

## 旧直装版升级

1.3.2 至 1.3.6 的 ARM64 直装版可能从旧清单接口选中 x64 文件。请从[官方下载页](https://deskbox.fun/download/)选择 ARM64 安装包，在原目录和原安装范围内更新。1.3.7 的 ARM64 版在 GitHub 不可用时也可以这样更新。商店用户请通过 Microsoft Store 更新。

早期助手在更新被拒绝时可能无法重新打开 DeskBox。安装器仅在确认旧版用户安装记录且没有提权时尝试恢复。若检测到多个目录或无法核对来源，请手动打开原来的 DeskBox，确认数据和安装目录后再修复。
