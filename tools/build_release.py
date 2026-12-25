"""Build local release ZIPs from one checkout or a previously exported source archive.

Use a Windows x64 Native Tools Command Prompt and a Python 3.11 environment with
requirements-build.txt installed. Supply the existing .NET 10 executable when it
is not on PATH. No game installation or old package is needed.

    python tools/build_release.py --output ../release --dalamud C:/SDK/Dalamud --reshade-include C:/SDK/ReShade/include
    python tools/build_release.py --source-only --output ../source

The source ZIP records its complete index and stable member timestamps. Binary
digests identify this particular build. Compilers, SDKs or build paths can change them.
"""
import argparse
from hashlib import file_digest
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET
from zipfile import ZipFile, ZipInfo, ZIP_DEFLATED

ROOT=Path(__file__).resolve().parents[1]
SOURCE_INDEX='SOURCE-FILES.txt'
ADDON='FFxivGreenScreenDrawProbe.addon64'
REPLAY='replay_draw_packet.exe'
WORKERS={
    'FanExport':('GreenScreenFanExport','fan-export-capabilities.json','fan-paced-operation-export-v2'),
    'TowerExport':('VfxTowerExport','tower-export-capabilities.json','tower-paced-operation-export-v1'),
    'DrawReview':('VfxDrawReview','draw-review-capabilities.json','draw-pair-review-v1'),
}
ESSENTIAL={
    'README.md','CONTRIBUTING.md','LICENSE','THIRD-PARTY-NOTICES.txt','requirements.txt','requirements-build.txt',
    'docs/release/原生采集说明.md','docs/release/安装说明.txt','docs/release/GreenScreenDrawProbe.lab.ini.example',
    'docs/windows-export-notices/BINARY-NOTICES.txt','plugin/VfxRecorder/VfxRecorder.csproj','plugin/VfxRecorder/VfxRecorder.json',
    'tools/build_release.py','tools/graphics/draw_probe/build_addon.cmd','tools/graphics/draw_probe/build_replay_draw_packet.cmd',
    'tools/graphics/draw_probe/draw_probe.cpp','tools/graphics/draw_probe/replay_draw_packet.cpp',
    'tools/graphics/draw_review_main.py','tools/graphics/group_review.py','tools/graphics/verify_frozen_packet.py',
    'tools/graphics/packet_texture_join.py','tools/graphics/draw_pair_transfer.py',
    'tools/graphics/conditional_review.py','tools/graphics/draw_probe/conditional_input.hpp',
    'tools/graphics/stencil_review.py','tools/graphics/draw_probe/stencil_state.hpp','tools/graphics/draw_probe/stencil_replay.hpp',
    'tools/graphics/fixtures/conditional_stencil/check_stencil_review.py','tools/graphics/fixtures/conditional_stencil/run_stencil.py',
    'tools/graphics/fixtures/conditional_draw/check_offline.py',
    'tools/graphics/fixtures/conditional_draw/run_fixture.py','tools/graphics/fixtures/conditional_draw/fixture.cpp',
    'tools/graphics/fixtures/conditional_draw/fixture.hlsl','tools/graphics/fixtures/conditional_draw/README.md',
    'plugin/VfxRecorder/FrozenInputsDiagnostic.cs','plugin/fan-sequence-checks/ConditionalInputChecks.cs',
    'tools/graphics/fixtures/same_present_multikey/run_fixture.py',
    'tools/graphics/fixtures/same_present_multikey/check_group_export.py',
    'tools/graphics/pack_group_sequence.py','tools/graphics/import_group_sequence.jsx',
    'tools/graphics/fixtures/same_present_sequence/test_import_group_sequence.cjs',
    'tools/graphics/fixtures/same_present_sequence/test_sequence.py',
    'tools/graphics/fixtures/same_present_sequence/run_burst.py',
    'tools/graphics/fixtures/same_present_sequence/check_holdout.py',
    'tools/graphics/draw_probe/multi_burst.hpp','tools/graphics/draw_probe/multi_cpu_publication.hpp',
    'plugin/VfxRecorder/PresetBurst.cs','plugin/VfxRecorder/Plugin.PresetBurst.cs',
    *(f'tools/graphics/{program}.spec' for program,_,_ in WORKERS.values()),
}


def demand(ok, message):
    if not ok:
        raise ValueError(message)


def source_files(root):
    # A released source archive carries the entire repository file list; rebuilding it needs no Git.
    if (root/'.git').exists():
        raw=subprocess.check_output(['git','-C',str(root),'ls-files','--cached','-z'])
        files=[item.decode('utf-8') for item in raw.split(b'\0') if item]
    elif (root/SOURCE_INDEX).is_file():
        files=(root/SOURCE_INDEX).read_text(encoding='utf8').splitlines()
    else:
        raise ValueError('Run in a Git checkout or the extracted source ZIP with SOURCE-FILES.txt.')
    demand(len(files)==len(set(files)), 'Duplicate source index member.')
    demand(ESSENTIAL<=set(files),f'Missing release source files in the index: {sorted(ESSENTIAL-set(files))}')
    for name in files:
        path=Path(name)
        demand(not path.is_absolute() and ':' not in name and '\\' not in name and '..' not in path.parts
               and name!=SOURCE_INDEX and name==path.as_posix(),f'Invalid source member: {name}')
        file=root/path
        demand(file.resolve(strict=True)==file and file.is_file(),f'Missing, non-file or linked source member: {name}')
        demand(not {'artifacts','obj','bin','.git','__pycache__','dist','.venv'}.intersection(path.parts)
               and path.suffix.lower() not in {'.exe','.dll','.addon64','.pdb','.zip','.packet','.rgba16f','.dxbc'},
               f'The source index contains a build or capture artifact: {name}')
    return sorted(files)


