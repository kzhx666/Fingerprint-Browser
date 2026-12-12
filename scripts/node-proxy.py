# -*- coding: utf-8 -*-
"""节点链接 → 本地 SOCKS5

支持节点: vless://  vmess://  trojan://  hysteria2://  hy2://  tuic://  ss://

内核优先级（自动探测，任一可用即可）:
  1. sing-box  (JSON 配置)
  2. mihomo    (Clash Meta, YAML 配置)
  3. xray      (JSON 配置)
若都找不到，`ensure-core` 会自动下载 sing-box 到 <root>\\tools\\

用法:
  python node-proxy.py ensure-core
  python node-proxy.py start --node "vless://..." --port 10801 --workdir D:\\KZProfiles\\主控1
  python node-proxy.py stop  --workdir D:\\KZProfiles\\主控1
  python node-proxy.py which
"""
import argparse
import base64
import concurrent.futures
import hashlib
import json
import os
import re
import shutil
import socket
import subprocess
import sys
import tempfile
import threading
import time
import urllib.parse
import urllib.request
import zipfile

ROOT = os.path.dirname(os.path.abspath(__file__))
TOOLS = os.path.join(ROOT, "tools")

SEARCH = {
    "sing-box": [
        os.path.join(TOOLS, "sing-box.exe"),
        r"E:\v2rayN-windows-64\bin\sing_box\sing-box.exe",
        r"C:\Program Files\sing-box\sing-box.exe",
        r"C:\Program Files (x86)\sing-box\sing-box.exe",
        os.path.join(os.environ.get("LOCALAPPDATA", ""), "Programs", "sing-box", "sing-box.exe"),
    ],
    "mihomo": [
        os.path.join(TOOLS, "mihomo.exe"),
        r"E:\v2rayN-windows-64\bin\mihomo\mihomo.exe",
        r"E:\FlClash\FlClashCore.exe",
        r"C:\Program Files\mihomo\mihomo.exe",
    ],
    "xray": [
        os.path.join(TOOLS, "xray.exe"),
        r"E:\v2rayN-windows-64\bin\xray\xray.exe",
        r"C:\Program Files\Xray\xray.exe",
    ],
}

NO_WINDOW = 0x08000000


# ------------------------------------------------------------------ 内核探测

def find_core(kind=None):
    kinds = [kind] if kind else ["sing-box", "mihomo", "xray"]
    for k in kinds:
        for p in SEARCH[k]:
            if p and os.path.exists(p):
                return k, p
        hit = shutil.which(k)
        if hit:
            return k, hit
    return None, None


def which():
    k, p = find_core()
    if k:
        print("%s\t%s" % (k, p))
        return 0
    print("NONE")
    return 1


# ------------------------------------------------------------------ 自动下载

# P1-7: 固定自动下载的 sing-box 内核版本与 SHA-256 校验
SINGBOX_PINNED_VERSION = "1.11.4"
SINGBOX_PINNED_URL = "https://github.com/SagerNet/sing-box/releases/download/v1.11.4/sing-box-1.11.4-windows-amd64.zip"
SINGBOX_PINNED_SHA256 = "8a681dbd6fa84f03d41e9e8637a8ff4df3d1d209556585ebf004b48325f9d70e"


def ensure_core(quiet=False):
    k, p = find_core()
    if k:
        if not quiet:
            print("OK %s %s" % (k, p))
        return k, p

    os.makedirs(TOOLS, exist_ok=True)
    target = os.path.join(TOOLS, "sing-box.exe")
    if not quiet:
        print("未找到内核，尝试下载 sing-box …")

    asset = SINGBOX_PINNED_URL
    if not quiet:
        print("准备下载固定版本 sing-box %s (SHA-256: %s…)" % (SINGBOX_PINNED_VERSION, SINGBOX_PINNED_SHA256[:12]))

    zpath = os.path.join(TOOLS, "_singbox.zip")
    try:
        req = urllib.request.Request(asset, headers={"User-Agent": "node-proxy/1.0"})
        h = hashlib.sha256()
        with urllib.request.urlopen(req, timeout=180) as r, open(zpath, "wb") as f:
            while True:
                chunk = r.read(65536)
                if not chunk:
                    break
                h.update(chunk)
                f.write(chunk)
        actual_sha256 = h.hexdigest().lower()
        if actual_sha256 != SINGBOX_PINNED_SHA256.lower():
            if os.path.exists(zpath):
                os.remove(zpath)
            raise RuntimeError("下载内容 SHA-256 校验失败！\n期望: %s\n实际: %s\n拒绝安装与运行！" %
                               (SINGBOX_PINNED_SHA256, actual_sha256))
        if not quiet:
            print("SHA-256 校验通过: %s" % actual_sha256[:16])
        with zipfile.ZipFile(zpath) as z:
            exe = None
            for n in z.namelist():
                if n.lower().endswith("sing-box.exe"):
                    exe = n
                    break
            if not exe:
                raise RuntimeError("压缩包里没有 sing-box.exe")
            with z.open(exe) as src, open(target, "wb") as dst:
                shutil.copyfileobj(src, dst)
    except Exception as e:
        raise RuntimeError("下载 sing-box 失败：%s" % e)
    finally:
        try:
            os.remove(zpath)
        except Exception:
            pass

    if not os.path.exists(target):
        raise RuntimeError("下载后仍找不到 %s" % target)
    if not quiet:
        print("OK sing-box %s" % target)
    return "sing-box", target


# ------------------------------------------------------------------ 节点解析

def qs(q):
    return dict(urllib.parse.parse_qsl(q or ""))


def b64decode_maybe(s):
    s = s.strip().replace("-", "+").replace("_", "/")
    pad = "=" * (-len(s) % 4)
    try:
        return base64.b64decode(s + pad).decode("utf-8", "replace")
    except Exception:
        return s


def build_outbound(node):
    if node.startswith("vless://"):
        u = urllib.parse.urlparse(node)
        q = qs(u.query)
        ob = {"type": "vless", "tag": "out", "server": u.hostname,
              "server_port": u.port or 443, "uuid": u.username or ""}
        if q.get("flow"):
            ob["flow"] = q["flow"]
        if q.get("security", "none") in ("tls", "reality", "xtls"):
            tls = {"enabled": True}
            if q.get("sni"):
                tls["server_name"] = q["sni"]
            elif q.get("host"):
                tls["server_name"] = q["host"]
            if q.get("allowInsecure") == "1" or q.get("insecure") == "1":
                tls["insecure"] = True
            if q["security"] == "reality":
                tls["reality"] = {"enabled": True, "public_key": q.get("pbk", ""),
                                  "short_id": q.get("sid", "")}
                if q.get("fp"):
                    tls["utls"] = {"enabled": True, "fingerprint": q["fp"]}
            ob["tls"] = tls
        t = q.get("type", "tcp")
        if t == "ws":
            tr = {"type": "ws", "path": q.get("path", "/")}
            if q.get("host"):
                tr["headers"] = {"Host": q["host"]}
            ob["transport"] = tr
        elif t == "grpc":
            ob["transport"] = {"type": "grpc", "service_name": q.get("serviceName", "")}
        elif t == "http":
            ob["transport"] = {"type": "http", "host": [q.get("host", "")],
                               "path": q.get("path", "/")}
        return ob

    if node.startswith(("hysteria2://", "hy2://")):
        u = urllib.parse.urlparse(node)
        q = qs(u.query)
        pw = urllib.parse.unquote(u.password or u.username or "")
        ob = {"type": "hysteria2", "tag": "out", "server": u.hostname,
              "server_port": u.port or 443, "password": pw}
        tls = {"enabled": True}
        if q.get("sni"):
            tls["server_name"] = q["sni"]
        if q.get("insecure") == "1":
            tls["insecure"] = True
        ob["tls"] = tls
        if q.get("obfs"):
            ob["obfs"] = {"type": q["obfs"], "password": q.get("obfs-password", "")}
        return ob

    if node.startswith("tuic://"):
        u = urllib.parse.urlparse(node)
        q = qs(u.query)
        ob = {"type": "tuic", "tag": "out", "server": u.hostname,
              "server_port": u.port or 443, "uuid": u.username or "",
              "password": urllib.parse.unquote(u.password or "")}
        tls = {"enabled": True}
        if q.get("sni"):
            tls["server_name"] = q["sni"]
        if q.get("alpn"):
            tls["alpn"] = q["alpn"].split(",")
        if q.get("allow_insecure") == "1" or q.get("insecure") == "1":
            tls["insecure"] = True
        ob["tls"] = tls
        return ob

    if node.startswith("ss://"):
        body = node[5:].split("#", 1)[0]
        if "@" in body:
            userinfo, hostport = body.rsplit("@", 1)
            dec = b64decode_maybe(urllib.parse.unquote(userinfo))
            if ":" not in dec:
                dec = urllib.parse.unquote(userinfo)
            method, _, pw = dec.partition(":")
            host, _, port = hostport.partition(":")
            return {"type": "shadowsocks", "tag": "out", "server": host,
                    "server_port": int(port or 8388), "method": method, "password": pw}
        dec = b64decode_maybe(body)
        m = re.match(r"(.+?):(.+)@(.+?):(\d+)", dec)
        if not m:
            raise ValueError("无法解析 ss 链接")
        return {"type": "shadowsocks", "tag": "out", "server": m.group(3),
                "server_port": int(m.group(4)), "method": m.group(1),
                "password": m.group(2)}

    if node.startswith("vmess://"):
        raw_json = b64decode_maybe(node[8:].split("#", 1)[0])
        v = json.loads(raw_json)
        ob = {"type": "vmess", "tag": "out", "server": v.get("add", ""),
              "server_port": int(v.get("port", 443)),
              "uuid": v.get("id", ""),
              "alter_id": int(v.get("aid", 0)),
              "security": v.get("scy", "auto") or "auto"}
        if str(v.get("tls", "")).lower() in ("tls", "1", "true"):
            tls = {"enabled": True}
            sni = v.get("sni") or v.get("host") or ""
            if sni:
                tls["server_name"] = sni
            ob["tls"] = tls
        net = (v.get("net") or "tcp").lower()
        if net == "ws":
            tr = {"type": "ws", "path": v.get("path") or "/"}
            if v.get("host"):
                tr["headers"] = {"Host": v["host"]}
            ob["transport"] = tr
        elif net == "grpc":
            ob["transport"] = {"type": "grpc", "service_name": v.get("path") or ""}
        return ob

    if node.startswith("trojan://"):
        u = urllib.parse.urlparse(node)
        q = qs(u.query)
        ob = {"type": "trojan", "tag": "out", "server": u.hostname,
              "server_port": u.port or 443,
              "password": urllib.parse.unquote(u.username or "")}
        tls = {"enabled": True}
        if q.get("sni"):
            tls["server_name"] = q["sni"]
        elif q.get("peer"):
            tls["server_name"] = q["peer"]
        if q.get("allowInsecure") == "1" or q.get("insecure") == "1":
            tls["insecure"] = True
        ob["tls"] = tls
        t = q.get("type", "tcp")
        if t == "ws":
            tr = {"type": "ws", "path": q.get("path", "/")}
            if q.get("host"):
                tr["headers"] = {"Host": q["host"]}
            ob["transport"] = tr
        elif t == "grpc":
            ob["transport"] = {"type": "grpc", "service_name": q.get("serviceName", "")}
        return ob

    if node.startswith("anytls://"):
        u = urllib.parse.urlparse(node)
        q = qs(u.query)
        pw = urllib.parse.unquote(u.password or u.username or "")
        ob = {"type": "anytls", "server": urllib.parse.unquote(u.hostname or ""),
              "server_port": u.port or 443, "password": pw}
        tls = {"enabled": True}
        if q.get("sni"):
            tls["server_name"] = q["sni"]
        if q.get("insecure") in ("1", "true") or q.get("allowInsecure") in ("1", "true"):
            tls["insecure"] = True
        if q.get("alpn"):
            tls["alpn"] = [x.strip() for x in q["alpn"].split(",") if x.strip()]
        if q.get("fp"):
            tls["utls"] = {"enabled": True, "fingerprint": q["fp"]}
        ob["tls"] = tls
        return ob

    if node.startswith(("socks5://", "socks://")):
        u = urllib.parse.urlparse(node)
        ob = {"type": "socks", "server": urllib.parse.unquote(u.hostname or ""),
              "server_port": u.port or 1080, "version": "5"}
        if u.username:
            ob["username"] = urllib.parse.unquote(u.username)
        if u.password:
            ob["password"] = urllib.parse.unquote(u.password)
        return ob

    raise ValueError("不支持的节点类型（支持 vless/vmess/trojan/hysteria2/hy2/tuic/ss/anytls/socks5）")


# ------------------------------------------------------------------ 配置生成

def write_singbox(workdir, ob, port, clash_port=0):
    if isinstance(ob, list):
        obs = []
        tags = []
        for idx, item in enumerate(ob, 1):
            c = dict(item)
            tag = "node-%d" % idx
            c["tag"] = tag
            obs.append(c)
            tags.append(tag)
        auto_group = {
            "type": "urltest",
            "tag": "auto",
            "outbounds": tags,
            "url": os.environ.get("KZ_URLTEST_URL") or "https://www.gstatic.com/generate_204",
            "interval": os.environ.get("KZ_URLTEST_INTERVAL") or "30s",
            "tolerance": 150,
            "idle_timeout": "5m",
        }
        cfg = {
            "log": {"level": "warn", "timestamp": True},
            "inbounds": [{"type": "socks", "tag": "socks-in",
                          "listen": "127.0.0.1", "listen_port": port}],
            "outbounds": [auto_group] + obs + [{"type": "direct", "tag": "direct"}],
            "route": {"final": "auto"},
        }
        if clash_port:
            cfg["experimental"] = {
                "clash_api": {"external_controller": "127.0.0.1:%d" % clash_port}
            }
    else:
        single = dict(ob)
        single.setdefault("tag", "proxy")
        cfg = {
            "log": {"level": "warn", "timestamp": True},
            "inbounds": [{"type": "socks", "tag": "socks-in",
                          "listen": "127.0.0.1", "listen_port": port}],
            "outbounds": [single],
        }
    path = os.path.join(workdir, "singbox.json")
    with open(path, "w", encoding="utf-8") as f:
        json.dump(cfg, f, ensure_ascii=False, indent=2)
    return path


def yq(v):
    """YAML 标量"""
    s = str(v)
    if s == "" or any(c in s for c in ":#{}[],&*?|-<>=!%@`'\"\\") or s.strip() != s:
        return '"' + s.replace("\\", "\\\\").replace('"', '\\"') + '"'
    return s


