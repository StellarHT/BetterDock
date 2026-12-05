# BetterDock

BetterDock 是一个面向 **Windows 11** 的桌面 Dock，用 WPF (.NET 8) 实现，还原 Windows 11 任务栏的外观与交互，并集中在屏幕底部居中显示。应用启动后会隐藏系统任务栏，退出时自动恢复。

<p align="center">
  <img src="Assets/AppIcon.png" width="120" alt="BetterDock icon" />
</p>

## 功能特性

- **Win11 风格 Dock**：透明分层窗口 + 极淡灰底 + 深色细描边，壁纸可透出。
- **开始按钮**：点击发送 `Win`，打开系统开始菜单。
- **搜索框**：跟随系统「设置 → 个性化 → 任务栏 → 任务栏项 → 搜索」的设置（隐藏 / 仅图标 / 搜索框 / 图标和标签）；点击打开 Windows 搜索，再点一次收起。
- **任务视图**：跟随系统任务视图开关显示，图标与 Win11 任务栏一致；点击打开任务视图（`Win + Tab`）。
- **应用图标**：固定应用与运行中应用合并显示，带运行状态指示条；支持 UWP 应用（如“设置”）的正确图标。
- **窗口切换**：
  - 单窗口应用：已在前台时点击最小化，否则恢复/激活；
  - 多窗口应用：优先激活当前前台窗口，否则恢复最小化窗口；
  - 自动处理“最小化时隐藏”或隐藏在托盘的应用窗口。
- **实时预览**：悬停图标显示 DWM 缩略图，右上角叉号可关闭对应窗口。
- **Aero Peek**：悬停缩略图时全屏预览，非全屏窗口会以桌面作为背景。
- **拖拽排序**：左键长按图标约 0.4 秒进入拖拽，实时调整图标顺序，松手后自动保存。
- **右下角托盘**：
  - `^` 图标打开系统“隐藏的图标”面板（`Win + B` → `Enter`）；
  - 笔记本显示电池状态，台式机不显示；
  - 网络图标区分无网络 / WLAN / 以太网；
  - 时钟跟随系统“显示秒”的设置。
- **自动隐藏**：主屏有最大化/全屏窗口时 Dock 自动收起，鼠标移到屏幕底部热区可唤出。
- **自适应**：分辨率/DPI 变化后自动重新吸附到底部居中。
- **开机自启动**：右键菜单可开关。

## 系统要求

- Windows 11（仅适配 Win11，不包含 Win10 兼容代码）
- [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0)（开发需要 .NET 8 SDK）
- 管理员权限：程序清单为 `requireAdministrator`，双击会弹出 UAC。提权后才能正常激活/关闭任务管理器等更高权限窗口。

## 构建与运行

Releases 的 *.zip 中包含 BetterDock.exe 等其它构建文件，可直接运行 BetterDock.exe。
```powershell
# 在仓库根目录执行
dotnet build -c Release
```

构建完成后，可直接运行根目录的 `BetterDock.exe`（构建会自动把启动所需文件复制到根目录）。

如果 BetterDock 正在运行，根目录的 exe 会被占用，可跳过根目录复制：

```powershell
dotnet build -c Release -p:SkipRootCopy=true
```

> 提示：如果 Windows 资源管理器仍显示旧图标，是系统图标缓存导致的，重启资源管理器或重新登录即可。

## 使用说明

- **右键 Dock 空白处**：刷新图标、重新加载固定应用、打开配置文件目录、切换开机自启动、退出 BetterDock（恢复系统任务栏）。
- **右键应用图标**：启动新实例、关闭全部窗口、从 Dock 取消固定等。
- **拖拽排序**：按住图标约 0.4 秒后移动鼠标；松手保存顺序。
- **退出**：右键 Dock → “退出 BetterDock（恢复系统任务栏）”。

## 配置文件

配置保存在：

```
%LOCALAPPDATA%\BetterDock\config.json
```

示例：

```json
{
  "PinnedApps": [
    {
      "Name": "文件资源管理器",
      "Target": "C:\\Windows\\explorer.exe",
      "Arguments": null
    }
  ],
  "IconOrder": [
    "C:\\Windows\\explorer.exe",
    "C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe"
  ]
}
```

- `PinnedApps`：固定到 Dock 的应用。
- `IconOrder`：拖拽排序后保存的图标顺序（按可执行文件路径）；不存在时使用默认顺序（固定应用优先，运行中应用按名称排序）。

## 项目结构

```
BetterDock/
├─ Assets/            应用图标（ico / png）
├─ Interop/           Win32 P/Invoke 声明
├─ Models/            窗口、Dock 项、配置等数据模型
├─ Services/          窗口枚举与激活、图标提取、Dock 数据、任务栏、托盘、配置、自启动等
├─ UI/                主 Dock、缩略图预览、Aero Peek、托盘窗口
├─ App.xaml(.cs)      应用入口
├─ BetterDock.csproj  项目文件
└─ app.manifest       管理员权限 / Per-Monitor V2 DPI 声明
```

## 版本

当前版本：**v1.1.0**
