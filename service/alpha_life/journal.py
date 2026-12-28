"""Durable life journal for the BlenderMind Alpha life service.

One journal belongs to exactly one profile and one world line
(profile, world, revision, line). It stores confirmed world events
(result | progress | tick | accept) gap-free in sequence order, accounts
confirmed simulation time exactly once and never derives time from a wall clock.

Durability: an append-only journal.jsonl (one canonical JSON record per line).
The fsync of a journal line is the single commit point: a record counts as
applied only after its line is fsync'd. The snapshot at snapshot/profile.json
is an atomic cache (temp file + fsync + os.replace) written afterwards; the
previous intact snapshot is kept as snapshot/profile.json.bak. A snapshot write
failure never rolls back or rejects a committed journal record; reload replays
the journal and reconstructs the record even if the snapshot lags.

Profile identity: a dedicated immutable file `profile.id` in the profile root
holds the opaque profile key (single valid id line + newline). It is written
once at create with fsync + directory fsync and never rewritten. On load the
snapshot profile_key must equal profile.id and both must be valid ids; a
missing, malformed or mismatching profile.id locks the journal instead of
silently adopting a key or resetting the profile.

A single writer per profile is enforced with fcntl.flock(LOCK_EX|LOCK_NB) on
writer.lock plus an in-process ownership registry keyed by the resolved profile
root. The journal file descriptor is kept open (O_APPEND) from create/open and
every append verifies that the path still names the same inode; a missing or
replaced journal locks the writer instead of recreating an empty journal.

Hardening rules: stored records are immutable canonical JSON text and every
read returns a fresh parsed object; mutating calls are serialized with a
per-instance reentrant lock and checked against active ownership; close() is
terminal. The first record of a line must be a tick with seq 0, from_ms 0 and
sim_ms 0; an op may have at most one result and no progress after it; only
results open deliveries that wait for an ack; reconcile replays unacked results
at or before after_seq. `accept` records a durable op reservation in the
snapshot ops state: a duplicate accept with identical content is a no-op,
conflicting content or an accept after a result locks the journal.
"""

from __future__ import annotations

import copy
import fcntl
import json
import os
import secrets
import threading
import weakref
from pathlib import Path

from .contract import (
    ContractError,
    ErrorCode,
    Message,
    is_valid_id,
    message_to_dict,
    parse_message,
)

# Schema stays 1: `ops` is an optional snapshot field on load. New writers
# always include `ops` when it is non-empty; absence means either a legacy
# schema-1 snapshot (ops are derived from journal replay, which is
# authoritative) or an empty ops map (fresh snapshot). snapshot() always
# reports `ops`.
SNAPSHOT_SCHEMA = 1
JOURNAL_FILE = "journal.jsonl"
PROFILE_ID_FILE = "profile.id"
SNAPSHOT_DIR = "snapshot"
SNAPSHOT_FILE = "profile.json"
BACKUP_FILE = "profile.json.bak"
LOCK_FILE = "writer.lock"

APPLIED = "applied"
DUPLICATE = "duplicate"
CLOSED = "closed"
ALREADY_CLOSED = "already_closed"

# In-process writer ownership, keyed by resolved profile root. flock() alone is
# not guaranteed to refuse a second writer in the same process, so this registry
# is authoritative for same-process exclusion.
_WRITERS_GUARD = threading.Lock()
_WRITERS: "weakref.WeakValueDictionary[Path, LifeJournal]" = weakref.WeakValueDictionary()


class JournalError(Exception):
    """A journal rule was violated or the journal could not be read or written."""

    def __init__(self, message: str, code: str | None = None):
        super().__init__(message)
        self.code = code


class JournalLockedError(JournalError):
    """The journal is locked after an inconsistency or corrupt state; writes stay refused."""


class JournalClosedError(JournalLockedError):
    """The writer was closed; a closed writer is terminal and accepts no further writes."""


class WriterLockError(JournalError):
    """Another writer already holds the single-writer lock for this profile."""


class _JournalPoisoned(JournalError):
    """The journal file can no longer be appended safely; the writer must lock."""


def canonical_record(record: Message) -> str:
    """Canonical JSON of a world event (sorted keys, no whitespace) used for identity."""
    return json.dumps(
        message_to_dict(record), sort_keys=True, separators=(",", ":"), ensure_ascii=False
    )


def _fsync_dir(path: Path) -> None:
    """Fsync a directory entry. Failures propagate: callers decide to raise or lock."""
    fd = os.open(path, os.O_RDONLY)
    try:
        os.fsync(fd)
    finally:
        os.close(fd)


