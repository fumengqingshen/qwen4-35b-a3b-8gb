# AI_DEPLOY.md — 给 AI 代理的部署手册（Windows）

> 目标：在用户的 Windows 电脑上，把 Qwen4-35B-A3B（UD-IQ4_XS）部署到 Strata `q4_lite` 引擎上，
> 得到可用的 OpenAI 兼容服务（`http://127.0.0.1:<port>/v1`）。
> 你（AI 代理）负责按本文件执行命令、判断验收门、出错时按对照表修复。**全程不需要用户懂命令行，但下载前要征得同意。**

## 0. 先做环境体检（只读，不下载）

```powershell
# GPU 与驱动
nvidia-smi --query-gpu=name,memory.total,driver_version --format=csv
# 内存 / 磁盘 / 系统 / Python / git
Get-CimInstance Win32_OperatingSystem | Select-Object TotalVisibleMemorySize,FreePhysicalMemory
Get-PSDrive -PSProvider FileSystem | Select-Object Name,Used,Free
python --version; git --version
```

门槛（不满足先停下来告诉用户，不要硬跑）：

| 项 | 要求 | 不满足怎么办 |
|---|---|---|
| GPU | NVIDIA RTX 20 系+（sm_75+），**≥8GB 显存** | 本方案只针对 8GB 级别；显存更小不可用（专家槽太少） |
| 驱动 | ≥ 580.65（CUDA 13 构建要求） | 让用户升级 NVIDIA 驱动 |
| 内存 | ≥32GB 物理内存；**256K 档要求启动时空闲 ≥20GB**，**512K+k8v4+视觉要求空闲 ≥24.6GB** | 不满足就别开 512K；先关占内存的程序 |
| 磁盘 | 目标盘空闲 **≥90GB**（33GB 模型 + 2×21GB 转换产物 + 组件/临时） | 换盘或清理 |
| 系统 | Windows 10/11 x64 | 其它系统未验证（引擎有 linux/mac 包但本手册不含） |
| 工具 | Python 3.10+、git | 让用户安装（`winget install Python.Python.3.12 Git.Git`） |

**向用户确认三件事**（默认值已给，用户没意见就用默认）：

1. 部署根目录 `ROOT`（**纯英文、无空格**，建议 `D:\qwen4` 或 `E:\qwen4`）。下面命令统一写作 `D:\qwen4`。
2. 模型变体：`abliterated`（去限制版，**默认**）还是 `base`（原版）。`both` 同时装两套（再 +20.5GB）。两者共用 shard2/mmproj/MTP/DFlash2。
3. 是否安装 GUI 控制台（可选）。默认**不装**，只用命令行 profile + 冒烟测试（GUI 需要 .NET 8 SDK 自行编译，见 `gui/README.md`）。

路径约定（本手册与脚本使用）：
- `ROOT` = 部署根目录（模型、pack、日志、渲染出的 profile）
- `STRATA_HOME` = `%LOCALAPPDATA%\Strata`（`fetch_strata.py` 默认装这里；如果用户要装别处，全程统一传 `--strata-home`）

## 1. 取仓库

```powershell
cd D:\
git clone https://github.com/fumengqingshen/qwen4-35b-a3b-8gb.git
cd qwen4-35b-a3b-8gb
```

（如果用户本地已有仓库文件夹，直接 `cd` 进去即可。）

## 2. 安装 Strata 组件（Terminal 0.1.78 + q4_lite 引擎 0.1.79）

```powershell
python scripts\fetch_strata.py
```

- 下载 `strata-control-0.1.78-windows-x86_64.zip`（63.7MB）与 `strata-q4-lite-0.1.79-windows-x86_64-cuda-cuda13.tar.gz`（756MB），校验官方 SHA256 后解压到：
  - `%LOCALAPPDATA%\Strata\terminal\0.1.78\`（含 `strata.py`、`bin\strata.cmd`、`python\python.exe`、`tools\`）
  - `%LOCALAPPDATA%\Strata\components\shapes\q4_lite\engine\0.1.79-windows-x86_64-cuda-cuda13\`（`strata.exe`、`strata-vision.exe`、DLL）
- 直连 github.com 超时会自动改走 `https://gh-proxy.com/` 镜像；也可 `--mirror direct` 或 `--mirror <前缀>` 强制。
- **验收**：命令以 `OK.` 结尾且两个目录与上述文件存在。

