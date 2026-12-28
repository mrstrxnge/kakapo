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

- Binding is `(profile, world, revision, line)`. The first accepted event binds world/revision/line; the profile is identified only by its snapshot key.
- The first record of a line must be a `tick` with `seq` 0, `from_ms` 0 and `sim_ms` 0 (the start tick). Any other first record raises `JournalError` and locks the journal.
- Events must be world events (`result` | `progress` | `tick`) with seq `0, 1, 2, ...` gap-free, and `from_ms` must equal the previous `sim_ms` (0 before the first record).
- Time: every record adds exactly `sim_ms - from_ms` once to `elapsed_ms`; wall-clock time is never used. No record means no elapsed time.
- Op lifecycle: `progress` is only allowed while the op has no result; the first `result` for an op closes it, so a second `result` for the same op or any `progress` after its result raises `JournalError` with code `ProtocolConflict` and locks the journal. A result without prior progress is allowed; ops are independent; `tick` has no op.
- Duplicate seq with identical content returns `"duplicate"` and changes nothing. Conflicting content, a gap, a time break, a start-tick violation or a foreign binding raises `JournalError` and locks the journal (persisted).
- Delivery/ACK: only `result` records open a delivery and wait for an ack. Ticks and progress never appear in `pending_acks`. `ack_for(seq)` is valid only for a result record; a tick, progress or unknown seq raises `JournalError` (`BadValue`). `apply_ack(ack)` only closes an open result delivery (no time, no record, no unlock); world/revision/line/seq/op must match, session/generation may change (ack after reconnect), and it returns `"closed"` or `"already_closed"`.
- `reconcile(after_seq)` returns all records with `seq > after_seq` in order. Independently of `after_seq`, every unacknowledged result whose seq is `<= after_seq` is appended again at the end in seq order, so a lost ack is replayed for comparison even when later ticks were already stored. `after_seq` ahead of the journal raises and locks.
- Immutability: records are stored as canonical JSON text; `record_at(seq)`, `reconcile(...)` and `snapshot()` return fresh objects/copies. Mutating the caller's input message after `apply_world_event` or mutating anything returned never changes stored records, `elapsed_ms`, `last_seq` or later reads.
- Files: `journal.jsonl` (append-only, one canonical JSON record per line, fsync'd), `snapshot/profile.json` (atomic temp + fsync + `os.replace`), `snapshot/profile.json.bak` (last intact snapshot), `writer.lock`.
- Corruption: the last intact version is kept and writes are locked; the service never resets to an empty profile. An unterminated journal tail (append interrupted by a crash) is discarded; any other corrupt line keeps the intact prefix and locks.
- Single writer per profile: `fcntl.flock(LOCK_EX|LOCK_NB)` on `writer.lock` for cross-process exclusion, plus a thread-safe in-process ownership registry keyed by the resolved profile root (flock alone does not reliably refuse same-process writers). While an instance holds a profile open, a second `LifeJournal.create/load/open(root)` in the same process raises `WriterLockError`.
- `close()` is terminal: the instance releases ownership and from then on mutating calls (`apply_world_event`, `apply_ack`, `reconcile`) raise `JournalClosedError` (a subclass of `JournalLockedError`; importable from `alpha_life.journal`) without writing to file or memory. Exiting `with LifeJournal.open(...)` closes terminally; afterwards a new instance may open the same profile. Reads (`record_at`, `snapshot`, `pending_acks`, properties) remain available. Mutating calls on one instance are serialized with a `threading.RLock`, and every persistence helper verifies the instance is still the active owner.