class LifeJournal:
    """Single writer for one profile's durable life journal."""

    def __init__(self, *args, **kwargs):
        raise TypeError("use LifeJournal.create(root) or LifeJournal.load(root)")

    # --- construction, writer lock, paths, read-only state ---

    @classmethod
    def _new_instance(cls, root: Path) -> "LifeJournal":
        inst = cls.__new__(cls)
        inst._root = root
        inst._root_key = root.resolve()
        inst._rlock = threading.RLock()
        inst._closed = False
        inst._lock_fd = None
        inst._journal_fd = None
        inst._lock_path = root / LOCK_FILE
        inst._profile_key = None
        inst._locked = False
        inst._lock_reason = None
        inst._binding = None
        inst._journal_size = None
        # Stored facts are canonical JSON strings, never caller-owned objects.
        inst._records = []
        inst._sim_ms = 0
        inst._elapsed_ms = 0
        inst._pending_acks = []
        inst._ops = {}
        return inst

    def _acquire_writer_lock(self) -> None:
        self._root.mkdir(parents=True, exist_ok=True)
        with _WRITERS_GUARD:
            existing = _WRITERS.get(self._root_key)
            if existing is not None and existing is not self:
                raise WriterLockError(
                    f"profile {self._root} is locked: another writer already holds it "
                    "in this process"
                )
            fd = os.open(self._lock_path, os.O_RDWR | os.O_CREAT, 0o600)
            try:
                fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
            except OSError:
                os.close(fd)
                raise WriterLockError(
                    f"profile {self._root} is locked: another writer already holds {self._lock_path}"
                ) from None
            self._lock_fd = fd
            _WRITERS[self._root_key] = self

    def _require_active(self) -> None:
        """Refuse writes once this instance is closed or is no longer the owner."""
        if self._closed:
            raise JournalClosedError(f"journal writer for {self._root} is closed")
        with _WRITERS_GUARD:
            if _WRITERS.get(self._root_key) is not self:
                raise JournalLockedError(
                    f"journal writer for {self._root} is no longer the active owner"
                )

    def close(self) -> None:
        """Terminally close this writer: release ownership and accept no further writes."""
        rlock = getattr(self, "_rlock", None)
        if rlock is None:
            return
        with rlock:
            if self._closed:
                return
            self._closed = True
            with _WRITERS_GUARD:
                if _WRITERS.get(self._root_key) is self:
                    del _WRITERS[self._root_key]
            fd = self._lock_fd
            self._lock_fd = None
            if fd is not None:
                try:
                    fcntl.flock(fd, fcntl.LOCK_UN)
                except OSError:
                    pass
                try:
                    os.close(fd)
                except OSError:
                    pass
            jfd = self._journal_fd
            self._journal_fd = None
            if jfd is not None:
                try:
                    os.close(jfd)
                except OSError:
                    pass

    def __enter__(self) -> "LifeJournal":
        return self

    def __exit__(self, exc_type, exc, tb) -> bool:
        self.close()
        return False

    def __del__(self):
        try:
            self.close()
        except Exception:
            pass

    @property
    def root(self) -> Path:
        return self._root

    @property
    def journal_path(self) -> Path:
        return self._root / JOURNAL_FILE

    @property
    def snapshot_path(self) -> Path:
        return self._root / SNAPSHOT_DIR / SNAPSHOT_FILE

    @property
    def backup_path(self) -> Path:
        return self._root / SNAPSHOT_DIR / BACKUP_FILE

    @property
    def lock_path(self) -> Path:
        return self._lock_path

    @property
    def profile_id_path(self) -> Path:
        return self._root / PROFILE_ID_FILE

    @property
    def profile_key(self) -> str:
        return self._profile_key

    @property
    def ops(self) -> dict:
        """Copy of the op lifecycle/reservation state (also stored in the snapshot)."""
        return copy.deepcopy(self._ops)

    @property
    def binding(self) -> dict | None:
        return dict(self._binding) if self._binding is not None else None

    @property
    def world(self) -> str | None:
        return self._binding["world"] if self._binding is not None else None

    @property
    def revision(self) -> str | None:
        return self._binding["revision"] if self._binding is not None else None

    @property
    def line(self) -> str | None:
        return self._binding["line"] if self._binding is not None else None

    @property
    def last_seq(self) -> int:
        return len(self._records) - 1

    @property
    def next_seq(self) -> int:
        return len(self._records)

    @property
    def record_count(self) -> int:
        return len(self._records)

    @property
    def sim_ms(self) -> int:
        """End of the last confirmed simulation interval (0 before any record)."""
        return self._sim_ms

    @property
    def elapsed_ms(self) -> int:
        """Total confirmed simulation time; wall-clock time is never added."""
        return self._elapsed_ms

    @property
    def locked(self) -> bool:
        return self._locked

    @property
    def lock_reason(self) -> str | None:
        return self._lock_reason

    @property
    def pending_acks(self) -> tuple:
        """Seqs whose delivery to the world is still open (not yet acknowledged)."""
        return tuple(self._pending_acks)

    def snapshot(self) -> dict:
        return self._snapshot_payload()

    def record_at(self, seq: int) -> Message | None:
        if type(seq) is not int or seq < 0 or seq >= len(self._records):
            return None
        return parse_message(self._records[seq])

    def _stored_kind(self, seq: int) -> str:
        return parse_message(self._records[seq]).kind

    # --- construction: fresh profile, load ---

    @classmethod
    def create(cls, root) -> "LifeJournal":
        """Create a fresh profile: opaque random key only, empty journal, empty snapshot."""
        root = Path(root)
        if root.exists() and not root.is_dir():
            raise JournalError(f"profile root {root} is not a directory")
        inst = cls._new_instance(root)
        inst._acquire_writer_lock()
        try:
            if (inst.snapshot_path.exists() or inst.backup_path.exists()
                    or inst.journal_path.exists() or inst.profile_id_path.exists()):
                raise JournalError(
                    f"a profile already exists at {root}; refusing to overwrite or reset it"
                )
            inst.snapshot_path.parent.mkdir(parents=True, exist_ok=True)
            key = secrets.token_hex(16)  # opaque; no name/gender/character data
            if not is_valid_id(key):
                raise JournalError(f"generated profile key {key!r} is not a valid id")
            inst._profile_key = key
            # Durable profile identity: written once, fsync'd file + directory.
            _write_profile_id(inst.profile_id_path, key)
            fd = os.open(inst.journal_path,
                         os.O_WRONLY | os.O_APPEND | os.O_CREAT | os.O_EXCL, 0o600)
            try:
                os.fsync(fd)
            except BaseException:
                os.close(fd)
                raise
            inst._journal_fd = fd  # kept open O_APPEND for the writer's lifetime
            inst._journal_size = os.fstat(fd).st_size
            inst._write_snapshot(rotate=False)
            _fsync_dir(root)
        except JournalError:
            inst.close()
            raise
        except OSError as exc:
            inst.close()
            raise JournalError(f"could not create profile at {root}: {exc}") from exc
        except BaseException:
            inst.close()
            raise
        return inst

    @classmethod
    def load(cls, root) -> "LifeJournal":
        """Open an existing profile as its single writer and validate its durable state.

        Raises WriterLockError if another writer holds the profile lock and
        JournalError if no intact snapshot exists (never resets to empty).
        Recoverable corruption keeps the last intact state and locks writes.
        """
        root = Path(root)
        inst = cls._new_instance(root)
        inst._acquire_writer_lock()
        try:
            inst._load_state()
        except BaseException:
            inst.close()
            raise
        return inst

    open = load

    # --- recovery and state machine ---

    def _load_state(self) -> None:
        primary = _read_snapshot_file(self.snapshot_path)
        backup = _read_snapshot_file(self.backup_path)
        if primary is None and backup is None:
            raise JournalError(
                f"no intact profile snapshot in {self.snapshot_path.parent}; "
                "refusing to reset to an empty profile"
            )
        journal_missing = not self.journal_path.exists()
        if journal_missing and (
            (primary is not None and primary["records"] > 0)
            or (backup is not None and backup["records"] > 0)
        ):
            raise JournalError(
                f"journal {self.journal_path} is missing; refusing to reset the profile to empty"
            )

        self._profile_key = None
        self._locked = False
        self._lock_reason = None
        self._binding = None
        self._records = []
        self._sim_ms = 0
        self._elapsed_ms = 0
        self._pending_acks = []
        self._ops = {}
        hist, corruption = self._replay_journal()
        processed = len(self._records)

        chosen = None
        fallback_reason = None
        if primary is not None and _snapshot_matches(primary, hist):
            chosen = primary
        else:
            fallback_reason = (
                f"{SNAPSHOT_FILE} is missing, corrupt or has an invalid profile identity"
                if primary is None
                else f"{SNAPSHOT_FILE} does not match the journal"
            )
            if backup is not None and _snapshot_matches(backup, hist):
                chosen = backup
            else:
                fallback_reason += (
                    f" and {BACKUP_FILE} is missing or corrupt"
                    if backup is None
                    else f" and {BACKUP_FILE} does not match the journal"
                )
                if corruption is None:
                    raise JournalError(fallback_reason + "; refusing to reset to an empty profile")
                # The journal is the authoritative commit log: recover the intact
                # journal prefix already replayed above and lock instead of raising.

        identity_state, identity_key = _read_profile_id(self.profile_id_path)
        identity_reason = None
        if identity_state == "missing":
            identity_reason = (
                "profile identity: profile.id is missing on an existing profile; "
                "refusing to adopt a snapshot key"
            )
        elif identity_state != "valid":
            identity_reason = "profile identity: profile.id is malformed or empty"

        if chosen is not None:
            self._profile_key = chosen["profile_key"]
            snap_records = chosen["records"]
            base_pending = [
                seq for seq in chosen["pending_acks"]
                if seq < snap_records and self._stored_kind(seq) == "result"
            ]
            caught_up = [
                seq for seq in range(snap_records, processed)
                if self._stored_kind(seq) == "result"
            ]
            self._pending_acks = sorted(set(base_pending) | set(caught_up))
            snapshot_ops = chosen["ops"]
        else:
            source = primary if primary is not None else backup
            self._profile_key = source["profile_key"]
            snap_records = -1  # forces a fresh snapshot write
            self._pending_acks = [
                seq for seq in range(processed) if self._stored_kind(seq) == "result"
            ]
            snapshot_ops = None

        if not is_valid_id(self._profile_key):
            msg = "profile identity: snapshot profile_key is malformed or empty"
            identity_reason = msg if identity_reason is None else f"{identity_reason}; {msg}"
        elif identity_key is not None and identity_key != self._profile_key:
            msg = "profile identity: profile.id does not match the snapshot profile_key"
            identity_reason = msg if identity_reason is None else f"{identity_reason}; {msg}"

        anomalies = []
        if fallback_reason is not None:
            if chosen is not None:
                anomalies.append(f"{fallback_reason}; restored last intact snapshot {BACKUP_FILE}")
            else:
                anomalies.append(f"{fallback_reason}; recovered intact journal prefix")
        if corruption:
            anomalies.append(corruption)
        if identity_reason:
            anomalies.append(identity_reason)
        if chosen is not None and chosen["locked"]:
            self._locked = True
            self._lock_reason = chosen["locked_reason"] or "profile was locked"
        if anomalies:
            self._locked = True
            self._lock_reason = "; ".join(anomalies)

        if journal_missing:
            try:
                fd = os.open(self.journal_path, os.O_WRONLY | os.O_CREAT, 0o600)
                try:
                    os.fsync(fd)
                finally:
                    os.close(fd)
            except OSError as exc:
                self._locked = True
                self._lock_reason = f"could not create journal: {exc}"

        if self._journal_fd is None:
            try:
                self._journal_fd = os.open(self.journal_path, os.O_WRONLY | os.O_APPEND, 0o600)
                self._journal_size = os.fstat(self._journal_fd).st_size
            except OSError as exc:
                self._locked = True
                self._lock_reason = f"could not open journal for append: {exc}"

        # A legacy schema-1 snapshot without `ops` is accepted; ops are derived
        # from journal replay. Rewrite it with ops only when replay found any.
        ops_need_write = (
            snapshot_ops is None
            and chosen is not None
            and bool(hist[snap_records][3])
        )
        needs_write = (
            chosen is None
            or ops_need_write
            or snap_records != processed
            or self._locked != (chosen["locked"] if chosen is not None else False)
            or self._lock_reason != (chosen["locked_reason"] if chosen is not None else None)
            or journal_missing
        )
        if needs_write:
            rotate = bool(chosen is not None and chosen is primary and not anomalies)
            try:
                self._write_snapshot(rotate=rotate)
            except OSError as exc:
                self._locked = True
                self._lock_reason = f"could not persist recovered state: {exc}"

    def _replay_journal(self):
        """Rebuild state from the intact prefix of journal.jsonl.

        Returns (hist, corruption): hist[n] = (sim_ms, elapsed_ms, binding) after
        n records; corruption is None or the first bad line. An unterminated
        trailing append (torn write) was never confirmed and is discarded.
        """
        hist = [(0, 0, None, {})]
        path = self.journal_path
        if not path.exists():
            return hist, None
        data = path.read_bytes()
        last_nl = data.rfind(b"\n")
        if last_nl >= 0:
            complete = data[: last_nl + 1]
            tail = data[last_nl + 1:]
            raw_lines = complete.split(b"\n")[:-1]
        else:
            complete = b""
            tail = data
            raw_lines = []
        corruption = None
        for idx, raw in enumerate(raw_lines):
            try:
                record = parse_message(raw.decode("utf-8"))
                if not record.is_world_event:
                    raise JournalError(f"line {idx + 1} is not a world event")
            except (UnicodeDecodeError, ContractError, JournalError) as exc:
                corruption = f"journal line {idx + 1} is corrupt: {exc}"
                break
            try:
                self._validate_next(record)
            except JournalError as exc:
                corruption = f"journal line {idx + 1} is inconsistent: {exc}"
                break
            self._commit(record, canonical_record(record), track_delivery=False)
            hist.append((self._sim_ms, self._elapsed_ms,
                         dict(self._binding) if self._binding is not None else None,
                         copy.deepcopy(self._ops)))
        if tail:
            try:
                with open(path, "r+b") as fh:
                    fh.truncate(len(complete))
                    fh.flush()
                    os.fsync(fh.fileno())
            except OSError as exc:
                if corruption is None:
                    corruption = f"could not discard torn journal tail: {exc}"
        return hist, corruption

    def _validate_next(self, record: Message):
        """Validate `record` as the next seq; returns DUPLICATE for a no-op accept."""
        binding = {"world": record.world, "revision": record.revision, "line": record.line}
        if self._binding is not None and binding != self._binding:
            raise JournalError(
                f"foreign binding {binding} does not match journal binding {self._binding}",
                code=ErrorCode.BindingMismatch,
            )
        if record.seq != len(self._records):
            raise JournalError(
                f"gap: expected seq {len(self._records)}, got {record.seq}",
                code=ErrorCode.BadValue,
            )
        if not self._records and (
            record.kind != "tick"
            or record.seq != 0
            or record.from_ms != 0
            or record.sim_ms != 0
        ):
            raise JournalError(
                "start tick required: the first record of a line must be a tick "
                f"with seq 0, from_ms 0 and sim_ms 0; got {record.kind} seq {record.seq} "
                f"from_ms {record.from_ms} sim_ms {record.sim_ms}",
                code=ErrorCode.BadValue,
            )
        if record.from_ms != self._sim_ms:
            raise JournalError(
                f"time break: expected from_ms {self._sim_ms}, got {record.from_ms}",
                code=ErrorCode.BadValue,
            )
        if record.sim_ms < self._sim_ms:
            raise JournalError(
                f"time break: sim_ms {record.sim_ms} precedes {self._sim_ms}",
                code=ErrorCode.BadValue,
            )
        entry = self._ops.get(record.op) if record.kind in ("accept", "progress", "result") else None
        if record.kind == "accept":
            if entry is not None:
                if entry["result_seq"] is not None or entry["status"] == "done":
                    raise JournalError(
                        f"accept for op '{record.op}' after its result was already recorded",
                        code=ErrorCode.ProtocolConflict,
                    )
                if entry["reserved_seq"] is not None:
                    existing = {
                        "base_seq": entry["base_seq"],
                        "action": entry["action"],
                        "frame": entry["frame"],
                        "pose_seq": entry["pose_seq"],
                    }
                    if existing == _accept_content(record):
                        return DUPLICATE
                    raise JournalError(
                        f"conflicting accept for op '{record.op}': a different reservation "
                        "is already recorded",
                        code=ErrorCode.ProtocolConflict,
                    )
                # An op that only has progress so far may still be accepted;
                # the reservation is attached without changing op openness.
        elif record.kind == "progress":
            if entry is not None and (entry["result_seq"] is not None or entry["status"] == "done"):
                raise JournalError(
                    f"progress for op '{record.op}' after its result was already recorded",
                    code=ErrorCode.ProtocolConflict,
                )
        elif record.kind == "result":
            if entry is not None and (entry["result_seq"] is not None or entry["status"] == "done"):
                raise JournalError(
                    f"second result for op '{record.op}': a result is the single end result of an op",
                    code=ErrorCode.ProtocolConflict,
                )
        return None

    def _commit(self, record: Message, text: str, track_delivery: bool = True) -> None:
        if self._binding is None:
            self._binding = {
                "world": record.world,
                "revision": record.revision,
                "line": record.line,
            }
        self._records.append(text)
        self._elapsed_ms += record.sim_ms - record.from_ms
        self._sim_ms = record.sim_ms
        if record.kind == "accept":
            content = _accept_content(record)
            entry = self._ops.get(record.op)
            if entry is None:
                self._ops[record.op] = {
                    "base_seq": content["base_seq"],
                    "action": content["action"],
                    "frame": content["frame"],
                    "pose_seq": content["pose_seq"],
                    "reserved_seq": record.seq,
                    "result_seq": None,
                    "status": "reserved",
                }
            elif entry["reserved_seq"] is None:
                # progress seen before accept: attach the reservation, stay open
                entry.update(content)
                entry["reserved_seq"] = record.seq
        elif record.kind == "progress":
            entry = self._ops.get(record.op)
            if entry is None:
                self._ops[record.op] = {
                    "base_seq": None,
                    "action": None,
                    "frame": None,
                    "pose_seq": None,
                    "reserved_seq": None,
                    "result_seq": None,
                    "status": "open",
                }
            elif entry["status"] != "done":
                entry["status"] = "open"
        elif record.kind == "result":
            entry = self._ops.get(record.op)
            if entry is None:
                self._ops[record.op] = {
                    "base_seq": None,
                    "action": None,
                    "frame": None,
                    "pose_seq": None,
                    "reserved_seq": None,
                    "result_seq": record.seq,
                    "status": "done",
                }
            else:
                entry["result_seq"] = record.seq
                entry["status"] = "done"
        if track_delivery and record.kind == "result":
            # Only an end result opens a delivery; ticks and progress never wait
            # for an acknowledgement.
            self._pending_acks.append(record.seq)

    def _capture(self):
        return (
            len(self._records),
            self._sim_ms,
            self._elapsed_ms,
            list(self._pending_acks),
            dict(self._binding) if self._binding is not None else None,
            copy.deepcopy(self._ops),
        )

    def _restore(self, saved) -> None:
        count, sim_ms, elapsed_ms, pending, binding, ops = saved
        del self._records[count:]
        self._sim_ms = sim_ms
        self._elapsed_ms = elapsed_ms
        self._pending_acks = pending
        self._binding = binding
        self._ops = ops

    def _lock_and_raise(self, message: str, code: str | None = None):
        self._locked = True
        self._lock_reason = message
        try:
            self._write_snapshot()
        except OSError:
            pass
        raise JournalError(message, code=code)

    # --- public operations ---

    def apply_world_event(self, record):
        """Apply one confirmed world event (result | progress | tick | accept).

        Returns "applied" for the next gap-free record, or "duplicate" when the
        same seq with identical content is already stored (no state change at
        all). For `accept`, an identical repeat reservation for the same op is
        also "duplicate". A conflict, gap, time break or foreign binding raises
        JournalError and locks the journal. Time adds exactly (sim_ms - from_ms),
        once. The fsync'd journal line is the commit point.
        """
        with self._rlock:
            self._require_active()
            return self._apply_world_event_locked(record)

    def _apply_world_event_locked(self, record):
        if self._locked:
            raise JournalLockedError(f"journal is locked: {self._lock_reason}")
        msg, text = _coerce_record(record)
        count = len(self._records)
        if msg.seq < count:
            if self._records[msg.seq] == text:
                return DUPLICATE
            self._lock_and_raise(
                f"conflicting content for seq {msg.seq}: a different record is already stored",
                ErrorCode.ProtocolConflict,
            )
        if msg.seq > count:
            self._lock_and_raise(
                f"gap: expected seq {count}, got {msg.seq}", ErrorCode.BadValue
            )
        try:
            duplicate = self._validate_next(msg)
        except JournalError as exc:
            self._lock_and_raise(str(exc), exc.code)
        if duplicate:
            return DUPLICATE

        saved = self._capture()
        try:
            self._append_journal(text + "\n")
        except _JournalPoisoned as exc:
            # The journal file is no longer the file this writer owns or the
            # partial line could not be rolled back: restore memory and lock.
            self._restore(saved)
            self._lock_and_raise(str(exc), ErrorCode.InvalidState)
        except JournalError:
            self._restore(saved)
            raise
        except OSError as exc:
            # Append failure was rolled back (truncated + fsync'd) by
            # _append_journal: no phantom record, journal stays writable.
            self._restore(saved)
            raise JournalError(f"could not persist journal: {exc}") from exc

        # Commit point passed: the fsync'd journal line is durable. From here
        # on the record is applied even if updating the snapshot cache fails.
        self._commit(msg, text)
        try:
            self._write_snapshot()
        except OSError as exc:
            raise JournalError(
                f"journal record committed but snapshot update failed: {exc}"
            ) from exc
        return APPLIED

    def ack_for(self, seq: int) -> dict:
        """Binding an acknowledgement for the result record `seq` has to carry.

        Only `result` records are delivery receipts that need an acknowledgement;
        ticks and progress have no delivery and are rejected with BadValue.
        """
        if type(seq) is not int or seq < 0 or seq >= len(self._records):
            raise JournalError(f"no record with seq {seq!r}", code=ErrorCode.BadValue)
        record = parse_message(self._records[seq])
        if record.kind != "result":
            raise JournalError(
                f"record seq {seq} is a {record.kind}, not a result; only results wait for an ack",
                code=ErrorCode.BadValue,
            )
        binding = self._binding
        return {
            "world": binding["world"],
            "revision": binding["revision"],
            "line": binding["line"],
            "seq": seq,
            "op": record.op,
        }

    def apply_ack(self, message):
        """Close the open result delivery for an acknowledged result.

        An acknowledgement only closes delivery: it adds no time, creates no
        record and does not unlock anything. Session and generation may differ
        from the original delivery (ack after reconnect); world, revision, line,
        seq and op must match. Re-acknowledging a closed delivery is a no-op.
        """
        with self._rlock:
            self._require_active()
            return self._apply_ack_locked(message)

    def _apply_ack_locked(self, message):
        if self._locked:
            raise JournalLockedError(f"journal is locked: {self._lock_reason}")
        msg = _coerce_ack(message)
        seq = msg.seq
        expected = self.ack_for(seq)
        if (msg.world, msg.revision, msg.line) != (
            expected["world"], expected["revision"], expected["line"]
        ):
            raise JournalError(
                "ack binding differs from the journal binding",
                code=ErrorCode.BindingMismatch,
            )
        if msg.op != expected["op"]:
            raise JournalError(
                f"ack op '{msg.op}' does not match recorded op '{expected['op']}' for seq {seq}",
                code=ErrorCode.ProtocolConflict,
            )
        if seq not in self._pending_acks:
            return ALREADY_CLOSED
        saved_pending = list(self._pending_acks)
        self._pending_acks.remove(seq)
        try:
            self._write_snapshot()
        except OSError as exc:
            self._pending_acks = saved_pending
            self._locked = True
            self._lock_reason = f"could not persist acknowledgement: {exc}"
            raise JournalError(f"could not persist acknowledgement: {exc}") from exc
        return CLOSED

    def reconcile(self, after_seq: int):
        """Return the records missing after `after_seq`, in sequence order.

        Independently of `after_seq`, every unacknowledged result whose seq is
        at or before `after_seq` is appended again at the end (in seq order) so
        a lost ack can be detected and repeated even after later ticks were
        stored. `after_seq` ahead of the journal raises JournalError and locks
        the journal.
        """
        with self._rlock:
            self._require_active()
            return self._reconcile_locked(after_seq)

    def _reconcile_locked(self, after_seq: int):
        if self._locked:
            raise JournalLockedError(f"journal is locked: {self._lock_reason}")
        if type(after_seq) is not int or after_seq < 0:
            raise JournalError("after_seq must be a non-negative integer", code=ErrorCode.BadValue)
        last = len(self._records) - 1
        if after_seq > last:
            self._lock_and_raise(
                f"reconcile after_seq {after_seq} is ahead of the journal (last seq {last})",
                ErrorCode.ReconcileConflict,
            )
        missing = [
            parse_message(self._records[seq])
            for seq in range(after_seq + 1, len(self._records))
        ]
        for seq in self._pending_acks:
            if seq <= after_seq:
                missing.append(parse_message(self._records[seq]))
        return missing

    # --- persistence ---

    def _snapshot_payload(self) -> dict:
        """Public snapshot view: always reports `ops` (fresh copy)."""
        payload = self._snapshot_base_payload()
        payload["ops"] = copy.deepcopy(self._ops)
        return payload

    def _snapshot_base_payload(self) -> dict:
        return {
            "schema": SNAPSHOT_SCHEMA,
            "profile_key": self._profile_key,
            "locked": self._locked,
            "locked_reason": self._lock_reason,
            "binding": dict(self._binding) if self._binding is not None else None,
            "records": len(self._records),
            "pending_acks": list(self._pending_acks),
            "sim_ms": self._sim_ms,
            "elapsed_ms": self._elapsed_ms,
        }

    def _snapshot_disk_payload(self) -> dict:
        """On-disk payload: omit `ops` while empty (schema-1 compatibility)."""
        payload = self._snapshot_base_payload()
        if self._ops:
            payload["ops"] = copy.deepcopy(self._ops)
        return payload

    def _write_snapshot(self, rotate: bool = True) -> None:
        """Atomically replace snapshot/profile.json (temp + fsync + os.replace)."""
        self._require_active()
        snap_dir = self.snapshot_path.parent
        snap_dir.mkdir(parents=True, exist_ok=True)
        path = self.snapshot_path
        tmp = path.with_name(path.name + ".tmp")
        payload = json.dumps(self._snapshot_disk_payload(), indent=2, sort_keys=True) + "\n"
        with open(tmp, "w", encoding="utf-8") as fh:
            fh.write(payload)
            fh.flush()
            os.fsync(fh.fileno())
        if rotate and path.exists() and _read_snapshot_file(path) is not None:
            bak = self.backup_path
            bak_tmp = bak.with_name(bak.name + ".tmp")
            with open(bak_tmp, "wb") as fh:
                fh.write(path.read_bytes())
                fh.flush()
                os.fsync(fh.fileno())
            os.replace(bak_tmp, bak)
        os.replace(tmp, path)
        _fsync_dir(snap_dir)

    def _append_journal(self, line: str) -> None:
        """Append one fsync'd line through the owned journal fd.

        The fd is opened O_APPEND at create/open time. The path must still name
        the same inode; a missing/replaced journal raises _JournalPoisoned so
        the writer locks instead of writing to an orphaned inode or recreating
        an empty journal. On write/fsync failure the partial line is truncated
        back to the previous size and fsync'd, then a plain JournalError is
        raised (the journal stays unlocked so a retry can succeed).
        """
        self._require_active()
        fd = self._journal_fd
        if fd is None:
            raise _JournalPoisoned(f"journal {self.journal_path} is not open")
        try:
            path_st = os.stat(self.journal_path)
            fd_st = os.fstat(fd)
        except OSError as exc:
            raise _JournalPoisoned(
                f"journal {self.journal_path} is unavailable: {exc}"
            ) from exc
        if (path_st.st_dev, path_st.st_ino) != (fd_st.st_dev, fd_st.st_ino):
            raise _JournalPoisoned(
                f"journal {self.journal_path} was replaced or removed underneath the writer"
            )
        if self._journal_size is not None and fd_st.st_size != self._journal_size:
            raise _JournalPoisoned(
                f"journal {self.journal_path} changed size underneath the writer "
                f"(expected {self._journal_size}, found {fd_st.st_size})"
            )
        start = fd_st.st_size
        data = line.encode("utf-8")
        try:
            view = memoryview(data)
            while view:
                written = os.write(fd, view)
                if written <= 0:
                    raise OSError("short write to journal")
                view = view[written:]
            os.fsync(fd)
            self._journal_size = start + len(data)
        except OSError as exc:
            try:
                os.ftruncate(fd, start)
                os.fsync(fd)
            except OSError as rollback_exc:
                raise _JournalPoisoned(
                    f"journal append failed ({exc}) and the partial line could not be "
                    f"rolled back ({rollback_exc}); locking"
                ) from exc
            self._journal_size = start
            raise JournalError(
                f"could not append journal record: {exc}"
            ) from exc


