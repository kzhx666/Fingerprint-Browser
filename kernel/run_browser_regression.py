#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
真实浏览器指纹与跨平台自洽回归检查套件 (Chromium 160+)。
启动真实编译的 chrome.exe（通过本地 HTTP 安全上下文加载 probe_full.html），覆盖：
  - Windows 3-Seed (A/B/C): UA / UA-CH (platform, platformVersion, architecture=x86)、
    W3C 8GB deviceMemory 封顶 (16->8)、maxTouchPoints==0、dnt==null、colorDepth==24、
    Canvas (toDataURL == toBlob == roundtrip + 纯色真值 + 3-Seed 唯一性)、
    Audio 3-Seed 唯一性、WebGL masked/unmasked、WebRTC strict 零私网 IP 泄漏、
    DedicatedWorker 主副线程一致性
  - macOS Apple Silicon (MAC): Macintosh / MacIntel / UA-CH platform=macOS /
    platformVersion=14.5.0 / architecture=arm / Apple Metal WebGL + WebGPU / Worker 一致
  - Linux Mesa (LNX): X11 Linux x86_64 / UA-CH platform=Linux / platformVersion="" /
    architecture=x86 / Mesa Intel WebGL / Worker 一致
"""

import argparse
import functools
import http.server
import json
import os
import shutil
import socketserver
import subprocess
import sys
import tempfile
import threading
import time
import urllib.request
from pathlib import Path

REPO = Path(__file__).resolve().parent.parent
DEFAULT_CHROME = Path(os.environ.get("CHROME_EXE", r"D:\KZBuild\App\chrome.exe"))
DEFAULT_PROBE = REPO / "tests" / "probe_full.html"
_LOCAL_OPENER = urllib.request.build_opener(urllib.request.ProxyHandler({}))


def find_probe(candidate=None):
    if candidate and Path(candidate).exists():
        return Path(candidate).resolve()
    for p in [DEFAULT_PROBE, Path(r"D:\KZProfiles\probe_full.html"), Path(r"C:\temp\probe_full.html")]:
        if p.exists():
            return p.resolve()
    return None


class _QuietHandler(http.server.SimpleHTTPRequestHandler):
    def log_message(self, format, *args):
        pass


def start_probe_server(probe_dir: Path):
    handler = functools.partial(_QuietHandler, directory=str(probe_dir))
    httpd = socketserver.TCPServer(("127.0.0.1", 0), handler)
    port = httpd.server_address[1]
    t = threading.Thread(target=httpd.serve_forever, daemon=True)
    t.start()
    return httpd, port


def probe_instance(chrome_exe: Path, probe_url: str, port: int, extra_args: list, tag: str, no_sandbox: bool = False):
    user_data = Path(tempfile.mkdtemp(prefix=f"reg_browser_{tag}_"))
    cmd = [
        str(chrome_exe),
        f"--user-data-dir={user_data}",
        f"--remote-debugging-port={port}",
        "--enable-unsafe-webgpu",
        "--no-first-run",
        "--no-default-browser-check",
    ]
    if no_sandbox:
        cmd.append("--no-sandbox")
    cmd.extend(extra_args)
    cmd.append(probe_url)

    proc = subprocess.Popen(cmd, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    data = {}
    try:
        deadline = time.time() + 18
        pg = None
        while time.time() < deadline:
            try:
                ts = json.load(_LOCAL_OPENER.open(f"http://127.0.0.1:{port}/json/list", timeout=2))
                pg = next((t for t in ts if t.get("type") == "page" and "probe_full" in t.get("url", "")), None)
                if pg:
                    break
            except Exception:
                pass
            time.sleep(0.5)
        if not pg:
            raise RuntimeError("timeout waiting for CDP probe_full target")

        import websocket
        os.environ["NO_PROXY"] = "127.0.0.1,localhost"
        os.environ["no_proxy"] = "127.0.0.1,localhost"
        ws = websocket.create_connection(
            pg["webSocketDebuggerUrl"], timeout=15,
            suppress_origin=True, http_proxy_host=None, http_proxy_port=None)
        try:
            wait_end = time.time() + 12
            while time.time() < wait_end:
                ws.send(json.dumps({"id": 1, "method": "Runtime.evaluate", "params": {
                    "expression": "document.title === 'DONE' ? document.getElementById('out').textContent : ''",
                    "returnByValue": True}}))
                while True:
                    m = json.loads(ws.recv())
                    if m.get("id") == 1:
                        val = m.get("result", {}).get("result", {}).get("value") or ""
                        if val:
                            data = json.loads(val)
                        break
                if data:
                    break
                time.sleep(0.5)
        finally:
            ws.close()
    except Exception as e:
        print(f"[!] 采集 {tag} 失败: {e}")
    finally:
        try:
            subprocess.run(["taskkill", "/F", "/T", "/PID", str(proc.pid)],
                           stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=5)
        except Exception:
            try:
                proc.kill()
            except Exception:
                pass
        time.sleep(0.6)
        shutil.rmtree(user_data, ignore_errors=True)
    return data


def run_regression(chrome_exe=DEFAULT_CHROME, probe_path=None, output_path=None,
                   seeds=("914410", "123456", "289321"), no_sandbox=False):
    chrome_exe = Path(chrome_exe).resolve()
    if not chrome_exe.exists():
        print(f"[!] chrome.exe 不存在: {chrome_exe}")
        return False, {}

    probe = find_probe(probe_path)
    if not probe:
        print("[!] 探针页面缺失 (probe_full.html)")
        return False, {}

    httpd, http_port = start_probe_server(probe.parent)
    probe_url = f"http://127.0.0.1:{http_port}/{probe.name}"

    res = {}
    try:
        cases = [
            ("A", 9821, [
                f"--fingerprint={seeds[0]}", "--fingerprint-platform=windows",
                "--timezone=America/Los_Angeles", "--lang=en-US", "--accept-lang=en-US,en",
                "--fingerprint-lang=en-US,en", "--fp-canvas=on", "--fp-webgl=intel",
                "--fp-audio=on", "--fp-dpr=2", "--fp-cores=8", "--fp-memory=16",
                "--fp-geo=34.0522,-118.2437,30",
                "--force-webrtc-ip-handling-policy=disable_non_proxied_udp",
            ]),
            ("B", 9822, [
                f"--fingerprint={seeds[1]}", "--fingerprint-platform=windows",
                "--timezone=America/Los_Angeles", "--lang=en-US", "--accept-lang=en-US,en",
                "--fingerprint-lang=en-US,en", "--fp-canvas=on", "--fp-webgl=nvidia",
                "--fp-audio=on", "--fp-dpr=1", "--fp-cores=8", "--fp-memory=8",
                "--force-webrtc-ip-handling-policy=disable_non_proxied_udp",
            ]),
            ("C", 9823, [
                f"--fingerprint={seeds[2]}", "--fingerprint-platform=windows",
                "--timezone=America/Los_Angeles", "--lang=en-US", "--accept-lang=en-US,en",
                "--fingerprint-lang=en-US,en", "--fp-canvas=on", "--fp-webgl=amd",
                "--fp-audio=on", "--fp-dpr=1.5", "--fp-cores=12", "--fp-memory=4",
                "--force-webrtc-ip-handling-policy=disable_non_proxied_udp",
            ]),
            ("MAC", 9824, [
                "--fingerprint=555111", "--fingerprint-platform=macos",
                "--timezone=America/New_York", "--lang=en-US", "--accept-lang=en-US,en",
                "--fingerprint-lang=en-US,en", "--fp-canvas=on", "--fp-webgl=apple",
                "--fp-audio=on", "--fp-dpr=2", "--fp-cores=8", "--fp-memory=8",
                "--force-webrtc-ip-handling-policy=disable_non_proxied_udp",
            ]),
            ("LNX", 9825, [
                "--fingerprint=777222", "--fingerprint-platform=linux",
                "--timezone=Europe/London", "--lang=en-GB", "--accept-lang=en-GB,en",
                "--fingerprint-lang=en-GB,en", "--fp-canvas=on", "--fp-webgl=mesa",
                "--fp-audio=on", "--fp-dpr=1", "--fp-cores=8", "--fp-memory=8",
                "--force-webrtc-ip-handling-policy=disable_non_proxied_udp",
            ]),
        ]

        for tag, port, args in cases:
            print(f"[*] 探测实例 {tag} (CDP:{port}) ...", flush=True)
            res[tag] = probe_instance(chrome_exe, probe_url, port, args, tag, no_sandbox=no_sandbox)

        report = {
            "timestamp": time.strftime("%Y-%m-%d %H:%M:%S"),
            "chrome_exe": str(chrome_exe),
            "probe_path": str(probe),
            "results": res,
            "checks": [],
            "passed": True,
        }

        def check(name, ok, detail=""):
            report["checks"].append({"name": name, "pass": bool(ok), "detail": str(detail)})
            status = "PASS" if ok else "FAIL"
            print(f"  {name:<46} {status} {detail}")
            if not ok:
                report["passed"] = False

        a = res.get("A", {})
        print("\n=== Windows 单实例基准校验 ===")
        check("UA 为 Chrome/160 且含 Windows NT 10.0",
              "Chrome/160." in a.get("ua", "") and "Windows NT 10.0" in a.get("ua", ""),
              a.get("ua", "")[:65])
        check("navigator.platform == Win32", a.get("platform") == "Win32", a.get("platform"))
        check("Intl.locale == en-US", a.get("intl") == "en-US", a.get("intl"))
        check("languages == en-US,en", a.get("langs") == "en-US,en", a.get("langs"))
        uad = a.get("uadHE", {}) if isinstance(a.get("uadHE"), dict) else {}
        check("UA-CH platform == Windows", uad.get("platform") == "Windows", uad.get("platform"))
        check("UA-CH platformVersion == 10.0.0", uad.get("platformVersion") == "10.0.0", uad.get("platformVersion"))
        check("UA-CH architecture == x86 (Win)", uad.get("architecture") == "x86", uad.get("architecture"))

        cv = a.get("canvas", {})
        check("Canvas toDataURL == toBlob", cv.get("equal") is True, f"{cv.get('toDataURL')} == {cv.get('toBlob')}")
        check("Canvas roundtrip 一致", cv.get("roundtripOk") is True)
        check("Canvas 纯色真值", cv.get("pureOk") is True)

        gl = a.get("webgl", {})
        check("WebGL masked VENDOR == WebKit", gl.get("v") == "WebKit", gl.get("v"))
        check("WebGL masked RENDERER == WebKit WebGL", gl.get("r") == "WebKit WebGL", gl.get("r"))
        check("WebGL unmasked 是 Intel D3D11", "Intel" in str(gl.get("ur", "")), str(gl.get("ur", ""))[:50])

        wr = a.get("webrtc", {})
        check("WebRTC strict 无私网 IP 泄漏", wr.get("priv") == 0, f"priv={wr.get('priv')} n={wr.get('n')}")

        check("deviceMemory W3C 封顶 (16->8 GB)", a.get("hw", {}).get("mem") == 8, a.get("hw", {}).get("mem"))
        check("maxTouchPoints 桌面默认 == 0", a.get("maxTouch") == 0, a.get("maxTouch"))
        check("doNotTrack 原生 == null", a.get("dnt") is None, a.get("dnt"))
        check("colorDepth == 24", a.get("screen", {}).get("cd") == 24, a.get("screen", {}).get("cd"))
        check("DPR == 2", a.get("screen", {}).get("dpr") == 2, a.get("screen", {}).get("dpr"))
        wk = a.get("worker", {}) if isinstance(a.get("worker"), dict) else {}
        check("WIN WebWorker 主副线程一致", wk.get("match") is True, wk.get("err") or "OK")

        print("\n=== macOS (Apple Silicon) 跨层一致校验 ===")
        mc = res.get("MAC", {})
        mc_uad = mc.get("uadHE", {}) if isinstance(mc.get("uadHE"), dict) else {}
        mc_gl = mc.get("webgl", {}) if isinstance(mc.get("webgl"), dict) else {}
        mc_gpu = mc.get("webgpu", {}) if isinstance(mc.get("webgpu"), dict) else {}
        mc_wk = mc.get("worker", {}) if isinstance(mc.get("worker"), dict) else {}
        check("MAC UA 含 Macintosh & platform==MacIntel",
              "Macintosh" in mc.get("ua", "") and mc.get("platform") == "MacIntel", mc.get("platform"))
        check("MAC UA-CH platform==macOS & ver==14.5.0",
              mc_uad.get("platform") == "macOS" and mc_uad.get("platformVersion") == "14.5.0",
              f"{mc_uad.get('platform')} / {mc_uad.get('platformVersion')}")
        check("MAC Apple Silicon UA-CH architecture==arm",
              mc_uad.get("architecture") == "arm", mc_uad.get("architecture"))
        check("MAC WebGL Apple Metal & WebGPU apple",
              "Apple" in str(mc_gl.get("ur", "")) and mc_gpu.get("vendor") == "apple",
              f"{str(mc_gl.get('ur',''))[:42]} | gpu={mc_gpu.get('vendor')}")
        check("MAC WebWorker 主副线程一致", mc_wk.get("match") is True, mc_wk.get("err") or "OK")

        print("\n=== Linux (Mesa) 跨层一致校验 ===")
        lx = res.get("LNX", {})
        lx_uad = lx.get("uadHE", {}) if isinstance(lx.get("uadHE"), dict) else {}
        lx_gl = lx.get("webgl", {}) if isinstance(lx.get("webgl"), dict) else {}
        lx_wk = lx.get("worker", {}) if isinstance(lx.get("worker"), dict) else {}
        check("LNX UA 含 Linux x86_64 & platform==Linux x86_64",
              "Linux x86_64" in lx.get("ua", "") and lx.get("platform") == "Linux x86_64", lx.get("platform"))
        check("LNX UA-CH platform==Linux & ver=='' & arch==x86",
              lx_uad.get("platform") == "Linux" and lx_uad.get("platformVersion") == "" and lx_uad.get("architecture") == "x86",
              f"{lx_uad.get('platform')} / '{lx_uad.get('platformVersion')}' / {lx_uad.get('architecture')}")
        check("LNX WebGL Mesa Intel OpenGL",
              "Mesa" in str(lx_gl.get("ur", "")), str(lx_gl.get("ur", ""))[:50])
        check("LNX WebWorker 主副线程一致", lx_wk.get("match") is True, lx_wk.get("err") or "OK")

        print("\n=== 跨实例每 Seed 独立性校验 ===")
        for k in ["canvas", "audio", "netinfo", "storage"]:
            vals = [json.dumps(res[t].get(k), sort_keys=True) for t in ("A", "B", "C") if t in res]
            uniq = len(set(vals))
            check(f"{k} 跨实例 3 Seed 独立性", uniq >= 2, f"{uniq}/3 唯一")

        out_json = Path(output_path).resolve() if output_path else REPO / "kernel" / "regression_results.json"
        out_json.parent.mkdir(parents=True, exist_ok=True)
        out_json.write_text(json.dumps(report, indent=2, ensure_ascii=False), encoding="utf-8")
        passed_n = sum(1 for c in report["checks"] if c["pass"])
        print(f"\n[+] 回归汇总: {passed_n}/{len(report['checks'])} PASSED -> {out_json}")

        return report["passed"], report
    finally:
        httpd.shutdown()


def main():
    parser = argparse.ArgumentParser(description="真实浏览器指纹与跨平台自洽回归检查套件")
    parser.add_argument("--chrome", default=str(DEFAULT_CHROME), help="chrome.exe 路径")
    parser.add_argument("--probe", default=None, help="probe_full.html 路径")
    parser.add_argument("--output", default=str(REPO / "kernel" / "regression_results.json"), help="输出 JSON 报告路径")
    parser.add_argument("--seeds", default="914410,123456,289321", help="逗号分隔的 3 个测试 seed")
    parser.add_argument("--no-sandbox", action="store_true", help="自动化沙箱受限环境传入 --no-sandbox")
    args = parser.parse_args()

    seed_list = [s.strip() for s in args.seeds.split(",") if s.strip()]
    ok, _ = run_regression(args.chrome, args.probe, args.output, seed_list, no_sandbox=args.no_sandbox)
    sys.exit(0 if ok else 1)


if __name__ == "__main__":
    main()
