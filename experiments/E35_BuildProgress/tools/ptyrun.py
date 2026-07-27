#!/usr/bin/env python3
"""Run a command on a real PTY of a known size and dump what it wrote.

macOS `script` gives a 0x0 window, which makes any width-aware TUI render nothing — so
driving the live build region needs a PTY we size ourselves.

  pty.py [--cols N] [--rows N] [--send-after SECS:BYTES] -- cmd args...
"""
import argparse, fcntl, os, pty, select, struct, sys, termios, time

ap = argparse.ArgumentParser()
ap.add_argument("--cols", type=int, default=120)
ap.add_argument("--rows", type=int, default=30)
ap.add_argument("--send-after", default=None, help="SECS:HEXBYTES, e.g. 3:03 for Ctrl-C at 3s")
ap.add_argument("cmd", nargs=argparse.REMAINDER)
a = ap.parse_args()
cmd = a.cmd[1:] if a.cmd and a.cmd[0] == "--" else a.cmd

pid, fd = pty.fork()
if pid == 0:
    os.environ["TERM"] = "xterm-256color"
    os.environ.pop("CI", None)
    os.environ.pop("NO_COLOR", None)
    os.execvp(cmd[0], cmd)

fcntl.ioctl(fd, termios.TIOCSWINSZ, struct.pack("HHHH", a.rows, a.cols, 0, 0))
start = time.time()
sent = a.send_after is None
out = []
while True:
    if not sent and time.time() - start >= float(a.send_after.split(":")[0]):
        os.write(fd, bytes.fromhex(a.send_after.split(":")[1]))
        sent = True
    r, _, _ = select.select([fd], [], [], 0.2)
    if r:
        try:
            chunk = os.read(fd, 65536)
        except OSError:
            break
        if not chunk:
            break
        out.append(chunk)
    else:
        if os.waitpid(pid, os.WNOHANG)[0] != 0:
            break
sys.stdout.buffer.write(b"".join(out))
try:
    status = os.waitpid(pid, 0)[1]
except ChildProcessError:
    status = 0
sys.stderr.write(f"\n[ptyrun] child exit={os.waitstatus_to_exitcode(status)}\n")
