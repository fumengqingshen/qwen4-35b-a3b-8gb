#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""把 config/ 里的模板（{{ROOT}} / {{STRATA_HOME}} 占位符）渲染成可用的配置：

  1) <out>/gui/models/*.json  与 <out>/gui/presets/*.json —— 填好真实路径，给 GUI/Qwen4Shell 或手工参考
  2) <out>/run-profiles/<model>-x-<preset>.json —— 按「模型 × 档位」组合好的完整 run-profile（给 strata serve --profile 用）

组合规则与 GUI 完全一致（路径字段来自模型，参数来自档位），并做完整性校验（必需字段、路径字段不被档位交叉覆盖）。

用法：
  python scripts/render_profiles.py --root E:/qwen4 --strata-home C:/Users/me/AppData/Local/Strata
  python scripts/render_profiles.py --root E:/qwen4 --out E:/qwen4/generated     # 输出到别处
  python scripts/render_profiles.py --root E:/qwen4 --models 02-abliterated-iq4xs.json --presets 09-512k-k8v4-hq.json
"""
import argparse
import json
import os
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(HERE)
CFG = os.path.join(REPO, "config")

PATH_FLAGS = {"--pack", "--native", "--native-dense-gguf", "--ple-gguf", "--expert-profile"}
MODEL_PATH_FLAGS = PATH_FLAGS
MODEL_TOP_KEYS = {"exe", "cwd", "arch", "lib_dirs", "gpu", "gpus_asked",
                  "tokenizer", "model_name", "shape_title", "qwen4_mtp"}
PARAM_TOP_KEYS = {"port", "drafting", "thinking", "qwen4_mtp_mode", "env",
                  "memory_guard", "engine_silence_s", "user_args"}
PARAM_VISION_KEYS = {"gpu", "max_tokens", "threads"}
REQUIRED_TOP = {"exe", "args", "cwd", "tokenizer", "model_name", "arch", "log", "port", "drafting"}


def compose(model, preset):
    """与 gui/Qwen4Shell/MainWindow.xaml.cs 的 ComposeProfile 等价"""
    result = dict(model)
    for k in PARAM_TOP_KEYS:
        if k in preset:
            result[k] = preset[k]

    out, param_map, switches = [], {}, []
    margs = model.get("args", [])
    for i in range(0, len(margs) - 1, 2):
        out.append((margs[i], margs[i + 1]))
    pargs = preset.get("args", [])
    i = 0
    while i < len(pargs):
        a = pargs[i]
        if a in PATH_FLAGS:
            i += 2
            continue
        if a.startswith("--") and i + 1 < len(pargs) and not str(pargs[i + 1]).startswith("--"):
            param_map[a] = pargs[i + 1]
            i += 2
        else:
            switches.append(a)
            i += 1
    final = []
    for flag, val in out:
        if flag in param_map:
            continue
        final.extend([flag, val])
    for flag, val in param_map.items():
        final.extend([flag, val])
    for sw in switches:
        if sw not in final:
            final.append(sw)
    result["args"] = final

    if "vision" in preset:
        vv = dict(result.get("vision", {}))
        for k in PARAM_VISION_KEYS:
            if k in preset["vision"]:
                vv[k] = preset["vision"][k]
        result["vision"] = vv
    else:
        result.pop("vision", None)
    return result


def fill(text, subs):
    for a, b in subs:
        text = text.replace(a, b)
    return text


def posix(p):
    return os.path.abspath(p).replace("\\", "/")


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--root", required=True, help="部署根目录（模型/pack/日志等放这里）")
    ap.add_argument("--strata-home", required=True, help="Strata 安装目录（terminal 与 engine 所在）")
    ap.add_argument("--out", default=None, help="渲染输出目录，默认 = --root")
    ap.add_argument("--models", nargs="*", default=None, help="只处理这些模型文件名（默认全部）")
    ap.add_argument("--presets", nargs="*", default=None, help="只处理这些档位文件名（默认全部）")
    a = ap.parse_args()

    root = posix(a.root)
    home = posix(a.strata_home)
    out_root = posix(a.out or a.root)
    subs = [("{{ROOT}}", root), ("{{STRATA_HOME}}", home)]

    mdir = os.path.join(CFG, "models")
    pdir = os.path.join(CFG, "presets")
    model_files = sorted(os.listdir(mdir))
    preset_files = sorted(os.listdir(pdir))
    if a.models:
        model_files = [f for f in model_files if f in a.models]
    if a.presets:
        preset_files = [f for f in preset_files if f in a.presets]

    models, presets = {}, {}
    om, op = os.path.join(out_root, "gui", "models"), os.path.join(out_root, "gui", "presets")
    os.makedirs(om, exist_ok=True)
    os.makedirs(op, exist_ok=True)
    for fn in model_files:
        if not fn.endswith(".json"):
            continue
        obj = json.loads(fill(open(os.path.join(mdir, fn), encoding="utf-8").read(), subs))
        open(os.path.join(om, fn), "w", encoding="utf-8").write(json.dumps(obj, ensure_ascii=False, indent=1) + "\n")
        models[fn] = obj
    for fn in preset_files:
        if not fn.endswith(".json"):
            continue
        obj = json.loads(fill(open(os.path.join(pdir, fn), encoding="utf-8").read(), subs))
        open(os.path.join(op, fn), "w", encoding="utf-8").write(json.dumps(obj, ensure_ascii=False, indent=1) + "\n")
        presets[fn] = obj

    rp = os.path.join(out_root, "run-profiles")
    os.makedirs(rp, exist_ok=True)
    errors = []
    for mn, m in models.items():
        for pn, p in presets.items():
            c = compose(m, p)
            missing = REQUIRED_TOP - set(c.keys())
            if missing and "vision" not in c:
                missing -= {"vision"}
            if missing:
                errors.append("%s x %s: missing %s" % (mn, pn, missing))
            for flag in MODEL_PATH_FLAGS:
                if flag in c["args"] and c["args"].count(flag) != 1:
                    errors.append("%s x %s: path flag %s duplicated" % (mn, pn, flag))
            if c.get("model_name") != m.get("model_name"):
                errors.append("%s x %s: model_name crossed" % (mn, pn))
            tag = "%s__%s" % (mn[:-5], pn[:-5])
            with open(os.path.join(rp, tag + ".json"), "w", encoding="utf-8") as f:
                json.dump(c, f, ensure_ascii=False, indent=1)
            print("profile: run-profiles/%s.json" % tag)

    print("\ngui/models (%d) -> %s\ngui/presets (%d) -> %s\nrun-profiles (%d) -> %s"
          % (len(models), om, len(presets), op, len(models) * len(presets), rp))
    if errors:
        print("\nERRORS:")
        for e in errors:
            print("  " + e)
        sys.exit(1)
    print("compose verify: %d model x %d preset = %d combos OK" % (len(models), len(presets), len(models) * len(presets)))


if __name__ == "__main__":
    main()
