#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""把下载好的 GGUF 转成 q4_lite 引擎需要的「原生 pack」布局（无需模型转换框架，全部用 Strata Terminal 自带工具）：

  1) qwen4_split_gguf.py  : shard1 → <out>/<name>-trunk40.gguf     (~19.92GB, 40 层 trunk 视图)
  2) iq_pack.py           : trunk40 → <out>/pack-trunk40/          (~810MB, dense.bin+index.txt+native_experts.txt+tokenizer)
  3) make_profile.py      : 生成 expert-profile.bin（82KB, 10240 对：40 层 × 256 专家）
  4) dflash2_pack.py      : dflash2-src/{model.safetensors,config.json} → dflash2/*.pack（q4_0 → selq4）

产物目录：
  base       -> <root>/strata-q4/{qwen4-35b-a3b-trunk40.gguf, pack-trunk40/, expert-profile.bin}
  abliterated-> <root>/strata-q4-abliterated/{qwen4-35b-a3b-abliterated-trunk40.gguf, pack-trunk40/, expert-profile.bin}
  dflash2    -> <root>/dflash2/qwen4-35b-a3b-dflash2.q4_0-selq4.pack（两个模型共用）

用法:
  python scripts/build_pack.py --root E:/qwen4 --strata-home C:/Users/me/AppData/Local/Strata --variant abliterated
  python scripts/build_pack.py --root E:/qwen4 --variant both --skip-dflash2
  （需要先跑过 fetch_strata.py 和 fetch_models.py；时长：split ~5-10 分钟，iq_pack ~10-20 分钟，看磁盘）
"""
import argparse
import hashlib
import os
import shutil
import subprocess
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
TOOL_MAKE_PROFILE = os.path.join(HERE, "tools", "make_profile.py")

VARIANTS = {
    "base": {
        "shard1": "models/UD-IQ4_XS/Qwen4-35B-A3B-UD-IQ4_XS-00001-of-00002.gguf",
        "out": "strata-q4",
        "trunk": "qwen4-35b-a3b-trunk40.gguf",
        "profile_from": None,
    },
    "abliterated": {
        "shard1": "models/UD-IQ4_XS-abliterated/Qwen4-35B-A3B-abliterated-UD-IQ4_XS-00001-of-00002.gguf",
        "out": "strata-q4-abliterated",
        "trunk": "qwen4-35b-a3b-abliterated-trunk40.gguf",
        "profile_from": "strata-q4/expert-profile.bin",   # 路由与原版一致，可直接复用；没有就自己生成
    },
}

TRUNK_BYTES = 19922402432
PROFILE_BYTES = 81944
PROFILE_SHA = "2d2b771dcf90d3a9d56b0ebb4180717eade94adbf4392308dfe90782040a292c"
DF2_PACK_BYTES = 405419008
DF2_SELQ4_BYTES = 222655488


def sha256_of(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for b in iter(lambda: f.read(8 << 20), b""):
            h.update(b)
    return h.hexdigest()


def run(cmd, cwd, desc):
    print("\n=== %s ===\n%s" % (desc, " ".join(cmd)), flush=True)
    t0 = time.time()
    env = dict(os.environ)
    for k in ("HTTPS_PROXY", "HTTP_PROXY", "ALL_PROXY", "https_proxy", "http_proxy", "all_proxy"):
        env.pop(k, None)
    env["PYTHONUTF8"] = "1"
    env["PYTHONNOUSERSITE"] = "1"
    r = subprocess.run(cmd, cwd=cwd, env=env)
    if r.returncode != 0:
        raise SystemExit("FAILED (%d): %s" % (r.returncode, desc))
    print("  done in %.0fs" % (time.time() - t0), flush=True)


def build_one(variant, root, term, py, tools, args):
    v = VARIANTS[variant]
    src = os.path.join(root, *v["shard1"].split("/"))
    out = os.path.join(root, v["out"])
    os.makedirs(out, exist_ok=True)
    if not os.path.exists(src):
        raise SystemExit("missing %s — 先跑 scripts/fetch_models.py --variant %s" % (src, variant))
    if os.path.getsize(src) != 20516282464 and not args.force_size:
        raise SystemExit("shard1 size %d != 20516282464（下载不完整？）: %s" % (os.path.getsize(src), src))
    if os.path.getsize(src) != 20516282464:
        print("WARN: shard1 size is %d (expected 20516282464), continue because --force-size" % os.path.getsize(src))

    trunk = os.path.join(out, v["trunk"])
    pack = os.path.join(out, "pack-trunk40")
    prof = os.path.join(out, "expert-profile.bin")

    if not (os.path.exists(trunk) and os.path.getsize(trunk) == TRUNK_BYTES):
        if os.path.exists(trunk):
            os.remove(trunk)
        run([py, os.path.join(tools, "qwen4_split_gguf.py"), "--gguf", src, "--out", trunk], term, "split trunk40 (%s)" % variant)
    else:
        print("[skip] trunk40 exists: %s" % trunk)
    if not os.path.exists(trunk) or os.path.getsize(trunk) != TRUNK_BYTES:
        raise SystemExit("trunk40 size %d != %d: %s" % (os.path.getsize(trunk) if os.path.exists(trunk) else -1, TRUNK_BYTES, trunk))

    if not os.path.exists(os.path.join(pack, "native_experts.txt")):
        run([py, os.path.join(tools, "iq_pack.py"), "--gguf", trunk, "--out", pack, "--compat-bf16"], term, "iq_pack (%s)" % variant)
    else:
        print("[skip] pack exists: %s" % pack)
    for f in ("index.txt", "native_experts.txt", "dense.bin", "tokenizer"):
        if not os.path.exists(os.path.join(pack, f)):
            raise SystemExit("pack incomplete: missing " + f)

    reuse = v.get("profile_from")
    if os.path.exists(prof) and os.path.getsize(prof) == PROFILE_BYTES:
        print("[skip] expert-profile exists: %s" % prof)
    elif reuse and os.path.exists(os.path.join(root, *reuse.split("/"))):
        shutil.copy2(os.path.join(root, *reuse.split("/")), prof)
        print("[copy] expert-profile from %s" % reuse)
    else:
        run([py, TOOL_MAKE_PROFILE, "--no-base", "--n-layer", "40", "--n-expert", "256", "--out", prof], term, "make_profile")
    if os.path.getsize(prof) != PROFILE_BYTES:
        raise SystemExit("expert-profile size %d != %d" % (os.path.getsize(prof), PROFILE_BYTES))
    got = sha256_of(prof)
    if got != PROFILE_SHA:
        print("WARN: expert-profile sha256 %s != reference %s (工具版本不同？通常仍可用)" % (got[:12], PROFILE_SHA[:12]))
    else:
        print("[ok] expert-profile sha256 matches reference")
    print("DONE %s -> %s" % (variant, out), flush=True)


def build_dflash2(root, term, py, tools, args):
    src_dir = os.path.join(root, "dflash2-src")
    model = os.path.join(src_dir, "model.safetensors")
    cfg = os.path.join(src_dir, "config.json")
    out_dir = os.path.join(root, "dflash2")
    p1 = os.path.join(out_dir, "qwen4-35b-a3b-dflash2.q4_0.pack")
    p2 = os.path.join(out_dir, "qwen4-35b-a3b-dflash2.q4_0-selq4.pack")
    if os.path.exists(p2) and os.path.getsize(p2) == DF2_SELQ4_BYTES:
        print("[skip] dflash2 pack exists: %s" % p2)
        return
    if not (os.path.exists(model) and os.path.exists(cfg)):
        print("[warn] 没有 dflash2-src/{model.safetensors,config.json}，跳过 DFlash2 打包（可只跑 MTP）")
        return
    os.makedirs(out_dir, exist_ok=True)
    if not (os.path.exists(p1) and os.path.getsize(p1) == DF2_PACK_BYTES):
        run([py, os.path.join(tools, "dflash2_pack.py"), model, cfg, p1, "--q4_0"], term, "dflash2 pack q4_0")
    if not (os.path.exists(p1) and os.path.getsize(p1) == DF2_PACK_BYTES):
        raise SystemExit("dflash2 q4_0 pack size unexpected")
    run([py, os.path.join(tools, "dflash2_pack.py"), "--convert-selector", p1, p2], term, "dflash2 convert selector -> selq4")
    if os.path.getsize(p2) != DF2_SELQ4_BYTES:
        raise SystemExit("dflash2 selq4 pack size %d != %d" % (os.path.getsize(p2), DF2_SELQ4_BYTES))
    print("DONE dflash2 -> %s" % p2)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--root", required=True)
    ap.add_argument("--strata-home", default=None)
    ap.add_argument("--terminal-version", default="0.1.78")
    ap.add_argument("--variant", choices=["base", "abliterated", "both"], default="abliterated")
    ap.add_argument("--skip-dflash2", action="store_true")
    ap.add_argument("--force-size", action="store_true", help="允许 shard1 大小不是 20516282464（调试用）")
    a = ap.parse_args()

    home = a.strata_home or os.path.join(os.environ.get("LOCALAPPDATA", os.path.expanduser("~\\AppData\\Local")), "Strata")
    term = os.path.join(os.path.abspath(home), "terminal", a.terminal_version)
    py = os.path.join(term, "python", "python.exe" if os.name == "nt" else "python")
    tools = os.path.join(term, "tools")
    if not os.path.exists(py) or not os.path.exists(os.path.join(tools, "iq_pack.py")):
        raise SystemExit("terminal not found at %s — 先跑 scripts/fetch_strata.py" % term)
    root = os.path.abspath(a.root)

    variants = ["base", "abliterated"] if a.variant == "both" else [a.variant]
    for v in variants:
        build_one(v, root, term, py, tools, a)
    if not a.skip_dflash2:
        build_dflash2(root, term, py, tools, a)
    print("\nALL PACKS DONE. 下一步: python scripts/render_profiles.py --root %s --strata-home %s" % (root, os.path.abspath(home)))


if __name__ == "__main__":
    main()