# --- snapshot validation and record coercion ---

_SNAPSHOT_KEYS = frozenset({
    "schema", "profile_key", "locked", "locked_reason", "binding",
    "records", "pending_acks", "sim_ms", "elapsed_ms", "ops",
})
_LEGACY_SNAPSHOT_KEYS = frozenset({
    "schema", "profile_key", "locked", "locked_reason", "binding",
    "records", "pending_acks", "sim_ms", "elapsed_ms",
})
_BINDING_KEYS = frozenset({"world", "revision", "line"})
_OP_KEYS = frozenset({
    "base_seq", "action", "frame", "pose_seq", "reserved_seq", "result_seq", "status",
})
_OP_STATUSES = ("reserved", "open", "done")


def _is_nonneg_int(value) -> bool:
    return type(value) is int and value >= 0


def _valid_ops(ops, records: int) -> bool:
    if not isinstance(ops, dict):
        return False
    for op, entry in ops.items():
        if not is_valid_id(op) or not isinstance(entry, dict):
            return False
        if frozenset(entry.keys()) != _OP_KEYS:
            return False
        status = entry["status"]
        if status not in _OP_STATUSES:
            return False
        reserved = entry["reserved_seq"]
        result = entry["result_seq"]
        if reserved is not None and (not _is_nonneg_int(reserved) or reserved >= records):
            return False
        if result is not None and (not _is_nonneg_int(result) or result >= records):
            return False
        if (status == "done") != (result is not None):
            return False
        if status == "reserved" and reserved is None:
            return False
        if reserved is None:
            if any(entry[key] is not None for key in ("base_seq", "action", "frame", "pose_seq")):
                return False
        else:
            if not _is_nonneg_int(entry["base_seq"]):
                return False
            if not isinstance(entry["action"], dict):
                return False
            if not is_valid_id(entry["frame"]):
                return False
            if not _is_nonneg_int(entry["pose_seq"]):
                return False
    return True


