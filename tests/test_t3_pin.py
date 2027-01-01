"""Use a disposable T3 projection. No real threads, network or credentials."""
import json
import os
from pathlib import Path
import shutil
import sqlite3
import subprocess
import sys
import tempfile
import unittest
import uuid


class PinVerifier(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.home = Path(temp.name)
        self.env, self.thread = str(uuid.uuid4()), str(uuid.uuid4())
        self.check = shutil.copy(Path(__file__).parents[1] / "scripts/verify-t3-pin.py", self.home)
        self.hosts = self.home / "t3-hosts.json"
        self.hosts.write_text(json.dumps({self.env: []}))
        path = self.home / ".t3/userdata/statev2.sqlite"
        path.parent.mkdir(parents=True)
        self.conn = sqlite3.connect(path)
        self.addCleanup(self.conn.close)
        self.conn.execute("create table orchestration_v2_projection_threads "
                          "(thread_id, title, payload_json, archived_at, deleted_at)")

    def query(self):
        result = subprocess.run([sys.executable, "-I", "-X", "utf8", self.check, self.env, self.thread],
                                env=dict(os.environ, HOME=str(self.home), USERPROFILE=str(self.home)),
                                capture_output=True, timeout=4)
        return result.returncode, result.stdout.decode("utf-8").strip()

    def test_literal_thread_keys_and_unsafe_ssh_arguments(self):
        for key, allowed in [("thread:project:launch_1", True), ("mcp:launch:0123456789", True),
                             ("thread:delegated-task:command%3Amcp%253Aabc", True),
                             ("-bad", False), ("a;b", False), ("two arguments", False),
                             ("x\n", False), ("a" * 513, False)]:
            with self.subTest(key=key):
                self.thread = key
                with self.conn:
                    self.conn.execute("insert into orchestration_v2_projection_threads values(?,?,?,?,?)",
                                      (key, "Review", '{"pinnedAt":"now"}', None, None))
                self.assertEqual(self.query(), (0, "Review") if allowed else (1, ""))

    def test_only_the_requested_active_pin_returns_a_title(self):
        def insert(key, title, pin=None, archived=None, deleted=None):
            with self.conn:
                self.conn.execute("insert into orchestration_v2_projection_threads values(?,?,?,?,?)",
                                  (key, title, json.dumps({"pinnedAt": pin}), archived, deleted))

        insert(str(uuid.uuid4()), "Unrelated thread", "now")
        self.assertEqual(self.query(), (1, ""))
        insert(self.thread, "Новый документ")
        self.assertEqual(self.query(), (1, ""))
        with self.conn:
            self.conn.execute("update orchestration_v2_projection_threads set payload_json=?", ('{"pinnedAt":"now"}',))
        self.assertEqual(self.query(), (0, "Новый документ"))
        with self.conn:
            self.conn.execute("update orchestration_v2_projection_threads set archived_at='now'")
        self.assertEqual(self.query(), (1, ""))
        self.hosts.write_text("{}")
        self.assertEqual(self.query(), (1, ""))


if __name__ == "__main__":
    unittest.main()