## 3. 下载模型与辅助文件

```powershell
python scripts\fetch_models.py --root D:\qwen4 --variant abliterated
```

- 约 33GB（abliterated shard1 20.5GB + 共用 shard2 11.5GB + mmproj 0.9GB + MTP chain 0.52GB + DFlash2 原始权重 0.79GB），走 `hf-mirror.com`。
- **耗时可能很长**（取决于网络；脚本为 16 分片断点续传，中断后重跑即可续）。先跟用户说明；可后台运行并告知进度文件。
- 每下完一个文件校验大小与 SHA256；已存在且校验通过会 `[skip]`。
- **验收**：最后一行 `DONE`；`D:\qwen4\models\`、`D:\qwen4\strata-q4\mtp-chain-v5\`、`D:\qwen4\dflash2-src\` 下文件齐全。
- 若只要 base：`--variant base`。
- 可选预检：`--dry-run` 只列出需要下载的文件与总 GB。

## 4. 生成 pack（切 trunk40 + iq_pack + expert-profile + DFlash2 打包）

```powershell
python scripts\build_pack.py --root D:\qwen4 --variant abliterated
```

- 用 Terminal 自带 Python 调 `qwen4_split_gguf.py` → `iq_pack.py --compat-bf16` → `make_profile.py`（`--no-base --n-layer 40 --n-expert 256`）→（若有 dflash2-src）`dflash2_pack.py` 两次（q4_0 → selq4）。
- 约 30–50 分钟（split 写 19.9GB + iq_pack 写 810MB）。输出：
  - `D:\qwen4\strata-q4-abliterated\qwen4-35b-a3b-abliterated-trunk40.gguf`（19,922,402,432 B）
  - `D:\qwen4\strata-q4-abliterated\pack-trunk40\`（`index.txt` `native_experts.txt` `dense.bin` `compat-bf16.json` `conversions.json` `tokenizer\`）
  - `D:\qwen4\strata-q4-abliterated\expert-profile.bin`（81,944 B，sha256 `2d2b771d…`）
  - `D:\qwen4\dflash2\qwen4-35b-a3b-dflash2.q4_0-selq4.pack`（222,655,488 B）与 `qwen4-35b-a3b-dflash2.q4_0.pack`（405,419,008 B）
- 都有跳过逻辑（已存在就不重做）；`--variant both` 会再做 base（输出到 `strata-q4\`），`--skip-dflash2` 可跳过第 4 步打包。
- **验收**：最后 `ALL PACKS DONE.`，且上面文件存在、大小相符。

## 5. 渲染配置（模板 → 真实 profile）

```powershell
python scripts\render_profiles.py --root D:\qwen4 --strata-home "$env:LOCALAPPDATA\Strata"
```

- 把 `config/models`、`config/presets` 中的 `{{ROOT}}` / `{{STRATA_HOME}}` 换成实际路径，输出到：
  - `D:\qwen4\gui\models\*.json`、`D:\qwen4\gui\presets\*.json`（若之后要用 GUI）
  - `D:\qwen4\run-profiles\<模型>-x-<档位>.json`（模型 × 档位 = 24 个完整 run-profile，直接给 `strata serve --profile`）
- **验收**：结尾 `compose verify: 2 model x 12 preset = 24 combos OK`。

常用 profile 命名（以 abliterated 为例）：
- 日常 256K：`run-profiles\02-abliterated-iq4xs__10-256k-k8v4-tuned-exp.json`
- 超长文档 256K：`run-profiles\02-abliterated-iq4xs__12-256k-k8v4-vision-longctx.json`
- 512K 高精度：`run-profiles\02-abliterated-iq4xs__09-512k-k8v4-hq.json`
- 512K 解码优先：`run-profiles\02-abliterated-iq4xs__11-512k-k8v4-decode-first.json`

## 6. 冒烟测试（必须通过）

先用档 10（256K k8v4 视觉）在临时端口 8090 起服务并验证：

```powershell
# 准备一张小 PNG 测试图（任选；纯文本可省 --image）
python -c "import base64;open(r'D:\qwen4\test.png','wb').write(base64.b64decode('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=='))"

