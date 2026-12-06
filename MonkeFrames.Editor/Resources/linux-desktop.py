#!/usr/bin/env python3
# MonkeFrames Linux desktop helper.
#
# The game runs under Wine / Proton, usually inside Steam's runtime container, where there's no zenity, gdbus or
# GTK. This script only needs the Python standard library: it talks D-Bus directly to the desktop's
# xdg-desktop-portal (which shows the native GNOME / KDE / ... file picker) and to the file manager.
#
#   linux-desktop.py open <result> <title> <folder> <filters>
#   linux-desktop.py save <result> <title> <folder> <filters> <file name>
#   linux-desktop.py show <file>          (select a file in the file manager)
#   linux-desktop.py folder <folder>      (open a folder in the file manager)
#
# <filters> is "Name|*.a;*.b\nName 2|*.c". The picker's answer is written to <result>:
#   "OK\n<unix path>", "CANCEL", or "FAIL\n<reason>" (MonkeFrames then falls back to Wine's own dialog).

import os
import socket
import struct
import subprocess
import sys
import urllib.parse


class DBusError(Exception):
    pass


# ---------------------------------------------------------------- marshalling (little endian)

def _align(buf, n):
    buf.extend(b"\0" * (-len(buf) % n))


def _split_sig(sig):
    """Single complete types of a signature: "sa{sv}" -> ["s", "a{sv}"]."""
    out, i = [], 0
    while i < len(sig):
        j = _end_of_type(sig, i)
        out.append(sig[i:j])
        i = j
    return out


def _end_of_type(sig, i):
    c = sig[i]
    if c == "a":
        return _end_of_type(sig, i + 1)
    if c in "({":
        close = ")" if c == "(" else "}"
        depth, j = 0, i
        while True:
            if sig[j] == c:
                depth += 1
            elif sig[j] == close:
                depth -= 1
                if depth == 0:
                    return j + 1
            j += 1
    return i + 1


_FIXED = {"y": ("B", 1), "b": ("I", 4), "u": ("I", 4), "i": ("i", 4), "x": ("q", 8), "t": ("Q", 8), "d": ("d", 8)}


def _marshal(buf, t, v):
    c = t[0]
    if c in _FIXED:
        fmt, size = _FIXED[c]
        _align(buf, size)
        buf.extend(struct.pack("<" + fmt, int(v) if c == "b" else v))
    elif c in "so":
        data = v.encode()
        _align(buf, 4)
        buf.extend(struct.pack("<I", len(data)) + data + b"\0")
    elif c == "g":
        data = v.encode()
        buf.extend(struct.pack("<B", len(data)) + data + b"\0")
    elif c == "v":
        sig, inner = v
        _marshal(buf, "g", sig)
        _marshal(buf, sig, inner)
    elif c == "a":
        elem = t[1:]
        _align(buf, 4)
        len_at = len(buf)
        buf.extend(b"\0\0\0\0")
        _align(buf, 8 if elem[0] in "({xtd" else 1)
        start = len(buf)
        items = v.items() if elem[0] == "{" else v
        for item in items:
            _marshal(buf, elem, item)
        struct.pack_into("<I", buf, len_at, len(buf) - start)
    elif c in "({":
        _align(buf, 8)
        for sub, item in zip(_split_sig(t[1:-1]), v):
            _marshal(buf, sub, item)
    else:
        raise ValueError("can't marshal " + t)


class _Reader:
    def __init__(self, data, endian):
        self.data, self.pos, self.e = data, 0, endian

    def align(self, n):
        self.pos += -self.pos % n

    def read(self, t):
        c = t[0]
        if c in _FIXED:
            fmt, size = _FIXED[c]
            self.align(size)
            (v,) = struct.unpack_from(self.e + fmt, self.data, self.pos)
            self.pos += size
            return bool(v) if c == "b" else v
        if c in "so":
            n = self.read("u")
            v = self.data[self.pos:self.pos + n].decode()
            self.pos += n + 1
            return v
        if c == "g":
            n = self.data[self.pos]
            v = self.data[self.pos + 1:self.pos + 1 + n].decode()
            self.pos += n + 2
            return v
        if c == "h":
            return self.read("u")
        if c == "v":
            sig = self.read("g")
            return self.read(sig)
        if c == "a":
            elem = t[1:]
            n = self.read("u")
            self.align(8 if elem[0] in "({xtd" else 1)
            end = self.pos + n
            items = []
            while self.pos < end:
                items.append(self.read(elem))
            return dict(items) if elem[0] == "{" else items
        if c in "({":
            self.align(8)
            return tuple(self.read(sub) for sub in _split_sig(t[1:-1]))
        raise ValueError("can't read " + t)


# ---------------------------------------------------------------- connection

