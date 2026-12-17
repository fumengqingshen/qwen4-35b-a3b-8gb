# -*- coding: utf-8 -*-
"""EDvisasa-style 256K benchmark against a local OpenAI-compatible Strata server.

Usage (在部署根目录下运行，或显式设环境变量):
  set BENCH_LOG=E:/qwen4/logs/strata-serve.log
  set BENCH_MODEL=qwen4-35b-a3b-abliterated     (base 模型为 Qwen4-35B-A3B-UD-IQ4_XS)
  set BENCH_PORT=8090                          (默认 8085)
  python scripts/bench_ed256.py calib | short | mid | long
    short = 4K + 21.5K 两次请求；mid = 热身 + 21.5K + 172K；long = 172K + 243K
    （每次请求后从引擎日志解析 prompt 行：prefill tok/s、decode tok/s、draft 接受数）
"""
import json, re, sys, time, urllib.request, os

PORT = os.environ.get("BENCH_PORT", "8085")
URL = os.environ.get("BENCH_URL", "http://127.0.0.1:%s/v1/chat/completions" % PORT)
LOG = os.environ.get("BENCH_LOG", os.path.join("logs", "strata-serve.log"))
CALIB = os.environ.get("BENCH_CALIB", os.path.join("logs", "ed256-calib.json"))
MODEL = os.environ.get("BENCH_MODEL", "Qwen4-35B-A3B-UD-IQ4_XS")

PARA = ("在大语言模型推理中，预填充阶段会把整段提示一次性送进网络，计算所有层的注意力和前馈网络，"
        "并把每个位置的键值缓存下来；解码阶段则逐 token 生成，每一步只计算新位置并读取历史键值缓存。"
        "专家混合模型每一层有大量专家，但每个 token 只路由到少数几个，因此把热专家常驻显存、冷专家按需从内存或固态硬盘调入，"
        "是消费级显卡运行大模型的关键。量化的键值缓存可以显著降低显存占用，从而在同样的显存里放进更长的上下文或更多的专家槽位。")
HEAD = "下面是一段技术资料，请阅读后回答：这段话主要讲了什么？请分点概括。\n\n"
TASK = "\n\n请用中文概括上面材料的要点，分点回答。"

def log_size():
    try:
        return os.path.getsize(LOG)
    except OSError:
        return 0

def read_log_from(pos):
    with open(LOG, "rb") as f:
        f.seek(pos)
        return f.read().decode("utf-8", "replace")

def parse(last_lines):
    # latest "strata serve: prompt N tokens = ... read in X ms (P tok/s), C generated in Y ms (D tok/s)"
    res = {}
    for ln in last_lines.splitlines():
        m = re.search(r"strata serve: prompt (\d+) tokens = (\d+) reused \+ (\d+) read in (\d+) ms \(([\d.]+) tok/s\), (\d+) generated in (\d+) ms \(([\d.]+) tok/s\)", ln)
        if m:
            res = {"prompt_tokens": int(m.group(1)), "reused": int(m.group(2)),
                   "read_tokens": int(m.group(3)), "prefill_ms": int(m.group(4)),
                   "prefill_tps": float(m.group(5)), "gen_tokens": int(m.group(6)),
                   "decode_ms": int(m.group(7)), "decode_tps": float(m.group(8))}
        m2 = re.search(r"drafts accepted (\d+) of (\d+)", ln)
        if m2 and res:
            res["drafts_acc"] = int(m2.group(1)); res["drafts_tot"] = int(m2.group(2))
    return res

def ask(prompt, max_tokens, label):
    body = {"model": MODEL, "messages": [{"role": "user", "content": prompt}],
            "max_tokens": max_tokens, "temperature": 0, "stream": False}
    req = urllib.request.Request(URL, data=json.dumps(body).encode("utf-8"),
                                 headers={"Content-Type": "application/json"})
    pos = log_size()
    t0 = time.time()
    with urllib.request.urlopen(req, timeout=890) as r:
        d = json.load(r)
    wall = time.time() - t0
    time.sleep(0.4)
    info = parse(read_log_from(pos))
    u = d.get("usage", {})
    print(f"[{label}] wall={wall:.1f}s prompt_tokens={u.get('prompt_tokens')} completion={u.get('completion_tokens')} "
          f"| prefill={info.get('prefill_tps')} tok/s read={info.get('read_tokens')} reused={info.get('reused')} "
          f"| decode={info.get('decode_tps')} tok/s gen={info.get('gen_tokens')} drafts={info.get('drafts_acc')}/{info.get('drafts_tot')}",
          flush=True)
    return u, info

def build_prompt(repeats, tag=""):
    return HEAD + tag + (PARA + "\n") * repeats + TASK

def calib():
    u, _ = ask(build_prompt(10, "[CAL]"), 8, "calib")
    pt = u.get("prompt_tokens", 0)
    per = (pt - 40) / 10.0
    print(f"calib prompt_tokens={pt} -> approx {per:.2f} tok per PARA repeat", flush=True)
    json.dump({"per_repeat": per}, open(CALIB, "w"))
    return per

def get_per():
    try:
        return json.load(open(CALIB))["per_repeat"]
    except Exception:
        return calib()

def run_short():
    per = get_per()
    # warmup
    ask(build_prompt(2, "[W]"), 128, "warmup")
    for target, tag in ((4000, "[N4K]"), (21500, "[N21K]")):
        reps = max(1, int(round((target - 40) / per)))
        u, _ = ask(build_prompt(reps, tag), 512, f"prompt~{target}")
        print(f"   -> actual prompt_tokens={u.get('prompt_tokens')}", flush=True)

def run_long():
    per = get_per()
    for target, gens, tag in ((174100, 384, "[N174K]"), (243000, 256, "[N243K]")):
        reps = max(1, int(round((target - 40) / per)))
        u, _ = ask(build_prompt(reps, tag), gens, f"prompt~{target}")
        print(f"   -> actual prompt_tokens={u.get('prompt_tokens')}", flush=True)

def run_mid():
    """先热身再测 ~21.5K 与 ~172K（各一次），用于快速 A/B。"""
    per = get_per()
    ask(build_prompt(2, "[W]"), 128, "warmup")
    for target, gens, tag in ((21500, 442, "[N21K]"), (174100, 384, "[N174K]")):
        reps = max(1, int(round((target - 40) / per)))
        u, _ = ask(build_prompt(reps, tag), gens, f"prompt~{target}")
        print(f"   -> actual prompt_tokens={u.get('prompt_tokens')}", flush=True)

if __name__ == "__main__":
    mode = sys.argv[1] if len(sys.argv) > 1 else "calib"
    if mode == "calib": calib()
    elif mode == "short": run_short()
    elif mode == "long": run_long()
    elif mode == "mid": run_mid()