def snapshot(root,dest):
    names=source_files(root)
    for name in names:
        output=dest/name
        output.parent.mkdir(parents=True,exist_ok=True)
        shutil.copyfile(root/name,output)
    (dest/SOURCE_INDEX).write_text('\n'.join(names)+'\n',encoding='utf8')
    return names


def hash_file(path):
    with path.open('rb') as stream:
        return file_digest(stream,'sha256').hexdigest()


def zip_tree(source,target):
    files=sorted(p for p in source.rglob('*') if p.is_file())
    demand(files, f'Empty package: {source}')
    with ZipFile(target,'x',compression=ZIP_DEFLATED,compresslevel=9) as z:
        for file in files:
            name=file.relative_to(source).as_posix()
            z.writestr(ZipInfo(name,(2000,1,1,0,0,0)),file.read_bytes(),compress_type=ZIP_DEFLATED,compresslevel=9)
    with ZipFile(target) as z:
        demand(z.testzip() is None, f'ZIP integrity failure: {target}')


def version(source):
    directory=source/'plugin/VfxRecorder'
    managed=ET.parse(directory/'VfxRecorder.csproj').findtext('.//Version')
    actual=json.loads((directory/'VfxRecorder.json').read_bytes())['AssemblyVersion']
    demand(isinstance(managed,str) and re.fullmatch(r'\d+\.\d+\.\d+',managed) and actual==managed+'.0',
           'The managed project and plugin manifest must identify the same release.')
    return managed


def copy_files(src,dst,names):
    dst.mkdir(parents=True,exist_ok=True)
    for name in names:
        shutil.copyfile(src/name,dst/name)


def share_runtime(workers,target):
    # Each exporter is built with its own copy of the Python runtime. Dalamud has 100 seconds to download the
    # whole plugin, so a release carries what is the same in all of them once.
    for worker in workers:
        for file in sorted(p for p in worker.rglob('*') if p.is_file()):
            output=target/file.relative_to(worker)
            if not output.exists():
                output.parent.mkdir(parents=True,exist_ok=True)
                shutil.copyfile(file,output)
            elif output.name=='base_library.zip':   # PyInstaller does not fix the order of its members
                with ZipFile(file) as a,ZipFile(output) as b:
                    demand({n:a.read(n) for n in a.namelist()}=={n:b.read(n) for n in b.namelist()},f'{file} is not the same as {output}')
            else:
                demand(hash_file(file)==hash_file(output),f'{file} is not the same as {output}')


