# -*- coding: utf-8 -*-
"""同步服务器（纯标准库，可跑在任意 Windows/Linux 机器或 VPS 上）

启动:  python sync-server.py --port 8787 --data sync-server.db
       python sync-server.py --port 8787 --data sync-server.db --host 0.0.0.0

接口:
  POST /api/register  {"user": "...", "pass": "..."}          -> {"ok": true}
  POST /api/login     {"user": "...", "pass": "..."}          -> {"token": "..."}
  GET  /api/pull?types=bookmarks,history&since=0              -> {"bookmarks": {"version": N, "data": ...}, ...}
  POST /api/push      {"bookmarks": {"version": N, "data": ...}} -> {"bookmarks": {"version": M}}
  GET  /api/whoami                                            -> {"user": "..."}

鉴权: Authorization: Bearer <token>

存储: SQLite
  users(username PK, salt, pwhash, created)
  tokens(token PK, username, created)
  blobs(username, type, version, data, updated, PRIMARY KEY(username, type))

安全说明:
  传输是明文 HTTP —— 只绑 127.0.0.1，或在前面自己加 TLS。
  passwords 类型的 data 在落盘前用数据密钥认证加密（ENC1: 格式），
  密钥存于 <data>.key（0600），与数据库分开。数据库被单独偷走不会
  泄露已保存的浏览器密码。密钥文件必须和数据库一起备份，否则旧
  passwords 数据无法解密。旧版本留下的明文 blob 仍可正常读取。
"""

import argparse
import base64
import hashlib
import hmac
import json
import os
import secrets
import sqlite3
import stat
import sys
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

DB_LOCK = threading.Lock()
DB_PATH = "sync-server.db"
TYPES = ("bookmarks", "history", "passwords", "extensions")


# ------------------------------------------------------------------ storage
def db():
    conn = sqlite3.connect(DB_PATH, timeout=30)
    conn.row_factory = sqlite3.Row
    return conn


def init_db():
    with DB_LOCK, db() as conn:
        conn.executescript("""
        CREATE TABLE IF NOT EXISTS users(
            username TEXT PRIMARY KEY,
            salt BLOB NOT NULL,
            pwhash BLOB NOT NULL,
            created INTEGER NOT NULL
        );
        CREATE TABLE IF NOT EXISTS tokens(
            token TEXT PRIMARY KEY,
            username TEXT NOT NULL,
            created INTEGER NOT NULL
        );
        CREATE TABLE IF NOT EXISTS blobs(
            username TEXT NOT NULL,
            type TEXT NOT NULL,
            version INTEGER NOT NULL,
            data TEXT NOT NULL,
            updated INTEGER NOT NULL,
            PRIMARY KEY(username, type)
        );
        """)


def hash_password(password, salt):
    return hashlib.pbkdf2_hmac("sha256", password.encode("utf-8"), salt, 200_000)


# ---------------------------------------------------------- at-rest encryption
# Passwords synced through /api/push are stored encrypted in the database.
# The key lives in a separate file next to the DB (0600), so a stolen DB or
# backup on its own does not expose saved browser passwords. This is a
# standard-library authenticated stream cipher: HMAC-SHA256 in CTR mode with
# an encrypt-then-MAC tag. The wire format is:
#   "ENC1:" + b64( nonce(16) + tag(32) + ciphertext )
DATA_KEY = None
KEY_PATH = None


def load_data_key(path):
    """Load or create the 32-byte data-encryption key next to the DB."""
    global DATA_KEY, KEY_PATH
    KEY_PATH = path + ".key"
    if os.path.exists(KEY_PATH):
        with open(KEY_PATH, "rb") as f:
            key = f.read()
        if len(key) == 32:
            DATA_KEY = key
            return
    key = secrets.token_bytes(32)
    # Write atomically and restrict to the owner (0600 on POSIX).
    tmp = KEY_PATH + ".tmp-" + secrets.token_hex(4)
    with open(tmp, "wb") as f:
        f.write(key)
    try:
        os.chmod(tmp, stat.S_IRUSR | stat.S_IWUSR)
    except OSError:
        pass
    os.replace(tmp, KEY_PATH)
    try:
        os.chmod(KEY_PATH, stat.S_IRUSR | stat.S_IWUSR)
    except OSError:
        pass
    DATA_KEY = key


def _keystream(nonce, n):
    """HMAC-SHA256(nonce || counter) keystream — standard library only."""
    key = DATA_KEY
    if key is None:
        raise RuntimeError("data key not loaded")
    out = bytearray()
    counter = 0
    while len(out) < n:
        out.extend(hmac.new(key,
                            nonce + counter.to_bytes(8, "big"),
                            hashlib.sha256).digest())
        counter += 1
    return bytes(out[:n])


