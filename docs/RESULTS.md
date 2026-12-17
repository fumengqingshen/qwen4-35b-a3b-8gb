# 实测结果汇总（全部在本机测得）

> 环境：RTX 4060 Laptop 8GB（sm_89，3072 SM，PCIe x8，host→device 12.5–12.6 GB/s）、i9-13900H（6P+8E）、32GB RAM、Windows 11。
> 通用口径：`temperature=0`、`stream=false`；prefill / decode 单位 tok/s，取引擎日志 `strata serve: prompt N tokens …` 行的数值。
> 「WorkBuddy 开」= 后台有 ~2–3GB 的常驻应用，本方案大多数 256K 测试都在此状态下进行（更接近日常）。

## 1. 里程碑

| 日期 | 配置 | 结果 |
|---|---|---|
| 12-12 01:43 | 256K→512K（`--kv q4_0 --max-context 524288`，kv-resident 20480，DFlash2，视觉） | 512K 首次达成：短提示 74.3 tok/s；174,066 prompt TTFT 155.9s / decode 73.8；**499,666 prompt** TTFT 386.4s / decode 74.2；KV 2.81GiB 驻 RAM |
| 12-12 02:20 | 512K + k8v4 + 视觉（同时） | **装不下**：arena 需 16.25GiB 但仅 14.60 可用（差 1.65GiB）→ 降级 `FileExpertSource` → 16.2 tok/s。根因是内存不是显存 |
| 12-12 18:40 | 去限制版（SC117 abliterated）+ 512K + k8v4 + 视觉 + DFlash2（页文件 ~40GB） | 22:49 成功：arena `loaded 16.25 GiB`；KV `k8v4` **3.98 GiB** pinned RAM（`KV streaming: 20480 of 524288 cells per QSA layer in VRAM`）；**106 个样本 decode 中位 73.3 / 均值 74.6（58.6–100.4）**，prefill ~934；跑到 **108,783 tokens**；空闲 24.6 GiB，commit limit 40.5 GiB |
| 12-16 晚 | 256K + k8v4 + 视觉 + DFlash2（档 10，ED 风格调优） | 4K 1952/87.6 · 21.5K 2010/99.7 · 172K 1874/72.6 · 240K 1794/73.2（WorkBuddy 开） |
| 12-17 01:16 | 档 12 = 档 10 + `--kv-resident 65536` | 4K 1892/89.3 · 21.5K 1959/95.1 · 172K 1829/**85.6** · 240K 1750/**82.0**（长文 decode **+12~18%**，中短 −2~4%） |
| 12-17 02:20 | q4_lite 0.1.83 + `STRATA_PCIE_FAST_LINK=1` 试点（v2） | 无收益：详见第 7 节，**不升级**，继续 0.1.79 |

关键结论：**arena 建成与否是 70+ vs 16 tok/s 的分水岭**。日志见 `loaded 16.25 GiB` 才算建成；出现 `not enough RAM` / `resident RAM mode` / `FileExpertSource` 即降级。

## 2. 512K 基准（q4_0，引擎 0.1.79 之前 / 0.1.77 时期）

| 项 | 值 |
|---|---|
| 短提示 512 token 生成 | 74.3 tok/s |
| 174,066 prompt | TTFT 155.9s，decode 73.8 tok/s，召回 OK |
| 499,666 prompt | TTFT 386.4s，decode 74.2 tok/s，召回 OK |
| 关键修复 | pagefile 固定 ~24GB→系统托管后涨到 ~40GB：commit limit 47.6→55.6GiB（否则 500K 时会静默退出 0xC0000409） |
| 1M | 不可行：KV 5.6GiB + 8GiB headroom > 31.6GB 物理内存 |

## 3. 512K k8v4 调优 A/B（12-17 01:00，abliterated + 视觉 + k8v4，3.1K prompt / 512 gen，短提示 3 次中位）

| 组 | 配置 | 专家槽 | prefill(3.1K) | decode | 说明 |
|---|---|---|---|---|---|
| B0 | 母本（无 rope） | 1501 | 915.1 | 77.3 | 有 rope 超长警告 + VRAM LOW 206MB |
| T1a | + rope yarn + vram-reserve 498 | 1313 | 912.5 | 74.0 | 抢槽位，decode 降 |
| T4 | + rope yarn + `--short-read 0` | 1501 | 864.0 | 77.1 | short-read 0 单独使 prefill −5.6% |
| T1 | T1a + short-read 0 + `--prefill-head-alias` | 1657 | 756.9 | **82.7** | head-alias 吃 prefill（−17%），命中 72–78%，decode +5~7% |
| T3 | B0 + rope + short-read 0 + head-alias（reserve 192） | 1846 | 756.0 | 76.5（中提示 88.2） | 槽更多但 decode 不稳 |
| T2a | B0 + rope + ED 解码增强（per-layer/adapt/prompt-cache-tail/spread 等） | 1480 | 913.4 | 74.6 | ED 那批参数对 512K 无益，不要照搬 |

结论：`--rope-scaling yarn --rope-scale 2` **无速度代价**地消除了 `524288 > 262144` 警告（已写入母本与档 08/09）。`--prefill-head-alias` 必须配 `--short-read 0`（否则 exit 2），换来 decode +5~7%、prefill −17% → 做成可选档 11；不追求 decode 时不要开。

## 4. 256K + 视觉 + k8v4 调优（12-17 01:16，WorkBuddy 开，abliterated，档 10 基线）

| 变体 | 4K | 21.5K | 172K | 240K | 结论 |
|---|---|---|---|---|---|
| 基线（档 10） | 1952 / 87.6 | 2010 / 99.7 | 1874 / 72.6 | 1794 / 73.2 | 参照 |
| V1 head-alias + auto | prefill 1226/1494（**−26~−37%**）/ decode 98.1–103.1 | — | — | — | 弃：prefill 伤太大 |
| V2 `--kv-resident 20480` | 1898 / 92.1 | 1967 / 82.7 | 1830 / 74.1 | 1749 / 80.3 | 中短略差 |
| **V7 `--kv-resident 65536`（= 档 12）** | 1892 / 89.3 | 1959 / 95.1 | 1829 / **85.6** | 1750 / **82.0** | **长文 +12~18%，保留** |
| `--spec 8` | 接受率 58–62% | — | — | — | 无益；`--spec 6` 最优 |
| `--prefill 4096` | 不如 5120 | — | — | — | 维持 5120 |
| Q8 mmproj（586MB） | 图像结果一致、无提速 | — | — | — | 保留 BF16 |

多轮对话缓存复用率 95.7–99%。单图请求约 500 image tokens（`vision.max_tokens=512`），整轮 ~5.5s（视觉编码 ~2.5s + prefill ~1s + 生成 ~1.8s）；`thinking: on` 会产生额外 reasoning token。

## 5. 新旧 256K+视觉 配置同口径对比（12-16 00:10）

旧 = 档 10 旧版（未含 KV_GROW_FLOOR/EXPDEC/PF_HC_REGION）；新 = ED 风格 profile（基座 + manual dflash2 + 新 env）

| ctx | 旧 prefill/decode | 新 prefill/decode | 变化 |
|---|---|---|---|
| 4K | 1926.3 / 91.0 | 1947.2 / 93.4 | +1.1% / +2.6% |
| 21.5K | 2044.1 / 94.7 | 1988.5 / 92.5 | −2.7% / −2.3% |
| 172K | 1863.7 / 77.0 | 1866.1 / 78.6 | +0.1% / +2.1% |
| 240K | **400 失败** `the K/V cannot grow to this prompt: no VRAM is left` | 1785.8 / 73.0 | **从不能跑到能跑** |

结论：≤172K 速度持平（噪声内）；真正的收益是 `STRATA_KV_GROW_FLOOR=16`（+`EXPDEC`、`PF_HC_REGION`）让 240K 不再 400，已写入档 10/12。

## 6. 与 EDvisasa（RTX 4070 笔记本）同配置公平对比（12-16 23:52，256K 关视觉，基座）

| ctx | 本机 4060 prefill/decode | EDvisasa 4070 | 差距来源 |
|---|---|---|---|
| 4K | 1953 / 94.5 | — | — |
| 21.5K | 2042 / 101.5 | 2162 / 97–108 | 已打平 |
| 172K | 1879.5 / 82.8 | 2048 / 104.2 | GPU 3072 vs 4608 SM（1.5×）、P-core 6 vs 8、内存带宽略低 |
| 240K | 1794.8 / 66.8 | 1942 / 101.2 | 同上；长文衰减来自 CPU 池 + attention 算力 |

参数层面没有差距（同引擎同布局同参数），差距是硬件。不要指望靠改参数在 4060 上追平 4070 的长文 decode。

## 7. 0.1.83 引擎试点（12-17，v2 隔离目录，256K k8v4 视觉 dflash2）

**两套 0.1.83 引擎的坑**：
- `strata-engine 0.1.83`（通用主引擎，527MB）→ 启动即失败 `native experts: expert geometry is not whole blocks`。它的 native experts 只支持 Q4_K/Q6_K/Q8_0 平面，自建 trunk40 的 gate/up 专家是 IQ4_XS，不兼容。
- `strata-q4-lite 0.1.83`（q4_lite 形态包，532MB，commit 158d71b461b2，含 `STRATA_PCIE_FAST_LINK`）→ **直接兼容现有 v3 pack，无需重建 pack**（Control 0.1.83 的 `iq_pack.py` 与 0.1.78 版 854 行逐行一致）。

**实测**（档 10 同参，仅换 q4_lite 0.1.83 + `STRATA_PCIE_FAST_LINK=1`；arena 16.25 GiB；PCIe probe 12.6 GB/s → pcie_frac 0.35，随后 CPU 池实测 38us/miss→ pcie_frac 自动收敛 0.15；DFlash2 正常，视觉回答正确 2.3s）：

| ctx | 0.1.83 prefill/decode | 0.1.79 基线 | 变化 |
|---|---|---|---|
| 4K | 1952.6 / 92.7 | 1952 / 87.6 | 0% / +5.8% |
| 21.5K | 2065.0 / 87.0 | 2010 / 99.7 | +2.7% / −12.7% |
| 172K | 1875.8 / 72.0 | 1874 / 72.6 | ~0 / ~0 |
| 240K | 1788.2 / 67.4 | 1794 / 73.2 | ~0 / −7.9% |

**追加 A/B**（同上口径）：

| 尝试 | 结果 | 结论 |
|---|---|---|
| `STRATA_PREFILL_CPU_SHARE_MAX=5120`（让 5120 chunk 吃 CPU share） | 21.5K 1995.9（−3.3%）、172K 1749.5（−6.7%） | 变差，弃用（强抬反而抢内存带宽） |
| 0.1.83 新参 `--spec-long-ctx 32768` | 172K decode 72.0→**79.3（+10%）**、240K 67.7（持平） | 只对 17 万档有边际收益，且仅 0.1.83 有 |
| `--prefill 6144`（触发 40/40 层 fused kernels） | 21.5K 2107.5（+2.1%）、172K 1845.3（−1.6%） | 基本打平 |
| `--pool-affinity measure` | 引擎自测 all(9 workers) 8.55ms vs p-cores(5) 7.51ms → 自选 p-cores | E 核无益，维持 p-cores |

**判定**：`STRATA_PCIE_FAST_LINK` 的收益依赖高速 PCIe（贡献者数据来自 x16 卡）；本机 PCIe x8 12.6GB/s 且 8240/10240 专家不在卡上，prefill 无收益、长文 decode 反而略降 → **不升级，继续 q4_lite 0.1.79**。

## 8. 草稿器

**MTP chain-v5 vs stock MTP**（12-12，256K 视觉）：

| 指标 | stock MTP | chain-v5 | 变化 |
|---|---|---|---|
| 短上下文 512 token 生成 | 72.5 | **76.0** | +4.8% |
| 草案接受率 | 71–73% | **77–82%** | +8 个点 |
| 250K 冷 prefill | 944.2 | **1035.9** | +9.7% |
| 250K decode | ~70.5 | ~72.7 | 持平 |

**DFlash2（selq4）vs MTP**（12-12，256K 视觉全开，4 轮中位）：

| 场景 | MTP | DFlash2 | 变化 |
|---|---|---|---|
| 中文自由解释 | 79.9 | 81.2 | +1.6%（噪声内） |
| 代码生成（LRU+单测） | 94.2 | **103.8** | **+10.2%** |
| 专家槽 | 1404 | 1513 | +109 |
| drafter 显存 | 563 MiB | 399 MiB | −164 MiB |

结论：DFlash2 为默认（尤其代码/结构化输出）；自由聊天持平。DFlash2 打包必须放 `<data_dir>/dflash2/`（data_dir 由 `--pack` 的 parents[1] 推断）。

## 9. 早期排障结论（为什么必须这样配）

- **128K 掉到 18 tok/s 的根因**：当时 `--kv int8` 且无 KV 流式，128K 的 KV 2.7GiB 全塞显存，把专家缓存压到 840 个 blob，只能反复读盘（单请求读 275GB）。改 `k8v4 + kv-resident` 后正常。
- **512K + k8v4 + 视觉一度判"不可兼得"**：差 1.65GiB（14.60 vs 16.25）→ 真实原因是后台程序占了内存；关掉程序 + 扩 pagefile 后原版 IQ4_XS 就能跑。
- **通用引擎 0.1.73/0.1.83 报 geometry 错**：引擎几何是编译期常量（q4_lite = H 2048 / FF 512），必须用 q4_lite 形态引擎。
- **`--ram-keep-gib`**：引擎默认会注入 `STRATA_RAM_KEEP_GIB=7`（`memory_guard`），会吃掉 7GB 导致 arena 差 7GB 降级——所以 profile 必须 `memory_guard:false` + `--ram-keep-gib 0`。
- **GPU 3072 SM vs 4070 4608 SM**、**P 核 6 vs 8** 解释了全部长文差距（见第 6 节）。
