"""Independently recompute the fingerprint of each bar delivered by LEAN's subscription."""
import csv
from datetime import datetime, timezone
from decimal import Decimal
import hashlib
import json
from pathlib import Path
import sys


def verify(inputs, run):
    """Reject absent streams, duplicates and different price, timestamp, volume or count."""
    manifest=json.loads((inputs/"input.json").read_bytes())
    ingestion=json.loads((run/"ingestion.json").read_bytes())
    return {frame:verify_streams(inputs,manifest["symbols"],ingestion[key],frame)
            for frame,key in (("5m","sources"),("1d","loadedDaily"))}


def verify_streams(inputs,symbols,observed,frame):
    """Check daily history and delivered intraday bars independently of the LEAN parser."""
    by_symbol={item["symbol"]:item for item in observed}
    if len(by_symbol)!=len(observed) or set(by_symbol)!=set(symbols):
        raise ValueError("Delivered symbol set differs from the prepared input")
    result={}
    epoch=datetime(1,1,1,tzinfo=timezone.utc)
    for symbol in symbols:
        h=hashlib.sha256()
        count=0
        with (inputs/(symbol+"."+frame+".csv")).open(newline="") as csvfile:
            for bar in csv.DictReader(csvfile):
                ts=datetime.fromisoformat(bar["timeUtc"])
                delta=ts-epoch
                ticks=(delta.days*86400+delta.seconds)*10_000_000+delta.microseconds*10
                nums=[format(Decimal(bar[col]).normalize(),"f") for col in ("open","high","low","close","volume")]
                h.update(("|".join([bar["symbol"],str(ticks),*nums])+"\n").encode())
                count+=1
        native=by_symbol[symbol]
        if count!=native["rows"] or h.hexdigest()!=native["parsedRowsSha256"]:
            raise ValueError(f"{symbol}: expected {count} parsed bars ({h.hexdigest()}), LEAN delivered {native['rows']} ({native['parsedRowsSha256']})")
        result[symbol]={"rows":count,"parsedRowsSha256":h.hexdigest()}
    return result


if __name__=="__main__":
    print(json.dumps(verify(Path(sys.argv[1]),Path(sys.argv[2])),indent=2))
