# 档位（presets）说明

每个档位是一组**不含路径的模型参数**；模型文件（`config/models/*.json`）提供路径与 `exe`。
两者由 `scripts/render_profiles.py` 组合渲染（规则与 `gui/Qwen4Shell` 一致：路径来自模型、参数来自档位）。

| 文件 | 标签 | KV / 上下文 | 预估内存* | 用途 / 说明 |
|---|---|---|---|---|
| 01-64k-balanced | 01 · 64K 均衡（推荐） | k8v4 / 64K | ≈19.2 GB | 短上下文日常，kv-resident 16384 |
| 02-32k-lowmem | 02 · 32K 省内存 | k8v4 / 32K | ≈19.0 GB | 内存最紧时用 |
| 03-128k-longctx | 03 · 128K 长上下文 | k8v4 / 128K | ≈19.7 GB | k8v4 + KV 流式，128K 不掉速 |
| 04-text-fast | 04 · 纯文本（关视觉） | k8v4 / 64K | ≈18.2 GB | 不要图片时省 ~1GB |
| 05-safe-reserve | 05 · 保守（预留 2G） | k8v4 / 64K | ≈21.2 GB | 显存/内存更保守的预留 |
| 06-256k-longctx | 06 · 256K 长上下文（最稳 81 tok/s） | k8v4 / 256K | ≈20.7 GB | 旧 256K 档（缺 KV_GROW_FLOOR，240K 会 400）；新机器请优先用 10/12 |
| 07-256k-mtp-chainv5 | 07 · 256K + chain-v5 MTP（对照） | k8v4 / 256K | ≈20.7 GB | 草稿器切回 MTP 的对照组 |
| 08-512k-longctx | 08 · 512K 可用版（q4_0，74 tok/s） | q4_0 / 512K | ≈21.6 GB | 内存不够 24.6GB 时的 512K（KV 只 2.81GiB） |
| **09-512k-k8v4-hq** | **09 · 512K k8v4 高精度（YaRN，需可用内存≥22GiB）** | k8v4 / 512K | ≈22.7 GB | **512K + k8v4 + 视觉** 旗舰档（YaRN 外推；实际要空闲 ≥24.6GiB + pagefile 40GB） |
| **10-256k-k8v4-tuned-exp** | **10 · 256K k8v4 调优（ED 风格 · 支持 240K）** | k8v4 / 256K | ≈20.7 GB | **日常默认**：ED 风格参数 + `KV_GROW_FLOOR=16/EXPDEC/PF_HC_REGION` |
| 11-512k-k8v4-decode-first | 11 · 512K 解码优先（head-alias：decode≈+7%，prefill −17%） | k8v4 / 512K | ≈22.7 GB | 09 + `--short-read 0 --prefill-head-alias`，需要 decode 才选 |
| **12-256k-k8v4-vision-longctx** | **12 · 256K k8v4 视觉长文（kv-resident 65536：170K+ decode +12~18%）** | k8v4 / 256K | ≈20.7 GB | **超长文档默认**：档 10 + `--kv-resident 65536` |

\* 预估内存 ≈ `16.25(arena) + KV + 1.0(视觉) + 1.5(余量) + ram-keep`（GUI 的估算公式）。
**最终判据只看引擎日志是否 `loaded 16.25 GiB`**；出现 `not enough RAM` / `resident RAM mode` / `FileExpertSource` 即为降级。

## 参数要点（档 10 / 12 所代表的意思）

```
--expert-cache 2000 --expert-cache-per-layer     显存专家槽（2000 请求→1880 实际）
--kv k8v4 --kv-grow --max-context 262144         KV 精度 + 按需增长
--prefill 5120 --vram-reserve-mib 128            预填充 chunk / 给显示留的显存
--adapt-every 12 --adapt-swaps 64 --adapt-decay 0.90   自适应专家换入
--prompt-cache-tail --expert-cache-per-layer      ED 风格（档 10）
--conversation-cache-mib 1536 … --conversation-spill-mib 8192 --conversation-spill-persist   多轮缓存
--pool-affinity p-cores --host-core last         CPU 专家池（实测 p-cores 最优）
--spec 6 --draft-conf 0.5                        DFlash2 推测解码
--vision                                        启用视觉（vision 段来自模型）
--ram-keep-gib 0                                配合顶层 memory_guard:false（必须）
env: STRATA_QSA_K8V4_TC=1 GRAPH_PRIO=1 PREFILL_WARM=0 ROUTE_TAIL_SKIP=0
     ARENA_PIN_GIB=12 PIN_BY_NEED=1 SSD_KEEPALIVE=1
     EXPDEC=1 KV_GROW_FLOOR=16 PF_HC_REGION=1   （后三个是档 10 新增的 ED 风格稳定项）
```

> 模板里的 `drafting` 写的是 `"dflash2"`：在 **0.1.79 + Terminal 0.1.78** 下实测自动生效（引擎启动行会写出
> `--draft dflash2 --draft-model …selq4.pack --draft-tap block-input --draft-fallback none --spec 6 --draft-conf 0.35`；
> 注意 `--draft-conf` 会被 Terminal 改写为 0.35，想要 0.5 需 `manual` 或 `user_args`）。
> 但在 **0.1.83 q4_lite** 上，Terminal 的自动 dflash2 探测依赖 `exe --features`，该引擎不支持此参数，会**静默退回 MTP**
> （启动行变成 `--mtp … --spec 3 --spec-min-p 0.5`）——这是实验结果 profile 改用 `"drafting": "manual"` + 显式
> `--draft dflash2 --draft-model <ROOT>/dflash2/qwen4-35b-a3b-dflash2.q4_0-selq4.pack --draft-tap block-input --draft-fallback none --mtp-draft-vocab <STRATA_HOME>/terminal/0.1.78/data/draft_vocab.bin`
> 的原因。**判断方法**：看引擎日志 `engine started:` 行里是 `--draft dflash2` 还是 `--mtp … --spec 3`。

## 占位符

模板里的路径是 `{{ROOT}}`（部署根目录）与 `{{STRATA_HOME}}`（Strata 安装目录）。
不要手改模板；用 `python scripts/render_profiles.py --root <ROOT> --strata-home <STRATA_HOME>` 渲染。
