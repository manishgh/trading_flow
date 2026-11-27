"""Locate the scheduled October Group 2 job and its journal-selected inputs, without starting a job."""
import argparse
import hashlib
import json
from pathlib import Path
import sqlite3
from uuid import UUID


def checked_json(path, expected):
    data = Path(path).read_bytes()
    if hashlib.sha256(data).hexdigest() != expected.lower():
        raise ValueError(f"Digest mismatch for {path}")
    return json.loads(data)


def locate(db, chain):
    plan, = [p for p in chain["plans"] if p["planId"] == 63064]
    if plan["planSha256"] != "8e6c0f77f75630d3f580286de149e4bcf0649669fc4dbfdcdc58cb02acc2cee1":
        raise ValueError("Scheduled plan 63064 has changed")
    ids = [str(UUID(e["jobId"])) for e in plan["executions"]]
    jobs = db.execute(
        "select Id, Status, RequestJson, ResultReference from Jobs "
        "where lower(Id) in (select value from json_each(?))", (json.dumps(ids),)).fetchall()
    if not jobs:
        return {"planId": 63064, "group": 2, "status": "waiting_for_plan_jobs"}
    matches = []
    for job in jobs:
        request = json.loads(job["RequestJson"])
        cohort = request["workflow"]["cohort"]
        if cohort["planId"] == 63064 and cohort["cohortName"] == "Group 2":
            if sorted(cohort["symbols"]) != ["BKSY", "BXDC", "MRVL", "OUST", "PATH"]:
                raise ValueError("Scheduled Group 2 symbols have changed")
            matches.append((job, request))
    if not matches and len(jobs) < len(ids):
        return {"planId": 63064, "group": 2, "status": "waiting_for_group_2_job"}
    job, request = matches[0] if len(matches) == 1 else (None, None)
    if job is None:
        raise ValueError("Expected one Group 2 job")
    binding = request["preparedMarketData"]
    prepared = checked_json(binding["path"], binding["sha256"])
    book, = [b for b in prepared["books"] if UUID(b["bookId"]) == UUID(job["Id"])]
    status = dict(planId=63064, group=2, jobStatus=job["Status"], bookId=book["bookId"],
                  requestPath=binding["path"], requestSha256=binding["sha256"])
    events = db.execute(
        "select PayloadJson from application_events where StreamName=? and EventType=? order by EventSequence",
        ("backtest-candles:" + prepared["comparisonId"], "backtest.candles.selected"))
    selections = {(e["snapshotPath"], e["snapshotSha256"]) for (payload,) in events
                  if (e := json.loads(payload))["requestSha256"] == binding["sha256"]}
    if not selections:
        return dict(status, status="waiting_for_selected_snapshot")
    if len(selections) != 1:
        raise ValueError("Conflicting snapshot selections for the frozen request")
    path, sha = selections.pop()
    if checked_json(path, sha)["requestSha256"] != binding["sha256"]:
        raise ValueError("Selected snapshot belongs to another request")
    return dict(status, status="snapshot_ready", snapshotPath=path, snapshotSha256=sha,
                publishedResultReference=job["ResultReference"])


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("db", type=Path)
    parser.add_argument("chain", type=Path)
    args = parser.parse_args()
    with sqlite3.connect(args.db.resolve().as_uri() + "?mode=ro", uri=True) as db:
        db.row_factory = sqlite3.Row
        print(json.dumps(locate(db, json.loads(args.chain.read_bytes())), indent=2))
