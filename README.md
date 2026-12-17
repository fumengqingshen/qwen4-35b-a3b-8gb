# Qwen4-35B-A3B on 8GB VRAM（RTX 4060 Laptop）— Strata q4_lite 部署与调优方案

> 在一台 **8GB 显存** 的笔记本（RTX 4060 Laptop / i9-13900H / 32GB RAM / Windows 11）上，
> 用 Strata 的 `q4_lite` 引擎 + 自己切出来的 `trunk40` + 原生专家 `pack`，把 **Qwen4-35B-A3B（UD-IQ4_XS，35B 总参 / 3B 激活）**
> 跑到 **512K 上下文 + k8v4 KV 精度 + 视觉 + DFlash2 推测解码**，并给出一套 256K 下可日常使用的调优档位、
> 完整实测数据，以及**可以让 AI 编程代理直接照着部署**的脚本与手册。

仓库不含模型权重与引擎二进制，只放方案、配置、脚本与结果。
想直接让 AI 帮你装：把本仓库丢给 WorkBuddy / Claude Code / Codex / Cursor 等代理，说「按 AI_DEPLOY.md 给我部署」。

---

## 成果速览（全部为实测，环境见下）

| 项目 | 结果 |
|---|---|
| **512K + k8v4 + 视觉 + abliterated** | arena 真建成 `loaded 16.25 GiB`；KV `k8v4` 3.98 GiB 驻 pinned RAM；decode 中位 **73.3 tok/s**（均值 74.6，58.6–100.4）；实测跑到 **108,783 tokens** |
| **256K k8v4 + 视觉（日常档 12）** | 4K 1892/89.3 · 21.5K 1959/95.1 · 172K 1829/**85.6** · 240K 1750/**82.0**（prefill/decode tok/s；长文 decode 比基线 **+12~18%**） |
| **256K k8v4 + 视觉（档 10 基线）** | 4K 1952/87.6 · 21.5K 2010/99.7 · 172K 1874/72.6 · 240K 1794/73.2 |
| **DFlash2 草稿器** | 代码生成 94.2 → **103.8 tok/s（+10.2%）**；闲聊持平（+1.6%）；drafter 显存 563→399 MiB，专家槽 1404→1513 |
| **MTP chain-v5** | 短上下文 72.5 → **76.0 tok/s**；接受率 71–73% → **77–82%**；250K 冷 prefill 944 → **1036 tok/s** |
| **240K 不再 400** | 旧配置 240K 直接报 `the K/V cannot grow to this prompt: no VRAM is left`；加 `STRATA_KV_GROW_FLOOR=16` 后 240K 正常（1785.8/73.0） |
| **512K 调优** | `--rope-scaling yarn --rope-scale 2` 零代价消除超训练长度警告；`--prefill-head-alias`（+`--short-read 0`）把槽 1501→1846、decode +5~7% 但 prefill −17%（档 11 可选） |
| **0.1.83 引擎试点** | 两套 0.1.83 引擎都排查过：通用 `strata-engine` 与自建 IQ 专家不兼容；`q4_lite 0.1.83` 兼容但实测无收益（prefill 0~+2.7%，decode 长文 −8~−13%）→ **不升级，继续用 0.1.79** |
| **与 EDvisasa（RTX 4070）公平对比** | 同引擎同布局短上下文已打平；长文差距来自硬件（GPU 3072 vs 4608 SM、6P vs 8P），不是参数问题 |

详细数据、失败/负收益实验全部记录在 [`docs/RESULTS.md`](docs/RESULTS.md)。

---

## 实测硬件与软件

| | 本方案实测环境 |
|---|---|
| GPU | NVIDIA RTX 4060 Laptop **8GB**（sm_89，3072 SM，PCIe x8，host→device 实测 **12.5–12.6 GB/s**） |
| CPU | Intel i9-13900H（6 P-cores / 12 threads + 8 E-cores，实测 CPU 专家池用 5 个 P-core worker 最快） |
| 内存 | 32GB DDR（512K+k8v4+视觉要 24.6 GiB 空闲；256K+视觉要 ~20 GiB 空闲） |
| 系统 | Windows 11 x64；pagefile 扩到 ~40GB 供 512K 用 |
| 组件 | Strata **Terminal 0.1.78** + **q4_lite 引擎 0.1.79**（`strata.exe` / `strata-vision.exe`） |
| 模型 | Unsloth `Qwen4-35B-A3B-GGUF` 的 **UD-IQ4_XS**（2 分片 32GB）+ 官方视觉 `mmproj-BF16.gguf`；可选去限制版 `SC117/Qwen4-35B-A3B-abliterated-UD-GGUF` |
| 加速件 | `trunk40` 视图 19.92GB + `pack-trunk40` 810MB + `expert-profile.bin` 82KB；MTP chain-v5 521MB；DFlash2 selq4 223MB |

> 硬件下限：NVIDIA RTX 20 系及以上（CUDA 能力 ≥ 7.5）、8GB 显存、32GB 内存。显存更小/内存更小会退回从磁盘读专家（16 tok/s 级别），不建议。

---

## 快速开始（3+2 步，手动）

前置：Windows 10/11 x64，Python 3.10+（仅部署脚本用），`git`，磁盘预留 **~90GB**（模型 33GB + trunk40/pack 2×21GB + 组件与临时文件）。
`ROOT` 用纯英文、无空格路径（例如 `D:/qwen4`）。

```bat
git clone https://github.com/fumengqingshen/qwen4-35b-a3b-8gb.git
cd qwen4-35b-a3b-8gb

:: 1) 装 Strata 组件（Terminal 0.1.78 + q4_lite 引擎 0.1.79，固定版本 + SHA256 校验，默认装到 %LOCALAPPDATA%\Strata）
python scripts\fetch_strata.py

:: 2) 下模型（约 33GB；默认 abliterated，可换 --variant base 或 both；断点续传 + 校验）
python scripts\fetch_models.py --root D:/qwen4 --variant abliterated

:: 3) 切 trunk40 + 建 pack + 生成 expert-profile + 打包 DFlash2（约 30~50 分钟，看磁盘）
python scripts\build_pack.py --root D:/qwen4 --variant abliterated

:: 4) 渲染配置：把 config/ 模板里的 {{ROOT}}/{{STRATA_HOME}} 换成真实路径
python scripts\render_profiles.py --root D:/qwen4 --strata-home "%LOCALAPPDATA%\Strata"
::    → 生成 D:/qwen4/gui/models/*.json、gui/presets/*.json、run-profiles/*.json（24 个完整 profile）

:: 5) 冒烟测试：用档 10（256K k8v4 视觉）起一个临时服务，验证文本 + 图片
python scripts\smoke_test.py --profile "D:/qwen4/run-profiles/02-abliterated-iq4xs__10-256k-k8v4-tuned-exp.json" ^
    --port 8090 --model qwen4-35b-a3b-abliterated --image D:/qwen4/test.png
```

看到 `PASS text`（以及 `PASS vision`）即部署成功。服务默认 OpenAI 兼容接口 `http://127.0.0.1:8090/v1`。
之后长期使用：`<Strata>\terminal\0.1.78\bin\strata.cmd serve --profile <run-profile.json> --host 127.0.0.1 --port 8085`
（**先清掉 `HTTPS_PROXY/HTTP_PROXY/ALL_PROXY` 等变量**，否则 serve 可能异常）。

## 让 AI 帮你部署

- 直接对 AI 代理说：*「读这个仓库的 AI_DEPLOY.md，按里面的步骤和验收标准在我的 Windows 电脑上部署 Qwen4-35B-A3B」*。
- [`AI_DEPLOY.md`](AI_DEPLOY.md) 是给 Agent 的完整 runbook：环境体检、决策树（选哪套模型/档位）、逐步命令、验收门、失败对照表与禁止事项。
- 本仓库根目录还有 [`AGENTS.md`](AGENTS.md)（给代理的入口约定）。

评估与调参用脚本：
- `scripts/bench_ed256.py`：4K / 21.5K / 172K / 240K 基准（环境变量 `BENCH_PORT` / `BENCH_LOG` / `BENCH_MODEL`，模式 `short|mid|long|calib`）
- `scripts/smoke_test.py`：health + 文本 +（可选）图片
- 图形化控制台（可选）：[`gui/`](gui/README.md) —— WPF 三标签控制台：模型 × 档位即时组合、配置预览、日志/引擎日志、启动/停止、另存档位。

---

## 档位表（`config/presets/`，共 12 个）

「预估内存」= 16.25(arena) + KV + 视觉 1.0 + 余量 1.5 + ram-keep，实际能否建成只看引擎日志的 `loaded 16.25 GiB`。

| 档位 | 说明 | KV / 上下文 | 预估内存 |
|---|---|---|---|
| 01 | 64K 均衡（推荐日常） | k8v4 / 64K | ≈19.2 GB |
| 02 | 32K 省内存 | k8v4 / 32K | ≈19.0 GB |
| 03 | 128K 长上下文 | k8v4 / 128K | ≈19.7 GB |
| 04 | 纯文本（关视觉） | k8v4 / 64K | ≈18.2 GB |
| 05 | 保守（预留 2G） | k8v4 / 64K | ≈21.2 GB |
| 06 | 256K 长上下文（最稳 81 tok/s） | k8v4 / 256K | ≈20.7 GB |
| 07 | 256K + chain-v5 MTP（对照） | k8v4 / 256K | ≈20.7 GB |
| 08 | 512K 可用版（q4_0，74 tok/s） | q4_0 / 512K | ≈21.6 GB |
| **09** | **512K k8v4 高精度（YaRN，需可用内存 ≥22GiB）** | k8v4 / 512K | ≈22.7 GB |
| **10** | **256K k8v4 调优（ED 风格 · 支持 240K）** | k8v4 / 256K | ≈20.7 GB |
| 11 | 512K 解码优先（head-alias：decode≈+7%，prefill −17%） | k8v4 / 512K | ≈22.7 GB |
| **12** | **256K k8v4 视觉长文（kv-resident 65536：170K+ decode +12~18%）** | k8v4 / 256K | ≈20.7 GB |

- 模型：`01-original-iq4xs`（原版）与 `02-abliterated-iq4xs`（去限制版，只改 L8–L33 78 个张量，其余逐字节一致）。两者共用同一套档位。
- 日常建议：**短问答 / 多轮聊天用 10**；**超长文档用 12**；只有需要 512K 且能关掉其它大内存程序时才用 09/11（见下）。
- 512K 硬门槛：空闲内存 **≥ 24.6 GiB**、commit limit ≥ 40.5 GiB（pagefile 扩到 ~40GB）。差一点就会 `FileExpertSource` 降级到 16 tok/s。1M 上下文不可行（KV 5.6GiB + 8GiB headroom > 物理内存）。

---

## 为什么能跑起来（一页版）

1. **模型**：Qwen4-35B-A3B 每层 256 专家 top-8，每 token 只算极少参数，4bit（UD-IQ4_XS）权重适合 8GB 卡「热专家常驻显存 + 冷专家从内存流式取」。
2. **引擎必须是 q4_lite 几何**：Strata 引擎把模型几何编译成常量（H=2048、FF=512）。通用引擎会报 `expert geometry is not whole blocks`，必须用 q4_lite 形态的 `strata.exe`。
3. **自建原生 pack**：`qwen4_split_gguf.py` 把 Unsloth 分片切成 40 层 `trunk40.gguf`（19.92GB）；`iq_pack.py --compat-bf16` 生成 `pack-trunk40`（dense.bin 810MB + 索引 + 原生专家表 + tokenizer）；`make_profile.py` 生成专家热度表 `expert-profile.bin`。
4. **内存三块账**：专家 arena **16.25 GiB**（RAM，必须整块建成，否则退化为读盘 16 tok/s）+ KV（k8v4：256K≈2.0GiB / 512K=3.98GiB 驻 pinned RAM）+ 视觉塔 ~1GB（CPU 跑，不占显存）。
5. **显存怎么分（8GB）**：专家缓存 2000 槽（→1880 槽 2.98GiB）+ 少量 KV + DFlash2 drafter 399MiB + dense/投影。`--kv-resident` 让 KV 大部放 RAM、把显存放给专家槽；`--kv-grow` 随上下文增长再回收槽位。
6. **专家调度**：只驻 2000 槽，其余 8240 个专家在 RAM/磁盘；解码/预填充时 GPU 流式通过 PCIe 取（12.6GB/s）或交给 5 个 P-core 的 CPU 池算（约 44GB/s 等效带宽，`pcie_frac` 自动收敛到 0.15）。
7. **KV 精度**：`k8v4` = INT8 的 K（注意力分数精确）+ 旋转 Q4_0 的 V，816 B/cell；比 `int8`/`fp16` 省一半，比 `q4_0` 精度高（512K 下 `q4_0` 是 2.81GiB，`k8v4` 是 3.98GiB）。
8. **推测解码**：DFlash2（`draft-tap block-input`，`--spec 6`）或 MTP chain-v5；代码/结构化输出收益最大。

更细的原理、参数含义与内存公式见 [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md)；踩过的坑见 [`docs/TROUBLESHOOTING.md`](docs/TROUBLESHOOTING.md)。

---

## 仓库结构

```
.
├─ README.md                 本文件
├─ AI_DEPLOY.md              给 AI 代理的部署 runbook（自包含）
├─ AGENTS.md                 代理入口约定
├─ config/
│  ├─ models/                模型模板（路径为 {{ROOT}} / {{STRATA_HOME}} 占位符）
│  └─ presets/               12 个参数档位模板（不含路径）
├─ scripts/
│  ├─ fetch_strata.py        下载+校验+解压 Terminal 0.1.78 / 引擎 0.1.79（直连失败自动走镜像）
│  ├─ fetch_models.py        按 models.json 断点续传下载模型/辅助文件
│  ├─ models.json            模型文件清单（来源、大小、SHA256）
│  ├─ build_pack.py          split → iq_pack → expert-profile → dflash2 pack
│  ├─ render_profiles.py     模板渲染 + 24 个模型×档位完整 profile
│  ├─ smoke_test.py          health / 文本 / 视觉冒烟
│  ├─ bench_ed256.py         256K 4K/21.5K/172K/240K 基准
│  └─ tools/make_profile.py  生成 expert-profile.bin（来自 Strata Terminal tools）
├─ gui/                      可选 WPF 控制台源码（.NET 8，自行编译）
└─ docs/
   ├─ RESULTS.md             全部实测数据（含失败/负收益实验）
   ├─ ARCHITECTURE.md        原理、内存/显存账、参数地图
   └─ TROUBLESHOOTING.md     报错 → 原因 → 修复 对照表
```

## 引用与许可

- 引擎/终端：[Niko1221/Strata](https://github.com/Niko1221/Strata)（按原项目许可；本仓库只下载官方 release 并校验 SHA256）
- 基座模型：[unsloth/Qwen4-35B-A3B-GGUF](https://huggingface.co/unsloth/Qwen4-35B-A3B-GGUF)（UD-IQ4_XS）
- 去限制版：`SC117/Qwen4-35B-A3B-abliterated-UD-GGUF`
- MTP chain-v5：`zjj1993/Qwen4-35B-A3B-MTP-ChainTuned`（`strata-v5/`）
- DFlash2：[RadixArk/Qwen4-35B-A3B-Dflash2](https://huggingface.co/RadixArk/Qwen4-35B-A3B-Dflash2)（Apache-2.0）
- 调优参考：[EDvisasa/rtx4070-local-llm-tuning](https://github.com/EDvisasa/rtx4070-local-llm-tuning)（档 10 的 ED 风格参数来源）
- 硬件启发：[wiseaser/qwen4-35b-on-8gb-vram-80toks](https://github.com/wiseaser/qwen4-35b-on-8gb-vram-80toks)

本仓库内的脚本、配置与文档以 **MIT** 发布（见 `LICENSE`）；模型权重与上述第三方组件**不在仓库中**，使用时遵循各自原始许可。去限制版模型仅供研究，请遵守当地法律与模型原始条款。
