# 智能粘贴 SmartPaste

**长文本和虚拟机文件，直接粘成微信附件。**

在 Windows 微信里按 **Ctrl+V**，长文本、代码和日志可以直接作为 TXT 附件粘贴，不再刷屏。从 Windows 远程桌面或 VMware Workstation 复制的文件，也可以直接粘贴到聊天框，省去手动保存到桌面再拖进来的步骤。

![操作示意，复制 42 行示例日志，在微信按 Ctrl+V 转为 TXT 附件](docs/demo.gif)

**[下载 SmartPaste.exe](https://github.com/lixiaotian1998/SmartPaste/releases/latest/download/SmartPaste.exe)** · [查看版本记录](https://github.com/lixiaotian1998/SmartPaste/releases)

单文件 EXE，无需安装。运行环境为 Windows 和 .NET Framework 4.8 或更高版本（[Windows 10 1903 及以后版本和 Windows 11 已预装](https://learn.microsoft.com/zh-cn/dotnet/framework/install/versions-and-dependencies)）。

## 为什么用它

- **不用学新快捷键**　还是 Ctrl+V，只在你指定的软件（默认微信）里生效，其他地方沿用原有粘贴方式。
- **长文本不刷屏**　超过 1,000 字符或 30 行的文本自动变成 TXT 附件，保留原始换行和缩进，阈值可调。
- **虚拟机文件直达聊天框**　远程桌面、VMware 里复制的文件，本机微信直接 Ctrl+V 成附件。
- **不存剪贴板历史**　只在粘贴时判断和转换，临时文件在聊天软件保存完整副本后自动清理，不联网、不自动发送。

## 开始使用

1. 将单文件 EXE 放到固定目录并运行。
2. 默认只对微信生效。要用于其他应用，在「生效软件」中启用对应程序，或点「添加软件」选择进程。
3. 点「收起到托盘」，在目标应用的输入框中按 **Ctrl+V**。确认附件后自行发送。

左键单击托盘图标可以打开设置。右键菜单可暂停转换、查看传输状态、取消中转或退出。若需开机自启，勾选「登录 Windows 时启动」。

## 粘贴规则

| 复制的内容 | 默认行为 |
| --- | --- |
| 不超过 1,000 个字符且不超过 30 行的文本 | 按原文粘贴 |
| 超过 1,000 个字符或超过 30 行的文本 | 生成 UTF-8 带 BOM 的 TXT 文件，保留原始换行和缩进 |
| 远程桌面或 VMware 里的普通文件 | 在本机临时中转后，以文件附件粘贴 |
| 本地文件、图片 | 沿用应用原有的粘贴方式 |

「长文本转 TXT」和「远程文件中转」可分别关闭。字符数和行数只要超过任一阈值就会转换。填 `0` 可停用一项，两项不能同时为 `0`。例如把字符数设为 `0`、行数设为 `50`，则 50 行的日志仍按原文粘贴，51 行就会转成 TXT。

## 从远程环境粘贴文件

- **Windows 远程桌面**　连接前在 `mstsc` 的「本地资源」中启用剪贴板共享。
- **VMware Workstation**　请确认 VMware Tools 正常运行，虚拟机与主机之间已启用复制粘贴。

在远程环境中选中文件并按 **Ctrl+C**，回到本机聊天框按 **Ctrl+V**。首次传输和重复粘贴都支持。每次最多 100 个普通文件，合计不超过 2 GiB。文件夹请先压缩。

传输期间切换窗口或会话时，程序可能暂停自动粘贴。看到「文件已就绪」后，在目标聊天框再按一次 **Ctrl+V**。如果期间复制了新内容，请重新复制原文件。

## 临时文件与隐私

SmartPaste 使用全局键盘钩子检测 Ctrl+V，仅当前台窗口是「生效软件」列表中的程序时才处理粘贴内容，不记录、不保存其他按键。所有处理都在本机完成，不联网，不保存剪贴板历史，也不会自动发送消息。

配置和临时文件位于当前 Windows 用户目录。

| 路径 | 用途 |
| --- | --- |
| `%LOCALAPPDATA%\SmartPaste\settings.xml` | 保存应用列表、阈值和功能开关 |
| `%LOCALAPPDATA%\SmartPaste\Attachments\` | 临时附件和用于安全清理的中转记录 |

微信输入框出现附件时，客户端可能还在读取文件。程序检测到微信或 QQ 已保存新的完整副本后，才清理对应的临时附件。对于未能确认副本的情况，程序会保留附件，待目标进程退出后再清理。VMware 自身的缓存和聊天软件保存的文件由各自管理。

确认不再需要草稿时，也可以右键托盘图标选择「清理临时附件」。手动清理可能导致未发送的附件需要重新粘贴。

> 程序未做代码签名，首次运行时 Windows SmartScreen 可能弹出提示。请先确认文件来自本仓库的 [Releases](https://github.com/lixiaotian1998/SmartPaste/releases)。确认信任该文件后，可选择「更多信息 → 仍要运行」，也可以按下面的步骤从源码自行构建。

## 从源码构建

在安装了 .NET Framework 4.8 的 64 位 Windows 上，打开 PowerShell，进入仓库根目录执行以下命令。

```powershell
.\build.ps1
```

生成的单文件程序位于 `artifacts\SmartPaste.exe`。脚本使用 .NET Framework 自带的 C# 编译器，生成图标并将 WPF 界面资源嵌入 EXE，无需还原 NuGet 包。

| 源码 | 职责 |
| --- | --- |
| [Program.cs](src/Program.cs) 和 [Settings.cs](src/Settings.cs) | 应用入口、托盘、配置和转换规则 |
| [Clipboard](src/Clipboard) | 快捷键处理、剪贴板保护、远程文件读取 |
| [Attachments](src/Attachments) | 临时附件、完整副本识别和清理 |
| [UI](src/UI) | WPF 设置窗口与样式 |
| [IconBuilder.cs](tools/IconBuilder.cs) | 构建时绘制应用图标 |

## 许可证

[MIT](LICENSE)
