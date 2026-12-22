#!/usr/bin/env python3
"""Fetch the video conformance corpus listed in corpus.manifest.

    python3 tools/fetch-corpus.py --dir DIR [selector ...]

A selector is a set name ("vp9", "vp9-profile2", "argon-profile0_core") or a
glob over manifest paths ("h264/BA1_FT_C/", "av1/*film_grain*"). With no
selector everything is fetched. --list shows the sets and their sizes.
Every file is verified against the manifest; rerunning resumes where it stopped.
Python 3.9+, standard library only.
"""
import argparse
import concurrent.futures
import fnmatch
import hashlib
import http.client
import io
import os
import re
import shutil
import struct
import sys
import threading
import time
import urllib.error
import urllib.request
import zipfile
import zlib

HERE = os.path.dirname(os.path.abspath(__file__))
ARGON_URL = ("https://aom-cwg-av1-argon-streams-public.s3.us-east-1.amazonaws.com/"
             "argon_coveragetool_av1_base_and_extended_profiles_v2.1.1.zip")
ARGON_ROOT = "argon_coveragetool_av1_base_and_extended_profiles_v2.1/"
# The only members ever read from the Argon archive: bitstreams and output checksums.
# The rest of the archive holds the generator's source and tools.
ARGON_ALLOWED = re.compile(
    re.escape(ARGON_ROOT) +
    r"(profile[0-2]_[a-z0-9_]+|profile_switching)/"
    r"(streams/[^/]+\.obu|(md5_ref|md5_no_film_grain)/(layers/\d+/)?[^/]+\.md5)")


def retry(action):
    for attempt in range(6):
        try:
            return action()
        except (OSError, http.client.HTTPException) as error:
            if isinstance(error, urllib.error.HTTPError) and error.code in (403, 404):
                raise
            if attempt == 5:
                raise
            time.sleep(2 ** attempt)


def download(url, path):
    """Download url to path, continuing a partial file."""
    part = path + ".part"

    def once():
        have = os.path.getsize(part) if os.path.exists(part) else 0
        request = urllib.request.Request(url, headers={"Range": f"bytes={have}-"} if have else {})
        try:
            with urllib.request.urlopen(request, timeout=120) as response:
                mode = "ab" if have and response.status == 206 else "wb"
                with open(part, mode) as out:
                    shutil.copyfileobj(response, out, 1 << 20)
                length = response.headers.get("Content-Length")
                if length is not None and os.path.getsize(part) < int(length) + (have if mode == "ab" else 0):
                    raise OSError("short read")
        except urllib.error.HTTPError as error:
            if error.code != 416:  # 416: the part file is already complete
                raise

    retry(once)
    os.replace(part, path)


def sha256_file(path):
    digest = hashlib.sha256()
    with open(path, "rb") as stream:
        while block := stream.read(1 << 20):
            digest.update(block)
    return digest.hexdigest()


class Entry:
    def __init__(self, line):
        self.set, self.path, size, self.sha, self.url = line.rstrip("\n").split("\t")
        self.size = int(size)


def check(entry, actual):
    if entry.sha == "-":  # --pin: record the hash
        entry.sha = actual
    elif entry.sha != actual:
        raise ValueError(f"{entry.path}: SHA-256 {actual}, manifest says {entry.sha}")


def fetch_file(root, entry):
    path = os.path.join(root, entry.path)
    if os.path.exists(path) and os.path.getsize(path) == entry.size and entry.sha != "-":
        if sha256_file(path) == entry.sha:
            return
    os.makedirs(os.path.dirname(path), exist_ok=True)
    download(entry.url, path)
    try:
        check(entry, sha256_file(path))
    except ValueError:
        os.remove(path)
        raise
    entry.size = os.path.getsize(path)


