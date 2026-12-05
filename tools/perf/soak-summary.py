"""Kenshi: Crossroads. Summarize zero-client host soaks (tools/perf/soak.ps1, CROSSROADS_PLAY_PROFILE=1). Usage: python -I soak-summary.py <host.log>... Windows from tick 600 on."""
import json
import sys
from collections import defaultdict


def lines(path):
    with open(path, encoding='utf-8-sig', errors='replace') as f:
        for raw in f:
            raw = raw.strip().strip('\x00')
            if raw.startswith('{'):
                try:
                    yield json.loads(raw)
                except json.JSONDecodeError:
                    pass


for path in sys.argv[1:]:
    adv = [x for x in lines(path) if x.get('kind') == 'world-advancing' and x.get('tick', 0) >= 600]
    prof = [x for x in lines(path) if x.get('kind') == 'host-profile' and x.get('tick', 0) >= 600]
    if not adv:
        print(path, 'no windows'); continue
    w = [a['window'] for a in adv]
    hz = [x['hz'] for x in w]
    step = [x['stepAvgMs'] for x in w]
    late = sum(x['lateSteps'] for x in w)
    ticks = sum(x['ticks'] for x in w)
    cores = [a['load']['cores'] for a in adv]
    paths = [a['load']['pathRequests'] for a in adv]
    chars = [a['characters'] for a in adv]
    print(f'== {path}')
    print(f'  windows {len(adv)} (ticks {adv[0]["tick"]}-{adv[-1]["tick"]}), {ticks} steps; characters {min(chars)}-{max(chars)}; loaded zones {adv[-1]["coverage"]["loaded"]}')
    print(f'  tick rate avg {sum(hz)/len(hz):.2f} Hz, lowest window {min(hz):.2f}')
    print(f'  step avg {sum(step)/len(step):.2f} ms, worst window avg {max(step):.2f}, worst p99 {max(x["stepP99Ms"] for x in w):.2f}, max {max(x["stepMaxMs"] for x in w):.1f}')
    print(f'  late steps {late} ({100*late/max(ticks,1):.2f}%), windows with any {sum(1 for x in w if x["lateSteps"])}')
    print(f'  process cores avg {sum(cores)/len(cores):.3f}, max {max(cores):.3f}; path requests/tick {sum(paths)/max(ticks,1):.3f}')
    print(f'  working set end {adv[-1]["load"]["workingSetMb"]} MB, heap end {adv[-1]["load"]["heapMb"]} MB')
    if prof:
        tick = [p['tickMs'] for p in prof]
        alloc = sum(p['allocatedMb'] for p in prof)
        secs = sum(p['seconds'] for p in prof)
        g = [sum(p[k] for p in prof) for k in ('gen0', 'gen1', 'gen2')]
        pause = sum(p['gcPauseMs'] for p in prof)
        sysms = defaultdict(list)
        for p in prof:
            for s in p['systems']:
                sysms[s['name']].append(s['ms'])
        top = sorted(((sum(v) / len(prof), k) for k, v in sysms.items()), reverse=True)[:6]
        askers = [p['paths']['askers'] for p in prof]
        print(f'  engine tick avg {sum(tick)/len(tick):.3f} ms, worst window {max(tick):.3f}')
        print(f'  allocation {alloc/ max(secs,0.001):.2f} MB/s; collections gen0 {g[0]} gen1 {g[1]} gen2 {g[2]}; GC pause {pause:.1f} ms in {secs:.0f} s')
        print('  systems (ms/tick, window avg): ' + ', '.join(f'{k} {v:.3f}' for v, k in top))
        print(f'  path askers per window avg {sum(askers)/len(askers):.1f}, max {max(askers)}')