python scripts\smoke_test.py --profile "D:\qwen4\run-profiles\02-abliterated-iq4xs__10-256k-k8v4-tuned-exp.json" `
    --port 8090 --model qwen4-35b-a3b-abliterated --image D:\qwen4\test.png
```

**验收门（全部满足才算成功）**：
1. `[ok] health ready after …`（首次加载 arena 约 30–90 秒，最多等 240s）
2. `[text] … reply=…` 非空，`PASS text`
3. `PASS vision`（带 `--image` 时）
4. 日志检查行：`arena built (loaded 16.25 GiB) = YES ; degraded markers = no`（若 degraded 或 not built，脚本会以 FAIL 退出并提示先腾内存）
5. 临时服务已停止（`temporary server stopped`）

如果 `arena built` 为 `no` 或出现降级行 → 说明空闲内存不够：关掉占内存的程序（浏览器、IM、IDE、Steam 等）后重试第 6 步；不要用降级状态当结果。

冒烟通过后，告诉用户如何长期启动（任选其一）：

```powershell
# A. 手动前台/后台：清代理变量后用 Terminal 启动（端口自定，默认 8085）
Remove-Item Env:HTTPS_PROXY,Env:HTTP_PROXY,Env:ALL_PROXY,Env:https_proxy,Env:http_proxy,Env:all_proxy -ErrorAction SilentlyContinue
& "$env:LOCALAPPDATA\Strata\terminal\0.1.78\bin\strata.cmd" serve --profile "D:\qwen4\run-profiles\02-abliterated-iq4xs__10-256k-k8v4-tuned-exp.json" --host 127.0.0.1 --port 8085
# B. 或让 smoke_test 保持运行：python scripts\smoke_test.py --profile <...> --port 8085 --model qwen4-35b-a3b-abliterated --keep
```

API 示例：`POST http://127.0.0.1:8085/v1/chat/completions`，body 同 OpenAI Chat Completions（`model` 填 profile 里的 `model_name`，abliterated 为 `qwen4-35b-a3b-abliterated`）。图片消息用 `image_url: data:image/png;base64,...`。

## 6b. （仅当用户要 512K）512K 的额外准备

512K+k8v4+视觉要求：**空闲物理内存 ≥ 24.6 GiB**、**commit limit ≥ 40.5 GiB**。

1. 让用户关闭所有占内存的程序（包括聊天客户端/IDE/浏览器），并确认空闲 ≥ 24.6GB。
2. 扩大 pagefile（管理员 PowerShell）到 40GB 左右（在「系统属性 → 性能 → 虚拟内存」，或改成系统托管）；否则长上下文可能静默崩溃（0xC0000409）。
3. 用 `run-profiles\...__09-512k-k8v4-hq.json` 走第 6 步同样流程（`--wait 300`），日志必须出现 `loaded 16.25 GiB` 且 **不得**出现 `not enough RAM` / `resident RAM mode` / `FileExpertSource`。
4. 512K 冷启动首 token 可能要 60–200 秒；decode 约 70+ tok/s 属正常。若空闲内存只有 20–24GB，建议直接用档 08（q4_0 512K，KV 少占 1.17GiB）或回退 256K。

## 7. 验收汇总（交给用户的结论模板）

- 服务地址：`http://127.0.0.1:<port>/v1`，模型名：`<model_name>`，当前 profile：`<path>`
- arena：`loaded 16.25 GiB` ✔；视觉 ✔；draft：DFlash2 ✔（日志 `DFlash2 drafter on`）
- 档位说明：日常 10 / 长文 12 / 512K 09 或 11
- 日志位置：profile 里的 `log` 字段（如 `D:\qwen4\logs\strata-serve.log`）

