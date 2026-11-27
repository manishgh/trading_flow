"""Generate an isolated deterministic market-data fixture for a genuine LEAN backtest."""
import csv
import hashlib
import json
import sys
from datetime import date, datetime, time, timedelta, timezone
from pathlib import Path


def stamp(day, hour, minute):
    """All fixture sessions are in US daylight time, expressed as UTC."""
    return datetime.combine(day, time(hour, minute), timezone.utc)


def publish(path):
    """Create warm-up data and a scored session with simultaneous signals and partial capacity."""
    path.mkdir(parents=True, exist_ok=False)
    scored = date(2026, 10, 1)
    holidays = {date(2026, 4, 3), date(2026, 5, 25), date(2026, 6, 19),
                date(2026, 7, 3), date(2026, 9, 7)}
    days = [scored - timedelta(days=n) for n in range(181, -1, -1)]
    days = [day for day in days if day.weekday() < 5 and day not in holidays]
    symbols = ["AAA", "BBB", "CCC", "DDD", "EEE"]
    files = {}

    def write(name, header, rows):
        """Save canonical LF-terminated rows and attest the exact bytes for the runner."""
        with (path / name).open("w", encoding="utf-8", newline="") as f:
            writer = csv.writer(f, lineterminator="\n")
            writer.writerow(header.split(","))
            writer.writerows(rows)
        files[name] = hashlib.sha256((path / name).read_bytes()).hexdigest()

    write("sessions.csv", "date,openUtc,closeUtc",
          [(d, stamp(d, 13, 30).isoformat(), stamp(d, 20, 0).isoformat()) for d in days])
    for sym in symbols:
        write(sym + ".1d.csv", "symbol,timeUtc,open,high,low,close,volume",
              [(sym, stamp(d, 4, 0).isoformat(), 100, 102, 98, 100, 2_000_000) for d in days])
        rows = []
        for d in days[-23:]:
            for i in range(78):
                when = stamp(d, 13, 30) + timedelta(minutes=i * 5)
                values = (100, 100.5, 99.5, 100.2, 20_000)
                if d == scored:
                    if i < 3:
                        values = (100, 100.5, 99.5, 100.3, 60_000)
                    elif i == 3:
                        values = (100.3, 101.5, 100.1, 101.2, 240)
                    elif i in (4, 5):
                        values = (101.2, 101.6, 100.9, 101.4, 1200)
                    elif i == 6:
                        values = (101.4, 108, 97, 101.3, 30_000)
                    if sym == "BBB":
                        o, h, low, close, vol = values
                        values = (round(200-o, 4), round(200-low, 4), round(200-h, 4), round(200-close, 4), vol)
                rows.append((sym, when.isoformat(), *values))
        write(sym + ".5m.csv", "symbol,timeUtc,open,high,low,close,volume", rows)
    (path / "input.json").write_text(json.dumps({
        "kind": "synthetic fixture", "symbols": symbols, "start": str(scored),
        "end": str(scored + timedelta(days=1)), "files": files}, indent=2), encoding="utf-8")


if __name__ == "__main__":
    publish(Path(sys.argv[1]))
