"""Kenshi: Crossroads: read-only verification of a release kit against the commit it was built from (package checks C1-C10).
GPL-3.0-or-later. docs/development/RELEASING.md.

Usage (from a clean checkout of the release commit, after `.\\tools\\play.ps1 kit release` there):
  python -I tools/verify-package.py [--workspace .] [--kits build/play/kits] [--meitou <pinned checkout>] [--patched build/play/patched]
                                    [--compare <extracted folder of an earlier kit>] [--out <folder>]

C1  the checkout is clean and is the commit the kit names        C6  the Meitou source archive = the pinned tree less the excluded paths
C2  build identity (build id, uncommitted flag, Meitou pin)      C7  every stored diff listed in kit.json, committed and in the source
C3  ZIP hash = .sha256 file = SHA256SUMS = provenance subject     C8  the diffs re-applied to the pristine pin = the compiled patched copies
C4  every ZIP entry equals the built kit folder                   C9  notices in the kit equal the commit; the source README is current
C5  the Crossroads source archive = the committed tree            C10 (with --compare) the same EXE/DLL set as the earlier kit; lists differences
Writes package-verification.json (and binaries-compared.json with --compare) to --out (default: the kits folder)."""
import argparse
import hashlib
import io
import json
import os
import subprocess
import sys
import tempfile
import zipfile

