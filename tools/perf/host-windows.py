"""Kenshi: Crossroads (docs/c11-meitou-nightly-upgrade.md sections 5.2-5.4). Usage: python -I host-windows.py <run folder>.

For each *-host.log of an e2e run: per world instance (a segment starts at each 'world-loaded' or 'genesis' line), the host's report windows
(tick rate, late steps, characters), memory first -> peak -> last, and, with CROSSROADS_PLAY_PROFILE=1, allocation and collections. Then the
log's world loads (total and navmesh ms) and its navmesh zones by origin (built or read from the cache).
"""
import json, sys, pathlib
from collections import Counter


def rows(path):
    with open(path, encoding='utf-8-sig', errors='replace') as f:
        for raw in f:
            raw = raw.strip().strip('\x00')
            if raw.startswith('{'):
                try:
                    yield json.loads(raw)
                except ValueError:
                    pass


run = pathlib.Path(sys.argv[1])
for log in sorted(run.glob('*-host.log')):
    segs, cur, loads, origins = [], None, [], Counter()
    for r in rows(log):
        kind = r.get('kind')
        if kind in ('world-loaded', 'genesis'):
            cur = {'start': kind, 'adv': [], 'prof': []}
            segs.append(cur)
            if kind == 'world-loaded':
                loads.append((r.get('ms'), r.get('navMs')))
        elif kind == 'nav-zone' and r.get('origin'):
            origins[r['origin']] += 1
        elif cur is not None and kind == 'world-advancing':
            cur['adv'].append(r)
        elif cur is not None and kind == 'host-profile':
            cur['prof'].append(r)
    for i, s in enumerate(segs):
        a = s['adv']
        if not a:
            continue
        ws = [x['load']['workingSetMb'] for x in a if 'load' in x]
        hp = [x['load']['heapMb'] for x in a if 'load' in x]
        hz = [x['window']['hz'] for x in a]
        late = sum(x['window']['lateSteps'] for x in a)
        ticks = sum(x['window']['ticks'] for x in a)
        chars = [x.get('characters') for x in a if x.get('characters') is not None]
        p = s['prof']
        gc = ''
        if p:
            secs = sum(x['seconds'] for x in p)
            alloc = sum(x['allocatedMb'] for x in p)
            gc = (f"; alloc {alloc / max(secs, 0.001):.2f} MB/s, gen0/1/2 {sum(x['gen0'] for x in p)}/{sum(x['gen1'] for x in p)}/{sum(x['gen2'] for x in p)}, "
                  f"GC pause {sum(x['gcPauseMs'] for x in p):.0f} ms")
        mem = f"ws {ws[0]:.0f}->{max(ws):.0f}->{ws[-1]:.0f} MB, heap {hp[0]:.0f}->{max(hp):.0f}->{hp[-1]:.0f} MB" if ws else 'no load data'
        print(f"{log.name} #{i + 1} ({s['start']}): ticks {a[0].get('tick')}-{a[-1].get('tick')}, {len(a)} windows, "
              f"{min(hz):.2f}-{max(hz):.2f} Hz (windows <29 Hz: {sum(1 for h in hz if h < 29)}), late {late}/{ticks}; "
              f"characters {min(chars) if chars else '?'}-{max(chars) if chars else '?'}; {mem}{gc}")
        print(f"    window rates: {' '.join(f'{h:.2f}' for h in hz)}")
    if loads:
        print(f"  {log.name} world loads (ms/navMs): {' '.join(f'{m}/{n}' for m, n in loads)}; navmesh zones by origin: {dict(origins)}")