def build(source,work,main,native,args):
    g=source/'tools/graphics'
    cpp=g/'draw_probe'
    demand(os.name=='nt' and shutil.which('cl') and shutil.which('link'),
           'Run in a Windows x64 Native Tools Command Prompt with MSVC and the Windows SDK on PATH.')
    include=args.reshade_include.resolve(strict=True)
    demand((include/'reshade.hpp').is_file(),'Supply the ReShade 6.8.0 include directory.')
    demand((args.dalamud.resolve(strict=True)/'Dalamud.dll').is_file(),'Supply the Dalamud API 15 assembly directory.')
    native_build=work/'native';replay_build=work/'replay'
    # Invoke known scripts by setting cwd to their directory. Only their arguments are external paths.
    compiler_env={k:v for k,v in os.environ.items() if k.upper() not in ('CL','_CL_','LINK','_LINK_')}
    subprocess.run(['cmd.exe','/d','/c','build_addon.cmd',str(include),str(native_build)],cwd=cpp,env=compiler_env,check=True)
    subprocess.run(['cmd.exe','/d','/c','build_replay_draw_packet.cmd',str(replay_build)],cwd=cpp,env=compiler_env,check=True)
    addon_bytes=(native_build/ADDON).read_bytes()
    demand(all('VFX_FIXTURE'.encode(enc) not in addon_bytes for enc in ('ascii','utf-16le')),
           'Production native package contains fixture-only controls.')
    replay=replay_build/REPLAY
    managed=work/'managed'
    managed_env={**os.environ,'DOTNET_CLI_HOME':str(work/'dotnet-home'),'DOTNET_NOLOGO':'1',
                 'DOTNET_CLI_TELEMETRY_OPTOUT':'1','DOTNET_GENERATE_ASPNET_CERTIFICATE':'false'}
    subprocess.run([args.dotnet,'build',str(source/'plugin/VfxRecorder/VfxRecorder.csproj'),'-c','Release',
                    '--disable-build-servers','-p:DalamudLibPath='+str(args.dalamud.resolve()),'-o',str(managed)],
                   check=True,cwd=source,env=managed_env)
    copy_files(managed,main,['VfxRecorder.dll','VfxRecorder.deps.json','VfxRecorder.json'])
    env={**os.environ,'PYTHONHASHSEED':'0','SOURCE_DATE_EPOCH':'946684800','VFXRECORDER_REPLAY_EXE':str(replay)}
    for folder,(program,marker,protocol) in WORKERS.items():
        subprocess.run([sys.executable,'-m','PyInstaller','--noconfirm','--distpath',str(work/'workers'),'--workpath',str(work/'pybuild'),
                        str(g/(program+'.spec'))],env=env,check=True,cwd=source)
    tools=main/'Tools'
    share_runtime([work/'workers'/folder for folder in WORKERS],tools)
    for folder,(program,marker,protocol) in WORKERS.items():
        binary=tools/(program+'.exe')
        cap=json.loads((tools/marker).read_bytes())
        demand(cap['protocol']==protocol and cap['exeSha256']==hash_file(binary),f'Invalid {folder} tool marker')
        subprocess.run([str(binary),'--help'],cwd=tools,check=True,stdout=subprocess.DEVNULL)
    demand(hash_file(tools/REPLAY)==hash_file(replay),'The exporters failed to include this build of the replay program')
    draw=tools;cap=json.loads((draw/'draw-review-capabilities.json').read_bytes())
    demand(all(cap.get(k) is True for k in ('samePresentGroupReviewV1','samePresentGroupSequenceV1','frozenControlV1','textureJoinV1','conditionalFrozenOriginalV1','conditionalFrozenStencilV1'))
           and cap.get('groupSequenceImporterSha256')==hash_file(draw/'_internal/import_group_sequence.jsx')
           and cap.get('replayExeSha256')==hash_file(replay),'DrawReview replay digest or feature negotiation missing')
    for verb,ident in [('stencil-review','--output'),('conditional-review','--output'),('group-sequence','--output'),('group-review','--audit'),('texture-join','--ordinal'),('frozen-control','produce')]:
        help_text=subprocess.check_output([str(draw/'VfxDrawReview.exe'),verb,'--help'],cwd=draw)
        demand(ident.encode() in help_text,f'DrawReview does not dispatch {verb}')
    copy_files(source,main,['README.md','CONTRIBUTING.md','LICENSE','THIRD-PARTY-NOTICES.txt'])
    shutil.copyfile(source/'README.md',main/'安装说明.md')
    shutil.copytree(source/'docs/windows-export-notices',main/'third-party')
    copy_files(source/'docs',main/'docs',[p.name for p in (source/'docs').glob('*.md')])
    shutil.copytree(source/'docs/presets',main/'docs/presets')
    copy_files(source,native,['LICENSE','THIRD-PARTY-NOTICES.txt'])
    copy_files(native_build,native,[ADDON])
    copy_files(source/'docs/release',native,['GreenScreenDrawProbe.lab.ini.example','安装说明.txt'])
    guide=(source/'docs/release/原生采集说明.md').read_text(encoding='utf8')
    native_sha=hash_file(native/ADDON)
    (native/'原生采集说明.md').write_text(guide,encoding='utf8')
    (native/'SHA256SUMS.txt').write_text(f'{native_sha}  {ADDON}\n',encoding='utf8')


def main():
    cli=argparse.ArgumentParser(description=__doc__)
    cli.add_argument('--output',required=True,type=Path,help='New directory for the ZIP files and SHA256SUMS.txt')
    cli.add_argument('--reshade-include',type=Path)
    cli.add_argument('--dalamud',type=Path)
    cli.add_argument('--dotnet',default='dotnet')
    cli.add_argument('--source-only',action='store_true')
    args=cli.parse_args()
    if not args.source_only and (args.reshade_include is None or args.dalamud is None):
        cli.error('A full release needs --reshade-include and --dalamud.')
    output=args.output.resolve()
    demand(not output.exists(),'Choose a new output directory.')
    output.parent.mkdir(parents=True,exist_ok=True)
    with tempfile.TemporaryDirectory() as fresh, tempfile.TemporaryDirectory(dir=output.parent) as stage:
        work=Path(fresh);source=work/'src';source.mkdir()
        snapshot(ROOT,source)
        release=version(source)
        result=Path(stage)/'publish';result.mkdir()
        zip_tree(source,result/f'VfxRecorder-v{release}-source.zip')
        if not args.source_only:
            bundle=work/'main';native=work/'native-package'
            build(source,work,bundle,native,args)
            zip_tree(bundle,result/f'VfxRecorder-v{release}-win-x64.zip')
            zip_tree(native,result/f'VfxRecorder-Native-v{release}-win-x64.zip')
        listing=''.join(f'{hash_file(p)}  {p.name}\n' for p in sorted(result.glob('*.zip')))
        (result/'SHA256SUMS.txt').write_text(listing,encoding='utf8')
        result.rename(output)
    print(output)


if __name__=='__main__':
    main()