def _valid_snapshot(obj) -> bool:
    if not isinstance(obj, dict):
        return False
    keys = frozenset(obj.keys())
    if keys == _LEGACY_SNAPSHOT_KEYS:
        has_ops = False
    elif keys == _SNAPSHOT_KEYS:
        has_ops = True
    else:
        return False
    if type(obj["schema"]) is not int or obj["schema"] != SNAPSHOT_SCHEMA:
        return False
    # A malformed/empty profile key is structurally readable so load can lock
    # with a profile-identity reason and persist that lock instead of treating
    # the snapshot as missing (which could silently reset to backup/empty).
    if not isinstance(obj["profile_key"], str):
        return False
    if type(obj["locked"]) is not bool:
        return False
    if obj["locked_reason"] is not None and not isinstance(obj["locked_reason"], str):
        return False
    if not obj["locked"] and obj["locked_reason"] is not None:
        return False
    binding = obj["binding"]
    if binding is not None:
        if not isinstance(binding, dict) or frozenset(binding.keys()) != _BINDING_KEYS:
            return False
        if not all(is_valid_id(binding[key]) for key in _BINDING_KEYS):
            return False
    records = obj["records"]
    if type(records) is not int or records < 0:
        return False
    for key in ("sim_ms", "elapsed_ms"):
        if type(obj[key]) is not int or obj[key] < 0:
            return False
    pending = obj["pending_acks"]
    if not isinstance(pending, list):
        return False
    if any(type(seq) is not int or seq < 0 or seq >= records for seq in pending):
        return False
    if pending != sorted(set(pending)):
        return False
    if has_ops and not _valid_ops(obj["ops"], records):
        return False
    return True


