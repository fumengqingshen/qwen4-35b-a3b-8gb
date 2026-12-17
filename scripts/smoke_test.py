#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""部署后冒烟测试：health → 文本问答 →（可选）图片问答。

两种用法：
  1) 已有服务在跑：
     python scripts/smoke_test.py --port 8085 --model qwen4-35b-a3b-abliterated
  2) 用 profile 启动一个临时服务，测完自动停（推荐给 AI Agent / CI 用）：
     python scripts/smoke_test.py --profile E:/qwen4/run-profiles/02-abliterated-iq4xs__10-256k-k8v4-tuned-exp.json
         --port 8090 --model qwen4-35b-a3b-abliterated --image E:/qwen4/test.png

正常打印 PASS 并退出 0；任何一步失败打印 FAIL 并退出 1（同时提示去看日志文件/引擎日志里的关键行）。
"""
import argparse
import base64
import json
import os
import re
import socket
import subprocess
import sys
import time
import urllib.request

CREATE_NO_WINDOW = 0x08000000 if os.name == "nt" else 0


def http_json(url, body=None, timeout=300):
    data = json.dumps(body).encode("utf-8") if body is not None else None
    req = urllib.request.Request(url, data=data, headers={"Content-Type": "application/json"})
    with urllib.request.urlopen(req, timeout=timeout) as r:
        return json.load(r)


def wait_health(port, seconds, log_path=None, proc=None):
    t0 = time.time()
    while time.time() - t0 < seconds:
        if proc is not None and proc.poll() is not None:
            print("\n[FAIL] 启动进程提前退出，exit=%s" % proc.returncode)
            return False
        try:
            d = http_json("http://127.0.0.1:%d/health" % port, timeout=3)
            if str(d.get("status", "")).lower() in ("ok", "ready"):
                print("[ok] health ready after %.0fs" % (time.time() - t0))
                return True
        except Exception:
            pass
        time.sleep(2)
        sys.stdout.write(".")
        sys.stdout.flush()
    print("\n[FAIL] health timeout after %ss" % seconds)
    return False


def ask(port, model, messages, max_tokens=96):
    return http_json("http://127.0.0.1:%d/v1/chat/completions" % port, {
        "model": model, "messages": messages, "max_tokens": max_tokens,
        "temperature": 0, "stream": False}, timeout=900)


def kill_port(port):
    if os.name != "nt":
        return
    try:
        out = subprocess.run(["netstat", "-ano"], capture_output=True, text=True, errors="replace").stdout
        pids = set()
        for line in out.splitlines():
            if (":%d " % port) in line and "LISTENING" in line.upper():
                pids.add(line.split()[-1])
        for pid in pids:
            subprocess.run(["taskkill", "/F", "/T", "/PID", pid], capture_output=True)
    except Exception:
        pass


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--port", type=int, default=8090)
    ap.add_argument("--model", default="qwen4-35b-a3b-abliterated")
    ap.add_argument("--profile", default=None, help="给定时启动一个临时服务（strata serve --profile）")
    ap.add_argument("--strata-home", default=None)
    ap.add_argument("--wait", type=int, default=240)
    ap.add_argument("--image", default=None, help="可选：图片路径，做一次视觉问答")
    ap.add_argument("--keep", action="store_true", help="用 --profile 启动后测完不停止服务")
    a = ap.parse_args()

    proc = None
    log_path = None
    log_pos = None
    if a.profile:
        home = a.strata_home or os.path.join(os.environ.get("LOCALAPPDATA", os.path.expanduser("~\\AppData\\Local")), "Strata")
        term = os.path.join(home, "terminal", "0.1.78")
        cmd = [os.path.join(term, "bin", "strata.cmd"), "serve", "--profile", os.path.abspath(a.profile),
               "--host", "127.0.0.1", "--port", str(a.port)]
        env = dict(os.environ)
        for k in ("HTTPS_PROXY", "HTTP_PROXY", "ALL_PROXY", "https_proxy", "http_proxy", "all_proxy"):
            env.pop(k, None)
        env["PYTHONUTF8"] = "1"
        env["PYTHONNOUSERSITE"] = "1"
        try:
            cfg = json.load(open(a.profile, encoding="utf-8-sig"))
            log_path = cfg.get("log")
            log_pos = os.path.getsize(log_path) if log_path and os.path.exists(log_path) else 0
        except Exception:
            log_path = None
        print("launch:", " ".join(cmd), flush=True)
        proc = subprocess.Popen(cmd, cwd=term, env=env, creationflags=CREATE_NO_WINDOW,
                                stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        time.sleep(2)

    ok = wait_health(a.port, a.wait, log_path, proc)
    if not ok:
        if proc is not None:
            kill_port(a.port)
        if log_path and os.path.exists(log_path):
            tail = open(log_path, encoding="utf-8", errors="replace").read().splitlines()[-15:]
            print("--- %s (tail) ---" % log_path)
            print("\n".join(x[:240] for x in tail))
        sys.exit(1)

    # 1) 文本
    try:
        r = ask(a.port, a.model, [{"role": "user", "content": "用一句话回答：1+1 等于几？"}], max_tokens=48)
        msg = (r["choices"][0]["message"].get("content") or "").strip()
        print("[text] usage=%s reply=%r" % (r.get("usage"), msg[:80]))
        if not msg:
            raise RuntimeError("empty content")
        print("PASS text")
    except Exception as ex:  # noqa: BLE001
        print("FAIL text:", ex)
        if not a.keep and proc is not None:
            kill_port(a.port)
        sys.exit(1)

    # 2) 视觉（可选）
    if a.image:
        try:
            b64 = base64.b64encode(open(a.image, "rb").read()).decode("ascii")
            r = ask(a.port, a.model, [{"role": "user", "content": [
                {"type": "text", "text": "描述这张图片的内容，简短回答。"},
                {"type": "image_url", "image_url": {"url": "data:image/png;base64," + b64}}]}], max_tokens=120)
            msg = (r["choices"][0]["message"].get("content") or "").strip()
            print("[vision] usage=%s reply=%r" % (r.get("usage"), msg[:100]))
            if not msg:
                raise RuntimeError("empty content")
            print("PASS vision")
        except Exception as ex:  # noqa: BLE001
            print("FAIL vision:", ex)
            if not a.keep and proc is not None:
                kill_port(a.port)
            sys.exit(1)

    arena_ok = None
    if log_path and os.path.exists(log_path):
        # 只看本次运行新增的日志（旧日志可能含历史降级行）
        try:
            with open(log_path, "rb") as f:
                if log_pos is not None:
                    f.seek(log_pos)
                else:
                    f.seek(max(0, os.path.getsize(log_path) - 4 * 1024 * 1024))
                seg = f.read().decode("utf-8", "replace")
        except Exception:
            seg = ""
        arena_built = "loaded 16.25 GiB" in seg
        degraded = any(k in seg for k in ("not enough RAM", "FileExpertSource", "resident RAM mode"))
        arena_ok = arena_built and not degraded
        print("  log check: arena built (loaded 16.25 GiB) = %s ; degraded markers = %s"
              % ("YES" if arena_built else "no", "YES" if degraded else "no"))
        if not arena_ok:
            print("FAIL: expert arena not built / degraded in this run — 关掉占内存的程序后重试（见 docs/TROUBLESHOOTING.md）")
            if not a.keep and proc is not None:
                kill_port(a.port)
            sys.exit(2)

    if proc is not None and not a.keep:
        for _ in range(3):
            kill_port(a.port)
            time.sleep(0.8)
        try:
            proc.kill()
        except Exception:
            pass
        print("temporary server stopped")
    print("SMOKE OK" + ("" if arena_ok is not False else " (arena state unknown: no log)"))


if __name__ == "__main__":
    main()
