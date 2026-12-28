# Kakapo Alpha life service (Python core)

Python 3.13, standard library only (no third-party packages).

## Layout

- `alpha_life/strict_json.py` — strict JSON parser mirroring `Assets/Alpha/Contract/StrictJson.cs`
- `alpha_life/contract.py` — wire contract v1 model and validation mirroring `Assets/Alpha/Contract/Messages.cs`
- `alpha_life/journal.py` — durable life journal (`LifeJournal`)
- `tests/` — contract tests against `docs/contract/manifest.json` plus journal tests

## Run tests

```
cd service
python3 -m unittest discover -s tests -v
```

## Contract usage

```python
from alpha_life import ContractError, ErrorCode, parse_message, try_parse_message, message_to_dict

message = parse_message(text)              # raises ContractError(code, detail)
message, error = try_parse_message(text)   # (Message, None) or (None, ContractError)
message.type, message.world, message.seq
message_to_dict(message)                   # full-fidelity dict (same fields as MessageWriter.ToJson)
to_wire(message)                           # compact canonical-order wire JSON string
```

Error codes are the C# `ErrorCode` enum names (`MalformedJson`, `DuplicateKey`, `NonFiniteNumber`, `TooLarge`, `TooDeep`, `UnknownVersion`, `UnknownType`, `UnknownField`, `MissingField`, `WrongType`, `BadValue`, `BindingMismatch`, ...), available as `ErrorCode.*`.

## Journal usage

```python
from alpha_life import LifeJournal, JournalError, JournalLockedError, WriterLockError

journal = LifeJournal.create("/path/to/profile")   # fresh profile: opaque random key only
journal.apply_world_event(record)                  # Message or JSON text -> "applied" | "duplicate"
journal.ack_for(seq)                               # {"world", "revision", "line", "seq", "op"}
journal.apply_ack(ack_message)                     # "closed" | "already_closed"
journal.reconcile(after_seq)                       # [Message, ...] in seq order
journal.close()

journal = LifeJournal.load("/path/to/profile")     # or LifeJournal.open(...)
```

Semantics:

