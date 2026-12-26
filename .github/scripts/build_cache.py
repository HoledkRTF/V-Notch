"""Preserve timestamps of unchanged tracked inputs alongside CI build outputs."""

import argparse
from concurrent.futures import ThreadPoolExecutor
import hashlib
import json
import os
from pathlib import Path
import stat
import subprocess
import time


def restore_input_timestamps(root: Path, manifest: Path, pathspecs=()) -> int:
    root = root.resolve()
    previous = json.loads(manifest.read_text(encoding="utf-8")) if manifest.exists() else {}
    files = previous.get("files", {}) if previous.get("root") == str(root) else {}
    tracked = subprocess.run(
        ["git", "-C", str(root), "ls-files", "-z", "--", *pathspecs],
        check=True, capture_output=True,
    ).stdout.decode("utf-8").split("\0")
    names = [name for name in tracked if name]
    now = time.time_ns()

    def snapshot(name):
        path = os.path.join(root, name)
        try:
            info = os.lstat(path)
        except OSError:
            return name, None, 0
        # lstat does not follow symlinks, so this skips symlinks and non-files.
        if not stat.S_ISREG(info.st_mode):
            return name, None, 0
        with open(path, "rb") as source:
            digest = hashlib.file_digest(source, "sha256").hexdigest()
        cached = files.get(name, {})
        if cached.get("sha256") == digest:
            modified = min(int(cached["mtime_ns"]), now)
            restored = 1
        else:
            # Changed inputs must remain newer than any restored build output.
            modified = now
            restored = 0
        if info.st_mtime_ns != modified:
            os.utime(path, ns=(info.st_atime_ns, modified))
            info = os.stat(path)
        return name, {"sha256": digest, "mtime_ns": info.st_mtime_ns}, restored

    workers = min(32, (os.cpu_count() or 1) + 4)
    current = {}
    restored = 0
    with ThreadPoolExecutor(max_workers=workers) as pool:
        for name, entry, count in pool.map(snapshot, names):
            if entry is not None:
                current[name] = entry
                restored += count

    # Snapshot before building: a failed build must not make older outputs look current.
    manifest.parent.mkdir(parents=True, exist_ok=True)
    manifest.write_text(json.dumps({"root": str(root), "files": current}), encoding="utf-8")
    return restored


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("manifest", type=Path)
    parser.add_argument("pathspec", nargs="*")
    args = parser.parse_args()
    count = restore_input_timestamps(Path.cwd(), args.manifest, args.pathspec)
    print(f"Restored timestamps for {count} unchanged build inputs.")
