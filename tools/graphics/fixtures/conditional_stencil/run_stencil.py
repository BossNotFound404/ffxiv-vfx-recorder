"""Test captured-mask D24S8 against independent renderer readbacks and private GPU replay."""
import argparse
import json
import os
from pathlib import Path
import shutil
import struct
import subprocess
import tempfile
import time

import host

HERE = Path(__file__).resolve().parent


def replay(exe, packet, before, after, post, output, error=None):
    result = subprocess.run([exe, '--verify-stencil', packet, before, after, post, output],
                            capture_output=True, timeout=45)
    if error:
        host.check(result.returncode != 0 and error.encode() in result.stderr and not output.exists(),
                   (result.returncode, result.stderr, str(output)))
        return
    host.check(result.returncode == 0, result.stderr)
    return json.loads((output / 'result.json').read_bytes())


def run_cases(s, root, exe):
    folder = s.folder
    host.check(s.ready()[1].get('conditionalStencilDiagnosticSupported') is True, 'Missing capability')
    results = {}
    for mode in (16, 17, 18):
        _, survey = s.request(f'{mode}-survey', mode, ':draw-identity')
        key = survey['events'][1]['drawKey']
        _, ordinary = s.request(f'{mode}-ordinary', mode, ':draw-key-conditional:' + key)
        old = ordinary['events'][1]['pixelCapture']['conditionalPacket']
        host.check(old['status'] == 'unsupported_output_bindings_or_writes' and 'file' not in old, old)
        path, draw = s.request(f'{mode}-stencil', mode, ':draw-key-stencil:' + key)
        row = draw['events'][1]
        cap = row['pixelCapture']
        diag = cap['conditionalPacket']
        host.check(row['identity'] == survey['events'][1]['identity'] and row['drawKey'] == key and
                   draw['drawPair']['stencilDiagnosticRequested'] and draw['drawPair']['matchedOrdinal'] == 2, draw['drawPair'])
        host.check(diag['status'] == 'captured_frozen_stencil_inputs' and diag['inputsFrozen'] and
                   not diag['mergeable'] and cap['forwarded'] and diag['sceneIndependence'] == 'unverified', diag)
        plan = diag['stencilPreflight']
        host.check(plan['complete'] and plan['inputCopiesQueued'] > 0 and
                   max(plan['plannedStagingBytes'], plan['plannedPacketUpperBytes']) + plan['postBytes'] <= 48 * 1024**2, plan)
        pipe = cap['pipelineConstraints']['depthStencil']
        host.check(pipe['stencilMayWrite'] and not pipe['depthMayWrite'], pipe)
        packet = folder / diag['file']
        before, after = (folder / cap[p + 'File'] for p in ('before', 'after'))
        pre = folder / f'direct-{mode}.pre.d24s8'
        post = folder / diag['postDepthStencilFile']
        host.check(host.sha(post) == diag['postDepthStencilSha256'] == host.sha(folder / f'direct-{mode}.post.d24s8'), 'Post control mismatch')
        host.check(host.sha(packet) == diag['sha256'] and packet.read_bytes().endswith(pre.read_bytes()), 'Original pre DSV mismatch')
        for pos in ('before', 'after'):
            host.check(host.sha(folder / cap[pos+'File']) == diag[pos+'Sha256'] == host.sha(folder / f'direct-{mode}.{pos}.rgba16f'), pos)
        output = root / f'replay-{mode}'
        actual = replay(exe, packet, before, after, post, output)
        host.check(host.sha(output / 'original.rgba16f') == host.sha(after) and
                   host.sha(output / 'post.d24s8') == host.sha(post), 'Private readbacks differ')
        host.check(actual['stencilState'] == diag['stencilState'] and
                   actual['depthStencilViewFlags'] == int(mode == 18) == pipe['viewFlags'] and actual['resetDraws'] == 2 and
                   actual['changedDepth'] == 0 and actual['changedStencil'] > 0 and (actual['changedRgb'] == 0) == (mode == 17), actual)
        replay(exe, packet, before, after, pre, root / f'bad-post-{mode}', 'replayed_post_d24s8_mismatch')
        results[str(mode)] = dict(report=path.name, results=actual, preSubstitutedForPostRejected=True)
        if mode == 16:
            replay(exe, packet, before, before, post, root / 'bad-color', 'replayed_rgba_mismatch')
        if mode == 17:
            with tempfile.TemporaryDirectory(dir=root) as temp:
                raw = bytearray(packet.read_bytes())
                host.check(struct.unpack_from('<I', raw, 524)[0] == 0xa3, 'Unexpected v1 stencil reference layout')
                struct.pack_into('<I', raw, 524, 0xb3)
                variant = Path(temp) / 'wrong-reference.packet'
                variant.write_bytes(raw)
                replay(exe, variant, before, after, post, root / 'bad-reference', 'replayed_post_d24s8_mismatch')
            results[str(mode)]['alteredReferencePreservedRGBAAndFailedPostStencil'] = True
    for name, mode, expected in [('textureBudget', 6, 'conditional_post_stencil_budget'),
                                 ('bufferBudget', 19, 'stencil_all_inputs_budget'),
                                 ('depthWrites', 20, 'unsupported_output_bindings_or_writes')]:
        path, report = s.request(name, mode, ':draw-pair-stencil:2')
        diag = report['events'][1]['pixelCapture']['conditionalPacket']
        host.check(diag['status'] == expected and 'file' not in diag and not list(folder.glob(path.name + '*.packet')), diag)
        plan = diag['stencilPreflight']
        host.check(plan['inputCopiesQueued'] == 0, plan)
        if mode == 19:
            host.check(plan['complete'] and plan['plannedStagingBytes'] + plan['postBytes'] > 48*1024**2, plan)
        results[name] = dict(status=diag['status'], plan=plan)
    _, miss = s.request('foreignKey', 16, ':draw-key-stencil:0000000000000001')
    host.check(miss['drawPair']['status'] == 'key_not_observed', miss['drawPair'])
    return results


