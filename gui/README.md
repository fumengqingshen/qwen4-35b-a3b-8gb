# Qwen4 控制台（WPF GUI，可选）

轻量参数外壳：只做配置组合、启停、状态与日志，不参与推理；强制软件渲染，**不占显存**。

> 这是可选件。不用 GUI 也能完整使用本方案：`render_profiles.py` 生成的 `run-profiles\*.json` 可直接
> `strata.cmd serve --profile <file>` 启动。GUI 适合不熟悉命令行、想随时切档/看日志的人。

## 前置

1. 已跑过 `scripts\fetch_strata.py`、`scripts\fetch_models.py`、`scripts\build_pack.py`、`scripts\render_profiles.py`。
2. 渲染出的 GUI 配置存在：`<ROOT>\gui\models\*.json` 与 `<ROOT>\gui\presets\*.json`（`render_profiles.py` 默认就写这里）。
3. 母本文件存在：`<ROOT>\strata-q4\run-profile.json`。
   - 若只装了 abliterated（`--variant abliterated`），`strata-q4\` 可能为空：把 `run-profiles\` 里任意一份
     （建议 `02-abliterated-iq4xs__10-256k-k8v4-tuned-exp.json`）复制成 `<ROOT>\strata-q4\run-profile.json` 即可。
   - 若装了 `--variant both`，该文件已由 `render_profiles.py` 写入的 base 档位组合覆盖（重新渲染后再复制也行）。
4. 构建需要 **.NET 8 SDK**（Windows）。运行时不需要额外安装（框架依赖可按需发布或装 .NET 8 Desktop Runtime）。

## 路径

- `QWEN4_ROOT` 环境变量 → 部署根目录（默认逻辑：从 exe 向上找同时含 `gui\` 和 `strata-q4\` 的目录；兜底 `C:\qwen4`）
- `STRATA_HOME` → Strata 安装目录（默认 `%LOCALAPPDATA%\Strata`；Terminal 固定找 `terminal\0.1.78`）
- 界面里保存的监听地址 / API Key 写 `<ROOT>\gui\ui-settings.json`，不进 profile。

## 构建

```powershell
# 在仓库根目录
dotnet build gui\Qwen4Shell\Qwen4Shell.csproj -c Release -o gui\dist
gui\dist\Qwen4Shell.exe
```

（无 .NET 8 SDK 时：`winget install Microsoft.DotNet.SDK.8`。）

## 启动入口（Windows，双击即可）

| 脚本（`gui\` 下） | 行为 |
|---|---|
| `启动参数外壳.cmd` | 只打开窗口，**不**自动启动服务；在界面里点「启动服务」才启动 |
| `启动并自动启动服务.cmd` | 打开窗口并自动启动服务（等价 `Qwen4Shell.exe --autostart`） |

命令行：`Qwen4Shell.exe` 不带参数 = 只开窗口；`Qwen4Shell.exe --autostart` = 打开即启动服务。
端口已在监听时不会叠加实例。

## 界面（2026-12 重构版）

- **顶栏**：状态胶囊（未运行 / 启动中 / 运行中 / 异常）+「刷新状态」
- **状态总览**：运行模型、上下文、视觉、**arena 状态**（正常 16.25GiB / 降级读盘）、端口
- **三标签页**
  1. **启动与配置**：左列 ① 模型 → ② 参数档位（选中即组合）→ ③ 微调覆盖（上下文 / KV / 视觉 / 内存预留 / 端口 / 监听 / API Key）；右列 配置摘要 + 运行前检查（可用内存 vs 本档预计需求、显存、风险提示）
  2. **配置预览**：完整启动命令 + 等效 profile JSON，可复制/打开母本/恢复档位默认
  3. **日志**：应用日志（`gui\gui.log`）与引擎日志（`logs\strata-serve.log`）切换、自动刷新
- **底栏**：`另存为档位` `保存配置` `保存并重启` `启动服务` `停止服务`
- 保存时自动备份母本到 `<ROOT>\backup\run-profile_<时间>.json`；档位下拉里显示每档预估内存（如 `· 需 ≈20.7 GB`）
- 点「启动服务」后进入加载等待（冷启动约 30–60 秒，512K 档更久）：状态栏依次显示
  「引擎启动中 → arena 加载中 → arena 已加载，等待服务就绪」并带已等待秒数；
  加载中点「停止服务」可随时取消，状态和按钮立即恢复（不会残留“启动中”而无法再点启动）。
  等待超时 180 秒；若 26 秒后仍没有引擎进程，会直接提示“未检测到引擎进程（可能启动失败）”。

## 文件

| 文件 | 说明 |
|---|---|
| `Qwen4Shell/MainWindow.xaml(.cs)` | 主窗口逻辑：模型×档位组合（ComposeProfile）、内存估算、状态/日志解析、启停 |
| `Qwen4Shell/App.xaml(.cs)` | 样式与入口 |
| `Qwen4Shell/Qwen4Shell.csproj` | net8.0-windows / WPF |
| `启动参数外壳.cmd` | 双击入口：只开窗口（手动点启动） |
| `启动并自动启动服务.cmd` | 双击入口：打开即自动启动服务（`--autostart`） |

## 已知限制

- 只适配 Windows + 默认 Terminal `0.1.78`（`STRATA_HOME` 可换上级目录，但 terminal 子目录名写死 0.1.78）。
- 启动服务时实际调用 `terminal\0.1.78\bin\strata.cmd serve --profile <INST all profile> --host --port`，并清空代理环境变量。
- 界面里「视觉开关」「KV 切换」等微调会改写组合后的 profile；若档位本身不含某参数，提示语可能显示默认值。