## 8. 出问题先查（速查）

| 现象 | 原因 | 修复 |
|---|---|---|
| `loaded …GiB` 远小于 16.25 / 日志有 `not enough RAM`、`resident RAM mode`、`FileExpertSource` | 空闲内存不足，arena 降级（速度掉到 ~16 tok/s） | 关后台程序腾内存；确认配置含 `memory_guard:false` 与 `--ram-keep-gib 0`；256K 需 ≥20GB 空闲，512K 需 ≥24.6GB |
| `expert geometry is not whole blocks` | 用错引擎（通用 strata-engine 而非 q4_lite） | 用 `fetch_strata.py` 装的 q4_lite 0.1.79 的 `strata.exe` |
| `unknown argument: --vram-reserve-mib`（或一堆 flag 被剥） | profile 的 `model_name` 写成了族名 `qwen4-35b-a3b` | 保持模板里的 `qwen4-35b-a3b-abliterated` / `Qwen4-35B-A3B-UD-IQ4_XS` |
| 240K 报 `the K/V cannot grow to this prompt: no VRAM is left` | 缺 KV grow floor | 用档 10/12（含 `STRATA_KV_GROW_FLOOR=16`）而非旧档 06 |
| 日志里 draft 是 `--mtp … --spec 3` 而不是 `--draft dflash2` | 0.1.83 q4_lite 上 Terminal 0.1.78 的自动 dflash2 探测（`exe --features`）失败会静默退回 MTP（0.1.79 实测正常） | 本方案固定 0.1.79：模板 `drafting:"dflash2"` 自动生效；若仍见 `--mtp`，改 `"drafting":"manual"` + 显式 `--draft dflash2 --draft-model <ROOT>/dflash2/qwen4-35b-a3b-dflash2.q4_0-selq4.pack --draft-tap block-input --draft-fallback none --mtp-draft-vocab <STRATA_HOME>/terminal/0.1.78/data/draft_vocab.bin` |
| serve 启动即異常/连不上 | 环境里残留 HTTP(S)_PROXY | 启动前清空代理变量（见第 6 步） |
| `strata.py serve` 报缺少 jinja2/yaml… | 用了系统 python 而不是 Terminal 自带 python | 用 `%LOCALAPPDATA%\Strata\terminal\0.1.78\bin\strata.cmd` 启动 |
| 下载慢/失败 | github / huggingface 直连超时 | 脚本已自动回退 `gh-proxy.com` / `hf-mirror.com`；重跑可续传 |

完整对照见 [`docs/TROUBLESHOOTING.md`](docs/TROUBLESHOOTING.md)。

## 9. 禁止事项（避免踩已知坑）

- 不要用通用 `strata-engine 0.1.83`（与自建 IQ 专家布局不兼容）；本方案固定 `q4_lite 0.1.79 + Terminal 0.1.78`。
- 不要把 `--kv` 改成 `int8`/`fp16`（128K 就会把显存吃光、速度崩到 18 tok/s）；也不要试 1M 上下文（不可行）。
- 不要在没关后台、空闲内存不足时硬开 512K 并声称成功——**唯一判据是日志里 `loaded 16.25 GiB`**。
- 不要改 `config/` 模板里的占位符为硬编码路径；用 `render_profiles.py`。
- 不要执行会清空用户磁盘/删除模型文件的命令；下载前征得同意。
- 不要用 `--prefill-head-alias`（除非明确要档 11）或 `--kv=q4_0` 替代 k8v4（除非 512K 内存不够时用档 08）。
- 不要相信非默认参数的“理论更快”：`--prefill 4096/6144`、`STRATA_PREFILL_CPU_SHARE_MAX` 强行抬高、`--pool-affinity all/measure`、`--spec 8`、Q8 mmproj 都实测过没有收益甚至倒退（见 docs/RESULTS.md）。
