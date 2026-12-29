#!/usr/bin/env python3
"""Observer-only, read-only view of the resident's skill versions and own outcomes."""
import argparse
import json
import sqlite3
from pathlib import Path
from alpha_life.contract import parse_message,message_to_dict
from alpha_learning.experience import reference,matching_pair


def inspect(root):
    root=Path(root).resolve()
    # Read a coherent SQLite snapshot, then the append-only confirmed prefix.
    db=root/"learning"/"learning.sqlite3"
    marker=json.loads((root/"learning"/"binding.json").read_text())
    if (root/"profile.id").read_text().strip()!=marker["profile"]:
        raise ValueError("foreign profile")
    conn=sqlite3.connect(db.as_uri()+"?mode=ro",uri=True,timeout=1)
    try:
        conn.execute("BEGIN")
        if conn.execute("PRAGMA user_version").fetchone()[0]!=1:
            raise ValueError("incompatible cognitive schema")
        if json.loads(conn.execute("SELECT value FROM binding").fetchone()[0])!=marker:
            raise ValueError("foreign binding")
        decisions=conn.execute("SELECT session,generation,frame,op,base_seq,pose_seq,sim_ms,image_sha256,seen,action,used_skill FROM decisions").fetchall()
        versions=[json.loads(doc) for (doc,) in conn.execute("SELECT doc FROM skill_versions ORDER BY id,version")]
    finally:
        conn.close()
    by_decision={(s,g,f,o):(base,pose,sim,digest,seen,json.loads(action) if action else None,
                            json.loads(used) if used else None)
                 for s,g,f,o,base,pose,sim,digest,seen,action,used in decisions}
    rows=[parse_message(line.decode("utf-8","strict")) for line in (root/"journal.jsonl").read_bytes().split(b"\n")[:-1]]
    accepts={r.op:r for r in rows if r.kind=="accept"}
    own={}
    for result in rows:
        if result.kind!="result":continue
        accept=accepts.get(result.op)
        if not matching_pair(accept,result):continue
        decision=by_decision.get((accept.session,accept.generation,accept.frame,accept.op))
        if decision and (decision[0],decision[1],decision[5])==(accept.base_seq,accept.pose_seq,message_to_dict(accept)["action"]):
            own[result.seq]={"evidence":reference(accept,result),"action":decision[5],
                             "status":result.status,"sensed":message_to_dict(result).get("sensed",{}),
                             "seen_hypothesis":decision[4],"used_skill":decision[6]}
    # Refuse to present unverifiable skill evidence as history.
    for version in versions:
        authored=version["authored"]
        d=by_decision.get(tuple(authored[k] for k in ("session","generation","frame","op")))
        if d is None or (d[0],d[2],d[3])!=(authored["base_seq"],authored["sim_ms"],authored["image_sha256"]):
            raise ValueError("unverifiable skill authorship")
        for ref in version["evidence"]:
            if own.get(ref["result_seq"],{}).get("evidence")!=ref:
                raise ValueError("unverifiable skill evidence")
    return {"binding":marker,"skill_versions":versions,
            "confirmed_own_experiences":len(own),"last_12_experiences":list(own.values())[-12:],
            "recorded_decisions":len(decisions)}


if __name__=="__main__":
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument("--profile-root",required=True)
    print(json.dumps(inspect(p.parse_args().profile_root),ensure_ascii=False,indent=2))
