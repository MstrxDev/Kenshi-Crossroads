"""Kenshi: Crossroads (docs/c11-meitou-nightly-upgrade.md section 4.3). Usage: python -I client-threads.py <run folder>. Tick-thread and authority evidence from every client.jsonl of one e2e run: the last 'authority' line of each world epoch."""
import json, sys, pathlib

run = pathlib.Path(sys.argv[1])
for log in sorted(run.rglob('client.jsonl')):
    rel = log.parent.relative_to(run)
    last = {}
    counts = {}
    epoch = 0
    for line in log.open(encoding='utf-8', errors='replace'):
        try:
            row = json.loads(line)
        except ValueError:
            continue
        k = row.get('k')
        counts[k] = counts.get(k, 0) + 1
        if k == 'world':
            epoch = row.get('epoch', epoch)
        if k == 'authority':
            last[epoch] = row
    if not last:
        print(f'{rel}: no authority line; kinds {sorted(counts)}')
        continue
    final = last[max(last)]
    keys = ['checkedTicks', 'aheadTicks', 'otherTicks', 'tickOverlaps', 'violations', 'deniedCalls', 'snaps', 'frames', 'skipped', 'dropped', 'holds', 'phase']
    print(f'{rel}: epochs {sorted(last)}; ' + ', '.join(f'{k}={final.get(k)}' for k in keys))
    flagged = {k: counts[k] for k in ('authority-violation', 'halted', 'refused', 'order-not-own', 'order-blocked', 'resync-begin') if k in counts}
    if flagged:
        print(f'    events: {flagged}')