def fetch_zip(root, entry):
    """An entry whose path ends in '/' is a zip, unpacked into that directory."""
    target = os.path.join(root, entry.path.rstrip("/"))
    marker = os.path.join(target, ".sha256")
    if os.path.exists(marker):
        with open(marker) as stream:
            if stream.read().strip() == entry.sha:
                return
    archive = target + ".zip"
    os.makedirs(os.path.dirname(target), exist_ok=True)
    if not (os.path.exists(archive) and sha256_file(archive) == entry.sha):
        download(entry.url, archive)
    try:
        check(entry, sha256_file(archive))
    except ValueError:
        os.remove(archive)
        raise
    entry.size = os.path.getsize(archive)
    shutil.rmtree(target, ignore_errors=True)
    with zipfile.ZipFile(archive) as z:
        # Some H.264 archives hold encoder traces of up to 2 GB each, which nothing here reads.
        names = [n for n in z.namelist() if not re.search(r"\.trc$|trace[^/]*$", n, re.IGNORECASE)]
        z.extractall(target, names)  # zipfile strips absolute paths and ".."
    with open(marker, "w") as stream:
        stream.write(entry.sha + "\n")
    os.remove(archive)


def http_range(url, start, end):
    def once():
        request = urllib.request.Request(url, headers={"Range": f"bytes={start}-{end - 1}"})
        with urllib.request.urlopen(request, timeout=300) as response:
            if response.status != 206:
                raise ValueError(f"{url}: server ignored the range request")
            data = response.read()
        if len(data) != end - start:
            raise OSError("short range read")
        return data

    return retry(once)


class RemoteFile(io.RawIOBase):
    """Just enough of a seekable file for zipfile to read a remote central directory."""

    def __init__(self, url):
        self.url, self.position = url, 0
        with urllib.request.urlopen(urllib.request.Request(url, method="HEAD"), timeout=60) as response:
            self.length = int(response.headers["Content-Length"])

    def seekable(self):
        return True

    def readable(self):
        return True

    def tell(self):
        return self.position

    def seek(self, offset, whence=0):
        self.position = (0, self.position, self.length)[whence] + offset
        return self.position

    def read(self, count=-1):
        end = self.length if count < 0 else min(self.length, self.position + count)
        if end <= self.position:
            return b""
        data = http_range(self.url, self.position, end)
        self.position = end
        return data


class Argon:
    def __init__(self):
        with zipfile.ZipFile(RemoteFile(ARGON_URL)) as z:
            infos = sorted(z.infolist(), key=lambda i: i.header_offset)
            directory_start = z.start_dir
        ends = [i.header_offset for i in infos[1:]] + [directory_start]
        self.members = {i.filename: (i, end) for i, end in zip(infos, ends)
                        if ARGON_ALLOWED.fullmatch(i.filename)}

    @staticmethod
    def local_path(root, name):
        return os.path.join(root, "argon", name[len(ARGON_ROOT):])

    def extract(self, root, names, pool):
        """Fetch the named members that are missing. Ranges cover selected members only."""
        def present(name):
            path, info = self.local_path(root, name), self.members[name][0]
            if not os.path.exists(path) or os.path.getsize(path) != info.file_size:
                return False
            with open(path, "rb") as stream:
                return zlib.crc32(stream.read()) == info.CRC

        missing = sorted((n for n in names if not present(n)), key=lambda n: self.members[n][0].header_offset)
        runs = []
        for name in missing:
            info, end = self.members[name]
            if runs and runs[-1][1] == info.header_offset and end - runs[-1][0] <= 16 << 20:
                runs[-1][1] = end
                runs[-1][2].append(name)
            else:
                runs.append([info.header_offset, end, [name]])

        def fetch(run):
            start, end, members = run
            data = http_range(ARGON_URL, start, end)
            for name in members:
                info = self.members[name][0]
                at = info.header_offset - start
                name_length, extra_length = struct.unpack_from("<HH", data, at + 26)
                at += 30 + name_length + extra_length
                raw = data[at:at + info.compress_size]
                if info.compress_type == zipfile.ZIP_DEFLATED:
                    raw = zlib.decompress(raw, -15)
                elif info.compress_type != zipfile.ZIP_STORED:
                    raise ValueError(f"{name}: unexpected compression")
                if zlib.crc32(raw) != info.CRC:
                    raise ValueError(f"{name}: CRC mismatch")
                path = self.local_path(root, name)
                os.makedirs(os.path.dirname(path), exist_ok=True)
                with open(path + ".part", "wb") as out:
                    out.write(raw)
                os.replace(path + ".part", path)

        list(pool.map(fetch, runs))