ap = argparse.ArgumentParser()
ap.add_argument('--workspace', default=os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
ap.add_argument('--kits')
ap.add_argument('--meitou')
ap.add_argument('--patched')
ap.add_argument('--compare')
ap.add_argument('--out')
a = ap.parse_args()
ws = os.path.abspath(a.workspace)
kits = os.path.abspath(a.kits or os.path.join(ws, 'build', 'play', 'kits'))
out = os.path.abspath(a.out or kits)
pin_file = json.load(open(os.path.join(ws, 'tools', 'meitou-pin.json'), encoding='utf-8'))
release = json.load(open(os.path.join(ws, 'tools', 'release.json'), encoding='utf-8'))
pin = pin_file['commit']
meitou = os.path.abspath(a.meitou or os.path.normpath(os.path.join(ws, pin_file['checkout'])))
patched = os.path.abspath(a.patched or os.path.join(ws, 'build', 'play', 'patched'))
name = f"Kenshi-Crossroads-{release['version']}-win-x64"
zpath = os.path.join(kits, name + '.zip')
folder = os.path.join(kits, name)
checks = []

# Post-images (git blob ids) of the files the upstream-derived diffs change, reviewed when each diff was stored: the backports must reproduce
# upstream's own files exactly, the adaptation its reviewed result (tools/meitou-pin.json: bed-occupants, transient-retire, terrain-resolve-barrier).
REVIEWED_POST_IMAGES = {
    'src/Meitou.Simulation/Locks/Fixtures.cs': '106fc8ed354451e9bf8048162df6018831047337',
    'src/Meitou.Game/Rendering/Gpu/Core/TransientImagePool.cs': '4c5a8295a31cfcba1b37ae0e33316033ede70755',
    'src/Meitou.Game/Rendering/Gpu/Core/VulkanDevice.cs': '389e153aae1812f0b535ea12409795dc0d8a9f29',
    'src/Meitou.Game/Rendering/Frame/WorldFrame.Draw.cs': 'a03627077d1a08529f7c7dfb955de9bb5a6ac96c',
    'src/Meitou.Game/Rendering/Post/PostProcess.TerrainResolve.cs': '5ccbd5e8c135fcca47dfc2fa8471645b729936c5',
}
NOTICES = ['LICENSE', 'MEITOU-MODIFICATIONS.md', 'THIRD-PARTY.md', 'MEITOU-LICENSE-EXCEPTION.md', 'MEITOU-THIRD-PARTY-NOTICES.md']


def check(cid, ok, detail):
    checks.append({'id': cid, 'ok': bool(ok), 'detail': detail})
    print(('PASS ' if ok else 'FAIL ') + cid + ': ' + detail[:300])


def git(*args, cwd=ws, binary=False):
    r = subprocess.run(['git', '-c', 'core.autocrlf=false', *args], cwd=cwd, capture_output=True, check=True)
    return r.stdout if binary else r.stdout.decode('utf-8')


def sha(b):
    return hashlib.sha256(b).hexdigest().upper()


def sha_file(p):
    h = hashlib.sha256()
    with open(p, 'rb') as f:
        for chunk in iter(lambda: f.read(1 << 20), b''):
            h.update(chunk)
    return h.hexdigest().upper()


head = git('rev-parse', 'HEAD').strip()
status = git('status', '--porcelain').strip()
kit = json.load(open(os.path.join(folder, 'kit', 'kit.json'), encoding='utf-8-sig'))
check('C1 tree clean at the commit', not status and kit['crossroadsCommit'] == head,
      f"HEAD {head}; kit commit {kit['crossroadsCommit']}; uncommitted or untracked changes: {len(status.splitlines()) if status else 0}")
check('C2 build identity', kit['build'] == 'c11lan-' + head[:7] and kit['uncommittedChanges'] is False and kit['meitou']['commit'] == pin,
      f"build {kit['build']}, uncommittedChanges {kit['uncommittedChanges']}, Meitou {kit['meitou'].get('tag')} {kit['meitou']['commit']}, SDK {kit['dotnetSdk']}, release {kit.get('release')}")
zsha = sha_file(zpath)
side = open(zpath + '.sha256', encoding='utf-8').read().split()[0].upper() if os.path.exists(zpath + '.sha256') else zsha
sums = {l.split()[1].lstrip('*'): l.split()[0].upper() for l in open(os.path.join(kits, name + '.SHA256SUMS'), encoding='utf-8') if l.strip()}
prov_path = os.path.join(kits, name + '.provenance.json')
prov = json.load(open(prov_path, encoding='utf-8'))
prov_sha = [s['digest']['sha256'].upper() for s in prov['subject'] if s['name'] == name + '.zip']
check('C3 archive hash', zsha == side == sums.get(name + '.zip') and prov_sha == [zsha] and sums.get(name + '.provenance.json') == sha_file(prov_path),
      f'{os.path.getsize(zpath):,} bytes, SHA-256 {zsha} = SHA256SUMS = provenance subject; provenance listed in SHA256SUMS with its hash')
z = zipfile.ZipFile(zpath)
mism, count = [], 0
for i in z.infolist():
    if i.is_dir():
        continue
    count += 1
    rel = i.filename.split('/', 1)[1] if i.filename.startswith(name + '/') else None
    p = os.path.join(folder, rel) if rel else None
    if not p or not os.path.isfile(p) or sha(z.read(i)) != sha_file(p):
        mism.append(i.filename)
on_disk = sum(len(f) for _, _, f in os.walk(folder))
check('C4 archive = kit folder', not mism and on_disk == count, f'{count} files, all under {name}/, each equal to the built folder ({on_disk} files there); mismatches {len(mism)} {mism[:5]}')
src = zipfile.ZipFile(io.BytesIO(z.read(name + '/source/crossroads-source.zip')))
entries = [i for i in src.infolist() if not i.is_dir()]
prefix = os.path.commonprefix([i.filename for i in entries]).split('/')[0] + '/'
tracked = set(git('ls-files').split('\n')) - {''}
missing_head, differ = [], []
for i in entries:
    rel = i.filename[len(prefix):]
    if rel not in tracked:
        missing_head.append(rel)
        continue
    if git('cat-file', 'blob', f'HEAD:{rel}', binary=True) != src.read(i):
        differ.append(rel)
in_archive = {i.filename[len(prefix):] for i in entries}
outside = sorted(f for f in tracked - in_archive if not f.startswith('assets/menu/reference/'))
check('C5 source archive = committed tree', not missing_head and not differ and not outside,
      f'{len(entries)} files in crossroads-source.zip, each a tracked file at HEAD with equal bytes; not tracked {len(missing_head)} {missing_head[:3]}, byte differences {len(differ)} {differ[:3]}; tracked files missing from it {len(outside)} {outside[:5]}')
mz_name = [n for n in z.namelist() if n.startswith(name + '/source/MeitouClient-')][0]
mz = zipfile.ZipFile(io.BytesIO(z.read(mz_name)))
m_entries = {i.filename.split('/', 1)[1]: i for i in mz.infolist() if not i.is_dir()}
pin_files = set(git('ls-tree', '-r', '--name-only', pin, cwd=meitou).split('\n')) - {''}
excl = list(pin_file['sourceArchiveExcludes']) + [r['replaces'] for r in pin_file['replacements']]
expected = {f for f in pin_files if not any(f == e or f.startswith(e + '/') for e in excl)}
m_diff = [f for f in sorted(expected & set(m_entries)) if mz.read(m_entries[f]) != git('cat-file', 'blob', f'{pin}:{f}', cwd=meitou, binary=True)]
check('C6 Meitou source archive = pinned tree less the excluded paths', set(m_entries) == expected and not m_diff,
      f'{len(m_entries)} files at {pin}; expected {len(expected)} (pin {len(pin_files)} less {", ".join(excl)}); missing {len(expected - set(m_entries))}, extra {len(set(m_entries) - expected)}, byte differences {len(m_diff)}')
diffs = [d['path'] for d in pin_file['diffs']]
bad = []
for d, k in zip(diffs, kit['diffs']):
    committed = sha(git('cat-file', 'blob', f'HEAD:{d}', binary=True))
    in_src = sha(src.read(prefix + d))
    if k['file'] != d or k['sha256'].upper() != committed or in_src != committed:
        bad.append(d)
check(f'C7 the {len(diffs)} stored diffs listed, committed and in the source', len(diffs) == len(kit['diffs']) and not bad,
      f"kit.json lists the pin file's {len(kit['diffs'])} diffs in its order, each SHA-256 = the committed file = the source archive's copy; mismatches {bad}")
with tempfile.TemporaryDirectory() as tmp:
    names = []
    for d in diffs:
        names += [l[6:].strip() for l in git('cat-file', 'blob', f'HEAD:{d}').split('\n') if l.startswith('+++ b/')]
    names = sorted(set(names))
    for f in names:
        p = os.path.join(tmp, f)
        os.makedirs(os.path.dirname(p), exist_ok=True)
        open(p, 'wb').write(git('cat-file', 'blob', f'{pin}:{f}', cwd=meitou, binary=True))
    subprocess.run(['git', 'init', '-q'], cwd=tmp, check=True)
    for d in diffs:
        dp = os.path.join(tmp, '_d.diff')
        open(dp, 'wb').write(git('cat-file', 'blob', f'HEAD:{d}', binary=True))
        subprocess.run(['git', '-c', 'core.autocrlf=false', 'apply', '--whitespace=nowarn', '_d.diff'], cwd=tmp, check=True)
        os.remove(dp)
    same = [f for f in names if open(os.path.join(tmp, f), 'rb').read() == open(os.path.join(patched, f), 'rb').read()]
    blobs = {f: subprocess.run(['git', 'hash-object', os.path.join(tmp, f)], capture_output=True, check=True).stdout.decode().strip() for f in REVIEWED_POST_IMAGES}
check('C8 the stored diffs re-applied to the pristine pin = the compiled patched copies; the upstream-derived files = their reviewed post-images',
      len(names) == pin_file['patchedFiles'] and len(same) == len(names) and blobs == REVIEWED_POST_IMAGES,
      f'{len(diffs)} diffs applied in order to {len(names)} pristine upstream files (pin file says {pin_file["patchedFiles"]}); identical to {patched}: {len(same)}/{len(names)}; upstream-derived post-images as reviewed: {blobs == REVIEWED_POST_IMAGES}')
tp = open(os.path.join(folder, 'MEITOU-MODIFICATIONS.md'), 'rb').read()
docs_same = [f for f in NOTICES if open(os.path.join(folder, f), 'rb').read() == git('cat-file', 'blob', f'HEAD:{f}', binary=True)]
upstream_named = all(d['upstream']['commit'].encode() in tp for d in pin_file['diffs'] if 'upstream' in d)
readme = open(os.path.join(folder, 'source', 'README.md'), encoding='utf-8').read()
diffs_named = all(os.path.basename(d) in readme for d in diffs)
check('C9 notices and source README current', len(docs_same) == len(NOTICES) and upstream_named and head in readme and diffs_named,
      f'{len(docs_same)}/{len(NOTICES)} top-level notices equal to the commit; MEITOU-MODIFICATIONS.md names every upstream commit a diff derives from: {upstream_named}; source README names commit {head[:7]} and all {len(diffs)} diffs: {diffs_named}')


def pe_files(root):
    r = {}
    for d, _, fs in os.walk(root):
        for f in fs:
            if f.lower().endswith(('.dll', '.exe')):
                p = os.path.join(d, f)
                r[os.path.relpath(p, root).replace('\\', '/')] = sha_file(p)
    return r


if a.compare:
    new, old = pe_files(folder), pe_files(a.compare)
    differing = sorted(f for f in new if f in old and new[f] != old[f])
    only_new, only_old = sorted(set(new) - set(old)), sorted(set(old) - set(new))
    check('C10 binaries against the earlier kit', not only_new and not only_old,
          f'{len(new)} EXE/DLL here, {len(old)} there; identical {len(new) - len(differing) - len(only_new)}; differing {len(differing)}: {", ".join(differing)}; only here {only_new}; only there {only_old}')
    json.dump({'earlier': a.compare, 'new': kit['build'], 'differing': [{'file': f, 'earlier': old[f], 'new': new[f]} for f in differing]},
              open(os.path.join(out, 'binaries-compared.json'), 'w', encoding='utf-8', newline='\n'), indent=2)
rec = {'kit': name + '.zip', 'sha256': zsha, 'bytes': os.path.getsize(zpath), 'commit': head, 'build': kit['build'],
       'passed': sum(c['ok'] for c in checks), 'total': len(checks), 'checks': checks}
json.dump(rec, open(os.path.join(out, 'package-verification.json'), 'w', encoding='utf-8', newline='\n'), indent=2)
print(f"{rec['passed']}/{rec['total']} package checks passed")
sys.exit(0 if rec['passed'] == rec['total'] else 1)
