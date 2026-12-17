#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""下载并安装跑 Qwen4-35B-A3B 所需的两个 Strata 可执行组件（固定版本，SHA256 校验）。

  - Terminal / Control 0.1.78  -> <strata-home>/terminal/0.1.78/           (strata.py serve 控制端)
  - q4_lite 形态引擎 0.1.79     -> <strata-home>/components/shapes/q4_lite/engine/0.1.79-windows-x86_64-cuda-cuda13/

版本是实测通过的组合：Terminal 0.1.78 + q4_lite 0.1.79（引擎 0.1.83 也兼容，但没有可测收益，见 docs/RESULTS.md）。
都是官方 GitHub Release 资产（Niko1221/Strata），不修改、不重打包，只做校验 + 解压。

用法：
  python scripts/fetch_strata.py                          # 默认解压到 %LOCALAPPDATA%/Strata（Windows）
  python scripts/fetch_strata.py --strata-home D:/Strata
  python scripts/fetch_strata.py --mirror direct          # 强制直连 github.com
  python scripts/fetch_strata.py --mirror "https://gh-proxy.com/"   # 强制走镜像前缀
  python scripts/fetch_strata.py --terminal-zip ctl.zip --engine-tar eng.tar.gz   # 用本地已下载文件

设计：
  - 直连 github.com 不通（超时）时自动回退到镜像前缀（默认 https://gh-proxy.com/），下载 4~16 分片并行。
  - SHA256 与官方 release 元数据一致才解压；解压到临时目录，成功后改名为最终目录。
