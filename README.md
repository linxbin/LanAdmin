# LanAdmin · 智域终端

轻量级局域网终端管理系统，适用于企业办公、学校机房、培训机构、网吧等场景。无需云服务器，纯内网部署，支持设备注册、在线状态监控、分组管理和关机提醒。

---

## 功能特性

- **设备自动注册** — 客户端首次连接即上报主机名、IP、MAC、当前用户、操作系统等信息
- **在线/离线检测** — 心跳 30 秒，离线阈值 90 秒，实时掌握设备状态
- **设备分组** — 创建、重命名、删除分组，支持单台和批量分配
- **MAC 地址关联** — 重装系统或重装 Agent 后，通过 MAC 地址自动合并设备记录
- **事件日志** — 记录注册、上线、离线、分组变更、关机提醒等事件
- **关机阈值管理** — 可按设备配置运行天数阈值（默认 7 天，范围 1–3650 天）
- **自动关机提醒** — 设备运行时间超过阈值时，自动弹窗提醒用户关机（每天一次）
- **手动关机提醒** — 管理员可向选中设备即时推送关机提醒弹窗
- **Agent 远程升级** — 管理端发布升级包并批量推送，离线设备上线后继续执行，支持下载校验和状态回报
- **打印审计** — Agent 监听本机打印队列，上报文档名称及按任务选择的彩色/黑白页数，支持断线补报和汇总查询
- **设备搜索** — 按主机名或 Agent ID 搜索设备

## 系统架构

```
┌────────────────────┐
│  LanAdmin Console   │   WPF 桌面管理客户端
│  (管理界面)          │
└────────┬───────────┘
         │  HTTP REST API
         ▼
┌────────────────────┐
│  LanAdmin Server    │   ASP.NET Core，以 Windows 服务运行
│  (服务端)            │
└────────┬───────────┘
         │  WebSocket
         ▼
┌────────────────────┐
│     LanAgent        │   Worker Service，以 Windows 服务运行于每台被管终端
│  (客户端代理)        │
└────────────────────┘
```

## 技术栈

| 组件 | 技术 |
|---|---|
| 语言 | C# / .NET 8 |
| 服务端 | ASP.NET Core (Kestrel)，Minimal APIs |
| 管理客户端 | WPF (.NET 8 Windows) |
| 客户端代理 | .NET 8 Worker Service + Windows Forms（弹窗通知） |
| 数据库 | SQLite |
| 通信协议 | REST API（Console ↔ Server）、WebSocket（Agent ↔ Server） |
| 安装包 | Inno Setup |
| 服务管理 | Windows Service API |

## 项目结构

```
LanAdmin/
├── LanAdmin.sln                      # Visual Studio 解决方案
├── PRD.md                            # 产品需求文档
├── DEPLOY.md                         # 部署指南
├── src/
│   ├── LanAdmin.Contracts/           # 共享 DTO、协议定义、枚举
│   ├── LanAdmin.Server/              # ASP.NET Core 服务端
│   ├── LanAdmin.Console/             # WPF 管理客户端
│   ├── LanAgent/                     # 客户端代理（含通知弹窗）
│   └── LanAdmin.SetupWorker/         # 安装辅助工具（服务注册、配置）
├── scripts/                          # PowerShell 构建/发布脚本
├── installer/inno/                   # Inno Setup 安装脚本
└── artifacts/                        # 构建产出（发布二进制、安装包）
```

## 快速开始

### 环境要求

- Windows 10/11
- .NET 8 SDK
- Visual Studio 2022（推荐）

### 开发调试

```bash
# 克隆仓库
git clone <repo-url>
cd LanAdmin

# 使用 Visual Studio 打开解决方案
# 或命令行构建
dotnet build LanAdmin.sln
```

启动顺序：先运行 Server，再运行 Console 或 Agent。

### 生产部署

