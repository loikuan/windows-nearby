# Windows Nearby Sharing · 给 nekodrop 的就近共享插件

A third-party [nekodrop](https://github.com/zheznanohana/nekodrop) module that talks to Windows' built-in **Nearby Sharing** (MS-CDP / Project Rome), so Windows PCs and Android phones can exchange files and links with each other.

一个 [nekodrop](https://github.com/zheznanohana/nekodrop) 的第三方模块，对接 Windows 自带的「**就近共享**」（MS-CDP / Project Rome），让 Windows 电脑和安卓手机之间可以互传文件和链接。

---

## 功能 / Features

- 发现：BLE 扫描，在雷达里显示设备名和类型
- 被发：BLE 广播 + RFCOMM/TCP 监听，别的设备能在后台找到这台电脑
- 发送 / 接收：文件与链接双向传输，接收结果、发送结果都会弹系统通知（雷达开着时不重复弹）
- 安全：接收的文件名会做净化（防路径穿越、防 RLO/零宽字符、防 `photo.jpg.exe` 这类双扩展名伪装）
- 单文件自包含 exe，无需额外安装 .NET

- Discover: BLE scan; the radar shows each device's name and type
- Be discovered: BLE advertising + RFCOMM/TCP listening, so other devices find this PC even in the background
- Send / receive: files and links both ways, with system notifications for results (suppressed while the radar is open)
- Safe: incoming file names are sanitised (path traversal, RLO / zero-width characters, and `.jpg.exe` double-extension tricks)
- A single self-contained exe — no separate .NET install needed

## 前提 / Requirements

**必须先停掉 Windows 自带的「就近共享」服务 CDPSvc**，否则会抢端口（TCP 5040 / UDP 5050）和同一个蓝牙 UUID，导致收发不了：

**You must stop the Windows CDPSvc service first**, or it fights this module for TCP 5040 / UDP 5050 and the same Bluetooth UUID:

```powershell
# 管理员 PowerShell / admin PowerShell
Stop-Service CDPSvc -Force
Set-Service CDPSvc -StartupType Disabled
```

> 副作用：Windows 自带的「就近共享」和「手机连接 (Phone Link)」会失效——本插件正是用来替代前者的。
> Side effect: Windows' own Nearby Sharing and Phone Link stop working; this module replaces the former.

仓库里附了 `stop-Cdpsvc.bat` 和 `restore-Cdpsvc.bat` 两个脚本，方便一键停用/恢复。

## 安装 / Install

1. 升级到 **nekodrop 2.8.0** 或更高（`bluetooth` 权限自该版本起）。
2. 双击 `.nekoplugin` 安装，或「设置 → 商店 → 从文件安装」。

1. Update to **nekodrop 2.8.0+** (the `bluetooth` permission arrived in that version).
2. Double-click the `.nekoplugin`, or install via **Settings → Store → Install from file**.

## 使用 / Usage

- **发送**：右键文件 →「用 nekodrop 发送」→ 选对方设备。
- **接收**：对方用「就近共享」发文件 → nekodrop 弹「接受 / 拒绝」→ 存到下载目录（同名文件会自动加 `(1)` 序号）。
- **通知**：发送完成/取消/被拒、接收中断/超时等结果会弹通知；不想要的话，在「设置 → 插件」里关掉本插件的 `notify` 权限即可。
- **图标合并**：同一台设备在 WiFi 与蓝牙两个通道间切换时，始终只显示一个图标。

- **Send**: right-click a file → "Send with nekodrop" → pick the device.
- **Receive**: the other side shares a file → nekodrop asks Accept / Decline → saved to Downloads (name collisions get `(1)` appended).
- **Notifications**: send/receive results toast; if you don't want them, turn off this module's `notify` permission in Settings → Plugins.
- **One icon**: a device stays a single radar entry even as it flips between WiFi and Bluetooth.

## 从源码构建 / Build from source

需要 .NET 11 SDK。本仓库把上游的 `ShortDev.Microsoft.ConnectedDevices` / `NearShare` 库源码直接引用，离线即可构建：

You need the .NET 11 SDK. The repo references the upstream `ShortDev.Microsoft.ConnectedDevices` / `NearShare` sources directly, so it builds offline:

```
dotnet publish windows-nearby-dotnet/WindowsNearby.csproj -c Release -r win-x64 --self-contained -p:PublishSingleFile=true
```

把生成的单文件 `nekodrop-windows-nearby.exe` 和 `plugin.json` 一起打进一个 zip，改名为 `.nekoplugin` 即可。

## 许可证 / License

本项目基于 [ShortDev.Microsoft.ConnectedDevices](https://github.com/nearby-sharing/android)（GPL-3.0）构建，因此同样以 **GNU General Public License v3.0** 发布。全文见 [LICENSE](LICENSE)。

This project builds on [ShortDev.Microsoft.ConnectedDevices](https://github.com/nearby-sharing/android) (GPL-3.0), so it is released under the **GNU General Public License v3.0** too. See [LICENSE](LICENSE).

## 致谢 / Acknowledgments

衷心感谢下面两个优秀的开源项目，没有它们就没有这个插件：

- **[nearby-sharing/android](https://github.com/nearby-sharing/android)**（作者 ShortDev）——提供了 `ShortDev.Microsoft.ConnectedDevices` 和 `NearShare` 这套实现 MS-CDP 的核心库（GPL-3.0）。本插件的收发逻辑都站在它的肩膀上。
- **[nekodrop](https://github.com/zheznanohana/nekodrop)**（作者 zheznanohana）——提供了插件系统、桥接协议和蓝牙/网络沙盒 API（GPL-2.0）。特别感谢作者在开发期间持续补充插件权限，让蓝牙广播和系统通知得以实现。

Thanks from the bottom of my heart to two wonderful open-source projects, without which this module would not exist:

- **[nearby-sharing/android](https://github.com/nearby-sharing/android)** (by ShortDev) — the `ShortDev.Microsoft.ConnectedDevices` and `NearShare` libraries that implement MS-CDP (GPL-3.0). All of this module's transfer logic stands on their shoulders.
- **[nekodrop](https://github.com/zheznanohana/nekodrop)** (by zheznanohana) — the plugin system, bridge protocol, and Bluetooth/network sandbox APIs (GPL-2.0). Special thanks to the author for adding plugin permissions during development, which made Bluetooth advertising and system notifications possible.