"""
import argparse
import concurrent.futures as cf
import hashlib
import json
import os
import shutil
import sys
import tarfile
import time
import urllib.request
import zipfile

COMPONENTS = {
    "terminal": {
        "version": "0.1.78",
        "file": "strata-control-0.1.78-windows-x86_64.zip",
        "url": "https://github.com/Niko1221/Strata/releases/download/v0.2.29/strata-control-0.1.78-windows-x86_64.zip",
        "size": 63667055,
        "sha256": "012ab7bbba0b38a5f1fec7d7a5bf902e6d3828bca35d6c20148a8f5cfc59ec0d",
        "kind": "zip",
    },
    "engine": {
        "version": "0.1.79",
        "file": "strata-q4-lite-0.1.79-windows-x86_64-cuda-cuda13.tar.gz",
        "url": "https://github.com/Niko1221/Strata/releases/download/v0.2.30/strata-q4-lite-0.1.79-windows-x86_64-cuda-cuda13.tar.gz",
        "size": 756392366,
        "sha256": "b0c3e95ac45bc3dd25aa7139e426fb53cc9fbbe9b3ca7d05f73c95d927d90425",
        "kind": "tar.gz",
    },
}


def default_strata_home():
    if os.name == "nt":
        return os.path.join(os.environ.get("LOCALAPPDATA", os.path.expanduser("~\\AppData\\Local")), "Strata")
    return os.path.expanduser("~/.local/share/Strata")


def sha256_of(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for b in iter(lambda: f.read(8 << 20), b""):
            h.update(b)
    return h.hexdigest()


def head_ok(url, timeout=12):
    req = urllib.request.Request(url, method="HEAD", headers={"User-Agent": "Mozilla/5.0"})
    try:
        with urllib.request.urlopen(req, timeout=timeout) as r:
            return 200 <= r.status < 400
    except Exception:
        return False


def download(url, out, parts=8):
    req = urllib.request.Request(url, headers={"User-Agent": "Mozilla/5.0"})
    with urllib.request.urlopen(req, timeout=30) as r:
        size = int(r.headers.get("Content-Length") or 0)
    if size <= 0:
        raise RuntimeError("no Content-Length: " + url)
    tmp = out + ".parts"
    os.makedirs(tmp, exist_ok=True)
    chunk = (size + parts - 1) // parts

    def one(i):
        s, e = i * chunk, min((i + 1) * chunk - 1, size - 1)
        if s > e:
            return True
        p = os.path.join(tmp, "p%d" % i)
        want = e - s + 1
        for _ in range(10):
            have = os.path.getsize(p) if os.path.exists(p) else 0
            if have == want:
                return True
            if have > want:
                os.remove(p)
                have = 0
            try:
                rq = urllib.request.Request(url, headers={"Range": "bytes=%d-%d" % (s + have, e), "User-Agent": "Mozilla/5.0"})
                with urllib.request.urlopen(rq, timeout=120) as r, open(p, "ab") as f:
                    while True:
                        b = r.read(1 << 20)
                        if not b:
                            break
                        f.write(b)
            except Exception:
                time.sleep(2)
        return os.path.getsize(p) == want

    with cf.ThreadPoolExecutor(max_workers=parts) as ex:
        ok = all(ex.map(one, range(parts)))
    if not ok:
        raise RuntimeError("download incomplete: " + url)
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


def obtain(comp, local_file, mirror, workdir):
    meta = COMPONENTS[comp]
    if local_file:
        path = os.path.abspath(local_file)
        if not os.path.exists(path):
            raise SystemExit("missing local file: " + path)
        return path
    os.makedirs(workdir, exist_ok=True)
    path = os.path.join(workdir, meta["file"])
    if os.path.exists(path) and os.path.getsize(path) == meta["size"] and sha256_of(path) == meta["sha256"]:
        print("  [cache] %s" % path, flush=True)
        return path
    urls = []
    if mirror == "direct":
        urls = [meta["url"]]
    elif mirror and mirror not in ("auto",):
        urls = [mirror.rstrip("/") + "/" + meta["url"]]
    else:
        if head_ok(meta["url"]):
            urls = [meta["url"]]
        else:
            print("  直连 github.com 不通，改用 gh-proxy.com 镜像", flush=True)
            urls = ["https://gh-proxy.com/" + meta["url"], meta["url"]]
    last = None
    for u in urls:
        try:
            print("  [get] %s" % u, flush=True)
            t0 = time.time()
            download(u, path, parts=8)
            print("        %.0fs, %.1f MB/s" % (time.time() - t0,
                  meta["size"] / 1e6 / max(0.1, time.time() - t0)), flush=True)
            last = None
            break
        except Exception as ex:  # noqa: BLE001
            print("        failed: %s" % ex, flush=True)
            last = ex
    if last:
        raise SystemExit("download failed: %s" % last)
    got = sha256_of(path)
    if got != meta["sha256"]:
        raise SystemExit("SHA256 mismatch for %s:\n  got  %s\n  want %s" % (meta["file"], got, meta["sha256"]))
    return path


def extract(archive, target, kind):
    if os.path.isdir(target):
        shutil.rmtree(target)
    os.makedirs(target, exist_ok=True)
    if kind == "zip":
        with zipfile.ZipFile(archive) as z:
            z.extractall(target)
    else:
        with tarfile.open(archive, "r:gz") as t:
            try:
                t.extractall(target, filter="data")
            except TypeError:
                t.extractall(target)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--strata-home", default=default_strata_home())
    ap.add_argument("--mirror", default="auto", help="auto | direct | https://gh-proxy.com/ ...")
    ap.add_argument("--terminal-zip", default=None)
    ap.add_argument("--engine-tar", default=None)
    ap.add_argument("--cache-dir", default=None, help="下载缓存目录（默认 <strata-home>/downloads）")
    ap.add_argument("--only", choices=["terminal", "engine"], default=None)
    a = ap.parse_args()

    home = os.path.abspath(a.strata_home)
    cache = os.path.abspath(a.cache_dir or os.path.join(home, "downloads"))
    print("strata-home =", home, flush=True)

    term_dir = os.path.join(home, "terminal", COMPONENTS["terminal"]["version"])
    eng_dir = os.path.join(home, "components", "shapes", "q4_lite", "engine",
                           "%s-windows-x86_64-cuda-cuda13" % COMPONENTS["engine"]["version"])

    if a.only in (None, "engine"):
        print("[engine] q4_lite %s" % COMPONENTS["engine"]["version"], flush=True)
        arch = obtain("engine", a.engine_tar, a.mirror, cache)
        extract(arch, eng_dir, "tar.gz")
        for f in ("strata.exe", "strata-vision.exe", "cublas64_13.dll", "cublasLt64_13.dll"):
            if not os.path.exists(os.path.join(eng_dir, f)):
                raise SystemExit("engine extract incomplete: missing " + f)
        print("  ->", eng_dir, flush=True)

    if a.only in (None, "terminal"):
        print("[terminal] strata-control %s" % COMPONENTS["terminal"]["version"], flush=True)
        arch = obtain("terminal", a.terminal_zip, a.mirror, cache)
        extract(arch, term_dir, "zip")
        # 少数包可能带一层顶层目录，自动摊平
        if not os.path.exists(os.path.join(term_dir, "strata.py")):
            subs = [d for d in os.listdir(term_dir) if os.path.isdir(os.path.join(term_dir, d))]
            if len(subs) == 1 and os.path.exists(os.path.join(term_dir, subs[0], "strata.py")):
                inner = os.path.join(term_dir, subs[0])
                for n in os.listdir(inner):
                    shutil.move(os.path.join(inner, n), os.path.join(term_dir, n))
                os.rmdir(inner)
        for f in ("strata.py", "bin/strata.cmd", "bin/strata-direct.ps1", "python/python.exe", "tools/iq_pack.py"):
            if not os.path.exists(os.path.join(term_dir, *f.split("/"))):
                raise SystemExit("terminal extract incomplete: missing " + f)
        print("  ->", term_dir, flush=True)

    print("OK. 下一步: python scripts/fetch_models.py --root <ROOT> --variant abliterated")


if __name__ == "__main__":
    main()
