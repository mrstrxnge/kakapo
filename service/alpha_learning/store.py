"""Cognitive data only: versioned skills and hypotheses, never world authority."""
from __future__ import annotations

import json
import os
import re
import sqlite3
import stat
from pathlib import Path
from alpha_life.contract import message_to_dict
from .experience import matching_pair, reference


class LearningError(RuntimeError):
    pass


SCHEMA = 1
MAX_ACTIVE_SKILLS = 12
MAX_SKILL_NAMES = 64
MAX_VERSIONS = 512
SLUG = re.compile(r"[a-z0-9][a-z0-9-]{0,31}\Z")


def canonical(value):
    return json.dumps(value, sort_keys=True, ensure_ascii=False, separators=(",", ":"), allow_nan=False)


def text_field(value, maximum, label):
    if (not isinstance(value, str) or not value.strip() or len(value) > maximum or
            any(ord(c) < 32 or 0xD800 <= ord(c) <= 0xDFFF for c in value)):
        raise LearningError("invalid " + label)
    return value.strip()


def slug(value):
    if not isinstance(value, str) or SLUG.fullmatch(value) is None:
        raise LearningError("invalid skill id")
    return value


class LearningStore:
    """SQLite transaction is a cognition commit, not a physical-world commit.

    LifeJournal owns and locks the profile during use. Binding marker refuses
    accidental reset or adoption; records are versioned, never edited in place.
    """
    def __init__(self, journal, world, revision, line):
        self.journal = journal
        self.db = None
        self.binding = {"schema": SCHEMA, "profile": journal.profile_key,
                        "world": world, "revision": revision, "line": line}
        if journal.locked or (journal.world is not None and
                (journal.world, journal.revision, journal.line) != (world, revision, line)):
            raise LearningError("learning binding does not match active life journal")
        root = Path(journal.root) / "learning"
        root.mkdir(mode=0o700,exist_ok=True)
        self.path = root / "learning.sqlite3"
        marker = root / "binding.json"
        self.marker = marker
        existing = self.path.exists()
        if existing != marker.exists():
            raise LearningError("learning database/binding missing; refusing reset")
        if not existing and journal.last_seq >= 0:
            raise LearningError("nonempty existing profile cannot be adopted as a new learned biography")
        try:
            if existing and self._marker_text() != canonical(self.binding):
                raise LearningError("foreign learning binding")
            if not existing:
                fd = os.open(self.path, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600)
                os.close(fd)
            self.db = sqlite3.connect(self.path.resolve().as_uri() + "?mode=rw", uri=True, timeout=1.0)
            self.db.execute("PRAGMA journal_mode=DELETE")
            self.db.execute("PRAGMA synchronous=FULL")
            self.db.execute("PRAGMA foreign_keys=ON")
            if not existing:
                with self.db:
                    self.db.executescript("""
                    CREATE TABLE binding (value TEXT NOT NULL);
                    CREATE TABLE decisions (
                        session TEXT NOT NULL, generation INTEGER NOT NULL,
                        frame TEXT NOT NULL, op TEXT NOT NULL,
                        base_seq INTEGER NOT NULL, pose_seq INTEGER NOT NULL,
                        sim_ms INTEGER NOT NULL, image_sha256 TEXT NOT NULL,
                        seen TEXT NOT NULL, action TEXT, used_skill TEXT,
                        PRIMARY KEY(session,generation,frame,op)
                    );
                    CREATE TABLE skill_versions (
                        id TEXT NOT NULL, version INTEGER NOT NULL,
                        doc TEXT NOT NULL, PRIMARY KEY(id, version)
                    );
                    PRAGMA user_version=1;
                    """)
                    self.db.execute("INSERT INTO binding VALUES (?)", (canonical(self.binding),))
                fd = os.open(marker, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600)
                with os.fdopen(fd, "wb") as file:
                    file.write(canonical(self.binding).encode("utf-8"))
                    file.flush()
                    os.fsync(file.fileno())
                fd = os.open(root, os.O_RDONLY)
                try:
                    os.fsync(fd)
                finally:
                    os.close(fd)
            if (self.db.execute("PRAGMA user_version").fetchone()[0] != SCHEMA or
                    self.db.execute("SELECT value FROM binding").fetchall() != [(canonical(self.binding),)] or
                    self.db.execute("PRAGMA quick_check").fetchall() != [("ok",)]):
                raise LearningError("learning database schema or integrity conflict")
            self._identity = self._file_identity(self.path)
            self._marker_identity = self._file_identity(self.marker)
            self._data_version = self.db.execute("PRAGMA data_version").fetchone()[0]
            self.check_owned()
        except Exception:
            self.close()
            raise

    def _marker_text(self):
        with self.marker.open("rb") as file:
            data = file.read(4097)
        if len(data) > 4096:
            raise LearningError("oversized learning binding")
        return data.decode("utf-8", "strict")

    @staticmethod
    def _file_identity(path):
        value = path.stat(follow_symlinks=False)
        if not stat.S_ISREG(value.st_mode):
            raise LearningError("learning state is not a regular file")
        return value.st_dev, value.st_ino

    def check_owned(self):
        if (self._file_identity(self.path) != self._identity or
                self._file_identity(self.marker) != self._marker_identity or
                self._marker_text() != canonical(self.binding) or
                self.db.execute("PRAGMA data_version").fetchone()[0] != self._data_version):
            raise LearningError("learning state ownership or external modification")
        return True

    def close(self):
        if self.db is not None:
            self.db.close()
            self.db = None

    def recent_perceptions(self, limit=3):
        """Interpretations of authenticated own images, never physical evidence."""
        if type(limit) is not int or not 1 <= limit <= 5:
            raise LearningError("invalid bounded perception history")
        rows = self.db.execute(
            "SELECT sim_ms,seen FROM decisions ORDER BY rowid DESC LIMIT ?",(limit,)).fetchall()
        return [{"sim_ms":sim,"seen_hypothesis":text_field(seen,360,"perception history")}
                for sim,seen in reversed(rows)]

    def own_decision(self, accept):
        row = self.db.execute(
            "SELECT base_seq,pose_seq,seen,action,used_skill FROM decisions "
            "WHERE session=? AND generation=? AND frame=? AND op=?",
            (accept.session, accept.generation, accept.frame, accept.op)).fetchone()
        if row is None:
            return None
        base, pose, seen, raw_action, raw_used = row
        if (base, pose) != (accept.base_seq, accept.pose_seq) or raw_action is None:
            return None
        if json.loads(raw_action) != message_to_dict(accept)["action"]:
            return None
        return {"seen": seen, "used_skill": json.loads(raw_used) if raw_used else None}

    def _valid_ref(self, ref):
        if not isinstance(ref, dict) or set(ref) != {
            "accept_seq","result_seq","accept_sha256","result_sha256"
        }:
            raise LearningError("malformed evidence reference")
        accept, result = (self.journal.record_at(ref[field]) for field in ("accept_seq", "result_seq"))
        if (not matching_pair(accept, result) or reference(accept, result) != ref or
                self.own_decision(accept) is None):
            raise LearningError("evidence no longer matches an actual own confirmed operation")
        return ref

    def _verify_doc(self, doc, expected_id, expected_version):
        if (not isinstance(doc, dict) or not isinstance(doc.get("evidence"), list)
                or not doc["evidence"] or doc.get("id") != expected_id or
                doc.get("version") != expected_version or doc.get("status") not in ("active","retired")):
            raise LearningError("malformed skill document")
        authored = doc.get("authored")
        if not isinstance(authored,dict) or set(authored) != {
            "session","generation","frame","op","base_seq","sim_ms","image_sha256"
        }:
            raise LearningError("missing skill authorship")
        row = self.db.execute(
            "SELECT base_seq,sim_ms,image_sha256 FROM decisions WHERE session=? AND generation=? AND frame=? AND op=?",
            tuple(authored[k] for k in ("session","generation","frame","op"))).fetchone()
        if row != tuple(authored[k] for k in ("base_seq","sim_ms","image_sha256")):
            raise LearningError("skill authorship does not match stored own observation")
        for ref in doc["evidence"]:
            self._valid_ref(ref)
        return doc

    def current(self, skill_id, *, allow_retired=False):
        row = self.db.execute(
            "SELECT id,version,doc FROM skill_versions WHERE id=? ORDER BY version DESC LIMIT 1",
            (slug(skill_id),)).fetchone()
        if row is None:
            return None
        doc = self._verify_doc(json.loads(row[2]),row[0],row[1])
        if doc["status"] == "retired" and not allow_retired:
            return None
        return doc

    def index(self):
        rows = self.db.execute(
            "SELECT s.id,s.version,s.doc FROM skill_versions s WHERE s.version="
            "(SELECT MAX(t.version) FROM skill_versions t WHERE t.id=s.id) ORDER BY s.id").fetchall()
        active = []
        for skill_id,version,raw in rows:
            doc = self._verify_doc(json.loads(raw),skill_id,version)
            if doc["status"] == "active":
                active.append({key:doc[key] for key in ("id","version","title","trigger")})
        if len(active) > MAX_ACTIVE_SKILLS:
            raise LearningError("skill index exceeds configured bound")
        return active

    def full(self, skill_id):
        doc = self.current(skill_id)
        if doc is None:
            raise LearningError("unknown or retired skill")
        return {**{k:doc[k] for k in ("id","version","title","trigger","steps","status")},
                "evidence":[r["result_seq"] for r in doc["evidence"]]}

    def _apply_learning(self, request, recent, loaded, authored):
        if not isinstance(request, dict):
            raise LearningError("learn must be a structured object")
        op = request.get("op")
        common = {"op","id","base_version","evidence"}
        expected = common | ({"title","trigger","steps"} if op in ("create","revise") else {"reason"})
        if op not in ("create","revise","retire") or set(request) != expected:
            raise LearningError("invalid skill mutation shape")
        skill_id = slug(request["id"])
        version = request["base_version"]
        if type(version) is not int or version < 0:
            raise LearningError("invalid base version")
        previous = self.current(skill_id, allow_retired=True)
        active = self.index()
        if op == "create":
            if previous is not None or version != 0:
                raise LearningError("skill already exists or nonzero initial version")
            if len(active) >= MAX_ACTIVE_SKILLS or self.db.execute(
                "SELECT COUNT(DISTINCT id) FROM skill_versions").fetchone()[0] >= MAX_SKILL_NAMES:
                raise LearningError("skill library full; retire an existing skill")
        elif (previous is None or previous["status"] != "active" or
              previous["version"] != version or loaded != (skill_id, version)):
            raise LearningError("must read the exact active version before revising/retiring")
        if self.db.execute("SELECT COUNT(*) FROM skill_versions").fetchone()[0] >= MAX_VERSIONS:
            raise LearningError("skill version history full; no automatic deletion")
        old_refs = {r["result_seq"]:r for r in previous["evidence"]} if previous else {}
        ids = request["evidence"]
        if (not isinstance(ids, list) or not (1 if op == "retire" else 2) <= len(ids) <= 8 or
                any(type(i) is not int for i in ids) or len(set(ids)) != len(ids)):
            raise LearningError("skill needs distinct confirmed result ids")
        refs = {**old_refs, **recent}
        if not all(i in refs for i in ids) or not any(i in recent and i not in old_refs for i in ids):
            raise LearningError("missing or non-new own evidence")
        # A revision must advance beyond the evidence of its previous version.
        if old_refs and not any(i > max(old_refs) and i in recent for i in ids):
            raise LearningError("skill revision needs later confirmed experience")
        evidence = [self._valid_ref(refs[i]) for i in ids]
        if op == "retire":
            doc = {k:previous[k] for k in ("id","title","trigger","steps")}
            doc.update(status="retired", reason=text_field(request["reason"],240,"retirement reason"))
        else:
            steps = request["steps"]
            if not isinstance(steps, list) or not 1 <= len(steps) <= 4:
                raise LearningError("skill needs 1..4 declarative steps")
            doc = {"id":skill_id, "title":text_field(request["title"],64,"title"),
                   "trigger":text_field(request["trigger"],100,"trigger"),
                   "steps":[text_field(step,180,"step") for step in steps], "status":"active"}
        doc.update(version=version+1, evidence=evidence, authored=authored, mutation=op)
        self.db.execute("INSERT INTO skill_versions VALUES (?,?,?)",
                        (skill_id, version+1, canonical(doc)))
        return {"id":skill_id, "version":version+1, "op":op}

    def record_decision(self, observe, digest, seen, action, used, learning, recent, loaded):
        """One atomic, immutable cognitive transaction before emitting a proposal."""
        if self.journal.locked:
            raise LearningError("life journal locked")
        if not re.fullmatch(r"[a-f0-9]{64}", digest):
            raise LearningError("invalid observed image digest")
        if used is not None:
            if loaded != used or action is None or self.current(used[0])["version"] != used[1]:
                raise LearningError("used skill must be the loaded active version and accompany action")
            if learning is not None and learning.get("id") == used[0]:
                raise LearningError("separate skill revision from use")
        self.check_owned()
        authored = {k:observe[k] for k in ("session","generation","frame","op","sim_ms")}
        authored.update(base_seq=observe["seq"],image_sha256=digest)
        with self.db:
            changed = self._apply_learning(learning,recent,loaded,authored) if learning is not None else None
            self.db.execute("INSERT INTO decisions VALUES (?,?,?,?,?,?,?,?,?,?,?)", (
                observe["session"], observe["generation"], observe["frame"], observe["op"],
                observe["seq"], observe["pose_seq"], observe["sim_ms"], digest,
                text_field(seen,360,"perception hypothesis"), canonical(action) if action is not None else None,
                canonical({"id":used[0],"version":used[1]}) if used else None))
            self.check_owned()
        self.check_owned()
        return changed
