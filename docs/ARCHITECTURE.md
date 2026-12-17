# 架构与调优地图

## 1. 数据流

```
Unsloth Qwen4-35B-A3B UD-IQ4_XS (2 分片)
  ├─ shard1  20.5GB ──qwen4_split_gguf.py──▶ trunk40.gguf (19.92GB, 40 层 trunk, 320 处合并张量拆分)
  │                                              │
  │                                              └─iq_pack.py --compat-bf16──▶ pack-trunk40/ (810MB)
  │                                                   dense.bin(810MB) + index.txt(901 张量) + native_experts.txt + tokenizer/ + compat-bf16.json + conversions.json
  ├─ shard2  11.5GB  ──▶ 作为 --ple-gguf（PLE n-gram 表，不复制，直接 mmap）
  ├─ mmproj-BF16.gguf 0.9GB ──▶ strata-vision.exe（CPU 上跑视觉塔）
  ├─ make_profile.py ──▶ expert-profile.bin（82KB，10240 对 = 40 层 × 256 专家排序）
  ├─ MTP chain-v5（strata-q4/mtp-chain-v5/，521MB）──▶ 回退/对照组草稿头
  └─ DFlash2 原始权重 ──dflash2_pack.py──▶ dflash2/*q4_0.pack(405MB) → *q4_0-selq4.pack(223MB)

引擎：q4_lite 形态 strata.exe（0.1.79） / strata-vision.exe   ← 必须是 q4_lite 几何编译
控制端：Terminal 0.1.78：strata.cmd serve --profile <run-profile.json> --host --port
```

为什么是 `q4_lite` 形态：Strata 引擎把模型几何编译成常量（q4_lite 为 H=2048 / FF=512）。通用 `strata-engine`（0.1.73、0.1.83 等）在本模型上报 `expert geometry is not whole blocks` 或 `native experts: expert geometry…`；只有 `q4_lite` 包里带的 `strata.exe` 能加载我们自建的 trunk40。

## 2. 一次启动都发生了什么（日志判据）

`strata.cmd serve` 读取 profile，清掉代理变量后拉起引擎，关键阶段（可在日志里逐行核对）：

| 日志行 | 含义 |
|---|---|
| `native pack: … experts (largest blob 1.70 MB)` / `492 native projection matrices, 1500.66 MiB of weights` | 读 pack-trunk40 的索引与 dense，原生张量直接从 GGUF 读 |
| `profile … expert-profile.bin: 10240 ranked pairs, built for 10240 slots` | 专家热度表 |
| `GPU 0: … compute capability 8.9` | 显卡识别 |
| `STRATA_ARENA_PIN_GIB=12` / `pin by need: 36 ranges, 11.83 GiB pinned, 90.0% of the non-resident experts` | 未进显存的专家 pinned 在内存 |
| **`loaded 16.25 GiB at 3.04 GiB/s`** | **专家 arena 建成（成功唯一判据）** |
| `hybrid CPU detected (6 P-cores / 12 threads, 8 E-cores), pool workers: 5, affinity: p-cores` | CPU 专家池 |
| `per-layer slots use each layer's blob: 2000 uniform slots (3.17 GiB) -> 1880 slots, 47 per layer (2.98 GiB)` | 显存里的热专家缓存 |
| `PCIe probe: 12.6 GB/s host->device … -> pcie_frac 0.35 (default 0.55)`（0.1.83）或 `PCIe share: … CPU pool 38us … -> pcie_frac 0.15`（0.1.79 运行期自动收敛） | GPU/CPU 分流的动态比例 |
| `DFlash2 drafter on (…selq4.pack …); windows up to 8 tokens; no MTP layer is loaded` | 草稿器就绪 |
| `prefill: the CPU share is ON by default for prompt chunks up to 6144 tokens` | 预填充时空闲 CPU 帮忙算一部分专家（本机自动阈值实际 3072 token/chunk） |
| 反例：`not enough RAM for the expert arena` / `resident RAM mode` / `FileExpertSource` | **降级**：专家改从磁盘读 → ~16 tok/s |

## 3. 内存与显存账

**RAM（32GB 物理 + ~40GB pagefile）：**

| 项 | 256K（k8v4） | 512K（k8v4） |
|---|---|---|
| 专家 arena（必须整块建成） | 16.25 GiB | 16.25 GiB |
| KV 驻 pinned RAM（`--kv k8v4`） | 1.99 GiB | 3.98 GiB（`q4_0` 为 2.81 GiB） |
| 视觉塔 + 其它 pinned/headroom | ~1.0 + 0.8 GiB | ~1.0 + 0.8 GiB |
| 空闲内存要求（含 Windows 余量） | **≥20 GiB** | **≥24.6 GiB** |
| commit limit 要求 | 一般够 | ≥40.5 GiB（pagefile 要扩，否则 500K 时静默退出 0xC0000409） |

**显存（8GB，示例为 256K k8v4 视觉 dflash2）：**

| 项 | 约占用 |
|---|---|
| 专家槽（2000 请求 → 1880 实际，47/层） | 2.98 GiB |
| dense/原生投影（492 个矩阵）+ Q6_K head + Q8 hyper-connection | ~2.3 GiB |
| KV（`--kv-grow` 按需长；256K 时最多 1.99GiB，起始仅 0.16GiB） | 0.16 → 1.99 GiB |
| DFlash2 drafter（selq4） | 0.40 GiB |
| 其它 buffers/workspace（`--vram-reserve-mib 128` 留给系统） | 余量 |