def _mihomo_proxy_lines(ob, proxy_name="node"):
    t = ob["type"]
    lines = ["  - name: " + yq(proxy_name)]
    if t == "socks":
        lines += ["    type: socks5", "    server: " + yq(ob["server"]),
                  "    port: %d" % ob["server_port"], "    udp: true"]
        if ob.get("username"):
            lines.append("    username: " + yq(ob["username"]))
        if ob.get("password"):
            lines.append("    password: " + yq(ob["password"]))
        return lines
    if t == "vless":
        lines += ["    type: vless", "    server: " + yq(ob["server"]),
                  "    port: %d" % ob["server_port"], "    uuid: " + yq(ob["uuid"]),
                  "    udp: true"]
        if ob.get("flow"):
            lines.append("    flow: " + yq(ob["flow"]))
        tls = ob.get("tls") or {}
        if tls.get("enabled"):
            lines += ["    tls: true"]
            if tls.get("server_name"):
                lines.append("    servername: " + yq(tls["server_name"]))
            if tls.get("insecure"):
                lines.append("    skip-cert-verify: true")
            if tls.get("reality"):
                lines += ["    reality-opts:",
                          "      public-key: " + yq(tls["reality"].get("public_key", "")),
                          "      short-id: " + yq(tls["reality"].get("short_id", ""))]
                fp = (tls.get("utls") or {}).get("fingerprint")
                if fp:
                    lines.append("    client-fingerprint: " + yq(fp))
        tr = ob.get("transport") or {}
        if tr.get("type") == "ws":
            lines += ["    network: ws", "    ws-opts:",
                      "      path: " + yq(tr.get("path", "/"))]
            h = (tr.get("headers") or {}).get("Host")
            if h:
                lines += ["      headers:", "        Host: " + yq(h)]
        elif tr.get("type") == "grpc":
            lines += ["    network: grpc", "    grpc-opts:",
                      "      grpc-service-name: " + yq(tr.get("service_name", ""))]
    elif t == "hysteria2":
        lines += ["    type: hysteria2", "    server: " + yq(ob["server"]),
                  "    port: %d" % ob["server_port"], "    password: " + yq(ob["password"])]
        tls = ob.get("tls") or {}
        if tls.get("server_name"):
            lines.append("    sni: " + yq(tls["server_name"]))
        if tls.get("insecure"):
            lines.append("    skip-cert-verify: true")
    elif t == "tuic":
        lines += ["    type: tuic", "    server: " + yq(ob["server"]),
                  "    port: %d" % ob["server_port"], "    uuid: " + yq(ob["uuid"]),
                  "    password: " + yq(ob["password"]),
                  "    udp-relay-mode: native", "    congestion-controller: bbr"]
        tls = ob.get("tls") or {}
        if tls.get("server_name"):
            lines.append("    sni: " + yq(tls["server_name"]))
        if tls.get("alpn"):
            lines.append("    alpn: [" + ", ".join(yq(a) for a in tls["alpn"]) + "]")
        if tls.get("insecure"):
            lines.append("    skip-cert-verify: true")
    elif t == "shadowsocks":
        lines += ["    type: ss", "    server: " + yq(ob["server"]),
                  "    port: %d" % ob["server_port"], "    cipher: " + yq(ob["method"]),
                  "    password: " + yq(ob["password"]), "    udp: true"]
    elif t == "vmess":
        lines += ["    type: vmess", "    server: " + yq(ob["server"]),
                  "    port: %d" % ob["server_port"], "    uuid: " + yq(ob["uuid"]),
                  "    alterId: %d" % ob.get("alter_id", 0),
                  "    cipher: " + yq(ob.get("security", "auto")), "    udp: true"]
        tls = ob.get("tls") or {}
        if tls.get("enabled"):
            lines.append("    tls: true")
            if tls.get("server_name"):
                lines.append("    servername: " + yq(tls["server_name"]))
        tr = ob.get("transport") or {}
        if tr.get("type") == "ws":
            lines += ["    network: ws", "    ws-opts:", "      path: " + yq(tr.get("path", "/"))]
            h = (tr.get("headers") or {}).get("Host")
            if h:
                lines += ["      headers:", "        Host: " + yq(h)]
    elif t == "trojan":
        lines += ["    type: trojan", "    server: " + yq(ob["server"]),
                  "    port: %d" % ob["server_port"], "    password: " + yq(ob["password"]),
                  "    udp: true"]
        tls = ob.get("tls") or {}
        if tls.get("server_name"):
            lines.append("    sni: " + yq(tls["server_name"]))
        if tls.get("insecure"):
            lines.append("    skip-cert-verify: true")
    else:
        raise ValueError("mihomo 不支持该节点类型: " + t)
    return lines


def write_mihomo(workdir, ob, port):
    obs = ob if isinstance(ob, list) else [ob]
    lines = ["mixed-port: %d" % port, "allow-lan: false", "mode: global",
             "log-level: warning", "ipv6: false", "proxies:"]
    names = []
    for idx, item in enumerate(obs, 1):
        nm = "node" if len(obs) == 1 else ("node-%d" % idx)
        lines += _mihomo_proxy_lines(item, nm)
        names.append(nm)
    if len(obs) == 1:
        lines += ["proxy-groups:", "  - name: PROXY", "    type: select", "    proxies: [node]",
                  "rules:", "  - MATCH,PROXY", ""]
    else:
        lines += ["proxy-groups:", "  - name: PROXY", "    type: url-test",
                  "    url: https://www.gstatic.com/generate_204",
                  "    interval: 30", "    tolerance: 150",
                  "    proxies:"] + ["      - " + nm for nm in names] + [
                  "rules:", "  - MATCH,PROXY", ""]
    path = os.path.join(workdir, "mihomo.yaml")
    with open(path, "w", encoding="utf-8") as f:
        f.write("\n".join(lines))
    return path


def _xray_outbound(ob, tag="proxy"):
    """xray 只覆盖 vless / ss / trojan / vmess / socks 等常见类型"""
    t = ob["type"]
    if t == "socks":
        srv = {"address": ob["server"], "port": ob["server_port"]}
        if ob.get("username") or ob.get("password"):
            srv["users"] = [{"user": ob.get("username", ""), "pass": ob.get("password", "")}]
        out = {"tag": tag, "protocol": "socks", "settings": {"servers": [srv]}}
        return out
    if t == "vless":
        out = {"protocol": "vless", "settings": {"vnext": [{
            "address": ob["server"], "port": ob["server_port"],
            "users": [{"id": ob["uuid"], "encryption": "none",
                       "flow": ob.get("flow", "")}]}]}}
        tls = ob.get("tls") or {}
        if tls.get("enabled"):
            out["streamSettings"] = {"security": "tls", "tlsSettings": {
                "serverName": tls.get("server_name", ""),
                "allowInsecure": bool(tls.get("insecure"))}}
            tr = ob.get("transport") or {}
            if tr.get("type") == "ws":
                out["streamSettings"]["network"] = "ws"
                out["streamSettings"]["wsSettings"] = {
                    "path": tr.get("path", "/"),
                    "headers": tr.get("headers", {})}
    elif t == "shadowsocks":
        out = {"protocol": "shadowsocks", "settings": {"servers": [{
            "address": ob["server"], "port": ob["server_port"],
            "method": ob["method"], "password": ob["password"]}]}}
    elif t == "vmess":
        out = {"protocol": "vmess", "settings": {"vnext": [{
            "address": ob["server"], "port": ob["server_port"],
            "users": [{"id": ob["uuid"], "alterId": ob.get("alter_id", 0),
                       "security": ob.get("security", "auto")}]}]}}
        tls = ob.get("tls") or {}
        if tls.get("enabled"):
            out["streamSettings"] = {"security": "tls", "tlsSettings": {
                "serverName": tls.get("server_name", "")}}
        tr = ob.get("transport") or {}
        if tr.get("type") == "ws":
            out.setdefault("streamSettings", {})["network"] = "ws"
            out["streamSettings"]["wsSettings"] = {"path": tr.get("path", "/"), "headers": tr.get("headers", {})}
    elif t == "trojan":
        out = {"protocol": "trojan", "settings": {"servers": [{
            "address": ob["server"], "port": ob["server_port"],
            "password": ob["password"]}]}}
        tls = ob.get("tls") or {}
        out["streamSettings"] = {"security": "tls", "tlsSettings": {
            "serverName": tls.get("server_name", ""),
            "allowInsecure": bool(tls.get("insecure"))}}
    else:
        raise ValueError("xray 不支持该节点类型（请装 sing-box 或 mihomo）: " + t)

    out["tag"] = tag
    return out


def write_xray(workdir, ob, port):
    obs = ob if isinstance(ob, list) else [ob]
    outbounds = [_xray_outbound(item, "proxy" if len(obs) == 1 else ("node-%d" % idx))
                 for idx, item in enumerate(obs, 1)]
    cfg = {"log": {"loglevel": "warning"},
           "inbounds": [{"listen": "127.0.0.1", "port": port, "protocol": "socks",
                         "settings": {"udp": True}}],
           "outbounds": outbounds}
    if len(obs) > 1:
        cfg["observatory"] = {
            "subjectSelector": ["node-"],
            "probeURL": "https://www.gstatic.com/generate_204",
            "probeInterval": "30s",
        }
        cfg["routing"] = {
            "rules": [{"type": "field", "network": "tcp,udp", "balancerTag": "balancer"}],
            "balancers": [{"tag": "balancer", "selector": ["node-"],
                           "strategy": {"type": "leastPing"}}],
        }
    path = os.path.join(workdir, "xray.json")
    with open(path, "w", encoding="utf-8") as f:
        json.dump(cfg, f, ensure_ascii=False, indent=2)
    return path


# ------------------------------------------------------------------ 生命周期

def stop(workdir, quiet=False):
    pidfile = os.path.join(workdir, "proxy.pid")
    if not os.path.exists(pidfile):
        return
    try:
        pid = int(open(pidfile).read().strip())
    except Exception:
        try:
            os.remove(pidfile)
        except Exception:
            pass
        return
    subprocess.run(["taskkill", "/PID", str(pid), "/F"],
                   capture_output=True, creationflags=NO_WINDOW)
    try:
        os.remove(pidfile)
    except Exception:
        pass
    try:
        os.remove(active_node_path(workdir))
    except Exception:
        pass
    if not quiet:
        print("stopped %d" % pid)


def _socks_probe(port, host=None, dest_port=None, timeout=6.0):
    if host is None:
        host = os.environ.get("KZ_PROBE_HOST") or "www.gstatic.com"
    if dest_port is None:
        dest_port = int(os.environ.get("KZ_PROBE_PORT") or 80)
    """通过本地 SOCKS5 做一次 CONNECT，确认节点真的能出网。

    sing-box 即使上游服务器不可达也会正常监听端口，所以"端口起来了"不等于
    "节点可用"。节点池要靠这一步才能发现坏节点并切到下一个。
    """
    try:
        s = socket.create_connection(("127.0.0.1", port), timeout=timeout)
    except Exception as e:  # noqa: BLE001
        return False, "连不上本地代理: %s" % e
    try:
        s.settimeout(timeout)
        s.sendall(b"\x05\x01\x00")
        if s.recv(2) != b"\x05\x00":
            return False, "SOCKS5 握手失败"
        hb = host.encode("idna") if not host.replace(".", "").isdigit() else host.encode()
        req = b"\x05\x01\x00\x03" + bytes([len(hb)]) + hb + dest_port.to_bytes(2, "big")
        s.sendall(req)
        resp = s.recv(4)
        if len(resp) < 2 or resp[1] != 0:
            return False, "CONNECT 被拒绝 (code=%s)" % (resp[1] if len(resp) > 1 else "?")
        return True, "ok"
    except Exception as e:  # noqa: BLE001
        return False, "探测失败: %s" % e
    finally:
        try:
            s.close()
        except Exception:
            pass


def _node_stats_path():
    return os.path.join(ROOT, "_node-stats.json")


def _node_key(link):
    return hashlib.sha1(link.encode("utf-8")).hexdigest()[:16]


def _load_stats():
    try:
        with open(_node_stats_path(), encoding="utf-8-sig") as f:
            return json.load(f)
    except Exception:
        return {}


def _save_stats(stats):
    try:
        with open(_node_stats_path(), "w", encoding="utf-8") as f:
            json.dump(stats, f, ensure_ascii=False, indent=2, sort_keys=True)
    except Exception:
        pass


def _record_result(link, ok):
    stats = _load_stats()
    k = _node_key(link)
    e = stats.setdefault(k, {"ok": 0, "fail": 0, "label": "", "last_ok": 0,
                             "last_fail": 0})
    # 记个可读标签，方便人看
    try:
        ob = build_outbound(link)
        e["label"] = "%s %s:%s" % (ob.get("type"), ob.get("server"),
                                   ob.get("server_port"))
    except Exception:
        e["label"] = link[:40]
    if ok:
        e["ok"] = e.get("ok", 0) + 1
        e["last_ok"] = int(time.time())
    else:
        e["fail"] = e.get("fail", 0) + 1
        e["last_fail"] = int(time.time())
    _save_stats(stats)


def _sort_by_health(nodes):
    """成功率高的排前面；没记录的保持原顺序排在已知好节点之后。"""
    if len(nodes) <= 1:
        return nodes
    stats = _load_stats()

    def score(item):
        idx, link = item
        e = stats.get(_node_key(link))
        if not e:
            return (1, 0.0, 0, -idx)  # 未知：排在已知可用之后
        ok, fail = e.get("ok", 0), e.get("fail", 0)
        total = ok + fail
        rate = (ok / total) if total else 0.0
        return (0, -rate, -e.get("last_ok", 0), -idx)

    ordered = sorted(enumerate(nodes), key=score)
    return [n for _, n in ordered]


SUPPORTED_SCHEMES = ("vless://", "vmess://", "trojan://",
                     "hysteria2://", "hy2://", "tuic://", "ss://",
                     "anytls://", "socks5://", "socks://")


def extract_node_name(link):
    """从节点链接提取完整的节点备注/名字（不截断）。"""
    s = (link or "").strip()
    if not s:
        return ""
    if "#" in s:
        frag = s.rsplit("#", 1)[1].strip()
        if frag:
            try:
                name = urllib.parse.unquote(frag).strip()
                if name:
                    return name
            except Exception:
                return frag
    if s.lower().startswith("vmess://"):
        try:
            body = s[8:].split("#", 1)[0].strip()
            v = json.loads(b64decode_maybe(body))
            ps = str(v.get("ps") or "").strip()
            if ps:
                return ps
        except Exception:
            pass
    return ""