class Bus:
    def __init__(self):
        self.sock = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
        self.sock.settimeout(None)
        self.sock.connect(self._address())
        self.sock.sendall(b"\0AUTH EXTERNAL " + str(os.getuid()).encode().hex().encode() + b"\r\n")
        if not self._line().startswith(b"OK"):
            raise DBusError("the session bus refused the connection")
        self.sock.sendall(b"BEGIN\r\n")
        self.buf = b""
        self.serial = 0
        self.name = self.call("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "Hello")[0]

    @staticmethod
    def _address():
        env = os.environ.get("DBUS_SESSION_BUS_ADDRESS", "")
        for entry in env.split(";"):
            kind, _, params = entry.partition(":")
            if kind != "unix":
                continue
            opts = dict(p.split("=", 1) for p in params.split(",") if "=" in p)
            if "path" in opts:
                return urllib.parse.unquote(opts["path"])
            if "abstract" in opts:
                return "\0" + urllib.parse.unquote(opts["abstract"])
        runtime = os.environ.get("XDG_RUNTIME_DIR") or "/run/user/%d" % os.getuid()
        return os.path.join(runtime, "bus")

    def _line(self):
        data = b""
        while not data.endswith(b"\r\n"):
            chunk = self.sock.recv(1)
            if not chunk:
                raise DBusError("the session bus closed the connection")
            data += chunk
        return data

    def _send(self, kind, fields, sig="", args=()):
        self.serial += 1
        body = bytearray()
        for t, v in zip(_split_sig(sig), args):
            _marshal(body, t, v)
        if sig:
            fields.append((8, ("g", sig)))
        msg = bytearray(b"l" + bytes([kind, 0, 1]) + struct.pack("<II", len(body), self.serial))
        _marshal(msg, "a(yv)", fields)
        _align(msg, 8)
        self.sock.sendall(bytes(msg + body))
        return self.serial

    def _recv(self):
        while True:
            if len(self.buf) >= 16:
                endian = "<" if self.buf[0:1] == b"l" else ">"
                body_len, _, fields_len = struct.unpack_from(endian + "III", self.buf, 4)
                header_len = 16 + fields_len + (-(16 + fields_len) % 8)
                total = header_len + body_len
                if len(self.buf) >= total:
                    raw, self.buf = self.buf[:total], self.buf[total:]
                    r = _Reader(raw, endian)
                    r.pos = 12
                    fields = dict(r.read("a(yv)"))
                    r.align(8)
                    sig = fields.get(8, "")
                    body = tuple(r.read(t) for t in _split_sig(sig))
                    return raw[1], fields, body
            chunk = self.sock.recv(65536)
            if not chunk:
                raise DBusError("the session bus closed the connection")
            self.buf += chunk

    def call(self, dest, path, iface, member, sig="", args=(), on_signal=None):
        fields = [(1, ("o", path)), (2, ("s", iface)), (3, ("s", member)), (6, ("s", dest))]
        serial = self._send(1, fields, sig, args)
        while True:
            kind, fields, body = self._recv()
            if kind == 4 and on_signal:
                on_signal(fields, body)
            if fields.get(5) != serial:
                continue
            if kind == 3:
                raise DBusError("%s: %s" % (fields.get(4), body[0] if body else ""))
            return body

    def wait_signal(self, path, member):
        while True:
            kind, fields, body = self._recv()
            if kind == 4 and fields.get(1) == path and fields.get(3) == member:
                return body


# ---------------------------------------------------------------- portal file chooser

def _parse_filters(text):
    out = []
    for line in text.split("\n"):
        name, _, patterns = line.partition("|")
        globs = [p.strip() for p in patterns.split(";") if p.strip()]
        if name and globs:
            out.append((name, [(0, g) for g in globs]))
    return out


def choose(kind, title, folder, filters, name=None):
    bus = Bus()
    token = "monkeframes%d" % os.getpid()
    sender = bus.name.lstrip(":").replace(".", "_")
    request = "/org/freedesktop/portal/desktop/request/%s/%s" % (sender, token)
    bus.call("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "AddMatch", "s",
             ["type='signal',interface='org.freedesktop.portal.Request',member='Response',path='%s'" % request])

    options = {"handle_token": ("s", token), "modal": ("b", True)}
    parsed = _parse_filters(filters)
    if parsed:
        options["filters"] = ("a(sa(us))", parsed)
        options["current_filter"] = ("(sa(us))", parsed[0])
    if folder and os.path.isdir(folder):
        options["current_folder"] = ("ay", list(os.fsencode(folder) + b"\0"))
    if kind == "save":
        options["current_name"] = ("s", name or "")
    else:
        options["multiple"] = ("b", False)

    result = []
    def early(fields, body):   # the answer can arrive before the method reply
        if fields.get(1) == request and fields.get(3) == "Response":
            result.append(body)

    handle = bus.call("org.freedesktop.portal.Desktop", "/org/freedesktop/portal/desktop",
                      "org.freedesktop.portal.FileChooser", "OpenFile" if kind == "open" else "SaveFile",
                      "ssa{sv}", ["", title, options], on_signal=early)[0]
    if not result:
        result.append(bus.wait_signal(handle, "Response"))

    response, results = result[0]
    if response != 0:
        return None
    uris = results.get("uris") or []
    if not uris:
        return None
    return urllib.parse.unquote(urllib.parse.urlparse(uris[0]).path)


# ---------------------------------------------------------------- file manager

def _xdg_open(path):
    subprocess.Popen(["xdg-open", path], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)


def show(path):
    try:
        bus = Bus()
        uri = "file://" + urllib.parse.quote(path)
        bus.call("org.freedesktop.FileManager1", "/org/freedesktop/FileManager1", "org.freedesktop.FileManager1",
                 "ShowItems", "ass", [[uri], ""])
    except Exception:
        _xdg_open(os.path.dirname(path) or path)


def _write_result(path, text):
    tmp = path + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        f.write(text)
    os.replace(tmp, path)


def main(argv):
    cmd = argv[1] if len(argv) > 1 else ""
    if cmd in ("open", "save"):
        out = argv[2]
        try:
            picked = choose(cmd, argv[3], argv[4], argv[5], argv[6] if cmd == "save" and len(argv) > 6 else None)
            _write_result(out, "CANCEL" if picked is None else "OK\n" + picked)
        except Exception as ex:
            _write_result(out, "FAIL\n%s" % ex)
    elif cmd == "show":
        show(argv[2])
    elif cmd == "folder":
        _xdg_open(argv[2])


if __name__ == "__main__":
    main(sys.argv)