`--kv-grow` 的意义：KV 不在一开始就吃满显存，省下的槽位给专家；上下文变长时把槽位让给 KV（日志 `elastic K/V: 16384 of 262144 cells in VRAM (0.16 of 1.99 GiB); the expert cache (2000 slots) gives the K/V room below slot 1054 as the context grows`）。240K 时曾因没有 grow floor 而报 400，加 `STRATA_KV_GROW_FLOOR=16` 解决。

## 4. KV 精度与流式

| `--kv` | 512K 的 KV 大小 | 备注 |
|---|---|---|
| `fp16` | ~7–8 GiB | 装不下 |
| `int8` | ~2.7 GiB @128K | 128K 就会挤爆专家缓存（18 tok/s 事故） |
| `q4_0` | 2.81 GiB | 低精度；512K 省内存档（档 08） |
| `k8v4` | 3.98 GiB | INT8 K（分数精确）+ 旋转 Q4_0 V，816 B/cell；**推荐** |

`--kv-resident N`：每层 QSA 的 N 个 cell KV 常驻显存，其余整份 KV 放 pinned RAM 按需流式读（`KV streaming: 20480 of 524288 cells per QSA layer in VRAM, the K/V in 3.98 GiB of pinned RAM`）。`N=65536`（档 12）在 256K 下把长文 decode 拉高 12–18%（170K+ 命中率更高、显存槽位让给专家），中短上下文略降 2–4%。
引擎要求 `N ≥ 20480` 且 `N ≤ max-context`。

## 5. 关键参数地图（档位里都在改什么）

| 参数 / env | 作用 | 本方案取值 |
|---|---|---|
| `--expert-cache 2000 --expert-cache-per-layer` | 显存专家槽数量 & 按层均匀分配 | 2000（→1880 槽） |
| `--kv k8v4` / `--kv-grow` / `--kv-resident 65536` | 见上 | 档 12 开 kv-resident；其余不开 |
| `--max-context` | 上下文 | 256K=262144，512K=524288 |
| `--rope-scaling yarn --rope-scale 2` | 512K 超过训练长度 262144 的 RoPE 外推 | 仅 512K 档（09/11） |
| `--spec 6 --draft-conf 0.5` | 推测解码窗口 / 置信阈值 | dflash2 用 6/0.5（`--spec 8` 实测更差） |
| `--prefill 5120` | 预填充 chunk | 5120（4096/6144 实测无优势） |
| `--vram-reserve-mib 128`（256K）/`192`（512K） | 留给显示的显存 | 256K 128；512K 192 |
| `--adapt-every 12 --adapt-swaps 64 --adapt-decay 0.90` | 自适应把对话里常路由的专家换进显存 | ED 风格调优值 |
| `--conversation-cache-mib 1536 … --conversation-spill-mib 8192` | 多轮会话缓存（复用 96–99%）与 SSD 溢出 | 全部开启 |
| `--pool-affinity p-cores --host-core last` | CPU 专家池只用 P 核（5 worker），host 放最后核 | 实测 p-cores 7.51ms 优于 all 8.55ms |
| `--ram-keep-gib 0` + profile `memory_guard:false` | **关掉引擎默认注入的 STRATA_RAM_KEEP_GIB=7**，否则 arena 差 7GB 必降级 | 必须 |
| `--kv-resident`、`--vision` | 视觉开关（`vision` 段：`exe`、`mmproj`、`gpu:false`、`threads 16`、`max_tokens 512`） | 视觉跑 CPU，避免挤占显存 |
| env `STRATA_QSA_K8V4_TC=1` | sm_89 上 k8v4 的张量核路径 | 开 |
| env `STRATA_EXPDEC=1` `STRATA_KV_GROW_FLOOR=16` `STRATA_PF_HC_REGION=1` | ED 风格：解码增强 / KV grow 下限 / hyper-connection 共享区 | 开（档 10/12 起） |
| env `STRATA_ARENA_PIN_GIB=12` `STRATA_PIN_BY_NEED=1` | arena 固定 12GiB + 按需 pin 其余（避免一次性锁满） | 开 |
| env `STRATA_GRAPH_PRIO=1` `STRATA_PREFILL_WARM=0` `STRATA_ROUTE_TAIL_SKIP=0` `STRATA_SSD_KEEPALIVE=1` | CUDA 图优先级 / 不做预热 / 路由尾跳过 / SSD 保活 | 开 |
| `drafting: "manual"` + 显式 `--draft dflash2 --draft-model …selq4.pack --draft-tap block-input --draft-fallback none --mtp-draft-vocab …` | 绕开 Terminal 0.1.78 对 0.1.79/0.1.83 的 `--features` 自动探测（探测失败会退回 MTP） | 模板已写好 |

## 6. 设计取舍

- 不走 `.strata` 官方量化包（Compact/Balanced/Ultra）：其 README 明示原生格式 prefill 明显更慢、特性受限，且体积/分片与 IQ4_XS 路线不同；本方案走 GGUF + 自建 pack 的精简布局。
- 不用 P3-LoRA / 运行时 LoRA：`--lora` 掉速 80%（96.5→18.9），q4_lite 未验证。
- 视觉塔放 CPU：mmproj 861MiB 若进显存会挤掉专家槽/触发 VRAM LOW；CPU 8–16 线程编码 1–2.5s 可接受。
- 512K 用 `k8v4` 而不换更小量化：IQ3_XXS 等会改权重、掉质量；k8v4 只改 KV，
  牺牲的是内存（24.6GiB 空闲 + pagefile），换 512K + 视觉同时开。
- 0.1.83 / `STRATA_PCIE_FAST_LINK` 不采用：见 `RESULTS.md` 第 7 节；0.1.83 q4_lite 的增量只有 `--spec-long-ctx` 在 17 万档有 +10% decode 的边际收益，其余无益或倒退。