def _b64_try(text):
    """订阅常见是 base64；失败就原样返回。"""
    s = "".join(text.split())
    for pad in ("", "=", "==", "==="):
        try:
            return base64.b64decode(s + pad).decode("utf-8", "replace")
        except Exception:
            continue
    return text


def _qs_pair(params):
    parts = []
    for k, v in params:
        if v is None or v == "":
            continue
        parts.append("%s=%s" % (k, urllib.parse.quote(str(v), safe="")))
    return "&".join(parts)


def _clash_proxy_to_uri(p):
    """把 Clash YAML 中的一条 proxy dict 转成带完整 #名称 的标准节点链接。"""
    if not isinstance(p, dict):
        return None
    t = str(p.get("type") or "").strip().lower()
    name = str(p.get("name") or "").strip()
    srv = str(p.get("server") or "").strip()
    port = p.get("port")
    if not t or not srv or not port:
        return None
    if ":" in srv and not srv.startswith("["):
        srv = "[%s]" % srv
    frag = ("#" + urllib.parse.quote(name, safe="")) if name else ""
    insec = "1" if p.get("skip-cert-verify") else ""

    if t == "vless":
        uid = str(p.get("uuid") or "")
        net = str(p.get("network") or "tcp")
        q = [("type", net), ("encryption", "none")]
        if p.get("flow"):
            q.append(("flow", p["flow"]))
        ro = p.get("reality-opts") or {}
        if ro:
            q.append(("security", "reality"))
            if ro.get("public-key"):
                q.append(("pbk", ro["public-key"]))
            if ro.get("short-id"):
                q.append(("sid", ro["short-id"]))
        elif p.get("tls", True):
            q.append(("security", "tls"))
        else:
            q.append(("security", "none"))
        sni = p.get("servername") or p.get("sni")
        if sni:
            q.append(("sni", sni))
        if p.get("client-fingerprint"):
            q.append(("fp", p["client-fingerprint"]))
        if insec:
            q.append(("allowInsecure", "1"))
        ws = p.get("ws-opts") or {}
        if net == "ws" and ws:
            if ws.get("path"):
                q.append(("path", ws["path"]))
            host = (ws.get("headers") or {}).get("Host")
            if host:
                q.append(("host", host))
        gr = p.get("grpc-opts") or {}
        if net == "grpc" and gr.get("grpc-service-name"):
            q.append(("serviceName", gr["grpc-service-name"]))
        xhttp = p.get("xhttp-opts") or {}
        if net == "xhttp" and xhttp:
            if xhttp.get("path"):
                q.append(("path", xhttp["path"]))
            if xhttp.get("host"):
                q.append(("host", xhttp["host"]))
            if xhttp.get("mode"):
                q.append(("mode", xhttp["mode"]))
        qs_s = _qs_pair(q)
        return "vless://%s@%s:%s%s%s" % (uid, srv, port, ("?" + qs_s) if qs_s else "", frag), name

    if t == "vmess":
        ws = p.get("ws-opts") or {}
        net = str(p.get("network") or "tcp")
        obj = {
            "v": "2",
            "ps": name or ("%s:%s" % (srv, port)),
            "add": str(p.get("server") or ""),
            "port": str(port),
            "id": str(p.get("uuid") or ""),
            "aid": str(p.get("alterId", 0)),
            "scy": str(p.get("cipher") or "auto"),
            "net": net,
            "type": "none",
            "host": (ws.get("headers") or {}).get("Host", ""),
            "path": ws.get("path", ""),
            "tls": "tls" if p.get("tls") else "",
            "sni": str(p.get("servername") or p.get("sni") or ""),
        }
        raw = json.dumps(obj, ensure_ascii=False).encode("utf-8")
        return "vmess://" + base64.b64encode(raw).decode("ascii") + frag, name

    if t == "trojan":
        pw = urllib.parse.quote(str(p.get("password") or ""), safe="")
        q = []
        if p.get("sni"):
            q.append(("sni", p["sni"]))
        if insec:
            q.append(("allowInsecure", "1"))
        net = str(p.get("network") or "")
        if net:
            q.append(("type", net))
        ws = p.get("ws-opts") or {}
        if net == "ws" and ws:
            if ws.get("path"):
                q.append(("path", ws["path"]))
            host = (ws.get("headers") or {}).get("Host")
            if host:
                q.append(("host", host))
        gr = p.get("grpc-opts") or {}
        if net == "grpc" and gr.get("grpc-service-name"):
            q.append(("serviceName", gr["grpc-service-name"]))
        qs_s = _qs_pair(q)
        return "trojan://%s@%s:%s%s%s" % (pw, srv, port, ("?" + qs_s) if qs_s else "", frag), name

    if t == "hysteria2":
        pw = urllib.parse.quote(str(p.get("password") or ""), safe="")
        q = []
        if p.get("sni"):
            q.append(("sni", p["sni"]))
        alpn = p.get("alpn")
        if isinstance(alpn, list) and alpn:
            q.append(("alpn", ",".join(str(x) for x in alpn)))
        elif isinstance(alpn, str) and alpn:
            q.append(("alpn", alpn))
        if p.get("ports"):
            q.append(("mport", str(p["ports"]).replace("/", ",")))
        if insec:
            q.append(("insecure", "1"))
        qs_s = _qs_pair(q)
        return "hysteria2://%s@%s:%s%s%s" % (pw, srv, port, ("?" + qs_s) if qs_s else "", frag), name

    if t == "tuic":
        uid = urllib.parse.quote(str(p.get("uuid") or ""), safe="")
        pw = urllib.parse.quote(str(p.get("password") or ""), safe="")
        q = []
        if p.get("sni"):
            q.append(("sni", p["sni"]))
        if p.get("congestion-controller"):
            q.append(("congestion_control", p["congestion-controller"]))
        alpn = p.get("alpn")
        if isinstance(alpn, list) and alpn:
            q.append(("alpn", ",".join(str(x) for x in alpn)))
        elif isinstance(alpn, str) and alpn:
            q.append(("alpn", alpn))
        if insec:
            q.append(("allow_insecure", "1"))
        qs_s = _qs_pair(q)
        auth = ("%s:%s" % (uid, pw)) if pw else uid
        return "tuic://%s@%s:%s%s%s" % (auth, srv, port, ("?" + qs_s) if qs_s else "", frag), name

    if t == "ss":
        cipher = str(p.get("cipher") or "")
        pw = str(p.get("password") or "")
        token = base64.urlsafe_b64encode(("%s:%s" % (cipher, pw)).encode("utf-8")).decode("ascii").rstrip("=")
        return "ss://%s@%s:%s%s" % (token, srv, port, frag), name

    if t == "anytls":
        pw = urllib.parse.quote(str(p.get("password") or ""), safe="")
        q = []
        if p.get("sni"):
            q.append(("sni", p["sni"]))
        if p.get("client-fingerprint"):
            q.append(("fp", p["client-fingerprint"]))
        alpn = p.get("alpn")
        if isinstance(alpn, list) and alpn:
            q.append(("alpn", ",".join(str(x) for x in alpn)))
        if insec:
            q.append(("insecure", "1"))
        qs_s = _qs_pair(q)
        return "anytls://%s@%s:%s%s%s" % (pw, srv, port, ("?" + qs_s) if qs_s else "", frag), name

    if t in ("socks5", "socks"):
        user = str(p.get("username") or "")
        pw = str(p.get("password") or "")
        auth = ""
        if user or pw:
            auth = "%s:%s@" % (urllib.parse.quote(user, safe=""), urllib.parse.quote(pw, safe=""))
        return "socks5://%s%s:%s%s" % (auth, srv, port, frag), name

    return None


def _parse_clash_yaml_entries(text):
    """解析 Clash YAML 中的 proxies 列表，返回 [(link, name), ...]。"""
    try:
        import yaml  # type: ignore
    except ImportError:
        return []
    data = None
    try:
        data = yaml.safe_load(text)
    except Exception:
        lines = text.splitlines()
        cuts = [i for i, ln in enumerate(lines) if re.match(r"^\s*-\s+name\s*:", ln)]
        for idx in reversed(cuts):
            try:
                data = yaml.safe_load("\n".join(lines[:idx]))
                if isinstance(data, dict) and data.get("proxies"):
                    break
            except Exception:
                continue
    if not isinstance(data, dict):
        return []
    proxies = data.get("proxies")
    if not isinstance(proxies, list):
        return []
    out = []
    for p in proxies:
        res = _clash_proxy_to_uri(p)
        if res:
            out.append(res)
    return out


def parse_subscription_entries(body):
    """从订阅内容里挑出节点及完整名称，返回 [(link, name), ...]。"""
    text = body or ""
    if "proxies:" in text and "://" not in _b64_try(text)[:200]:
        clash_entries = _parse_clash_yaml_entries(text)
        if clash_entries:
            seen = set()
            out = []
            for link, nm in clash_entries:
                if link not in seen:
                    seen.add(link)
                    out.append((link, nm))
            return out

    decoded = _b64_try(text)
    if "://" in decoded:
        text = decoded
    if "proxies:" in text:
        clash_entries = _parse_clash_yaml_entries(text)
        if clash_entries:
            seen = set()
            out = []
            for link, nm in clash_entries:
                if link not in seen:
                    seen.add(link)
                    out.append((link, nm))
            return out

    found = []
    for line in re.split(r"[\r\n]+", text):
        line = line.strip()
        if not line:
            continue
        low = line.lower()
        if any(low.startswith(s) for s in SUPPORTED_SCHEMES):
            found.append((line, extract_node_name(line)))
    seen = set()
    out = []
    for link, nm in found:
        if link not in seen:
            seen.add(link)
            out.append((link, nm))
    return out


def parse_subscription(body):
    """兼容旧接口：仅返回节点链接列表。"""
    return [link for link, _ in parse_subscription_entries(body)]


def _tcp_listening(host, port, timeout=0.25):
    try:
        with socket.create_connection((host, int(port)), timeout=timeout):
            return True
    except Exception:
        return False


def _normalize_proxy_url(raw):
    s = (raw or "").strip()
    if not s:
        return None
    # Windows IE ProxyServer 可能形如 "http=127.0.0.1:7897;https=127.0.0.1:7897;socks=127.0.0.1:7898"
    if "=" in s and "://" not in s:
        parts = {}
        for seg in s.split(";"):
            if "=" in seg:
                k, v = seg.split("=", 1)
                parts[k.strip().lower()] = v.strip()
        if parts.get("https"):
            s = "http://" + parts["https"] if "://" not in parts["https"] else parts["https"]
        elif parts.get("http"):
            s = "http://" + parts["http"] if "://" not in parts["http"] else parts["http"]
        elif parts.get("socks"):
            s = "socks5://" + parts["socks"] if "://" not in parts["socks"] else parts["socks"]
        else:
            return None
    if "://" not in s:
        s = "http://" + s
    try:
        u = urllib.parse.urlparse(s)
        host = u.hostname
        port = u.port
        if not host or not port or not _tcp_listening(host, port):
            return None
        return s
    except Exception:
        return None


def _discover_local_proxies():
    """按优先级探测当前机器可用的本地/系统代理（绕开直连超时问题）。"""
    found = []
    seen = set()

    def add(tag, raw_url):
        norm = _normalize_proxy_url(raw_url)
        if norm and norm not in seen:
            seen.add(norm)
            found.append((tag, norm))

    # 1. urllib 系统代理（环境变量 / 已启用的系统代理）
    try:
        proxies = urllib.request.getproxies() or {}
        for k in ("https", "http", "all"):
            if proxies.get(k):
                add("系统代理(%s)" % k, proxies[k])
    except Exception:
        pass

    # 2. Windows 注册表 ProxyServer（即便 ProxyEnable=0 时 Clash 等工具仍可能把端口留在这里且在监听）
    if os.name == "nt":
        try:
            import winreg
            with winreg.OpenKey(
                winreg.HKEY_CURRENT_USER,
                r"Software\Microsoft\Windows\CurrentVersion\Internet Settings",
            ) as key:
                srv, _ = winreg.QueryValueEx(key, "ProxyServer")
                if isinstance(srv, str):
                    add("系统配置代理", srv)
        except Exception:
            pass

    # 3. 常见本地代理软件监听端口（Clash Verge/Mihomo 7897/7890, v2rayN 10809/10808, sing-box/hiddify 等）
    for port, scheme, name in (
        (7897, "http", "Clash Verge"),
        (7890, "http", "Clash"),
        (7898, "socks5", "Clash SOCKS"),
        (7891, "socks5", "Clash SOCKS"),
        (10809, "http", "v2rayN HTTP"),
        (10808, "socks5", "v2rayN SOCKS"),
        (2081, "http", "本地HTTP代理"),
        (2080, "socks5", "本地SOCKS代理"),
        (1080, "socks5", "本地SOCKS代理"),
    ):
        url = "%s://127.0.0.1:%d" % (scheme, port)
        if url not in seen and _tcp_listening("127.0.0.1", port):
            seen.add(url)
            found.append(("%s(127.0.0.1:%d)" % (name, port), url))

    # 4. 本管理器自己已启动实例的代理池端口
    try:
        for entry in os.listdir(ROOT):
            pp = os.path.join(ROOT, entry, "proxy-pool.json")
            if not os.path.isfile(pp):
                continue
            try:
                with open(pp, encoding="utf-8-sig") as f:
                    info = json.load(f)
                p = int(info.get("port") or 0)
                if p > 0:
                    url = "socks5://127.0.0.1:%d" % p
                    if url not in seen and _tcp_listening("127.0.0.1", p):
                        seen.add(url)
                        found.append(("运行中实例(%s)" % entry, url))
            except Exception:
                pass
    except Exception:
        pass

    return found


