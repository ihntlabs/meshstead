#!/usr/bin/env python3
"""A script-first cron job: digests inbox/*.txt, and says whether the agent should wake.

Reads every inbox/*.txt in the current directory, sorted by name, and hashes their names and contents.
Writes out/digest.json (how many, and each file's first line) and state/last.json (the hash).
Prints one line of JSON: {"wake": <the hash changed>, "count": <n>, "hash": "<hex>"}, and exits 0.
With no inbox/ folder it says so on stderr and exits 2. Standard library only; no network, no environment.
"""
import hashlib
import json
import pathlib
import sys


def main():
    inbox = pathlib.Path("inbox")
    if not inbox.is_dir():
        print("inbox/ is missing", file=sys.stderr)
        return 2

    files = sorted(inbox.glob("*.txt"), key=lambda p: p.name)
    digest = hashlib.sha256()
    subjects = []
    for path in files:
        data = path.read_bytes()
        digest.update(path.name.encode("utf-8") + b"\0")
        digest.update(data + b"\0")
        text = data.decode("utf-8", errors="replace")
        subjects.append(text.splitlines()[0] if text else "")
    current = digest.hexdigest()

    state = pathlib.Path("state") / "last.json"
    previous = None
    if state.is_file():
        try:
            previous = json.loads(state.read_text(encoding="utf-8")).get("hash")
        except (ValueError, AttributeError):
            previous = None

    out = pathlib.Path("out")
    out.mkdir(parents=True, exist_ok=True)
    (out / "digest.json").write_text(json.dumps({"count": len(files), "subjects": subjects}), encoding="utf-8")
    state.parent.mkdir(parents=True, exist_ok=True)
    state.write_text(json.dumps({"hash": current}), encoding="utf-8")

    print(json.dumps({"wake": current != previous, "count": len(files), "hash": current}))
    return 0


if __name__ == "__main__":
    sys.exit(main())
