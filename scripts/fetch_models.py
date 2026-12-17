#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""按 scripts/models.json 下载模型与辅助文件（断点续传 + 多分片 + SHA256 校验）。

用法（在仓库根目录执行）：
  python scripts/fetch_models.py --root E:/qwen4 --variant abliterated   # 33GB：abl shard1 + 共用 shard2/mmproj + MTP + DFlash2 原始权重
  python scripts/fetch_models.py --root E:/qwen4 --variant base         # 32GB：原版
  python scripts/fetch_models.py --root E:/qwen4 --variant both         # 53GB：两套模型
  python scripts/fetch_models.py --root E:/qwen4 --variant abliterated --dry-run   # 只看要下什么
  python scripts/fetch_models.py --root E:/qwen4 --only mtp-dense,df2-model       # 只下指定 id

说明：
  - 默认走 https://hf-mirror.com；可用 --mirror 换成 https://huggingface.co 或其它 HF 镜像。
  - 已存在且大小/SHA256 对得上的文件会跳过；下载是 16 分片 Range 并行 + 每片重试，落盘 .parts 目录可续传。
  - 只下载权重/数据，不下载任何可执行组件（引擎/终端由 scripts/fetch_strata.py 负责）。
"""
import argparse
import concurrent.futures as cf
import hashlib
import json
import os
import shutil
import sys
import time
import urllib.parse
import urllib.request

HERE = os.path.dirname(os.path.abspath(__file__))
MAN = os.path.join(HERE, "models.json")

COMMON = ["mmproj", "mtp-dense", "mtp-dense-txt", "mtp-draft-vocab", "mtp-experts",
          "mtp-experts-txt", "df2-config", "df2-model"]
VARIANTS = {
    "base": ["base-shard1", "base-shard2"] + COMMON,
    "abliterated": ["abl-shard1", "abl-shard2"] + COMMON,
    "both": ["base-shard1", "base-shard2", "abl-shard1", "abl-shard2"] + COMMON,
}


def size_of(p):
    try:
        return os.path.getsize(p)
    except OSError:
        return -1


def sha256_of(p, label=""):
    h = hashlib.sha256()
    done = 0
    t0 = time.time()
    total = size_of(p)
    with open(p, "rb") as f:
        while True:
            b = f.read(8 << 20)
            if not b:
                break
            h.update(b)
            done += len(b)
            if total > 2 << 30 and time.time() - t0 > 10:
                print("    hashing %s: %.0f%%" % (label or os.path.basename(p), done * 100.0 / total), flush=True)
                t0 = time.time()
    return h.hexdigest()


def head(url, timeout=30):
    req = urllib.request.Request(url, method="HEAD", headers={"User-Agent": "Mozilla/5.0"})
    try:
        with urllib.request.urlopen(req, timeout=timeout) as r:
            return int(r.headers.get("Content-Length") or 0)
    except Exception:
        return 0


def fetch(url, out, parts=16, tries=10, size_hint=0):
    size = head(url)
    if size <= 0:
        size = size_hint
    if size <= 0:
        raise RuntimeError("cannot determine size of " + url)
    tmp = out + ".parts"
    os.makedirs(tmp, exist_ok=True)
    chunk = (size + parts - 1) // parts

    def one(i):
        s, e = i * chunk, min((i + 1) * chunk - 1, size - 1)
        if s > e:
            return True
        p = os.path.join(tmp, "p%d" % i)
        want = e - s + 1
        for _ in range(tries):
            have = size_of(p)
            if have == want:
                return True
            if have > want:
                os.remove(p)
                have = 0
            try:
                req = urllib.request.Request(url, headers={"Range": "bytes=%d-%d" % (s + have, e), "User-Agent": "Mozilla/5.0"})
                with urllib.request.urlopen(req, timeout=120) as r, open(p, "ab") as f:
                    while True:
                        b = r.read(1 << 20)
                        if not b:
                            break
                        f.write(b)
            except Exception:
                time.sleep(2)
        return size_of(p) == want

    t0 = time.time()
    with cf.ThreadPoolExecutor(max_workers=parts) as ex:
        ok = all(ex.map(one, range(parts)))
    if not ok:
        raise RuntimeError("download incomplete (resume by re-running): " + out)
    os.makedirs(os.path.dirname(out) or ".", exist_ok=True)
    with open(out, "wb") as fo:
        for i in range(parts):
            p = os.path.join(tmp, "p%d" % i)
            if os.path.exists(p):
                with open(p, "rb") as fi:
                    shutil.copyfileobj(fi, fo, 8 << 20)
                os.remove(p)
    try:
        os.rmdir(tmp)
    except OSError:
        pass
    dt = max(1e-6, time.time() - t0)
    print("    got %.2f GB in %.0fs (%.1f MB/s)" % (size / 1e9, dt, size / 1e6 / dt), flush=True)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--root", required=True, help="部署根目录（对应配置模板里的 {{ROOT}}）")
    ap.add_argument("--variant", choices=list(VARIANTS), default="abliterated")
    ap.add_argument("--only", default="", help="逗号分隔的 id，只下这些（覆盖 --variant）")
    ap.add_argument("--mirror", default=None, help="HF 镜像地址，默认读 models.json 的 huggingface_mirror")
    ap.add_argument("--parts", type=int, default=16)
    ap.add_argument("--dry-run", action="store_true")
    ap.add_argument("--no-verify", action="store_true", help="跳过 SHA256 校验（仍校验大小）")
    a = ap.parse_args()

    man = json.load(open(MAN, encoding="utf-8"))
    mirror = (a.mirror or man["huggingface_mirror"]).rstrip("/")
    by_id = {e["id"]: e for e in man["files"]}
    root = os.path.abspath(a.root)

    if a.only:
        sel = [x.strip() for x in a.only.split(",") if x.strip()]
    else:
        sel = list(VARIANTS[a.variant])
    # 展开 same_as 依赖，保持顺序
    ordered = []
    for i in sel:
        if i not in by_id:
            raise SystemExit("unknown id: %s" % i)
        dep = by_id[i].get("same_as")
        if dep and dep not in sel:
            ordered.append(dep)
        if i not in ordered:
            ordered.append(i)

    print("root = %s  variant = %s  files = %d  mirror = %s" % (root, a.variant, len(ordered), mirror), flush=True)
    total_need = 0
    failed = []
    for i in ordered:
        e = by_id[i]
        dest = os.path.join(root, *e["dest"].split("/"))
        if e.get("same_as"):
            src = os.path.join(root, *by_id[e["same_as"]]["dest"].split("/"))
            print("[link] %s -> %s" % (e["dest"], e["same_as"]), flush=True)
            if a.dry_run:
                continue
            if not os.path.exists(src):
                failed.append(i + " (missing " + e["same_as"] + ")")
                continue
            os.makedirs(os.path.dirname(dest), exist_ok=True)
            if os.path.exists(dest) and os.path.getsize(dest) == e["size"]:
                continue
            try:
                if os.path.exists(dest):
                    os.remove(dest)
                os.link(src, dest)
            except OSError:
                shutil.copy2(src, dest)
            continue

        want_size, want_sha = int(e["size"]), e.get("sha256")
        ok = size_of(dest) == want_size
        if ok and want_sha and not a.no_verify:
            ok = sha256_of(dest, os.path.basename(dest)) == want_sha
        if ok:
            print("[skip] %s (%.2f GB)" % (e["dest"], want_size / 1e9), flush=True)
            continue
        total_need += want_size
        if a.dry_run:
            print("[need] %s (%.2f GB)" % (e["dest"], want_size / 1e9), flush=True)
            continue
        url = "%s/%s/resolve/%s/%s" % (mirror, e["repo"], e.get("rev") or "main",
                                       urllib.parse.quote(e["path"], safe="/"))
        print("[get ] %s (%.2f GB)\n       %s" % (e["dest"], want_size / 1e9, url), flush=True)
        try:
            fetch(url, dest, parts=a.parts, size_hint=want_size)
        except Exception as ex:  # noqa: BLE001
            print("       FAILED: %s" % ex, flush=True)
            failed.append(i)
            continue
        if size_of(dest) != want_size:
            print("       SIZE MISMATCH got=%d want=%d" % (size_of(dest), want_size), flush=True)
            failed.append(i)
            continue
        if want_sha and not a.no_verify:
            got = sha256_of(dest, os.path.basename(dest))
            if got != want_sha:
                print("       SHA256 MISMATCH\n         got  %s\n         want %s" % (got, want_sha), flush=True)
                failed.append(i)
                continue
            print("       sha256 OK", flush=True)
        else:
            print("       size OK (sha256 未校验)", flush=True)

    if a.dry_run:
        print("需要下载合计 %.2f GB" % (total_need / 1e9))
    if failed:
        print("FAILED:", ", ".join(failed))
        sys.exit(1)
    print("DONE")


if __name__ == "__main__":
    main()