def directory_digest(path):
    """SHA-256 over "<sha256>  <relative path>" lines of every file below path, sorted by path."""
    files = sorted(os.path.relpath(os.path.join(d, f), path).replace(os.sep, "/")
                   for d, _, names in os.walk(path) for f in names)
    lines = "".join(f"{sha256_file(os.path.join(path, f))}  {f}\n" for f in files)
    return len(files), hashlib.sha256(lines.encode()).hexdigest()


def fetch_argon(root, entries, pool):
    argon = Argon()
    names = []
    for e in entries:
        member = e.url[len("argon:"):]
        if e.path.endswith("/"):
            names += [n for n in argon.members if n.startswith(member)]
        elif member in argon.members:
            names.append(member)
        else:
            raise ValueError(f"{member}: not an Argon stream or checksum")
    argon.extract(root, names, pool)
    for e in entries:
        path = os.path.join(root, e.path)
        if e.path.endswith("/"):
            count, digest = directory_digest(path)
            check(e, digest)
            e.size = count
        else:
            check(e, sha256_file(path))
            e.size = os.path.getsize(path)


def selected(entry, selectors):
    return not selectors or any(
        entry.set == s or entry.set.startswith(s + "-") or fnmatch.fnmatchcase(entry.path, s)
        for s in selectors)


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("selectors", nargs="*")
    parser.add_argument("--dir", default=os.environ.get("ONEVIDEO_CORPUS"), help="corpus directory")
    parser.add_argument("--manifest", default=os.path.join(HERE, "corpus.manifest"))
    parser.add_argument("--jobs", type=int, default=6)
    parser.add_argument("--list", action="store_true")
    parser.add_argument("--pin", action="store_true",
                        help="maintainers: fill in hashes given as '-' and rewrite the manifest")
    args = parser.parse_args()

    with open(args.manifest) as stream:
        lines = stream.readlines()
    header = [l for l in lines if l.startswith("#")]
    entries = [Entry(l) for l in lines if not l.startswith("#") and l.strip()]
    chosen = [e for e in entries if selected(e, args.selectors)]

    if args.list:
        for name in sorted({e.set for e in chosen}):
            group = [e for e in chosen if e.set == name]
            size = sum(e.size for e in group if not (e.url.startswith("argon:") and e.path.endswith("/")))
            print(f"{name:40} {len(group):5} entries {size / 1e6:9.1f} MB")
        return 0
    if not args.dir:
        parser.error("give --dir or set ONEVIDEO_CORPUS")
    if not chosen:
        parser.error("nothing matches " + " ".join(args.selectors))

    failures, lock, done = [], threading.Lock(), [0]

    def one(entry):
        try:
            (fetch_zip if entry.path.endswith("/") else fetch_file)(args.dir, entry)
        except Exception as error:  # report every failure, then exit non-zero
            with lock:
                failures.append(f"{entry.path}: {error}")
        with lock:
            done[0] += 1
            if done[0] % 100 == 0:
                print(f"{done[0]} files", flush=True)

    plain = [e for e in chosen if not e.url.startswith("argon:")]
    argon = [e for e in chosen if e.url.startswith("argon:")]
    with concurrent.futures.ThreadPoolExecutor(args.jobs) as pool:
        list(pool.map(one, plain))
        if argon:
            try:
                fetch_argon(args.dir, argon, pool)
            except Exception as error:
                failures.append(f"argon: {error}")

    if args.pin:
        with open(args.manifest, "w") as out:
            out.writelines(header)
            out.writelines(f"{e.set}\t{e.path}\t{e.size}\t{e.sha}\t{e.url}\n" for e in entries)
    for failure in failures:
        print("FAIL", failure, file=sys.stderr)
    print(f"{len(chosen)} entries, {len(failures)} failures")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
