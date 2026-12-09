# ZeroHook 简体中文预览版

基于 [GS-ZeroHook/ZeroHook](https://github.com/GS-ZeroHook/ZeroHook)，遵循原项目 GPL-3.0 许可证及版权声明。

## 当前状态

本分支提供第一阶段界面汉化：319 条内嵌翻译资源、主窗口与弹窗的静态界面文字、部分动态状态和提示。未覆盖的文字保留英文。诊断报告、帮助全文、详细日志和 C# 启动器尚未全面汉化。

## 语言切换

主界面顶部选择 Auto / 自动、English 或 简体中文，保存后关闭并重新启动 ZeroHook。Auto 根据 Windows 当前 UI 区域语言选择简体中文或英文。语言设置使用原有 settings.json 保存机制。

## 本地构建

在 Windows 克隆本分支后，使用原项目的 Build-ZeroHook.ps1 构建流程（Windows PowerShell 5.1）。翻译字典内嵌于 ZeroHook.ps1，无须部署外部语言文件。

```powershell
git clone --branch feature/i18n-zh-cn https://github.com/zbzczmeng/ZeroHook.git
cd ZeroHook
powershell.exe -NoProfile -File .\Build-ZeroHook.ps1
```

构建脚本需要原项目要求的编译环境。此预览尚未在 Windows 上编译或运行验证，不建议直接替换正在使用的版本。

## 验证清单

- PowerShell 5.1 解析脚本无错误，构建 EXE 成功。
- 自动、英文及简体中文模式可切换，重启后设置保持。
- 所有主标签页和弹窗可打开；在不同 DPI 下无文字截断。
- 拦截、恢复、排除名单及自动运行逻辑在隔离测试机上保持原有行为。
- 更新检查仅指向 Fork 的发布版本；当前未发布汉化安装包。

## 分支策略

main 保持上游源码，汉化仅在 feature/i18n-zh-cn 开发；未经审核不合并。内部服务名称、路径、注册表键和业务标识不作为翻译目标。
