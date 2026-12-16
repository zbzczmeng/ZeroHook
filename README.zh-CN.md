# ZeroHook v1.4.1 简体中文版

本分支基于 [GS-ZeroHook/ZeroHook](https://github.com/GS-ZeroHook/ZeroHook)，保留原项目的版权声明和 GPL-3.0 许可证。中文改动维护在 `feature/i18n-zh-cn`，属于社区分支。

## 启动和切换语言

已构建的 EXE 内嵌脚本和翻译词库。双击对应的 `ZeroHook.exe` 即可启动，无需另外放置翻译文件。更新源代码后，已有的 EXE 仍使用构建时的脚本。

要直接运行工作区里的最新版，请在仓库根目录打开 Windows PowerShell 5.1，执行以下命令。

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\ZeroHook.ps1
```

主窗口右上角可选“自动”、English 或“简体中文”。选择会保存在原有的 `settings.json` 中，关闭并重新打开程序后生效。启动画面和启动器错误提示也会读取语言偏好。选择自动或无法读取偏好时，程序根据 Windows 的界面语言选择简体中文或英文。

## 构建独立的 EXE

要保留仓库根目录的程序，可以在仓库根目录指定另一个输出位置。

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Build-ZeroHook.ps1 -OutputFile .\out\zh-CN-review\ZeroHook.exe
```

构建完成后打开 `out\zh-CN-review\ZeroHook.exe`。再次构建到同一路径前，请关闭正在使用该输出文件的实例。使用默认的 `Build-ZeroHook.cmd` 或不指定输出路径时，构建目标是根目录下的 `ZeroHook.exe`。

## 汉化范围

- 六个主标签页及对话框，包括后台与覆盖层拦截、实时 DLL 钩子、Defender 排除项、中断亲和性、电脑诊断和 Windows 错误。
- 首次使用、操作确认、悬停提示、进度、状态、活动日志、自动运行、启动器和配置导入导出。
- 游戏模式、游戏控制器、RGB 灯光保护、超频与降压工具、着色器缓存、显卡设置和 Windows 优化。
- 电脑健康检查、DPC 与延迟报告及基线对比、MSI 模式、网络 RSS、系统扫描说明和错误报告。
- 使用指南、帧率开销、更新日志和变更历史。变更历史按原文分类，支持中文和英文关键词搜索，查看历史不会改写已有记录。

保留产品名、游戏名、技术缩写、进程和服务名、文件路径、注册表键、事件代码及其他需要与系统核对的标识。Windows、驱动及第三方软件直接提供的错误消息，外部版本说明中词库尚未收录的文字，以及原始诊断和导出数据字段可能仍显示英文。语言切换不改变这些标识。

## 检查翻译

在仓库根目录运行本地化检查。脚本仅读取源代码并加载选定的显示函数，不启动主程序或执行系统优化。

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\tools\Test-Localization.ps1 -FailOnMissingStatic
```

添加 `-ReportPath .\localization-coverage.json` 可将结果保存为 JSON。检查覆盖 PowerShell 语法、词库重复项、格式占位符和参数数量、XAML 显示属性、语言选择及英文回退、内置更新说明、变更历史格式，以及部分实时状态和错误提示。

本次 v1.4.1 检查包含 7,932 个唯一词条、468 个静态界面文本候选、1,953 处带格式参数的文案、31 个版本的 432 条更新说明及 103 种变更历史格式。静态检查不代表所有硬件组合和系统错误均已在实机上触发。

## 更新源码

首次获取已发布到远端的汉化分支，可执行以下命令。

```powershell
git clone --branch feature/i18n-zh-cn https://github.com/zbzczmeng/ZeroHook.git
cd ZeroHook
```

已有克隆可在保存本地修改后，切到汉化分支并快进更新。

```powershell
git switch feature/i18n-zh-cn
git pull --ff-only origin feature/i18n-zh-cn
```

应用内更新检查使用 `zbzczmeng/ZeroHook` 的发布版本。本地尚未发布的改动，需要通过工作区脚本或从该工作区重新构建的 EXE 使用。