def visible_controls(session, root, exe):
    folder=session.folder
    def terminal(data):
        return host.sha(folder/data['terminalColor']['file'])
    def surveys(label, mode):
        a=session.request(label, mode, ':draw-identity')[1]
        b=session.request(label+'Repeat', mode, ':draw-identity')[1]
        host.check(terminal(a)==terminal(b), 'Changing terminal control')
        return a
    empty=surveys('empty',14)
    for label, mode in (('mixed',21),('stencilOnly',16)):
        on=surveys(label+'Playing',mode)
        host.check(on['drawIdentitySession']==empty['drawIdentitySession'] and terminal(on)!=terminal(empty),'Missing onscreen effect')
        targets=[('ordinary',2,'conditional'),('stencil',3,'stencil')] if mode==21 else [('stencil',2,'stencil')]
        keys=[]
        for treatment, ordinal, cmd in targets:
            row=on['events'][ordinal-1]
            key=row['drawKey']
            keys.append(key)
            for suffix in ('key','key-packet'):
                _, data=session.request(label+treatment+suffix,mode,':draw-'+suffix+':'+key)
                cap=data['events'][ordinal-1]['pixelCapture']
                host.check(cap['rgbByteChangedPixels']>0 and data['drawPair']['matchedOrdinal']==ordinal,cap)
            _, data=session.request(label+treatment+'Diagnostic',mode,':draw-key-'+cmd+':'+key)
            cap=data['events'][ordinal-1]['pixelCapture']
            diag=cap['conditionalPacket']
            expect='captured_frozen_inputs' if cmd=='conditional' else 'captured_frozen_stencil_inputs'
            host.check(diag['status']==expect and diag['inputsFrozen'],diag)
            if cmd=='stencil':
                actual=replay(exe, folder/diag['file'], folder/cap['beforeFile'],folder/cap['afterFile'],
                              folder/diag['postDepthStencilFile'],root/('typed-'+label))
                host.check(actual['changedRgb'] and actual['changedStencil'] and actual['changedDepth']==0,actual)
        if len(keys)>1:
            session.request('mixedGroup',mode,':draw-keys-packet:'+','.join(keys))
    return session.shots


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('output', type=Path)
    for name in ('addon', 'reshade', 'replay'):
        parser.add_argument('--'+name, type=Path, required=True)
    args = parser.parse_args()
    for name in ('addon','reshade','replay'):
        setattr(args, name, getattr(args,name).resolve(strict=True))
    root = args.output.resolve()
    root.mkdir(parents=True, exist_ok=False)
    compiler = shutil.which('cl.exe')
    host.check(os.name == 'nt' and compiler, 'Use an x64 Visual Studio developer prompt')
    build = root / 'build'
    build.mkdir()
    executable = build / 'fixture.exe'
    subprocess.run([compiler, '/nologo', '/std:c++17', '/EHsc', '/W4', '/O2', '/utf-8',
                    str(HERE/'fixture.cpp'), '/link','d3d11.lib','dxgi.lib','user32.lib','d3dcompiler.lib',
                    '/out:'+str(executable)], cwd=build, check=True)
    with host.launch(root/'native', executable, args, True) as s:
        results = run_cases(s, root, args.replay)
        shots = s.shots
    with host.launch(root/'visible', executable, args, True, typed_depth=True) as s:
        visible = visible_controls(s, root, args.replay)
    with host.launch(root/'disabled', executable, args, False) as s:
        path, ready = s.ready()
        host.check(not ready.get('conditionalStencilDiagnosticSupported',False), ready)
        for arm in (':draw-pair-stencil:2', ':draw-key-stencil:0123456789abcdef'):
            host.signal(Path(str(path)+'.arm'),ready['token']+arm)
            time.sleep(.25)
            host.check(not path.exists() and s.proc.poll() is None,'Disabled request accepted')
        _, d = s.request('ordinary',16,':draw-pair:2')
        host.check('conditionalPacket' not in d['events'][1]['pixelCapture'],'Disabled packet emitted')
    result = dict(schema='conditional-stencil-hardware-fixture-v1', addonSha256=host.sha(args.addon),
                  replaySha256=host.sha(args.replay), reshadeSha256=host.sha(args.reshade), modes=results, shots=shots,
                  visibleSession=dict(path='visible',shots=visible))
    (root/'results.json').write_text(json.dumps(result,indent=2)+'\n',encoding='utf8')
    print(json.dumps({k:v.get('status',v.get('results',{}).get('status')) for k,v in results.items()}))


if __name__ == '__main__':
    main()