1. **构建安装包**（需安装 [Inno Setup](https://jrsoftware.org/isinfo.php)）：

   ```powershell
   .\scripts\build-inno-server.ps1 -ServerBaseUrl "http://192.168.1.10:5000"
   ```

2. **在服务器上安装** `LanAdminServerSetup.exe`，按提示配置监听地址等，安装后可在控制台「数据管理」迁移数据库

3. **安装完成后**，配置好的 Agent 安装包会自动导出至：
   ```
   C:\Program Files\LanAdmin\agent-package\LanAgentSetup.exe
   ```

4. **在终端上安装** Agent（支持静默安装）：
   ```powershell
   LanAgentSetup.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART
   ```

5. **打开 LanAdmin Console** 即可开始管理设备

### 统一版本管理

每次发版只修改根目录 Directory.Build.props 的 Version 值，使用主版本.次版本.修订号。Server、Console、Agent 构建时自动继承，安装包从对应的程序文件读取版本。运行 scripts/build-inno-server.ps1 会同时重新构建两个安装包。

### Agent 远程升级

1. 使用统一版本号构建新版 Agent 安装包：

   ```powershell
   .\scripts\build-inno-agent.ps1 `
     -ServerBaseUrl "http://192.168.1.10:5000"
   ```

2. 在 Console 的“Agent 升级”区域点击“选择升级包…”，确认自动识别的版本后发布 `artifacts\installer\LanAgentSetup.exe`。
3. 在设备列表中勾选目标设备，点击“推送到选中设备”。
4. Agent 会下载并校验 SHA-256，静默安装后重启服务并回报执行状态。

服务端核对安装包版本。离线设备显示“等待上线”，上线后检查版本。在线 5 分钟未响应或执行阶段 30 分钟无进展会超时。选中失败、超时或失效的任务，点击“重新推送”即可下发当前发布版本。低于 1.1 的 Agent 需要手动安装新版。升级安装会保留终端现有的 `appsettings.json`。

> 构建产物为 `win-x64` 自包含发布，目标机器无需安装 .NET 运行时。

## API 端点

| 方法 | 路径 | 说明 |
|---|---|---|
| GET | `/api/devices` | 查询设备列表（支持搜索） |
| DELETE | `/api/devices/{id}` | 删除设备 |
| POST | `/api/devices/{id}/assign-group` | 分配设备到分组 |
| POST | `/api/devices/assign-group-batch` | 批量分配分组 |
| POST | `/api/devices/{id}/shutdown-threshold` | 设置关机阈值 |
| POST | `/api/devices/shutdown-threshold-batch` | 批量设置关机阈值 |
| POST | `/api/devices/prompt-shutdown-reminder-batch` | 手动发送关机提醒 |
| POST | `/api/devices/request-agent-update-batch` | 批量下发 Agent 升级任务 |
| GET | `/api/agent-updates/latest` | 查询当前发布的 Agent 版本 |
| POST | `/api/agent-updates/package?version={version}` | 上传 Agent 安装包 |
| GET | `/api/agent-updates/package/{version}` | 下载 Agent 安装包 |
| GET | `/api/agent-updates/status` | 查询设备升级状态 |
| GET | `/api/print-audits/summary` | 查询打印页数汇总 |
| GET | `/api/print-audits` | 查询打印审计明细 |
| GET | `/api/events` | 查询事件日志 |
| GET | `/api/groups` | 查询分组列表 |
| POST | `/api/groups` | 创建分组 |
| PUT | `/api/groups/{id}` | 重命名分组 |
| DELETE | `/api/groups/{id}` | 删除分组 |
| GET | `/api/bootstrap/agent` | Agent 引导端点 |
| WS | `/ws/agent` | Agent WebSocket 连接 |

## 配置参考

### 服务端 (`src/LanAdmin.Server/appsettings.json`)

```json
{
  "Database": { "Path": "data/lanadmin.db" },
  "Agent": {
    "OfflineThresholdSeconds": 90,
    "HeartbeatSeconds": 30
  },
  "Bootstrap": { "ServerBaseUrl": "http://0.0.0.0:5000" },
  "Kestrel": { "Endpoints": { "Http": { "Url": "http://0.0.0.0:5000" } } }
}
```

### 客户端代理 (`src/LanAgent/appsettings.json`)

```json
{
  "Bootstrap": {
    "ServerBaseUrl": "http://127.0.0.1:5000",
    "EndpointPath": "/api/bootstrap/agent"
  },
  "Agent": { "HeartbeatSeconds": 30 }
}
```

### 管理客户端 (`src/LanAdmin.Console/appsettings.json`)

```json
{
  "Console": { "ServerBaseUrl": "http://localhost:5000" }
}
```

## 文档

- [产品需求文档 (PRD.md)](PRD.md)
- [部署指南 (DEPLOY.md)](DEPLOY.md)

## 许可证

本项目暂未指定开源许可证。

## 1.3.0 服务端数据管理

- Server 的数据根目录为 `%ProgramData%\LanAdmin\Server`。首次安装使用 Data\lanadmin.db；以后以 storage.json 为准。卸载会尝试备份并保留数据及配置。请另外保存一份异机备份，尤其在升级旧版或更换服务器前。
- 旧版建议在原安装目录覆盖升级。首次启动从旧 appsettings.json 的 Database.Path 或 server\data\lanadmin.db 识别旧库，先备份再复制。Database.Path 仅用于识别旧库。多个候选库、自定义旧库缺失或已登记的库不可用时，先停服核对路径和权限，保留所有原件，勿删除 storage.json 强制初始化。旧版已卸载且换过安装目录时，请先找回原库及配套日志文件；新版本无法重建已删除的记录。
- 在服务器本机打开 Console 的「数据管理」即可使用。数据管理接口仅接受本机回环连接，服务监听地址需包含 127.0.0.1。
- 点击「修改」选择本机固定磁盘上的受限目录，确保服务账户可读写并留足备份及副本空间。操作期间数据库请求会等待。目标同名文件不会覆盖。恢复会切换至同目录新文件，所有表回到备份时点；可选恢复前备份撤销。旧文件保留，确认后由管理员归档。修改备份目录会同时迁移已有备份，出现同名冲突则取消。备份管理表格支持单独恢复或删除。数据库不包含升级安装包、升级任务文件或弹窗背景图片。
- 默认服务器时间每天 02:00 自动备份，错过后当天补做，仅清理超过 30 天的自动备份。手动及操作前备份需自行归档。打印审计和设备事件随数据库统一备份、恢复，保留天数仅针对自动备份文件。操作日志见 operations.log。
- 开发测试请用独立的 Database__StorageRoot 和端口。构建 Debug 后在仓库根目录执行 python scripts/test-storage.py（Windows，约一分钟），使用临时副本验证迁移、备份、恢复与重启。
