"""Read-only projection from *confirmed own* LifeJournal records."""
from __future__ import annotations

import hashlib
from collections import deque
from alpha_life.contract import message_to_dict
from alpha_life.journal import canonical_record


def fingerprint(record):
    return hashlib.sha256(canonical_record(record).encode("utf-8")).hexdigest()


def reference(accept, result):
    return {"accept_seq": accept.seq, "result_seq": result.seq,
            "accept_sha256": fingerprint(accept), "result_sha256": fingerprint(result)}


def matching_pair(accept, result):
    if accept is None or result is None or accept.kind != "accept" or result.kind != "result":
        return False
    return (accept.seq < result.seq and
            all(getattr(accept, field) == getattr(result, field)
                for field in ("op", "session", "generation", "frame", "base_seq", "world", "line", "revision")))


class ExperienceIndex:
    """Only results of an action actually proposed by the learning policy.

    Scans existing immutable records once and subsequently only new records.
    No extra world journal, no invented result, no ACK mutation. Context is bounded.
    """
    def __init__(self, journal, store, limit=12):
        self.journal, self.store = journal, store
        self.cursor = -1
        self.pending = None
        self.recent = deque(maxlen=limit)

    def update(self):
        for seq in range(self.cursor + 1, self.journal.last_seq + 1):
            record = self.journal.record_at(seq)
            if record.kind == "accept":
                self.pending = record
            elif record.kind == "result":
                accept, self.pending = self.pending, None
                if matching_pair(accept, record):
                    decision = self.store.own_decision(accept)
                    if decision is not None:
                        a, r = message_to_dict(accept), message_to_dict(record)
                        self.recent.append({
                            "id": record.seq, "sim_ms": record.sim_ms,
                            "action": a["action"], "status": record.status,
                            "sensed": r.get("sensed", {}),
                            "seen_hypothesis": decision["seen"],
                            "used_skill": decision["used_skill"],
                            "_ref": reference(accept, record),
                        })
            self.cursor = seq

    def context(self):
        return [{k:v for k,v in item.items() if k != "_ref"} for item in self.recent]

    def references(self):
        return {item["id"]: item["_ref"] for item in self.recent}

    @property
    def latest(self):
        return self.recent[-1]["id"] if self.recent else -1