def _http_get(url, timeout, proxy_url=None, connect_timeout=8):
    ua = "clash-verge/v2.0.0" if "clash" in url.lower() else "KZProfileManager/1.0 (v2rayN compatible)"
    curl_exe = shutil.which("curl.exe") or shutil.which("curl")
    if curl_exe:
        cmd = [
            curl_exe, "-fsSL", "--compressed",
            "--connect-timeout", str(int(connect_timeout)),
            "--max-time", str(int(timeout)),
            "-A", ua,
        ]
        if proxy_url:
            # SOCKS5 必须用 socks5h:// 走远端 DNS，避免本地 DNS 污染导致 curl (97) 握手失败
            eff = "socks5h://" + proxy_url[9:] if proxy_url.lower().startswith("socks5://") else proxy_url
            cmd += ["--proxy", eff]
        else:
            cmd += ["--noproxy", "*"]
        cmd.append(url)
        res = subprocess.run(cmd, capture_output=True, creationflags=NO_WINDOW)
        if res.returncode == 0 and res.stdout:
            return res.stdout
        err_msg = (res.stderr or b"").decode("utf-8", "replace").strip()
        raise RuntimeError(err_msg or ("curl failed (rc=%d)" % res.returncode))
    req = urllib.request.Request(
        url,
        headers={
            "User-Agent": ua,
            "Accept-Encoding": "gzip, deflate",
        })
    if proxy_url and not proxy_url.lower().startswith("socks"):
        opener = urllib.request.build_opener(
            urllib.request.ProxyHandler({"http": proxy_url, "https": proxy_url}))
    else:
        opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    with opener.open(req, timeout=timeout) as resp:
        raw = resp.read()
        enc = (resp.headers.get("Content-Encoding") or "").lower()
        if "gzip" in enc:
            import gzip
            raw = gzip.decompress(raw)
        elif "deflate" in enc:
            import zlib
            raw = zlib.decompress(raw)
        return raw


def _fetch_via_library_nodes(url, timeout=30):
    """兜底通道：当直连与外部代理都不可用时，借用现有节点库中已测速可用的最快节点拉取订阅。"""
    items = load_node_lib()
    if not items:
        return None, "现有节点库为空"
    alive = [it for it in items if isinstance(it, dict) and (it.get("delayMs") or 0) > 0 and it.get("link")]
    alive.sort(key=lambda it: it.get("delayMs") or 999999)
    pool_src = alive[:8] if alive else [it for it in items if isinstance(it, dict) and it.get("link")][:5]
    if not pool_src:
        return None, "现有节点库无有效链接"
    try:
        kind, exe = ensure_core(quiet=True)
    except Exception as e:  # noqa: BLE001
        return None, "无可用代理内核: %s" % e
    if kind != "sing-box":
        return None, "当前内核不是 sing-box"

    wd = tempfile.mkdtemp(prefix="kz_sub_")
    try:
        valid_obs = []
        for idx, it in enumerate(pool_src):
            lk = it.get("link") or ""
            if "type=xhttp" in lk.lower() or "xhttp" in (it.get("type") or "").lower():
                continue
            try:
                ob = dict(build_outbound(lk))
                ob["tag"] = "sub-%d" % idx
                probe = os.path.join(wd, "probe.json")
                with open(probe, "w", encoding="utf-8") as f:
                    json.dump({"log": {"level": "error"}, "outbounds": [ob]}, f)
                ok, _ = _singbox_check_cfg(exe, probe)
                if ok:
                    valid_obs.append(ob)
            except Exception:
                continue
        if not valid_obs:
            return None, "库内候选节点校验均失败"

        port = _free_port()
        tags = [ob["tag"] for ob in valid_obs]
        cfg = {
            "log": {"level": "error"},
            "inbounds": [{"type": "socks", "tag": "socks-in", "listen": "127.0.0.1", "listen_port": port}],
            "outbounds": valid_obs + [
                {
                    "type": "urltest",
                    "tag": "proxy",
                    "outbounds": tags,
                    "url": "https://www.gstatic.com/generate_204",
                    "interval": "30s",
                },
                {"type": "direct", "tag": "direct"},
            ],
            "route": {"final": "proxy"},
        }
        cfg_path = os.path.join(wd, "sub.json")
        with open(cfg_path, "w", encoding="utf-8") as f:
            json.dump(cfg, f)
        proc = subprocess.Popen([exe, "run", "-c", cfg_path],
                                stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                                creationflags=NO_WINDOW)
        try:
            for _ in range(25):
                if proc.poll() is not None:
                    return None, "临时代理进程提前退出"
                if _tcp_listening("127.0.0.1", port, timeout=0.2):
                    break
                time.sleep(0.15)
            body = _http_get(url, max(int(timeout), 30), "socks5://127.0.0.1:%d" % port, connect_timeout=10)
            text = body.decode("utf-8", "replace")
            entries = parse_subscription_entries(text)
            if not entries:
                return None, "响应内容未解析出支持的节点"
            return (entries, len(body)), None
        except Exception as e:  # noqa: BLE001
            return None, str(e)
        finally:
            try:
                proc.terminate()
                proc.wait(timeout=3)
            except Exception:
                try:
                    proc.kill()
                except Exception:
                    pass
    finally:
        shutil.rmtree(wd, ignore_errors=True)


def fetch_subscription_entries(url, timeout=45):
    """拉订阅并解析（直连快速失败后自动探测 Clash/v2ray/运行中实例与节点库缓存节点）。返回 ([(link, name), ...], 原始字节数)。"""
    if not url.lower().startswith(("http://", "https://")):
        raise RuntimeError("订阅地址必须是 http(s)://")
    errors = []
    # 直连上限 10s，快速跳过被屏蔽/限流链路，避免白等
    attempts = [("直连", None, min(int(timeout), 10), 6)]
    for tag, purl in _discover_local_proxies():
        # 本地端口探测放宽到 10s 握手、35s 传输
        attempts.append((tag, purl, max(int(timeout), 35), 10))
    for tag, purl, to_sec, conn_sec in attempts:
        try:
            body = _http_get(url, to_sec, purl, connect_timeout=conn_sec)
            text = body.decode("utf-8", "replace")
            entries = parse_subscription_entries(text)
            if not entries:
                errors.append("%s: 响应内容未解析出支持的节点" % tag)
                continue
            return entries, len(body)
        except Exception as e:  # noqa: BLE001
            errors.append("%s: %s" % (tag, e))

    res, fb_err = _fetch_via_library_nodes(url, timeout=timeout)
    if res is not None:
        return res
    if fb_err:
        errors.append("节点库缓存节点兜底: %s" % fb_err)
    raise RuntimeError("拉取失败\n" + "\n".join(errors))


def fetch_subscription(url, timeout=60):
    """兼容旧接口：返回 (节点列表, 原始字节数)。"""
    entries, sz = fetch_subscription_entries(url, timeout)
    return [link for link, _ in entries], sz


# ---------------------------------------------------------------- 节点库
def node_lib_path():
    return os.path.join(ROOT, "nodes.json")


def load_node_lib():
    try:
        with open(node_lib_path(), encoding="utf-8-sig") as f:
            data = json.load(f)
    except Exception:
        return []
    if not isinstance(data, list):
        return []
    dirty = False
    for it in data:
        if not isinstance(it, dict):
            continue
        link = it.get("link") or ""
        cur_name = (it.get("name") or "").strip()
        if not cur_name and link:
            ext = extract_node_name(link)
            if ext:
                it["name"] = ext
                it["label"] = node_label(link, ext)
                dirty = True
    if dirty:
        try:
            save_node_lib(data)
        except Exception:
            pass
    return data


def save_node_lib(items):
    tmp = node_lib_path() + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(items, f, ensure_ascii=False, indent=2)
    os.replace(tmp, node_lib_path())


def node_label(link, name=""):
    """给节点起个可读名字：完整名字 · 类型 主机:端口"""
    nm = (name or "").strip() or extract_node_name(link)
    try:
        ob = build_outbound(link)
        base = "%s %s:%s" % (ob.get("type"), ob.get("server"),
                             ob.get("server_port"))
    except Exception:
        base = link.split("://", 1)[0] + " (无法解析)"
    return (nm + " · " + base) if nm else base


def node_replace_all(entries, source=""):
    """全量刷新节点库（解析结果非空才原子替换 nodes.json，不保留旧节点）。返回新节点总数。"""
    if not entries:
        raise RuntimeError("订阅解析结果为空，保留原节点库未改动")
    items = []
    by_link = {}
    now = time.strftime("%Y-%m-%d %H:%M:%S")
    for link, raw_name in entries:
        if not link:
            continue
        nm = (raw_name or "").strip() or extract_node_name(link)
        if link in by_link:
            ex = by_link[link]
            if nm and not (ex.get("name") or "").strip():
                ex["name"] = nm
                ex["label"] = node_label(link, nm)
            continue
        entry = {
            "name": nm,
            "link": link,
            "label": node_label(link, nm),
            "type": link.split("://", 1)[0],
            "source": source,
            "added": now,
        }
        items.append(entry)
        by_link[link] = entry
    if not items:
        raise RuntimeError("订阅中没有有效节点，保留原节点库未改动")
    save_node_lib(items)
    return len(items)


def node_add_many(entries, source=""):
    """批量入库（单次读写），已存在且无名称的自动补全完整名字。返回 (新增数, 更新数, 总数)。"""
    items = load_node_lib()
    by_link = {it.get("link"): it for it in items if isinstance(it, dict) and it.get("link")}
    added = 0
    updated = 0
    now = time.strftime("%Y-%m-%d %H:%M:%S")
    for link, raw_name in entries:
        nm = (raw_name or "").strip() or extract_node_name(link)
        if link in by_link:
            ex = by_link[link]
            if nm and not (ex.get("name") or "").strip():
                ex["name"] = nm
                ex["label"] = node_label(link, nm)
                updated += 1
            continue
        entry = {
            "name": nm,
            "link": link,
            "label": node_label(link, nm),
            "type": link.split("://", 1)[0],
            "source": source,
            "added": now,
        }
        items.append(entry)
        by_link[link] = entry
        added += 1
    if added or updated:
        save_node_lib(items)
    return added, updated, len(items)


def node_add(link, name="", source=""):
    """加入节点库，已存在则跳过（缺失名称时顺便补全）。返回 (是否新增, 条目)。"""
    nm = (name or "").strip() or extract_node_name(link)
    items = load_node_lib()
    for it in items:
        if it.get("link") == link:
            if nm and not (it.get("name") or "").strip():
                it["name"] = nm
                it["label"] = node_label(link, nm)
                save_node_lib(items)
            return False, it
    entry = {
        "name": nm,
        "link": link,
        "label": node_label(link, nm),
        "type": link.split("://", 1)[0],
        "source": source,
        "added": time.strftime("%Y-%m-%d %H:%M:%S"),
    }
    items.append(entry)
    save_node_lib(items)
    return True, entry


def node_remove(index):
    items = load_node_lib()
    if index < 1 or index > len(items):
        return None
    gone = items.pop(index - 1)
    save_node_lib(items)
    return gone


def _free_port():
    s = socket.socket()
    s.bind(("127.0.0.1", 0))
    p = s.getsockname()[1]
    s.close()
    return p


def speedtest_node_lib(timeout_ms=4000, keyword=""):
    """用 sing-box + clash_api 并发测速节点库（每次 120 个节点同进程并发），写回 delayMs/status/testedAt。"""
    items = load_node_lib()
    if not items:
        print("节点库是空的。")
        return 0
    kind, exe = ensure_core(quiet=True)
    if kind != "sing-box":
        print("ERROR: 并发批量测速需要 sing-box 内核", file=sys.stderr)
        return 1

    kw = (keyword or "").strip().lower()
    now = time.strftime("%m-%d %H:%M")
    candidates = []
    unsupported = 0
    for idx, it in enumerate(items):
        lbl = (it.get("label") or it.get("name") or "").lower()
        lk = it.get("link") or ""
        if kw and kw not in lbl and kw not in lk.lower():
            continue
        if "type=xhttp" in lk.lower() or "xhttp" in (it.get("type") or "").lower():
            it["delayMs"] = -1
            it["status"] = "xhttp暂不支持"
            it["testedAt"] = now
            unsupported += 1
            continue
        try:
            ob = build_outbound(lk)
            candidates.append((idx, ob))
        except Exception:
            it["delayMs"] = -1
            it["status"] = "解析失败"
            it["testedAt"] = now
            unsupported += 1

    alive_cnt = 0
    dead_cnt = 0
    wd = tempfile.mkdtemp(prefix="kz_st_")
    try:
        for b_start in range(0, len(candidates), 120):
            batch = candidates[b_start:b_start + 120]
            valid_batch = []
            obs = []
            for item_idx, ob in batch:
                c = dict(ob)
                tag = "n-%d" % item_idx
                c["tag"] = tag
                valid_batch.append((item_idx, tag, c))
                obs.append(c)

            inb_port = _free_port()
            api_port = _free_port()
            cfg = {
                "log": {"level": "error"},
                "inbounds": [{"type": "socks", "tag": "socks-in",
                              "listen": "127.0.0.1", "listen_port": inb_port}],
                "outbounds": obs + [{"type": "direct", "tag": "direct"}],
                "experimental": {"clash_api": {"external_controller": "127.0.0.1:%d" % api_port}},
            }
            cfg_path = os.path.join(wd, "st.json")
            with open(cfg_path, "w", encoding="utf-8") as f:
                json.dump(cfg, f)
            ok_chk, _ = _singbox_check_cfg(exe, cfg_path)
            if not ok_chk:
                # 退回逐个过滤坏配置
                clean = []
                for item_idx, tag, c in valid_batch:
                    probe_p = os.path.join(wd, "one.json")
                    with open(probe_p, "w", encoding="utf-8") as f:
                        json.dump({"log": {"level": "error"}, "outbounds": [c]}, f)
                    ok1, _ = _singbox_check_cfg(exe, probe_p)
                    if ok1:
                        clean.append((item_idx, tag, c))
                    else:
                        items[item_idx]["delayMs"] = -1
                        items[item_idx]["status"] = "协议不支持"
                        items[item_idx]["testedAt"] = now
                        unsupported += 1
                valid_batch = clean
                if not valid_batch:
                    continue
                cfg["outbounds"] = [c for _, _, c in valid_batch] + [{"type": "direct", "tag": "direct"}]
                with open(cfg_path, "w", encoding="utf-8") as f:
                    json.dump(cfg, f)

            proc = subprocess.Popen([exe, "run", "-c", cfg_path],
                                    stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                                    creationflags=NO_WINDOW)
            try:
                ready = False
                for _ in range(30):
                    if proc.poll() is not None:
                        break
                    try:
                        _clash_get(api_port, "/proxies", timeout=1.0)
                        ready = True
                        break
                    except Exception:
                        time.sleep(0.15)
                if not ready:
                    for item_idx, _, _ in valid_batch:
                        items[item_idx]["delayMs"] = 0
                        items[item_idx]["status"] = "超时"
                        items[item_idx]["testedAt"] = now
                        dead_cnt += 1
                    continue

                def probe_tag(entry):
                    item_idx, tag, _ = entry
                    q_url = urllib.parse.quote("https://www.gstatic.com/generate_204", safe="")
                    try:
                        res = _clash_get(api_port, "/proxies/%s/delay?url=%s&timeout=%d"
                                         % (urllib.parse.quote(tag, safe=""), q_url, timeout_ms),
                                         timeout=(timeout_ms / 1000.0) + 2.0)
                        d = int((res or {}).get("delay") or 0)
                        return item_idx, d
                    except Exception:
                        return item_idx, 0

                with concurrent.futures.ThreadPoolExecutor(max_workers=24) as ex:
                    for item_idx, ms in ex.map(probe_tag, valid_batch):
                        items[item_idx]["delayMs"] = ms
                        items[item_idx]["testedAt"] = now
                        if ms > 0:
                            items[item_idx]["status"] = "可用"
                            alive_cnt += 1
                        else:
                            items[item_idx]["status"] = "超时"
                            dead_cnt += 1
            finally:
                try:
                    proc.terminate()
                    proc.wait(timeout=2)
                except Exception:
                    try:
                        proc.kill()
                    except Exception:
                        pass
    finally:
        shutil.rmtree(wd, ignore_errors=True)

    # 可用节点按延迟从低到高排前面，未测放中间，失效/不支持放最后
    def sort_key(it):
        d = it.get("delayMs")
        if isinstance(d, int) and d > 0:
            return (0, d)
        if d is None:
            return (1, 0)
        if d == 0:
            return (2, 0)
        return (3, 0)

    items.sort(key=sort_key)
    save_node_lib(items)
    print("测速完成：可用 %d 个，超时失效 %d 个，暂不支持 %d 个（已按延迟排序）"
          % (alive_cnt, dead_cnt, unsupported))
    return 0


