# AGENTS.md — 给 AI 编程代理的入口

如果你是被要求「按这个仓库把 Qwen4-35B-A3B 在用户 Windows 机器上部署起来」的 AI Agent：

1. **先读 [`AI_DEPLOY.md`](AI_DEPLOY.md)**，按里面的步骤和验收标准执行；它自包含，不需要读别的文件就能开工。
2. 遇到报错先查 [`docs/TROUBLESHOOTING.md`](docs/TROUBLESHOOTING.md) 的对照表。
3. 想解释「为什么这样配」或回答用户调优问题，看 [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md) 与 [`docs/RESULTS.md`](docs/RESULTS.md)。

约定：
- 不要提交任何模型权重、转换产物、引擎二进制（`.gitignore` 已忽略，也请不要用 git add -f）。
- 不要修改 `scripts/` 下的校验与校验值（SHA256/大小），除非用户明确要求换版本。
- 本仓库假定 Windows 10/11 x64 + NVIDIA RTX 20 系及以上（CUDA 能力 >= 7.5）、8GB 显存、32GB 内存。
  硬件不满足时先如实告诉用户，不要硬跑。
- 下载量大（模型约 33–53GB，组件约 0.8GB），执行 `fetch_models.py` 前先和用户确认磁盘空间与网络。
- 配置里的 `{{ROOT}}` / `{{STRATA_HOME}}` 由 `scripts/render_profiles.py` 渲染，不要手工改 `config/` 里的模板。
- 默认推荐 256K 档（档 10/12）；512K 档需要关闭其它大内存程序并且把 pagefile 扩到 40GB 以上，详见 AI_DEPLOY.md 第 6 步。