- Binding is `(profile, world, revision, line)`. The first accepted event binds world/revision/line. The profile is identified durably by `profile.id`: an immutable file in the profile root containing one valid id line (`<key>\n`), written once at `create` with fsync + directory fsync and never rewritten. `profile.id` must satisfy `is_valid_id`, must equal the snapshot `profile_key`, and a missing, malformed/empty or mismatching `profile.id` (or malformed snapshot `profile_key`) locks the journal with a profile-identity reason persisted in the snapshot; load never adopts a snapshot key or silently resets.
- The first record of a line must be a `tick` with `seq` 0, `from_ms` 0 and `sim_ms` 0 (the start tick). Any other first record raises `JournalError` and locks the journal.
- Events must be world events (`result` | `progress` | `tick` | `accept`) with seq `0, 1, 2, ...` gap-free, and `from_ms` must equal the previous `sim_ms` (0 before the first record).
- Time: every record (including `accept`) adds exactly `sim_ms - from_ms` once to `elapsed_ms`; wall-clock time is never used. No record means no elapsed time.
- Op lifecycle: `accept` reserves an op durably in the snapshot `ops` map (`op -> {base_seq, action, frame, pose_seq, reserved_seq, result_seq, status}`). `progress` is only allowed while the op has no result; the first `result` for an op closes it, so a second `result` for the same op or any `progress` after its result raises `JournalError` with code `ProtocolConflict` and locks the journal. A result without prior progress and progress without prior accept are still allowed; ops are independent; `tick` has no op. An accept for an op that already has a result locks; a duplicate accept for the same op with identical reservation content (`base_seq`, `action`, `frame`, `pose_seq`) returns `"duplicate"` with no state change; a duplicate accept with different content locks (`ProtocolConflict`). An op that only had progress may still be accepted (the reservation is attached and the op stays open).
- Duplicate seq with identical content returns `"duplicate"` and changes nothing. Conflicting content, a gap, a time break, a start-tick violation or a foreign binding raises `JournalError` and locks the journal (persisted).
- Delivery/ACK: only `result` records open a delivery and wait for an ack. Ticks, progress and accept never appear in `pending_acks`. `ack_for(seq)` is valid only for a result record; a tick, progress, accept or unknown seq raises `JournalError` (`BadValue`). `apply_ack(ack)` only closes an open result delivery (no time, no record, no unlock); world/revision/line/seq/op must match, session/generation may change (ack after reconnect), and it returns `"closed"` or `"already_closed"`.
- `reconcile(after_seq)` returns all records with `seq > after_seq` in order. Independently of `after_seq`, every unacknowledged result whose seq is `<= after_seq` is appended again at the end in seq order, so a lost ack is replayed for comparison even when later ticks were already stored. `after_seq` ahead of the journal raises and locks.
- Immutability: records are stored as canonical JSON text; `record_at(seq)`, `reconcile(...)`, `ops` and `snapshot()` return fresh objects/copies. Mutating the caller's input message after `apply_world_event` or mutating anything returned never changes stored records, `elapsed_ms`, `last_seq` or later reads.
- Files: `journal.jsonl` (append-only, one canonical JSON record per line; the writer keeps an O_APPEND fd open from create/open and checks path inode + size before each append), `profile.id` (immutable identity), `snapshot/profile.json` (atomic temp + fsync + `os.replace`), `snapshot/profile.json.bak` (last intact snapshot), `writer.lock`.
- Snapshot format: schema stays 1. `ops` is an optional field on load; new snapshots include it whenever non-empty (empty ops is omitted on disk for schema-1 key-set compatibility, `snapshot()` always reports it). A legacy snapshot without `ops` loads by deriving ops from journal replay; the journal is authoritative and the snapshot is rewritten with ops if replay found any. A snapshot whose `ops`/timing does not match replay is rejected as stale.
- Commit point and failures: the fsync'd journal line is the single commit point; the snapshot is a cached view written atomically afterwards. A snapshot write failure (including directory fsync failure after replace) surfaces as `JournalError` but never rolls back or loses the committed record — state stays applied and unlocked, and reload reconstructs from the journal. A journal append failure (`OSError` from write/fsync) rolls back in-memory state, truncates the partial line back to the previous size and fsyncs it, and raises `JournalError`; the journal stays unlocked so a retry succeeds. If the journal path disappears, is replaced (inode mismatch) or changes size underneath the writer, append raises `JournalError` and locks instead of recreating an empty journal. Directory fsync failures are never silently ignored: `create` fails with `JournalError`, apply surfaces `JournalError` after commit, and recovery locks.
- Corruption: the last intact version is kept and writes are locked; the service never resets to an empty profile. An unterminated journal tail (append interrupted by a crash) is discarded and writes continue without a lock; any other corrupt or inconsistent journal line keeps the intact prefix, locks the journal (persisted) and recovers from the journal prefix when snapshots are ahead/behind.
- Single writer per profile: `fcntl.flock(LOCK_EX|LOCK_NB)` on `writer.lock` for cross-process exclusion, plus a thread-safe in-process ownership registry keyed by the resolved profile root (flock alone does not reliably refuse same-process writers). While an instance holds a profile open, a second `LifeJournal.create/load/open(root)` in the same process raises `WriterLockError`.
- `close()` is terminal: the instance releases ownership and from then on mutating calls (`apply_world_event`, `apply_ack`, `reconcile`) raise `JournalClosedError` (a subclass of `JournalLockedError`; importable from `alpha_life.journal`) without writing to file or memory. Exiting `with LifeJournal.open(...)` closes terminally; afterwards a new instance may open the same profile. Reads (`record_at`, `snapshot`, `pending_acks`, properties) remain available. Mutating calls on one instance are serialized with a `threading.RLock`, and every persistence helper verifies the instance is still the active owner.