def purge_dead_nodes():
    """清理已测速确认为超时/不支持的节点，保留可用节点与未测节点。"""
    items = load_node_lib()
    before = len(items)
    kept = []
    for it in items:
        d = it.get("delayMs")
        st = it.get("status") or ""
        if (isinstance(d, int) and d <= 0) or st in ("超时", "xhttp暂不支持", "解析失败", "协议不支持"):
            continue
        kept.append(it)
    removed = before - len(kept)
    if removed:
        save_node_lib(kept)
    print("已清理 %d 个失效/不支持节点，节点库剩余 %d 个" % (removed, len(kept)))
    return 0


def resolve_node_spec(spec):
    """把管理器传来的文本变成真正的节点链接。

    - 空 -> 空
    - 以协议开头 -> 原样
    - 含 | 的池 -> 逐段解析后重新拼
    - 否则当成节点库里的名字（label 或 name）去匹配
    """
    spec = (spec or "").strip()
    if not spec:
        return ""
    if "://" in spec:
        parts = split_nodes(spec)
        resolved = []
        for p_ in parts:
            low_p = p_.lower()
            if low_p.startswith(("http://", "https://")):
                try:
                    entries, _ = fetch_subscription_entries(p_)
                    if entries:
                        node_add_many(entries, p_)
                        resolved.extend(lk for lk, _ in entries)
                except Exception:
                    pass
            elif "://" not in p_:
                resolved.append(resolve_node_spec(p_))
            else:
                resolved.append(p_)
        return "|".join([r for r in resolved if r])
    items = load_node_lib()
    low = spec.lower()
    for it in items:
        if it.get("label", "").lower() == low or it.get("name", "").lower() == low:
            return it["link"]
    for it in items:
        if low in it.get("label", "").lower():
            return it["link"]
    return spec


def split_nodes(spec):
    """节点池：支持 | 或换行分隔，例如 "vless://...|hy2://..."。"""
    parts = re.split(r"[|\r\n]+", spec or "")
    return [p.strip() for p in parts if p.strip()]


def active_node_path(workdir):
    return os.path.join(workdir, "proxy-active.txt")


def pool_meta_path(workdir):
    return os.path.join(workdir, "proxy-pool.json")


def _clash_get(clash_port, path, timeout=2.5):
    if not clash_port:
        return None
    url = "http://127.0.0.1:%d%s" % (clash_port, path)
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    with opener.open(urllib.request.Request(url), timeout=timeout) as r:
        return json.loads(r.read().decode("utf-8", errors="replace"))


def _singbox_check_cfg(exe, cfg_path):
    res = subprocess.run([exe, "check", "-c", cfg_path],
                         capture_output=True, text=True, encoding="utf-8",
                         errors="replace", creationflags=NO_WINDOW)
    return res.returncode == 0, (res.stderr or res.stdout or "").strip()


def _wait_socks_listen(proc, port, kind, log_path):
    for _ in range(60):
        if proc.poll() is not None:
            tail = ""
            try:
                tail = open(log_path, encoding="utf-8", errors="replace").read()[-400:]
            except Exception:
                pass
            raise RuntimeError("%s 启动失败：%s" % (kind, tail))
        s = socket.socket()
        s.settimeout(0.3)
        try:
            s.connect(("127.0.0.1", port))
            s.close()
            time.sleep(0.06)
            if proc.poll() is not None:
                tail = ""
                try:
                    tail = open(log_path, encoding="utf-8", errors="replace").read()[-400:]
                except Exception:
                    pass
                raise RuntimeError("%s 启动失败（端口 %d 可能被占用）：%s" % (kind, port, tail))
            return
        except RuntimeError:
            raise
        except Exception:
            time.sleep(0.2)
        finally:
            try:
                s.close()
            except Exception:
                pass
    raise RuntimeError("%s 端口未就绪，日志：%s" % (kind, log_path))


def _start_core_cfg(workdir, kind, exe, obs_or_ob, port, clash_port=0, quiet=False):
    os.makedirs(workdir, exist_ok=True)
    stop(workdir, quiet=True)
    if _tcp_listening("127.0.0.1", port):
        raise RuntimeError("本地端口 %d 已被其他代理占用" % port)
    if kind == "sing-box":
        cfg = write_singbox(workdir, obs_or_ob, port, clash_port=clash_port)
        cmd = [exe, "run", "-c", cfg]
    elif kind == "mihomo":
        cfg = write_mihomo(workdir, obs_or_ob, port)
        cmd = [exe, "-f", cfg, "-d", workdir]
    else:
        cfg = write_xray(workdir, obs_or_ob, port)
        cmd = [exe, "run", "-c", cfg]

    log_path = os.path.join(workdir, "proxy.log")
    with open(log_path, "w", encoding="utf-8") as logf:
        proc = subprocess.Popen(cmd, stdout=logf, stderr=subprocess.STDOUT,
                                cwd=workdir, creationflags=NO_WINDOW)
    with open(os.path.join(workdir, "proxy.pid"), "w") as f:
        f.write(str(proc.pid))
    _wait_socks_listen(proc, port, kind, log_path)
    return proc


def _start_one(workdir, node, port, quiet=False):
    kind, exe = ensure_core(quiet=True)
    ob = build_outbound(node)
    _start_core_cfg(workdir, kind, exe, ob, port, quiet=quiet)
    if not quiet:
        print("OK %d %s %s" % (port, kind, ob.get("type")))
    return kind, ob


def start(workdir, node, port, quiet=False):
    """节点池：单节点直连；多节点自动启用 urltest / leastPing 运行时故障转移。"""
    node = resolve_node_spec(node)
    nodes = _sort_by_health(split_nodes(node))
    if not nodes:
        raise RuntimeError("没有提供节点链接")
    if len(nodes) == 1:
        kind, ob = _start_one(workdir, nodes[0], port, quiet)
        _record_result(nodes[0], True)
        with open(active_node_path(workdir), "w", encoding="utf-8") as f:
            f.write("1\t%s\t%s\n" % (ob.get("type"), nodes[0]))
        try:
            with open(pool_meta_path(workdir), "w", encoding="utf-8") as f:
                json.dump({"port": port, "clash_port": 0, "core": kind,
                           "mode": "single",
                           "nodes": [{"tag": "proxy", "type": ob.get("type"),
                                      "server": ob.get("server"),
                                      "port": ob.get("server_port"),
                                      "link": nodes[0]}]}, f, ensure_ascii=False, indent=2)
        except Exception:
            pass
        return port

    kind, exe = ensure_core(quiet=True)
    errors = []
    valid_entries = []
    for idx, n in enumerate(nodes, 1):
        try:
            ob = build_outbound(n)
            if kind == "sing-box":
                probe_cfg = write_singbox(workdir, ob, port)
                ok_chk, err_chk = _singbox_check_cfg(exe, probe_cfg)
                if not ok_chk:
                    raise ValueError(err_chk or "sing-box check failed")
            valid_entries.append((n, ob))
        except Exception as e:  # noqa: BLE001
            errors.append("节点 %d/%d: %s" % (idx, len(nodes), str(e)[:200]))
            _record_result(n, False)

    if not valid_entries:
        raise RuntimeError("节点池里 %d 个节点全部不可用：\n%s"
                           % (len(nodes), "\n".join(errors)))

    if len(valid_entries) == 1:
        n, ob = valid_entries[0]
        _start_core_cfg(workdir, kind, exe, ob, port, quiet=True)
        ok, why = _socks_probe(port)
        if not ok:
            stop(workdir, quiet=True)
            _record_result(n, False)
            errors.append("唯一有效节点出网失败: %s" % why)
            raise RuntimeError("\n".join(errors))
        _record_result(n, True)
        with open(active_node_path(workdir), "w", encoding="utf-8") as f:
            f.write("1\t%s\t%s\n" % (ob.get("type"), n))
        if not quiet:
            print("OK %d %s %s (pool 1/%d)" % (port, kind, ob.get("type"), len(nodes)))
        return port

    clash_port = (port + 1000) if kind == "sing-box" else 0
    obs = [ob for _, ob in valid_entries]
    _start_core_cfg(workdir, kind, exe, obs, port, clash_port=clash_port, quiet=True)

    probe_ok = False
    last_why = ""
    for attempt in range(3):
        if clash_port and attempt == 1:
            try:
                from urllib.parse import quote
                test_url = quote(os.environ.get("KZ_URLTEST_URL") or "https://www.gstatic.com/generate_204", safe="")
                _clash_get(clash_port,
                           "/group/auto/delay?url=%s&timeout=2500" % test_url,
                           timeout=3.5)
            except Exception:
                pass
        ok, why = _socks_probe(port)
        if ok:
            probe_ok = True
            break
        last_why = why
        time.sleep(0.4)

    active_tag = "auto"
    if clash_port:
        try:
            info = _clash_get(clash_port, "/proxies/auto", timeout=1.5)
            if isinstance(info, dict) and info.get("now"):
                active_tag = info["now"]
        except Exception:
            pass

    meta_nodes = []
    for idx, (n, ob) in enumerate(valid_entries, 1):
        meta_nodes.append({
            "tag": "node-%d" % idx,
            "type": ob.get("type"),
            "server": ob.get("server"),
            "port": ob.get("server_port"),
            "link": n,
        })
    try:
        with open(pool_meta_path(workdir), "w", encoding="utf-8") as f:
            json.dump({"port": port, "clash_port": clash_port, "core": kind,
                       "mode": "urltest", "active_tag": active_tag,
                       "nodes": meta_nodes}, f, ensure_ascii=False, indent=2)
    except Exception:
        pass

    if probe_ok:
        for n, _ in valid_entries:
            _record_result(n, True)
        with open(active_node_path(workdir), "w", encoding="utf-8") as f:
            f.write("%s\t%s\t%s\n" % (active_tag, kind, "|".join(n for n, _ in valid_entries)))
        if not quiet:
            print("OK %d %s urltest (%d/%d nodes, active=%s)"
                  % (port, kind, len(valid_entries), len(nodes), active_tag))
        return port

    stop(workdir, quiet=True)
    alive_entries = []
    for idx, (n, ob) in enumerate(valid_entries, 1):
        try:
            _start_core_cfg(workdir, kind, exe, ob, port, quiet=True)
            ok, why = _socks_probe(port)
        except Exception as e:  # noqa: BLE001
            ok, why = False, str(e)[:200]
        stop(workdir, quiet=True)
        if ok:
            alive_entries.append((n, ob))
            _record_result(n, True)
        else:
            errors.append("节点 %d/%d: %s" % (idx, len(valid_entries), why))
            _record_result(n, False)

    if not alive_entries:
        raise RuntimeError("节点池里 %d 个节点全部失败：\n%s"
                           % (len(nodes), "\n".join(errors)))

    if len(alive_entries) == 1:
        n, ob = alive_entries[0]
        _start_core_cfg(workdir, kind, exe, ob, port, quiet=True)
        with open(active_node_path(workdir), "w", encoding="utf-8") as f:
            f.write("1\t%s\t%s\n" % (ob.get("type"), n))
        if not quiet:
            print("OK %d %s %s (可用 1/%d)" % (port, kind, ob.get("type"), len(nodes)))
        return port

    _start_core_cfg(workdir, kind, exe, [ob for _, ob in alive_entries],
                    port, clash_port=clash_port, quiet=True)
    with open(active_node_path(workdir), "w", encoding="utf-8") as f:
        f.write("auto\t%s\t%s\n" % (kind, "|".join(n for n, _ in alive_entries)))
    if not quiet:
        print("OK %d %s urltest (%d/%d alive)"
              % (port, kind, len(alive_entries), len(nodes)))
    return port


def _is_valid_ip(val):
    import ipaddress
    try:
        ipaddress.ip_address((val or "").strip())
        return True
    except Exception:
        return False


def _curl_text(url, timeout=7, proxy_url=None, ua="Mozilla/5.0 (Windows NT 10.0; Win64; x64) Chrome/131.0.0.0 Safari/537.36", connect_timeout=4):
    curl_exe = shutil.which("curl.exe") or shutil.which("curl")
    if curl_exe:
        cmd = [
            curl_exe, "-fsSL", "--compressed",
            "--connect-timeout", str(int(connect_timeout)),
            "--max-time", str(int(timeout)),
            "-A", ua,
        ]
        if proxy_url:
            eff = "socks5h://" + proxy_url[9:] if proxy_url.lower().startswith("socks5://") else proxy_url
            cmd += ["--proxy", eff]
        else:
            cmd += ["--noproxy", "*"]
        cmd.append(url)
        res = subprocess.run(cmd, capture_output=True, creationflags=NO_WINDOW)
        if res.returncode == 0 and res.stdout:
            return res.stdout.decode("utf-8", "replace")
        err = (res.stderr or b"").decode("utf-8", "replace").strip()
        raise RuntimeError(err or ("curl rc=%d" % res.returncode))
    return _http_get(url, timeout, proxy_url=proxy_url, connect_timeout=connect_timeout).decode("utf-8", "replace")


