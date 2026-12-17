# 故障排查（报错 → 原因 → 修复）

> 先确定引擎日志路径：profile 的 `log` 字段（默认 `logs\strata-serve.log`）。所有性能问题都先看它是否 `loaded 16.25 GiB`。

## A. 启动 / 加载

| 现象 | 原因 | 修复 |
|---|---|---|
| 日志 `not enough RAM for the expert arena (…GiB short)`、`resident RAM mode`、`FileExpertSource` | 空闲内存不足，arena 降级（速度掉到 ~16 tok/s） | 关掉占内存程序；256K 需空闲 ≥20GiB、512K+k8v4+视觉 ≥24.6GiB；确认 profile `memory_guard:false` 且 args 有 `--ram-keep-gib 0`（否则引擎默认注入 `STRATA_RAM_KEEP_GIB=7` 直接差 7GB） |
| `expert geometry is not whole blocks` / `native experts: expert geometry is not whole blocks` | 用了非 q4_lite 引擎（通用 strata-engine 0.1.73/0.1.83）或非 q4_lite 几何的 pack | 用 `fetch_strata.py` 装的 `components\shapes\q4_lite\engine\0.1.79-...\strata.exe`；pack 用 `build_pack.py` 生成 |
| `unknown argument: --vram-reserve-mib`（以及一堆 flag 报未知） | profile 的 `model_name` 写成族名 `qwen4-35b-a3b`（被 qwen4_family 误判为 .strata 构建，flag 白名单被剥离） | `model_name` 用 `qwen4-35b-a3b-abliterated` 或 `Qwen4-35B-A3B-UD-IQ4_XS` |
| `unknown argument: generate`，随后 exit 139 / 崩溃 | 引擎不再接受 `generate` 子命令（帮助文案还写着 `strata generate`） | 直接传参数：`strata.exe --pack … --native …`（serve 由 `strata.cmd serve --profile` 处理） |
| `strata: the interpreter … is missing packages … jinja2, yaml…` | 用了系统 Python 跑 `strata.py` | 用 Terminal 自带封装 `%LOCALAPPDATA%\Strata\terminal\0.1.78\bin\strata.cmd serve …`（不要直接 `python strata.py`） |
| serve / 请求异常、连接被重置、状态怪 | 环境变量里残留 `HTTPS_PROXY/HTTP_PROXY/ALL_PROXY` | 启动前清空这些变量（见 AI_DEPLOY.md 第 6 步） |
| 启动太久 / 以为卡死 | 512K 首 token 60–200s；256K 首载 arena 30–90s 正常 | 等 health 接口；查日志出现 `loaded 16.25 GiB` 后再发请求 |
| 端口占用 / 新旧两个引擎 | 上一实例未退 | `netstat -ano | findstr :8085` 找 PID，`taskkill /F /PID`；同一时刻只跑一个引擎（各要 ~16.25GiB arena） |

## B. 长上下文 / 性能

| 现象 | 原因 | 修复 |
|---|---|---|
| 240K 报 400：`the K/V cannot grow to this prompt: no VRAM is left` | 旧 256K 配置缺 KV grow 下限 | 用档 10/12（含 `STRATA_KV_GROW_FLOOR=16`、`STRATA_EXPDEC=1`、`STRATA_PF_HC_REGION=1`） |
| 128K 附近 decode 掉到 ~18 tok/s | `--kv int8`（或 fp16）把显存吃光，专家缓存被压缩后反复读盘 | 用 `--kv k8v4`（+ `--kv-grow`，长文可加 `--kv-resident 65536`）；绝不要 int8/fp16 |
| 长文 decode 慢（<70 tok/s @240K） | 长上下文专家命中率掉到 ~50%，CPU 池/PCIe 参与计算 | 用档 12（`--kv-resident 65536`，实测 170K+ decode +12~18%）；若仍不够是硬件上限（3072 SM vs 4070 的 4608） |
| 512K 下显存/内存都紧，速度不稳 | 512K+k8v4 的 KV 3.98GiB，必须 24.6GiB 空闲 + commit ≥40.5GiB | 关后台 + 扩 pagefile 到 ~40GB；否则退回档 08（q4_0 512K，KV 2.81GiB） |
| 超长上下文输出质量下降 / RoPE 警告 `524288 > 262144` | 未外推 RoPE | 512K 档已带 `--rope-scaling yarn --rope-scale 2`（实测零速度代价） |
| 想更快、试各种"听说更快"的参数反而更慢 | 已实测无益：`--spec 8`、`--prefill 4096/6144`、`STRATA_PREFILL_CPU_SHARE_MAX` 强行抬高、`--pool-affinity all/measure`、Q8 mmproj、0.1.83+PCIE_FAST_LINK、`--prefill-head-alias`（除非要 decode-first） | 回到档 10/12 默认；实测表见 docs/RESULTS.md |
| `--prefill-head-alias` 直接 exit 2 | 它必须配 `--short-read 0` | 用档 11（已配好），知道 prefill −17% 换 decode +5~7% |

