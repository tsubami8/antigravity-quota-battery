# Antigravity 额度电池 (Antigravity Quota Battery)

一个专为 **Windows 版 Google Antigravity App**（非 IDE）设计的轻量原生插件：在聊天输入框底部的「权限预设」按钮左侧显示 **两节横置电池**，分别代表 **5h 额度** 和 **周额度**，点击弹出与原生上下文圆环一致风格的详情卡片。

- **零侵入合规实现**：不修改 Antigravity 客户端文件、不开远程调试端口（CDP），通过官方 `agy usage --json` 查询额度，通过 Windows 只读 UI 自动化（UIA）定位底部按钮。
- **插件化自动托管**：打包为标准 Antigravity Sidecar 插件，**不在任务栏和系统托盘留图标**，随 Antigravity App 自动启停，可在「插件 → 已安装」里随时开关。

## 核心功能

- **两节横置电池**：左电池显示 `5h` 剩余额度，右电池显示 `周` 剩余额度，左侧带实时百分比；电量按三档自动变色（≥50% 绿、20%–49% 橙、<20% 红）。
- **自动贴靠 & 逐级自适应折叠**：
  - 默认自动贴靠在「权限预设」按钮左侧 `8px` 并垂直居中，以「权限按钮最左侧 − 模型选择按钮最右侧」为可用空白宽度。
  - 窗口变窄或打开上下文圆环导致空间不足时，按 **`5h/周标签 → 百分比数字 → 周额度电池`** 的顺序自动逐级隐藏，最窄仅保留一节 `5h` 电池；拉宽后自动恢复。
- **详情卡片**：点击电池弹出与原生上下文指示器一致的 `用量` 面板，显示 `Gemini Models` 与 `Claude and GPT models` 的剩余百分比、圆环进度与 `Resets in ...` 倒计时。
- **原生级交互体验**：
  - **非置顶层级**：仅叠加在 Antigravity 窗口正上方，不遮挡输入法候选框、悬浮提示或详情卡片；切到其他软件时不会主动隐藏。
  - **设置弹窗联动**：打开「设置」时留在原位并叠上半透明暗化遮罩 + 点击穿透（点到它也能直接关闭设置）；切到插件页等无输入框页面时自动隐藏。
  - **低延迟跟随**：基于 Win32 `SetWinEventHook` 实时窗口回调、UIA `CacheRequest` 批量缓存、按钮引用直读快路径与焦点事件触发。
  - **便捷控制**：支持「默认位置 / 锁定位置 / 5h·周标签 / 深浅色外观」，也可直接左键拖动到自定义位置（自动记忆相对偏移，不抢输入框焦点）。

## 快速安装（推荐）

1. 前往 **[Releases](https://github.com/tsubami8/antigravity-quota-battery/releases/latest)** 下载压缩包：
   - **`AntigravityQuotaBattery-v1.3.0-win-x64-standalone.zip`**（**推荐**：零依赖独立版，无需预先安装 .NET 运行时）
   - `AntigravityQuotaBattery-v1.3.0-win-x64-lite.zip`（轻量版，体积小，需本机已安装 .NET 8 Desktop Runtime）
2. 解压压缩包后，双击运行 **`一键安装.cmd`**。
   - 安装脚本会自动将插件写入 `%USERPROFILE%\.gemini\config\plugins\antigravity-quota-battery` 并生成适配当前电脑用户的 `sidecar.json`。
   - 若电脑尚未安装官方 `agy` CLI，脚本会询问是否自动安装（安装后通常会自动复用 Antigravity App 登录态；若提示未登录，点击详情卡片里的「打开终端登录 agy」完成一次登录即可）。
3. **重启一次 Antigravity App**，插件即会自动生效。

## 卸载

解压包内双击运行 **`一键卸载.cmd`** 即可停止进程并移除插件目录（可选是否清理 `%APPDATA%\AntigravityQuotaBattery` 中的个人偏好）。

## 环境要求

- Windows 10 / 11（64 位）
- Google Antigravity App（桌面端）
- 官方 `agy` CLI（安装脚本可自动引导安装）

## 从源码构建

需要 .NET 8 SDK（Windows）：

```powershell
# 轻量版发布
dotnet publish -c Release -r win-x64 --self-contained false -p:DebugType=none -p:DebugSymbols=false -o dist\publish-lite

# 零依赖独立单文件版发布
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -p:DebugSymbols=false -o dist\publish-standalone
```

## 开源协议

[MIT License](LICENSE)