def _curl_json(url, timeout=7, try_local_proxy=True):
    try:
        txt = _curl_text(url, timeout=timeout, proxy_url=None, ua="KZManager/1.0", connect_timeout=4)
        return json.loads(txt)
    except Exception:
        if not try_local_proxy:
            return None
        # 若直连被限流/超时，再尝试可用本地代理
        for _, purl in _discover_local_proxies()[:1]:
            try:
                txt = _curl_text(url, timeout=timeout, proxy_url=purl, ua="KZManager/1.0", connect_timeout=4)
                return json.loads(txt)
            except Exception:
                continue
    return None


def _alloc_free_ports(count):
    """一次申请 count 个互不冲突的空闲本地端口（全程保持占用直到全部申请完毕）。"""
    socks = []
    ports = []
    try:
        for _ in range(count):
            s = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
            s.bind(("127.0.0.1", 0))
            ports.append(s.getsockname()[1])
            socks.append(s)
        return ports
    finally:
        for s in socks:
            try:
                s.close()
            except Exception:
                pass


def _probe_socks_exit_info(px, timeout=6):
    """并发通过指定 SOCKS5 通道探测出口 IP、ping0.cc/geo 与 IPPure 信息。"""
    t0 = time.time()
    info = {
        "exit_ip": "",
        "exit_ipv4": "",
        "proxy_connected": False,
        "proxy_err": "",
        "latency_ms": 0,
        "ping0_geo_ok": False,
        "ping0_loc": "",
        "ping0_asn": "",
        "ping0_org": "",
        "ippure_ok": False,
        "ippure_fraud": -1,
        "ippure_res": False,
        "ippure_broad": False,
    }

    def _q_ping0():
        return _curl_text("https://ping0.cc/geo", timeout=timeout, proxy_url=px, connect_timeout=4)

    def _q_ipv4():
        return _curl_text("https://api.ipify.org", timeout=timeout, proxy_url=px, connect_timeout=4)

    def _q_ippure():
        return _curl_text("https://my.ippure.com/v1/info", timeout=timeout, proxy_url=px, connect_timeout=4)

    with concurrent.futures.ThreadPoolExecutor(max_workers=3) as ex:
        f_p0 = ex.submit(_q_ping0)
        f_v4 = ex.submit(_q_ipv4)
        f_ip_pure = ex.submit(_q_ippure)
        try:
            p0_txt = (f_p0.result() or "").strip()
            if p0_txt and "<html" not in p0_txt.lower():
                lines = [x.strip() for x in p0_txt.splitlines() if x.strip()]
                if lines and _is_valid_ip(lines[0]):
                    info["ping0_geo_ok"] = True
                    info["exit_ip"] = lines[0]
                    info["ping0_loc"] = lines[1] if len(lines) > 1 else ""
                    info["ping0_asn"] = lines[2] if len(lines) > 2 else ""
                    info["ping0_org"] = lines[3] if len(lines) > 3 else ""
                    info["proxy_connected"] = True
                    info["latency_ms"] = int((time.time() - t0) * 1000)
        except Exception as e:  # noqa: BLE001
            info["proxy_err"] = str(e)
        try:
            v4 = (f_v4.result() or "").strip()
            if _is_valid_ip(v4):
                info["exit_ipv4"] = v4
                if not info["exit_ip"]:
                    info["exit_ip"] = v4
                if not info["proxy_connected"]:
                    info["proxy_connected"] = True
                    info["latency_ms"] = int((time.time() - t0) * 1000)
        except Exception as e2:  # noqa: BLE001
            if not info["proxy_err"]:
                info["proxy_err"] = str(e2)
        try:
            ip_pure_raw = json.loads((f_ip_pure.result() or "").strip() or "{}")
            if isinstance(ip_pure_raw, dict) and _is_valid_ip(ip_pure_raw.get("ip")):
                info["ippure_ok"] = True
                if isinstance(ip_pure_raw.get("fraudScore"), (int, float)):
                    info["ippure_fraud"] = int(ip_pure_raw["fraudScore"])
                info["ippure_res"] = bool(ip_pure_raw.get("isResidential"))
                info["ippure_broad"] = bool(ip_pure_raw.get("isBroadcast"))
                if not info["exit_ip"]:
                    info["exit_ip"] = (ip_pure_raw.get("ip") or "").strip()
                if not info["proxy_connected"]:
                    info["proxy_connected"] = True
                    info["latency_ms"] = int((time.time() - t0) * 1000)
        except Exception:
            pass
    return info


def _query_ip_intel(exit_ip):
    """并发查询 6 个免验证 IP 情报与纯净度接口。"""
    q = urllib.parse.quote(exit_ip)
    urls = {
        "ipquery": ("https://api.ipquery.io/" + q, 6),
        "proxycheck": ("https://proxycheck.io/v2/%s?vpn=3&asn=1&risk=2&seen=1&days=7" % q, 6),
        "ip_api": ("http://ip-api.com/json/%s?fields=status,country,countryCode,regionName,city,zip,isp,org,as,asname,reverse,mobile,proxy,hosting,query&lang=zh-CN" % q, 6),
        "ip_guide": ("https://ip.guide/" + q, 6),
        "ipwho": ("https://ipwho.is/" + q, 6),
        "ipx": ("https://ipx.al/api/report/" + q, 9),
    }
    raw = {}
    with concurrent.futures.ThreadPoolExecutor(max_workers=6) as ex:
        futs = {k: ex.submit(_curl_json, u, to_s, False) for k, (u, to_s) in urls.items()}
        for k, f in futs.items():
            try:
                raw[k] = f.result()
            except Exception:
                raw[k] = None
    return raw


def _build_ip_purity_report(exit_ip, probe, raw, node_type="", server="", server_port=0):
    proxy_connected = probe["proxy_connected"]
    proxy_err = probe["proxy_err"]
    latency_ms = probe["latency_ms"]
    exit_ipv4 = probe["exit_ipv4"]
    ping0_geo_ok = probe["ping0_geo_ok"]
    ping0_loc = probe["ping0_loc"]
    ping0_asn = probe["ping0_asn"]
    ping0_org = probe["ping0_org"]
    ippure_ok = probe["ippure_ok"]
    ippure_fraud = probe["ippure_fraud"]
    ippure_res = probe["ippure_res"]
    ippure_broad = probe["ippure_broad"]

    ip_source = "代理实测真实出口" if proxy_connected else "节点服务器接入 IP（代理未连通）"
    sources_used = []
    if ping0_geo_ok:
        sources_used.append("ping0.cc/geo")
    if ippure_ok:
        sources_used.append("IPPure")
    for k, label in (
        ("ipx", "ipx.al"),
        ("ipquery", "ipquery.io"),
        ("proxycheck", "proxycheck.io"),
        ("ip_api", "ip-api.com"),
        ("ip_guide", "ip.guide"),
        ("ipwho", "ipwho.is"),
    ):
        if isinstance(raw.get(k), dict):
            sources_used.append(label)

    ix = raw.get("ipx") if isinstance(raw.get("ipx"), dict) and isinstance(raw["ipx"].get("health"), dict) else {}
    ix_health = ix.get("health") if isinstance(ix.get("health"), dict) else {}
    ix_native = ix.get("native") if isinstance(ix.get("native"), dict) else {}
    ix_type = ix.get("type") if isinstance(ix.get("type"), dict) else {}
    ix_net = ix.get("network") if isinstance(ix.get("network"), dict) else {}
    ix_dnsbl = ix.get("dnsbl") if isinstance(ix.get("dnsbl"), dict) else {}
    ix_exp = ix.get("exposure") if isinstance(ix.get("exposure"), dict) else {}
    ix_rdap = ix.get("rdap") if isinstance(ix.get("rdap"), dict) else {}

    ipx_ok = bool(ix_health)
    ipx_score = int(ix_health["score"]) if isinstance(ix_health.get("score"), (int, float)) else -1
    ipx_grade = (ix_health.get("grade") or "").strip()
    ipx_type = (ix_health.get("ipType") or ix_type.get("verdict") or "").strip()
    ipx_native_raw = (ix_native.get("verdict") or "").strip().lower()
    ipx_native = "原生 IP" if ipx_native_raw == "native" else ("广播 IP" if ipx_native_raw == "broadcast" else "")
    ipx_pseudo_resi = bool(ix_type.get("pseudoResi"))
    ipx_human_pct = float(ix_net["humanPct"]) if isinstance(ix_net.get("humanPct"), (int, float)) else -1.0
    ix_bl_list = ix_dnsbl.get("list") if isinstance(ix_dnsbl.get("list"), list) else []
    ipx_dnsbl_total = len(ix_bl_list)
    ipx_dnsbl_hits = sum(1 for item in ix_bl_list if isinstance(item, dict) and (item.get("status") or "").lower() not in ("clean", ""))
    ix_ports_list = ix_exp.get("ports") if isinstance(ix_exp.get("ports"), list) else []
    ipx_open_ports = ", ".join(str(p) for p in ix_ports_list)
    ipx_vulns = int(ix_exp["vulns"]) if isinstance(ix_exp.get("vulns"), (int, float)) else 0
    ix_items = ix_health.get("items") if isinstance(ix_health.get("items"), list) else []
    ipx_summary = " · ".join(
        str(it.get("label") or "").strip()
        for it in ix_items[:6]
        if isinstance(it, dict) and it.get("label")
    )

    iq = raw.get("ipquery") if isinstance(raw.get("ipquery"), dict) else {}
    iq_isp = iq.get("isp") if isinstance(iq.get("isp"), dict) else {}
    iq_loc = iq.get("location") if isinstance(iq.get("location"), dict) else {}
    iq_risk = iq.get("risk") if isinstance(iq.get("risk"), dict) else {}

    pc_root = raw.get("proxycheck") if isinstance(raw.get("proxycheck"), dict) else {}
    pc = pc_root.get(exit_ip) if isinstance(pc_root.get(exit_ip), dict) else {}
    pc_cur = pc.get("currency") if isinstance(pc.get("currency"), dict) else {}
    pc_dev = pc.get("devices") if isinstance(pc.get("devices"), dict) else {}
    pc_atk = pc.get("attack history") if isinstance(pc.get("attack history"), dict) else {}

    ia = raw.get("ip_api") if isinstance(raw.get("ip_api"), dict) and raw["ip_api"].get("status") == "success" else {}
    ig = raw.get("ip_guide") if isinstance(raw.get("ip_guide"), dict) else {}
    ig_net = ig.get("network") if isinstance(ig.get("network"), dict) else {}
    ig_as = ig_net.get("autonomous_system") if isinstance(ig_net.get("autonomous_system"), dict) else {}
    ig_loc = ig.get("location") if isinstance(ig.get("location"), dict) else {}

    iw = raw.get("ipwho") if isinstance(raw.get("ipwho"), dict) and raw["ipwho"].get("success") else {}
    iw_conn = iw.get("connection") if isinstance(iw.get("connection"), dict) else {}
    iw_tz = iw.get("timezone") if isinstance(iw.get("timezone"), dict) else {}

    country_code = (
        ia.get("countryCode")
        or pc.get("isocode")
        or iq_loc.get("country_code")
        or iw.get("country_code")
        or ""
    ).strip().upper()
    country_zh = (ia.get("country") or "").strip()
    country_en = (pc.get("country") or iq_loc.get("country") or iw.get("country") or ig_loc.get("country") or "").strip()
    region_zh = (ia.get("regionName") or "").strip()
    region_en = (pc.get("region") or iq_loc.get("state") or iw.get("region") or "").strip()
    city_zh = (ia.get("city") or "").strip()
    city_en = (pc.get("city") or iq_loc.get("city") or iw.get("city") or ig_loc.get("city") or "").strip()
    postal = (pc.get("postcode") or iw.get("postal") or ia.get("zip") or iq_loc.get("zipcode") or "").strip()
    timezone = (pc.get("timezone") or iq_loc.get("timezone") or iw_tz.get("id") or ig_loc.get("timezone") or "").strip()
    utc_offset = (iw_tz.get("utc") or "").strip()
    lat = iq_loc.get("latitude") or pc.get("latitude") or iw.get("latitude") or ig_loc.get("latitude")
    lon = iq_loc.get("longitude") or pc.get("longitude") or iw.get("longitude") or ig_loc.get("longitude")
    latlon = ("%.4f, %.4f" % (float(lat), float(lon))) if (lat is not None and lon is not None) else ""
    currency = ("%s (%s)" % (pc_cur.get("code"), pc_cur.get("name"))).strip() if pc_cur.get("code") else ""

    asn_raw = (
        pc.get("asn")
        or iq_isp.get("asn")
        or (str(ig_as.get("asn")) if ig_as.get("asn") else "")
        or (str(iw_conn.get("asn")) if iw_conn.get("asn") else "")
        or ping0_asn
        or ""
    ).strip()
    if asn_raw and not asn_raw.upper().startswith("AS") and asn_raw.isdigit():
        asn_raw = "AS" + asn_raw
    asn_name = (ig_as.get("name") or ix.get("org") or ia.get("as") or "").strip()
    asn_country = (ig_as.get("country") or ix_native.get("regCountry") or "").strip().upper()
    asn_rir = (ig_as.get("rir") or ix_native.get("rir") or "").strip().upper()
    isp = (ia.get("isp") or iq_isp.get("isp") or pc.get("provider") or iw_conn.get("isp") or "").strip()
    org = (ia.get("org") or pc.get("organisation") or iq_isp.get("org") or ig_as.get("organization") or ping0_org or "").strip()
    cidr = (pc.get("range") or ig_net.get("cidr") or ix_rdap.get("cidr") or "").strip()
    domain = (iw_conn.get("domain") or "").strip()
    reverse_dns = (ia.get("reverse") or pc.get("hostname") or "").strip()

    iq_score = int(iq_risk["risk_score"]) if isinstance(iq_risk.get("risk_score"), (int, float)) else -1
    pc_score = int(pc["risk"]) if isinstance(pc.get("risk"), (int, float)) else -1
    pc_type = (pc.get("type") or "").strip()
    shared_dev_ip = int(pc_dev["address"]) if isinstance(pc_dev.get("address"), (int, float)) else -1
    shared_dev_sub = int(pc_dev["subnet"]) if isinstance(pc_dev.get("subnet"), (int, float)) else -1
    attack_count = int(pc_atk["Total"]) if isinstance(pc_atk.get("Total"), (int, float)) else 0

    is_datacenter = bool(iq_risk.get("is_datacenter")) or bool(ia.get("hosting")) or pc_type.lower() in ("hosting", "datacenter", "vpn")
    is_proxy = bool(iq_risk.get("is_proxy")) or bool(ia.get("proxy")) or str(pc.get("proxy") or "").lower() == "yes"
    is_vpn = bool(iq_risk.get("is_vpn")) or str(pc.get("vpn") or "").lower() == "yes" or pc_type.lower() == "vpn"
    is_tor = bool(iq_risk.get("is_tor"))
    is_mobile = bool(iq_risk.get("is_mobile")) or bool(ia.get("mobile"))

    if asn_country and country_code:
        if asn_country == country_code:
            native_status = "原生 IP"
            native_detail = "ASN 注册国(%s)与落地国家一致" % country_code
        else:
            native_status = "广播 IP"
            native_detail = "ASN 注册国 %s → 实际落地 %s" % (asn_country, country_code)
    elif ipx_native:
        native_status = ipx_native
        native_detail = "ipx.al 多库判定 (%s)" % (ix_native.get("useCountry") or country_code or "-")
    else:
        native_status = "待确认"
        native_detail = "缺少 ASN 注册国家对比数据"

    if is_mobile:
        usage_type = "移动蜂窝 / 家宽 IP"
    elif pc_type.lower() == "residential" or (pc_type == "" and not is_datacenter and not is_proxy and not is_vpn):
        usage_type = "住宅宽带 IP" if (pc_type.lower() == "residential") else "常规/未知类型"
    elif is_datacenter and pc_type.lower() == "business":
        usage_type = "IDC 机房 / 商宽 (Business)"
    elif is_datacenter:
        usage_type = "IDC 机房 / 数据中心"
    elif pc_type:
        usage_type = pc_type
    else:
        usage_type = "未知"

    vendor_risk = max(
        iq_score if iq_score >= 0 else 0,
        pc_score if pc_score >= 0 else 0,
        ippure_fraud if ippure_fraud >= 0 else 0,
    )
    penalty = vendor_risk
    reasons = []
    score_bits = []
    if ipx_ok:
        score_bits.append("ipx.al=%d(%s)" % (ipx_score, ipx_grade))
    if ippure_ok and ippure_fraud >= 0:
        score_bits.append("IPPure=%d%%风险" % ippure_fraud)
    if iq_score >= 0:
        score_bits.append("ipquery=%d" % iq_score)
    if pc_score >= 0:
        score_bits.append("proxycheck=%d" % pc_score)
    if score_bits:
        reasons.append(" · ".join(score_bits))
    if is_tor:
        penalty += 40
        reasons.append("Tor 出口")
    if is_proxy:
        penalty += 20
        reasons.append("被标记为 Proxy 代理")
    if is_vpn:
        penalty += 18
        reasons.append("被标记为 VPN")
    if is_datacenter:
        penalty += 15
        reasons.append("IDC 机房属性")
    elif ippure_ok and not ippure_res:
        penalty += 8
        reasons.append("IPPure 标记为机房/非住宅")
    elif pc_type.lower() == "business":
        penalty += 5
        reasons.append("商宽属性(Business)")
    if ipx_pseudo_resi:
        penalty += 18
        reasons.append("ipx.al 判定疑似伪家宽")
    if ipx_dnsbl_hits > 0:
        penalty += 15
        reasons.append("DNSBL 命中 %d/%d" % (ipx_dnsbl_hits, ipx_dnsbl_total))
    if ipx_human_pct >= 0 and ipx_human_pct < 50.0:
        penalty += 15
        reasons.append("人类流量偏低 %.1f%%" % ipx_human_pct)
    elif ipx_human_pct >= 0:
        reasons.append("人类流量 %.1f%%" % ipx_human_pct)
    if native_status == "广播 IP":
        penalty += 8
        reasons.append("跨国广播 IP (%s→%s)" % (asn_country, country_code))
    if shared_dev_ip > 0:
        if shared_dev_ip >= 5:
            penalty += 10
        reasons.append("同IP监测到 %d 台共享设备" % shared_dev_ip)
    if attack_count > 0:
        penalty += 15
        reasons.append("存在 %d 条历史攻击/滥用记录" % attack_count)
    purity_score = max(0, min(100, 100 - penalty))
    if ipx_score >= 0 and ipx_score < 60:
        purity_score = min(purity_score, ipx_score + 10)
    if purity_score >= 85:
        purity_grade = "极度纯净"
    elif purity_score >= 70:
        purity_grade = "纯净"
    elif purity_score >= 50:
        purity_grade = "中性"
    else:
        purity_grade = "高风险"

    loc_parts = [x for x in (country_zh or country_en, region_zh or region_en, city_zh or city_en) if x]
    loc_zh = " · ".join(dict.fromkeys(loc_parts))
    if ping0_loc and not loc_zh:
        loc_zh = ping0_loc

    return {
        "ip": exit_ip,
        "ipv4": exit_ipv4 if (exit_ipv4 and exit_ipv4 != exit_ip) else "",
        "ipVersion": "IPv6" if ":" in exit_ip else "IPv4",
        "proxyConnected": proxy_connected,
        "ipSource": ip_source,
        "proxyError": proxy_err,
        "latencyMs": latency_ms,
        "nodeType": node_type,
        "server": server,
        "serverPort": server_port,
        "country": country_en or country_zh,
        "countryCode": country_code,
        "locationZh": loc_zh,
        "region": region_en or region_zh,
        "city": city_en or city_zh,
        "postal": postal,
        "timezone": timezone,
        "utcOffset": utc_offset,
        "latLon": latlon,
        "currency": currency,
        "cidr": cidr,
        "asn": asn_raw,
        "asnName": asn_name,
        "asnCountry": asn_country,
        "asnRir": asn_rir,
        "isp": isp,
        "org": org,
        "domain": domain,
        "reverseDns": reverse_dns,
        "ping0GeoOk": ping0_geo_ok,
        "ping0Location": ping0_loc,
        "ping0Asn": ping0_asn,
        "ping0Org": ping0_org,
        "ping0Url": "https://ping0.cc/ip/" + urllib.parse.quote(exit_ip),
        "ippureOk": ippure_ok,
        "ippureFraudScore": ippure_fraud,
        "ippureIsResidential": ippure_res,
        "ippureIsBroadcast": ippure_broad,
        "ipxOk": ipx_ok,
        "ipxScore": ipx_score,
        "ipxGrade": ipx_grade,
        "ipxType": ipx_type,
        "ipxNative": ipx_native,
        "ipxPseudoResi": ipx_pseudo_resi,
        "ipxHumanPct": ipx_human_pct,
        "ipxDnsblHits": ipx_dnsbl_hits,
        "ipxDnsblTotal": ipx_dnsbl_total,
        "ipxOpenPorts": ipx_open_ports,
        "ipxVulns": ipx_vulns,
        "ipxSummary": ipx_summary,
        "ipxUrl": "https://ipx.al/" + urllib.parse.quote(exit_ip),
        "ipqueryRisk": iq_score,
        "proxycheckRisk": pc_score,
        "proxycheckType": pc_type,
        "sharedDevicesIp": shared_dev_ip,
        "sharedDevicesSubnet": shared_dev_sub,
        "attackCount": attack_count,
        "isDatacenter": is_datacenter,
        "isProxy": is_proxy,
        "isVpn": is_vpn,
        "isTor": is_tor,
        "isMobile": is_mobile,
        "nativeStatus": native_status,
        "nativeDetail": native_detail,
        "usageType": usage_type,
        "purityScore": purity_score,
        "purityGrade": purity_grade,
        "riskSummary": " · ".join(reasons) if reasons else "未见异常风险标记",
        "sourcesUsed": sources_used,
        "checkedAt": time.strftime("%Y-%m-%d %H:%M:%S"),
    }


