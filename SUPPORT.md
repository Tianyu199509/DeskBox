# Support

**English** | [中文](#中文)

---

## English

| I want to… | Where to go |
| --- | --- |
| Report a bug | The in-app **Feedback** entry (can attach a privacy-filtered diagnostics package — fastest path to a fix), or [GitHub Issues](https://github.com/Tianyu199509/DeskBox/issues) |
| Suggest a feature / ask how something works | [GitHub Discussions](https://github.com/Tianyu199509/DeskBox/discussions) |
| Read guides and answers | The [wiki](https://github.com/Tianyu199509/DeskBox/wiki) and [README](README.md) |
| Report a security problem | See [SECURITY.md](SECURITY.md) — private channels only |
| Download the latest version | [Releases](https://github.com/Tianyu199509/DeskBox/releases) or [deskbox.fun](https://deskbox.fun) |
| Commercial licensing / OEM / enterprise inquiries | See [LICENSING.md](LICENSING.md), or email **1047078635@qq.com** with `[DeskBox Commercial]` in the subject |

DeskBox is maintained by a solo developer, so please allow time for community issue replies. For commercial licensing, OEM bundling, or enterprise inquiries, see [LICENSING.md](LICENSING.md).

### Double-clicking the desktop does nothing

If keyboard shortcuts work, try double-clicking well away from icons and filenames. Some security tools, including Huorong with Explorer protection enabled, can prevent Windows accessibility services from identifying empty desktop space. DeskBox checks the desktop layout through Windows Shell when this happens. It ignores clicks near icons or when it cannot verify the layout.

Leave protection enabled. If the problem persists, use the tray or a configured keyboard shortcut and include the time of the failed double-click, display scaling, and security software version in your feedback. The in-app diagnostics can include `[DesktopHitTest]` entries.

---

## 中文

| 我想要… | 去哪里 |
| --- | --- |
| 反馈 Bug | 应用内「反馈」入口（可附脱敏诊断包，修复最快），或 [GitHub Issues](https://github.com/Tianyu199509/DeskBox/issues) |
| 提功能建议 / 问用法 | [GitHub Discussions](https://github.com/Tianyu199509/DeskBox/discussions) |
| 看指南和解答 | [Wiki](https://github.com/Tianyu199509/DeskBox/wiki) 与 [README](README.zh-CN.md) |
| 报告安全问题 | 见 [SECURITY.md](SECURITY.md)——仅走私有渠道 |
| 下载最新版 | [Releases](https://github.com/Tianyu199509/DeskBox/releases) 或 [deskbox.fun](https://deskbox.fun) |
| 商业授权 / OEM / 企业合作咨询 | 见 [LICENSING.md](LICENSING.md)，或发邮件至 **1047078635@qq.com**（标题注明 `[DeskBox Commercial]`） |

DeskBox 由个人独立维护，社区 Issue 回复可能不及时，敬请谅解。如需商业授权、OEM 预装或企业合作，请参阅 [LICENSING.md](LICENSING.md)。

### 双击桌面空白区域没有反应

如果快捷键正常，请先在远离桌面图标和文件名的位置双击。火绒「系统加固」中的资源管理器保护等功能可能影响 Windows 辅助功能接口判断点击位置。此时 DeskBox 会尝试通过 Windows Shell 核对图标位置。点击靠近图标或无法确认布局时，DeskBox 会忽略这次点击，避免误触发。

建议保持防护开启。如仍无法触发，可暂用托盘或已设置的快捷键，并在应用内反馈时附上诊断包，注明双击时间、各显示器的缩放比例和安全软件版本，方便排查 `[DesktopHitTest]` 日志。
