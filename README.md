# PC Refresh 自助换机迁移助手

PC Refresh 是一个面向 Windows 新旧电脑换机的数据迁移工具。当前真实交付链路为“旧机 AgentDesktop + 新机 Client”两个桌面程序，不部署 Web 管理端，不安装 Windows Service，不再使用 USMT。

## 当前结构

- `src/PCRefresh.AgentDesktop`
  - 旧电脑运行的桌面程序。
  - 内嵌 Agent HTTP API。
  - 显示设备信息、网络地址、6 位配对码、连接状态、传输状态和运行日志。
  - `AgentCore` 存放内嵌 Agent 的扫描、清单、传输、状态和配对码逻辑。
- `src/PCRefresh.Client`
  - 新电脑运行的主程序。
  - 启动后自动执行新机检查。
  - 连接旧机 AgentDesktop，完成扫描、选择、传输和恢复。
  - 迁移审计日志只写入新电脑本地文件。
- `src/PCRefresh.Shared`
  - Client 与 AgentDesktop 共享的 DTO、枚举、网络配置和迁移契约。
- `scripts`
  - 开发、发布、打包、防火墙和验收脚本。
- `artifacts`
  - 发布和交付包生成目录，属于生成物，可删除后重新生成。

已退役并从当前交付链路移除：

- `PCRefresh.AdminApi`
- 独立发布的 `PCRefresh.Agent.exe`
- Windows Service 安装、卸载、状态管理脚本
- 集中式 Web 管理后台
- 远程日志上报模块
- USMT 检测、准备和执行链路

## 开发机启动

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\start-dev.ps1
```

该脚本启动：

- AgentDesktop：旧机端界面，内嵌 Agent，默认 `http://127.0.0.1:9527`
- Client：新机端主程序

本地 Agent 健康检查：

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\test-local-agent.ps1
```

停止本地测试进程：

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\stop-local-apps.ps1
```

## 发布

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\publish-self-contained.ps1
```

发布产物：

```text
artifacts\publish\win-x64\AgentDesktop\PCRefresh.AgentDesktop.exe
artifacts\publish\win-x64\Client\PCRefresh.Client.exe
```

运行已发布版本：

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\start-published-local.ps1
```

## 生成交付包

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\package-delivery.ps1 -PublishFirst
```

交付包输出：

```text
artifacts\delivery\PCRefresh-版本-时间
```

交付包结构：

```text
OldPC-AgentDesktop
NewPC-Client
scripts
docs
Field-Quick-Start.md
```

当前交付包不包含：

- `OldPC-Agent`
- `AdminApi`
- `install-services.*`
- `uninstall-services.*`
- `status-services.*`

## 旧电脑运行

运行：

```text
OldPC-AgentDesktop\PCRefresh.AgentDesktop.exe
```

默认端口：

```text
9527
```

健康检查：

```text
http://旧电脑IP:9527/health
```

配对码接口：

```text
http://旧电脑IP:9527/pairing-code
```

AgentDesktop 关闭窗口时会停止内嵌 Agent 并退出进程，不保留托盘后台。

## 新电脑运行

运行：

```text
NewPC-Client\PCRefresh.Client.exe
```

连接地址：

```text
http://旧电脑IP:9527
```

连接时输入旧电脑 AgentDesktop 显示的 6 位配对码。

## 当前功能

- 新机自动检查系统和 Office 激活状态，并以中文日志展示。
- 新机优先选择当前已连接、正在使用的有线网卡 IP。
- 支持直连场景下的 Agent 自动发现和手动指定旧机 IP/端口。
- 用户数据迁移项可勾选，支持双击打开树状视图并精细排除。
- 磁盘数据支持展开目录、精细排除和目标路径设置。
- “开始传输”按钮支持开始、暂停、继续。
- 传输支持并行下载、小文件批量传输、异步 IO 和断点续传。
- Chrome/Edge 收藏夹自动恢复，不迁移浏览器密码。
- Outlook 签名和 PST 自动恢复，OST 不迁移。
- 本地审计日志记录启动、检查、连接、扫描、传输、恢复和异常。

## 本地审计日志

新电脑日志目录：

```text
%LOCALAPPDATA%\PCRefresh\Logs
```

审计日志：

```text
client-audit-YYYYMMDD.jsonl
```

## 防火墙

旧电脑开放 Agent 端口：

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\configure-firewall.ps1
```

限制来源网段：

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\configure-firewall.ps1 -RemoteAddress 192.168.1.0/24
```

移除规则：

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\remove-firewall.ps1
```

## 验收

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\validate-deployment.ps1
```

要求防火墙规则存在：

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\validate-deployment.ps1 -RequireFirewall
```

更多说明：

- `项目目录结构说明.md`
- `需求规格说明书.txt`
- `项目阶段记录.md`