def _read_snapshot_file(path: Path):
    try:
        obj = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError, UnicodeDecodeError):
        return None
    if not _valid_snapshot(obj):
        return None
    if "ops" not in obj:
        obj = dict(obj)
        obj["ops"] = None  # legacy schema-1 snapshot: ops unspecified, derive from replay
    return obj


def _snapshot_matches(snap: dict, hist) -> bool:
    records = snap["records"]
    if records >= len(hist):
        return False
    sim_ms, elapsed_ms, binding, ops = hist[records]
    if snap["sim_ms"] != sim_ms or snap["elapsed_ms"] != elapsed_ms:
        return False
    if snap["binding"] != binding:
        return False
    if snap["ops"] is not None and snap["ops"] != ops:
        return False
    return all(seq < records for seq in snap["pending_acks"])


def _read_profile_id(path: Path):
    """Read profile.id: returns (state, key) with state missing|valid|invalid.

    Format: exactly one line `<valid id>\n` (UTF-8/ASCII). Anything else,
    including an empty file, extra lines or a missing trailing newline, is
    malformed; load then locks with a profile-identity reason.
    """
    try:
        raw = path.read_bytes()
    except FileNotFoundError:
        return "missing", None
    except OSError:
        return "invalid", None
    try:
        text = raw.decode("utf-8")
    except UnicodeDecodeError:
        return "invalid", None
    if not text.endswith("\n") or text.count("\n") != 1:
        return "invalid", None
    key = text[:-1]
    if not is_valid_id(key):
        return "invalid", None
    return "valid", key