def encrypt_blob(text):
    """Encrypt a JSON string for at-rest storage. Returns a tagged string."""
    if DATA_KEY is None:
        return text  # key not loaded (e.g. imported callers): keep old behaviour
    nonce = secrets.token_bytes(16)
    raw = text.encode("utf-8")
    stream = _keystream(nonce, len(raw))
    cipher = bytes(a ^ b for a, b in zip(raw, stream))
    tag = hmac.new(DATA_KEY, nonce + cipher, hashlib.sha256).digest()
    return "ENC1:" + base64.b64encode(nonce + tag + cipher).decode("ascii")


def decrypt_blob(value):
    """Decrypt a stored blob; pass through legacy plaintext values."""
    if not isinstance(value, str) or not value.startswith("ENC1:"):
        return value  # legacy plaintext, read as-is
    if DATA_KEY is None:
        return "[已加密 - 缺少数据密钥]"
    try:
        raw = base64.b64decode(value[5:])
        nonce, tag, cipher = raw[:16], raw[16:48], raw[48:]
        expect = hmac.new(DATA_KEY, nonce + cipher, hashlib.sha256).digest()
        if not hmac.compare_digest(tag, expect):
            return "[解密失败 - 数据被篡改或密钥不匹配]"
        stream = _keystream(nonce, len(cipher))
        return bytes(a ^ b for a, b in zip(cipher, stream)).decode("utf-8")
    except Exception:
        return "[解密失败 - 数据损坏]"


# ------------------------------------------------------------------ merge
def merge_json_list(a, b, key_fields):
    """按 key_fields 去重的并集，a 在前"""
    seen = set()
    out = []
    for item in list(a or []) + list(b or []):
        k = tuple(str(item.get(f, "")) for f in key_fields)
        if k in seen:
            continue
        seen.add(k)
        out.append(item)
    return out


def merge_tree(local, remote):
    """书签树并集：按 url / 文件夹名 递归合并"""
    if not isinstance(local, dict) or not isinstance(remote, dict):
        return local if local else remote

    def key_of(node):
        if node.get("type") == "url":
            return ("url", node.get("url", ""))
        return ("folder", node.get("name", ""))

    def merge_into(dst, src):
        dst_kids = dst.setdefault("children", [])
        index = {}
        for c in dst_kids:
            index.setdefault(key_of(c), []).append(c)
        for sc in src.get("children") or []:
            k = key_of(sc)
            if k in index and index[k]:
                if sc.get("type") == "folder":
                    merge_into(index[k][0], sc)
                continue
            clone = json.loads(json.dumps(sc))
            dst_kids.append(clone)
            index.setdefault(k, []).append(clone)

    out = json.loads(json.dumps(local))
    out_roots = out.setdefault("roots", {})
    for name, rroot in (remote.get("roots") or {}).items():
        if not isinstance(rroot, dict):
            continue
        droot = out_roots.get(name)
        if not isinstance(droot, dict):
            out_roots[name] = json.loads(json.dumps(rroot))
            continue
        if rroot.get("type") == "folder":
            merge_into(droot, rroot)
    return out


def merge_payload(kind, local, remote):
    if local is None:
        return remote
    if remote is None:
        return local
    if kind == "bookmarks":
        return merge_tree(local, remote)
    if kind == "history":
        urls = merge_json_list(local.get("urls"), remote.get("urls"),
                               ("url", "visit_time"))
        return {"urls": urls}
    if kind == "passwords":
        rows = merge_json_list(local.get("logins"), remote.get("logins"),
                               ("origin_url", "username_value", "signon_realm"))
        return {"logins": rows}
    return local