## C. 草稿器 / 视觉

| 现象 | 原因 | 修复 |
|---|---|---|
| 日志里 draft 是 `--mtp … --spec 3 --spec-min-p 0.5` 而不是 `--draft dflash2` | Terminal 0.1.78 会自动判断 dflash2，但依赖 `exe --features`；**0.1.83 q4_lite 不支持该参数→必然静默退回 MTP**（0.1.79 实测正常） | 用本方案固定的 0.1.79：模板 `drafting:"dflash2"` 会自动写出 `--draft dflash2`；若仍见 `--mtp`，用 `"drafting":"manual"` + 显式 `--draft dflash2 --draft-model …selq4.pack --draft-tap block-input --draft-fallback none --mtp-draft-vocab <STRATA_HOME>/terminal/0.1.78/data/draft_vocab.bin` |
| `--draft-conf 0.5` 被写成 0.35 | 自动模式下 Terminal 强制写回自己的默认值 0.35 | 需要 0.5 时用 `manual` 模式（或 `user_args`） |
| DFlash2 pack 找不到 / `it needs --draft-model PACK` | 约定位置：`<data_dir>/dflash2/`，data_dir 由 `--pack` 的 parents[1] 推断 | 放在 `<ROOT>\dflash2\qwen4-35b-a3b-dflash2.q4_0-selq4.pack`（build_pack.py 已放好） |
| 图片请求返回"不支持图像"或慢 | `vision` 段缺失 / `--vision` 被剥 / 用了错 exe | 确认 profile 有 `"vision": {"exe": …strata-vision.exe, "mmproj": …mmproj-BF16.gguf, "gpu": false, …}` 且 args 有 `--vision`；mmproj 861MiB 不要放 GPU |
| 视觉回答慢（~5s/图） | 编码在 CPU（~2.5s）+ prefill + thinking 的 reasoning token | 正常；可把 `vision.max_tokens` 调小（如 300）减少 image token；不要为此把视觉塔挪进显存 |

## D. 下载 / 转换

| 现象 | 原因 | 修复 |
|---|---|---|
| 直连 github / huggingface 超时 / 极慢 | 网络访问受限 | 脚本已自动回退 `gh-proxy.com`（组件）与 `hf-mirror.com`（模型）；也可手动 `--mirror`；重跑续传 |
| `download incomplete` / sha256 mismatch | 断流或镜像缓存坏 | 重跑同命令（分片 .parts 会续传）；持续失败换 `--mirror` 或清理该文件重下 |
| 下载到 99% 不结束 | 分片重试中 | 等或 Ctrl-C 后重跑 |
| `iq_pack` 报 tokenizer/依赖错 | 用了系统 python（缺 numpy） | 用 `build_pack.py`（它调 Terminal 自带 python）；不要自己用系统 python 跑 `tools\iq_pack.py` |
| iq_pack 输出比预期小很多 / pack 缺文件 | 下载不完整（shard1 大小不足） | `build_pack.py` 会核对 shard1 必须 20516282464 字节；先重新 `fetch_models.py` |
| 模型名对不上（GUI/客户端报 model not found） | 客户端 `model` 字段需与 profile 的 `model_name` 一致 | abliterated → `qwen4-35b-a3b-abliterated`；base → `Qwen4-35B-A3B-UD-IQ4_XS` |

## E. 环境其它

| 现象 | 原因 | 修复 |
|---|---|---|
| 512K 跑着跑着服务无声消失 | Windows commit limit 不足（页文件系统托管时涨得慢），0xC0000409 | 固定/扩大 pagefile 到 ~40GB；跑 512K 前确认 commit limit ≥40.5GiB |
| 换机器/换路径后 GUI 找不到文件 | GUI 的 `Root` 解析：环境变量 `QWEN4_ROOT` → 从 exe 向上找 `gui\`+`strata-q4\` → `C:\qwen4`；`STRATA_HOME` 可覆盖 Strata 目录 | 设这两个环境变量，或把 profile 放到 ROOT 下；命令行方式不依赖 GUI |
| 安装路径含中文/空格导致怪异失败 | Python/引擎命令行处理路径的坑 | `ROOT` 用纯英文无空格路径 |
| 没有独立显卡或显存 <8GB | 硬件门槛 | 本方案不适用，建议用云端或更小模型 |
