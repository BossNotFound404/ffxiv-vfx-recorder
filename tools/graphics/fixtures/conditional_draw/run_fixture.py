"""Compile and test the conditional single-draw mode in an isolated D3D11 window."""
import argparse
from contextlib import contextmanager
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import time

HERE = Path(__file__).resolve().parent


def check(ok, message):
    if not ok:
        raise RuntimeError(str(message))


def sha(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def signal(path, content):
    temp = path.with_name(path.name + '.pending')
    temp.write_text(content, encoding='ascii')
    temp.replace(path)


class Session:
    def __init__(self, folder, proc):
        self.folder, self.proc, self.number = folder, proc, 1
        self.shots = {}

    def wait(self, action, label):
        stop = time.monotonic() + 15
        while time.monotonic() < stop:
            check(self.proc.poll() is None, 'Test host closed before ' + label)
            try:
                result = action()
                if result is not None:
                    return result
            except (FileNotFoundError, PermissionError, json.JSONDecodeError):
                pass
            time.sleep(.015)
        raise TimeoutError(label)

    def ready(self):
        def find():
            for path in self.folder.glob('draws-*.json.ready.json'):
                d = json.loads(path.read_bytes())
                if d.get('sessionShot') == self.number:
                    check(d['processId'] == self.proc.pid and re.fullmatch('[a-f0-9]{32}', d['token']), 'Request owner differs')
                    return path.with_name(path.name.removesuffix('.ready.json')), d
        return self.wait(find, 'native ready marker')

    def request(self, name, mode, arm):
        signal(self.folder/'mode.txt', str(mode))
        self.wait(lambda: True if (self.folder/'mode.ack').read_text() == str(mode) else None, 'mode change')
        path, ready = self.ready()
        signal(Path(str(path)+'.arm'), ready['token']+arm)
        data = self.wait(lambda: json.loads(path.read_bytes()), 'native report')
        check(data['processId'] == self.proc.pid and data['sessionShot'] == self.number, 'Report owner differs')
        self.number += 1
        self.shots[name] = path.name
        return path, data


@contextmanager
def launch(folder, host, args, packets):
    folder.mkdir()
    for sub in ('temp','cache','shaders'):
        (folder/sub).mkdir()
    for source,dest in ((host,'ffxiv_dx11.exe'),(HERE/'fixture.hlsl','fixture.hlsl'),
                        (args.reshade,'dxgi.dll'),(args.addon,'FFxivGreenScreenDrawProbe.addon64')):
        shutil.copyfile(source, folder/dest)
    (folder/'ReShade.ini').write_text('[GENERAL]\nEffectSearchPaths=.\\shaders\nTextureSearchPaths=.\\shaders\n'
        f'IntermediateCachePath={folder/"cache"}\nSkipLoadingDisabledEffects=1\n[OVERLAY]\nTutorialProgress=4\n',encoding='utf8')
    (folder/'GreenScreenDrawProbe.lab.ini').write_text(f'[Capture]\nReportDirectory={folder}\nDrawPacket={int(packets)}\n',encoding='utf8')
    env=dict(os.environ,TEMP=str(folder/'temp'),TMP=str(folder/'temp'))
    env.pop('GREEN_SCREEN_DRAW_REPORT',None)
    with (folder/'stdout.txt').open('w') as out,(folder/'stderr.txt').open('w') as err:
        proc=subprocess.Popen([str(folder/'ffxiv_dx11.exe')],cwd=folder,env=env,stdout=out,stderr=err,creationflags=subprocess.CREATE_NO_WINDOW)
        try:
            yield Session(folder,proc)
        finally:
            (folder/'stop.flag').touch()
            try:
                proc.wait(timeout=8)
            except subprocess.TimeoutExpired:
                proc.terminate()
                proc.wait(timeout=5)
    check(proc.returncode==0, (folder/'stderr.txt').read_text(errors='replace'))


def exercise(session, replay):
    folder=session.folder
    _, ready=session.ready()
    check(ready.get('conditionalDrawPacketSupported') is True and ready['conditionalDrawPacketMaxBytes']==48*1024**2,ready)
    _, empty=session.request('empty',14,':draw-identity')
    _, second_empty=session.request('emptyRepeat',14,':draw-identity')
    _, playing=session.request('playing',4,':draw-identity')
    _, second_playing=session.request('playingRepeat',4,':draw-identity')
    def terminal(frame):
        return (folder/frame['terminalColor']['file']).read_bytes()
    check(terminal(empty)==terminal(second_empty) and terminal(playing)==terminal(second_playing) and
          terminal(empty)!=terminal(playing),'Independent empty and playing swapchain controls differ from expected')
    epoch=empty['drawIdentitySession']
    records={}
    for label,mode,expected in [('scene',4,'captured_frozen_inputs'),('stencil',6,'unsupported_output_bindings_or_writes'),
                                ('budget',8,'conditional_texture_and_depth_budget'),('vertex',7,'captured_frozen_inputs')]:
        _, survey=session.request(label+'Survey',mode,':draw-identity')
        target=survey['events'][1]
        key=target['drawKey']
        _, witness=session.request(label+'Witness',mode,':draw-key:'+key)
        witness_row=witness['events'][1]
        check(witness_row['pixelCapture']['rgbByteChangedPixels']>0 and 'drawPacket' not in witness_row['pixelCapture'],'Missing ordinary RGB witness')
        path,d=session.request(label+'Diagnostic',mode,':draw-key-conditional:'+key)
        row=d['events'][1]
        pair=d['drawPair']
        cap=row['pixelCapture']
        diag=cap['conditionalPacket']
        check(epoch==survey['drawIdentitySession']==witness['drawIdentitySession']==d['drawIdentitySession'],'Session changed')
        check(target['identity']==witness_row['identity']==row['identity'] and row['drawKey']==key,'Actual bound identity changed')
        check(pair['requestedKey']==key and pair['conditionalPacketRequested'] and pair['matchedOrdinal']==2 and pair['selectionComplete'] and pair['rt0MatchesEvent'],pair)
        check('packetRequested' not in pair and 'drawPacket' not in cap and diag['sceneIndependence']=='unverified' and diag['status']==expected,diag)
        inv=diag['inventory']
        check(inv['status']=='complete' and inv['vsId']==row['identity']['vsId'] and inv['psId']==row['identity']['psId'],inv)
        check(inv['depthStencil']['bound'] and inv['depthStencil']['rawBytes']==2560*1440*4 and inv['textureAndDepthBytesComplete'],inv)
        expected_slots=[('ps',2,0,40),('ps',3,1,8)]
        if mode==7: expected_slots.insert(0,('vs',3,1,8))
        if mode==8: expected_slots.append(('ps',4,0,40))
        check([(t['stage'],t['slot'],t['usage'],t['bindFlags']) for t in inv['textures']]==expected_slots,inv)
        for kind in ('before','after'):
            direct=folder/f'direct-{mode}.{kind}.rgba16f'
            check(sha(direct)==sha(folder/cap[kind+'File'])==diag[kind+'Sha256']==sha(folder/witness_row['pixelCapture'][kind+'File']),'Native plane differs from direct GPU readback')
        if diag['inputsFrozen']:
            check(expected=='captured_frozen_inputs' and diag['file']==path.name+'.draw-2.conditional.packet' and sha(folder/diag['file'])==diag['sha256'],diag)
            check(d['cpuPublication']['writerThreadId']!=d['cpuPublication']['producerThreadId'] and diag['readbackPolls']>=11,diag)
        else:
            check('file' not in diag and not list(folder.glob(path.name+'*.packet')),'Refusal published a packet')
        records[label]=cap
        if label=='scene':
            _, strict=session.request('strictRefusal',mode,':draw-key-packet:'+key)
            check(strict['events'][1]['pixelCapture']['drawPacket']['status']=='mutable_or_scene_texture_input','Strict policy changed')
    _, alt=session.request('alternateDiagnostic',5,':draw-pair-conditional:2')
    records['alternate']=alt['events'][1]['pixelCapture']
    for pos in ('before','after'):
        check(sha(folder/records['alternate'][pos+'File'])==sha(folder/f'direct-5.{pos}.rgba16f'),'Alternate scene differs from direct render')
    _, missing=session.request('absentOrdinal',2,':draw-pair-conditional:77')
    check(missing['drawPair']['status']=='ordinal_not_observed','Unexpected ordinal match')
    _, miss=session.request('foreignKey',2,':draw-key-conditional:0000000000000001')
    check(miss['drawPair']['status']=='key_not_observed','Unexpected key match')
    _, strict=session.request('strictPositive',2,':draw-pair-packet:2')
    check(strict['events'][1]['pixelCapture']['drawPacket']['inputPolicy']=='reflected-bound-immutable-textures-v1'
            and strict['events'][1]['pixelCapture']['drawPacket']['status']=='captured','Strict control failed')
    return records


def controls(folder, records, exe):
    controls={}
    for label in ('scene','alternate','vertex'):
        c=records[label]
        diag=c['conditionalPacket']
        out=folder/('replay-'+label)
        subprocess.run([str(exe),'--rgb-controls',folder/diag['file'],folder/c['beforeFile'],folder/c['afterFile'],
                        out,folder/records['alternate']['beforeFile']],check=True,timeout=45,cwd=folder)
        result=json.loads((out/'result.json').read_bytes())
        check(result['status']=='baseline_exact' and result['nativeAfterComparedBytes']==2_097_152,result)
        controls[label]=result['nativeAfterComparedBytes']
    actual=(folder/records['alternate']['afterFile']).read_bytes()
    frozen=(folder/'replay-scene/terrain.rgba16f').read_bytes()
    check((folder/'replay-alternate/terrain.rgba16f').read_bytes()==actual and len(frozen)==len(actual),'Alternate original mismatch')
    changed=sum(frozen[i:i+6]!=actual[i:i+6] for i in range(0,len(frozen),8))
    check(changed>1000,'Changed scene did not disprove transfer of frozen inputs')
    return dict(originalComparedBytes=controls,frozenInputsVsIndependentSceneRgbPixels=changed)


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('output',type=Path,help='new test directory')
    for name in ('addon','reshade','replay'):
        parser.add_argument('--'+name,required=True,type=Path)
    args=parser.parse_args()
    for name in ('addon','reshade','replay'):
        setattr(args,name,getattr(args,name).resolve(strict=True))
    compiler=shutil.which('cl.exe')
    check(os.name=='nt' and compiler and os.environ.get('VSCMD_ARG_TGT_ARCH','x64').lower() in ('x64','amd64'),'Use an x64 Visual Studio developer prompt')
    root=args.output.resolve()
    root.mkdir(parents=True,exist_ok=False)
    build=root/'build'; build.mkdir(); host=build/'fixture.exe'
    subprocess.run([compiler,'/nologo','/std:c++17','/EHsc','/W4','/O2','/utf-8',str(HERE/'fixture.cpp'),'/link',
                    'd3d11.lib','dxgi.lib','user32.lib','d3dcompiler.lib','/out:'+str(host)],cwd=build,check=True)
    with launch(root/'enabled',host,args,True) as session:
        records=exercise(session,args.replay)
        names=session.shots
    metrics=controls(root/'enabled',records,args.replay)
    with launch(root/'disabled',host,args,False) as s:
        path,d=s.ready()
        check(not d.get('conditionalDrawPacketSupported',False),'Disabled packet option advertised')
        for arm in (':draw-key-conditional:0123456789abcdef',':draw-pair-conditional:2'):
            signal(Path(str(path)+'.arm'), d['token']+arm)
            time.sleep(.25)
            check(not path.exists() and s.proc.poll() is None,'Accepted a disabled arm')
        _, d=s.request('ordinary',4,':draw-pair:2')
        check('conditionalPacket' not in d['events'][1]['pixelCapture'],'Ordinary request produced a conditional packet')
    result=dict(schema='conditional-draw-hardware-fixture-v1',addonSha256=sha(args.addon),replaySha256=sha(args.replay),
                reshadeSha256=sha(args.reshade),enabledSession='enabled',shots=names,disabledConditionalRequestsIgnored=2,**metrics)
    (root/'results.json').write_text(json.dumps(result,indent=2)+'\n',encoding='utf8')
    print(json.dumps(metrics))


if __name__=='__main__':
    main()
