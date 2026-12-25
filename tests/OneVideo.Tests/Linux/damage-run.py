#!/usr/bin/env python3
"""Runs LinuxDamageTests in child processes, so that a crash in the driver is counted and the run goes on.

    damage-run.py <test dll> <media directory> <log file> [minutes]

The run stops as soon as the kernel logs a fault of the graphics driver, a child does not end, or the card stops
answering. Only for a machine that may lose its graphics driver.
"""
import os
import subprocess
import sys
import time

dll, media, log, minutes = sys.argv[1], sys.argv[2], sys.argv[3], float(sys.argv[4]) if len(sys.argv) > 4 else 15
names = sorted(f[:-4] for f in os.listdir(media) if f.endswith(".mp4"))
batch = 24


def faults():
    out = subprocess.run(["journalctl", "-k", "-b", "--no-pager", "-q"], capture_output=True, text=True, timeout=60)
    if out.returncode != 0 or not out.stdout:
        sys.exit("the kernel log cannot be read")
    return [line for line in out.stdout.splitlines() if "Xid" in line or ("NVRM" in line and "rror" in line)]


def card_answers():
    try:
        return subprocess.run(["nvidia-smi", "-L"], capture_output=True, timeout=30).returncode == 0
    except subprocess.TimeoutExpired:
        return False


before = len(faults())
started = time.time()
rounds = crashes = failures = cases = 0
while time.time() - started < minutes * 60:
    name = names[rounds % len(names)]
    first = (rounds // len(names)) * batch
    rounds += 1
    env = dict(os.environ, ONEVIDEO_H264_MEDIA=media, ONEVIDEO_H264_DAMAGE=f"{name};{first};{batch};{log}")
    stop = None
    try:
        child = subprocess.run(["dotnet", dll, "-method", "*DamagedStreamsEndInAFrameOrATypedError"],
                               env=env, capture_output=True, text=True, timeout=300)
        if child.returncode < 0 or child.returncode >= 128:
            crashes += 1
            print(f"CRASH {name} from seed {first}: exit {child.returncode}: {child.stderr[-1500:]}", flush=True)
        elif child.returncode != 0:
            failures += 1
            print(f"FAIL {name} from seed {first}: {child.stdout[-2500:]}", flush=True)
    except subprocess.TimeoutExpired:
        stop = f"a child did not end: {name} from seed {first}"
    if len(faults()) > before:
        stop = "driver fault: " + "\n".join(faults()[before:][:20])
    if not card_answers():
        stop = "the card does not answer"
    if stop:
        print(f"STOPPED: {stop}", flush=True)
        break

with open(log) as f:
    cases = sum(1 for line in f if line.startswith("end "))
print(f"children {rounds}, cases finished {cases}, crashed children {crashes}, failed children {failures}, "
      f"new kernel fault lines {len(faults()) - before}, {time.time() - started:.0f} s")
