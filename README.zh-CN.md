# ZeroHook 简体中文预览版（第二阶段）

> 上游同步记录：已合并上游 v1.3.9（`c68d97e`），保留第二阶段已有汉化。合并时字典包含 957 条翻译，新增着色器缓存清理、变更历史、DPC 基线、自动运行范围及通信音量优化的主要界面翻译。以下第二阶段统计为 v1.3.8 时的历史记录；当前词典共 1065 条，已补译 v1.3.9 全部 14 条更新说明、游戏模式状态、DPC 基线反馈、PCI 中断诊断提示、故障报告进度与分节标题，以及部分指南正文。Windows 图形界面尚待实机验证。

基于 [GS-ZeroHook/ZeroHook](https://github.com/GS-ZeroHook/ZeroHook)，遵循原项目 GPL-3.0 许可证及版权声明。本分支不是上游官方发行版。

## 当前汉化范围

- v1.3.8 时有 897 条内嵌翻译词条，支持简体中文、English 和自动识别 Windows UI 语言。
- 主窗口及弹窗静态文字、主要选项的 ToolTip 与风险说明、首次使用提示。
- 主要仪表盘、DLL Hook、Defender、电脑诊断的动态状态及操作进度。
- 14 项 Windows 优化的名称、说明和注意事项；拦截、恢复、排除名单选择窗口。
- 使用指南标题、入门及部分常见问题正文；电脑健康检查的卡片标题、状态及部分建议；活动日志的部分显示标签。
- C# 启动器的启动提示及两类启动错误依据 Windows UI 语言显示；启动器在主程序读取保存的语言偏好之前执行，因此暂不跟随手动语言选择。

未翻译的文本保留英文。详细动态日志、诊断报告、内置指南的全部段落、应用特定数据和 Windows 原生错误仍存在英文；软件名、服务名、路径和内部标识有意保留。当前尚未完成全量 GUI 实测和编译验证。

## 语言切换

主界面顶部选择 Auto / 自动、English 或 简体中文，保存后关闭并重新启动 ZeroHook。Auto 根据 Windows 当前 UI 区域语言选择简体中文或英文。语言设置使用原有 settings.json 保存机制。

## 更新已有本地克隆

先确认工作区无未提交改动，再切换汉化分支并快进更新：

```powershell
git switch feature/i18n-zh-cn
git pull --ff-only origin feature/i18n-zh-cn
```

首次克隆：

```powershell
git clone --branch feature/i18n-zh-cn https://github.com/zbzczmeng/ZeroHook.git
cd ZeroHook
```

## 本地检查与构建

在 Windows PowerShell 5.1 中先运行只读本地化检查：

```powershell
powershell.exe -NoProfile -File .\tools\Test-Localization.ps1 -FailOnMissingStatic
```

可使用 `-ReportPath .\localization-coverage.json` 输出扫描报告。该脚本检查 PowerShell 语法、内嵌词条、占位符及未匹配的静态界面文本，并单独测试本地化函数、英文回退和 XML 显示属性。不会启动 ZeroHook 或执行系统优化代码。静态覆盖统计并不代表完整 GUI 汉化率。

检查通过后，按照原项目构建方式运行：

```powershell
.\Build-ZeroHook.cmd
```

翻译字典内嵌在 ZeroHook.ps1，EXE 不需要额外语言文件。构建依赖原项目要求的 Windows .NET Framework/WPF 编译环境。建议关闭正在运行的旧版 ZeroHook 后重新编译，先在隔离环境检查界面和语言切换，再测试系统修改操作。

## 验证状态

远程静态检查：897 条词条，无重复键、空词条、数字占位符不匹配。327 个唯一静态文本候选中，8 个为保留品牌名、产品列表和语言选项，其余均存在词条。该统计不包含全部动态文本。

仍需执行：Windows PowerShell 5.1 语法与本地化测试、EXE 构建、不同 DPI 下的 GUI 布局测试，以及拦截、恢复、排除名单和 Auto-Run 的隔离回归测试。当前没有发布汉化 EXE。

## 分支策略

main 保持上游源码，汉化仅在 feature/i18n-zh-cn 开发；未经审核不合并。更新源指向本 Fork。内部服务名称、路径、注册表键和业务标识不作为翻译目标。
