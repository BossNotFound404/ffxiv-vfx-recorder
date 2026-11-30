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
def launch(folder, host, args, packets, typed_depth=False):
    folder.mkdir()
    if typed_depth:
        (folder/'typed-depth.flag').touch()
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