def _write_profile_id(path: Path, key: str) -> None:
    """Write profile.id once (O_EXCL), fsync the file and its directory."""
    data = (key + "\n").encode("ascii")
    fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
    try:
        view = memoryview(data)
        while view:
            written = os.write(fd, view)
            if written <= 0:
                raise OSError("short write to profile.id")
            view = view[written:]
        os.fsync(fd)
    finally:
        os.close(fd)
    _fsync_dir(path.parent)


def _accept_content(record: Message) -> dict:
    """Reservation content of an accept record (identity for duplicate accepts)."""
    return {
        "base_seq": record.base_seq,
        "action": message_to_dict(record)["action"],
        "frame": record.frame,
        "pose_seq": record.pose_seq,
    }


def _coerce_record(record) -> tuple[Message, str]:
    if isinstance(record, Message):
        msg = record
    elif isinstance(record, str):
        try:
            msg = parse_message(record)
        except ContractError as exc:
            raise JournalError(
                f"record is not a valid contract message: {exc}", code=exc.code
            ) from None
    else:
        raise JournalError(
            "record must be a contract message or JSON text", code=ErrorCode.WrongType
        )
    if not msg.is_world_event:
        raise JournalError(
            f"record type '{msg.kind}' is not a world event "
            "(result | progress | tick | accept)",
            code=ErrorCode.BadValue,
        )
    try:
        text = canonical_record(msg)
    except (KeyError, TypeError, ValueError, AttributeError) as exc:
        raise JournalError(
            f"record is not a valid contract message: {exc}", code=ErrorCode.WrongType
        ) from None
    try:
        stored = parse_message(text)
    except ContractError as exc:
        raise JournalError(
            f"record is not a valid contract message: {exc}", code=exc.code
        ) from None
    return stored, text


def _coerce_ack(message) -> Message:
    if isinstance(message, Message):
        msg = message
    elif isinstance(message, str):
        try:
            msg = parse_message(message)
        except ContractError as exc:
            raise JournalError(
                f"ack is not a valid contract message: {exc}", code=exc.code
            ) from None
    else:
        raise JournalError(
            "ack must be a contract message or JSON text", code=ErrorCode.WrongType
        )
    if msg.kind != "ack":
        raise JournalError(f"expected an ack message, got '{msg.kind}'", code=ErrorCode.WrongType)
    return msg