def _resolve_server_ip(server):
    if not server:
        return ""
    if _is_valid_ip(server):
        return server
    try:
        return socket.gethostbyname(server)
    except Exception:
        return ""


def inspect_node_ip_purity(node_spec="", ip_override=""):
    """探测单节点真实出口 IP 并聚合 ping0/IPPure/ipx.al/多源纯净度报告。"""
    server = ""
    server_port = 0
    node_type = ""
    node_link = ""
    probe = {
        "exit_ip": (ip_override or "").strip(),
        "exit_ipv4": "",
        "proxy_connected": False,
        "proxy_err": "",
        "latency_ms": 0,
        "ping0_geo_ok": False,
        "ping0_loc": "",
        "ping0_asn": "",
        "ping0_org": "",
        "ippure_ok": False,
        "ippure_fraud": -1,
        "ippure_res": False,
        "ippure_broad": False,
    }

    if node_spec:
        resolved = resolve_node_spec(node_spec)
        links = split_nodes(resolved)
        if links:
            node_link = links[0]
        if node_link:
            try:
                ob = dict(build_outbound(node_link))
                node_type = ob.get("type") or ""
                server = ob.get("server") or ""
                server_port = int(ob.get("server_port") or 0)
                if "type=xhttp" in node_link.lower():
                    probe["proxy_err"] = "xhttp 暂不支持内置测出"
                else:
                    kind, exe = ensure_core(quiet=True)
                    if kind == "sing-box":
                        wd = tempfile.mkdtemp(prefix="kz_ipchk_")
                        try:
                            ob["tag"] = "proxy"
                            port = _free_port()
                            cfg = {
                                "log": {"level": "error"},
                                "inbounds": [{"type": "socks", "tag": "socks-in",
                                              "listen": "127.0.0.1", "listen_port": port}],
                                "outbounds": [ob, {"type": "direct", "tag": "direct"}],
                                "route": {"final": "proxy"},
                            }
                            cfg_p = os.path.join(wd, "check.json")
                            with open(cfg_p, "w", encoding="utf-8") as f:
                                json.dump(cfg, f)
                            ok_chk, err_chk = _singbox_check_cfg(exe, cfg_p)
                            if not ok_chk:
                                probe["proxy_err"] = "sing-box 配置校验失败: " + (err_chk or "")[:120]
                            else:
                                proc = subprocess.Popen(
                                    [exe, "run", "-c", cfg_p],
                                    stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                                    creationflags=NO_WINDOW,
                                )
                                try:
                                    ready = False
                                    for _ in range(25):
                                        if proc.poll() is not None:
                                            break
                                        if _tcp_listening("127.0.0.1", port, timeout=0.2):
                                            ready = True
                                            break
                                        time.sleep(0.1)
                                    if ready:
                                        probe = _probe_socks_exit_info("socks5://127.0.0.1:%d" % port, timeout=6)
                                    else:
                                        probe["proxy_err"] = "临时代理核心启动超时"
                                finally:
                                    try:
                                        proc.terminate()
                                        proc.wait(timeout=3)
                                    except Exception:
                                        try:
                                            proc.kill()
                                        except Exception:
                                            pass
                        finally:
                            shutil.rmtree(wd, ignore_errors=True)
                    else:
                        probe["proxy_err"] = "需要 sing-box 内核"
            except Exception as e:  # noqa: BLE001
                probe["proxy_err"] = str(e)

    exit_ip = probe["exit_ip"] or _resolve_server_ip(server)
    if not exit_ip:
        raise RuntimeError("未能获取节点出口 IP 或接入 IP：" + (probe["proxy_err"] or "未知错误"))

    raw = _query_ip_intel(exit_ip)
    return _build_ip_purity_report(exit_ip, probe, raw, node_type=node_type, server=server, server_port=server_port)


def batch_ipcheck(links, workers=16):
    """单进程 sing-box 多端口路由 + 多线程并发批量检测，流式逐行输出 NDJSON。"""
    if not links:
        return 0
    workers = max(1, min(int(workers or 16), 48))
    kind, exe = ensure_core(quiet=True)
    if kind != "sing-box":
        print(json.dumps({"error": "批量并发检测需要 sing-box 内核"}, ensure_ascii=True), file=sys.stderr)
        return 1

    intel_lock = threading.Lock()
    intel_cache = {}
    intel_events = {}
    print_lock = threading.Lock()

    def get_intel_cached(ip_addr):
        with intel_lock:
            if ip_addr in intel_cache:
                return intel_cache[ip_addr]
            ev = intel_events.get(ip_addr)
            is_owner = ev is None
            if is_owner:
                ev = threading.Event()
                intel_events[ip_addr] = ev
        if is_owner:
            try:
                res = _query_ip_intel(ip_addr)
                with intel_lock:
                    intel_cache[ip_addr] = res
                    intel_events.pop(ip_addr, None)
                return res
            finally:
                ev.set()
        ev.wait(timeout=15)
        with intel_lock:
            return intel_cache.get(ip_addr) or {}

    def emit(obj):
        line = json.dumps(obj, ensure_ascii=True)
        with print_lock:
            print(line, flush=True)

    wd = tempfile.mkdtemp(prefix="kz_ipbatch_")
    try:
        chunk_size = 50
        for c_start in range(0, len(links), chunk_size):
            chunk = links[c_start:c_start + chunk_size]
            parsed = []
            for offset, raw_lk in enumerate(chunk):
                idx = c_start + offset
                lk = (raw_lk or "").strip()
                if not lk:
                    continue
                if "type=xhttp" in lk.lower():
                    emit({"idx": idx, "link": lk, "ok": False, "error": "xhttp 暂不支持"})
                    continue
                try:
                    ob = dict(build_outbound(lk))
                    parsed.append((idx, lk, ob))
                except Exception as e:  # noqa: BLE001
                    emit({"idx": idx, "link": lk, "ok": False, "error": str(e)})

            if not parsed:
                continue

            # 校验出站配置，剔除损坏单条，确保单进程多路由整块启动不失败
            def build_cfg(entries, ports):
                inbs, obs, rules = [], [], []
                for (i_idx, _lk, i_ob), p in zip(entries, ports):
                    c = dict(i_ob)
                    in_tag = "in-%d" % i_idx
                    out_tag = "n-%d" % i_idx
                    c["tag"] = out_tag
                    inbs.append({"type": "socks", "tag": in_tag, "listen": "127.0.0.1", "listen_port": p})
                    obs.append(c)
                    rules.append({"inbound": [in_tag], "outbound": out_tag})
                obs.append({"type": "direct", "tag": "direct"})
                return {"log": {"level": "error"}, "inbounds": inbs, "outbounds": obs,
                        "route": {"rules": rules, "final": "direct"}}

            ports = _alloc_free_ports(len(parsed))
            cfg_p = os.path.join(wd, "batch.json")
            with open(cfg_p, "w", encoding="utf-8") as f:
                json.dump(build_cfg(parsed, ports), f)

            ok_chk, _ = _singbox_check_cfg(exe, cfg_p)
            if not ok_chk:
                clean = []
                for idx, lk, ob in parsed:
                    p1 = os.path.join(wd, "one.json")
                    c = dict(ob)
                    c["tag"] = "test"
                    with open(p1, "w", encoding="utf-8") as f:
                        json.dump({"log": {"level": "error"}, "outbounds": [c]}, f)
                    ok1, err1 = _singbox_check_cfg(exe, p1)
                    if ok1:
                        clean.append((idx, lk, ob))
                    else:
                        emit({"idx": idx, "link": lk, "ok": False, "error": "配置不支持: " + (err1 or "")[:80]})
                parsed = clean
                if not parsed:
                    continue
                ports = _alloc_free_ports(len(parsed))
                with open(cfg_p, "w", encoding="utf-8") as f:
                    json.dump(build_cfg(parsed, ports), f)

            proc = subprocess.Popen(
                [exe, "run", "-c", cfg_p],
                stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                creationflags=NO_WINDOW,
            )
            try:
                ready = False
                for _ in range(30):
                    if proc.poll() is not None:
                        break
                    if all(_tcp_listening("127.0.0.1", p, timeout=0.1) for p in ports[:min(3, len(ports))]):
                        ready = True
                        break
                    time.sleep(0.1)
                # 等待剩余端口绑定就绪
                if ready:
                    time.sleep(0.15)
                if not ready:
                    for idx, lk, ob in parsed:
                        emit({"idx": idx, "link": lk, "ok": False, "error": "批量代理启动超时"})
                    continue

                def run_one(pair):
                    (idx, lk, ob), port = pair
                    node_type = ob.get("type") or ""
                    server = ob.get("server") or ""
                    server_port = int(ob.get("server_port") or 0)
                    try:
                        probe = _probe_socks_exit_info("socks5://127.0.0.1:%d" % port, timeout=6)
                        exit_ip = probe["exit_ip"] or _resolve_server_ip(server)
                        if not exit_ip:
                            emit({"idx": idx, "link": lk, "ok": False,
                                  "error": probe["proxy_err"] or "无法获取出口 IP"})
                            return
                        raw = get_intel_cached(exit_ip)
                        rep = _build_ip_purity_report(
                            exit_ip, probe, raw,
                            node_type=node_type, server=server, server_port=server_port,
                        )
                        emit({"idx": idx, "link": lk, "ok": True, "report": rep})
                    except Exception as e:  # noqa: BLE001
                        emit({"idx": idx, "link": lk, "ok": False, "error": str(e)})

                with concurrent.futures.ThreadPoolExecutor(max_workers=workers) as ex:
                    list(ex.map(run_one, zip(parsed, ports)))
            finally:
                try:
                    proc.terminate()
                    proc.wait(timeout=3)
                except Exception:
                    try:
                        proc.kill()
                    except Exception:
                        pass
    finally:
        shutil.rmtree(wd, ignore_errors=True)
    return 0