# ------------------------------------------------------------------ http
class Handler(BaseHTTPRequestHandler):
    server_version = "KZSync/1.0"

    def log_message(self, fmt, *args):
        sys.stderr.write("%s - %s\n" % (self.address_string(), fmt % args))

    # -- helpers
    def send_json(self, code, obj):
        body = json.dumps(obj, ensure_ascii=False).encode("utf-8")
        self.send_response(code)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def read_json(self):
        n = int(self.headers.get("Content-Length") or 0)
        if n <= 0:
            return {}
        return json.loads(self.rfile.read(n).decode("utf-8"))

    def auth_user(self):
        h = self.headers.get("Authorization") or ""
        if not h.startswith("Bearer "):
            return None
        token = h[7:].strip()
        with DB_LOCK, db() as conn:
            row = conn.execute("SELECT username FROM tokens WHERE token=?",
                               (token,)).fetchone()
        return row["username"] if row else None

    # -- routes
    def do_GET(self):
        path, _, query = self.path.partition("?")
        params = {}
        for part in query.split("&"):
            if "=" in part:
                k, v = part.split("=", 1)
                params[k] = v

        if path == "/api/ping":
            self.send_json(200, {"ok": True, "server": "kz-sync", "time": int(time.time())})
            return

        user = self.auth_user()
        if not user:
            self.send_json(401, {"error": "unauthorized"})
            return

        if path == "/api/whoami":
            self.send_json(200, {"user": user})
            return

        if path == "/api/pull":
            wanted = [t for t in (params.get("types") or "").split(",") if t in TYPES]
            out = {}
            with DB_LOCK, db() as conn:
                for t in wanted:
                    row = conn.execute(
                        "SELECT version, data FROM blobs WHERE username=? AND type=?",
                        (user, t)).fetchone()
                    if row:
                        stored = decrypt_blob(row["data"]) if t == "passwords" else row["data"]
                        out[t] = {"version": row["version"],
                                  "data": json.loads(stored)}
            self.send_json(200, out)
            return

        self.send_json(404, {"error": "not found"})

    def do_POST(self):
        path = self.path.split("?")[0]

        if path == "/api/register":
            body = self.read_json()
            user = (body.get("user") or "").strip()
            pw = body.get("pass") or ""
            if len(user) < 2 or len(pw) < 4:
                self.send_json(400, {"error": "账号至少2位、密码至少4位"})
                return
            salt = secrets.token_bytes(16)
            with DB_LOCK, db() as conn:
                if conn.execute("SELECT 1 FROM users WHERE username=?",
                                (user,)).fetchone():
                    self.send_json(409, {"error": "账号已存在"})
                    return
                conn.execute(
                    "INSERT INTO users(username, salt, pwhash, created) VALUES(?,?,?,?)",
                    (user, salt, hash_password(pw, salt), int(time.time())))
            self.send_json(200, {"ok": True})
            return

        if path == "/api/login":
            body = self.read_json()
            user = (body.get("user") or "").strip()
            pw = body.get("pass") or ""
            with DB_LOCK, db() as conn:
                row = conn.execute("SELECT salt, pwhash FROM users WHERE username=?",
                                   (user,)).fetchone()
                if not row or not hmac.compare_digest(
                        hash_password(pw, row["salt"]), row["pwhash"]):
                    self.send_json(403, {"error": "账号或密码错误"})
                    return
                token = secrets.token_urlsafe(32)
                conn.execute("INSERT INTO tokens(token, username, created) VALUES(?,?,?)",
                             (token, user, int(time.time())))
            self.send_json(200, {"token": token, "user": user})
            return

        user = self.auth_user()
        if not user:
            self.send_json(401, {"error": "unauthorized"})
            return

        if path == "/api/push":
            body = self.read_json()
            result = {}
            with DB_LOCK, db() as conn:
                for t, payload in body.items():
                    if t not in TYPES or not isinstance(payload, dict):
                        continue
                    row = conn.execute(
                        "SELECT version, data FROM blobs WHERE username=? AND type=?",
                        (user, t)).fetchone()
                    if row:
                        old = decrypt_blob(row["data"]) if t == "passwords" else row["data"]
                        merged = merge_payload(t, payload.get("data"),
                                               json.loads(old))
                        version = row["version"] + 1
                        plain = json.dumps(merged, ensure_ascii=False)
                        stored = encrypt_blob(plain) if t == "passwords" else plain
                        conn.execute(
                            "UPDATE blobs SET version=?, data=?, updated=? "
                            "WHERE username=? AND type=?",
                            (version, stored, int(time.time()), user, t))
                    else:
                        merged = payload.get("data")
                        version = 1
                        plain = json.dumps(merged, ensure_ascii=False)
                        stored = encrypt_blob(plain) if t == "passwords" else plain
                        conn.execute(
                            "INSERT INTO blobs(username, type, version, data, updated) "
                            "VALUES(?,?,?,?,?)",
                            (user, t, version, stored, int(time.time())))
                    result[t] = {"version": version, "data": merged}
            self.send_json(200, result)
            return

        self.send_json(404, {"error": "not found"})


def main():
    global DB_PATH
    ap = argparse.ArgumentParser()
    ap.add_argument("--host", default="127.0.0.1")
    ap.add_argument("--port", type=int, default=8787)
    ap.add_argument("--data", default=os.path.join(os.path.dirname(os.path.abspath(__file__)),
                                                   "sync-server.db"))
    a = ap.parse_args()
    DB_PATH = a.data
    load_data_key(DB_PATH)
    init_db()
    srv = ThreadingHTTPServer((a.host, a.port), Handler)
    print("KZ sync server on http://%s:%d  (db: %s)" % (a.host, a.port, DB_PATH))
    print("Sync data key: %s (keep this file private and backed up)" % KEY_PATH)
    try:
        srv.serve_forever()
    except KeyboardInterrupt:
        print("\nbye")


if __name__ == "__main__":
    main()
