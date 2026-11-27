"""Locate the earliest observed discrepancy between one pinned TradingFlow book and the local LEAN ledger."""
import argparse
from collections import Counter, defaultdict
import csv
from datetime import datetime, timezone, timedelta
from decimal import Decimal, ROUND_HALF_EVEN
import hashlib
import json
from pathlib import Path
from verify_bars import verify


def digest(path):
    """Hash bytes before using an external result or manifest as a reference."""
    with path.open("rb") as f:
        return hashlib.file_digest(f, "sha256").hexdigest()


def read(path):
    """Read decimal JSON without binary float conversion."""
    return json.loads(path.read_bytes(), parse_float=Decimal)


def rows(path):
    """Preserve source order for multiple partial fills in a single bar."""
    return [json.loads(s, parse_float=Decimal) for s in path.read_text(encoding="utf-8-sig").splitlines() if s.strip()]


def utc(value):
    """Normalize equivalent UTC and offset-stamped timestamps before comparing bars."""
    ts = datetime.fromisoformat(value)
    if ts.utcoffset() is None:
        raise ValueError("Unqualified timestamp: " + value)
    return ts.astimezone(timezone.utc)


def cents(n):
    """Round independently once per reported currency amount."""
    return Decimal(n).quantize(Decimal(".01"), rounding=ROUND_HALF_EVEN)


def grouped(fills, native):
    """Group fills by a portable bar/side/role key, without comparing engine-specific order IDs."""
    result = defaultdict(list)
    for x in fills:
        if native:
            when = utc(x["fillBarStartUtc"])
            side, role = x["side"].lower(), x["role"].lower()
            if side not in {"buy","sell"} or role not in {"entry","exit"}:
                raise ValueError("Unknown fill role or side: " + str((role,side)))
            key = (when, x["symbol"], side, role)
            reason=x["reason"].split(";")[0]
            values = (abs(x["quantity"]), Decimal(x["price"]), cents(x["totalFee"]),
                      "entry_next_open_market" if reason=="next_open" else reason, x["positionQuantity"],utc(x["fillTimeUtc"]))
        else:
            key = (utc(x["source"]["SourceIntervalStartUtc"]), x["Ticker"], "buy" if x["IsBuy"] else "sell",
                   "entry" if x["IsEntry"] else "exit")
            values = (x["Quantity"], Decimal(x["Price"]), cents(x["Fees"]),
                      x["source"]["Reason"].split(";")[0], x["source"]["ResultingPositionQuantity"],utc(x["source"]["OccurredAtUtc"]))
        result[key].append((values, x))
    return result


def published(result,reference,kind):
    """Read the exact subsidiary ledger named and hashed by the verified result."""
    matches=[r for r in result["ArtifactReferences"] if r["Kind"]==kind]
    if len(matches)!=1 or not matches[0]["Complete"]:
        raise ValueError("Missing unique complete "+kind+" reference")
    item=matches[0]
    path=(reference.parent/item["Path"]).resolve()
    if not path.is_relative_to(reference.parent.resolve()) or digest(path)!=item["Sha256"].lower():
        raise ValueError("Published artifact digest or path mismatch: "+kind)
    records=read(path)
    if len(records)!=item["RecordCount"]:
        raise ValueError("Published record count mismatch: "+kind)
    return records


def attach_execution_audit(fills,audit):
    """Join each booked fill to its independent audit by parent, symbol, processing time, quantity and economics."""
    index=defaultdict(list)
    for event in audit:
        d=json.loads(event.get("EvidenceJson") or "{}",parse_float=Decimal)
        if (d.get("LastFillQuantity") or 0)>0:
            k=(event["ReferenceId"],d["Symbol"],utc(d["OccurredAtUtc"]),d["LastFillQuantity"],d["FillPrice"],d["Fees"])
            index[k].append(d)
    linked=[]
    for f in fills:
        k=(f["CandidateId"],f["Ticker"],utc(f["TimestampUtc"]),f["Quantity"],f["Price"],f["Fees"])
        pending=index[k]
        if len(pending)!=1:
            raise ValueError("Ambiguous or missing audit record for a portfolio fill")
        source=pending.pop()
        if not source.get("SourceIntervalStartUtc"):
            raise ValueError("No published source bar for a fill")
        linked.append(dict(f,source=source))
    if any(index.values()):
        raise ValueError("Audit contains unmatched economic executions")
    return linked