def main():
    ap = argparse.ArgumentParser()
    sub = ap.add_subparsers(dest="cmd", required=True)
    for name in ("start", "test"):
        p = sub.add_parser(name)
        p.add_argument("--node", required=True)
        p.add_argument("--port", type=int, default=10801)
        p.add_argument("--workdir", default=os.getcwd())
    p2 = sub.add_parser("stop")
    p2.add_argument("--workdir", default=os.getcwd())
    ps = sub.add_parser("status")
    ps.add_argument("--workdir", default=os.getcwd())
    p3 = sub.add_parser("check")
    p3.add_argument("--node", required=True)
    sub.add_parser("which")
    sub.add_parser("ensure-core")
    pr = sub.add_parser("resolve")
    pr.add_argument("--spec", required=True)
    pn = sub.add_parser("nodes")
    pn.add_argument("--action", required=True,
                    choices=["list", "add", "remove", "import", "pool", "speedtest", "purge-dead"])
    pn.add_argument("--link", default="")
    pn.add_argument("--name", default="")
    pn.add_argument("--index", type=int, default=0)
    pn.add_argument("--indexes", default="")
    pn.add_argument("--url", default="")
    pn.add_argument("--write", default="")
    p5 = sub.add_parser("subscribe")
    p5.add_argument("--url", required=True)
    p5.add_argument("--write", default="", help="把节点池写进这个文件的 profile.json")
    p4 = sub.add_parser("stats")
    p4.add_argument("--reset", action="store_true")
    p6 = sub.add_parser("ipcheck")
    p6.add_argument("--node", default="")
    p6.add_argument("--ip", default="")
    p6.add_argument("--json", action="store_true")
    p7 = sub.add_parser("ipcheck-batch")
    p7.add_argument("--file", required=True)
    p7.add_argument("--workers", type=int, default=16)
    a = ap.parse_args()

    try:
        if a.cmd == "check":
            nodes = split_nodes(resolve_node_spec(a.node))
            if not nodes:
                print("ERROR: 没有节点", file=sys.stderr)
                return 1
            bad = 0
            for idx, n in enumerate(nodes, 1):
                try:
                    ob = build_outbound(n)
                except Exception as e:  # noqa: BLE001
                    bad += 1
                    print("BAD  %d/%d %s" % (idx, len(nodes), str(e)[:120]))
                    continue
                print("OK   %d/%d %s %s:%s" % (idx, len(nodes),
                                               ob.get("type"), ob.get("server"),
                                               ob.get("server_port")))
            return 1 if bad else 0
        if a.cmd == "which":
            return which()
        if a.cmd == "ensure-core":
            ensure_core()
            return 0
        if a.cmd == "resolve":
            r = resolve_node_spec(a.spec)
            if not r:
                print("ERROR: 解析结果为空", file=sys.stderr)
                return 1
            if "://" not in r:
                print("ERROR: 无法解析：%s" % a.spec, file=sys.stderr)
                return 1
            print(r)
            return 0
        if a.cmd == "nodes":
            if a.action == "list":
                items = load_node_lib()
                if not items:
                    print("节点库是空的。")
                    return 0
                for i, it in enumerate(items, 1):
                    print("%2d. %s" % (i, it.get("label") or it.get("name") or it.get("link", "")))
                return 0
            if a.action == "add":
                if not a.link:
                    print("ERROR: 需要 --link", file=sys.stderr)
                    return 1
                new, entry = node_add(a.link, a.name, "manual")
                print(("已加入: " if new else "已存在: ") + entry.get("label", ""))
                return 0
            if a.action == "remove":
                gone = node_remove(a.index)
                if not gone:
                    print("ERROR: 编号超出范围", file=sys.stderr)
                    return 1
                print("已删除: " + gone.get("label", ""))
                return 0
            if a.action == "import":
                if not a.url:
                    print("ERROR: 需要 --url", file=sys.stderr)
                    return 1
                try:
                    entries, size = fetch_subscription_entries(a.url)
                    total = node_replace_all(entries, a.url)
                except Exception as e:  # noqa: BLE001
                    print("ERROR: 拉取失败：%s" % e, file=sys.stderr)
                    return 1
                print("已全量刷新节点库：本次拉取并入库 %d 个节点（已清空旧节点，均保留完整名称）"
                      % total)
                return 0
            if a.action == "pool":
                idxs = [x.strip() for x in (a.indexes or "").split(",") if x.strip()]
                items = load_node_lib()
                picked = []
                for x in idxs:
                    try:
                        i = int(x)
                    except ValueError:
                        continue
                    if 1 <= i <= len(items):
                        picked.append(items[i - 1]["link"])
                if not picked:
                    print("ERROR: 没有有效的编号", file=sys.stderr)
                    return 1
                pool = "|".join(picked)
                if a.write:
                    pj = os.path.join(a.write, "profile.json")
                    prof = {}
                    if os.path.exists(pj):
                        try:
                            with open(pj, encoding="utf-8-sig") as f:
                                prof = json.load(f)
                        except Exception:
                            prof = {}
                    prof["node"] = pool
                    with open(pj, "w", encoding="utf-8") as f:
                        json.dump(prof, f, ensure_ascii=False, indent=2)
                    print("已写入 %d 个节点的池 -> %s" % (len(picked), pj))
                else:
                    print(pool)
                return 0
            if a.action == "speedtest":
                return speedtest_node_lib(keyword=a.name or "")
            if a.action == "purge-dead":
                return purge_dead_nodes()
            return 1
        if a.cmd == "subscribe":
            try:
                entries, size = fetch_subscription_entries(a.url)
            except Exception as e:  # noqa: BLE001
                print("ERROR: 拉取订阅失败：%s" % e, file=sys.stderr)
                return 1
            nodes = [lk for lk, _ in entries]
            if not nodes:
                print("ERROR: 订阅里没有找到支持的节点"
                      "（vless/vmess/trojan/hysteria2/hy2/tuic/ss/anytls 或 Clash YAML）", file=sys.stderr)
                return 1
            print("拉取成功：%d 字节，解析出 %d 个可用节点" % (size, len(nodes)))
            for i, (n, nm) in enumerate(entries, 1):
                kind = n.split("://", 1)[0]
                print("  %2d. %-10s %s" % (i, kind, nm or n))
            total = node_replace_all(entries, a.url)
            print("已全量刷新节点库：共 %d 个节点（已清空旧节点）" % total)
            if a.write:
                pj = os.path.join(a.write, "profile.json")
                prof = {}
                if os.path.exists(pj):
                    try:
                        with open(pj, encoding="utf-8-sig") as f:
                            prof = json.load(f)
                    except Exception:
                        prof = {}
                prof["node"] = "|".join(nodes)
                with open(pj, "w", encoding="utf-8") as f:
                    json.dump(prof, f, ensure_ascii=False, indent=2)
                print("已写入节点池 -> %s（%d 个节点）" % (pj, len(nodes)))
            else:
                print("\n节点池（可直接粘进「节点/节点池」框）：")
                print("|".join(nodes))
            return 0
        if a.cmd == "ipcheck-batch":
            with open(a.file, encoding="utf-8-sig") as f:
                links = json.load(f)
            if not isinstance(links, list):
                print("ERROR: 节点列表文件必须是 JSON 数组", file=sys.stderr)
                return 1
            return batch_ipcheck([str(x) for x in links], workers=a.workers)
        if a.cmd == "ipcheck":
            rep = inspect_node_ip_purity(node_spec=a.node, ip_override=a.ip)
            if a.json:
                print(json.dumps(rep, ensure_ascii=True))
            else:
                print("出口IP: %s (%s) [%s]" % (rep["ip"], rep["ipVersion"], rep["ipSource"]))
                print("纯净度: %d/100 [%s] | %s | %s" % (
                    rep["purityScore"], rep["purityGrade"], rep["nativeStatus"], rep["usageType"]))
                print("归属地: %s (%s) | 时区: %s" % (rep["locationZh"], rep["countryCode"], rep["timezone"]))
                print("ASN/ISP: %s | %s | %s" % (rep["asn"], rep["isp"], rep["org"]))
                if rep["ping0GeoOk"]:
                    print("ping0.cc/geo: %s | %s | %s" % (rep["ping0Location"], rep["ping0Asn"], rep["ping0Org"]))
                print("风控明细: %s" % rep["riskSummary"])
            return 0
        if a.cmd == "stats":
            if a.reset:
                _save_stats({})
                print("统计已清空")
                return 0
            stats = _load_stats()
            if not stats:
                print("还没有节点使用记录。")
                return 0
            rows = []
            for k, e in stats.items():
                ok, fail = e.get("ok", 0), e.get("fail", 0)
                total = ok + fail
                rate = (100.0 * ok / total) if total else 0.0
                rows.append((rate, ok, fail, e.get("label") or k,
                             e.get("last_ok", 0)))
            rows.sort(key=lambda r: (-r[0], -r[1]))
            print("%-6s %-5s %-5s %s" % ("成功率", "成功", "失败", "节点"))
            print("-" * 70)
            for rate, ok, fail, label, last in rows:
                when = time.strftime("%m-%d %H:%M",
                                     time.localtime(last)) if last else "-"
                print("%5.1f%% %-5d %-5d %s  (上次成功 %s)"
                      % (rate, ok, fail, label, when))
            return 0
        if a.cmd == "start":
            start(a.workdir, a.node, a.port)
        elif a.cmd == "test":
            start(a.workdir, a.node, a.port, quiet=True)
            ok, why = _socks_probe(a.port)
            ap = active_node_path(a.workdir)
            act = ""
            try:
                act = open(ap, encoding="utf-8").read().strip().split("\t")[0]
            except Exception:
                pass
            if ok:
                print("代理可用: socks5://127.0.0.1:%d (节点 %s)" % (a.port, act))
            else:
                print("端口已监听但出网失败: %s" % why, file=sys.stderr)
                return 1
        elif a.cmd == "stop":
            stop(a.workdir)
        elif a.cmd == "status":
            pid_file = os.path.join(a.workdir, "proxy.pid")
            meta_file = pool_meta_path(a.workdir)
            if not os.path.exists(pid_file):
                print("STOPPED")
                return 1
            meta = {}
            if os.path.exists(meta_file):
                try:
                    meta = json.load(open(meta_file, encoding="utf-8"))
                except Exception:
                    meta = {}
            active = meta.get("active_tag", "?")
            clash_port = meta.get("clash_port", 0)
            delays = {}
            if clash_port:
                try:
                    g = _clash_get(clash_port, "/proxies/auto", timeout=1.5)
                    if isinstance(g, dict):
                        active = g.get("now") or active
                        all_info = _clash_get(clash_port, "/proxies", timeout=1.5) or {}
                        pmap = all_info.get("proxies") or {}
                        for n in meta.get("nodes", []):
                            hist = (pmap.get(n["tag"]) or {}).get("history") or []
                            if hist:
                                delays[n["tag"]] = hist[-1].get("delay", 0)
                except Exception:
                    pass
            print("RUNNING core=%s mode=%s port=%s active=%s nodes=%d" % (
                meta.get("core", "?"), meta.get("mode", "?"),
                meta.get("port", "?"), active, len(meta.get("nodes", []))))
            for n in meta.get("nodes", []):
                mark = "*" if n["tag"] == active else " "
                d = delays.get(n["tag"], "-")
                print(" %s %-8s %-10s %s:%s delay=%s" % (
                    mark, n["tag"], n.get("type"), n.get("server"), n.get("port"), d))
        return 0
    except Exception as e:
        print("ERROR: %s" % e, file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
