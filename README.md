# PiDesk

Windows 下的 Pi 会话桌面面板，使用原生 Windows Terminal（WT）作为内嵌终端宿主，支持多工作区会话管理、元数据软归档、一键更新、配置/EXE 导出迁移，以及面向多代理编排的 MCP / CLI 控制接口。

## 目录结构

```text
pi-desktop/
├── src/            # WPF 桌面端源码（窗口、终端宿主、会话索引、批量归档/删除、迁移）
├── bridge/         # MCP 服务器、CLI 控制端与 Pi 终端状态扩展（发布时平铺至 out/）
├── integrations/   # Antigravity (AGY) MCP 配置模板与多会话编排技能
├── scripts/        # 构建重开与 Pi 一键更新引导脚本
├── resources/      # 应用图标与 Windows 清单
├── PiDesk.csproj   # .NET 10 WPF 项目文件
├── rebuild.cmd     # 一键编译发布并重开入口
└── LICENSE         # MIT License
```

## 使用

- 安装 Windows Terminal 与 Windows Pi 后，运行 `rebuild.cmd` 即可编译发布到 `out\PiDesk.exe` 并自动启动。
- Windows Terminal 需启用 `wt.exe` 执行别名，并开启「在标题栏显示终端标题」。
- 右侧终端直接使用 Windows Terminal 原生渲染、配色、中文输入法与剪贴板（纯截图用 Pi 的 `Alt+V`）。
- 侧栏支持搜索过滤、工作区拖拽排序、`已归档` 视图一键切换（纯软归档，不挪动 `.jsonl`，收到新消息自动恢复），以及菜单中的「批量归档/删除会话」。
- 菜单中的「一键更新 Pi」「编译并重开」「导出 EXE…」「导出配置…」「导入配置…」可直接完成工具链更新与跨机迁移。

## 构建与发布

- 顶栏「编译并重开」与根目录 [`rebuild.cmd`](rebuild.cmd) 均调用 [`scripts/rebuild.ps1`](scripts/rebuild.ps1)。
- 脚本会在 `obj\rebuild\` 暂存发布，成功后原子替换 `out\` 并重开新版，同时自动恢复正在运行的会话终端；构建日志位于 `%LOCALAPPDATA%\PiDesk\rebuild\build.log`。

## MCP / CLI 与 Antigravity (AGY) 集成

- MCP 服务入口：`out\pidesk-mcp.mjs`
- CLI 工具：`node out\pidesk-ctl.mjs <command> --json`
- Antigravity 配套模板位于 [`integrations/antigravity/`](integrations/antigravity/)：
  1. 参考 [`mcp_config.example.json`](integrations/antigravity/mcp_config.example.json) 将 `pidesk` 注册到 `~/.gemini/config/mcp_config.json`（将 `<PIDESK_DIR>` 替换为本机路径）。
  2. 将 [`skills/pidesk-orchestrator/SKILL.md`](integrations/antigravity/skills/pidesk-orchestrator/SKILL.md) 复制到 `~/.gemini/config/skills/pidesk-orchestrator/SKILL.md`（同步替换 `<PIDESK_DIR>`），即可启用 AGY 并行多会话 Pi 编排。

## License

本项目采用 [MIT License](LICENSE) 开源协议。