def compare(reference, expected, inputs, run):
    """Require shared data lineage and produce bar-level, daily and final-cash evidence."""
    if digest(reference) != expected.lower():
        raise ValueError("Reference result hash mismatch")
    ref = read(reference)
    source = read(inputs / "input.json")
    receipt = read(run / "comparison-run.json")
    if (receipt["status"] != "completed" or source["kind"] != "TradingFlow prepared book" or
            receipt["inputManifestSha256"].lower() != digest(inputs / "input.json") or
            ref["PreparedMarketData"]["SnapshotSha256"] != source["snapshotSha256"] or
            receipt["preparedSnapshotSha256"] != source["snapshotSha256"] or
            source["bookId"].lower() != reference.parent.parent.name.lower().replace("-","")):
        raise ValueError("Reference, selected book and completed LEAN run must identify the same published inputs")
    for name, sha in source["files"].items():
        if digest(inputs / name) != sha.lower():
            raise ValueError("Changed exported data: " + name)
    native_path = run / "OrbComparisonAlgorithm.json"
    if digest(native_path) != receipt["nativeResultSha256"].lower():
        raise ValueError("Native result changed")
    native_closed = len(read(native_path)["totalPerformance"]["closedTrades"])
    for name,sha in receipt["artifacts"].items():
        if digest(run/name)!=sha.lower():
            raise ValueError("LEAN output artifact changed: "+name)
    recorded=rows(run/"fills.jsonl")
    order_events=[e for e in read(run/"OrbComparisonAlgorithm-order-events.json") if e.get("fillQuantity")]
    epoch = datetime(1970, 1, 1, tzinfo=timezone.utc)
    native_fill_keys = Counter(
        (e["orderId"], e["symbolValue"], e["fillQuantity"], e["fillPrice"], e.get("orderFeeAmount", 0),
         e["message"], e["status"].lower(), epoch + timedelta(microseconds=int(e["time"] * 1_000_000)))
        for e in order_events)
    observed_fill_keys = Counter(
        (e["orderId"], e["symbol"], e["quantity"] if e["side"] == "buy" else -e["quantity"],
         e["price"], e["totalFee"], e["reason"], e["status"].lower(), utc(e["leanEventTimeUtc"]))
        for e in recorded)
    if native_fill_keys!=observed_fill_keys:
        raise ValueError("Fill ledger differs from the native LEAN order events")
    if not ref["EconomicResultsComplete"] or not ref["UnifiedPortfolio"]["EconomicResultsComplete"]:
        raise ValueError("Reference economics incomplete")
    state = ref["UnifiedPortfolio"]["PortfolioState"]
    input_parity = verify(inputs,run)
    linked=attach_execution_audit(state["Fills"],published(ref,reference,"unified_portfolio_execution"))
    left, right = grouped(linked, False), grouped(recorded, True)
    events=rows(run/"events.jsonl")
    signals=[e for e in events if e["event"]=="signal"]
    accepted=state["AdmittedOrders"]
    reference_signals=Counter((x["Ticker"],utc(x["EntryTimestampUtc"]),x["Direction"].lower(),x["RequestedQuantity"],x["ReferencePrice"]) for x in accepted)
    lean_signals=Counter((x["symbol"],utc(x["timeUtc"]),"long" if x["long"] else "short",x["quantity"],x["price"]) for x in signals)
    mismatches = Counter()
    earliest = None
    economic_matches=0
    exact_fee_matches=0
    for key in sorted(left.keys() | right.keys()):
        a,b = left.get(key, []),right.get(key, [])
        if [x[0][:3] for x in a] == [x[0][:3] for x in b]:
            economic_matches+=len(a)
            exact_fee_matches+=sum(x[1]["Fees"]==y[1]["totalFee"] for x,y in zip(a,b))
        if [x[0] for x in a] == [x[0] for x in b]:
            continue
        kind = ("missing_lean_fill" if not b else "extra_lean_fill" if not a else
                "fill_count" if len(a) != len(b) else "reason_position_or_modeled_time" if [x[0][:3] for x in a]==[x[0][:3] for x in b] else "quantity_price_or_fee")
        mismatches[kind] += 1
        if earliest is None:
            ts, symbol, side, role = key
            with (inputs / (symbol+".5m.csv")).open(newline="") as f:
                previous = [bar for bar in csv.DictReader(f) if ts-timedelta(minutes=15) <= utc(bar["timeUtc"]) <= ts]
            preceding = [e for e in events if e["symbol"] == symbol and utc(e["timeUtc"]) <= ts+timedelta(minutes=5)]
            earliest = dict(timeUtc=ts.isoformat(), symbol=symbol, side=side, role=role, reason=kind,
                            tradingFlow=[x[1] for x in a], lean=[x[1] for x in b], bars=previous, leanEvents=preceding[-4:])
    tf_days = {r["SessionDate"]:r for r in state["Sessions"]}
    lean_sessions = [r for r in rows(run/"sessions.jsonl") if source["start"] <= r["session"] < source["end"]]
    lean_days = {r["session"]:r for r in lean_sessions}
    if len(lean_days) != len(lean_sessions) or len(tf_days) != len(state["Sessions"]):
        raise ValueError("Duplicate session records")
    daily = []
    for day in sorted(tf_days.keys() | lean_days.keys()):
        a,b = tf_days.get(day),lean_days.get(day)
        comparable = bool(a and b and a["Equity"] is not None and b.get("comparable") and b.get("equity") is not None)
        same = comparable and cents(a["Cash"]) == cents(b["cash"]) and cents(a["Equity"]) == cents(b["equity"])
        daily.append(dict(session=day,comparable=comparable,matches=same,tradingFlow=a and a["Equity"],lean=b and b["equity"]))
    return dict(referenceSha256=expected, snapshotSha256=source["snapshotSha256"],bookId=source["bookId"], inputParity=input_parity,
                tradingFlowFills=len(state["Fills"]),leanFills=sum(map(len,right.values())),
                tradingFlowClosedTrades=state["ClosedTradeCount"],leanClosedTrades=native_closed,fillMismatchGroups=dict(mismatches),
                matchedEconomicFills=economic_matches, matchedNativeFeePrecision=exact_fee_matches, verifiedNativeFills=len(order_events),
                matchedAcceptedSignals=sum((reference_signals & lean_signals).values()),
                tradingFlowAcceptedSignals=len(accepted),leanAcceptedSignals=len(signals),
                firstFillDifference=earliest,sessionComparison=daily,
                disposition=("divergence" if earliest or reference_signals!=lean_signals or native_closed!=state["ClosedTradeCount"] or any(d["comparable"] and not d["matches"] for d in daily)
                             else "inconclusive" if not daily or not all(d["comparable"] for d in daily) or not left
                             else "reported fills and daily balances match"),
                limitations="Bars use the execution audit's SourceIntervalStartUtc. Accepted signals compare timing, direction, sizing and reference price. All raw rejected hypotheses, per-fee components and intrabar cash are outside these reconciled fields.")


if __name__ == "__main__":
    parser=argparse.ArgumentParser(description=__doc__)
    for key in ("reference","result_sha256","inputs","run","output"):
        parser.add_argument(key, type=str if key=="result_sha256" else Path)
    args=parser.parse_args()
    report=compare(args.reference,args.result_sha256,args.inputs,args.run)
    with args.output.open("x",encoding="utf-8") as f:
        json.dump(report,f,default=str,indent=2)
    print(report["disposition"],"—",report["tradingFlowFills"],"TradingFlow fills,",report["leanFills"],"LEAN fills")
