# 文件格子与映射格子性能验证

这个探针在 Windows x64 Release 构建中直接创建 WinUI `FileSurfaceContent`。它会创建独立的屏外窗口、单独的数据目录和文件样本，跳过正式启动流程、单实例转发、托盘、自动整理和更新。只在额外的 Git 工作树中运行。测试文件不会编入生产项目。

## 复现步骤

先准备两个独立工作树。旧版和新版各放一份相同的 `tests/DeskBox.IconBench`，在各自根目录执行构建命令。构建脚本会暂时插入测试入口，结束后恢复源文件。不要并行使用同一个工作树进行正式构建。下面的命令使用 PowerShell 7，路径可按需修改。

```powershell
# 在旧版工作树
./tests/DeskBox.IconBench/Build.ps1 -Destination D:\bench\before
# 在新版工作树
./tests/DeskBox.IconBench/Build.ps1 -Destination D:\bench\after
./tests/DeskBox.IconBench/Compare.ps1 -Before D:\bench\before -After D:\bench\after -OutputDirectory D:\bench\compare01 -Rounds 3
```

对比脚本交替运行两版。每轮使用相同的测试文件和新进程、新数据根目录。样本存放在系统临时目录的 `DeskBox-IconBench-<Study>` 下。Windows 自身缓存在各轮间保留。手动指定新的 `-Study` 可以重建样本。

- `folders` 和 `links` 分别包含 24 个文件夹和 34 个快捷方式。
- `managed1000`、`managed3000` 使用托管目录及手动排序。
- `mixed1000`、`mixed3000`、`mixed5000` 使用映射目录及名称排序。与托管目录使用相同的构成，每五项约一个 Windows 自带程序快捷方式，其余以普通文档为主。
- `folders1000` 是 1,000 个子目录。含子目录的样本会进入第一个子目录再返回。
- 大目录通过 `EnsureItemRendered` 和 `ScrollIntoView` 跳到距末尾 40 项的位置，然后回到顶部。
- 设置 `$env:BENCH_WALK='1'` 时以每页 20 项滚动，每页等到最终位图就绪或超时后才继续。设置 `$env:BENCH_STACKS='1'` 可额外核对自动堆叠的预览图标。
- 设置 `$env:BENCH_IDLE='1'` 后运行一次 `Run.ps1`，可检查静置 34 秒后的代理内存。

## 指标

每行 JSON 对应一个阶段。所有时间单位均为毫秒，`-1` 表示 12 秒观察窗口内未达到目标。必须报告未达标次数。统计中位数时将超时视为超过观察窗口。

| 字段 | 口径 |
| --- | --- |
| model | 视图模型初始化或导航操作返回 |
| list | 渲染帧中首个目标容器进入视口且具有实际宽高 |
| first | 目标区第一次有已解码的位图 |
| usable | 目标区至少 90% 有位图，包含系统类型图标，不含字体占位符 |
| full | 目标区 20 项全部有最终位图，且没有待校验标记 |
| icons | 整个目录中仍有图片引用的项目数，包含共享类型图标 |
| privateMB、workerMB | 本次采样的主进程和同一构建目录的代理私有内存，单位为 MiB |
| wsMB、peakMB | 主进程工作集和进程生命周期工作集峰值，单位为 MiB |

计时从创建文件格子视图模型之前开始，包含控件构建和首次 JIT。测量用的窗口已建立，不包括整个 DeskBox 进程启动。测量以渲染回调时可见容器和模型的 `BitmapImage.PixelWidth` 为依据，不能代替显示器像素测量。默认禁用自动堆叠，让每个原始文件占一格。测试不会清空系统缓存、访问实际桌面文件或执行快捷方式。
