# BetterGI Win7 适配版 · 云端 AI 玩原神

把 BetterGI 0.67.0 适配到 **Windows 7**（.NET Framework 4.8 / net48 构建），保留原版 GUI 菜单结构，新增**云端 AI 自定义供应商 + 网易云游戏虚拟按键自动识别**，在 Win7 上用 AI 玩原神。

## 功能

- **云端 AI 自定义供应商**：任意 OpenAI 兼容端点 / API Key / 模型 / 系统提示词
- **虚拟按键识别**：在网易云游戏画面上框选用户配置附着的虚拟按键（普攻/跳跃等），本地 NCC 模板匹配每 100ms 一轮（纯 CPU，不耗 token）
- **AI 执行循环**：BitBlt 截图（Win7 兼容）→ 本地识别 → 云端 AI 宏观决策（4 秒一次省 token）→ SendInput 点击（毫秒级）
- **原版 GUI 保留**：主窗口菜单结构（文件/设置/工具/关于）完整保留

## 使用步骤

1. Windows 7 SP1（安装 [.NET Framework 4.8](https://dotnet.microsoft.com/download/dotnet-framework/net48)）
2. 解压分发包，运行 `BetterGI.exe`
3. AI 页面左上选网易云游戏客户端窗口
4. 填写云端 AI 供应商配置（endpoint / API Key / 模型）
5. 点"截图并框选虚拟按键"，在画面上拖框选取虚拟按键（可多个）
6. 点"开始 AI 运行"

## 为什么省 token 又反应快

- 本地识别每 100ms 一轮（不耗 token），云端 AI 每 4 秒一次宏观决策，截图压缩到 512px 再发
- 实时反应靠本地按键识别 + SendInput（1ms 级），AI 只定方向

## 构建说明

本仓库为 **net48（Win7 兼容）**构建，从 BetterGI 0.67.0 源码改造：自动连招/自动钓鱼/自动副本等依赖 .NET 8/10 专属库的功能不可用（菜单保留、功能降级）。

```bash
# 从源码编译
dotnet build -c Release
# 输出：bin/Release/net48/BetterGI.exe
```

MIT 协议（延续 BetterGI 原版协议）。
