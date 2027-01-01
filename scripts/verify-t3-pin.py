"""Print only the pinned thread's title. Any failure denies the foreground request.

The operator supplies t3-hosts.json beside this script. Keys are environment
UUIDs. Each value is an array of trusted SSH aliases, empty for the local host.
No hostname, command or database path comes from a tool call.
"""
import json
import os
import re
import sqlite3
import subprocess
import sys
from pathlib import Path
from uuid import UUID


def title(thread):
    db = (Path.home() / ".t3/userdata/statev2.sqlite").as_uri() + "?mode=ro"
    with sqlite3.connect(db, uri=True, timeout=1) as conn:
        row = conn.execute("""
            select title from orchestration_v2_projection_threads
            where thread_id=? and deleted_at is null and archived_at is null
            and json_extract(payload_json, '$.pinnedAt') is not null
        """, (thread,)).fetchone()
        return row[0] if row else None


def main(args):
    # SSH passes its command through a remote shell. Keep the opaque T3
    # identifier to one inert argument, including any literal percent escapes.
    if len(args) not in (1, 2) or not re.fullmatch(r"[a-zA-Z0-9][a-zA-Z0-9:._%-]{0,511}", args[-1]):
        return 1
    thread = args[-1]
    if thread == str(UUID(int=0)):
        return 1
    if len(args) == 1:  # Running the read-only check on a configured SSH host.
        value = title(thread)
    else:
        environment = str(UUID(args[0]))
        hosts = json.loads(Path(__file__).with_name("t3-hosts.json").read_text(encoding="utf-8-sig"))
        route = hosts[environment]
        if not isinstance(route, list) or not all(re.fullmatch(r"[a-zA-Z0-9][a-zA-Z0-9._-]*", h) for h in route):
            return 1
        if not route:
            value = title(thread)
        else:
            command = []
            for host in route:
                # Only the first hop runs on Windows. Some Win32 OpenSSH
                # builds keep a redirected stdin open past EOF.
                ssh = "ssh" if command else os.getenv("LANES_T3_SSH", "ssh")
                command.extend([ssh, "-T", "-oBatchMode=yes", "-oStrictHostKeyChecking=yes", "-oConnectTimeout=3", host])
            command.extend(["python3", "-I", "-X", "utf8", "-", thread])
            result = subprocess.run(command, input=Path(__file__).read_bytes(), stdout=subprocess.PIPE,
                                    check=True, timeout=7, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
            value = result.stdout.decode("utf-8").strip()
    if not value or len(value) > 200 or len(value.splitlines()) != 1:
        return 1
    print(value)
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main(sys.argv[1:]))
    except (OSError, sqlite3.Error, ValueError, TypeError, KeyError, subprocess.SubprocessError):
        sys.exit(1)
