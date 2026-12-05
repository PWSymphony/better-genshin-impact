# BetterGI Agent CLI

Codex、Claude Code 和其他能调用终端的 Agent 可以通过 `bettergi-cli` 操作正在运行的 Windows 主实例。CLI 把请求交给 BetterGI 的本机服务，任务依然由 Pulonia 负责校验、排队和执行。

## 在 Windows 上启用

下载 GitHub Release 中的 `BetterGI-*-windows-x64.zip` 后解压。解压得到的 `BetterGI` 目录中包含 `BetterGI.exe` 和 `bettergi-cli.exe`。发布包自带 .NET 运行时。

1. 启动 `BetterGI.exe`，在「软件设置 → 本机外部访问服务」中打开「Agent CLI」，重启 BetterGI，再复制访问令牌。

2. 在解压后的 `BetterGI` 目录打开准备启动 Agent 的 PowerShell，设置环境变量后检查连接。端口使用默认值 `30648`，自定义后用 `$env:BETTERGI_PORT` 指定。

   ```powershell
   $env:BETTERGI_TOKEN = (Get-Clipboard -Raw).Trim()
   $cli = (Resolve-Path .\bettergi-cli.exe).Path
   & $cli health
   & $cli --help
   ```

令牌允许调用方修改功能开关、创建计划和提交已保存计划，包括含脚本的计划。把令牌留在受信任的 Agent 进程环境中。令牌重新生成后，更新环境变量并重新启动相应的 Agent 进程。

从源码构建时，请使用同一版本的 BetterGI 主程序。在仓库根目录运行以下命令可生成独立的 Windows CLI。

```powershell
dotnet publish .\BetterGenshinImpact.Cli\BetterGenshinImpact.Cli.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o .\BetterGenshinImpact.Cli\bin\publish
```

## Agent 工作流

可以先给 Agent 一条指令，例如「用 BetterGI CLI 找到自动钓鱼，按默认参数创建并预览一份计划，把准备执行的节点告诉我。把自动拾取打开，等我说开始再运行计划。」

| 命令 | 结果 |
| --- | --- |
| `health`、`version` | 当前主实例健康状态和版本 |
| `tasks list` | 支持创建进计划的内置任务，以及各任务的 `parameterSchema`、`defaultParameters` |
| `plans list` | 已保存计划的稳定 ID、名称和入口修订号，以及不可读取的文件名 |
| `plans create <file.json>` | 按文件顺序创建使用内置任务的计划并返回 ID |
| `plans preview <plan-id>` | 按顺序列出预计的执行和跳过结果，返回 `planRevision` |
| `runs start <plan-id> <plan-revision>` | 核对入口计划修订号后提交给主实例，返回 `runId` |
| `runs list`、`runs status <run-id>` | 查看最近 50 次运行，或查询指定运行的最新状态 |
| `runs cancel <run-id>` | 请求取消，通过 `runs status` 查看收尾结果 |
| `settings list`、`settings get <key>` | 查看支持的实时功能开关和值 |
| `settings set <key> <true\|false>` | 更新一个开关，界面和配置服务使用同一设置 |

在 `tasks list` 中确认目标能力后，可把下列内容保存为 UTF-8 的 `plan.json`。`parameters` 可以省略，填写时使用能力声明的字段名和值。

```json
{
  "name": "钓鱼计划",
  "tasks": [{ "taskType": "solo.auto_fishing" }]
}
```

```powershell
& $cli tasks list
$plan = & $cli plans create .\plan.json | ConvertFrom-Json
$preview = & $cli plans preview $plan.id | ConvertFrom-Json
$preview.items | Format-Table
& $cli settings set auto-pick true

# 确定要执行游戏操作后再提交
$run = & $cli runs start $plan.id $preview.planRevision | ConvertFrom-Json
& $cli runs status $run.runId
```

实时功能开关包括 `auto-pick`（自动拾取）、`auto-skip`（自动剧情）和 `quick-teleport`（快速传送）。自动拾取等实时功能仍依赖 BetterGI 的游戏会话。路线、JS 等资源可以通过 BetterGI 界面加入计划，保存后可从 CLI 预览和运行。提交时核对入口计划的修订号，再按当时的引用内容固定快照。运行时会重新判定账户和路线冷却等条件。

## 输出与退出码

除帮助文本外，成功命令只向标准输出写一份 JSON。失败时标准错误为含 `error`、`message` 和可选 HTTP `status` 值的 JSON。`0` 表示命令成功，`2` 表示输入或本地文件错误，`3` 表示连接失败或超时，`4` 表示服务请求失败，`130` 表示 CLI 请求中断。`runs start` 成功代表运行已入队，最终结果以 `runs status` 为准。

如果创建计划或提交运行的请求超时，先用 `plans list` 或 `runs list` 核对结果，再决定是否重发。若返回 `run_conflict` 且提示计划已变更，重新预览后再用返回的入口修订号提交。
