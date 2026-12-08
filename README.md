# Win11 工具箱

面向 Windows 11 的本地系统维护工具。8 个模块，.NET 8 + WPF 单文件发布，**零外部依赖**，双击即可运行。
所有写操作先自动快照，改动可回滚；所有日志本地落盘（JSONL），不上传任何数据。

[![License](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
[![Platform](https://img.shields.io/badge/platform-Windows%2011%20x64-lightgrey.svg)]()

**下载**：[最新版本 Release](https://gitee.com/baimu-1st/Win11-Helper/releases/latest) — 取 `Win11Toolbox-vX.Y.Z.exe` 单文件即可，无需安装 .NET 运行时。

---

## 模块

| 模块 | 解决什么 | 关键做法 |
|---|---|---|
| **全局热键** | 某个快捷键按了没反应，不知道被谁占了 | 对全量热键做一次「试注册」探测，列出被占用 / 空闲 / 系统保留，指明占用进程；支持捕获新热键 |
| **右键菜单** | 菜单里塞了一堆没用的项，又不敢乱删 | 按 文件 / 所有文件与文件夹 / 文件夹 / 文件夹背景 / 驱动器 五个位置分标签管理；关闭 = 屏蔽（改键名、写 Blocked），**不删内容**，随时还原；应用包（MSIX）注册的项给出说明与详情；附带「图标叠加」体检 |
| **缩略图预热** | 资源管理器里视频 / 图片缩略图一直转圈 | 主动触发缩略图生成，按 CPU 核心数建议并发 |
| **默认程序** | 打开方式被改回去了，或被反复询问 | 查看当前关联与用户选择（UserChoice）状态，指出是什么在覆盖设置 |
| **系统优化** | 常用设置散落在控制面板各处 | 22 项一屏可见，每项显示当前档位而非模糊的「已优化」；一键应用，改前自动快照 |
| **C盘软件** | C 盘莫名变小 | 已安装程序按占用排序，另开子标签统计 `%LOCALAPPDATA%` / `%APPDATA%` / `%PROGRAMDATA%` 各软件占用，可展开到二级目录 |
| **D盘安装器** | 安装包不给选路径，被迫装在 C 盘 | 拖入安装包，识别 Inno / NSIS / MSI / InstallShield 等类型，按各自的命令行语法强制指定 `D:\` 目标；不支持改目录的包可退到目录联接 |
| **环境变量** | PATH 越来越长，重复项和死链看不出来 | 列出 PATH 全部条目，标出重复、指向不存在路径的项 |

![首页](docs/screenshots/home.png)

## 截图

| 右键菜单 | C盘软件 |
|---|---|
| ![右键菜单](docs/screenshots/context-menu.png) | ![C盘软件](docs/screenshots/cdrive.png) |

| 系统优化 | D盘安装器 |
|---|---|
| ![系统优化](docs/screenshots/optimize.png) | ![D盘安装器](docs/screenshots/installer.png) |

## 使用

1. 从 [Releases](https://gitee.com/baimu-1st/Win11-Helper/releases) 下载 `Win11Toolbox-vX.Y.Z.exe`；
2. 双击运行。**不需要安装，不需要管理员权限**——只有真正写 `HKLM` / 改系统级设置时才会弹一次 UAC；
3. 数据都在 exe 同目录的 `data\`：`data\logs\`（JSONL 日志）、`data\snapshots\`（注册表快照）、`data\tmp\`（临时文件）。删掉 `data\` 等于恢复出厂状态。

### 安全约定

- 任何写注册表 / 改系统设置的动作，**先快照后写入**，快照可在对应页面回滚；
- 屏蔽右键菜单项只做「改名 / 打标记」，不删除任何注册表内容；
- 提权走独立的 UAC 通道，取消即原样返回，不静默降级、不重试；
- 全程无网络请求，不收集任何使用数据。

> 仍然建议在批量操作前手动建一个系统还原点。工具再小心，也不如一份还原点可靠。

## 系统要求

- Windows 11（x64）。Windows 10 21H2 及以上大部分功能可用，个别模块（新版右键菜单、应用包管理）依赖 Win11 的组件；
- 无需安装 .NET 运行时（单文件自包含打包）。

## 从源码构建

需要 .NET 8 SDK。

```bash
git clone https://gitee.com/baimu-1st/Win11-Helper.git
cd Win11-Helper
dotnet publish src/Win11Toolbox -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:EnableCompressionInSingleFile=true -o build/out
```

产物 `build/out/Win11Toolbox.exe` 即单文件可执行。调试构建额外带开发期命令：
`--selftest`（自检）、`--ctxdump`（右键菜单取证）、`--shot`（页面截图），Release 包不包含。

## 目录结构

```
src/Win11Toolbox/    主程序（.NET 8 / WPF）
  Modules/           八个功能模块，每个一个文件，互不调用
  Core/              注册表、提权、快照、日志、配置等基础设施
  Shell/             主窗口、导航、状态条、模块契约
  UI/                主题、控件工厂、对话框
  Dev/               开发期工具（自检 / 取证 / 截图），仅 Debug
docs/                需求文档、开发交接、各版本更新说明、截图
tools/               辅助脚本与探针程序
design/              原型与图标源文件
```

新增模块只需在 `Shell/ModuleBase.cs` 的 `ModuleHost.All` 加一行，首页卡片、导航、设置入口、状态条会自动出现。

## 已知限制

- 右键菜单里由应用包（MSIX / 稀疏包）声明的项，注册表中没有对应键，工具内**无法单独关闭**，只能给出说明与包名——这是 Win11 新菜单机制决定的；
- 应用包项无法取到具体菜单文字（清单里只有 Id），显示的是推断名；
- D盘安装器一次只处理一个包，不校验安装包签名；加壳 / 自解压的包可能识别不出类型，此时退化为目录联接方案；
- 目录联接方案下卸载软件前需要先解除联接，否则卸载程序可能在 C 盘留下空目录。

## 许可证

[MIT](LICENSE) © 2026 baimu-1st
