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
- Events must be world events (`result` | `progress` | `tick`) with seq `0, 1, 2, ...` gap-free, and `from_ms` must equal the previous `sim_ms` (0 before the first record).
- Time: every record adds exactly `sim_ms - from_ms` once to `elapsed_ms`; wall-clock time is never used. No record means no elapsed time.
- Duplicate seq with identical content returns `"duplicate"` and changes nothing. Conflicting content, a gap, a time break or a foreign binding raises `JournalError` and locks the journal (persisted).
- `reconcile(after_seq)` returns all records with `seq > after_seq` in order, and repeats the last record when `after_seq == last_seq` and its delivery is still open (unacknowledged). `after_seq` ahead of the journal raises and locks.
- `ack_for(seq)` returns the binding an ack must carry; an ack only closes delivery (no time, no record, no unlock). Session/generation may change (ack after reconnect).
- Files: `journal.jsonl` (append-only, one canonical JSON record per line, fsync'd), `snapshot/profile.json` (atomic temp + fsync + `os.replace`), `snapshot/profile.json.bak` (last intact snapshot), `writer.lock`.
- Corruption: the last intact version is kept and writes are locked; the service never resets to an empty profile. An unterminated journal tail (append interrupted by a crash) is discarded; any other corrupt line keeps the intact prefix and locks.
- Single writer per profile: `fcntl.flock(LOCK_EX|LOCK_NB)` on `writer.lock`; a second writer raises `WriterLockError`.
